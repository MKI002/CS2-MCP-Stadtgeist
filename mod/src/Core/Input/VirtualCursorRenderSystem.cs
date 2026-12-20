using System.Collections.Generic;
using Colossal.Mathematics;
using Game;
using Game.Rendering;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Scripting;

namespace ClaudeCity.Input
{
    /// <summary>
    /// Draws Claude's "virtual mouse" in the world (a pulsing coral ring) plus optional plan guides
    /// (dashed lines/rings showing what is about to be built), so viewers can follow along.
    /// </summary>
    public sealed partial class VirtualCursorRenderSystem : GameSystemBase
    {
        OverlayRenderSystem m_Overlay;
        public static readonly Color Coral = new Color(0.851f, 0.467f, 0.341f, 1f);
        public static readonly List<(Line3.Segment line, Color color, float until)> Guides = new List<(Line3.Segment, Color, float)>();
        public static readonly List<(float3 pos, float diameter, Color color, float until)> Rings = new List<(float3, float, Color, float)>();

        public static void AddGuide(float3 a, float3 b, float seconds = 6f, Color? c = null)
        { Guides.Add((new Line3.Segment(a, b), c ?? new Color(1f, 0.85f, 0.3f, 0.9f), UnityEngine.Time.realtimeSinceStartup + seconds)); }
        public static void AddRing(float3 p, float diameter, float seconds = 6f, Color? c = null)
        { Rings.Add((p, diameter, c ?? new Color(1f, 0.85f, 0.3f, 0.9f), UnityEngine.Time.realtimeSinceStartup + seconds)); }
        public static void ClearGuides() { Guides.Clear(); Rings.Clear(); }

        [Preserve]
        protected override void OnCreate() { base.OnCreate(); m_Overlay = World.GetOrCreateSystemManaged<OverlayRenderSystem>(); }

        [Preserve]
        protected override void OnUpdate()
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            Guides.RemoveAll(g => g.until < now);
            Rings.RemoveAll(g => g.until < now);
            bool cursor = VirtualInput.Active && VirtualInput.CursorVisible;
            if (!Core.Player.ShowCursor) return;   // the player turned the cursor and guide lines off
            if (!cursor && Guides.Count == 0 && Rings.Count == 0) return;
            var buffer = m_Overlay.GetBuffer(out JobHandle deps);
            deps.Complete();
            foreach (var g in Guides)
                buffer.DrawDashedLine(g.color, g.color, 0f, OverlayRenderSystem.StyleFlags.Projected, g.line, 3f, 8f, 5f);
            foreach (var r in Rings)
                buffer.DrawCircle(r.color, new Color(r.color.r, r.color.g, r.color.b, 0.12f), 2f, OverlayRenderSystem.StyleFlags.Projected, new float2(0, 1), r.pos, r.diameter);
            if (cursor)
            {
                float pulse = 0.5f + 0.5f * math.sin(now * 6f);
                float3 p = VirtualInput.Target;
                float d = 10f + 4f * pulse;
                var held = VirtualInput.AnyHeld;
                buffer.DrawCircle(Coral, new Color(Coral.r, Coral.g, Coral.b, held ? 0.55f : 0.2f), 1.5f, OverlayRenderSystem.StyleFlags.Projected, new float2(0, 1), p, d);
                buffer.DrawCircle(Color.white, new Color(1, 1, 1, 0.9f), 0f, OverlayRenderSystem.StyleFlags.Projected, new float2(0, 1), p, 2.5f);
            }
            m_Overlay.AddBufferWriter(default(JobHandle));
        }
    }
}
