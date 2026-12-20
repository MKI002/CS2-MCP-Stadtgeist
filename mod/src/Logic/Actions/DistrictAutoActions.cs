using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Query;
using ClaudeCity.Director;
using ClaudeCity.Input;
using Game.Prefabs;
using Game.Tools;
using Game.Zones;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    /// <summary>
    /// Districts for developed land nobody districted yet: finds zoned cells outside every district, grows rectangles over
    /// them on a 50 m grid (never into existing districts, never closer than the owned-land inset to unowned tiles), names
    /// them after their main zone type and compass direction and gives them fitting district policies.
    /// </summary>
    public sealed class DistrictAutoActions
    {
        const float S = 50f;   // grid square (m)
        /// <summary>Boxes (x0,z0,x1,z1) auto-districting stays out of, e.g. where roads are being rebuilt.</summary>
        public static List<float4> Avoid = new List<float4> { new float4(-3250, -2200, -2550, -550) };

        public sealed class Plan
        {
            public string action = "draw", name, kind; public Entity id; public int cells, built; public List<float2> corners; public string[] policies;   // extend: id/name = district to grow
        }

        struct Poly { public Entity e; public string name; public float2 min, max; public List<float2> pts; }
        static Poly PolyOf(List<float2> pts, Entity e = default, string name = null) => new Poly { e = e, name = name, pts = pts, min = pts.Aggregate(math.min), max = pts.Aggregate(math.max) };
        static List<Poly> Districts()
        {
            var em = G.EM; var res = new List<Poly>();
            foreach (var a in Scan.Areas(float2.zero, 1e6f))
            {
                if (!em.HasComponent<Game.Areas.District>(a) || !em.HasBuffer<Game.Areas.Node>(a)) continue;
                var nodes = em.GetBuffer<Game.Areas.Node>(a, true); if (nodes.Length < 3) continue;
                var pts = new List<float2>(); for (int i = 0; i < nodes.Length; i++) pts.Add(nodes[i].m_Position.xz);
                res.Add(PolyOf(pts, a, G.Sys<Game.UI.NameSystem>().GetRenderedLabelName(a)));
            }
            return res;
        }
        static bool InAny(List<Poly> ds, float2 p, float margin = 0)
        {
            foreach (var d in ds)
            {
                if (math.any(p < d.min - margin) || math.any(p > d.max + margin)) continue;
                if (Query.Resources.InPolygon(p, d.pts)) return true;
                if (margin > 0)
                    for (int i = 0; i < d.pts.Count; i++)
                    {
                        float2 a = d.pts[i], b = d.pts[(i + 1) % d.pts.Count], ab = b - a;
                        float t = math.saturate(math.dot(p - a, ab) / math.max(1e-3f, math.lengthsq(ab)));
                        if (math.distance(p, a + ab * t) < margin) return true;
                    }
            }
            return false;
        }

        static string Kind(string zone)
        {
            var n = (zone ?? "").ToLowerInvariant();
            if (n.Contains("office")) return "Office";
            if (n.Contains("industr")) return "Industrial";
            if (n.Contains("commerc")) return "Commercial";
            return "Residential";
        }

        /// <summary>Zoned cells outside every district: position, kind, has a building.</summary>
        public static List<(float2 p, string kind, bool built)> Undistricted(out float2 centre)
        {
            var em = G.EM; var zs = G.Sys<ZoneSystem>(); var ds = Districts();
            var kinds = new Dictionary<int, string>(); var res = new List<(float2, string, bool)>();
            float2 sum = float2.zero; int all = 0;
            foreach (var be in Scan.ZoneBlocks(float2.zero, 1e6f))
            {
                if (!em.HasBuffer<Cell>(be)) continue;
                var blk = em.GetComponentData<Block>(be); var cells = em.GetBuffer<Cell>(be, true);
                for (int i = 0; i < cells.Length && i < blk.m_Size.x * blk.m_Size.y; i++)
                {
                    var c = cells[i];
                    if (c.m_Zone.m_Index == 0 || (c.m_State & CellFlags.Visible) == 0 || (c.m_State & CellFlags.Blocked) != 0) continue;
                    var p = ZoneUtils.GetCellPosition(blk, new int2(i % blk.m_Size.x, i / blk.m_Size.x)).xz;
                    sum += p; all++;
                    if (InAny(ds, p)) continue;
                    if (!kinds.TryGetValue(c.m_Zone.m_Index, out var k)) kinds[c.m_Zone.m_Index] = k = Kind(G.PrefabName(zs.GetPrefab(c.m_Zone)));
                    res.Add((p, k, (c.m_State & CellFlags.Occupied) != 0));
                }
            }
            centre = all > 0 ? sum / all : float2.zero;
            return res;
        }

        /// <summary>Main zone kind of each district (most zoned cells inside it).</summary>
        static Dictionary<Entity, string> DistrictKinds(List<Poly> ds)
        {
            var em = G.EM; var zs = G.Sys<ZoneSystem>(); var kinds = new Dictionary<int, string>(); var n = new Dictionary<(Entity, string), int>();
            foreach (var be in Scan.ZoneBlocks(float2.zero, 1e6f))
            {
                if (!em.HasBuffer<Cell>(be)) continue;
                var blk = em.GetComponentData<Block>(be); var cells = em.GetBuffer<Cell>(be, true);
                for (int i = 0; i < cells.Length && i < blk.m_Size.x * blk.m_Size.y; i++)
                {
                    var c = cells[i];
                    if (c.m_Zone.m_Index == 0 || (c.m_State & CellFlags.Visible) == 0) continue;
                    var p = ZoneUtils.GetCellPosition(blk, new int2(i % blk.m_Size.x, i / blk.m_Size.x)).xz;
                    foreach (var d in ds)
                    {
                        if (math.any(p < d.min) || math.any(p > d.max) || !Query.Resources.InPolygon(p, d.pts)) continue;
                        if (!kinds.TryGetValue(c.m_Zone.m_Index, out var k)) kinds[c.m_Zone.m_Index] = k = Kind(G.PrefabName(zs.GetPrefab(c.m_Zone)));
                        n.TryGetValue((d.e, k), out var cnt); n[(d.e, k)] = cnt + 1;
                        break;
                    }
                }
            }
            return n.GroupBy(kv => kv.Key.Item1).ToDictionary(g => g.Key, g => g.OrderByDescending(kv => kv.Value).First().Key.Item2);
        }

        /// <summary>Outward unit normal of edge i (i -> i+1) of a polygon of either winding.</summary>
        static float2 Outward(List<float2> P, int i)
        {
            float s = 0; for (int k = 0; k < P.Count; k++) { float2 a = P[k], b = P[(k + 1) % P.Count]; s += a.x * b.y - a.y * b.x; }
            var d = math.normalizesafe(P[(i + 1) % P.Count] - P[i]);
            return s > 0 ? new float2(d.y, -d.x) : new float2(-d.y, d.x);
        }

        const float Reach = 150f, MinDepth = 20f, MinRun = 48f, EndSnap = 24f;
        static bool Avoided(List<float4> avoid, float2 p) => avoid.Any(v => p.x >= v.x && p.y >= v.y && p.x <= v.z && p.y <= v.w);

        /// <summary>How deep (up to want) a rectangle can stick out of the border p0-p1 of district 'me' along n while staying
        /// on owned land, out of the avoid boxes, off its own district (1.5 m: a side running back along its own border fails) and off
        /// other districts (it may touch them: sampled 1 m in from the ends so a shared corner doesn't block it).</summary>
        static float Depth(List<Poly> ds, Entity me, float2 p0, float2 p1, float2 n, float want, List<float4> avoid)
        {
            var self = ds.Where(d => d.e == me).ToList(); var others = ds.Where(d => d.e != me).ToList();
            float h = want, len = math.distance(p0, p1); var dir = (p1 - p0) / len; int nu = math.max(2, (int)math.ceil(len / 8f));
            for (int u = 0; u <= nu; u++)
            {
                var b = p0 + dir * math.lerp(1f, len - 1f, (float)u / nu);
                for (float s = 2; s < h + 2; s += 2)
                {
                    var p = b + n * math.min(s, h);
                    if (Clear(self, others, p, avoid)) continue;
                    h = math.min(s, h) - 2; break;
                }
            }
            return h;
        }
        static bool Clear(List<Poly> self, List<Poly> others, float2 p, List<float4> avoid) =>
            AreaActions.Owned(p, AreaActions.OwnedInset) && !InAny(self, p, 1.5f) && !InAny(others, p, 0.5f) && !Avoided(avoid, p);

        /// <summary>The notch at a concave (reflex) corner R of a district: R moved to C = Pa + Pb - R closes it (parallelogram
        /// R, Pa, C, Pb, Pa/Pb = neighbour corners). Null when R is not concave, the sides are too short/long or it isn't clear.</summary>
        static List<float2> Notch(List<Poly> ds, Poly D, int i, List<float4> avoid)
        {
            var P = D.pts; float2 R = P[i], Pa = P[(i + P.Count - 1) % P.Count], Pb = P[(i + 1) % P.Count], C = Pa + Pb - R;
            float la = math.distance(R, Pa), lb = math.distance(R, Pb);
            if (la < 18f || lb < 18f || la > Reach || lb > Reach || math.distance(R, C) < 16f) return null;
            if (Query.Resources.InPolygon(R + (Pa - R + Pb - R) * 0.25f, P)) return null;   // convex corner
            var self = new List<Poly> { D }; var others = ds.Where(d => d.e != D.e).ToList();
            int na = (int)math.ceil(la / 6f), nb = (int)math.ceil(lb / 6f);
            for (int a = 0; a <= na; a++) for (int b = 0; b <= nb; b++)
            {
                var p = R + (Pa - R) * math.lerp(1f / la, 1, (float)a / na) + (Pb - R) * math.lerp(1f / lb, 1, (float)b / nb);
                if (!AreaActions.Owned(p, AreaActions.OwnedInset) || InAny(self, p) || InAny(others, p, 1f) || Avoided(avoid, p)) return null;
            }
            return new List<float2> { R, Pa, C, Pb };
        }

        /// <summary>Stretch [t0,t1] of an edge of length L to a bump base: ends near a corner use the corner, too short gets widened.</summary>
        static bool Base(float L, ref float t0, ref float t1)
        {
            if (t1 - t0 < MinRun) { float m = (t0 + t1) / 2; t0 = m - MinRun / 2; t1 = m + MinRun / 2; }
            if (t0 < 0) { t1 -= t0; t0 = 0; }
            if (t1 > L) { t0 -= t1 - L; t1 = L; }
            t0 = math.max(0, t0);
            if (t0 < EndSnap) t0 = 0;
            if (L - t1 < EndSnap) t1 = L;
            return t1 - t0 >= MinRun;
        }

        /// <summary>
        /// Undistricted cells next to a district: each cell goes to the nearest district border edge it lies in front of
        /// (a district with the same main zone kind wins when it is about as near); cells along one edge become one
        /// rectangular bump per contiguous run, as deep as the farthest cell (trimmed to stay off other districts and
        /// unowned land). Corners: the two base points on the edge, then the two outer points. Notches (concave corners)
        /// with cells in them are closed first by pulling their corner out (corners: R, Pa, C, Pb).
        /// </summary>
        static List<Plan> Extensions(List<(float2 p, string kind, bool built)> cells, IEnumerable<int> idx, int max, int minCells, float minBuilt, List<float4> avoid)
        {
            var plans = new List<Plan>(); if (max <= 0) return plans;
            int nOwn = 0, nFar = 0, nShort = 0, nRoom = 0, nSmall = 0;
            var ds = Districts(); var dk = DistrictKinds(ds);
            var normals = ds.Select(d => Enumerable.Range(0, d.pts.Count).Select(e => Outward(d.pts, e)).ToList()).ToList();
            // notches (concave corners, e.g. between two earlier bumps) with cells in them get closed first
            var left = new HashSet<int>(idx);
            for (int d = 0; d < ds.Count && plans.Count < max; d++)
                for (int i = 0; i < ds[d].pts.Count && plans.Count < max; i++)
                {
                    if (ds[d].e == Entity.Null) continue;
                    var q = Notch(ds, ds[d], i, avoid); if (q == null) continue;
                    var cov = left.Where(c => Query.Resources.InPolygon(cells[c].p, q)).ToList(); int built = cov.Count(c => cells[c].built);
                    if (cov.Count < minCells || built < cov.Count * minBuilt) continue;
                    left.ExceptWith(cov); ds.Add(PolyOf(q));
                    plans.Add(new Plan { action = "extend", id = ds[d].e, name = ds[d].name, kind = dk.TryGetValue(ds[d].e, out var kn) ? kn : null,
                        cells = cov.Count, built = built, corners = q, policies = new string[0] });
                }
            var groups = new Dictionary<int2, List<(float t, float s, int i)>>();
            foreach (int i in left)
            {
                var p = cells[i].p;
                if (!AreaActions.Owned(p, AreaActions.OwnedInset) || Avoided(avoid, p)) { nOwn++; continue; }
                var cand = new List<(int d, int e, float t, float s, bool same)>();
                for (int d = 0; d < ds.Count; d++)
                {
                    if (ds[d].e == Entity.Null || math.any(p < ds[d].min - Reach) || math.any(p > ds[d].max + Reach)) continue;
                    var P = ds[d].pts;
                    for (int e = 0; e < P.Count; e++)
                    {
                        float2 a = P[e], b = P[(e + 1) % P.Count]; float L = math.distance(a, b); if (L < MinRun) continue;
                        float t = math.dot(p - a, (b - a) / L), s = math.dot(p - a, normals[d][e]);
                        if (t >= 0 && t <= L && s > 0 && s <= Reach) cand.Add((d, e, t, s, dk.TryGetValue(ds[d].e, out var k) && k == cells[i].kind));
                    }
                }
                if (cand.Count == 0) { nFar++; continue; }
                float near = cand.Min(c => c.s);
                var best = cand.Where(c => c.s <= near + 40f).OrderBy(c => c.same ? 0 : 1).ThenBy(c => c.s).First();
                var key = new int2(best.d, best.e);
                if (!groups.TryGetValue(key, out var l)) groups[key] = l = new List<(float, float, int)>();
                l.Add((best.t, best.s, i));
            }
            var runs = new List<(int d, int e, List<(float t, float s, int i)> run)>();
            foreach (var g in groups)
            {
                var l = g.Value.OrderBy(c => c.t).ToList();
                for (int j = 0; j < l.Count;)
                {
                    int k = j + 1; while (k < l.Count && l[k].t - l[k - 1].t < 60f) k++;
                    runs.Add((g.Key.x, g.Key.y, l.GetRange(j, k - j))); j = k;
                }
            }
            foreach (var (d, e, run) in runs.OrderByDescending(r => r.run.Count))
            {
                if (plans.Count >= max) break;
                var P = ds[d].pts; float2 a = P[e], b = P[(e + 1) % P.Count], n = normals[d][e]; float L = math.distance(a, b); var dir = (b - a) / L;
                float t0 = run[0].t - 8f, t1 = run[run.Count - 1].t + 8f;
                if (!Base(L, ref t0, ref t1)) { nShort++; continue; }
                float2 p0 = a + dir * t0, p1 = a + dir * t1;
                float h = Depth(ds, ds[d].e, p0, p1, n, math.max(MinDepth, run.Max(c => c.s) + 6f), avoid);
                if (h < MinDepth - 1f) { nRoom++; continue; }
                var cov = run.Where(c => c.s <= h - 2f).ToList(); int built = cov.Count(c => cells[c.i].built);
                if (cov.Count < minCells || built < cov.Count * minBuilt) { nSmall++; continue; }
                var corners = new List<float2> { p0, p1, p1 + n * h, p0 + n * h };
                ds.Add(PolyOf(corners));   // later bumps stay off this one
                plans.Add(new Plan { action = "extend", id = ds[d].e, name = ds[d].name, kind = dk.TryGetValue(ds[d].e, out var kk) ? kk : null,
                    cells = cov.Count, built = built, corners = corners, policies = new string[0] });
            }
            ExtendWhy = $"cells: {nOwn} near unowned land/avoided, {nFar} not in front of a district edge within {Reach:0} m; runs: {nShort} on too short edges, {nRoom} without room, {nSmall} too small/empty";
            return plans;
        }
        public static string ExtendWhy;

        /// <summary>New districts for big separate areas (Make), then extensions of neighbouring districts for the rest.</summary>
        public static List<Plan> Plans(List<(float2 p, string kind, bool built)> cells, float2 centre, int max, int minCells, float minBuilt, IEnumerable<float4> avoid, int extendMinCells = 10)
        {
            var plans = Make(cells, centre, max, minCells, minBuilt, avoid);
            var rest = Enumerable.Range(0, cells.Count).Where(i => !plans.Any(p => math.all(cells[i].p >= p.corners[0]) && math.all(cells[i].p <= p.corners[2])));
            plans.AddRange(Extensions(cells, rest, max - plans.Count, extendMinCells, minBuilt, avoid.ToList()));
            return plans;
        }

        static readonly Dictionary<string, string[]> s_Policies = new Dictionary<string, string[]>
        {
            ["Residential"] = new[] { "Speed Bumps", "Heavy Traffic Ban" },              // calm, quiet streets
            ["Commercial"] = new[] { "Urban Cycling Initiative" },                      // shoppers by bike; trucks still deliver
            ["Office"] = new[] { "Urban Cycling Initiative", "Energy Consumption Awareness" },
            ["Industrial"] = new[] { "Recycling", "Energy Consumption Awareness" },     // no truck ban: industry lives on trucks
        };
        static string[] PoliciesFor(string kind)
        {
            var em = G.EM;
            return s_Policies[kind].Where(n =>
            {
                var pol = G.FindPrefab<PolicyPrefab>(n, false); if (pol == null) return false;
                var e = G.EntityOf(pol);
                return !G.IsLocked(e) && (em.HasComponent<DistrictOptionData>(e) || em.HasBuffer<DistrictModifierData>(e));
            }).ToArray();
        }

        static readonly string[] s_Dirs = { "East", "North-East", "North", "North-West", "West", "South-West", "South", "South-East" };

        /// <summary>Rectangles to draw (largest cluster first). Pure analysis, changes nothing.</summary>
        public static List<Plan> Make(List<(float2 p, string kind, bool built)> cells, float2 centre, int max, int minCells, float minBuilt, IEnumerable<float4> avoid)
        {
            var ds = Districts(); var avoidL = avoid.ToList();
            var dev = new Dictionary<int2, List<int>>();
            for (int i = 0; i < cells.Count; i++)
            {
                var k = (int2)math.floor(cells[i].p / S);
                if (!dev.TryGetValue(k, out var l)) dev[k] = l = new List<int>();
                l.Add(i);
            }
            var freeCache = new Dictionary<int2, bool>(); var taken = new HashSet<int2>();
            bool Free(int2 q)
            {
                if (taken.Contains(q)) return false;
                if (freeCache.TryGetValue(q, out var f)) return f;
                f = true;
                // a square may touch an existing district: only its centre must be outside (POST /build/district trims the
                // overlap so the new district borders the old one); owned land and avoid boxes are checked on 9 points
                if (InAny(ds, ((float2)q + 0.5f) * S)) f = false;
                for (int a = 0; a <= 2 && f; a++) for (int b = 0; b <= 2 && f; b++)
                {
                    var p = ((float2)q + new float2(a, b) * 0.5f) * S;
                    if (!AreaActions.Owned(p, AreaActions.OwnedInset) || avoidL.Any(v => p.x >= v.x && p.y >= v.y && p.x <= v.z && p.y <= v.w)) f = false;
                }
                return freeCache[q] = f;
            }
            int Count(int2 q) => dev.TryGetValue(q, out var l) ? l.Count : 0;
            var names = new HashSet<string>(Scan.Areas(float2.zero, 1e6f).Where(a => G.EM.HasComponent<Game.Areas.District>(a)).Select(a => G.Sys<Game.UI.NameSystem>().GetRenderedLabelName(a)));
            var plans = new List<Plan>();
            const int MaxSide = 24;   // 1200 m: neighbourhood-sized districts
            while (plans.Count < max)
            {
                var seeds = dev.Keys.Where(q => !taken.Contains(q) && Count(q) >= 3 && Free(q)).OrderByDescending(Count).ToList();
                if (seeds.Count == 0) break;
                int2 lo = seeds[0], hi = seeds[0];
                while (true)
                {
                    // grow towards the side that adds the most cells (one empty strip may be crossed when cells lie beyond it)
                    int best = 0; int2 bLo = lo, bHi = hi;
                    foreach (var d in new[] { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) })
                        for (int step = 1; step <= 2; step++)
                        {
                            int2 nLo = lo, nHi = hi;
                            if (d.x > 0) nHi.x += step; else if (d.x < 0) nLo.x -= step; else if (d.y > 0) nHi.y += step; else nLo.y -= step;
                            if (nHi.x - nLo.x >= MaxSide || nHi.y - nLo.y >= MaxSide) break;
                            bool ok = true; int gain = 0;
                            for (int x = nLo.x; x <= nHi.x && ok; x++) for (int y = nLo.y; y <= nHi.y && ok; y++)
                            {
                                var q = new int2(x, y);
                                if (x >= lo.x && x <= hi.x && y >= lo.y && y <= hi.y) continue;
                                if (!Free(q)) ok = false; else gain += Count(q);
                            }
                            if (!ok) break;
                            if (gain > best * step) { best = gain; bLo = nLo; bHi = nHi; }
                            if (gain > 0) break;
                        }
                    if (best <= 0) break;
                    lo = bLo; hi = bHi;
                }
                for (int x = lo.x; x <= hi.x; x++) for (int y = lo.y; y <= hi.y; y++) taken.Add(new int2(x, y));
                var idx = new List<int>();
                for (int x = lo.x; x <= hi.x; x++) for (int y = lo.y; y <= hi.y; y++) if (dev.TryGetValue(new int2(x, y), out var l)) idx.AddRange(l);
                int built = idx.Count(i => cells[i].built);
                if (idx.Count < minCells || built < idx.Count * minBuilt || math.any(hi - lo < 2)) continue;   // too small, too empty or a sliver (< 150 m)
                float2 a0 = (float2)lo * S + 6f, a1 = (float2)(hi + 1) * S - 6f;
                string kind = idx.GroupBy(i => cells[i].kind).OrderByDescending(g => g.Count()).First().Key;
                var mid = (a0 + a1) / 2; var dv = mid - centre;
                string dir = math.length(dv) < 500f ? "Central" : s_Dirs[((int)math.round(math.atan2(dv.y, dv.x) / (math.PI / 4)) + 8) % 8];
                string label = kind == "Office" ? "Offices" : kind, name = $"{dir} {label}";
                for (int n = 2; names.Contains(name); n++) name = $"{dir} {label} {n}";
                names.Add(name);
                plans.Add(new Plan { name = name, kind = kind, cells = idx.Count, built = built, policies = PoliciesFor(kind),
                    corners = new List<float2> { a0, new float2(a1.x, a0.y), a1, new float2(a0.x, a1.y) } });
            }
            return plans;
        }

        [Api("POST /build/district/auto", "District developed land (zoned cells) that is not in any district yet: strips and areas next to a district extend that district (POST /build/district/extend, preferring a neighbour with the same main zone type); big separate areas get new districts (rectangles grown on a 50 m grid that border existing districts, stay on owned land, named '<compass direction> <main zone type>', with fitting district policies). The autopilot runs this by itself every ~10 min when idle.",
            Exclusive = true, Args = "dryRun (only return the plan); max (new districts + extensions per run, default 3); minCells (zoned cells a new district must cover, default 80); extendMinCells (zoned cells an extension must cover, default 10); minBuilt (share of those cells with buildings, default 0.3); avoid [{x0,z0,x1,z1}] (extra boxes to stay out of)")]
        IEnumerator Auto(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            var avoid = Avoid.ToList();
            var ta = r.Token("avoid");
            if (ta != null) foreach (var b in ta) avoid.Add(new float4(math.min((float)b["x0"], (float)b["x1"]), math.min((float)b["z0"], (float)b["z1"]), math.max((float)b["x0"], (float)b["x1"]), math.max((float)b["z0"], (float)b["z1"])));
            var cells = Undistricted(out var centre);
            var plans = Plans(cells, centre, r.Int("max", 3), r.Int("minCells", 80), r.Float("minBuilt", 0.3f), avoid, r.Int("extendMinCells", 10));
            object Out(Plan p) => new { p.action, p.name, district = p.action == "extend" ? Ids.Of(p.id) : null, p.kind, p.cells, p.built, p.policies, corners = p.corners.Select(c => new { x = Math.Round(c.x), z = Math.Round(c.y) }) };
            if (r.Bool("dryRun", false) || plans.Count == 0)
            {
                if (plans.Count == 0) ctx.Note($"{cells.Count} zoned cells are outside districts, but no area big and built-up enough to district (minCells/minBuilt) and none beside a district to extend it over ({ExtendWhy})");
                // where the cells no plan covers are (50 m squares, most first)
                var left = cells.Where(c => !plans.Any(p => Query.Resources.InPolygon(c.p, p.corners))).GroupBy(c => (int2)math.floor(c.p / S)).OrderByDescending(g => g.Count()).Take(12)
                    .Select(g => new { x = g.Key.x * S + S / 2, z = g.Key.y * S + S / 2, cells = g.Count() }).ToList();
                yield return new { ok = true, dryRun = r.Bool("dryRun", false), undistricted = cells.Count, plans = plans.Select(Out).ToList(), left, log = ctx.Log };
                yield break;
            }
            var drawn = new List<object>();
            foreach (var p in plans)
            {
                var o = new Sub.Outcome(); bool ext = p.action == "extend";
                var pts = p.corners.Select(c => new { x = c.x, z = c.y });
                if (ext) yield return Sub.Run("/build/district/extend", new { district = Ids.Of(p.id), points = pts }, ctx, o);
                else yield return Sub.Run("/build/district", new { points = pts, name = p.name, policies = p.policies }, ctx, o);
                if (o.Ok) ctx.Note(ext ? $"extended district '{p.name}' over {p.cells} zoned cells" : $"drew district '{p.name}' ({p.cells} zoned cells, policies: {(p.policies.Length > 0 ? string.Join(", ", p.policies) : "none")})");
                else ctx.Note($"could not {(ext ? "extend" : "draw")} '{p.name}': {o.Message}");
                drawn.Add(new { plan = Out(p), ok = o.Ok, error = o.Message, district = o.Ok ? Newtonsoft.Json.Linq.JObject.FromObject(o.Result)["district"] : null });
            }
            AutoPilot.Add("districts", "Auto-districted: " + string.Join(", ", plans.Select(p => p.action == "extend" ? $"extended {p.name}" : p.name)));
            yield return new { ok = true, undistricted = cells.Count, undistrictedAfter = Undistricted(out _).Count, drawn, log = ctx.Log };
        }

        [Api("POST /build/district/extend", "Grow an existing district over land beside its border with the real Area Tool, like a player dragging new corners out of the district edge: the given polygon becomes a rectangular bump on the border edge it lies next to, as deep as the polygon reaches (trimmed to stay off other districts and unowned land; backs off where the game refuses).",
            Exclusive = true, Args = "district (id) | name; points [{x,z}] (the area to add, outside the district next to one of its edges); dryRun (only return the bump corners)")]
        IEnumerator Extend(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            var ds = Districts();
            Entity de = r.Has("district") ? G.RequireEntity(r.Str("district"), "district") : Entity.Null;
            var D = ds.FirstOrDefault(x => de != Entity.Null ? x.e == de : string.Equals(x.name, r.Require("name"), StringComparison.OrdinalIgnoreCase));
            if (D.e == Entity.Null) throw new ApiException(404, "no such district (GET /districts lists them)");
            if (!G.Prefabs.TryGetPrefab<DistrictPrefab>(G.PrefabOf(D.e), out var prefab)) throw new ApiException(422, "that area is not a district");
            var add = Args.Points(r, "points", 3).Select(p => p.xz).ToList();
            var P = D.pts; float2 mid0 = add.Aggregate((a, b) => a + b) / add.Count;
            object Pts(IEnumerable<float2> l) => l.Select(c => new { x = Math.Round(c.x, 1), z = Math.Round(c.y, 1) }).ToList();
            // a polygon in a notch of the district (concave corner) closes the notch: that corner is pulled out
            int notch = -1; List<float2> nq = null;
            for (int i = 0; i < P.Count && notch < 0; i++)
            {
                float2 R = P[i], Pa = P[(i + P.Count - 1) % P.Count], Pb = P[(i + 1) % P.Count];
                var quad = new List<float2> { R, Pa, Pa + Pb - R, Pb };
                if (!Query.Resources.InPolygon(mid0, quad) || Query.Resources.InPolygon(R + (Pa - R + Pb - R) * 0.25f, P)) continue;
                nq = Notch(ds, D, i, Avoid);   // a notch that can't be closed (too big, blocked) is grown into with a bump instead
                if (nq != null) notch = i;
            }
            float2 p0 = 0, p1 = 0, N = 0; float h = 0, t0 = 0, t1 = 0, len = 0;
            if (notch < 0)
            {
                int edge = -1; float best = float.MaxValue, want = 0;
                for (int e = 0; e < P.Count; e++)
                {
                    float2 a = P[e], b = P[(e + 1) % P.Count], n = Outward(P, e); float L = math.distance(a, b); if (L < MinRun) continue;
                    var ts = add.Select(q => math.dot(q - a, (b - a) / L)).ToList(); var ss = add.Select(q => math.dot(q - a, n)).ToList();
                    float lo = math.max(0, ts.Min()), hi = math.min(L, ts.Max());
                    if (hi - lo < 16f || ss.Max() < MinDepth - 1f || ss.Min() < -30f) continue;
                    float score = math.abs(ss.Min()) - (hi - lo) * 0.01f;
                    if (score < best) { best = score; edge = e; t0 = lo; t1 = hi; want = ss.Max(); }
                }
                if (edge < 0) throw new ApiException(422, $"the polygon does not lie beside a border edge of '{D.name}' (it must be outside the district, next to an edge at least {MinRun:0} m long, or in a notch of it)");
                float2 A = P[edge], B = P[(edge + 1) % P.Count]; N = Outward(P, edge); len = math.distance(A, B); var dir = (B - A) / len;
                Base(len, ref t0, ref t1);
                p0 = A + dir * t0; p1 = A + dir * t1;
                h = Depth(ds, D.e, p0, p1, N, want, Avoid);
                if (h < MinDepth - 1f) throw new ApiException(422, $"no room to grow '{D.name}' there: another district, unowned land (within {AreaActions.OwnedInset:0} m) or an avoid box is in the way");
            }
            var bump = nq ?? new List<float2> { p0, p1, p1 + N * h, p0 + N * h };
            if (r.Bool("dryRun", false)) { yield return new { ok = true, dryRun = true, district = Ids.Of(D.e), name = D.name, mode = nq != null ? "notch" : "bump", area = Pts(bump), corners = Pts(P), log = ctx.Log }; yield break; }

            yield return Driver.Begin();
            var dirS = DirectorSystem.Instance; var c3 = bump.Aggregate((a, b) => a + b) / 4;
            if (dirS != null && dirS.AutoFollow) dirS.SetFollowTarget(G.Ground(c3.x, c3.y), bump.Max(q => math.distance(q, c3)) + 60, pitch: 60);
            for (int i = 0; i < 4; i++) VirtualCursorRenderSystem.AddGuide(G.Ground(bump[i].x, bump[i].y), G.Ground(bump[(i + 1) % 4].x, bump[(i + 1) % 4].y), 25f);
            yield return Driver.SelectPrefab(prefab, ctx);
            var tool = G.Sys<AreaToolSystem>(); var snap = tool.selectedSnap;
            // no snapping: the press then only grabs the border of the district under the cursor (pressed just inside it),
            // and dragged corners land exactly where aimed
            tool.selectedSnap = Snap.None;
            yield return new WaitFrames(3);
            var st = new Step(); float got = 0;
            if (nq != null)
            {
                // grab the concave corner from just inside the district and pull it out to close the notch
                float2 R = nq[0], C = nq[2];
                yield return Insert(D.e, R - math.normalizesafe(C - R) * 4f, R, C, true, 0, st);
                got = st.ok ? math.distance(st.at, R) : 0;
            }
            else
            {
                var mid = (p0 + p1) / 2;
                // base corners on the edge first (dragged along it), then the outer corners: every step stays inside the bump
                if (t0 > 0) yield return Insert(D.e, Grip(D.e, mid), p0, p0, false, 1, st);
                if (st.why == null && t1 < len) yield return Insert(D.e, Grip(D.e, mid), p1, p1, false, 1, st);
                if (st.why == null) { yield return Insert(D.e, Grip(D.e, mid), p0, p0 + N * h, true, 1, st); got = st.ok ? math.dot(st.at - p0, N) : 0; }
                if (st.ok) yield return Insert(D.e, Grip(D.e, (st.at + p1) / 2), p1, p1 + N * got, true, 1, st);
            }
            for (int k = 0; k < 3 && tool.state != AreaToolSystem.State.Default && VirtualInput.CancelAllowed; k++) yield return Driver.Click(Btn.Cancel);
            tool.selectedSnap = snap;
            yield return Driver.End();
            yield return new WaitFrames(6);
            if (got <= 0) throw new ApiException(422, $"could not extend '{D.name}': {st.why}");
            if (st.why != null) ctx.Note("the bump's second outer corner failed (" + st.why + ") - the district grew by a triangle");
            yield return new { ok = true, district = Ids.Of(D.e), name = D.name, mode = nq != null ? "notch" : "bump", moved = Math.Round(got), corners = Pts(AreaActions.NodesOf(D.e).Select(p => p.xz)), log = ctx.Log };
        }

        /// <summary>A point 3 m inside the district next to its border edge nearest to p.</summary>
        static float2 Grip(Entity d, float2 p)
        {
            var P = AreaActions.NodesOf(d).Select(q => q.xz).ToList();
            int e = Enumerable.Range(0, P.Count).OrderBy(i => AreaActions.EdgeDistance(p, new[] { P[i], P[(i + 1) % P.Count] })).First();
            return p - Outward(P, e) * 3f;
        }

        sealed class Step { public bool ok; public float2 at; public string why; }

        /// <summary>Press at grip (just inside the district: on an edge that inserts a corner, near a corner it grabs that one)
        /// and drag it to 'to'; with backoff, shorter moves from 'from' (66 %, 33 %) are tried while the game refuses the shape.
        /// 'added' is how many corners the district must have gained.</summary>
        static IEnumerator Insert(Entity d, float2 grip, float2 from, float2 to, bool backoff, int added, Step st)
        {
            st.ok = false;
            int before = AreaActions.NodesOf(d).Count;
            yield return Driver.Glide(G.Ground(grip.x, grip.y), speedMps: 250);
            VirtualInput.Down(Btn.Apply);
            yield return new WaitFrames(3);
            float3 at = G.Ground(grip.x, grip.y);
            foreach (float f in backoff ? new[] { 1f, 0.66f, 0.33f } : new[] { 1f })
            {
                var q = math.lerp(from, to, f);
                if (backoff && math.distance(q, from) < MinDepth) break;
                var tq = G.Ground(q.x, q.y);
                yield return Driver.Drag(new List<float3> { at, tq }, 8f, 200f);
                at = tq;
                yield return new WaitFrames(4);
                var fb = Driver.Read();
                if (fb.errors.Count == 0) { st.ok = true; st.at = q; break; }
                st.why = fb.Summary();
            }
            if (!st.ok && VirtualInput.CancelAllowed) yield return Driver.Click(Btn.Cancel);
            VirtualInput.Up(Btn.Apply);
            yield return new WaitFrames(6);
            var now = AreaActions.NodesOf(d);
            if (st.ok && (now.Count != before + added || !now.Any(p => math.distance(p.xz, st.at) < 4f))) { st.ok = false; st.why = $"the press at ({grip.x:0},{grip.y:0}) did not grab the district border"; }
            if (st.ok) st.why = null;
        }
    }
}
