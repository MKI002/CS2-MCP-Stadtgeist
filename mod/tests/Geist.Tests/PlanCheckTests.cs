using System.Linq;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Geist.Plan;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Tests
{
    public static class PlanCheckTests
    {
        static MasterPlan s_Plan;
        static MasterPlan Plan => s_Plan ?? (s_Plan = PlanGenerator.Generate(TestMaps.Synthetic(), new Goal { population = 10000, reserveFor = 250000 }, "t").plan);
        static PlanCheckResult Check(string path, object args, int pop = 5000) => PlanCheck.Check(Plan, path, JObject.FromObject(args), pop);
        static P2 Mid(Corridor c) { var a = P2.Of(c.points[0]); var b = P2.Of(c.points[1]); return a + (b - a) * 0.5; }
        static Corridor Arterial => Plan.corridors.Where(c => c.kind == "arterial").OrderBy(c => P2.Dist(Mid(c), P2.Of(Plan.basis.center))).First();

        [Test]
        public static void BuildingInACorridorIsBlocked()
        {
            var at = Mid(Arterial);
            var r = Check("/build/place", new { prefab = "Fire Station", at = new { x = at.x + 5, z = at.z } });
            Assert.Equal("block", r.verdict, r.summary);
            Assert.True(r.conflicts.Any(c => c.rule == "corridor" && c.planRef == Arterial.id), "names the corridor");
        }

        [Test]
        public static void BuildingInAnInterchangeSiteIsBlockedButAStationAtTheStationSiteIsFine()
        {
            var x = Plan.sites.First(s => s.kind == "interchange");
            Assert.Equal("block", Check("/build/place", new { prefab = "Police Station", at = new { x = x.at.x + 30, z = x.at.z } }).verdict, "interchange site");
            var st = Plan.sites.First(s => s.kind == "station");
            var r = Check("/build/place", new { prefab = "Train Station", at = new { x = st.at.x, z = st.at.z } });
            Assert.True(!r.conflicts.Any(c => c.rule == "site"), "station on its own site: " + r.summary);
        }

        [Test]
        public static void BuildingAwayFromTheNetworkIsFine()
        {
            // a spot inside a district, far from every corridor and site
            var d = Plan.districts.First(x => x.role == "residential-low");
            var spot = d.polygon.Select(P2.Of).First();
            P2 best = spot; double bestD = 0;
            for (double dx = -1500; dx <= 1500; dx += 32) for (double dz = -1500; dz <= 1500; dz += 32)
            {
                var p = spot + new P2(dx, dz);
                if (!Geo.InPolygon(p, d.polygon.Select(P2.Of).ToList())) continue;
                double m = System.Math.Min(Plan.corridors.Min(c => Geo.PolyDist(p, c.points.Select(P2.Of).ToList(), out _) - c.reserve / 2), Plan.sites.Min(s => P2.Dist(p, P2.Of(s.at)) - s.radius));
                if (m > bestD) { bestD = m; best = p; }
            }
            var r = Check("/build/place", new { prefab = "Elementary School", at = new { x = best.x, z = best.z } }, 300000);
            Assert.Equal("ok", r.verdict, r.summary);
        }

        [Test]
        public static void HomesInTheSmokeOfPlannedIndustryWarn()
        {
            var ind = Plan.districts.First(d => d.role == "industry");
            var poly = ind.polygon.Select(P2.Of).ToList();
            var wind = P2.Of(Plan.basis.wind).Norm;
            var east = poly.OrderByDescending(p => P2.Dot(p, wind)).First() + wind * 250;
            var r = Check("/build/zone", new { zone = "EU Residential Low", mode = "rect", from = new { x = east.x - 20, z = east.z - 20 }, to = new { x = east.x + 20, z = east.z + 20 } });
            Assert.True(r.conflicts.Any(c => c.rule == "leeward"), "leeward warning: " + r.summary);
            Assert.True(r.verdict != "block", "zones only warn");
            var r2 = Check("/build/zone", new { zone = "Industrial Manufacturing", mode = "rect", from = new { x = Plan.basis.center.x - 20, z = Plan.basis.center.z - 20 }, to = new { x = Plan.basis.center.x + 20, z = Plan.basis.center.z + 20 } });
            Assert.True(r2.conflicts.Any(c => c.rule == "district-role"), "industry in the core: " + r2.summary);
        }

        [Test]
        public static void WrongRoadClassAndLocalRoadOnHighwayWarn()
        {
            var a = Arterial;
            var r = Check("/build/net", new { prefab = "Small Road", points = a.points.Select(p => new { x = p.x, z = p.z }) });
            Assert.True(r.conflicts.Any(c => c.rule == "hierarchy" && c.planRef == a.id), "small road on a main-road corridor: " + r.summary);
            var ok = Check("/build/net", new { prefab = "Large Road", points = a.points.Select(p => new { x = p.x, z = p.z }) });
            Assert.Equal("ok", ok.verdict, "the corridor's own road: " + ok.summary);
            var hw = Plan.corridors.First(c => c.kind == "highway" && c.phase == "P0");
            var h0 = P2.Of(hw.points[1]); var farFromExits = Enumerable.Range(0, 40).Select(i => h0 + new P2(i * 150 - 3000, 0)).First(p => !Plan.sites.Any(s => s.kind == "interchange" && P2.Dist(p, P2.Of(s.at)) < s.radius + 50) && Geo.PolyDist(p, hw.points.Select(P2.Of).ToList(), out _) < 30);
            var r3 = Check("/build/net", new { prefab = "Small Road", points = new[] { new { x = farFromExits.x, z = farFromExits.z - 300 }, new { x = farFromExits.x, z = Geo.PolyDist(farFromExits, hw.points.Select(P2.Of).ToList(), out _) * 0 + farFromExits.z } } });
            Assert.True(r3.conflicts.Any(c => c.rule == "hierarchy" && c.planRef == hw.id), "local road onto the highway: " + r3.summary);
            var pipe = Check("/build/net", new { prefab = "Water Pipe", points = a.points.Select(p => new { x = p.x, z = p.z }) });
            Assert.Equal("ok", pipe.verdict, "pipes are not part of the road plan");
        }
    }
}
