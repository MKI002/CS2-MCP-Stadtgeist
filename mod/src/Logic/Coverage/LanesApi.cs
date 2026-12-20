using System.Collections;
using System.Linq;
using ClaudeCity.Actions;
using ClaudeCity.Input;
using ClaudeCity.Core;
using Unity.Entities;

namespace ClaudeCity.Coverage
{
    public sealed class LanesApi
    {
        [Api("POST /net/strip-tracks", "Remove tram tracks that were added onto road segments (the road keeps its lanes), e.g. leftovers that show 'Track Not Connected'.", Args = "segments [ids]")]
        object Strip(ApiRequest r)
        {
            var em = G.EM; var done = new System.Collections.Generic.List<string>();
            const Game.Prefabs.CompositionFlags.Side tracks = Game.Prefabs.CompositionFlags.Side.PrimaryTrack | Game.Prefabs.CompositionFlags.Side.SecondaryTrack | Game.Prefabs.CompositionFlags.Side.TertiaryTrack | Game.Prefabs.CompositionFlags.Side.QuaternaryTrack;
            foreach (var id in r.Get<string[]>("segments") ?? new string[0])
            {
                var e = G.RequireEntity(id, "segment");
                if (!em.HasComponent<Game.Net.Upgraded>(e)) continue;
                var u = em.GetComponentData<Game.Net.Upgraded>(e);
                if (((u.m_Flags.m_Left | u.m_Flags.m_Right) & tracks) == 0) continue;
                u.m_Flags.m_Left &= ~tracks; u.m_Flags.m_Right &= ~tracks;
                if (u.m_Flags == default) em.RemoveComponent<Game.Net.Upgraded>(e); else em.SetComponentData(e, u);
                // let the game rebuild the segment (and its end nodes) like after a tool change
                em.AddComponent<Game.Common.Updated>(e);
                var edge = em.GetComponentData<Game.Net.Edge>(e);
                em.AddComponent<Game.Common.Updated>(edge.m_Start); em.AddComponent<Game.Common.Updated>(edge.m_End);
                done.Add(id);
            }
            return new { ok = true, stripped = done };
        }

        [Api("POST /net/remove-tracks", "Take tram tracks off road segments again with the Net Tool's Replace mode (right-click with the track selected), like a player removing the tracks.", Exclusive = true, Args = "segments [ids]; prefab (default 'Double Tram Track')")]
        IEnumerator RemoveTracks(ApiRequest r, JobContext ctx)
        {
            var em = G.EM;
            var prefab = G.FindPrefab<Game.Prefabs.NetPrefab>(r.Str("prefab", "Double Tram Track"));
            var segs = (r.Get<string[]>("segments") ?? new string[0]).Select(id => G.RequireEntity(id, "segment")).ToList();
            yield return Driver.Begin();
            yield return Driver.SelectPrefab(prefab, ctx);
            var tool = G.Sys<Game.Tools.NetToolSystem>();
            tool.mode = Game.Tools.NetToolSystem.Mode.Replace;
            yield return new WaitFrames(4);
            var res = new System.Collections.Generic.List<object>();
            foreach (var e in segs)
            {
                var mid = Colossal.Mathematics.MathUtils.Position(em.GetComponentData<Game.Net.Curve>(e).m_Bezier, 0.5f);
                yield return Driver.Glide(mid);
                yield return new WaitFrames(3);
                bool can = VirtualInput.SecondaryAllowed;
                if (can) yield return Driver.Click(Btn.Secondary);
                yield return new WaitFrames(8);
                res.Add(new { segment = Ids.Of(e), clicked = can });
            }
            yield return Driver.End();
            yield return new WaitFrames(10);
            yield return new { ok = true, segments = res, lanes = segs.Where(G.Alive).Select(e => Lanes(new ApiRequest("GET", "/net/lanes", "id=" + Ids.Of(e), null))).ToList() };
        }

        [Api("GET /net/lanes", "What a road/track segment carries, from its lanes: car lanes, tram/train/subway tracks, bus lanes, bike lanes, sidewalks, parking. Use to check that tram tracks were really added to a road.", Args = "id (segment)")]
        object Lanes(ApiRequest r)
        {
            var em = G.EM;
            var e = G.RequireEntity(r.Require("id"), "segment");
            if (!em.HasBuffer<Game.Net.SubLane>(e)) throw new ApiException(400, "not a segment with lanes");
            var lanes = em.GetBuffer<Game.Net.SubLane>(e).ToNativeArray(Unity.Collections.Allocator.Temp).ToArray().Select(s => s.m_SubLane).ToList();
            int Count<T>() where T : struct, IComponentData => lanes.Count(l => em.HasComponent<T>(l));
            var tracks = lanes.Where(l => em.HasComponent<Game.Net.TrackLane>(l)).Select(l => em.GetComponentData<Game.Prefabs.TrackLaneData>(G.PrefabOf(l)).m_TrackTypes.ToString()).GroupBy(t => t).ToDictionary(g => g.Key, g => g.Count());
            var up = em.HasComponent<Game.Net.Upgraded>(e) ? em.GetComponentData<Game.Net.Upgraded>(e).m_Flags : default;
            return new { id = Ids.Of(e), prefab = G.NameOfPrefabOf(e), upgrades = new { general = up.m_General.ToString(), left = up.m_Left.ToString(), right = up.m_Right.ToString() }, carLanes = Count<Game.Net.CarLane>(), tracks, pedestrian = Count<Game.Net.PedestrianLane>(), parking = Count<Game.Net.ParkingLane>(), total = lanes.Count };
        }
    }
}
