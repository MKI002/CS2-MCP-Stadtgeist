using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Game.Areas;
using Game.Buildings;
using Game.Net;
using Game.Prefabs;
using Game.Zones;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Query
{
    public sealed class WorldApi
    {
        [Api("GET /world/scan", "Everything in a square area: buildings (kind, footprint, facing), every network (roads, power lines, pipes, tracks) with geometry, zoning summary per block, districts/areas, tree count, terrain height range. Use BEFORE building to avoid collisions.",
            Args = "x,z: center; radius (default 150, max 800); include: comma list of buildings,nets,zones,areas,trees,terrain (default all); limit (default 150 per category)")]
        object ScanArea(ApiRequest r)
        {
            G.RequireCity();
            float2 c = new float2(r.RequireFloat("x"), r.RequireFloat("z"));
            float rad = math.clamp(r.Float("radius", 150), 5, 800);
            int limit = r.Int("limit", 150);
            var inc = new HashSet<string>((r.Str("include") ?? "buildings,nets,zones,areas,trees,terrain").Split(',').Select(s => s.Trim().ToLowerInvariant()));
            var em = G.EM;
            var result = new Dictionary<string, object> { ["center"] = c, ["radius"] = rad };

            if (inc.Contains("buildings"))
            {
                Mod.Log.Info("scan: buildings");
                var buildings = new List<(float d, Entity e)>(); int props = 0;
                foreach (var e in Scan.Objects(c, rad))
                {
                    if (em.HasComponent<Building>(e) && !em.HasComponent<Game.Common.Owner>(e) || em.HasComponent<Building>(e) && em.HasComponent<Game.Buildings.ServiceUpgrade>(e) || em.HasComponent<Game.Objects.UtilityObject>(e) || em.HasComponent<Game.Objects.NetObject>(e))
                    {
                        var p = em.GetComponentData<Game.Objects.Transform>(e).m_Position;
                        buildings.Add((math.distance(p.xz, c), e));
                    }
                    else props++;
                }
                result["buildingCount"] = buildings.Count;
                result["buildings"] = buildings.OrderBy(b => b.d).Take(limit).Select(b => Scan.DescribeObject(b.e)).ToList();
                result["otherObjects"] = props;
            }
            if (inc.Contains("trees")) { Mod.Log.Info("scan: trees"); result["trees"] = Scan.CountTrees(c, rad); }

            if (inc.Contains("nets"))
            {
                Mod.Log.Info("scan: nets");
                var nets = Scan.Nets(c, rad).Where(e => inc.Contains("paths") || !(G.NameOfPrefabOf(e) ?? "").StartsWith("Invisible")).ToList();
                result["segmentCount"] = nets.Count;
                result["segmentsByLayer"] = nets.GroupBy(e => Scan.NetLayer(G.PrefabOf(e))).ToDictionary(g => g.Key, g => g.Count());
                result["segments"] = nets.OrderBy(e => Scan.DistanceToCurve(e, c)).Take(limit).Select(Scan.DescribeNet).ToList();
            }

            if (inc.Contains("zones"))
            {
                Mod.Log.Info("scan: zones");
                var zs = G.Sys<ZoneSystem>();
                var blocks = Scan.ZoneBlocks(c, rad);
                var byZone = new Dictionary<string, int[]>();   // name -> [cells, occupied]
                int emptyCells = 0, blockedCells = 0;
                foreach (var b in blocks)
                {
                    if (!em.HasBuffer<Cell>(b)) continue;
                    var cells = em.GetBuffer<Cell>(b);
                    var blk = em.GetComponentData<Block>(b);
                    for (int i = 0; i < cells.Length; i++)
                    {
                        var cell = cells[i];
                        if ((cell.m_State & CellFlags.Visible) == 0) continue;
                        var pos = ZoneUtils.GetCellPosition(blk, i);
                        if (math.distance(pos.xz, c) > rad * 1.42f) continue;
                        if ((cell.m_State & CellFlags.Blocked) != 0) { blockedCells++; continue; }
                        string zn = cell.m_Zone.m_Index == 0 ? "Unzoned" : (G.PrefabName(zs.GetPrefab(cell.m_Zone)) ?? ("zone#" + cell.m_Zone.m_Index));
                        if (zn == "Unzoned") emptyCells++;
                        if (!byZone.TryGetValue(zn, out var a)) byZone[zn] = a = new int[2];
                        a[0]++; if ((cell.m_State & CellFlags.Occupied) != 0) a[1]++;
                    }
                }
                result["zoneBlocks"] = blocks.Count;
                result["zoning"] = byZone.ToDictionary(k => k.Key, k => new { cells = k.Value[0], occupied = k.Value[1], free = k.Value[0] - k.Value[1] });
                result["unzonedCells"] = emptyCells;
            }

            if (inc.Contains("areas"))
            {
                Mod.Log.Info("scan: areas");
                var areas = Scan.Areas(c, rad);
                var names = G.Sys<Game.UI.NameSystem>();
                result["areas"] = areas.Where(a => !em.HasComponent<MapTile>(a)).Take(limit).Select(a => new
                {
                    id = Ids.Of(a), prefab = G.NameOfPrefabOf(a),
                    type = em.HasComponent<District>(a) ? "district" : em.HasComponent<Game.Areas.Lot>(a) ? (em.HasComponent<Extractor>(a) ? "extractor-lot" : "lot") : em.HasComponent<Surface>(a) ? "surface" : em.HasComponent<Space>(a) ? "space" : "area",
                    name = em.HasComponent<District>(a) ? names.GetRenderedLabelName(a) : null,
                    owner = em.HasComponent<Game.Common.Owner>(a) ? Ids.Of(em.GetComponentData<Game.Common.Owner>(a).m_Owner) : null,
                }).ToList();
                var tiles = areas.Where(a => em.HasComponent<MapTile>(a)).ToList();
                result["mapTiles"] = tiles.Select(t => new { id = Ids.Of(t), owned = !em.HasComponent<Game.Common.Native>(t) }).ToList();
            }

            if (inc.Contains("terrain"))
            {
                Mod.Log.Info("scan: terrain");
                float min = float.MaxValue, max = float.MinValue; float maxSlope = 0;
                int n = 6; float step = rad * 2 / n;
                float[,] h = new float[n + 1, n + 1];
                for (int i = 0; i <= n; i++) for (int j = 0; j <= n; j++)
                    {
                        h[i, j] = G.TerrainHeight(c.x - rad + i * step, c.y - rad + j * step);
                        min = math.min(min, h[i, j]); max = math.max(max, h[i, j]);
                        if (i > 0) maxSlope = math.max(maxSlope, math.abs(h[i, j] - h[i - 1, j]) / step);
                        if (j > 0) maxSlope = math.max(maxSlope, math.abs(h[i, j] - h[i, j - 1]) / step);
                    }
                result["terrain"] = new { minHeight = Math.Round(min, 1), maxHeight = Math.Round(max, 1), maxSlopePercent = Math.Round(maxSlope * 100, 1) };
            }
            Mod.Log.Info("scan: done");
            return result;
        }

        [Api("GET /plan/effect", "Where should a building with LOCAL effects go (signature buildings: wellbeing; parks, police...)? Scores spots by how many households/buildings would gain from its effect radius that existing buildings with the same effect don't already cover ('Maximal' effects don't stack, so clustering them wastes them). Then use plan_site/place (or move_building) near the best spot.",
            Args = "prefab; exclude (id of a placed building to ignore, e.g. the one you plan to move); step (grid m, default 100); limit (default 5)")]
        object PlanEffect(ApiRequest r)
        {
            G.RequireCity();
            var em = G.EM;
            var pe = G.EntityOf(G.FindPrefab<PrefabBase>(r.Require("prefab")));
            if (!em.HasBuffer<LocalModifierData>(pe)) throw new ApiException(422, "this prefab has no local effects; place it by its other needs (see /prefab effects)");
            var mods = em.GetBuffer<LocalModifierData>(pe, true).AsNativeArray().ToArray();
            var exclude = r.Has("exclude") ? G.RequireEntity(r.Str("exclude")) : Entity.Null;
            // who benefits: homes (weighted by households) for wellbeing/health, every building otherwise
            var all = Scan.Objects(float2.zero, 1e6f).Where(e => em.HasComponent<Building>(e)).ToList();
            var targets = new List<(float2 p, float w)>();
            foreach (var b in all)
            {
                bool home = em.HasComponent<ResidentialProperty>(b);
                float w = home ? math.max(1, em.HasBuffer<Renter>(b) ? em.GetBuffer<Renter>(b, true).Length : 1) : 1;
                targets.Add((Actions.Positions.Of(b).xz, w));
            }
            var providers = all.Where(b => b != exclude && em.HasBuffer<LocalModifierData>(G.PrefabOf(b)))
                               .Select(b => (p: Actions.Positions.Of(b).xz, m: em.GetBuffer<LocalModifierData>(G.PrefabOf(b), true).AsNativeArray().ToArray())).ToList();
            float total(float2 at, out float covered)
            {
                float score = 0; covered = 0;
                foreach (var m in mods)
                {
                    bool homesOnly = m.m_Type == Game.Buildings.LocalModifierType.Wellbeing || m.m_Type == Game.Buildings.LocalModifierType.Health;
                    float d = math.abs(m.m_Delta.max), rad = m.m_Radius.max;
                    for (int i = 0; i < targets.Count; i++)
                    {
                        var t = targets[i];
                        if (homesOnly && !em.HasComponent<ResidentialProperty>(all[i])) continue;
                        if (math.distancesq(t.p, at) > rad * rad) continue;
                        float have = 0;
                        foreach (var pr in providers)
                            foreach (var pm in pr.m)
                                if (pm.m_Type == m.m_Type && math.distancesq(pr.p, t.p) <= pm.m_Radius.max * pm.m_Radius.max)
                                    have = m.m_RadiusCombineMode == ModifierRadiusCombineMode.Additive ? 0 : math.max(have, math.abs(pm.m_Delta.max));
                        float gain = math.max(0, d - have);
                        score += gain * t.w; if (gain > 0) covered += t.w;
                    }
                }
                return score;
            }
            if (targets.Count == 0) throw new ApiException(422, "no buildings yet");
            float step = math.max(25, r.Float("step", 100));
            float2 lo = targets[0].p, hi = lo; foreach (var t in targets) { lo = math.min(lo, t.p); hi = math.max(hi, t.p); }
            var cands = new List<(float2 p, float s, float c)>();
            for (float x = lo.x; x <= hi.x; x += step)
                for (float z = lo.y; z <= hi.y; z += step)
                {
                    var at = new float2(x, z);
                    if (!targets.Any(t => math.distancesq(t.p, at) < 150 * 150)) continue;   // stay inside the built city
                    float s0 = total(at, out var c0); if (s0 > 0) cands.Add((at, s0, c0));
                }
            // best spots, kept apart so the list offers real alternatives
            var picks = new List<(float2 p, float s, float c)>();
            foreach (var cnd in cands.OrderByDescending(x => x.s))
            {
                if (picks.Any(p => math.distance(p.p, cnd.p) < 300)) continue;
                picks.Add(cnd); if (picks.Count >= r.Int("limit", 5)) break;
            }
            object current = null;
            if (exclude != Entity.Null) { var at = Actions.Positions.Of(exclude).xz; float cs = total(at, out var cc); current = new { x = Math.Round(at.x), z = Math.Round(at.y), score = Math.Round(cs), households = Math.Round(cc) }; }
            return new
            {
                prefab = r.Str("prefab"),
                effects = mods.Select(m => new { type = m.m_Type.ToString(), delta = m.m_Delta.max, radiusMeters = m.m_Radius.max, overlap = m.m_RadiusCombineMode.ToString() }),
                current,
                best = picks.Select(p => new { x = Math.Round(p.p.x), z = Math.Round(p.p.y), score = Math.Round(p.s), households = Math.Round(p.c) }),
                note = "score = effect gained x households that don't already get it from a same-effect building. Place on a free road-side lot near the best spot."
            };
        }

        [Api("GET /plan/site", "Find free spots for a building/footprint near a point BEFORE building: checks water, slope, roads, power lines (incl. corridor), pipes, buildings, pylons against the rotated footprint. requireRoad=true returns road-facing lots like a player would pick.",
            Args = "x,z; prefab (uses its lot size) or w,d (meters, d = depth from road); radius (default 200); requireRoad (default true); limit (default 10)")]
        object PlanSite(ApiRequest r)
        {
            G.RequireCity();
            float2 c = new float2(r.RequireFloat("x"), r.RequireFloat("z"));
            float2 fp = r.Has("prefab") ? SiteFinder.FootprintOf(G.EntityOf(G.FindPrefab<PrefabBase>(r.Str("prefab")))) : new float2(r.Float("w", 40), r.Float("d", 40));
            var sites = SiteFinder.Find(c, fp.x, fp.y, math.clamp(r.Float("radius", 200), 20, 1200), r.Bool("requireRoad", true), null, r.Int("limit", 10));
            // no free lot: where removing a few inner road segments would make one (what /build/place does by itself then)
            var merge = sites.Count == 0 && r.Bool("requireRoad", true) ? SiteFinder.FindSuperblock(c, fp.x, fp.y, math.clamp(r.Float("radius", 200), 20, 1200)).Take(3)
                .Select(x => new { x = Math.Round(x.site.pos.x, 1), z = Math.Round(x.site.pos.z, 1), road = x.site.road, removeSegments = x.remove.Select(Ids.Of).ToList(), zonedBuildingsInTheWay = x.growables }).ToList() : null;
            return new { footprint = new { w = fp.x, d = fp.y }, found = sites.Count, requested = SiteFinder.Explain(c, fp.x, fp.y, 0), sites = sites.Select(s => new { x = Math.Round(s.pos.x, 1), z = Math.Round(s.pos.z, 1), yaw = Math.Round(s.yaw), s.roadFacing, s.road, distance = Math.Round(s.score, 1) }).ToList(), superblocks = merge };
        }

        /// <summary>Shore spots (wet sample next to dry land) near a point, nearest first, with the direction towards land.</summary>
        public static List<(float2 p, float2 land)> ShorePoints(float2 c, float rad, float step = 8f)
        {
            int n = (int)math.ceil(rad * 2 / step) + 1; if (n > 160) { step = rad * 2 / 159; n = 160; }
            var d = new float[n, n];
            for (int i = 0; i < n; i++) for (int j = 0; j < n; j++) d[i, j] = G.WaterDepth(c.x - rad + i * step, c.y - rad + j * step);
            var res = new List<(float2, float2)>();
            for (int i = 1; i < n - 1; i++) for (int j = 1; j < n - 1; j++)
                {
                    if (d[i, j] < 1f) continue;
                    if (!(d[i - 1, j] < 0.1f || d[i + 1, j] < 0.1f || d[i, j - 1] < 0.1f || d[i, j + 1] < 0.1f)) continue;
                    res.Add((new float2(c.x - rad + i * step, c.y - rad + j * step), math.normalizesafe(new float2(d[i - 1, j] - d[i + 1, j], d[i, j - 1] - d[i, j + 1]))));
                }
            return res.OrderBy(x => math.distance(x.Item1, c)).ToList();
        }

        [Api("GET /world/water", "Where is water (lakes, rivers, sea) around a point: share of wet ground, deepest spot, and SHORE points (wet cells next to dry land), nearest first. Use this to place water pumps, sewage outlets, harbors, hydro dams.",
            Args = "x,z: center; radius (default 400, max 1000); step (sample spacing m, default 16)")]
        object Water(ApiRequest r)
        {
            G.RequireCity();
            float2 c = new float2(r.RequireFloat("x"), r.RequireFloat("z"));
            float rad = math.clamp(r.Float("radius", 400), 20, 1000), step = math.clamp(r.Float("step", 16), 8, 64);
            int n = (int)math.ceil(rad * 2 / step) + 1; if (n > 130) { step = rad * 2 / 129; n = 130; }
            var d = new float[n, n]; int wet = 0; float best = 0; float2 bestP = c;
            for (int i = 0; i < n; i++) for (int j = 0; j < n; j++)
                {
                    float x = c.x - rad + i * step, z = c.y - rad + j * step;
                    d[i, j] = G.WaterDepth(x, z);
                    if (d[i, j] > 0.5f) { wet++; if (d[i, j] > best) { best = d[i, j]; bestP = new float2(x, z); } }
                }
            var shore = new List<(float dist, object o)>();
            for (int i = 1; i < n - 1; i++) for (int j = 1; j < n - 1; j++)
                {
                    if (d[i, j] < 1.5f) continue;
                    bool dryNb = d[i - 1, j] < 0.1f || d[i + 1, j] < 0.1f || d[i, j - 1] < 0.1f || d[i, j + 1] < 0.1f;
                    if (!dryNb) continue;
                    float x = c.x - rad + i * step, z = c.y - rad + j * step;
                    // direction from water towards land (where a pump/outlet should face)
                    float2 land = new float2(d[i - 1, j] - d[i + 1, j], d[i, j - 1] - d[i, j + 1]);
                    shore.Add((math.distance(new float2(x, z), c), new { x = Math.Round(x, 1), z = Math.Round(z, 1), depth = Math.Round(d[i, j], 1), landDirection = math.normalizesafe(land) }));
                }
            return new
            {
                center = c, radius = rad, step,
                wetPercent = Math.Round(100.0 * wet / (n * n), 1),
                deepest = wet > 0 ? new { x = Math.Round(bestP.x, 1), z = Math.Round(bestP.y, 1), depth = Math.Round(best, 1) } : null,
                shoreCount = shore.Count,
                shore = shore.OrderBy(s => s.dist).Take(r.Int("limit", 20)).Select(s => s.o).ToList(),
            };
        }

        [Api("GET /world/at", "What is exactly at/near a point: closest buildings, network pieces (any layer) and zone cell. Good for checking a spot before placing.", Args = "x,z; radius (default 25)")]
        object At(ApiRequest r)
        {
            G.RequireCity();
            float2 c = new float2(r.RequireFloat("x"), r.RequireFloat("z"));
            float rad = math.clamp(r.Float("radius", 25), 1, 200);
            var em = G.EM;
            var objs = Scan.Objects(c, rad).Where(e => em.HasComponent<Building>(e) || em.HasComponent<Game.Objects.UtilityObject>(e) || em.HasComponent<Game.Objects.NetObject>(e)).Select(e => Scan.DescribeObject(e)).Take(20).ToList();
            var nets = Scan.Nets(c, rad).Where(e => em.HasComponent<Edge>(e) && !(G.NameOfPrefabOf(e) ?? "").StartsWith("Invisible")).OrderBy(e => Scan.DistanceToCurve(e, c)).Take(20)
                .Select(e => new { distance = Math.Round(Scan.DistanceToCurve(e, c), 1), net = Scan.DescribeNet(e) }).ToList();
            float wd = G.WaterDepth(c.x, c.y);
            return new { point = c, ground = G.TerrainHeight(c.x, c.y), waterDepth = Math.Round(wd, 2), waterSurface = wd > 0.05f ? (double?)Math.Round(G.TerrainHeight(c.x, c.y) + wd, 2) : null, objects = objs, nets };
        }
    }
}
