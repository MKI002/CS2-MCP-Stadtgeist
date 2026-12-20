using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Query;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Coverage
{
    /// <summary>When does the city need more than buses and cars? Population, congestion, outside connections and what's unlocked decide.</summary>
    public sealed class TransitPlanner
    {
        static List<Entity> Query(params ComponentType[] all)
        {
            var q = G.EM.CreateEntityQuery(all.Concat(new[] { ComponentType.Exclude<Game.Common.Deleted>(), ComponentType.Exclude<Game.Tools.Temp>() }).ToArray());
            using (var a = q.ToEntityArray(Allocator.Temp)) return a.ToList();
        }

        /// <summary>Most congested big roads (flow speed well below free flow), longest first: where a tram or a metro above/below pays off.</summary>
        public static List<(Entity seg, float congestion, float length)> Corridors(int take = 12)
        {
            var em = G.EM;
            return Query(ComponentType.ReadOnly<Game.Net.Road>(), ComponentType.ReadOnly<Game.Net.Edge>(), ComponentType.ReadOnly<Game.Net.Curve>())
                .Where(e => { var g = em.HasComponent<NetGeometryData>(G.PrefabOf(e)) ? em.GetComponentData<NetGeometryData>(G.PrefabOf(e)).m_DefaultWidth : 0; return g >= 20 && !(G.NameOfPrefabOf(e) ?? "").Contains("Highway"); })
                .Select(e => (e, cong: 1 - math.csum(Game.Net.NetUtils.GetTrafficFlowSpeed(em.GetComponentData<Game.Net.Road>(e))) / 4f, len: em.GetComponentData<Game.Net.Curve>(e).m_Length))
                .Where(x => x.cong > 0.25f).OrderByDescending(x => x.cong * x.len).Take(take).ToList();
        }

        [Api("GET /plan/transit", "Which transport modes the city should add now (beyond buses and cars): for every mode (taxi, tram, subway, passenger/cargo train, ship/ferry, airplane) whether it's unlocked (and what unlocks it), what exists (depots, stations, lines, riders), the triggers (population, congested corridors, outside rail/ship/air connections, industry) and concrete next steps. Tram tracks go onto existing roads with POST /build/net/replace prefab='Double Tram Track' on the corridor segments (check with GET /net/lanes).")]
        object Plan(ApiRequest r)
        {
            G.RequireCity();
            var em = G.EM;
            int pop = (int)G.Sys<Game.Simulation.CityStatisticsSystem>().GetStatisticValueLong(Game.City.StatisticType.Population);
            var lines = Query(ComponentType.ReadOnly<Game.Routes.TransportLine>(), ComponentType.ReadOnly<Game.Routes.Route>())
                .Select(e => TransportUIUtilsLine(e)).ToList();
            var depots = Query(ComponentType.ReadOnly<Game.Buildings.TransportDepot>()).Select(e => em.GetComponentData<TransportDepotData>(G.PrefabOf(e)).m_TransportType).ToList();
            var outside = Query(ComponentType.ReadOnly<Game.Objects.OutsideConnection>()).Select(e => em.HasComponent<OutsideConnectionData>(G.PrefabOf(e)) ? em.GetComponentData<OutsideConnectionData>(G.PrefabOf(e)).m_Type : OutsideConnectionTransferType.None).ToList();
            bool rail = outside.Any(t => (t & OutsideConnectionTransferType.Train) != 0), sea = outside.Any(t => (t & OutsideConnectionTransferType.Ship) != 0), air = outside.Any(t => (t & OutsideConnectionTransferType.Air) != 0);
            int industry = Query(ComponentType.ReadOnly<Game.Buildings.IndustrialProperty>()).Count;
            var corridors = Corridors();

            object Mode(TransportType t, string line, string depot, bool want, string reason, params string[] steps)
            {
                var lp = G.FindPrefab<PrefabBase>(line, false); var dp = depot == null ? null : G.FindPrefab<PrefabBase>(depot, false);
                bool lineLocked = lp != null && G.IsLocked(G.EntityOf(lp)), depotLocked = dp != null && G.IsLocked(G.EntityOf(dp));
                var mine = lines.Where(l => l.type == t).ToList();
                return new
                {
                    mode = t.ToString(), recommended = want, reason, depotPrefab = depot, depotLocked, depotUnlock = depotLocked ? ProgressionApi.WhyLocked(G.EntityOf(dp)) : null,
                    linePrefab = line, lineLocked, lineUnlock = lineLocked ? ProgressionApi.WhyLocked(G.EntityOf(lp)) : null,
                    depots = depots.Count(d => d == t), lines = mine.Count, vehicles = mine.Sum(l => l.vehicles), riders = mine.Sum(l => l.onBoard), nextSteps = want ? steps : new string[0],
                };
            }

            var corr = corridors.Select(c => new { segment = Ids.Of(c.seg), prefab = G.NameOfPrefabOf(c.seg), congestionPct = (int)(c.congestion * 100), at = new { x = (int)Actions.Positions.Of(c.seg).x, z = (int)Actions.Positions.Of(c.seg).z } }).ToList();
            var modes = new List<object>
            {
                Mode(TransportType.Taxi, "Taxi Line", "TaxiDepot01", pop > 15000 && !depots.Contains(TransportType.Taxi), $"population {pop.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)}: taxis take short car trips off the roads", "place TaxiDepot01 near the centre (/build/place)", "taxi stands come with it; no line needed"),
                Mode(TransportType.Tram, "Tram Line", "TramDepot01", pop > 25000 && corridors.Count >= 2, $"population {pop.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)}, {corridors.Count} congested big-road corridors", "place TramDepot01 facing one of the corridor roads", "add tracks: POST /build/net/replace {prefab:'Double Tram Track', segments:[corridor ids]} and check GET /net/lanes", "place EU/NA_TramStop01 on both kerbs (GET /transit/stops?type=Tram)", "POST /transit/line {prefab:'Tram Line', stops:[...]}"),
                Mode(TransportType.Subway, "Subway Line", "SubwayDepot01", pop > 60000, $"population {pop.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)}: metro moves the most people without taking road space", "place SubwayDepot01, then stations (SubwayStation*) at the busiest spots", "connect them with 'Subway Track' at elevation -10 (tunnel) via /build/net", "POST /transit/line {prefab:'Subway Line', stops:[station stop ids]}"),
                Mode(TransportType.Train, "Passenger Train Line", "TrainDepot01", rail && pop > 40000, rail ? "an outside rail connection exists: trains bring tourists and commuters" : "no outside rail connection on the map", "build a TrainStation* next to the outside rail line and link it with 'Double Train Track' (/build/net; elevation for bridges)", "POST /transit/line {prefab:'Passenger Train Line', stops:[...]} (outside connection counts as a stop)"),
                Mode(TransportType.Train, "Cargo Train Route", "CargoTrainTerminal01", rail && industry > 60, $"{industry} industrial buildings and an outside rail connection: cargo by rail takes trucks off the roads", "place CargoTrainTerminal01 between the industry and the rail line, connect with 'Double Train Track'"),
                Mode(TransportType.Ship, "Passenger Ship Line", "Harbor01", sea && pop > 30000, sea ? "an outside sea connection exists" : "no outside ship connection", "place a harbor on the shore (/world/water shore points)", "connect cargo/passenger ship lines"),
                Mode(TransportType.Airplane, "Passenger Airplane Line", "Airport01", air && pop > 80000, air ? $"population {pop.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} and an outside air connection" : "no outside air connection", "place an airport on flat land far from homes (noise), downwind (world_wind)"),
            };
            return new { population = pop, outsideConnections = new { rail, sea, air }, congestedCorridors = corr, modes };
        }

        static (TransportType type, int vehicles, int onBoard) TransportUIUtilsLine(Entity e)
        {
            var d = Game.UI.InGame.TransportUIUtils.BuildTransportLine(e, G.EM, G.Prefabs);
            return (d.type, d.vehicles, d.cargo);
        }

        /// <summary>For the audit: modes the city should have by now but doesn't.</summary>
        public static List<Dictionary<string, object>> AuditFindings()
        {
            var res = new List<Dictionary<string, object>>();
            var plan = Newtonsoft.Json.Linq.JObject.FromObject(new TransitPlanner().Plan(new ApiRequest("GET", "/plan/transit", "", "{}")));
            foreach (var m in plan["modes"])
                if ((bool)m["recommended"] && (int)m["lines"] == 0 && (int)m["depots"] == 0)
                    res.Add(new Dictionary<string, object> { ["key"] = "transit-missing:" + m["mode"] + ":" + m["linePrefab"], ["text"] = $"the city should add {m["linePrefab"]}: {m["reason"]} (GET /plan/transit)", ["count"] = 1 });
            return res;
        }
    }
}
