using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;

namespace ClaudeCity.Core
{
    /// <summary>
    /// What the mod costs per frame: total time in ApiSystem.OnUpdate (requests, jobs, autopilot) and per autopilot
    /// section, next to the game's own frame times, so lag can be pinned on the mod or ruled out (GET /perf).
    /// </summary>
    public static class Perf
    {
        const string HarmonyId = "claudecity.logic.perf";
        const int N = 1200;   // frames kept (~20 s at 60 fps)
        static readonly float[] s_Frame = new float[N], s_Mod = new float[N];
        static int s_I, s_Count;
        static long s_Start;
        static readonly Stopwatch s_Clock = Stopwatch.StartNew();
        sealed class Sec { public double total, max; public int calls; public DateTime maxAt; }
        static readonly Dictionary<string, Sec> s_Sec = new Dictionary<string, Sec>();
        static long s_SecStart;

        public static void Install()
        {
            var h = new Harmony(HarmonyId);
            h.UnpatchAll(HarmonyId);
            var m = AccessTools.Method(typeof(ApiSystem), "OnUpdate");
            h.Patch(m, prefix: new HarmonyMethod(typeof(Perf), nameof(Pre)), postfix: new HarmonyMethod(typeof(Perf), nameof(Post)));
            // per endpoint: handling a request (GET handlers run whole inside Dispatch) and each frame step of a job
            // (Dispatch can't be patched: Harmony fails on its exception filter; request time = mod time - jobs - autopilot)
            var job = typeof(ApiSystem).Assembly.GetType("ClaudeCity.Core.Job");   // not AccessTools.TypeByName: that scans every loaded assembly (seconds of freeze per reload)
            try { if (job != null) h.Patch(AccessTools.Method(job, "Step"), prefix: new HarmonyMethod(typeof(Perf), nameof(PreTimed)), postfix: new HarmonyMethod(typeof(Perf), nameof(PostStep))); }
            catch (Exception e) { Mod.Log.Warn("perf: job timing not installed: " + e.Message); }
        }
        static void PreTimed(out long __state) => __state = s_Clock.ElapsedTicks;
        static void PostStep(object __instance, long __state) => Add("job " + ((AccessTools.Field(__instance.GetType(), "Request")?.GetValue(__instance) as ApiRequest)?.Path ?? "?"), __state);

        public static long Now() => s_Clock.ElapsedTicks;
        /// <summary>Record the time since 'start' (from Now()) under a name.</summary>
        public static void Add(string name, long start)
        {
            double ms = (s_Clock.ElapsedTicks - start) * 1000.0 / Stopwatch.Frequency;
            if (!s_Sec.TryGetValue(name, out var s)) s_Sec[name] = s = new Sec();
            s.total += ms; s.calls++;
            if (ms > s.max) { s.max = ms; s.maxAt = DateTime.Now; }
        }
        static void Pre() => s_Start = s_Clock.ElapsedTicks;
        static void Post()
        {
            s_Mod[s_I] = (float)((s_Clock.ElapsedTicks - s_Start) * 1000.0 / Stopwatch.Frequency);
            s_Frame[s_I] = UnityEngine.Time.unscaledDeltaTime * 1000f;
            s_I = (s_I + 1) % N; s_Count = Math.Min(s_Count + 1, N);
        }

        public static void Begin() => s_SecStart = s_Clock.ElapsedTicks;
        public static void End(string name) => Add(name, s_SecStart);

        static object Stats(float[] a)
        {
            var v = Enumerable.Range(0, s_Count).Select(i => a[i]).OrderBy(x => x).ToList();
            if (v.Count == 0) return null;
            return new { avg = Math.Round(v.Average(), 2), p95 = Math.Round(v[(int)(v.Count * 0.95)], 2), p99 = Math.Round(v[(int)(v.Count * 0.99)], 2), max = Math.Round(v[v.Count - 1], 2), over16ms = v.Count(x => x > 16.7f) };
        }

        [Api("GET /perf", "Lag check: game frame times vs the mod's own time per frame (requests, jobs, autopilot) over the last ~1200 frames, the autopilot sections (total/max ms since reset), GC counts and memory, and how many hot-reloaded logic assemblies are loaded.", Args = "reset (clear the section totals)")]
        static object Get(ApiRequest r)
        {
            var res = new
            {
                frames = s_Count,
                frameMs = Stats(s_Frame),
                modMsPerFrame = Stats(s_Mod),
                modShareOfFrame = s_Count > 0 ? Math.Round(Enumerable.Range(0, s_Count).Sum(i => s_Mod[i]) / Math.Max(1, Enumerable.Range(0, s_Count).Sum(i => s_Frame[i])), 4) : 0,
                sections = s_Sec.OrderByDescending(k => k.Value.total).Select(k => new { name = k.Key, calls = k.Value.calls, totalMs = Math.Round(k.Value.total, 1), avgMs = Math.Round(k.Value.total / Math.Max(1, k.Value.calls), 3), maxMs = Math.Round(k.Value.max, 1), maxAt = k.Value.maxAt.ToString("HH:mm:ss") }).ToList(),
                gc = new { gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2), managedMB = GC.GetTotalMemory(false) / 1048576, unityAllocatedMB = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576, unityReservedMB = UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1048576, monoUsedMB = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() / 1048576 },
                logicAssembliesLoaded = AppDomain.CurrentDomain.GetAssemblies().Count(a => a.GetName().Name == "ClaudeCity.Logic"),
            };
            if (r.Bool("reset")) s_Sec.Clear();
            return res;
        }
    }
}
