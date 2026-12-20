using System.Linq;
using ClaudeCity.Geist.Workbench;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Tests
{
    /// <summary>Build-up without reloading: plan-phase steps carry counter-actions where they can be trusted.</summary>
    public static class WorkbenchUndoTests
    {
        [Test]
        public static void ShorePlantsViaPlaceAreRejected()
        {
            var k = new ClaudeCity.Geist.Contracts.Candidate { steps = { new ClaudeCity.Geist.Contracts.ActionStep { path = "/build/place", args = JObject.FromObject(new { prefab = "SewageOutlet01", at = new { x = 1, z = 2 } }) } } };
            Assert.True(Ladder.KnownToFail(k)?.Contains("/build/shore-pump") == true, "a sewage outlet via /build/place is rejected");
            k.steps[0].path = "/build/shore-pump";
            Assert.True(Ladder.KnownToFail(k) == null, "via shore-pump it is fine");
        }

        [Test]
        public static void BuildUpStepsHaveCounterActions()
        {
            Assert.Equal("/build/bulldoze", PlanPhaseGenerator.Undo(new Step("/build/net", new { prefab = "Small Road", points = new[] { new { x = 0, z = 0 }, new { x = 300, z = 0 } } })).Path, "a road: bulldoze along it");
            var pts = JObject.FromObject(PlanPhaseGenerator.Undo(new Step("/build/net", new { prefab = "Small Road", points = new[] { new { x = 0, z = 0 }, new { x = 300, z = 0 } } })).Args)["points"];
            Assert.True(pts.All(p => (double)p["x"] >= 30 && (double)p["x"] <= 270), "never at the road's ends (they may sit on an older road)");
            var z = PlanPhaseGenerator.Undo(new Step("/build/zone/road", new { zone = "NA Residential Low", points = new[] { new { x = 1, z = 2 } }, side = "both" }));
            Assert.Equal("None", (string)JObject.FromObject(z.Args)["zone"], "zones: dezone the same points");
            Assert.True(PlanPhaseGenerator.Undo(new Step("/build/place", new { prefab = "WindTurbine01", at = new { x = 1, z = 2 }, search = true, searchRadius = 30 })) != null, "a plant held to its spot: bulldoze there");
            Assert.True(PlanPhaseGenerator.Undo(new Step("/build/shore-pump", new { x = 1, z = 2, prefab = "SewageOutlet01" })) == null, "shore-pump decides its bank at build time: no trusted counter-action");
        }
    }
}
