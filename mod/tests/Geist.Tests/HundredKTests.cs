using System.Linq;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Geist.Plan;

namespace ClaudeCity.Geist.Tests
{
    /// <summary>A big-city goal: 100 000 residents, a full road hierarchy, 2-3 big jam-free highway interchanges.</summary>
    public static class HundredKTests
    {
        static (MapInput m, MasterPlan p) Make()
        {
            var m = Newtonsoft.Json.JsonConvert.DeserializeObject<MapInput>(System.IO.File.ReadAllText(Repo.Path("fixtures", "geist", "plan", "cape-coral-input.json")));
            if (!m.nets.Any(n => n.kind == "road")) m.nets.Add(new NetLine { kind = "road", points = { new P2(-1136, 1015), new P2(-1138, 846) } });
            var p = PlanGenerator.Generate(m, new Goal { population = 100000, reserveFor = 250000, text = "100 000 Einwohner" }, "t").plan;
            System.IO.File.WriteAllText(System.IO.Path.Combine(System.AppContext.BaseDirectory, "cape-coral-100k.html"), PlanExport.Html(p, m));
            return (m, p);
        }

        [Test]
        public static void SmallFirstPhaseEvenForABigGoal()
        {
            var (m, p) = Make();
            Assert.Equal(10000, p.phases[0].population, "P1 = 10k");
            Assert.True(p.phases.Any(x => x.population == 100000), "a 100k phase");
            var c = P2.Of(p.basis.center);
            Assert.True(m.Cell(c, out int i, out int j) && m.Has(m.Index(i, j), CellFlag.Owned), "center on owned land");
        }

        [Test]
        public static void FullRoadHierarchy()
        {
            var (_, p) = Make();
            Assert.True(p.corridors.Any(c => c.kind == "highway"), "highways");
            Assert.True(p.corridors.Count(c => c.kind == "arterial") >= 6, "main roads");
            Assert.True(p.corridors.Count(c => c.kind == "collector") >= 6, "collectors");
            Assert.True(p.corridors.Where(c => c.kind == "arterial").All(c => c.prefab == "Large Road"), "main roads are Large Roads");
            Assert.True(p.corridors.Where(c => c.kind == "collector").All(c => c.prefab == "Medium Road" && c.reserve < 44), "collectors are Medium Roads");
            // collectors never get an exit
            Assert.True(!p.sites.Any(s => s.kind == "interchange" && s.corridors.Any(id => p.corridors.First(c => c.id == id).kind == "collector")), "no collector exits");
        }

        [Test]
        public static void TwoOrThreeMajorInterchangesInBuildOrder()
        {
            var (m, p) = Make();
            var majors = p.sites.Where(s => s.order.HasValue).OrderBy(s => s.order).ToList();
            Assert.True(majors.Count >= 2 && majors.Count <= 3, $"2-3 majors (got {majors.Count})");
            Assert.True(majors.Select(s => s.order.Value).SequenceEqual(Enumerable.Range(1, majors.Count)), "order 1..n");
            var first = majors[0];
            Assert.True(P2.Dist(P2.Of(first.at), new P2(-1137, 930)) < 600, $"main entrance at the access road ({first.at.x:0},{first.at.z:0})");
            Assert.Equal("P1", first.phase, "main entrance first");
            foreach (var s in majors)
            {
                Assert.True(s.stages != null && s.stages.Count >= 2 && s.cost > 0 && s.design == s.stages[0].design, $"{s.id}: stages, cost, design");
                Assert.True(s.radius >= s.stages.Max(x => x.radius), $"{s.id} reserves its final stage");
                for (int a = 0; a < majors.Count; a++) for (int b = a + 1; b < majors.Count; b++)
                    Assert.True(P2.Dist(P2.Of(majors[a].at), P2.Of(majors[b].at)) >= 1200, "majors spaced");
            }
        }
    }
}
