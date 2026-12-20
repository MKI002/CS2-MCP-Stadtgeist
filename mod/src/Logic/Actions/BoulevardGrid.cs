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
    /// A street grid over an area: exactly straight, parallel lines one block apart, an arterial every N lines and local
    /// streets between, cut around water, unowned land, buildings and highways, and ending only at junctions (another grid
    /// line or an existing road), so it leaves no stubs.
    /// </summary>
    public sealed class BoulevardGrid
    {
        sealed class Line { public bool alongA, arterial; public float off; public string prefab; public float hw; public List<(float t0, float t1)> runs = new List<(float, float)>(); public List<float> joins = new List<float>(); }

        static float WidthOf(Entity prefab) => G.EM.HasComponent<NetGeometryData>(prefab) ? G.EM.GetComponentData<NetGeometryData>(prefab).m_DefaultWidth : 12f;
        static bool Straight(Bezier4x3 bz) { var d = math.normalizesafe(bz.d.xz - bz.a.xz); return math.abs(math.dot(math.normalizesafe(bz.b.xz - bz.a.xz), d)) > 0.999f && math.abs(math.dot(math.normalizesafe(bz.d.xz - bz.c.xz), d)) > 0.999f; }

        static object PlanGrid(ApiRequest r, out List<(string prefab, float2 a, float2 b, bool arterial)> segs)
        {
            G.RequireCity(); var em = G.EM;
            float2 c0, c1;
            if (r.Has("from")) { c0 = Args.Point(r, "from").xz; c1 = Args.Point(r, "to").xz; }
            else { var c = Args.Point(r, "center").xz; var h = new float2(r.Float("width", 600), r.Float("depth", 600)) / 2; c0 = c - h; c1 = c + h; }
            var mid = (c0 + c1) / 2; float rad = math.distance(c0, c1) / 2;
            float block = math.max(40, r.Float("block", 112)); int every = math.max(1, r.Int("arterialEvery", 4));
            var art = G.FindPrefab<NetPrefab>(r.Str("arterialPrefab", "Large Road")); var loc = G.FindPrefab<NetPrefab>(r.Str("localPrefab", "Small Road"));
            float hwArt = WidthOf(G.EntityOf(art)) / 2, hwLoc = WidthOf(G.EntityOf(loc)) / 2;
            var notes = new List<string>();
            // straight roads around: they set the direction (and line positions) unless given
            var roads = Scan.Nets(mid, rad + 100).Where(e => em.HasComponent<Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == "road" && Straight(em.GetComponentData<Curve>(e).m_Bezier)).ToList();
            float ang;
            Entity anchorRoad = Entity.Null;
            if (r.Has("angle")) ang = math.radians(r.Float("angle"));
            else if (r.Has("alignTo")) { anchorRoad = G.RequireEntity(r.Str("alignTo"), "segment"); var bz = em.GetComponentData<Curve>(anchorRoad).m_Bezier; ang = math.atan2(bz.d.z - bz.a.z, bz.d.x - bz.a.x); }
            else if (roads.Count > 0)
            {
                // length-weighted mean of the road directions modulo 90 deg (on 4x the angle)
                var sum = float2.zero;
                foreach (var e in roads) { var bz = em.GetComponentData<Curve>(e).m_Bezier; float a = math.atan2(bz.d.z - bz.a.z, bz.d.x - bz.a.x); sum += em.GetComponentData<Curve>(e).m_Length * new float2(math.cos(4 * a), math.sin(4 * a)); }
                ang = math.atan2(sum.y, sum.x) / 4; notes.Add($"aligned to the nearby streets ({math.degrees(ang):0.##} deg)");
            }
            else ang = 0;
            var dA = new float2(math.cos(ang), math.sin(ang)); var dB = new float2(-dA.y, dA.x);
            // grid origin: on the longest aligned road of each direction, so existing streets become grid lines
            Entity Longest(float2 d) => anchorRoad != Entity.Null && math.abs(math.dot(Dir(anchorRoad), d)) > 0.999f ? anchorRoad
                : roads.Where(e => math.abs(math.dot(Dir(e), d)) > 0.999f).OrderByDescending(e => em.GetComponentData<Curve>(e).m_Length).FirstOrDefault();
            float2 Dir(Entity e) { var bz = em.GetComponentData<Curve>(e).m_Bezier; return math.normalizesafe(bz.d.xz - bz.a.xz); }
            var la = Longest(dA); var lb = Longest(dB);
            float offA = la != Entity.Null ? math.dot(em.GetComponentData<Curve>(la).m_Bezier.a.xz - mid, dB) : 0;   // lines along A sit at offA + k*block (measured along B)
            float offB = lb != Entity.Null ? math.dot(em.GetComponentData<Curve>(lb).m_Bezier.a.xz - mid, dA) : 0;
            // the area in grid coordinates (x along A, y along B)
            float2 L(float2 w) => new float2(math.dot(w - mid, dA), math.dot(w - mid, dB));
            float2 W(float x, float y) => mid + dA * x + dB * y;
            // from/to: the box around both corners (x/z aligned); center: width along the grid's first direction, depth across
            var corners = new[] { L(c0), L(c1), L(new float2(c0.x, c1.y)), L(new float2(c1.x, c0.y)) };
            float x0 = corners.Min(p => p.x), x1 = corners.Max(p => p.x), y0 = corners.Min(p => p.y), y1 = corners.Max(p => p.y);
            if (!r.Has("from")) { x0 = -r.Float("width", 600) / 2; x1 = -x0; y0 = -r.Float("depth", 600) / 2; y1 = -y0; }
            var lines = new List<Line>();
            foreach (bool alongA in new[] { true, false })
            {
                float o0 = alongA ? offA : offB, lo = alongA ? y0 : x0, hi = alongA ? y1 : x1;
                for (int k = (int)math.ceil((lo - o0) / block); o0 + k * block <= hi; k++)
                {
                    bool a = ((k % every) + every) % every == 0;
                    lines.Add(new Line { alongA = alongA, off = o0 + k * block, arterial = a, prefab = a ? art.name : loc.name, hw = a ? hwArt : hwLoc });
                }
            }
            if (lines.Count == 0) throw new ApiException(400, "the area is smaller than one block");
            var skipped = new Dictionary<string, int>();
            float step = 6f;
            var obs = new InterchangeBuilder.Obstacles(mid, rad + block + 80);
            foreach (var ln in lines)
            {
                float t0 = ln.alongA ? x0 : y0, t1 = ln.alongA ? x1 : y1;
                float2 P(float t) => ln.alongA ? W(t, ln.off) : W(ln.off, t);
                var dir = ln.alongA ? dA : dB;
                // why a spot on the line can't take the road (null = free); "join" = an existing street crossing here
                string Why(float t)
                {
                    var p = P(t);
                    if (!Resources.IsOwned(p.x, p.y)) return "unowned land";
                    if (G.WaterDepth(p.x, p.y) > 0.1f) return "water";
                    if (obs.BuildingAt(p, ln.hw + 2f) != Entity.Null) return "buildings";
                    string res = null;
                    foreach (var (n, d) in obs.NetsNear(p, ln.hw + 26f))
                    {
                        if (n.raised || d > ln.hw + n.hw + 1.5f) continue;   // bridges/tunnels pass over/under
                        if (n.layer.Contains("track")) return "tracks";
                        if ((n.name ?? "").IndexOf("Highway", StringComparison.OrdinalIgnoreCase) >= 0) return "highway";
                        if (math.abs(math.dot(n.dir, dir)) > 0.9f) res = "existing";   // a street already runs along the line
                        else res = res ?? "join";
                    }
                    return res;
                }
                var st = new List<(float t, string why)>();
                for (float t = t0; t <= t1 + 0.01f; t += step) st.Add((t, Why(t)));
                // reach out past the area edge to an existing street on the line, so the grid joins it
                float reach = r.Float("joinReach", block * 0.6f);
                foreach (int side in new[] { -1, 1 })
                {
                    if ((side < 0 ? st[0].why : st[st.Count - 1].why) != null) continue;
                    for (float d = step; d <= reach; d += step)
                    {
                        float t = side < 0 ? t0 - d : t1 + d; var w = Why(t);
                        if (w == null) continue;
                        if (w == "join" || w == "existing") { if (side < 0) st.Insert(0, (t, "join")); else st.Add((t, "join")); }
                        break;
                    }
                }
                // free stretches (a join spot is part of a stretch); an existing street along the line ends a stretch with a join
                var cur = new List<(float t, string why)>();
                void Flush()
                {
                    if (cur.Count >= 2) ln.runs.Add((cur[0].t, cur[cur.Count - 1].t));
                    cur.Clear();
                }
                for (int i = 0; i < st.Count; i++)
                {
                    var (t, why) = st[i];
                    if (why == null || why == "join") { cur.Add((t, why)); if (why == "join") ln.joins.Add(t); continue; }
                    if (why == "existing") { if (cur.Count > 0) { cur.Add((t, "join")); ln.joins.Add(t); } Flush(); if (i + 1 < st.Count && st[i + 1].why == null) { cur.Add((t, "join")); ln.joins.Add(t); } continue; }
                    skipped[why] = (skipped.TryGetValue(why, out var n) ? n : 0) + 1;
                    Flush();
                }
                Flush();
                // a gap a step wide in the sampling of joins: one join per crossing street
                ln.joins = ln.joins.OrderBy(x => x).Aggregate(new List<float>(), (l, x) => { if (l.Count == 0 || x - l[l.Count - 1] > step * 1.5f) l.Add(x); else l[l.Count - 1] = (l[l.Count - 1] + x) / 2; return l; });
            }
            // every stretch ends at a junction: a crossing grid stretch or an existing street (else it is cut back to one)
            for (int pass = 0; pass < 3; pass++)
                foreach (var ln in lines)
                {
                    var nodes = lines.Where(o => o.alongA != ln.alongA && o.runs.Any(run => run.t0 - 1 <= ln.off && ln.off <= run.t1 + 1)).Select(o => o.off).Concat(ln.joins).OrderBy(x => x).ToList();
                    ln.runs = ln.runs.Select(run =>
                    {
                        var inside = nodes.Where(x => x >= run.t0 - step && x <= run.t1 + step).ToList();
                        return inside.Count >= 2 ? (inside.First(), inside.Last()) : (0f, 0f);
                    }).Where(run => run.Item2 - run.Item1 >= math.min(block * 0.5f, 40f)).ToList();
                }
            segs = new List<(string, float2, float2, bool)>();
            foreach (var ln in lines.OrderByDescending(l => l.arterial))
                foreach (var (a, b) in ln.runs)
                    segs.Add((ln.prefab, ln.alongA ? W(a, ln.off) : W(ln.off, a), ln.alongA ? W(b, ln.off) : W(ln.off, b), ln.arterial));
            float total = segs.Sum(s => math.distance(s.a, s.b));
            return new
            {
                angle = Math.Round(math.degrees(ang), 3), block, arterialEvery = every, arterial = art.name, local = loc.name,
                lines = lines.Count, segments = segs.Count, totalLength = Math.Round(total), skippedMetres = skipped.ToDictionary(k => k.Key, k => k.Value * step), notes,
                plan = segs.Select(s => new { prefab = s.prefab, arterial = s.arterial, from = new { x = Math.Round(s.a.x, 2), z = Math.Round(s.a.y, 2) }, to = new { x = Math.Round(s.b.x, 2), z = Math.Round(s.b.y, 2) }, length = Math.Round(math.distance(s.a, s.b), 1) }),
            };
        }

        [Api("POST /build/grid/boulevard/plan", "Plan (build nothing) a street grid: see POST /build/grid/boulevard.", Args = "see POST /build/grid/boulevard")]
        object Plan(ApiRequest r) => PlanGrid(r, out _);

        [Api("POST /build/grid/boulevard", "Lay out a street grid over an area: exactly straight parallel lines one block apart in both directions, an arterial (default 'Large Road') every N lines with local streets ('Small Road') between. Lines are aligned to the nearby streets (and run through the longest of them, so the grid continues the existing one), skip water, unowned land, buildings, highways and tracks, and every stretch ends at a junction (another grid line or an existing street; a street just past the area edge is reached) - no stubs. Arterials are built first, inside a safety save and the project lock.",
            Exclusive = true, Args = "from {x,z}, to {x,z} (opposite corners) or center {x,z} + width, depth (m, default 600); angle (deg, 0 = +x) or alignTo (segment id) (default: the nearby streets); block (centre-to-centre spacing, default 112 = 6 zone cells each side); arterialEvery (default 4); arterialPrefab; localPrefab; joinReach (m past the edge to reach an existing street, default 0.6 block); dryRun")]
        IEnumerator Build(ApiRequest r, JobContext ctx)
        {
            var plan = PlanGrid(r, out var segs);
            if (r.Bool("dryRun") || segs.Count == 0) { yield return new { ok = segs.Count > 0, dryRun = r.Bool("dryRun"), plan, log = ctx.Log }; yield break; }
            bool myProject = AutoPilot.Project == null;
            if (myProject) { var c = segs.Aggregate(float2.zero, (s, x) => s + (x.a + x.b) / 2) / segs.Count; yield return Sub.Run("/project", new { name = "street grid", x = c.x, z = c.y }, ctx, new Sub.Outcome()); }
            var so = new Sub.Outcome();
            yield return Sub.Run("/game/save", new { name = "Claude autosave grid" }, ctx, so);
            if (!so.Ok) ctx.Note("warning: safety save failed: " + so.Message);
            yield return new WaitSeconds(3f);
            var failed = new List<string>(); int built = 0;
            foreach (var (prefab, a, b, arterial) in segs)
            {
                var o = new Sub.Outcome();
                yield return Sub.Run("/build/net", new { prefab, points = new[] { new { x = a.x, z = a.y }, new { x = b.x, z = b.y } }, mode = "straight", snap = "exact", film = false }, ctx, o);
                if (o.Ok) built++; else failed.Add($"{prefab} ({a.x:0},{a.y:0})-({b.x:0},{b.y:0}): {o.Message}");
            }
            if (myProject) { AutoPilot.Project = null; AutoPilot.ReleaseHeld(); }
            yield return new { ok = failed.Count == 0, built, planned = segs.Count, failed, safetySave = "Claude autosave grid", plan, log = ctx.Log };
        }
    }
}
