using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Game.Notifications;
using Unity.Collections;
using Unity.Entities;

namespace ClaudeCity.Actions
{
    /// <summary>
    /// Pipe / cable pieces left behind with nothing to connect to (e.g. under a bridge that replaced their road) show
    /// "... Not Connected" forever. They serve nothing, so the mod removes them; the autopilot runs this after an audit.
    /// </summary>
    public sealed class PipeCleanup
    {
        /// <summary>Stand-alone utility segments (not part of a building) on owned land that carry a "not connected" icon.</summary>
        public static List<Entity> Dangling()
        {
            var em = G.EM; var res = new HashSet<Entity>();
            var q = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Icon>(), ComponentType.ReadOnly<Game.Common.Owner>() }, None = new[] { ComponentType.ReadOnly<Game.Common.Deleted>(), ComponentType.ReadOnly<Game.Tools.Temp>() } });
            using (var arr = q.ToEntityArray(Allocator.Temp))
                foreach (var i in arr)
                {
                    if ((G.NameOfPrefabOf(i) ?? "").IndexOf("Not Connected", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var o = em.GetComponentData<Game.Common.Owner>(i).m_Owner;
                    if (!G.Alive(o) || em.HasComponent<Game.Common.Owner>(o)) continue;   // building-owned nets stay
                    // the icon sits on the loose end node (or on the segment)
                    var edges = new List<Entity>();
                    if (em.HasComponent<Game.Net.Edge>(o)) edges.Add(o);
                    else if (em.HasBuffer<Game.Net.ConnectedEdge>(o)) foreach (var ce in em.GetBuffer<Game.Net.ConnectedEdge>(o, true)) edges.Add(ce.m_Edge);
                    foreach (var e in edges)
                    {
                        if (!G.Alive(e) || em.HasComponent<Game.Common.Owner>(e)) continue;
                        string pn = G.NameOfPrefabOf(e) ?? "";
                        if (pn.IndexOf("Pipe", StringComparison.OrdinalIgnoreCase) < 0 && pn.IndexOf("Cable", StringComparison.OrdinalIgnoreCase) < 0 && pn.IndexOf("Power Line", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        var p = Positions.Of(e);
                        if (Query.Resources.IsOwned(p.x, p.z)) res.Add(e);
                    }
                }
            return res.ToList();
        }

        [Api("POST /build/pipes/cleanup", "Remove pipes / cables that show 'not connected' and are not part of a building (leftovers that serve nothing). The autopilot runs this by itself when an audit finds them.",
            Exclusive = true, Args = "dryRun")]
        IEnumerator Cleanup(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            var list = Dangling();
            var ids = list.Select(Ids.Of).ToList();
            if (r.Bool("dryRun") || ids.Count == 0) { yield return new { ok = true, dryRun = r.Bool("dryRun"), segments = list.Select(e => new { id = Ids.Of(e), prefab = G.NameOfPrefabOf(e) }).ToList(), log = ctx.Log }; yield break; }
            // removing a loose end makes the next piece the loose end: follow the dead branch back until it meets something
            var removed = new List<string>(); int failed = 0;
            for (int round = 0; round < 12 && ids.Count > 0; round++)
            {
                var o = new Sub.Outcome();
                yield return Sub.Run("/build/bulldoze", new { targets = ids }, ctx, o);
                if (!o.Ok) ctx.Note("bulldoze: " + o.Message);
                removed.AddRange(ids.Where(id => !G.Alive(Ids.Parse(id))));
                failed += ids.Count(id => G.Alive(Ids.Parse(id)));
                if (failed > 0) break;
                yield return new WaitFrames(30);   // let the game re-check the network
                ids = Dangling().Select(Ids.Of).Where(id => !removed.Contains(id)).ToList();
            }
            int left = failed;
            yield return new { ok = left == 0, removed = removed.Count, left, segments = removed, log = ctx.Log };
        }
    }
}
