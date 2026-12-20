using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Colossal.Entities;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Query;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Geist.Senses
{
    /// <summary>
    /// Traffic per segment over the day. Two sources: the game's own memory per road (Road.m_TrafficFlow*: smoothed
    /// speed and volume for 4 day buckets centred on 0, 6, 12, 18 h, kept in the save) and an own hourly count of
    /// the cars on every segment (latest value per game hour, lost on hot reload).
    /// </summary>
    public static class Flow
    {
        static World s_World; static EntityQuery s_Cars;
        static readonly Dictionary<Entity, (short[] veh, short[] stop)> s_Hourly = new Dictionary<Entity, (short[], short[])>();
        static readonly HashSet<int> s_SampledHours = new HashSet<int>();
        static int s_LastHour = -1;

        /// <summary>Once per game hour: cars per segment (city-wide, one pass over all cars).</summary>
        public static void Tick()
        {
            int h = SenseUtil.GameHour();
            if (h == s_LastHour) return;
            s_LastHour = h;
            var em = G.EM;
            if (s_World != G.World)
            {
                s_World = G.World; s_Hourly.Clear(); s_SampledHours.Clear();
                s_Cars = em.CreateEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<Game.Vehicles.Car>(), ComponentType.ReadOnly<Game.Vehicles.CarCurrentLane>() },
                    None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Game.Vehicles.CarTrailer>(), ComponentType.ReadOnly<Game.Vehicles.ParkedCar>() },
                });
            }
            long t0 = Perf.Now();
            foreach (var kv in s_Hourly) { kv.Value.veh[h] = 0; kv.Value.stop[h] = 0; }
            using (var es = s_Cars.ToEntityArray(Allocator.Temp))
            using (var ls = s_Cars.ToComponentDataArray<Game.Vehicles.CarCurrentLane>(Allocator.Temp))
                for (int i = 0; i < es.Length; i++)
                {
                    var lane = ls[i].m_Lane;
                    if (lane == Entity.Null || !em.TryGetComponent<Owner>(lane, out var o) || !em.HasComponent<Edge>(o.m_Owner)) continue;
                    if (!s_Hourly.TryGetValue(o.m_Owner, out var row)) s_Hourly[o.m_Owner] = row = (new short[24], new short[24]);
                    row.veh[h]++;
                    if (!em.TryGetComponent<Game.Objects.Moving>(es[i], out var mv) || math.lengthsq(mv.m_Velocity) < 1f) row.stop[h]++;
                }
            s_SampledHours.Add(h);
            Perf.Add("geist.flow.hourly", t0);
        }

        public static FlowSenses Read(List<Entity> edges, int limit)
        {
            var em = G.EM; int hour = SenseUtil.GameHour();
            var res = new FlowSenses { gameTime = SenseUtil.GameTime(), hourNow = hour, comparableHours = SenseMath.ComparableHours(hour), sampledHours = s_SampledHours.Count };
            var rows = new List<(SegmentFlow f, float vol)>();
            foreach (var e in edges)
            {
                if (!em.TryGetComponent<Road>(e, out var rd) || !em.TryGetComponent<Curve>(e, out var cv)) continue;
                var speed = NetUtils.GetTrafficFlowSpeed(rd);
                var vol = (rd.m_TrafficFlowDistance0 + rd.m_TrafficFlowDistance1) * 2.6666667f;   // as the game's city average
                var sf = new SegmentFlow
                {
                    id = Ids.Of(e), road = G.NameOfPrefabOf(e), at = SenseUtil.Geo(MathUtils.Position(cv.m_Bezier, 0.5f).xz), length = (float)Math.Round(cv.m_Length, 1),
                    buckets = Enumerable.Range(0, 4).Select(i => new FlowBucket { hour = i * 6, speed = (float)Math.Round(speed[i], 3), volume = (float)Math.Round(vol[i], 2) }).ToList(),
                };
                if (s_Hourly.TryGetValue(e, out var row))
                {
                    sf.hourlyVehicles = Enumerable.Range(0, 24).Select(i => s_SampledHours.Contains(i) ? (int?)row.veh[i] : null).ToList();
                    sf.hourlyStopped = Enumerable.Range(0, 24).Select(i => s_SampledHours.Contains(i) ? (int?)row.stop[i] : null).ToList();
                }
                rows.Add((sf, math.csum(vol)));
            }
            res.segments = rows.OrderByDescending(x => x.vol).Take(limit).Select(x => x.f).ToList();
            return res;
        }
    }

    /// <summary>Land value, noise, air and ground pollution, groundwater pollution at a point or over an area (the game's cell maps).</summary>
    public static class Fields
    {
        static float LandValue(NativeArray<LandValueCell> map, float2 p)
        {
            int i = LandValueSystem.GetCellIndex(new float3(p.x, 0, p.y));
            return i >= 0 && i < map.Length ? map[i].m_LandValue : 0;
        }

        public static FieldSenses Read(float2 c, float radius)
        {
            var lvMap = G.Sys<LandValueSystem>().GetMap(true, out var dep); dep.Complete();
            var names = new[] { "landValue", "noise", "air", "ground", "groundwater" };
            var vals = names.ToDictionary(n => n, n => new List<(float v, float2 p)>());
            float step = radius <= 0 ? 1 : math.max(56f, radius / 12f);
            float half = math.max(0, radius);
            for (float dx = -half; dx <= half + 0.01f; dx += step)
                for (float dz = -half; dz <= half + 0.01f; dz += step)
                {
                    if (radius > 0 && dx * dx + dz * dz > radius * radius) continue;
                    var p = c + new float2(dx, dz);
                    var (air, ground, noise) = ClaudeCity.Query.Environment.Pollution(p.x, p.y);
                    vals["landValue"].Add((LandValue(lvMap, p), p));
                    vals["noise"].Add((noise, p)); vals["air"].Add((air, p)); vals["ground"].Add((ground, p));
                    vals["groundwater"].Add((ClaudeCity.Query.Environment.Groundwater(p.x, p.y).polluted, p));
                    if (radius <= 0) break;
                }
            var res = new FieldSenses { where = new Area { center = SenseUtil.Geo(c), radius = radius } };
            try { res.where.district = new PlaceIndex().DistrictAt(c); } catch { }
            foreach (var n in names)
            {
                var l = vals[n]; if (l.Count == 0) continue;
                var sorted = l.Select(x => x.v).OrderBy(x => x).ToList();
                var worst = n == "landValue" ? l.OrderBy(x => x.v).First() : l.OrderByDescending(x => x.v).First();
                res.fields[n] = new FieldStat
                {
                    value = (float)Math.Round(sorted.Average(), 3), max = (float)Math.Round(sorted[sorted.Count - 1], 3),
                    p90 = (float)Math.Round(sorted[(int)Math.Min(sorted.Count - 1, sorted.Count * 0.9)], 3), worstAt = SenseUtil.Geo(worst.p), samples = l.Count,
                };
            }
            return res;
        }
    }
}
