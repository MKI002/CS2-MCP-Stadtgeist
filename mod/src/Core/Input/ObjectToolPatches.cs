using System;
using System.Reflection;
using Game.Tools;
using HarmonyLib;
using Unity.Jobs;
using Unity.Mathematics;

namespace ClaudeCity.Input
{
    /// <summary>Lets us set the Object Tool's placement angle directly (the game only exposes 45° steps / mouse dragging).</summary>
    [HarmonyPatch(typeof(ObjectToolSystem), "OnUpdate", new[] { typeof(JobHandle) })]
    public static class Patch_ObjectToolRotation
    {
        public static float? PendingYawDeg;   // set by actions; re-applied every frame while set
        static FieldInfo s_Field; static PropertyInfo s_Value; static FieldInfo s_Rot, s_Aligned;

        internal static void Prefix(ObjectToolSystem __instance, JobHandle inputDeps)
        {
            if (!PendingYawDeg.HasValue || !VirtualInput.Active) return;
            try
            {
                inputDeps.Complete();
                if (s_Field == null)
                {
                    s_Field = AccessTools.Field(typeof(ObjectToolSystem), "m_Rotation");
                    s_Value = s_Field.FieldType.GetProperty("Value");
                    var rt = AccessTools.Inner(typeof(ObjectToolSystem), "Rotation");
                    s_Rot = rt.GetField("m_Rotation"); s_Aligned = rt.GetField("m_IsAligned");
                }
                object nref = s_Field.GetValue(__instance);
                object r = s_Value.GetValue(nref);
                s_Rot.SetValue(r, quaternion.RotateY(math.radians(PendingYawDeg.Value)));
                s_Aligned.SetValue(r, false);
                s_Value.SetValue(nref, r);
            }
            catch (Exception e) { Mod.Log.Warn("rotation patch: " + e.Message); PendingYawDeg = null; }
        }
    }
}
