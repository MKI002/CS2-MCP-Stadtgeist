using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Colossal.Mathematics;
using Game.Buildings;
using Game.Net;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Query
{
    /// <summary>
    /// Finds free spots for a footprint BEFORE the cursor moves, so placement attempts on screen are (almost) always valid.
    /// Checks the rotated footprint against water, slope, every network (roads, power lines incl. their corridor, pipes,
    /// tracks), and every building / pylon / utility object. Road-facing candidates are generated along road edges the
    /// way a player would place a service building.
    /// </summary>
    public static class SiteFinder
    {
        public struct Obb
        {
            public float2 c, half; public float2 ax, az;   // centre, half extents, local x/z axes (unit)
            public static Obb Make(float2 c, float2 half, float yawDeg)
            {
                float a = math.radians(yawDeg);
                return new Obb { c = c, half = half, ax = new float2(math.cos(a), -math.sin(a)), az = new float2(math.sin(a), math.cos(a)) };
            }
            public float2 Corner(int i) { float sx = (i & 1) == 0 ? -1 : 1, sz = (i & 2) == 0 ? -1 : 1; return c + ax * half.x * sx + az * half.y * sz; }
            public bool Contains(float2 p, float pad = 0)
            {
                var d = p - c;
                return math.abs(math.dot(d, ax)) <= half.x + pad && math.abs(math.dot(d, az)) <= half.y + pad;
            }
            public static bool Overlap(Obb a, Obb b)
            {
                foreach (var axis in new[] { a.ax, a.az, b.ax, b.az })
                {
                    float ra = a.half.x * math.abs(math.dot(a.ax, axis)) + a.half.y * math.abs(math.dot(a.az, axis));
                    float rb = b.half.x * math.abs(math.dot(b.ax, axis)) + b.half.y * math.abs(math.dot(b.az, axis));
                    if (math.abs(math.dot(b.c - a.c, axis)) > ra + rb) return false;
                }
                return true;
            }
        }

        public sealed class Site
        {
            public float3 pos; public float yaw; public bool roadFacing; public string road; public float score; public string note;
        }

        sealed class Obstacles
        {
            public List<(Obb box, string what)> Boxes = new List<(Obb, string)>();
            public List<(float2 p, float r, string what)> NetPts = new List<(float2, float, string)>();
            public List<Entity> NetOwners = new List<Entity>();
            public List<Entity> BoxOwners = new List<Entity>();
            public List<Obb> Growables = new List<Obb>();   // zoned buildings: may be replaced, but free land is preferred
        }

        static Obstacles Collect(float2 c, float rad)
        {
            var em = G.EM; var o = new Obstacles();
            foreach (var e in Scan.Objects(c, rad))
            {
                if (em.HasComponent<Game.Common.Owner>(e) && !em.HasComponent<Building>(e))
                {
                    // sub-objects (decals, props inside lots, road arrows) are covered by their owner; pylons are owned by lines -> keep those
                    var pfo = G.PrefabOf(e);
                    if (!em.HasComponent<ObjectGeometryData>(pfo) || em.GetComponentData<ObjectGeometryData>(pfo).m_Size.x < 8f) continue;
                }
                var pf = G.PrefabOf(e);
                if (!em.HasComponent<ObjectGeometryData>(pf)) continue;
                var g = em.GetComponentData<ObjectGeometryData>(pf);
                if (math.max(g.m_Size.x, g.m_Size.z) < 3f) continue;
                if (!em.HasComponent<Building>(e) && (g.m_Flags & Game.Objects.GeometryFlags.Overridable) != 0) continue;   // boulders, props: building over them removes them
                var tr = em.GetComponentData<Game.Objects.Transform>(e);
                float yaw = math.degrees(math.atan2(2 * (tr.m_Rotation.value.w * tr.m_Rotation.value.y + tr.m_Rotation.value.x * tr.m_Rotation.value.z), 1 - 2 * (tr.m_Rotation.value.y * tr.m_Rotation.value.y + tr.m_Rotation.value.x * tr.m_Rotation.value.x)));
                var b = g.m_Bounds;
                float2 localC = new float2((b.min.x + b.max.x) / 2, (b.min.z + b.max.z) / 2);
                var box = Obb.Make(tr.m_Position.xz, new float2((b.max.x - b.min.x) / 2, (b.max.z - b.min.z) / 2), yaw);
                box.c += box.ax * localC.x + box.az * localC.y;
                if (Actions.Driver.IsGrowable(e)) { o.Growables.Add(box); continue; }
                if (em.HasComponent<Game.Common.Owner>(e) && Actions.Driver.IsGrowable(em.GetComponentData<Game.Common.Owner>(e).m_Owner)) continue;
                o.Boxes.Add((box, $"{G.PrefabName(pf)} {Ids.Of(e)}")); o.BoxOwners.Add(e);
            }
            foreach (var e in Scan.Nets(c, rad))
            {
                var pf = G.PrefabOf(e);
                // only surface networks block buildings: roads, tracks, overhead power lines, waterways.
                // Pipes, buried cables, invisible paths inside lots and subway tunnels don't.
                string layer = Scan.NetLayer(pf), pname = G.PrefabName(pf) ?? "";
                if (layer == "water-pipe" || layer == "sewage-pipe" || layer == "stormwater-pipe" || layer == "subway-track" || layer == "path" || layer == "net" || layer == "fence") continue;
                if (pname.IndexOf("Invisible", StringComparison.OrdinalIgnoreCase) >= 0 || pname.IndexOf("Ground Cable", StringComparison.OrdinalIgnoreCase) >= 0 || pname.IndexOf("Underground", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                float w = em.HasComponent<NetGeometryData>(pf) ? em.GetComponentData<NetGeometryData>(pf).m_DefaultWidth : 8f;
                var curve = em.GetComponentData<Curve>(e);
                // elevated / tunnelled pieces don't block the ground
                if (em.HasComponent<Game.Net.Elevation>(e))
                {
                    var el = em.GetComponentData<Game.Net.Elevation>(e).m_Elevation;
                    if (math.min(el.x, el.y) > 8f || math.max(el.x, el.y) < -6f) continue;
                }
                int n = math.max(2, (int)(curve.m_Length / 4f));
                for (int i = 0; i <= n; i++) { o.NetPts.Add((MathUtils.Position(curve.m_Bezier, i / (float)n).xz, w / 2, $"{G.PrefabName(pf)} {Ids.Of(e)}")); o.NetOwners.Add(e); }
            }
            return o;
        }

        /// <summary>Why the footprint can't go here (null = free).</summary>
        static string Blocked(Obb box, Obstacles obs, float maxDrop, Entity frontRoad = default)
        {
            for (int k = 0; k < 4; k++) { var q = box.Corner(k); if (!Resources.IsOwned(q.x, q.y)) return "outside the owned map tiles"; }
            foreach (var (b, what) in obs.Boxes) if (Obb.Overlap(box, b)) return "overlaps " + what;
            for (int i = 0; i < obs.NetPts.Count; i++)
            {
                var (p, r, what) = obs.NetPts[i];
                if (frontRoad != Entity.Null && obs.NetOwners[i] == frontRoad) continue;   // the road the building fronts onto
                if (box.Contains(p, r - 0.5f)) return "overlaps " + what;
            }
            float hmin = float.MaxValue, hmax = float.MinValue;
            int nx = math.max(2, (int)(box.half.x / 6f)), nz = math.max(2, (int)(box.half.y / 6f));
            for (int i = 0; i <= nx; i++) for (int j = 0; j <= nz; j++)
                {
                    float2 p = box.c + box.ax * box.half.x * (2f * i / nx - 1f) + box.az * box.half.y * (2f * j / nz - 1f);
                    if (G.WaterDepth(p.x, p.y) > 0.15f) return "water";
                    float h = G.TerrainHeight(p.x, p.y); hmin = math.min(hmin, h); hmax = math.max(hmax, h);
                }
            if (hmax - hmin > maxDrop) return $"too steep ({hmax - hmin:0.0} m drop)";
            return null;
        }

        /// <summary>
        /// Candidate spots for a w x d (meters, d = depth away from the road) footprint near 'at'.
        /// requireRoad: only spots fronting a road (rotation faces the road), like the game's road-snapping placement.
        /// </summary>
        public static List<Site> Find(float2 at, float w, float d, float radius, bool requireRoad, float? fixedYaw = null, int max = 40, float margin = 2f, float maxDrop = -1)
        {
            if (maxDrop < 0) maxDrop = math.max(4f, math.max(w, d) * 0.12f);
            var obs = Collect(at, radius + math.max(w, d) + 40);
            var res = new List<Site>(); var em = G.EM;
            float2 half = new float2(w / 2 + margin, d / 2 + margin);

            if (requireRoad)
            {
                foreach (var e in Scan.Nets(at, radius + 30))
                {
                    var pf = G.PrefabOf(e);
                    if (Scan.NetLayer(pf) != "road" || !em.HasComponent<Edge>(e)) continue;
                    if (em.HasComponent<Game.Net.Elevation>(e)) { var el = em.GetComponentData<Game.Net.Elevation>(e).m_Elevation; if (math.abs(el.x) > 2 || math.abs(el.y) > 2) continue; }
                    if (G.PrefabName(pf)?.IndexOf("Highway", StringComparison.OrdinalIgnoreCase) >= 0) continue;   // no driveways onto highways
                    float rw = em.HasComponent<NetGeometryData>(pf) ? em.GetComponentData<NetGeometryData>(pf).m_DefaultWidth : 16f;
                    var bz = em.GetComponentData<Curve>(e).m_Bezier; float len = em.GetComponentData<Curve>(e).m_Length;
                    int n = math.max(1, (int)(len / 12f));
                    for (int i = 0; i <= n; i++)
                    {
                        float t = i / (float)n;
                        // keep away from junction ends a bit
                        if (len * math.min(t, 1 - t) < w / 2 + 4) continue;
                        float3 p = MathUtils.Position(bz, t); float2 tan = math.normalizesafe(MathUtils.Tangent(bz, t).xz);
                        float2 left = new float2(-tan.y, tan.x);
                        foreach (float side in new[] { 1f, -1f })
                        {
                            float2 n2 = left * side;
                            float2 c = p.xz + n2 * (rw / 2 + d / 2 + margin + 0.5f);
                            if (math.distance(c, at) > radius) continue;
                            // building faces the road: its local +z (front) points to the road
                            float yaw = math.degrees(math.atan2(-n2.x, -n2.y));
                            var box = Obb.Make(c, half, yaw);
                            if (Blocked(box, obs, maxDrop, e) != null) continue;
                            int replaces = obs.Growables.Count(g => Obb.Overlap(box, g));
                            res.Add(new Site { pos = G.Ground(c.x, c.y), yaw = yaw, roadFacing = true, road = Ids.Of(e), score = math.distance(c, at) + replaces * 60f, note = replaces > 0 ? $"replaces {replaces} zoned buildings" : null });
                        }
                    }
                }
            }
            else
            {
                float step = math.clamp(math.min(w, d) / 3f, 8f, 24f);
                var yaws = fixedYaw.HasValue ? new[] { fixedYaw.Value } : new[] { 0f, 90f, 45f, 135f };
                for (float x = -radius; x <= radius; x += step)
                    for (float z = -radius; z <= radius; z += step)
                    {
                        var c = at + new float2(x, z);
                        if (math.distance(c, at) > radius) continue;
                        foreach (var yaw in yaws)
                        {
                            var box = Obb.Make(c, half, yaw);
                            if (Blocked(box, obs, maxDrop) != null) continue;
                            int replaces = obs.Growables.Count(g => Obb.Overlap(box, g));
                            res.Add(new Site { pos = G.Ground(c.x, c.y), yaw = yaw, score = math.distance(c, at) + (yaw % 90 != 0 ? 10 : 0) + replaces * 60f, note = replaces > 0 ? $"replaces {replaces} zoned buildings" : null });
                            break;
                        }
                    }
            }
            return res.OrderBy(s => s.score).Take(max).ToList();
        }

        /// <summary>A point checker for drawing areas (work fields...): returns why a point can't be inside the area, or null.
        /// Entities in 'ignore' (and objects owned by / attached to them) don't count.</summary>
        public static Func<float2, string> PointChecker(float2 c, float r, HashSet<Entity> ignore, bool allowWater = false)
        {
            var obs = Collect(c, r + 60); var em = G.EM;
            var boxes = new List<(Obb, string)>();
            for (int i = 0; i < obs.Boxes.Count; i++)
            {
                var e = obs.BoxOwners[i];
                if (ignore.Contains(e)) continue;
                if (em.HasComponent<Game.Common.Owner>(e) && ignore.Contains(em.GetComponentData<Game.Common.Owner>(e).m_Owner)) continue;
                if (em.HasComponent<Game.Objects.Attached>(e) && ignore.Contains(em.GetComponentData<Game.Objects.Attached>(e).m_Parent)) continue;
                boxes.Add(obs.Boxes[i]);
            }
            var nets = obs.NetPts;
            return p =>
            {
                if (!Resources.IsOwned(p.x, p.y)) return "outside owned land";
                if (!allowWater && G.WaterDepth(p.x, p.y) > 0.15f) return "water";
                foreach (var (b, what) in boxes) if (b.Contains(p, 2f)) return "overlaps " + what;
                foreach (var (q, rr, what) in nets) if (math.distancesq(p, q) < (rr + 3f) * (rr + 3f)) return "overlaps " + what;
                return null;
            };
        }

        /// <summary>Explain what blocks a footprint at a given spot (for error messages).</summary>
        /// <summary>
        /// When no block is big enough: road-side spots that become free by removing a few local road segments (merging
        /// blocks into a superblock). Never highways, bridges, tracks or roads whose removal would cut off part of the
        /// network; growables in the way count against the spot (they need allowDemolish). Best first.
        /// </summary>
        public static List<(Site site, List<Entity> remove, int growables)> FindSuperblock(float2 at, float w, float d, float radius, int maxRemove = 4)
        {
            var em = G.EM; var obs = Collect(at, radius + math.max(w, d) + 40);
            float2 half = new float2(w / 2 + 2f, d / 2 + 2f); float maxDrop = math.max(4f, math.max(w, d) * 0.12f);
            bool Removable(Entity e)
            {
                var pf = G.PrefabOf(e); string pn = G.PrefabName(pf) ?? "";
                if (Scan.NetLayer(pf) != "road" || em.HasComponent<BridgeData>(pf) || pn.IndexOf("Highway", StringComparison.OrdinalIgnoreCase) >= 0) return false;
                if (em.HasComponent<Game.Net.Elevation>(e)) return false;
                return !em.HasComponent<Game.Common.Owner>(e);   // roads inside a building's lot stay
            }
            // road graph near the spot, to check that removing the segments cuts nothing off
            var edges = Scan.Nets(at, radius + 600).Where(e => em.HasComponent<Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == "road").ToList();
            bool KeepsConnected(HashSet<Entity> removed, Entity front)
            {
                var adj = new Dictionary<Entity, List<Entity>>();
                foreach (var e in edges) { if (removed.Contains(e)) continue; var ed = em.GetComponentData<Edge>(e); foreach (var (a, b) in new[] { (ed.m_Start, ed.m_End), (ed.m_End, ed.m_Start) }) { if (!adj.TryGetValue(a, out var l)) adj[a] = l = new List<Entity>(); l.Add(b); } }
                var start = em.GetComponentData<Edge>(front).m_Start; var seen = new HashSet<Entity> { start }; var q = new Queue<Entity>(); q.Enqueue(start);
                while (q.Count > 0) { var n = q.Dequeue(); if (adj.TryGetValue(n, out var l)) foreach (var m in l) if (seen.Add(m)) q.Enqueue(m); }
                // every node that still has a road must be reachable from the building's road
                foreach (var e in removed) { var ed = em.GetComponentData<Edge>(e); foreach (var n in new[] { ed.m_Start, ed.m_End }) if (adj.ContainsKey(n) && !seen.Contains(n)) return false; }
                return true;
            }
            var res = new List<(Site, List<Entity>, int)>();
            foreach (var e in edges)
            {
                var pf = G.PrefabOf(e); if (!Removable(e) && (G.PrefabName(pf) ?? "").IndexOf("Highway", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (em.HasComponent<Game.Net.Elevation>(e)) continue;
                float rw = em.HasComponent<NetGeometryData>(pf) ? em.GetComponentData<NetGeometryData>(pf).m_DefaultWidth : 16f;
                var bz = em.GetComponentData<Curve>(e).m_Bezier; float len = em.GetComponentData<Curve>(e).m_Length;
                int n = math.max(1, (int)(len / 16f));
                for (int i = 0; i <= n; i++)
                {
                    float t = i / (float)n; if (len * math.min(t, 1 - t) < 8) continue;
                    float3 p = MathUtils.Position(bz, t); float2 tan = math.normalizesafe(MathUtils.Tangent(bz, t).xz), left = new float2(-tan.y, tan.x);
                    foreach (float side in new[] { 1f, -1f })
                    {
                        float2 n2 = left * side, c = p.xz + n2 * (rw / 2 + d / 2 + 2.5f);
                        if (math.distance(c, at) > radius) continue;
                        float yaw = math.degrees(math.atan2(-n2.x, -n2.y));
                        var box = Obb.Make(c, half, yaw);
                        if (Enumerable.Range(0, 4).Any(k => !Resources.IsOwned(box.Corner(k).x, box.Corner(k).y)) || obs.Boxes.Any(b => Obb.Overlap(box, b.box))) continue;
                        var hit = new HashSet<Entity>(); bool bad = false;
                        for (int k = 0; k < obs.NetPts.Count && !bad; k++)
                        {
                            var (q, r, _) = obs.NetPts[k]; var owner = obs.NetOwners[k];
                            if (owner == e || !box.Contains(q, r - 0.5f)) continue;
                            if (!Removable(owner)) bad = true; else hit.Add(owner);
                        }
                        if (bad || hit.Count == 0 || hit.Count > maxRemove || !KeepsConnected(hit, e)) continue;
                        // the ground must still suit the building
                        float hmin = float.MaxValue, hmax = float.MinValue; bool wet = false;
                        for (int a = 0; a <= 4 && !wet; a++) for (int b = 0; b <= 4; b++) { var g = box.c + box.ax * box.half.x * (a / 2f - 1f) + box.az * box.half.y * (b / 2f - 1f); if (G.WaterDepth(g.x, g.y) > 0.15f) { wet = true; break; } float h = G.TerrainHeight(g.x, g.y); hmin = math.min(hmin, h); hmax = math.max(hmax, h); }
                        if (wet || hmax - hmin > maxDrop) continue;
                        int grow = obs.Growables.Count(g => Obb.Overlap(box, g));
                        res.Add((new Site { pos = G.Ground(c.x, c.y), yaw = yaw, roadFacing = true, road = Ids.Of(e), score = math.distance(c, at) + hit.Count * 80f + grow * 60f, note = $"removes {hit.Count} road segment(s)" + (grow > 0 ? $" and {grow} zoned buildings" : "") }, hit.ToList(), grow));
                    }
                }
            }
            return res.OrderBy(x => x.Item1.score).Take(10).ToList();
        }

        public static string Explain(float2 at, float w, float d, float yaw)
        {
            var obs = Collect(at, math.max(w, d) + 60);
            return Blocked(Obb.Make(at, new float2(w / 2, d / 2), yaw), obs, math.max(4f, math.max(w, d) * 0.12f)) ?? "free";
        }

        public static float2 FootprintOf(Entity prefab)
        {
            var em = G.EM;
            if (em.HasComponent<BuildingData>(prefab)) { var l = em.GetComponentData<BuildingData>(prefab).m_LotSize; return new float2(l.x * 8f, l.y * 8f); }
            if (em.HasComponent<ObjectGeometryData>(prefab)) { var s = em.GetComponentData<ObjectGeometryData>(prefab).m_Size; return new float2(s.x, s.z); }
            return new float2(16, 16);
        }
    }
}
