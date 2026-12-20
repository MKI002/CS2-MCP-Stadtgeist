using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Director;
using ClaudeCity.Input;
using ClaudeCity.Query;
using Game.Prefabs;
using Game.Tools;
using Game.Zones;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    /// <summary>
    /// Playbook "zones without gaps" (playtest: "it only zones half the available space"): a zone block that is
    /// partly zoned and partly empty looks unfinished and wastes the street. Finds such blocks and zones their empty cells
    /// with the zone the block already has; /build/zone and /build/zone/road run it on their own area at the end.
    /// </summary>
    public sealed class ZoneComplete
    {
        public sealed class Half { public Entity block; public ZoneType zone; public List<float3> empty = new List<float3>(); public float3 at; }

        /// <summary>Blocks around c with zoned cells and empty zonable ones (not under a placed building).</summary>
        public static List<Half> HalfZoned(float2 c, float rad, int minEmpty = 3)
        {
            var em = G.EM; var res = new List<Half>();
            var placed = new Lazy<List<(Game.Objects.Transform tr, Colossal.Mathematics.Bounds3 b)>>(() => Scan.Objects(c, rad + 100).Where(e => em.HasComponent<Game.Buildings.Building>(e) && !Driver.IsGrowable(e) && em.HasComponent<ObjectGeometryData>(G.PrefabOf(e)))
                .Select(e => (tr: em.GetComponentData<Game.Objects.Transform>(e), b: em.GetComponentData<ObjectGeometryData>(G.PrefabOf(e)).m_Bounds)).ToList());
            bool Under(float2 p) => placed.Value.Any(f =>
            {
                var l = math.mul(math.inverse(f.tr.m_Rotation), new float3(p.x, f.tr.m_Position.y, p.y) - f.tr.m_Position);
                return l.x > f.b.min.x && l.x < f.b.max.x && l.z > f.b.min.z && l.z < f.b.max.z;
            });
            foreach (var be in Scan.ZoneBlocks(c, rad))
            {
                if (!em.HasBuffer<Cell>(be)) continue;
                var blk = em.GetComponentData<Block>(be); var cells = em.GetBuffer<Cell>(be, true);
                if (math.distance(blk.m_Position.xz, c) > rad) continue;
                var zones = new Dictionary<ZoneType, int>(); var h = new Half { block = be, at = blk.m_Position };
                for (int y = 0; y < blk.m_Size.y; y++) for (int x = 0; x < blk.m_Size.x; x++)
                {
                    int i = y * blk.m_Size.x + x; if (i >= cells.Length) continue;
                    var cell = cells[i];
                    if ((cell.m_State & CellFlags.Visible) == 0 || (cell.m_State & CellFlags.Blocked) != 0) continue;
                    if (cell.m_Zone.m_Index != 0) { zones.TryGetValue(cell.m_Zone, out int n); zones[cell.m_Zone] = n + 1; continue; }
                    if ((cell.m_State & CellFlags.Occupied) != 0) continue;
                    h.empty.Add(ZoneUtils.GetCellPosition(blk, new int2(x, y)));
                }
                if (zones.Count == 0 || h.empty.Count < minEmpty) continue;
                h.empty = h.empty.Where(p => !Under(p.xz)).ToList();   // (only now: the footprint test is the costly part)
                if (h.empty.Count < minEmpty) continue;
                h.zone = zones.OrderByDescending(kv => kv.Value).First().Key;
                res.Add(h);
            }
            return res;
        }

        [Api("POST /build/zone/complete", "Finish half-zoned blocks: every zone block in the area that is partly zoned gets its empty cells zoned with the zone it already has (one marquee per block that only takes empty cells, then the stragglers cell by cell). Zones without gaps - streets zoned on only part of their depth or length look unfinished. /build/zone and /build/zone/road do this on their own area at the end.",
            Exclusive = true, Args = "x, z, radius (default 150, max 800); dryRun")]
        IEnumerator Complete(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            var c = new float2(r.Float("x"), r.Float("z")); float rad = math.clamp(r.Float("radius", 150), 10, 800);
            var halves = HalfZoned(c, rad);
            int cells = halves.Sum(h => h.empty.Count);
            var zs = G.Sys<ZoneSystem>();
            if (r.Bool("dryRun", false) || halves.Count == 0)
            {
                yield return new { ok = true, dryRun = r.Bool("dryRun", false), blocks = halves.Count, cells, items = halves.Take(30).Select(h => new { zone = G.PrefabName(zs.GetPrefab(h.zone)), empty = h.empty.Count, at = new { x = Math.Round(h.at.x), z = Math.Round(h.at.z) } }).ToList() };
                yield break;
            }
            var em = G.EM;
            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(new float3(c.x, G.TerrainHeight(c.x, c.y), c.y), rad, pitch: 55);
            int painted = 0;
            foreach (var g in halves.GroupBy(h => h.zone))
            {
                if (!G.Prefabs.TryGetPrefab<ZonePrefab>(zs.GetPrefab(g.Key), out var prefab) || prefab == null) continue;
                yield return Driver.SelectPrefab(prefab, ctx);
                var tool = G.Sys<ZoneToolSystem>();
                tool.mode = ZoneToolSystem.Mode.Marquee; tool.overwrite = false;   // empty cells only
                tool.selectedSnap |= Snap.ExistingGeometry | Snap.CellLength;
                yield return new WaitFrames(3);
                foreach (var h in g)
                {
                    if (!em.Exists(h.block) || !em.HasComponent<Block>(h.block)) continue;
                    var blk = em.GetComponentData<Block>(h.block);
                    int4 va = em.HasComponent<ValidArea>(h.block) ? em.GetComponentData<ValidArea>(h.block).m_Area : new int4(0, blk.m_Size.x, 0, blk.m_Size.y);
                    var pa = ZoneUtils.GetCellPosition(blk, new int2(va.x, va.z)); var pb = ZoneUtils.GetCellPosition(blk, new int2(math.max(va.x, va.y - 1), math.max(va.z, va.w - 1)));
                    yield return Driver.Glide(pa);
                    VirtualInput.Down(Btn.Apply); yield return new WaitFrames(3);
                    yield return Driver.Drag(new List<float3> { pa, pb }, 16, 200);
                    yield return new WaitFrames(2); VirtualInput.Up(Btn.Apply); yield return new WaitFrames(6);
                }
                // whatever the marquee missed (cells outside the valid area it snapped to): one by one
                yield return new WaitFrames(10);
                var left = HalfZoned(c, rad, 1).Where(h => h.zone.Equals(g.Key)).SelectMany(h => h.empty).Take(400).ToList();
                if (left.Count > 0)
                {
                    tool.mode = ZoneToolSystem.Mode.Paint; yield return new WaitFrames(3);
                    foreach (var m in left) { yield return Driver.Glide(m, 220f); VirtualInput.Down(Btn.Apply); yield return new WaitFrames(2); VirtualInput.Up(Btn.Apply); yield return new WaitFrames(1); painted++; }
                    tool.mode = ZoneToolSystem.Mode.Marquee;
                }
            }
            yield return Driver.End();
            yield return new WaitFrames(10);
            var still = HalfZoned(c, rad, 1);
            ctx.Note($"completed {halves.Count} half-zoned block(s) ({cells} empty cells){(painted > 0 ? $", {painted} cell(s) painted one by one" : "")}{(still.Count > 0 ? $"; {still.Sum(h => h.empty.Count)} cell(s) still empty in {still.Count} block(s)" : "")}");
            yield return new { ok = still.Count == 0, blocks = halves.Count, cells, stillEmpty = still.Sum(h => h.empty.Count), log = ctx.Log };
        }
    }
}
