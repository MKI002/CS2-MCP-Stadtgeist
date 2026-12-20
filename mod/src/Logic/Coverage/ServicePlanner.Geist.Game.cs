using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Geist.Workbench;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Coverage
{
    /// <summary>The service planner's knowledge for the Stadtgeist workbench (read-only): sites with capacity, use, free
    /// upgrades and the next bigger variant, demand around them, and service/solve's ranked options as candidates.</summary>
    public sealed partial class ServicePlanner
    {
        public static bool GeistKnows(string kind) => s_Kinds.Any(k => k.Name == kind);

        public static List<ServiceSite> GeistSites(string kind, float2 c, float radius)
        {
            var k = s_Kinds.FirstOrDefault(x => x.Name == kind); if (k == null) return new List<ServiceSite>();
            var vars = Variants(k).Where(v => !v.locked).ToList();
            var em = G.EM; var res = new List<ServiceSite>();
            foreach (var b in Existing(k, c, radius))
            {
                var pf = G.PrefabOf(b); int cap = k.Capacity(b, pf); var p = Actions.Positions.Of(b);
                var site = new ServiceSite
                {
                    Id = Ids.Of(b), Kind = kind, Prefab = G.PrefabName(pf), X = p.x, Z = p.z, Capacity = cap, Usage = k.Usage(b) ?? cap, Cost = Cost(pf),
                    AccessSeg = em.HasComponent<Game.Buildings.Building>(b) ? Ids.Of(em.GetComponentData<Game.Buildings.Building>(b).m_RoadEdge) : null,
                };
                foreach (var u in UpgradePlan(k, new[] { b }, float.MaxValue))
                    site.Upgrades.Add(new Upgrade { Prefab = G.PrefabName(u.upgrade), Adds = u.adds, Cost = Cost(u.upgrade), NeedsLand = u.placeable });
                var big = vars.FirstOrDefault(v => v.cap > cap);
                if (big.e != Entity.Null) { site.BiggerPrefab = big.name; site.BiggerCapacity = big.cap; site.BiggerCost = big.cost; }
                res.Add(site);
            }
            return res;
        }

        /// <summary>Demand in capacity units on a 400 m grid around c (what the people living there need of this service).</summary>
        public static List<DemandPoint> GeistDemand(string kind, float2 c, float radius)
        {
            var k = s_Kinds.FirstOrDefault(x => x.Name == kind); var res = new List<DemandPoint>(); if (k == null) return res;
            const float cell = 400;
            for (float x = c.x - radius; x <= c.x + radius; x += cell)
                for (float z = c.y - radius; z <= c.y + radius; z += cell)
                {
                    var pop = PeopleAround(new float2(x, z), cell * 0.71f);
                    if (pop.All == 0) continue;
                    float d = k.Demand(pop); if (d > 0) res.Add(new DemandPoint { Kind = kind, X = x, Z = z, Amount = d });
                }
            return res;
        }

        /// <summary>service/solve's options for a building (upgrade with clearing, move, second building) as workbench candidates.</summary>
        public static List<Geist.Workbench.Candidate> GeistSolveOptions(string buildingId)
        {
            var b = G.RequireEntity(buildingId, "building");
            var k = s_Kinds.FirstOrDefault(x => x.IsPrefab(G.PrefabOf(b))); var res = new List<Geist.Workbench.Candidate>(); if (k == null) return res;
            var c = Actions.Positions.Of(b).xz; var near = Existing(k, c, 1000);
            int have = near.Sum(e => k.Capacity(e, G.PrefabOf(e)));
            float gap = Adjust(k, PeopleAround(c, 1000), have, near.Select(e => k.Usage(e)).ToList()) - have;
            if (gap <= 0) gap = math.max(1, k.Capacity(b, G.PrefabOf(b)) * 0.25f);
            foreach (var o in Options(k, b, gap))
            {
                bool move = o.Name.StartsWith("move"), second = o.Name.StartsWith("build a second"), clears = o.HomesLost + o.JobsLost + o.RoadsCut > 0;
                var cand = new Geist.Workbench.Candidate
                {
                    Generator = "service-solve", Title = "service/solve: " + o.Name, Feasible = o.Feasible, WhyNot = o.WhyNot, Cost = o.Cost,
                    Rung = move || clears ? Rung.Rebuild : Rung.SmallBuild, HomesLost = (int)o.HomesLost, JobsLost = (int)o.JobsLost,
                    Reversible = clears ? Reversibility.Load : Reversibility.Full, MeasureX = c.x, MeasureZ = c.y, MeasureRadius = 1000,
                    Effect = new Geist.Workbench.Effect { Metric = "service.backlog." + k.Name, Relief = math.min(1, o.Gain / math.max(1, gap)), Confidence = 0.55,
                        Reasoning = $"{o.Summary ?? o.Name}: +{o.Gain:0} {k.Unit} against a gap of {gap:0} (service/solve's cost-benefit ranking)" + (o.RoadsCut > 0 ? $", cuts {o.RoadsCut:0} road segment(s)" : "") },
                    Detail = second ? "a second building" : null,
                };
                foreach (var (path, args) in o.Steps) cand.Steps.Add(new Step(path, args));
                res.Add(cand);
            }
            return res;
        }
    }
}
