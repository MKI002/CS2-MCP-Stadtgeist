using System.IO;

namespace ClaudeCity.Geist.Tests
{
    public static class SettingsTests
    {
        [Test] public static void ReplaceNeedsEnabledAndSurvivesReload()
        {
            string f = Path.Combine(Path.GetTempPath(), "geist-settings-test", "settings.json");
            if (File.Exists(f)) File.Delete(f);
            GeistSettings.Load(f);
            Assert.True(!GeistSettings.IsEnabled && !GeistSettings.Replaces(GeistSettings.JobAutoTraffic), "a missing file changes nothing");
            GeistSettings.Set(GeistSettings.ReplacePrefix + GeistSettings.JobAutoTraffic, true);
            Assert.True(!GeistSettings.Replaces(GeistSettings.JobAutoTraffic), "replace has no effect while geist.enabled is off");
            GeistSettings.Set(GeistSettings.Enabled, true);
            GeistSettings.Load(f);   // like a hot reload
            Assert.True(GeistSettings.Replaces(GeistSettings.JobAutoTraffic) && !GeistSettings.Replaces(GeistSettings.JobAutoDistricts), "only the handed-over job is replaced, after reload too");
            GeistSettings.Load(Path.Combine(Path.GetTempPath(), "geist-settings-test", "none.json"));
        }
    }
}
