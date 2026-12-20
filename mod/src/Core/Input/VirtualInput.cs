using System;
using System.Collections.Generic;
using Game.Input;
using Game.Tools;
using HarmonyLib;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace ClaudeCity.Input
{
    public enum Btn { Apply = 0, Secondary = 1, Cancel = 2 }

    /// <summary>
    /// Claude's "virtual mouse". While Active, the active tool raycasts straight down onto <see cref="Target"/>
    /// and sees our button events instead of the real mouse buttons (the player's real clicks are ignored by the
    /// tool so they can't interfere). Button events are scheduled for a specific frame because the tool reads
    /// them during ToolUpdate, which runs before our dispatcher in the frame.
    /// </summary>
    public static class VirtualInput
    {
        public static bool Active { get; private set; }
        public static float3 Target;
        public static bool CursorVisible = true;
        public static float RayTop = 1500f, RayBottom = 1500f;
        public static int LastMoveFrame;

        static readonly int[] s_PressFrame = { int.MinValue, int.MinValue, int.MinValue };
        static readonly int[] s_ReleaseFrame = { int.MinValue, int.MinValue, int.MinValue };
        static readonly bool[] s_Held = new bool[3];

        public static void Activate() { Active = true; }
        public static void Deactivate() { ReleaseAll(); Active = false; }

        public static void MoveTo(float3 p) { if (!p.Equals(Target)) LastMoveFrame = Time.frameCount; Target = p; }

        static int Next => Time.frameCount + 1;
        /// <summary>Press and release within one frame (a quick click).</summary>
        public static void Click(Btn b) { int i = (int)b; s_PressFrame[i] = Next; s_ReleaseFrame[i] = Next; s_Held[i] = false; }
        /// <summary>Hold the button down (drags). Tools see "pressed" on the next frame.</summary>
        public static void Down(Btn b) { int i = (int)b; s_PressFrame[i] = Next; s_Held[i] = true; }
        public static void Up(Btn b) { int i = (int)b; if (!s_Held[i]) return; s_Held[i] = false; s_ReleaseFrame[i] = Next; }
        public static void ReleaseAll() { for (int i = 0; i < 3; i++) Up((Btn)i); }

        public static bool WasPressed(Btn b) => s_PressFrame[(int)b] == Time.frameCount;
        public static bool WasReleased(Btn b) => s_ReleaseFrame[(int)b] == Time.frameCount;
        public static bool IsHeld(Btn b) => s_Held[(int)b] || WasPressed(b);
        public static bool AnyHeld => s_Held[0] || s_Held[1] || s_Held[2];

        // ---- which tool action is which button ---------------------------------------------------
        static readonly AccessTools.FieldRef<ToolBaseSystem, IProxyAction> s_Apply = AccessTools.FieldRefAccess<ToolBaseSystem, IProxyAction>("m_ApplyAction");
        static readonly AccessTools.FieldRef<ToolBaseSystem, IProxyAction> s_Secondary = AccessTools.FieldRefAccess<ToolBaseSystem, IProxyAction>("m_SecondaryApplyAction");
        static readonly AccessTools.FieldRef<ToolBaseSystem, IProxyAction> s_Cancel = AccessTools.FieldRefAccess<ToolBaseSystem, IProxyAction>("m_CancelAction");
        static ToolSystem s_ToolSystem;
        static ToolSystem Tools => s_ToolSystem ?? (s_ToolSystem = World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<ToolSystem>());

        public static IProxyAction ApplyActionOf(ToolBaseSystem t) => t == null ? null : s_Apply(t);
        public static IProxyAction SecondaryActionOf(ToolBaseSystem t) => t == null ? null : s_Secondary(t);
        public static IProxyAction CancelActionOf(ToolBaseSystem t) => t == null ? null : s_Cancel(t);

        /// <summary>Which virtual button (if any) this action object currently means for the active tool.</summary>
        public static Btn? Classify(object action)
        {
            var tool = Tools?.activeTool;
            if (tool == null || action == null) return null;
            if (ReferenceEquals(action, s_Apply(tool))) return Btn.Apply;
            if (ReferenceEquals(action, s_Secondary(tool))) return Btn.Secondary;
            if (ReferenceEquals(action, s_Cancel(tool))) return Btn.Cancel;
            return null;
        }

        /// <summary>Would the active tool accept an apply click right now (the game's own gate)?</summary>
        public static bool ApplyAllowed => ApplyActionOf(Tools?.activeTool)?.shouldBeEnabled ?? false;
        public static bool SecondaryAllowed => SecondaryActionOf(Tools?.activeTool)?.shouldBeEnabled ?? false;
        public static bool CancelAllowed => CancelActionOf(Tools?.activeTool)?.shouldBeEnabled ?? false;
    }
}
