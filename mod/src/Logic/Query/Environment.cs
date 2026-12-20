using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Game.Simulation;
using Game.Zones;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Query
{
    /// <summary>Wind and pollution: where smoke drifts, so industry goes downwind of homes.</summary>
    public static class Environment
    {
        static NativeArray<Wind> s_Wind; static NativeArray<AirPollution> s_Air; static NativeArray<GroundPollution> s_Ground; static NativeArray<NoisePollution> s_Noise; static NativeArray<GroundWater> s_Gw;
        static int s_Frame = -1;
        static void Load()
        {
            int f = UnityEngine.Time.frameCount; if (f == s_Frame) return;
            s_Wind = G.Sys<WindSystem>().GetMap(true, out var d1); d1.Complete();
            s_Air = G.Sys<AirPollutionSystem>().GetMap(true, out var d2); d2.Complete();
            s_Ground = G.Sys<GroundPollutionSystem>().GetMap(true, out var d3); d3.Complete();
            s_Noise = G.Sys<NoisePollutionSystem>().GetMap(true, out var d4); d4.Complete();
            s_Gw = G.Sys<GroundWaterSystem>().GetMap(true, out var d5); d5.Complete();
            s_Frame = f;
        }
        /// <summary>Wind vector (x,z) at a point: the direction the air moves TO, length = strength.</summary>
        public static float2 Wind(float x, float z) { Load(); return s_Wind.IsCreated && s_Wind.Length > 0 ? WindSystem.GetWind(new float3(x, 0, z), s_Wind).m_Wind : float2.zero; }
        public static float2 AverageWind(float2 c, float r)
        {
            float2 sum = 0; int n = 0;
            for (float dx = -r; dx <= r; dx += math.max(64f, r / 4)) for (float dz = -r; dz <= r; dz += math.max(64f, r / 4)) { sum += Wind(c.x + dx, c.y + dz); n++; }
            return n > 0 ? sum / n : float2.zero;
        }
        public static (int air, int ground, int noise) Pollution(float x, float z)
        {
            Load(); var p = new float3(x, 0, z);
            return (s_Air.IsCreated ? AirPollutionSystem.GetPollution(p, s_Air).m_Pollution : 0,
                    s_Ground.IsCreated ? GroundPollutionSystem.GetPollution(p, s_Ground).m_Pollution : 0,
                    s_Noise.IsCreated ? NoisePollutionSystem.GetPollution(p, s_Noise).m_Pollution : 0);
        }
        /// <summary>Groundwater at a point: how full (0..1) and how much of it is polluted (0..1; pumps get dirty above ~0.1).</summary>
        public static (float level, float polluted) Groundwater(float x, float z)
        {
            Load();
            if (!s_Gw.IsCreated) return (0, 0);
            var g = GroundWaterSystem.GetGroundWater(new float3(x, 0, z), s_Gw);
            return (g.m_Max > 0 ? (float)g.m_Amount / g.m_Max : 0, g.m_Amount > 0 ? (float)g.m_Polluted / g.m_Amount : 0);
        }

        /// <summary>A spot a groundwater pump can use without pumping dirty water now or soon: enough water, clean, no ground pollution around.</summary>
        public static bool CleanGroundwater(float x, float z, out string why)
        {
            var (lv, pol) = Groundwater(x, z); why = null;
            if (lv < 0.3f) { why = $"little groundwater ({lv:P0})"; return false; }
            if (pol > 0.03f) { why = $"groundwater {pol:P0} polluted"; return false; }
            for (float dx = -150; dx <= 150; dx += 75) for (float dz = -150; dz <= 150; dz += 75)
                if (Pollution(x + dx, z + dz).ground > 0) { why = "ground pollution within 150 m (it seeps into the groundwater)"; return false; }
            return true;
        }

        public static string Compass(float2 v)
        {
            if (math.lengthsq(v) < 1e-6f) return "calm";
            float a = math.degrees(math.atan2(v.x, v.y)); if (a < 0) a += 360;   // 0 = +z (north), 90 = +x (east)
            string[] n = { "north", "north-east", "east", "south-east", "south", "south-west", "west", "north-west" };
            return n[(int)math.round(a / 45f) % 8];
        }

        /// <summary>Cells of a zone family within a cone downwind (or upwind) of a point.</summary>
        public static int ZonedCellsInPlume(float2 from, float2 windDir, float reach, Func<string, bool> zoneMatch)
        {
            var em = G.EM; var zs = G.Sys<Game.Prefabs.ZoneSystem>(); int count = 0;
            float2 dir = math.normalizesafe(windDir); if (math.lengthsq(dir) < 0.5f) return 0;
            foreach (var b in Scan.ZoneBlocks(from + dir * reach / 2, reach / 2 + 50))
            {
                if (!em.HasBuffer<Cell>(b)) continue;
                var cells = em.GetBuffer<Cell>(b, true); var blk = em.GetComponentData<Block>(b);
                for (int i = 0; i < cells.Length; i++)
                {
                    var cell = cells[i]; if (cell.m_Zone.m_Index == 0) continue;
                    var pos = ZoneUtils.GetCellPosition(blk, i).xz - from;
                    float along = math.dot(pos, dir); if (along < 20 || along > reach) continue;
                    float side = math.abs(pos.x * dir.y - pos.y * dir.x);
                    if (side > along * 0.45f + 40) continue;   // ~25 deg cone + lot width
                    var zn = G.PrefabName(zs.GetPrefab(cell.m_Zone)) ?? "";
                    if (zoneMatch(zn)) count++;
                }
            }
            return count;
        }
        public static bool IsResidential(string z) => z.IndexOf("Residential", StringComparison.OrdinalIgnoreCase) >= 0;
        public static bool IsIndustrial(string z) => z.IndexOf("Industrial", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public sealed class EnvironmentApi
    {
        [Api("GET /world/wind", "Prevailing wind (where smoke drifts) and air/ground/noise pollution around a point. Industry belongs DOWNWIND of homes; this also reports homes currently in the smoke plume of industry.",
            Args = "x,z; radius (default 600)")]
        object Wind(ApiRequest r)
        {
            G.RequireCity();
            float2 c = new float2(r.RequireFloat("x"), r.RequireFloat("z"));
            float rad = math.clamp(r.Float("radius", 600), 50, 3000);
            var w = Environment.AverageWind(c, rad);
            var here = Environment.Pollution(c.x, c.y);
            float2 dir = math.normalizesafe(w);
            return new
            {
                wind = new { x = Math.Round(w.x, 2), z = Math.Round(w.y, 2) }, strength = Math.Round(math.length(w), 2),
                blowsTowards = Environment.Compass(w), comesFrom = Environment.Compass(-w),
                advice = math.lengthsq(w) < 1e-4f ? "almost no wind: keep a 300 m buffer between industry and homes"
                       : $"put industry {Environment.Compass(w)} (downwind) of homes; homes {Environment.Compass(-w)} (upwind) of industry",
                pollutionHere = new { air = here.air, ground = here.ground, noise = here.noise },
                industryDownwindPointForHomesHere = new { x = Math.Round(c.x + dir.x * 500, 0), z = Math.Round(c.y + dir.y * 500, 0) },
            };
        }
    }
}
