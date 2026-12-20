using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    /// <summary>Read-only access for the Stadtgeist workbench to the doctor's smoothed traffic and route check.
    /// Changes nothing in the doctor's own behaviour.</summary>
    public static partial class TrafficDoctor
    {
        /// <summary>Smoothed vehicles per hour and speed / limit of a segment (null = not sampled yet).</summary>
        public static (float vph, float speedRatio, float veh)? GeistSeg(Entity e) =>
            s_Seg.TryGetValue(e, out var m) ? ((float)Flow(m), SpeedRatio(m), m.veh) : ((float, float, float)?)null;

        /// <summary>Cars turning left, right, going straight inside a junction right now (smoothed).</summary>
        public static float3 GeistTurns(Entity node) => s_NodeTurns.TryGetValue(node, out var t) ? t : float3.zero;

        /// <summary>The doctor's check for a planned new road: own land, water, protected buildings, highways. Null = buildable.</summary>
        public static string GeistRouteProblem(List<float3> route, float width) => RouteProblem(route, width, null);

        /// <summary>Ensure at least one city-wide sample exists (cheap, ~0.1 s).</summary>
        public static void GeistSampleIfEmpty() { if (s_Seg.Count == 0) Sample(); }
    }
}
