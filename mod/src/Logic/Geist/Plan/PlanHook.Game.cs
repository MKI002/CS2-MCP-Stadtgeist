using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using ClaudeCity.Core;
using ClaudeCity.Geist.Contracts;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Plan
{
    /// <summary>
    /// Checks every POST /build/* request from outside against the master plan before it runs.
    /// Only while geist.enabled and the city has a plan. Warns by default: the response gets "planWarnings" (not the job log).
    /// With geist.planEnforce a "block" verdict ends the request with 422 (dry runs are never blocked; ignorePlan=true overrides
    /// and is logged).
    /// Where: a postfix on the ApiRequest constructor, on the HTTP thread, before the request is queued (ApiSystem.Dispatch can't be
    /// patched: Harmony fails on its exception filter). Steps of composite actions (Sub.Run builds its requests on the main thread)
    /// are not checked again. A blocked request is re-pointed at POST /geist/plan/blocked, which answers 422 with the reasons.
    /// Plan and population come from caches the main thread fills (no ECS access off the main thread).
    /// </summary>
    public static class PlanHook
    {
        const string HarmonyId = "claudecity.logic.geist.planhook";
        public const string BlockedPath = "/geist/plan/blocked";
        static readonly ConditionalWeakTable<ApiRequest, PlanCheckResult> s_Pending = new ConditionalWeakTable<ApiRequest, PlanCheckResult>();
        static readonly FieldInfo s_PathField = AccessTools.Field(typeof(ApiRequest), nameof(ApiRequest.Path));
        static int s_MainThread;
        /// <summary>Filled on the main thread (PlanApi.Tick): what the HTTP thread may read.</summary>
        public static volatile MasterPlan Plan; public static volatile int Population;

        public static void Install()
        {
            s_MainThread = Thread.CurrentThread.ManagedThreadId;
            var h = new Harmony(HarmonyId);
            h.UnpatchAll(HarmonyId);
            h.Patch(AccessTools.Constructor(typeof(ApiRequest), new[] { typeof(string), typeof(string), typeof(string), typeof(string) }), postfix: new HarmonyMethod(typeof(PlanHook), nameof(CtorPostfix)));
            h.Patch(AccessTools.Method(typeof(ApiRequest), nameof(ApiRequest.Complete)), prefix: new HarmonyMethod(typeof(PlanHook), nameof(CompletePrefix)));
        }

        public static bool Watched(string path) =>
            path.StartsWith("/build/net") || path.StartsWith("/build/zone") || path == "/build/place" || path == "/build/plop" || path == "/build/move" || path.StartsWith("/build/grid/boulevard");

        static void CtorPostfix(ApiRequest __instance)
        {
            try
            {
                var req = __instance;
                if (Thread.CurrentThread.ManagedThreadId == s_MainThread) return;   // a step of a composite action: already checked as a whole
                if (req.Method != "POST" || !Watched(req.Path) || !GeistSettings.IsEnabled) return;
                var plan = Plan; if (plan == null) return;
                var res = PlanCheck.Check(plan, req.Path, req.Args, Population);
                if (res.verdict == "ok") return;
                s_Pending.Remove(req); s_Pending.Add(req, res);
                if (res.verdict == "block" && GeistSettings.Get(GeistSettings.PlanEnforce) && !req.Bool("dryRun") && !req.Bool("ignorePlan"))
                    s_PathField.SetValue(req, BlockedPath);   // Dispatch now routes it to Blocked() below
            }
            catch (Exception e) { Mod.Log.Warn("geist plan check: " + e.Message); }
        }

        /// <summary>The answer for a request the plan blocked (see CtorPostfix).</summary>
        public static ApiResponse Blocked(ApiRequest req)
        {
            s_Pending.TryGetValue(req, out var res);
            return ApiResponse.Fail(422, "master plan: " + (res?.summary ?? "blocked") + " (ignorePlan=true overrides; GET /geist/plan/at shows the plan here)", res);
        }

        /// <summary>Main thread, when an override went through: log it.</summary>
        public static void LogOverride(ApiRequest req, PlanCheckResult res) =>
            PlanApi.Log(new JournalEntry { kind = JournalKinds.Decision, title = $"plan overridden for {req.Path}", reason = res.summary, action = new JournalAction { path = req.Path, summary = "ignorePlan=true" }, tags = { "plan-override" } });

        static void CompletePrefix(ApiRequest __instance, ApiResponse r)
        {
            try
            {
                if (r == null || __instance.Response != null || !s_Pending.TryGetValue(__instance, out var res)) return;
                s_Pending.Remove(__instance);
                if (__instance.Path == BlockedPath) return;   // the 422 carries the conflicts already
                if (res.verdict == "block" && __instance.Bool("ignorePlan") && GeistSettings.Get(GeistSettings.PlanEnforce) && Thread.CurrentThread.ManagedThreadId == s_MainThread) LogOverride(__instance, res);
                if (!(JToken.Parse(r.Body ?? "null") is JObject body)) return;
                body["planWarnings"] = JArray.FromObject(res.conflicts);
                r.Body = body.ToString(Formatting.None);
            }
            catch (Exception e) { Mod.Log.Warn("geist plan warnings: " + e.Message); }
        }
    }
}
