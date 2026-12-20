using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Director;
using ClaudeCity.Input;
using ClaudeCity.Query;
using Game.Buildings;
using Game.Objects;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    /// <summary>Placing buildings, service buildings, extensions/upgrades, props, trees and transit stops with the real Object Tool.</summary>
    public sealed class ObjectActions
    {
        [Api("POST /build/place", "Place a building / service building / signature building / prop / transit stop with the real Object Tool, visibly. Road-side buildings automatically snap to face the nearest road (aim next to the road). If the spot is invalid the virtual mouse searches nearby spots (search=true) using the game's own validation, so nothing ends up overlapping. Service upgrades/extensions: pass parent=<building id> and aim next to the parent.",
            Exclusive = true, Args = "prefab; at{x,z}; rotation (deg, only for non-road-snapped objects; 0=facing +z/north); parent (building id, for upgrades); search (default true); searchRadius (m, default 80); requireRoad (default true for buildings); lotPoints [{x,z}] (optional extra polygon points for farm/forest/ore/oil work areas; default keeps the default area); allowOverlap (props/trees: default false = a spot on a road, building, lot, tree or prop moves up to 6 m or is refused); film")]
        IEnumerator Place(ApiRequest r, JobContext ctx)
        {
            var prefab = G.FindPrefab<ObjectPrefab>(r.Require("prefab"));
            if (r.Bool("autoSize", true) && !r.Has("parent"))
            {
                var at0 = r.Token("at") != null ? G.Ground((float)r.Token("at")["x"], (float)r.Token("at")["z"]) : G.Ground(r.Float("x"), r.Float("z"));
                if (ClaudeCity.Coverage.ServicePlanner.PickVariant(prefab, at0, out var why) is ObjectPrefab big) { prefab = big; ctx.Note(why); }
                else if (why != null) ctx.Note(why);
            }
            var pe = G.EntityOf(prefab);
            float3 at;
            if (r.Token("at") != null) { var t = r.Token("at"); at = G.Ground((float)t["x"], (float)t["z"]); }
            else at = G.Ground(r.RequireFloat("x"), r.RequireFloat("z"));
            var em = G.EM;
            // an elevated station sits on its raised track: the station-on-track builder takes out a piece and puts it there
            if (prefab.name.IndexOf("Elevated", StringComparison.OrdinalIgnoreCase) >= 0 && prefab.name.IndexOf("Station", StringComparison.OrdinalIgnoreCase) >= 0 && r.Bool("search", true))
            {
                var so = new Sub.Outcome();
                yield return Sub.Run("/build/transit/station-on-track", new { prefab = prefab.name, at = new { x = at.x, z = at.z }, searchRadius = r.Float("searchRadius", 150), allowDemolish = ctx.AllowDemolish }, ctx, so);
                if (!so.Ok) throw new ApiException((so.Error as ApiException)?.Status ?? 422, so.Message, ctx.Log);
                yield return so.Result; yield break;
            }
            bool isBuilding = em.HasComponent<BuildingData>(pe);
            bool requireRoad = r.Bool("requireRoad", isBuilding);
            float footprint = 16;
            if (em.HasComponent<ObjectGeometryData>(pe)) { var g = em.GetComponentData<ObjectGeometryData>(pe); footprint = math.max(g.m_Size.x, g.m_Size.z); }
            var before = new HashSet<Entity>(Scan.Objects(at.xz, footprint + 120).Where(e => G.PrefabOf(e) == pe));

            // location needs from the game's own data (groundwater, shore, wind, pollution, slope), whoever picked the spot:
            // below the threshold refuse with the reason and the best spot nearby, or take that spot when the search may
            if (!r.Has("parent") && !r.Bool("ignoreNeeds", false))
            {
                var need = SiteNeeds.Check(pe, at);
                if (need?.refuse != null)
                {
                    if (need.alternative != null && r.Bool("search", true) && math.distance(need.alternative.Value.xz, at.xz) <= r.Float("searchRadius", 80) + 40)
                    { ctx.Note($"{need.refuse}: using ({need.alternative.Value.x:0},{need.alternative.Value.z:0}) instead ({need.need} {need.altScore:P0})"); at = need.alternative.Value; }
                    else throw new ApiException(422, need.refuse + (need.alternative != null ? $"; best spot nearby ({need.alternative.Value.x:0},{need.alternative.Value.z:0}), {need.need} {need.altScore:P0}" : "; no acceptable spot nearby"), need.Describe());
                }
                else if (need != null) ctx.Note($"site: {need.need} {need.grade} ({need.score:P0})" + (need.note != null ? "; " + need.note : ""));
            }

            Entity parent = Entity.Null;
            if (r.Has("parent")) { parent = G.RequireEntity(r.Str("parent"), "parent building"); CheckUpgrade(parent, prefab); }

            // a prop or tree aimed at something already standing there (road, path, building, lot, tree, prop) slides to free
            // ground up to 6 m away before the cursor moves, or is refused (playtest: no tree on a tree or a road)
            if (!isBuilding && parent == Entity.Null && !r.Bool("allowOverlap", false) && (!em.HasComponent<PlaceableObjectData>(pe)
                || (em.GetComponentData<PlaceableObjectData>(pe).m_Flags & (Game.Objects.PlacementFlags.RoadEdge | Game.Objects.PlacementFlags.NetObject)) == 0))
            {
                var taken = Scan.Occupancy(at.xz, 20, math.clamp(footprint * 0.25f, 1f, 4f));
                string what = taken(at.xz);
                if (what != null)
                {
                    float3? alt = null;
                    for (float d = 2; d <= 6 && alt == null; d += 2)
                        for (int k = 0; k < 8 && alt == null; k++)
                        {
                            var q = at.xz + d * new float2(math.cos(k * math.PI / 4), math.sin(k * math.PI / 4));
                            if (taken(q) == null) alt = G.Ground(q.x, q.y);
                        }
                    if (alt == null) throw new ApiException(422, $"the spot is already taken by {what}, and nothing within 6 m is free: pick free ground (scan_area) or pass allowOverlap=true");
                    ctx.Note($"the spot was taken by {what}: moved {math.distance(alt.Value.xz, at.xz):0} m to free ground");
                    at = alt.Value;
                }
            }

            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(at, footprint + 40, pitch: 42);
            if (parent != Entity.Null) yield return SelectUpgradeTool(parent, prefab, ctx);
            else yield return Driver.SelectPrefab(prefab, ctx);
            if (r.Has("rotation")) Patch_ObjectToolRotation.PendingYawDeg = r.Float("rotation");
            yield return new WaitFrames(3);

            // candidates: the requested spot first, then free spots from the site finder (checked against water, slope,
            // networks incl. power-line corridors, buildings and pylons BEFORE the cursor goes there)
            var candidates = new List<(float3 p, float? yaw)> { (at, null) };
            Func<List<(float3 p, float? yaw)>> widen = null; string noBlockHint = null; bool shoreMode = false;
            // stops and other road-edge objects snap onto a road's edge: aim at the kerb of the nearest roads, not a lot
            bool onRoadEdge = em.HasComponent<PlaceableObjectData>(pe) && (em.GetComponentData<PlaceableObjectData>(pe).m_Flags & (Game.Objects.PlacementFlags.RoadEdge | Game.Objects.PlacementFlags.NetObject)) != 0;
            if (onRoadEdge && r.Bool("search", true))
            {
                candidates.Clear();
                // the road the point is on (plus its straight continuation past a junction) - never another street
                float sr = r.Float("searchRadius", 30);
                var roads = Scan.Nets(at.xz, math.max(60f, sr + 30f)).Where(e => em.HasComponent<Game.Net.Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == "road").ToList();
                float HalfWidth(Entity e) => em.HasComponent<NetGeometryData>(G.PrefabOf(e)) ? em.GetComponentData<NetGeometryData>(G.PrefabOf(e)).m_DefaultWidth / 2 : 6f;
                var main = roads.OrderBy(e => Scan.DistanceToCurve(e, at.xz) - HalfWidth(e)).FirstOrDefault();
                float reachE = r.Has("searchRadius") ? math.max(10f, sr) : 10f;   // with a searchRadius, the nearest road within it
                if (main == Entity.Null || Scan.DistanceToCurve(main, at.xz) > HalfWidth(main) + reachE)
                { yield return Driver.End(); throw new ApiException(422, $"'{prefab.name}' goes on a road's edge: aim at the kerb of a road (no road edge within {reachE:0} m of ({at.x:0},{at.z:0}))"); }
                var mb = em.GetComponentData<Game.Net.Curve>(main).m_Bezier; var mdir = math.normalizesafe(mb.d.xz - mb.a.xz);
                var street = roads.Where(e => e == main || (math.abs(math.dot(math.normalizesafe(em.GetComponentData<Game.Net.Curve>(e).m_Bezier.d.xz - em.GetComponentData<Game.Net.Curve>(e).m_Bezier.a.xz), mdir)) > 0.97f
                                                             && Scan.DistanceToCurve(e, at.xz) < sr + HalfWidth(e) && LineDistance(em.GetComponentData<Game.Net.Curve>(e).m_Bezier.a.xz, mb.a.xz, mdir) < 3f)).ToList();
                var opts = new List<(float3 p, float d)>();
                foreach (var seg in street)
                {
                    var bz = em.GetComponentData<Game.Net.Curve>(seg).m_Bezier; float hw = HalfWidth(seg);
                    float len = math.max(1, Colossal.Mathematics.MathUtils.Length(bz.xz));
                    for (float t = 0.05f; t <= 0.95f; t += math.max(0.02f, 6f / len))
                    {
                        var c0 = Colossal.Mathematics.MathUtils.Position(bz, t); var tg = math.normalizesafe(Colossal.Mathematics.MathUtils.Tangent(bz, t).xz);
                        var side = new float2(-tg.y, tg.x);
                        // same kerb as the point (tangents of collinear segments may point the other way)
                        if (math.dot(side, at.xz - c0.xz) < 0) side = -side;
                        var q = c0.xz + side * (hw - 1.5f);
                        float d = math.distance(q, at.xz);
                        if (d <= sr + 2f) opts.Add((G.Ground(q.x, q.y), d));
                    }
                }
                foreach (var o in opts.OrderBy(o => o.d).Take(12)) candidates.Add((o.p, null));
                if (candidates.Count == 0) { yield return Driver.End(); throw new ApiException(422, $"'{prefab.name}': no kerb spot on this road within {sr:0} m of ({at.x:0},{at.z:0}) (too close to junctions?) - aim further along the road"); }
            }
            else if (r.Bool("search", true) && em.HasComponent<PlaceableObjectData>(pe) && (em.GetComponentData<PlaceableObjectData>(pe).m_Flags & Game.Objects.PlacementFlags.Shoreline) != 0)
            {
                // pumps, outlets, harbours: try the shore (water's edge on owned land), nearest first - dry lots never work
                candidates.Clear();
                float sr = math.max(r.Float("searchRadius", 300), 150);
                shoreMode = true;
                // like a player: put it on a road's kerb whose lot runs down to the water (front on the road, back in the water)
                var fpS = SiteFinder.FootprintOf(pe); float depth = fpS.y, reach = depth + 12f;
                int shores = WorldApi.ShorePoints(at.xz, sr, 16f).Count(x => Resources.IsOwned(x.p.x, x.p.y));
                var ranked = new List<(float3 p, float dist)>();
                foreach (var seg in Scan.Nets(at.xz, sr).Where(e => em.HasComponent<Game.Net.Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == "road"
                                                         && !em.HasComponent<BridgeData>(G.PrefabOf(e)) && !em.HasComponent<Game.Net.Elevation>(e)))   // not bridges: the pump would snap to the far bank
                {
                    var bz = em.GetComponentData<Game.Net.Curve>(seg).m_Bezier;
                    float hw = em.HasComponent<NetGeometryData>(G.PrefabOf(seg)) ? em.GetComponentData<NetGeometryData>(G.PrefabOf(seg)).m_DefaultWidth / 2 : 6f;
                    float len = math.max(1, Colossal.Mathematics.MathUtils.Length(bz.xz));
                    for (float t = 0.1f; t <= 0.9f; t += math.max(0.05f, 8f / len))
                    {
                        var c0 = Colossal.Mathematics.MathUtils.Position(bz, t).xz; var tg = math.normalizesafe(Colossal.Mathematics.MathUtils.Tangent(bz, t).xz);
                        foreach (var side in new[] { new float2(-tg.y, tg.x), new float2(tg.y, -tg.x) })
                        {
                            // dry where the building's front sits, water somewhere under its back half
                            if (G.WaterDepth(c0.x + side.x * (hw + 6), c0.y + side.y * (hw + 6)) > 0.1f) continue;
                            bool wetBack = false;
                            for (float dd = depth * 0.5f; dd <= depth + 4 && !wetBack; dd += 4) wetBack = G.WaterDepth(c0.x + side.x * (hw + dd), c0.y + side.y * (hw + dd)) > 0.5f;
                            if (!wetBack) continue;
                            var q = c0 + side * (hw + 4f);   // just past the kerb: the nearest shore is then this bank, not the far one
                            if (Resources.IsOwned(q.x, q.y)) ranked.Add((G.Ground(q.x, q.y), math.distance(q, at.xz)));
                        }
                    }
                }
                foreach (var c1 in ranked.OrderBy(x => x.dist))
                {
                    if (candidates.Any(c0 => math.distance(c0.p.xz, c1.p.xz) < 16f)) continue;
                    candidates.Add((c1.p, null));
                    if (candidates.Count >= 30) break;
                }
                if (candidates.Count == 0)
                {
                    yield return Driver.End();
                    throw new ApiException(422, shores == 0
                        ? $"'{prefab.name}' needs a shore, and there is no water's edge on owned land within {sr:0} m of ({at.x:0},{at.z:0}) (GET /world/water finds shores)"
                        : $"'{prefab.name}' needs a shore with a road on its land side, but no road runs within ~{reach:0} m of the water's edge near ({at.x:0},{at.z:0}). Build a road along the bank first (about {reach * 0.8f:0} m from the water), then place it - or let POST /build/shore-pump {{x,z, prefab: '{prefab.name}'}} lay that bank road and place it in one go.");
                }
            }
            else if (r.Bool("search", true))
            {
                var fp = SiteFinder.FootprintOf(pe);
                float max = r.Float("searchRadius", math.max(120f, footprint * 2.5f));
                var sites = SiteFinder.Find(at.xz, fp.x, fp.y, max, requireRoad, r.Has("rotation") ? r.Float("rotation") : (float?)null, 120);
                // groundwater pumps: only spots with groundwater under them; if there is none nearby, go to the nearest that has it
                if (prefab.name.IndexOf("Groundwater", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var gws = G.Sys<Game.Simulation.GroundWaterSystem>(); var gmap = gws.GetMap(true, out var gdep); gdep.Complete();
                    // dirty groundwater (or ground pollution that will seep in) makes the pump useless: only clean spots count
                    float Gw(float2 q) { var g = Game.Simulation.GroundWaterSystem.GetGroundWater(new float3(q.x, 0, q.y), gmap); return g.m_Max > 0 && Query.Environment.CleanGroundwater(q.x, q.y, out _) ? (float)g.m_Amount / g.m_Max : 0; }
                    sites = sites.Where(st => Gw(st.pos.xz) > 0.3f).OrderByDescending(st => Gw(st.pos.xz)).ToList();
                    if (sites.Count == 0)
                    {
                        float2? best = null; float bv = 0.3f;
                        for (float gx = -1500; gx <= 1500; gx += 50) for (float gz = -1500; gz <= 1500; gz += 50)
                        {
                            var q = at.xz + new float2(gx, gz); if (!Resources.IsOwned(q.x, q.y) || G.WaterDepth(q.x, q.y) > 0.1f) continue;
                            float v = Gw(q) - math.length(new float2(gx, gz)) / 6000f;   // prefer near
                            if (v > bv) { bv = v; best = q; }
                        }
                        if (best == null) { yield return Driver.End(); throw new ApiException(422, $"no clean groundwater on owned land within 1.5 km of ({at.x:0},{at.z:0}) (polluted groundwater or ground pollution nearby is skipped; GET /map/tiles shows groundwater per tile); use POST /build/shore-pump, the pump's upgrades, or buy a clean tile"); }
                        ctx.Note($"no groundwater near ({at.x:0},{at.z:0}); searching at ({best.Value.x:0},{best.Value.y:0}) where there is");
                        at = G.Ground(best.Value.x, best.Value.y);
                        sites = SiteFinder.Find(at.xz, fp.x, fp.y, 250, requireRoad, null, 120).Where(st => Gw(st.pos.xz) > 0.3f).OrderByDescending(st => Gw(st.pos.xz)).ToList();
                    }
                    candidates.Clear();
                }
                // extractors (farms, forestry, ore, oil): prefer spots with the most resource where the field will go
                var feature = Query.Resources.FeatureFromName(prefab.name);
                if (em.HasComponent<PlaceholderBuildingData>(pe) && !r.Bool("force", false))
                {
                    // one big field beats a cluster of small ones: grow a nearby extractor of the same kind first
                    var same = Scan.Objects(at.xz, 700).Where(e => G.PrefabOf(e) == pe && em.HasComponent<Game.Buildings.Building>(e)).OrderBy(e => math.distance(Positions.Of(e).xz, at.xz)).ToList();
                    foreach (var ex in same)
                    {
                        var lot = AreaActions.LotOf(ex); if (lot == Entity.Null) continue;
                        float m2 = 0; var nd = AreaActions.NodesOf(lot);
                        for (int i = 0; i < nd.Count; i++) { var a2 = nd[i].xz; var b2 = nd[(i + 1) % nd.Count].xz; m2 += a2.x * b2.y - a2.y * b2.x; }
                        m2 = math.abs(m2) / 2;
                        if (m2 >= 40000) continue;   // already big
                        ctx.Note($"a {prefab.name} already stands {math.distance(Positions.Of(ex).xz, at.xz):0} m away with only {m2:0} m2 of field: growing that one instead of adding another (force=true places a new one)");
                        yield return Driver.End();
                        var go = new Sub.Outcome();
                        yield return Sub.Run("/build/lot", new { building = Ids.Of(ex), grow = 80 }, ctx, go);
                        yield return go.Ok ? go.Result : new { ok = false, building = Ids.Of(ex), error = go.Message, log = ctx.Log };
                        yield break;
                    }
                }
                if (feature != Game.Areas.MapFeature.None && em.HasComponent<PlaceholderBuildingData>(pe))
                {
                    // resource around a spot that is still free: owned land, not inside another work area or storage lot
                    var lots = Query.Resources.LotPolygons(at.xz, max + 2700, Entity.Null);
                    bool Free(float x, float z) => Query.Resources.IsOwned(x, z) && !lots.Any(l => Query.Resources.InPolygon(new float2(x, z), l));
                    float Rich(float2 c)
                    {
                        if (feature == Game.Areas.MapFeature.Forest) return Scan.CountTrees(c, 100);
                        float sum = 0; int n = 0;
                        for (float dx = -100; dx <= 100; dx += 25) for (float dz = -100; dz <= 100; dz += 25)
                            { if (!Free(c.x + dx, c.y + dz)) continue; sum += Query.Resources.Amount(feature, c.x + dx, c.y + dz); n++; }
                        return n == 0 ? 0 : sum / n;
                    }
                    // never next to homes: wells, mines and fields are loud and dirty
                    bool Homey(float2 q) => ZoneActions.NearHomes(q, 120f);
                    int homey = sites.Count(st => Homey(st.pos.xz));
                    if (homey > 0) ctx.Note($"skipped {homey} spots within 120 m of homes or residential zoning");
                    var rich = sites.Where(st => !Homey(st.pos.xz)).Select(st => (st, rich: Rich(st.pos.xz))).ToList();
                    float top = rich.Count > 0 ? rich.Max(x => x.rich) : 0;
                    // aim for the dense part of the deposit, not a thin edge that happens to have a road
                    if (feature != Game.Areas.MapFeature.Forest)
                    {
                        float2 dense = at.xz; float denseV = 0;
                        foreach (var (mn, mx) in Resources.OwnedTiles())
                            for (float gx = mn.x + 25; gx < mx.x; gx += 50) for (float gz = mn.y + 25; gz < mx.y; gz += 50)
                            {
                                if (math.distance(new float2(gx, gz), at.xz) > math.max(max, 800f) || !Free(gx, gz)) continue;
                                float v = Query.Resources.Amount(feature, gx, gz); if (v > denseV) { denseV = v; dense = new float2(gx, gz); }
                            }
                        float denseRich = denseV > 0 ? Rich(dense) : 0;
                        if (denseRich > 0 && top < denseRich * 0.4f)
                        {
                            var near = SiteFinder.Find(dense, fp.x, fp.y, 250, requireRoad, r.Has("rotation") ? r.Float("rotation") : (float?)null, 120)
                                .Where(st => !Homey(st.pos.xz)).Select(st => (st, rich: Rich(st.pos.xz))).Where(x => x.rich >= denseRich * 0.4f).ToList();
                            if (near.Count == 0)
                            {
                                yield return Driver.End();
                                throw new ApiException(422, $"the {feature} is densest around ({dense.x:0},{dense.y:0}), but there is no road-side spot there (and the spots near roads only reach the thin edge of the deposit{(homey > 0 ? " or sit next to homes" : "")}): build a road to ({dense.x:0},{dense.y:0}) first, then place it there");
                            }
                            ctx.Note($"moved to the dense part of the deposit around ({dense.x:0},{dense.y:0})");
                            rich = near; top = near.Max(x => x.rich);
                        }
                    }
                    if (top <= 0 && feature != Game.Areas.MapFeature.Forest)
                    {
                        // nothing here: look outward for the nearest free resource and search for a site there instead
                        float2? found = null;
                        for (float rad = 100; rad <= 2500 && found == null; rad += 100)
                            for (float a = 0; a < 360 && found == null; a += math.max(5f, 3000f / rad))
                            {
                                var q = at.xz + rad * new float2(math.cos(math.radians(a)), math.sin(math.radians(a)));
                                if (Free(q.x, q.y) && Query.Resources.Amount(feature, q.x, q.y) > 0 && Rich(q) > 0) found = q;
                            }
                        if (found == null)
                        {
                            // anywhere on owned land: scan every owned tile, nearest deposit first
                            float bestD = float.MaxValue;
                            foreach (var (mn, mx) in Resources.OwnedTiles())
                                for (float gx = mn.x + 25; gx < mx.x; gx += 50) for (float gz = mn.y + 25; gz < mx.y; gz += 50)
                                {
                                    if (Query.Resources.Amount(feature, gx, gz) <= 0 || !Free(gx, gz)) continue;
                                    float dd = math.distance(new float2(gx, gz), at.xz);
                                    if (dd < bestD && Rich(new float2(gx, gz)) > 0) { bestD = dd; found = new float2(gx, gz); }
                                }
                        }
                        if (found == null)
                        {
                            yield return Driver.End();
                            throw new ApiException(422, $"no free {feature} anywhere on owned land of ({at.x:0},{at.z:0}) (outside existing work areas): the {prefab.name} would have nothing to extract. Buy map tiles with {feature} (GET /map/tiles shows features) first.");
                        }
                        ctx.Note($"no free {feature} near ({at.x:0},{at.z:0}); moved the search to the nearest {feature} at ({found.Value.x:0},{found.Value.y:0}), {math.distance(found.Value, at.xz):0} m away");
                        sites = SiteFinder.Find(found.Value, fp.x, fp.y, 200, requireRoad, r.Has("rotation") ? r.Float("rotation") : (float?)null, 120);
                        rich = sites.Where(st => !Homey(st.pos.xz)).Select(st => (st, rich: Rich(st.pos.xz))).ToList();
                        top = rich.Count > 0 ? rich.Max(x => x.rich) : 0;
                        if (top <= 0)
                        {
                            yield return Driver.End();
                            throw new ApiException(422, $"the nearest free {feature} at ({found.Value.x:0},{found.Value.y:0}) has no buildable road-side spot within 200 m: build a road to it first");
                        }
                    }
                    sites = rich.Where(x => x.rich > 0 || feature == Game.Areas.MapFeature.Forest).OrderByDescending(x => x.rich >= top * 0.8f).ThenBy(x => x.st.score).Select(x => x.st).ToList();
                    candidates.Clear();   // the requested spot may be poor; go straight to the richest valid spots
                }
                // nothing free nearby: widen the search step by step instead of giving up at the requested spot
                bool requestedFree = sites.Count == 0 && SiteFinder.Explain(at.xz, fp.x, fp.y, 0).StartsWith("free");
                if (!r.Has("searchRadius")) widen = () =>
                {
                    for (float wide = max * 2; wide <= 1000; wide *= 2)
                    {
                        var ws = SiteFinder.Find(at.xz, fp.x, fp.y, wide, requireRoad, r.Has("rotation") ? r.Float("rotation") : (float?)null, 120);
                        if (ws.Count > 0) { ctx.Note($"nothing valid within {max:0} m; widened the search to {wide:0} m"); return ws.Take(30).Select(st => (st.pos, st.roadFacing ? (float?)null : st.yaw)).ToList(); }
                    }
                    noBlockHint = $"no free road-side lot of {fp.x:0}x{fp.y:0} m within 1 km: the blocks here are too small. Remove the road segment between two blocks (bulldoze) to merge them into one big enough, or build it at the city edge";
                    return new List<(float3 p, float? yaw)>();
                };
                for (float wide = max * 2; sites.Count == 0 && !requestedFree && !r.Has("searchRadius") && wide <= 1000; wide *= 2)
                {
                    sites = SiteFinder.Find(at.xz, fp.x, fp.y, wide, requireRoad, r.Has("rotation") ? r.Float("rotation") : (float?)null, 120);
                    if (sites.Count > 0) ctx.Note($"no free spot within {max:0} m; widened the search to {wide:0} m");
                }
                sites = sites.Take(40).ToList();
                foreach (var st in sites) candidates.Add((st.pos, st.roadFacing ? (float?)null : st.yaw));
                if (sites.Count == 0 && !requestedFree) ctx.Note($"site finder: no free {fp.x:0}x{fp.y:0} m spot{(requireRoad ? " along a road" : "")} within {max:0} m ({SiteFinder.Explain(at.xz, fp.x, fp.y, 0)} at the requested point)");
            }
            Feedback last = null; float3? chosen = null; int tries = 0; string lastWhy = null;
            for (int round = 0; round < 2 && !chosen.HasValue; round++)
            {
            // round 2: every spot failed in the game's own check (the site finder can think a spot is free when it isn't)
            if (round == 1) { if (widen == null) break; candidates = widen(); widen = null; }
            foreach (var (p, yaw) in candidates.Take(30))
            {
                tries++;
                if (yaw.HasValue && !r.Has("rotation")) Patch_ObjectToolRotation.PendingYawDeg = yaw;
                yield return Driver.Glide(p, speedMps: tries == 1 ? 0 : 400);
                yield return new WaitFrames(3);
                last = Driver.Read();
                bool roadOk = !requireRoad || onRoadEdge || !last.warnings.Any(w => w.type == "NoRoadAccess");
                var victims = ctx.AllowDemolish ? new List<string>() : last.warnings.Where(w => w.type == "OverlapExisting" && w.blocker != null && Driver.IsRealBuilding(w.blocker)).Select(w => w.blockerPrefab).ToList();
                if (VirtualInput.ApplyAllowed && last.errors.Count == 0 && roadOk && victims.Count == 0) { chosen = p; break; }
                lastWhy = victims.Count > 0 ? "would demolish " + string.Join(", ", victims) : last.Summary();
            }
            }
            if (!chosen.HasValue && r.Bool("autoGrade", true) && (lastWhy ?? "").IndexOf("Slope", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                // too steep everywhere: level a pad with the terrain tool at the asked spot and try there once more
                Patch_ObjectToolRotation.PendingYawDeg = null;
                yield return Driver.End();
                var go = new Sub.Outcome();
                yield return Sub.Run("/build/terrain/prep", new { prefab = prefab.name, at = new { x = at.x, z = at.z } }, ctx, go);
                if (go.Ok)
                {
                    var again = (Newtonsoft.Json.Linq.JObject)r.Args.DeepClone();
                    again["autoGrade"] = false; again["prefab"] = prefab.name; again["autoSize"] = false;
                    again["at"] = Newtonsoft.Json.Linq.JToken.FromObject(new { x = at.x, z = at.z });
                    var ro = new Sub.Outcome();
                    yield return Sub.Run("/build/place", again, ctx, ro);
                    if (ro.Ok) { ctx.Note("levelled the ground first"); yield return ro.Result; yield break; }
                    throw new ApiException(422, $"still no valid spot for '{prefab.name}' after levelling the ground at ({at.x:0},{at.z:0}): {ro.Message}");
                }
                throw new ApiException(422, $"no valid spot for '{prefab.name}' (too steep), and levelling failed: {go.Message}");
            }
            if (!chosen.HasValue)
            {
                Patch_ObjectToolRotation.PendingYawDeg = null;
                yield return Driver.End();
                // a smaller variant of the same building (SubwayStation03 -> SubwayStation01) may fit where this one doesn't
                if (r.Bool("smallerVariant", true) && em.HasComponent<BuildingData>(pe))
                {
                    string stem = System.Text.RegularExpressions.Regex.Replace(prefab.name, @"\d+$", "");
                    var lot0 = em.GetComponentData<BuildingData>(pe).m_LotSize;
                    var smaller = G.AllPrefabs().Where(x => x.name != prefab.name && System.Text.RegularExpressions.Regex.IsMatch(x.name, "^" + System.Text.RegularExpressions.Regex.Escape(stem) + @"\d+$")
                                                        && !G.IsLocked(x.entity) && em.HasComponent<BuildingData>(x.entity))
                        .Select(x => (x.name, lot: em.GetComponentData<BuildingData>(x.entity).m_LotSize)).Where(x => x.lot.x * x.lot.y < lot0.x * lot0.y).OrderByDescending(x => x.lot.x * x.lot.y).ToList();
                    foreach (var v in smaller)
                    {
                        var vo = new Sub.Outcome();
                        yield return Sub.Run("/build/place", new { prefab = v.name, at = new { x = at.x, z = at.z }, searchRadius = r.Has("searchRadius") ? (float?)r.Float("searchRadius") : null, smallerVariant = false, makeRoom = false, autoSize = false, allowDemolish = ctx.AllowDemolish }, ctx, vo);
                        if (vo.Ok) { ctx.Note($"'{prefab.name}' ({lot0.x}x{lot0.y} cells) found no room; placed the smaller '{v.name}' ({v.lot.x}x{v.lot.y}) instead"); yield return vo.Result; yield break; }
                    }
                }
                // the blocks are too small: merge some into a superblock by removing a few inner road segments, then place there
                if (requireRoad && !shoreMode && r.Bool("search", true) && r.Bool("makeRoom", true) && em.HasComponent<BuildingData>(pe))
                {
                    var fpm = SiteFinder.FootprintOf(pe);
                    var sb = SiteFinder.FindSuperblock(at.xz, fpm.x, fpm.y, math.max(r.Float("searchRadius", 400), 250)).FirstOrDefault(x => x.growables == 0 || ctx.AllowDemolish);
                    if (sb.remove != null)
                    {
                        ctx.Note($"no block is big enough for {fpm.x:0}x{fpm.y:0} m: merging blocks at ({sb.site.pos.x:0},{sb.site.pos.z:0}) by removing {sb.remove.Count} road segment(s) ({string.Join(", ", sb.remove.Select(e => G.NameOfPrefabOf(e) + " " + Ids.Of(e)))})");
                        var bz = new Sub.Outcome();
                        yield return Sub.Run("/build/bulldoze", new { targets = sb.remove.Select(Ids.Of).ToArray(), allowDemolish = ctx.AllowDemolish }, ctx, bz);
                        if (bz.Ok)
                        {
                            var again = new Sub.Outcome();
                            yield return Sub.Run("/build/place", new { prefab = prefab.name, at = new { x = sb.site.pos.x, z = sb.site.pos.z }, searchRadius = 40, makeRoom = false, autoSize = false, allowDemolish = ctx.AllowDemolish }, ctx, again);
                            if (again.Ok) { yield return again.Result; yield break; }
                            ctx.Note("placing in the merged block failed too: " + again.Message);
                        }
                        else ctx.Note("removing the road segments failed: " + bz.Message);
                    }
                }
                throw new ApiException(422, $"no valid spot for '{prefab.name}' near ({at.x:0},{at.z:0}) after {tries} tries. " + (ctx.Log.FirstOrDefault(l => l.StartsWith("site finder:")) is string sf ? sf + " (pass a bigger searchRadius, or none to let it widen). " : "") + (noBlockHint != null ? noBlockHint + ". " : "") + (shoreMode && (lastWhy ?? "").Contains("NoRoadAccess") ? "The game snaps it onto the water's edge, and no road runs along the bank there: build a road parallel to the shore, about 30 m from the water, then place it next to that road. " : "") + $"Last problem: {lastWhy}" + (requireRoad ? " (needs road access: put it next to a road)" : "") + (ctx.Log.Count > 0 ? " | " + string.Join(" | ", ctx.Log) : ""), last);
            }
            if (tries > 1) ctx.Note($"moved {math.distance(chosen.Value.xz, at.xz):0} m from the requested spot to a valid one");
            else ctx.Log.RemoveAll(l => l.StartsWith("site finder:") || l.StartsWith("no free spot within") || l.StartsWith("nothing valid within"));   // the requested spot worked: search notes are moot
            // what already stands at the chosen spot, so the result names only the newly placed object
            foreach (var ex in Scan.Objects(chosen.Value.xz, footprint + 120)) if (G.PrefabOf(ex) == pe) before.Add(ex);
            VirtualInput.Click(Btn.Apply);
            yield return new WaitFrames(6);
            Patch_ObjectToolRotation.PendingYawDeg = null;

            // farms / forestry / ore / oil: the game hands over to the Area Tool to draw the work area
            var areaTool = G.Sys<AreaToolSystem>();
            if (G.Tools.activeTool == areaTool)
            {
                var lotPts = r.Has("lotPoints") ? Args.Points(r, "lotPoints") : null;
                yield return AreaActions.FinishLot(areaTool, lotPts, ctx);
            }
            yield return Driver.End();
            yield return new WaitFrames(6);
            var placed = Scan.Objects(chosen.Value.xz, footprint + 120).Where(e => G.PrefabOf(e) == pe && !before.Contains(e)).ToList();
            if (placed.Count == 0)
            {
                throw new ApiException(422, $"the game did not place '{prefab.name}' at ({chosen.Value.x:0},{chosen.Value.z:0}) (no new object there after the click)" + (ctx.Log.Count > 0 ? " | " + string.Join(" | ", ctx.Log) : ""));
            }
            else if (onRoadEdge && math.distance(Positions.Of(placed[0]).xz, chosen.Value.xz) > 8f)
                ctx.Note($"warning: the game snapped it {math.distance(Positions.Of(placed[0]).xz, chosen.Value.xz):0} m away from the aimed kerb spot");
            // connection points: report them, and wire up high-voltage ones automatically (power plants, transformers...)
            object connections = null;
            if (placed.Count > 0)
            {
                yield return new WaitFrames(10);
                var stubs = Connections.Of(placed[0]);
                if (stubs.Count > 0)
                {
                    if (r.Bool("autoConnect", true) && stubs.Any(st => !st.connected && st.layer == "power-line-high"))
                    {
                        ctx.Note("the building has an unconnected high-voltage connection - connecting it");
                        var co = new Sub.Outcome();
                        yield return Sub.Run("/build/connect", new { id = Ids.Of(placed[0]) }, ctx, co);
                        if (!co.Ok) ctx.Note("auto-connect failed: " + co.Message);
                        stubs = Connections.Of(placed[0]);
                    }
                    connections = stubs.Select(st => new { st.layer, position = st.pos, st.connected }).ToList();
                }
            }
            if (NetActions.Film(r)) dir?.Play(ShotFactory.ForBuild("building", new[] { chosen.Value }, footprint / 2));
            yield return new { ok = true, prefab = prefab.name, at = chosen.Value, placed = placed.Select(e => Scan.DescribeObject(e)).ToList(), connections, problems = placed.Count > 0 ? Connections.Problems(placed[0]) : null, cost = last?.cost, log = ctx.Log };
        }

        static float LineDistance(float2 p, float2 a, float2 dir) { var v = p - a; return math.abs(v.x * dir.y - v.y * dir.x); }
        static float ClosestOnCurve(Colossal.Mathematics.Bezier4x3 bz, float2 p)
        {
            float best = 0, bd = float.MaxValue;
            for (float t = 0; t <= 1; t += 0.01f) { float d = math.distance(Colossal.Mathematics.MathUtils.Position(bz, t).xz, p); if (d < bd) { bd = d; best = t; } }
            return best;
        }

        /// <summary>Open an upgrade's tool the way the building's upgrade menu does (some extensions only activate that way).</summary>
        static IEnumerator SelectUpgradeTool(Entity building, PrefabBase upgrade, JobContext ctx)
        {
            G.Tools.selected = building;
            yield return new WaitFrames(4);
            try
            {
                var ui = G.World.GetExistingSystemManaged<Game.UI.InGame.UpgradeMenuUISystem>();
                var m = HarmonyLib.AccessTools.Method(typeof(Game.UI.InGame.UpgradeMenuUISystem), "SelectUpgrade", new[] { typeof(Entity), typeof(Entity) });
                if (ui != null && m != null) m.Invoke(ui, new object[] { building, G.EntityOf(upgrade) });
            }
            catch (Exception e) { ctx.Note("upgrade menu select failed: " + e.Message); }
            var w = new WaitUntil(() => G.Tools.activeTool?.GetPrefab() == upgrade || (G.Tools.activeTool is ObjectToolSystem ot && ot.prefab == upgrade), 2f);
            yield return w;
            if (w.TimedOut) yield return Driver.SelectPrefab(upgrade, ctx);
            else yield return new WaitSeconds(0.35f);
        }

        /// <summary>Refuse an upgrade the parent can't take (wrong building type, already built, locked) with the reason and the valid options.</summary>
        static void CheckUpgrade(Entity parent, PrefabBase upgrade)
        {
            var em = G.EM; var pp = G.PrefabOf(parent); var ue = G.EntityOf(upgrade);
            var allowed = em.HasBuffer<BuildingUpgradeElement>(pp) ? em.GetBuffer<BuildingUpgradeElement>(pp, true).AsNativeArray().ToArray().Select(u => u.m_Upgrade).ToList() : new List<Entity>();
            if (!allowed.Contains(ue))
                throw new ApiException(422, $"'{upgrade.name}' is not an upgrade of {G.NameOfPrefabOf(parent)}. Its upgrades: {string.Join(", ", allowed.Select(G.PrefabName))}");
            if (G.IsLocked(ue)) throw new ApiException(403, $"'{upgrade.name}' is still locked. {Query.ProgressionApi.WhyLocked(ue)}");
            if (em.HasBuffer<InstalledUpgrade>(parent) && em.GetBuffer<InstalledUpgrade>(parent, true).AsNativeArray().ToArray().Any(u => G.PrefabOf(u.m_Upgrade) == ue))
                throw new ApiException(409, $"{G.NameOfPrefabOf(parent)} already has '{upgrade.name}'");
        }

        [Api("POST /build/upgrade", "Add a non-placeable service upgrade to a building (fixed-position upgrades installed through the building's upgrade menu).",
            Exclusive = true, Args = "building (id); prefab (upgrade prefab name)")]
        IEnumerator Upgrade(ApiRequest r, JobContext ctx)
        {
            var building = G.RequireEntity(r.Require("building"), "building");
            var prefab = G.FindPrefab<PrefabBase>(r.Require("prefab"));
            CheckUpgrade(building, prefab);
            // extensions you place next to the building (classrooms, garages...) go through the placement search
            if (G.EM.HasComponent<PlaceableObjectData>(G.EntityOf(prefab)) && (G.EM.GetComponentData<PlaceableObjectData>(G.EntityOf(prefab)).m_Flags & Game.Objects.PlacementFlags.OwnerSide) == 0 && G.EM.HasComponent<BuildingData>(G.EntityOf(prefab)))
            {
                var bp = Positions.Of(building); var po = new Sub.Outcome();
                yield return Sub.Run("/build/place", new { prefab = prefab.name, parent = Ids.Of(building), at = new { x = bp.x, z = bp.z }, searchRadius = 200, requireRoad = false }, ctx, po);
                if (!po.Ok) throw new ApiException(422, $"could not place {prefab.name} next to {G.NameOfPrefabOf(building)}: {po.Message}");
                yield return po.Result; yield break;
            }
            var pos = Positions.Of(building);
            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(pos, 80, pitch: 45);
            yield return SelectUpgradeTool(building, prefab, ctx);
            // the upgrade snaps to the side of the building nearest the cursor: try the centre, then each side
            var em = G.EM; var tr = em.GetComponentData<Game.Objects.Transform>(building);
            float2 fwd = math.mul(tr.m_Rotation, new float3(0, 0, 1)).xz, right = math.mul(tr.m_Rotation, new float3(1, 0, 0)).xz;
            var size = em.HasComponent<ObjectGeometryData>(G.PrefabOf(building)) ? em.GetComponentData<ObjectGeometryData>(G.PrefabOf(building)).m_Size : new float3(40, 0, 40);
            var spots = new List<float3> { pos };
            // around the whole outline: each side at three points and two distances (back first: the front faces the road)
            foreach (float dist in new[] { 10f, 30f })
                foreach (var (n, t, half, along) in new[] { (-fwd, right, size.z / 2, size.x / 2), (right, fwd, size.x / 2, size.z / 2), (-right, fwd, size.x / 2, size.z / 2), (fwd, right, size.z / 2, size.x / 2) })
                    foreach (float k in new[] { 0f, -0.6f, 0.6f })
                    { var off = n * (half + dist) + t * (along * k); spots.Add(G.Ground(pos.x + off.x, pos.z + off.y)); }
            // plus free lots near the building that fit the extension (the probes above often land on roads)
            var efp = SiteFinder.FootprintOf(G.EntityOf(prefab));
            foreach (var st in SiteFinder.Find(pos.xz, efp.x, efp.y, 150, false, null, 60).Take(20)) spots.Add(st.pos);
            Exception fail = null; bool done = false;
            foreach (var sp in spots)
            {
                yield return Driver.Glide(sp);
                yield return new WaitFrames(4);
                if (!VirtualInput.ApplyAllowed || Driver.Read().errors.Count > 0) { fail = new ApiException(422, $"cannot install {prefab.name}: {Driver.Read().Summary()}", Driver.Read()); continue; }
                fail = null;
                yield return Driver.ClickCheckedSafe(ctx, $"install {prefab.name}", e => fail = e);
                if (fail == null) { done = true; break; }
            }
            yield return new WaitFrames(5);
            yield return Driver.End();
            if (!done) { var ae = fail as ApiException; throw new ApiException(422, $"no side of {G.NameOfPrefabOf(building)} has room for {prefab.name}: {fail?.Message}", ae?.Details); }
            yield return new { ok = true, building = Ids.Of(building), upgrade = prefab.name, log = ctx.Log };
        }

        [Api("POST /build/move", "Relocate a placed building/object with the game's own Move tool (the info panel's relocate button), keeping its upgrades, instead of demolishing and rebuilding. Road-side buildings snap to the road at the new spot.",
            Exclusive = true, Args = "id (building/object id); to {x,z}; search (default true: try free spots nearby when blocked); searchRadius (default 120)")]
        IEnumerator Move(ApiRequest r, JobContext ctx)
        {
            var e = G.RequireEntity(r.Require("id"), "object");
            var to = Args.Point(r, "to");
            var from = Positions.Of(e);
            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget((from + to) / 2, math.distance(from.xz, to.xz) / 2 + 80, pitch: 50);
            G.Tools.selected = e;
            yield return new WaitFrames(4);
            yield return Driver.Glide(from);
            var tool = G.Sys<ObjectToolSystem>();
            tool.StartMoving(e);
            G.Tools.activeTool = tool;
            yield return new WaitFrames(6);
            // the requested spot first, then free road-side spots nearby (checked with the game's own validation)
            var pe = G.PrefabOf(e);
            var fp = SiteFinder.FootprintOf(pe);
            var spots = new List<float3> { to };
            if (r.Bool("search", true))
                spots.AddRange(SiteFinder.Find(to.xz, fp.x, fp.y, r.Float("searchRadius", 120), G.EM.HasComponent<BuildingData>(pe), null, 60).Take(15).Select(st => st.pos));
            Exception fail = null;
            foreach (var spot in spots)
            {
                yield return Driver.Glide(spot, speedMps: 200);
                yield return new WaitFrames(4);
                var fbm = Driver.Read();
                bool needsRoad = G.EM.HasComponent<BuildingData>(pe) && fbm.warnings.Any(w => w.type == "NoRoadAccess");
                if (needsRoad && !r.Bool("allowNoRoad", false)) { fail = new ApiException(422, $"({spot.x:0},{spot.z:0}) has no road access for {G.NameOfPrefabOf(e)}"); continue; }
                if (spot.Equals(spots[spots.Count - 1]) || (VirtualInput.ApplyAllowed && fbm.errors.Count == 0))
                {
                    fail = null;
                    yield return Driver.ClickCheckedSafe(ctx, $"move {G.NameOfPrefabOf(e)} to ({spot.x:0},{spot.z:0})", ex => fail = ex);
                    if (fail == null) { if (!spot.Equals(to)) ctx.Note($"the requested spot was blocked; moved it {math.distance(spot.xz, to.xz):0} m away instead"); break; }
                }
            }
            if (fail != null && VirtualInput.CancelAllowed) yield return Driver.Click(Btn.Cancel);
            yield return Driver.End();
            if (fail != null)
            {
                // blocked by its own parts (a farm's attached hub, the hub's props): the game moves the main building only
                var em2 = G.EM; var own = new List<Entity>();
                if (em2.HasComponent<Attachment>(e)) own.Add(em2.GetComponentData<Attachment>(e).m_Attached);
                foreach (var o in own.ToList().Concat(new[] { e }))
                    if (em2.HasBuffer<Game.Objects.SubObject>(o)) foreach (var so in em2.GetBuffer<Game.Objects.SubObject>(o, true)) own.Add(so.m_SubObject);
                var ae = fail as ApiException;
                if (own.Any(o => fail.Message.Contains(Ids.Of(o))))
                    throw new ApiException(422, $"{G.NameOfPrefabOf(e)} can't be moved: the game moves only the main building and its own attached parts ({string.Join(", ", own.Where(o => fail.Message.Contains(Ids.Of(o))).Select(o => G.NameOfPrefabOf(o)).Distinct())}) stay behind and block it. To relocate it, bulldoze it and place it again at the new spot.", ae?.Details);
                throw new ApiException(ae?.Status ?? 500, fail.Message, ae?.Details);
            }
            yield return new WaitFrames(6);
            var now = G.Alive(e) ? Positions.Of(e) : to;
            yield return new { ok = true, id = Ids.Of(e), from = new { x = Math.Round(from.x), z = Math.Round(from.z) }, to = new { x = Math.Round(now.x), z = Math.Round(now.z) }, log = ctx.Log };
        }
    }
}
