using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Director;
using ClaudeCity.Input;
using ClaudeCity.Query;
using Game.Areas;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    /// <summary>Polygon areas with the real Area Tool: districts, specialized-industry work areas, surfaces.</summary>
    public sealed class AreaActions
    {
        /// <summary>Called right after placing an extractor building when the game switched to the Area Tool.</summary>
        public static bool DesignField = true;
        public static float FieldTargetArea = 0;   // m2; 0 = as big as sensible

        /// <summary>
        /// Designs a work area (farm field, forest, ore/oil pit) for a freshly placed extractor building: a quad that starts
        /// on the building's fixed edge (Node0-Node1) and extends away from the building, sized/rotated to cover as much of
        /// the natural resource as possible while staying on owned dry land and clear of roads, buildings and other lots.
        /// Returns the extra corners in click order (after Node1, before closing on Node0).
        /// </summary>
        public static List<float3> DesignLot(Entity lot, out string why, JobContext ctx)
        {
            why = null; var em = G.EM;
            if (lot == Entity.Null || !em.HasBuffer<Game.Areas.Node>(lot)) { why = "no lot being drawn"; return null; }
            var nodes = em.GetBuffer<Game.Areas.Node>(lot, true);
            if (nodes.Length < 2) { why = "lot has no seed edge"; return null; }
            float2 n0 = nodes[0].m_Position.xz, n1 = nodes[1].m_Position.xz;
            Entity owner = em.HasComponent<Game.Common.Owner>(lot) ? em.GetComponentData<Game.Common.Owner>(lot).m_Owner : Entity.Null;
            float2 bc = owner != Entity.Null && em.HasComponent<Game.Objects.Transform>(owner) ? em.GetComponentData<Game.Objects.Transform>(owner).m_Position.xz : (n0 + n1) / 2;
            var feature = Query.Resources.FeatureFromName(G.NameOfPrefabOf(owner) ?? G.NameOfPrefabOf(lot));
            float maxR = 190f;
            if (em.HasComponent<Game.Prefabs.LotData>(G.PrefabOf(lot))) maxR = math.max(60f, em.GetComponentData<Game.Prefabs.LotData>(G.PrefabOf(lot)).m_MaxRadius - 10f);
            float2 mid = (n0 + n1) / 2, t = math.normalizesafe(n1 - n0);
            float2 outDir = new float2(-t.y, t.x);
            if (math.dot(outDir, mid - bc) < 0) outDir = -outDir;
            var ignore = new HashSet<Entity> { owner, lot };
            if (owner != Entity.Null && em.HasComponent<Game.Objects.Attachment>(owner)) ignore.Add(em.GetComponentData<Game.Objects.Attachment>(owner).m_Attached);
            var check = Query.SiteFinder.PointChecker(bc, maxR + 40, ignore);
            var lots = Query.Resources.LotPolygons(bc, maxR + 60, lot);
            // zoned land (homes, shops, empty zoned plots) is not swallowed by a work area or landfill
            var zoned = new HashSet<long>();   // 4 m grid keys of zoned cell centres (fast lookup)
            long Key(float2 q) => ((long)math.floor(q.x / 4f) << 32) ^ (uint)(int)math.floor(q.y / 4f);
            foreach (var be in Scan.ZoneBlocks(bc, maxR + 60))
            {
                if (!em.HasBuffer<Game.Zones.Cell>(be)) continue;
                var blk = em.GetComponentData<Game.Zones.Block>(be); var cells = em.GetBuffer<Game.Zones.Cell>(be, true);
                for (int y = 0; y < blk.m_Size.y; y++) for (int x = 0; x < blk.m_Size.x; x++)
                {
                    var cell = cells[y * blk.m_Size.x + x];
                    // specialized-industry zones (the placeholder's own hub plots) don't count as homes/shops to protect
                    string zn = cell.m_Zone.m_Index != 0 ? (G.PrefabName(G.Sys<Game.Prefabs.ZoneSystem>().GetPrefab(cell.m_Zone)) ?? "") : "";
                    if (zn.Contains("Agricult") || zn.Contains("Forestry") || zn.Contains("Ore") || zn.Contains("Oil")) continue;
                    if (cell.m_Zone.m_Index != 0 || (cell.m_State & Game.Zones.CellFlags.Occupied) != 0)
                    {
                        var cp = Game.Zones.ZoneUtils.GetCellPosition(blk, new int2(x, y)).xz;
                        for (float dx = -4; dx <= 4; dx += 4) for (float dz = -4; dz <= 4; dz += 4) zoned.Add(Key(cp + new float2(dx, dz)));
                    }
                }
            }
            int trees = 0;
            float best = -1; List<float2> bestQuad = null; string lastWhy = "no shape fits";
            foreach (float rot in new[] { 0f, -25f, 25f, -50f, 50f })
                foreach (float depth in new[] { 170f, 140f, 110f, 80f, 55f })
                    foreach (float ext in new[] { 60f, 35f, 15f, 0f })
                    {
                        float a = math.radians(rot);
                        float2 d = new float2(outDir.x * math.cos(a) - outDir.y * math.sin(a), outDir.x * math.sin(a) + outDir.y * math.cos(a));
                        float2 p1 = n1 + t * ext + d * depth, p2 = n0 - t * ext + d * depth;
                        if (math.distance(p1, bc) > maxR || math.distance(p2, bc) > maxR) continue;
                        var quad = new List<float2> { n0, n1, p1, p2 };
                        float area = math.abs(Cross(n1 - n0, p1 - n0) + Cross(p1 - n0, p2 - n0)) / 2;
                        if (FieldTargetArea > 0 && area > FieldTargetArea * 1.3f) continue;
                        // sample the interior
                        bool ok = true; float sum = 0; int cnt = 0;
                        for (float u = 0.04f; u < 1f && ok; u += 0.06f)
                            for (float v = 0.04f; v < 1f && ok; v += 0.06f)
                            {
                                float2 q = math.lerp(math.lerp(n0, n1, u), math.lerp(p2, p1, u), v);
                                var w = check(q); if (w != null) { ok = false; lastWhy = w; break; }
                                if (zoned.Contains(Key(q))) { ok = false; lastWhy = "covers zoned land"; break; }
                                foreach (var other in lots) if (Query.Resources.InPolygon(q, other) || EdgeDistance(q, other) < 12f) { ok = false; lastWhy = "overlaps or touches another work area"; break; }
                                if (!ok) break;
                                sum += feature == Game.Areas.MapFeature.Forest ? 1f : Query.Resources.Amount(feature, q.x, q.y); cnt++;
                            }
                        if (!ok || cnt == 0) continue;
                        // edges must not cross obstacles either (check along the far edges)
                        for (float k = 0; k <= 1f && ok; k += 0.1f)
                            foreach (var q in new[] { math.lerp(p1, p2, k), math.lerp(n1, p1, k), math.lerp(p2, n0, k) })
                            { var w = check(q); if (w != null) { ok = false; lastWhy = w; break; } }
                        if (!ok) continue;
                        float score = feature == Game.Areas.MapFeature.Forest || feature == Game.Areas.MapFeature.None ? area : (sum / cnt) * area;
                        if (score > best) { best = score; bestQuad = quad; }
                    }
            if (bestQuad == null) { why = lastWhy; return null; }
            if (feature != Game.Areas.MapFeature.Forest && feature != Game.Areas.MapFeature.None && best <= 0) { why = $"no {feature} under any possible field here - pick a spot on the resource"; return null; }
            ctx.Note(feature == Game.Areas.MapFeature.None ? $"designed a lot of ~{Area(bestQuad):0} m2" : $"designed a {feature} field of ~{Area(bestQuad):0} m2");
            return new List<float3> { G.Ground(bestQuad[2].x, bestQuad[2].y), G.Ground(bestQuad[3].x, bestQuad[3].y) };
        }
        static float Cross(float2 a, float2 b) => a.x * b.y - a.y * b.x;
        /// <summary>Distance from a point to a polygon's outline.</summary>
        public static float EdgeDistance(float2 p, IList<float2> poly)
        {
            float best = float.MaxValue;
            for (int i = 0; i < poly.Count; i++)
            {
                float2 a = poly[i], b = poly[(i + 1) % poly.Count], ab = b - a;
                float t = math.saturate(math.dot(p - a, ab) / math.max(1e-4f, math.dot(ab, ab)));
                best = math.min(best, math.distance(p, a + ab * t));
            }
            return best;
        }
        static float Area(List<float2> q) { float s = 0; for (int i = 0; i < q.Count; i++) s += Cross(q[i], q[(i + 1) % q.Count]); return math.abs(s) / 2; }

        public static IEnumerator FinishLot(AreaToolSystem tool, List<float3> pts, JobContext ctx)
        {
            yield return new WaitFrames(4);
            bool isExtractor = tool.recreate != Entity.Null && G.EM.HasComponent<Game.Prefabs.ExtractorAreaData>(G.PrefabOf(tool.recreate));
            if ((pts == null || pts.Count == 0) && DesignField && tool.recreate != Entity.Null)
            {
                string why;
                pts = DesignLot(tool.recreate, out why, ctx);
                if (pts == null) ctx.Note("field designer: " + why + " - keeping the default work area");
                // landfills / storage lots: only redraw when the designed lot is bigger than the default one
                else if (!isExtractor && G.EM.HasBuffer<Game.Areas.Node>(tool.recreate))
                {
                    var nodes = G.EM.GetBuffer<Game.Areas.Node>(tool.recreate, true);
                    var def = new List<float2>(); for (int i = 0; i < nodes.Length; i++) def.Add(nodes[i].m_Position.xz);
                    var mine = new List<float2> { def[0], def[1], pts[0].xz, pts[1].xz };
                    if (Area(mine) <= Area(def) * 1.1f) { ctx.Note($"designed lot ({Area(mine):0} m2) is not bigger than the default ({Area(def):0} m2) - keeping the default"); pts = null; }
                }
            }
            if (pts == null || pts.Count == 0)
            {
                // keep the default work area: secondary press with <=2 points exits and keeps the default lot
                yield return Driver.Click(Btn.Secondary);
                yield return new WaitFrames(4);
                ctx.Note("kept the default work area");
                yield break;
            }
            // chain is seeded [Node0, Node1, cursor]; add outer vertices, then close on Node0
            Entity lot = tool.recreate;
            float3 node0 = float3.zero;
            if (lot != Entity.Null && G.EM.HasBuffer<Game.Areas.Node>(lot)) node0 = G.EM.GetBuffer<Game.Areas.Node>(lot)[0].m_Position;
            foreach (var p in pts)
            {
                yield return Driver.Glide(p, speedMps: 220);
                yield return Driver.ClickChecked(ctx, $"add work-area corner at ({p.x:0},{p.z:0})");
            }
            if (!node0.Equals(float3.zero))
            {
                yield return Driver.Glide(node0, speedMps: 220);
                yield return Driver.ClickChecked(ctx, "close the work area");
            }
            yield return new WaitFrames(5);
        }

        [Api("POST /build/district", "Draw a district polygon with the real Area Tool (click each corner, then close on the first). Optionally name it and set district policies.",
            Exclusive = true, Args = "points [{x,z}] (>=3 corners, >=16 m apart); name; policies [names]; clip (default true: trim the polygon so it borders existing districts instead of overlapping them, and pull parts outside the owned map tiles inside); inset (m kept from unowned tiles, default 35); dryRun (only return the clipped corners)")]
        IEnumerator District(ApiRequest r, JobContext ctx)
        {
            var pts = Args.Points(r, "points", 3);
            if (r.Bool("clip", true)) pts = ClipToFreeLand(pts, ctx, r.Float("inset", OwnedInset));
            if (r.Bool("dryRun", false)) { yield return new { ok = true, dryRun = true, points = pts.Select(p => new { x = Math.Round(p.x, 1), z = Math.Round(p.z, 1) }), log = ctx.Log }; yield break; }
            var cfg = G.World.GetOrCreateSystemManaged<Game.Prefabs.PrefabSystem>();
            DistrictPrefab prefab = r.Has("prefab") ? G.FindPrefab<DistrictPrefab>(r.Str("prefab")) : DefaultDistrict();
            var before = new HashSet<Entity>(Scan.Areas(Args.Center(pts).xz, Args.Radius(pts) + 50).Where(a => G.EM.HasComponent<Game.Areas.District>(a)));

            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(Args.Center(pts), Args.Radius(pts), pitch: 60);
            for (int i = 0; i < pts.Count; i++) VirtualCursorRenderSystem.AddGuide(pts[i], pts[(i + 1) % pts.Count], 25f);
            yield return Driver.SelectPrefab(prefab, ctx);
            var tool = G.Sys<AreaToolSystem>();
            tool.selectedSnap &= ~(Snap.StraightDirection | Snap.NetMiddle);
            yield return new WaitFrames(3);
            Exception fail = null;
            for (int i = 0; i < pts.Count && fail == null; i++)
            {
                yield return Driver.Glide(pts[i], speedMps: 300);
                yield return Driver.ClickCheckedSafe(ctx, $"place district corner {i + 1}", e => fail = e);
            }
            if (fail == null)
            {
                yield return Driver.Glide(pts[0], speedMps: 300);
                yield return Driver.ClickCheckedSafe(ctx, "close the district", e => fail = e);
            }
            if (fail != null && VirtualInput.CancelAllowed) yield return Driver.Click(Btn.Cancel);
            yield return Driver.End();
            if (fail != null) { var ae = fail as ApiException; throw new ApiException(ae?.Status ?? 500, fail.Message, ae?.Details); }
            yield return new WaitFrames(6);
            var created = Scan.Areas(Args.Center(pts).xz, Args.Radius(pts) + 50).Where(a => G.EM.HasComponent<Game.Areas.District>(a) && !before.Contains(a)).FirstOrDefault();
            if (created != Entity.Null && r.Has("name")) G.Sys<Game.UI.NameSystem>().SetCustomName(created, r.Str("name"));
            if (created != Entity.Null && r.Has("policies"))
                foreach (var pn in r.Get<string[]>("policies"))
                {
                    var pol = G.FindPrefab<PolicyPrefab>(pn, false);
                    if (pol == null) { ctx.Note($"unknown policy '{pn}'"); continue; }
                    G.Sys<Game.UI.InGame.PoliciesUISystem>().SetPolicy(created, G.EntityOf(pol), true, 0);
                }
            if (NetActions.Film(r)) dir?.Play(ShotFactory.ForBuild("district", pts, Args.Radius(pts)));
            yield return new { ok = true, district = Ids.Of(created), name = r.Str("name"), log = ctx.Log };
        }

        /// <summary>Districts can't overlap: cut existing districts out of the polygon, following their border instead.</summary>
        static List<float3> ClipToFreeLand(List<float3> pts, JobContext ctx, float inset)
        {
            var em = G.EM;
            var P = pts.Select(p => p.xz).ToList();
            foreach (var d in Scan.Areas(Args.Center(pts).xz, Args.Radius(pts) + 600).Where(a => em.HasComponent<Game.Areas.District>(a) && em.HasBuffer<Game.Areas.Node>(a)))
            {
                var D = NodesOf(d).Select(p => p.xz).ToList();
                var cut = Subtract(P, D);
                if (cut == null) continue;
                if (cut.Count < 3) throw new ApiException(422, $"the polygon lies inside the existing district {G.Sys<Game.UI.NameSystem>().GetRenderedLabelName(d)}");
                ctx.Note($"trimmed the polygon to border the existing district '{G.Sys<Game.UI.NameSystem>().GetRenderedLabelName(d)}' instead of overlapping it");
                P = cut;
            }
            P = ClampToOwned(P, inset, ctx);
            // corners closer than the tool allows are merged
            var outp = new List<float2>();
            foreach (var p in P) if (outp.Count == 0 || math.distance(outp[outp.Count - 1], p) >= 12f) outp.Add(p);
            while (outp.Count > 3 && math.distance(outp[0], outp[outp.Count - 1]) < 12f) outp.RemoveAt(outp.Count - 1);
            // the tool refuses corners within a few metres of a non-adjacent edge (slivers left by trimming): drop them
            for (bool changed = true; changed && outp.Count > 3;)
            {
                changed = false;
                for (int i = 0; i < outp.Count && outp.Count > 3; i++)
                {
                    for (int j = 0; j < outp.Count; j++)
                    {
                        int j2 = (j + 1) % outp.Count; if (j == i || j2 == i) continue;
                        if (EdgeDistance(outp[i], new List<float2> { outp[j], outp[j2] }) < 10f) { outp.RemoveAt(i); changed = true; break; }
                    }
                    if (changed) break;
                }
            }
            return outp.Select(p => G.Ground(p.x, p.y)).ToList();
        }

        /// <summary>The game rejects districts that reach outside the owned tiles (ExceedsCityLimits), and the drawn edge
        /// drifts ~10 m between corners, so district outlines keep this distance from any unowned tile.</summary>
        public static float OwnedInset = 35f;

        /// <summary>The whole box of half-size m around p is on owned map tiles (tiles are ~623 m squares, so its 4 corners decide).</summary>
        public static bool Owned(float2 p, float m) =>
            Query.Resources.IsOwned(p.x - m, p.y - m) && Query.Resources.IsOwned(p.x + m, p.y - m) && Query.Resources.IsOwned(p.x - m, p.y + m) && Query.Resources.IsOwned(p.x + m, p.y + m);

        static bool EdgeOwned(float2 a, float2 b, float m)
        {
            int n = math.max(1, (int)math.ceil(math.distance(a, b) / 5f));
            for (int i = 0; i <= n; i++) if (!Owned(math.lerp(a, b, (float)i / n), m)) return false;
            return true;
        }

        /// <summary>
        /// Clips the polygon to owned land (inset by m): walks the outline in 5 m steps, cuts every stretch that leaves owned
        /// land at its last/first owned point (so an outside corner is replaced by points along its two edges), and bridges
        /// the cut with a chord - bent towards the centroid where the chord itself crosses unowned land (concave tile corners).
        /// </summary>
        public static List<float2> ClampToOwned(List<float2> P, float m, JobContext ctx)
        {
            int n = P.Count;
            if (Enumerable.Range(0, n).All(i => EdgeOwned(P[i], P[(i + 1) % n], m))) return P;
            var s = new List<(float2 p, bool corner)>();
            for (int i = 0; i < n; i++)
            {
                float2 a = P[i], b = P[(i + 1) % n];
                int k = math.max(1, (int)math.ceil(math.distance(a, b) / 5f));
                for (int j = 0; j < k; j++) s.Add((math.lerp(a, b, (float)j / k), j == 0));
            }
            var ok = s.Select(t => Owned(t.p, m)).ToList();
            int start = ok.IndexOf(true);
            if (start < 0) throw new ApiException(422, $"the polygon lies outside the owned map tiles (or within {m:0} m of their edge) - buy the tiles first");
            float2 c = float2.zero; foreach (var p in P) c += p; c /= n;
            float2? Pull(float2 p)
            {
                float L = math.distance(p, c); if (L < 1f) return Owned(p, m) ? p : (float2?)null;
                for (float d = 0; d <= L; d += 5f) { var q = math.lerp(p, c, d / L); if (Owned(q, m)) return q; }
                return null;
            }
            void Bridge(float2 a, float2 b, List<float2> outl, int depth)
            {
                if (depth >= 5 || EdgeOwned(a, b, m)) return;
                var mid = Pull((a + b) / 2); if (mid == null) return;
                Bridge(a, mid.Value, outl, depth + 1); outl.Add(mid.Value); Bridge(mid.Value, b, outl, depth + 1);
            }
            var res = new List<float2>(); int N = s.Count; float2 exit = float2.zero; bool outside = false;
            for (int t = 0; t <= N; t++)
            {
                int i = (start + t) % N; int prev = (start + t - 1 + N) % N;
                if (!ok[i]) { if (!outside) { outside = true; exit = s[prev].p; res.Add(exit); } continue; }
                if (outside) { outside = false; Bridge(exit, s[i].p, res, 0); if (t < N) res.Add(s[i].p); continue; }
                if ((s[i].corner || t == 0) && t < N) res.Add(s[i].p);
            }
            // drop exact duplicates (an exit right on a corner)
            var dedup = new List<float2>();
            foreach (var p in res) if (dedup.Count == 0 || math.distance(p, dedup[dedup.Count - 1]) > 0.5f) dedup.Add(p);
            res = dedup;
            // fallback when the outline clip degenerates (whole sides just outside the margin): pull every corner straight towards the centre
            List<float2> Shrunk()
            {
                var q = P.Select(Pull).ToList();
                if (q.Any(x => x == null)) return null;
                var r2 = q.Select(x => x.Value).ToList();
                for (int i = 0; i < r2.Count; i++) if (!EdgeOwned(r2[i], r2[(i + 1) % r2.Count], m * 0.7f)) return null;
                return Simple(r2) ? r2 : null;
            }
            if (res.Count < 3) { var sh = Shrunk(); if (sh == null) throw new ApiException(422, "too little of the polygon lies on owned land (it must stay " + m.ToString("0") + " m inside the owned map tiles)"); ctx.Note($"pulled the corners {m:0} m inside the owned map tiles"); return sh; }
            for (int i = 0; i < res.Count; i++)
                if (!EdgeOwned(res[i], res[(i + 1) % res.Count], m * 0.7f)) { var sh = Shrunk(); if (sh == null) throw new ApiException(422, $"could not fit the polygon onto owned land near ({res[i].x:0},{res[i].y:0}) - draw it inside the owned map tiles"); ctx.Note($"pulled the corners {m:0} m inside the owned map tiles"); return sh; }
            if (!Simple(res)) { var sh = Shrunk(); if (sh == null) throw new ApiException(422, "clipping the polygon to owned land made it self-intersecting - draw it inside the owned map tiles"); ctx.Note($"pulled the corners {m:0} m inside the owned map tiles"); return sh; }
            ctx.Note($"pulled the polygon {m:0} m inside the owned map tiles ({n} -> {res.Count} corners)");
            return res;
        }

        static bool Simple(List<float2> P)
        {
            int n = P.Count;
            for (int i = 0; i < n; i++)
                for (int j = i + 2; j < n; j++)
                {
                    if (i == 0 && j == n - 1) continue;
                    if (Seg(P[i], P[(i + 1) % n], P[j], P[(j + 1) % n], out _)) return false;
                }
            return true;
        }

        /// <summary>P minus D for one overlap region (enough for districts bordering each other); null when they don't overlap.</summary>
        static List<float2> Subtract(List<float2> P, List<float2> D)
        {
            int n = P.Count, m = D.Count;
            int s0 = Enumerable.Range(0, n).FirstOrDefault(i => !Query.Resources.InPolygon(P[i], D));
            if (Query.Resources.InPolygon(P[s0], D)) return new List<float2>();   // P is completely inside D
            P = P.Skip(s0).Concat(P.Take(s0)).ToList();
            var ev = new List<(int k, float t, float2 p, int de)>();
            for (int k = 0; k < n; k++)
                for (int j = 0; j < m; j++)
                    if (Seg(P[k], P[(k + 1) % n], D[j], D[(j + 1) % m], out float t)) ev.Add((k, t, math.lerp(P[k], P[(k + 1) % n], t), j));
            if (ev.Count < 2 || ev.Count % 2 != 0) return null;
            ev = ev.OrderBy(e => e.k).ThenBy(e => e.t).ToList();
            float2 dc = float2.zero; foreach (var v in D) dc += v; dc /= m;
            float2 Out(float2 v) => v + math.normalizesafe(v - dc) * 2f;   // stay just outside the existing district
            var res = new List<float2>(); int ei = 0; bool inside = false; (int k, float t, float2 p, int de) entry = default;
            for (int k = 0; k < n; k++)
            {
                if (!inside) res.Add(P[k]);
                for (; ei < ev.Count && ev[ei].k == k; ei++)
                {
                    if (!inside) { entry = ev[ei]; inside = true; continue; }
                    var exit = ev[ei]; inside = false;
                    var fwd = new List<float2>(); for (int j = (entry.de + 1) % m; ; j = (j + 1) % m) { fwd.Add(D[j]); if (j == exit.de) break; }
                    var bwd = new List<float2>(); for (int j = entry.de; ; j = (j - 1 + m) % m) { if (j == exit.de) break; bwd.Add(D[j]); }
                    if (entry.de == exit.de) { fwd.Clear(); bwd.Clear(); }
                    // the part of D's outline inside P (neither side inside: D only clips past P, cut straight across)
                    var chain = fwd.All(v => Query.Resources.InPolygon(v, P)) ? fwd : bwd.All(v => Query.Resources.InPolygon(v, P)) ? bwd : new List<float2>();
                    res.Add(Out(entry.p)); res.AddRange(chain.Select(Out)); res.Add(Out(exit.p));
                }
            }
            // never trust a cut that grew the polygon or crosses itself
            return Simple(res) && Area(res) <= Area(P) + 1f ? res : null;
        }

        static bool Seg(float2 a, float2 b, float2 c, float2 d, out float t)
        {
            t = 0; float2 r = b - a, q = d - c; float den = Cross(r, q);
            if (math.abs(den) < 1e-6f) return false;
            t = Cross(c - a, q) / den; float u = Cross(c - a, r) / den;
            return t > 0 && t < 1 && u >= 0 && u <= 1;
        }

        static DistrictPrefab DefaultDistrict()
        {
            foreach (var (name, e, p) in G.AllPrefabs()) if (p is DistrictPrefab d && !G.IsLocked(e)) return d;
            throw new ApiException(403, "districts are not unlocked yet");
        }

        /// <summary>The editable lot (landfill/storage area, farm field, forest, pit) a building owns, or Null.</summary>
        public static Entity LotOf(Entity building)
        {
            var em = G.EM;
            foreach (var owner in new[] { building, em.HasComponent<Game.Objects.Attached>(building) ? em.GetComponentData<Game.Objects.Attached>(building).m_Parent : Entity.Null })
                if (owner != Entity.Null && em.HasBuffer<Game.Areas.SubArea>(owner))
                {
                    var subs = em.GetBuffer<Game.Areas.SubArea>(owner, true);
                    for (int i = 0; i < subs.Length; i++)
                        if (em.HasComponent<Game.Areas.Lot>(subs[i].m_Area) && G.Alive(subs[i].m_Area)) return subs[i].m_Area;
                }
            return Entity.Null;
        }

        public static List<float3> NodesOf(Entity lot)
        {
            var nodes = G.EM.GetBuffer<Game.Areas.Node>(lot, true);
            var l = new List<float3>(); for (int i = 0; i < nodes.Length; i++) l.Add(nodes[i].m_Position);
            return l;
        }

        [Api("POST /build/lot", "Expand/reshape the area of an existing building (landfill storage area, farm field, forest, ore/oil pit) with the game's own lot tool from its info panel: drags each corner outward, checking the game's validation, instead of building a second landfill. Note: a corner that sits exactly on a neighbouring lot's corner is shared and moves both lots.",
            Exclusive = true, Args = "building (id); grow (m each corner moves away from the building, default 40; corners that can't move that far try less); points [{x,z}] (optional: exact new position per corner, same count/order as 'corners' in the result of a grow=0 call)")]
        IEnumerator Lot(ApiRequest r, JobContext ctx)
        {
            var building = G.RequireEntity(r.Require("building"), "building");
            var em = G.EM;
            var lot = LotOf(building);
            if (lot == Entity.Null) throw new ApiException(422, $"'{G.NameOfPrefabOf(building)}' has no editable area (only landfills, storage and specialized-industry buildings do)");
            if (!G.Prefabs.TryGetPrefab<LotPrefab>(G.PrefabOf(lot), out var lotPrefab) || !lotPrefab.m_AllowEditing)
                throw new ApiException(422, $"the area of '{G.NameOfPrefabOf(building)}' can't be edited");
            var start = NodesOf(lot);
            float before = Area(start.Select(p => p.xz).ToList());
            var bc = Positions.Of(building);
            float maxR = em.HasComponent<LotData>(G.PrefabOf(lot)) ? em.GetComponentData<LotData>(G.PrefabOf(lot)).m_MaxRadius - 5f : 195f;
            List<float3> targets;
            if (r.Has("points"))
            {
                targets = Args.Points(r, "points");
                if (targets.Count != start.Count) throw new ApiException(400, $"the area has {start.Count} corners; give exactly {start.Count} points (in the order of 'corners')");
            }
            else
            {
                float grow = r.Float("grow", 40);
                // push each corner away from the building, so the area grows outward and never into the building
                targets = start.Select(p => { var d = math.normalizesafe(p.xz - bc.xz); return G.Ground(p.x + d.x * grow, p.z + d.y * grow); }).ToList();
            }
            if (start.Select((p, i) => math.distance(p.xz, targets[i].xz)).All(d => d < 1f))
            {
                yield return new { ok = true, building = Ids.Of(building), area = Ids.Of(lot), m2 = Math.Round(before), maxRadius = maxR, corners = start.Select(p => new { x = Math.Round(p.x, 1), z = Math.Round(p.z, 1) }) };
                yield break;
            }

            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(bc, maxR, pitch: 60);
            G.Tools.selected = building;
            yield return new WaitFrames(4);
            var tool = G.Sys<AreaToolSystem>();
            tool.prefab = lotPrefab;               // what the info panel's "edit area" button does
            G.Tools.activeTool = tool;
            yield return new WaitFrames(6);
            int moved = 0; var why = new Dictionary<int, string>();
            var done = new bool[start.Count]; var pos = start.ToList();
            // work areas of specialized industry start on the building's edge: their first two corners are fixed
            if (em.HasComponent<Game.Prefabs.ExtractorAreaData>(G.PrefabOf(lot)) && start.Count > 2) { done[0] = true; done[1] = true; }
            // several passes: a corner that makes the shape invalid now (self-intersection) often fits once its neighbours moved
            for (int pass = 0; pass < 3; pass++)
            {
                bool progress = false;
                for (int i = 0; i < start.Count; i++)
                {
                    if (done[i]) continue;
                    var cur = NodesOf(lot);
                    float3 from = cur.OrderBy(p => math.distance(p.xz, pos[i].xz)).First(), want = targets[i];
                    if (math.distance(from.xz, pos[i].xz) > 2f) { why[i] = "it moved away"; done[i] = true; continue; }
                    if (math.distance(want.xz, bc.xz) > maxR) { var d = math.normalizesafe(want.xz - bc.xz) * maxR; want = G.Ground(bc.x + d.x, bc.z + d.y); }
                    if (math.distance(from.xz, want.xz) < 1f) { done[i] = true; continue; }
                    // snapping grabs the corner reliably, but would also grab a neighbouring lot's corner at the same spot
                    bool shared = Query.Resources.LotPolygons(from.xz, 10, lot).Any(poly => poly.Any(v => math.distance(v, from.xz) < 1f));
                    var snap = tool.selectedSnap;
                    if (shared) tool.selectedSnap = Snap.None;
                    yield return Driver.Glide(from, speedMps: 250);
                    VirtualInput.Down(Btn.Apply);
                    yield return new WaitFrames(3);
                    tool.selectedSnap = Snap.None;   // the drag must not snap onto other lots, lines or roads
                    // try the full move, then shorter ones; release only where the game accepts the shape
                    bool ok = false; float3 at = from;
                    foreach (float f in new[] { 1f, 0.66f, 0.33f })
                    {
                        var to = G.Ground(math.lerp(from.x, want.x, f), math.lerp(from.z, want.z, f));
                        yield return Driver.Drag(new List<float3> { at, to }, 8f, 200f);
                        at = to;
                        yield return new WaitFrames(4);
                        var fb = Driver.Read();
                        if (fb.errors.Count == 0) { ok = true; break; }
                        why[i] = fb.Summary();
                    }
                    if (!ok) yield return Driver.Drag(new List<float3> { at, from }, 8f, 300f);
                    VirtualInput.Up(Btn.Apply);
                    yield return new WaitFrames(6);
                    tool.selectedSnap = snap;
                    var now = NodesOf(lot);
                    if (now.Count > cur.Count)
                    {
                        // the press hit an edge, so the game inserted a new corner: remove it again (right-click) and retry
                        var extra = now.OrderByDescending(p => cur.Min(c => math.distance(c.xz, p.xz))).First();
                        yield return Driver.Glide(extra, speedMps: 250);
                        VirtualInput.Down(Btn.Secondary); yield return new WaitFrames(3); VirtualInput.Up(Btn.Secondary);
                        yield return new WaitFrames(6);
                        why[i] = "the press hit an edge instead of the corner";
                        continue;
                    }
                    if (ok) { done[i] = true; moved++; progress = true; pos[i] = at; why.Remove(i); }
                }
                if (!progress || done.All(x => x)) break;
            }
            var skipped = why.Select(kv => $"corner {kv.Key}: {kv.Value}").ToList();
            yield return Driver.End();
            yield return new WaitFrames(6);
            var after = G.Alive(lot) ? NodesOf(lot) : NodesOf(lot = LotOf(building));
            float m2 = Area(after.Select(p => p.xz).ToList());
            if (skipped.Count > 0) ctx.Note("could not move " + string.Join("; ", skipped));
            yield return new { ok = moved > 0, building = Ids.Of(building), area = Ids.Of(lot), m2Before = Math.Round(before), m2 = Math.Round(m2), movedCorners = moved, maxRadius = maxR, corners = after.Select(p => new { x = Math.Round(p.x, 1), z = Math.Round(p.z, 1) }), log = ctx.Log };
        }
    }
}
