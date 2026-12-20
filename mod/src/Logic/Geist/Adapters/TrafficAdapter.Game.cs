using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ClaudeCity.Actions;
using ClaudeCity.Core;
using ClaudeCity.Input;
using Colossal.Mathematics;
using Game.Input;
using Game.Tools;
using HarmonyLib;
using Unity.Entities;
using Unity.Mathematics;
using Time = UnityEngine.Time;

namespace ClaudeCity.Geist.Adapters
{
    /// <summary>
    /// Traffic by krzychu124 (Paradox Mods 80095, github.com/krzychu124/Traffic). No public API: drives the mod's real
    /// Lane Connector tool with the virtual mouse (visible, like a player), reads its ECS data only to verify.
    /// Two patches make the virtual mouse reach the tool, active only while the virtual mouse drives a Traffic tool:
    /// its own ProxyActions (Core only covers vanilla tool actions) and the connector raycast line (camera + real mouse).
    ///
    /// </summary>
    public sealed class TrafficAdapter : ModAdapter
    {
        public override string Id => "traffic";
        public override string ModName => "Traffic";
        public override string[] TestedVersions => new[] { "0.2.13" };
        public override string[] Features => new[] { "laneConnections" };   // capability key: traffic.laneConnections
        protected override string MarkerType => "Traffic.Tools.LaneConnectorToolSystem";

        // resolved by Resolve()
        static Type s_LaneToolType, s_ConnectorType, s_ModifiedConnectionsType, s_ModifiedLaneConnType, s_GeneratedConnType;
        static PropertyInfo s_ToolState, s_SelectedNode, s_Tooltip;
        static MethodInfo s_ToggleTool;
        static FieldInfo s_ApplyField, s_SecondaryField, s_ResetField;
        static FieldInfo c_Edge, c_Node, c_Lane, c_Pos, c_Type, c_Group;
        static FieldInfo m_Edge, m_Lane, m_Target, g_Source, g_Target, g_Lanes, g_Method, g_Unsafe;
        // live
        static ToolBaseSystem s_Tool;
        static object s_Apply, s_Secondary, s_Reset;
        static int s_ResetFrame = -1;

        protected override void Resolve(Assembly a)
        {
            s_LaneToolType = NeedType(a, "Traffic.Tools.LaneConnectorToolSystem");
            s_ToggleTool = NeedMethod(s_LaneToolType, "ToggleTool", new[] { typeof(bool) });
            s_ToolState = NeedProp(s_LaneToolType, "ToolState");
            s_SelectedNode = NeedProp(s_LaneToolType, "SelectedNode");
            s_Tooltip = NeedProp(s_LaneToolType, "tooltip");
            s_ApplyField = NeedField(s_LaneToolType, "_applyAction");
            s_SecondaryField = NeedField(s_LaneToolType, "_secondaryApplyAction");
            s_ResetField = NeedField(s_LaneToolType, "_resetIntersectionToDefaultsAction");

            s_ConnectorType = NeedType(a, "Traffic.Components.LaneConnections.Connector");
            c_Edge = NeedField(s_ConnectorType, "edge"); c_Node = NeedField(s_ConnectorType, "node"); c_Lane = NeedField(s_ConnectorType, "laneIndex");
            c_Pos = NeedField(s_ConnectorType, "position"); c_Type = NeedField(s_ConnectorType, "connectorType"); c_Group = NeedField(s_ConnectorType, "vehicleGroup");

            s_ModifiedConnectionsType = NeedType(a, "Traffic.Components.ModifiedConnections");
            s_ModifiedLaneConnType = NeedType(a, "Traffic.Components.LaneConnections.ModifiedLaneConnections");
            m_Edge = NeedField(s_ModifiedLaneConnType, "edgeEntity"); m_Lane = NeedField(s_ModifiedLaneConnType, "laneIndex"); m_Target = NeedField(s_ModifiedLaneConnType, "modifiedConnections");
            s_GeneratedConnType = NeedType(a, "Traffic.Components.LaneConnections.GeneratedConnection");
            g_Source = NeedField(s_GeneratedConnType, "sourceEntity"); g_Target = NeedField(s_GeneratedConnType, "targetEntity"); g_Lanes = NeedField(s_GeneratedConnType, "laneIndexMap");
            g_Method = NeedField(s_GeneratedConnType, "method"); g_Unsafe = NeedField(s_GeneratedConnType, "isUnsafe");

            // the mod's systems must exist in the world (the mod really loaded)
            s_Tool = G.World.GetExistingSystemManaged(s_LaneToolType) as ToolBaseSystem ?? throw new MissingMemberException("LaneConnectorToolSystem not in the world");
            ReadActions();
            if (s_Apply == null || s_Secondary == null) throw new MissingMemberException("tool actions not initialised");
        }

        static void ReadActions() { s_Apply = s_ApplyField.GetValue(s_Tool); s_Secondary = s_SecondaryField.GetValue(s_Tool); s_Reset = s_ResetField.GetValue(s_Tool); }

        protected override void Patch(Harmony h)
        {
            var pa = typeof(ProxyAction);
            h.Patch(AccessTools.Method(pa, nameof(ProxyAction.WasPressedThisFrame)), prefix: new HarmonyMethod(typeof(TrafficAdapter), nameof(PrePressed)));
            h.Patch(AccessTools.Method(pa, nameof(ProxyAction.WasPerformedThisFrame)), prefix: new HarmonyMethod(typeof(TrafficAdapter), nameof(PrePressed)));
            h.Patch(AccessTools.Method(pa, nameof(ProxyAction.WasReleasedThisFrame)), prefix: new HarmonyMethod(typeof(TrafficAdapter), nameof(PreReleased)));
            h.Patch(AccessTools.Method(pa, nameof(ProxyAction.IsPressed)), prefix: new HarmonyMethod(typeof(TrafficAdapter), nameof(PreHeld)));
            h.Patch(AccessTools.Method(typeof(ToolRaycastSystem), nameof(ToolRaycastSystem.CalculateRaycastLine)), prefix: new HarmonyMethod(typeof(TrafficAdapter), nameof(PreRayLine)));
        }

        // ---- patches: only while the virtual mouse drives Traffic's tool ---------------------------------
        static bool Driving => VirtualInput.Active && s_Tool != null && ReferenceEquals(G.Tools.activeTool, s_Tool);

        static bool PrePressed(ProxyAction __instance, ref bool __result)
        {
            if (!Driving) return true;
            if (ReferenceEquals(__instance, s_Apply)) { __result = VirtualInput.WasPressed(Btn.Apply); return false; }
            if (ReferenceEquals(__instance, s_Secondary)) { __result = VirtualInput.WasPressed(Btn.Secondary); return false; }
            if (ReferenceEquals(__instance, s_Reset)) { __result = s_ResetFrame == Time.frameCount; return false; }
            return true;
        }
        static bool PreReleased(ProxyAction __instance, ref bool __result)
        {
            if (!Driving) return true;
            if (ReferenceEquals(__instance, s_Apply)) { __result = VirtualInput.WasReleased(Btn.Apply); return false; }
            if (ReferenceEquals(__instance, s_Secondary)) { __result = VirtualInput.WasReleased(Btn.Secondary); return false; }
            return true;
        }
        static bool PreHeld(ProxyAction __instance, ref bool __result)
        {
            if (!Driving) return true;
            if (ReferenceEquals(__instance, s_Apply)) { __result = VirtualInput.IsHeld(Btn.Apply); return false; }
            if (ReferenceEquals(__instance, s_Secondary)) { __result = VirtualInput.IsHeld(Btn.Secondary); return false; }
            return true;
        }
        /// <summary>Same vertical ray onto the virtual cursor as Core's ToolRaycastSystem patch.</summary>
        static bool PreRayLine(ref Line3.Segment __result)
        {
            if (!Driving) return true;
            float3 t = VirtualInput.Target;
            __result = new Line3.Segment(new float3(t.x, t.y + VirtualInput.RayTop, t.z), new float3(t.x, t.y - VirtualInput.RayBottom, t.z));
            return false;
        }

        // ---- reading (verification) ---------------------------------------------------------------------
        public sealed class Lane { public string edge; public int lane; }
        public sealed class ConnectorInfo { public string edge, type, vehicles; public int lane; public float x, y, z; }
        public sealed class LaneLink { public string fromEdge, toEdge, method; public int fromLane, toLane; public bool unsafeLink; }

        /// <summary>Custom lane connections Traffic stores at a node (empty = the game's defaults).</summary>
        public static List<LaneLink> CustomConnections(Entity node)
        {
            var res = new List<LaneLink>();
            if (!G.EM.HasComponent(node, ComponentType.ReadOnly(s_ModifiedLaneConnType))) return res;
            foreach (var m in Ecs.Buffer(node, s_ModifiedLaneConnType))
            {
                var holder = (Entity)m_Target.GetValue(m);
                if (!G.Alive(holder) || !G.EM.HasComponent(holder, ComponentType.ReadOnly(s_GeneratedConnType))) continue;
                foreach (var g in Ecs.Buffer(holder, s_GeneratedConnType))
                {
                    var lanes = (int2)g_Lanes.GetValue(g);
                    res.Add(new LaneLink { fromEdge = Ids.Of((Entity)g_Source.GetValue(g)), toEdge = Ids.Of((Entity)g_Target.GetValue(g)), fromLane = lanes.x, toLane = lanes.y,
                                           method = g_Method.GetValue(g).ToString(), unsafeLink = (bool)g_Unsafe.GetValue(g) });
                }
            }
            return res;
        }

        public static bool IsModified(Entity node) => G.EM.HasComponent(node, ComponentType.ReadOnly(s_ModifiedConnectionsType));

        /// <summary>The lane circles the tool shows for the selected node (only exist while the tool edits it).</summary>
        static List<(Entity e, ConnectorInfo info)> Connectors(Entity node)
        {
            var q = G.EM.CreateEntityQuery(ComponentType.ReadOnly(s_ConnectorType), ComponentType.Exclude<Game.Common.Deleted>());
            var list = new List<(Entity, ConnectorInfo)>();
            using (var arr = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                foreach (var e in arr)
                {
                    var c = Ecs.Component(e, s_ConnectorType);
                    if ((Entity)c_Node.GetValue(c) != node) continue;
                    var p = (float3)c_Pos.GetValue(c);
                    list.Add((e, new ConnectorInfo { edge = Ids.Of((Entity)c_Edge.GetValue(c)), lane = (int)c_Lane.GetValue(c), type = c_Type.GetValue(c).ToString(),
                                                     vehicles = c_Group.GetValue(c).ToString(), x = p.x, y = p.y, z = p.z }));
                }
            return list;
        }

        static string ToolState => s_ToolState.GetValue(s_Tool).ToString();
        static string Tooltip => s_Tooltip.GetValue(s_Tool).ToString();
        static Entity SelectedNode => (Entity)s_SelectedNode.GetValue(s_Tool);

        // ---- driving --------------------------------------------------------------------------------------
        /// <summary>
        /// Open Traffic's Lane Connector on a node like a player (Ctrl+R, click the intersection). Leaves the tool open
        /// with the node selected; the caller ends with Driver.End().
        /// </summary>
        static IEnumerator OpenOnNode(Entity node, JobContext ctx)
        {
            if (G.EM.HasComponent<Game.Net.Roundabout>(node)) throw new ApiException(422, "Traffic cannot edit lane connections at a node with the roundabout upgrade");
            yield return Driver.Begin();
            ReadActions();
            s_ToggleTool.Invoke(s_Tool, new object[] { true });
            yield return new WaitFrames(Driver.SettleFrames);
            yield return Driver.Glide(Positions.Of(node));
            yield return Driver.Click(Btn.Apply);
            var w = new WaitUntil(() => ToolState == "SelectingSourceConnector" && SelectedNode == node, 3f);
            yield return w;
            if (w.TimedOut)
                throw new ApiException(422, $"Traffic's lane connector did not select node {Ids.Of(node)} (tool state {ToolState}, selected {Ids.Of(SelectedNode)}). " +
                                            "If the state stays 'Default' the virtual click does not reach the tool.");
            var c = new WaitUntil(() => Connectors(node).Count > 0, 3f);
            yield return c;
            if (c.TimedOut) throw new ApiException(422, $"Traffic shows no lane connectors at node {Ids.Of(node)}");
            ctx.Note($"traffic: lane connector open on node {Ids.Of(node)}");
        }

        static float3 P(ConnectorInfo c) => new float3(c.x, c.y, c.z);

        /// <summary>Click a source lane circle; the tool then waits for targets (and keeps the source after each target click).</summary>
        static IEnumerator SelectSource(ConnectorInfo src)
        {
            yield return Driver.Glide(P(src), ground: false);
            yield return Driver.Click(Btn.Apply);
            var w = new WaitUntil(() => ToolState == "SelectingTargetConnector", 2f);
            yield return w;
            if (w.TimedOut) throw new ApiException(422, $"source lane {src.edge}/{src.lane} was not selected (tool state {ToolState})");
        }

        /// <summary>Right click: drop the selected source (back to choosing a source).</summary>
        static IEnumerator DeselectSource()
        {
            yield return Driver.Click(Btn.Secondary);
            yield return new WaitUntil(() => ToolState == "SelectingSourceConnector", 2f);
        }

        /// <summary>Hover a target circle and read what a click would do: true = add, false = remove (Traffic's own tooltip).</summary>
        static IEnumerator Hover(ConnectorInfo dst, bool?[] would)
        {
            yield return Driver.Glide(P(dst), ground: false);
            yield return new WaitFrames(Driver.SettleFrames);
            string tip = Tooltip;
            would[0] = tip == "CompleteConnection" ? true : tip == "RemoveConnection" ? false : (bool?)null;
        }

        static IEnumerator ClickTarget()
        {
            yield return Driver.Click(Btn.Apply);
            yield return new WaitFrames(10);   // Temp -> applied
        }

        static bool Has(List<LaneLink> links, ConnectorInfo s, ConnectorInfo t) => links.Any(l => l.fromEdge == s.edge && l.fromLane == s.lane && l.toEdge == t.edge && l.toLane == t.lane);

        /// <summary>
        /// Add or remove one lane connection with the tool: click the source lane circle, hover the target circle, check
        /// what the tool would do (its own tooltip), click. mode: add | remove | toggle.
        /// </summary>
        public IEnumerator LaneConnection(Entity node, Lane from, Lane to, string mode, bool dryRun, JobContext ctx)
        {
            RequireActive();
            var before = CustomConnections(node);   // on any failure ApiSystem releases the mouse and closes the tool
            yield return OpenOnNode(node, ctx);
            var cons = Connectors(node);
            if (from == null || to == null)
            {
                ctx.Result = new { node = Ids.Of(node), modified = IsModified(node), connectors = cons.Select(c => c.info).ToList(), custom = before };
                yield return Driver.End(); yield break;
            }
            var src = cons.Select(c => c.info).FirstOrDefault(c => c.edge == from.edge && c.lane == from.lane && c.type.Contains("Source"));
            var dst = cons.Select(c => c.info).FirstOrDefault(c => c.edge == to.edge && c.lane == to.lane && c.type.Contains("Target"));
            if (src == null || dst == null)
                throw new ApiException(422, $"no {(src == null ? "source" : "target")} lane connector for {(src == null ? $"{from.edge}/{from.lane}" : $"{to.edge}/{to.lane}")} at node {Ids.Of(node)}", new { connectors = cons.Select(c => c.info).ToList() });

            yield return SelectSource(src);
            var would = new bool?[1];
            yield return Hover(dst, would);
            if (would[0] == null) throw new ApiException(422, $"the tool does not offer a connection {from.edge}/{from.lane} -> {to.edge}/{to.lane} (tooltip {Tooltip})");
            bool wouldAdd = would[0].Value;
            if ((mode == "add" && !wouldAdd) || (mode == "remove" && wouldAdd))
                throw new ApiException(409, $"cannot {mode}: the connection {(wouldAdd ? "does not exist" : "already exists")}");
            if (dryRun)
            {
                ctx.Result = new { ok = true, dryRun, wouldDo = wouldAdd ? "add" : "remove", node = Ids.Of(node), from, to, before };
                yield return Driver.End(); yield break;   // leaving the tool applies nothing
            }
            yield return ClickTarget();
            yield return DeselectSource();
            var after = CustomConnections(node);
            string did = wouldAdd ? "added" : "removed";
            bool verified = (wouldAdd ? Has(after, src, dst) : !Has(after, src, dst)) && IsModified(node);
            ctx.Note($"traffic: {did} lane connection {from.edge}/{from.lane} -> {to.edge}/{to.lane} at node {Ids.Of(node)} (verified {verified})");
            ctx.Result = new { ok = verified, did, node = Ids.Of(node), from, to, verified, before, after,
                               undo = new { path = "/geist/adapters/traffic/lane-connection", node = Ids.Of(node), from, to, mode = wouldAdd ? "remove" : "add" } };
            if (!verified) throw new ApiException(422, $"the tool reported {did} but Traffic's data does not show it", ctx.Result);
            yield return Driver.End();
        }

        /// <summary>
        /// Give a dominant turn its own lanes (workbench candidate "lane connections for the X turn"): on the incoming road
        /// `from` the `lanes` lanes nearest to road `to` lead only into `to`, lane by lane in parallel (inner to inner).
        /// The other lanes of `from` keep their connections. Each change is a real click in Traffic's tool.
        /// </summary>
        public IEnumerator TurnLanes(Entity node, string fromEdge, string toEdge, int lanes, bool dryRun, JobContext ctx)
        {
            RequireActive();
            var before = CustomConnections(node);
            yield return OpenOnNode(node, ctx);
            var cons = Connectors(node).Select(c => c.info).ToList();
            var sources = cons.Where(c => c.edge == fromEdge && c.type.Contains("Source")).ToList();
            var toTargets = cons.Where(c => c.edge == toEdge && c.type.Contains("Target")).ToList();
            var allTargets = cons.Where(c => c.type.Contains("Target") && c.edge != fromEdge).ToList();   // U-turns stay as they are
            if (sources.Count == 0 || toTargets.Count == 0)
                throw new ApiException(422, $"no {(sources.Count == 0 ? $"incoming lanes on {fromEdge}" : $"outgoing lanes on {toEdge}")} at node {Ids.Of(node)}", new { connectors = cons });
            // never turn every lane of the road into a turn lane while other movements exist
            bool others = allTargets.Any(t => t.edge != toEdge);
            if (others && sources.Count == 1) throw new ApiException(422, $"{fromEdge} has a single lane into node {Ids.Of(node)}; it cannot get a turn-only lane");
            int k = Math.Max(1, Math.Min(lanes, others ? sources.Count - 1 : sources.Count));
            float3 tc = toTargets.Aggregate(float3.zero, (a, t) => a + P(t)) / toTargets.Count;
            float3 sc = sources.Aggregate(float3.zero, (a, t) => a + P(t)) / sources.Count;
            // nearest lanes to the target road = the turn side; pair them inner-to-inner with the target lanes nearest to them
            var picked = sources.OrderBy(c => math.distance(P(c).xz, tc.xz)).Take(k).ToList();
            var near = toTargets.OrderBy(c => math.distance(P(c).xz, sc.xz)).ToList();
            ConnectorInfo Want(int i) => near[Math.Min(i, near.Count - 1)];
            var plan = new List<object>();
            for (int i = 0; i < picked.Count; i++)
            {
                var src = picked[i]; var want = Want(i);
                yield return SelectSource(src);
                foreach (var t in allTargets.OrderBy(t => t == want ? 0 : 1))   // add the wanted one first, then drop the rest
                {
                    var would = new bool?[1];
                    yield return Hover(t, would);
                    if (would[0] == null) continue;
                    bool desired = t == want, connected = would[0] == false;
                    if (desired == connected) continue;
                    plan.Add(new { from = new Lane { edge = src.edge, lane = src.lane }, to = new Lane { edge = t.edge, lane = t.lane }, action = desired ? "add" : "remove" });
                    if (!dryRun) yield return ClickTarget();
                }
                yield return DeselectSource();
            }
            if (dryRun)
            {
                ctx.Result = new { ok = true, dryRun, node = Ids.Of(node), from = fromEdge, to = toEdge, turnLanes = picked, plan, before };
                yield return Driver.End(); yield break;   // leaving the tool applies nothing
            }
            var after = CustomConnections(node);
            var bad = new List<string>();
            for (int i = 0; i < picked.Count; i++)
            {
                var src = picked[i]; var want = Want(i);
                if (!Has(after, src, want)) bad.Add($"{src.edge}/{src.lane} -> {want.edge}/{want.lane} missing");
                bad.AddRange(after.Where(l => l.fromEdge == src.edge && l.fromLane == src.lane && l.toEdge != fromEdge && !(l.toEdge == want.edge && l.toLane == want.lane))
                                  .Select(l => $"{l.fromEdge}/{l.fromLane} -> {l.toEdge}/{l.toLane} still there"));
            }
            bool verified = bad.Count == 0 && (plan.Count == 0 || IsModified(node));
            ctx.Note($"traffic: {picked.Count} turn lane(s) {fromEdge} -> {toEdge} at node {Ids.Of(node)}, {plan.Count} click(s), verified {verified}");
            ctx.Result = new { ok = verified, node = Ids.Of(node), from = fromEdge, to = toEdge, turnLanes = picked, plan, problems = bad, before, after,
                               undo = new { path = "/geist/adapters/traffic/lane-connections", node = Ids.Of(node), reset = true } };
            if (!verified) throw new ApiException(422, "Traffic's data does not show the planned turn lanes: " + string.Join("; ", bad), ctx.Result);
            yield return Driver.End();
        }

        /// <summary>Reset all of Traffic's lane connections at a node to the game's defaults (the tool's own quick action).</summary>
        public IEnumerator ResetNode(Entity node, JobContext ctx)
        {
            RequireActive();
            var before = CustomConnections(node);
            yield return OpenOnNode(node, ctx);
            s_ResetFrame = Time.frameCount + 1;
            yield return new WaitFrames(12);
            s_ResetFrame = -1;
            bool verified = !IsModified(node);
            ctx.Result = new { ok = verified, node = Ids.Of(node), before, after = CustomConnections(node) };
            if (!verified) throw new ApiException(422, $"node {Ids.Of(node)} still has custom lane connections after the reset", ctx.Result);
            yield return Driver.End();
        }

        void RequireActive()
        {
            if (!Probed) Probe();
            if (!Active) throw new ApiException(409, $"Traffic adapter is {Status.state}: {Status.reason}");
        }
    }

    public sealed class TrafficAdapterApi
    {
        static TrafficAdapter.Lane LaneArg(ApiRequest r, string k) => r.Has(k) ? r.Get<TrafficAdapter.Lane>(k) : null;

        [Api("GET /geist/adapters/traffic/node", "Traffic mod (adapter): custom lane connections Traffic stores at a node (read-only; empty = game defaults).", Args = "node (entity id)")]
        object Node(ApiRequest r)
        {
            var a = Adapters.Traffic;
            if (!a.Probed) a.Probe();
            if (!a.Readable) throw new ApiException(409, $"Traffic adapter is {a.Status.state}: {a.Status.reason}");
            var node = G.RequireEntity(r.Require("node"), "node");
            return new { node = Ids.Of(node), modified = TrafficAdapter.IsModified(node), custom = TrafficAdapter.CustomConnections(node) };
        }

        [Api("POST /geist/adapters/traffic/lane-connection", "Traffic mod (adapter): add or remove ONE lane connection at an intersection with Traffic's real Lane Connector tool (virtual mouse). Without from/to it opens the tool, lists the node's lane connectors (edge, lane, type, position) and the current custom connections, and changes nothing. The result carries 'undo' (the same call with the opposite mode). Only when the Traffic adapter is active.", Args = "node (entity id); from {edge, lane}, to {edge, lane} (lane = connector lane index from the list); mode add | remove | toggle (default toggle); dryRun (check what the tool would do, apply nothing)", Exclusive = true)]
        IEnumerator LaneConnection(ApiRequest r, JobContext ctx)
        {
            var node = G.RequireEntity(r.Require("node"), "node");
            string mode = r.Str("mode", "toggle");
            if (mode != "add" && mode != "remove" && mode != "toggle") throw new ApiException(400, "mode must be add, remove or toggle");
            yield return Adapters.Traffic.LaneConnection(node, LaneArg(r, "from"), LaneArg(r, "to"), mode, r.Bool("dryRun"), ctx);
        }

        [Api("POST /geist/adapters/traffic/lane-connections", "Traffic mod (adapter), workbench step: give a dominant turn its own lanes at a junction with Traffic's real Lane Connector tool: the `lanes` lanes of road `from` nearest to road `to` lead only into `to` (parallel, inner to inner). reset=true instead resets all custom lane connections at the node (the undo). Only when the Traffic adapter is active.", Args = "node (entity id); from, to (segment ids); lanes (default 1); reset (true = back to game defaults); dryRun (plan the clicks, apply nothing)", Exclusive = true)]
        IEnumerator LaneConnections(ApiRequest r, JobContext ctx)
        {
            var node = G.RequireEntity(r.Require("node"), "node");
            if (r.Bool("reset")) { yield return Adapters.Traffic.ResetNode(node, ctx); yield break; }
            yield return Adapters.Traffic.TurnLanes(node, r.Require("from"), r.Require("to"), r.Int("lanes", 1), r.Bool("dryRun"), ctx);
        }

        [Api("POST /geist/adapters/traffic/reset-node", "Traffic mod (adapter): reset all custom lane connections at an intersection to the game's defaults with the tool's own quick action (rollback).", Args = "node (entity id)", Exclusive = true)]
        IEnumerator ResetNode(ApiRequest r, JobContext ctx)
        {
            var node = G.RequireEntity(r.Require("node"), "node");
            yield return Adapters.Traffic.ResetNode(node, ctx);
        }
    }

    /// <summary>Reading ECS data of a type known only at runtime (foreign mods).</summary>
    static class Ecs
    {
        static readonly MethodInfo s_GetComp = typeof(EntityManager).GetMethods().First(m => m.Name == "GetComponentData" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(Entity));
        static readonly MethodInfo s_GetBuf = typeof(EntityManager).GetMethods().First(m => m.Name == "GetBuffer" && m.IsGenericMethodDefinition && m.GetParameters().Length == 2);

        public static object Component(Entity e, Type t) => s_GetComp.MakeGenericMethod(t).Invoke(G.EM, new object[] { e });

        public static List<object> Buffer(Entity e, Type t)
        {
            object buf = s_GetBuf.MakeGenericMethod(t).Invoke(G.EM, new object[] { e, true });
            var bt = buf.GetType();
            int n = (int)bt.GetProperty("Length").GetValue(buf);
            var item = bt.GetProperty("Item");
            var res = new List<object>(n);
            for (int i = 0; i < n; i++) res.Add(item.GetValue(buf, new object[] { i }));
            return res;
        }
    }
}
