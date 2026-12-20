using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Query;
using Game.Prefabs;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    /// <summary>
    /// What a building needs from its location, from the game's own data, checked before /build/place moves the mouse
    /// (whoever chose the spot): groundwater for groundwater pumps (the game refuses below m_Max 500; graded by how full
    /// the ground is, the infoview's light to dark blue), water at the lot for surface pumps and sewage outlets (those
    /// need /build/shore-pump's bank road), wind for wind turbines, clean water for pumps, pollution for homes, and the
    /// slope across the lot. Below the threshold: refused with the reason and the best spot nearby; otherwise a grade.
    /// </summary>
    public static class SiteNeeds
    {
        public sealed class Verdict
        {
            public string need, grade, refuse, note;   // grade: none | poor | okay | perfect
            public double score;                        // 0..1
            public float3? alternative;                 // the best acceptable spot nearby (null = none found)
            public double altScore;
            public object Describe() => new { need, grade, score = Math.Round(score, 2), refuse, note, best = alternative == null ? null : new { x = Math.Round(alternative.Value.x), z = Math.Round(alternative.Value.z), score = Math.Round(altScore, 2) } };
        }

        // ponytail: grade thresholds are judgement calls on the game's 0..1 values; tune here
        const double GwRefuse = 0.1, GwOkay = 0.25, GwPerfect = 0.5, PollutedRefuse = 0.1, WindRefuse = 0.15, WindOkay = 0.4, WindPerfect = 0.7;

        static NativeArray<GroundWater> GwMap() { var m = G.Sys<GroundWaterSystem>().GetMap(true, out var d); d.Complete(); return m; }

        static string Grade(double s, double okay, double perfect) => s >= perfect ? "perfect" : s >= okay ? "okay" : "poor";

        public static bool Groundwater(Entity pe) => G.EM.HasComponent<WaterPumpingStationData>(pe) && (G.EM.GetComponentData<WaterPumpingStationData>(pe).m_Types & AllowedWaterTypes.Groundwater) != 0 || G.EM.HasComponent<GroundWaterPoweredData>(pe);
        public static bool NeedsShore(Entity pe) => G.EM.HasComponent<SewageOutletData>(pe) || G.EM.HasComponent<WaterPumpingStationData>(pe) && (G.EM.GetComponentData<WaterPumpingStationData>(pe).m_Types & AllowedWaterTypes.SurfaceWater) != 0 && !Groundwater(pe);

        /// <summary>Groundwater score at a point: 0 where the game would refuse (m_Max &lt;= 500) or the water is dirty, else how full.</summary>
        static double GwScore(NativeArray<GroundWater> map, float x, float z, out double polluted)
        {
            var g = GroundWaterSystem.GetGroundWater(new float3(x, 0, z), map);
            polluted = g.m_Amount > 0 ? g.m_Polluted / (double)g.m_Amount : 0;
            if (g.m_Max <= 500) return 0;
            return polluted > PollutedRefuse ? 0 : g.m_Amount / (double)g.m_Max;
        }

        /// <summary>The groundwater score of a whole lot (its weakest corner), as /build/place checks it.</summary>
        public static double GroundwaterLotScore(float x, float z, float lot, NativeArray<GroundWater>? map = null)
        {
            var m = map ?? GwMap();
            double s = GwScore(m, x, z, out _);
            foreach (var o in new[] { new float2(1, 1), new float2(-1, 1), new float2(1, -1), new float2(-1, -1) }) s = math.min(s, GwScore(m, x + o.x * lot / 2, z + o.y * lot / 2, out _));
            return s;
        }
        public const double GroundwaterGood = GwOkay;

        static double WindScore(Entity pe, float x, float z)
        {
            float max = G.EM.GetComponentData<WindPoweredData>(pe).m_MaximumWind;
            return max > 0 ? math.saturate(math.length(Query.Environment.Wind(x, z)) / max) : 1;
        }

        /// <summary>The best spot within 'radius' by 'score' that also has a free lot (site finder without the road rule).</summary>
        static (float3? p, double s) Best(float3 at, float radius, float lot, Func<float, float, double> score, double minimum)
        {
            var pts = new List<(float x, float z, double s)>();
            for (float dx = -radius; dx <= radius; dx += 32) for (float dz = -radius; dz <= radius; dz += 32)
                {
                    if (dx * dx + dz * dz > radius * radius) continue;
                    float x = at.x + dx, z = at.z + dz;
                    if (!Resources.IsOwned(x, z) || G.WaterDepth(x, z) > 0.1f) continue;
                    double s = score(x, z); if (s >= minimum) pts.Add((x, z, s));
                }
            foreach (var p in pts.OrderByDescending(p => p.s).ThenBy(p => math.distance(new float2(p.x, p.z), at.xz)).Take(12))
            {
                var site = SiteFinder.Find(new float2(p.x, p.z), lot, lot, 20, false, null, 1).FirstOrDefault();
                if (site != null && score(site.pos.x, site.pos.z) >= minimum) return (site.pos, score(site.pos.x, site.pos.z));
            }
            return (null, 0);
        }

        /// <summary>Null when the building has no location needs.</summary>
        public static Verdict Check(Entity pe, float3 at, float searchRadius = 600)
        {
            var em = G.EM;
            float lot = 16;
            if (em.HasComponent<BuildingData>(pe)) { var l = em.GetComponentData<BuildingData>(pe).m_LotSize; lot = math.max(l.x, l.y) * 8; }
            Verdict v = null;
            if (Groundwater(pe))
            {
                var map = GwMap();
                double s = GwScore(map, at.x, at.z, out var pol);
                // the whole lot: its weakest corner counts (a pump half on groundwater still fails)
                foreach (var o in new[] { new float2(1, 1), new float2(-1, 1), new float2(1, -1), new float2(-1, -1) }) s = math.min(s, GwScore(map, at.x + o.x * lot / 2, at.z + o.y * lot / 2, out _));
                v = new Verdict { need = "groundwater", score = s, grade = s <= 0 ? "none" : Grade(s, GwOkay, GwPerfect) };
                if (s < GwRefuse)
                {
                    v.refuse = s <= 0 && pol > PollutedRefuse ? $"the groundwater here is {pol:P0} polluted" : $"no usable groundwater under the lot here (fill {s:P0}; the game needs real groundwater, the infoview's dark blue)";
                    var b = Best(at, searchRadius, lot, (x, z) => { double m = GwScore(map, x, z, out _); foreach (var o in new[] { new float2(1, 1), new float2(-1, 1), new float2(1, -1), new float2(-1, -1) }) m = math.min(m, GwScore(map, x + o.x * lot / 2, z + o.y * lot / 2, out _)); return m; }, GwOkay);
                    v.alternative = b.p; v.altScore = b.s;
                }
            }
            else if (NeedsShore(pe))
            {
                bool wet = false;
                for (float dx = -lot; dx <= lot && !wet; dx += 8) for (float dz = -lot; dz <= lot && !wet; dz += 8) wet = G.WaterDepth(at.x + dx, at.z + dz) > 1f;
                v = new Verdict { need = "shore", score = wet ? 1 : 0, grade = wet ? "okay" : "none" };
                if (!wet)
                {
                    v.refuse = "no water at the lot: a shore plant needs the water's edge and a bank road - use POST /build/shore-pump {x,z,prefab}";
                    var sp = WorldApi.ShorePoints(at.xz, math.min(searchRadius, 600), 8f).FirstOrDefault(p => Resources.IsOwned(p.p.x, p.p.y));
                    if (sp.p.x != 0 || sp.p.y != 0) { v.alternative = G.Ground(sp.p.x, sp.p.y); v.altScore = 1; }
                }
            }
            else if (em.HasComponent<WindPoweredData>(pe))
            {
                double s = WindScore(pe, at.x, at.z);
                v = new Verdict { need = "wind", score = s, grade = Grade(s, WindOkay, WindPerfect) };
                if (s < WindRefuse)
                {
                    v.refuse = $"hardly any wind here ({s:P0} of the turbine's rated wind)";
                    var b = Best(at, searchRadius, lot, (x, z) => WindScore(pe, x, z), WindOkay); v.alternative = b.p; v.altScore = b.s;
                }
            }
            else if (em.HasComponent<BuildingPropertyData>(pe) && em.GetComponentData<BuildingPropertyData>(pe).m_ResidentialProperties > 0)
            {
                var (air, ground, noise) = Query.Environment.Pollution(at.x, at.z);
                double s = 1 - math.saturate(math.max(air, math.max(ground, noise)) / 2000f);   // ponytail: the game's pollution values rarely pass ~2000 where homes suffer
                v = new Verdict { need = "clean air and quiet", score = s, grade = Grade(s, 0.5, 0.8) };
                if (s < 0.5) v.note = $"homes here get pollution/noise (air {air}, ground {ground}, noise {noise})";
            }
            // the slope across the lot, for anything with a lot (the place flow levels ground itself, so this only warns)
            if (em.HasComponent<BuildingData>(pe))
            {
                float h0 = G.Ground(at.x, at.z).y, dmax = 0;
                foreach (var o in new[] { new float2(1, 1), new float2(-1, 1), new float2(1, -1), new float2(-1, -1) }) dmax = math.max(dmax, math.abs(G.Ground(at.x + o.x * lot / 2, at.z + o.y * lot / 2).y - h0));
                if (dmax > math.max(4f, lot * 0.15f)) { v = v ?? new Verdict { need = "flat ground", score = 1, grade = "okay" }; v.note = (v.note == null ? "" : v.note + "; ") + $"the lot slopes {dmax:0.0} m (the ground will be levelled)"; }
            }
            return v;
        }
    }
}
