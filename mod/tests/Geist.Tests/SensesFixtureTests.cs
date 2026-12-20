using System.Linq;
using ClaudeCity.Geist.Contracts;
using Newtonsoft.Json;

namespace ClaudeCity.Geist.Tests
{
    /// <summary>The recorded game answers in fixtures/geist/senses/ (Grantley Labor, 228k residents) still fit the contract types.</summary>
    public static class SensesFixtureTests
    {
        static T Load<T>(string f) => JsonConvert.DeserializeObject<T>(Repo.Read("fixtures", "geist", "senses", f), new JsonSerializerSettings { MissingMemberHandling = MissingMemberHandling.Error });

        [Test] public static void RouteSurveyAtHotspotJunction()
        {
            var r = Load<RouteSurvey>("routes_node.json");
            Assert.True(r.vehicles > 50 && r.pairs.Count > 0 && r.origins.Count > 0, "a real survey with trip pairs");
            Assert.True(r.throughShare > 0.5f, "the hotspot junction is mostly through traffic");
            Assert.True(r.byKind.Sum(k => k.Value) == r.vehicles, "byKind adds up to vehicles");
            Assert.True(r.stuckServiceVehicles.All(s => s.service != null && s.at != null), "stuck vehicles have service and place");
            Load<RouteSurvey>("routes_area.json");
        }

        [Test] public static void ServicesPathfailFlowFieldsCapabilities()
        {
            var s = Load<ServiceSenses>("services.json");
            Assert.Equal(6, s.services.Count, "six services");
            var p = Load<PathFailureSenses>("pathfail.json");
            Assert.True(p.failures <= p.queries && p.bySource.All(g => g.failures <= g.queries), "failures never exceed queries");
            var f = Load<FlowSenses>("flow.json");
            Assert.True(f.segments.All(x => x.buckets.Count == 4), "4 day buckets per segment");
            var fa = Load<FieldSenses>("fields_area.json");
            Assert.True(fa.fields.ContainsKey("landValue") && fa.fields.ContainsKey("noise"), "land value and noise");
            Load<FieldSenses>("fields_point.json");
            var c = Load<Capabilities>("capabilities.json");
            Assert.True(c.gameVersion != null && c.mods.Any(m => m.name == "ClaudeCity"), "game version and our mod");
        }
    }
}
