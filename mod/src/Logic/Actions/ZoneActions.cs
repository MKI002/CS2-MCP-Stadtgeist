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
using Game.Zones;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    /// <summary>Zoning with the real Zone Tool (marquee rectangles, flood-fill blocks, paint strokes, dezoning).</summary>
    public sealed class ZoneActions
    {
        [Api("POST /build/zone", "Zone with the real Zone Tool, visibly. mode=rect drags a marquee from 'from' to 'to' (start ON a zone cell next to a road so it aligns with the block); mode=fill clicks one cell and fills the whole connected block area; mode=paint drags a brush along 'points'. zone='None' dezones (right-mouse). overwrite=false only zones empty cells (keeps existing zoning). Returns cells changed per zone type.",
            Exclusive = true, Args = "zone (e.g. 'EU Residential Low','EU Residential Medium','EU Commercial Low','Office Low','Industrial Manufacturing', or 'None'); mode rect|fill|paint; from{x,z}, to{x,z} (rect); at{x,z} (fill); points (paint); overwrite (default true); force (zone even without demand); replaceBuilt (default false: cells that already have buildings keep their zoning); leaveEmpty (default false: blocks left half-zoned in the area are finished with POST /build/zone/complete)")]
        IEnumerator Zone(ApiRequest r, JobContext ctx)
        {
            string zoneName = r.Require("zone");
            bool dezone = zoneName.Equals("None", StringComparison.OrdinalIgnoreCase) || zoneName.Equals("Unzoned", StringComparison.OrdinalIgnoreCase);
            string mode = (r.Str("mode", "rect") ?? "rect").ToLowerInvariant();
            List<float3> pts;
            if (mode == "rect") pts = new List<float3> { Pt(r, "from"), Pt(r, "to") };
            else if (mode == "fill") pts = new List<float3> { Pt(r, "at") };
            else if (mode == "paint") pts = Args.Points(r, "points", 2);
            else throw new ApiException(400, "mode must be rect, fill or paint");

            // the zone tool needs a zone prefab even for dezoning; use the requested one or any unlocked one
            ZonePrefab prefab = dezone ? AnyZonePrefab() : G.FindPrefab<ZonePrefab>(zoneName);
            if (!dezone) DemandGate(prefab, r, ctx);
            var c = Args.Center(pts); float rad = math.max(60, Args.Radius(pts) + 40);
            var before = CountCells(c.xz, rad);

            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(c, rad, pitch: 55);
            yield return Driver.SelectPrefab(prefab, ctx);
            var tool = G.Sys<ZoneToolSystem>();
            tool.mode = mode == "rect" ? ZoneToolSystem.Mode.Marquee : mode == "fill" ? ZoneToolSystem.Mode.FloodFill : ZoneToolSystem.Mode.Paint;
            tool.overwrite = r.Bool("overwrite", true);
            yield return new WaitFrames(3);
            Btn b = dezone ? Btn.Secondary : Btn.Apply;

            // rect: the game aligns the marquee to the block under the start point and only takes cells whose centre is
            // inside it, so start exactly on a cell centre and remember which cells the rectangle is meant to cover
            ZoneType target = dezone ? ZoneType.None : G.EM.GetComponentData<ZoneData>(G.EntityOf(prefab)).m_ZoneType;
            bool overwrite = r.Bool("overwrite", true);
            Func<Cell, bool> wants = cell => dezone ? cell.m_Zone.m_Index != 0 : overwrite ? !cell.m_Zone.Equals(target) : cell.m_Zone.m_Index == 0;
            List<float3> intended = null; List<float3> intendedSmall = null;
            Func<Cell, bool> wantsSmall = cell => wants(cell); List<(float3 a, float3 b)> runs = null; int skippedBuilt = 0;
            // a small rectangle (a building lot or two): paint exactly the cells inside it instead of a marquee that
            // would snap to the nearest block grid and miss or overshoot cells
            bool smallPaint = false;
            if (mode == "rect" && math.abs(pts[1].x - pts[0].x) <= 40f && math.abs(pts[1].z - pts[0].z) <= 40f)
            {
                float2 lo = math.min(pts[0].xz, pts[1].xz) - 4f, hi = math.max(pts[0].xz, pts[1].xz) + 4f;
                var box = Cells((lo + hi) / 2, math.distance(lo, hi) / 2 + 4f).Where(t => t.pos.x >= lo.x && t.pos.x <= hi.x && t.pos.z >= lo.y && t.pos.z <= hi.y).ToList();
                var inBox = box.Where(t => wantsSmall(t.cell)).Select(t => t.pos).ToList();
                if (inBox.Count > 0) { smallPaint = true; intendedSmall = inBox; }
                else if (box.Count == 0) ctx.Note("warning: there are no zone cells under this rectangle (no road's zone block reaches it), so it can't be zoned");
            }
            if (mode == "rect" && !smallPaint)
            {
                var start = NearestCell(pts[0].xz, 40f);
                if (start == null) ctx.Note("no zone cell near 'from' (zones only exist along roads) - the rectangle follows the camera instead of the block grid");
                else
                {
                    if (math.distance(start.Value.pos.xz, pts[0].xz) > 6f) ctx.Note($"moved the start {math.distance(start.Value.pos.xz, pts[0].xz):0} m onto the nearest zone cell");
                    pts[0] = start.Value.pos;
                    var built = UnderBuildings((pts[0].xz + pts[1].xz) / 2, math.distance(pts[0].xz, pts[1].xz) / 2 + 20);
                    intended = CellsInRect(pts[0], pts[1], start.Value.dir, wants).Where(p => !built(p.xz)).ToList();
                    // never change the zoning under buildings that already grew there (that condemns them) unless asked
                    if ((overwrite || dezone) && !r.Bool("replaceBuilt", false))
                    {
                        var inside = InRect(pts[0], pts[1], start.Value.dir);
                        var all = CellsAt((pts[0].xz + pts[1].xz) / 2, math.distance(pts[0].xz, pts[1].xz) / 2 + 12f).Where(t => inside(t.pos.xz) && wants(t.cell)).ToList();
                        skippedBuilt = all.Count(t => (t.cell.m_State & CellFlags.Occupied) != 0);
                        if (skippedBuilt > 0)
                        {
                            intended = all.Where(t => (t.cell.m_State & CellFlags.Occupied) == 0 && !built(t.pos.xz)).Select(t => t.pos).ToList();
                            // one marquee per unbroken run of free cells in each block row
                            runs = new List<(float3 a, float3 b)>();
                            foreach (var row in all.GroupBy(t => (t.block, t.y)))
                            {
                                var blk = G.EM.GetComponentData<Block>(row.Key.block); int? x0 = null, last = null;
                                foreach (var t in row.OrderBy(t => t.x).Concat(new[] { (row.Key.block, int.MaxValue, row.Key.y, float3.zero, default(Cell)) }))
                                {
                                    bool free = t.Item2 != int.MaxValue && (t.Item5.m_State & CellFlags.Occupied) == 0;
                                    bool contiguous = last.HasValue && t.Item2 == last.Value + 1;
                                    if (x0.HasValue && (!free || !contiguous))
                                    { runs.Add((ZoneUtils.GetCellPosition(blk, new int2(x0.Value, row.Key.y)), ZoneUtils.GetCellPosition(blk, new int2(last.Value, row.Key.y)))); x0 = null; }
                                    if (free && !x0.HasValue) x0 = t.Item2;
                                    last = t.Item2;
                                }
                            }
                            ctx.Note($"kept the zoning under {skippedBuilt} cells that already have buildings (replaceBuilt=true to change them too)");
                        }
                    }
                    var dm = dezone ? null : DemandFor(prefab.name);
                    if (dm != null && !r.Bool("force", false))
                    {
                        int room = 100 + dm.Value.demand * 10 - VacantCells(prefab);
                        if (intended.Count > Math.Max(room, 0) * 1.5f + 30)
                            throw new ApiException(422, $"this rectangle would zone {intended.Count} {prefab.name} cells, but the demand ({dm.Value.demand}/100) only supports about {Math.Max(room, 0)} more. Zone a smaller area (or pass force=true).");
                    }
                }
            }

            yield return Driver.Glide(pts[0]);
            if (mode == "fill")
            {
                if (!(dezone ? VirtualInput.SecondaryAllowed : VirtualInput.ApplyAllowed))
                {
                    yield return Driver.End();
                    throw new ApiException(422, "nothing to fill here: the point must be on a zone cell (next to a road) whose zoning differs from the requested zone");
                }
                yield return Driver.Click(b);
            }
            else if (intendedSmall != null)
            {
                tool.mode = ZoneToolSystem.Mode.Paint; yield return new WaitFrames(3);
                foreach (var m in intendedSmall)
                {
                    yield return Driver.Glide(m, 200f);
                    VirtualInput.Down(b); yield return new WaitFrames(2); VirtualInput.Up(b); yield return new WaitFrames(1);
                }
                tool.mode = ZoneToolSystem.Mode.Marquee;
                intended = intendedSmall;   // verified like the rectangle below
            }
            else if (runs != null)
            {
                foreach (var (ra, rb) in runs)
                {
                    yield return Driver.Glide(ra, 260f);
                    VirtualInput.Down(b); yield return new WaitFrames(3);
                    yield return Driver.Drag(new List<float3> { ra, rb }, 16, 260);
                    yield return new WaitFrames(2); VirtualInput.Up(b); yield return new WaitFrames(4);
                }
            }
            else
            {
                VirtualInput.Down(b);
                yield return new WaitFrames(3);
                var path = mode == "rect" ? new List<float3> { pts[0], pts[1] } : pts;
                yield return Driver.Drag(path, stepMeters: mode == "rect" ? 24 : 8, speedMps: mode == "rect" ? 260 : 120);
                yield return new WaitFrames(3);
                VirtualInput.Up(b);
                yield return new WaitFrames(4);
            }
            int stragglers = 0;
            if (intended != null && intended.Count > 0)
            {
                // check what the marquee actually zoned; paint exactly the cells it left out (e.g. a row on a neighbouring block)
                yield return new WaitFrames(8);
                var left = intended.Where(p => { var cell = CellAt(p.xz); return cell.HasValue && wants(cell.Value); }).ToList();
                if (left.Count > 0)
                {
                    tool.mode = ZoneToolSystem.Mode.Paint;
                    yield return new WaitFrames(3);
                    foreach (var m in left.Take(400))
                    {
                        yield return Driver.Glide(m, 220f);
                        VirtualInput.Down(b); yield return new WaitFrames(2); VirtualInput.Up(b); yield return new WaitFrames(1);
                        stragglers++;
                    }
                    tool.mode = ZoneToolSystem.Mode.Marquee;
                    ctx.Note($"painted {left.Count} of {intended.Count} cells one by one (outside the rectangle snap)");
                }
            }
            yield return new WaitSeconds(0.3f);
            yield return Driver.End();
            yield return new WaitFrames(6);
            // without gaps (playtest: "only zoning half the available space"): blocks this left half-zoned get finished
            if (!r.Bool("leaveEmpty", false) && !dezone && mode != "paint")
            {
                var co = new Sub.Outcome();
                yield return Sub.Run("/build/zone/complete", new { x = c.x, z = c.z, radius = math.min(800f, rad) }, ctx, co);
                if (!co.Ok) ctx.Note("completing half-zoned blocks failed: " + co.Message);
            }
            var after = CountCells(c.xz, rad);
            var changes = after.Keys.Union(before.Keys).Select(k => new { zone = k, before = before.TryGetValue(k, out var x) ? x : 0, after = after.TryGetValue(k, out var y) ? y : 0 })
                               .Where(d => d.before != d.after).ToList();
            if (changes.Count == 0) ctx.Note("no cells changed (maybe already zoned, or the area has no zone cells: zones only exist along roads)");
            if (NetActions.Film(r)) dir?.Play(ShotFactory.ForBuild("zone", pts, rad));
            yield return new { ok = true, zone = dezone ? "None" : prefab.name, mode, cellsTargeted = intended?.Count, skippedBuilt, paintedStragglers = stragglers, changes, log = ctx.Log };
        }

        [Api("POST /build/zone/road", "Zone both sides (or one side) of existing road segments with marquee drags along each segment. Easiest way to zone a new street.",
            Exclusive = true, Args = "zone; segments [ids] or points [{x,z}] near the road; side both|left|right (relative to segment direction); depth cells 1-6 (default 6; the rest of each block is zoned too unless leaveEmpty=true); leaveEmpty (default false); force (zone even without demand / with many empty zoned cells); overwrite (default false = keep existing zoning); method auto|fill|marquee (default auto: fill tool per enclosed area when the estimated area fits the demand, marquee otherwise)")]
        IEnumerator ZoneRoad(ApiRequest r, JobContext ctx)
        {
            string zoneName = r.Require("zone");
            var prefab = G.FindPrefab<ZonePrefab>(zoneName);
            DemandGate(prefab, r, ctx);
            var segs = new List<Entity>();
            if (r.Has("segments"))
                foreach (var id in r.Get<string[]>("segments"))
                {
                    // segments get replaced when roads are edited; skip stale ids instead of failing the whole call
                    var e = Ids.Parse(id);
                    if (G.Alive(e) && G.EM.HasComponent<Edge>(e)) segs.Add(e); else ctx.Note($"segment {id} no longer exists (replaced or demolished) - skipped it");
                }
            if (r.Has("points"))
                foreach (var p in Args.Points(r))
                {
                    var near = Scan.Nets(p.xz, 30).Where(e => G.EM.HasComponent<Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == "road").OrderBy(e => Scan.DistanceToCurve(e, p.xz)).FirstOrDefault();
                    if (near != Entity.Null && !segs.Contains(near)) segs.Add(near);
                }
            if (segs.Count == 0) throw new ApiException(400, "no road segments given/found");
            string side = r.Str("side", "both");
            int depth = math.clamp(r.Int("depth", 6), 1, 6);

            // Drag targets come from the real zone blocks the game created along each segment: the drag starts ON
            // the block's first cell (so the marquee aligns to the block grid, not the camera) and ends on the far cell.
            var em = G.EM;
            var drags = new List<(float3 a, float3 b, Entity block, int x0, int x1, int y0, int y1)>();
            foreach (var s in segs)
            {
                if (!em.HasBuffer<SubBlock>(s)) continue;
                var bez = em.GetComponentData<Curve>(s).m_Bezier;
                float3 d = math.normalizesafe(bez.d - bez.a); float2 left = new float2(-d.z, d.x);
                foreach (var sb in em.GetBuffer<SubBlock>(s, true))
                {
                    var blkE = sb.m_SubBlock;
                    if (!em.Exists(blkE) || !em.HasComponent<Block>(blkE)) continue;
                    var blk = em.GetComponentData<Block>(blkE);
                    int4 va = em.HasComponent<ValidArea>(blkE) ? em.GetComponentData<ValidArea>(blkE).m_Area : new int4(0, blk.m_Size.x, 0, blk.m_Size.y);
                    if (va.y <= va.x || va.w <= va.z) continue;
                    bool isLeft = math.dot(blk.m_Position.xz - Colossal.Mathematics.MathUtils.Position(bez, 0.5f).xz, left) > 0;
                    if (side == "left" && !isLeft || side == "right" && isLeft) continue;
                    // which row touches the road? compare row 0 vs last row distance to the segment
                    var r0 = ZoneUtils.GetCellPosition(blk, new int2(va.x, 0));
                    var rN = ZoneUtils.GetCellPosition(blk, new int2(va.x, blk.m_Size.y - 1));
                    bool frontIs0 = Scan.DistanceToCurve(s, r0.xz) <= Scan.DistanceToCurve(s, rN.xz);
                    int y0, y1;
                    if (frontIs0) { y0 = math.max(va.z, 0); y1 = math.min(va.w, depth) - 1; }
                    else { y1 = math.min(va.w, blk.m_Size.y) - 1; y0 = math.max(va.z, blk.m_Size.y - depth); }
                    if (y1 < y0) continue;
                    int yNear = frontIs0 ? y0 : y1, yFar = frontIs0 ? y1 : y0;
                    var pa = ZoneUtils.GetCellPosition(blk, new int2(va.x, yNear));
                    var pb = ZoneUtils.GetCellPosition(blk, new int2(va.y - 1, yFar));
                    drags.Add((pa, pb, blkE, va.x, va.y - 1, y0, y1));
                }
            }
            if (drags.Count == 0) throw new ApiException(422, "these road segments have no zone blocks (roads too short, or not a zonable road type)");
            var allPts = drags.SelectMany(x => new[] { x.a, x.b }).ToList();
            var c = Args.Center(allPts); float rad = Args.Radius(allPts) + 40;
            // wind sanity: smoke from industry must not drift over homes
            var wind = Query.Environment.AverageWind(c.xz, rad + 400);
            if (math.lengthsq(wind) > 1e-4f && !r.Bool("ignoreWind", false))
            {
                bool industrial = Query.Environment.IsIndustrial(prefab.name), residential = Query.Environment.IsResidential(prefab.name);
                int homesInPlume = industrial ? Query.Environment.ZonedCellsInPlume(c.xz, wind, 700, Query.Environment.IsResidential) : 0;
                int industryUpwind = residential ? Query.Environment.ZonedCellsInPlume(c.xz, -wind, 700, Query.Environment.IsIndustrial) : 0;
                if (homesInPlume > 30) throw new ApiException(422, $"wind check: the wind blows {Query.Environment.Compass(wind)} here, so smoke from industry at ({c.x:0},{c.z:0}) would drift over {homesInPlume} residential cells. Put industry {Query.Environment.Compass(wind)} of the homes (see GET /world/wind), or pass ignoreWind=true.");
                if (industryUpwind > 30) throw new ApiException(422, $"wind check: {industryUpwind} industrial cells lie upwind ({Query.Environment.Compass(-wind)}) of ({c.x:0},{c.z:0}); new homes here would sit in their smoke. Choose a spot {Query.Environment.Compass(-wind)} of the industry, or pass ignoreWind=true.");
                if (homesInPlume > 0 || industryUpwind > 0) ctx.Note($"wind check: minor overlap with the smoke plume (wind towards {Query.Environment.Compass(wind)})");
            }
            var before = CountCells(c.xz, rad);

            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(c, rad, pitch: 55);
            yield return Driver.SelectPrefab(prefab, ctx);
            var tool = G.Sys<ZoneToolSystem>();
            // fill (default for full-depth zoning): one click with the game's fill tool zones every connected empty
            // cell - a whole enclosed block from all four streets at once. Marquee drags for partial depth/sides.
            // marquee per block by default: the fill tool floods the whole connected empty area at once, which can't be capped
            // auto (default): the fill tool for each enclosed empty area that fits within what demand allows (estimated
            // first), the marquee for areas that would flood too far; 'fill' / 'marquee' force one of them
            string method = (r.Str("method") ?? "auto").ToLowerInvariant();
            // zone only what the demand can absorb: stop adding blocks once the empty zoned cells of this type reach that
            var dem = DemandFor(prefab.name); bool capped = dem != null && !r.Bool("force", false);
            int budget = capped ? 100 + dem.Value.demand * 10 : int.MaxValue; int stoppedAt = -1;
            // empty zone cells around, for estimating how far a fill click would flood (orthogonal neighbours, 8 m apart)
            var emptyCells = new HashSet<long>();
            long CK(float2 q) => ((long)math.round(q.x / 2f) << 32) ^ (uint)(int)math.round(q.y / 2f);
            var emptyPos = new Dictionary<long, float2>();
            if (method != "marquee")
                foreach (var t in Cells(c.xz, rad + 600))
                    if (t.cell.m_Zone.m_Index == 0 && (t.cell.m_State & CellFlags.Occupied) == 0) { var k = CK(t.pos.xz); emptyCells.Add(k); emptyPos[k] = t.pos.xz; }
            int FloodSize(float2 seed, int limit)
            {
                // cells are on block grids that may be rotated against each other: look for neighbours within 9 m
                var seen = new HashSet<long> { CK(seed) }; var q = new Queue<float2>(); q.Enqueue(seed);
                while (q.Count > 0 && seen.Count <= limit)
                {
                    var p0 = q.Dequeue();
                    for (float dx = -8; dx <= 8; dx += 2) for (float dz = -8; dz <= 8; dz += 2)
                    {
                        var k = CK(p0 + new float2(dx, dz));
                        if (seen.Contains(k) || !emptyCells.Contains(k)) continue;
                        var pn = emptyPos[k]; if (math.distance(pn, p0) > 9f) continue;
                        seen.Add(k); q.Enqueue(pn);
                    }
                }
                return seen.Count;
            }
            // the game applies zoning a few frames late (more under load), so count what we zoned ourselves as well
            int startVacant = capped ? VacantCells(prefab) : 0, added = 0;
            int Vacant() => Math.Max(VacantCells(prefab), startVacant + added);
            bool Full() => capped && Vacant() >= budget;
            int EmptyCount(Entity b, int x0, int x1, int y0, int y1)
            {
                var bk = em.GetComponentData<Block>(b); var cs = em.GetBuffer<Cell>(b, true); int n = 0;
                for (int y = y0; y <= y1; y++) for (int x = x0; x <= x1; x++)
                {
                    int i = y * bk.m_Size.x + x; if (i < 0 || i >= cs.Length) continue;
                    var cell = cs[i];
                    if ((cell.m_State & CellFlags.Visible) != 0 && (cell.m_State & (CellFlags.Blocked | CellFlags.Occupied)) == 0 && cell.m_Zone.m_Index == 0) n++;
                }
                return n;
            }
            tool.mode = method == "fill" ? ZoneToolSystem.Mode.FloodFill : ZoneToolSystem.Mode.Marquee;
            tool.selectedSnap |= Snap.ExistingGeometry | Snap.CellLength;
            tool.overwrite = r.Bool("overwrite", false);
            yield return new WaitFrames(3);
            int fixedUp = 0, fills = 0, skipped = 0;
            for (int di = 0; di < drags.Count; di++)
            {
                var dr = drags[di];
                if (Full()) { stoppedAt = di; break; }
                // skip blocks whose target cells are all zoned already (no visible re-zoning of finished areas)
                if (!em.Exists(dr.block) || !em.HasBuffer<Cell>(dr.block)) continue;
                {
                    var b0 = em.GetComponentData<Block>(dr.block); var c0 = em.GetBuffer<Cell>(dr.block, true); bool anyEmpty = false;
                    for (int y = dr.y0; y <= dr.y1 && !anyEmpty; y++) for (int x = dr.x0; x <= dr.x1; x++)
                    {
                        int i = y * b0.m_Size.x + x; if (i < 0 || i >= c0.Length) continue;
                        var cell = c0[i];
                        if ((cell.m_State & CellFlags.Visible) == 0 || (cell.m_State & (CellFlags.Blocked | CellFlags.Occupied)) != 0) continue;
                        if (cell.m_Zone.m_Index == 0 || (r.Bool("overwrite", false) && G.PrefabName(G.Sys<Game.Prefabs.ZoneSystem>().GetPrefab(cell.m_Zone)) != prefab.name)) { anyEmpty = true; break; }
                    }
                    if (!anyEmpty) { skipped++; continue; }
                }
                bool useFill = method == "fill";
                float3? autoSeed = null;
                if (method == "auto")
                {
                    var blkA = em.GetComponentData<Block>(dr.block); var cellsA = em.GetBuffer<Cell>(dr.block, true);
                    for (int y = dr.y0; y <= dr.y1 && autoSeed == null; y++) for (int x = dr.x0; x <= dr.x1; x++)
                    {
                        int i = y * blkA.m_Size.x + x; if (i < 0 || i >= cellsA.Length) continue;
                        var cell = cellsA[i];
                        if ((cell.m_State & CellFlags.Visible) == 0 || (cell.m_State & (CellFlags.Blocked | CellFlags.Occupied)) != 0 || cell.m_Zone.m_Index != 0) continue;
                        autoSeed = ZoneUtils.GetCellPosition(blkA, new int2(x, y)); break;
                    }
                    int room = capped ? budget - Vacant() : 100000;
                    // fill only whole blocks (depth 6, overwrite off) and only when the flooded area fits the demand room
                    if (autoSeed != null && depth >= 6 && !r.Bool("overwrite", false))
                    {
                        int size = FloodSize(autoSeed.Value.xz, Math.Min(room, 6000) + 1);
                        useFill = size <= room && size <= 6000;
                        if (useFill) added += size;
                    }
                }
                tool.mode = useFill ? ZoneToolSystem.Mode.FloodFill : ZoneToolSystem.Mode.Marquee;
                yield return new WaitFrames(2);
                if (useFill)
                {
                    var blk = em.GetComponentData<Block>(dr.block); var cells = em.GetBuffer<Cell>(dr.block, true);
                    float3? seed = null;
                    for (int y = dr.y0; y <= dr.y1 && seed == null; y++) for (int x = dr.x0; x <= dr.x1; x++)
                    {
                        int i = y * blk.m_Size.x + x; if (i < 0 || i >= cells.Length) continue;
                        var cell = cells[i];
                        if ((cell.m_State & CellFlags.Visible) == 0 || (cell.m_State & (CellFlags.Blocked | CellFlags.Occupied)) != 0 || cell.m_Zone.m_Index != 0) continue;
                        seed = ZoneUtils.GetCellPosition(blk, new int2(x, y)); break;
                    }
                    if (seed == null) continue;
                    yield return Driver.Glide(seed.Value);
                    yield return new WaitFrames(3);
                    VirtualInput.Down(Btn.Apply); yield return new WaitFrames(2); VirtualInput.Up(Btn.Apply);
                    fills++;
                    yield return new WaitFrames(10);      // let the game apply before checking the next block
                    // the flood zoned these cells: drop them from the estimate set
                    foreach (var t in Cells(autoSeed?.xz ?? seed.Value.xz, 400)) if (t.cell.m_Zone.m_Index != 0) emptyCells.Remove(CK(t.pos.xz));
                    continue;
                }
                added += EmptyCount(dr.block, dr.x0, dr.x1, dr.y0, dr.y1);
                yield return Driver.Glide(dr.a);
                VirtualInput.Down(Btn.Apply);
                yield return new WaitFrames(3);
                yield return Driver.Drag(new List<float3> { dr.a, dr.b }, 16, 200);
                yield return new WaitFrames(2);
                VirtualInput.Up(Btn.Apply);
                yield return new WaitFrames(6);
            }
            tool.mode = ZoneToolSystem.Mode.Marquee;
            if (fills > 0) ctx.Note($"filled {fills} areas with the fill tool");
            if (skipped > 0) ctx.Note($"skipped {skipped} blocks that were already zoned");
            // no empty land left behind: unless leaveEmpty=true, the rest of every block we zoned (rows deeper than
            // 'depth') gets the same zone too, with one marquee over the whole block that only takes empty cells
            bool fillRest = !r.Bool("leaveEmpty", false);
            var underBuilding = UnderBuildings(c.xz, rad);
            int4 Rows(Entity b, (float3 a, float3 b, Entity block, int x0, int x1, int y0, int y1) dr)
            {
                if (!fillRest) return new int4(dr.x0, dr.x1, dr.y0, dr.y1);
                var bk = em.GetComponentData<Block>(b);
                int4 va = em.HasComponent<ValidArea>(b) ? em.GetComponentData<ValidArea>(b).m_Area : new int4(0, bk.m_Size.x, 0, bk.m_Size.y);
                return new int4(va.x, va.y - 1, va.z, va.w - 1);
            }
            bool EmptyIn(Entity b, int4 a)
            {
                var bk = em.GetComponentData<Block>(b); var cs = em.GetBuffer<Cell>(b, true);
                for (int y = a.z; y <= a.w; y++) for (int x = a.x; x <= a.y; x++)
                {
                    int i = y * bk.m_Size.x + x; if (i < 0 || i >= cs.Length) continue;
                    var cell = cs[i];
                    if ((cell.m_State & CellFlags.Visible) != 0 && (cell.m_State & (CellFlags.Blocked | CellFlags.Occupied)) == 0 && cell.m_Zone.m_Index == 0
                        && !underBuilding(ZoneUtils.GetCellPosition(bk, new int2(x, y)).xz)) return true;
                }
                return false;
            }
            int restBlocks = 0;
            if (fillRest)
            {
                tool.mode = ZoneToolSystem.Mode.Marquee; tool.overwrite = false;
                yield return new WaitFrames(3);
                foreach (var dr in drags.Take(stoppedAt >= 0 ? stoppedAt : drags.Count))
                {
                    // no Full() check: a block that got its front rows finishes whole (the demand cap may overshoot by one
                    // block per street; playtest feedback: "5 x 10 grid but it only zones 3 x 10")
                    if (!em.Exists(dr.block) || !em.HasBuffer<Cell>(dr.block)) continue;
                    var a = Rows(dr.block, dr);
                    if (!EmptyIn(dr.block, a)) continue;
                    var bk = em.GetComponentData<Block>(dr.block);
                    added += EmptyCount(dr.block, a.x, a.y, a.z, a.w);
                    var pa = ZoneUtils.GetCellPosition(bk, new int2(a.x, a.z)); var pb = ZoneUtils.GetCellPosition(bk, new int2(a.y, a.w));
                    yield return Driver.Glide(pa);
                    VirtualInput.Down(Btn.Apply); yield return new WaitFrames(3);
                    yield return Driver.Drag(new List<float3> { pa, pb }, 16, 200);
                    yield return new WaitFrames(2); VirtualInput.Up(Btn.Apply); yield return new WaitFrames(6);
                    restBlocks++;
                }
                tool.overwrite = r.Bool("overwrite", false);
                if (restBlocks > 0) ctx.Note($"zoned the rest of {restBlocks} blocks too, so no empty land is left behind (leaveEmpty=true to keep it free)");
            }
            // verify every targeted cell; any stragglers get a precise paint pass over exactly those cells
            var missing = new List<float3>();
            foreach (var dr in drags.Take(stoppedAt >= 0 ? stoppedAt : drags.Count))
            {
                if (!em.Exists(dr.block) || !em.HasBuffer<Cell>(dr.block)) continue;
                var blk = em.GetComponentData<Block>(dr.block); var cells = em.GetBuffer<Cell>(dr.block, true);
                var ra = Rows(dr.block, dr);
                for (int y = ra.z; y <= ra.w; y++) for (int x = ra.x; x <= ra.y; x++)
                {
                    int i = y * blk.m_Size.x + x; if (i < 0 || i >= cells.Length) continue;
                    var cell = cells[i];
                    if ((cell.m_State & CellFlags.Visible) == 0 || (cell.m_State & (CellFlags.Blocked | CellFlags.Occupied)) != 0) continue;
                    if (cell.m_Zone.m_Index == 0) { var cp = ZoneUtils.GetCellPosition(blk, new int2(x, y)); if (!underBuilding(cp.xz)) missing.Add(cp); }
                }
            }
            if (missing.Count > 0)
            {
                tool.mode = ZoneToolSystem.Mode.Paint;
                yield return new WaitFrames(3);
                foreach (var m in missing.Take(400))
                {
                    yield return Driver.Glide(m, 220f);
                    VirtualInput.Down(Btn.Apply); yield return new WaitFrames(2); VirtualInput.Up(Btn.Apply); yield return new WaitFrames(1);
                    fixedUp++;
                }
            }
            yield return Driver.End();
            yield return new WaitFrames(6);
            // without gaps (playtest: "only zoning half the available space"): blocks this left half-zoned get finished
            if (!r.Bool("leaveEmpty", false))
            {
                var co = new Sub.Outcome();
                yield return Sub.Run("/build/zone/complete", new { x = c.x, z = c.z, radius = math.min(800f, rad) }, ctx, co);
                if (!co.Ok) ctx.Note("completing half-zoned blocks failed: " + co.Message);
            }
            var after = CountCells(c.xz, rad);
            var changes = after.Keys.Union(before.Keys).Select(k => new { zone = k, before = before.TryGetValue(k, out var x) ? x : 0, after = after.TryGetValue(k, out var y) ? y : 0 }).Where(d => d.before != d.after).ToList();
            if (NetActions.Film(r)) dir?.Play(ShotFactory.ForBuild("zone", allPts, rad));
            if (stoppedAt >= 0) ctx.Note($"stopped after {stoppedAt} of {drags.Count} blocks: {VacantCells(prefab)} empty {prefab.name} cells are enough for the current demand ({dem.Value.demand}/100); zone the rest when demand comes back (force=true overrides)");
            if (missing.Count > 400) ctx.Note($"warning: {missing.Count - 400} empty cells could not be zoned in this call");
            yield return new { ok = true, zone = prefab.name, segments = segs.Count, blocks = drags.Count, restBlocks, paintedStragglers = fixedUp, changes, log = ctx.Log };
        }

        /// <summary>Every visible, unblocked zone cell near a point, with its block's direction.</summary>
        /// <summary>Like Cells, with the block and cell index (for drags that must stay inside one block row).</summary>
        static IEnumerable<(Entity block, int x, int y, float3 pos, Cell cell)> CellsAt(float2 c, float rad)
        {
            var em = G.EM;
            foreach (var be in Scan.ZoneBlocks(c, rad))
            {
                if (!em.HasBuffer<Cell>(be)) continue;
                var blk = em.GetComponentData<Block>(be); var cells = em.GetBuffer<Cell>(be, true);
                for (int y = 0; y < blk.m_Size.y; y++) for (int x = 0; x < blk.m_Size.x; x++)
                {
                    var cell = cells[y * blk.m_Size.x + x];
                    if ((cell.m_State & CellFlags.Visible) == 0 || (cell.m_State & CellFlags.Blocked) != 0) continue;
                    var p = ZoneUtils.GetCellPosition(blk, new int2(x, y));
                    if (math.distance(p.xz, c) <= rad) yield return (be, x, y, p, cell);
                }
            }
        }

        /// <summary>The marquee test the game uses: is a point inside the rectangle from a to b along dir (4 m padding)?</summary>
        static Func<float2, bool> InRect(float3 a, float3 b, float2 dir)
        {
            float2 right = new float2(dir.y, -dir.x), d = b.xz - a.xz;
            float u = math.dot(d, dir), v = math.dot(d, right);
            if (u < 0) { dir = -dir; u = -u; }
            if (v < 0) { right = -right; v = -v; }
            return q => { var w = q - a.xz; float qu = math.dot(w, dir), qv = math.dot(w, right); return qu > -3.5f && qu < u + 3.5f && qv > -3.5f && qv < v + 3.5f; };
        }

        /// <summary>Zoned residential (or mixed) cells within rad of c, or homes standing there: no place for noisy, dirty industry.</summary>
        public static bool NearHomes(float2 c, float rad)
        {
            var zs = G.Sys<Game.Prefabs.ZoneSystem>();
            foreach (var t in Cells(c, rad))
            {
                if (t.cell.m_Zone.m_Index == 0 || math.distance(t.pos.xz, c) > rad) continue;
                var n = G.PrefabName(zs.GetPrefab(t.cell.m_Zone)) ?? "";
                if (n.IndexOf("Residential", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("Mixed", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return Scan.Objects(c, rad).Any(e => G.EM.HasComponent<Game.Buildings.ResidentialProperty>(e) && math.distance(Positions.Of(e).xz, c) <= rad);
        }

        static IEnumerable<(float3 pos, float2 dir, Cell cell)> Cells(float2 c, float rad)
        {
            var em = G.EM;
            foreach (var be in Scan.ZoneBlocks(c, rad))
            {
                if (!em.HasBuffer<Cell>(be)) continue;
                var blk = em.GetComponentData<Block>(be); var cells = em.GetBuffer<Cell>(be, true);
                for (int y = 0; y < blk.m_Size.y; y++) for (int x = 0; x < blk.m_Size.x; x++)
                {
                    var cell = cells[y * blk.m_Size.x + x];
                    if ((cell.m_State & CellFlags.Visible) == 0 || (cell.m_State & CellFlags.Blocked) != 0) continue;
                    var p = ZoneUtils.GetCellPosition(blk, new int2(x, y));
                    if (math.distance(p.xz, c) <= rad) yield return (p, blk.m_Direction, cell);
                }
            }
        }

        /// <summary>
        /// Zone only what the city wants: refuse when the game's demand bar for this zone type is (near) empty, or when
        /// plenty of zoned cells of this type are still waiting for buildings. force=true overrides.
        /// </summary>
        static void DemandGate(ZonePrefab prefab, ApiRequest r, JobContext ctx)
        {
            if (r.Bool("force", false)) return;
            var d = DemandFor(prefab.name); if (d == null) return;
            var (demand, what) = d.Value;
            int vacant = VacantCells(prefab), enough = 100 + demand * 10;
            if (demand <= 5) throw new ApiException(422, $"no demand for {what} right now (demand {demand}/100): zoning more would stay empty. Zone what the demand bars ask for (GET /city/demand), or pass force=true.");
            if (vacant >= enough) throw new ApiException(422, $"{vacant} {prefab.name} cells are already zoned and still empty - enough for the current demand ({demand}/100). Let them fill first, or pass force=true.");
            if (demand < 30) ctx.Note($"warning: {what} demand is low ({demand}/100); {vacant} zoned cells of this type are still empty");
        }

        /// <summary>The game's demand bar (0-100) for the kind of zone a zone prefab is.</summary>
        public static (int demand, string what)? DemandFor(string zoneName)
        {
            string n = zoneName.ToLowerInvariant();
            var res = G.Sys<Game.Simulation.ResidentialDemandSystem>(); var com = G.Sys<Game.Simulation.CommercialDemandSystem>(); var ind = G.Sys<Game.Simulation.IndustrialDemandSystem>();
            if (n.Contains("commercial")) return (com.buildingDemand, "commercial");
            if (n.Contains("office")) return (ind.officeBuildingDemand, "office");
            if (n.Contains("industr")) return (math.max(ind.industrialBuildingDemand, ind.storageBuildingDemand), "industrial");
            if (n.Contains("low") && !n.Contains("lowrent")) return (res.buildingDemand.x, "low-density residential");
            if (n.Contains("medium") || n.Contains("row")) return (res.buildingDemand.y, "medium-density residential");
            if (n.Contains("residential") || n.Contains("mixed")) return (res.buildingDemand.z, "high-density residential");
            return null;
        }

        /// <summary>Zoned cells of this zone type that have no building yet, city-wide.</summary>
        public static int VacantCells(ZonePrefab prefab)
        {
            var target = G.EM.GetComponentData<ZoneData>(G.EntityOf(prefab)).m_ZoneType;
            // one pass over all cells counts every zone type; reused for the rest of the frame (the audit asks per zone)
            if (s_VacantFrame != UnityEngine.Time.frameCount)
            {
                s_Vacant.Clear(); s_VacantFrame = UnityEngine.Time.frameCount;
                foreach (var t in Cells(float2.zero, 1e6f))
                    if ((t.cell.m_State & CellFlags.Occupied) == 0) { s_Vacant.TryGetValue(t.cell.m_Zone.m_Index, out var n); s_Vacant[t.cell.m_Zone.m_Index] = n + 1; }
            }
            return s_Vacant.TryGetValue(target.m_Index, out var v) ? v : 0;
        }
        static readonly Dictionary<ushort, int> s_Vacant = new Dictionary<ushort, int>(); static int s_VacantFrame = -1;

        /// <summary>True where a placed (non-zoned) building stands - a fire station, park, plant... Zoning those cells does nothing.</summary>
        static Func<float2, bool> UnderBuildings(float2 c, float rad)
        {
            var em = G.EM;
            var foot = Scan.Objects(c, rad + 100).Where(e => em.HasComponent<Game.Buildings.Building>(e) && !Driver.IsGrowable(e) && em.HasComponent<ObjectGeometryData>(G.PrefabOf(e)))
                .Select(e => (tr: em.GetComponentData<Game.Objects.Transform>(e), b: em.GetComponentData<ObjectGeometryData>(G.PrefabOf(e)).m_Bounds)).ToList();
            return p => foot.Any(f =>
            {
                var l = math.mul(math.inverse(f.tr.m_Rotation), new float3(p.x, f.tr.m_Position.y, p.y) - f.tr.m_Position);
                return l.x > f.b.min.x && l.x < f.b.max.x && l.z > f.b.min.z && l.z < f.b.max.z;
            });
        }

        static (float3 pos, float2 dir)? NearestCell(float2 p, float maxDist)
        {
            var best = Cells(p, maxDist).OrderBy(t => math.distance(t.pos.xz, p)).Take(1).ToList();
            return best.Count == 0 ? ((float3, float2)?)null : (best[0].pos, best[0].dir);
        }

        static Cell? CellAt(float2 p)
        {
            var hit = Cells(p, 2f).Take(1).ToList();
            return hit.Count == 0 ? (Cell?)null : hit[0].cell;
        }

        /// <summary>Cells (that still need changing) whose centre lies in the marquee the game builds from a to b along dir (4 m padding, like ZoneToolSystem).</summary>
        static List<float3> CellsInRect(float3 a, float3 b, float2 dir, Func<Cell, bool> wants)
        {
            float2 right = new float2(dir.y, -dir.x), d = b.xz - a.xz;
            float u = math.dot(d, dir), v = math.dot(d, right);
            if (u < 0) { dir = -dir; u = -u; }
            if (v < 0) { right = -right; v = -v; }
            var mid = (a.xz + b.xz) / 2;
            return Cells(mid, math.length(d) / 2 + 12f)
                .Where(t => { var q = t.pos.xz - a.xz; float qu = math.dot(q, dir), qv = math.dot(q, right); return qu > -3.5f && qu < u + 3.5f && qv > -3.5f && qv < v + 3.5f && wants(t.cell); })
                .Select(t => t.pos).ToList();
        }

        static float3 Pt(ApiRequest r, string k)
        {
            var t = r.Token(k) ?? throw new ApiException(400, $"missing '{k}' {{x,z}}");
            return G.Ground((float)t["x"], (float)t["z"]);
        }

        static ZonePrefab AnyZonePrefab()
        {
            foreach (var (name, e, p) in G.AllPrefabs())
                if (p is ZonePrefab z && !G.IsLocked(e) && name.IndexOf("Residential Low", StringComparison.OrdinalIgnoreCase) >= 0) return z;
            foreach (var (name, e, p) in G.AllPrefabs()) if (p is ZonePrefab z && !G.IsLocked(e)) return z;
            throw new ApiException(500, "no zone prefab available");
        }

        public static Dictionary<string, int> CountCells(float2 c, float rad)
        {
            var em = G.EM; var zs = G.Sys<ZoneSystem>();
            var res = new Dictionary<string, int>();
            foreach (var b in Scan.ZoneBlocks(c, rad))
            {
                if (!em.HasBuffer<Cell>(b)) continue;
                var cells = em.GetBuffer<Cell>(b); var blk = em.GetComponentData<Block>(b);
                for (int i = 0; i < cells.Length; i++)
                {
                    var cell = cells[i];
                    if ((cell.m_State & CellFlags.Visible) == 0 || (cell.m_State & CellFlags.Blocked) != 0) continue;
                    var pos = ZoneUtils.GetCellPosition(blk, i);
                    if (math.distance(pos.xz, c) > rad) continue;
                    string zn = cell.m_Zone.m_Index == 0 ? "None" : (G.PrefabName(zs.GetPrefab(cell.m_Zone)) ?? "zone#" + cell.m_Zone.m_Index);
                    res[zn] = res.TryGetValue(zn, out var n) ? n + 1 : 1;
                }
            }
            return res;
        }
    }
}
