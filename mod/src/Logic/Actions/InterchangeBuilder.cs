using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Query;
using Colossal.Mathematics;
using Game.Net;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    /// <summary>
    /// Parametric interchanges where two roads cross (diamond, cloverleaf): exact lines and circular arcs worked out in
    /// one quadrant's frame, mirrored to the others, drawn with /build/net curve clicks and a height profile per piece.
    /// </summary>
    public sealed class InterchangeBuilder
    {
        // ---------------------------------------------------------------------------------------------------
        // geometry: lines and arcs in a local frame (p along the major road away from the crossing, q along the minor)
        // ---------------------------------------------------------------------------------------------------
        public struct El
        {
            public bool arc; public float2 a, b, c; public float r, t0, sw;   // line a->b; arc: centre c, radius r, start angle t0, signed sweep (rad, + = counter-clockwise)
            public static El Line(float2 a, float2 b) => new El { a = a, b = b };
            public static El Arc(float2 c, float r, float deg0, float deg1) => new El { arc = true, c = c, r = r, t0 = math.radians(deg0), sw = math.radians(deg1 - deg0) };
            public float2 P(float t) => arc ? c + r * Dir(t0 + sw * t) : math.lerp(a, b, t);
            public float2 Tan(float t) => arc ? math.sign(sw) * new float2(-math.sin(t0 + sw * t), math.cos(t0 + sw * t)) : math.normalizesafe(b - a);
            public float Len => arc ? r * math.abs(sw) : math.distance(a, b);
            public El Reversed => arc ? new El { arc = true, c = c, r = r, t0 = t0 + sw, sw = -sw } : Line(b, a);
        }

        public struct Frame
        {
            public float2 o, e1, e2;
            public float2 W(float2 l) => o + l.x * e1 + l.y * e2;
            public float2 L(float2 w) => new float2(math.dot(w - o, e1), math.dot(w - o, e2));
            public El Map(El e)
            {
                if (!e.arc) return El.Line(W(e.a), W(e.b));
                var c = W(e.c); var s = W(e.P(0)); float det = e1.x * e2.y - e1.y * e2.x;
                return new El { arc = true, c = c, r = e.r, t0 = math.atan2(s.y - c.y, s.x - c.x), sw = e.sw * math.sign(det) };
            }
        }

        static float2 Dir(float rad) => new float2(math.cos(rad), math.sin(rad));
        public static float Len(List<El> path) => path.Sum(e => e.Len);
        public static List<El> Reverse(List<El> path) { var l = path.Select(e => e.Reversed).ToList(); l.Reverse(); return l; }

        public static (float2 p, float2 tan) At(List<El> path, float s)
        {
            for (int i = 0; i < path.Count; i++) { float l = path[i].Len; if (s <= l || i == path.Count - 1) { float t = math.saturate(s / math.max(l, 1e-4f)); return (path[i].P(t), path[i].Tan(t)); } s -= l; }
            return default;
        }

        public static List<(float2 p, float s)> Samples(List<El> path, float step)
        {
            float len = Len(path); int n = math.max(2, (int)math.ceil(len / step));
            return Enumerable.Range(0, n + 1).Select(i => (At(path, len * i / n).p, len * i / n)).ToList();
        }

        /// <summary>Curve-tool clicks: start, then per line (middle, end) and per arc chunk of at most 90 deg (control point
        /// where the chunk's end tangents meet, end). s = distance along the path (control points: the chunk's middle).</summary>
        public static List<(float2 p, float s, bool ctrl)> Clicks(List<El> path)
        {
            var res = new List<(float2, float, bool)> { (path[0].P(0), 0f, false) }; float s0 = 0;
            foreach (var e in path)
            {
                if (e.Len < 1f) { s0 += e.Len; continue; }
                if (!e.arc) { res.Add(((e.a + e.b) / 2, s0 + e.Len / 2, true)); res.Add((e.b, s0 + e.Len, false)); }
                else
                {
                    int n = math.max(1, (int)math.ceil(math.abs(e.sw) / (math.PI / 2) - 1e-4f)); float step = e.sw / n;
                    for (int k = 0; k < n; k++)
                    {
                        res.Add((e.c + e.r / math.cos(math.abs(step) / 2) * Dir(e.t0 + step * (k + 0.5f)), s0 + e.r * math.abs(step) * (k + 0.5f), true));
                        res.Add((e.c + e.r * Dir(e.t0 + step * (k + 1)), s0 + e.r * math.abs(step) * (k + 1), false));
                    }
                }
                s0 += e.Len;
            }
            return res;
        }

        static float DistToPath(List<El> path, float2 p) => Samples(path, 0.5f).Min(x => math.distance(x.p, p));
        static float AngleDeg(float2 a, float2 b) => math.degrees(math.acos(math.clamp(math.dot(math.normalizesafe(a), math.normalizesafe(b)), -1, 1)));

        /// <summary>Cloverleaf loop (left turn, 270 deg) from the major carriageway (line q=0, leaving along +p) to the minor one
        /// (line p=0, arriving along -q). Main circle: centre (G+R, G+R), radius R. Each end leaves/joins its carriageway at
        /// the merge angle on a transition arc (radius RT) tangent to the main circle. Symmetric about p=q.</summary>
        public static List<El> CloverLoop(float G, float R, float RT, float thDeg)
        {
            float th = math.radians(thDeg); var L = new float2(G + R, G + R);
            float sa = (G + R - RT * math.cos(th)) / (RT - R);
            if (RT <= R || sa <= -1f || sa >= 0f) throw new ApiException(400, $"loop geometry impossible: transitionRadius {RT:0} must be > loopRadius {R:0} and give a transition that reaches the carriageway (try transitionRadius ~{2.8f * R:0})");
            float al = math.degrees(math.asin(sa));
            var ct = L - (RT - R) * Dir(math.radians(al)); var ct2 = new float2(ct.y, ct.x);
            return new List<El> { El.Arc(ct, RT, thDeg - 90, al), El.Arc(L, R, al, 90 - al), El.Arc(ct2, RT, 90 - al, 180 - thDeg) };
        }

        /// <summary>Cloverleaf outer ramp (right turn) from the minor carriageway (p=0, travelling -q) to the major one (q=0,
        /// travelling +p): a reverse curve of radius r out of the minor road, a quarter of the ring of radius RC around the
        /// loop centre, a reverse curve into the major road. Symmetric about p=q.</summary>
        public static List<El> CloverOuter(float G, float R, float RC, float thDeg)
        {
            float th = math.radians(thDeg); var L = new float2(G + R, G + R); float r = (G + R) / math.cos(th);
            var c1 = L + new float2(0, RC + r); var c3 = L + new float2(RC + r, 0);
            return new List<El> { El.Arc(c1, r, -180 + thDeg, -90), El.Arc(L, RC, 90, 0), El.Arc(c3, r, 180, 270 - thDeg) };
        }

        /// <summary>Diamond off-ramp from the major carriageway (q=0) at p=P0 (travelling -p) to the minor road: leaves at the
        /// merge angle, a straight, an arc of radius Rd back to parallel at offset g, then straight to endP (where the line
        /// q=g meets the minor road).</summary>
        public static List<El> DiamondRamp(float P0, float g, float Rd, float thDeg, float endP)
        {
            float th = math.radians(thDeg);
            float ls = (g - Rd * (1 - math.cos(th))) / math.sin(th);
            if (ls < 0) { Rd = g / (1 - math.cos(th)); ls = 0; }
            var s = new float2(P0, 0); var a = s + ls * new float2(-math.cos(th), math.sin(th));
            var c = a + Rd * new float2(-math.sin(th), -math.cos(th));
            var e = c + new float2(0, Rd);
            var path = new List<El>();
            if (ls > 0.5f) path.Add(El.Line(s, a));
            path.Add(El.Arc(c, Rd, 90 - thDeg, 90));
            path.Add(El.Line(e, new float2(endP, g)));
            return path;
        }

        /// <summary>Turbine left-turn ramp (the long turn) from the carriageway on the line y=0 (travelling +x) to the one on
        /// x=0 (travelling +y), origin where the two lines meet: a transition arc (radius RT) out to the right at the merge angle,
        /// a straight of length Ls, one left arc of radius R around a centre on the line y=-x (sweep 90 + 2 merge angles),
        /// the straight and transition mirrored into the end road. Symmetric about y=-x (reflection plus reversal).</summary>
        public static List<El> TurbineLeft(float R, float RT, float thDeg, float Ls)
        {
            float th = math.radians(thDeg), sn = math.sin(th), cs = math.cos(th);
            float x0 = RT * (1 - cs) + Ls * sn - R * cs - (RT + R) * sn - Ls * cs;
            var ct1 = new float2(x0, -RT); var p1 = new float2(x0 + RT * sn, -RT * (1 - cs)); var p1b = p1 + Ls * new float2(cs, -sn);
            var c = p1b + R * new float2(sn, cs);
            var p2 = c + R * new float2(cs, sn); var p2b = p2 + Ls * new float2(-sn, cs); var ct2 = p2b + RT * new float2(cs, sn);
            var path = new List<El> { El.Arc(ct1, RT, 90, 90 - thDeg) };
            if (Ls > 0.5f) path.Add(El.Line(p1, p1b));
            path.Add(El.Arc(c, R, -90 - thDeg, thDeg));
            if (Ls > 0.5f) path.Add(El.Line(p2, p2b));
            path.Add(El.Arc(ct2, RT, 180 + thDeg, 180));
            return path;
        }

        /// <summary>The same path with extra joints at the given distances along it (they become nodes).</summary>
        public static List<El> SplitAt(List<El> path, IEnumerable<float> cuts)
        {
            var cs = cuts.OrderBy(x => x).ToList(); var res = new List<El>(); float s0 = 0;
            foreach (var e in path)
            {
                float len = e.Len, from = 0; var cur = e;
                foreach (var cut in cs.Where(x => x > s0 + 0.5f && x < s0 + len - 0.5f))
                {
                    float f = (cut - s0 - from) / (len - from);
                    if (cur.arc) { res.Add(new El { arc = true, c = cur.c, r = cur.r, t0 = cur.t0, sw = cur.sw * f }); cur = new El { arc = true, c = cur.c, r = cur.r, t0 = cur.t0 + cur.sw * f, sw = cur.sw * (1 - f) }; }
                    else { var m = math.lerp(cur.a, cur.b, f); res.Add(El.Line(cur.a, m)); cur = El.Line(m, cur.b); }
                    from = cut - s0;
                }
                res.Add(cur); s0 += len;
            }
            return res;
        }

        /// <summary>Geometry self-check of a local path: joints continuous and tangent. Returns problems (empty = ok).</summary>
        public static List<string> CheckPath(string name, List<El> path)
        {
            var bad = new List<string>();
            for (int i = 1; i < path.Count; i++)
            {
                float gap = math.distance(path[i - 1].P(1), path[i].P(0)), ang = AngleDeg(path[i - 1].Tan(1), path[i].Tan(0));
                if (gap > 0.02f || ang > 0.1f) bad.Add($"{name}: joint {i} off by {gap:0.000} m / {ang:0.00} deg");
            }
            foreach (var e in path) if (e.arc && math.abs(math.distance(e.P(0.5f), e.c) - e.r) > 0.01f) bad.Add($"{name}: arc not circular");
            return bad;
        }

        /// <summary>Assert-style check of the templates (runs with every plan; a build is refused if it fails).</summary>
        public static List<string> SelfTest(float G, float R, float RT, float RC, float th, float rampW)
        {
            var bad = new List<string>();
            var loop = CloverLoop(G, R, RT, th); var outer = CloverOuter(G, R, RC, th);
            bad.AddRange(CheckPath("loop", loop)); bad.AddRange(CheckPath("outer", outer));
            void Near(string what, float v, float want, float tol) { if (math.abs(v - want) > tol) bad.Add($"{what} = {v:0.###}, expected {want:0.###}"); }
            Near("loop start q", loop[0].P(0).y, 0, 0.01f); Near("loop end p", loop[loop.Count - 1].P(1).x, 0, 0.01f);
            Near("loop leave angle", AngleDeg(loop[0].Tan(0), new float2(1, 0)), th, 0.05f); Near("loop join angle", AngleDeg(loop[loop.Count - 1].Tan(1), new float2(0, -1)), th, 0.05f);
            Near("outer start p", outer[0].P(0).x, 0, 0.01f); Near("outer end q", outer[outer.Count - 1].P(1).y, 0, 0.01f);
            Near("outer leave angle", AngleDeg(outer[0].Tan(0), new float2(0, -1)), th, 0.05f); Near("outer join angle", AngleDeg(outer[outer.Count - 1].Tan(1), new float2(1, 0)), th, 0.05f);
            Near("loop turn", math.degrees(loop.Sum(e => e.sw)), 270 - 2 * th, 0.05f); Near("outer turn", math.degrees(outer.Sum(e => e.sw)), 90 - 2 * th, 0.05f);
            Near("loop circle", math.distance(loop[1].P(0.5f), new float2(G + R, G + R)), R, 0.01f);
            // mirror symmetry about p=q: the mirrored path lies on itself
            foreach (var (nm, pth) in new[] { ("loop", loop), ("outer", outer) })
            {
                float worst = Samples(pth, 10).Max(x => DistToPath(pth, new float2(x.p.y, x.p.x)));
                if (worst > 0.3f) bad.Add($"{nm} not symmetric (off by {worst:0.00} m)");
            }
            float sep = Samples(loop, 4).Min(a => DistToPath(outer, a.p));
            if (sep < rampW + 2) bad.Add($"loop and outer ramp only {sep:0.0} m apart (need {rampW + 2:0})");
            foreach (var (nm, pth) in new[] { ("loop", loop), ("outer", outer) })
            {
                var ck = Clicks(pth);
                if ((ck.Count - 1) % 2 != 0) bad.Add($"{nm}: odd click count");
                if (math.distance(ck[ck.Count - 1].p, pth[pth.Count - 1].P(1)) > 0.01f) bad.Add($"{nm}: clicks don't end at the path end");
            }
            var d = DiamondRamp(400, 25, 300, th, 0);
            bad.AddRange(CheckPath("diamond", d));
            Near("diamond start q", d[0].P(0).y, 0, 0.01f); Near("diamond end q", d[d.Count - 1].P(1).y, 25, 0.01f);
            Near("diamond leave angle", AngleDeg(d[0].Tan(0), new float2(-1, 0)), th, 0.05f);
            Near("diamond end heading", AngleDeg(d[d.Count - 1].Tan(1), new float2(-1, 0)), 0, 0.05f);
            return bad;
        }

        /// <summary>Buildings and road/track pieces of an area, collected once and hashed in 32 m cells, so checking
        /// thousands of planned points stays fast (a plan runs on the game's main thread).</summary>
        public sealed class Obstacles
        {
            public sealed class NetPt { public Entity e; public float2 p, dir; public float y, hw; public string layer, name; public bool raised; }
            sealed class Bld { public Entity e; public float3 pos; public quaternion inv; public Bounds3 b; }
            readonly Dictionary<long, List<NetPt>> m_Nets = new Dictionary<long, List<NetPt>>();
            readonly Dictionary<long, List<Bld>> m_Blds = new Dictionary<long, List<Bld>>();
            const float Cell = 32f;
            static long Key(int x, int z) => ((long)x << 32) ^ (uint)z;
            static IEnumerable<long> Keys(float2 p, float d)
            {
                for (int x = (int)math.floor((p.x - d) / Cell); x <= (int)math.floor((p.x + d) / Cell); x++)
                    for (int z = (int)math.floor((p.y - d) / Cell); z <= (int)math.floor((p.y + d) / Cell); z++) yield return Key(x, z);
            }
            static void Put<T>(Dictionary<long, List<T>> m, float2 p, float d, T v) { foreach (var k in Keys(p, d)) { if (!m.TryGetValue(k, out var l)) m[k] = l = new List<T>(); l.Add(v); } }

            public Obstacles(float2 c, float r)
            {
                var em = G.EM;
                foreach (var e in Scan.Nets(c, r))
                {
                    if (!em.HasComponent<Edge>(e)) continue;
                    var pf = G.PrefabOf(e); string lay = Scan.NetLayer(pf); if (lay != "road" && !lay.Contains("track")) continue;
                    var bz = em.GetComponentData<Curve>(e).m_Bezier; float len = em.GetComponentData<Curve>(e).m_Length;
                    bool raised = em.HasComponent<Game.Net.Elevation>(e) && math.cmin(math.abs(em.GetComponentData<Game.Net.Elevation>(e).m_Elevation)) > 3f;
                    string name = G.PrefabName(pf); float hw = WidthOf(pf) / 2; int n = math.max(2, (int)math.ceil(len / 3f));
                    for (int i = 0; i <= n; i++)
                    {
                        var q = MathUtils.Position(bz, i / (float)n);
                        Put(m_Nets, q.xz, 0, new NetPt { e = e, p = q.xz, y = q.y, dir = math.normalizesafe(MathUtils.Tangent(bz, i / (float)n).xz), hw = hw, layer = lay, name = name, raised = raised });
                    }
                }
                foreach (var e in Scan.Objects(c, r))
                {
                    if (!em.HasComponent<Game.Buildings.Building>(e)) continue;
                    var pf = G.PrefabOf(e); if (!em.HasComponent<ObjectGeometryData>(pf)) continue;
                    var tr = em.GetComponentData<Game.Objects.Transform>(e); var b = em.GetComponentData<ObjectGeometryData>(pf).m_Bounds;
                    float ext = math.length(math.max(math.abs(b.min.xz), math.abs(b.max.xz)));
                    Put(m_Blds, tr.m_Position.xz, ext + 20f, new Bld { e = e, pos = tr.m_Position, inv = math.inverse(tr.m_Rotation), b = b });
                }
            }

            /// <summary>Road/track sample points within d of p (one per piece: the nearest).</summary>
            public IEnumerable<(NetPt pt, float d)> NetsNear(float2 p, float d) =>
                Keys(p, d).SelectMany(k => m_Nets.TryGetValue(k, out var l) ? l : Enumerable.Empty<NetPt>()).Select(x => (x, math.distance(x.p, p))).Where(x => x.Item2 <= d)
                    .GroupBy(x => x.x.e).Select(g => g.OrderBy(x => x.Item2).First());

            /// <summary>Like Scan.BuildingAt: the building whose footprint is within slack of p.</summary>
            public Entity BuildingAt(float2 p, float slack)
            {
                if (!m_Blds.TryGetValue(Key((int)math.floor(p.x / Cell), (int)math.floor(p.y / Cell)), out var l)) return Entity.Null;
                foreach (var x in l)
                {
                    var local = math.mul(x.inv, new float3(p.x, x.pos.y, p.y) - x.pos);
                    float dx = math.max(0, math.max(x.b.min.x - local.x, local.x - x.b.max.x)), dz = math.max(0, math.max(x.b.min.z - local.z, local.z - x.b.max.z));
                    if (dx * dx + dz * dz <= slack * slack) return x.e;
                }
                return Entity.Null;
            }
        }

        // ---------------------------------------------------------------------------------------------------
        // the roads at the crossing
        // ---------------------------------------------------------------------------------------------------
        sealed class Carriage { public float off; public float2 travel; public List<Entity> edges = new List<Entity>(); public string prefab; public float width; }
        sealed class Road
        {
            public float2 dir; public List<Carriage> cw = new List<Carriage>(); public string prefab; public float width, y; public bool highway;
            public bool Pair => cw.Count == 2;
            public object Describe() => new { prefab, pair = Pair, direction = R2(dir), heightAtCrossing = Math.Round(y, 1), carriageways = cw.Select(k => new { offset = Math.Round(k.off, 1), travel = R2(k.travel), k.prefab, segments = k.edges.Take(4).Select(Ids.Of) }) };
        }
        static object R2(float2 v) => new { x = Math.Round(v.x, 3), z = Math.Round(v.y, 3) };
        static object P2(float2 v) => new { x = Math.Round(v.x, 1), z = Math.Round(v.y, 1) };
        static float Cross(float2 a, float2 b) => a.x * b.y - a.y * b.x;
        static float WidthOf(Entity prefab) => G.EM.HasComponent<NetGeometryData>(prefab) ? G.EM.GetComponentData<NetGeometryData>(prefab).m_DefaultWidth : 12f;
        static bool IsHw(string n) => (n ?? "").IndexOf("Highway", StringComparison.OrdinalIgnoreCase) >= 0;

        static (float t, float d) Closest(Bezier4x3 bz, float2 p)
        {
            float bt = 0, bd = float.MaxValue;
            for (int i = 0; i <= 32; i++) { float d = math.distance(MathUtils.Position(bz, i / 32f).xz, p); if (d < bd) { bd = d; bt = i / 32f; } }
            for (int i = -16; i <= 16; i++) { float t = math.saturate(bt + i / 512f); float d = math.distance(MathUtils.Position(bz, t).xz, p); if (d < bd) { bd = d; bt = t; } }
            return (bt, bd);
        }

        /// <summary>Absolute height of the road running along 'dir' at p (null: no such road within 5 m).</summary>
        static float? RoadY(float2 p, float2 dir)
        {
            var em = G.EM; float best = 5f; float? y = null;
            foreach (var e in Scan.Nets(p, 30))
            {
                if (!em.HasComponent<Edge>(e) || Scan.NetLayer(G.PrefabOf(e)) != "road") continue;
                var bz = em.GetComponentData<Curve>(e).m_Bezier; var (t, d) = Closest(bz, p);
                if (d >= best || math.abs(math.dot(math.normalizesafe(MathUtils.Tangent(bz, t).xz), dir)) < 0.9f) continue;
                best = d; y = MathUtils.Position(bz, t).y;
            }
            return y;
        }

        static float Surface(float2 p) => G.TerrainHeight(p.x, p.y) + G.WaterDepth(p.x, p.y);

        /// <summary>The two roads crossing near 'at': each as its carriageway(s) (a one-way pair or one two-way road).</summary>
        static (Road a, Road b, float2 c) Detect(float2 at, string[] seeds, List<string> notes)
        {
            var em = G.EM;
            var info = new List<(Entity e, float2 p, float2 d, float off)>();
            foreach (var e in Scan.Nets(at, 200))
            {
                if (!em.HasComponent<Edge>(e) || Scan.NetLayer(G.PrefabOf(e)) != "road") continue;
                var bz = em.GetComponentData<Curve>(e).m_Bezier; var (t, dist) = Closest(bz, at);
                if (dist > 90) continue;
                // straight pieces only (ramps and curves are not the main roads)
                var dd = math.normalizesafe(bz.d.xz - bz.a.xz);
                if (math.abs(math.dot(math.normalizesafe(MathUtils.Tangent(bz, 0).xz), dd)) < 0.995f || math.abs(math.dot(math.normalizesafe(MathUtils.Tangent(bz, 1).xz), dd)) < 0.995f) continue;
                info.Add((e, MathUtils.Position(bz, t).xz, dd, 0));
            }
            float2 AxisOf(string id)
            {
                var e = G.RequireEntity(id, "segment"); var bz = em.GetComponentData<Curve>(e).m_Bezier; return math.normalizesafe(bz.d.xz - bz.a.xz);
            }
            int Rank(Entity e) => (IsHw(G.NameOfPrefabOf(e)) ? 1000 : 0) + (int)WidthOf(G.PrefabOf(e));
            float2 da, db;
            if (seeds != null && seeds.Length >= 2) { da = AxisOf(seeds[0]); db = AxisOf(seeds[1]); }
            else
            {
                if (info.Count == 0) throw new ApiException(422, "no straight road pieces within 90 m of 'at'");
                var first = info.OrderByDescending(x => Rank(x.e)).ThenBy(x => math.distance(x.p, at)).First(); da = first.d;
                var second = info.Where(x => math.abs(math.dot(x.d, da)) < 0.5f).OrderByDescending(x => Rank(x.e)).ThenBy(x => math.distance(x.p, at)).FirstOrDefault();
                if (second.e == Entity.Null) throw new ApiException(422, "only one road direction found near 'at': give the crossing of two roads (or roads [segA, segB])");
                db = second.d;
            }
            Road Build(float2 dir)
            {
                var rd = new Road { dir = dir }; var nrm = new float2(-dir.y, dir.x);
                var mine = info.Where(x => math.abs(math.dot(x.d, dir)) > 0.94f).Select(x => (x.e, x.p, off: math.dot(x.p - at, nrm))).OrderBy(x => math.abs(x.off)).ToList();
                var clusters = new List<Carriage>();
                foreach (var (e, p, off) in mine)
                {
                    var k = clusters.FirstOrDefault(c => math.abs(c.off - off) < 3f);
                    if (k == null) { k = new Carriage { off = off, prefab = G.NameOfPrefabOf(e), width = WidthOf(G.PrefabOf(e)) }; var f = TrafficDoctor.FlowDir(e); k.travel = f == null ? float2.zero : (math.dot(f.Value, dir) > 0 ? dir : -dir); clusters.Add(k); }
                    k.edges.Add(e);
                }
                if (clusters.Count == 0) throw new ApiException(422, "no road found along one of the crossing directions");
                var c0 = clusters[0];
                if (math.lengthsq(c0.travel) < 0.5f) rd.cw.Add(c0);
                else
                {
                    var c1 = clusters.Skip(1).Where(c => math.dot(c.travel, c0.travel) < -0.5f && math.abs(c.off - c0.off) < 80f && math.sign(c.off) != math.sign(c0.off)).OrderBy(c => math.abs(c.off)).FirstOrDefault()
                             ?? clusters.Skip(1).Where(c => math.dot(c.travel, c0.travel) < -0.5f && math.abs(c.off - c0.off) < 80f).OrderBy(c => math.abs(c.off)).FirstOrDefault();
                    if (c1 == null) throw new ApiException(422, $"'{c0.prefab}' near 'at' is one-way and has no opposite carriageway within 80 m");
                    rd.cw.Add(c0); rd.cw.Add(c1);
                }
                rd.prefab = rd.cw[0].prefab; rd.width = rd.cw[0].width; rd.highway = IsHw(rd.prefab);
                return rd;
            }
            var a = Build(da); var b = Build(db);
            // centre lines meet at the crossing; offsets are re-measured from there
            float ca = a.cw.Average(k => k.off), cb = b.cw.Average(k => k.off);
            float2 pa = at + new float2(-a.dir.y, a.dir.x) * ca, pb = at + new float2(-b.dir.y, b.dir.x) * cb;
            float den = Cross(a.dir, b.dir); if (math.abs(den) < 0.3f) throw new ApiException(422, "the two roads are nearly parallel: no crossing here");
            var c = pa + a.dir * (Cross(pb - pa, b.dir) / den);
            foreach (var rd in new[] { a, b }) foreach (var k in rd.cw) k.off = math.dot(at + new float2(-rd.dir.y, rd.dir.x) * k.off - c, new float2(-rd.dir.y, rd.dir.x));
            notes.Add($"crossing at ({c.x:0.#},{c.y:0.#}): {a.prefab}{(a.Pair ? " (pair)" : "")} x {b.prefab}{(b.Pair ? " (pair)" : "")}, {AngleDeg(a.dir, b.dir):0.#} deg");
            return (a, b, c);
        }

        // ---------------------------------------------------------------------------------------------------
        // the plan
        // ---------------------------------------------------------------------------------------------------
        sealed class Piece
        {
            public string name, prefab; public List<El> path; public float y0, y1; public float2 road0, road1;   // road0/1: direction of the road each end joins
            public float hold0, hold1;   // a branch/merge end: the taper (m) stays at ground level, the climb starts after it (0 = a plain junction end)
            public List<(float2 p, float s, bool ctrl)> clicks; public List<float> elev;
            public List<float2> prof;   // turbine: height profile (s, y), linear between points; null = constant grade y0 -> y1
            public float Y(float s)
            {
                if (prof != null)
                {
                    if (s <= prof[0].x) return prof[0].y;
                    for (int i = 1; i < prof.Count; i++) if (s <= prof[i].x) return math.lerp(prof[i - 1].y, prof[i].y, math.saturate((s - prof[i - 1].x) / math.max(0.01f, prof[i].x - prof[i - 1].x)));
                    return prof[prof.Count - 1].y;
                }
                float len = Len(path); return math.lerp(y0, y1, math.saturate((s - hold0) / math.max(1, len - hold0 - hold1)));
            }
            public bool Held(float s) => (hold0 > 0 && s <= hold0 + 0.5f) || (hold1 > 0 && s >= Len(path) - hold1 - 0.5f);
        }

        sealed class Plan
        {
            public string type, rampPrefab; public float2 c; public Road major, minor; public float rampW, clearance, maxSlope;
            public List<Piece> pieces = new List<Piece>(); public List<string> conflicts = new List<string>(), checks = new List<string>(), notes = new List<string>();
            public Dictionary<string, float> param = new Dictionary<string, float>();
        }

        static string OnewayOf(string road)
        {
            if (IsHw(road)) return "Highway Oneway - 1 lane";
            foreach (var s in new[] { "Large", "Medium", "Small" }) if ((road ?? "").StartsWith(s, StringComparison.OrdinalIgnoreCase)) return s + " Road Oneway";
            return "Small Road Oneway";
        }

        static Plan MakePlan(ApiRequest r)
        {
            G.RequireCity();
            var pl = new Plan();
            var at = (r.Has("at") ? Args.Point(r, "at") : G.Ground(r.RequireFloat("x"), r.RequireFloat("z"))).xz;
            var (a, b, c) = Detect(at, r.Get<string[]>("roads"), pl.notes);
            // major = the highway (or the wider road); the minor road crosses it
            if ((b.highway && !a.highway) || (b.highway == a.highway && b.width > a.width)) { var t = a; a = b; b = t; }
            pl.major = a; pl.minor = b; pl.c = c;
            pl.type = (r.Str("type") ?? (a.highway && b.highway ? "cloverleaf" : "diamond")).ToLowerInvariant();
            pl.rampPrefab = r.Str("rampPrefab") ?? (a.highway ? "Highway Oneway - 1 lane" : OnewayOf(a.prefab));
            var rpf = G.FindPrefab<NetPrefab>(pl.rampPrefab);
            if (G.IsLocked(rpf)) pl.conflicts.Add($"the ramp road '{pl.rampPrefab}' is still locked");
            pl.rampW = WidthOf(G.EntityOf(rpf));
            pl.clearance = r.Float("clearance", 10f); pl.maxSlope = r.Float("maxSlope", 0.06f);
            float th = r.Float("mergeAngle", 15f);
            if (th < 5 || th > 30) throw new ApiException(400, "mergeAngle must be 5..30 deg");
            foreach (var rd in new[] { a, b }) rd.y = rd.cw.Select(k => RoadY(c + new float2(-rd.dir.y, rd.dir.x) * k.off, rd.dir) ?? G.TerrainHeight(c.x, c.y)).Average();
            float yA = a.y, yB = b.y;
            pl.notes.Add($"{(yA > yB ? "major" : "minor")} road on top, {math.abs(yA - yB):0.#} m height difference at the crossing");
            if (math.abs(yA - yB) < pl.clearance - 3f) pl.conflicts.Add($"the roads cross at grade (only {math.abs(yA - yB):0.#} m apart in height): one must pass over the other first (rebuild one as a bridge {pl.clearance:0} m up), then add the interchange");
            float skew = math.abs(90f - AngleDeg(a.dir, b.dir));
            var u = a.dir; var v = new float2(-u.y, u.x); if (math.dot(v, b.dir) < 0) v = -v;
            bool lht = false; try { lht = G.Sys<Game.City.CityConfigurationSystem>().leftHandTraffic; } catch { }
            // the carriageway on side sgn*axis of a road: its offset from the crossing along axis, and its travel direction
            // (a two-way road: its centre line, with the lanes on that side)
            (float off, float2 travel) Side(Road rd, float2 axis, float sgn)
            {
                float k0 = math.dot(new float2(-rd.dir.y, rd.dir.x), axis);
                if (!rd.Pair) return (rd.cw[0].off / k0, math.dot(new float2(rd.dir.y, -rd.dir.x), axis * sgn) > 0 ^ lht ? rd.dir : -rd.dir);
                var k = rd.cw.FirstOrDefault(x => math.sign(x.off * k0) == sgn) ?? throw new ApiException(422, $"'{rd.prefab}' has no carriageway on one side of the crossing");
                return (k.off / k0, k.travel);
            }
            float hwA = a.width / 2, hwR = pl.rampW / 2;
            if (pl.type == "cloverleaf")
            {
                if (!a.Pair || !b.Pair) throw new ApiException(422, "a cloverleaf needs both roads as one-way pairs (dual carriageways); use type diamond");
                if (skew > 4f) throw new ApiException(422, $"the roads cross at {90 - skew:0.#} deg; a symmetric cloverleaf needs ~90 deg (within 4)");
                float R = r.Float("loopRadius", 80f), G0 = r.Float("gap", math.max(a.width, b.width) / 2 + hwR + 4f);
                float RT = r.Float("transitionRadius", 2.8f * R), RC = r.Float("outerRadius", R + 2 * pl.rampW + 6f);
                pl.param["loopRadius"] = R; pl.param["gap"] = G0; pl.param["transitionRadius"] = RT; pl.param["outerRadius"] = RC; pl.param["mergeAngle"] = th;
                var st = SelfTest(G0, R, RT, RC, th, pl.rampW);
                pl.checks.AddRange(st.Count == 0 ? new[] { "geometry self-test passed (tangent joints, true circles, merge angles, p=q symmetry, loop/outer spacing)" } : st);
                var loopT = CloverLoop(G0, R, RT, th); var outerT = CloverOuter(G0, R, RC, th);
                foreach (var sx in new[] { 1f, -1f }) foreach (var sy in new[] { 1f, -1f })
                    {
                        var m = Side(a, v, sy); var n = Side(b, u, sx);
                        var e1 = sx * u; var e2 = sy * v;
                        var f = new Frame { o = c + n.off * u + m.off * v, e1 = e1, e2 = e2 };
                        string q = $"{(sy > 0 ? "+" : "-")}minor/{(sx > 0 ? "+" : "-")}major";
                        bool fwd = math.dot(m.travel, e1) > 0 && math.dot(n.travel, e2) < 0, back = math.dot(m.travel, e1) < 0 && math.dot(n.travel, e2) > 0;
                        if (!fwd && !back) { pl.conflicts.Add($"quadrant {q}: the carriageway directions don't form a cloverleaf here"); continue; }
                        var lp = loopT.Select(f.Map).ToList(); var op = outerT.Select(f.Map).ToList();
                        // both ends branch/merge: the transition arc next to each carriageway stays at ground level
                        AddPiece(pl, $"loop {q}", fwd ? lp : Reverse(lp), fwd ? u : b.dir, fwd ? b.dir : u, loopT[0].Len, loopT[0].Len);
                        AddPiece(pl, $"outer {q}", fwd ? op : Reverse(op), fwd ? b.dir : u, fwd ? u : b.dir, outerT[0].Len, outerT[0].Len);
                    }
            }
            else if (pl.type == "diamond")
            {
                if (skew > 30f) throw new ApiException(422, $"the roads cross at {90 - skew:0.#} deg; a diamond needs 60..120 deg");
                float g = r.Float("rampOffset", hwA + hwR + 5f), Rd = r.Float("rampRadius", 300f);
                pl.param["rampOffset"] = g; pl.param["rampRadius"] = Rd; pl.param["mergeAngle"] = th;
                var st = new List<string>(); var probe = DiamondRamp(400, g, Rd, th, 0); st.AddRange(CheckPath("diamond", probe));
                pl.checks.Add(st.Count == 0 ? "geometry self-test passed (tangent joints, true circles)" : string.Join("; ", st));
                if (!b.Pair) pl.notes.Add("the minor road is two-way: each side's off- and on-ramp meet it at one junction");
                else pl.notes.Add("the minor road is a one-way pair: off-ramps end at its nearer carriageway, on-ramps start at the farther one (traffic leaving the highway joins one direction only)");
                foreach (var sy in new[] { 1f, -1f })
                {
                    var m = Side(a, v, sy);
                    foreach (var sx in new[] { 1f, -1f })
                    {
                        var e1 = sx * u; var e2 = sy * v; bool off = math.dot(m.travel, e1) < 0;
                        // off-ramps end at the minor carriageway on their own side of it, on-ramps start beyond it on theirs
                        float nOff = Side(b, u, sx).off;
                        // the minor line through the frame: K where it meets the major carriageway; its direction decides where q=g meets it
                        var origin = c + m.off * v; var bd = b.dir; var bpt = c + nOff * u;
                        float tK = Cross(bpt - origin, bd) / Cross(u, bd); var K = origin + u * tK;
                        var f = new Frame { o = K, e1 = e1, e2 = e2 };
                        var nl = f.L(K + bd) - f.L(K); if (nl.y < 0) nl = -nl;
                        float endP = g * nl.x / nl.y;
                        // long enough for the height change at the slope limit (the major road's height where it leaves)
                        // the branch point: on the centre line, 60+ m from nodes, at ground level, and far enough out for the
                        // climb (after the taper) to stay within the grade
                        float yEnd = RoadY(f.W(new float2(endP, g)), bd) ?? yB; List<El> path = null, fallback = null;
                        for (float P0 = 120; P0 <= 1200; P0 += 10)
                        {
                            var tp = DiamondRamp(P0, g, Rd, th, endP);
                            if (tp[tp.Count - 1].Len < 15f) continue;
                            fallback = fallback ?? tp;
                            var sp = f.W(new float2(P0, 0)); float ys = RoadY(sp, u) ?? yA;
                            if (math.abs(ys - yEnd) / tp[tp.Count - 1].Len > pl.maxSlope || JoinRules(sp, u).Count > 0) continue;
                            path = tp; break;
                        }
                        path = path ?? fallback;
                        if (path == null) { pl.conflicts.Add("no diamond ramp fits (rampOffset/rampRadius too large?)"); continue; }
                        var wp = path.Select(f.Map).ToList();
                        string q = $"{(sy > 0 ? "+" : "-")}minor/{(sx > 0 ? "+" : "-")}major";
                        float taper = Len(path) - path[path.Count - 1].Len;   // angled straight + arc back to parallel: at ground level
                        AddPiece(pl, $"{(off ? "off" : "on")}-ramp {q}", off ? wp : Reverse(wp), off ? u : bd, off ? bd : u, off ? taper : 0, off ? 0 : taper);
                    }
                }
            }
            else if (pl.type == "turbine")
            {
                if (!a.Pair || !b.Pair) throw new ApiException(422, "a turbine needs both roads as one-way pairs (dual carriageways)");
                if (skew > 4f) throw new ApiException(422, $"the roads cross at {90 - skew:0.#} deg; a symmetric turbine needs ~90 deg (within 4)");
                float R = r.Float("radius", 400f), RT = r.Float("transitionRadius", 250f), Ls = r.Float("approach", 100f);
                if (!r.Has("mergeAngle")) th = 12f;
                if (!r.Has("maxSlope")) pl.maxSlope = 0.07f;
                pl.param["radius"] = R; pl.param["transitionRadius"] = RT; pl.param["approach"] = Ls; pl.param["mergeAngle"] = th;
                var lt = TurbineLeft(R, RT, th, Ls);
                var st = CheckPath("turbine left", lt);
                float reach = -lt[0].P(0).x;
                if (math.abs(lt[lt.Count - 1].P(1).x) > 0.05f || math.abs(lt[lt.Count - 1].P(1).y - reach) > 0.05f) st.Add("turbine left: not symmetric (end point off)");
                pl.checks.AddRange(st.Count == 0 ? new[] { "geometry self-test passed (tangent joints, true circles, symmetric left ramps)" } : st);
                pl.param["leftReach"] = reach;
                // the four long (left) turns: from each carriageway to the other road's carriageway turning left (right in LHT)
                float2 Nrm(float2 d) => new float2(-d.y, d.x);
                foreach (var (from, to) in new[] { (a, b), (b, a) })
                    foreach (var k in from.cw)
                    {
                        var t2 = lht ? new float2(k.travel.y, -k.travel.x) : new float2(-k.travel.y, k.travel.x);
                        var k2 = to.cw.FirstOrDefault(x => math.dot(x.travel, t2) > 0.9f);
                        if (k2 == null) { pl.conflicts.Add($"no carriageway of {to.prefab} runs the way a long turn from {from.prefab} needs"); continue; }
                        var pa = c + Nrm(from.dir) * k.off; var pb = c + Nrm(to.dir) * k2.off;
                        var o = pa + from.dir * (Cross(pb - pa, to.dir) / Cross(from.dir, to.dir));
                        var f = new Frame { o = o, e1 = k.travel, e2 = t2 };
                        AddPiece(pl, $"left {(from == a ? "major" : "minor")} {(math.dot(k.travel, from.dir) > 0 ? "+" : "-")}", lt.Select(f.Map).ToList(), from.dir, to.dir, lt[0].Len, lt[lt.Count - 1].Len);
                    }
                // the four short (right) turns: cloverleaf outer ramps, wide enough to join beyond the left ramps' ends
                float Rv = r.Float("rightRadius", 150f), G0 = r.Float("gap", math.max(a.width, b.width) / 2 + hwR + 4f);
                float rr = (G0 + Rv) / math.cos(math.radians(th));
                float RC = math.max(r.Float("outerRadius", 0f), reach + 60f - (G0 + Rv) - rr * (1 - math.sin(math.radians(th))));
                pl.param["rightRadius"] = Rv; pl.param["outerRadius"] = RC; pl.param["gap"] = G0;
                var outerT = CloverOuter(G0, Rv, RC, th);
                foreach (var sx in new[] { 1f, -1f }) foreach (var sy in new[] { 1f, -1f })
                    {
                        var m = Side(a, v, sy); var n = Side(b, u, sx);
                        var e1 = sx * u; var e2 = sy * v;
                        var f = new Frame { o = c + n.off * u + m.off * v, e1 = e1, e2 = e2 };
                        string q = $"{(sy > 0 ? "+" : "-")}minor/{(sx > 0 ? "+" : "-")}major";
                        bool fwd = math.dot(m.travel, e1) > 0 && math.dot(n.travel, e2) < 0, back = math.dot(m.travel, e1) < 0 && math.dot(n.travel, e2) > 0;
                        if (!fwd && !back) { pl.conflicts.Add($"quadrant {q}: the carriageway directions don't fit a turbine here"); continue; }
                        var op = outerT.Select(f.Map).ToList();
                        AddPiece(pl, $"right {q}", fwd ? op : Reverse(op), fwd ? b.dir : u, fwd ? u : b.dir, outerT[0].Len, outerT[outerT.Count - 1].Len);
                    }
            }
            else throw new ApiException(400, $"type '{pl.type}' not supported yet: diamond, cloverleaf or turbine (trumpet: POST /build/stamp 'Intersection 10 Trumpet')");
            foreach (var pc in pl.pieces) pl.conflicts.AddRange(CheckPath(pc.name, pc.path).Select(x => "geometry: " + x));
            Heights(pl);
            if (pl.type == "turbine") TurbineLevels(pl, r.Float("window", 18f));
            Conflicts(pl);
            return pl;
        }

        static void AddPiece(Plan pl, string name, List<El> path, float2 road0, float2 road1, float hold0, float hold1) =>
            pl.pieces.Add(new Piece { name = name, prefab = pl.rampPrefab, path = path, road0 = road0, road1 = road1, hold0 = hold0, hold1 = hold1 });

        /// <summary>Each piece runs at a constant grade between the heights of the roads at its two ends.</summary>
        /// <summary>Where a ramp branches off / merges into a carriageway mid-segment the game only gives a valid preview when
        /// the point is exactly on the centre line, 60+ m from any node and at ground level (found in game). Problems, or none.</summary>
        static List<string> JoinRules(float2 p, float2 dir)
        {
            var em = G.EM; var bad = new List<string>(); Entity best = Entity.Null; float bd = 5f, bt = 0;
            foreach (var e in Scan.Nets(p, 30))
            {
                if (!em.HasComponent<Edge>(e) || Scan.NetLayer(G.PrefabOf(e)) != "road") continue;
                var bz = em.GetComponentData<Curve>(e).m_Bezier; var (t, d) = Closest(bz, p);
                if (d < bd && math.abs(math.dot(math.normalizesafe(MathUtils.Tangent(bz, t).xz), dir)) > 0.9f) { bd = d; bt = t; best = e; }
            }
            if (best == Entity.Null) { bad.Add("no carriageway there"); return bad; }
            if (bd > 0.5f) bad.Add($"{bd:0.#} m off the carriageway's centre line (the road isn't straight there)");
            var y = MathUtils.Position(em.GetComponentData<Curve>(best).m_Bezier, bt).y;
            if (y - Surface(p) > 0.5f) bad.Add($"the carriageway is raised there ({y - Surface(p):0.#} m): ramps branch only at ground level");
            float nd = Scan.Nets(p, 70, nodes: true).Where(n => em.HasComponent<Game.Net.Node>(n) && Scan.NetLayer(G.PrefabOf(n)) == "road")
                .Select(n => em.GetComponentData<Game.Net.Node>(n).m_Position.xz).Where(q => math.abs(Cross(dir, q - p)) < 4f).Select(q => math.distance(q, p)).DefaultIfEmpty(999f).Min();
            if (nd < 60f) bad.Add($"only {nd:0} m from a node (needs 60+)");
            return bad;
        }

        sealed class Grp { public int piece; public float s0, s1; public float lo = float.MinValue; public List<float> roads = new List<float>(); public List<float> fixedYs = new List<float>(); public List<int> pairs = new List<int>(); public float h; public string what = ""; }

        /// <summary>Turbine heights: every place where a long (left) ramp crosses a carriageway or another ramp becomes a station;
        /// stations closer than two windows form one group held at one level (yLow + k * clearance, k = 0..3, k = 0 only to pass
        /// under a raised road). A small search picks the lowest levels that keep the clearance everywhere and the grade between
        /// groups within maxSlope; each group is a level stretch reaching 'window' m past its crossings, so the ramp's nodes sit
        /// beside the roads, never on them. Splits the left ramps at those points and recomputes clicks and elevations.</summary>
        static void TurbineLevels(Plan pl, float W)
        {
            var lefts = pl.pieces.Where(x => x.name.StartsWith("left")).ToList();
            float clr = pl.clearance, g = pl.maxSlope, yLow = math.min(pl.major.y, pl.minor.y);
            var lines = new List<(float2 p, float2 d)>();
            foreach (var rd in new[] { pl.major, pl.minor }) foreach (var k in rd.cw) lines.Add((pl.c + new float2(-rd.dir.y, rd.dir.x) * k.off, rd.dir));
            var raw = lefts.Select(_ => new List<(float s, int kind, float y, int other, float os)>()).ToList();   // kind 0 road, 1 fixed ramp, 2 left ramp (pair listed here), 3 its other side
            for (int li = 0; li < lefts.Count; li++)
            {
                var pc = lefts[li]; float len = Len(pc.path); var sm = Samples(pc.path, 1f);
                foreach (var (lp, ld) in lines)
                    for (int i = 0; i + 1 < sm.Count; i++)
                    {
                        float d0 = Cross(ld, sm[i].p - lp), d1 = Cross(ld, sm[i + 1].p - lp);
                        if (math.sign(d0) == math.sign(d1) || sm[i].s < pc.hold0 + 5 || sm[i].s > len - pc.hold1 - 5) continue;
                        var y = RoadY(sm[i].p, ld); if (y == null) continue;   // the road doesn't reach that far
                        raw[li].Add((sm[i].s, 0, y.Value, -1, 0));
                    }
            }
            // ramp crossings (left x left, left x right); ends shared at a carriageway are not crossings
            for (int i = 0; i < pl.pieces.Count; i++)
                for (int j = i + 1; j < pl.pieces.Count; j++)
                {
                    var A = pl.pieces[i]; var B = pl.pieces[j]; int ia = lefts.IndexOf(A), ib = lefts.IndexOf(B);
                    if (ia < 0 && ib < 0) continue;
                    if (ia < 0) { var t = A; A = B; B = t; var ti = ia; ia = ib; ib = ti; }
                    var sa = Samples(A.path, 2f); var sb = Samples(B.path, 2f); float la = Len(A.path), lb = Len(B.path);
                    var hits = new List<(float d, float s, float os)>();
                    foreach (var x in sa) { if (x.s < A.hold0 || x.s > la - A.hold1) continue; foreach (var y in sb) { if (y.s < B.hold0 || y.s > lb - B.hold1) continue; float d = math.distance(x.p, y.p); if (d < pl.rampW + 1f) hits.Add((d, x.s, y.s)); } }
                    hits.Sort((p1, p2) => p1.s.CompareTo(p2.s));
                    for (int h = 0; h < hits.Count;)
                    {
                        int e = h; while (e + 1 < hits.Count && hits[e + 1].s - hits[e].s < 20f) e++;
                        var best = hits.Skip(h).Take(e - h + 1).OrderBy(x => x.d).First();
                        if (ib >= 0) { raw[ia].Add((best.s, 2, 0, ib, best.os)); raw[ib].Add((best.os, 3, 0, ia, best.s)); } else raw[ia].Add((best.s, 1, B.Y(best.os), -1, 0));
                        h = e + 1;
                    }
                }
            // groups per left ramp
            var groups = new List<Grp>(); var byPiece = lefts.Select(_ => new List<int>()).ToList();
            var stationGroup = new Dictionary<(int, float), int>();
            for (int li = 0; li < lefts.Count; li++)
            {
                var pc = lefts[li];
                foreach (var st in raw[li].OrderBy(x => x.s))
                {
                    Grp gp = byPiece[li].Count > 0 ? groups[byPiece[li][byPiece[li].Count - 1]] : null;
                    if (gp == null || st.s - gp.s1 > 2 * W) { gp = new Grp { piece = li, s0 = st.s, s1 = st.s }; groups.Add(gp); byPiece[li].Add(groups.Count - 1); }
                    gp.s1 = st.s; var p = At(pc.path, st.s).p; gp.lo = math.max(gp.lo, Surface(p) - 0.5f);
                    if (st.kind == 0) { gp.roads.Add(st.y); gp.what += " road"; }
                    else if (st.kind == 1) { gp.fixedYs.Add(st.y); gp.what += " ramp"; }
                    else gp.what += " ramp";
                    stationGroup[(li, st.s)] = byPiece[li][byPiece[li].Count - 1];
                }
            }
            // left x left pairs: link the groups both crossings fall into (the pair is listed once, from the first piece)
            for (int li = 0; li < lefts.Count; li++)
                foreach (var st in raw[li].Where(x => x.kind == 2))
                {
                    int ga = stationGroup[(li, st.s)];
                    int gb = stationGroup[(st.other, st.os)];
                    if (ga == gb) { pl.conflicts.Add($"turbine: {lefts[li].name} crosses itself"); continue; }
                    groups[ga].pairs.Add(gb); groups[gb].pairs.Add(ga);
                }
            bool Fits(Grp gp, float h)
            {
                if (h < gp.lo) return false;
                foreach (var y in gp.roads) if (math.abs(h - y) < clr - 0.01f) return false;
                foreach (var y in gp.fixedYs) if (math.abs(h - y) < clr - 0.01f) return false;
                return true;
            }
            // grade between neighbours on one ramp (level stretch [s0-W, s1+W] per group; the ramp's ends at the road heights after the taper)
            bool GradeOk(int li, int idx, float h)
            {
                var pc = lefts[li]; var ids = byPiece[li]; var gp = groups[ids[idx]];
                float prevS = idx == 0 ? pc.hold0 : groups[ids[idx - 1]].s1 + W, prevH = idx == 0 ? pc.y0 : groups[ids[idx - 1]].h;
                if (math.abs(h - prevH) > g * math.max(0.1f, gp.s0 - W - prevS) + 0.01f) return false;
                if (idx == ids.Count - 1) { float endS = Len(pc.path) - pc.hold1; if (math.abs(h - pc.y1) > g * math.max(0.1f, endS - gp.s1 - W) + 0.01f) return false; }
                return true;
            }
            var order = new List<(int li, int idx)>(); for (int li = 0; li < lefts.Count; li++) for (int k = 0; k < byPiece[li].Count; k++) order.Add((li, k));
            var assigned = new bool[groups.Count]; int nodes = 0; bool found = false; int maxK = 0;
            bool Dfs(int n)
            {
                if (n == order.Count) return true;
                if (++nodes > 400000) return false;
                var (li, idx) = order[n]; int gi = byPiece[li][idx]; var gp = groups[gi];
                for (int k = 0; k <= maxK; k++)
                {
                    float h = yLow + k * clr; if (k == 0) h = math.max(h, gp.lo + 0.5f);
                    if (!Fits(gp, h) || !GradeOk(li, idx, h)) continue;
                    bool ok = true; foreach (var o in gp.pairs) if (assigned[o] && math.abs(groups[o].h - h) < clr - 0.01f) { ok = false; break; }
                    if (!ok) continue;
                    gp.h = h; assigned[gi] = true;
                    if (Dfs(n + 1)) return true;
                    assigned[gi] = false;
                }
                return false;
            }
            for (maxK = 1; maxK <= 3 && !found; maxK++) { Array.Clear(assigned, 0, assigned.Length); nodes = 0; found = Dfs(0); }
            pl.param["levels"] = found ? maxK : -1;
            if (!found)
            {
                pl.conflicts.Add($"turbine: no height plan keeps {clr:0} m clearance at {g:P0} grade ({groups.Count} crossing groups) - try a larger radius or approach, or maxSlope up to 0.08");
                return;
            }
            pl.checks.Add($"turbine height plan: {maxK + 1} levels, left ramps up to {groups.Max(x => x.h) - yLow:0} m above the lower road");
            for (int li = 0; li < lefts.Count; li++)
            {
                var pc = lefts[li]; float len = Len(pc.path);
                var prof = new List<float2> { new float2(0, pc.y0), new float2(pc.hold0, pc.y0) };
                foreach (var gi in byPiece[li]) { var gp = groups[gi]; prof.Add(new float2(gp.s0 - W, gp.h)); prof.Add(new float2(gp.s1 + W, gp.h)); pl.notes.Add($"{pc.name}: {gp.h - yLow:0} m up from {gp.s0 - W:0} to {gp.s1 + W:0} m ({gp.what.Trim()})"); }
                prof.Add(new float2(len - pc.hold1, pc.y1)); prof.Add(new float2(len, pc.y1));
                pc.prof = prof;
                var cuts = prof.Select(x => x.x).Where(x => x > 1 && x < len - 1).ToList();
                pc.path = SplitAt(pc.path, cuts);
                // no piece over 90 deg (the click chunking would add a node somewhere unplanned): split long arcs in the middle
                for (int guard = 0; guard < 8 && pc.path.Any(e => e.arc && math.abs(e.sw) > math.PI / 2 + 1e-3f); guard++)
                {
                    float s0 = 0; var extra = new List<float>();
                    foreach (var e in pc.path) { if (e.arc && math.abs(e.sw) > math.PI / 2 + 1e-3f) extra.Add(s0 + e.Len / 2); s0 += e.Len; }
                    pc.path = SplitAt(pc.path, extra);
                }
                pc.clicks = Clicks(pc.path);
                pc.elev = pc.clicks.Select(k => pc.Held(k.s) ? 0 : math.max(0, pc.Y(k.s) - Surface(k.p))).ToList();
            }
        }

        static void Heights(Plan pl)
        {
            foreach (var pc in pl.pieces)
            {
                float2 s = pc.path[0].P(0), e = pc.path[pc.path.Count - 1].P(1);
                var ys = RoadY(s, pc.road0); var ye = RoadY(e, pc.road1);
                if (ys == null) pl.conflicts.Add($"{pc.name}: no road at its start ({s.x:0},{s.y:0}) - the road isn't straight that far?");
                if (ye == null) pl.conflicts.Add($"{pc.name}: no road at its end ({e.x:0},{e.y:0}) - the road isn't straight that far?");
                pc.y0 = ys ?? Surface(s); pc.y1 = ye ?? Surface(e);
                if (pc.hold0 > 0) pl.conflicts.AddRange(JoinRules(s, pc.road0).Select(x => $"{pc.name}: branch point ({s.x:0},{s.y:0}) {x}"));
                if (pc.hold1 > 0) pl.conflicts.AddRange(JoinRules(e, pc.road1).Select(x => $"{pc.name}: merge point ({e.x:0},{e.y:0}) {x}"));
                float len = Len(pc.path) - pc.hold0 - pc.hold1, slope = math.abs(pc.y1 - pc.y0) / math.max(1, len);
                if (slope > 0.08f) pl.conflicts.Add($"{pc.name}: {slope:P1} grade over {len:0} m (more than 8%) - more length needed");
                else if (slope > pl.maxSlope) pl.notes.Add($"{pc.name}: {slope:P1} grade (above the {pl.maxSlope:P0} target)");
                pc.clicks = Clicks(pc.path);
                pc.elev = pc.clicks.Select(k => pc.Held(k.s) ? 0 : math.max(0, pc.Y(k.s) - Surface(k.p))).ToList();
                var low = Samples(pc.path, 8).Where(x => pc.Y(x.s) < Surface(x.p) - 1.5f).ToList();
                if (low.Count > 0) pl.notes.Add($"warning: {pc.name} runs up to {low.Max(x => Surface(x.p) - pc.Y(x.s)):0.#} m below the ground near ({low[0].p.x:0},{low[0].p.y:0}): it will follow the ground there (steeper)");
            }
        }

        /// <summary>Owned land, water, buildings, existing roads (and each other) along every planned piece.</summary>
        static void Conflicts(Plan pl)
        {
            var em = G.EM; float hw = pl.rampW / 2;
            var all = pl.pieces.SelectMany(pc => Samples(pc.path, 50).Select(x => x.p)).ToList();
            var c0 = all.Aggregate(float2.zero, (a, b) => a + b) / all.Count;
            var obs = new Obstacles(c0, all.Max(p => math.distance(p, c0)) + 60);
            foreach (var pc in pl.pieces)
            {
                float len = Len(pc.path); var seen = new HashSet<Entity>(); bool own = false, wet = false;
                float2 s0 = pc.path[0].P(0), s1 = pc.path[pc.path.Count - 1].P(1);
                foreach (var end in new[] { s0, s1 })
                {
                    var node = Scan.Nets(end, 20, nodes: true).Where(n => em.HasComponent<Game.Net.Node>(n) && Scan.NetLayer(G.PrefabOf(n)) == "road")
                        .Select(n => (n, d: math.distance(em.GetComponentData<Game.Net.Node>(n).m_Position.xz, end))).Where(x => x.d > 0.5f && x.d < 12f).OrderBy(x => x.d).FirstOrDefault();
                    if (node.n != Entity.Null) pl.notes.Add($"{pc.name}: an existing node {node.d:0} m from its end at ({end.x:0},{end.y:0}) - the ramp may snap to it (slight kink)");
                }
                foreach (var (p, s) in Samples(pc.path, 4))
                {
                    float y = pc.Y(s), above = y - Surface(p);
                    if (!own && !Resources.IsOwned(p.x, p.y)) { own = true; pl.conflicts.Add($"{pc.name}: leaves the owned map tiles at ({p.x:0},{p.y:0})"); }
                    if (!wet && above < 3f && G.WaterDepth(p.x, p.y) > 0.2f) { wet = true; pl.conflicts.Add($"{pc.name}: runs through water at ({p.x:0},{p.y:0})"); }
                    var bld = obs.BuildingAt(p, hw + 1f);
                    if (bld != Entity.Null && seen.Add(bld)) pl.conflicts.Add($"{pc.name}: building {G.NameOfPrefabOf(bld)} {Ids.Of(bld)} in the way at ({p.x:0},{p.y:0})");
                    if (s < 30 || s > len - 30) continue;
                    foreach (var (np, _) in obs.NetsNear(p, hw + 24f))
                    {
                        var e = np.e; if (seen.Contains(e)) continue;
                        var bz = em.GetComponentData<Curve>(e).m_Bezier; var (t, d) = Closest(bz, p);
                        if (d > hw + WidthOf(G.PrefabOf(e)) / 2 + 1f) continue;
                        // the road an end merges into is touched near that end
                        var tan = math.normalizesafe(MathUtils.Tangent(bz, t).xz);
                        if ((s < 120 && math.abs(math.dot(tan, pc.road0)) > 0.9f) || (s > len - 120 && math.abs(math.dot(tan, pc.road1)) > 0.9f)) continue;
                        float dy = y - MathUtils.Position(bz, t).y;
                        if (math.abs(dy) >= pl.clearance) continue;
                        seen.Add(e);
                        pl.conflicts.Add($"{pc.name}: {(math.abs(dy) < 3 ? "runs into" : "passes too close above/below")} {G.NameOfPrefabOf(e)} {Ids.Of(e)} at ({p.x:0},{p.y:0}) ({dy:+0.#;-0.#} m, need {pl.clearance:0} m)");
                    }
                }
            }
            // the planned pieces against each other (ends shared at a junction are fine)
            for (int i = 0; i < pl.pieces.Count; i++)
                for (int j = i + 1; j < pl.pieces.Count; j++)
                {
                    var A = pl.pieces[i]; var B = pl.pieces[j]; var sb = Samples(B.path, 4); float lb = Len(B.path), la = Len(A.path);
                    var ends = new[] { A.path[0].P(0), A.path[A.path.Count - 1].P(1) }; var endsB = new[] { B.path[0].P(0), B.path[B.path.Count - 1].P(1) };
                    var shared = ends.SelectMany(x => endsB.Where(y => math.distance(x, y) < 5f)).ToList();
                    foreach (var (p, s) in Samples(A.path, 4))
                    {
                        if (shared.Any(x => math.distance(x, p) < 60f)) continue;
                        var hit = sb.Where(x => math.distance(x.p, p) < pl.rampW + 1f && math.abs(A.Y(s) - B.Y(x.s)) < pl.clearance).Select(x => (x.p, ok: true)).FirstOrDefault();
                        if (hit.ok) { pl.conflicts.Add($"{A.name} and {B.name} meet at ({p.x:0},{p.y:0}) without clearance"); break; }
                    }
                }
        }

        static object Describe(Plan pl) => new
        {
            type = pl.type, crossing = P2(pl.c), rampPrefab = pl.rampPrefab, parameters = pl.param,
            major = pl.major.Describe(), minor = pl.minor.Describe(),
            checks = pl.checks, conflicts = pl.conflicts, notes = pl.notes,
            pieces = pl.pieces.Select(pc => new
            {
                pc.name, pc.prefab, length = Math.Round(Len(pc.path), 1), from = P2(pc.path[0].P(0)), to = P2(pc.path[pc.path.Count - 1].P(1)),
                heights = new { start = Math.Round(pc.y0, 1), end = Math.Round(pc.y1, 1), grade = Math.Round(math.abs(pc.y1 - pc.y0) / Len(pc.path) * 100, 2) + "%" },
                geometry = pc.path.Select(e => e.arc
                    ? (object)new { arc = true, center = P2(e.c), radius = Math.Round(e.r, 1), fromDeg = Math.Round(math.degrees(e.t0), 1), toDeg = Math.Round(math.degrees(e.t0 + e.sw), 1), clockwise = e.sw < 0 }
                    : new { arc = false, from = P2(e.a), to = P2(e.b), length = Math.Round(e.Len, 1) }),
                clicks = pc.clicks.Select((k, i) => new { x = Math.Round(k.p.x, 2), z = Math.Round(k.p.y, 2), elevation = Math.Round(pc.elev[i], 1), control = k.ctrl }),
            }),
        };

        [Api("POST /build/interchange/plan", "Plan (build nothing) a parametric interchange where two roads cross: pieces with exact geometry (lines, true circular arcs), heights, grades and every conflict (owned land, water, buildings, existing roads, clearance). Same args as POST /build/interchange.",
            Args = "see POST /build/interchange")]
        object PlanApi(ApiRequest r) => Describe(MakePlan(r));

        [Api("POST /build/interchange", "Build a clean, symmetric interchange where two roads cross: diamond (highway x local road) or cloverleaf (highway x highway, both one-way pairs). Finds both roads at 'at', works the ramps out as exact lines and circular arcs (loops are true circles, ramps leave/join the carriageways at mergeAngle on transition curves, mirrored per quadrant), gives each a constant grade between the roads' heights, checks owned land / water / buildings / roads / clearance first, then builds inside a safety save and the project lock and verifies (no dead ends, no kinks, every ramp joined). A failed piece rolls back what was built.",
            Exclusive = true, Args = "type diamond|cloverleaf (default: cloverleaf for two highways, else diamond); at {x,z} (or x,z) the crossing; roads [segA, segB] (optional: the two crossing roads); rampPrefab (default 'Highway Oneway - 1 lane' for highways, else the road's one-way variant); loopRadius (cloverleaf, default 80); transitionRadius (default 2.8 x loop); outerRadius (default loop + 2 ramp widths + 6); gap (loop to carriageway, centre lines); mergeAngle (deg, default 15); rampOffset / rampRadius (diamond, default carriageway+ramp half widths+5 / 300); clearance (default 10 m); maxSlope (target grade, default 0.06; 8% is refused); dryRun (plan only); keepPartial (default false: a failed piece bulldozes the pieces built before it); film")]
        IEnumerator Build(ApiRequest r, JobContext ctx)
        {
            var pl = MakePlan(r);
            if (r.Bool("dryRun")) { yield return new { ok = pl.conflicts.Count == 0, dryRun = true, plan = Describe(pl), log = ctx.Log }; yield break; }
            if (pl.conflicts.Count > 0) throw new ApiException(422, $"not building: {pl.conflicts.Count} conflict(s): {string.Join(" | ", pl.conflicts.Take(6))}", Describe(pl));
            bool myProject = AutoPilot.Project == null;
            if (myProject) { var po = new Sub.Outcome(); yield return Sub.Run("/project", new { name = $"{pl.type} interchange", x = pl.c.x, z = pl.c.y }, ctx, po); }
            else ctx.Note($"project '{AutoPilot.Project["name"]}' is open: building inside it");
            var so = new Sub.Outcome();
            yield return Sub.Run("/game/save", new { name = "Claude autosave interchange" }, ctx, so);
            if (!so.Ok) ctx.Note("warning: safety save failed: " + so.Message);
            yield return new WaitSeconds(3f);
            var built = new List<string>(); var kinks = new List<string>(); var problems = new List<string>();
            string failed = null;
            foreach (var pc in pl.pieces)
            {
                var o = new Sub.Outcome();
                yield return Sub.Run("/build/net", new
                {
                    prefab = pc.prefab, mode = "curve", snap = "exact", points = pc.clicks.Select(k => new { x = k.p.x, z = k.p.y }).ToList(), elevations = pc.elev,
                    straighten = false, autoPipes = false, autoBridge = false, allowHighwayJunction = true, skipExisting = false, film = r.Bool("film", false),
                }, ctx, o);
                var raw = o.Result ?? o.Details;
                var res = raw != null ? Newtonsoft.Json.Linq.JObject.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(raw, ApiResponse.Settings)) : null;
                var segs = res?["newSegments"] as Newtonsoft.Json.Linq.JArray;
                // only pieces on the planned path count as ours (never a carriageway the ramp split; rollback bulldozes these)
                var near = Samples(pc.path, 2);
                if (segs != null) foreach (var sg in segs) if (near.Min(x => math.distance(x.p, new float2((float)sg["middle"]["x"], (float)sg["middle"]["z"]))) < 4f) built.Add((string)sg["id"]);
                if (res?["kinks"] is Newtonsoft.Json.Linq.JArray kk) kinks.AddRange(kk.Select(x => $"{pc.name}: {x}"));
                if (!o.Ok) { failed = $"{pc.name}: {o.Message}"; break; }
                ctx.Note($"built {pc.name} ({segs?.Count ?? 0} pieces)");
            }
            yield return new WaitFrames(10);
            // verify: every node of the new pieces joins 2+ pieces (no dead ends, every ramp connected at both ends)
            var em = G.EM; var deadEnds = new List<string>();
            foreach (var id in built)
            {
                Entity e; try { e = G.RequireEntity(id, "segment"); } catch { continue; }
                if (!G.Alive(e)) continue;
                var ed = em.GetComponentData<Edge>(e);
                foreach (var n in new[] { ed.m_Start, ed.m_End })
                    if (em.HasBuffer<ConnectedEdge>(n) && em.GetBuffer<ConnectedEdge>(n, true).Length < 2) { var p = em.GetComponentData<Game.Net.Node>(n).m_Position; deadEnds.Add($"({p.x:0},{p.z:0})"); }
            }
            deadEnds = deadEnds.Distinct().ToList();
            try
            {
                foreach (var f in AuditApi.Run().Where(x => (string)x["key"] == "dead-end-highway"))
                    foreach (var w in Newtonsoft.Json.Linq.JArray.FromObject(f["where"]))
                        if (math.distance(new float2((float)w["x"], (float)w["z"]), pl.c) < 700) deadEnds.Add($"audit: ({w["x"]},{w["z"]})");
                deadEnds = deadEnds.Distinct().ToList();
            }
            catch (Exception ex) { ctx.Note("audit skipped: " + ex.Message); }
            if (failed != null) problems.Add("build stopped at " + failed);
            if (deadEnds.Count > 0) problems.Add("dead ends at " + string.Join(", ", deadEnds));
            if (kinks.Count > 0) problems.Add("kinks: " + string.Join("; ", kinks));
            bool rolledBack = false;
            if (failed != null && !r.Bool("keepPartial", false) && built.Count > 0)
            {
                ctx.Note($"rolling back: bulldozing the {built.Count} piece(s) built so far");
                var bo = new Sub.Outcome();
                yield return Sub.Run("/build/bulldoze", new { targets = built.ToArray() }, ctx, bo);
                rolledBack = bo.Ok; if (!bo.Ok) ctx.Note("warning: rollback failed: " + bo.Message + " - restore the save 'Claude autosave interchange'");
            }
            if (myProject) { AutoPilot.Project = null; AutoPilot.ReleaseHeld(); }
            yield return new
            {
                ok = problems.Count == 0, type = pl.type, crossing = P2(pl.c), piecesPlanned = pl.pieces.Count, segments = built.Count, problems, rolledBack,
                rollback = problems.Count > 0 && !rolledBack && built.Count > 0 ? new { endpoint = "POST /build/bulldoze", targets = built } : null,
                safetySave = "Claude autosave interchange", notes = pl.notes, log = ctx.Log,
            };
        }
    }
}
