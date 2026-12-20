using Colossal.Mathematics;
using Game.Common;
using Game.Input;
using Game.Tools;
using HarmonyLib;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Input
{
    /// <summary>
    /// While driving, replace the tool raycast input: a vertical ray onto the virtual cursor, never blocked by UI.
    /// Mirrors ToolRaycastSystem.OnUpdate (decompiled Tools/ToolRaycastSystem.cs:90-129).
    /// </summary>
    [HarmonyPatch(typeof(ToolRaycastSystem), "OnUpdate")]
    static class Patch_ToolRaycastOnUpdate
    {
        static RaycastSystem s_Raycast; static ToolSystem s_Tools;
        static bool Prefix(ToolRaycastSystem __instance)
        {
            if (!VirtualInput.Active) return true;
            var w = __instance.World;
            s_Raycast = s_Raycast ?? w.GetExistingSystemManaged<RaycastSystem>();
            s_Tools = s_Tools ?? w.GetExistingSystemManaged<ToolSystem>();
            s_Tools.activeTool?.InitializeRaycast();
            var f = __instance.raycastFlags & ~(RaycastFlags.UIDisable | RaycastFlags.FreeCameraDisable);
            f = s_Tools.fullUpdateRequired ? (f | RaycastFlags.ToolDisable) : (f & ~RaycastFlags.ToolDisable);
            __instance.raycastFlags = f;
            float3 t = VirtualInput.Target;
            var input = new RaycastInput
            {
                m_Line = new Line3.Segment(new float3(t.x, t.y + VirtualInput.RayTop, t.z), new float3(t.x, t.y - VirtualInput.RayBottom, t.z)),
                m_Offset = __instance.rayOffset, m_Owner = __instance.owner, m_TypeMask = __instance.typeMask, m_Flags = f,
                m_CollisionMask = __instance.collisionMask, m_NetLayerMask = __instance.netLayerMask, m_AreaTypeMask = __instance.areaTypeMask,
                m_RouteType = __instance.routeType, m_TransportType = __instance.transportType, m_IconLayerMask = __instance.iconLayerMask,
                m_UtilityTypeMask = __instance.utilityTypeMask,
            };
            s_Raycast.AddInput(__instance, input);
            return false;
        }
    }

    // ---- buttons: UIInputAction.State (tools call these through IProxyAction, so no inlining) ----------
    [HarmonyPatch(typeof(UIInputAction.State), nameof(UIInputAction.State.WasPressedThisFrame))]
    static class P1 { static bool Prefix(UIInputAction.State __instance, ref bool __result) => Btns.Pressed(__instance, __instance.shouldBeEnabled, ref __result); }
    [HarmonyPatch(typeof(UIInputAction.State), nameof(UIInputAction.State.WasReleasedThisFrame))]
    static class P2 { static bool Prefix(UIInputAction.State __instance, ref bool __result) => Btns.Released(__instance, __instance.shouldBeEnabled, ref __result); }
    [HarmonyPatch(typeof(UIInputAction.State), nameof(UIInputAction.State.IsPressed))]
    static class P3 { static bool Prefix(UIInputAction.State __instance, ref bool __result) => Btns.Held(__instance, __instance.shouldBeEnabled, ref __result); }
    [HarmonyPatch(typeof(UIInputAction.State), nameof(UIInputAction.State.IsInProgress))]
    static class P4 { static bool Prefix(UIInputAction.State __instance, ref bool __result) => Btns.Held(__instance, __instance.shouldBeEnabled, ref __result); }
    [HarmonyPatch(typeof(UIInputAction.State), nameof(UIInputAction.State.enabled), MethodType.Getter)]
    static class P5 { static void Postfix(UIInputAction.State __instance, ref bool __result) { if (VirtualInput.Active && VirtualInput.Classify(__instance) != null) __result = true; } }

    [HarmonyPatch(typeof(UIInputCombinedAction.State), nameof(UIInputCombinedAction.State.WasPressedThisFrame))]
    static class C1 { static bool Prefix(UIInputCombinedAction.State __instance, ref bool __result) => Btns.Pressed(__instance, __instance.shouldBeEnabled, ref __result); }
    [HarmonyPatch(typeof(UIInputCombinedAction.State), nameof(UIInputCombinedAction.State.WasReleasedThisFrame))]
    static class C2 { static bool Prefix(UIInputCombinedAction.State __instance, ref bool __result) => Btns.Released(__instance, __instance.shouldBeEnabled, ref __result); }
    [HarmonyPatch(typeof(UIInputCombinedAction.State), nameof(UIInputCombinedAction.State.IsPressed))]
    static class C3 { static bool Prefix(UIInputCombinedAction.State __instance, ref bool __result) => Btns.Held(__instance, __instance.shouldBeEnabled, ref __result); }
    [HarmonyPatch(typeof(UIInputCombinedAction.State), nameof(UIInputCombinedAction.State.enabled), MethodType.Getter)]
    static class C5 { static void Postfix(UIInputCombinedAction.State __instance, ref bool __result) { if (VirtualInput.Active && VirtualInput.Classify(__instance) != null) __result = true; } }

    static class Btns
    {
        // Prefix helpers: return false (skip original) when we answer for this action.
        public static bool Pressed(object a, bool enabled, ref bool r)
        { if (!VirtualInput.Active || !(VirtualInput.Classify(a) is Btn b)) return true; r = enabled && VirtualInput.WasPressed(b); return false; }
        public static bool Released(object a, bool enabled, ref bool r)
        { if (!VirtualInput.Active || !(VirtualInput.Classify(a) is Btn b)) return true; r = enabled && VirtualInput.WasReleased(b); return false; }
        public static bool Held(object a, bool enabled, ref bool r)
        { if (!VirtualInput.Active || !(VirtualInput.Classify(a) is Btn b)) return true; r = enabled && VirtualInput.IsHeld(b); return false; }
    }
}

namespace ClaudeCity.Input
{
    [HarmonyLib.HarmonyPatch(typeof(Game.Input.UIInputCombinedAction.State), nameof(Game.Input.UIInputCombinedAction.State.IsInProgress))]
    static class C4 { static bool Prefix(Game.Input.UIInputCombinedAction.State __instance, ref bool __result) => Btns.Held(__instance, __instance.shouldBeEnabled, ref __result); }

    /// <summary>Other systems (tooltips, object tool) should treat the world as hovered while we drive.</summary>
    [HarmonyLib.HarmonyPatch(typeof(Game.Input.InputManager), nameof(Game.Input.InputManager.controlOverWorld), HarmonyLib.MethodType.Getter)]
    static class Patch_ControlOverWorld { static void Postfix(ref bool __result) { if (VirtualInput.Active) __result = true; } }
}
