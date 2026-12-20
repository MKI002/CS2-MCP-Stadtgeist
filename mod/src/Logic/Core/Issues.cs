using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Core
{
    /// <summary>
    /// The mod's own problem journal: every failed action and every action that finished with a warning in its log is
    /// appended to Mods/ClaudeCity/issues.jsonl (request + response), so the mod's code can be fixed where it struggles.
    /// Hooked on ApiRequest.Complete with Harmony, so it lives in Logic and survives hot reloads.
    /// </summary>
    public static class Issues
    {
        const string HarmonyId = "claudecity.logic.issues";
        public static string FilePath => Path.Combine(LogicLoader.Dir, "issues.jsonl");
        static readonly Regex s_Warn = new Regex(@"warning|could not|cannot|can't|nothing to|keeping the default|missed|failed|no free|not bigger", RegexOptions.IgnoreCase);
        static readonly object s_Lock = new object();

        public static void Install()
        {
            var h = new Harmony(HarmonyId);
            h.UnpatchAll(HarmonyId);   // drop the hook of the previously loaded logic assembly
            h.Patch(AccessTools.Method(typeof(ApiRequest), nameof(ApiRequest.Complete)), postfix: new HarmonyMethod(typeof(Issues), nameof(Postfix)));
        }

        static void Postfix(ApiRequest __instance, ApiResponse r)
        {
            try
            {
                if (r == null || __instance.Method != "POST" || __instance.Response != r || __instance.Path.StartsWith("/debug")) return;
                string kind = null; JObject body = null;
                try { body = JToken.Parse(r.Body ?? "null") as JObject; } catch { }
                // a 200 that says ok:false is a failure too (it must never pass silently)
                if (r.Status >= 400 || body?["ok"]?.Type == JTokenType.Boolean && !(bool)body["ok"]) kind = "failed";
                else if (body?["log"] is JArray log && log.Any(l => s_Warn.IsMatch(l.ToString()))) kind = "warning";
                if (kind == null || __instance.Bool("dryRun") || (string)body?["error"] == "cancelled" || r.Status == 409 && ((string)body?["error"] ?? "").Contains("already busy")) return;   // cancelled / "busy, try later" are not mod failures
                var entry = new JObject
                {
                    ["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    ["kind"] = kind,
                    ["path"] = __instance.Path,
                    ["status"] = r.Status,
                    ["args"] = Trim(__instance.RawBody),
                    ["response"] = Trim(r.Body),
                };
                Write(entry);
            }
            catch (Exception e) { Mod.Log.Warn("issues journal: " + e.Message); }
        }

        public static void Write(JObject entry) { lock (s_Lock) File.AppendAllText(FilePath, entry.ToString(Formatting.None) + "\n"); }

        static string Trim(string s) => s == null ? null : s.Length > 4000 ? s.Substring(0, 4000) + "..." : s;
    }
}
