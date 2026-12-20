using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Actions;
using ClaudeCity.Core;
using ClaudeCity.Director;
using ClaudeCity.Input;
using ClaudeCity.Query;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Coverage
{
    /// <summary>
    /// Ground preparation like a player does it: before a road or building fails on uneven ground, grade the land with the
    /// Terrain Tool's level brush (a ramp along a road within the road's slope limit, a flat pad for a lot).
    /// </summary>
    public sealed class TerrainPrep
    {
        static readonly System.Reflection.FieldInfo s_HasFocus = typeof(ToolBaseSystem).GetField("m_HasFocus", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        const float Step = 4f;

        /// <summary>Samples every few metres along the route, the graded target height for each, and which ones may not move.</summary>
        public static (List<float3> pts, float[] target, float before, float after) Profile(List<float3> route, float maxGrade)
        {
            var pts = new List<float3>();
            for (int i = 1; i < route.Count; i++)
            {
                float d = math.distance(route[i - 1].xz, route[i].xz); int n = math.max(1, (int)(d / Step));
                for (int k = (i == 1 ? 0 : 1); k <= n; k++) { var p = math.lerp(route[i - 1], route[i], k / (float)n); pts.Add(G.Ground(p.x, p.z)); }
            }
            int m = pts.Count;
            var h = pts.Select(p => p.y).ToArray();
            // where the route meets an existing road (its ends, or an at-grade crossing) it must match that road's own
            // height; road sides and bridges/tunnels it merely passes don't pin it
            var fixedAt = new bool[m];
            for (int i = 0; i < m; i++)
            {
                var p = pts[i]; bool end = i == 0 || i == m - 1;
                foreach (var e in Scan.Nets(p.xz, 6))
                {
                    if (!G.EM.HasComponent<Game.Net.Road>(e) || !G.EM.HasComponent<Game.Net.Curve>(e)) continue;
                    var bz = G.EM.GetComponentData<Game.Net.Curve>(e).m_Bezier;
                    if (Colossal.Mathematics.MathUtils.Distance(bz.xz, p.xz, out float ct) > 3f) continue;
                    float ry = Colossal.Mathematics.MathUtils.Position(bz, ct).y;
                    if (!end && math.abs(ry - p.y) > 2f) continue;   // bridge over / tunnel under: not a junction
                    fixedAt[i] = true; h[i] = ry; break;
                }
            }
            // a crossing is one junction, not a run of pinned samples: keep only the middle sample of each run
            for (int i = 1; i < m - 1; i++) if (fixedAt[i] && fixedAt[i - 1] && i - 1 != 0) fixedAt[i - 1] = false;
            var t = (float[])h.Clone();
            float[] ds = new float[m]; for (int i = 1; i < m; i++) ds[i] = math.distance(pts[i - 1].xz, pts[i].xz);
            for (int pass = 0; pass < 4; pass++)
            {
                for (int i = 0; i < m; i++) if (fixedAt[i]) t[i] = h[i];
                for (int i = 1; i < m; i++) if (!fixedAt[i]) t[i] = math.clamp(t[i], t[i - 1] - maxGrade * ds[i], t[i - 1] + maxGrade * ds[i]);
                for (int i = m - 2; i >= 0; i--) if (!fixedAt[i]) t[i] = math.clamp(t[i], t[i + 1] - maxGrade * ds[i + 1], t[i + 1] + maxGrade * ds[i + 1]);
            }
            float Grade(float[] a) { float g = 0; for (int i = 1; i < m; i++) g = math.max(g, math.abs(a[i] - a[i - 1]) / math.max(0.1f, ds[i])); return g; }
            return (pts, t, Grade(h), Grade(t));
        }

        static List<float3> Densify(List<float3> route)
        {
            var o = new List<float3>();
            for (int i = 1; i < route.Count; i++) { float d = math.distance(route[i - 1].xz, route[i].xz); int n = math.max(1, (int)(d / 8)); for (int k = 0; k <= n; k++) o.Add(math.lerp(route[i - 1], route[i], k / (float)n)); }
            return o;
        }

        /// <summary>First wet spot within 'radius' of any of the points (sampled on a small grid), or null.</summary>
        static float2? WetNear(List<float3> pts, float radius)
        {
            float step = math.max(6f, radius / 3f);
            foreach (var p in pts)
                for (float dx = -radius; dx <= radius; dx += step)
                    for (float dz = -radius; dz <= radius; dz += step)
                    {
                        if (dx * dx + dz * dz > radius * radius) continue;
                        if (G.WaterDepth(p.x + dx, p.z + dz) > 0.05f) return new float2(p.x + dx, p.z + dz);
                    }
            return null;
        }

        /// <summary>The game's slope test for a road: each segment's end-to-end grade, and each half of it (allowed twice the limit, so checked as half).</summary>
        static float SegmentGrade(List<float3> route)
        {
            float worst = 0;
            for (int i = 1; i < route.Count; i++)
            {
                var a = route[i - 1]; var b = route[i]; var m = (a + b) / 2;
                float ha = G.TerrainHeight(a.x, a.z), hb = G.TerrainHeight(b.x, b.z), hm = G.TerrainHeight(m.x, m.z);
                float len = math.max(0.1f, math.distance(a.xz, b.xz));
                worst = math.max(worst, math.abs(hb - ha) / len);
                worst = math.max(worst, math.max(math.abs(hm - ha), math.abs(hb - hm)) / (len / 2) / 2);
            }
            return worst;
        }

        static IEnumerator Brush(List<float3> path, System.Func<int, float> heightAt, float size, JobContext ctx)
        {
            var prefab = G.AllPrefabs().Select(x => x.prefab).OfType<TerraformingPrefab>().First(p => p.m_Type == TerraformingType.Level && p.m_Target == TerraformingTarget.Height);
            yield return Driver.SelectPrefab(prefab, ctx);
            var tool = G.Sys<TerrainToolSystem>();
            tool.brushSize = size; tool.brushStrength = 1f;
            for (int pass = 0; pass < 2; pass++)
            {
                tool.brushHeight = heightAt(0);
                yield return Driver.Glide(path[0]);
                s_HasFocus?.SetValue(tool, true);   // the tool ignores input while the game window is unfocused
                VirtualInput.Down(Btn.Apply);
                yield return new WaitFrames(3);
                for (int i = 0; i < path.Count; i++)
                {
                    tool.brushHeight = heightAt(i);
                    VirtualInput.MoveTo(path[i]);
                    DirectorSystem.Instance?.NudgeFollow(path[i]);
                    yield return new WaitFrames(3);
                }
                yield return new WaitSeconds(0.2f);
                VirtualInput.Up(Btn.Apply);
                yield return new WaitFrames(4);
                path.Reverse();
                var rev = Enumerable.Range(0, path.Count).Select(i => heightAt(path.Count - 1 - i)).ToArray();
                heightAt = i => rev[i];
            }
        }

        [Api("POST /build/terrain/prep", "Grade the ground for a road or a building BEFORE (or after a SteepSlope / too-steep error) building it, with the real Terrain Tool's level brush. Road: give the route 'points' and the road 'prefab'; it levels a corridor along the route into a ramp within the road's slope limit (points on existing roads keep their height). Building: give 'area' corners (or 'at' + 'prefab' of a building) for a flat pad at their average height. dryRun=true only reports the slopes.",
            Exclusive = true, Args = "prefab (road or building); points [{x,z}] (road route) | area [{x,z}] corners | at {x,z} (building centre); width (m, corridor, default road width + 8); grade (max slope 0-1, default 85% of the road's limit); height (pad height, default average); dryRun")]
        IEnumerator Prep(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            var em = G.EM;
            var prefab = r.Has("prefab") ? G.FindPrefab<PrefabBase>(r.Str("prefab")) : null;
            var pe = prefab != null ? G.EntityOf(prefab) : Entity.Null;
            if (r.Has("elevation") && math.abs(r.Float("elevation")) > 0.01f) { yield return new { ok = false, changed = false, reason = "the route is raised or underground (elevation set): the ground under it needs no grading" }; yield break; }
            if (r.Has("points"))
            {
                var route = Args.Points(r, "points", 2);
                // never move earth into water: no point of the route in water or within 20 m of a shore
                var wet = WetNear(route.Count > 1 ? Densify(route) : route, 20f);
                if (wet != null) { yield return new { ok = false, changed = false, reason = $"water at ({wet.Value.x:0},{wet.Value.y:0}) within 20 m of the route: grading would fill the lake/river; bridge it instead" }; yield break; }
                var geo = pe != Entity.Null && em.HasComponent<NetGeometryData>(pe) ? em.GetComponentData<NetGeometryData>(pe) : default;
                float limit = geo.m_MaxSlopeSteepness > 0 ? geo.m_MaxSlopeSteepness : 0.2f;
                float grade = r.Float("grade", limit * 0.85f);
                var (pts, target, before, after) = Profile(route, grade);
                float moveMax = Enumerable.Range(0, pts.Count).Max(i => math.abs(target[i] - pts[i].y));
                var summary = new { roadLimit = math.round(limit * 1000) / 10, gradeBefore = math.round(before * 1000) / 10, gradePlanned = math.round(after * 1000) / 10, maxEarthMove = math.round(moveMax * 10) / 10, samples = pts.Count };
                if (after > limit) ctx.Note($"even graded, the route stays steeper ({after:P0}) than the road allows ({limit:P0}) between fixed points: make it longer (zig-zag) or bridge it");
                if (r.Bool("dryRun") || moveMax < 0.3f) { yield return new { ok = true, changed = false, summary, log = ctx.Log }; yield break; }
                float width = r.Float("width", (geo.m_DefaultWidth > 0 ? geo.m_DefaultWidth : 12) + 8);
                yield return Driver.Begin();
                var dir = DirectorSystem.Instance;
                if (dir != null && dir.AutoFollow) dir.SetFollowTarget(Args.Center(route), Args.Radius(route) + 40, pitch: 45);
                // brush, then check the way the game does (each clicked segment end to end, and each half of it, against
                // the limit) and the distance to the planned profile; repeat with a wider brush until it holds
                float worst = 0, dev = 0; int round = 0;
                for (; round < 4; round++)
                {
                    yield return Brush(pts.Select(p => p).ToList(), i => target[i], width + round * 6f, ctx);
                    yield return new WaitFrames(8);
                    dev = Enumerable.Range(0, pts.Count).Max(i => math.abs(G.TerrainHeight(pts[i].x, pts[i].z) - target[i]));
                    worst = SegmentGrade(route);
                    if (worst <= limit * 0.98f && dev < 0.6f) break;
                }
                yield return Driver.End();
                bool ok = worst <= limit * 0.98f;
                if (!ok) ctx.Note($"after {round + 1} pass(es) the steepest piece is still {worst:P0} (road allows {limit:P0}); the ends are too far apart in height for this length: route it longer, or bridge/tunnel it");
                yield return new { ok, changed = true, summary, passes = round + 1, steepestNow = math.round(worst * 1000) / 10, offProfileMax = math.round(dev * 10) / 10, log = ctx.Log };
                yield break;
            }
            // flat pad for a building
            List<float3> corners;
            if (r.Has("area")) corners = Args.Points(r, "area", 3);
            else
            {
                var c = Args.Point(r, "at");
                var fp = pe != Entity.Null ? SiteFinder.FootprintOf(pe) : new float2(r.Float("w", 40), r.Float("d", 40));
                float hw = fp.x / 2 + 4, hd = fp.y / 2 + 4;
                corners = new List<float3> { c + new float3(-hw, 0, -hd), c + new float3(hw, 0, -hd), c + new float3(hw, 0, hd), c + new float3(-hw, 0, hd) };
            }
            // never regrade under existing buildings: a pad is only for empty land
            var cen = Args.Center(corners); float rad0 = Args.Radius(corners);
            var onPad = Scan.Objects(cen.xz, rad0).Where(e => G.EM.HasComponent<Game.Buildings.Building>(e) && !G.EM.HasComponent<Game.Common.Owner>(e)).ToList();
            if (onPad.Count > 0) { yield return new { ok = false, changed = false, reason = $"{onPad.Count} building(s) stand on the pad (e.g. {G.NameOfPrefabOf(onPad[0])} {Ids.Of(onPad[0])}); not levelling under buildings" }; yield break; }
            var wetPad = WetNear(corners.Concat(new[] { Args.Center(corners) }).ToList(), Args.Radius(corners) + 20f);
            if (wetPad != null) { yield return new { ok = false, changed = false, reason = $"water at ({wetPad.Value.x:0},{wetPad.Value.y:0}) near the pad: not levelling next to water" }; yield break; }
            float hgt = r.Has("height") ? r.Float("height") : corners.Average(p => G.TerrainHeight(p.x, p.z));
            var mn = new float2(corners.Min(p => p.x), corners.Min(p => p.z)); var mx = new float2(corners.Max(p => p.x), corners.Max(p => p.z));
            float spread = corners.Max(p => G.TerrainHeight(p.x, p.z)) - corners.Min(p => G.TerrainHeight(p.x, p.z));
            if (r.Bool("dryRun")) { yield return new { ok = true, changed = false, padHeight = hgt, cornerSpread = spread }; yield break; }
            // lawnmower strokes across the pad
            var path = new List<float3>(); float lane = 8f; bool flip = false;
            for (float z = mn.y; z <= mx.y + 0.1f; z += lane, flip = !flip)
                for (float x = flip ? mx.x : mn.x; flip ? x >= mn.x - 0.1f : x <= mx.x + 0.1f; x += flip ? -Step : Step) path.Add(G.Ground(x, z));
            yield return Driver.Begin();
            var d2 = DirectorSystem.Instance;
            if (d2 != null && d2.AutoFollow) d2.SetFollowTarget(Args.Center(corners), Args.Radius(corners) + 30, pitch: 45);
            yield return Brush(path, i => hgt, 14f, ctx);
            yield return Driver.End();
            yield return new WaitFrames(8);
            float after2 = corners.Max(p => G.TerrainHeight(p.x, p.z)) - corners.Min(p => G.TerrainHeight(p.x, p.z));
            yield return new { ok = true, changed = true, padHeight = math.round(hgt * 10) / 10, cornerSpreadBefore = math.round(spread * 10) / 10, cornerSpreadAfter = math.round(after2 * 10) / 10 };
        }
    }
}
