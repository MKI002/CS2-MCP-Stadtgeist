using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Colossal.Mathematics;
using Colossal.Entities;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Query;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Geist.Senses
{
    /// <summary>
    /// Who drives through a junction / segment / area, and from where to where. Every vehicle carries its whole path
    /// (PathElement buffer, walked forward by PathOwner.m_ElementIndex, element 0 = where this trip was routed from) and
    /// its goal (Target). The survey samples the cars on the watched lanes for a while and reads both ends once per car.
    /// </summary>
    public static class Routes
    {
        sealed class Seen { public string kind; public float2 from, to; public bool fromOk, toOk, fromOut, toOut; }

        /// <summary>Lanes that count as "through here": sublanes of the given segments/nodes.</summary>
        public static List<Entity> LanesOf(IEnumerable<Entity> nets)
        {
            var em = G.EM; var res = new List<Entity>();
            foreach (var n in nets)
                if (em.HasBuffer<SubLane>(n))
                    foreach (var sl in em.GetBuffer<SubLane>(n, true))
                        if (em.HasComponent<CarLane>(sl.m_SubLane) && !em.HasComponent<MasterLane>(sl.m_SubLane)) res.Add(sl.m_SubLane);
            return res;
        }

        /// <summary>The nets a request names: segment ids, a node (plus its segments), or every road net in x,z,radius.</summary>
        public static (List<Entity> nets, float2 center, float radius) Resolve(ApiRequest r)
        {
            var em = G.EM;
            if (r.Has("segments") || r.Has("segment"))
            {
                var ids = r.Has("segments") ? r.Get<List<string>>("segments") : new List<string> { r.Str("segment") };
                var nets = ids.Select(id => G.RequireEntity(id, "segment")).ToList();
                float2 sum = 0; foreach (var n in nets) { SenseUtil.TryPos(n, out var p); sum += p; }
                return (nets, sum / nets.Count, r.Float("radius", 150));
            }
            if (r.Has("node"))
            {
                var node = G.RequireEntity(r.Str("node"), "node");
                if (!em.HasComponent<Node>(node)) throw new ApiException(400, "'node' is not a network node");
                var nets = new List<Entity> { node };
                if (em.HasBuffer<ConnectedEdge>(node)) foreach (var ce in em.GetBuffer<ConnectedEdge>(node, true)) nets.Add(ce.m_Edge);
                return (nets, em.GetComponentData<Node>(node).m_Position.xz, r.Float("radius", 150));
            }
            var c = new float2(r.RequireFloat("x"), r.RequireFloat("z"));
            float rad = math.clamp(r.Float("radius", 150), 20, 1500);
            return (Scan.Nets(c, rad, nodes: true).Where(e => Scan.NetLayer(G.PrefabOf(e)) == "road").ToList(), c, rad);
        }

        /// <summary>Share of the cars now in area a whose path (whole trip) also runs through area b: how strongly two
        /// places are coupled by traffic (the lab treats two experiments as dependent above ~10 %). null = no cars in a.
        /// ponytail: at most 300 cars, every 2nd path element; enough for a share, not an exact count.</summary>
        public static double? LinkShare(Area a, Area b)
        {
            var em = G.EM;
            var ca = new float2(a.center.x, a.center.z); var cb = new float2(b.center.x, b.center.z);
            float rb2 = math.max(30, b.radius) * math.max(30, b.radius);
            var lanes = LanesOf(Scan.Nets(ca, math.max(30, a.radius), nodes: true).Where(e => Scan.NetLayer(G.PrefabOf(e)) == "road"));
            var seen = new HashSet<Entity>(); int n = 0, linked = 0;
            foreach (var lane in lanes)
            {
                if (n >= 300) break;
                if (!em.HasBuffer<LaneObject>(lane)) continue;
                foreach (var lo in em.GetBuffer<LaneObject>(lane, true))
                {
                    var v = lo.m_LaneObject;
                    if (!seen.Add(v) || !em.HasComponent<Game.Vehicles.Car>(v) || !em.HasBuffer<PathElement>(v)) continue;
                    var path = em.GetBuffer<PathElement>(v, true);
                    if (path.Length == 0) continue;
                    n++;
                    for (int i = 0; i < path.Length; i += 2)
                        if (em.TryGetComponent<Curve>(path[i].m_Target, out var cv) && math.distancesq(MathUtils.Position(cv.m_Bezier, 0.5f).xz, cb) <= rb2) { linked++; break; }
                }
            }
            return n == 0 ? (double?)null : (double)linked / n;
        }

        static void ReadEnds(Entity v, Seen s)
        {
            var em = G.EM;
            if (em.HasBuffer<PathElement>(v))
            {
                var path = em.GetBuffer<PathElement>(v, true);
                if (path.Length > 0)
                {
                    var first = path[0];
                    s.fromOk = SenseUtil.TryPos(first.m_Target, out s.from, first.m_TargetDelta.x);
                    s.fromOut = s.fromOk && SenseUtil.IsOutside(first.m_Target);
                    var last = path[path.Length - 1];
                    if (SenseUtil.TryPos(last.m_Target, out s.to, last.m_TargetDelta.y)) { s.toOk = true; s.toOut = SenseUtil.IsOutside(last.m_Target); }
                }
            }
            float2 tp = default;
            if (em.TryGetComponent<Target>(v, out var t) && t.m_Target != Entity.Null && SenseUtil.TryPos(t.m_Target, out tp))
            { s.to = tp; s.toOk = true; s.toOut = SenseUtil.IsOutside(t.m_Target); }
        }

        /// <summary>One look at the watched lanes: new cars get their ends read once.</summary>
        static void Sample(List<Entity> lanes, Dictionary<Entity, Seen> seen)
        {
            var em = G.EM;
            foreach (var lane in lanes)
            {
                if (!em.Exists(lane) || !em.HasBuffer<LaneObject>(lane)) continue;
                foreach (var lo in em.GetBuffer<LaneObject>(lane, true))
                {
                    var v = lo.m_LaneObject;
                    if (seen.ContainsKey(v) || !em.Exists(v) || !em.HasComponent<Game.Vehicles.Car>(v) || em.HasComponent<Game.Vehicles.CarTrailer>(v)) continue;
                    var s = new Seen { kind = SenseUtil.KindOf(v) };
                    ReadEnds(v, s);
                    seen[v] = s;
                }
            }
        }

        /// <summary>Survey over 'minutes' game minutes (0 = one snapshot), one look every ~120 sim frames (a car needs longer to cross a segment).</summary>
        public static IEnumerator Survey(List<Entity> nets, float2 center, float radius, float minutes, float throughRadius, int top, Action<RouteSurvey> done)
        {
            var lanes = LanesOf(nets);
            var seen = new Dictionary<Entity, Seen>();
            uint start = SenseUtil.Frame, end = start + (uint)(minutes * SenseUtil.FramesPerGameMinute);
            int samples = 0;
            while (true)
            {
                long t0 = Perf.Now(); Sample(lanes, seen); Perf.Add("geist.routes.sample", t0); samples++;
                if (SenseUtil.Frame >= end) break;
                uint next = SenseUtil.Frame + 120;
                var w = new WaitUntil(() => SenseUtil.Frame >= next || !G.CityLoaded, 60);
                yield return w;
                if (w.TimedOut || !G.CityLoaded) break;   // paused: report what we have
            }
            done(Build(seen, nets, center, radius, SenseUtil.Minutes(SenseUtil.Frame - start), samples, throughRadius, top));
        }

        static RouteSurvey Build(Dictionary<Entity, Seen> seen, List<Entity> nets, float2 center, float radius, float window, int samples, float throughRadius, int top)
        {
            var places = new PlaceIndex();
            var res = new RouteSurvey
            {
                where = new Area { center = SenseUtil.Geo(center), radius = radius, district = places.DistrictAt(center) },
                segments = nets.Select(Ids.Of).ToList(), vehicles = seen.Count, samples = samples, windowMinutes = (float)Math.Round(window, 1),
                gameTime = SenseUtil.GameTime(), throughRadius = throughRadius,
            };
            var origins = new PlaceTally(); var dests = new PlaceTally();
            var pairs = new Dictionary<(string, string), (int n, bool through, Dictionary<string, int> kinds)>();
            int through = 0, local = 0, known = 0;
            foreach (var s in seen.Values)
            {
                SenseUtil.Inc(res.byKind, s.kind);
                if (!s.fromOk || !s.toOk) { res.unknownEnds++; continue; }
                known++;
                bool farFrom = math.distance(s.from, center) > throughRadius, farTo = math.distance(s.to, center) > throughRadius;
                bool isThrough = farFrom && farTo;
                if (isThrough) through++; else local++;
                var pf = places.Of(s.from, s.fromOut); var pt = places.Of(s.to, s.toOut);
                origins.Add(pf, s.from, s.kind); dests.Add(pt, s.to, s.kind);
                var k = (pf.key, pt.key);
                var cur = pairs.TryGetValue(k, out var x) ? x : (0, isThrough, new Dictionary<string, int>());
                SenseUtil.Inc(cur.Item3, s.kind);
                pairs[k] = (cur.Item1 + 1, cur.Item2 && isThrough, cur.Item3);
            }
            res.throughShare = known > 0 ? (float)Math.Round((double)through / known, 3) : 0;
            res.localShare = known > 0 ? (float)Math.Round((double)local / known, 3) : 0;
            res.origins = origins.Top(top, true); res.destinations = dests.Top(top, true);
            res.pairs = pairs.OrderByDescending(kv => kv.Value.n).Take(top).Select(kv => new OdPair
            {
                from = origins.PlaceOf(kv.Key.Item1), to = dests.PlaceOf(kv.Key.Item2), vehicles = kv.Value.n,
                share = known > 0 ? (float)Math.Round((double)kv.Value.n / known, 3) : 0, through = kv.Value.through, byKind = kv.Value.kinds,
            }).ToList();
            res.stuckServiceVehicles = ServiceSense.StuckNear(center, radius + 50);
            if (seen.Count == 0) res.note = "no cars on these lanes during the window (is the simulation paused?)";
            return res;
        }
    }
}
