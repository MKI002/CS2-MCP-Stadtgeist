using System.Linq;
using ClaudeCity.Core;

namespace ClaudeCity.Geist
{
    public sealed class SettingsApi
    {
        /// <summary>Called from LogicEntry.Init on every (re)load.</summary>
        public static void Install() => GeistSettings.Load(System.IO.Path.Combine(LogicLoader.Dir, "geist", "settings.json"));

        [Api("GET /geist/settings", "Stadtgeist switches (Mods/ClaudeCity/geist/settings.json): geist.enabled, geist.planEnforce, geist.replace.<job> for the scheduled autopilot jobs auditFixes, autoDistricts, autoTraffic, chirperServices (true = Stadtgeist took the job over, the autopilot skips it; only while geist.enabled). All default to false.")]
        object Get(ApiRequest r) => new
        {
            values = GeistSettings.All(), file = GeistSettings.FilePath, enabled = GeistSettings.IsEnabled,
            jobs = GeistSettings.Jobs.ToDictionary(j => j, j => GeistSettings.Replaces(j) ? "stadtgeist" : "autopilot"),
        };

        [Api("POST /geist/settings", "Set Stadtgeist switches, e.g. {\"geist.enabled\": true} or {\"geist.replace.autoTraffic\": true}. Only geist.* keys; values are written to the settings file at once.", Args = "geist.* keys with their values")]
        object Set(ApiRequest r)
        {
            var keys = r.Args.Properties().Where(p => p.Name.StartsWith("geist.")).ToList();
            if (keys.Count == 0) throw new ApiException(400, "give at least one geist.* key, e.g. {\"geist.enabled\": true}");
            foreach (var p in keys) GeistSettings.Set(p.Name, p.Value);
            return Get(r);
        }
    }
}
