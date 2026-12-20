using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Colossal.Collections;
using Colossal.Mathematics;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Game.Zones;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Query
{
    /// <summary>Spatial queries: what is where (buildings, every network layer incl. power lines/pipes, zones, areas).
    /// Implemented with plain EntityQueries (no native quadtree walking) so a query can never corrupt game memory.</summary>
    public static class Scan
    {
        static World s_World; static EntityQuery s_Objects, s_Trees, s_Edges, s_Nodes, s_Blocks, s_Areas;
        static void EnsureQueries()
        {
            if (s_World == G.World && s_World != null) return;
            s_World = G.World; var em = G.EM;
            s_Objects = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Game.Objects.Object>(), ComponentType.ReadOnly<Game.Objects.Static>(), ComponentType.ReadOnly<Game.Objects.Transform>() }, None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Game.Objects.Tree>() } });
            s_Trees = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Game.Objects.Tree>(), ComponentType.ReadOnly<Game.Objects.Transform>() }, None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() } });
            s_Edges = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>() }, None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() } });
            s_Nodes = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Game.Net.Node>() }, None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() } });
            s_Blocks = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Block>(), ComponentType.ReadOnly<Cell>() }, None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() } });
            s_Areas = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Area>(), ComponentType.ReadOnly<Game.Areas.Node>() }, None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() } });
        }
        static bool InBox(float2 p, float2 c, float r) => math.abs(p.x - c.x) <= r && math.abs(p.y - c.y) <= r;
        static bool Overlaps(Bounds2 b, float2 c, float r) => b.min.x <= c.x + r && b.max.x >= c.x - r && b.min.y <= c.y + r && b.max.y >= c.y - r;

        /// <summary>Static objects (buildings, utility objects, props...) - not trees - whose position is in the square.</summary>
        public static List<Entity> Objects(float2 c, float r)
        {
            EnsureQueries();
            var res = new List<Entity>();
            using (var es = s_Objects.ToEntityArray(Allocator.TempJob))
            using (var ts = s_Objects.ToComponentDataArray<Game.Objects.Transform>(Allocator.TempJob))
                for (int i = 0; i < es.Length; i++) if (InBox(ts[i].m_Position.xz, c, r + 40)) res.Add(es[i]);
            return res;
        }

        public static List<Entity> Trees(float2 c, float r)
        {
            EnsureQueries(); var res = new List<Entity>();
            using (var es = s_Trees.ToEntityArray(Allocator.TempJob))
            using (var ts = s_Trees.ToComponentDataArray<Game.Objects.Transform>(Allocator.TempJob))
                for (int i = 0; i < es.Length; i++) if (InBox(ts[i].m_Position.xz, c, r)) res.Add(es[i]);
            return res;
        }

        /// <summary>What already stands at points around c, for placing a small object (tree, prop) of the given clearance:
        /// a road/path/track (not pipes or cables underground/overhead), a building, a lot, another tree or prop.
        /// Returns a test: null = free, else what is there (playtest: a tree on a tree, a tree on the street).</summary>
        public static Func<float2, string> Occupancy(float2 c, float r, float clear)
        {
            var em = G.EM;
            var nets = Nets(c, r + 20).Where(e => em.HasComponent<Edge>(e) && NetLayer(G.PrefabOf(e)) is string ly && !ly.Contains("pipe") && !ly.StartsWith("power"))
                .Select(e => (e, hw: em.HasComponent<NetGeometryData>(G.PrefabOf(e)) ? em.GetComponentData<NetGeometryData>(G.PrefabOf(e)).m_DefaultWidth / 2 : 4f)).ToList();
            float Rad(Entity e)
            {
                var pf = G.PrefabOf(e); if (!em.HasComponent<ObjectGeometryData>(pf)) return 1f;
                var b = em.GetComponentData<ObjectGeometryData>(pf).m_Bounds;
                return math.max(math.max(math.abs(b.min.x), b.max.x), math.max(math.abs(b.min.z), b.max.z));
            }
            var things = Objects(c, r + 10).Where(e => !em.HasComponent<Building>(e)).Concat(Trees(c, r + 10))
                .Select(e => (e, p: em.GetComponentData<Game.Objects.Transform>(e).m_Position.xz, rad: math.min(Rad(e), 6f))).ToList();
            return q =>
            {
                foreach (var (e, hw) in nets) if (DistanceToCurve(e, q) < hw + clear) return $"{G.NameOfPrefabOf(e)} {Ids.Of(e)}";
                var b = BuildingAt(q, clear * 0.5f); if (b != Entity.Null) return $"{G.NameOfPrefabOf(b)} {Ids.Of(b)}";
                var lot = PlacedAt(q, 0f); if (lot != Entity.Null) return $"the lot of {G.NameOfPrefabOf(lot)} {Ids.Of(lot)}";
                foreach (var (e, p, rad) in things) if (math.distance(p, q) < clear + rad * 0.5f) return $"{G.NameOfPrefabOf(e)} {Ids.Of(e)}";
                return null;
            };
        }

        public static int CountTrees(float2 c, float r)
        {
            EnsureQueries(); int n = 0;
            using (var ts = s_Trees.ToComponentDataArray<Game.Objects.Transform>(Allocator.TempJob))
                for (int i = 0; i < ts.Length; i++) if (InBox(ts[i].m_Position.xz, c, r)) n++;
            return n;
        }

        /// <summary>Network segments (edges) touching the square, plus nodes in it.</summary>
        public static List<Entity> Nets(float2 c, float r, bool nodes = false)
        {
            EnsureQueries();
            var res = new List<Entity>();
            using (var es = s_Edges.ToEntityArray(Allocator.TempJob))
            using (var cs = s_Edges.ToComponentDataArray<Curve>(Allocator.TempJob))
                for (int i = 0; i < es.Length; i++)
                {
                    var bz = cs[i].m_Bezier;
                    var b = new Bounds2(math.min(math.min(bz.a.xz, bz.b.xz), math.min(bz.c.xz, bz.d.xz)), math.max(math.max(bz.a.xz, bz.b.xz), math.max(bz.c.xz, bz.d.xz)));
                    if (Overlaps(b, c, r + 20)) res.Add(es[i]);
                }
            if (nodes)
                using (var es = s_Nodes.ToEntityArray(Allocator.TempJob))
                using (var ns = s_Nodes.ToComponentDataArray<Game.Net.Node>(Allocator.TempJob))
                    for (int i = 0; i < es.Length; i++) if (InBox(ns[i].m_Position.xz, c, r)) res.Add(es[i]);
            return res;
        }

        public static List<Entity> ZoneBlocks(float2 c, float r)
        {
            EnsureQueries();
            var res = new List<Entity>();
            using (var es = s_Blocks.ToEntityArray(Allocator.TempJob))
            using (var bs = s_Blocks.ToComponentDataArray<Block>(Allocator.TempJob))
                for (int i = 0; i < es.Length; i++)
                {
                    var bl = bs[i]; float ext = math.max(bl.m_Size.x, bl.m_Size.y) * 8f + 8f;
                    if (InBox(bl.m_Position.xz, c, r + ext)) res.Add(es[i]);
                }
            return res;
        }

        public static List<Entity> Areas(float2 c, float r)
        {
            EnsureQueries();
            var res = new List<Entity>(); var em = G.EM;
            using (var es = s_Areas.ToEntityArray(Allocator.TempJob))
                for (int i = 0; i < es.Length; i++)
                {
                    var nodes = em.GetBuffer<Game.Areas.Node>(es[i], true);
                    if (nodes.Length == 0) continue;
                    float2 mn = nodes[0].m_Position.xz, mx = mn;
                    for (int k = 1; k < nodes.Length; k++) { mn = math.min(mn, nodes[k].m_Position.xz); mx = math.max(mx, nodes[k].m_Position.xz); }
                    if (Overlaps(new Bounds2(mn, mx), c, r)) res.Add(es[i]);
                }
            return res;
        }

        /// <summary>Where a network of the given prefab can attach to a building: its sub-net nodes on a compatible
        /// layer (e.g. the single high-voltage dot of a transformer, a pump's pipe stub). Loose ends first.</summary>
        public static List<(float3 pos, Entity node, int degree)> ConnectionPoints(Entity building, Entity netPrefab)
        {
            var em = G.EM; var res = new List<(float3, Entity, int)>();
            if (!em.HasComponent<NetData>(netPrefab)) return res;
            var target = em.GetComponentData<NetData>(netPrefab);
            var seen = new HashSet<Entity>();
            void AddNode(Entity n)
            {
                if (n == Entity.Null || !seen.Add(n) || !em.Exists(n) || !em.HasComponent<Game.Net.Node>(n)) return;
                var pf = G.PrefabOf(n);
                if (!em.HasComponent<NetData>(pf) || !NetUtils.CanConnect(em.GetComponentData<NetData>(pf), target)) return;
                int deg = em.HasBuffer<ConnectedEdge>(n) ? em.GetBuffer<ConnectedEdge>(n, true).Length : 0;
                res.Add((em.GetComponentData<Game.Net.Node>(n).m_Position, n, deg));
            }
            void Visit(Entity owner, int depth)
            {
                if (depth > 2) return;
                if (em.HasBuffer<Game.Net.SubNet>(owner))
                    foreach (var sn in em.GetBuffer<Game.Net.SubNet>(owner, true))
                    {
                        var e = sn.m_SubNet; if (!em.Exists(e)) continue;
                        if (em.HasComponent<Game.Net.Node>(e)) AddNode(e);
                        else if (em.HasComponent<Edge>(e)) { var ed = em.GetComponentData<Edge>(e); AddNode(ed.m_Start); AddNode(ed.m_End); }
                    }
                if (em.HasBuffer<Game.Buildings.InstalledUpgrade>(owner))
                    foreach (var u in em.GetBuffer<Game.Buildings.InstalledUpgrade>(owner, true)) Visit(u.m_Upgrade, depth + 1);
            }
            Visit(building, 0);
            return res.OrderBy(x => x.Item3).ToList();
        }

        /// <summary>The building whose footprint contains this point (or is within slack meters of it).</summary>
        public static Entity BuildingAt(float2 p, float slack = 4f)
        {
            var em = G.EM; Entity best = Entity.Null; float bestD = float.MaxValue;
            foreach (var e in Objects(p, 80))
            {
                if (!em.HasComponent<Building>(e)) continue;
                var tr = em.GetComponentData<Game.Objects.Transform>(e);
                var pf = G.PrefabOf(e);
                if (!em.HasComponent<ObjectGeometryData>(pf)) continue;
                var b = em.GetComponentData<ObjectGeometryData>(pf).m_Bounds;
                // point in the building's local frame
                var local = math.mul(math.inverse(tr.m_Rotation), new float3(p.x, tr.m_Position.y, p.y) - tr.m_Position);
                float dx = math.max(0, math.max(b.min.x - local.x, local.x - b.max.x)), dz = math.max(0, math.max(b.min.z - local.z, local.z - b.max.z));
                float d = math.sqrt(dx * dx + dz * dz);
                if (d <= slack && d < bestD) { bestD = d; best = e; }
            }
            return best;
        }

        /// <summary>A placed (not growable) building whose footprint or lot (landfill/storage area, farm field, pit) covers p,
        /// or Null. Roads and supports must keep off both (playtest: streets planned through the garbage depot).</summary>
        public static Entity PlacedAt(float2 p, float slack = 2f)
        {
            var em = G.EM;
            var b = BuildingAt(p, slack);
            if (b != Entity.Null && !em.HasComponent<SpawnableBuildingData>(G.PrefabOf(b))) return b;
            foreach (var a in Areas(p, 1f))
            {
                if (!em.HasComponent<Game.Areas.Lot>(a) || !em.HasComponent<Owner>(a)) continue;
                var nodes = em.GetBuffer<Game.Areas.Node>(a, true); bool inside = false;
                for (int i = 0, j = nodes.Length - 1; i < nodes.Length; j = i++)
                {
                    float2 u = nodes[i].m_Position.xz, v = nodes[j].m_Position.xz;
                    if ((u.y > p.y) != (v.y > p.y) && p.x < (v.x - u.x) * (p.y - u.y) / (v.y - u.y) + u.x) inside = !inside;
                }
                if (!inside) continue;
                var owner = em.GetComponentData<Owner>(a).m_Owner;
                if (em.HasComponent<Game.Objects.Attached>(owner) && !em.HasComponent<Building>(owner)) owner = em.GetComponentData<Game.Objects.Attached>(owner).m_Parent;
                return owner;
            }
            return Entity.Null;
        }

        // ---- descriptions --------------------------------------------------------------------------------
        public static string NetLayer(Entity prefab)
        {
            var em = G.EM;
            if (prefab == Entity.Null || !em.HasComponent<NetData>(prefab)) return "net";
            var l = em.GetComponentData<NetData>(prefab).m_RequiredLayers;
            if ((l & Layer.Road) != 0) return "road";
            if ((l & Layer.PowerlineHigh) != 0) return "power-line-high";
            if ((l & Layer.PowerlineLow) != 0) return "power-line-low";
            if ((l & Layer.WaterPipe) != 0) return "water-pipe";
            if ((l & Layer.SewagePipe) != 0) return "sewage-pipe";
            if ((l & Layer.StormwaterPipe) != 0) return "stormwater-pipe";
            if ((l & Layer.TrainTrack) != 0) return "train-track";
            if ((l & Layer.TramTrack) != 0) return "tram-track";
            if ((l & Layer.SubwayTrack) != 0) return "subway-track";
            if ((l & (Layer.Pathway | Layer.MarkerPathway)) != 0) return "path";
            if ((l & Layer.Waterway) != 0) return "waterway";
            if ((l & (Layer.Taxiway | Layer.MarkerTaxiway)) != 0) return "taxiway";
            if ((l & (Layer.Fence | Layer.NetFence)) != 0) return "fence";
            return "net";
        }

        public static string BuildingKind(Entity e)
        {
            var em = G.EM;
            if (em.HasComponent<ResidentialProperty>(e)) return "residential";
            if (em.HasComponent<CommercialProperty>(e)) return "commercial";
            if (em.HasComponent<OfficeProperty>(e)) return "office";
            if (em.HasComponent<IndustrialProperty>(e)) return em.HasComponent<ExtractorProperty>(e) ? "extractor" : "industrial";
            if (em.HasComponent<Game.Buildings.School>(e)) return "school";
            if (em.HasComponent<Game.Buildings.Hospital>(e)) return "healthcare";
            if (em.HasComponent<Game.Buildings.DeathcareFacility>(e)) return "deathcare";
            if (em.HasComponent<Game.Buildings.PoliceStation>(e) || em.HasComponent<Game.Buildings.Prison>(e)) return "police";
            if (em.HasComponent<Game.Buildings.FireStation>(e)) return "fire";
            if (em.HasComponent<Game.Buildings.ElectricityProducer>(e) || em.HasComponent<Game.Buildings.Transformer>(e) || em.HasComponent<Game.Buildings.Battery>(e)) return "power";
            if (em.HasComponent<Game.Buildings.WaterPumpingStation>(e) || em.HasComponent<Game.Buildings.SewageOutlet>(e) || em.HasComponent<Game.Buildings.WaterTower>(e)) return "water";
            if (em.HasComponent<Game.Buildings.GarbageFacility>(e)) return "garbage";
            if (em.HasComponent<Game.Buildings.Park>(e)) return "park";
            if (em.HasComponent<Game.Buildings.PostFacility>(e)) return "post";
            if (em.HasComponent<Game.Buildings.TelecomFacility>(e)) return "telecom";
            if (em.HasComponent<Game.Buildings.TransportDepot>(e) || em.HasComponent<Game.Buildings.TransportStation>(e)) return "transport";
            if (em.HasComponent<Game.Buildings.AdminBuilding>(e) || em.HasComponent<Game.Buildings.WelfareOffice>(e)) return "admin";
            if (em.HasComponent<Game.Buildings.ResearchFacility>(e)) return "research";
            if (em.HasComponent<Game.Buildings.ServiceUpgrade>(e)) return "service-upgrade";
            if (em.HasComponent<Building>(e)) return "building";
            if (em.HasComponent<Game.Objects.Tree>(e)) return "tree";
            if (em.HasComponent<Game.Objects.NetObject>(e)) return "street-object";
            if (em.HasComponent<Game.Objects.UtilityObject>(e)) return "utility-object";
            return "prop";
        }

        public static object DescribeObject(Entity e, bool detail = false)
        {
            var em = G.EM;
            var pf = G.PrefabOf(e);
            var tr = em.GetComponentData<Game.Objects.Transform>(e);
            float yaw = math.degrees(math.atan2(math.mul(tr.m_Rotation, new float3(0, 0, 1)).x, math.mul(tr.m_Rotation, new float3(0, 0, 1)).z));
            float2? size = null; int2? lot = null;
            if (em.HasComponent<ObjectGeometryData>(pf)) { var g = em.GetComponentData<ObjectGeometryData>(pf); size = new float2(g.m_Size.x, g.m_Size.z); }
            if (em.HasComponent<BuildingData>(pf)) lot = em.GetComponentData<BuildingData>(pf).m_LotSize;
            string state = null;
            if (em.HasComponent<Abandoned>(e)) state = "abandoned";
            else if (em.HasComponent<Condemned>(e)) state = "condemned";
            else if (em.HasComponent<Game.Common.Destroyed>(e)) state = "destroyed";
            return new
            {
                id = Ids.Of(e), prefab = G.PrefabName(pf), kind = BuildingKind(e), position = tr.m_Position, facingDeg = Math.Round(yaw),
                lotCells = lot, sizeMeters = size, state,
                level = detail && em.HasComponent<BuildingPropertyData>(pf) ? (int?)null : null,
            };
        }

        public static object DescribeNet(Entity e)
        {
            var em = G.EM;
            var pf = G.PrefabOf(e);
            if (em.HasComponent<Edge>(e))
            {
                var c = em.GetComponentData<Curve>(e);
                float width = em.HasComponent<NetGeometryData>(pf) ? em.GetComponentData<NetGeometryData>(pf).m_DefaultWidth : 0;
                float2? elev = em.HasComponent<Game.Net.Elevation>(e) ? em.GetComponentData<Game.Net.Elevation>(e).m_Elevation : (float2?)null;
                var edge = em.GetComponentData<Edge>(e);
                return new
                {
                    id = Ids.Of(e), type = "segment", prefab = G.PrefabName(pf), layer = NetLayer(pf), start = c.m_Bezier.a, end = c.m_Bezier.d,
                    middle = MathUtils.Position(c.m_Bezier, 0.5f), length = Math.Round(c.m_Length, 1), width, elevation = elev,
                    startNode = Ids.Of(edge.m_Start), endNode = Ids.Of(edge.m_End),
                };
            }
            if (em.HasComponent<Game.Net.Node>(e))
            {
                var n = em.GetComponentData<Game.Net.Node>(e);
                int deg = em.HasBuffer<ConnectedEdge>(e) ? em.GetBuffer<ConnectedEdge>(e).Length : 0;
                return new { id = Ids.Of(e), type = "node", prefab = G.PrefabName(pf), layer = NetLayer(pf), position = n.m_Position, connections = deg };
            }
            return new { id = Ids.Of(e), type = "other", prefab = G.PrefabName(pf) };
        }

        /// <summary>Shortest XZ distance from a point to a net segment (by sampling the curve).</summary>
        public static float DistanceToCurve(Entity edge, float2 p)
        {
            var b = G.EM.GetComponentData<Curve>(edge).m_Bezier;
            // coarse pass, then refine around the best sample (16 fixed samples were ~5 m off on long segments)
            float best = float.MaxValue, bt = 0;
            for (int i = 0; i <= 16; i++) { float d = math.distance(MathUtils.Position(b, i / 16f).xz, p); if (d < best) { best = d; bt = i / 16f; } }
            for (int i = -8; i <= 8; i++) { float t = math.saturate(bt + i / 128f); best = math.min(best, math.distance(MathUtils.Position(b, t).xz, p)); }
            return best;
        }
    }
}
