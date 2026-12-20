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
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    /// <summary>Landscaping menu: surfaces (Area tool) and trees/props in line, curve or brush mode (Object tool).</summary>
    public sealed class LandscapeActions
    {
        [Api("POST /build/surface", "Paint a surface area (Landscaping > Surfaces: grass, concrete, pavement, sand, tiles...) as a polygon with the real Area Tool: clicks each corner, closes on the first.",
            Exclusive = true, Args = "prefab (e.g. 'Grass Surface 01', 'Pavement Surface 02'); points [{x,z}] (>=3 corners, >=4 m apart)")]
        IEnumerator Surface(ApiRequest r, JobContext ctx)
        {
            var pts = Args.Points(r, "points", 3);
            var prefab = G.FindPrefab<AreaPrefab>(r.Require("prefab"));
            if (!G.EM.HasComponent<SurfaceData>(G.EntityOf(prefab))) throw new ApiException(400, $"'{prefab.name}' is not a surface (find_prefabs query=surface)");
            var before = new HashSet<Entity>(Scan.Areas(Args.Center(pts).xz, Args.Radius(pts) + 50));
            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(Args.Center(pts), Args.Radius(pts) + 30, pitch: 60);
            yield return Driver.SelectPrefab(prefab, ctx);
            G.Sys<AreaToolSystem>().selectedSnap &= ~(Snap.StraightDirection | Snap.NetMiddle);
            yield return new WaitFrames(3);
            Exception fail = null;
            foreach (var (p, i) in pts.Concat(new[] { pts[0] }).Select((p, i) => (p, i)))
            {
                if (fail != null) break;
                yield return Driver.Glide(p, speedMps: 300);
                yield return Driver.ClickCheckedSafe(ctx, i == pts.Count ? "close the surface" : $"place corner {i + 1}", e => fail = e);
            }
            if (fail != null && VirtualInput.CancelAllowed) yield return Driver.Click(Btn.Cancel);
            yield return Driver.End();
            if (fail != null) { var ae = fail as ApiException; throw new ApiException(ae?.Status ?? 500, fail.Message, ae?.Details); }
            yield return new WaitFrames(6);
            var created = Scan.Areas(Args.Center(pts).xz, Args.Radius(pts) + 50).FirstOrDefault(a => !before.Contains(a));
            if (created == Entity.Null) throw new ApiException(500, "the corners were clicked but no surface appeared (check /world/at)");
            yield return new { ok = true, area = Ids.Of(created), prefab = prefab.name };
        }

        [Api("POST /build/trees", "Plant trees / place props like the Object Tool's modes: line (row from points[0] to points[1], every 'spacing' m - e.g. trees along a street), curve (points = start, control, end), brush (paint a forest along 'points' with brushSize/strength), or points (one object per point).",
            Exclusive = true, Args = "prefab (e.g. 'OakTree01', find_prefabs query=tree); mode line|curve|brush|points; points [{x,z}]; spacing (m, line/curve, default 8); brushSize (m, default 40); brushStrength (0-1, default 0.5); allowOverlap (default false: spots on a road, path, building, lot, tree or prop are moved up to 4 m or left out before the cursor moves)")]
        IEnumerator Trees(ApiRequest r, JobContext ctx)
        {
            var prefab = G.FindPrefab<ObjectPrefab>(r.Require("prefab"));
            string mode = r.Str("mode", "line").ToLowerInvariant();
            var pts = Args.Points(r, "points", mode == "curve" ? 3 : mode == "line" ? 2 : 1);
            var want = mode == "line" ? ObjectToolSystem.Mode.Line : mode == "curve" ? ObjectToolSystem.Mode.Curve : mode == "brush" ? ObjectToolSystem.Mode.Brush : mode == "points" ? ObjectToolSystem.Mode.Create : throw new ApiException(400, "mode must be line, curve, brush or points");
            int before = CountNear(prefab, pts);
            // Occupied spots are found before the cursor moves (playtest: a tree on a tree, a tree on the street):
            // each spot that is taken slides up to 4 m to free ground or is left out; a row with taken spots is placed one
            // by one from the start instead of failing visibly first. allowOverlap=true skips this.
            List<float3> planned = null; int moved = 0, dropped = 0; var blockers = new List<string>();
            if (want != ObjectToolSystem.Mode.Brush && !r.Bool("allowOverlap", false))
            {
                var pfE = G.EntityOf(prefab); float own = 1f;
                if (G.EM.HasComponent<ObjectGeometryData>(pfE)) { var ob = G.EM.GetComponentData<ObjectGeometryData>(pfE).m_Bounds; own = math.max(math.max(math.abs(ob.min.x), ob.max.x), math.max(math.abs(ob.min.z), ob.max.z)); }
                float clear = math.clamp(own * 0.5f, 1f, 4f);
                var spots = want == ObjectToolSystem.Mode.Create ? pts.ToList() : RowPoints(pts, want == ObjectToolSystem.Mode.Curve, r.Float("spacing", 8));
                var taken = Scan.Occupancy(Args.Center(spots).xz, Args.Radius(spots) + 10, clear);
                planned = new List<float3>();
                foreach (var p in spots)
                {
                    string what = taken(p.xz);
                    if (what == null && !planned.Any(o => math.distance(o.xz, p.xz) < clear * 2)) { planned.Add(p); continue; }
                    float3? alt = null;
                    foreach (float d in new[] { 2f, 4f })
                        foreach (var off in new[] { new float2(d, 0), new float2(-d, 0), new float2(0, d), new float2(0, -d) })
                        {
                            var q = p.xz + off;
                            if (alt == null && taken(q) == null && !planned.Any(o => math.distance(o.xz, q) < clear * 2)) alt = G.Ground(q.x, q.y);
                        }
                    if (alt != null) { planned.Add(alt.Value); moved++; }
                    else { dropped++; if (what != null && blockers.Count < 5 && !blockers.Contains(what)) blockers.Add(what); }
                }
                if (moved > 0) ctx.Note($"moved {moved} spot(s) up to 4 m off something already standing there");
                if (dropped > 0) ctx.Note($"left out {dropped} of {spots.Count} spot(s) that are already taken" + (blockers.Count > 0 ? $" (by {string.Join(", ", blockers)})" : ""));
                if (planned.Count == 0) throw new ApiException(422, $"every spot is already taken" + (blockers.Count > 0 ? $" (by {string.Join(", ", blockers)})" : "") + ": pick free ground (scan_area) or pass allowOverlap=true");
            }
            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(Args.Center(pts), Args.Radius(pts) + r.Float("brushSize", 40), pitch: 55);
            yield return Driver.SelectPrefab(prefab, ctx);
            var tool = G.Sys<ObjectToolSystem>();
            tool.mode = want;
            yield return new WaitFrames(3);
            if (tool.actualMode != want) { yield return Driver.End(); throw new ApiException(400, $"'{prefab.name}' can't be placed in {mode} mode (game allows: {(tool.allowCreate ? "points " : "")}{(tool.allowLine ? "line " : "")}{(tool.allowCurve ? "curve " : "")}{(tool.allowBrush ? "brush" : "")})"); }
            Exception fail = null;
            if (want == ObjectToolSystem.Mode.Brush)
            {
                tool.brushSize = r.Float("brushSize", 40);
                tool.brushStrength = math.clamp(r.Float("brushStrength", 0.5f), 0.05f, 1f);
                yield return Driver.Glide(pts[0]);
                VirtualInput.Down(Btn.Apply);
                yield return new WaitFrames(3);
                yield return Driver.Drag(pts.Count > 1 ? pts : new List<float3> { pts[0], pts[0] + new float3(1, 0, 0) }, 6f, 120f);
                VirtualInput.Up(Btn.Apply);
                yield return new WaitFrames(4);
            }
            else
            {
                if (want != ObjectToolSystem.Mode.Create) tool.distance = math.max(1, r.Float("spacing", 8) / math.max(0.01f, tool.distanceScale));   // the tool spaces objects distance * distanceScale apart
                var clicks = want == ObjectToolSystem.Mode.Line ? pts.Take(2).ToList() : want == ObjectToolSystem.Mode.Curve ? pts.Take(3).ToList() : null;
                if (planned != null && (moved > 0 || dropped > 0)) clicks = null;   // the row has taken spots: one by one over the free ones
                for (int i = 0; clicks != null && i < clicks.Count && fail == null; i++)
                {
                    yield return Driver.Glide(clicks[i]);
                    yield return Driver.ClickCheckedSafe(ctx, $"place point {i + 1}", e => fail = e);
                }
                if (clicks == null || fail != null)
                {
                    // a single blocked spot invalidates the whole row in line/curve mode: place the row one object at a
                    // time instead and skip the blocked spots (like road upgrades skip blocked segments)
                    var single = planned ?? (clicks == null ? pts : RowPoints(pts, want == ObjectToolSystem.Mode.Curve, r.Float("spacing", 8)));
                    if (fail != null) { for (int k = 0; k < 3 && VirtualInput.CancelAllowed; k++) yield return Driver.Click(Btn.Cancel); ctx.Note($"the row is blocked somewhere ({fail.Message}); placing it one by one instead"); }
                    fail = null;
                    tool.mode = ObjectToolSystem.Mode.Create;
                    yield return new WaitFrames(3);
                    int skipped = 0;
                    foreach (var p in single)
                    {
                        Exception one = null;
                        yield return Driver.Glide(p);
                        yield return Driver.ClickCheckedSafe(ctx, "place", e => one = e);
                        if (one != null) skipped++;
                    }
                    if (skipped > 0) ctx.Note($"warning: skipped {skipped} of {single.Count} spots that were blocked");
                }
            }
            if (fail != null && VirtualInput.CancelAllowed) yield return Driver.Click(Btn.Cancel);
            yield return Driver.End();
            if (fail != null) { var ae = fail as ApiException; throw new ApiException(ae?.Status ?? 500, fail.Message, ae?.Details); }
            yield return new WaitFrames(6);
            yield return new { ok = true, prefab = prefab.name, mode, placed = CountNear(prefab, pts) - before, log = ctx.Log };
        }

        static readonly System.Reflection.FieldInfo s_HasFocus = typeof(ToolBaseSystem).GetField("m_HasFocus", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        [Api("POST /build/terrain", "Landscaping terrain tools with the real Terrain Tool, brushing along 'points' (hold the mouse, drag): raise / lower (shift ground), level (flatten to 'height', default = ground height at the first point; good to prepare a building site), soften (smooth bumps). Costs nothing but changes the land for good - check roads/buildings nearby first.",
            Exclusive = true, Args = "tool raise|lower|level|soften; points [{x,z}] (stroke path, 1+ points); brushSize (m, default 30); brushStrength (0-1, default 0.4); height (level only: absolute terrain height in m, see ground in /world/at)")]
        IEnumerator Terrain(ApiRequest r, JobContext ctx)
        {
            string kind = r.Require("tool").ToLowerInvariant();
            var type = kind == "raise" || kind == "lower" ? TerraformingType.Shift : kind == "level" ? TerraformingType.Level : kind == "soften" ? TerraformingType.Soften : throw new ApiException(400, "tool must be raise, lower, level or soften");
            var pts = Args.Points(r, "points", 1);
            if (pts.Count == 1) pts.Add(pts[0] + new float3(0.5f, 0, 0));
            var prefab = G.AllPrefabs().Select(x => x.prefab).OfType<TerraformingPrefab>().FirstOrDefault(p => p.m_Type == type && p.m_Target == TerraformingTarget.Height);
            if (prefab == null) throw new ApiException(500, $"no terrain tool for {kind}");
            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(Args.Center(pts), Args.Radius(pts) + r.Float("brushSize", 30) * 2, pitch: 45);
            yield return Driver.SelectPrefab(prefab, ctx);
            var tool = G.Sys<TerrainToolSystem>();
            tool.brushSize = r.Float("brushSize", 30);
            tool.brushStrength = math.clamp(r.Float("brushStrength", 0.4f), 0.05f, 1f);
            if (type == TerraformingType.Level) tool.brushHeight = r.Has("height") ? r.Float("height") : G.TerrainHeight(pts[0].x, pts[0].z);
            float h0 = G.TerrainHeight(pts[0].x, pts[0].z);
            yield return new WaitFrames(3);
            var b = kind == "lower" ? Btn.Secondary : Btn.Apply;
            yield return Driver.Glide(pts[0]);
            s_HasFocus?.SetValue(tool, true);   // the tool ignores input while the game window is unfocused (OBS / chat in front)
            VirtualInput.Down(b);
            yield return new WaitFrames(3);
            yield return Driver.Drag(pts, 4f, 60f);
            yield return new WaitSeconds(0.3f);
            VirtualInput.Up(b);
            yield return new WaitFrames(4);
            yield return Driver.End();
            yield return new WaitFrames(6);
            yield return new { ok = true, tool = kind, heightBefore = math.round(h0 * 10) / 10, heightAfter = math.round(G.TerrainHeight(pts[0].x, pts[0].z) * 10) / 10 };
        }

        static List<float3> RowPoints(List<float3> pts, bool curve, float spacing)
        {
            float3 P(float t) => curve ? (1 - t) * (1 - t) * pts[0] + 2 * (1 - t) * t * pts[1] + t * t * pts[2] : math.lerp(pts[0], pts[1], t);
            float len = 0; for (int i = 1; i <= 20; i++) len += math.distance(P((i - 1) / 20f).xz, P(i / 20f).xz);
            int n = math.max(1, (int)(len / math.max(1, spacing)));
            return Enumerable.Range(0, n + 1).Select(i => P(i / (float)n)).Select(q => G.Ground(q.x, q.z)).ToList();
        }

        static int CountNear(ObjectPrefab prefab, List<float3> pts)
        {
            var pe = G.EntityOf(prefab);
            var c = Args.Center(pts).xz; float rad = Args.Radius(pts) + 80;
            var q = G.EM.CreateEntityQuery(ComponentType.ReadOnly<Game.Objects.Transform>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Game.Common.Deleted>(), ComponentType.Exclude<Temp>());
            using (var a = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                return a.ToArray().Count(e => G.EM.GetComponentData<PrefabRef>(e).m_Prefab == pe && math.distance(G.EM.GetComponentData<Game.Objects.Transform>(e).m_Position.xz, c) < rad);
        }
    }
}
