using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Actions;
using ClaudeCity.Core;
using ClaudeCity.Query;
using Game.Net;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Coverage
{
    /// <summary>
    /// A station on an existing (raised) track: like a player, take out a straight stretch of the track, put the station
    /// there along it, then join the track's two loose ends to the station's own track ends.
    /// </summary>
    public sealed class StationOnTrack
    {
        [Api("POST /build/transit/station-on-track", "Put a transit station (e.g. SubwayStationElevated01) onto an existing track: picks the straight track piece nearest 'at' (or 'track'), removes it, places the station aligned with it, and joins both loose track ends to the station's track ends. Clears only zoned buildings in the way when allowDemolish=true. Reports road access.",
            Exclusive = true, Args = "prefab; at {x,z} or track (segment id); searchRadius (default 150); allowDemolish (zoned buildings only); dryRun")]
        IEnumerator Build(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            var em = G.EM;
            var prefab = G.FindPrefab<BuildingPrefab>(r.Require("prefab"));
            var pe = G.EntityOf(prefab);
            float len = SiteFinder.FootprintOf(pe) is float2 fp ? math.max(fp.x, fp.y) : 80f;
            string kind = prefab.name.IndexOf("Subway", StringComparison.OrdinalIgnoreCase) >= 0 ? "subway" : prefab.name.IndexOf("Tram", StringComparison.OrdinalIgnoreCase) >= 0 ? "tram" : "train";
            Entity track;
            if (r.Has("track")) track = G.RequireEntity(r.Str("track"), "track segment");
            else
            {
                var at = Args.Point(r, "at").xz;
                // a straight piece long enough to take the station, nearest first
                track = Scan.Nets(at, r.Float("searchRadius", 150)).Where(e => em.HasComponent<Edge>(e) && Scan.NetLayer(G.PrefabOf(e)).Contains(kind) && !em.HasComponent<Game.Common.Owner>(e))
                    .Where(e => { var b = em.GetComponentData<Curve>(e); return b.m_Length >= len * 0.6f && math.distance(b.m_Bezier.a.xz, b.m_Bezier.d.xz) > b.m_Length * 0.98f; })
                    .OrderBy(e => Scan.DistanceToCurve(e, at)).FirstOrDefault();
                if (track == Entity.Null) throw new ApiException(422, $"no straight {kind} track piece of at least {len * 0.6f:0} m within {r.Float("searchRadius", 150):0} m: join two short pieces or give 'track'");
            }
            var tp = G.PrefabOf(track); string trackPrefab = G.PrefabName(tp);
            var bz = em.GetComponentData<Curve>(track).m_Bezier; var ed = em.GetComponentData<Edge>(track);
            float3 mid = Colossal.Mathematics.MathUtils.Position(bz, 0.5f);
            // the station's own track is longer than its lot: take out the straight neighbours on both sides too, so the
            // gap is long enough; their far ends become the loose ends to join
            var remove = new List<Entity> { track }; float3 A = bz.a, B = bz.d;
            var tdir = math.normalizesafe(bz.d.xz - bz.a.xz);
            foreach (var (node, sign) in new[] { (ed.m_Start, -1f), (ed.m_End, 1f) })
            {
                var nb = em.GetBuffer<ConnectedEdge>(node, true).ToNativeArray(Unity.Collections.Allocator.Temp).ToArray().Select(c => c.m_Edge)
                    .FirstOrDefault(x => x != track && Scan.NetLayer(G.PrefabOf(x)) == Scan.NetLayer(tp) && !em.HasComponent<Game.Common.Owner>(x));
                if (nb == Entity.Null) continue;
                var nbz = em.GetComponentData<Curve>(nb).m_Bezier; var far = math.distance(nbz.a, em.GetComponentData<Game.Net.Node>(node).m_Position) < 1f ? nbz.d : nbz.a;
                if (math.abs(math.dot(math.normalizesafe(far.xz - em.GetComponentData<Game.Net.Node>(node).m_Position.xz), tdir * sign)) < 0.98f) continue;   // only straight continuations
                remove.Add(nb); if (sign < 0) A = far; else B = far;
            }
            var dir = math.normalizesafe(B.xz - A.xz); float heading = math.degrees(math.atan2(dir.x, dir.y));
            float elevA = em.HasComponent<Elevation>(track) ? em.GetComponentData<Elevation>(track).m_Elevation.x : 0f;
            var plan = new { track = Ids.Of(track), removes = remove.Select(Ids.Of).ToList(), trackPrefab, from = new { x = Math.Round(A.x), z = Math.Round(A.z) }, to = new { x = Math.Round(B.x), z = Math.Round(B.z) }, height = Math.Round(elevA, 1), heading = Math.Round(heading) };
            if (r.Bool("dryRun")) { yield return new { ok = true, dryRun = true, plan, log = ctx.Log }; yield break; }

            var save = new Sub.Outcome();
            yield return Sub.Run("/game/save", new { name = "Claude autosave station" }, ctx, save);
            yield return new WaitSeconds(2f);
            var bd = new Sub.Outcome();
            yield return Sub.Run("/build/bulldoze", new { targets = remove.Select(Ids.Of).ToArray() }, ctx, bd);
            if (!bd.Ok) throw new ApiException(422, "could not take out the track piece: " + bd.Message, ctx.Log);
            yield return new WaitFrames(10);

            // the station along the gap, trying both orientations
            Sub.Outcome placed = null;
            foreach (float add in new[] { 0f, 180f, 90f, 270f })
            {
                placed = new Sub.Outcome();
                yield return Sub.Run("/build/place", new { prefab = prefab.name, at = new { x = mid.x, z = mid.z }, rotation = heading + add, search = false, requireRoad = false, autoSize = false, allowDemolish = ctx.AllowDemolish || r.Bool("allowDemolish"), smallerVariant = false, makeRoom = false }, ctx, placed);
                if (placed.Ok) break;
            }
            if (!placed.Ok)
            {
                // put the track back as it was
                var back = new Sub.Outcome();
                yield return Sub.Run("/build/net", new { prefab = trackPrefab, points = new[] { new { x = A.x, z = A.z }, new { x = B.x, z = B.z } }, elevations = new[] { elevA, elevA }, snap = "exact", preflight = false }, ctx, back);
                throw new ApiException(422, $"the station does not fit there ({placed.Message}); the track piece was {(back.Ok ? "rebuilt" : "NOT rebuilt - load 'Claude autosave station'")}", ctx.Log);
            }
            var res = Newtonsoft.Json.Linq.JObject.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(placed.Result, ApiResponse.Settings));
            var id = (string)res["placed"]?.FirstOrDefault()?["id"]; var station = id != null ? G.RequireEntity(id) : Entity.Null;

            // join the two loose ends to the station's own track ends
            var joins = new List<string>();
            if (station != Entity.Null)
            {
                var ends = Scan.ConnectionPoints(station, tp).Where(c => c.degree <= 1).ToList();
                foreach (var loose in new[] { A, B })
                {
                    if (ends.Count == 0) break;
                    var e = ends.OrderBy(c => math.distance(c.pos.xz, loose.xz)).First(); ends.Remove(e);
                    if (math.distance(e.pos.xz, loose.xz) < 2f) { joins.Add("already joined"); continue; }
                    var j = new Sub.Outcome();
                    yield return Sub.Run("/build/net", new { prefab = trackPrefab, points = new[] { new { x = loose.x, z = loose.z }, new { x = e.pos.x, z = e.pos.z } }, snap = "exact", preflight = false, straighten = false }, ctx, j);
                    joins.Add(j.Ok ? $"joined ({loose.x:0},{loose.z:0})" : $"could not join ({loose.x:0},{loose.z:0}): {j.Message}");
                }
            }
            bool road = station != Entity.Null && em.HasComponent<Game.Buildings.Building>(station) && em.GetComponentData<Game.Buildings.Building>(station).m_RoadEdge != Entity.Null;
            if (!road) ctx.Note("warning: the station has no road access yet: run POST /build/connect-access {building} or build a road to its entrance");
            yield return new { ok = joins.All(x => !x.StartsWith("could not")), station = id, plan, joins, roadAccess = road, log = ctx.Log };
        }
    }
}
