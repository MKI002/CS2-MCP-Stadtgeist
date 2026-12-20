using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Actions;
using ClaudeCity.Core;
using ClaudeCity.Director;
using ClaudeCity.Input;
using Game.Prefabs;
using Game.Routes;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Coverage
{
    /// <summary>Change an existing line's route like a player: drag a leg onto a new stop, right-click a stop to drop it.</summary>
    public sealed class LineEditActions
    {
        static List<Entity> StopsOf(Entity line) =>
            G.EM.GetBuffer<RouteWaypoint>(line).ToNativeArray(Unity.Collections.Allocator.Temp).ToArray()
                .Select(w => G.EM.HasComponent<Connected>(w.m_Waypoint) ? G.EM.GetComponentData<Connected>(w.m_Waypoint).m_Connected : Entity.Null).ToList();

        [Api("POST /transit/line/edit", "Edit an existing line's route with the Route Tool: addStop inserts a stop into the leg that starts at 'after' (drags that leg onto the new stop), removeStop drops a stop from the line (right-click). Returns the stops in order.",
            Exclusive = true, Args = "id (line); addStop (stop id) + after (stop id already on the line); or removeStop (stop id)")]
        IEnumerator Edit(ApiRequest r, JobContext ctx)
        {
            var em = G.EM;
            var line = G.RequireEntity(r.Require("id"), "line");
            if (!em.HasComponent<TransportLine>(line) || !G.Alive(line)) throw new ApiException(400, "not a (live) transport line; ids from GET /transit/lines");
            for (int w = 0; w < 30 && StopsOf(line).Any(x => x == Entity.Null); w++) yield return new WaitFrames(2);   // a fresh line connects its waypoints a few frames later
            var stops = StopsOf(line);
            int before = stops.Count;
            var prefab = G.Prefabs.GetPrefab<RoutePrefab>(G.PrefabOf(line));
            var hidden = TransitActions.HideLines(line);
            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            yield return Driver.SelectPrefab(prefab, ctx);
            var tool = G.Sys<RouteToolSystem>();
            yield return new WaitFrames(4);
            string err = null;
            if (r.Has("removeStop"))
            {
                var stop = G.RequireEntity(r.Str("removeStop"), "stop");
                if (!stops.Contains(stop)) err = $"that stop is not on this line; its stops in order: {string.Join(", ", stops.Select(Ids.Of))}";
                else
                {
                    if (dir != null && dir.AutoFollow) dir.SetFollowTarget(Positions.Of(stop), 60, pitch: 55);
                    yield return Driver.Glide(Positions.Of(stop), speedMps: 350, ground: false);
                    // right-click removes only when the cursor is on the line's own waypoint marker at that stop
                    var rs = G.Sys<ToolRaycastSystem>();
                    var c = Positions.Of(stop);
                    bool onLine = false;
                    var offs = new List<float2>();
                    for (float dx = -4; dx <= 4; dx += 0.5f) for (float dz = -4; dz <= 4; dz += 0.5f) offs.Add(new float2(dx, dz));
                    foreach (var o in offs.OrderBy(o => math.length(o)))
                    {
                        VirtualInput.MoveTo(c + new float3(o.x, 0, o.y));
                        yield return new WaitFrames(2);
                        if (rs.GetRaycastResult(out var res) && res.m_Owner == line) { onLine = true; yield return new WaitFrames(2); break; }
                    }
                    if (!onLine) ctx.Note("could not find the line's waypoint marker at the stop; right-clicking the stop itself");
                    VirtualInput.Down(Btn.Secondary);
                    yield return new WaitFrames(4);
                    VirtualInput.Up(Btn.Secondary);
                    yield return new WaitFrames(10);
                }
            }
            else
            {
                var add = G.RequireEntity(r.Require("addStop"), "stop");
                var after = G.RequireEntity(r.Require("after"), "stop");
                int k = stops.IndexOf(after);
                if (k < 0) err = $"'after' is not a stop of this line; its stops in order: {string.Join(", ", stops.Select(Ids.Of))}";
                else
                {
                    var seg = em.GetBuffer<RouteSegment>(line)[k].m_Segment;
                    var curves = em.GetBuffer<CurveElement>(seg);
                    var mid = Colossal.Mathematics.MathUtils.Position(curves[curves.Length / 2].m_Curve, 0.5f);
                    if (dir != null && dir.AutoFollow) dir.SetFollowTarget((mid + Positions.Of(add)) / 2, math.distance(mid.xz, Positions.Of(add).xz) + 60, pitch: 55);
                    yield return Driver.Glide(mid, speedMps: 350, ground: false);
                    yield return new WaitFrames(3);
                    VirtualInput.Down(Btn.Apply);   // grab the leg
                    yield return new WaitFrames(4);
                    yield return Driver.Glide(Positions.Of(add), speedMps: 120, ground: false);
                    yield return TransitActions.AimAtStop(add);
                    yield return new WaitUntil(() => TransitActions.PathfindDone(tool), 6f);
                    yield return new WaitFrames(4);
                    VirtualInput.Up(Btn.Apply);     // drop it on the new stop
                    yield return new WaitFrames(10);
                }
            }
            for (int i = 0; i < 3 && VirtualInput.CancelAllowed; i++) yield return Driver.Click(Btn.Cancel);
            yield return Driver.End();
            TransitActions.ShowLines(hidden);
            if (err != null) throw new ApiException(400, err);
            yield return new WaitFrames(10);
            var now = StopsOf(line);
            bool changed = r.Has("removeStop") ? now.Count < before : now.Count > before;
            if (!changed) throw new ApiException(422, r.Has("removeStop") ? "the Route Tool did not remove the stop" : "the Route Tool did not take the new stop (it must be reachable from both neighbouring stops in the travel direction)");
            yield return new { ok = true, line = Ids.Of(line), stops = now.Select(Ids.Of).ToList() };
        }
    }
}
