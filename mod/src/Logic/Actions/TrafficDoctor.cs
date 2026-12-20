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
using Game.Tools;
using Newtonsoft.Json.Linq;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    /// <summary>
    /// City-wide traffic doctor: finds congested corridors and junctions (smoothed over several snapshots), and fixes one
    /// step at a time - junction control, roundabout, bigger roads, one-way pairs, bypass / highway links - measuring
    /// before and after each step and rolling back whatever doesn't measurably help.
    /// </summary>
    public static partial class TrafficDoctor
    {
        // ---------------------------------------------------------------------------------------------------------
        // Smoothed live congestion
        // ---------------------------------------------------------------------------------------------------------
        sealed class Ema { public float veh, stopped, speed, limit, flow = 1, length; public int lanes; public string prefab; public float2 mid; public int seen; }
        static readonly Dictionary<Entity, Ema> s_Seg = new Dictionary<Entity, Ema>();
        static readonly Dictionary<Entity, float> s_NodeStopped = new Dictionary<Entity, float>();
        static readonly Dictionary<Entity, float3> s_NodeTurns = new Dictionary<Entity, float3>();   // cars turning left, right, going straight
        static int s_Samples;
        const float Alpha = 0.35f;
        public const double Severe = 40;   // severity at which the autopilot steps in

        static float Mix(float old, float now) => old + (now - old) * Alpha;

        /// <summary>One city-wide snapshot blended into the running averages (cheap: ~0.1 s).</summary>
        public static void Sample()
        {
            var em = G.EM; s_Samples++;
            var snap = Traffic.Take(float2.zero, 9000);
            foreach (var st in snap.segs)
            {
                if (!s_Seg.TryGetValue(st.e, out var m)) s_Seg[st.e] = m = new Ema { veh = st.vehicles, stopped = st.stopped, speed = st.speedSum, limit = st.limitSum };
                else { m.veh = Mix(m.veh, st.vehicles); m.stopped = Mix(m.stopped, st.stopped); m.speed = Mix(m.speed, st.speedSum); m.limit = Mix(m.limit, st.limitSum); }
                m.flow = st.flowIndex; m.lanes = st.lanes; m.length = st.length; m.prefab = st.prefab; m.mid = st.mid; m.seen = s_Samples;
            }
            foreach (var e in s_Seg.Where(kv => kv.Value.seen != s_Samples).Select(kv => kv.Key).ToList()) s_Seg.Remove(e);
            // cars stuck inside junctions
            var seenNodes = new HashSet<Entity>();
            foreach (var n in Scan.Nets(float2.zero, 9000, nodes: true))
            {
                if (!em.HasComponent<Game.Net.Node>(n) || Degree(n) < 3 || Scan.NetLayer(G.PrefabOf(n)) != "road" || !em.HasBuffer<Game.Net.SubLane>(n)) continue;
                int stopped = 0; var turns = float3.zero;
                foreach (var sl in em.GetBuffer<Game.Net.SubLane>(n, true))
                {
                    var lane = sl.m_SubLane;
                    if (!em.Exists(lane) || !em.HasComponent<Game.Net.CarLane>(lane) || em.HasComponent<MasterLane>(lane) || !em.HasBuffer<LaneObject>(lane)) continue;
                    var fl = em.GetComponentData<Game.Net.CarLane>(lane).m_Flags;
                    var turn = (fl & (CarLaneFlags.TurnLeft | CarLaneFlags.UTurnLeft)) != 0 ? new float3(1, 0, 0) : (fl & (CarLaneFlags.TurnRight | CarLaneFlags.UTurnRight)) != 0 ? new float3(0, 1, 0) : new float3(0, 0, 1);
                    foreach (var lo in em.GetBuffer<LaneObject>(lane, true))
                    {
                        var v = lo.m_LaneObject;
                        if (!em.Exists(v) || !em.HasComponent<Game.Vehicles.Car>(v)) continue;
                        float speed = em.HasComponent<Game.Objects.Moving>(v) ? math.length(em.GetComponentData<Game.Objects.Moving>(v).m_Velocity) : 0f;
                        if (speed < 1f) stopped++;
                        turns += turn;
                    }
                }
                seenNodes.Add(n);
                s_NodeStopped[n] = s_NodeStopped.TryGetValue(n, out var was) ? Mix(was, stopped) : stopped;
                s_NodeTurns[n] = s_NodeTurns.TryGetValue(n, out var tw) ? tw + (turns - tw) * Alpha : turns;
            }
            foreach (var n in s_NodeStopped.Keys.Where(k => !seenNodes.Contains(k)).ToList()) { s_NodeStopped.Remove(n); s_NodeTurns.Remove(n); }
        }

        static int Degree(Entity n) => G.EM.HasBuffer<ConnectedEdge>(n) ? G.EM.GetBuffer<ConnectedEdge>(n, true).Length : 0;
        static List<Entity> EdgesOf(Entity n) { var l = new List<Entity>(); if (G.EM.HasBuffer<ConnectedEdge>(n)) foreach (var c in G.EM.GetBuffer<ConnectedEdge>(n, true)) l.Add(c.m_Edge); return l; }
        static bool IsHighway(string prefab) => prefab != null && prefab.IndexOf("Highway", StringComparison.OrdinalIgnoreCase) >= 0;
        static float SpeedRatio(Ema m) => m.limit > 0 ? m.speed / m.limit : 1;
        static float Density(Ema m) => m.lanes > 0 && m.length > 0 ? m.veh / (m.lanes * m.length / 1000f) : 0;
        static bool Congested(Ema m)
        {
            if (m.veh < 2.5f) return false;
            float sr = SpeedRatio(m), d = Density(m);
            return sr < 0.45f && (d >= 20 || m.stopped / m.veh >= 0.35f) || m.flow < 0.3f && d >= 30;
        }
        /// <summary>Waiting at a junction: cars stopped inside it plus half the stopped cars on the roads leading in.</summary>
        static double NodeWait(Entity n) => (s_NodeStopped.TryGetValue(n, out var s) ? s : 0) + EdgesOf(n).Sum(e => s_Seg.TryGetValue(e, out var m) ? m.stopped * 0.5 : 0);

        // ---------------------------------------------------------------------------------------------------------
        // Hotspots
        // ---------------------------------------------------------------------------------------------------------
        public sealed class Hotspot
        {
            public string id, kind; public float2 center; public float radius, lengthM; public double severity, speedRatio; public int vehicles, stopped, complaints;
            public List<Entity> segs = new List<Entity>(), nodes = new List<Entity>(); public Entity worstNode;
            public Approach approach;   // kind "highway-approach": the outside connection's traced approach
            public double impact, volume; public int icons, bottleneckLanes; public bool qualifies; public List<string> why = new List<string>();
        }

        public static List<Hotspot> Find(bool sample = true)
        {
            if (sample || s_Samples == 0) Sample();
            var em = G.EM;
            var cong = new HashSet<Entity>(s_Seg.Where(kv => G.Alive(kv.Key) && Congested(kv.Value)).Select(kv => kv.Key));
            var byNode = new Dictionary<Entity, List<Entity>>();
            foreach (var e in cong)
            {
                var ed = em.GetComponentData<Edge>(e);
                foreach (var n in new[] { ed.m_Start, ed.m_End }) { if (!byNode.TryGetValue(n, out var l)) byNode[n] = l = new List<Entity>(); l.Add(e); }
            }
            var res = new List<Hotspot>(); var done = new HashSet<Entity>(); var usedNodes = new HashSet<Entity>();
            foreach (var start in cong)
            {
                if (!done.Add(start)) continue;
                var h = new Hotspot(); var q = new Queue<Entity>(); q.Enqueue(start);
                while (q.Count > 0)
                {
                    var e = q.Dequeue(); h.segs.Add(e);
                    var ed = em.GetComponentData<Edge>(e);
                    foreach (var n in new[] { ed.m_Start, ed.m_End })
                    {
                        if (!h.nodes.Contains(n)) h.nodes.Add(n);
                        foreach (var o in byNode[n]) if (done.Add(o)) q.Enqueue(o);
                    }
                }
                Fill(h); usedNodes.UnionWith(h.nodes); res.Add(h);
            }
            // junctions with long waits that no congested corridor touches
            foreach (var kv in s_NodeStopped)
            {
                if (usedNodes.Contains(kv.Key) || !G.Alive(kv.Key) || NodeWait(kv.Key) < 4) continue;
                var h = new Hotspot(); h.nodes.Add(kv.Key); Fill(h); res.Add(h);
            }
            // highway approaches from every road outside connection (also over land the city doesn't own)
            AddApproaches(res);
            // Chirper: traffic complaints raise a nearby hotspot; a complaint spot without one becomes a place to look at
            List<(float2 p, int n)> spots = null;
            try { spots = Query.ChirperAudit.Spots("traffic"); } catch (Exception e) { Mod.Log.Warn("chirper spots: " + e.Message); }
            foreach (var (p, n) in spots ?? new List<(float2, int)>())
            {
                var near = res.Where(h => h.kind == "local" && math.distance(h.center, p) < 400).OrderBy(h => math.distance(h.center, p)).FirstOrDefault();
                if (near == null)
                {
                    try { near = AdHoc(p); near.id = $"chirp-{p.x:0}_{p.y:0}"; res.Add(near); } catch (Exception) { continue; }
                    if (near.kind != "local") continue;
                }
                near.complaints += n; near.severity = Math.Round(near.severity + 3 * n, 1);
            }
            // rank by real impact; tiny crossings with barely any cars are left alone entirely
            var signs = BottleneckSigns();
            foreach (var h in res) Score(h, signs);
            return res.OrderByDescending(h => h.qualifies).ThenByDescending(h => h.impact).ToList();
        }

        public const double MinVolume = 150;   // vehicles per hour through a spot before the loop ever touches it
        /// <summary>Vehicles per hour passing a segment now: (sum of the cars' speeds) / length.</summary>
        static double Flow(Ema m) => m.length > 0 ? m.speed / m.length * 3600 : 0;

        /// <summary>Where the game itself shows a traffic jam sign.</summary>
        static List<float2> BottleneckSigns()
        {
            var em = G.EM; var res = new List<float2>();
            var q = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Game.Notifications.Icon>(), ComponentType.ReadOnly<PrefabRef>() }, None = new[] { ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<Game.Common.Deleted>() } });
            using (var arr = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                foreach (var e in arr)
                    if ((G.NameOfPrefabOf(e) ?? "").IndexOf("Bottleneck", StringComparison.OrdinalIgnoreCase) >= 0 || (G.NameOfPrefabOf(e) ?? "").IndexOf("Traffic Jam", StringComparison.OrdinalIgnoreCase) >= 0)
                        res.Add(em.GetComponentData<Game.Notifications.Icon>(e).m_Location.xz);
            return res;
        }

        /// <summary>
        /// Impact = trips per hour through the spot x the time they lose (slowdown x queue length) x road weight
        /// (highway approaches 2.5, highways 2, arterials 1.5, local streets 1), x1.5 with the game's own jam signs.
        /// It qualifies for any change only with >= MinVolume vehicles/h AND a real queue or a bottleneck sign.
        /// </summary>
        static void Score(Hotspot h, List<float2> signs)
        {
            var em = G.EM; h.why.Clear();
            var segs = h.segs.Where(s_Seg.ContainsKey).ToList();
            var legs = segs.Count == 0 && h.worstNode != Entity.Null && G.Alive(h.worstNode) ? EdgesOf(h.worstNode).Where(s_Seg.ContainsKey).ToList() : new List<Entity>();
            if (h.approach != null) segs = segs.Concat(h.approach.path.Skip(Math.Max(0, h.approach.path.Count - 12)).Where(s_Seg.ContainsKey)).Distinct().ToList();
            double vol = segs.Count > 0 ? segs.Max(e => Flow(s_Seg[e])) : legs.Sum(e => Flow(s_Seg[e])) / 2;
            double sr = h.speedRatio;
            if (segs.Count == 0 && legs.Count > 0) { double sp = legs.Sum(e => s_Seg[e].speed), li = legs.Sum(e => s_Seg[e].limit); sr = li > 0 ? sp / li : 1; }
            h.volume = Math.Round(vol);
            h.bottleneckLanes = 0;
            foreach (var e in h.segs.Concat(legs).Where(x => G.Alive(x) && em.HasBuffer<Game.Net.SubLane>(x)))
                foreach (var sl in em.GetBuffer<Game.Net.SubLane>(e, true)) if (em.HasComponent<Bottleneck>(sl.m_SubLane)) h.bottleneckLanes++;
            h.icons = signs.Count(p => math.distance(p, h.center) < h.radius + 60);
            float queueM = h.approach != null ? h.approach.queueM : h.lengthM;
            bool queue = queueM >= 100 && h.segs.Count > 0 || h.stopped >= 5;
            bool sign = h.icons > 0 || h.bottleneckLanes > 0;
            bool arterial = h.segs.Concat(legs).Any(e => G.Alive(e) && WidthOf(e) >= 24);
            double w = h.kind == "highway-approach" ? 2.5 : h.kind == "highway" ? 2 : arterial ? 1.5 : 1;
            double lost = math.max(0, 1 - sr) * math.max(0.1, queueM / 1000.0);
            h.impact = Math.Round(vol * lost * w * (sign ? 1.5 : 1));
            h.qualifies = vol >= MinVolume && (queue || sign);
            h.why.Add($"{vol:0} vehicles/h through it");
            h.why.Add(queue ? $"{queueM:0} m queue, {h.stopped} cars stopped, speed {sr:P0} of the limit" : "no queue");
            if (sign) h.why.Add($"the game shows a jam here ({h.icons} bottleneck sign(s), {h.bottleneckLanes} bottleneck lane(s))");
            h.why.Add(h.kind == "highway-approach" ? "highway approach / city entrance (weight 2.5)" : h.kind == "highway" ? "highway (weight 2)" : arterial ? "arterial road (weight 1.5)" : "local street (weight 1)");
            if (!h.qualifies) h.why.Add(vol < MinVolume ? $"left alone: under {MinVolume:0} vehicles/h" : "left alone: no queue and no bottleneck sign");
        }

        static void Fill(Hotspot h)
        {
            var em = G.EM; double delayVeh = 0, speed = 0, limit = 0, hwLen = 0;
            var pts = new List<(float2 p, float w)>();
            foreach (var e in h.segs)
            {
                var m = s_Seg[e];
                delayVeh += m.veh * (1 - SpeedRatio(m)); speed += m.speed; limit += m.limit;
                h.vehicles += (int)math.round(m.veh); h.stopped += (int)math.round(m.stopped); h.lengthM += m.length;
                if (IsHighway(m.prefab)) hwLen += m.length;
                pts.Add((m.mid, math.max(1, m.length)));
            }
            foreach (var n in h.nodes) if (pts.Count == 0 || h.segs.Count == 0) pts.Add((em.GetComponentData<Game.Net.Node>(n).m_Position.xz, 1));
            float wsum = pts.Sum(p => p.w); h.center = pts.Aggregate(float2.zero, (a, p) => a + p.p * p.w) / wsum;
            h.radius = pts.Max(p => math.distance(p.p, h.center)) + 40;
            var junctions = h.nodes.Where(n => G.Alive(n) && Degree(n) >= 3).ToList();
            h.worstNode = junctions.OrderByDescending(NodeWait).FirstOrDefault();
            double wait = junctions.Sum(n => s_NodeStopped.TryGetValue(n, out var s) ? s : 0);
            h.severity = Math.Round(delayVeh + wait + (h.segs.Count == 0 && h.worstNode != Entity.Null ? NodeWait(h.worstNode) : 0), 1);
            h.speedRatio = limit > 0 ? Math.Round(speed / limit, 2) : 1;
            bool hw = h.segs.Count > 0 ? hwLen > h.lengthM / 2 : EdgesOf(h.nodes[0]).Any(e => IsHighway(G.NameOfPrefabOf(e)));
            h.kind = hw ? "highway" : "local";
            h.id = "hs-" + Ids.Of(h.worstNode != Entity.Null ? h.worstNode : h.segs.OrderByDescending(e => s_Seg[e].veh * (1 - SpeedRatio(s_Seg[e]))).First());
        }

        /// <summary>A hotspot around a point the caller names, even if it's not in the congestion list right now.</summary>
        public static Hotspot AdHoc(float2 p)
        {
            var em = G.EM; var h = new Hotspot();
            var near = Scan.Nets(p, 150).Where(e => em.HasComponent<Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == "road" && Scan.DistanceToCurve(e, p) < 150).ToList();
            var junction = Scan.Nets(p, 150, nodes: true).Where(n => em.HasComponent<Game.Net.Node>(n) && Degree(n) >= 3 && Scan.NetLayer(G.PrefabOf(n)) == "road")
                .OrderBy(n => math.distance(em.GetComponentData<Game.Net.Node>(n).m_Position.xz, p)).FirstOrDefault();
            h.segs = near.Where(e => s_Seg.TryGetValue(e, out var m) && Congested(m)).ToList();
            if (h.segs.Count == 0 && junction != Entity.Null) h.segs = EdgesOf(junction).Where(e => s_Seg.ContainsKey(e)).ToList();
            h.segs = h.segs.Where(e => s_Seg.ContainsKey(e)).ToList();
            foreach (var e in h.segs) { var ed = em.GetComponentData<Edge>(e); if (!h.nodes.Contains(ed.m_Start)) h.nodes.Add(ed.m_Start); if (!h.nodes.Contains(ed.m_End)) h.nodes.Add(ed.m_End); }
            if (junction != Entity.Null && !h.nodes.Contains(junction)) h.nodes.Add(junction);
            if (h.nodes.Count == 0) throw new ApiException(404, $"no roads near ({p.x:0},{p.y:0})");
            Fill(h);
            if (junction != Entity.Null) h.worstNode = junction;
            return h;
        }

        public static object Describe(Hotspot h, bool withPlan = true)
        {
            var em = G.EM; var n = h.worstNode;
            List<StepPlan> plan = withPlan && (h.kind == "local" || h.approach != null) ? Plan(h) : null;
            var tried = Tried(h.center);
            var next = plan?.FirstOrDefault(s => s.ok && (s.name == "controls" || s.name == "trial" || !tried.Contains(s.name)));
            return new
            {
                h.id, h.kind, at = new { x = Math.Round(h.center.x), z = Math.Round(h.center.y) }, radius = Math.Round(h.radius), h.impact, h.qualifies, why = h.why, volumePerHour = h.volume, h.severity, chirperComplaints = h.complaints,
                h.vehicles, h.stopped, h.speedRatio, lengthM = Math.Round(h.lengthM),
                roads = h.segs.GroupBy(e => s_Seg[e].prefab).ToDictionary(g => g.Key ?? "?", g => g.Count()),
                segments = h.segs.Select(Ids.Of).ToList(),
                worstJunction = n == Entity.Null ? null : new
                {
                    id = Ids.Of(n), at = new { x = Math.Round(em.GetComponentData<Game.Net.Node>(n).m_Position.x), z = Math.Round(em.GetComponentData<Game.Net.Node>(n).m_Position.z) },
                    legs = Degree(n), control = TrafficControlActions.Controls(n), waiting = Math.Round(NodeWait(n), 1),
                },
                suggestedRemedy = h.kind == "highway" && plan == null ? "highway: more lanes (e.g. 'Highway Oneway - 3 lanes' if unlocked) or another highway link / ramp to spread the load; /traffic/fix only handles local roads"
                    : next != null ? $"{next.name}: {next.detail}" : plan != null && plan.Count > 0 ? "every applicable step was tried here recently; " + (plan.LastOrDefault(s => !s.ok)?.detail ?? "consider a structural change by hand") : "no automatic remedy found",
                alreadyTried = tried.ToList(),
                plan = plan?.Select(s => new { step = s.name, s.ok, s.detail }).ToList(),
                junctions = withPlan && h.kind == "local" ? Predictions(h).Select(p => p.Describe()).ToList() : null,
                approach = DescribeApproach(h.approach),
            };
        }

        // ---------------------------------------------------------------------------------------------------------
        // The remedy ladder
        // ---------------------------------------------------------------------------------------------------------
        public sealed class StepPlan
        {
            public string name, detail; public bool ok;
            public Entity node; public string size;
            public List<(float3 p, string from, string to, float2? flow)> replace = new List<(float3, string, string, float2?)>();
            public string prefab, mode; public List<float3> route, check;   // check: the built road's shape (a curve) for finding its pieces
            public List<Prediction> preds = new List<Prediction>();
        }

        static readonly Dictionary<string, string> s_Bigger = new Dictionary<string, string>
        {
            ["Gravel Road"] = "Small Road", ["Small Road"] = "Medium Road", ["Medium Road"] = "Large Road",
            ["Small Road Oneway"] = "Medium Road Oneway", ["Medium Road Oneway"] = "Large Road Oneway",
            ["Small Road - Double Sided Parking"] = "Medium Road - Double Sided Parking",
        };
        static bool Unlocked(string prefab) { var p = G.FindPrefab<PrefabBase>(prefab, false); return p != null && !G.IsLocked(p); }
        static float WidthOf(Entity e) { var pf = G.PrefabOf(e); return G.EM.HasComponent<NetGeometryData>(pf) ? G.EM.GetComponentData<NetGeometryData>(pf).m_DefaultWidth : 16; }
        static float2 Pos(Entity n) => G.EM.GetComponentData<Game.Net.Node>(n).m_Position.xz;

        /// <summary>Distance from p to a building's lot rectangle (0 inside).</summary>
        static float LotDist(Entity o, float2 p)
        {
            var em = G.EM; var tr = em.GetComponentData<Game.Objects.Transform>(o); var pf = G.PrefabOf(o);
            var half = em.HasComponent<Game.Prefabs.BuildingData>(pf) ? (float2)em.GetComponentData<Game.Prefabs.BuildingData>(pf).m_LotSize * 4f : new float2(4f);
            var d = p - tr.m_Position.xz; var ax = math.rotate(tr.m_Rotation, new float3(1, 0, 0)).xz;
            var local = math.abs(new float2(math.dot(d, ax), math.dot(d, new float2(-ax.y, ax.x))));
            return math.length(math.max(local - half, 0));
        }

        static (string prot, int count) BuildingsAround(float2 c, float r)
        {
            var em = G.EM;
            // distance to the building's lot rectangle, not its centre: a big campus reaches the junction from far away
            var bs = Scan.Objects(c, r + 150).Where(o => em.HasComponent<Game.Buildings.Building>(o) && em.HasComponent<Game.Objects.Transform>(o) && LotDist(o, c) < r).ToList();
            var p = bs.FirstOrDefault(Driver.IsProtected);
            return (p != Entity.Null ? $"{G.NameOfPrefabOf(p)} {Ids.Of(p)}" : null, bs.Count);
        }

        // ---- junction control model -----------------------------------------------------------------------------
        public sealed class Prediction
        {
            public Entity node; public string current, control, size; public double confidence, volume, minorShare, leftShare, maxLegShare; public List<string> why = new List<string>();
            public object Describe() => new { node = Ids.Of(node), at = new { x = Math.Round(Pos(node).x), z = Math.Round(Pos(node).y) }, current, predicted = control, size, confidence, volume, minorShare, leftShare, busiestLegShare = maxLegShare, why };
        }
        static int Class(Entity e) { float w = WidthOf(e); return w <= 16 ? 1 : w <= 24 ? 2 : 3; }
        public static string Current(Entity n) => G.EM.HasComponent<Game.Net.Roundabout>(n) ? "Roundabout" : ControlVariant(n);

        /// <summary>Why a vanilla roundabout doesn't fit this junction (null = it fits); size from the widest road.</summary>
        static string RoundaboutProblem(Entity n, List<Entity> legs, out string size)
        {
            var widths = legs.Select(WidthOf).ToList(); float maxW = widths.Max(), minW = widths.Min();
            size = maxW <= 16 ? "small" : maxW <= 24 ? "medium" : "large";
            if (G.EM.HasComponent<Game.Net.Roundabout>(n)) return null;
            if (legs.Count > 4) return "more than 4 legs";
            if (size != "small" && !Unlocked((size == "medium" ? "Medium" : "Large") + "Roundabout01")) return $"a {size} roundabout is still locked (dev tree RoundaboutsNode)";
            if (maxW / math.max(1, minW) > 1.6f) return $"roads too different in size ({minW:0}-{maxW:0} m)";
            if (legs.Any(e => (G.NameOfPrefabOf(e) ?? "").Contains("Oneway"))) return "one-way legs";
            var (prot, count) = BuildingsAround(Pos(n), (size == "small" ? 16 : size == "medium" ? 22 : 30) + 10);
            if (prot != null) return $"the ring would hit {prot}";
            if (count > 6) return $"the ring would replace ~{count} buildings";
            return null;
        }

        /// <summary>
        /// Rule-based choice of a junction's control from road classes, approach volumes and their balance, turning
        /// shares, leg count and spacing to the next junction (smoothed live data). Confidence below 0.6 = worth an A/B trial.
        /// ponytail: hand-tuned thresholds; calibrate them from the kept/rolled-back history once there is enough of it.
        /// </summary>
        public static Prediction Predict(Entity n)
        {
            var em = G.EM; var legs = EdgesOf(n);
            if (legs.Count < 3 || em.HasComponent<Game.Net.Elevation>(n) || legs.Any(e => Scan.NetLayer(G.PrefabOf(e)) != "road" || IsHighway(G.NameOfPrefabOf(e)))) return null;
            var p = new Prediction { node = n, current = Current(n) };
            var vol = legs.Select(e => s_Seg.TryGetValue(e, out var m) ? (double)m.veh : 0).ToList();
            var cls = legs.Select(Class).ToList();
            double V = vol.Sum(); p.volume = Math.Round(V, 1);
            int maxC = cls.Max(), minC = cls.Min();
            p.minorShare = V > 0 ? Math.Round(legs.Select((e, i) => cls[i] < maxC ? vol[i] : 0).Sum() / V, 2) : 0;
            p.maxLegShare = V > 0 ? Math.Round(vol.Max() / V, 2) : 1;
            var t = s_NodeTurns.TryGetValue(n, out var tt) ? tt : float3.zero; float ts = math.csum(t);
            p.leftShare = ts >= 1 ? Math.Round(t.x / ts, 2) : 0;   // 0 = not enough turning cars seen yet
            bool balanced = p.maxLegShare <= (legs.Count == 3 ? 0.5 : 0.4);
            float spacing = legs.Select(e => { var ed = em.GetComponentData<Edge>(e); var o = ed.m_Start == n ? ed.m_End : ed.m_Start; return Degree(o) >= 3 ? em.GetComponentData<Curve>(e).m_Length : 999f; }).Min();
            string rb = RoundaboutProblem(n, legs, out p.size);
            if (V < 4) { p.control = "No Lights"; p.confidence = 0.7; p.why.Add($"light traffic ({V:0} cars on the approaches): priority rules are enough, lights or stops only add waiting"); }
            else if (rb == null && balanced)
            {
                p.control = "Roundabout"; p.confidence = 0.6 + (p.leftShare >= 0.2 ? 0.15 : 0) + (V >= 10 ? 0.1 : 0);
                p.why.Add($"similar roads with balanced flows (busiest leg {p.maxLegShare:P0} of {V:0} cars){(p.leftShare >= 0.2 ? $" and many left turns ({p.leftShare:P0})" : "")}: a roundabout keeps everyone moving");
            }
            else if (maxC > minC)
            {
                if (p.minorShare >= 0.3 && V >= 12) { p.control = "Traffic Lights"; p.confidence = 0.7; p.why.Add($"main road meets side roads with heavy cross traffic ({p.minorShare:P0} of {V:0} cars from the side roads): they need their own green phase"); }
                else if (p.minorShare >= 0.3) { p.control = "No Lights"; p.confidence = 0.55; p.why.Add($"side roads bring {p.minorShare:P0} of only {V:0} cars: yielding should still work, lights would be borderline"); }
                else { p.control = "No Lights"; p.confidence = 0.7; p.why.Add($"main road with light side traffic ({p.minorShare:P0} of {V:0} cars from the side roads): side roads yield, the main flow never stops"); }
            }
            else if (V >= 15 && legs.Count == 4) { p.control = "Traffic Lights"; p.confidence = 0.55; p.why.Add($"busy crossing of equal roads with unbalanced flows (busiest leg {p.maxLegShare:P0})" + (rb != null ? $"; no roundabout: {rb}" : "")); }
            else if (V < 10 && maxC == 1 && balanced) { p.control = "All-way Stop"; p.confidence = 0.5; p.why.Add("small equal streets with balanced light traffic: an all-way stop shares the junction fairly"); }
            else { p.control = "No Lights"; p.confidence = 0.5; p.why.Add($"equal roads, moderate traffic ({V:0} cars)" + (rb != null ? $"; no roundabout: {rb}" : "")); }
            if (p.control == "Traffic Lights" && spacing < 50) { p.confidence -= 0.2; p.why.Add($"next junction only {spacing:0} m away: queues at lights would back up into it"); }
            p.confidence = Math.Round(math.clamp(p.confidence, 0, 1), 2);
            return p;
        }

        /// <summary>Junctions that matter for an area: the hotspot's own plus busy ones around it (downstream).</summary>
        static List<Entity> AreaJunctions(Hotspot h)
        {
            var em = G.EM;
            var around = Scan.Nets(h.center, h.radius + 60, nodes: true).Where(n => em.HasComponent<Game.Net.Node>(n) && Degree(n) >= 3 && math.distance(Pos(n), h.center) < h.radius + 60
                && EdgesOf(n).Sum(e => s_Seg.TryGetValue(e, out var m) ? m.veh : 0) >= 3);
            return h.nodes.Where(n => G.Alive(n) && Degree(n) >= 3).Concat(around).Distinct().OrderByDescending(NodeWait).Take(10).ToList();
        }

        static bool RolledBack(Prediction p) => History.Any(j => (string)j["result"] == "rolled back" && j["changes"] is JArray ch &&
            DateTime.TryParse((string)j["time"], out var t) && (DateTime.Now - t).TotalHours < 48 &&
            ch.Any(c => (string)c["to"] == p.control && math.distance(new float2((float)c["x"], (float)c["z"]), Pos(p.node)) < 10));

        public static List<Prediction> Predictions(Hotspot h) => AreaJunctions(h).Select(Predict).Where(x => x != null).ToList();

        public static List<StepPlan> Plan(Hotspot h)
        {
            if (h.approach != null) return PlanApproach(h);
            var em = G.EM; var list = new List<StepPlan>();
            var preds = Predictions(h);
            var change = preds.Where(x => x.control != x.current && !RolledBack(x)).ToList();

            // 1. controls for every junction of the area at once (the model's confident choices)
            var a = new StepPlan { name = "controls", preds = change.Where(x => x.confidence >= 0.6).ToList() };
            a.ok = a.preds.Count > 0;
            a.detail = a.ok ? string.Join("; ", a.preds.Select(x => $"{Ids.Of(x.node)}: {x.current} -> {x.control} ({x.confidence:0.00}, {x.why[0]})")) : $"the model keeps the {preds.Count} junction(s) here as they are or isn't sure";
            list.Add(a);
            // 2. A/B trials where the model is unsure (busiest junctions first)
            foreach (var x in change.Where(x => x.confidence < 0.6).Take(2))
                list.Add(new StepPlan { name = "trial", ok = true, node = x.node, size = x.size, preds = { x }, detail = $"A/B trial at {Ids.Of(x.node)}: {x.current} vs {x.control} (model only {x.confidence:0.00} sure: {string.Join("; ", x.why)})" });

            // 3. capacity along the whole congested path
            var c = new StepPlan { name = "upgrade" };
            foreach (var e in h.segs)
            {
                string from = G.NameOfPrefabOf(e);
                if (from == null || !s_Bigger.TryGetValue(from, out var to) || !Unlocked(to)) continue;
                c.replace.Add((MathUtils.Position(em.GetComponentData<Curve>(e).m_Bezier, 0.5f), from, to, null));
            }
            c.ok = c.replace.Count > 0;
            c.detail = c.ok ? string.Join(", ", c.replace.GroupBy(x => x.from + " -> " + x.to).Select(g => $"{g.Count()} x {g.Key}")) + " along the corridor (segments that would hit buildings are skipped)" : "no segment has a bigger unlocked road type";

            // 4. structural; when most cars go straight through, moving them off this street comes before widening it
            var st = Structural(h).ToList();
            var turns = preds.Select(x => s_NodeTurns.TryGetValue(x.node, out var tt) ? tt : float3.zero).Aggregate(float3.zero, (s1, t1) => s1 + t1);
            double through = math.csum(turns) >= 2 ? turns.z / math.csum(turns) : 0;
            if (through >= 0.6) { foreach (var x in st) x.detail += $" [through traffic {through:P0}]"; list.AddRange(st); list.Add(c); }
            else { list.Add(c); list.AddRange(st); }
            return list;
        }

        // ---- structural plans --------------------------------------------------------------------------------------
        static bool TwoWayLocal(string p) => p != null && !IsHighway(p) && !p.Contains("Oneway") && !p.Contains("Asymmetric") && !p.Contains("Divided") && Unlocked(p + " Oneway") || p == "Gravel Road";
        static string OnewayOf(string p) => p.Contains("Oneway") ? p : p + " Oneway";

        /// <summary>Main direction of a set of segments: between the two endpoints farthest apart. Null when not straight.</summary>
        static (float2 a, float2 b, float2 dir, Entity na, Entity nb)? Axis(List<Entity> segs)
        {
            var em = G.EM; if (segs.Count == 0) return null;
            var ends = segs.SelectMany(e => { var ed = em.GetComponentData<Edge>(e); return new[] { ed.m_Start, ed.m_End }; }).Distinct().ToList();
            float best = -1; Entity na = Entity.Null, nb = Entity.Null;
            foreach (var x in ends) foreach (var y in ends) { float d = math.distance(Pos(x), Pos(y)); if (d > best) { best = d; na = x; nb = y; } }
            if (best < 60) return null;
            var dir = math.normalize(Pos(nb) - Pos(na));
            foreach (var e in segs)
            {
                var bz = em.GetComponentData<Curve>(e).m_Bezier; var ch = bz.d.xz - bz.a.xz;
                if (math.length(ch) > 10 && math.abs(math.dot(math.normalize(ch), dir)) < 0.94f) return null;
            }
            return (Pos(na), Pos(nb), dir, na, nb);
        }

        /// <summary>The corridor's main street: the segments running in its dominant direction (an L- or T-shaped jam
        /// becomes its longest straight part).</summary>
        static List<Entity> DominantRun(List<Entity> segs)
        {
            var em = G.EM;
            float2 Dir(Entity e) { var bz = em.GetComponentData<Curve>(e).m_Bezier; return math.normalizesafe(bz.d.xz - bz.a.xz); }
            float Len(Entity e) => em.GetComponentData<Curve>(e).m_Length;
            var best = segs.OrderByDescending(c => segs.Where(e => math.abs(math.dot(Dir(e), Dir(c))) > 0.94f).Sum(Len)).FirstOrDefault();
            if (best == Entity.Null) return segs;
            var par = segs.Where(e => math.abs(math.dot(Dir(e), Dir(best))) > 0.94f).ToList();
            // the longest connected stretch of them (two parallel streets in one jam are not one street)
            var runs = new List<List<Entity>>(); var left = new HashSet<Entity>(par);
            while (left.Count > 0)
            {
                var run = new List<Entity> { left.First() }; left.Remove(run[0]);
                for (int i = 0; i < run.Count; i++)
                {
                    var ed = em.GetComponentData<Edge>(run[i]);
                    foreach (var o in left.Where(o => { var eo = em.GetComponentData<Edge>(o); return eo.m_Start == ed.m_Start || eo.m_Start == ed.m_End || eo.m_End == ed.m_Start || eo.m_End == ed.m_End; }).ToList()) { left.Remove(o); run.Add(o); }
                }
                runs.Add(run);
            }
            return runs.OrderByDescending(r => r.Sum(Len)).First();
        }

        static IEnumerable<StepPlan> Structural(Hotspot h)
        {
            var em = G.EM;
            var local = DominantRun(h.segs.Where(e => !IsHighway(G.NameOfPrefabOf(e))).ToList());
            var ax = Axis(local);
            var pair = new StepPlan { name = "one-way-pair" };
            var bypass = new StepPlan { name = "bypass-road" };
            var link = new StepPlan { name = "highway-link" };
            if (ax == null)
            {
                pair.detail = bypass.detail = "the congested corridor is not a straight street (>= 60 m)";
            }
            else
            {
                var (a, b, dir, na, nb) = ax.Value; float L = math.distance(a, b); var nrm = new float2(-dir.y, dir.x);
                // one-way pair: a parallel street 40-300 m away covering most of the corridor
                if (!local.All(e => TwoWayLocal(G.NameOfPrefabOf(e)))) pair.detail = "the corridor has roads without a one-way variant (highway, divided, asymmetric or already one-way)";
                else
                {
                    var cands = Scan.Nets((a + b) / 2, L / 2 + 320).Where(e => em.HasComponent<Edge>(e) && !local.Contains(e) && Scan.NetLayer(G.PrefabOf(e)) == "road" && TwoWayLocal(G.NameOfPrefabOf(e))).Select(e =>
                    {
                        var bz = em.GetComponentData<Curve>(e).m_Bezier; var ch = bz.d.xz - bz.a.xz; var mid = MathUtils.Position(bz, 0.5f).xz;
                        float par = math.length(ch) > 5 ? math.abs(math.dot(math.normalize(ch), dir)) : 0, off = math.dot(mid - a, nrm), along = math.dot(mid - a, dir);
                        return (e, par, off, along, len: em.GetComponentData<Curve>(e).m_Length);
                    }).Where(x => x.par > 0.94f && math.abs(x.off) >= 40 && math.abs(x.off) <= 300 && x.along > -30 && x.along < L + 30).ToList();
                    var street = cands.GroupBy(x => (int)math.round(x.off / 15f)).Select(g => (key: g.Key, segs: g.Select(x => x.e).ToList(), cover: g.Sum(x => x.len * x.par)))
                        .Where(g => g.cover >= 0.6f * L).OrderBy(g => math.abs(g.key)).FirstOrDefault();
                    if (street.segs == null) pair.detail = "no parallel street 40-300 m away covers this corridor";
                    else
                    {
                        var other = street.segs;
                        // neighbouring offset buckets (a street slightly bent) belong to it too
                        other.AddRange(cands.Where(x => math.abs(math.round(x.off / 15f) - street.key) == 1).Select(x => x.e));
                        var ax2 = Axis(other);
                        bool deadEnd = new[] { na, nb }.Concat(ax2 != null ? new[] { ax2.Value.na, ax2.Value.nb } : new Entity[0]).Any(x => Degree(x) < 2);
                        if (ax2 == null) pair.detail = "the parallel street is not straight";
                        else if (deadEnd) pair.detail = "one of the streets ends in a dead end";
                        else
                        {
                            pair.ok = true;
                            foreach (var e in local) pair.replace.Add((MathUtils.Position(em.GetComponentData<Curve>(e).m_Bezier, 0.5f), G.NameOfPrefabOf(e), OnewayOf(G.NameOfPrefabOf(e)), dir));
                            foreach (var e in other) pair.replace.Add((MathUtils.Position(em.GetComponentData<Curve>(e).m_Bezier, 0.5f), G.NameOfPrefabOf(e), OnewayOf(G.NameOfPrefabOf(e)), -dir));
                            pair.detail = $"make the corridor ({local.Count} segments) one-way towards ({b.x:0},{b.y:0}) and the parallel street {math.abs(street.key * 15)} m away ({other.Count} segments) one-way back";
                        }
                    }
                }
                // bypass: a parallel road beside the corridor, joined to its ends
                string pf = local.GroupBy(e => G.NameOfPrefabOf(e)).OrderByDescending(g => g.Count()).First().Key;
                if (pf != "Small Road" && pf != "Medium Road" && pf != "Large Road") pf = "Small Road";
                bypass.prefab = pf;
                if (L > 1500) bypass.detail = "corridor too long for a bypass";
                else
                {
                    string why = null;
                    foreach (float off in new[] { 60f, -60f, 90f, -90f, 120f, -120f })
                    {
                        var route = new List<float3> { G.Ground(a.x, a.y), G.Ground((a + nrm * off).x, (a + nrm * off).y), G.Ground((b + nrm * off).x, (b + nrm * off).y), G.Ground(b.x, b.y) };
                        // legs an existing road already covers (e.g. the cross street at each end) are not built again
                        if (Covered(route[0].xz, route[1].xz)) route.RemoveAt(0);
                        if (Covered(route[route.Count - 2].xz, route[route.Count - 1].xz)) route.RemoveAt(route.Count - 1);
                        why = RouteProblem(route, 16, dir);
                        if (why == null) { bypass.ok = true; bypass.route = route; bypass.detail = $"build a {pf} {math.abs(off):0} m beside the corridor, joined to its ends ({string.Join(" -> ", route.Select(p => $"({p.x:0},{p.z:0})"))})"; break; }
                    }
                    if (!bypass.ok) bypass.detail = "recommendation only - no free strip for a parallel road: " + why;
                }
            }
            // highway link: a road from the corridor to the nearest existing highway access
            {
                var ends = ax != null ? new[] { ax.Value.na, ax.Value.nb } : h.nodes.ToArray();
                var access = Scan.Nets(h.center, 900, nodes: true).Where(x => em.HasComponent<Game.Net.Node>(x) && Scan.NetLayer(G.PrefabOf(x)) == "road")
                    .Where(x => { var es = EdgesOf(x).Select(G.NameOfPrefabOf).ToList(); return es.Any(IsHighway) && es.Any(p => p != null && !IsHighway(p)); }).ToList();
                var pairs = (from e in ends from x in access select (e, x, d: math.distance(Pos(e), Pos(x)))).OrderBy(t => t.d).ToList();
                if (pairs.Count == 0) link.detail = "no highway access within 900 m" + (Scan.Nets(h.center, 900).Any(x => em.HasComponent<Edge>(x) && IsHighway(G.NameOfPrefabOf(x))) ? " - recommendation: a new ramp pair from the highway near here" : "");
                else if (pairs[0].d < 150) link.detail = $"already within {pairs[0].d:0} m of highway access {Ids.Of(pairs[0].x)}";
                else
                {
                    var (e, x, d) = pairs[0];
                    var route = new List<float3> { G.Ground(Pos(e).x, Pos(e).y), G.Ground(Pos(x).x, Pos(x).y) };
                    var why = RouteProblem(route, 16, null);
                    link.prefab = "Medium Road"; if (!Unlocked(link.prefab)) link.prefab = "Small Road";
                    if (why == null) { link.ok = true; link.route = route; link.detail = $"build a {link.prefab} link ({d:0} m) from the corridor end ({Pos(e).x:0},{Pos(e).y:0}) to highway access {Ids.Of(x)} ({Pos(x).x:0},{Pos(x).y:0})"; }
                    else link.detail = $"recommendation only - link to highway access ({Pos(x).x:0},{Pos(x).y:0}) not buildable: {why}";
                }
            }
            return new[] { pair, bypass, link };
        }

        static bool Covered(float2 p, float2 q)
        {
            foreach (float t in new[] { 0.3f, 0.6f, 0.9f })
            {
                var s = math.lerp(p, q, t);
                if (!Scan.Nets(s, 8).Any(e => G.EM.HasComponent<Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == "road" && Scan.DistanceToCurve(e, s) < 6)) return false;
            }
            return true;
        }

        /// <summary>Why a new road along the route is a bad idea (null = fine): land we don't own, protected buildings,
        /// more than a handful of homes/shops in the way, or an existing parallel road it would overlap.</summary>
        static string RouteProblem(List<float3> route, float width, float2? along)
        {
            var em = G.EM;
            var c = route.Aggregate(float2.zero, (s, p) => s + p.xz) / route.Count; float rad = route.Max(p => math.distance(p.xz, c)) + 60;
            var buildings = Scan.Objects(c, rad + 150).Where(o => em.HasComponent<Game.Buildings.Building>(o) && em.HasComponent<Game.Objects.Transform>(o)).ToList();
            var hit = new HashSet<Entity>();
            for (int i = 1; i < route.Count; i++)
            {
                float2 p = route[i - 1].xz, q = route[i].xz; float len = math.distance(p, q); var d = math.normalizesafe(q - p);
                for (float s = 0; s <= len; s += 8)
                {
                    var x = p + d * s;
                    if (!Resources.IsOwned(x.x, x.y)) return $"({x.x:0},{x.y:0}) is outside the owned map tiles";
                    foreach (var o in buildings) if (LotDist(o, x) < width / 2 + 2) hit.Add(o);
                    if (along != null && s > 15 && s < len - 15 && math.abs(math.dot(d, along.Value)) > 0.9f &&
                        Scan.Nets(x, 20).Any(e => em.HasComponent<Edge>(e) && Scan.DistanceToCurve(e, x) < width / 2 + 6 && math.abs(math.dot(math.normalizesafe(em.GetComponentData<Curve>(e).m_Bezier.d.xz - em.GetComponentData<Curve>(e).m_Bezier.a.xz), d)) > 0.9f))
                        return $"an existing road runs right there at ({x.x:0},{x.y:0})";
                }
            }
            var prot = hit.Where(Driver.IsProtected).ToList();
            if (prot.Count > 0) return $"it would demolish {G.NameOfPrefabOf(prot[0])} {Ids.Of(prot[0])}";
            if (hit.Count > 5) return $"it would demolish {hit.Count} buildings";
            return null;
        }

        // ---------------------------------------------------------------------------------------------------------
        // History (memory + issues journal)
        // ---------------------------------------------------------------------------------------------------------
        static List<JObject> s_History; static long s_HistoryLen = -1;
        public static List<JObject> History
        {
            get
            {
                // re-read when the journal grew (a run of a previously loaded logic assembly may have written to it)
                long len = -1; try { len = new System.IO.FileInfo(Issues.FilePath).Length; } catch { }
                if (s_History != null && len == s_HistoryLen) return s_History;
                s_HistoryLen = len;
                s_History = new List<JObject>();
                try
                {
                    if (System.IO.File.Exists(Issues.FilePath))
                        foreach (var line in System.IO.File.ReadAllLines(Issues.FilePath))
                            if (line.Contains("\"traffic-fix\"")) s_History.Add(JObject.Parse(line));
                }
                catch (Exception e) { Mod.Log.Warn("traffic history: " + e.Message); }
                return s_History;
            }
        }
        /// <summary>Steps tried within 200 m of a spot in the last 48 hours (any outcome): not tried again there.</summary>
        public static HashSet<string> Tried(float2 at) => new HashSet<string>(History.Where(j =>
            DateTime.TryParse((string)j["time"], out var t) && (DateTime.Now - t).TotalHours < 48 && j["at"] != null &&
            math.distance(new float2((float)j["at"]["x"], (float)j["at"]["z"]), at) < 200).Select(j => (string)j["step"]));
        static int RoundaboutsIn(JObject j) => (string)j["step"] == "roundabout" ? 1 : j["changes"] is JArray ch ? ch.Count(c => (string)c["to"] == "Roundabout") : 0;
        public static object Roundabouts(JObject extra = null)
        {
            var all = extra != null ? History.Append(extra).ToList() : History;
            return new
            {
                tried = all.Where(j => (string)j["result"] == "kept" || (string)j["result"] == "rolled back").Sum(RoundaboutsIn),
                kept = all.Where(j => (string)j["result"] == "kept").Sum(RoundaboutsIn),
            };
        }

        /// <summary>Areas where a change was kept in the last 7 days (newest first, one per 200 m): what monitoring re-checks.</summary>
        public static List<(float2 at, float radius, double badness, string step)> DeployedAreas()
        {
            var res = new List<(float2, float, double, string)>();
            foreach (var j in History.AsEnumerable().Reverse())
            {
                if ((string)j["result"] != "kept" || j["after"]?["badness"] == null || j["at"] == null || !DateTime.TryParse((string)j["time"], out var t) || (DateTime.Now - t).TotalDays > 7) continue;
                var at = new float2((float)j["at"]["x"], (float)j["at"]["z"]);
                if (res.Any(a => math.distance(a.Item1, at) < 200)) continue;
                res.Add((at, j["radius"] != null ? (float)j["radius"] : 400f, (double)j["after"]["badness"], (string)j["step"]));
            }
            return res;
        }

        /// <summary>Worst local hotspot that still has a step left to try.</summary>
        public static Hotspot AutoCandidate(double minSeverity, bool sample = true)
        {
            // only spots that matter (enough traffic and a real jam), the biggest impact first
            var cands = Find(sample).Where(x => x.qualifies && (x.kind == "local" || x.approach != null) && (x.severity >= minSeverity || x.complaints >= 3))
                .OrderByDescending(x => x.impact).Take(8);
            return cands.FirstOrDefault(HasStepsLeft);
        }
        public static bool HasStepsLeft(Hotspot h)
        {
            var tried = Tried(h.center);
            return Plan(h).Any(s => s.ok && (s.name == "controls" || s.name == "trial" || !tried.Contains(s.name)));
        }

        public static IEnumerable<Dictionary<string, object>> AuditFindings()
        {
            var all = Find(sample: s_Samples == 0);
            var hw = all.Where(h => h.kind == "highway-approach" && h.qualifies).ToList();
            if (hw.Count > 0)
                yield return new Dictionary<string, object>
                {
                    ["key"] = "highway-approaches", ["count"] = hw.Count,
                    ["text"] = $"{hw.Count} highway approach(es) into the city are jammed (worst: {Math.Round(hw[0].lengthM)} m queue {hw[0].approach?.where}); POST /traffic/fix hotspot={hw[0].id} (lanes at the entry, lights behind the exit, extra ramp, idle connection)",
                    ["where"] = hw.Take(4).Select(h => new { h.id, x = Math.Round(h.center.x), z = Math.Round(h.center.y), h.severity, queueM = Math.Round(h.lengthM), starts = h.approach?.where }).ToList(),
                };
            var hs = all.Where(h => h.kind == "local" && h.qualifies && h.severity >= Severe).ToList();
            if (hs.Count == 0) yield break;
            yield return new Dictionary<string, object>
            {
                ["key"] = "traffic-hotspots", ["count"] = hs.Count,
                ["text"] = $"{hs.Count} congested local road corridors/junctions (worst severity {hs[0].severity}); POST /traffic/fix auto=true works through them",
                ["where"] = hs.Take(3).Select(h => new { h.id, x = Math.Round(h.center.x), z = Math.Round(h.center.y), h.severity, roads = string.Join(", ", h.segs.Select(e => s_Seg[e].prefab).Distinct()) }).ToList(),
            };
        }

        // ---------------------------------------------------------------------------------------------------------
        // Tools
        // ---------------------------------------------------------------------------------------------------------
        public static Entity EdgeAt(float2 p) => Scan.Nets(p, 10).Where(e => G.EM.HasComponent<Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == "road")
            .Select(e => (e, d: Scan.DistanceToCurve(e, p))).Where(x => x.d < 4).OrderBy(x => x.d).Select(x => x.e).FirstOrDefault();

        /// <summary>Last resort for a one-way that won't flip in Replace mode: safety save, bulldoze it, draw it again from the
        /// end the traffic should come from (same prefab). Ground-level, non-bridge segments only.</summary>
        static IEnumerator Redraw(Entity e, string prefab, float2 flow, JobContext ctx, bool[] ok)
        {
            var em = G.EM;
            if (em.HasComponent<Game.Net.Elevation>(e) || em.HasComponent<BridgeData>(G.PrefabOf(e))) { ctx.Note($"warning: segment {Ids.Of(e)} is raised / a bridge: not redrawing it to reverse it"); yield break; }
            var bz = em.GetComponentData<Curve>(e).m_Bezier;
            bool fwd = math.dot(bz.d.xz - bz.a.xz, flow) > 0;
            float3 a = fwd ? bz.a : bz.d, d = fwd ? bz.d : bz.a, ctrl = (3 * (bz.b + bz.c) - (bz.a + bz.d)) / 4;
            float2 mid = MathUtils.Position(bz, 0.5f).xz;
            bool straight = math.distance(ctrl.xz, (a.xz + d.xz) / 2) < 2;
            yield return Sub.Run("/game/save", new { name = AutoPilot.NextSaveName() }, ctx, new Sub.Outcome());
            yield return new WaitSeconds(3);
            var o = new Sub.Outcome();
            yield return Sub.Run("/build/bulldoze", new { targets = new[] { Ids.Of(e) } }, ctx, o);
            if (!o.Ok) { ctx.Note("warning: could not remove the segment to redraw it: " + o.Message); yield break; }
            yield return new WaitFrames(10);
            var pts = straight ? new[] { a, d } : new[] { a, ctrl, d };
            var b2 = new Sub.Outcome();
            yield return Sub.Run("/build/net", new { prefab, points = pts.Select(q => new { x = q.x, z = q.z }).ToList(), mode = straight ? "straight" : "curve", snap = "exact", straighten = false, autoBridge = false, autoPipes = false }, ctx, b2);
            yield return new WaitFrames(10);
            var ne = EdgeAt(mid);
            ok[0] = ne != Entity.Null && G.NameOfPrefabOf(ne) == prefab && FlowDir(ne) is float2 f && math.dot(f, flow) > 0;
            if (!b2.Ok) ctx.Note("warning: redrawing the reversed segment failed: " + b2.Message + " - the road is cut there; restore it from the safety save if needed");
            else if (ne != Entity.Null) { var ed = em.GetComponentData<Edge>(ne); if (Degree(ed.m_Start) < 2 || Degree(ed.m_End) < 2) ctx.Note("warning: the redrawn segment did not reconnect at both ends"); }
        }

        /// <summary>World direction one-way traffic flows on a segment (from its car lanes); null for two-way roads.</summary>
        public static float2? FlowDir(Entity e)
        {
            var em = G.EM; var bz = em.GetComponentData<Curve>(e).m_Bezier; var ed = math.normalizesafe(bz.d.xz - bz.a.xz);
            int fwd = 0, back = 0;
            foreach (var sl in em.GetBuffer<Game.Net.SubLane>(e, true))
            {
                var l = sl.m_SubLane;
                if (!em.HasComponent<Game.Net.CarLane>(l) || em.HasComponent<MasterLane>(l) || !em.HasComponent<Curve>(l)) continue;
                var lb = em.GetComponentData<Curve>(l).m_Bezier;
                if (math.dot(lb.d.xz - lb.a.xz, ed) > 0) fwd++; else back++;
            }
            if (fwd > 0 && back > 0) return null;
            return back > 0 ? -ed : ed;
        }

        /// <summary>Replace segments (found at points) with the Net Tool's Replace mode. With a flow direction the
        /// cursor drags along the segment that way (one-way roads take the drag direction). avoidBuildings skips
        /// segments whose new road would overlap any building.</summary>
        public static IEnumerator ReplaceAt(List<(float3 p, string prefab, float2? flow)> items, bool avoidBuildings, JobContext ctx, List<int> done)
        {
            var em = G.EM;
            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(Args.Center(items.Select(i => i.p).ToList()), Args.Radius(items.Select(i => i.p).ToList()) + 80);
            // bridges stay bridges: a bridge segment gets the bridge version of the wanted road, or is left alone
            var mapped = new List<((float3 p, string prefab, float2? flow) it, int i)>();
            for (int k = 0; k < items.Count; k++)
            {
                var seg = EdgeAt(items[k].p.xz); string why = null;
                var pf = seg != Entity.Null ? NetActions.KeepBridge(seg, items[k].prefab, out why) : items[k].prefab;
                if (pf == null) { ctx.Note($"skipped segment at ({items[k].p.x:0},{items[k].p.z:0}): {why}"); continue; }
                mapped.Add(((items[k].p, pf, items[k].flow), k));
            }
            foreach (var group in mapped.GroupBy(x => x.it.prefab))
            {
                var prefab = G.FindPrefab<NetPrefab>(group.Key);
                yield return Driver.SelectPrefab(prefab, ctx);
                var tool = G.Sys<NetToolSystem>();
                if (tool.actualMode != NetToolSystem.Mode.Replace) tool.mode = NetToolSystem.Mode.Replace;
                yield return new WaitFrames(3);
                foreach (var (it, i) in group)
                {
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        var e = EdgeAt(it.p.xz);
                        if (e == Entity.Null) { ctx.Note($"warning: no road segment at ({it.p.x:0},{it.p.z:0}) any more"); break; }
                        if (G.NameOfPrefabOf(e) == group.Key && (it.flow == null || FlowDir(e) is float2 f0 && math.dot(f0, it.flow.Value) > 0)) { done.Add(i); break; }
                        var bz = em.GetComponentData<Curve>(e).m_Bezier;
                        bool drag = it.flow != null;
                        bool fwd = !drag || math.dot(MathUtils.Tangent(bz, 0.5f).xz, it.flow.Value) > 0;
                        float3 from = MathUtils.Position(bz, drag ? (fwd ? 0.25f : 0.75f) : 0.5f), to = MathUtils.Position(bz, fwd ? 0.75f : 0.25f);
                        yield return Driver.Glide(from);
                        if (drag) { VirtualInput.Down(Btn.Apply); yield return new WaitFrames(3); yield return Driver.Drag(new List<float3> { from, to }); }
                        yield return new WaitFrames(4);
                        var fb = Driver.Read();
                        string bad = !VirtualInput.ApplyAllowed || fb.errors.Count > 0 ? fb.Summary()
                            : fb.warnings.Where(w => w.type == "OverlapExisting" && w.blocker != null && (avoidBuildings || Driver.IsRealBuilding(w.blocker)) && G.Alive(Ids.Parse(w.blocker)) && em.HasComponent<Game.Buildings.Building>(Ids.Parse(w.blocker)))
                                .Select(w => $"would demolish {w.blockerPrefab} {w.blocker}").FirstOrDefault();
                        if (bad != null)
                        {
                            if (drag) { VirtualInput.Click(Btn.Cancel); yield return new WaitFrames(3); VirtualInput.Up(Btn.Apply); yield return new WaitFrames(3); }
                            ctx.Note($"skipped segment at ({it.p.x:0},{it.p.z:0}): {bad}");
                            break;
                        }
                        if (drag) VirtualInput.Up(Btn.Apply); else VirtualInput.Click(Btn.Apply);
                        yield return new WaitFrames(12);
                        var ne = EdgeAt(it.p.xz);
                        if (ne == Entity.Null || G.NameOfPrefabOf(ne) != group.Key) { ctx.Note($"warning: segment at ({it.p.x:0},{it.p.z:0}) is still {G.NameOfPrefabOf(ne)}"); break; }
                        if (it.flow != null && !(FlowDir(ne) is float2 f && math.dot(f, it.flow.Value) > 0))
                        {
                            if (attempt == 0) { ctx.Note($"segment at ({it.p.x:0},{it.p.z:0}) flows the wrong way; dragging again"); continue; }
                            // Replace mode keeps some one-ways' direction (highways): bulldoze and draw it again the other way
                            ctx.Note($"segment at ({it.p.x:0},{it.p.z:0}) keeps its direction in Replace mode: redrawing it the other way");
                            var rok = new bool[1];
                            yield return Redraw(ne, group.Key, it.flow.Value, ctx, rok);
                            yield return Driver.Begin();   // the sub-actions ended the tool session
                            yield return Driver.SelectPrefab(prefab, ctx);
                            tool = G.Sys<NetToolSystem>();
                            if (tool.actualMode != NetToolSystem.Mode.Replace) tool.mode = NetToolSystem.Mode.Replace;
                            yield return new WaitFrames(3);
                            if (rok[0]) done.Add(i);
                            break;
                        }
                        done.Add(i); break;
                    }
                }
            }
            yield return Driver.End();
        }

        static JObject M(Traffic.Measurement m) => m == null ? null : new JObject
        {
            ["delayIndex"] = m.delayIndex, ["stoppedShare"] = m.stoppedShare, ["throughputPerHour"] = m.throughputPerHour,
            ["vehiclesAvg"] = m.vehiclesAvg, ["junctionWaitAvg"] = m.junctionWaitAvg, ["badness"] = Math.Round(Traffic.Badness(m), 3), ["hours"] = Math.Round(m.hours, 2), ["time"] = m.time,
        };

        /// <summary>Kept only when clearly better: less delay/stops without losing throughput, or clearly more throughput at no extra delay.</summary>
        public static bool Helped(Traffic.Measurement before, Traffic.Measurement after)
        {
            // throughput per vehicle present ("turnover"): raw throughput mostly follows demand (time of day), turnover follows flow
            double b = Traffic.Badness(before), a = Traffic.Badness(after);
            double tb = before.throughputPerHour / Math.Max(1, before.vehiclesAvg), ta = after.throughputPerHour / Math.Max(1, after.vehiclesAvg);
            return a < b - 0.015 && ta >= tb * 0.85 || ta > tb * 1.15 && a <= b + 0.01;
        }

        public static JObject Record(Hotspot h, string step, string detail, Traffic.Measurement before, Traffic.Measurement after, string result, string note = null, JArray changes = null)
        {
            var j = new JObject
            {
                ["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), ["kind"] = "traffic-fix", ["path"] = "/traffic/fix",
                ["hotspot"] = h.id, ["at"] = new JObject { ["x"] = Math.Round(h.center.x), ["z"] = Math.Round(h.center.y) }, ["severity"] = h.severity,
                ["step"] = step, ["detail"] = detail, ["before"] = M(before), ["after"] = M(after), ["result"] = result, ["note"] = note,
                ["radius"] = Math.Round(math.max(250, h.radius + 250)), ["changes"] = changes,
            };
            j["roundabouts"] = JObject.FromObject(Roundabouts(j));
            try { Issues.Write(j); var _ = History; }   // re-read: now includes this entry
            catch (Exception e) { Mod.Log.Warn("traffic journal: " + e.Message); History.Add(j); }
            return j;
        }

        // ---------------------------------------------------------------------------------------------------------
        // Applying steps. Each returns an undo (null = nothing changed).
        // ---------------------------------------------------------------------------------------------------------
        public sealed class Applied { public bool changed; public bool? verdict; public string what, error; public Func<IEnumerator> undo; public JArray changes; }

        public static IEnumerator Apply(StepPlan s, float hours, float radius, JobContext ctx, Applied res)
        {
            var em = G.EM;
            switch (s.name)
            {
                case "controls":
                case "entry-lights":
                {
                    var done = new List<(float3 at, string from, string to, string size)>();
                    foreach (var x in s.preds)
                    {
                        var at = em.GetComponentData<Game.Net.Node>(x.node).m_Position; var ok = new bool[1];
                        yield return SetControl(at, x.current, x.control, x.size, ctx, ok);
                        if (ok[0]) done.Add((at, x.current, x.control, x.size));
                        else ctx.Note($"warning: could not set {x.control} at {Ids.Of(x.node)}");
                    }
                    res.changed = done.Count > 0;
                    res.what = string.Join("; ", done.Select(d => $"({d.at.x:0},{d.at.z:0}) {d.from} -> {d.to}"));
                    res.changes = new JArray(done.Select(d => new JObject { ["x"] = Math.Round(d.at.x), ["z"] = Math.Round(d.at.z), ["from"] = d.from, ["to"] = d.to }));
                    res.undo = () => UndoControls(done, ctx);
                    if (done.Count == 0) res.error = "no junction could be changed";
                    yield break;
                }
                case "trial":
                {
                    var x = s.preds[0]; var at = em.GetComponentData<Game.Net.Node>(x.node).m_Position;
                    res.changes = new JArray(new JObject { ["x"] = Math.Round(at.x), ["z"] = Math.Round(at.z), ["from"] = x.current, ["to"] = x.control });
                    if (x.control == "Roundabout" || x.current == "Roundabout")
                    {
                        // a roundabout can't be switched back and forth quickly: plain before/after
                        var ok = new bool[1];
                        yield return SetControl(at, x.current, x.control, x.size, ctx, ok);
                        res.changed = ok[0]; res.what = $"{x.current} -> {x.control}";
                        res.undo = () => SetControl(at, x.control, x.current, x.size, ctx, new bool[1]);
                        if (!ok[0]) res.error = $"could not set {x.control}";
                        yield break;
                    }
                    // lights / stop / none: mirrored A B B A runs, measured between the switches (not exclusive), then the winner stays
                    var runs = new List<(string v, Traffic.Measurement m)>();
                    foreach (var v in new[] { x.current, x.control, x.control, x.current })
                    {
                        var ok = new bool[1];
                        yield return SetControl(at, null, v, x.size, ctx, ok);
                        if (!ok[0]) { res.error = $"could not set {v}"; res.changed = true; res.undo = () => SetControl(at, null, x.current, x.size, ctx, new bool[1]); yield break; }
                        Traffic.Measurement m = null;
                        yield return MeasureClean(Pos2(at), radius, math.max(0.25f, hours / 2), null, ctx, mm => m = mm);
                        if (m == null) { yield return SetControl(at, null, x.current, x.size, ctx, new bool[1]); res.error = "interrupted by an explicit /traffic/fix"; yield break; }
                        runs.Add((v, m));
                        ctx.Note($"trial {v}: delay {m.delayIndex:0.000}, stopped {m.stoppedShare:P0}, throughput {m.throughputPerHour}/h");
                    }
                    double maxTp = Math.Max(1, runs.Max(q => q.m.throughputPerHour));
                    var scores = runs.GroupBy(q => q.v).ToDictionary(g => g.Key, g => g.Average(q => q.m.delayIndex + 0.5 * q.m.stoppedShare - 0.3 * q.m.throughputPerHour / maxTp));
                    bool better = scores[x.control] < scores[x.current] - 0.01;
                    res.what = $"{x.current} {scores[x.current]:0.000} vs {x.control} {scores[x.control]:0.000} (mirrored A B B A)";
                    if (!better) { yield return SetControl(at, null, x.current, x.size, ctx, new bool[1]); res.what += ": keeping " + x.current; yield break; }   // A is on again after A B B A anyway
                    var fin = new bool[1];
                    yield return SetControl(at, null, x.control, x.size, ctx, fin);
                    res.changed = true; res.verdict = true;
                    res.undo = () => SetControl(at, null, x.current, x.size, ctx, new bool[1]);
                    yield break;
                }
                case "upgrade":
                case "entry-capacity":
                case "spread-load":
                case "one-way-pair":
                {
                    var o = new Sub.Outcome();
                    yield return Queue("/build/net/replace-checked", new { items = s.replace.Select(q => new { x = q.p.x, z = q.p.z, prefab = q.to, flow = q.flow == null ? null : new { x = q.flow.Value.x, z = q.flow.Value.y } }).ToList(), avoidBuildings = true }, ctx, o);
                    var done = (o.Result as JToken)?["done"]?.ToObject<List<int>>() ?? new List<int>();
                    IEnumerator Restore(List<int> which) => Queue("/build/net/replace-checked", new { items = which.Select(i => new { x = s.replace[i].p.x, z = s.replace[i].p.z, prefab = s.replace[i].from }).ToList(), avoidBuildings = false }, ctx, new Sub.Outcome());
                    if (done.Count == 0) { res.error = "no segment could be replaced" + (o.Ok ? "" : ": " + o.Message); yield break; }
                    if (s.name == "entry-capacity" && Enumerable.Range(0, s.replace.Count).Any(i => !done.Contains(i) && IsHighway(s.replace[i].to)))
                    {
                        // a highway widened in patches gets a lane drop at every gap: all of it or nothing
                        ctx.Note($"only part of the highway could be widened ({Enumerable.Range(0, s.replace.Count).Count(i => !done.Contains(i) && IsHighway(s.replace[i].to))} piece(s) blocked): undoing");
                        yield return Restore(done);
                        res.error = "the highway could not be widened in one piece (blocked next to the other carriageway / ramps)"; yield break;
                    }
                    if (s.name == "one-way-pair" && done.Count < s.replace.Count)
                    {
                        // half a one-way pair is worse than none
                        ctx.Note($"only {done.Count} of {s.replace.Count} segments became one-way: undoing");
                        yield return Restore(done);
                        res.error = "could not convert every segment of the pair"; yield break;
                    }
                    res.changed = true; res.what = $"{done.Count} of {s.replace.Count} segments replaced";
                    res.undo = () => Restore(done);
                    yield break;
                }
                case "bypass-road":
                case "highway-link":
                case "extra-ramp":
                {
                    var o = new Sub.Outcome();
                    yield return Queue("/build/net", new { prefab = s.prefab, points = s.route.Select(p => new { x = p.x, z = p.z }).ToList(), mode = s.mode ?? "straight", straighten = false, snap = "exact" }, ctx, o);
                    var tok = (o.Ok ? o.Result : o.Details) as JToken;
                    var segs = (tok?["newSegments"] ?? tok?["details"]?["newSegments"])?.Select(t => (string)t["id"]).ToList() ?? new List<string>();
                    // only the new road itself (an existing road it crossed was split into new pieces too - those stay)
                    var mine = segs.Where(id => { try { var e = Ids.Parse(id); return G.Alive(e) && OnRoute(MathUtils.Position(em.GetComponentData<Curve>(e).m_Bezier, 0.5f).xz, s.check ?? s.route) && (s.check == null || G.NameOfPrefabOf(e) == s.prefab); } catch { return false; } }).ToList();
                    res.undo = () => Bulldoze(mine, ctx);
                    res.changed = mine.Count > 0;
                    if (!o.Ok || (bool?)tok?["ok"] == false) { res.error = "building the road failed: " + (o.Message ?? "gaps in the route"); yield break; }
                    res.what = $"built {mine.Count} segments of {s.prefab}";
                    yield break;
                }
            }
            res.error = "unknown step " + s.name;
        }

        static float2 Pos2(float3 p) => p.xz;

        static bool OnRoute(float2 p, List<float3> route)
        {
            for (int i = 1; i < route.Count; i++)
            {
                float2 a = route[i - 1].xz, b = route[i].xz, d = b - a; float t = math.saturate(math.dot(p - a, d) / math.max(1e-3f, math.lengthsq(d)));
                if (math.distance(a + d * t, p) < 5) return true;
            }
            return false;
        }

        static IEnumerator Bulldoze(List<string> ids, JobContext ctx)
        {
            var alive = ids.Where(id => { try { return G.Alive(Ids.Parse(id)); } catch { return false; } }).ToList();
            if (alive.Count == 0) yield break;
            var o = new Sub.Outcome();
            yield return Queue("/build/bulldoze", new { targets = alive }, ctx, o);
            if (!o.Ok) ctx.Note("warning: could not remove the new road: " + o.Message);
        }

        // ---------------------------------------------------------------------------------------------------------
        // Running changes as their own queued actions, measuring in between (the fix itself is not exclusive)
        // ---------------------------------------------------------------------------------------------------------
        /// <summary>Send an action through the API queue like any request (exclusive ones wait their turn behind the
        /// player's / other agents' actions) and wait for its answer. Result/Details are the JSON response.</summary>
        public static IEnumerator Queue(string path, object args, JobContext ctx, Sub.Outcome outcome, float timeoutSeconds = 1200)
        {
            var q = typeof(ApiSystem).GetField("m_Incoming", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(ApiSystem.Instance) as System.Collections.Concurrent.ConcurrentQueue<ApiRequest>;
            if (q == null) { outcome.Error = new ApiException(500, "cannot queue actions"); yield break; }
            var req = new ApiRequest("POST", path, "", Newtonsoft.Json.JsonConvert.SerializeObject(args, ApiResponse.Settings));
            q.Enqueue(req);
            yield return new WaitUntil(() => req.IsDone, timeoutSeconds);
            if (!req.IsDone) { outcome.Error = new ApiException(504, $"{path} did not finish within {timeoutSeconds:0} s"); yield break; }
            JToken body = null; try { body = JToken.Parse(req.Response.Body ?? "null"); } catch { }
            if (body?["log"] is JArray log) foreach (var l in log) ctx.Note($"{path}: {l}");
            if (req.Response.Status >= 400) outcome.Error = new ApiException(req.Response.Status, (string)body?["error"] ?? $"{path} failed ({req.Response.Status})", body?["details"]);
            else { outcome.Ok = true; outcome.Result = body; }
        }

        static long NetSignature(float2 c, float r)
        {
            long sig = 0; var em = G.EM;
            foreach (var e in Scan.Nets(c, r)) if (em.HasComponent<Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == "road") sig += e.Index * 7919L + e.Version;   // roads only: pipes/cables change with every regrown house
            return sig;
        }

        /// <summary>Measure, but again when the road network in the area changed meanwhile (another action built or
        /// demolished something there), so a measurement never mixes two layouts.</summary>
        public static IEnumerator MeasureClean(float2 c, float r, float hours, string label, JobContext ctx, Action<Traffic.Measurement> done)
        {
            Traffic.Measurement m = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                yield return new WaitUntil(() => !AutoPilot.PauseHold, 900);
                long sig = NetSignature(c, r);
                // stepped here (not handed to the job) so a monitor's measurement can stop when an explicit fix is waiting
                var stack = new Stack<IEnumerator>(); stack.Push(Traffic.Measure(c, r, hours, label, x => m = x)); bool started = false;
                while (stack.Count > 0)
                {
                    if (Preempted) { if (started && m == null) AutoPilot.Measuring = math.max(0, AutoPilot.Measuring - 1); ctx.Note("measurement stopped: an explicit /traffic/fix goes first"); done(null); yield break; }
                    var top = stack.Peek(); started = true;
                    if (!top.MoveNext()) { stack.Pop(); continue; }
                    if (top.Current is IEnumerator inner) { stack.Push(inner); continue; }
                    yield return top.Current;
                }
                if (NetSignature(c, r) == sig) break;
                ctx.Note($"the roads around ({c.x:0},{c.y:0}) changed during the measurement (another action): measuring again");
            }
            done(m);
        }

        /// <summary>The traffic doctor's own run (fix / monitor), so two never overlap.</summary>
        /// (Kept in the AppDomain, not a static: other agents hot-reload the logic while a fix is still running.)
        public static ApiRequest Owner { get => AppDomain.CurrentDomain.GetData("ClaudeCity.TrafficDoctor.Owner") as ApiRequest; set => AppDomain.CurrentDomain.SetData("ClaudeCity.TrafficDoctor.Owner", value); }
        public static bool Busy => Owner != null && !Owner.IsDone;
        /// <summary>An explicit /traffic/fix is waiting: a running monitor (and the fix it runs) stops at the next chance.</summary>
        public static bool Preempt { get => AppDomain.CurrentDomain.GetData("ClaudeCity.TrafficDoctor.Preempt") is bool b && b; set => AppDomain.CurrentDomain.SetData("ClaudeCity.TrafficDoctor.Preempt", value); }
        static bool Preempted => Preempt && Busy && Owner.Path == "/traffic/monitor";

        static Entity NodeNear(float3 at) => Scan.Nets(at.xz, 10, nodes: true).Where(n => G.EM.HasComponent<Game.Net.Node>(n) && math.distance(G.EM.GetComponentData<Game.Net.Node>(n).m_Position.xz, at.xz) < 5)
            .OrderBy(n => math.distance(G.EM.GetComponentData<Game.Net.Node>(n).m_Position.xz, at.xz)).FirstOrDefault();

        /// <summary>Lights / all-way stop / no lights on a junction with the road-services tool (removing a stop can
        /// bring automatic lights back, so it takes up to two rounds). queued = through the API queue (from a
        /// non-exclusive job), else inline (inside an exclusive action).</summary>
        static IEnumerator SetLights(float3 at, string to, JobContext ctx, bool queued)
        {
            IEnumerator Call(object args) => queued ? Queue("/build/traffic-control", args, ctx, new Sub.Outcome()) : Sub.Run("/build/traffic-control", args, ctx, new Sub.Outcome());
            for (int round = 0; round < 2; round++)
            {
                var n = NodeNear(at); if (n == Entity.Null) yield break;
                string now = ControlVariant(n);
                if (now == to) yield break;
                if (now == "All-way Stop") yield return Call(new { control = "All-way Stop", node = Ids.Of(n), remove = true });
                n = NodeNear(at); if (n == Entity.Null) yield break;
                if (to != "Traffic Lights" && G.EM.HasComponent<Game.Net.TrafficLights>(n)) yield return Call(new { control = "Traffic Lights", node = Ids.Of(n), remove = true });
                n = NodeNear(at); if (n == Entity.Null) yield break;
                if (to != "No Lights" && ControlVariant(n) != to) yield return Call(new { control = to, node = Ids.Of(n) });
                yield return new WaitFrames(10);
            }
        }

        /// <summary>Give a junction a control: 'Traffic Lights' | 'All-way Stop' | 'No Lights' | 'Roundabout' (queued actions).</summary>
        public static IEnumerator SetControl(float3 at, string from, string to, string size, JobContext ctx, bool[] ok)
        {
            var n = NodeNear(at);
            if (n == Entity.Null) { ctx.Note($"warning: no junction at ({at.x:0},{at.z:0}) any more"); yield break; }
            if (Current(n) == "Roundabout" && to != "Roundabout") yield return Queue("/build/roundabout/remove", new { node = Ids.Of(n), control = to }, ctx, new Sub.Outcome());
            else if (to == "Roundabout")
            {
                var o = new Sub.Outcome();
                yield return Queue("/build/roundabout/vanilla", new { node = Ids.Of(n), size = size ?? "small" }, ctx, o);
                if (!o.Ok) ctx.Note("roundabout: " + o.Message);
            }
            else yield return SetLights(at, to, ctx, true);
            yield return new WaitFrames(10);
            n = NodeNear(at);
            ok[0] = n != Entity.Null && Current(n) == to;
        }

        static IEnumerator UndoControls(List<(float3 at, string from, string to, string size)> done, JobContext ctx)
        {
            foreach (var d in Enumerable.Reverse(done)) yield return SetControl(d.at, d.to, d.from, d.size, ctx, new bool[1]);
        }

        static string ControlVariant(Entity n) => G.EM.HasComponent<Game.Net.TrafficLights>(n) ? "Traffic Lights"
            : G.EM.HasComponent<Upgraded>(n) && (G.EM.GetComponentData<Upgraded>(n).m_Flags.m_General & CompositionFlags.General.AllWayStop) != 0 ? "All-way Stop" : "No Lights";

        /// <summary>Inside an exclusive action: bulldoze the roundabout object and give the junction a control again.</summary>
        public static IEnumerator RemoveRoundabout(float3 at, string control, JobContext ctx)
        {
            var em = G.EM;
            // the roundabout is a sub-object of the junction node
            var node0 = Scan.Nets(at.xz, 10, nodes: true).FirstOrDefault(n => em.HasComponent<Game.Net.Node>(n) && math.distance(em.GetComponentData<Game.Net.Node>(n).m_Position.xz, at.xz) < 4);
            var obj = Entity.Null;
            if (node0 != Entity.Null && em.HasBuffer<Game.Objects.SubObject>(node0))
                foreach (var so in em.GetBuffer<Game.Objects.SubObject>(node0, true)) if ((G.NameOfPrefabOf(so.m_SubObject) ?? "").Contains("Roundabout")) obj = so.m_SubObject;
            if (obj != Entity.Null)
            {
                var o2 = new Sub.Outcome();
                yield return Sub.Run("/build/bulldoze", new { targets = new[] { Ids.Of(obj) } }, ctx, o2);
                yield return new WaitFrames(10);
            }
            // deleting the object alone doesn't make the game rebuild the junction: mark the node (and its roads) updated
            if (node0 != Entity.Null && G.Alive(node0) && em.HasComponent<Game.Net.Roundabout>(node0))
            {
                var cb = G.Sys<Game.EndFrameBarrier>().CreateCommandBuffer();
                cb.AddComponent<Game.Common.Updated>(node0);
                foreach (var e in EdgesOf(node0)) cb.AddComponent<Game.Common.Updated>(e);
                yield return new WaitFrames(5);
                yield return new WaitUntil(() => !G.Alive(node0) || !em.HasComponent<Game.Net.Roundabout>(node0), 3f);
            }
            var node = Scan.Nets(at.xz, 10, nodes: true).FirstOrDefault(n => em.HasComponent<Game.Net.Node>(n) && math.distance(em.GetComponentData<Game.Net.Node>(n).m_Position.xz, at.xz) < 4);
            if (node == Entity.Null) yield break;
            if (em.HasComponent<Game.Net.Roundabout>(node)) { ctx.Note("warning: the junction is still a roundabout after removing it"); yield break; }
            // the junction gets its old control back (removing the roundabout can bring automatic lights)
            yield return SetLights(at, control, ctx, false);
        }
    }

    public sealed class TrafficDoctorApi
    {
        [Api("GET /traffic/hotspots", "City-wide congestion hotspots: adjacent congested road segments (slow, dense, stopped cars; smoothed over recent snapshots) grouped into corridors, plus junctions with long waits. Ranked by severity (~ vehicles stuck) with location, segments, road types, worst junction, what /traffic/fix would try next and what was already tried there.",
            Args = "limit (default 8); kind (local|highway|all, default all); minSeverity (default 0); plan (default true: include the remedy ladder)")]
        object Hotspots(ApiRequest r)
        {
            G.RequireCity();
            string kind = r.Str("kind", "all");
            var hs = TrafficDoctor.Find().Where(h => kind == "all" || h.kind == kind).Where(h => h.severity >= r.Float("minSeverity", 0)).Take(math.clamp(r.Int("limit", 8), 1, 50)).ToList();
            return new { hotspots = hs.Select(h => TrafficDoctor.Describe(h, r.Bool("plan", true))).ToList(), severeAbove = TrafficDoctor.Severe, roundabouts = TrafficDoctor.Roundabouts(), autoTraffic = AutoPilot.AutoTraffic };
        }

        [Api("POST /build/roundabout/remove", "Remove a vanilla roundabout from a junction (bulldozes the roundabout object on the node) and give the junction a control again.",
            Exclusive = true, Args = "node (id) or x,z; control ('Traffic Lights' | 'All-way Stop' | 'No Lights', default No Lights)")]
        IEnumerator RemoveRoundabout(ApiRequest r, JobContext ctx)
        {
            var node = TrafficControlActions.NodeAt(r);
            var at = G.EM.GetComponentData<Game.Net.Node>(node).m_Position;
            yield return TrafficDoctor.RemoveRoundabout(at, r.Str("control", "No Lights"), ctx);
            var after = Scan.Nets(at.xz, 10, nodes: true).FirstOrDefault(n => G.EM.HasComponent<Game.Net.Node>(n) && math.distance(G.EM.GetComponentData<Game.Net.Node>(n).m_Position.xz, at.xz) < 4);
            bool ok = after != Entity.Null && !G.EM.HasComponent<Game.Net.Roundabout>(after);
            yield return new { ok, node = Ids.Of(after), control = after != Entity.Null ? TrafficControlActions.Controls(after) : null, log = ctx.Log };
        }

        [Api("POST /build/net/oneway", "Turn segments into one-way roads flowing a chosen way (the Net Tool's Replace mode, dragging along each segment in the flow direction). prefab defaults to each road's ' Oneway' variant.",
            Exclusive = true, Args = "segments [ids]; toward {x,z} (traffic flows towards this point) or direction {x,z} (vector); prefab (optional)")]
        IEnumerator OneWay(ApiRequest r, JobContext ctx)
        {
            var em = G.EM; var items = new List<(float3 p, string prefab, float2? flow)>();
            foreach (var id in r.Get<string[]>("segments") ?? throw new ApiException(400, "give segments"))
            {
                var e = G.RequireEntity(id, "segment"); var bz = em.GetComponentData<Curve>(e).m_Bezier; var mid = MathUtils.Position(bz, 0.5f);
                float2 flow = r.Has("toward") ? Args.Point(r, "toward").xz - mid.xz : r.Has("direction") ? Args.Point(r, "direction").xz : throw new ApiException(400, "give toward or direction");
                string pf = r.Str("prefab") ?? (G.NameOfPrefabOf(e).Contains("Oneway") ? G.NameOfPrefabOf(e) : G.NameOfPrefabOf(e) + " Oneway");
                items.Add((mid, pf, math.normalizesafe(flow)));
            }
            var done = new List<int>();
            yield return TrafficDoctor.ReplaceAt(items, !ctx.AllowDemolish, ctx, done);
            yield return new { ok = done.Count == items.Count, converted = done.Count, of = items.Count, segments = items.Select(i => TrafficDoctor.EdgeAt(i.p.xz)).Select(e => new { id = Ids.Of(e), prefab = G.NameOfPrefabOf(e), flow = e != Entity.Null ? TrafficDoctor.FlowDir(e) : null }).ToList(), log = ctx.Log };
        }

        [Api("POST /traffic/monitor", "Re-check areas where /traffic/fix kept changes (last 7 days): measure each area again and compare with the result right after the fix; if an area got worse or is congested again (also a new jam just downstream), run /traffic/fix there (it re-plans the junction controls from current traffic and escalates to the next steps). With nothing to follow up and autoFix, fixes the worst severe hotspot instead. The autopilot queues this every ~30 min when idle. Not exclusive (measures while other actions run).",
            Args = "hours (per area, default 0.5); autoFix (default true); maxAreas (default 4)")]
        IEnumerator Monitor(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            if (AutoPilot.Project != null) throw new ApiException(409, $"a project is open: {(string)AutoPilot.Project["name"] ?? AutoPilot.Project.ToString(Newtonsoft.Json.Formatting.None)}");
            if (TrafficDoctor.Busy) throw new ApiException(409, $"the traffic doctor is already busy ({TrafficDoctor.Owner.Path})");
            TrafficDoctor.Owner = r;
            float hours = math.clamp(r.Float("hours", 0.5f), 0.2f, 4);
            var hs = TrafficDoctor.Find();
            // fixed areas are only re-measured when a spot that matters near them is severe again (small crossings are left alone)
            var areas = TrafficDoctor.DeployedAreas().Where(a => hs.Any(x => x.qualifies && x.severity >= TrafficDoctor.Severe && math.distance(x.center, a.at) < a.radius + 300))
                .Take(math.clamp(r.Int("maxAreas", 4), 1, 10)).ToList();
            var report = new List<object>(); float2? need = null;
            var jammedHighway = hs.Where(x => x.kind != "local" && x.approach != null && x.qualifies).OrderByDescending(x => x.impact).FirstOrDefault(TrafficDoctor.HasStepsLeft);
            if (jammedHighway != null)
            {
                ctx.Note($"highway approach {jammedHighway.id} is jammed ({Math.Round(jammedHighway.lengthM)} m queue {jammedHighway.approach?.where}): fixing that first");
                var o = new Sub.Outcome();
                yield return Sub.Run("/traffic/fix", new { hotspot = jammedHighway.id, nested = true }, ctx, o);
                yield return new { ok = o.Ok, highwayFirst = jammedHighway.id, fix = o.Ok ? o.Result : o.Message, roundabouts = TrafficDoctor.Roundabouts(), log = ctx.Log };
                yield break;
            }
            foreach (var a in areas)
            {
                if (TrafficDoctor.Preempt) break;
                Traffic.Measurement m = null;
                yield return TrafficDoctor.MeasureClean(a.at, a.radius, hours, null, ctx, x => m = x);
                if (m == null) break;
                double now = Traffic.Badness(m);
                var jam = hs.Where(x => x.qualifies && math.distance(x.center, a.at) < a.radius + 300).OrderByDescending(x => x.impact).FirstOrDefault();
                string verdict = m.vehiclesAvg < 30 ? "too little traffic to judge" : now > a.badness + 0.05 ? "worse than right after the fix" : jam != null ? $"congested again at ({jam.center.x:0},{jam.center.y:0}), severity {jam.severity}" : "holding";
                ctx.Note($"area ({a.at.x:0},{a.at.y:0}) after {a.step}: badness {a.badness:0.000} then, {now:0.000} now: {verdict}");
                TrafficDoctor.Record(new TrafficDoctor.Hotspot { id = "monitor", center = a.at, radius = a.radius - 250 }, "monitor", $"re-check after {a.step}", null, m, verdict);
                report.Add(new { at = new { x = Math.Round(a.at.x), z = Math.Round(a.at.y) }, a.step, badnessAfterFix = Math.Round(a.badness, 3), badnessNow = Math.Round(now, 3), verdict });
                if (need == null && jam != null && m.vehiclesAvg >= 30) need = jam.center;   // only where a spot that matters is jammed
            }
            object fix = null;
            if (TrafficDoctor.Preempt) { yield return new { ok = true, stopped = "an explicit /traffic/fix goes first", areas = report, log = ctx.Log }; yield break; }
            if (need != null)
            {
                var o = new Sub.Outcome();
                yield return Sub.Run("/traffic/fix", new { x = need.Value.x, z = need.Value.y, nested = true }, ctx, o);
                fix = o.Ok ? o.Result : o.Message;
            }
            else if (r.Bool("autoFix", true) && TrafficDoctor.AutoCandidate(TrafficDoctor.Severe, sample: false) is TrafficDoctor.Hotspot h)
            {
                var o = new Sub.Outcome();
                yield return Sub.Run("/traffic/fix", new { hotspot = h.id, nested = true }, ctx, o);
                fix = o.Ok ? o.Result : o.Message;
            }
            yield return new { ok = true, areas = report, fix, roundabouts = TrafficDoctor.Roundabouts(), log = ctx.Log };
        }

        [Api("POST /build/net/replace-checked", "Replace road segments found at points, each with its own prefab and optional one-way flow direction (dragged along the segment that way). avoidBuildings skips segments whose new road would demolish any building (zoned ones too); protected buildings are always kept. Returns the indices replaced.",
            Exclusive = true, Args = "items [{x,z,prefab,flow?:{x,z}}]; avoidBuildings (default true)")]
        IEnumerator ReplaceChecked(ApiRequest r, JobContext ctx)
        {
            var items = (r.Token("items") as JArray ?? throw new ApiException(400, "give items [{x,z,prefab}]")).Select(t => (G.Ground((float)t["x"], (float)t["z"]), (string)t["prefab"],
                t["flow"] != null && t["flow"].Type == JTokenType.Object ? (float2?)math.normalizesafe(new float2((float)t["flow"]["x"], (float)t["flow"]["z"])) : null)).ToList();
            var done = new List<int>();
            yield return TrafficDoctor.ReplaceAt(items, r.Bool("avoidBuildings", true), ctx, done);
            // a partial upgrade leaves narrow spots in the road (playtest feedback): name every piece rest as it was, with why
            var rest = Enumerable.Range(0, items.Count).Where(i => !done.Contains(i)).Select(i => new
            {
                index = i, x = Math.Round(items[i].Item1.x), z = Math.Round(items[i].Item1.z), wanted = items[i].Item2,
                now = TrafficDoctor.EdgeAt(items[i].Item1.xz) is Entity e && e != Entity.Null ? G.NameOfPrefabOf(e) : null,
                why = ctx.Log.LastOrDefault(l => l.Contains($"({items[i].Item1.x:0},{items[i].Item1.z:0})"))
            }).ToList();
            string err = done.Count == 0 ? "nothing replaced: " + string.Join("; ", rest.Take(3).Select(l => l.why ?? $"({l.x},{l.z}) not replaced")) : null;
            if (rest.Count > 0 && done.Count > 0) ctx.Note($"PARTLY built: {done.Count} of {items.Count} pieces; {rest.Count} stay {string.Join(", ", rest.Select(l => l.now).Distinct())} and are narrow spots now: " + string.Join("; ", rest.Select(l => $"({l.x},{l.z})")));
            yield return new { ok = done.Count > 0, partial = rest.Count > 0 && done.Count > 0, error = err, done, of = items.Count, notReplaced = rest, log = ctx.Log };
        }

        [Api("GET /traffic/approaches", "Every road outside connection traced inwards along its incoming main line (also over land the city doesn't own): flow on the last 2 km before the first city entry, queues with their length and where each starts (city entry / lane drop / out on the highway), how much of the queue is on owned land.")]
        object Approaches(ApiRequest r) { G.RequireCity(); return new { approaches = TrafficDoctor.ListApproaches() }; }

        [Api("GET /traffic/fix/history", "What /traffic/fix did: every step with before/after measurements and whether it was kept or rolled back.", Args = "limit (default 30)")]
        object History(ApiRequest r) => new { roundabouts = TrafficDoctor.Roundabouts(), steps = TrafficDoctor.History.AsEnumerable().Reverse().Take(r.Int("limit", 30)).ToList() };

        [Api("POST /traffic/fix", "Fix a congested area, keeping only what measurably helps. 1 controls: a rule-based model picks every area junction's control (roundabout / lights / all-way stop / no lights from road classes, approach volumes and balance, turning shares, legs, spacing) and the confident choices are deployed together; 2 trial: A/B tests where the model is unsure; 3 upgrade: next bigger road type along the whole congested path; 4 structural: one-way pair with a parallel street, a parallel bypass road, a link to the nearest highway access (first when most traffic goes straight through). Each step: area-wide measurement (hotspot + downstream), safety save, apply, settle, measure again; not better (Traffic.Badness + turnover) or a new jam just downstream -> rolled back. Journal kind traffic-fix. Not exclusive: it measures while other actions run; each change is queued as its own action.",
            Args = "auto=true (worst local hotspot with steps left) | x,z | hotspot (id) | segments [ids] | node (id); hours (measurement per run, default 1); dryRun; maxSteps (kept changes, default 3); steps (only these, e.g. ['roundabout']); force (retry steps tried recently)")]
        IEnumerator Fix(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            // one task at a time: while a project is open only an explicit fix (a named spot) runs
            if (AutoPilot.Project != null && !r.Bool("nested") && !r.Bool("dryRun") && !(r.Has("x") || r.Has("node") || r.Has("hotspot") || r.Has("segments")))
                throw new ApiException(409, $"a project is open: {(string)AutoPilot.Project["name"] ?? AutoPilot.Project.ToString(Newtonsoft.Json.Formatting.None)}");
            if (!r.Bool("nested"))
            {
                if (TrafficDoctor.Busy)
                {
                    if (TrafficDoctor.Owner.Path != "/traffic/monitor") throw new ApiException(409, $"the traffic doctor is already busy ({TrafficDoctor.Owner.Path})");
                    // an explicit fix goes before the background monitor: it stops at its next measurement / step
                    TrafficDoctor.Preempt = true; ctx.Note("asked the running monitor to stop; waiting for it");
                    var wait = new WaitUntil(() => !TrafficDoctor.Busy, 300); yield return wait;
                    if (TrafficDoctor.Busy) { TrafficDoctor.Preempt = false; throw new ApiException(409, "the traffic monitor did not stop within 5 min"); }
                }
                TrafficDoctor.Preempt = false; TrafficDoctor.Owner = r;
            }
            var em = G.EM;
            float hours = math.clamp(r.Float("hours", 1), 0.25f, 6);
            TrafficDoctor.Hotspot h = null;
            var all = TrafficDoctor.Find();
            if (r.Bool("auto")) { h = TrafficDoctor.AutoCandidate(0, sample: false); if (h == null) throw new ApiException(404, "no local hotspot with a step left to try"); }
            else if (r.Has("hotspot")) h = all.FirstOrDefault(x => x.id == r.Str("hotspot")) ?? throw new ApiException(404, $"no hotspot {r.Str("hotspot")} right now (GET /traffic/hotspots)");
            else if (r.Has("segments")) { var ids = r.Get<string[]>("segments").Select(Ids.Parse).ToList(); h = all.FirstOrDefault(x => x.segs.Any(ids.Contains)) ?? TrafficDoctor.AdHoc(Positions.Of(ids[0]).xz); }
            else if (r.Has("node")) { var n = G.RequireEntity(r.Str("node"), "node"); h = all.FirstOrDefault(x => x.nodes.Contains(n)) ?? TrafficDoctor.AdHoc(Positions.Of(n).xz); }
            else
            {
                var p = new float2(r.RequireFloat("x"), r.RequireFloat("z"));
                h = all.Where(x => math.distance(x.center, p) < x.radius + 100).OrderByDescending(x => x.severity).FirstOrDefault() ?? TrafficDoctor.AdHoc(p);
            }
            if (!h.qualifies && !r.Bool("force"))
            {
                yield return new { ok = true, skipped = true, hotspot = h.id, h.impact, why = h.why, note = "left alone: not enough traffic or no real jam here (force=true to act anyway)", log = ctx.Log };
                yield break;
            }
            var plan = TrafficDoctor.Plan(h);
            var tried = r.Bool("force") ? new HashSet<string>() : TrafficDoctor.Tried(h.center);
            var only = r.Has("steps") ? new HashSet<string>(r.Get<string[]>("steps")) : null;
            // controls and trials are re-planned every time (a rolled-back choice is not repeated for 48 h); the rest once per 48 h
            var todo = plan.Where(s => s.ok && (s.name == "controls" || s.name == "trial" || !tried.Contains(s.name)) && (only == null || only.Contains(s.name))).ToList();
            if (r.Bool("dryRun") || todo.Count == 0)
            {
                yield return new { ok = true, dryRun = r.Bool("dryRun"), hotspot = TrafficDoctor.Describe(h), wouldTry = todo.Select(s => s.name + ": " + s.detail).ToList(), note = todo.Count == 0 ? "nothing left to try here" : null, roundabouts = TrafficDoctor.Roundabouts(), log = ctx.Log };
                yield break;
            }
            float rad = math.max(250, h.radius + 250);   // area-wide incl. the next junctions downstream: a shifted jam doesn't count as fixed
            int maxKept = math.clamp(r.Int("maxSteps", 3), 1, 6), kept = 0;
            var steps = new List<JObject>();
            Traffic.Measurement baseline = null, initial = null;
            ctx.Note($"hotspot {h.id} at ({h.center.x:0},{h.center.y:0}), severity {h.severity}: plan {string.Join(", ", todo.Select(s => s.name))}");
            foreach (var s in todo)
            {
                if (r.Bool("nested") && TrafficDoctor.Preempt) { ctx.Note("stopping: an explicit /traffic/fix is waiting"); break; }
                if (!(s.node == Entity.Null || G.Alive(s.node))) { steps.Add(TrafficDoctor.Record(h, s.name, s.detail, null, null, "failed", "the junction no longer exists")); continue; }
                yield return new WaitUntil(() => !AutoPilot.PauseHold, 900);
                if (baseline == null)
                {
                    ctx.Note($"measuring {hours} h before '{s.name}'");
                    yield return TrafficDoctor.MeasureClean(h.center, rad, hours, $"fix-{h.id}-before-{s.name}", ctx, m => baseline = m);
                    if (baseline == null) break;   // interrupted for an explicit fix
                    initial = initial ?? baseline;
                    if (baseline.vehiclesAvg < 30) { ctx.Note($"only {baseline.vehiclesAvg:0} vehicles around: too little traffic to judge a change now; try again at a busier time"); break; }
                }
                if (Traffic.Badness(baseline) <= Math.Max(0.15, 0.6 * Traffic.Badness(initial)) && kept > 0) { ctx.Note($"hotspot is fine now (badness {Traffic.Badness(baseline):0.000})"); break; }
                var so = new Sub.Outcome();
                yield return TrafficDoctor.Queue("/game/save", new { name = "Claude autosave traffic" }, ctx, so);
                yield return new WaitSeconds(3);
                var res = new TrafficDoctor.Applied();
                ctx.Note($"step {s.name}: {s.detail}");
                yield return TrafficDoctor.Apply(s, hours, rad, ctx, res);
                if (res.error != null)
                {
                    if (res.changed && res.undo != null) yield return res.undo();
                    steps.Add(TrafficDoctor.Record(h, s.name, s.detail, baseline, null, "failed", res.error));
                    if (res.changed) baseline = null;
                    continue;
                }
                if (!res.changed) { steps.Add(TrafficDoctor.Record(h, s.name, s.detail, baseline, null, "no change", res.what, res.changes)); baseline = null; continue; }
                // let traffic find its new routes, then measure
                yield return new WaitUntil(() => !AutoPilot.PauseHold, 900);
                yield return Traffic.Measure(h.center, 50, 0.2f, null, _ => { });
                Traffic.Measurement after = null;
                ctx.Note($"measuring {hours} h after '{s.name}'");
                yield return TrafficDoctor.MeasureClean(h.center, rad, hours, $"fix-{h.id}-after-{s.name}", ctx, m => after = m);
                if (after == null)
                {
                    // interrupted before it could be judged: undo rather than keep an unmeasured change
                    yield return res.undo();
                    steps.Add(TrafficDoctor.Record(h, s.name, s.detail, baseline, null, "rolled back", "interrupted by an explicit /traffic/fix before the after-measurement", res.changes));
                    break;
                }
                bool helped = res.verdict ?? TrafficDoctor.Helped(baseline, after);
                // a new jam just outside the measured area = the load only moved on
                var moved = TrafficDoctor.Find().Where(x => x.kind == "local" && x.severity >= TrafficDoctor.Severe && math.distance(x.center, h.center) < rad + 300
                    && !all.Any(y => math.distance(y.center, x.center) < 150 && y.severity >= 0.6 * x.severity)).ToList();
                if (helped && moved.Count > 0) { helped = false; ctx.Note($"{s.name}: a new jam appeared nearby at ({moved[0].center.x:0},{moved[0].center.y:0}), severity {moved[0].severity}: the load only moved"); }
                ctx.Note($"{s.name}: badness {Traffic.Badness(baseline):0.000} -> {Traffic.Badness(after):0.000}, throughput {baseline.throughputPerHour} -> {after.throughputPerHour}/h: {(helped ? "kept" : "rolling back")}");
                if (helped) { steps.Add(TrafficDoctor.Record(h, s.name, s.detail, baseline, after, "kept", res.what, res.changes)); baseline = after; kept++; if (kept >= maxKept) break; continue; }
                yield return res.undo();
                steps.Add(TrafficDoctor.Record(h, s.name, s.detail, baseline, after, "rolled back", res.what, res.changes));
                baseline = null;
            }
            var left = plan.Where(s => !s.ok && (s.name == "one-way-pair" || s.name == "bypass-road" || s.name == "highway-link" || s.name == "extra-ramp" || s.name == "recommend") && !string.IsNullOrEmpty(s.detail)).Select(s => s.name + ": " + s.detail).ToList();
            var rec = plan.FirstOrDefault(s => s.name == "recommend" && !string.IsNullOrEmpty(s.detail));
            if (rec != null && !tried.Contains("recommend")) steps.Add(TrafficDoctor.Record(h, "recommend", rec.detail, null, null, "recommendation"));
            yield return new
            {
                ok = true, hotspot = h.id, at = new { x = Math.Round(h.center.x), z = Math.Round(h.center.y) }, h.severity,
                kept, steps, recommendations = kept == 0 || h.kind == "highway-approach" ? left : null, approach = TrafficDoctor.DescribeApproach(h.approach), roundabouts = TrafficDoctor.Roundabouts(), log = ctx.Log,
            };
        }
    }
}
