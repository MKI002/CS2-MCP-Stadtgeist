using System;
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
using HarmonyLib;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Coverage
{
    /// <summary>
    /// Underground links (metro tunnels, yard connections): the track runs on a straight absolute-height profile between
    /// its two ends (an existing node keeps its height), always deep enough under the ground, so hills and valleys on the
    /// surface don't drag it up and down.
    /// </summary>
    public sealed class TunnelActions
    {
        static readonly AccessTools.FieldRef<NetToolSystem, float> s_DesiredElevation = AccessTools.FieldRefAccess<NetToolSystem, float>("m_DesiredElevation");

        static Entity NodeAt(float3 p, float within = 6f)
        {
            var em = G.EM;
            return Scan.Nets(p.xz, within + 2, nodes: true).Where(n => em.HasComponent<Game.Net.Node>(n))
                .OrderBy(n => math.distance(em.GetComponentData<Game.Net.Node>(n).m_Position.xz, p.xz))
                .FirstOrDefault(n => math.distance(em.GetComponentData<Game.Net.Node>(n).m_Position.xz, p.xz) < within);
        }

        [Api("POST /build/tunnel", "Underground track/road on a straight height profile between its ends (metro tunnels, yard links): ends on an existing node keep that node's depth, other ends go 'depth' m under the ground; inner points follow the straight line between the two end heights but stay at least 'cover' m under the surface. Fails before building if that needs a steeper grade than the net allows.",
            Exclusive = true, Args = "prefab (e.g. 'Double Subway Track'); points [{x,z}] (>=2, first/last may be existing nodes); depth (m, default 20); cover (m, default 8)")]
        IEnumerator Tunnel(ApiRequest r, JobContext ctx)
        {
            var em = G.EM;
            var prefab = G.FindPrefab<NetPrefab>(r.Require("prefab"));
            var pe = G.EntityOf(prefab);
            var pts = Args.Points(r, "points", 2);
            float depth = math.abs(r.Float("depth", 20)), cover = math.abs(r.Float("cover", 8));
            float Surface(float2 q) => G.TerrainHeight(q.x, q.y) + G.WaterDepth(q.x, q.y);
            var ends = new[] { 0, pts.Count - 1 };
            var y = new float[pts.Count];
            var nodes = new Entity[pts.Count];
            foreach (int i in ends)
            {
                nodes[i] = NodeAt(pts[i]);
                if (nodes[i] != Entity.Null) { var np = em.GetComponentData<Game.Net.Node>(nodes[i]).m_Position; pts[i] = np; y[i] = np.y; }
                else y[i] = Surface(pts[i].xz) - depth;
            }
            float tot = 0; var acc = new float[pts.Count];
            for (int i = 1; i < pts.Count; i++) { tot += math.distance(pts[i - 1].xz, pts[i].xz); acc[i] = tot; }
            for (int i = 1; i < pts.Count - 1; i++) y[i] = math.min(math.lerp(y[0], y[pts.Count - 1], acc[i] / tot), Surface(pts[i].xz) - cover);
            float limit = em.HasComponent<NetGeometryData>(pe) ? em.GetComponentData<NetGeometryData>(pe).m_MaxSlopeSteepness : 0.2f;
            if (limit <= 0) limit = 0.2f;
            for (int i = 1; i < pts.Count; i++)
            {
                float len = math.max(1, math.distance(pts[i - 1].xz, pts[i].xz)), g = math.abs(y[i] - y[i - 1]) / len;
                if (g > limit) throw new ApiException(422, $"the piece ({pts[i - 1].x:0},{pts[i - 1].z:0}) -> ({pts[i].x:0},{pts[i].z:0}) would need a {g:P0} grade (allowed {limit:P0}) to stay {cover:0} m under the ground: route it longer or around the hill");
            }
            // tracks need gentle bends: a sharp corner at a click point leaves its lanes unconnected (trains can't pass),
            // and so does a sharp merge into an existing line
            for (int i = 1; i < pts.Count - 1; i++)
            {
                float ang = math.degrees(math.acos(math.clamp(math.dot(math.normalizesafe(pts[i].xz - pts[i - 1].xz), math.normalizesafe(pts[i + 1].xz - pts[i].xz)), -1, 1)));
                if (ang > 25f) throw new ApiException(422, $"the route bends {ang:0} degrees at ({pts[i].x:0},{pts[i].z:0}); trains need bends under ~25 degrees per point: add points in between (a wider arc), or use /build/net mode=curve/continuous");
            }
            foreach (int i in ends)
            {
                if (nodes[i] == Entity.Null || !em.HasBuffer<Game.Net.ConnectedEdge>(nodes[i])) continue;
                var into = math.normalizesafe(i == 0 ? pts[1].xz - pts[0].xz : pts[i - 1].xz - pts[i].xz);   // direction leaving the node along the new piece
                float best = 180;
                foreach (var ce in em.GetBuffer<Game.Net.ConnectedEdge>(nodes[i]))
                {
                    var bz = em.GetComponentData<Game.Net.Curve>(ce.m_Edge).m_Bezier;
                    var ed = em.GetComponentData<Game.Net.Edge>(ce.m_Edge);
                    var other = ed.m_Start == nodes[i] ? bz.d.xz : bz.a.xz;   // far end of the existing piece
                    float a2 = math.degrees(math.acos(math.clamp(math.dot(-into, math.normalizesafe(other - pts[i].xz)), -1, 1)));
                    best = math.min(best, a2);   // 0 = the new piece continues straight into that existing piece
                }
                if (best > 35f) throw new ApiException(422, $"the tunnel would meet the existing track at ({pts[i].x:0},{pts[i].z:0}) at {best:0} degrees: trains couldn't turn there. Approach it more in line with the existing track (add points so the last piece runs nearly parallel to it)");
            }
            var elev = Enumerable.Range(0, pts.Count).Select(i => y[i] - Surface(pts[i].xz)).ToList();
            ctx.Note("depths below ground: " + string.Join(", ", elev.Select(e => e.ToString("0"))));
            var before = new HashSet<Entity>(Scan.Nets(Args.Center(pts).xz, Args.Radius(pts) + 40).Where(e => em.HasComponent<Game.Net.Edge>(e)));

            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(Args.Center(pts), Args.Radius(pts) + 40);
            yield return Driver.SelectPrefab(prefab, ctx);
            var tool = G.Sys<NetToolSystem>();
            tool.mode = NetToolSystem.Mode.Straight;
            tool.selectedSnap |= Snap.ExistingGeometry;
            void SetElevation(float h) { tool.elevation = h; s_DesiredElevation(tool) = h; }
            Exception fail = null; int built = 0;
            for (int i = 0; i < pts.Count && fail == null; i++)
            {
                SetElevation(elev[i]);
                yield return Driver.Glide(new float3(pts[i].x, y[i], pts[i].z), speedMps: 200, ground: false);
                yield return new WaitFrames(3);
                yield return Driver.ClickCheckedSafe(ctx, i == 0 ? "start the tunnel" : $"build tunnel piece {i}", e => fail = e);
                if (fail == null && i > 0) built++;
            }
            SetElevation(0);
            if (VirtualInput.CancelAllowed) yield return Driver.Click(Btn.Cancel);
            yield return Driver.End();
            yield return new WaitFrames(6);
            var added = Scan.Nets(Args.Center(pts).xz, Args.Radius(pts) + 40).Where(e => em.HasComponent<Game.Net.Edge>(e) && !before.Contains(e)).ToList();
            if (fail != null) { var ae = fail as ApiException; throw new ApiException(ae?.Status ?? 500, $"{fail.Message} (built {built} of {pts.Count - 1} pieces)", new { feedback = ae?.Details, newSegments = added.Select(Scan.DescribeNet).ToList(), log = ctx.Log }); }
            // the ends must have joined the nodes they were aimed at
            var touched = new HashSet<Entity>(added.SelectMany(e => { var ed = em.GetComponentData<Game.Net.Edge>(e); return new[] { ed.m_Start, ed.m_End }; }));
            var loose = ends.Where(i => nodes[i] != Entity.Null && !touched.Contains(nodes[i]) && G.Alive(nodes[i])).Select(i => $"({pts[i].x:0},{pts[i].z:0})").ToList();
            if (loose.Count > 0) ctx.Note("warning: not joined to the existing node at " + string.Join(", ", loose));
            yield return new { ok = loose.Count == 0, built, newSegments = added.Select(Scan.DescribeNet).ToList(), log = ctx.Log };
        }
    }
}
