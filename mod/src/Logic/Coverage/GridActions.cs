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
    /// <summary>The Net Tool's Grid mode: a whole block of roads in three clicks, like a player.</summary>
    public sealed class GridActions
    {
        [Api("POST /build/net/grid", "Draw a whole road grid with the Net Tool's Grid mode (3 clicks): 'from' to 'side' sets one edge, 'to' sets how far the grid extends from that edge. The game picks the block size (zone-depth blocks) and joins existing roads.",
            Exclusive = true, Args = "prefab (road, e.g. 'Small Road'); from {x,z}; side {x,z} (end of the first edge); to {x,z} (opposite corner side)")]
        IEnumerator Grid(ApiRequest r, JobContext ctx)
        {
            var prefab = G.FindPrefab<NetPrefab>(r.Str("prefab", "Small Road"));
            var pts = new List<float3> { Args.Point(r, "from"), Args.Point(r, "side"), Args.Point(r, "to") };
            var area = Args.Center(pts).xz; float rad = Args.Radius(pts) + 60;
            var before = new HashSet<Entity>(Scan.Nets(area, rad));
            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(Args.Center(pts), Args.Radius(pts) + 40);
            yield return Driver.SelectPrefab(prefab, ctx);
            var tool = G.Sys<NetToolSystem>();
            tool.mode = NetToolSystem.Mode.Grid;
            tool.selectedSnap |= Snap.ExistingGeometry;
            yield return new WaitFrames(3);
            if (tool.actualMode != NetToolSystem.Mode.Grid) { yield return Driver.End(); throw new ApiException(400, $"'{prefab.name}' has no grid mode"); }
            Exception fail = null;
            string[] what = { "start the grid", "set the first edge", "finish the grid" };
            for (int i = 0; i < 3 && fail == null; i++)
            {
                yield return Driver.Glide(pts[i]);
                yield return Driver.ClickCheckedSafe(ctx, what[i], e => fail = e);
            }
            if (fail != null) for (int k = 0; k < 3 && VirtualInput.CancelAllowed; k++) yield return Driver.Click(Btn.Cancel);
            else if (VirtualInput.CancelAllowed) yield return Driver.Click(Btn.Cancel);   // break the chain like a player
            yield return Driver.End();
            if (fail != null) { var ae = fail as ApiException; throw new ApiException(ae?.Status ?? 500, fail.Message, ae?.Details); }
            yield return new WaitFrames(8);
            var added = Scan.Nets(area, rad).Where(e => !before.Contains(e)).ToList();
            if (added.Count == 0) throw new ApiException(500, "the three grid clicks were made but no road appeared (check money, map tiles, or try /build/net)");
            yield return new { ok = true, segments = added.Count, newSegments = added.Select(Scan.DescribeNet).ToList() };
        }
    }
}
