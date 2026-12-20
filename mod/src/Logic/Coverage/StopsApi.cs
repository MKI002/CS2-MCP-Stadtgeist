using System.Linq;
using ClaudeCity.Core;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Query
{
    /// <summary>Every stop / station variant a player can pick, with what makes them differ, and a pick for a spot's density.</summary>
    public sealed class StopsApi
    {
        [Api("GET /transit/stops", "Stop and station options for a transport type, like the Transportation menu: road-side stops (sign / shelter / shelter + bike rack...) and station buildings, with cost, comfort (waiting comfort), loading factor, boarding time, access distance (how far people walk to it), lock state. With x,z it also measures local density (households and shops within 300 m), recommends a variant and lists stops already placed nearby.",
            Args = "type (Bus|Tram|Taxi|Train|Subway|Ship|Airplane..., default Bus); x,z (optional); theme EU|NA (optional filter)")]
        object Stops(ApiRequest r)
        {
            G.RequireCity();
            var em = G.EM;
            string type = r.Str("type", "Bus");
            string theme = r.Str("theme");
            var opts = G.AllPrefabs()
                .Where(x => em.HasComponent<TransportStopData>(x.entity) && em.GetComponentData<TransportStopData>(x.entity).m_TransportType.ToString().Equals(type, System.StringComparison.OrdinalIgnoreCase) && em.GetComponentData<TransportStopData>(x.entity).m_PassengerTransport)
                .Where(x => em.HasComponent<UIObjectData>(x.entity))   // only what the build menu offers (no placeholders, outside connections)
                .Where(x => theme == null || !x.name.StartsWith(theme == "EU" ? "NA_" : "EU_"))
                .Select(x =>
                {
                    var d = em.GetComponentData<TransportStopData>(x.entity);
                    bool building = em.HasComponent<BuildingData>(x.entity);
                    bool extension = em.HasComponent<BuildingExtensionData>(x.entity) || em.HasComponent<ServiceUpgradeData>(x.entity);
                    int cost = em.HasComponent<PlaceableObjectData>(x.entity) ? (int)em.GetComponentData<PlaceableObjectData>(x.entity).m_ConstructionCost : 0;
                    bool locked = G.IsLocked(x.entity);
                    return new
                    {
                        prefab = x.name, kind = building ? "station" : extension ? "station-upgrade" : "road-side stop",
                        locked, unlock = locked ? ProgressionApi.WhyLocked(x.entity) : null, cost,
                        comfort = math.round(d.m_ComfortFactor * 100) / 100, loading = math.round(d.m_LoadingFactor * 100) / 100,
                        boardingTime = math.round(d.m_BoardingTime * 10) / 10, accessDistance = (int)d.m_AccessDistance,
                    };
                })
                .Where(x => x.kind != "station-upgrade")
                .Concat(G.AllPrefabs()
                    // ponytail: stations carry no transport type of their own; matched by name (BusStation01, TrainStation02...)
                    .Where(x => em.HasComponent<TransportStationData>(x.entity) && em.HasComponent<BuildingData>(x.entity) && !em.HasComponent<ServiceUpgradeData>(x.entity) && em.HasComponent<UIObjectData>(x.entity) && x.name.StartsWith(type + "Station", System.StringComparison.OrdinalIgnoreCase))
                    .Select(x =>
                    {
                        var d = em.GetComponentData<TransportStationData>(x.entity);
                        bool locked = G.IsLocked(x.entity);
                        int cost = em.HasComponent<PlaceableObjectData>(x.entity) ? (int)em.GetComponentData<PlaceableObjectData>(x.entity).m_ConstructionCost : 0;
                        return new { prefab = x.name, kind = "station", locked, unlock = locked ? ProgressionApi.WhyLocked(x.entity) : null, cost, comfort = math.round(d.m_ComfortFactor * 100) / 100, loading = math.round(d.m_LoadingFactor * 100) / 100, boardingTime = 0f, accessDistance = 0 };
                    }))
                .OrderBy(x => x.kind).ThenBy(x => x.cost).ToList();
            if (!r.Has("x")) return new { type, options = opts };

            var c = new float2(r.Float("x"), r.Float("z"));
            int households = 0, shops = 0;
            var near = Scan.Objects(c, 300);
            foreach (var e in near)
            {
                var pf = G.PrefabOf(e);
                if (em.HasComponent<BuildingPropertyData>(pf)) households += em.GetComponentData<BuildingPropertyData>(pf).m_ResidentialProperties;
                if (em.HasComponent<Game.Buildings.CommercialProperty>(e) || em.HasComponent<Game.Buildings.OfficeProperty>(e)) shops++;
            }
            string density = households + shops * 10 > 1500 ? "high" : households + shops * 10 > 400 ? "medium" : "low";
            var stopsHere = opts.Where(o => o.kind == "road-side stop" && !o.locked).ToList();
            // more waiting comfort for busy places; the cheapest sign where few people wait
            var pick = density == "low" ? stopsHere.OrderBy(o => o.cost).FirstOrDefault() : stopsHere.OrderByDescending(o => o.comfort).ThenBy(o => o.cost).FirstOrDefault();
            var station = opts.FirstOrDefault(o => o.kind == "station" && !o.locked);
            var placed = near.Where(e => em.HasComponent<Game.Routes.TransportStop>(e) && em.HasComponent<TransportStopData>(G.PrefabOf(e)) && em.GetComponentData<TransportStopData>(G.PrefabOf(e)).m_TransportType.ToString().Equals(type, System.StringComparison.OrdinalIgnoreCase))
                .Select(e => { var p = Actions.Positions.Of(e); return new { id = Ids.Of(e), prefab = G.NameOfPrefabOf(e), x = (int)p.x, z = (int)p.z, distance = (int)math.distance(p.xz, c) }; })
                .OrderBy(x => x.distance).Take(20).ToList();
            return new
            {
                type, density, households, shops, recommended = pick?.prefab,
                why = density == "low" ? "few people wait here: the cheapest stop is enough" : $"{density} density: the stop with the most waiting comfort keeps riders happy" + (density == "high" && station != null ? $"; for a hub consider the station {station.prefab}" : ""),
                options = opts, stopsNearby = placed,
            };
        }
    }
}
