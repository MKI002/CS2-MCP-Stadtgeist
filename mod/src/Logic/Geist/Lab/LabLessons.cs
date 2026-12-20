using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

// Pure (tested offline): turns a failed lab step into a Lesson for POST /geist/lessons, and a
// later success of the same prefab kind into its fix. Lessons are map-independent: the cause and measured values, never
// coordinates. Built as JObject so the lab doesn't depend on the Lesson type's timing.
namespace ClaudeCity.Geist.Lab
{
    public static class LabLessons
    {
        /// <summary>"GroundwaterPumpingStation01" -> "GroundwaterPumpingStation", "EU_ResidentialLow01_L5_2x4" -> "EU_ResidentialLow".</summary>
        public static string PrefabKind(string prefab)
        {
            if (string.IsNullOrWhiteSpace(prefab)) return null;
            var m = Regex.Match(prefab.Trim(), @"^(.*?[A-Za-z])(?:[ _-]?\d+.*)?$");
            return m.Success ? m.Groups[1].Value.TrimEnd('_', ' ', '-') : prefab.Trim();
        }

        static readonly (string pattern, string cause)[] Patterns =
        {
            (@"needs a shore|shore with a road|water'?s edge", "ShoreRequired"),
            (@"no groundwater", "NoGroundWater"),
            (@"road access|next to a road|no road", "NoRoadAccess"),
            (@"too steep|slope|gradient", "Slope"),
            (@"not owned|buy (the )?(map )?tile|outside the (owned|bought)", "NotOwned"),
            (@"locked|unlock", "Locked"),
            (@"unknown prefab|no prefab", "UnknownPrefab"),
            (@"not enough money|can't afford|cannot afford|no money", "NoMoney"),
            (@"overlap|occupied|in the way|no free .*spot", "OverlapExisting"),
            (@"demand", "NoDemand"),
            (@"is gone|no longer exists|invalid entity", "TargetGone"),
        };

        /// <summary>The game's or the mod's reason for a failed step: the first validation error type from the details,
        /// else "Last problem: X", else a known phrase, else the HTTP class.</summary>
        public static string Cause(int status, string message, JToken details)
        {
            var dj = details as JObject;   // details may also be a plain list of notes
            var errs = dj?["errors"] as JArray ?? (dj?["details"] is JObject inner ? inner["errors"] as JArray : null);
            var t = errs?.OfType<JObject>().Select(x => (string)x["type"]).FirstOrDefault(x => !string.IsNullOrEmpty(x));
            if (t != null) return t;
            var lp = Regex.Match(message ?? "", @"Last problem:\s*([A-Za-z]+)\b");
            if (lp.Success) return lp.Groups[1].Value;
            foreach (var (p, c) in Patterns) if (Regex.IsMatch(message ?? "", p, RegexOptions.IgnoreCase)) return c;
            return status == 403 ? "Locked" : status == 404 ? "NotFound" : status == 409 ? "Busy" : status >= 500 ? "Error" : "Refused";
        }

        /// <summary>Text without coordinates or entity ids (a lesson is about the kind of place, not this place).</summary>
        public static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            s = Regex.Replace(s, @"\s*\(\s*-?\d+(\.\d+)?\s*,\s*-?\d+(\.\d+)?\s*\)", "");
            s = Regex.Replace(s, @"\s*\b\d+:\d+\b", "");
            s = Regex.Replace(s, @"\s{2,}", " ").Trim();
            return s.Length > 300 ? s.Substring(0, 297) + "..." : s;
        }

        /// <summary>Measured values from the failure (no coordinates): HTTP status, error / warning types, cost, advice, and
        /// any numbers the caller measured (groundwater, slope, distance to shore ...).</summary>
        public static JObject Context(int status, JToken details, IDictionary<string, object> measured = null)
        {
            var c = new JObject { ["status"] = status };
            var d = details as JObject;
            var errs = d?["errors"] as JArray; var warns = d?["warnings"] as JArray;
            if (errs != null && errs.Count > 0) { c["errors"] = new JArray(errs.OfType<JObject>().Select(x => (string)x["type"]).Where(x => x != null).Distinct()); var adv = errs.OfType<JObject>().Select(x => (string)x["advice"]).FirstOrDefault(x => x != null); if (adv != null) c["advice"] = adv; }
            if (warns != null && warns.Count > 0) c["warnings"] = new JArray(warns.OfType<JObject>().Select(x => (string)x["type"]).Where(x => x != null).Distinct());
            if (d?["cost"] != null && d["cost"].Type == JTokenType.Integer || d?["cost"]?.Type == JTokenType.Float) c["cost"] = d["cost"];
            if (measured != null) foreach (var kv in measured) c[kv.Key] = kv.Value == null ? JValue.CreateNull() : JToken.FromObject(kv.Value);
            return c;
        }

        public static string Key(string action, string prefabKind, string cause) => $"{action}|{prefabKind ?? "-"}|{cause}";

        /// <summary>The lesson body for POST /geist/lessons (E creates it or raises count by key).</summary>
        public static JObject ForFailure(string path, JObject args, int status, string message, JToken details, string city, IDictionary<string, object> measured = null)
        {
            string prefab = (string)args?["prefab"], kind = PrefabKind(prefab), cause = Cause(status, message, details);
            return new JObject
            {
                ["key"] = Key(path, kind, cause), ["action"] = path, ["prefab"] = prefab, ["prefabKind"] = kind, ["cause"] = cause,
                ["message"] = Clean(message), ["context"] = Context(status, details, measured),
                ["cities"] = new JArray(city ?? "?"), ["status"] = "open", ["source"] = "lab",
            };
        }

        /// <summary>What worked afterwards for the same prefab kind: the action and the kind of each argument (not its value).</summary>
        public static JObject FixFor(string path, JObject args)
        {
            var kinds = new JObject();
            foreach (var p in (args ?? new JObject()).Properties().Where(p => p.Name != "film" && p.Name != "dryRun" && p.Name != "async"))
                kinds[p.Name] = p.Value.Type == JTokenType.Object && p.Value["x"] != null ? "position" : p.Value.Type.ToString().ToLowerInvariant();
            return new JObject { ["action"] = path, ["argKinds"] = kinds, ["prefab"] = (string)args?["prefab"] };
        }
    }
}
