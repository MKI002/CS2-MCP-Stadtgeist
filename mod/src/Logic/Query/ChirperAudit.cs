using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Game.Simulation;
using Game.Triggers;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Query
{
    /// <summary>
    /// Chirper as a sensor: recent complaints grouped by topic and place become audit findings ("chirper:traffic" ...)
    /// with where they come from and what fixes them. The autopilot acts on the ones the mod can fix by itself.
    /// </summary>
    public static class ChirperAudit
    {
        public sealed class Topic { public string key, service, fix; public string[] words; }

        // first match wins; service = ServicePlanner kind the autopilot can expand
        static readonly Topic[] s_Topics =
        {
            new Topic { key = "cycling", words = new[] { "Bike", "Bicycle", "Cycl" }, fix = "bike lanes on busy local roads (POST /build/net/replace to a bike-lane variant) or bike paths, bike parking near shops" },
            new Topic { key = "traffic", words = new[] { "Traffic", "Bottleneck", "Accident", "Parking", "Bike Lane", "Road" }, fix = "traffic loop: POST /traffic/fix at the spot (controls, capacity, bypass)" },
            new Topic { key = "noise", words = new[] { "Noise" }, fix = "keep noisy industry/highways/airports away from homes: trees, sound barriers, a park in between, or rezone the edge" },
            new Topic { key = "pollution", words = new[] { "Pollution", "Smog", "Dirty" }, fix = "polluters downwind and away from homes (world_wind), filters/policies, trees; check water intake vs sewage outlet" },
            new Topic { key = "garbage", words = new[] { "Garbage", "Trash", "Waste" }, service = "garbage", fix = "more garbage trucks/landfill capacity nearby (POST /build/service/expand service=garbage)" },
            new Topic { key = "health", words = new[] { "Healthcare", "Hospital", "Sick", "Health", "Clinic" }, service = "healthcare", fix = "clinic/hospital capacity near the complaints (POST /build/service/expand service=healthcare)" },
            new Topic { key = "deathcare", words = new[] { "Death", "Cemetery", "Hearse", "Funeral" }, service = "deathcare", fix = "cemetery/crematorium capacity (POST /build/service/expand service=deathcare)" },
            new Topic { key = "crime", words = new[] { "Crime", "Police", "Robbery", "Theft" }, service = "police", fix = "police coverage near the complaints (POST /build/service/expand service=police)" },
            new Topic { key = "fire", words = new[] { "Fire" }, service = "fire", fix = "fire station coverage (POST /build/service/expand service=fire)" },
            new Topic { key = "post", words = new[] { "Mail", "Post" }, service = "post", fix = "post office / sorting capacity (POST /build/service/expand service=post)" },
            new Topic { key = "education", words = new[] { "Education", "School", "Student" }, fix = "school capacity: GET /plan/service/review, expand the outgrown level" },
            new Topic { key = "electricity", words = new[] { "Electricity", "Power", "Blackout" }, fix = "more own power generation / batteries (imports are expensive), check the grid reaches everyone" },
            new Topic { key = "water", words = new[] { "Water", "Sewage" }, fix = "more pumping / sewage capacity, check pipes reach every road" },
            new Topic { key = "housing", words = new[] { "Housing", "Homeless", "Small Home", "Rent" }, fix = "zone more residential where demand is (zone_road), mixed densities" },
            new Topic { key = "jobs", words = new[] { "Unemploy", "Job", "Worker" }, fix = "balance jobs and education: zone/grow employers for the missing education level, or more schools" },
            new Topic { key = "taxes", words = new[] { "Tax" }, fix = "lower the complained-about tax rate (GET /economy/taxes)" },
            new Topic { key = "leisure", words = new[] { "Leisure", "Park", "Bored" }, fix = "parks and leisure near homes (plan_effect for the best spot)" },
            new Topic { key = "transit", words = new[] { "Transit", "Bus", "Train", "Tram", "Taxi", "Subway", "Metro" }, fix = "transit lines/stops where people complain, more vehicles on busy lines" },
            new Topic { key = "telecom", words = new[] { "Internet", "Telecom", "Network" }, fix = "telecom coverage" },
            new Topic { key = "tourism", words = new[] { "Tourism", "Tourist", "Hotel" }, fix = "attractions, hotels, signature buildings, transit to them" },
        };
        static readonly string[] s_Bad = { "Negative", "Unreliable", "Shortage", "Bottleneck", "Accident", "Lack", "Bad", "Poor", "Expensive", "High", "Down", "InDemand", "Homeless", "Small Home", "Sick", "Crime", "Too", "Import", "Missing", "No ", "Not ", "Full", "Jam", "Dirty", "Blackout" };
        static readonly string[] s_Good = { "Positive", "Good", "LevelUp", "Rate Up", "BrandRented", "Weather", "Temperature", "Welcome", "Reliable Healthcare", "Reliable Internet" };

        public static Topic TopicOf(string prefab)
        {
            if (string.IsNullOrEmpty(prefab)) return null;
            if (s_Good.Any(w => prefab.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0) && !prefab.Contains("Unreliable")) return null;
            if (!s_Bad.Any(w => prefab.IndexOf(w, StringComparison.Ordinal) >= 0)) return null;
            return s_Topics.FirstOrDefault(t => t.words.Any(w => prefab.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0));
        }

        /// <summary>Where a chirp is about: a linked building/road, else the sender's home.</summary>
        static float2? Where(Entity chirp)
        {
            var em = G.EM;
            if (!em.HasBuffer<ChirpEntity>(chirp)) return null;
            float2? home = null;
            foreach (var l in em.GetBuffer<ChirpEntity>(chirp, true))
            {
                var e = l.m_Entity; if (!G.Alive(e)) continue;
                if (em.HasComponent<Game.Citizens.HouseholdMember>(e))
                {
                    var hh = em.GetComponentData<Game.Citizens.HouseholdMember>(e).m_Household;
                    if (home == null && G.Alive(hh) && em.HasComponent<Game.Buildings.PropertyRenter>(hh))
                    {
                        var b = em.GetComponentData<Game.Buildings.PropertyRenter>(hh).m_Property;
                        if (G.Alive(b)) home = Actions.Positions.Of(b).xz;
                    }
                    continue;
                }
                var p = Actions.Positions.Of(e).xz;
                if (math.any(p != 0)) return p;
            }
            return home;
        }

        /// <summary>Complaints in the last 'days' in-game days, per topic, with their places (null = city-wide).</summary>
        public static Dictionary<Topic, List<float2?>> Complaints(float days = 2f)
        {
            var em = G.EM; var res = new Dictionary<Topic, List<float2?>>();
            uint now = G.Sys<SimulationSystem>().frameIndex, window = (uint)(days * 262144f);
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<Chirp>(), ComponentType.ReadOnly<Game.Prefabs.PrefabRef>(), ComponentType.Exclude<Game.Common.Deleted>(), ComponentType.Exclude<Game.Tools.Temp>());
            using (var a = q.ToEntityArray(Allocator.Temp))
                foreach (var e in a)
                {
                    var c = em.GetComponentData<Chirp>(e);
                    if (now - c.m_CreationFrame > window) continue;
                    var t = TopicOf(G.NameOfPrefabOf(e)); if (t == null) continue;
                    if (!res.TryGetValue(t, out var l)) res[t] = l = new List<float2?>();
                    l.Add(Where(e));
                }
            return res;
        }

        /// <summary>Busiest complaint places of a topic (400 m cells, at least 2 chirps each).</summary>
        public static List<(float2 p, int n)> Spots(List<float2?> places) =>
            places.Where(p => p.HasValue).GroupBy(p => (int2)math.floor(p.Value / 400f)).Where(g => g.Count() >= 2).OrderByDescending(g => g.Count())
                .Select(g => (new float2(g.Average(p => p.Value.x), g.Average(p => p.Value.y)), g.Count())).ToList();

        public static List<(float2 p, int n)> Spots(string topic, float days = 2f) =>
            Complaints(days).Where(kv => kv.Key.key == topic).SelectMany(kv => Spots(kv.Value)).ToList();

        public static List<Dictionary<string, object>> AuditFindings()
        {
            var res = new List<Dictionary<string, object>>();
            foreach (var kv in Complaints().Where(k => k.Value.Count >= 3).OrderByDescending(k => k.Value.Count))
            {
                var spots = Spots(kv.Value);
                res.Add(new Dictionary<string, object>
                {
                    ["key"] = "chirper:" + kv.Key.key,
                    ["text"] = $"{kv.Value.Count} chirps complain about {kv.Key.key} in the last 2 days" + (spots.Count > 0 ? $", most around ({spots[0].p.x:0},{spots[0].p.y:0})" : " (city-wide)") + ". Fix: " + kv.Key.fix,
                    ["count"] = kv.Value.Count,
                    ["where"] = spots.Take(5).Select(s => new { x = Math.Round(s.p.x), z = Math.Round(s.p.y), chirps = s.n }).ToList(),
                    ["service"] = kv.Key.service,
                });
            }
            return res;
        }
    }
}
