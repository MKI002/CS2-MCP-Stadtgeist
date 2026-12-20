using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Tests
{
    /// <summary>Loads frozen city states from fixtures/&lt;state&gt;/ (see fixtures/README.md). Use it in offline tests.</summary>
    public static class Fixture
    {
        public static string[] States => Directory.GetDirectories(Repo.Path("fixtures")).Where(d => File.Exists(Path.Combine(d, "meta.json"))).Select(Path.GetFileName).OrderBy(s => s).ToArray();
        public static JToken Load(string state, string file) => JToken.Parse(File.ReadAllText(Repo.Path("fixtures", state, file + ".json")));
    }

    public static class FixtureTests
    {
        [Test] public static void EveryStateHasTheCoreFiles()
        {
            Assert.True(Fixture.States.Length >= 1, "at least one captured city state");
            foreach (var s in Fixture.States)
                foreach (var f in new[] { "city", "audit", "traffic_hotspots", "plan_service_review", "city_notifications", "city_happiness", "city_budget", "city_demand", "city_labor" })
                    Assert.True(File.Exists(Repo.Path("fixtures", s, f + ".json")), $"{s}/{f}.json");
        }

        [Test] public static void LabStateHasRealJams()
        {
            var hs = (JArray)Fixture.Load("grantley-labor-a", "traffic_hotspots")["hotspots"];
            Assert.True(hs.Count > 0 && hs.Any(h => (float)h["severity"] > 50), "grantley-labor-a has hotspots with severity > 50");
        }
    }
}
