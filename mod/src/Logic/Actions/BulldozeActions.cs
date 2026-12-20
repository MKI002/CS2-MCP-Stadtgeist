using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Director;
using ClaudeCity.Input;
using ClaudeCity.Query;
using Game.Net;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    public sealed class BulldozeActions
    {
        [Api("POST /build/bulldoze", "Demolish buildings / road segments / other objects with the real Bulldoze Tool, visibly (one click per target; confirmation dialogs are accepted automatically). Targets by id (from scans) or by points.",
            Exclusive = true, Args = "targets [ids]; points [{x,z}] (whatever is under each point)")]
        IEnumerator Bulldoze(ApiRequest r, JobContext ctx)
        {
            var spots = new List<(float3 p, Entity e)>();
            var ids = r.Has("targets") ? r.Get<string[]>("targets") : r.Has("ids") ? r.Get<string[]>("ids") : r.Has("id") ? new[] { r.Str("id") } : r.Has("target") ? new[] { r.Str("target") } : null;   // the usual aliases
            if (ids != null)
                foreach (var id in ids)
                {
                    var e = G.RequireEntity(id, "target");
                    float3 p = Positions.Of(e);
                    spots.Add((p, e));
                }
            if (r.Has("points")) foreach (var p in Args.Points(r)) spots.Add((p, Entity.Null));
            if (spots.Count == 0) throw new ApiException(400, "give targets (ids) or points");

            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            var pts = spots.Select(s => s.p).ToList();
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(Args.Center(pts), Args.Radius(pts) + 50);
            // demolishing many road pieces while traffic runs on them can crash the game: keep the sim paused meanwhile
            var simSys = G.Sys<Game.Simulation.SimulationSystem>(); float speedBefore = simSys.selectedSpeed;
            bool hold = spots.Count(s => s.e != Entity.Null && G.EM.HasComponent<Edge>(s.e)) >= 4
                     || spots.Any(s => s.e != Entity.Null && G.EM.HasComponent<Edge>(s.e) && (G.NameOfPrefabOf(s.e) ?? "").IndexOf("Highway", System.StringComparison.OrdinalIgnoreCase) >= 0);   // busy highway pieces: always paused (two native crashes came during highway demolitions)
            if (hold)
            {
                // a safety save first, so a crash during a big demolition loses little
                var so = new Sub.Outcome();
                yield return Sub.Run("/game/save", new { name = Core.AutoPilot.NextSaveName() }, ctx, so);
                yield return new WaitSeconds(3f);
                ctx.Note(so.Ok ? "saved the game before demolishing" : "warning: safety save failed: " + so.Message);
            }
            if (hold) { Core.AutoPilot.PauseHold = true; simSys.selectedSpeed = 0; ctx.Note("paused the simulation while demolishing road pieces"); }
            var tool = G.Sys<BulldozeToolSystem>();
            tool.debugBypassBulldozeConfirmation = true;
            G.Tools.activeTool = tool;
            yield return new WaitFrames(4);
            int done = 0; var missed = new List<string>();
            var em = G.EM; var collateral = new List<string>();
            var targets = new HashSet<Entity>(spots.Where(s => s.e != Entity.Null).Select(s => s.e));
            // a road's own nodes count as part of it (bridge pillars, node props go with the segment)
            foreach (var t in targets.ToList()) if (em.HasComponent<Edge>(t)) { var ed = em.GetComponentData<Edge>(t); targets.Add(ed.m_Start); targets.Add(ed.m_End); }
            foreach (var (p, e) in spots)
            {
                // everything placed around the spot, to catch the tool taking more than the target
                var around = Scan.Objects(p.xz, 60).Where(o => !targets.Contains(o) && !em.HasComponent<Game.Objects.Tree>(o))
                    .Concat(Scan.Nets(p.xz, 40).Where(n => !targets.Contains(n) && em.HasComponent<Edge>(n)))   // the road a stop sits on must survive too
                    // parts of a target (a road's streetlights and arrows, a building's props) go with it - that's expected
                    .Where(o => !(em.HasComponent<Game.Common.Owner>(o) && targets.Contains(em.GetComponentData<Game.Common.Owner>(o).m_Owner)))
                    .Where(o => !(em.HasComponent<Game.Objects.Attached>(o) && targets.Contains(em.GetComponentData<Game.Objects.Attached>(o).m_Parent)))
                    .Select(o => (o, name: G.NameOfPrefabOf(o), owner: em.HasComponent<Game.Common.Owner>(o) ? em.GetComponentData<Game.Common.Owner>(o).m_Owner : em.HasComponent<Game.Objects.Attached>(o) ? em.GetComponentData<Game.Objects.Attached>(o).m_Parent : Entity.Null,
                        mid: em.HasComponent<Edge>(o) ? Colossal.Mathematics.MathUtils.Position(em.GetComponentData<Game.Net.Curve>(o).m_Bezier, 0.5f).xz : (float2?)null)).ToList();
                yield return Driver.Glide(new float3(p.x, p.y, p.z), speedMps: 300, ground: e == Entity.Null);
                bool orphanNode = e != Entity.Null && em.HasComponent<Game.Net.Node>(e) && (!em.HasBuffer<Game.Net.ConnectedEdge>(e) || em.GetBuffer<Game.Net.ConnectedEdge>(e, true).Length == 0);
                if (e != Entity.Null && !em.HasComponent<Game.Buildings.Building>(e) && !em.HasComponent<Game.Net.Edge>(e) && (!em.HasComponent<Game.Net.Node>(e) || orphanNode))
                {
                    // a stop, prop, sign or a leftover node without roads/pipes: delete exactly this object like the info panel's delete button does
                    G.Tools.selected = e;
                    yield return new WaitFrames(3);
                    G.Sys<Game.EndFrameBarrier>().CreateCommandBuffer().AddComponent<Game.Common.Deleted>(e);
                    yield return new WaitFrames(5);
                    G.Tools.selected = Entity.Null;
                }
                else
                {
                    // pipes and underground lines are only hit in the tool's underground view
                    bool under = e != Entity.Null && (em.HasComponent<Edge>(e) || em.HasComponent<Game.Net.Node>(e)) && (Scan.NetLayer(G.PrefabOf(e)) is string ly && (ly.Contains("pipe") || ly.Contains("subway") && !(em.HasComponent<Game.Net.Elevation>(e) && math.cmax(em.GetComponentData<Game.Net.Elevation>(e).m_Elevation) > 2f))
                                 || em.HasComponent<Game.Net.Elevation>(e) && math.cmin(em.GetComponentData<Game.Net.Elevation>(e).m_Elevation) < -2f);   // tunnels (roads, tracks) too
                    if (tool.underground != under) { tool.SetUnderground(under); yield return new WaitFrames(4); }
                    // only click when the tool really points at the target (not a bridge above a pipe, or a road under a sign)
                    if (e != Entity.Null)
                    {
                        yield return new WaitFrames(3);
                        Entity hit = Entity.Null;
                        if (G.Sys<ToolRaycastSystem>().GetRaycastResult(out var rr)) hit = rr.m_Owner;
                        bool onTarget = hit == e || (hit != Entity.Null && em.HasComponent<Game.Common.Owner>(hit) && em.GetComponentData<Game.Common.Owner>(hit).m_Owner == e) || rr.m_Hit.m_HitEntity == e;   // the owner can be the street (aggregate) while the hit entity is this piece
                        // another road stacked over/under the middle of this piece: try other spots along it
                        if (!onTarget && em.HasComponent<Game.Net.Curve>(e))
                            foreach (var (t, side) in new[] { (0.25f, 0f), (0.75f, 0f), (0.12f, 0f), (0.88f, 0f), (0.5f, 0.3f), (0.5f, -0.3f), (0.25f, 0.3f), (0.25f, -0.3f), (0.75f, 0.3f), (0.75f, -0.3f) })
                            {
                                // along the piece, then off its centre line towards its own edge (a parallel carriageway shares the middle)
                                var bzA = em.GetComponentData<Game.Net.Curve>(e).m_Bezier; var alt = Colossal.Mathematics.MathUtils.Position(bzA, t);
                                if (side != 0)
                                {
                                    var tg = math.normalizesafe(Colossal.Mathematics.MathUtils.Tangent(bzA, t).xz); float w = em.HasComponent<Game.Prefabs.NetGeometryData>(G.PrefabOf(e)) ? em.GetComponentData<Game.Prefabs.NetGeometryData>(G.PrefabOf(e)).m_DefaultWidth : 12f;
                                    alt += new float3(-tg.y, 0, tg.x) * (w * side);
                                }
                                yield return Driver.Glide(alt, speedMps: 300, ground: false);
                                yield return new WaitFrames(3);
                                hit = G.Sys<ToolRaycastSystem>().GetRaycastResult(out rr) ? rr.m_Owner : Entity.Null;
                                onTarget = hit == e || (hit != Entity.Null && em.HasComponent<Game.Common.Owner>(hit) && em.GetComponentData<Game.Common.Owner>(hit).m_Owner == e) || rr.m_Hit.m_HitEntity == e;
                                if (onTarget) break;
                            }
                        // last resort for a short piece wedged between others: its loose end node (only this piece uses it) takes it along
                        if (!onTarget && em.HasComponent<Edge>(e))
                        {
                            var ed = em.GetComponentData<Edge>(e);
                            foreach (var nd in new[] { ed.m_Start, ed.m_End })
                            {
                                if (!em.HasBuffer<Game.Net.ConnectedEdge>(nd) || em.GetBuffer<Game.Net.ConnectedEdge>(nd, true).Length != 1) continue;
                                yield return Driver.Glide(em.GetComponentData<Game.Net.Node>(nd).m_Position, speedMps: 300, ground: false);
                                yield return new WaitFrames(3);
                                hit = G.Sys<ToolRaycastSystem>().GetRaycastResult(out rr) ? rr.m_Owner : Entity.Null;
                                onTarget = hit == e || hit == nd;
                                if (onTarget) break;
                            }
                        }
                        if (!onTarget) { missed.Add(Ids.Of(e)); ctx.Note($"warning: did not demolish {G.NameOfPrefabOf(e)} {Ids.Of(e)}: the bulldozer points at {G.NameOfPrefabOf(hit) ?? "nothing"} {Ids.Of(hit)} there instead"); continue; }
                    }
                    VirtualInput.Down(Btn.Apply);
                    yield return new WaitFrames(3);
                    VirtualInput.Up(Btn.Apply);
                    yield return new WaitFrames(5);
                }
                if (e != Entity.Null && G.Alive(e)) missed.Add(Ids.Of(e)); else done++;
                if (hold) yield return new WaitFrames(15);   // one road piece at a time: let the game finish updating before the next
                foreach (var (o, name, owner, mid) in around) if (!G.Alive(o) && !(owner != Entity.Null && (!G.Alive(owner) || em.HasComponent<Edge>(owner) || em.HasComponent<Game.Net.Node>(owner))) && !(mid.HasValue && Scan.Nets(mid.Value, 6).Any(x => G.Alive(x) && em.HasComponent<Edge>(x) && Scan.DistanceToCurve(x, mid.Value) < 1.5f)) && !(name ?? "").EndsWith(" Node", System.StringComparison.Ordinal) && !System.Text.RegularExpressions.Regex.IsMatch(name ?? "", @" Node [\d.]+$")) collateral.Add($"{name} {Ids.Of(o)}");   // pipe/cable node fittings go with their pipes
                yield return new WaitSeconds(0.15f);
            }
            tool.debugBypassBulldozeConfirmation = false;
            if (tool.underground) tool.SetUnderground(false);
            if (hold) { Core.AutoPilot.PauseHold = false; simSys.selectedSpeed = speedBefore; }
            yield return Driver.End();
            if (collateral.Count > 0) ctx.Note("warning: these objects near the targets disappeared too: " + string.Join(", ", collateral.Distinct()));
            yield return new { ok = missed.Count == 0, demolished = done, stillStanding = missed, alsoGone = collateral.Distinct().ToList(), log = ctx.Log };
        }
    }
}
