using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ClaudeCity.Geist.Contracts;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Journal
{
    /// <summary>
    /// Turns the traffic doctor's history (issues.jsonl lines of kind "traffic-fix") into journal experiments, so the journal knows
    /// from day one what was already tried where. One entry per changed junction when the step lists its changes (precise place),
    /// else one for the hotspot area.
    /// </summary>
    public static class LegacyImport
    {
        public static List<JournalEntry> FromTrafficFix(JObject j)
        {
            var list = new List<JournalEntry>();
            if ((string)j["kind"] != "traffic-fix") return list;
            string step = (string)j["step"] ?? "?", result = (string)j["result"] ?? "pending";
            string outcome = result.StartsWith("kept") ? "kept" : result.StartsWith("rolled") ? "rolled-back" : result.Contains("no ") || result.Contains("skip") ? "no-effect" : result == "failed" ? "failed" : result;
            double b = (double?)(j["before"] as JObject)?["badness"] ?? 0, a = (double?)(j["after"] as JObject)?["badness"] ?? 0;
            string time = DateTime.TryParse((string)j["time"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var t) ? t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) : null;
            string detail = (string)j["detail"] ?? "";
            if (detail.Length > 160) detail = detail.Substring(0, 157) + "...";
            JournalEntry Make(float x, float z, float radius, string what) => new JournalEntry
            {
                kind = JournalKinds.Experiment, domain = Domains.Traffic, issueType = "traffic", at = new GeoPoint(x, z), radius = radius, time = time,
                gameTime = (string)(j["before"] as JObject)?["time"], title = $"traffic doctor: {step}{(what != null ? " (" + what + ")" : "")}",
                reason = $"hotspot {(string)j["hotspot"]} severity {(double?)j["severity"] ?? 0:0}; {detail}",
                action = new JournalAction { path = (string)j["path"] ?? "/traffic/fix", generator = "traffic-doctor:" + step, summary = what ?? step, level = Rung(step) },
                result = new JournalResult { outcome = outcome, metric = "traffic.badness", before = (float)b, after = (float)a, delta = (float)(a - b), confidence = 0.5f },
                tags = new List<string> { "imported", "traffic-doctor", "lower-is-better" },
            };
            if (j["changes"] is JArray ch && ch.Count > 0)
                foreach (var c in ch.OfType<JObject>().Where(c => c["x"] != null))
                    list.Add(Make((float)c["x"], (float)c["z"], 30, $"{(string)c["from"]} -> {(string)c["to"]}"));
            else if (j["at"] is JObject at)
                list.Add(Make((float)at["x"], (float)at["z"], (float?)j["radius"] ?? 200, null));
            return list;
        }

        /// <summary>Escalation rung of a traffic-doctor step: 1 settings, 2 small builds, 3 add network, 4 rebuild.</summary>
        static int Rung(string step)
        {
            var s = step.ToLowerInvariant();
            if (s.Contains("light") || s.Contains("sign") || s.Contains("stop") || s.Contains("priority") || s.Contains("turn")) return 1;
            if (s.Contains("roundabout") || s.Contains("interchange") || s.Contains("bypass") || s.Contains("link")) return 3;
            if (s.Contains("capacity") || s.Contains("lane") || s.Contains("upgrade") || s.Contains("widen")) return 2;
            return 2;
        }
    }
}
