using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Actions;
using ClaudeCity.Core;
using Game.Prefabs;
using Game.Tools;

namespace ClaudeCity.Coverage
{
    public sealed class RouteDebug
    {
        [Api("POST /debug/route-hover", "Debug: activate a line tool, hover a point and report what the tool's raycast hits for a few frames.", Exclusive = true, Args = "prefab; x,z; y (optional)")]
        IEnumerator Hover(ApiRequest r, JobContext ctx)
        {
            var prefab = G.FindPrefab<RoutePrefab>(r.Str("prefab", "Bus Line"));
            var p = G.Ground(r.Float("x"), r.Float("z")); if (r.Has("y")) p.y = r.Float("y");
            yield return Driver.Begin();
            yield return Driver.SelectPrefab(prefab, ctx);
            yield return Driver.Glide(p, ground: !r.Has("y"));
            if (r.Has("stop"))
            {
                var st = G.RequireEntity(r.Str("stop"));
                var tr = G.EM.GetComponentData<Game.Objects.Transform>(st);
                var gb = G.EM.GetComponentData<ObjectGeometryData>(G.PrefabOf(st)).m_Bounds;
                var rs0 = G.Sys<ToolRaycastSystem>(); var hits = new List<object>();
                hits.Add(new { pos = tr.m_Position, bmin = gb.min, bmax = gb.max, owner = G.EM.HasComponent<Game.Common.Owner>(st) ? G.NameOfPrefabOf(G.EM.GetComponentData<Game.Common.Owner>(st).m_Owner) : null, comps = string.Join(",", G.EM.GetComponentTypes(st).Select(c => c.GetManagedType()?.Name)) });
                for (float dx = -2; dx <= 2; dx += 0.25f) for (float dz = -2; dz <= 2; dz += 0.25f)
                {
                    Input.VirtualInput.MoveTo(tr.m_Position + new Unity.Mathematics.float3(dx, 0, dz));
                    yield return new WaitFrames(2);
                    if (rs0.GetRaycastResult(out var rr) && G.NameOfPrefabOf(rr.m_Owner) != "Medium Road") hits.Add(new { dx, dz, owner = Ids.Of(rr.m_Owner) + " " + G.NameOfPrefabOf(rr.m_Owner), hit = G.NameOfPrefabOf(rr.m_Hit.m_HitEntity) });
                }
                yield return Driver.End();
                yield return hits;
                yield break;
            }
            var rs = G.Sys<ToolRaycastSystem>();
            var log = new List<object>();
            for (int i = 0; i < 6; i++)
            {
                yield return new WaitFrames(2);
                bool hit = rs.GetRaycastResult(out var res);
                log.Add(new { hit, owner = hit ? G.NameOfPrefabOf(res.m_Owner) : null, hitEntity = hit ? G.NameOfPrefabOf(res.m_Hit.m_HitEntity) : null, pos = hit ? res.m_Hit.m_HitPosition : default, flags = rs.raycastFlags.ToString(), mask = rs.typeMask.ToString(), tool = G.Tools.activeTool?.toolID });
            }
            yield return Driver.End();
            yield return log;
        }
    }
}
