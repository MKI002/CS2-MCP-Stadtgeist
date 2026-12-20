using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Director;
using ClaudeCity.Input;
using ClaudeCity.Query;
using Game.Prefabs;
using Game.Routes;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    public sealed class TransitActions
    {
        [Api("POST /transit/line", "Create a public transport line with the real Route Tool: clicks each stop in order, then the first again to close the loop. Stops must already exist (place them with /build/place using a stop prefab next to the road). Buses use stops on both sides of a road for both directions.",
            Exclusive = true, Args = "prefab (e.g. 'Bus Line', 'Tram Line', 'Train Line', 'Subway Line'); stops [ids] or points [{x,z}] at the stops; via [{after: stop id, x, z}] (waypoints, e.g. on a turnaround loop); skipUnreachable (default true: stops the tool can't reach in order are skipped and listed); name; color (#RRGGBB)")]
        IEnumerator Line(ApiRequest r, JobContext ctx)
        {
            var prefab = G.FindPrefab<RoutePrefab>(r.Str("prefab", "Bus Line"));
            var stopsE = new List<Entity>();
            var lineType = G.EM.HasComponent<TransportLineData>(G.EntityOf(prefab)) ? G.EM.GetComponentData<TransportLineData>(G.EntityOf(prefab)).m_TransportType : TransportType.None;
            if (r.Has("stops"))
                foreach (var id in r.Get<string[]>("stops"))
                {
                    if (id.Equals("outside", StringComparison.OrdinalIgnoreCase))
                    {
                        // nearest outside connection of this transport type (plane / ship / train to other cities)
                        var near = stopsE.Count > 0 ? Positions.Of(stopsE[0]) : float3.zero;
                        var oc = OutsideStops(lineType).OrderBy(e => math.distance(Positions.Of(e).xz, near.xz)).FirstOrDefault();
                        if (oc == Entity.Null) throw new ApiException(422, $"the map has no outside connection for {lineType} (GET /transit/outside)");
                        stopsE.Add(oc);
                    }
                    else stopsE.Add(G.RequireEntity(id, "stop"));
                }
            // a single airport / harbour / station means "to the outside world"
            if (stopsE.Count == 1 && (lineType == TransportType.Airplane || lineType == TransportType.Ship || lineType == TransportType.Train))
            {
                var p0 = Positions.Of(stopsE[0]);
                var oc = OutsideStops(lineType).OrderBy(e => math.distance(Positions.Of(e).xz, p0.xz)).FirstOrDefault();
                if (oc != Entity.Null) { stopsE.Add(oc); ctx.Note($"added the nearest outside connection {G.NameOfPrefabOf(oc)} {Ids.Of(oc)} as the other end"); }
            }
            if (r.Has("points")) foreach (var p in Args.Points(r)) stopsE.Add(NearestStop(p, prefab) is Entity se && se != Entity.Null ? se : throw new ApiException(422, $"no {prefab.name.Replace(" Line", "")} stop within 20 m of ({p.x:0},{p.z:0}); place one first"));
            if (stopsE.Count < 2) throw new ApiException(400, "need at least 2 stops");
            var spots = stopsE.Select(Positions.Of).ToList();
            var before = new HashSet<Entity>(AllRoutes());

            // other lines' markers sit on the same kerbs and win the hover (clicking one would edit that line), so hide
            // them while drawing, like the Transportation Overview's eye toggle; restored afterwards
            var hidden = HideLines(Entity.Null);
            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(Args.Center(spots), Args.Radius(spots) + 80, pitch: 55);
            yield return Driver.SelectPrefab(prefab, ctx);
            yield return new WaitFrames(4);
            Exception fail = null;
            var seq = spots.Concat(new[] { spots[0] }).ToList();
            var seqE = stopsE.Concat(new[] { stopsE[0] }).ToList();
            var tool = G.Sys<RouteToolSystem>();
            // metro stops are underground: draw the line in underground view like a player does
            bool under = G.EM.HasComponent<TransportLineData>(G.EntityOf(prefab)) && G.EM.GetComponentData<TransportLineData>(G.EntityOf(prefab)).m_TransportType == TransportType.Subway;
            // (only after the first stop: the very first click needs the station's surface object, later clicks snap via the tracks)
            var skipped = new List<object>();
            var via = (r.Get<Newtonsoft.Json.Linq.JArray>("via") ?? new Newtonsoft.Json.Linq.JArray())
                .Select(v => (after: G.RequireEntity((string)v["after"], "via.after stop"), p: G.Ground((float)v["x"], (float)v["z"]))).ToList();
            for (int i = 0; i < seq.Count && fail == null; i++)
            {
                yield return Driver.Glide(seq[i], speedMps: 350, ground: false);
                // a straight-down ray at the stop's position usually hits the road, and the Route Tool only takes a
                // stop when the ray hits the stop's own (thin) mesh: sweep the stop's bounds until it does
                if (under && i == 1) { tool.underground = true; yield return new WaitFrames(4); }
                // the tool doesn't move its hover point while it is still pathfinding the last leg: wait for that first
                if (i > 0) yield return new WaitUntil(() => PathfindDone(tool), 8f);
                // underground view didn't find the stop: try the surface view as well
                
                yield return AimAtStop(seqE[i]);
                if (HoverEntity(tool) != seqE[i]) { yield return new WaitFrames(20); yield return AimAtStop(seqE[i]); }   // one more try once things settled
                if (HoverEntity(tool) != seqE[i] && under) { tool.underground = !tool.underground; yield return new WaitFrames(4); yield return AimAtStop(seqE[i]); if (HoverEntity(tool) != seqE[i]) tool.underground = !tool.underground; }
                if (HoverEntity(tool) != seqE[i] && i > 0 && i < seq.Count - 1 && r.Bool("skipUnreachable", true))
                {
                    // keep building the rest of the line; report the stop
                    skipped.Add(new { stop = Ids.Of(seqE[i]), at = new { x = (int)seq[i].x, z = (int)seq[i].z }, snapsTo = Ids.Of(HoverEntity(tool)) });
                    continue;
                }
                if (HoverEntity(tool) != seqE[i])
                {
                    var got = HoverEntity(tool);
                    bool uTurn = i > 0 && math.distance(seq[i].xz, seq[i - 1].xz) < 60f && got == seqE[i - 1];
                    if (uTurn && prefab.name.Contains("Tram"))
                    {
                        fail = new ApiException(422, $"the tram has to turn around between stop {Ids.Of(seqE[i - 1])} and {Ids.Of(seqE[i])} (opposite kerbs, {math.distance(seq[i].xz, seq[i - 1].xz):0} m apart), and trams can't U-turn: add a track loop around a block at that end (Double Tram Track via /build/net/replace on the block's roads) or end the line at a terminus (TramStationTerminus01)");
                        break;
                    }
                    fail = new ApiException(422, $"could not point the Route Tool at stop {Ids.Of(seqE[i])} ({seq[i].x:0},{seq[i].z:0}): it snaps to {(got == Entity.Null ? "nothing" : G.NameOfPrefabOf(got) + " " + Ids.Of(got))} instead. Usually the stop can't be reached from the previous stop in its travel direction (wrong kerb for the direction, or a one-way road)");
                    break;
                }
                string what = i == seq.Count - 1 ? "complete the line" : $"add stop {i + 1}";
                // the Route Tool silently ignores a click until it has pathfound the leg to the cursor, so wait for that
                // and check the click was taken (the control point list grows, or the line is finished)
                bool taken = false;
                for (int attempt = 0; attempt < 4 && !taken && fail == null; attempt++)
                {
                    if (i > 0) { var pw = new WaitUntil(() => PathfindDone(tool), 6f); yield return pw; }
                    int n = ControlPointCount(tool);
                    yield return Driver.ClickCheckedSafe(ctx, what, e => fail = e);
                    yield return new WaitFrames(4);
                    taken = ControlPointCount(tool) > n || (i == seq.Count - 1 && AllRoutes().Any(e => !before.Contains(e) && !G.EM.HasComponent<Temp>(e)));
                }
                // waypoints after this stop (e.g. a turnaround loop): click on the road/track there
                if (taken && fail == null && i < seq.Count - 1)
                    foreach (var v in via.Where(v => v.after == seqE[i]))
                    {
                        bool tookIt = false;
                        foreach (var q in WaypointSpots(v.p))
                        {
                            yield return Driver.Glide(q, speedMps: 350, ground: false);
                            yield return new WaitUntil(() => PathfindDone(tool), 6f);
                            int n0 = ControlPointCount(tool);
                            Exception wfail = null;
                            yield return Driver.ClickCheckedSafe(ctx, $"add waypoint at ({q.x:0},{q.z:0})", e => wfail = e);
                            yield return new WaitFrames(4);
                            if (wfail == null && ControlPointCount(tool) > n0) { tookIt = true; break; }
                        }
                        if (!tookIt) fail = new ApiException(422, $"the Route Tool did not take a waypoint near ({v.p.x:0},{v.p.z:0}) (it must be on a road/track this line can use, reachable from the previous stop)");
                    }
                if (!taken && fail == null)
                    fail = new ApiException(422, $"[{Hover(tool)}] the Route Tool did not accept {what} at ({seq[i].x:0},{seq[i].z:0}): {(i == 0 ? "no stop there" : "no path from the previous stop (one-way road, wrong side of the road for the travel direction, or the stop is not connected)")}");
            }
            if (fail != null) { for (int k = 0; k < 2 && VirtualInput.CancelAllowed; k++) yield return Driver.Click(Btn.Secondary); }
            tool.underground = false;
            yield return Driver.End();
            ShowLines(hidden);
            if (fail != null) { var ae = fail as ApiException; throw new ApiException(ae?.Status ?? 500, fail.Message + " (tip: stops must be reachable in order; for buses check the stop is on the right side of the road for the travel direction)", ae?.Details); }
            yield return new WaitFrames(6);
            var line = AllRoutes().FirstOrDefault(e => !before.Contains(e) && !G.EM.HasComponent<Temp>(e));
            if (line != Entity.Null)
            {
                if (r.Has("name")) G.Sys<Game.UI.NameSystem>().SetCustomName(line, r.Str("name"));
                if (r.Has("color") && UnityEngine.ColorUtility.TryParseHtmlString(r.Str("color").StartsWith("#") ? r.Str("color") : "#" + r.Str("color"), out var col))
                    G.EM.SetComponentData(line, new Game.Routes.Color(col));
            }
            if (line != Entity.Null)
            {
                for (int w = 0; w < 30 && LineStops(line).Any(x => x == Entity.Null); w++) yield return new WaitFrames(2);
                var got = LineStops(line).Where(x => x != Entity.Null).ToList();   // waypoints have no stop
                var skippedIds = new HashSet<string>(skipped.Select(x => (string)x.GetType().GetProperty("stop").GetValue(x)));
                var wanted = stopsE.Where(x => !skippedIds.Contains(Ids.Of(x))).ToList();
                // a station's other platform counts: the game picks the platform for the travel direction itself
                Entity OwnerOf(Entity x) => G.EM.HasComponent<Game.Common.Owner>(x) ? G.EM.GetComponentData<Game.Common.Owner>(x).m_Owner : x;
                var servedStations = new HashSet<Entity>(got.Select(OwnerOf));
                var missing = wanted.Where(x => !got.Contains(x) && !(OwnerOf(x) != x && servedStations.Contains(OwnerOf(x)))).ToList();
                foreach (var x in wanted.Where(x => !got.Contains(x) && !missing.Contains(x))) ctx.Note($"stop {Ids.Of(x)}: the game used the station's other platform");
                if (missing.Count > 0)
                {
                    var extra = got.Where(x => !stopsE.Contains(x)).ToList();
                    G.Sys<Game.EndFrameBarrier>().CreateCommandBuffer().AddComponent<Game.Common.Deleted>(line);
                    throw new ApiException(422, $"the game built the line with different stops than requested, so it was removed again: missing {string.Join(", ", missing.Select(Ids.Of))}{(extra.Count > 0 ? "; used instead " + string.Join(", ", extra.Select(Ids.Of)) : "")}. Check those stops are reachable in order in their travel direction.");
                }
            }
            if (line == Entity.Null) throw new ApiException(500, $"all {spots.Count} stops were clicked but the game created no line (check GET /transit/lines and the stops' road side)");
            if (skipped.Count * 2 >= stopsE.Count)
            {
                if (line != Entity.Null) G.Sys<Game.EndFrameBarrier>().CreateCommandBuffer().AddComponent<Game.Common.Deleted>(line);
                throw new ApiException(422, $"{skipped.Count} of {stopsE.Count} stops couldn't be reached, so the line was not kept", skipped);
            }
            if (skipped.Count > 0) ctx.Note($"warning: skipped {skipped.Count} stop(s) the Route Tool couldn't reach in order");
            yield return new { ok = true, line = Ids.Of(line), stops = spots.Count - skipped.Count, skipped, log = ctx.Log };
        }

        static readonly System.Reflection.MethodInfo s_PathDone = typeof(RouteToolSystem).GetMethod("GetPathfindCompleted", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        static readonly System.Reflection.FieldInfo s_Points = typeof(RouteToolSystem).GetField("m_ControlPoints", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        internal static bool PathfindDone(RouteToolSystem t) { try { return (bool)s_PathDone.Invoke(t, null); } catch { return true; } }
        internal static int ControlPointCount(RouteToolSystem t) { try { return ((Unity.Collections.NativeList<ControlPoint>)s_Points.GetValue(t)).Length; } catch { return -1; } }

        static string Hover(RouteToolSystem t)
        {
            try { var l = (Unity.Collections.NativeList<ControlPoint>)s_Points.GetValue(t); if (l.Length == 0) return "no hover point"; var c = l[l.Length - 1]; return $"hover {G.NameOfPrefabOf(c.m_OriginalEntity) ?? "nothing"} at ({c.m_Position.x:0},{c.m_Position.y:0},{c.m_Position.z:0}), raycast hit ({c.m_HitPosition.x:0},{c.m_HitPosition.y:0},{c.m_HitPosition.z:0}), state {typeof(RouteToolSystem).GetField("m_State", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(t)}, points {l.Length}"; }
            catch (Exception e) { return e.Message; }
        }

        internal static Entity HoverEntity(RouteToolSystem t)
        {
            try { var l = (Unity.Collections.NativeList<ControlPoint>)s_Points.GetValue(t); return l.Length == 0 ? Entity.Null : l[l.Length - 1].m_OriginalEntity; }
            catch { return Entity.Null; }
        }

        internal static IEnumerator AimAtStop(Entity stop)
        {
            var em = G.EM;
            var tr = em.GetComponentData<Game.Objects.Transform>(stop);
            var rs = G.Sys<ToolRaycastSystem>();
            // what counts is where the tool's own control point snapped (a ray on the stop can still snap to the stop
            // across the road), so check that, not just the raycast
            var tool = G.Sys<RouteToolSystem>();
            bool OnStop() => HoverEntity(tool) == stop;
            yield return new WaitFrames(2);
            if (OnStop()) yield break;
            // best aim: the vehicle lane the stop itself is attached to (RouteLane), on the stop's own side of the road
            if (em.HasComponent<RouteLane>(stop))
            {
                var rl = em.GetComponentData<RouteLane>(stop);
                foreach (var (lane, cp) in new[] { (rl.m_EndLane, rl.m_EndCurvePos), (rl.m_StartLane, rl.m_StartCurvePos) })
                {
                    if (lane == Entity.Null || !em.HasComponent<Game.Net.Curve>(lane)) continue;
                    var lc = em.GetComponentData<Game.Net.Curve>(lane);
                    foreach (float dt in new[] { 0f, -0.05f, 0.05f, -0.1f, 0.1f })
                    {
                        var q = Colossal.Mathematics.MathUtils.Position(lc.m_Bezier, math.clamp(cp + dt, 0, 1));
                        VirtualInput.MoveTo(q);
                        yield return new WaitFrames(2);
                        if (OnStop()) { yield return new WaitFrames(2); yield break; }
                    }
                }
            }
            // the clickable part is the stop's boarding spot on the road beside it, not the thin sign: spiral outward
            var offs = new List<float2>();
            for (float dx = -4; dx <= 4; dx += 0.5f) for (float dz = -4; dz <= 4; dz += 0.5f) offs.Add(new float2(dx, dz));
            foreach (var o in offs.OrderBy(o => math.length(o)))
            {
                VirtualInput.MoveTo(tr.m_Position + new float3(o.x, 0, o.y));
                yield return new WaitFrames(2);
                if (OnStop()) { yield return new WaitFrames(2); yield break; }
            }
            // tram (and other in-road) stops board from the tracks in the middle of the road, metres away from the sign:
            // walk from the sign towards the road's centre line, a little to each side
            var seg = Scan.Nets(tr.m_Position.xz, 30).Where(e => em.HasComponent<Game.Net.Road>(e) && em.HasComponent<Game.Net.Curve>(e))
                .OrderBy(e => Colossal.Mathematics.MathUtils.Distance(em.GetComponentData<Game.Net.Curve>(e).m_Bezier.xz, tr.m_Position.xz, out _)).FirstOrDefault();
            if (seg != Entity.Null)
            {
                var bz = em.GetComponentData<Game.Net.Curve>(seg).m_Bezier;
                Colossal.Mathematics.MathUtils.Distance(bz.xz, tr.m_Position.xz, out float t);
                var centre = Colossal.Mathematics.MathUtils.Position(bz, t);
                var toward = math.normalizesafe(centre.xz - tr.m_Position.xz);
                var along = new float2(-toward.y, toward.x);
                float span = math.distance(centre.xz, tr.m_Position.xz) + 2f;
                for (float d = 4; d <= span; d += 1f)
                    foreach (float a2 in new[] { 0f, 2f, -2f, 4f, -4f })
                    {
                        var q = tr.m_Position.xz + toward * d + along * a2;
                        VirtualInput.MoveTo(new float3(q.x, tr.m_Position.y, q.y));
                        yield return new WaitFrames(2);
                        if (OnStop()) { yield return new WaitFrames(2); yield break; }
                    }
            }
            VirtualInput.MoveTo(tr.m_Position);
            yield return new WaitFrames(3);
        }

        // lines hidden by an action that never finished (cancelled / timed out): shown again by the next line action
        static readonly List<Entity> s_StillHidden = new List<Entity>();

        internal static List<Entity> HideLines(Entity except)
        {
            ShowLines(new List<Entity>(s_StillHidden));
            var hid = AllRoutes().Where(e => e != except && !G.EM.HasComponent<Temp>(e) && !G.EM.HasComponent<HiddenRoute>(e)).ToList();
            foreach (var e in hid) G.EM.AddComponent<HiddenRoute>(e);
            s_StillHidden.AddRange(hid);
            return hid;
        }
        internal static void ShowLines(List<Entity> hid) { foreach (var e in hid) { if (G.Alive(e)) G.EM.RemoveComponent<HiddenRoute>(e); s_StillHidden.Remove(e); } }

        /// <summary>Points to click for a waypoint near 'p': the middle part of the nearest road/track segment (junction ends refuse waypoints).</summary>
        static List<float3> WaypointSpots(float3 p)
        {
            var em = G.EM; var res = new List<float3>();
            var seg = Scan.Nets(p.xz, 40).Where(e => em.HasComponent<Game.Net.Edge>(e) && em.HasComponent<Game.Net.Curve>(e) && (em.HasComponent<Game.Net.Road>(e) || em.HasComponent<Game.Net.TrackLane>(e) || Scan.NetLayer(G.PrefabOf(e)).Contains("track")))
                .OrderBy(e => Colossal.Mathematics.MathUtils.Distance(em.GetComponentData<Game.Net.Curve>(e).m_Bezier.xz, p.xz, out _)).FirstOrDefault();
            if (seg == Entity.Null) { res.Add(p); return res; }
            var bz = em.GetComponentData<Game.Net.Curve>(seg).m_Bezier;
            Colossal.Mathematics.MathUtils.Distance(bz.xz, p.xz, out float t0);
            foreach (float t in new[] { math.clamp(t0, 0.3f, 0.7f), 0.5f, 0.35f, 0.65f })
                res.Add(Colossal.Mathematics.MathUtils.Position(bz, t));
            return res;
        }

        /// <summary>Stops of outside connections (other cities by plane, ship, train, bus) for a transport type.</summary>
        internal static List<Entity> OutsideStops(TransportType type)
        {
            var em = G.EM;
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Routes.TransportStop>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Game.Common.Deleted>(), ComponentType.Exclude<Temp>());
            using (var a = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                return a.ToArray().Where(e =>
                {
                    var pf = G.PrefabOf(e);
                    if (!em.HasComponent<TransportStopData>(pf) || (type != TransportType.None && em.GetComponentData<TransportStopData>(pf).m_TransportType != type)) return false;
                    for (var x = e; x != Entity.Null; x = em.HasComponent<Game.Common.Owner>(x) ? em.GetComponentData<Game.Common.Owner>(x).m_Owner : Entity.Null)
                        if (em.HasComponent<Game.Objects.OutsideConnection>(x)) return true;
                    return false;
                }).ToList();
        }

        [Api("GET /transit/outside", "Outside connections (roads, rail, sea and air links to other cities) and their transport stops: use a stop id (or the word 'outside') in /transit/line stops for plane / ship / train lines to other cities.", Args = "type (optional: Airplane, Ship, Train, Bus...)")]
        object Outside(ApiRequest r)
        {
            G.RequireCity();
            var em = G.EM;
            TransportType t = TransportType.None;
            if (r.Has("type") && !Enum.TryParse(r.Str("type"), true, out t)) throw new ApiException(400, "unknown type");
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Objects.OutsideConnection>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Game.Common.Deleted>());
            List<object> conns;
            using (var a = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                conns = a.ToArray().Select(e => { var p = Positions.Of(e); var d = em.HasComponent<OutsideConnectionData>(G.PrefabOf(e)) ? em.GetComponentData<OutsideConnectionData>(G.PrefabOf(e)).m_Type.ToString() : "?"; return (object)new { id = Ids.Of(e), prefab = G.NameOfPrefabOf(e), type = d, x = (int)p.x, z = (int)p.z }; }).ToList();
            var stops = OutsideStops(t).Select(e => { var p = Positions.Of(e); return new { id = Ids.Of(e), prefab = G.NameOfPrefabOf(e), type = em.GetComponentData<TransportStopData>(G.PrefabOf(e)).m_TransportType.ToString(), x = (int)p.x, z = (int)p.z }; }).ToList();
            return new { connections = conns, stops };
        }

        internal static List<Entity> LineStops(Entity line) =>
            G.EM.GetBuffer<RouteWaypoint>(line).ToNativeArray(Unity.Collections.Allocator.Temp).ToArray()
                .Select(w => G.EM.HasComponent<Connected>(w.m_Waypoint) ? G.EM.GetComponentData<Connected>(w.m_Waypoint).m_Connected : Entity.Null).ToList();

        static Entity NearestStop(float3 p, RoutePrefab line)
        {
            var em = G.EM;
            var tt = em.GetComponentData<TransportLineData>(G.EntityOf(line)).m_TransportType;
            return Scan.Objects(p.xz, 20).Where(e => em.HasComponent<Game.Routes.TransportStop>(e) && em.HasComponent<TransportStopData>(G.PrefabOf(e)) && em.GetComponentData<TransportStopData>(G.PrefabOf(e)).m_TransportType == tt)
                .OrderBy(e => math.distance(Positions.Of(e).xz, p.xz)).FirstOrDefault();
        }

        internal static IEnumerable<Entity> AllRoutes()
        {
            var q = G.EM.CreateEntityQuery(ComponentType.ReadOnly<Game.Routes.Route>(), ComponentType.ReadOnly<TransportLine>());
            using (var a = q.ToEntityArray(Unity.Collections.Allocator.Temp)) foreach (var e in a) yield return e;
        }
    }
}
