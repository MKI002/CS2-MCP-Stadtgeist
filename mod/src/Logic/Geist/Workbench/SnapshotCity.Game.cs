using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Query;
using Game.Zones;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Geist.Workbench
{
    /// <summary>The non-traffic parts of a snapshot: zone blocks, labor, utility gaps, unused stops, taxes, wind.</summary>
    public static class SnapshotCity
    {
        public static void Fill(Snapshot s)
        {
            var p = s.Problem; var c = new float2((float)p.X, (float)p.Z);
            float R = math.max(1500, (float)p.Radius * 3);
            try { var w = Query.Environment.AverageWind(c, 1000); if (math.lengthsq(w) > 0) { var n = math.normalize(w); s.WindX = n.x; s.WindZ = n.y; } } catch { }
            if (p.Kind == "jobs" || p.Kind == "nuisance" || p.Kind == "utilities" || p.Kind == "inputs") Zones(s, c, p.Kind == "jobs" ? math.max(R, 6000) : R);
            if (p.Kind == "jobs") Labor(s);
            if (p.Kind == "utilities") Utilities(s, c);
            if (p.Kind == "transit") Stops(s, c, math.max(800, (float)p.Radius));
            if (p.Kind == "nuisance") Plume(s);
            if (p.Kind == "inputs") Inputs(s, c);
            if (p.Kind == "growth") Growth(s);
            if (p.Kind == "growth" || p.Kind == "utilities") Land(s);
        }

        static string TypeOf(string zone) => zone == null ? null : zone.Contains("Residential") ? "residential" : zone.Contains("Commercial") ? "commercial" : zone.Contains("Office") ? "office" : zone.Contains("Industrial") ? "industry" : null;

        static void Zones(Snapshot s, float2 c, float R)
        {
            var em = G.EM; var zs = G.Sys<Game.Prefabs.ZoneSystem>();
            foreach (var be in Scan.ZoneBlocks(c, R))
            {
                if (!em.HasBuffer<Cell>(be)) continue;
                var blk = em.GetComponentData<Block>(be); var cells = em.GetBuffer<Cell>(be, true);
                var count = new Dictionary<string, (int all, int empty)>();
                for (int i = 0; i < cells.Length; i++)
                {
                    var cell = cells[i];
                    if ((cell.m_State & CellFlags.Visible) == 0 || cell.m_Zone.m_Index == 0) continue;
                    var t = TypeOf(G.PrefabName(zs.GetPrefab(cell.m_Zone))); if (t == null) continue;
                    count.TryGetValue(t, out var v); count[t] = (v.all + 1, v.empty + ((cell.m_State & CellFlags.Occupied) == 0 ? 1 : 0));
                }
                foreach (var kv in count)
                    // ponytail: homes / jobs per occupied cell are rough averages; good enough to rank blocks
                    s.Zones.Add(new ZoneBlock
                    {
                        Id = Ids.Of(be) + ":" + kv.Key, Type = kv.Key, X = blk.m_Position.x, Z = blk.m_Position.z, Cells = kv.Value.all, Empty = kv.Value.empty,
                        Homes = kv.Key == "residential" ? (kv.Value.all - kv.Value.empty) * 2 : 0, Jobs = (int)((kv.Value.all - kv.Value.empty) * Zone.JobsPerCell(kv.Key)),
                    });
            }
        }

        static void Labor(Snapshot s)
        {
            var hh = G.Sys<Game.Simulation.CountHouseholdDataSystem>(); var wp = G.Sys<Game.Simulation.CountWorkplacesSystem>();
            s.Labor = new Labor { Workers = hh.WorkableCitizenCount, Jobs = wp.GetTotalWorkplaces().TotalCount, FreeJobs = wp.GetFreeWorkplaces().TotalCount, Unemployment = hh.UnemploymentRate / 100.0 };
            foreach (var area in new[] { "Residential", "Commercial", "Industrial", "Office" })
                try { s.Taxes[area] = G.Sys<Game.Simulation.TaxSystem>().GetTaxRate((Game.Simulation.TaxAreaType)Enum.Parse(typeof(Game.Simulation.TaxAreaType), area)); } catch { }
            // free road frontage: local roads with nothing on them are what the jobs generator zones
        }

        static void Utilities(Snapshot s, float2 c)
        {
            var p = s.Problem; string k = (p.Area ?? "") + " " + p.Id;
            var kinds = new[] { "water", "sewage", "power" }.Where(x => k.Contains(x)).ToList(); if (kinds.Count == 0) kinds = new List<string> { "water", "sewage", "power" };
            int buildings = (int)math.max(1, p.Severity);
            float surplus(string kind)
            {
                try
                {
                    if (kind == "power") { var el = G.Sys<Game.Simulation.ElectricityStatisticsSystem>(); return el.production - el.consumption; }
                    var wa = G.Sys<Game.Simulation.WaterStatisticsSystem>();
                    return kind == "water" ? wa.freshCapacity - wa.freshConsumption : wa.sewageCapacity - wa.sewageConsumption;
                }
                catch { return 1; }
            }
            foreach (var kind in kinds)
            {
                string layer = kind == "power" ? "power-line" : kind + "-pipe";
                var net = Scan.Nets(c, 5000, nodes: true).Where(e => G.EM.HasComponent<Game.Net.Node>(e) && (Scan.NetLayer(G.PrefabOf(e)) ?? "").StartsWith(layer))
                    .Select(e => G.EM.GetComponentData<Game.Net.Node>(e).m_Position).Where(q => math.distance(q.xz, c) > p.Radius).OrderBy(q => math.distance(q.xz, c)).FirstOrDefault();
                // empty land: no network yet -> NaN, the generator offers an own plant instead of a line
                bool none = net.Equals(float3.zero);
                s.Utilities.Add(new UtilityGap { Kind = kind, Buildings = buildings, X = p.X, Z = p.Z, NetX = none ? double.NaN : net.x, NetZ = none ? double.NaN : net.z, Surplus = none ? 0 : surplus(kind) });
            }
        }

        static void Stops(Snapshot s, float2 c, float R)
        {
            var em = G.EM;
            var q = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Game.Routes.TransportStop>(), ComponentType.ReadOnly<Game.Objects.Transform>() }, None = new[] { ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<Game.Common.Deleted>() } });
            using (var arr = q.ToEntityArray(Allocator.Temp))
                foreach (var e in arr)
                {
                    var pos = em.GetComponentData<Game.Objects.Transform>(e).m_Position;
                    if (math.distance(pos.xz, c) > R || em.HasComponent<Game.Objects.OutsideConnection>(e)) continue;
                    bool used = em.HasBuffer<Game.Routes.ConnectedRoute>(e) && em.GetBuffer<Game.Routes.ConnectedRoute>(e, true).Length > 0;
                    s.Stops.Add(new Stop { Id = Ids.Of(e), X = pos.x, Z = pos.z, Line = used ? "line" : null, Prefab = G.NameOfPrefabOf(e) ?? "Bus Stop" });
                }
            // a depot decides whether a new bus line can run
            var dq = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Buildings.TransportDepot>(), ComponentType.Exclude<Game.Common.Deleted>());
            using (var arr = dq.ToEntityArray(Allocator.Temp))
                foreach (var e in arr)
                    if (em.GetComponentData<Game.Prefabs.TransportDepotData>(G.PrefabOf(e)).m_TransportType == Game.Prefabs.TransportType.Bus) { s.Services.Add(new ServiceSite { Id = Ids.Of(e), Kind = "bus depot" }); break; }
        }

        /// <summary>For growth: thread E's plan, the population, which corridors are on the map already (80 % of their length
        /// has a road / highway within 20 m) and which utilities the city already produces.</summary>
        static void Growth(Snapshot s)
        {
            s.Plan = Plan.PlanApi.Current;
            s.Population = Plan.MapSampler.Population();
            try
            {
                var el = G.Sys<Game.Simulation.ElectricityStatisticsSystem>(); var wa = G.Sys<Game.Simulation.WaterStatisticsSystem>();
                if (el.production > 0) s.Supplied.Add("power");
                if (wa.freshCapacity > 0) s.Supplied.Add("water");
                if (wa.sewageCapacity > 0) s.Supplied.Add("sewage");
            }
            catch { }
            Access(s);
            if (s.Plan == null) return;
            foreach (var k in s.Plan.corridors.Where(k => k.points.Count >= 2 && k.kind != "rail" && k.kind != "transit"))
            {
                int all = 0, hit = 0;
                for (int i = 0; i + 1 < k.points.Count; i++)
                {
                    var a = new float2(k.points[i].x, k.points[i].z); var b = new float2(k.points[i + 1].x, k.points[i + 1].z);
                    float len = math.distance(a, b);
                    for (float d = 0; d <= len; d += 50)
                    {
                        var q = math.lerp(a, b, len > 0 ? d / len : 0); all++;
                        if (Scan.Nets(q, 20).Any(e => G.EM.HasComponent<Game.Net.Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == "road")) hit++;
                    }
                }
                if (all > 0 && hit >= 0.8 * all) s.PlanBuilt.Add(k.id);
            }
        }

        /// <summary>Where a city road can join the outside: ends of non-highway roads (a map's starter road) and the
        /// nodes where only one-lane highway ramps meet (a ramp terminus waiting for a road). Within 8 km of the plan centre.</summary>
        static void Access(Snapshot s)
        {
            var em = G.EM; var c = s.Plan?.basis?.center; var cc = c != null ? new float2(c.x, c.z) : new float2((float)s.Problem.X, (float)s.Problem.Z);
            var nodes = new Dictionary<Entity, List<string>>();
            foreach (var e in Scan.Nets(cc, 8000))
            {
                if (!em.HasComponent<Game.Net.Edge>(e) || Scan.NetLayer(G.PrefabOf(e)) != "road") continue;
                var pf = G.NameOfPrefabOf(e) ?? ""; var ed = em.GetComponentData<Game.Net.Edge>(e);
                if (!pf.Contains("Highway")) s.LocalRoads = true;
                foreach (var n in new[] { ed.m_Start, ed.m_End }) { if (!nodes.TryGetValue(n, out var l)) nodes[n] = l = new List<string>(); l.Add(pf); }
            }
            var ends = new List<Node>(); var ramps = new List<Node>();
            foreach (var kv in nodes)
            {
                bool starterEnd = kv.Value.Count == 1 && !kv.Value[0].Contains("Highway");
                bool rampEnd = kv.Value.All(p => p == "Highway Oneway - 1 lane") && kv.Value.Count != 2;   // 2 = the middle of a ramp
                if (!starterEnd && !rampEnd) continue;
                var pos = em.GetComponentData<Game.Net.Node>(kv.Key).m_Position;
                if (Senses.SenseUtil.IsOutside(kv.Key)) continue;
                (starterEnd ? ends : ramps).Add(new Node { Id = Ids.Of(kv.Key), X = pos.x, Z = pos.z });
            }
            // an existing local road end (a map's starter stub) is where a city road starts; ramp ends only when there is none
            s.OutsideAccess = ends.Count > 0 ? ends : ramps;
        }

        /// <summary>For placing plants on empty land: owned tiles, the theme, shore points and clean-groundwater spots on
        /// owned land (50 m raster, capped), and the construction cost of the plants.</summary>
        static void Land(Snapshot s)
        {
            if (s.Owned.Count == 0) Tiles(s);
            try
            {
                var th = G.Sys<Game.City.CityConfigurationSystem>().defaultTheme;
                var name = th == Entity.Null ? "" : G.PrefabName(th) ?? "";
                s.Theme = name.Contains("North") || name.StartsWith("NA") ? "NA" : "EU";
            }
            catch { }
            // groundwater from the game's groundwater map on a 16 m raster: a pump's whole 48 m lot must stand on water
            // (centre >= 20 %, the lot corners >= 15 %) that is clean; the best spots first
            var gw = new List<(double x, double z, float lv)>();
            foreach (var r in s.Owned)
                for (double x = r.X0 + 24; x < r.X1 - 24; x += 16)
                    for (double z = r.Z0 + 24; z < r.Z1 - 24; z += 16)
                    {
                        float fx = (float)x, fz = (float)z;
                        if (G.WaterDepth(fx, fz) > 0.1f) continue;
                        // the same rule /build/place checks (SiteNeeds): real groundwater under the whole lot, clean, okay or better
                        double lv = Actions.SiteNeeds.GroundwaterLotScore(fx, fz, 48);
                        if (lv < Actions.SiteNeeds.GroundwaterGood) continue;
                        gw.Add((x, z, (float)lv));
                    }
            foreach (var g in gw.OrderByDescending(g => g.lv).Take(200)) s.CleanGround.Add(new Node { Id = $"gw:{g.x:0},{g.z:0}:{g.lv:0.00}", X = g.x, Z = g.z });
            // the water's edge exactly as /build/shore-pump finds it (WorldApi.ShorePoints on owned land), one point per 50 m
            foreach (var r in s.Owned)
            {
                var c = new float2((float)(r.X0 + r.X1) / 2, (float)(r.Z0 + r.Z1) / 2);
                foreach (var sp in Query.WorldApi.ShorePoints(c, (float)Math.Max(r.X1 - r.X0, r.Z1 - r.Z0) * 0.75f, 8f))
                {
                    if (s.Shore.Count >= 400 || !Query.Resources.IsOwned(sp.p.x, sp.p.y) || s.Shore.Any(n => Geo.Dist(n.X, n.Z, sp.p.x, sp.p.y) < 50)) continue;
                    s.Shore.Add(new Node { Id = $"shore:{sp.p.x:0},{sp.p.y:0}", X = sp.p.x, Z = sp.p.y });
                }
            }
            foreach (var kind in new[] { "power", "water", "sewage" })
                foreach (var name in Roads.Plants(kind).Concat(new[] { "GroundwaterPumpingStation01" }))
                {
                    var pf = G.FindPrefab<Game.Prefabs.PrefabBase>(name, false); if (pf == null) continue;
                    var e = G.EntityOf(pf);
                    if (G.EM.HasComponent<Game.Prefabs.PlaceableObjectData>(e)) s.PrefabCost[name] = G.EM.GetComponentData<Game.Prefabs.PlaceableObjectData>(e).m_ConstructionCost;
                }
        }

        /// <summary>Owned map tiles as rectangles (bounds of each tile), for the owned-land check of every step.</summary>
        static void Tiles(Snapshot s)
        {
            var em = G.EM;
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Areas.MapTile>(), ComponentType.ReadOnly<Game.Areas.Node>());
            using (var arr = q.ToEntityArray(Allocator.Temp))
                foreach (var e in arr)
                {
                    if (em.HasComponent<Game.Common.Native>(e)) continue;   // native = not bought
                    var nodes = em.GetBuffer<Game.Areas.Node>(e);
                    float2 mn = new float2(float.MaxValue), mx = new float2(float.MinValue);
                    for (int i = 0; i < nodes.Length; i++) { mn = math.min(mn, nodes[i].m_Position.xz); mx = math.max(mx, nodes[i].m_Position.xz); }
                    s.Owned.Add(new Rect { X0 = mn.x, Z0 = mn.y, X1 = mx.x, Z1 = mx.y });
                }
        }

        /// <summary>The board says "no inputs" but not which goods: one shortage at the issue, with what the city has for
        /// freight (outside rail / sea, a cargo terminal nearby). The resource itself stays unknown until B names it.</summary>
        static void Inputs(Snapshot s, float2 c)
        {
            var em = G.EM; var p = s.Problem;
            var sh = new Shortage { Resource = "the missing goods", X = p.X, Z = p.Z, Buildings = (int)math.max(1, p.Severity) };
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Objects.OutsideConnection>(), ComponentType.Exclude<Game.Common.Deleted>());
            using (var arr = q.ToEntityArray(Allocator.Temp))
                foreach (var e in arr)
                {
                    var pf = G.PrefabOf(e); if (!em.HasComponent<Game.Prefabs.OutsideConnectionData>(pf)) continue;
                    var t = em.GetComponentData<Game.Prefabs.OutsideConnectionData>(pf).m_Type;
                    if ((t & Game.Prefabs.OutsideConnectionTransferType.Train) != 0) sh.OutsideRail = true;
                    if ((t & Game.Prefabs.OutsideConnectionTransferType.Ship) != 0) sh.OutsideShip = true;
                }
            sh.CargoTerminal = Scan.Objects(c, 1500).Any(o => em.HasComponent<Game.Buildings.Building>(o) && (G.NameOfPrefabOf(o) ?? "").Contains("Cargo"));
            s.Shortages.Add(sh);
        }

        /// <summary>Residential blocks within 700 m downwind (or 200 m any way) of an industry block are in its smoke / noise.</summary>
        static void Plume(Snapshot s)
        {
            var ind = s.Zones.Where(z => z.Type == "industry").ToList();
            foreach (var z in s.Zones.Where(z => z.Type == "residential"))
                foreach (var i in ind)
                {
                    double dx = z.X - i.X, dz = z.Z - i.Z, d = Math.Sqrt(dx * dx + dz * dz), along = dx * s.WindX + dz * s.WindZ, side = Math.Abs(dx * s.WindZ - dz * s.WindX);
                    if (along > 0 && along < 700 && side < 200) z.InPlume = true;
                    if (d < 200) z.Noise = Math.Max(z.Noise, 1 - d / 250);
                }
        }
    }
}
