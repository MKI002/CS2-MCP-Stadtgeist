using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Director;
using ClaudeCity.Input;
using ClaudeCity.Query;
using Colossal.Mathematics;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    // =====================================================================================================
    // Measuring traffic
    // =====================================================================================================
    public static class Traffic
    {
        public sealed class SegStat
        {
            public Entity e; public string id, prefab; public float length, flowIndex; public int lanes, vehicles, stopped;
            public float speedSum, limitSum; public float2 mid;
        }
        public sealed class Snapshot
        {
            public List<SegStat> segs = new List<SegStat>();
            public int vehicles, stopped, bottlenecks, accidents, nodeVehicles, nodeStopped;
            public float speedSum, limitSum, flowIndexWeighted, lengthSum;
            public Dictionary<string, int> blockers = new Dictionary<string, int>();
            public HashSet<Entity> seen = new HashSet<Entity>();
        }

        static float HalfIndex(float4 dur, float4 dist)
        {
            float4 s = new float4(dur.x > 0 ? math.saturate(dist.x / dur.x) : 1, dur.y > 0 ? math.saturate(dist.y / dur.y) : 1, dur.z > 0 ? math.saturate(dist.z / dur.z) : 1, dur.w > 0 ? math.saturate(dist.w / dur.w) : 1);
            return math.csum(s) * 0.125f + math.cmin(s) * 0.5f;
        }

        static void Lanes(Entity owner, Snapshot snap, SegStat st, ref int laneCount, bool isNode)
        {
            var em = G.EM;
            if (!em.HasBuffer<Game.Net.SubLane>(owner)) return;
            foreach (var sl in em.GetBuffer<Game.Net.SubLane>(owner, true))
            {
                var lane = sl.m_SubLane;
                if (!em.Exists(lane) || !em.HasComponent<Game.Net.CarLane>(lane) || em.HasComponent<MasterLane>(lane)) continue;
                if (!isNode) laneCount++;
                if (em.HasComponent<Bottleneck>(lane)) snap.bottlenecks++;
                if (!em.HasBuffer<LaneObject>(lane)) continue;
                float limit = math.max(1f, em.GetComponentData<Game.Net.CarLane>(lane).m_SpeedLimit);
                foreach (var lo in em.GetBuffer<LaneObject>(lane, true))
                {
                    var v = lo.m_LaneObject;
                    if (!em.Exists(v) || !em.HasComponent<Game.Vehicles.Car>(v)) continue;
                    float speed = em.HasComponent<Game.Objects.Moving>(v) ? math.length(em.GetComponentData<Game.Objects.Moving>(v).m_Velocity) : 0f;
                    bool stopped = speed < 1f;
                    snap.vehicles++; snap.speedSum += math.min(speed, limit); snap.limitSum += limit; if (stopped) snap.stopped++;
                    if (isNode) { snap.nodeVehicles++; if (stopped) snap.nodeStopped++; }
                    if (st != null) { st.vehicles++; st.speedSum += math.min(speed, limit); st.limitSum += limit; if (stopped) st.stopped++; }
                    snap.seen.Add(v);
                    if (em.HasComponent<Game.Vehicles.Blocker>(v))
                    {
                        var b = em.GetComponentData<Game.Vehicles.Blocker>(v);
                        if (b.m_Type != Game.Vehicles.BlockerType.None && b.m_Blocker != Entity.Null)
                        {
                            string k = b.m_Type.ToString();
                            snap.blockers[k] = snap.blockers.TryGetValue(k, out var n) ? n + 1 : 1;
                        }
                    }
                }
            }
        }

        public static Snapshot Take(float2 c, float r)
        {
            var em = G.EM; var snap = new Snapshot();
            foreach (var e in Scan.Nets(c, r, nodes: true))
            {
                var pf = G.PrefabOf(e);
                if (Scan.NetLayer(pf) != "road") continue;
                if (em.HasComponent<Edge>(e))
                {
                    var curve = em.GetComponentData<Curve>(e);
                    var st = new SegStat { e = e, id = Ids.Of(e), prefab = G.PrefabName(pf), length = curve.m_Length, mid = MathUtils.Position(curve.m_Bezier, 0.5f).xz };
                    if (em.HasComponent<Road>(e))
                    {
                        var rd = em.GetComponentData<Road>(e);
                        st.flowIndex = (HalfIndex(rd.m_TrafficFlowDuration0, rd.m_TrafficFlowDistance0) + HalfIndex(rd.m_TrafficFlowDuration1, rd.m_TrafficFlowDistance1)) / 2;
                    }
                    else st.flowIndex = 1;
                    int lanes = 0; Lanes(e, snap, st, ref lanes, false); st.lanes = lanes;
                    if (em.HasComponent<Game.Events.AccidentSite>(e)) snap.accidents++;
                    snap.segs.Add(st);
                    snap.flowIndexWeighted += st.flowIndex * st.length; snap.lengthSum += st.length;
                }
                else if (em.HasComponent<Game.Net.Node>(e))
                {
                    int dummy = 0; Lanes(e, snap, null, ref dummy, true);
                }
            }
            return snap;
        }

        public static object Describe(Snapshot s, int worst = 8) => new
        {
            vehicles = s.vehicles,
            delayIndex = s.limitSum > 0 ? Math.Round(1 - s.speedSum / s.limitSum, 3) : 0,
            stoppedShare = s.vehicles > 0 ? Math.Round((double)s.stopped / s.vehicles, 3) : 0,
            vehiclesWaitingAtJunctions = s.nodeStopped,
            queuedBehind = s.blockers,
            bottlenecks = s.bottlenecks, accidents = s.accidents,
            flowIndex = s.lengthSum > 0 ? Math.Round(s.flowIndexWeighted / s.lengthSum, 3) : 1,
            worstSegments = s.segs.Where(x => x.vehicles > 0 || x.flowIndex < 0.9f).OrderBy(x => x.flowIndex).ThenByDescending(x => x.lanes > 0 && x.length > 0 ? x.vehicles / (x.lanes * x.length / 1000f) : 0).Take(worst).Select(x => new
            {
                x.id, x.prefab, at = new { x = Math.Round(x.mid.x), z = Math.Round(x.mid.y) }, flowIndex = Math.Round(x.flowIndex, 2), x.vehicles, x.stopped, x.lanes,
                speedRatio = x.limitSum > 0 ? Math.Round(x.speedSum / x.limitSum, 2) : 1, vehiclesPerLaneKm = x.lanes > 0 && x.length > 0 ? Math.Round(x.vehicles / (x.lanes * x.length / 1000f), 1) : 0,
            }).ToList(),
        };

        public sealed class Measurement
        {
            public string label; public float2 center; public float radius; public float hours; public int samples;
            public double delayIndex, stoppedShare, vehiclesAvg, junctionWaitAvg, flowIndex, throughputPerHour; public int bottlenecksMax, accidentsMax;
            public Dictionary<string, double> queuedAvg = new Dictionary<string, double>();
            public string time;
        }
        public static readonly Dictionary<string, Measurement> Saved = new Dictionary<string, Measurement>(StringComparer.OrdinalIgnoreCase);

        public static IEnumerator Measure(float2 c, float r, float hours, string label, Action<Measurement> done)
        {
            var sim = G.Sys<SimulationSystem>();
            uint start = sim.frameIndex, frames = (uint)(hours * 262144f / 24f);
            if (sim.selectedSpeed <= 0) sim.selectedSpeed = 1;
            var m = new Measurement { label = label, center = c, radius = r, hours = hours };
            try { m.time = G.Sys<TimeSystem>().GetCurrentDateTime().ToString("yyyy-MM-dd HH:mm"); } catch { }
            double speed = 0, limit = 0, stopped = 0, veh = 0, wait = 0; var seen = new HashSet<Entity>(); var q = new Dictionary<string, double>();
            uint last = 0; float realStart = UnityEngine.Time.realtimeSinceStartup;
            AutoPilot.Measuring++;
            while (sim.frameIndex - start < frames)
            {
                if (UnityEngine.Time.realtimeSinceStartup - realStart > 900) break;     // safety: 15 real minutes max
                if (sim.frameIndex - last >= 24 || last == 0)
                {
                    last = sim.frameIndex;
                    var s = Take(c, r);
                    speed += s.speedSum; limit += s.limitSum; stopped += s.stopped; veh += s.vehicles; wait += s.nodeStopped; m.samples++;
                    foreach (var v in s.seen) seen.Add(v);
                    foreach (var kv in s.blockers) q[kv.Key] = (q.TryGetValue(kv.Key, out var n) ? n : 0) + kv.Value;
                    m.bottlenecksMax = math.max(m.bottlenecksMax, s.bottlenecks); m.accidentsMax = math.max(m.accidentsMax, s.accidents);
                    m.flowIndex = s.lengthSum > 0 ? s.flowIndexWeighted / s.lengthSum : 1;
                }
                yield return new WaitFrames(2);
            }
            AutoPilot.Measuring = math.max(0, AutoPilot.Measuring - 1);
            float gotHours = (sim.frameIndex - start) * 24f / 262144f;
            m.hours = gotHours;
            m.delayIndex = limit > 0 ? Math.Round(1 - speed / limit, 3) : 0;
            m.stoppedShare = veh > 0 ? Math.Round(stopped / veh, 3) : 0;
            m.vehiclesAvg = m.samples > 0 ? Math.Round(veh / m.samples, 1) : 0;
            m.junctionWaitAvg = m.samples > 0 ? Math.Round(wait / m.samples, 1) : 0;
            m.throughputPerHour = gotHours > 0 ? Math.Round(seen.Count / gotHours, 0) : 0;
            foreach (var kv in q) m.queuedAvg[kv.Key] = Math.Round(kv.Value / math.max(1, m.samples), 1);
            m.flowIndex = Math.Round(m.flowIndex, 3);
            if (!string.IsNullOrEmpty(label)) Saved[label] = m;
            done?.Invoke(m);
        }

        /// <summary>Lower is better. Delay dominates, waiting at junctions and gridlock add.</summary>
        public static double Badness(Measurement m) => m.delayIndex + 0.5 * m.stoppedShare + 0.02 * m.bottlenecksMax + 0.05 * m.accidentsMax;

        public static object Compare(Measurement a, Measurement b) => new
        {
            before = a, after = b,
            delayIndexChange = Math.Round(b.delayIndex - a.delayIndex, 3),
            stoppedShareChange = Math.Round(b.stoppedShare - a.stoppedShare, 3),
            throughputChange = Math.Round(b.throughputPerHour - a.throughputPerHour),
            verdict = Badness(b) < Badness(a) - 0.01 ? "better" : Badness(b) > Badness(a) + 0.01 ? "worse" : "about the same",
        };
    }

    public sealed class TrafficApi
    {
        [Api("GET /traffic", "Live traffic around a point: vehicles, delay index (0 = free flow, 1 = standstill), share of stopped cars, cars waiting at junctions, what they queue behind (Signal = red light, Crossing = yielding, Continuing = jam), bottlenecks, accidents, the game's flow index (slow, ~1 day average), and the worst segments.",
            Args = "x,z; radius (default 300)")]
        object Now(ApiRequest r)
        {
            G.RequireCity();
            var c = new float2(r.RequireFloat("x"), r.RequireFloat("z"));
            return Traffic.Describe(Traffic.Take(c, math.clamp(r.Float("radius", 300), 30, 2000)), r.Int("limit", 8));
        }

        [Api("POST /traffic/measure", "Measure traffic around a point over in-game time (samples every ~24 frames while the simulation runs). Save under a label to compare before/after a change.",
            Args = "x,z; radius (default 250); hours (game hours, default 1); label")]
        IEnumerator Measure(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            var c = new float2(r.RequireFloat("x"), r.RequireFloat("z"));
            Traffic.Measurement res = null;
            yield return Traffic.Measure(c, math.clamp(r.Float("radius", 250), 30, 2000), math.clamp(r.Float("hours", 1), 0.1f, 24), r.Str("label"), m => res = m);
            yield return res;
        }

        [Api("GET /traffic/compare", "Compare two saved traffic measurements (labels).", Args = "a, b (labels)")]
        object Compare(ApiRequest r)
        {
            if (!Traffic.Saved.TryGetValue(r.Require("a"), out var a)) throw new ApiException(404, $"no measurement '{r.Str("a")}' (have: {string.Join(", ", Traffic.Saved.Keys)})");
            if (!Traffic.Saved.TryGetValue(r.Require("b"), out var b)) throw new ApiException(404, $"no measurement '{r.Str("b")}' (have: {string.Join(", ", Traffic.Saved.Keys)})");
            return Traffic.Compare(a, b);
        }
    }

    // =====================================================================================================
    // Traffic controls, vanilla roundabouts, interchange stamps
    // =====================================================================================================
    public sealed class TrafficControlActions
    {
        public static Entity NodeAt(ApiRequest r, float radius = 30)
        {
            if (r.Has("node")) { var n = G.RequireEntity(r.Str("node"), "node"); if (!G.EM.HasComponent<Game.Net.Node>(n)) throw new ApiException(400, "'node' is not a network node"); return n; }
            var p = new float2(r.RequireFloat("x"), r.RequireFloat("z"));
            var em = G.EM;
            var best = Scan.Nets(p, radius, nodes: true).Where(e => em.HasComponent<Game.Net.Node>(e) && Scan.NetLayer(G.PrefabOf(e)) == "road" && em.HasBuffer<ConnectedEdge>(e))
                .OrderByDescending(e => em.GetBuffer<ConnectedEdge>(e, true).Length >= 3).ThenBy(e => math.distance(em.GetComponentData<Game.Net.Node>(e).m_Position.xz, p)).FirstOrDefault();
            if (best == Entity.Null) throw new ApiException(404, $"no road node within {radius} m of ({p.x:0},{p.y:0})");
            return best;
        }
        public static string Controls(Entity node)
        {
            var em = G.EM; var l = new List<string>();
            if (em.HasComponent<Game.Net.TrafficLights>(node)) l.Add("traffic lights");
            if (em.HasComponent<Game.Net.Roundabout>(node)) l.Add("roundabout");
            if (em.HasComponent<Upgraded>(node))
            {
                var f = em.GetComponentData<Upgraded>(node).m_Flags.m_General;
                if ((f & CompositionFlags.General.AllWayStop) != 0) l.Add("all-way stop");
                if ((f & CompositionFlags.General.RemoveTrafficLights) != 0) l.Add("lights removed");
            }
            return l.Count == 0 ? "uncontrolled" : string.Join(", ", l);
        }

        [Api("POST /build/traffic-control", "Add or remove a traffic control with the real road-services tool: 'Traffic Lights' or 'All-way Stop' on an intersection node; 'Forbid Left Turn' / 'Forbid Right Turn' / 'Forbid Straight' / 'Crosswalk' on the end of an incoming segment at a node. remove=true right-clicks (removes / turns off automatic lights).",
            Exclusive = true, Args = "control; node (id) or x,z; segment (id, for turn bans/crosswalk: the incoming segment); remove (bool)")]
        IEnumerator Control(ApiRequest r, JobContext ctx)
        {
            var prefab = G.FindPrefab<NetPrefab>(r.Require("control"));
            var node = NodeAt(r); var em = G.EM;
            var np = em.GetComponentData<Game.Net.Node>(node).m_Position;
            float3 target = np;
            if (r.Has("segment"))
            {
                var seg = G.RequireEntity(r.Str("segment"), "segment");
                var ed = em.GetComponentData<Edge>(seg); var bz = em.GetComponentData<Curve>(seg).m_Bezier;
                float t = ed.m_Start == node ? 0.2f : 0.8f;
                target = MathUtils.Position(bz, t);
            }
            string before = Controls(node);
            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(np, 50, pitch: 60);
            yield return Driver.SelectPrefab(prefab, ctx);
            var tool = G.Sys<NetToolSystem>();
            if (tool.actualMode != NetToolSystem.Mode.Replace) tool.mode = NetToolSystem.Mode.Replace;
            yield return new WaitFrames(3);
            yield return Driver.Glide(target);
            yield return new WaitFrames(3);
            // lights/stops: check the node really ends up in the asked state. A click on a node whose automatic lights
            // were switched off first clears that switch, so it can take another click; the game also updates a few frames later.
            bool remove = r.Bool("remove");
            Func<bool> want = null;
            if (!r.Has("segment") && prefab.name == "Traffic Lights") want = () => em.HasComponent<Game.Net.TrafficLights>(node) != remove;
            if (!r.Has("segment") && prefab.name == "All-way Stop") want = () => (em.HasComponent<Upgraded>(node) && (em.GetComponentData<Upgraded>(node).m_Flags.m_General & CompositionFlags.General.AllWayStop) != 0) != remove;
            bool ok = true;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (want != null && want()) break;   // already as asked: no click (a click could toggle it)
                yield return Driver.ClickChecked(ctx, (remove ? "remove " : "add ") + prefab.name, remove ? Btn.Secondary : Btn.Apply);
                if (want == null) break;
                var settle = new WaitUntil(() => want(), 1.5f);
                yield return settle;
                ok = want();
                if (ok) break;
            }
            yield return Driver.End();
            yield return new WaitFrames(8);
            if (want != null) ok = want();
            if (!ok) ctx.Note($"warning: the node is still '{Controls(node)}' after trying to {(remove ? "remove" : "add")} {prefab.name}");
            yield return new { ok, node = Ids.Of(node), control = prefab.name, removed = remove, before, after = Controls(node), log = ctx.Log };
        }

        [Api("POST /build/roundabout/vanilla", "Place one of the game's roundabouts on an existing intersection node (Object Tool, one click on the node). size small (no unlock) | medium | large | xl (need dev node RoundaboutsNode); variant 1-10 (look).",
            Exclusive = true, Args = "node (id) or x,z; size (default small); variant (default 1)")]
        IEnumerator Vanilla(ApiRequest r, JobContext ctx)
        {
            string size = (r.Str("size", "small") ?? "small").ToLowerInvariant();
            string name = (size == "xl" ? "XL" : char.ToUpperInvariant(size[0]) + size.Substring(1)) + "Roundabout" + math.clamp(r.Int("variant", 1), 1, 10).ToString("00");
            var prefab = G.FindPrefab<ObjectPrefab>(name);
            var node = NodeAt(r); var em = G.EM;
            var np = em.GetComponentData<Game.Net.Node>(node).m_Position;
            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(np, 60, pitch: 60);
            yield return Driver.SelectPrefab(prefab, ctx);
            yield return new WaitFrames(3);
            yield return Driver.Glide(np);
            yield return new WaitFrames(3);
            yield return Driver.ClickChecked(ctx, "place " + name);
            yield return Driver.End();
            yield return new WaitFrames(10);
            bool ok = em.Exists(node) && em.HasComponent<Game.Net.Roundabout>(node);
            if (!ok) ctx.Note("the node did not become a roundabout (maybe a road type that doesn't support it)");
            yield return new { ok, node = Ids.Of(node), prefab = name, radius = ok ? (float?)Math.Round(em.GetComponentData<Game.Net.Roundabout>(node).m_Radius, 1) : null, log = ctx.Log };
        }

        [Api("POST /build/stamp", "Place a ready-made interchange/intersection asset ('Intersection 10 Trumpet', 'Intersection 8 Partial Cloverleaf', 'Intersection 9 Cloverleaf', ... need dev node IntersectionsNode) with one click. Its road ends snap to existing roads when they line up; loose ends are reported so you can connect them with build/net.",
            Exclusive = true, Args = "prefab; x,z (centre); rotation (deg)")]
        IEnumerator Stamp(ApiRequest r, JobContext ctx)
        {
            var prefab = G.FindPrefab<ObjectPrefab>(r.Require("prefab"));
            var at = G.Ground(r.RequireFloat("x"), r.RequireFloat("z"));
            var fp = SiteFinder.FootprintOf(G.EntityOf(prefab));
            var before = new HashSet<Entity>(Scan.Nets(at.xz, math.max(fp.x, fp.y), nodes: true));
            var so = new Sub.Outcome();   // big change: safety save first
            yield return Sub.Run("/game/save", new { name = Core.AutoPilot.NextSaveName() }, ctx, so);
            yield return new WaitSeconds(3f);
            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(at, math.max(fp.x, fp.y) * 0.6f, pitch: 70);
            yield return Driver.SelectPrefab(prefab, ctx);
            if (r.Has("rotation")) Patch_ObjectToolRotation.PendingYawDeg = r.Float("rotation");
            yield return new WaitFrames(4);
            yield return Driver.Glide(at);
            yield return new WaitFrames(4);
            yield return Driver.ClickChecked(ctx, "place " + prefab.name, waitValidSeconds: 3f);
            Patch_ObjectToolRotation.PendingYawDeg = null;
            yield return Driver.End();
            yield return new WaitFrames(10);
            var em = G.EM;
            var created = Scan.Nets(at.xz, math.max(fp.x, fp.y), nodes: true).Where(e => !before.Contains(e)).ToList();
            var loose = created.Where(e => em.HasComponent<Game.Net.Node>(e) && em.HasBuffer<ConnectedEdge>(e) && em.GetBuffer<ConnectedEdge>(e, true).Length == 1 && Scan.NetLayer(G.PrefabOf(e)) == "road")
                .Select(e => new { node = Ids.Of(e), position = em.GetComponentData<Game.Net.Node>(e).m_Position }).ToList();
            yield return new { ok = true, prefab = prefab.name, segments = created.Count(e => em.HasComponent<Edge>(e)), looseEnds = loose, log = ctx.Log };
        }
    }

    // =====================================================================================================
    // Designing our own intersections
    // =====================================================================================================
    public static class IntersectionDesigner
    {
        public sealed class Approach { public Entity edge; public string prefab; public float width, angle, length; public float3 ringPoint; }
        public sealed class RoundaboutPlan
        {
            public Entity node; public float3 center; public float radius; public string ringPrefab;
            public List<Approach> approaches = new List<Approach>();
            public List<float3> points = new List<float3>();   // curve-mode chain: P0, ctrl, P1, ctrl, P2 ... P0
            public List<string> problems = new List<string>(); public List<string> notes = new List<string>();
            public List<string> buildingsInside = new List<string>();
        }

        static float Angle(float2 v) { float a = math.degrees(math.atan2(v.y, v.x)); return a < 0 ? a + 360 : a; }
        static float2 Dir(float deg) { float a = math.radians(deg); return new float2(math.cos(a), math.sin(a)); }

        /// <summary>Point on the edge at exactly distance R from c (walking from the node end).</summary>
        static float3? PointAtDistance(Entity edge, Entity node, float3 c, float R)
        {
            var em = G.EM; var bz = em.GetComponentData<Curve>(edge).m_Bezier; var ed = em.GetComponentData<Edge>(edge);
            bool fromStart = ed.m_Start == node;
            float3 prev = MathUtils.Position(bz, fromStart ? 0 : 1);
            for (int i = 1; i <= 200; i++)
            {
                float t = fromStart ? i / 200f : 1 - i / 200f;
                var p = MathUtils.Position(bz, t);
                if (math.distance(p.xz, c.xz) >= R)
                {
                    float d0 = math.distance(prev.xz, c.xz), d1 = math.distance(p.xz, c.xz);
                    float k = d1 > d0 ? (R - d0) / (d1 - d0) : 1;
                    return math.lerp(prev, p, math.saturate(k));
                }
                prev = p;
            }
            return null;
        }

        public static RoundaboutPlan PlanRoundabout(Entity node, float? radius, string ringPrefab)
        {
            var em = G.EM; var plan = new RoundaboutPlan { node = node };
            var c = em.GetComponentData<Game.Net.Node>(node).m_Position; plan.center = c;
            var edges = em.GetBuffer<ConnectedEdge>(node, true).ToNativeArray(Unity.Collections.Allocator.Temp).Select(x => x.m_Edge).Where(e => Scan.NetLayer(G.PrefabOf(e)) == "road").ToList();
            if (edges.Count < 3) plan.problems.Add($"a roundabout needs 3+ roads meeting at the node (found {edges.Count})");
            float maxW = 0;
            foreach (var e in edges)
            {
                var pf = G.PrefabOf(e); var bz = em.GetComponentData<Curve>(e).m_Bezier; var ed = em.GetComponentData<Edge>(e);
                float w = em.HasComponent<NetGeometryData>(pf) ? em.GetComponentData<NetGeometryData>(pf).m_DefaultWidth : 16;
                maxW = math.max(maxW, w);
                float3 near = ed.m_Start == node ? MathUtils.Position(bz, 0.1f) : MathUtils.Position(bz, 0.9f);
                plan.approaches.Add(new Approach { edge = e, prefab = G.PrefabName(pf), width = w, angle = Angle(near.xz - c.xz), length = em.GetComponentData<Curve>(e).m_Length });
                if (G.PrefabName(pf)?.IndexOf("Highway", StringComparison.OrdinalIgnoreCase) >= 0) plan.problems.Add("a highway meets here; use an interchange instead of a roundabout");
            }
            plan.ringPrefab = ringPrefab ?? (maxW >= 32 ? "Large Road Oneway" : maxW >= 24 ? "Medium Road Oneway" : "Small Road Oneway");
            float ringW = plan.ringPrefab.StartsWith("Large") ? 32 : plan.ringPrefab.StartsWith("Medium") ? 24 : 16;
            float R = radius ?? math.max(30f, ringW * 1.25f + maxW * 0.6f + 6f);
            plan.radius = R;
            plan.approaches = plan.approaches.OrderBy(a => a.angle).ToList();
            foreach (var a in plan.approaches)
            {
                if (a.length < R + 12) { plan.problems.Add($"approach {a.prefab} {Ids.Of(a.edge)} is only {a.length:0} m long; it must reach beyond the ring (> {R + 12:0} m) - extend it or pick a smaller radius"); continue; }
                var p = PointAtDistance(a.edge, node, c, R);
                if (p == null) { plan.problems.Add($"approach {Ids.Of(a.edge)} never leaves the ring"); continue; }
                a.ringPoint = p.Value;
            }
            // spacing between neighbouring approaches along the ring
            for (int i = 0; i < plan.approaches.Count; i++)
            {
                var a = plan.approaches[i]; var b = plan.approaches[(i + 1) % plan.approaches.Count];
                float d = (b.angle - a.angle + 360) % 360; if (plan.approaches.Count == 1) d = 360;
                float arc = math.radians(d) * R;
                if (arc < (a.width + b.width) * 0.75f + 8) plan.problems.Add($"approaches at {a.angle:0} and {b.angle:0} deg are too close together on a {R:0} m ring ({arc:0} m apart); use a bigger radius");
            }
            // other nodes / buildings inside the ring
            foreach (var e in Scan.Nets(c.xz, R + 6, nodes: true))
            {
                if (e == node || !em.HasComponent<Game.Net.Node>(e) || Scan.NetLayer(G.PrefabOf(e)) != "road") continue;
                if (math.distance(em.GetComponentData<Game.Net.Node>(e).m_Position.xz, c.xz) < R + 4) plan.problems.Add($"another junction {Ids.Of(e)} lies within the ring; choose a smaller radius or another spot");
            }
            foreach (var e in Scan.Objects(c.xz, R + 12))
            {
                if (!em.HasComponent<Game.Buildings.Building>(e) || !Driver.IsProtected(e)) continue;   // zoned growables may be replaced
                var tp = em.GetComponentData<Game.Objects.Transform>(e).m_Position;
                if (math.distance(tp.xz, c.xz) < R + ringW) plan.buildingsInside.Add($"{G.NameOfPrefabOf(e)} {Ids.Of(e)}");
            }
            if (plan.buildingsInside.Count > 0) plan.notes.Add($"{plan.buildingsInside.Count} buildings stand where the ring goes; they would be demolished (allowDemolish=true) - or pick a smaller radius");
            if (plan.problems.Count > 0) return plan;

            // ring chain, counter-clockwise seen from above (right-hand traffic), arcs <= 90 deg
            var ring = new List<(float ang, float3 p)>();
            foreach (var a in plan.approaches) ring.Add((Angle(a.ringPoint.xz - c.xz), a.ringPoint));
            plan.points.Add(ring[0].p);
            for (int i = 0; i < ring.Count; i++)
            {
                float a0 = ring[i].ang, a1 = ring[(i + 1) % ring.Count].ang; float span = (a1 - a0 + 360) % 360; if (span == 0) span = 360;
                int k = (int)math.ceil(span / 90f); float step = span / k;
                for (int s = 0; s < k; s++)
                {
                    float sa = a0 + step * s, ea = a0 + step * (s + 1), mid = (sa + ea) / 2;
                    var ctrl2 = c.xz + Dir(mid) * (R / math.cos(math.radians(step / 2)));
                    plan.points.Add(G.Ground(ctrl2.x, ctrl2.y));
                    if (s == k - 1) plan.points.Add(ring[(i + 1) % ring.Count].p);
                    else { var e2 = c.xz + Dir(ea) * R; plan.points.Add(G.Ground(e2.x, e2.y)); }
                }
            }
            plan.notes.Add($"ring: {plan.ringPrefab}, radius {R:0} m, {plan.approaches.Count} approaches, drawn counter-clockwise (right-hand traffic)");
            return plan;
        }

        public static object Describe(RoundaboutPlan p) => new
        {
            type = "roundabout", node = Ids.Of(p.node), center = p.center, radius = p.radius, ring = p.ringPrefab,
            approaches = p.approaches.Select(a => new { segment = Ids.Of(a.edge), a.prefab, angle = Math.Round(a.angle), ringPoint = a.ringPoint }).ToList(),
            buildPoints = p.points, feasible = p.problems.Count == 0, problems = p.problems, notes = p.notes, buildingsInTheWay = p.buildingsInside,
        };
    }

    public sealed class IntersectionActions
    {
        [Api("POST /plan/roundabout", "Design (don't build) a custom roundabout for an intersection node: ring of one-way arcs through the approach roads, radius from the road widths. Returns geometry, feasibility problems and what's in the way.",
            Args = "node (id) or x,z; radius (m, optional); ringPrefab (optional, e.g. 'Medium Road Oneway')")]
        object PlanRoundabout(ApiRequest r)
        {
            G.RequireCity();
            var node = TrafficControlActions.NodeAt(r);
            return IntersectionDesigner.Describe(IntersectionDesigner.PlanRoundabout(node, r.Has("radius") ? r.Float("radius") : (float?)null, r.Str("ringPrefab")));
        }

        [Api("POST /build/roundabout", "Design and build our own roundabout at an intersection: draws the one-way ring (counter-clockwise) through the approach roads with the real Net Tool, removes the old crossing inside, turns off automatic lights on the ring, and optionally measures traffic before/after.",
            Exclusive = true, Args = "node (id) or x,z; radius; ringPrefab; measureHours (0 = don't measure; e.g. 1); allowDemolish")]
        IEnumerator BuildRoundabout(ApiRequest r, JobContext ctx)
        {
            var node = TrafficControlActions.NodeAt(r); var em = G.EM;
            var plan = IntersectionDesigner.PlanRoundabout(node, r.Has("radius") ? r.Float("radius") : (float?)null, r.Str("ringPrefab"));
            if (plan.problems.Count > 0) throw new ApiException(422, "roundabout not feasible: " + string.Join("; ", plan.problems), IntersectionDesigner.Describe(plan));
            if (plan.buildingsInside.Count > 0 && !ctx.AllowDemolish) throw new ApiException(422, $"the ring would demolish {plan.buildingsInside.Count} buildings ({string.Join(", ", plan.buildingsInside.Take(5))}); pass allowDemolish=true or a smaller radius", IntersectionDesigner.Describe(plan));
            var c = plan.center.xz; float measureH = r.Float("measureHours", 0);
            Traffic.Measurement before = null, after = null;
            if (measureH > 0) { ctx.Note($"measuring traffic for {measureH} h before the change"); yield return Traffic.Measure(c, plan.radius + 200, measureH, "before-roundabout-" + Ids.Of(node), m => before = m); }

            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(plan.center, plan.radius + 40, pitch: 68);
            foreach (var a in plan.approaches) VirtualCursorRenderSystem.AddRing(a.ringPoint, 6f, 20f);
            var outc = new Sub.Outcome();
            yield return Sub.Run("/build/net", new { prefab = plan.ringPrefab, points = plan.points.Select(p => new { x = p.x, z = p.z }).ToList(), mode = "curve", snap = "exact", straighten = false, allowDemolish = ctx.AllowDemolish }, ctx, outc);
            if (!outc.Ok) throw new ApiException(422, "building the ring failed: " + outc.Message, outc.Details);

            // remove the old crossing inside the ring
            yield return new WaitFrames(10);
            var inside = Scan.Nets(c, plan.radius, nodes: false).Where(e => em.HasComponent<Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == "road" && !(G.PrefabName(G.PrefabOf(e)) ?? "").Contains("Oneway")).Where(e =>
            {
                var ed = em.GetComponentData<Edge>(e);
                float d0 = math.distance(em.GetComponentData<Game.Net.Node>(ed.m_Start).m_Position.xz, c), d1 = math.distance(em.GetComponentData<Game.Net.Node>(ed.m_End).m_Position.xz, c);
                return d0 < plan.radius - 2 || d1 < plan.radius - 2;
            }).Select(Ids.Of).ToList();
            if (inside.Count > 0)
            {
                var bo = new Sub.Outcome();
                yield return Sub.Run("/build/bulldoze", new { targets = inside }, ctx, bo);
                if (!bo.Ok) ctx.Note("could not remove the old crossing: " + bo.Message);
            }
            // automatic traffic lights don't belong on a roundabout ring
            yield return new WaitFrames(10);
            foreach (var n in Scan.Nets(c, plan.radius + 3, nodes: true).Where(e => em.HasComponent<Game.Net.Node>(e) && em.HasComponent<Game.Net.TrafficLights>(e)).ToList())
            {
                var lo = new Sub.Outcome();
                yield return Sub.Run("/build/traffic-control", new { control = "Traffic Lights", node = Ids.Of(n), remove = true }, ctx, lo);
            }
            if (measureH > 0)
            {
                yield return new WaitSeconds(2);
                ctx.Note($"measuring traffic for {measureH} h after the change");
                yield return Traffic.Measure(c, plan.radius + 200, measureH, "after-roundabout-" + Ids.Of(node), m => after = m);
            }
            if (Actions.NetActions.Film(r)) dir?.Play(ShotFactory.ForBuild("road", new[] { plan.center }, plan.radius + 30));
            yield return new { ok = true, design = IntersectionDesigner.Describe(plan), removedOldCrossing = inside.Count, comparison = before != null && after != null ? Traffic.Compare(before, after) : null, log = ctx.Log };
        }

        [Api("POST /traffic/optimize-junction", "Try traffic-control variants on one junction (traffic lights / all-way stop / no lights), measure each for a while in game time, and keep the best. Variants are measured in a mirrored order (A B C C B A) and averaged, so traffic growing during the test doesn't favour the first ones; ranking uses delay, stops and throughput. The winner (or the original control) is always re-applied.",
            Exclusive = true, Args = "node (id) or x,z; hoursEach (default 0.5 per run); radius (default 200); variants (default ['Traffic Lights','All-way Stop','No Lights']; 'current' = the junction's control now); rounds (1 or 2, default 2 = mirrored)")]
        IEnumerator Optimize(ApiRequest r, JobContext ctx)
        {
            var node = TrafficControlActions.NodeAt(r); var em = G.EM;
            var c = em.GetComponentData<Game.Net.Node>(node).m_Position.xz;
            float h = math.clamp(r.Float("hoursEach", 0.5f), 0.2f, 6f), rad = r.Float("radius", 200);
            // the control the junction has now, as one of the concrete variants (so 'current' can be restored exactly)
            string original = em.HasComponent<Game.Net.TrafficLights>(node) ? "Traffic Lights" : Upg(node, CompositionFlags.General.AllWayStop) ? "All-way Stop" : "No Lights";
            var variants = (r.Has("variants") ? r.Get<string[]>("variants").ToList() : new List<string> { "Traffic Lights", "All-way Stop", "No Lights" })
                           .Select(v => v == "current" ? original : v).Distinct().ToList();
            IEnumerator Apply(string v, Sub.Outcome o)
            {
                // two rounds: removing a stop can bring the junction's automatic lights back, which then need switching off too
                for (int round = 0; round < 2; round++)
                {
                    yield return ApplyOnce(v, o);
                    if (o.Ok) yield break;
                    o.Error = null;
                }
            }
            IEnumerator ApplyOnce(string v, Sub.Outcome o)
            {
                bool lights = em.HasComponent<Game.Net.TrafficLights>(node), stop = Upg(node, CompositionFlags.General.AllWayStop);
                if (v != "All-way Stop" && stop) yield return Sub.Run("/build/traffic-control", new { control = "All-way Stop", node = Ids.Of(node), remove = true }, ctx, new Sub.Outcome());
                if (v != "Traffic Lights" && lights) yield return Sub.Run("/build/traffic-control", new { control = "Traffic Lights", node = Ids.Of(node), remove = true }, ctx, new Sub.Outcome());
                if (v == "Traffic Lights" && !lights || v == "All-way Stop" && !stop) yield return Sub.Run("/build/traffic-control", new { control = v, node = Ids.Of(node) }, ctx, new Sub.Outcome());
                yield return new WaitFrames(10);
                // judge by the node's real state, not by the sub-calls
                bool hasL = em.HasComponent<Game.Net.TrafficLights>(node), hasS = Upg(node, CompositionFlags.General.AllWayStop);
                o.Ok = v == "Traffic Lights" ? hasL && !hasS : v == "All-way Stop" ? hasS && !hasL : !hasL && !hasS;
                if (!o.Ok) o.Error = new ApiException(422, $"could not set '{v}' (node is '{TrafficControlActions.Controls(node)}')");
            }
            var order = variants.ToList();
            if (r.Int("rounds", 2) >= 2) order.AddRange(Enumerable.Reverse(variants));
            var runs = new List<(string v, Traffic.Measurement m)>(); var failed = new HashSet<string>();
            foreach (var v in order)
            {
                if (!em.Exists(node) || failed.Contains(v)) continue;
                var o = new Sub.Outcome();
                yield return Apply(v, o);
                if (!o.Ok) { ctx.Note($"{v}: {o.Message}"); failed.Add(v); continue; }
                yield return new WaitSeconds(1);
                Traffic.Measurement m = null;
                yield return Traffic.Measure(c, rad, h, $"junction-{Ids.Of(node)}-{v}-{runs.Count}", x => m = x);
                runs.Add((v, m));
                ctx.Note($"{v}: delay {m.delayIndex:0.000}, stopped {m.stoppedShare:P0}, throughput {m.throughputPerHour}/h, vehicles {m.vehiclesAvg:0}");
            }
            if (runs.Count == 0) throw new ApiException(422, "no variant could be measured");
            // average each variant's runs; score on ratios (delay, stopped share) and reward throughput relative to the best
            var agg = runs.GroupBy(x => x.v).Select(g => new
            {
                variant = g.Key,
                delay = g.Average(x => (double)x.m.delayIndex), stopped = g.Average(x => (double)x.m.stoppedShare),
                throughput = g.Average(x => (double)x.m.throughputPerHour), vehicles = g.Average(x => (double)x.m.vehiclesAvg), runs = g.Count(),
            }).ToList();
            double maxTp = Math.Max(1, agg.Max(x => x.throughput));
            var scored = agg.Select(x => new { x.variant, x.delay, x.stopped, x.throughput, x.vehicles, x.runs, score = Math.Round(x.delay + 0.5 * x.stopped - 0.3 * x.throughput / maxTp, 3) }).OrderBy(x => x.score).ToList();
            var best = scored.First().variant;
            // always leave the junction with the winner's control (this also restores the original when it won)
            var fin = new Sub.Outcome();
            yield return Apply(best, fin);
            if (!fin.Ok) ctx.Note($"warning: could not re-apply the winner '{best}': {fin.Message}");
            yield return new
            {
                ok = fin.Ok, node = Ids.Of(node), original, winner = best, finalState = TrafficControlActions.Controls(node),
                results = scored, note = "score = delay + 0.5 x stopped share - 0.3 x throughput/best throughput (lower is better)",
                log = ctx.Log,
            };
        }
        static bool Upg(Entity n, CompositionFlags.General f) => G.EM.HasComponent<Upgraded>(n) && (G.EM.GetComponentData<Upgraded>(n).m_Flags.m_General & f) != 0;
    }
}
