using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Query;
using Game.Areas;
using Game.City;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Geist.Plan
{
    /// <summary>
    /// Reads the loaded map into a MapInput for the planner: 128 m raster over all map tiles (height, water, owned / buyable,
    /// ore / oil / fertile land from the natural-resource map, built-up cells, roads), existing highways and railways as
    /// polylines, outside connections, prevailing wind, population. Read-only, a few hundred ms on a full map.
    /// </summary>
    public static class MapSampler
    {
        public static string CityName() { try { return G.Sys<CityConfigurationSystem>().cityName; } catch { return "city"; } }

        public static int Population()
        {
            var em = G.EM; var cs = G.Sys<CitySystem>();
            return em.HasComponent<Population>(cs.City) ? em.GetComponentData<Population>(cs.City).m_Population : 0;
        }

        public static int OwnedTiles()
        {
            var q = G.EM.CreateEntityQuery(ComponentType.ReadOnly<MapTile>(), ComponentType.Exclude<Game.Common.Native>(), ComponentType.Exclude<Deleted>());
            return q.CalculateEntityCount();
        }

        public static MapInput Sample(double cell = 128)
        {
            G.RequireCity();
            var em = G.EM;
            // tiles: bounds of the map, owned (not Native) or buyable
            var tiles = new List<(float2 mn, float2 mx, bool owned)>();
            var tq = em.CreateEntityQuery(ComponentType.ReadOnly<MapTile>(), ComponentType.ReadOnly<Game.Areas.Node>(), ComponentType.Exclude<Deleted>());
            using (var arr = tq.ToEntityArray(Allocator.Temp))
                foreach (var e in arr)
                {
                    var nodes = em.GetBuffer<Game.Areas.Node>(e, true); if (nodes.Length == 0) continue;
                    float2 mn = nodes[0].m_Position.xz, mx = mn;
                    for (int i = 1; i < nodes.Length; i++) { mn = math.min(mn, nodes[i].m_Position.xz); mx = math.max(mx, nodes[i].m_Position.xz); }
                    tiles.Add((mn, mx, !em.HasComponent<Game.Common.Native>(e)));
                }
            if (tiles.Count == 0) throw new ApiException(409, "no map tiles found");
            float2 lo = tiles.Select(t => t.mn).Aggregate(math.min), hi = tiles.Select(t => t.mx).Aggregate(math.max);
            int w = (int)math.ceil((hi.x - lo.x) / cell), h = (int)math.ceil((hi.y - lo.y) / cell);
            var m = new MapInput { city = CityName(), cell = cell, w = w, h = h, min = new P2(lo.x, lo.y), population = Population() };
            m.height = new float[w * h]; m.water = new float[w * h]; m.flags = new CellFlag[w * h];
            for (int k = 0; k < m.flags.Length; k++) m.flags[k] = CellFlag.Edge;
            foreach (var t in tiles)
                for (int j = Math.Max(0, (int)((t.mn.y - lo.y) / cell)); j < Math.Min(h, (int)math.ceil((t.mx.y - lo.y) / cell)); j++)
                    for (int i = Math.Max(0, (int)((t.mn.x - lo.x) / cell)); i < Math.Min(w, (int)math.ceil((t.mx.x - lo.x) / cell)); i++)
                    {
                        var c = m.Center(i, j); if (c.x < t.mn.x || c.x > t.mx.x || c.z < t.mn.y || c.z > t.mx.y) continue;
                        int k = m.Index(i, j);
                        m.flags[k] = (m.flags[k] & ~CellFlag.Edge) | (t.owned ? CellFlag.Owned : CellFlag.Buyable);
                    }
            // terrain, water, resources (5 samples per cell for water: a river narrower than a cell still counts)
            var ore = new float[w * h]; var oil = new float[w * h]; var fert = new float[w * h];
            for (int j = 0; j < h; j++) for (int i = 0; i < w; i++)
            {
                int k = m.Index(i, j); var c = m.Center(i, j); float x = (float)c.x, z = (float)c.z, q = (float)cell / 4;
                m.height[k] = G.TerrainHeight(x, z);
                float wet = 0; int n = 0;
                foreach (var (dx, dz) in new[] { (0f, 0f), (-q, -q), (q, -q), (-q, q), (q, q) }) { if (G.WaterDepth(x + dx, z + dz) > 0.5f) wet++; n++; }
                m.water[k] = wet / n >= 0.4f ? G.WaterDepth(x, z) + 1 : 0;
                ore[k] = Resources.Amount(MapFeature.Ore, x, z); oil[k] = Resources.Amount(MapFeature.Oil, x, z); fert[k] = Resources.Amount(MapFeature.FertileLand, x, z);
            }
            // a deposit is a cell with at least 40 % of the best cell's amount (units differ per resource)
            void Mark(float[] a, CellFlag f) { float max = a.Max(); if (max <= 0) return; for (int k = 0; k < a.Length; k++) if (a[k] >= 0.4f * max) m.flags[k] |= f; }
            Mark(ore, CellFlag.Ore); Mark(oil, CellFlag.Oil); Mark(fert, CellFlag.Fertile);

            // buildings -> Built; road / highway / rail edges -> flags and polylines
            var bq = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Game.Buildings.Building>(), ComponentType.ReadOnly<Game.Objects.Transform>() }, None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() } });
            using (var ts = bq.ToComponentDataArray<Game.Objects.Transform>(Allocator.Temp))
                foreach (var t in ts) if (m.Cell(new P2(t.m_Position.x, t.m_Position.z), out int i, out int j)) m.flags[m.Index(i, j)] |= CellFlag.Built;
            var eq = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<PrefabRef>() }, None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() } });
            var lines = new Dictionary<string, List<(Entity a, Entity b, Colossal.Mathematics.Bezier4x3 c)>> { ["highway"] = new List<(Entity, Entity, Colossal.Mathematics.Bezier4x3)>(), ["rail"] = new List<(Entity, Entity, Colossal.Mathematics.Bezier4x3)>(), ["road"] = new List<(Entity, Entity, Colossal.Mathematics.Bezier4x3)>() };
            using (var es = eq.ToEntityArray(Allocator.Temp))
                foreach (var e in es)
                {
                    string pf = G.NameOfPrefabOf(e) ?? "";
                    var cv = em.GetComponentData<Curve>(e).m_Bezier; var ed = em.GetComponentData<Edge>(e);
                    bool road = em.HasComponent<Road>(e), hw = road && pf.IndexOf("Highway", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool rail = pf.IndexOf("Train Track", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!road && !rail) continue;
                    var flag = hw ? CellFlag.Highway | CellFlag.Road : rail ? CellFlag.Rail : CellFlag.Road;
                    for (int s = 0; s <= 4; s++) { var p = Colossal.Mathematics.MathUtils.Position(cv, s / 4f); if (m.Cell(new P2(p.x, p.z), out int i, out int j)) m.flags[m.Index(i, j)] |= flag; }
                    if (hw) lines["highway"].Add((ed.m_Start, ed.m_End, cv)); else if (rail) lines["rail"].Add((ed.m_Start, ed.m_End, cv));
                    else if (Owned(m, cv.a) && Owned(m, cv.d)) lines["road"].Add((ed.m_Start, ed.m_End, cv));   // local roads on owned land: the city's access
                }
            foreach (var kv in lines) m.nets.AddRange(Chain(kv.Key, kv.Value));

            // outside connections
            var oq = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Game.Objects.OutsideConnection>(), ComponentType.ReadOnly<PrefabRef>() }, None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() } });
            using (var os = oq.ToEntityArray(Allocator.Temp))
                foreach (var o in os)
                {
                    var pf = G.PrefabOf(o); if (!em.HasComponent<OutsideConnectionData>(pf)) continue;
                    var type = em.GetComponentData<OutsideConnectionData>(pf).m_Type; var p = ClaudeCity.Actions.Positions.Of(o); var at = new P2(p.x, p.z);
                    if ((type & OutsideConnectionTransferType.Road) != 0)
                        m.links.Add(new OutsideLink { kind = "road", at = at, highway = m.nets.Any(n => n.kind == "highway" && Geo.PolyDist(at, n.points, out _) < 250) });
                    if ((type & OutsideConnectionTransferType.Train) != 0) m.links.Add(new OutsideLink { kind = "train", at = at });
                    if ((type & OutsideConnectionTransferType.Ship) != 0) m.links.Add(new OutsideLink { kind = "ship", at = at });
                    if ((type & OutsideConnectionTransferType.Air) != 0) m.links.Add(new OutsideLink { kind = "air", at = at });
                }
            // prevailing wind over the map (the wind map varies a little; the planner needs the main direction)
            var ctr = (lo + hi) / 2; var wv = Query.Environment.AverageWind(ctr, math.min(hi.x - lo.x, hi.y - lo.y) / 2);
            m.wind = new P2(wv.x, wv.y);
            return m;
        }

        static bool Owned(MapInput m, float3 p) => m.Cell(new P2(p.x, p.z), out int i, out int j) && m.Has(m.Index(i, j), CellFlag.Owned);

        /// <summary>Join edges that share a node with exactly two members of the set into polylines (one per carriageway run).</summary>
        static IEnumerable<NetLine> Chain(string kind, List<(Entity a, Entity b, Colossal.Mathematics.Bezier4x3 c)> edges)
        {
            var byNode = new Dictionary<Entity, List<int>>();
            for (int i = 0; i < edges.Count; i++)
                foreach (var n in new[] { edges[i].a, edges[i].b }) { if (!byNode.TryGetValue(n, out var l)) byNode[n] = l = new List<int>(); l.Add(i); }
            var used = new bool[edges.Count];
            IEnumerable<int> Starts() => Enumerable.Range(0, edges.Count).OrderByDescending(i => byNode[edges[i].a].Count != 2 || byNode[edges[i].b].Count != 2);
            foreach (int s in Starts())
            {
                if (used[s]) continue;
                used[s] = true;
                var node = byNode[edges[s].a].Count != 2 ? edges[s].a : edges[s].b;   // walk away from a chain end
                var pts = new List<P2>(); var cur = s; var from = node;
                while (true)
                {
                    var e = edges[cur]; bool fwd = e.a == from;
                    for (int k = 0; k <= 4; k++) { var p = Colossal.Mathematics.MathUtils.Position(e.c, fwd ? k / 4f : 1 - k / 4f); var q = new P2(p.x, p.z); if (pts.Count == 0 || P2.Dist(pts[pts.Count - 1], q) > 1) pts.Add(q); }
                    var to = fwd ? e.b : e.a;
                    if (byNode[to].Count != 2) break;
                    int nx = byNode[to].First(x => x != cur);
                    if (used[nx]) break;
                    used[nx] = true; cur = nx; from = to;
                }
                if (pts.Count >= 2) yield return new NetLine { kind = kind, points = Geo.Simplify(pts, 15) };
            }
        }
    }
}
