using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Query;
using Colossal.Mathematics;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    /// <summary>
    /// Highway approaches: every road outside connection traced inwards along its incoming main line (also over land the
    /// city doesn't own), with the queue on it, where the queue starts (at a city entry or out on the highway) and the
    /// network-level fixes for it: lanes at the entry, lights behind the exit, an extra exit ramp, a better route from
    /// an idle connection, and tile purchases to recommend.
    /// </summary>
    public static partial class TrafficDoctor
    {
        public sealed class Approach
        {
            public Entity conn, start, entry, bottleneck; public float2 at; public string prefab, where;
            public List<Entity> path = new List<Entity>(), ends = new List<Entity>();   // incoming main line in driving order; ends[i] = downstream node of path[i]
            public List<Entity> queue = new List<Entity>();
            public List<(Entity head, float m, double sev, string where)> runs = new List<(Entity, float, double, string)>();   // every queue, worst first
            public float lengthM, queueM, entryM = -1; public bool atEntry;
            public double vehicles, stoppedShare, speedRatio = 1, severity; public int window;
        }
        static List<Approach> s_Approaches = new List<Approach>();

        static Entity Other(Entity e, Entity n) { var ed = G.EM.GetComponentData<Edge>(e); return ed.m_Start == n ? ed.m_End : ed.m_Start; }
        static float2 Away(Entity e, Entity from) => math.normalizesafe(Pos(Other(e, from)) - Pos(from));
        static float Len(Entity e) => G.EM.GetComponentData<Curve>(e).m_Length;
        static float2 Mid(Entity e) => MathUtils.Position(G.EM.GetComponentData<Curve>(e).m_Bezier, 0.5f).xz;
        /// <summary>Cars may drive along e away from node 'from' (two-way roads, or one-ways pointing that way).</summary>
        static bool CanDrive(Entity e, Entity from) { var f = FlowDir(e); return f == null || math.dot(f.Value, Away(e, from)) > 0; }
        static bool IsLocalRoad(Entity e) => Scan.NetLayer(G.PrefabOf(e)) == "road" && !IsHighway(G.NameOfPrefabOf(e));

        /// <summary>Next bigger type: highways get a lane more, city roads the next size (never a downgrade).</summary>
        static string Bigger(string from)
        {
            if (from == null) return null;
            if (s_Bigger.TryGetValue(from, out var to)) return to;
            // bridges too ("Suspension Bridge - Highway Oneway - 3 lanes"): the ground name is asked for, ReplaceAt keeps the bridge variant
            var m = System.Text.RegularExpressions.Regex.Match(from, @"(?:^|- )Highway (Oneway|Twoway) - (\d) [Ll]anes?$");
            if (!m.Success) return null;   // bridges, asymmetric highways: by hand
            int n = int.Parse(m.Groups[2].Value) + 1, max = m.Groups[1].Value == "Oneway" ? 5 : 4;
            return n > max ? null : $"Highway {m.Groups[1].Value} - {n} lanes";
        }

        /// <summary>All road outside connections, each traced inwards (city tiles or not).</summary>
        public static List<Approach> Approaches()
        {
            var em = G.EM; var res = new List<Approach>(); var used = new HashSet<Entity>();
            var q = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Game.Objects.OutsideConnection>(), ComponentType.ReadOnly<PrefabRef>() }, None = new[] { ComponentType.ReadOnly<Game.Common.Deleted>(), ComponentType.ReadOnly<Temp>() } });
            using (var arr = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                foreach (var c in arr)
                {
                    var pf = G.PrefabOf(c);
                    if (!em.HasComponent<OutsideConnectionData>(pf) || (em.GetComponentData<OutsideConnectionData>(pf).m_Type & OutsideConnectionTransferType.Road) == 0) continue;
                    var p = Positions.Of(c).xz;
                    // the road's open end(s) at the map edge; a highway has one incoming and one outgoing carriageway
                    foreach (var n in Scan.Nets(p, 200, nodes: true).Where(n => em.HasComponent<Game.Net.Node>(n) && Degree(n) == 1 && Scan.NetLayer(G.PrefabOf(n)) == "road" && math.distance(Pos(n), p) < 200))
                    {
                        if (!used.Add(n)) continue;
                        var e0 = EdgesOf(n)[0];
                        if (!CanDrive(e0, n)) continue;   // the outgoing carriageway
                        var a = Trace(c, n); if (a != null && a.path.Count > 0) res.Add(a);
                    }
                }
            s_Approaches = res;
            return res;
        }

        static Approach Trace(Entity conn, Entity n0)
        {
            var em = G.EM; var a = new Approach { conn = conn, start = n0, at = Pos(n0), prefab = G.NameOfPrefabOf(EdgesOf(n0)[0]) };
            var cur = n0; var seen = new HashSet<Entity>(); var heading = float2.zero;
            while (a.lengthM < 14000)
            {
                var last = a.path.Count > 0 ? a.path[a.path.Count - 1] : Entity.Null;
                var cands = EdgesOf(cur).Where(e => e != last && !seen.Contains(e) && Scan.NetLayer(G.PrefabOf(e)) == "road" && CanDrive(e, cur)).ToList();
                if (cands.Count == 0) { if (a.entry == Entity.Null) { a.entry = cur; a.entryM = a.lengthM; } break; }
                // the main line: highway before city road, then the widest, then the straightest
                var next = cands.OrderByDescending(e => IsHighway(G.NameOfPrefabOf(e))).ThenByDescending(WidthOf).ThenByDescending(e => math.dot(Away(e, cur), heading)).First();
                if (last != Entity.Null && IsHighway(G.NameOfPrefabOf(last)) && !IsHighway(G.NameOfPrefabOf(next)))
                {
                    if (a.entry == Entity.Null) { a.entry = cur; a.entryM = a.lengthM; }   // the highway ends in the city's streets
                    break;
                }
                seen.Add(next); a.path.Add(next); heading = Away(next, cur); cur = Other(next, cur); a.ends.Add(cur);
                a.lengthM += Len(next);
                // the first ramp / junction is where the city starts taking traffic off the highway
                if (a.entry == Entity.Null && Degree(cur) >= 3) { a.entry = cur; a.entryM = a.lengthM; }
                // 3 km past the first entry, but on while the road is still jammed (the real bottleneck may be further in)
                if (a.entry != Entity.Null && a.lengthM > a.entryM + 3000 && !(s_Seg.TryGetValue(next, out var mn) && Congested(mn))) break;
            }
            // queues: runs of congested pieces (gaps under 300 m joined); each run's downstream end is a bottleneck
            var spans = new List<(int s, int e)>();
            for (int i = 0, st = -1; i <= a.path.Count; i++)
            {
                bool c = i < a.path.Count && s_Seg.TryGetValue(a.path[i], out var m) && Congested(m);
                if (c && st < 0) st = i;
                if (!c && st >= 0) { spans.Add((st, i - 1)); st = -1; }
            }
            for (int k = spans.Count - 1; k > 0; k--)
            {
                float gap = 0; for (int j = spans[k - 1].e + 1; j < spans[k].s; j++) gap += Len(a.path[j]);
                if (gap <= 300) { spans[k - 1] = (spans[k - 1].s, spans[k].e); spans.RemoveAt(k); }
            }
            float before = 0; var cum = new List<float>(); foreach (var e in a.path) { before += Len(e); cum.Add(before); }
            foreach (var (st, en) in spans)
            {
                float len = 0; double sev = 0;
                for (int j = st; j <= en; j++) { len += Len(a.path[j]); if (s_Seg.TryGetValue(a.path[j], out var m) && Congested(m)) { sev += m.veh * (1 - SpeedRatio(m)); a.queue.Add(a.path[j]); } }
                var head = a.ends[en]; var hp = Pos(head);
                // what is at the head: a junction / the highway's end within 400 m = the city entry; fewer lanes after = a lane drop
                bool atEntry = en == a.path.Count - 1; float d = 0;
                for (int j = en; j < a.path.Count && d <= 400 && !atEntry; j++) { if (Degree(a.ends[j]) >= 3 || a.ends[j] == a.entry) atEntry = true; if (j + 1 < a.path.Count) d += Len(a.path[j + 1]); }
                bool laneDrop = en + 1 < a.path.Count && WidthOf(a.path[en + 1]) < WidthOf(a.path[en]) - 1;
                string where = $"({hp.x:0},{hp.y:0}), {cum[en]:0} m in from the map edge" + (atEntry ? ": at a city entry (ramp / junction)" : laneDrop ? $": a lane drop ({G.NameOfPrefabOf(a.path[en])} -> {G.NameOfPrefabOf(a.path[en + 1])})" : ": out on the highway (merge or slow stretch)")
                    + (a.entryM > 0 && cum[en] < a.entryM ? $", {a.entryM - cum[en]:0} m before the first entry" : "");
                a.runs.Add((head, len, Math.Round(sev, 1), where));
                a.queueM += len; a.severity += sev;
            }
            a.severity = Math.Round(a.severity, 1);
            a.runs = a.runs.OrderByDescending(r => r.sev).ToList();
            if (a.runs.Count > 0) { a.bottleneck = a.runs[0].head; a.where = a.runs[0].where; a.atEntry = a.runs[0].where.Contains("city entry"); }
            // flow on the last ~2 km before the entry (or the traced end)
            int endIdx = a.entry != Entity.Null ? Math.Max(0, a.ends.IndexOf(a.entry)) : a.path.Count - 1;
            double veh = 0, stopped = 0, speed = 0, limit = 0; float back = 0;
            for (int j = endIdx; j >= 0 && back < 2000; j--)
            {
                back += Len(a.path[j]); a.window++;
                if (!s_Seg.TryGetValue(a.path[j], out var m)) continue;
                veh += m.veh; stopped += m.stopped; speed += m.speed; limit += m.limit;
            }
            a.vehicles = Math.Round(veh, 1); a.stoppedShare = veh > 0 ? Math.Round(stopped / veh, 2) : 0; a.speedRatio = limit > 0 ? Math.Round(speed / limit, 2) : 1;
            return a;
        }

        static Hotspot ToHotspot(Approach a)
        {
            var head = a.bottleneck != Entity.Null ? a.bottleneck : a.entry != Entity.Null ? a.entry : a.start;
            var h = new Hotspot { kind = "highway-approach", approach = a, id = "hw-" + Ids.Of(a.start), center = Pos(head), radius = math.clamp(a.queueM / 2 + 300, 300, 1500), severity = a.severity, speedRatio = a.speedRatio, lengthM = a.queueM };
            h.segs = a.queue.Where(s_Seg.ContainsKey).ToList();
            foreach (var e in h.segs) { var m = s_Seg[e]; h.vehicles += (int)math.round(m.veh); h.stopped += (int)math.round(m.stopped); }
            if (a.bottleneck != Entity.Null) h.nodes.Add(a.bottleneck);
            if (a.entry != Entity.Null && !h.nodes.Contains(a.entry)) h.nodes.Add(a.entry);
            h.worstNode = a.bottleneck;
            return h;
        }

        /// <summary>Approach hotspots (a queue, or many stopped cars on the last 2 km), replacing plain highway corridors they overlap.</summary>
        /// <summary>A jammed highway corridor inside the city handled like an approach: its pieces in driving order, the
        /// downstream end of the jam as the head (the city's main entrance bridge, a lane drop...).</summary>
        static Approach FromCorridor(Hotspot h)
        {
            var em = G.EM;
            var dirs = h.segs.Where(e => G.Alive(e)).Select(e =>
            {
                var ed = em.GetComponentData<Edge>(e); var f = FlowDir(e);
                bool fwd = f == null || math.dot(f.Value, Pos(ed.m_End) - Pos(ed.m_Start)) > 0;
                return (e, from: fwd ? ed.m_Start : ed.m_End, to: fwd ? ed.m_End : ed.m_Start);
            }).ToList();
            if (dirs.Count == 0) return null;
            var froms = new HashSet<Entity>(dirs.Select(d => d.from));
            var chains = dirs.Where(d => !froms.Contains(d.to)).Select(headSeg =>
            {
                var chain = new List<(Entity e, Entity from, Entity to)> { headSeg };
                while (chain.Count < 200 && dirs.FirstOrDefault(d => d.to == chain[0].from && !chain.Contains(d)) is var prev && prev.e != Entity.Null) chain.Insert(0, prev);
                return chain;
            }).OrderByDescending(c => c.Sum(x => Len(x.e))).FirstOrDefault();
            if (chains == null) return null;
            var a = new Approach { start = chains[0].from, at = Pos(chains[0].from), prefab = G.NameOfPrefabOf(chains[0].e) };
            foreach (var c in chains) { a.path.Add(c.e); a.ends.Add(c.to); a.lengthM += Len(c.e); }
            a.queue = a.path.ToList(); a.queueM = a.lengthM; a.bottleneck = a.entry = a.ends[a.ends.Count - 1];
            var hp = Pos(a.bottleneck);
            bool laneDrop = EdgesOf(a.bottleneck).Any(e => !a.path.Contains(e) && CanDrive(e, a.bottleneck) && WidthOf(e) < WidthOf(a.path[a.path.Count - 1]) - 1);
            a.where = $"({hp.x:0},{hp.y:0}): end of the jammed highway stretch" + (Degree(a.bottleneck) >= 3 ? " at a junction / ramp" : laneDrop ? " at a lane drop" : "");
            a.atEntry = Degree(a.bottleneck) >= 3;
            a.severity = h.severity; a.runs.Add((a.bottleneck, a.queueM, h.severity, a.where));
            return a;
        }

        static void AddApproaches(List<Hotspot> res)
        {
            List<Approach> aps;
            try { aps = Approaches(); } catch (Exception e) { Mod.Log.Warn("highway approaches: " + e.Message); return; }
            foreach (var a in aps.Where(a => a.queueM >= 150 || a.stoppedShare >= 0.3 && a.vehicles >= 10))
            {
                var h = ToHotspot(a);
                res.RemoveAll(x => x.kind == "highway" && x.segs.Any(a.path.Contains));
                res.Add(h);
            }
            // jammed highway corridors inside the city get the same treatment
            foreach (var h in res.Where(x => x.kind == "highway" && x.approach == null))
                try { h.approach = FromCorridor(h); } catch (Exception e) { Mod.Log.Warn("highway corridor: " + e.Message); }
        }

        public static object DescribeApproach(Approach a) => a == null ? null : new
        {
            connection = Ids.Of(a.conn), road = a.prefab, mapEdge = new { x = Math.Round(a.at.x), z = Math.Round(a.at.y) },
            tracedM = Math.Round(a.lengthM), firstEntry = a.entry == Entity.Null ? null : new { node = Ids.Of(a.entry), x = Math.Round(Pos(a.entry).x), z = Math.Round(Pos(a.entry).y), fromMapEdgeM = Math.Round(a.entryM) },
            last2km = new { a.vehicles, a.stoppedShare, a.speedRatio },
            queueM = Math.Round(a.queueM), queueStarts = a.where, queues = a.runs.Select(r => new { lengthM = Math.Round(r.m), r.sev, head = r.where }).ToList(), jamAtEntry = a.queue.Count > 0 ? a.atEntry : (bool?)null, a.severity,
            ownedShareOfQueue = a.queue.Count == 0 ? (double?)null : Math.Round(a.queue.Count(e => Resources.IsOwned(Mid(e).x, Mid(e).y)) / (double)a.queue.Count, 2),
        };

        // ---- network fixes for an approach ------------------------------------------------------------------------
        /// <summary>Edges and nodes reachable driving on from a node, up to maxM.</summary>
        static (List<Entity> edges, List<Entity> nodes) Downstream(Entity from, float maxM, bool localOnly = false)
        {
            var edges = new List<Entity>(); var nodes = new List<Entity>(); var dist = new Dictionary<Entity, float> { [from] = 0 };
            var q = new Queue<Entity>(); q.Enqueue(from);
            while (q.Count > 0)
            {
                var n = q.Dequeue();
                foreach (var e in EdgesOf(n))
                {
                    if (edges.Contains(e) || Scan.NetLayer(G.PrefabOf(e)) != "road" || !CanDrive(e, n) || localOnly && !IsLocalRoad(e)) continue;
                    float d = dist[n] + Len(e); if (d > maxM + Len(e) * 0.5f) continue;
                    edges.Add(e); var o = Other(e, n);
                    if (!dist.ContainsKey(o)) { dist[o] = d; nodes.Add(o); q.Enqueue(o); }
                }
            }
            return (edges, nodes);
        }

        public static object ListApproaches() { if (s_Samples == 0) Sample(); return Approaches().Select(DescribeApproach).ToList(); }

        static string Tile(float2 p) => $"buy the map tile around ({p.x:0},{p.y:0}) (POST buy_map_tiles)";

        public static List<StepPlan> PlanApproach(Hotspot h)
        {
            var a = h.approach; var em = G.EM; var list = new List<StepPlan>(); var recs = new List<string>();
            var head = a.bottleneck != Entity.Null ? a.bottleneck : a.entry;

            // a) capacity at the entry: the last ~400 m of the queue and ~600 m past its head (ramp, first city roads)
            var cap = new StepPlan { name = "entry-capacity" };
            foreach (var hd in a.runs.Count > 0 ? a.runs.Take(3).Select(r => r.head).ToList() : new List<Entity> { head })
            {
                if (hd == Entity.Null) continue;
                head = hd;
                var up = new List<Entity>(); float acc = 0;
                int hi0 = a.ends.IndexOf(head); float downW = hi0 >= 0 && hi0 + 1 < a.path.Count ? WidthOf(a.path[hi0 + 1]) : 0;
                // before the head: only pieces not already wider than what follows (at a lane drop, widen the narrow part)
                for (int i = hi0; i >= 0 && acc < 400; i--) { if (downW == 0 || WidthOf(a.path[i]) <= downW) up.Add(a.path[i]); acc += Len(a.path[i]); }
                // past the head: ramps / highway pieces, and only the first city segment behind them (not every street around)
                var down = Downstream(head, 600).edges.Where(e => !IsLocalRoad(e) || new[] { G.EM.GetComponentData<Edge>(e).m_Start, G.EM.GetComponentData<Edge>(e).m_End }.Any(n => EdgesOf(n).Any(x => !IsLocalRoad(x) && Scan.NetLayer(G.PrefabOf(x)) == "road")));
                foreach (var e in up.Concat(down).Distinct())
                {
                    if (cap.replace.Any(x => math.distance(x.p.xz, Mid(e)) < 1)) continue;
                    string from = G.NameOfPrefabOf(e), to = Bigger(from);
                    if (to == null || !Unlocked(to) || em.HasComponent<Game.Net.Elevation>(e) && !em.HasComponent<BridgeData>(G.PrefabOf(e))) continue;
                    var mid = Mid(e);
                    if (!Resources.IsOwned(mid.x, mid.y)) { recs.Add($"{from} -> {to} at ({mid.x:0},{mid.y:0}) needs land the city doesn't own: {Tile(mid)}"); continue; }
                    cap.replace.Add((MathUtils.Position(em.GetComponentData<Curve>(e).m_Bezier, 0.5f), from, to, null));
                }
            }
            head = a.bottleneck != Entity.Null ? a.bottleneck : a.entry;
            cap.ok = cap.replace.Count > 0;
            cap.detail = cap.ok ? string.Join(", ", cap.replace.GroupBy(x => x.from + " -> " + x.to).Select(g => $"{g.Count()} x {g.Key}")) + $" at the queue head {a.where}" : "nothing at the queue head can get more lanes on owned land";
            list.Add(cap);

            // a2) traffic lights right behind the exit hold the queue back onto the highway
            var lights = new StepPlan { name = "entry-lights" };
            if (head != Entity.Null)
                foreach (var n in Downstream(head, 400).nodes.Prepend(head).Distinct())
                    if (Degree(n) >= 3 && Current(n) == "Traffic Lights")
                        lights.preds.Add(new Prediction { node = n, current = "Traffic Lights", control = "No Lights", confidence = 0.7, why = { "lights right behind the highway exit hold the queue back onto the highway" } });
            lights.ok = lights.preds.Count > 0;
            lights.detail = lights.ok ? $"switch off the lights at {string.Join(", ", lights.preds.Select(p => Ids.Of(p.node)))} behind the exit" : "no traffic lights right behind the exit";
            list.Add(lights);

            // b) an extra exit ramp further out, so the traffic splits before the bottleneck
            list.Add(ExtraRamp(a, head, recs));

            // c) an idle connection's route into the city made faster, so pathfinding prefers it
            list.Add(SpreadLoad(a, recs));

            // d) what needs land we don't own: journal only
            list.Add(new StepPlan { name = "recommend", ok = false, detail = string.Join("; ", recs.Distinct().Take(6)) });
            return list;
        }

        static float3 Quad(float3 p0, float3 c, float3 p2, float t) => (1 - t) * (1 - t) * p0 + 2 * (1 - t) * t * c + t * t * p2;

        static StepPlan ExtraRamp(Approach a, Entity head, List<string> recs)
        {
            var em = G.EM; var s = new StepPlan { name = "extra-ramp", prefab = "Highway Oneway - 1 lane", mode = "curve" };
            if (head == Entity.Null || !Unlocked(s.prefab)) { s.detail = "no queue head / ramp road locked"; return s; }
            int hi = a.ends.IndexOf(head);
            float headM = 0; for (int i = 0; i <= hi; i++) headM += Len(a.path[i]);
            string why = "no city road 150-700 m to the right of the highway 600-1500 m before the jam";
            for (float back = 600; back <= 1500; back += 150)
            {
                // the point 'back' metres before the queue head on the main line
                float target = headM - back, run = 0; Entity e = Entity.Null; Entity from = Entity.Null; float tAlong = 0;
                for (int i = 0; i <= hi; i++)
                {
                    float l = Len(a.path[i]);
                    if (run + l >= target) { e = a.path[i]; from = i == 0 ? a.start : a.ends[i - 1]; tAlong = (target - run) / math.max(1, l); break; }
                    run += l;
                }
                if (e == Entity.Null || target < 0) continue;
                if (em.HasComponent<Game.Net.Elevation>(e) || (G.NameOfPrefabOf(e) ?? "").Contains("Bridge")) { why = "the highway is a bridge / elevated there"; continue; }
                var bz = em.GetComponentData<Curve>(e).m_Bezier; var ed = em.GetComponentData<Edge>(e);
                float t = ed.m_Start == from ? tAlong : 1 - tAlong;
                if (t < 0.15f || t > 0.85f) continue;   // keep clear of existing nodes
                var p = MathUtils.Position(bz, t); var dir = math.normalizesafe(MathUtils.Tangent(bz, t).xz) * (ed.m_Start == from ? 1 : -1);
                if (!Resources.IsOwned(p.x, p.z)) { recs.Add($"an extra exit ramp ~{back:0} m before the jam: {Tile(p.xz)}"); why = "the highway there runs on land the city doesn't own"; continue; }
                var right = new float2(dir.y, -dir.x);
                var targets = Scan.Nets(p.xz, 700, nodes: true).Where(n => em.HasComponent<Game.Net.Node>(n) && Degree(n) >= 1 && Degree(n) <= 3 && EdgesOf(n).All(IsLocalRoad)
                        && math.distance(Pos(n), p.xz) is float d && d >= 150 && d <= 700 && math.dot(Pos(n) - p.xz, right) > 50 && math.dot(Pos(n) - p.xz, dir) > 0)
                    .OrderBy(n => math.distance(Pos(n), p.xz)).Take(4).ToList();
                foreach (var n in targets)
                {
                    var end = G.Ground(Pos(n).x, Pos(n).y); float dd = math.distance(end.xz, p.xz);
                    var c2 = p.xz + dir * math.min(220, dd * 0.55f); var ctrl = G.Ground(c2.x, c2.y);
                    var samples = Enumerable.Range(0, 9).Select(i => Quad(p, ctrl, end, i / 8f)).ToList();
                    var problem = RouteProblem(samples.Skip(1).ToList(), 8, null);
                    if (problem != null) { why = problem; if (problem.Contains("own")) recs.Add($"an extra exit ramp towards ({Pos(n).x:0},{Pos(n).y:0}): {Tile(Pos(n))}"); continue; }
                    s.ok = true; s.route = new List<float3> { p, ctrl, end }; s.check = samples;
                    s.detail = $"new exit ramp ({s.prefab}) from the highway at ({p.x:0},{p.z:0}), {back:0} m before the jam, to the city road at ({end.x:0},{end.z:0}), so traffic splits before the bottleneck";
                    return s;
                }
            }
            s.detail = "recommendation only - " + why;
            return s;
        }

        static StepPlan SpreadLoad(Approach a, List<string> recs)
        {
            var em = G.EM; var s = new StepPlan { name = "spread-load" };
            var idle = s_Approaches.Where(o => o != a && o.entry != Entity.Null && o.queue.Count == 0 && o.speedRatio >= 0.7 && o.stoppedShare < 0.1)
                .OrderBy(o => a.entry == Entity.Null ? 0 : math.distance(Pos(o.entry), Pos(a.entry))).FirstOrDefault();
            if (idle == null) { s.detail = "no idle outside connection to send traffic through"; return s; }
            // its main street into the city: the widest road onwards from its entry, ~1 km
            var cur = idle.entry; var heading = idle.path.Count > 0 ? Away(idle.path[idle.path.Count - 1], idle.ends.Count > 1 ? idle.ends[idle.ends.Count - 2] : idle.start) : float2.zero;
            var route = new List<Entity>(); float run = 0;
            while (run < 1000)
            {
                var next = EdgesOf(cur).Where(e => !route.Contains(e) && IsLocalRoad(e) && CanDrive(e, cur)).OrderByDescending(WidthOf).ThenByDescending(e => math.dot(Away(e, cur), heading)).FirstOrDefault();
                if (next == Entity.Null) break;
                route.Add(next); heading = Away(next, cur); cur = Other(next, cur); run += Len(next);
            }
            foreach (var e in route)
            {
                string from = G.NameOfPrefabOf(e), to = Bigger(from);
                if (to == null || !Unlocked(to)) continue;
                var mid = Mid(e);
                if (!Resources.IsOwned(mid.x, mid.y)) { recs.Add($"widening the route from the idle connection at ({idle.at.x:0},{idle.at.y:0}): {Tile(mid)}"); continue; }
                s.replace.Add((MathUtils.Position(em.GetComponentData<Curve>(e).m_Bezier, 0.5f), from, to, null));
            }
            s.ok = s.replace.Count > 0;
            s.detail = s.ok ? $"the connection at ({idle.at.x:0},{idle.at.y:0}) is free-flowing (speed {idle.speedRatio:P0}): widen its route into the city ({string.Join(", ", s.replace.GroupBy(x => x.from + " -> " + x.to).Select(g => $"{g.Count()} x {g.Key}"))}) so more trips use it"
                : $"the idle connection at ({idle.at.x:0},{idle.at.y:0}) already has the biggest roads on its route";
            return s;
        }
    }
}
