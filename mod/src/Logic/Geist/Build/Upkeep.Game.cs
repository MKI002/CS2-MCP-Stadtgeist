using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Game.Net;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Geist.Build
{
    /// <summary>Two things the board must see because nobody else does (playtest feedback): roads that end a few metres short
    /// of another road (no power, water, sewage, cars), and development points nobody spends.</summary>
    public static class Upkeep
    {
        public sealed class Gap { public Entity edge; public float3 end, to; public float gap; public string prefab; }

        /// <summary>Loose road ends 1.5-25 m from a road they are not joined to, pointing at it. Spurs that branch off that road
        /// (joined to it within three pieces) and ends at the map edge don't count.</summary>
        public static List<Gap> RoadGaps(int max = 40)
        {
            var em = G.EM; var res = new List<Gap>();
            var q = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<PrefabRef>() }, None = new[] { ComponentType.ReadOnly<Game.Common.Deleted>(), ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<Game.Common.Owner>() } });
            var roads = new List<(Entity e, Colossal.Mathematics.Bezier4x3 bz, float2 mn, float2 mx)>();
            using (var arr = q.ToEntityArray(Allocator.Temp))
                foreach (var e in arr)
                {
                    if (Query.Scan.NetLayer(G.PrefabOf(e)) != "road") continue;
                    var bz = em.GetComponentData<Curve>(e).m_Bezier;
                    roads.Add((e, bz, math.min(math.min(bz.a.xz, bz.b.xz), math.min(bz.c.xz, bz.d.xz)), math.max(math.max(bz.a.xz, bz.b.xz), math.max(bz.c.xz, bz.d.xz))));
                }
            HashSet<Entity> Near(Entity e0)   // pieces within three joins of e0
            {
                var seen = new HashSet<Entity> { e0 }; var front = new List<Entity> { e0 };
                for (int hop = 0; hop < 3; hop++)
                {
                    var next = new List<Entity>();
                    foreach (var e in front)
                    {
                        var ed = em.GetComponentData<Edge>(e);
                        foreach (var n in new[] { ed.m_Start, ed.m_End })
                            if (em.HasBuffer<ConnectedEdge>(n)) foreach (var ce in em.GetBuffer<ConnectedEdge>(n, true)) if (seen.Add(ce.m_Edge)) next.Add(ce.m_Edge);
                    }
                    front = next;
                }
                return seen;
            }
            foreach (var (e, bz, _, _) in roads)
            {
                var ed = em.GetComponentData<Edge>(e);
                foreach (var (node, p, outDir) in new[] { (ed.m_Start, bz.a, -Colossal.Mathematics.MathUtils.Tangent(bz, 0f)), (ed.m_End, bz.d, Colossal.Mathematics.MathUtils.Tangent(bz, 1f)) })
                {
                    if (!em.HasBuffer<ConnectedEdge>(node) || em.GetBuffer<ConnectedEdge>(node, true).Length != 1) continue;
                    if (!Query.Resources.IsOwned(p.x, p.z)) continue;   // map edge, outside connections
                    var dir = math.normalizesafe(outDir.xz); HashSet<Entity> near = null;
                    Gap best = null;
                    foreach (var (o, obz, mn, mx) in roads)
                    {
                        if (o == e || p.x < mn.x - 25 || p.x > mx.x + 25 || p.z < mn.y - 25 || p.z > mx.y + 25) continue;
                        float bd = float.MaxValue; float3 bp = default;
                        for (int k = 0; k <= 64; k++) { var cp = Colossal.Mathematics.MathUtils.Position(obz, k / 64f); float d = math.distance(cp.xz, p.xz); if (d < bd) { bd = d; bp = cp; } }
                        if (bd < 1.5f || bd > 25f || math.abs(bp.y - p.y) > 3f || (best != null && bd >= best.gap)) continue;
                        if (math.dot(dir, math.normalizesafe(bp.xz - p.xz)) < 0.5f) continue;   // not where the road was heading
                        near = near ?? Near(e);
                        if (near.Contains(o)) continue;
                        best = new Gap { edge = e, end = p, to = bp, gap = bd, prefab = G.NameOfPrefabOf(e) };
                    }
                    if (best != null) res.Add(best);
                    if (res.Count >= max) return res;
                }
            }
            return res;
        }

        public sealed class DevNode { public string node, service; public int cost; }

        /// <summary>Development points in hand and the tree nodes they can buy right now (cheapest first).</summary>
        public static List<DevNode> Buyable(out int points)
        {
            var em = G.EM; var dt = G.Sys<Game.City.DevTreeSystem>(); points = dt.points; int pts = points;
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<DevTreeNodeData>(), ComponentType.ReadOnly<PrefabData>());
            using (var arr = q.ToEntityArray(Allocator.Temp))
                return arr.ToArray().Where(e => G.IsLocked(e)).Select(e => (e, d: em.GetComponentData<DevTreeNodeData>(e))).Where(x =>
                {
                    if (x.d.m_Cost > pts || G.IsLocked(x.d.m_Service)) return false;
                    var reqs = em.HasBuffer<DevTreeNodeRequirement>(x.e) ? em.GetBuffer<DevTreeNodeRequirement>(x.e, true).AsNativeArray().ToArray().Select(r => r.m_Node).Where(n => n != Entity.Null).ToList() : new List<Entity>();
                    return reqs.Count == 0 || reqs.Any(n => !G.IsLocked(n));
                }).Select(x => new DevNode { node = G.PrefabName(x.e), service = G.PrefabName(x.d.m_Service), cost = x.d.m_Cost }).OrderBy(n => n.cost).ThenBy(n => n.service).ToList();
        }
    }
}
