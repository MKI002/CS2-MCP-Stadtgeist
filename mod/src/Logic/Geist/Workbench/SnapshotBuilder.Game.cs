using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Actions;
using ClaudeCity.Core;
using ClaudeCity.Query;
using Unity.Entities;
using Unity.Mathematics;
using C = ClaudeCity.Geist.Contracts;

namespace ClaudeCity.Geist.Workbench
{
    /// <summary>Fills a workbench Snapshot from the live city around one issue: road graph with smoothed flows, junction
    /// controls, homes along each road, buildings at the busy junctions, service sites and demand, journal history,
    /// capabilities, money and locked prefabs. Routes come from thread A's survey (WorkbenchApi runs it).</summary>
    public static class SnapshotBuilder
    {
        /// <summary>Issue domain/kind to the workbench's problem kind.</summary>
        public static string KindOf(C.Issue i)
        {
            string k = (i.kind ?? "").ToLowerInvariant(), d = i.domain ?? "";
            // the autopilot's old timed jobs, now issues on the board (housekeeping generator, rung 2)
            if (k.Contains("undistricted")) return "housekeeping:undistricted";
            if (k.Contains("dev-points")) return "housekeeping:dev-points";
            if (k.Contains("road-gap")) return "housekeeping:road-gap";
            if (k.Contains("half-zoned")) return "housekeeping:half-zoned";
            // the city has to grow (goal far, growth stalled, empty map): the master plan's next phase
            if (k.Contains("growth") || k.Contains("goal") || k.Contains("phase") || k.Contains("plan")) return "growth";
            // the empty map's cause issues (B): no roads, no link to the outside, no room for homes -> the plan's next phase
            if (k.Contains("no-roads") || k.Contains("no-outside-connection") || k.Contains("residential-capacity")) return "growth";
            if (k.Contains("dangling")) return "housekeeping:dangling";
            if (k.Contains("no-road-access")) return "housekeeping:no-road-access";
            if (d == C.Domains.Services || k.Contains("backlog") || k.Contains("outgrown")) return "service";
            if (d == C.Domains.Utilities || k.Contains("water") || k.Contains("power") || k.Contains("sewage") || k.Contains("unserved")) return "utilities";
            if (k.Contains("unemploy") || k.Contains("job")) return "jobs";
            if (k.Contains("input")) return "inputs";
            if (d == C.Domains.Environment || k.Contains("noise") || k.Contains("pollution")) return "nuisance";
            if (d == C.Domains.Transit || k.Contains("stop")) return "transit";
            if (k.Contains("junction")) return "junction";
            return d == C.Domains.Traffic && (k.Contains("congestion") || k.Contains("approach") || k.Contains("bottleneck") || k.Contains("corridor")) ? "traffic" : "other:" + k;
        }

        public static string ServiceOf(C.Issue i)
        {
            var k = (i.kind ?? "").ToLowerInvariant();
            foreach (var s in new[] { "elementary", "highschool", "college", "university", "healthcare", "police", "fire", "deathcare", "post", "garbage" })
                if (k.Contains(s)) return s;
            return k.Contains("mail") ? "post" : k.Contains("hearse") ? "deathcare" : k.Contains("school") ? "elementary" : k.Contains("health") || k.Contains("ambulance") ? "healthcare" : null;
        }

        public static Problem ProblemOf(C.Issue i)
        {
            var p = new Problem { Id = i.id, Kind = KindOf(i), Severity = i.severity, Area = i.where?.district };
            if (i.where?.center != null) { p.X = i.where.center.x; p.Z = i.where.center.z; }
            if (i.where != null && i.where.radius > 0) p.Radius = i.where.radius;
            p.ServiceKind = ServiceOf(i);
            foreach (var id in i.where?.entities ?? new List<string>())
            {
                Entity e; try { e = Ids.Parse(id); } catch { continue; }
                if (!G.Alive(e)) continue;
                if (G.EM.HasComponent<Game.Net.Edge>(e)) p.Segs.Add(id);
                else if (G.EM.HasComponent<Game.Net.Node>(e)) p.Nodes.Add(id);
                else if (G.EM.HasComponent<Game.Buildings.Building>(e) && p.ServiceId == null) p.ServiceId = id;
            }
            return p;
        }

        public static Snapshot Build(Problem p)
        {
            var em = G.EM; var s = new Snapshot { Problem = p };
            // a city-wide issue has no place: on an empty map that's the plan's centre (where the first plants and roads go)
            if (p.X == 0 && p.Z == 0) { var pc = Plan.PlanApi.Current?.basis?.center; if (pc != null) { p.X = pc.x; p.Z = pc.z; } }
            var c = new float2((float)p.X, (float)p.Z);
            float R = math.max(1500, (float)p.Radius * 4);
            TrafficDoctor.GeistSampleIfEmpty();
            // ---- road graph --------------------------------------------------------------------------------------
            var nodes = new Dictionary<Entity, Node>();
            Node N(Entity n) { if (!nodes.TryGetValue(n, out var x)) { var np = em.GetComponentData<Game.Net.Node>(n).m_Position; nodes[n] = x = new Node { Id = Ids.Of(n), X = np.x, Z = np.z, Control = TrafficDoctor.Current(n), LaneSettings = LaneSettings(n) }; } return x; }
            var homesOn = new Dictionary<Entity, (int homes, int jobs)>();
            foreach (var o in Scan.Objects(c, R))
            {
                if (!em.HasComponent<Game.Buildings.Building>(o) || em.HasComponent<Game.Common.Owner>(o)) continue;
                var edge = em.GetComponentData<Game.Buildings.Building>(o).m_RoadEdge; if (edge == Entity.Null) continue;
                var pf = G.PrefabOf(o);
                int h = em.HasComponent<Game.Prefabs.BuildingPropertyData>(pf) ? em.GetComponentData<Game.Prefabs.BuildingPropertyData>(pf).m_ResidentialProperties : 0;
                int j = em.HasComponent<Game.Companies.WorkProvider>(o) ? em.GetComponentData<Game.Companies.WorkProvider>(o).m_MaxWorkers : 0;
                homesOn.TryGetValue(edge, out var t); homesOn[edge] = (t.homes + h, t.jobs + j);
            }
            foreach (var e in Scan.Nets(c, R))
            {
                if (!em.HasComponent<Game.Net.Edge>(e) || Scan.NetLayer(G.PrefabOf(e)) != "road" || !em.HasComponent<Game.Net.Curve>(e)) continue;
                var ed = em.GetComponentData<Game.Net.Edge>(e);
                string prefab = G.NameOfPrefabOf(e) ?? "";
                var pfE = G.PrefabOf(e);
                float width = em.HasComponent<Game.Prefabs.NetGeometryData>(pfE) ? em.GetComponentData<Game.Prefabs.NetGeometryData>(pfE).m_DefaultWidth : 16;
                int cls = prefab.Contains("Highway") ? 3 : width >= 30 ? 2 : width > 16 ? 1 : 0;
                int lanes = prefab.Contains("Highway") ? math.max(2, (int)(width / 4)) : math.max(1, (int)((width - 6) / 3.5f));
                var flow = TrafficDoctor.GeistSeg(e);
                homesOn.TryGetValue(e, out var hj);
                s.Segs.Add(new Seg
                {
                    Id = Ids.Of(e), A = N(ed.m_Start).Id, B = N(ed.m_End).Id, Prefab = prefab, Cls = cls, Lanes = lanes,
                    Length = em.GetComponentData<Game.Net.Curve>(e).m_Length, Flow = flow?.vph ?? 0, Capacity = lanes * Roads.LaneCap(cls) / 2f,
                    SpeedRatio = flow?.speedRatio ?? 1, Oneway = prefab.Contains("Oneway"), Bridge = em.HasComponent<Game.Net.Elevation>(e),
                    Homes = hj.homes, Jobs = hj.jobs,
                });
            }
            s.Nodes = nodes.Values.ToList(); s.Reindex();
            // ---- turning flows (straight / left / right counts; the from/to legs are unknown, so they only feed volume)
            foreach (var n in nodes.Keys.Where(n => p.Nodes.Contains(Ids.Of(n)) || math.distance(N(n).X == 0 ? c : new float2((float)N(n).X, (float)N(n).Z), c) < p.Radius))
            {
                var t = TrafficDoctor.GeistTurns(n);
                if (math.csum(t) <= 0) continue;
                // ponytail: a sampled car count ~ a minute in the junction; x60 gives a rough vph without per-leg data
                foreach (var (turn, v) in new[] { ("L", t.x), ("R", t.y), ("S", t.z) }) if (v > 0) s.Movements.Add(new Movement { Node = Ids.Of(n), Turn = turn, Vph = v * 60 });
            }
            // ---- buildings at the junctions (what a roundabout / interchange would hit)
            foreach (var o in Scan.Objects(c, (float)p.Radius + 200))
            {
                if (!em.HasComponent<Game.Buildings.Building>(o) || em.HasComponent<Game.Common.Owner>(o)) continue;
                var pos = Positions.Of(o); var pf = G.PrefabOf(o);
                var lot = em.HasComponent<Game.Prefabs.BuildingData>(pf) ? em.GetComponentData<Game.Prefabs.BuildingData>(pf).m_LotSize : new int2(2, 2);
                s.Buildings.Add(new Building
                {
                    Id = Ids.Of(o), Name = G.NameOfPrefabOf(o), X = pos.x, Z = pos.z, W = lot.x * 8, D = lot.y * 8, Protected = Driver.IsProtected(o),
                    Homes = em.HasComponent<Game.Prefabs.BuildingPropertyData>(pf) ? em.GetComponentData<Game.Prefabs.BuildingPropertyData>(pf).m_ResidentialProperties : 0,
                });
            }
            // ---- services
            if (p.Kind == "service" && p.ServiceKind != null && Coverage.ServicePlanner.GeistKnows(p.ServiceKind))
            {
                s.Services = Coverage.ServicePlanner.GeistSites(p.ServiceKind, c, 6000);
                if (p.ServiceId == null) p.ServiceId = s.Services.OrderBy(x => Geo.Dist(x.X, x.Z, p.X, p.Z)).FirstOrDefault()?.Id;
                s.Demand = Coverage.ServicePlanner.GeistDemand(p.ServiceKind, c, math.max(2000, (float)p.Radius * 2));
                // ponytail: the senses count waiting requests (buildings), capacity counts vehicles / places; mixing them
                // swamps the gap, so the gap comes from demand vs capacity alone (Backlog stays 0 in game)
            }
            // ---- money, capabilities, locks, journal
            try { s.Money = G.Sys<Game.Simulation.CitySystem>().moneyAmount; } catch { }
            try { foreach (var kv in CapabilityApi.Probe().features) if (kv.Value) s.Capabilities.Add(kv.Key); } catch { }
            var names = Prefabs.Concat(Roads.Ladder).Concat(new[] { "core", "residential-high", "residential-medium", "residential-low", "commercial", "office", "industry" }.SelectMany(r => PlanPhaseGenerator.ZonesOf(r, "EU").Concat(PlanPhaseGenerator.ZonesOf(r, "NA")))).Concat(new[] { "power", "water", "sewage" }.SelectMany(Roads.Plants)).ToList();
            var plan = Plan.PlanApi.Current;
            if (plan != null) names.AddRange(plan.corridors.SelectMany(k => new[] { k.prefab, k.upgradeTo }).Where(n => n != null));
            foreach (var name in names.Distinct())
            {
                var pf = G.FindPrefab<Game.Prefabs.PrefabBase>(name, false);
                if (pf == null || G.IsLocked(pf)) s.Locked.Add(name);
            }
            try { SnapshotCity.Fill(s); } catch (Exception e) { Mod.Log.Warn("workbench snapshot (city): " + e.Message); }
            s.History = History(p);
            // a free lot without needing a road (the plant gets its own spur road): the site finder within 20 m of the point
            s.Free = (x, z, size) =>
            {
                var site = SiteFinder.Find(new float2((float)x, (float)z), (float)size, (float)size, 20, false, null, 1).FirstOrDefault();
                return site == null ? ((double, double)?)null : (site.pos.x, site.pos.z);
            };
            s.RouteProblem = (pts, w) => TrafficDoctor.GeistRouteProblem(pts.Select(q => G.Ground((float)q.x, (float)q.z)).ToList(), (float)w);
            return s;
        }

        /// <summary>The Traffic mod keeps custom lane settings at this node (a rebuild there resets them).</summary>
        static bool LaneSettings(Entity n) { try { return Adapters.Adapters.Traffic.Readable && Adapters.TrafficAdapter.IsModified(n); } catch { return false; } }

        // every prefab a generator may propose; checked once per call
        static readonly string[] Prefabs =
        {
            "Small Road", "Medium Road", "Large Road", "Small Road Oneway", "Medium Road Oneway", "Large Road Oneway", "Highway Oneway - 1 lane",
            "RoundaboutsNode", "Double Tram Track", "Small Water Pipe", "Small Sewage Pipe", "Low-voltage Line", "High-voltage Line",
            "TransformerStation01", "CargoTrainTerminal01", "CargoHarbor01", "EU_BusStop01", "Bus Line",
        };

        /// <summary>Journal entries near the issue as "tried before" history (thread E's journal; the stub returns samples).</summary>
        static List<HistoryEntry> History(Problem p)
        {
            var res = new List<HistoryEntry>();
            var fromLab = new HashSet<string>();
            // the lab's own records first: they carry the executed candidate, so "the same thing" compares steps and args;
            // a try that measured nothing (apply failed, no effect rows) counts as "failed"
            try
            {
                foreach (var r in Lab.LabStore.All())
                {
                    var e = r.exp; if (e?.candidate == null || !C.ExperimentStatus.IsFinal(e.status) || e.measureArea?.center == null) continue;
                    bool measured = (e.result?.effect?.Count ?? 0) > 0;
                    DateTime.TryParse(e.updated ?? e.created, out var t);
                    res.Add(new HistoryEntry { Id = e.id, Signature = e.candidate.generator + ":" + e.candidate.title, Result = e.status == C.ExperimentStatus.Kept ? "kept" : measured ? "rolled-back" : "failed",
                        X = e.measureArea.center.x, Z = e.measureArea.center.z, Time = t, Candidate = e.candidate });
                    fromLab.Add(e.id);
                }
            }
            catch (Exception e) { Mod.Log.Warn("workbench history (lab): " + e.Message); }
            try
            {
                var route = Router.Find("GET", "/geist/journal"); if (route == null || route.IsJob) return res;
                var req = new ApiRequest("GET", "/geist/journal", $"x={p.X:0}&z={p.Z:0}&radius={math.max(300, (float)p.Radius):0}&kind=experiment&limit=200", null);
                var page = Newtonsoft.Json.Linq.JToken.FromObject(route.Method.Invoke(route.Target, new object[] { req }), Newtonsoft.Json.JsonSerializer.Create(ApiResponse.Settings)).ToObject<C.JournalPage>();
                foreach (var j in page.entries ?? new List<C.JournalEntry>())
                {
                    if (j.at == null || j.action == null || j.refs?.experiment != null && fromLab.Contains(j.refs.experiment)) continue;   // the lab record says it better
                    DateTime.TryParse(j.time, out var t);
                    res.Add(new HistoryEntry { Id = j.id, Signature = (j.action.generator ?? "") + ":" + j.title, Result = j.result?.outcome ?? "pending", X = j.at.x, Z = j.at.z, Time = t });
                }
            }
            catch (Exception e) { Mod.Log.Warn("workbench history: " + e.Message); }
            return res;
        }
    }
}
