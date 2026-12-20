using System;
using System.Linq;

namespace ClaudeCity.Geist.Adapters
{
    /// <summary>Pure adapter decisions (offline-tested in Geist.Tests).</summary>
    public static class AdapterRules
    {
        public static string VersionString(Version v) => v.Revision > 0 ? v.ToString(4) : v.ToString(3);

        /// <summary>AdapterStatus.state + reason before patching. version null = mod not loaded.</summary>
        public static (string state, string reason) Decide(string modName, string version, string[] tested, string selfTestError)
        {
            if (version == null) return ("disabled", $"mod '{modName}' is not installed or not enabled");
            if (selfTestError != null) return ("failed", "self test: " + selfTestError);
            if (!tested.Contains(version)) return ("untested-version", $"version {version} is not tested (tested: {string.Join(", ", tested)}); read-only");
            return ("active", null);
        }
    }
}
