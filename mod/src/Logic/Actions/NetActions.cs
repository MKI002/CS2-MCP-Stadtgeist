using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Director;
using ClaudeCity.Input;
using ClaudeCity.Query;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using HarmonyLib;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    /// <summary>Roads, highways, power lines, pipes, tracks, paths: anything the Net Tool draws.</summary>
    public sealed class NetActions
    {
        static readonly AccessTools.FieldRef<NetToolSystem, float> s_DesiredElevation = AccessTools.FieldRefAccess<NetToolSystem, float>("m_DesiredElevation");

        [Api("POST /build/net", "Draw a road / highway / power line / pipe / track with the real Net Tool, visibly. Points are clicked in order and chained (each point after the first finishes a segment). Ends snap to existing networks like a player's clicks. Before each click the game's validation is read; if something blocks it (overlap, slope, money, power line in the way...) the action stops and reports exactly what and where, with segments built so far.",
            Exclusive = true, Args = "prefab (e.g. 'Small Road','Medium Road','Large Road','Highway Oneway - 2 lanes','Power Line','Water Pipe'); points [{x,z},...] (>=2); mode straight|curve (curve: start, control, end, control, end... - each curve continues from the previous end; a repeated end point is ignored)|continuous; elevation (m, e.g. 10 = bridge, -10 = tunnel; default 0, never carried over; elevated ends on an existing road join it at ground level); elevations [one per point] (a height profile, m above ground/water, followed along smooth/curve routes; free ends keep their height); mode smooth (points = corners, each becomes a circular arc of cornerRadius; an end on a road's loose end continues it, an end on a through road leaves/joins it at branchAngle, default 15 deg); preflight (default true: the planned route is checked against existing roads, clearances and pillars before any click); dryRun (plan + checks only); rollback (default true for curved routes: pieces built before a failure are removed); autoBridge (default true: a straight route over water gets ground-level ends, shore ramps and a raised span); bridgeElevation (default 10); autoPipes (default true: roads without built-in water/sewage pipes get a Combined Small Pipe laid along them); buyTiles (default false: a route leaving the owned map tiles is refused before building; true buys the tiles first); snap: player|exact (exact = no grid/angle snapping, still connects to existing nets); film: cinematic shot afterwards (default from director settings); connectTo / connectFrom: building id whose connection point the last/first point should snap to (automatic when an end point lies inside a building); gentleCurve (default false: a ground street is exactly straight or clearly curved - a bow between 0.5 m and 6 % of its length is refused as crooked); island (default false: a road touching no road is refused). Power lines and raised roads get their pylons/pillars planned on free ground (never on a road, track, building or lot)")]
        IEnumerator BuildNet(ApiRequest r, JobContext ctx)
        {
            var pts = Args.Points(r, "points", 2);
            // an explicit height profile: one height (m above ground/water) per given point, interpolated along the route
            float[] profile = r.Has("elevations") ? r.Get<float[]>("elevations") : null;
            if (profile != null && profile.Length != pts.Count) throw new ApiException(400, $"elevations needs one value per point ({pts.Count}), got {profile.Length}");
            var profilePts = pts.Select(p => p.xz).ToList();
            var prefab = G.FindPrefab<NetPrefab>(r.Str("prefab", "Small Road"));
            string mode = (r.Str("mode", "straight") ?? "straight").ToLowerInvariant();
            // a point repeated right after itself (e.g. each curve restating where the previous one ended) is one click
            for (int i = pts.Count - 1; i > 0; i--) if (math.distance(pts[i].xz, pts[i - 1].xz) < 1f) pts.RemoveAt(i);
            if (pts.Count < 2) throw new ApiException(400, "need at least 2 different points");
            if (mode == "curve" && (pts.Count - 1) % 2 != 0) throw new ApiException(400, "curve mode needs 3, 5, 7... points (start, control, end[, control, end...])");
            // smooth: the points are the corners of the route; each corner becomes a true circular arc (radius cornerRadius)
            // joined tangentially to straight legs - clean geometry instead of hand-placed curve points
            bool wasSmooth = mode == "smooth";
            if (mode == "smooth")
            {
                float cr = math.max(12f, r.Float("cornerRadius", 60) * new[] { 1f, 0.9f, 1.12f, 0.8f, 1.25f, 0.7f, 1.4f }[math.clamp(r.Int("_radiusTry", 0), 0, 6)]);
                // an end on an existing road leaves along that road's own direction, so the join is tangent too
                for (int end = 0; end < 2; end++)
                {
                    int i0 = end == 0 ? 0 : pts.Count - 1, i1 = end == 0 ? 1 : pts.Count - 2;
                    var rdir = RoadDirAt(pts[i0].xz, pts[i1].xz - pts[i0].xz);
                    if (rdir == null) continue;
                    // a loose road end is continued straight; leaving/joining a through road (a ramp off a highway) splits at branchAngle (default 15 deg)
                    var gem = G.EM; bool looseEnd = Scan.Nets(pts[i0].xz, 8, nodes: true).Any(nd => gem.HasComponent<Game.Net.Node>(nd) && math.distance(gem.GetComponentData<Game.Net.Node>(nd).m_Position.xz, pts[i0].xz) < 6f && gem.HasBuffer<ConnectedEdge>(nd) && gem.GetBuffer<ConnectedEdge>(nd, true).Length == 1);
                    if (!looseEnd)
                    {
                        var to = math.normalizesafe(pts[i1].xz - pts[i0].xz); float side = math.sign(rdir.Value.x * to.y - rdir.Value.y * to.x); float a = math.radians(math.clamp(r.Float("branchAngle", 15f), 0f, 45f)) * (side == 0 ? 1 : side);
                        rdir = new float2(rdir.Value.x * math.cos(a) - rdir.Value.y * math.sin(a), rdir.Value.x * math.sin(a) + rdir.Value.y * math.cos(a));
                    }
                    float lead = math.min(cr, math.distance(pts[i0].xz, pts[i1].xz) * 0.4f);
                    var q = G.Ground(pts[i0].x + rdir.Value.x * lead, pts[i0].z + rdir.Value.y * lead);
                    if (end == 0) pts.Insert(1, q); else pts.Insert(pts.Count - 1, q);
                }
                // a raised route: its straight legs get pillar points between the roads it crosses, never on them
                bool raisedSmooth = r.Float("elevation", 0) > 3f || (profile != null && profile.Min() > 3f);
                pts = Fillet(pts, cr, ctx, raisedSmooth ? PillarFree : (Func<float2, bool>)null);
                mode = "curve";
            }
            var em = G.EM;
            // A point inside a building means "connect to that building": snap it onto the building's real
            // connection node for this kind of network (transformer dot, pump/outlet pipe stub...).
            var pfEntity = G.EntityOf(prefab);
            for (int i = 0; i < pts.Count; i++)
            {
                if (i != 0 && i != pts.Count - 1) continue;
                Entity bld = r.Has(i == 0 ? "connectFrom" : "connectTo") ? G.RequireEntity(r.Str(i == 0 ? "connectFrom" : "connectTo"), "building") : Scan.BuildingAt(pts[i].xz);
                if (bld == Entity.Null) continue;
                var cps = Scan.ConnectionPoints(bld, pfEntity);
                if (cps.Count == 0)
                {
                    if (r.Has(i == 0 ? "connectFrom" : "connectTo")) throw new ApiException(422, $"{G.NameOfPrefabOf(bld)} has no connection point for {prefab.name}");
                    continue;
                }
                var other = pts[i == 0 ? 1 : pts.Count - 2];
                int minDeg = cps[0].degree;
                var best = cps.Where(cp => cp.degree == minDeg).OrderBy(cp => math.distance(cp.pos.xz, other.xz)).First();
                ctx.Note($"point {i} snapped to the {prefab.name} connection of {G.NameOfPrefabOf(bld)} at ({best.pos.x:0.#},{best.pos.z:0.#})");
                pts[i] = best.pos;
            }
            // Straight chains: put every point exactly on one line (and parallel to the local street grid when it is
            // within a few degrees), so the game's grid snapping can't introduce small kinks between segments.
            bool straighten = mode == "straight" && r.Bool("straighten", true) && pts.Count >= 2;
            if (straighten)
            {
                string how = Straighten(pts, r.Bool("alignToGrid", false));
                if (how != null) ctx.Note(how);
            }
            // exactly straight or clearly curved, never a bow that looks like a mistake (playtest: Washington Street)
            if (Scan.NetLayer(pfEntity) == "road" && prefab.name.IndexOf("Highway", StringComparison.OrdinalIgnoreCase) < 0 && r.Float("elevation", 0) == 0 && profile == null && !r.Bool("gentleCurve", r.Bool("_sub", false)))
            {
                var xz = pts.Select(q => ((double)q.x, (double)q.z)).ToList();
                string crooked = ClaudeCity.Geist.Build.Shape.NearlyStraight(mode == "curve" ? ClaudeCity.Geist.Build.Shape.SampleCurve(xz) : xz);
                if (crooked != null) throw new ApiException(422, crooked);
            }
            // Every road must hang on the network (playtest: roads ending a few metres beside another road get no
            // power, water or sewage). A ground-level end 1.5-25 m from an existing road gets a short joining piece to it (to a
            // loose road end if one is there, else straight onto the road); a road touching no road at all is refused
            // (island:true allows it, e.g. a first road on an empty map).
            if (Scan.NetLayer(pfEntity) == "road" && mode != "curve" && math.abs(r.Float("elevation", 0)) < 2f && profile == null)
            {
                var roads = Scan.Nets(Args.Center(pts).xz, Args.Radius(pts) + 40, nodes: true).Where(e => Scan.NetLayer(G.PrefabOf(e)) == "road" && !em.HasComponent<Game.Net.Elevation>(e)).ToList();
                var edges = roads.Where(e => em.HasComponent<Edge>(e)).ToList();
                float2? Nearest(float2 q, out float dist)
                {
                    dist = 99f; float2? best = null;
                    foreach (var n in roads.Where(e => em.HasComponent<Game.Net.Node>(e) && em.HasBuffer<ConnectedEdge>(e) && em.GetBuffer<ConnectedEdge>(e, true).Length == 1))
                    { var np = em.GetComponentData<Game.Net.Node>(n).m_Position.xz; float d0 = math.distance(np, q); if (d0 < 25f && d0 < dist) { dist = d0; best = np; } }
                    if (best != null) return best;   // a loose road end nearby: join that end
                    foreach (var e in edges)
                    {
                        var bz = em.GetComponentData<Curve>(e).m_Bezier;
                        for (int k = 0; k <= 64; k++) { var cp = Colossal.Mathematics.MathUtils.Position(bz, k / 64f).xz; float d0 = math.distance(cp, q); if (d0 < dist) { dist = d0; best = cp; } }
                    }
                    return best;
                }
                bool touches = false;
                for (int end = 0; end < 2; end++)
                {
                    int i0 = end == 0 ? 0 : pts.Count - 1;
                    var np = Nearest(pts[i0].xz, out float gap);
                    if (np == null || gap > 25f) continue;
                    touches = true;
                    if (gap < 1.5f) continue;
                    var join = G.Ground(np.Value.x, np.Value.y);
                    if (end == 0) pts.Insert(0, join); else pts.Add(join);
                    ctx.Note($"the {(end == 0 ? "start" : "end")} was {gap:0.#} m beside an existing road: a joining piece to ({join.x:0.#},{join.z:0.#}) is added so the road is connected");
                }
                if (!touches)
                    for (int i = 1; i < pts.Count && !touches; i++)
                        for (float t = 0; t <= 1f && !touches; t += 4f / math.max(4f, math.distance(pts[i - 1].xz, pts[i].xz)))
                            touches = edges.Any(e => Scan.DistanceToCurve(e, math.lerp(pts[i - 1].xz, pts[i].xz, t)) < 3f);
                if (!touches && !r.Bool("island", false))
                    throw new ApiException(422, "this road would not connect to any existing road (no end on or near a road, no road crossed), so it would get no power, water or sewage. Start or end it on a road, or pass island:true");
            }
            // parts of a straight route that an existing road of this layer already runs along are not built again
            // (re-drawing over a road is refused by the game, e.g. continuing a road from the middle of an earlier one)
            if (mode != "curve" && (mode != "continuous" || pts.Count == 2) && r.Bool("skipExisting", true))
            {
                string lay = Scan.NetLayer(pfEntity);
                var near = Scan.Nets(Args.Center(pts).xz, Args.Radius(pts) + 30).Where(e => em.HasComponent<Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == lay).ToList();
                bool Covered(float2 q, float2 d) => near.Any(e =>
                {
                    if (Scan.DistanceToCurve(e, q) > 2.5f) return false;
                    var bz = em.GetComponentData<Curve>(e).m_Bezier; var sd = math.normalizesafe(bz.d.xz - bz.a.xz);
                    return math.abs(math.dot(sd, d)) > 0.97f;
                });
                float Run(float2 a, float2 b)   // how far from a towards b is already road
                {
                    float len = math.distance(a, b), d0 = 0; var rd = (b - a) / math.max(len, 0.01f);
                    while (d0 + 4f <= len && Covered(a + rd * (d0 + 4f), rd)) d0 += 4f;
                    return d0;
                }
                // leading / trailing legs that run along an existing road are dropped (or trimmed to the missing part)
                float skipped = 0;
                for (int pass = 0; pass < 2; pass++)
                {
                    if (pass == 1) pts.Reverse();
                    while (pts.Count >= 2)
                    {
                        float leg = math.distance(pts[0].xz, pts[1].xz), run = Run(pts[0].xz, pts[1].xz);
                        if (run >= leg - 8f) { skipped += leg; pts.RemoveAt(0); continue; }
                        if (run > 8f) { var rd = math.normalizesafe(pts[1].xz - pts[0].xz); pts[0] = G.Ground(pts[0].x + rd.x * run, pts[0].z + rd.y * run); skipped += run; }
                        break;
                    }
                    if (pass == 1) pts.Reverse();
                }
                if (pts.Count < 2) throw new ApiException(422, $"there is already a road along this whole route ({prefab.name} not needed); use replace_net to change its type");
                if (skipped > 8f) ctx.Note($"an existing road already covers {skipped:0} m of this route; building only the missing part from ({pts[0].x:0},{pts[0].z:0}) to ({pts[pts.Count - 1].x:0},{pts[pts.Count - 1].z:0})");
            }
            var routePts = pts.ToList();   // the route as asked (before bridge/junction points), for utilities laid along it
            // the route passes over existing road ends/junctions: click on them so the new road joins there
            // (passing through a node without clicking it is refused as an overlap). Not for raised routes: a bridge, or a
            // road coming off a raised road, passes over them.
            bool RaisedAt(float2 q) => Scan.Nets(q, 8, nodes: true).Any(n => (em.HasComponent<Game.Net.Node>(n) || em.HasComponent<Edge>(n)) && em.HasComponent<Game.Net.Elevation>(n)
                                          && math.cmax(em.GetComponentData<Game.Net.Elevation>(n).m_Elevation) > 3f && (em.HasComponent<Game.Net.Node>(n) ? math.distance(em.GetComponentData<Game.Net.Node>(n).m_Position.xz, q) < 6f : Scan.DistanceToCurve(n, q) < 4f));
            bool raisedRoute = r.Float("elevation", 0) > 0 || (profile != null && profile.Max() > 3f) || em.HasComponent<BridgeData>(pfEntity) || RaisedAt(pts[0].xz) || RaisedAt(pts[pts.Count - 1].xz);
            if (mode != "curve" && !raisedRoute)
            {
                string layer = Scan.NetLayer(pfEntity);
                var nodes = new List<float3>();
                foreach (var e in Scan.Nets(Args.Center(pts).xz, Args.Radius(pts) + 20).Where(e => em.HasComponent<Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == layer))
                {
                    // only junctions at the route's own level: passing under an overpass (or over a tunnel) must not join it
                    var bz = em.GetComponentData<Curve>(e).m_Bezier;
                    foreach (var nd in new[] { bz.a, bz.d })
                        if (math.abs(nd.y - (G.TerrainHeight(nd.x, nd.z) + G.WaterDepth(nd.x, nd.z) + r.Float("elevation", 0))) < 4f) nodes.Add(nd);
                }
                int added = 0;
                for (int i = 1; i < pts.Count; i++)
                {
                    float2 a = pts[i - 1].xz, b = pts[i].xz; float len = math.distance(a, b); if (len < 1) continue;
                    var hits = nodes.Select(n => (n, t: math.dot(n.xz - a, b - a) / (len * len)))
                                    .Where(h => h.t > 0.02f && h.t < 0.98f && math.distance(math.lerp(a, b, h.t), h.n.xz) < 3f)
                                    .GroupBy(h => (int)math.round(h.t * len / 4)).Select(g => g.First()).OrderBy(h => h.t).ToList();
                    if (hits.Count == 0) continue;
                    pts.InsertRange(i, hits.Select(h => h.n)); i += hits.Count; added += hits.Count;
                }
                if (added > 0) ctx.Note($"the route crosses {added} existing road end(s)/junction(s): clicking on them to join");
                // a stub of a few metres past the last/first junction is refused by the game (no valid preview): end at the junction
                if (pts.Count > 2 && math.distance(pts[pts.Count - 1].xz, pts[pts.Count - 2].xz) < 12f) { ctx.Note($"dropped the last {math.distance(pts[pts.Count - 1].xz, pts[pts.Count - 2].xz):0} m: too short past the junction"); pts.RemoveAt(pts.Count - 1); }
                if (pts.Count > 2 && math.distance(pts[0].xz, pts[1].xz) < 12f) { ctx.Note($"dropped the first {math.distance(pts[0].xz, pts[1].xz):0} m: too short before the junction"); pts.RemoveAt(0); }
            }
            // a local road crossing a ground-level highway would cut a junction into it: refuse (go over or under it instead)
            if (!raisedRoute && Scan.NetLayer(pfEntity) == "road" && prefab.name.IndexOf("Highway", StringComparison.OrdinalIgnoreCase) < 0 && !r.Bool("allowHighwayJunction", false))
            {
                bool Cross(float2 a, float2 b, float2 c, float2 d)
                {
                    float2 r1 = b - a, r2 = d - c; float den = r1.x * r2.y - r1.y * r2.x; if (math.abs(den) < 1e-4f) return false;
                    float t = ((c.x - a.x) * r2.y - (c.y - a.y) * r2.x) / den, u = ((c.x - a.x) * r1.y - (c.y - a.y) * r1.x) / den;
                    return t > 0.01f && t < 0.99f && u > 0.01f && u < 0.99f;
                }
                foreach (var e in Scan.Nets(Args.Center(pts).xz, Args.Radius(pts) + 20).Where(e => em.HasComponent<Edge>(e) && (G.NameOfPrefabOf(e) ?? "").IndexOf("Highway", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    if (em.HasComponent<Game.Net.Elevation>(e) && math.cmin(math.abs(em.GetComponentData<Game.Net.Elevation>(e).m_Elevation)) > 3f) continue;   // raised/sunk: passes over/under
                    var bz = em.GetComponentData<Curve>(e).m_Bezier;
                    for (int i = 1; i < pts.Count; i++)
                        for (int k = 0; k < 8; k++)
                            if (Cross(pts[i - 1].xz, pts[i].xz, Colossal.Mathematics.MathUtils.Position(bz, k / 8f).xz, Colossal.Mathematics.MathUtils.Position(bz, (k + 1) / 8f).xz))
                                throw new ApiException(422, $"leg {i} crosses the highway '{G.NameOfPrefabOf(e)}' {Ids.Of(e)} at ground level, which would put a junction on the highway: bridge over it (elevation 10) or tunnel under it (elevation -10), or pass allowHighwayJunction=true");
                }
            }
            // very long legs: the game refuses one huge segment (no valid preview), so click every ~200 m like a player
            // (power lines: their pylons are planned below instead)
            bool power = Scan.NetLayer(pfEntity).StartsWith("power");
            if (mode != "curve" && mode != "continuous" && !power)   // curved modes don't pass through their control points
                for (int i = 1; i < pts.Count; i++)
                {
                    float len = math.distance(pts[i - 1].xz, pts[i].xz);
                    if (len <= 300f) continue;
                    int k = (int)math.ceil(len / 200f);
                    var a0 = pts[i - 1]; var b0 = pts[i];
                    for (int j = 1; j < k; j++) { var q = math.lerp(a0, b0, j / (float)k); pts.Insert(i - 1 + j, G.Ground(q.x, q.z)); }
                    i += k - 1;
                }
            // elevation per click: never inherited from an earlier call (0 unless given)
            var pn = em.HasComponent<PlaceableNetData>(pfEntity) ? em.GetComponentData<PlaceableNetData>(pfEntity) : default;
            float baseElev = r.Float("elevation", 0);
            var elev = Enumerable.Repeat(baseElev, pts.Count).ToList();
            bool fixedProfile = profile != null;
            if (fixedProfile)
            {
                // each click gets the height at its place along the given polyline (by distance), so smooth/arc/split points follow it
                var cum = new List<float> { 0 }; for (int i = 1; i < profilePts.Count; i++) cum.Add(cum[i - 1] + math.distance(profilePts[i - 1], profilePts[i]));
                for (int k = 0; k < pts.Count; k++)
                {
                    float bestD = float.MaxValue, at = 0;
                    for (int i = 1; i < profilePts.Count; i++)
                    {
                        var a = profilePts[i - 1]; var ab = profilePts[i] - a; float t = math.saturate(math.dot(pts[k].xz - a, ab) / math.max(1e-3f, math.lengthsq(ab)));
                        float d = math.distance(pts[k].xz, a + ab * t); if (d < bestD) { bestD = d; at = cum[i - 1] + t * math.length(ab); }
                    }
                    int j = 1; while (j < cum.Count - 1 && cum[j] < at) j++;
                    elev[k] = math.lerp(profile[j - 1], profile[j], math.saturate((at - cum[j - 1]) / math.max(1e-3f, cum[j] - cum[j - 1])));
                }
                ctx.Note("height profile: " + string.Join(", ", elev.Select(x => x.ToString("0.#"))) + " m");
            }
            if (baseElev == 0 && !raisedRoute && mode != "curve" && pn.m_ElevationRange.max > 0.5f && r.Bool("autoBridge", true))
                AutoBridge(pts, elev, math.min(r.Float("bridgeElevation", 10), pn.m_ElevationRange.max), ctx);
            // a ship lane under a raised route: one span straight across it, with pillars just outside its banks
            // (a long segment gets automatic pillars in between, which would land in the channel)
            if (elev.Any(x => x > 0))
            {
                var lanes = Scan.Nets(Args.Center(pts).xz, Args.Radius(pts) + 800).Where(e => em.HasComponent<Edge>(e) && (G.NameOfPrefabOf(e) ?? "").IndexOf("Seaway", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                for (int i = 1; i < pts.Count && lanes.Count > 0 && mode != "curve"; i++)
                {
                    float len = math.distance(pts[i - 1].xz, pts[i].xz); if (len < 1) continue;
                    var dv = (pts[i].xz - pts[i - 1].xz) / len;
                    float w0 = -1, w1 = -1;
                    for (float d = 0; d <= len; d += 4f)
                    {
                        var q = pts[i - 1].xz + dv * d;
                        if (lanes.Any(e => Scan.DistanceToCurve(e, q) < (em.HasComponent<NetGeometryData>(G.PrefabOf(e)) ? em.GetComponentData<NetGeometryData>(G.PrefabOf(e)).m_DefaultWidth / 2 : 20f) + 6f)) { if (w0 < 0) w0 = d; w1 = d; }
                    }
                    if (w0 < 0) continue;
                    // only bridge prefabs may cross a ship lane (an elevated road's pillars and deck count as overlapping it)
                    if (!em.HasComponent<BridgeData>(pfEntity))
                    {
                        string kind = prefab.name.IndexOf("Highway", StringComparison.OrdinalIgnoreCase) >= 0 ? "Highway" : prefab.name.IndexOf("Train", StringComparison.OrdinalIgnoreCase) >= 0 ? "Train" : "Road";
                        var exact = G.AllPrefabs().Where(x => x.prefab is NetPrefab && em.HasComponent<BridgeData>(x.entity) && !G.IsLocked(x.entity) && x.name.EndsWith(" - " + prefab.name, StringComparison.OrdinalIgnoreCase)).Select(x => x.name).ToList();
                        var similar = G.AllPrefabs().Where(x => x.prefab is NetPrefab && em.HasComponent<BridgeData>(x.entity) && !G.IsLocked(x.entity) && x.name.IndexOf(kind, StringComparison.OrdinalIgnoreCase) >= 0).Select(x => x.name).Take(8).ToList();
                        throw new ApiException(422, $"the route crosses a ship lane; only bridge prefabs can span it ('{prefab.name}' is not one). " + (exact.Count > 0 ? $"Use: {string.Join(", ", exact)}" : $"No bridge version of '{prefab.name}' is unlocked; available {kind.ToLowerInvariant()} bridges: {string.Join(", ", similar)}"));
                    }
                    float a = math.max(1f, w0 - 15f), b = math.min(len - 1f, w1 + 15f);
                    float h = math.max(elev[i - 1], elev[i]);
                    var ins = new List<(float3 p, float e)>();
                    if (a > 20f && len - a > 20f) ins.Add((G.Ground(pts[i - 1].x + dv.x * a, pts[i - 1].z + dv.y * a), h));
                    if (len - b > 20f && b > 20f && b - a > 20f) ins.Add((G.Ground(pts[i - 1].x + dv.x * b, pts[i - 1].z + dv.y * b), h));
                    pts.InsertRange(i, ins.Select(x => x.p)); elev.InsertRange(i, ins.Select(x => x.e));
                    i += ins.Count;
                    ctx.Note($"spanning the ship lane in one piece ({b - a:0} m) with pillars outside its banks");
                }
            }
            // raised points become pillars: keep them off ship lanes, roads and rails below (shift along the route)
            // (not for curves: moving a control point bends the curve into itself)
            if (mode == "straight" || mode == null)
            {
                string lay = Scan.NetLayer(pfEntity);
                for (int i = 1; i < pts.Count - 1; i++)
                {
                    if (elev[i] <= 0) continue;
                    // any road, rail, pipe-less net or ship lane under a pillar point blocks it (ramps cross carriageways too)
                    bool Blocked(float2 q) => Scan.Nets(q, 60).Any(e => em.HasComponent<Edge>(e) && !Scan.NetLayer(G.PrefabOf(e)).Contains("pipe") && !Scan.NetLayer(G.PrefabOf(e)).StartsWith("power")
                        && Scan.DistanceToCurve(e, q) < (em.HasComponent<NetGeometryData>(G.PrefabOf(e)) ? em.GetComponentData<NetGeometryData>(G.PrefabOf(e)).m_DefaultWidth / 2 : 8f) + 8f);
                    if (!Blocked(pts[i].xz)) continue;
                    var dirv = math.normalizesafe(pts[i + 1].xz - pts[i - 1].xz); bool moved = false;
                    foreach (float off in new[] { 15f, -15f, 30f, -30f, 50f, -50f, 75f, -75f })
                    {
                        var q = pts[i].xz + dirv * off;
                        if (Blocked(q) || math.distance(q, pts[i - 1].xz) < 20f || math.distance(q, pts[i + 1].xz) < 20f) continue;
                        pts[i] = G.Ground(q.x, q.y); moved = true; break;
                    }
                    if (moved) ctx.Note($"moved a pillar point {(moved ? "" : "not ")}off a road/ship lane below the bridge");
                }
            }
            // Supports (playtest: a pylon on a street; generally anything built over something): every node of a power
            // line is a pylon and every node of a raised road a pillar. The game splits a piece longer than its span into equal
            // parts with a support at each split, wherever that lands. So the clicks are planned here: no piece longer than the
            // span, every support (also the given points in between) on free ground - off roads, tracks, ship lanes, buildings, lots.
            if (mode != "curve")
            {
                var gd = em.HasComponent<NetGeometryData>(pfEntity) ? em.GetComponentData<NetGeometryData>(pfEntity) : default;
                float span = (power ? gd.m_EdgeLengthRange.max : gd.m_ElevatedLength) * 0.92f;
                bool Supported(int i) => power ? elev[i] >= 0 : elev[i] > 3f;
                bool Free(float2 q) => PillarFree(q) && Scan.PlacedAt(q, 3f) == Entity.Null && (!power || Scan.BuildingAt(q, 2f) == Entity.Null);
                string what = power ? "pylon" : "pillar";
                for (int i = 1; i < pts.Count - 1 && power; i++)   // (raised roads slide such clicks in the pillar check below)
                    if (Supported(i) && !Free(pts[i].xz))
                        throw new ApiException(422, $"point {i} ({pts[i].x:0},{pts[i].z:0}) would put a {what} on a road, track or building: move that corner to free ground (wires and decks may cross roads, {what}s may not stand on them)");
                int added = 0;
                if (span > 10f)
                    for (int i = 1; i < pts.Count; i++)
                    {
                        if (!Supported(i - 1) || !Supported(i)) continue;
                        float2 a = pts[i - 1].xz, b = pts[i].xz; float len = math.distance(a, b); if (len <= span) continue;
                        var dv = (b - a) / len;
                        var st = ClaudeCity.Geist.Build.Supports.Stations(len, span, d => Free(a + dv * (float)d));
                        if (st == null)
                            throw new ApiException(422, $"between ({a.x:0},{a.y:0}) and ({b.x:0},{b.y:0}) there is no free ground for a {what} at least every {span:0} m (roads, tracks or buildings in the way): add a corner point beside them or take another route");
                        float e0 = elev[i - 1], e1 = elev[i];
                        pts.InsertRange(i, st.Select(d => G.Ground(a.x + dv.x * (float)d, a.y + dv.y * (float)d)));
                        elev.InsertRange(i, st.Select(d => math.lerp(e0, e1, (float)(d / len))));
                        i += st.Count; added += st.Count;
                    }
                if (added > 0) ctx.Note($"placed {added} {what}(s) on free ground at most {span:0} m apart, so none stands on a road below");
            }
            // an end on an existing road joins it at that road's own height (ground, or a bridge deck), so the new piece
            // ramps from there instead of making a second node above/below it. The tool's elevation counts from the
            // water surface over water (from the ground on land); the road's Elevation component counts from the seabed.
            float Surface(float2 q) => G.TerrainHeight(q.x, q.y) + G.WaterDepth(q.x, q.y);
            var joined = new bool[pts.Count];
            foreach (int i in new[] { 0, pts.Count - 1 })
            {
                float? y = null;
                var node = Scan.Nets(pts[i].xz, 8, nodes: true).Where(n => em.HasComponent<Game.Net.Node>(n) && Scan.NetLayer(G.PrefabOf(n)) == Scan.NetLayer(pfEntity))   // join only what this net can connect to (a track never joins a road)
                               .OrderBy(n => math.distance(em.GetComponentData<Game.Net.Node>(n).m_Position.xz, pts[i].xz)).FirstOrDefault();
                if (node != Entity.Null && math.distance(em.GetComponentData<Game.Net.Node>(node).m_Position.xz, pts[i].xz) < 6f)
                {
                    var np = em.GetComponentData<Game.Net.Node>(node).m_Position; y = np.y; pts[i] = np;   // aim exactly at the node
                }
                else
                {
                    var seg = Scan.Nets(pts[i].xz, 8).Where(e => em.HasComponent<Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == Scan.NetLayer(pfEntity) && Scan.DistanceToCurve(e, pts[i].xz) < 4f).FirstOrDefault();
                    if (seg != Entity.Null)
                    {
                        var bz = em.GetComponentData<Curve>(seg).m_Bezier; float bt = 0, bd = float.MaxValue; for (float t = 0; t <= 1; t += 0.005f) { float d = math.distance(Colossal.Mathematics.MathUtils.Position(bz, t).xz, pts[i].xz); if (d < bd) { bd = d; bt = t; } }
                        // joining mid-road: exactly on its centre line, and not right next to one of its nodes (the game finds no
                        // valid spot to split there) - within 25 m of a node, join the node itself
                        var segLen = em.GetComponentData<Curve>(seg).m_Length; var ed = em.GetComponentData<Edge>(seg);
                        if (mode != "curve" && (bt * segLen < 25f || (1 - bt) * segLen < 25f))
                        {
                            var nd = bt < 0.5f ? ed.m_Start : ed.m_End; var np = em.GetComponentData<Game.Net.Node>(nd).m_Position;
                            ctx.Note($"point {i} was {math.min(bt, 1 - bt) * segLen:0} m from a node of {G.NameOfPrefabOf(seg)}: joining at the node ({np.x:0},{np.z:0})");
                            pts[i] = np; y = np.y;
                        }
                        else { var cp = Colossal.Mathematics.MathUtils.Position(bz, bt); if (bd > 0.5f) ctx.Note($"point {i} moved {bd:0.#} m onto the centre line of {G.NameOfPrefabOf(seg)}"); pts[i] = new float3(cp.x, pts[i].y, cp.z); y = cp.y; }
                    }
                }
                if (y == null) continue;
                // a local road never plugs into a highway (a junction on a highway jams it): only ramps (highway prefabs) may
                var target = node != Entity.Null && math.distance(em.GetComponentData<Game.Net.Node>(node).m_Position.xz, pts[i].xz) < 6f ? node : Entity.Null;
                var hwEdges = target != Entity.Null ? (em.HasBuffer<ConnectedEdge>(target) ? em.GetBuffer<ConnectedEdge>(target, true).ToNativeArray(Unity.Collections.Allocator.Temp).ToArray().Select(c => c.m_Edge).ToList() : new List<Entity>())
                                                    : Scan.Nets(pts[i].xz, 8).Where(e => em.HasComponent<Edge>(e) && Scan.DistanceToCurve(e, pts[i].xz) < 4f).Take(1).ToList();
                // continuing a highway from its loose end (one piece) is not a junction; joining a mid node or a segment is
                bool ontoHighway = hwEdges.Count > 0 && hwEdges.All(e => (G.NameOfPrefabOf(e) ?? "").IndexOf("Highway", StringComparison.OrdinalIgnoreCase) >= 0) && !(target != Entity.Null && hwEdges.Count == 1);
                if (ontoHighway && Scan.NetLayer(pfEntity) == "road" && prefab.name.IndexOf("Highway", StringComparison.OrdinalIgnoreCase) < 0 && !r.Bool("allowHighwayJunction", false))
                    throw new ApiException(422, $"point {i} at ({pts[i].x:0},{pts[i].z:0}) would join the highway '{G.NameOfPrefabOf(hwEdges[0])}' with a {prefab.name} (a junction on a highway): connect to a local road instead, use a highway ramp (place_interchange / Highway Oneway), or pass allowHighwayJunction=true");
                // underground nets (subway, tunnels) keep their depth; anything else below the surface (a road sunk to the
                // seabed, a valley) is joined at ground/water level, never turned into a dive
                var joinedNet = target != Entity.Null ? target : hwEdges.FirstOrDefault();
                bool tunnel = joinedNet != Entity.Null && em.HasComponent<Game.Net.Elevation>(joinedNet) && math.cmin(em.GetComponentData<Game.Net.Elevation>(joinedNet).m_Elevation) < -2f;
                float have = y.Value - Surface(pts[i].xz); if (have > -3f || !tunnel) have = math.max(0, have);
                joined[i] = true;
                if (math.abs(have - elev[i]) > 0.5f) { ctx.Note($"point {i} is on an existing road at {have:0} m: joining it there"); elev[i] = have; }
            }
            // both ends on existing roads and no height asked for: the deck runs straight between their heights
            // (with an elevation, inner points keep it, e.g. a ramp that rises over a carriageway between two ground roads)
            if (joined[0] && joined[pts.Count - 1] && pts.Count > 2 && baseElev == 0 && !fixedProfile)
            {
                float y0 = Surface(pts[0].xz) + elev[0], y1 = Surface(pts[pts.Count - 1].xz) + elev[pts.Count - 1];
                float tot = 0; for (int i = 1; i < pts.Count; i++) tot += math.distance(pts[i - 1].xz, pts[i].xz);
                float acc = 0;
                for (int i = 1; i < pts.Count - 1; i++) { acc += math.distance(pts[i - 1].xz, pts[i].xz); elev[i] = math.max(0, math.lerp(y0, y1, acc / tot) - Surface(pts[i].xz)); }
            }
            // tunnels: the same slope limit on the way down from a station / portal (absolute heights, both directions)
            if (elev.Any(x => x < -3f))
            {
                float sl = (em.HasComponent<NetGeometryData>(pfEntity) ? em.GetComponentData<NetGeometryData>(pfEntity).m_MaxSlopeSteepness : 0.2f) * math.clamp(r.Float("rampSlope", 0.6f), 0.2f, 0.95f);
                if (sl > 0.01f)
                {
                    var y = pts.Select((p, i) => Surface(p.xz) + elev[i]).ToArray(); var y0 = y.ToArray();
                    for (int i = 1; i < pts.Count; i++) if (!joined[i]) { float d = math.distance(pts[i - 1].xz, pts[i].xz) * sl; y[i] = math.clamp(y[i], y[i - 1] - d, y[i - 1] + d); }
                    for (int i = pts.Count - 2; i >= 0; i--) if (!joined[i]) { float d = math.distance(pts[i + 1].xz, pts[i].xz) * sl; y[i] = math.clamp(y[i], y[i + 1] - d, y[i + 1] + d); }
                    for (int i = 0; i < pts.Count; i++) elev[i] = math.min(y[i] - Surface(pts[i].xz), elev[i] < 0 ? -3f : elev[i]);
                    if (y.Where((v, i) => math.abs(v - y0[i]) > 0.5f).Any()) ctx.Note($"kept the tunnel within the slope limit: depths {string.Join(", ", elev.Select(e => e.ToString("0")))} m");
                }
            }
            // ramps: limit the height change between clicks to the road's slope limit (both directions), so a raised
            // route starting/ending at ground level climbs gradually instead of failing on a too-steep first piece
            {
                float slope = (em.HasComponent<NetGeometryData>(pfEntity) ? em.GetComponentData<NetGeometryData>(pfEntity).m_MaxSlopeSteepness : 0.2f) * math.clamp(r.Float("rampSlope", 0.6f), 0.2f, 0.95f);   // share of the limit used for ramps (gentle by default)
                if (slope > 0.01f && elev.Any(x => x > 0.5f) && !elev.Any(x => x < -3f))   // not for tunnels (handled above)
                {
                    var before0 = elev.ToList();
                    // a free end on dry land meets the ground; coming off a raised road, descend gradually (and lengthen the
                    // route along its last direction if it is too short to get down within the slope limit)
                    if (r.Bool("groundEnds", !fixedProfile))
                    {
                        foreach (int i in new[] { 0, pts.Count - 1 })
                            if (!joined[i] && G.WaterDepth(pts[i].x, pts[i].z) < 0.1f) elev[i] = 0;
                        for (int i = 1; i < pts.Count; i++) if (!joined[i]) elev[i] = math.max(elev[i], elev[i - 1] - slope * math.distance(pts[i - 1].xz, pts[i].xz));
                        for (int i = pts.Count - 2; i >= 0; i--) if (!joined[i]) elev[i] = math.max(elev[i], elev[i + 1] - slope * math.distance(pts[i + 1].xz, pts[i].xz));
                        int last = pts.Count - 1;
                        if (mode != "curve" && !joined[last] && elev[last] > 0.5f && G.WaterDepth(pts[last].x, pts[last].z) < 0.1f && pts.Count >= 2)   // curve clicks come in control/end pairs: never append one
                        {
                            var dv = math.normalizesafe(pts[last].xz - pts[last - 1].xz); float extra = elev[last] / slope + 10f;
                            var q = pts[last].xz + dv * extra;
                            if (Query.Resources.IsOwned(q.x, q.y))
                            {
                                pts.Add(G.Ground(q.x, q.y)); elev.Add(0); joined = joined.Concat(new[] { false }).ToArray();
                                ctx.Note($"extended the route {extra:0} m to ({q.x:0},{q.y:0}) so it can come down to the ground within the slope limit");
                            }
                        }
                    }
                    // over water the deck keeps ~10 m clearance: where a descending leg would dip too low before reaching the
                    // shore, add a point just past the waterline at clearance height, so the ramp happens on land
                    for (int i = 1; i < pts.Count && mode != "curve"; i++)
                    {
                        float len = math.distance(pts[i - 1].xz, pts[i].xz); if (len < 30f) continue;
                        float lastWet = -1;
                        for (float d = 0; d <= len; d += 4f) { var q = math.lerp(pts[i - 1].xz, pts[i].xz, d / len); if (G.WaterDepth(q.x, q.y) > 0.3f) lastWet = d; }
                        bool wetStart = G.WaterDepth(pts[i - 1].x, pts[i - 1].z) > 0.3f;
                        if (lastWet < 0 || lastWet > len - 25f) continue;
                        float yAt = math.lerp(Surface(pts[i - 1].xz) + elev[i - 1], Surface(pts[i].xz) + elev[i], lastWet / len);
                        var wq = math.lerp(pts[i - 1].xz, pts[i].xz, lastWet / len);
                        if (yAt - Surface(wq) >= 10f) continue;
                        var sq = math.lerp(pts[i - 1].xz, pts[i].xz, math.min(len - 15f, lastWet + 15f) / len);
                        pts.Insert(i, G.Ground(sq.x, sq.y)); elev.Insert(i, 10f + math.max(0, Surface(wq) - Surface(sq)));
                        joined = joined.Take(i).Concat(new[] { true }).Concat(joined.Skip(i)).ToArray();   // hold this height
                        ctx.Note($"kept the deck 10 m above the water up to the shore at ({sq.x:0},{sq.y:0})");
                        i++;
                    }
                    // ends joined to existing roads keep their height (they must meet the node); everything else may come down
                    if (!fixedProfile)
                    {
                        for (int i = 1; i < pts.Count; i++) if (!joined[i]) elev[i] = math.min(elev[i], elev[i - 1] + slope * math.distance(pts[i - 1].xz, pts[i].xz));
                        for (int i = pts.Count - 2; i >= 0; i--) if (!joined[i]) elev[i] = math.min(elev[i], elev[i + 1] + slope * math.distance(pts[i + 1].xz, pts[i].xz));
                    }
                    if (!before0.SequenceEqual(elev)) ctx.Note("ramped the height gradually at the ends to stay within the road's slope limit");
                    for (int i = 1; i < pts.Count; i++)
                    {
                        float len = math.distance(pts[i - 1].xz, pts[i].xz), dh = math.abs((Surface(pts[i].xz) + elev[i]) - (Surface(pts[i - 1].xz) + elev[i - 1]));
                        if (len > 1 && dh / len > (slope / math.clamp(r.Float("rampSlope", 0.6f), 0.2f, 0.95f)) + 0.02f)
                            throw new ApiException(422, $"the piece from ({pts[i - 1].x:0},{pts[i - 1].z:0}) to ({pts[i].x:0},{pts[i].z:0}) would climb/drop {dh:0} m over {len:0} m ({dh / len:P0}), more than this road allows ({(slope / math.clamp(r.Float("rampSlope", 0.6f), 0.2f, 0.95f)):P0}). It needs about {dh / slope:0} m to get between those heights: make the route longer there (e.g. end further away from the raised road), or start lower.");
                    }
                }
            }
            if (elev.Any(x => x > 0)) ctx.Note("click heights (m above ground/water): " + string.Join(", ", elev.Select(x => x.ToString("0.#"))));
            // plan check before any click: the whole route against existing roads/tracks (same level = overlap, crossing =
            // vertical clearance) and pillars of raised roads, so nothing is built by trial and error
            if (r.Bool("preflight", true) && (Scan.NetLayer(pfEntity) == "road" || Scan.NetLayer(pfEntity).Contains("track")))
            {
                var conflicts = Preflight(pts, elev, mode, pfEntity, Surface);
                // a ground road through a placed (non-growable) building is refused by the game half-way (playtest feedback:
                // streets planned through the landfill); found here before any click, with the building named
                if (mode != "curve" && !r.Bool("allowDemolish", false))
                {
                    float half = em.HasComponent<Game.Prefabs.NetGeometryData>(pfEntity) ? em.GetComponentData<Game.Prefabs.NetGeometryData>(pfEntity).m_DefaultWidth / 2 : 6f;
                    var hit = new HashSet<Entity>();
                    for (int i = 1; i < pts.Count; i++)
                    {
                        if (elev[i - 1] > 3f && elev[i] > 3f) continue;
                        float len = math.distance(pts[i - 1].xz, pts[i].xz);
                        for (float d0 = 0; d0 <= len; d0 += 4f)
                        {
                            var q = math.lerp(pts[i - 1].xz, pts[i].xz, d0 / math.max(len, 0.01f));
                            if (math.distance(q, pts[0].xz) < 8f || math.distance(q, pts[pts.Count - 1].xz) < 8f) continue;   // an end inside a building = connect to it
                            var b = Scan.PlacedAt(q, half - 1f);   // footprint or lot (a landfill's area reaches far past the building)
                            if (b != Entity.Null && hit.Add(b))
                                conflicts.Add($"the road would run through {G.NameOfPrefabOf(b)} {Ids.Of(b)} (building or its lot) at ({q.x:0},{q.y:0}): route around it");
                        }
                    }
                }
                // a pillar over a road below: decide it here instead of refusing - straight routes slide that click along
                // the route; smooth routes retry with a slightly different corner radius (moves every arc click)
                bool OnlyPillars(List<string> cs) => cs.Count > 0 && cs.All(x => x.StartsWith("a pillar would stand on a road"));
                if (OnlyPillars(conflicts) && mode != "curve")
                {
                    for (int i = 0; i < pts.Count; i++)
                    {
                        if (elev[i] <= 3f || (i < joined.Length && joined[i]) || PillarFree(pts[i].xz)) continue;
                        float2 dv = math.normalizesafe(pts[math.min(i + 1, pts.Count - 1)].xz - pts[math.max(i - 1, 0)].xz);
                        foreach (float off in new[] { 8f, -8f, 16f, -16f, 24f, -24f, 32f, -32f })
                        {
                            var q = pts[i].xz + dv * off;
                            if (!PillarFree(q) || (i > 0 && math.distance(q, pts[i - 1].xz) < 20f) || (i < pts.Count - 1 && math.distance(q, pts[i + 1].xz) < 20f)) continue;
                            ctx.Note($"moved click {i} {off:0} m along the route so its pillar stands off the road below");
                            pts[i] = G.Ground(q.x, q.y); break;
                        }
                    }
                    conflicts = Preflight(pts, elev, mode, pfEntity, Surface);
                }
                if (OnlyPillars(conflicts) && wasSmooth && r.Int("_radiusTry", 0) < 6)
                {
                    int t = r.Int("_radiusTry", 0) + 1; float baseR = r.Float("cornerRadius", 60);
                    float nr = baseR * new[] { 1f, 0.9f, 1.12f, 0.8f, 1.25f, 0.7f, 1.4f }[t];
                    ctx.Note($"a pillar would stand on a road with corner radius {baseR * new[] { 1f, 0.9f, 1.12f, 0.8f, 1.25f, 0.7f, 1.4f }[t - 1]:0} m; trying {nr:0} m");
                    var args2 = Newtonsoft.Json.Linq.JObject.Parse(r.RawBody ?? "{}"); args2["_radiusTry"] = t; args2["cornerRadius"] = baseR;
                    // the retry gets the original radius plus the try index (the multiplier is applied inside)
                    var o2 = new Sub.Outcome();
                    yield return Sub.Run("/build/net", args2, ctx, o2);
                    if (!o2.Ok) throw o2.Error as ApiException ?? new ApiException(422, o2.Message);
                    yield return o2.Result; yield break;
                }
                if (conflicts.Count > 0)
                    throw new ApiException(422, "the planned route runs into existing things (nothing was built): " + string.Join("; ", conflicts.Take(4)) + (conflicts.Count > 4 ? $" (+{conflicts.Count - 4} more)" : "") + ". Shift the route, change its heights (elevations), or pass preflight=false to let the game decide", ctx.Log);
            }
            if (r.Bool("dryRun"))
            {
                yield return new { ok = true, dryRun = true, mode, clicks = pts.Select((p, i) => new { x = Math.Round(p.x, 1), z = Math.Round(p.z, 1), height = Math.Round(elev[i], 1) }).ToList(), log = ctx.Log };
                yield break;
            }
            // the whole route must be on owned map tiles: check before the first click instead of failing half-built
            // (the road's full width counts, so a road along the border is checked at its edges too)
            var outside = new List<float3>();
            float hw = em.HasComponent<NetGeometryData>(pfEntity) ? em.GetComponentData<NetGeometryData>(pfEntity).m_DefaultWidth / 2 : 4f;
            for (int i = 1; i < pts.Count; i++)
            {
                float len = math.distance(pts[i - 1].xz, pts[i].xz); if (len < 1) continue;
                float2 fwd = (pts[i].xz - pts[i - 1].xz) / len, side = new float2(-fwd.y, fwd.x);
                for (float d = -hw; d <= len + hw; d += 8f)
                    foreach (float o in new[] { -hw, 0f, hw })
                    {
                        var q = pts[i - 1].xz + fwd * math.clamp(d, -hw, len + hw) + side * o;
                        if (!Query.Resources.IsOwned(q.x, q.y) && !outside.Any(x => math.distance(x.xz, q) < 200)) outside.Add(G.Ground(q.x, q.y));
                    }
            }
            if (outside.Count > 0)
            {
                var where = string.Join(", ", outside.Select(o => $"({o.x:0},{o.z:0})"));
                if (!r.Bool("buyTiles", false))
                    throw new ApiException(422, $"the route leaves the owned map tiles at {where}. Buy those tiles first (POST /map/tiles/buy with these points), pass buyTiles=true, or keep the road inside the city limits.");
                ctx.Note($"buying the map tiles the route needs at {where}");
                var bo = new Sub.Outcome();
                yield return Sub.Run("/map/tiles/buy", new { points = outside.Select(o => new { x = o.x, z = o.z }).ToList() }, ctx, bo);
            }
            var before = new HashSet<Entity>(SegmentsNear(pts, prefab));
            // existing pieces of this layer around the route, to catch a build that bends or cuts one it wasn't meant to touch
            string layerS = Scan.NetLayer(pfEntity);
            var existing = Scan.Nets(Args.Center(pts).xz, Args.Radius(pts) + 60).Where(e => em.HasComponent<Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == layerS)
                .ToDictionary(e => e, e => (a: em.GetComponentData<Curve>(e).m_Bezier.a, d: em.GetComponentData<Curve>(e).m_Bezier.d, bz: em.GetComponentData<Curve>(e).m_Bezier, name: G.NameOfPrefabOf(e)));

            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(Args.Center(pts), Args.Radius(pts));
            for (int i = 1; i < pts.Count; i++) VirtualCursorRenderSystem.AddGuide(pts[i - 1], pts[i], 30f);

            yield return Driver.SelectPrefab(prefab, ctx);
            var tool = G.Sys<NetToolSystem>();
            tool.mode = mode == "curve" ? NetToolSystem.Mode.SimpleCurve : mode == "continuous" ? NetToolSystem.Mode.Continuous : NetToolSystem.Mode.Straight;
            if (r.Str("snap") == "exact" || straighten)
                tool.selectedSnap &= ~(Snap.CellLength | Snap.StraightDirection | Snap.GuideLines | Snap.ZoneGrid | Snap.ContourLines);
            tool.selectedSnap |= Snap.ExistingGeometry;
            void SetElevation(float h) { tool.elevation = h; s_DesiredElevation(tool) = h; }
            SetElevation(elev[0]);
            yield return new WaitFrames(3);

            int built = 0;
            Exception fail = null;
            // Exact grid (playtest, playbook "straight roads exactly straight"): a click on an existing road a few metres
            // from one of its nodes (often a split node the game put into a long straight road) would snap to that node, and the
            // new street runs skewed. Such a click joins the road exactly where it was asked to (node snapping off for that click).
            bool OffNodeOnEdge(float3 p)
            {
                var near = Scan.Nets(p.xz, 14f, nodes: true);
                bool onEdge = near.Any(e => em.HasComponent<Edge>(e) && Scan.DistanceToCurve(e, p.xz) < 1.5f);
                if (!onEdge) return false;
                float nodeDist = near.Where(e => em.HasComponent<Game.Net.Node>(e)).Select(e => math.distance(em.GetComponentData<Game.Net.Node>(e).m_Position.xz, p.xz)).DefaultIfEmpty(99f).Min();
                return nodeDist > 0.5f && nodeDist < 14f;
            }
            bool exactJoin = mode != "curve" && Scan.NetLayer(G.EntityOf(prefab)) == "road";
            // first point: hover and click to start
            yield return Driver.Glide(pts[0]);
            var snap0 = tool.selectedSnap;
            if (exactJoin && OffNodeOnEdge(pts[0])) { tool.selectedSnap &= ~Snap.NetNode; ctx.Note("start joins the road exactly at the point (no snap to the nearby node)"); }
            var start = Driver.ClickCheckedSafe(ctx, "start the road here", e => fail = e);
            yield return start;
            tool.selectedSnap = snap0;
            if (fail == null)
                for (int i = 1; i < pts.Count; i++)
                {
                    SetElevation(elev[i]);
                    bool finishing = mode != "curve" || i % 2 == 0;
                    // a control point, or a raised click that isn't meant to join anything, must not snap onto a road below
                    // (snapping takes that road's height and the piece drops onto it)
                    bool free = !finishing || (math.abs(elev[i]) > 2f && !(i == pts.Count - 1 && joined[pts.Count - 1]));
                    var snapWas = tool.selectedSnap;
                    if (free) tool.selectedSnap &= ~Snap.ExistingGeometry;
                    else if (exactJoin && finishing && OffNodeOnEdge(pts[i])) { tool.selectedSnap &= ~Snap.NetNode; ctx.Note($"point {i} joins the road exactly (no snap to the nearby node)"); }
                    yield return Driver.Glide(pts[i], speedMps: 160);
                    yield return Driver.ClickCheckedSafe(ctx, finishing ? $"build segment {built + 1}" : "place the curve control point", e => fail = e);
                    tool.selectedSnap = snapWas;
                    if (fail != null) break;
                    if (finishing) { built++; yield return new WaitSeconds(0.25f); }
                }
            SetElevation(0);
            // break the chain like a player (right-click) and leave the tool
            if (VirtualInput.CancelAllowed) yield return Driver.Click(Btn.Cancel);
            yield return Driver.End();

            yield return new WaitFrames(4);
            var after = SegmentsNear(pts, prefab).Where(e => !before.Contains(e)).ToList();
            // geometry check: where two new pieces of a curved route meet, they must continue smoothly (no kinks)
            var kinks = new List<string>();
            // existing roads must keep their ends (a split at a join keeps both old ends as nodes; a bent or cut road doesn't)
            var changed = new List<string>();
            var endsNow = new List<float3>();
            foreach (var e in Scan.Nets(Args.Center(pts).xz, Args.Radius(pts) + 120).Where(e => em.HasComponent<Edge>(e))) { var bz0 = em.GetComponentData<Curve>(e).m_Bezier; endsNow.Add(bz0.a); endsNow.Add(bz0.d); }
            foreach (var kv in existing)
            {
                bool alive = G.Alive(kv.Key) && em.HasComponent<Curve>(kv.Key);
                if (alive)
                {
                    var bz0 = em.GetComponentData<Curve>(kv.Key).m_Bezier;
                    bool same = math.distance(bz0.a, kv.Value.a) < 4f && math.distance(bz0.d, kv.Value.d) < 4f || math.distance(bz0.a, kv.Value.d) < 4f && math.distance(bz0.d, kv.Value.a) < 4f;   // nodes may settle a little
                    if (same) continue;
                    // split at a join: the piece is shorter but still lies on its old line
                    bool OnOld(float3 q) { float best = float.MaxValue; for (int k = 0; k <= 64; k++) best = math.min(best, math.distance(Colossal.Mathematics.MathUtils.Position(kv.Value.bz, k / 64f).xz, q.xz)); return best < 4f; }
                    if (OnOld(bz0.a) && OnOld(bz0.d) && OnOld(Colossal.Mathematics.MathUtils.Position(bz0, 0.5f))) continue;
                }
                // replaced (split or merged by the game): fine while its old line is still fully covered by road
                bool covered = Enumerable.Range(0, 9).All(k => { var q = Colossal.Mathematics.MathUtils.Position(kv.Value.bz, k / 8f).xz; return Scan.Nets(q, 6).Any(x => G.Alive(x) && em.HasComponent<Edge>(x) && Scan.NetLayer(G.PrefabOf(x)) == layerS && Scan.DistanceToCurve(x, q) < 4f); });
                if (alive || !covered) changed.Add($"{kv.Value.name} {Ids.Of(kv.Key)} ({kv.Value.a.x:0},{kv.Value.a.z:0})-({kv.Value.d.x:0},{kv.Value.d.z:0})");
            }
            if (changed.Count > 0) ctx.Note("ERROR: this build bent or cut existing road(s): " + string.Join(", ", changed) + " - restore them (bulldoze the new pieces and redraw the old road, or load the last save)");
            if (mode != "straight" && after.Count > 0)
            {
                var ends = new Dictionary<Entity, List<float2>>();
                // the new pieces plus the existing pieces they join (a join must be smooth too)
                var touched = new HashSet<Entity>(after);
                foreach (var e in after) { var ed0 = em.GetComponentData<Edge>(e); foreach (var n0 in new[] { ed0.m_Start, ed0.m_End }) if (em.HasBuffer<ConnectedEdge>(n0)) foreach (var ce in em.GetBuffer<ConnectedEdge>(n0, true)) if (Scan.NetLayer(G.PrefabOf(ce.m_Edge)) == Scan.NetLayer(pfEntity)) touched.Add(ce.m_Edge); }
                foreach (var e in touched)
                {
                    var ed = em.GetComponentData<Edge>(e); var bz = em.GetComponentData<Curve>(e).m_Bezier;
                    foreach (var (n, d) in new[] { (ed.m_Start, math.normalizesafe(bz.b.xz - bz.a.xz)), (ed.m_End, math.normalizesafe(bz.c.xz - bz.d.xz)) })
                    { if (!ends.TryGetValue(n, out var l)) ends[n] = l = new List<float2>(); l.Add(d); }
                }
                foreach (var kv in ends.Where(k => k.Value.Count == 2))
                {
                    float dev = math.degrees(math.acos(math.clamp(math.dot(kv.Value[0], -kv.Value[1]), -1, 1)));
                    if (dev > 8f && em.HasComponent<Game.Net.Node>(kv.Key) && em.GetBuffer<ConnectedEdge>(kv.Key, true).Length == 2) { var np = em.GetComponentData<Game.Net.Node>(kv.Key).m_Position; kinks.Add($"({np.x:0},{np.z:0}) {dev:0} deg"); ctx.Note($"warning: the route kinks {dev:0} deg at ({np.x:0},{np.z:0}): not a smooth curve (mode smooth with the ends on the roads gives tangent joins)"); }
                }
            }
            // too steep: grade the ground along the rest of the route with the terrain tool, then try that part once more
            // terrain grading only for ground-level routes on dry land: never under a bridge/raised route or in water
            bool wetRoute = pts.Skip(built).Any(q => G.WaterDepth(q.x, q.z) > 0.05f) || Enumerable.Range(1, pts.Count - 1).Skip(built).Any(i => Enumerable.Range(1, 9).Any(k => { var q = math.lerp(pts[i - 1].xz, pts[i].xz, k / 10f); return G.WaterDepth(q.x, q.y) > 0.05f; }));
            if (fail != null && fail.Message.Contains("SteepSlope") && (baseElev != 0 || raisedRoute || wetRoute || elev.Any(x => math.abs(x) > 2f))) ctx.Note("not grading the terrain: the route is raised/underground or crosses water (terrain is never piled into water)");
            else if (fail != null && fail.Message.Contains("SteepSlope") && r.Bool("autoGrade", true) && mode != "curve" && built < pts.Count - 1)
            {
                var rest = pts.Skip(built).Select(q => new { x = q.x, z = q.z }).ToList();
                var go = new Sub.Outcome();
                yield return Sub.Run("/build/terrain/prep", new { prefab = prefab.name, points = rest }, ctx, go);
                if (go.Ok)
                {
                    ctx.Note($"graded the ground from ({rest[0].x:0},{rest[0].z:0}) and retried");
                    var ro = new Sub.Outcome();
                    yield return Sub.Run("/build/net", new { prefab = prefab.name, points = rest, mode, elevation = baseElev, straighten = false, autoGrade = false, skipExisting = false, autoPipes = r.Bool("autoPipes", true) }, ctx, ro);
                    if (ro.Ok) { fail = null; after = SegmentsNear(pts, prefab).Where(e => !before.Contains(e)).ToList(); built = pts.Count - 1; }
                    else ctx.Note("still failing after grading: " + ro.Message);
                }
                else ctx.Note("terrain grading failed: " + go.Message);
            }
            // a curved route that fails half-way is removed again (a stub in the air helps nobody); rollback=false keeps it
            if (fail != null && after.Count > 0 && r.Bool("rollback", mode != "straight"))
            {
                var rb = new Sub.Outcome();
                yield return Sub.Run("/build/bulldoze", new { targets = after.Where(G.Alive).Select(Ids.Of).ToArray() }, ctx, rb);
                ctx.Note(rb.Ok ? $"rolled back the {after.Count} piece(s) built before the failure" : "rollback failed: " + rb.Message);
                after = after.Where(G.Alive).ToList();
            }
            if (fail != null)
            {
                var ae = fail as ApiException;
                throw new ApiException(ae?.Status ?? 500, $"{fail.Message} (built {built} of {(mode == "curve" ? (pts.Count - 1) / 2 : pts.Count - 1)} segments before stopping)", new { feedback = ae?.Details, newSegments = after.Select(Scan.DescribeNet).ToList(), log = ctx.Log });
            }
            // roads without built-in water/sewage pipes (gravel roads, some bridges) leave homes along them dry:
            // lay a combined pipe along the same route so the network continues
            float routeLen = 0; for (int i = 1; i < routePts.Count; i++) routeLen += math.distance(routePts[i - 1].xz, routePts[i].xz);
            bool highway = prefab.name.IndexOf("Highway", StringComparison.OrdinalIgnoreCase) >= 0 || em.HasComponent<BridgeData>(pfEntity);
            if (Scan.NetLayer(pfEntity) == "road" && r.Bool("autoPipes", !highway && routeLen < 800))
            {
                bool hasPipes = em.HasComponent<WaterPipeConnectionData>(pfEntity) && em.GetComponentData<WaterPipeConnectionData>(pfEntity).m_FreshCapacity > 0;
                var pipe = G.FindPrefab<NetPrefab>("Combined Small Pipe", false);
                if (!hasPipes && pipe != null && !G.IsLocked(pipe))
                {
                    ctx.Note($"{prefab.name} carries no water/sewage pipes: laying a Combined Small Pipe along it");
                    var po = new Sub.Outcome();
                    yield return Sub.Run("/build/net", new { prefab = pipe.name, points = routePts.Select(q => new { x = q.x, z = q.z }).ToList(), mode, snap = "exact", autoPipes = false }, ctx, po);
                    if (!po.Ok) ctx.Note("warning: could not lay the pipe along it: " + po.Message);
                }
                else if (!hasPipes) ctx.Note($"warning: {prefab.name} carries no water/sewage pipes; buildings along it need a separate pipe");
            }
            // the finished route must be continuous: every inner click point has a node joining two pieces
            var gaps = new List<string>();
            if (mode != "curve" && mode != "continuous")   // curved modes don't pass through their control points
                for (int i = 1; i < pts.Count - 1; i++)
                {
                    var q = pts[i];
                    bool joinedHere = Scan.Nets(q.xz, 16, nodes: true).Any(n => em.HasComponent<Game.Net.Node>(n) && em.HasBuffer<ConnectedEdge>(n) && em.GetBuffer<ConnectedEdge>(n, true).Length >= 2
                                       && math.distance(em.GetComponentData<Game.Net.Node>(n).m_Position.xz, q.xz) < 14f);   // the tool may snap a click ~10 m to a nearby feature
                    bool onSeg = Scan.Nets(q.xz, 16).Any(e => em.HasComponent<Edge>(e) && Scan.DistanceToCurve(e, q.xz) < (Scan.NetLayer(pfEntity).StartsWith("power") ? 12f : 3f));   // pylons go where the game puts them
                    if (!joinedHere && !onSeg) gaps.Add($"({q.x:0},{q.z:0})");
                }
            if (gaps.Count > 0) ctx.Note("warning: the built route has gaps at " + string.Join(", ", gaps) + " - a piece is missing there");
            if (Film(r)) dir?.Play(ShotFactory.ForBuild("road", pts, Args.Radius(pts)));
            yield return new { ok = gaps.Count == 0 && kinks.Count == 0 && changed.Count == 0, prefab = prefab.name, segmentsBuilt = built, gaps, kinks, changedExisting = changed, newSegments = after.Select(Scan.DescribeNet).ToList(), log = ctx.Log };
        }

        /// <summary>
        /// A straight route crossing water becomes a bridge like a player builds it: ground-level ends, a ramp up on each
        /// shore, and the span over the water at bridge height (extra points are inserted where the ramps end).
        /// </summary>
        static void AutoBridge(List<float3> pts, List<float> elev, float h, JobContext ctx)
        {
            var dist = new List<float> { 0 };
            for (int i = 1; i < pts.Count; i++) dist.Add(dist[i - 1] + math.distance(pts[i - 1].xz, pts[i].xz));
            float total = dist[dist.Count - 1];
            float3 At(float d) { int i = 1; while (i < dist.Count - 1 && dist[i] < d) i++; float t = (d - dist[i - 1]) / math.max(0.01f, dist[i] - dist[i - 1]); var p = math.lerp(pts[i - 1], pts[i], math.saturate(t)); return G.Ground(p.x, p.z); }
            float first = -1, last = -1;
            // water under any part of the road's width counts (a pond beside the centreline still floods the edge)
            bool Wet(float d)
            {
                var p = At(d); var q = At(math.min(total, d + 2f)); var dir = math.normalizesafe(q.xz - p.xz); if (math.lengthsq(dir) < 0.5f) dir = new float2(1, 0);
                var side = new float2(-dir.y, dir.x);
                foreach (float o in new[] { 0f, -12f, 12f }) if (G.WaterDepth(p.x + side.x * o, p.z + side.y * o) > 0.2f) return true;
                return false;
            }
            for (float d = 0; d <= total; d += 4f) if (Wet(d)) { if (first < 0) first = d; last = d; }
            if (first < 0) return;
            // the route runs into the water and ends there (no far shore): stop it at the shore instead of a bridge to nowhere
            if (last >= total - 6f || first <= 6f)
            {
                bool endWet = last >= total - 6f;
                // the dry stretch next to the land end: from 8 m before the first wet spot (or after the last one)
                float keepTo = endWet ? first - 8f : last + 8f;
                if ((endWet ? keepTo : total - keepTo) < 12f) throw new ApiException(422, "the route lies in the water: start and end it on land (or give elevation for a bridge between two shores)");
                var np2 = new List<float3>(); var ne2 = new List<float>();
                if (endWet) { for (int i = 0; i < pts.Count && dist[i] < keepTo; i++) { np2.Add(pts[i]); ne2.Add(elev[i]); } np2.Add(At(keepTo)); ne2.Add(0); }
                else { np2.Add(At(keepTo)); ne2.Add(0); for (int i = 0; i < pts.Count; i++) if (dist[i] > keepTo) { np2.Add(pts[i]); ne2.Add(elev[i]); } }
                pts.Clear(); pts.AddRange(np2); elev.Clear(); elev.AddRange(ne2);
                ctx.Note($"the route {(endWet ? "ends" : "starts")} in the water: stopped it at the shore ({(endWet ? pts[pts.Count - 1] : pts[0]).x:0},{(endWet ? pts[pts.Count - 1] : pts[0]).z:0}) instead of building a bridge to nowhere");
                return;
            }
            // ship lanes under the route need a high deck (tested: 22-45 m too low, 60 m clears)
            bool seaway = Scan.Nets(Args.Center(pts).xz, Args.Radius(pts) + 800).Any(e => G.EM.HasComponent<Edge>(e) && (G.NameOfPrefabOf(e) ?? "").IndexOf("Seaway", StringComparison.OrdinalIgnoreCase) >= 0
                                     && Enumerable.Range(0, 41).Any(k => Scan.DistanceToCurve(e, At(total * k / 40f).xz) < 30f));
            if (seaway && h < 60f) { h = 60f; ctx.Note("a ship lane runs under the route: raising the bridge to 60 m for clearance"); }
            float ramp = math.max(30f, h / 0.12f);   // keep the ramp gentle enough for the road's slope limit
            if (first < ramp * 0.5f || total - last < ramp * 0.5f)
                ctx.Note($"warning: the water starts only {math.min(first, total - last):0} m from an end of the route, but a {h:0} m high bridge needs about {ramp * 0.5f:0} m of ramp on land: start/end the road further back from the water (or build the bridge elevated end to end)");
            float a = math.max(8f, first - ramp * 0.5f), b = math.min(total - 8f, last + ramp * 0.5f);
            if (b - a < 8f) return;
            // new click list: original points outside the span at ground level, span ends + original points inside it elevated
            var np = new List<float3>(); var ne = new List<float>();
            for (int i = 0; i < pts.Count; i++)
            {
                if (dist[i] > a && (i == 0 || dist[i - 1] < a)) { np.Add(At(a)); ne.Add(h); }
                if (dist[i] > b && (i == 0 || dist[i - 1] < b)) { np.Add(At(b)); ne.Add(h); }
                np.Add(pts[i]); ne.Add(dist[i] > a && dist[i] < b ? h : 0f);
            }
            pts.Clear(); pts.AddRange(np); elev.Clear(); elev.AddRange(ne);
            ctx.Note($"the route crosses water for {last - first + 4:0} m: building it as a bridge {h:0} m up, with ramps on both shores (pass elevation to override, autoBridge=false to disable)");
        }

        /// <summary>Problems of a planned route against what stands there: same-level overlaps with other roads/tracks,
        /// too little vertical clearance where it crosses one, pillars of raised roads in its way.</summary>
        static List<string> Preflight(List<float3> pts, List<float> elev, string mode, Entity pf, Func<float2, float> surface)
        {
            var em = G.EM; var res = new List<string>();
            float hw = em.HasComponent<NetGeometryData>(pf) ? em.GetComponentData<NetGeometryData>(pf).m_DefaultWidth / 2 : 6f;
            // the planned centre line with heights (curve mode: quadratic pieces start/control/end)
            var line = new List<(float2 p, float y)>();
            float Y(int i) => surface(pts[i].xz) + elev[i];
            if (mode == "curve")
                for (int i = 0; i + 2 < pts.Count; i += 2)
                    for (int k = 0; k <= 12; k++)
                    {
                        float t = k / 12f; var p = (1 - t) * (1 - t) * pts[i].xz + 2 * (1 - t) * t * pts[i + 1].xz + t * t * pts[i + 2].xz;
                        line.Add((p, math.lerp(Y(i), Y(i + 2), t)));
                    }
            else
                for (int i = 1; i < pts.Count; i++)
                {
                    int n = math.max(1, (int)(math.distance(pts[i - 1].xz, pts[i].xz) / 6f));
                    for (int k = 0; k <= n; k++) { float t = (float)k / n; line.Add((math.lerp(pts[i - 1].xz, pts[i].xz, t), math.lerp(Y(i - 1), Y(i), t))); }
                }
            // places the route is meant to join (its click points on existing nodes/roads): no conflict there
            // (the ends, and in-between clicks on existing nodes; never curve control points)
            var joins = pts.Select((p, i) => (q: p.xz, i)).Where(x => !(mode == "curve" && x.i % 2 == 1)).Where(x => Scan.Nets(x.q, 8, nodes: true).Any(n => em.HasComponent<Game.Net.Node>(n) && math.distance(em.GetComponentData<Game.Net.Node>(n).m_Position.xz, x.q) < 6f)
                                                          || (x.i == 0 || x.i == pts.Count - 1) && Scan.Nets(x.q, 12).Any(e => em.HasComponent<Edge>(e) && Scan.DistanceToCurve(e, x.q) < 8f)).Select(x => x.q).ToList();
            // the pieces met at those joins (only they may touch the route there)
            var joinNets = new HashSet<Entity>();
            foreach (var q in joins)
                foreach (var x in Scan.Nets(q, 14, nodes: true))
                {
                    if (em.HasComponent<Game.Net.Node>(x) && math.distance(em.GetComponentData<Game.Net.Node>(x).m_Position.xz, q) < 6f && em.HasBuffer<ConnectedEdge>(x)) foreach (var ce in em.GetBuffer<ConnectedEdge>(x, true)) joinNets.Add(ce.m_Edge);
                    else if (em.HasComponent<Edge>(x) && Scan.DistanceToCurve(x, q) < 8f) joinNets.Add(x);
                }
            var c0 = line.Aggregate(float2.zero, (a, l) => a + l.p) / line.Count; float rad = line.Max(l => math.distance(l.p, c0)) + 40;
            var nets = Scan.Nets(c0, rad).Where(e => em.HasComponent<Edge>(e) && !em.HasComponent<Game.Common.Owner>(e) && Scan.NetLayer(G.PrefabOf(e)) is string ly && (ly == "road" || ly.Contains("track"))).ToList();
            var seen = new HashSet<Entity>();
            foreach (var (p, y) in line)
            {
                bool nearJoin = joins.Any(j => math.distance(j, p) < 80f);   // a ramp tapering off/onto the joined road runs beside it for a while
                foreach (var e in nets)
                {
                    if (seen.Contains(e) || nearJoin && joinNets.Contains(e)) continue;
                    float ow = em.HasComponent<NetGeometryData>(G.PrefabOf(e)) ? em.GetComponentData<NetGeometryData>(G.PrefabOf(e)).m_DefaultWidth / 2 : 6f;
                    if (Scan.DistanceToCurve(e, p) > hw + ow - 1f) continue;
                    var bz = em.GetComponentData<Curve>(e).m_Bezier; float bt = 0, bd = float.MaxValue;
                    for (float t = 0; t <= 1.0001f; t += 0.02f) { float d = math.distance(Colossal.Mathematics.MathUtils.Position(bz, t).xz, p); if (d < bd) { bd = d; bt = t; } }
                    float oy = Colossal.Mathematics.MathUtils.Position(bz, bt).y, dy = y - oy;
                    if (math.abs(dy) >= 7.5f)
                    {
                        // raised and running lengthwise above another road: its automatic pillars would land on that road
                        int lj = line.FindIndex(l => l.p.Equals(p)); var rdl = math.normalizesafe(line[math.min(lj + 1, line.Count - 1)].p - line[math.max(lj - 1, 0)].p);
                        if (dy > 0 && math.abs(math.dot(rdl, math.normalizesafe(Colossal.Mathematics.MathUtils.Tangent(bz, bt).xz))) > 0.9f && Scan.DistanceToCurve(e, p) < ow - 1f && !nearJoin)
                        { seen.Add(e); res.Add($"raised route runs lengthwise above {G.NameOfPrefabOf(e)} {Ids.Of(e)} at ({p.x:0},{p.y:0}): its pillars would land on that road - offset it beside the road"); }
                        continue;   // passes over/under with room
                    }
                    // a ground road crossing another ground road at an angle just makes a junction: fine (highways are guarded elsewhere)
                    int li = line.FindIndex(l => l.p.Equals(p)); var rd = math.normalizesafe(line[math.min(li + 1, line.Count - 1)].p - line[math.max(li - 1, 0)].p);
                    float cosA = math.abs(math.dot(rd, math.normalizesafe(Colossal.Mathematics.MathUtils.Tangent(bz, bt).xz)));
                    if (math.abs(dy) < 2f && cosA < 0.85f && Scan.NetLayer(G.PrefabOf(e)) == Scan.NetLayer(pf)) continue;
                    seen.Add(e);
                    res.Add(math.abs(dy) < 2f
                        ? $"{G.NameOfPrefabOf(e)} {Ids.Of(e)} at ({p.x:0},{p.y:0}) is on the same level (would overlap it)"
                        : $"{G.NameOfPrefabOf(e)} {Ids.Of(e)} at ({p.x:0},{p.y:0}) is only {math.abs(dy):0} m {(dy > 0 ? "below" : "above")} (needs ~8 m: {(dy > 0 ? $"raise this route to {oy + 8 - surface(p):0} m there" : $"lower it to {oy - 8 - surface(p):0} m there")})");
                }
            }
            // hand-placed curve pieces must continue smoothly: at each shared end, the tangents in and out must line up
            if (mode == "curve")
                for (int i = 2; i + 1 < pts.Count; i += 2)
                {
                    float dev = math.degrees(math.acos(math.clamp(math.dot(math.normalizesafe(pts[i].xz - pts[i - 1].xz), math.normalizesafe(pts[i + 1].xz - pts[i].xz)), -1, 1)));
                    if (dev > 8f) res.Add($"the curve pieces meet with a {dev:0} deg kink at ({pts[i].x:0},{pts[i].z:0}) (control points not in line): use mode smooth (corner points + cornerRadius) for clean tangent arcs");
                }
            // an end that branches off the middle of a road at a shallow angle overlaps it (the game refuses); a node is needed there
            foreach (var (i0, i1) in new[] { (0, 1), (pts.Count - 1, pts.Count - 2) })
            {
                var q = pts[i0].xz;
                if (Scan.Nets(q, 8, nodes: true).Any(n => em.HasComponent<Game.Net.Node>(n) && math.distance(em.GetComponentData<Game.Net.Node>(n).m_Position.xz, q) < 6f)) continue;
                var seg = Scan.Nets(q, 8).FirstOrDefault(e => em.HasComponent<Edge>(e) && Scan.DistanceToCurve(e, q) < 4f);
                if (seg == Entity.Null) continue;
                var bz = em.GetComponentData<Curve>(seg).m_Bezier; float bt = 0, bd = float.MaxValue;
                for (float t = 0; t <= 1.0001f; t += 0.02f) { float d = math.distance(Colossal.Mathematics.MathUtils.Position(bz, t).xz, q); if (d < bd) { bd = d; bt = t; } }
                float c = math.abs(math.dot(math.normalizesafe(pts[i1].xz - q), math.normalizesafe(Colossal.Mathematics.MathUtils.Tangent(bz, bt).xz)));
                if (c > 0.978f) res.Add($"the {(i0 == 0 ? "start" : "end")} at ({q.x:0},{q.y:0}) branches off the middle of {G.NameOfPrefabOf(seg)} {Ids.Of(seg)} at {math.degrees(math.acos(c)):0} deg, which overlaps it: leave it at 10-25 deg (mode smooth does that: branchAngle)");
            }
            // a raised click gets a pillar right under it (the game even previews one under a curve's control click):
            // none may stand on a road, track or ship lane
            if (Scan.NetLayer(pf) is string myLy && !myLy.Contains("pipe"))
                for (int i = 0; i < pts.Count; i++)
                    if (elev[i] > 3f && !joins.Any(j => math.distance(j, pts[i].xz) < 6f) && !PillarFree(pts[i].xz))
                        res.Add($"a pillar would stand on a road at click {i} ({pts[i].x:0},{pts[i].z:0}) - move that point off the road (between the roads below)");
            // pillars of raised roads standing in the route's way (only matters near the ground)
            foreach (var o in Scan.Objects(c0, rad).Where(o => (G.NameOfPrefabOf(o) ?? "").IndexOf("Pillar", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                var op = em.GetComponentData<Game.Objects.Transform>(o).m_Position;
                foreach (var (p, y) in line)
                    if (math.distance(op.xz, p) < hw + 3f && y - surface(p) < 12f && !joins.Any(j => math.distance(j, p) < 25f))
                    { res.Add($"pillar {G.NameOfPrefabOf(o)} {Ids.Of(o)} at ({op.x:0},{op.z:0}) stands in the way"); break; }
            }
            return res;
        }

        /// <summary>Direction an existing road runs at p (pointing roughly along 'toward'), or null when p isn't on a road.</summary>
        static float2? RoadDirAt(float2 p, float2 toward)
        {
            var em = G.EM;
            var seg = Scan.Nets(p, 10).Where(e => em.HasComponent<Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == "road" && Scan.DistanceToCurve(e, p) < 6f).OrderBy(e => Scan.DistanceToCurve(e, p)).FirstOrDefault();
            if (seg == Entity.Null) return null;
            var bz = em.GetComponentData<Curve>(seg).m_Bezier; float bt = 0, bd = float.MaxValue;
            for (float t = 0; t <= 1.0001f; t += 0.02f) { float d = math.distance(Colossal.Mathematics.MathUtils.Position(bz, t).xz, p); if (d < bd) { bd = d; bt = t; } }
            var tan = math.normalizesafe(Colossal.Mathematics.MathUtils.Tangent(bz, bt).xz);
            // at the road's loose end the new road continues it (points away from the road); mid-road it merges along it
            bool atStart = bt < 0.02f, atEnd = bt > 0.98f;
            var d0 = atStart ? -tan : atEnd ? tan : (math.dot(tan, toward) >= 0 ? tan : -tan);
            return d0;
        }

        /// <summary>Corner polyline -> curve-mode clicks: straight legs (control at the middle) and, at each corner, a circular
        /// arc of the given radius (shrunk to fit short legs) one curve-tool piece per quarter circle, tangent to both legs.</summary>
        /// <summary>A spot where a pillar can stand: no road, track or ship lane within reach (pipes and cables don't matter).</summary>
        static bool PillarFree(float2 q)
        {
            var em = G.EM;
            return !Scan.Nets(q, 40).Any(e => em.HasComponent<Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) is string ly && !ly.Contains("pipe") && !ly.StartsWith("power")
                && Scan.DistanceToCurve(e, q) < (em.HasComponent<NetGeometryData>(G.PrefabOf(e)) ? em.GetComponentData<NetGeometryData>(G.PrefabOf(e)).m_DefaultWidth / 2 : 8f) + 6f);
        }

        static List<float3> Fillet(List<float3> P, float R, JobContext ctx, Func<float2, bool> pillarOk = null)
        {
            var res = new List<float2> { P[0].xz }; float2 cur = P[0].xz; int shrunk = 0, pillars = 0;
            // the control click of a straight piece can sit anywhere on it: raised routes keep it off roads too (the game previews a pillar there)
            void Piece(float2 to)
            {
                var c = (cur + to) / 2;
                if (pillarOk != null) foreach (float t in new[] { 0.5f, 0.4f, 0.6f, 0.3f, 0.7f, 0.2f, 0.8f }) { var q = math.lerp(cur, to, t); if (pillarOk(q)) { c = q; break; } }
                res.Add(c); res.Add(to); cur = to;
            }
            void Straight(float2 to)
            {
                if (math.distance(cur, to) < 1f) return;
                if (pillarOk != null)
                    // raised: break the leg into pieces of at most ~70 m whose ends (pillars) stand off the roads below
                    while (math.distance(cur, to) > 90f)
                    {
                        var dir = math.normalizesafe(to - cur); float2? stop = null;
                        foreach (float d in new[] { 70f, 60f, 80f, 50f, 40f, 30f })
                        { var q = cur + dir * d; if (math.distance(q, to) > 25f && pillarOk(q)) { stop = q; break; } }
                        if (stop == null) break;
                        Piece(stop.Value); pillars++;
                    }
                Piece(to);
            }
            for (int i = 1; i < P.Count - 1; i++)
            {
                float2 b = P[i].xz, u = math.normalizesafe(cur - b), v = math.normalizesafe(P[i + 1].xz - b);
                float inner = math.acos(math.clamp(math.dot(u, v), -1, 1)), turn = math.PI - inner;
                if (math.degrees(turn) < 2f || R * turn < 12f) continue;   // practically straight, or an arc too short to build: no corner
                float d = R * math.tan(turn / 2), maxD = 0.45f * math.min(math.distance(cur, b), math.distance(P[i + 1].xz, b));
                float rr = R; if (d > maxD) { d = maxD; rr = d / math.tan(turn / 2); shrunk++; }
                float2 t1 = b + u * d, t2 = b + v * d, o = b + math.normalizesafe(u + v) * (rr / math.sin(inner / 2));
                Straight(t1);
                float a1 = math.atan2(t1.y - o.y, t1.x - o.x), a2 = math.atan2(t2.y - o.y, t2.x - o.x);
                float sweep = a2 - a1; while (sweep > math.PI) sweep -= 2 * math.PI; while (sweep < -math.PI) sweep += 2 * math.PI;
                int n = math.max(1, (int)math.ceil(math.abs(math.degrees(sweep)) / 90f)); float step = sweep / n;
                for (int k = 0; k < n; k++)
                {
                    float mid = a1 + step * (k + 0.5f), end = a1 + step * (k + 1);
                    res.Add(o + rr / math.cos(math.abs(step) / 2) * new float2(math.cos(mid), math.sin(mid)));
                    var e = k == n - 1 ? t2 : o + rr * new float2(math.cos(end), math.sin(end));
                    res.Add(e);
                }
                cur = t2;
            }
            Straight(P[P.Count - 1].xz);
            ctx.Note($"smooth route: {P.Count - 2} corner(s) as circular arcs (radius {R:0} m{(shrunk > 0 ? $", {shrunk} reduced to fit short legs" : "")}){(pillars > 0 ? $", {pillars} pillar point(s) placed between the roads below" : "")}");
            return res.Select(q => G.Ground(q.x, q.y)).ToList();
        }

        [Api("POST /build/net/arc", "A true circular arc (cloverleaf loop, ramp curve, roundabout-like ring) of constant radius: drawn like a player drags it: one curve-tool click pair per quarter circle (at most 90 degrees) with its control point where the tangents meet, so the result is a clean circle instead of a wobbly freehand curve. Ends join existing roads like /build/net.",
            Exclusive = true, Args = "prefab; center {x,z}; radius (m); from, to (degrees, 0 = +x/east, 90 = +z); clockwise (default false = counter-clockwise from 'from' to 'to'); elevation (m, default 0) or elevations [start, ..., end] (a height profile spread evenly along the arc); other /build/net args pass through (snap, autoPipes, autoBridge...)")]
        IEnumerator Arc(ApiRequest r, JobContext ctx)
        {
            var c = Args.Point(r, "center").xz; float rad = r.RequireFloat("radius");
            if (rad < 12f) throw new ApiException(400, "radius must be at least 12 m");
            float a0 = r.RequireFloat("from"), a1 = r.RequireFloat("to"); bool cw = r.Bool("clockwise", false);
            float sweep = cw ? -(((a0 - a1) % 360 + 360) % 360) : ((a1 - a0) % 360 + 360) % 360;
            if (math.abs(sweep) < 1f) sweep = cw ? -360f : 360f;
            float2 At(float deg, float rr) => c + rr * new float2(math.cos(math.radians(deg)), math.sin(math.radians(deg)));
            // fewest pieces first (a player's drag); when a click would put a pillar on a road below, retry with more,
            // smaller pieces so the clicks land elsewhere along the same circle
            Sub.Outcome o = null; int n = 0; float step = 0;
            foreach (float maxPiece in new[] { 90f, 60f, 45f, 30f, 22.5f })
            {
                n = math.max(1, (int)math.ceil(math.abs(sweep) / maxPiece)); step = sweep / n;
                var pts = new List<object> { new { x = At(a0, rad).x, z = At(a0, rad).y } };
                for (int i = 0; i < n; i++)
                {
                    float mid = a0 + step * (i + 0.5f), end = a0 + step * (i + 1);
                    var cp = At(mid, rad / math.cos(math.radians(math.abs(step) / 2)));   // where the two end tangents meet
                    pts.Add(new { x = cp.x, z = cp.y }); pts.Add(new { x = At(end, rad).x, z = At(end, rad).y });
                }
                var args = Newtonsoft.Json.Linq.JObject.Parse(r.RawBody ?? "{}");
                foreach (var k in new[] { "center", "radius", "from", "to", "clockwise" }) args.Remove(k);
                args["points"] = Newtonsoft.Json.Linq.JArray.FromObject(pts); args["mode"] = "curve"; args["straighten"] = false;
                // elevations [start, end] (or one per quarter boundary) -> one height per click, linear along the arc
                if (r.Has("elevations"))
                {
                    var ev = r.Get<float[]>("elevations"); int m = pts.Count;
                    args["elevations"] = Newtonsoft.Json.Linq.JArray.FromObject(Enumerable.Range(0, m).Select(i => { float f = (float)i / (m - 1) * (ev.Length - 1); int k = math.min((int)f, ev.Length - 2); return math.lerp(ev[k], ev[k + 1], f - k); }).ToArray());
                }
                o = new Sub.Outcome();
                yield return Sub.Run("/build/net", args, ctx, o);
                if (o.Ok || !(o.Message ?? "").Contains("a pillar would stand on a road")) break;
                ctx.Note($"with {maxPiece:0}-degree pieces a pillar would stand on a road; trying smaller pieces");
            }
            if (!o.Ok) throw new ApiException((o.Error as ApiException)?.Status ?? 422, "arc: " + o.Message, ctx.Log);
            ctx.Note($"circular arc r={rad:0} m, {math.abs(sweep):0} deg in {n} piece(s) of {math.abs(step):0} deg");
            yield return o.Result;
        }

        [Api("POST /build/net/replace", "Change existing segments to another type or add a road upgrade (e.g. 'Medium Road' over a 'Small Road', or upgrades like trees/grass/sound barriers if available as net upgrade prefabs) using the Net Tool's Replace mode, clicking each segment.",
            Exclusive = true, Args = "prefab; segments: [ids] and/or points [{x,z}] on the segments to replace")]
        IEnumerator Replace(ApiRequest r, JobContext ctx)
        {
            var prefab = G.FindPrefab<NetPrefab>(r.Require("prefab"));
            var targets = new List<float3>();
            if (r.Has("segments"))
                foreach (var id in r.Get<string[]>("segments"))
                {
                    var e = G.RequireEntity(id, "segment");
                    var c = G.EM.GetComponentData<Curve>(e).m_Bezier;
                    targets.Add(Colossal.Mathematics.MathUtils.Position(c, 0.5f));
                }
            if (r.Has("points")) targets.AddRange(Args.Points(r));
            if (targets.Count == 0) throw new ApiException(400, "give segments (ids) or points on them");
            // fences and sound barriers aren't road upgrades: they are drawn as their own line beside the road
            if (G.EM.HasComponent<FenceData>(G.EntityOf(prefab)) && r.Has("segments"))
            {
                string side = r.Str("side", "both"); int drawn = 0; var fails = new List<string>();
                foreach (var id in r.Get<string[]>("segments"))
                {
                    var e = G.RequireEntity(id, "segment"); var em2 = G.EM;
                    var bz = em2.GetComponentData<Curve>(e).m_Bezier;
                    float off = (em2.HasComponent<NetGeometryData>(G.PrefabOf(e)) ? em2.GetComponentData<NetGeometryData>(G.PrefabOf(e)).m_DefaultWidth / 2 : 6f) + 1.5f;
                    foreach (float sgn in side == "left" ? new[] { 1f } : side == "right" ? new[] { -1f } : new[] { 1f, -1f })
                    {
                        var line = new List<object>();
                        foreach (float t in new[] { 0.04f, 0.27f, 0.5f, 0.73f, 0.96f })
                        {
                            var c0 = Colossal.Mathematics.MathUtils.Position(bz, t); var tg = math.normalizesafe(Colossal.Mathematics.MathUtils.Tangent(bz, t).xz);
                            var q = c0.xz + new float2(-tg.y, tg.x) * off * sgn;
                            line.Add(new { x = q.x, z = q.y });
                        }
                        var o = new Sub.Outcome();
                        yield return Sub.Run("/build/net", new { prefab = prefab.name, points = line, mode = "continuous", snap = "exact", autoPipes = false, skipExisting = false, autoBridge = false }, ctx, o);
                        if (o.Ok) drawn++; else fails.Add(o.Message);
                    }
                }
                if (drawn == 0) throw new ApiException(422, $"could not draw {prefab.name} beside these roads: {fails.FirstOrDefault()}");
                if (fails.Count > 0) ctx.Note($"warning: {fails.Count} side(s) could not be drawn: " + string.Join(" | ", fails));
                yield return new { ok = true, prefab = prefab.name, drawnSides = drawn, log = ctx.Log };
                yield break;
            }

            // a bridge stays a bridge: each segment gets the bridge variant of the requested road (or is skipped)
            int done = 0; var blocked = new List<string>();
            var plan = new List<(float3 p, string prefab)>();
            foreach (var p in targets)
            {
                var seg = Scan.Nets(p.xz, 8).Where(e => G.EM.HasComponent<Edge>(e)).OrderBy(e => Scan.DistanceToCurve(e, p.xz)).FirstOrDefault();
                string why = null; var pf = seg != Entity.Null ? KeepBridge(seg, prefab.name, out why) : prefab.name;
                if (pf == null) { blocked.Add(why); continue; }
                plan.Add((p, pf));
            }
            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(Args.Center(targets), Args.Radius(targets) + 60);
            foreach (var grp in plan.GroupBy(x => x.prefab))
            {
                yield return Driver.SelectPrefab(G.FindPrefab<NetPrefab>(grp.Key), ctx);
                var tool = G.Sys<NetToolSystem>();
                if (tool.actualMode != NetToolSystem.Mode.Replace) tool.mode = NetToolSystem.Mode.Replace;
                yield return new WaitFrames(3);
                // a blocked segment (e.g. the wider road would hit a placed building) is skipped; the rest still get upgraded
                foreach (var (p, _) in grp)
                {
                    Exception fail = null;
                    yield return Driver.Glide(p);
                    yield return Driver.ClickCheckedSafe(ctx, $"replace segment at ({p.x:0},{p.z:0})", e => fail = e);
                    if (fail != null) { blocked.Add(fail.Message); continue; }
                    done++;
                    yield return new WaitSeconds(0.2f);
                }
                if (grp.Key != prefab.name) ctx.Note($"kept {grp.Count()} bridge segment(s) as bridges: used '{grp.Key}'");
            }
            yield return Driver.End();
            if (done == 0 && blocked.Count > 0) throw new ApiException(422, $"no segment could be replaced: {blocked[0]}");
            if (blocked.Count > 0) ctx.Note($"warning: skipped {blocked.Count} blocked segment(s): " + string.Join(" | ", blocked));
            yield return new { ok = true, prefab = prefab.name, replaced = done, skipped = blocked.Count, log = ctx.Log };
        }

        /// <summary>
        /// The prefab to use when replacing this segment with 'wanted': a bridge segment needs a bridge prefab of that road
        /// ("Truss Arch Bridge - Highway Twoway - 2 Lanes" for "Highway Twoway - 2 lanes"), or it would drop to the water.
        /// Null (with why) when there is no such bridge variant.
        /// </summary>
        public static string KeepBridge(Entity seg, string wanted, out string why)
        {
            var em = G.EM; why = null;
            var oldPf = G.PrefabOf(seg);
            var wantedE = G.EntityOf(G.FindPrefab<NetPrefab>(wanted));
            if (!em.HasComponent<BridgeData>(oldPf) || em.HasComponent<BridgeData>(wantedE)) return wanted;
            string oldName = G.PrefabName(oldPf) ?? ""; int cut = oldName.IndexOf(" - ", StringComparison.Ordinal);
            string family = cut > 0 ? oldName.Substring(0, cut) : oldName;
            string best = null;
            foreach (var (name, e, p) in G.AllPrefabs())
            {
                if (!(p is NetPrefab) || !em.HasComponent<BridgeData>(e) || G.IsLocked(e)) continue;
                if (!name.EndsWith(" - " + wanted, StringComparison.OrdinalIgnoreCase)) continue;
                if (name.StartsWith(family + " - ", StringComparison.OrdinalIgnoreCase)) return name;   // same bridge style
                best = best ?? name;
            }
            if (best == null) why = $"segment {Ids.Of(seg)} is a bridge ({oldName}) and there is no unlocked bridge version of '{wanted}': kept it";
            return best;
        }

        /// <summary>
        /// Make a straight chain exactly straight: if all points are within ~10 m of the line first->last, project them onto
        /// it. If that line is within 4 degrees of the direction of nearby roads (or perpendicular), rotate it about the
        /// first point to be exactly parallel, unless the last point sits on an existing node/road (then keep it).
        /// </summary>
        static string Straighten(List<float3> pts, bool alignToGrid)
        {
            float2 a = pts[0].xz, b = pts[pts.Count - 1].xz;
            float len = math.distance(a, b); if (len < 1f) return null;
            float2 dir = (b - a) / len;
            for (int i = 1; i < pts.Count - 1; i++)
            {
                float2 d = pts[i].xz - a;
                float off = math.abs(d.x * dir.y - d.y * dir.x);
                if (off > 10f) return null;     // genuinely bent route: leave it alone
            }
            string note = null;
            if (alignToGrid)
            {
                bool endOnNet = Scan.Nets(b, 6).Any(e => G.EM.HasComponent<Edge>(e) && Scan.DistanceToCurve(e, b) < 4f);
                float best = 99f; float2 bestDir = dir;
                foreach (var e in Scan.Nets((a + b) / 2, len / 2 + 300))
                {
                    if (!G.EM.HasComponent<Edge>(e) || Scan.NetLayer(G.PrefabOf(e)) != "road") continue;
                    var c = G.EM.GetComponentData<Curve>(e);
                    float2 sd = math.normalizesafe(c.m_Bezier.d.xz - c.m_Bezier.a.xz);
                    if (math.lengthsq(sd) < 0.5f || math.abs(math.dot(math.normalizesafe(c.m_Bezier.b.xz - c.m_Bezier.a.xz), sd)) < 0.999f) continue;   // skip curves
                    foreach (var cand in new[] { sd, -sd, new float2(-sd.y, sd.x), new float2(sd.y, -sd.x) })
                    {
                        float ang = math.degrees(math.acos(math.clamp(math.dot(cand, dir), -1f, 1f)));
                        if (ang < best) { best = ang; bestDir = cand; }
                    }
                }
                if (best > 0.01f && best < 4f && !endOnNet)
                {
                    dir = bestDir; b = a + dir * len;
                    note = $"aligned the road exactly parallel to the street grid (corrected {best:0.00} deg)";
                }
            }
            for (int i = 1; i < pts.Count; i++)
            {
                float t = i == pts.Count - 1 ? len : math.dot(pts[i].xz - a, dir);
                var q = a + dir * t;
                pts[i] = G.Ground(q.x, q.y);
            }
            return note ?? "points placed exactly on one straight line";
        }

        public static bool Film(ApiRequest r) => r.Has("film") ? r.Bool("film") : (DirectorSystem.Instance?.AutoFilm ?? false);

        static IEnumerable<Entity> SegmentsNear(IList<float3> pts, NetPrefab prefab)
        {
            var pe = G.EntityOf(prefab);
            var c = Args.Center(pts); float rad = Args.Radius(pts) + 30;
            foreach (var e in Scan.Nets(c.xz, rad))
            {
                if (!G.EM.HasComponent<Edge>(e)) continue;
                var p = G.PrefabOf(e);
                if (p != pe) continue;
                var mid = Colossal.Mathematics.MathUtils.Position(G.EM.GetComponentData<Curve>(e).m_Bezier, 0.5f).xz;
                if (DistToPolyline(mid, pts) < 15) yield return e;
            }
        }

        public static float DistToPolyline(float2 p, IList<float3> pts)
        {
            float best = float.MaxValue;
            for (int i = 1; i < pts.Count; i++)
            {
                float2 a = pts[i - 1].xz, b = pts[i].xz, ab = b - a;
                float t = math.saturate(math.dot(p - a, ab) / math.max(1e-4f, math.dot(ab, ab)));
                best = math.min(best, math.distance(p, a + ab * t));
            }
            if (pts.Count == 1) best = math.distance(p, pts[0].xz);
            return best;
        }
    }
}
