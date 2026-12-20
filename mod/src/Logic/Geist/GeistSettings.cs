using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist
{
    /// <summary>
    /// Stadtgeist switches, kept in Mods/ClaudeCity/geist/settings.json (survive hot reload and game restart).
    /// geist.enabled = Stadtgeist runs. The old scheduled autopilot jobs keep running as the fallback until the player hands one
    /// over with geist.replace.&lt;job&gt; = true (only effective while geist.enabled): then AutoPilot skips that job.
    /// Everything defaults to false, so a missing file changes nothing.
    /// </summary>
    public static class GeistSettings
    {
        public const string Enabled = "geist.enabled", PlanEnforce = "geist.planEnforce", ReplacePrefix = "geist.replace.";
        /// <summary>geist.lab.allowLoad (default TRUE, unlike the rest): false = the lab never loads a save; it rolls back by
        /// counter-action only and otherwise keeps the change ("rollback skipped (load disabled)").</summary>
        public const string LabAllowLoad = "geist.lab.allowLoad";
        public static bool LabMayLoad => Get(LabAllowLoad, true);
        /// <summary>The scheduled autopilot jobs Stadtgeist replaces (AutoPilot.cs marks each with "geist.replace.&lt;job&gt;").</summary>
        public const string JobAuditFixes = "auditFixes", JobAutoDistricts = "autoDistricts", JobAutoTraffic = "autoTraffic", JobChirperServices = "chirperServices";
        public static readonly string[] Jobs = { JobAuditFixes, JobAutoDistricts, JobAutoTraffic, JobChirperServices };

        static JObject s_Values = new JObject();
        public static string FilePath { get; private set; }

        public static bool Get(string key, bool def = false) => s_Values[key]?.Type == JTokenType.Boolean ? (bool)s_Values[key] : def;
        public static JToken Raw(string key) => s_Values[key];
        public static bool IsEnabled => Get(Enabled);
        /// <summary>True when Stadtgeist has taken over this scheduled job: the autopilot then leaves it out.</summary>
        public static bool Replaces(string job) => IsEnabled && Get(ReplacePrefix + job);
        public static JObject All() => (JObject)s_Values.DeepClone();

        public static void Load(string path)
        {
            FilePath = path;
            s_Values = File.Exists(path) ? JObject.Parse(File.ReadAllText(path)) : new JObject();
        }

        /// <summary>Set one value and write the file at once.</summary>
        public static void Set(string key, JToken value)
        {
            s_Values[key] = value;
            if (FilePath == null) return;
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllText(FilePath, s_Values.ToString(Formatting.Indented));
        }
    }
}
