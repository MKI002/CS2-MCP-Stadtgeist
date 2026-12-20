using ClaudeCity.Core;
using HarmonyLib;
using Unity.Mathematics;

namespace ClaudeCity.Director
{
    /// <summary>
    /// The build menu / tool options panel covers the lower part of the screen, and work placed at the screen
    /// centre often ends up right above or under it. The working camera therefore aims a bit behind the work point
    /// (towards the camera), so whatever is being built sits in the upper middle of the screen, clear of the panel.
    /// Patches the Core director's follow target and the cursor nudge (both take the work point), Logic-side so it hot-reloads.
    /// </summary>
    public static class ClearOfToolPanel
    {
        const string HarmonyId = "claudecity.logic.camera.panel";
        /// <summary>Pivot offset towards the camera as a share of the follow zoom (0 = old behaviour).</summary>
        public static float Share = 0.12f;
        static float s_Zoom = 600f;

        public static void Install()
        {
            var h = new Harmony(HarmonyId);
            h.UnpatchAll(HarmonyId);   // drop the hook of the previously loaded logic assembly
            h.Patch(AccessTools.Method(typeof(DirectorSystem), nameof(DirectorSystem.SetFollowTarget)), prefix: new HarmonyMethod(typeof(ClearOfToolPanel), nameof(FollowPrefix)));
            h.Patch(AccessTools.Method(typeof(DirectorSystem), nameof(DirectorSystem.NudgeFollow)), prefix: new HarmonyMethod(typeof(ClearOfToolPanel), nameof(NudgePrefix)));
        }

        static void FollowPrefix(ref float3 center, ref float radius, float? yaw)
        {
            try
            {
                radius *= 1.1f;                                            // a little more room around the work
                s_Zoom = math.clamp(radius * 2.4f + 60f, 80f, 6000f);      // same formula as the director
                center = Shift(center, yaw);
            }
            catch { }
        }

        static void NudgePrefix(ref float3 center) { try { center = Shift(center, null); } catch { } }

        static float3 Shift(float3 p, float? yaw)
        {
            float y = yaw ?? (G.Sys<Game.Rendering.CameraUpdateSystem>()?.gamePlayController?.angle.x ?? 0f);
            float r = math.radians(y);
            var forward = new float3(math.sin(r), 0, math.cos(r));   // yaw = atan2(dx, dz), see DirectorSystem.LookAngles
            return p - forward * (Share * s_Zoom);
        }
    }
}
