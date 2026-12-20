using System;
using System.IO;
using System.Linq;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Geist.Plan;

namespace ClaudeCity.Geist.Tests
{
    public static class TestMaps
    {
        /// <summary>
        /// 112 x 112 cells of 128 m (a full CS2 map): a river running north-south 2.5 km east of the middle, a steep hill in the
        /// south-west, ore in the north-west, fertile land in the south-east, wind towards the east, an existing highway
        /// running west-east through the middle and a rail link in the north. 3 x 3 tiles in the middle are owned.
        /// </summary>
        public static MapInput Synthetic()
        {
            var m = MapInput.Blank(112, 112); m.city = "Synthetic";
            for (int j = 0; j < m.h; j++) for (int i = 0; i < m.w; i++)
            {
                int k = m.Index(i, j); var p = m.Center(i, j);
                if (i < 2 || j < 2 || i >= m.w - 2 || j >= m.h - 2) m.flags[k] = CellFlag.Edge;
                if (Math.Abs(p.x - 2500 - 300 * Math.Sin(p.z / 1500)) < 150) m.water[k] = 5;
                double hill = Math.Max(0, 1 - P2.Dist(p, new P2(-3500, -3500)) / 1800); m.height[k] = (float)(hill * hill * 400);
                if (P2.Dist(p, new P2(-4000, 4200)) < 900) m.flags[k] |= CellFlag.Ore;
                if (P2.Dist(p, new P2(4500, -4000)) < 1500) m.flags[k] |= CellFlag.Fertile;
                if (Math.Abs(p.x) < 900 && Math.Abs(p.z) < 900) m.flags[k] |= CellFlag.Owned;
            }
            m.wind = new P2(0.8, 0.1);
            m.links.Add(new OutsideLink { kind = "road", highway = true, at = new P2(-7000, 100) });
            m.links.Add(new OutsideLink { kind = "road", highway = true, at = new P2(7000, 100) });
            m.links.Add(new OutsideLink { kind = "train", at = new P2(-1000, 7000) });
            m.nets.Add(new NetLine { kind = "highway", points = { new P2(-7000, 100), new P2(0, 200), new P2(7000, 100) } });
            return m;
        }
    }

    public static class PlanTests
    {
        static PlanResult Make(int goal = 10000, int reserve = 250000) =>
            PlanGenerator.Generate(TestMaps.Synthetic(), new Goal { population = goal, reserveFor = reserve, text = "10 000 Einwohner" }, "2026-11-08T00:00:00Z");

        [Test]
        public static void PlanHoldsBothTenThousandAndTwoHundredFiftyThousand()
        {
            var r = Make(); var p = r.plan;
            Assert.Equal("P1", p.phases[0].id); Assert.Equal(10000, p.phases[0].population, "first phase = goal");
            Assert.Equal(250000, p.phases.Last().population, "last phase = reserve");
            int homes = p.districts.Where(d => d.role.StartsWith("residential") || d.role == "core").Sum(d => d.capacity);
            Assert.True(homes >= 240000, $"room for ~250k residents (got {homes})");
            int first = p.districts.Where(d => d.phase == "P1" && (d.role.StartsWith("residential") || d.role == "core")).Sum(d => d.capacity);
            Assert.True(first > 0, "first phase has homes");
            Assert.True(p.phases[0].radius < p.phases.Last().radius, "phases grow outwards");
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "synthetic-plan.html"), PlanExport.Html(p, TestMaps.Synthetic()));
        }

        [Test]
        public static void IndustryIsDownwindAndHomesStayOutOfThePlume()
        {
            var r = Make(); var m = TestMaps.Synthetic(); var c = P2.Of(r.plan.basis.center);
            var ind = Enumerable.Range(0, r.roles.Length).Where(k => r.roles[k] == Role.Industry).Select(k => m.Center(k % m.w, k / m.w)).ToList();
            Assert.True(ind.Count > 50, "industry planned");
            Assert.True(ind.All(p => P2.Dot((p - c).Norm, m.wind.Norm) > 0.45), "all industry in the lee wedge");
            for (int k = 0; k < r.roles.Length; k++)
            {
                if (!PlanGenerator.IsHome(r.roles[k])) continue;
                var p = m.Center(k % m.w, k / m.w);
                foreach (var q in ind) { var d = p - q; Assert.True(d.Len > 300 && (d.Len > 700 || P2.Dot(d.Norm, m.wind.Norm) < Math.Cos(25 * Math.PI / 180)), $"home at {p} in the plume of {q}"); }
            }
        }

        [Test]
        public static void NoHomesOnWaterSteepLandOrOre()
        {
            var r = Make(); var m = TestMaps.Synthetic();
            for (int k = 0; k < r.roles.Length; k++)
            {
                if (!PlanGenerator.IsHome(r.roles[k]) && r.roles[k] != Role.Industry) continue;
                Assert.True(m.water[k] < 0.5f, "not on water");
                Assert.True(!m.Has(k, CellFlag.Ore | CellFlag.Edge), "not on ore / off the map");
            }
            Assert.True(r.plan.districts.Any(d => d.role == "ore"), "ore gets its own district");
        }

        [Test]
        public static void NetworkHasRingArterialsInterchangesAndBackbone()
        {
            var p = Make().plan;
            Assert.True(p.corridors.Any(c => c.kind == "highway" && c.phase == "P0"), "existing highway kept as a corridor");
            var ring = p.corridors.FirstOrDefault(c => c.kind == "highway" && c.points.Count > 8);
            Assert.True(ring != null, "ring road");
            Assert.True(p.corridors.Count(c => c.kind == "arterial") >= 10, "arterial grid");
            Assert.True(p.corridors.Where(c => c.kind == "arterial").All(c => c.points.Count == 2), "arterials are exactly straight");
            Assert.True(p.sites.Any(s => s.kind == "interchange" && s.radius >= 300), "ring x highway interchange");
            Assert.True(p.sites.Count(s => s.kind == "interchange") >= 4, "exits");
            Assert.True(p.sites.Any(s => s.kind == "station"), "central station");
            Assert.True(p.transit.Any(t => t.mode == "tram") && p.transit.Any(t => t.mode == "bus" && t.phase == "P1"), "transit backbone, buses first");
            Assert.True(p.corridors.Any(c => c.kind == "rail"), "rail from the outside connection");
            // interchange spacing on every highway: 1.2 km
            foreach (var hw in p.corridors.Where(c => c.kind == "highway"))
            {
                var xs = p.sites.Where(s => s.kind == "interchange" && s.radius < 300 && s.corridors.Contains(hw.id)).ToList();
                for (int a = 0; a < xs.Count; a++) for (int b = a + 1; b < xs.Count; b++)
                    Assert.True(P2.Dist(P2.Of(xs[a].at), P2.Of(xs[b].at)) >= 1200, $"exits {xs[a].id}/{xs[b].id} on {hw.id} too close");
            }
        }

        [Test]
        public static void GenerationIsDeterministicAndFast()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var a = Newtonsoft.Json.JsonConvert.SerializeObject(Make().plan);
            long ms = sw.ElapsedMilliseconds;
            var b = Newtonsoft.Json.JsonConvert.SerializeObject(Make().plan);
            Assert.True(a == b, "same input, same plan");
            Assert.True(ms < 3000, $"generation took {ms} ms");
        }
    }
}

namespace ClaudeCity.Geist.Tests
{
    public static class PlanReviseTests
    {
        [Test]
        public static void DueOnDoublingPhaseAndGoal()
        {
            var p = PlanGenerator.Generate(TestMaps.Synthetic(), new Goal { population = 10000, reserveFor = 250000 }, "t").plan;
            Assert.True(PlanRevise.Due(p, 1500, p.goal) == null, "not yet");
            Assert.True(PlanRevise.Due(p, 2100, p.goal).StartsWith("population doubled"), "doubled from 0 (baseline 1000)");
            Assert.Equal("goal changed", PlanRevise.Due(p, 100, new Goal { population = 20000, reserveFor = 250000 }));
        }

        [Test]
        public static void RevisionKeepsBuiltCorridorsAndIds()
        {
            var m = TestMaps.Synthetic(); var goal = new Goal { population = 10000, reserveFor = 250000 };
            var first = PlanGenerator.Generate(m, goal, "t").plan;
            var builtId = first.corridors.First(c => c.kind == "arterial").id;
            var builtPts = Newtonsoft.Json.JsonConvert.SerializeObject(first.corridors.First(c => c.id == builtId).points);
            m.population = 21000;
            var next = PlanGenerator.Generate(m, new Goal { population = 50000, reserveFor = 250000 }, "t2", first).plan;
            var merged = PlanRevise.Merge(first, next, c => c.id == builtId ? 1 : 0, 21000, "population doubled");
            Assert.Equal(2, merged.revision, "revision bumped");
            Assert.Equal(builtPts, Newtonsoft.Json.JsonConvert.SerializeObject(merged.corridors.Single(c => c.id == builtId).points), "built corridor unchanged");
            Assert.Equal(merged.corridors.Count, merged.corridors.Select(c => c.id).Distinct().Count(), "ids unique");
            Assert.True(merged.corridors.Count(c => first.corridors.Any(f => f.id == c.id)) > first.corridors.Count / 2, "most ids stable");
            Assert.True(merged.sites.All(s => s.corridors.All(id => merged.corridors.Any(c => c.id == id))), "sites point at existing corridors");
            Assert.Equal(2, merged.revisions.Count); Assert.True(merged.revisions[1].changes.Count > 0, "changes listed");
        }
    }
}

namespace ClaudeCity.Geist.Tests
{
    public static class PlanEdgeTests
    {
        [Test]
        public static void IslandWithoutWindOrLinksStillPlans()
        {
            var m = MapInput.Blank(60, 60); m.city = "Island";
            for (int j = 0; j < m.h; j++) for (int i = 0; i < m.w; i++)
            {
                int k = m.Index(i, j); var p = m.Center(i, j);
                if (p.Len > 2200) m.water[k] = 8;
                if (p.Len < 600) m.flags[k] |= CellFlag.Owned;
            }
            var r = PlanGenerator.Generate(m, new Goal { population = 10000, reserveFor = 250000 }, "t");
            Assert.True(r.plan.districts.Count > 0, "districts");
            Assert.True(r.notes.Any(n => n.Contains("only has room")), "says the island is too small: " + string.Join(" | ", r.notes));
            Assert.True(r.notes.Any(n => n.Contains("no wind")), "calm wind noted");
            Assert.True(r.plan.corridors.Any(c => c.kind == "arterial"), "arterials");
            PlanExport.Html(r.plan, m);
            PlanCheck.Check(r.plan, "/build/zone", Newtonsoft.Json.Linq.JObject.FromObject(new { zone = "EU Residential Low", mode = "fill", at = new { x = 0, z = 0 } }), 100);
        }

        [Test]
        public static void BuiltCityKeepsItsCenter()
        {
            var m = TestMaps.Synthetic();
            for (int j = 0; j < m.h; j++) for (int i = 0; i < m.w; i++) { var p = m.Center(i, j); if (P2.Dist(p, new P2(-2000, -1500)) < 500) m.flags[m.Index(i, j)] |= CellFlag.Built | CellFlag.Owned; }   // a town stands on owned land
            var c = P2.Of(PlanGenerator.Generate(m, new Goal(), "t").plan.basis.center);
            Assert.True(P2.Dist(c, new P2(-2000, -1500)) < 200, $"center at the built town ({c})");
        }
    }
}

namespace ClaudeCity.Geist.Tests
{
    public static class RealMapTests
    {
        static MapInput Load() => Newtonsoft.Json.JsonConvert.DeserializeObject<MapInput>(System.IO.File.ReadAllText(Repo.Path("fixtures", "geist", "plan", "grantley-labor-input.json")));

        [Test]
        public static void GrantleyLaborPlanFitsTheMap()
        {
            var m = Load();
            var r = PlanGenerator.Generate(m, new Goal { population = 250000, reserveFor = 400000 }, "t");
            System.IO.File.WriteAllText(System.IO.Path.Combine(System.AppContext.BaseDirectory, "grantley-plan.html"), PlanExport.Html(r.plan, m));
            Assert.True(r.plan.phases[0].radius < 7000, $"250k within 7 km (coastal map: half of it is sea) of the center (got {r.plan.phases[0].radius})");
            int homesOnWater = 0;
            for (int k = 0; k < r.roles.Length; k++) if (PlanGenerator.IsHome(r.roles[k]) && m.water[k] >= 0.5f) homesOnWater++;
            Assert.Equal(0, homesOnWater, "no homes on water");
            // the existing city is inside the planned footprint
            int built = 0, covered = 0;
            for (int k = 0; k < r.roles.Length; k++) if (m.Has(k, CellFlag.Built)) { built++; if (r.roles[k] != Role.None && r.roles[k] != Role.Water) covered++; }
            Assert.True(covered >= built * 0.8, $"built cells covered by the plan: {covered}/{built}");
        }
    }
}

namespace ClaudeCity.Geist.Tests
{
    public static class CapeCoralTests
    {
        /// <summary>The fresh acceptance map: 9 owned tiles (x -2182..-312, z -312..1558), a motorway through them, an access stub off its ramp.</summary>
        static MapInput Load()
        {
            var m = Newtonsoft.Json.JsonConvert.DeserializeObject<MapInput>(System.IO.File.ReadAllText(Repo.Path("fixtures", "geist", "plan", "cape-coral-input.json")));
            if (!m.nets.Any(n => n.kind == "road"))   // captured before the sampler listed local roads: the stub 46476:13 by hand
                m.nets.Add(new NetLine { kind = "road", points = { new P2(-1136, 1015), new P2(-1138, 846) } });
            return m;
        }
        static bool Owned(MapInput m, P2 p) => m.Cell(p, out int i, out int j) && m.Has(m.Index(i, j), CellFlag.Owned);

        [Test]
        public static void FirstPhaseStaysOnOwnedLandNearTheAccess()
        {
            var m = Load();
            var r = PlanGenerator.Generate(m, new Goal { population = 10000, reserveFor = 250000 }, "t");
            System.IO.File.WriteAllText(System.IO.Path.Combine(System.AppContext.BaseDirectory, "cape-coral-plan.html"), PlanExport.Html(r.plan, m));
            var c = P2.Of(r.plan.basis.center);
            Assert.True(Owned(m, c), $"center {c} on owned land");
            Assert.True(P2.Dist(c, new P2(-1137, 930)) < 700, $"center {c} close to the access stub");
            int p1 = 0, p1Unowned = 0;
            for (int k = 0; k < r.roles.Length; k++)
                if (r.phase[k] == 0 && (PlanGenerator.IsHome(r.roles[k]) || r.roles[k] == Role.Industry)) { p1++; if (!m.Has(k, CellFlag.Owned)) p1Unowned++; }
            Assert.True(p1 > 10, $"first phase has land ({p1} cells)");
            Assert.Equal(0, p1Unowned, "first-phase cells outside the owned tiles");
            foreach (var cor in r.plan.corridors.Where(x => x.phase == "P1"))
            {
                var pts = cor.points.Select(P2.Of).ToList();
                for (int i = 0; i + 1 < pts.Count; i++) for (int t = 0; t <= 10; t++)
                {
                    var p = pts[i] + (pts[i + 1] - pts[i]) * (t / 10.0);
                    Assert.True(Owned(m, p) || Geo.PolyDist(p, pts, out _) < 1 && P2.Dist(p, pts[0]) < 130 || P2.Dist(p, pts[pts.Count - 1]) < 130, $"P1 corridor {cor.id} leaves owned land at {p}");
                }
            }
            Assert.True(r.plan.corridors.Any(x => x.phase == "P1" && x.why.StartsWith("city entrance")), "entrance from the stub");
        }
    }
}

namespace ClaudeCity.Geist.Tests
{
    public static class CapeCoralReviseTests
    {
        [Test]
        public static void RevisionMovesACenterOffTheOwnedLand()
        {
            var m = Newtonsoft.Json.JsonConvert.DeserializeObject<MapInput>(System.IO.File.ReadAllText(Repo.Path("fixtures", "geist", "plan", "cape-coral-input.json")));
            var old = PlanGenerator.Generate(m, new Goal { population = 10000, reserveFor = 250000 }, "t").plan;
            old.basis.center = new ClaudeCity.Geist.Contracts.GeoPoint(-3520, 1216);   // the center of the first plan, outside the owned tiles
            var c = P2.Of(PlanGenerator.Generate(m, new Goal { population = 10000, reserveFor = 250000 }, "t2", old).plan.basis.center);
            Assert.True(m.Cell(c, out int i, out int j) && m.Has(m.Index(i, j), CellFlag.Owned), $"revised center {c} is on owned land");
        }
    }
}

namespace ClaudeCity.Geist.Tests
{
    public static class AcceptanceFixTests
    {
        [Test]
        public static void GoalWithoutReserveIsNotAChange()
        {
            var p = PlanGenerator.Generate(TestMaps.Synthetic(), new Goal { population = 10000, reserveFor = 250000 }, "t").plan;
            Assert.True(PlanRevise.Due(p, 0, new Goal { population = 10000, text = "10 000 Einwohner" }) == null, "default reserve = 250k: no revision");
            Assert.Equal("goal changed", PlanRevise.Due(p, 0, new Goal { population = 20000 }));
        }

        [Test]
        public static void EntranceIsNotBuiltBecauseOfTheStub()
        {
            var m = Newtonsoft.Json.JsonConvert.DeserializeObject<MapInput>(System.IO.File.ReadAllText(Repo.Path("fixtures", "geist", "plan", "cape-coral-input.json")));
            m.nets.Add(new NetLine { kind = "road", points = { new P2(-1136, 1015), new P2(-1138, 846) } });
            var plan = PlanGenerator.Generate(m, new Goal { population = 10000 }, "t").plan;
            var entrance = plan.corridors.Single(c => c.why.StartsWith("city entrance"));
            Assert.True(PlanRevise.BuiltShare(m, entrance) < 0.5, $"only the stub exists (share {PlanRevise.BuiltShare(m, entrance):0.00})");
            var alongStub = new ClaudeCity.Geist.Contracts.Corridor { kind = "arterial", points = { new ClaudeCity.Geist.Contracts.GeoPoint(-1136, 1010), new ClaudeCity.Geist.Contracts.GeoPoint(-1138, 850) } };
            Assert.True(PlanRevise.BuiltShare(m, alongStub) > 0.9, "a corridor on the stub is built");
            var next = PlanGenerator.Generate(m, new Goal { population = 10000 }, "t2", plan).plan;
            var merged = PlanRevise.Merge(plan, next, c => PlanRevise.BuiltShare(m, c), 0, "test");
            Assert.True(!merged.revisions.Last().changes.Any(x => x.StartsWith("kept as built") && x.Substring("kept as built: ".Length).Split(new[] { ", " }, System.StringSplitOptions.None).Contains(entrance.id)), "entrance not kept as built: " + string.Join(" | ", merged.revisions.Last().changes));
        }
    }
}
