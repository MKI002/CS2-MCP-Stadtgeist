using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Colossal.Entities;
using ClaudeCity.Geist.Contracts;
using Colossal.Mathematics;
using Game.Common;
using Game.Tools;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Geist.Senses
{
    /// <summary>Shared bits of the senses: game clock, where an entity is, what kind of vehicle it is, which place a point belongs to.</summary>
    public static class SenseUtil
    {
        public const float FramesPerGameMinute = TimeSystem.kTicksPerDay / 1440f;   // 182
        public static uint Frame => G.Sys<SimulationSystem>().frameIndex;
        public static float Minutes(uint frames) => frames / FramesPerGameMinute;
        public static string GameTime() { try { return G.Sys<TimeSystem>().GetCurrentDateTime().ToString("yyyy-MM-dd HH:mm"); } catch { return null; } }
        public static int GameHour() { try { return G.Sys<TimeSystem>().GetCurrentDateTime().Hour; } catch { return 0; } }

        public static GeoPoint Geo(float2 p) => new GeoPoint((float)Math.Round(p.x, 1), (float)Math.Round(p.y, 1));

        /// <summary>World position (xz) of anything: objects/vehicles/creatures (Transform), lanes and edges (curve middle or
        /// 'delta' along it), nodes, citizens (their current building), via the owner chain as a last resort.</summary>
        public static bool TryPos(Entity e, out float2 p, float delta = 0.5f)
        {
            var em = G.EM; p = default;
            for (int hop = 0; hop < 4 && e != Entity.Null && em.Exists(e); hop++)
            {
                if (em.TryGetComponent<Game.Objects.Transform>(e, out var t)) { p = t.m_Position.xz; return true; }
                if (em.TryGetComponent<Game.Net.Curve>(e, out var c)) { p = MathUtils.Position(c.m_Bezier, math.saturate(delta)).xz; return true; }
                if (em.TryGetComponent<Game.Net.Node>(e, out var n)) { p = n.m_Position.xz; return true; }
                if (em.TryGetComponent<Game.Citizens.CurrentBuilding>(e, out var cb)) { e = cb.m_CurrentBuilding; continue; }
                if (em.TryGetComponent<Game.Citizens.HouseholdMember>(e, out var hm)) { e = hm.m_Household; continue; }
                if (em.TryGetComponent<Game.Buildings.PropertyRenter>(e, out var pr)) { e = pr.m_Property; continue; }
                if (em.TryGetComponent<Owner>(e, out var o)) { e = o.m_Owner; continue; }
                return false;
            }
            return false;
        }

        /// <summary>True when e or one of its owners is an outside connection (lanes of the map-edge connection, the connection object itself).</summary>
        public static bool IsOutside(Entity e)
        {
            var em = G.EM;
            for (int hop = 0; hop < 4 && e != Entity.Null && em.Exists(e); hop++)
            {
                if (em.HasComponent<Game.Objects.OutsideConnection>(e)) return true;
                if (!em.TryGetComponent<Owner>(e, out var o)) return false;
                e = o.m_Owner;
            }
            return false;
        }

        /// <summary>The service a vehicle works for, or null for private / goods / transit traffic.</summary>
        public static string ServiceOf(Entity v)
        {
            var em = G.EM;
            if (em.HasComponent<Game.Vehicles.GarbageTruck>(v)) return "garbage";
            if (em.HasComponent<Game.Vehicles.Hearse>(v)) return "deathcare";
            if (em.HasComponent<Game.Vehicles.Ambulance>(v)) return "healthcare";
            if (em.HasComponent<Game.Vehicles.FireEngine>(v)) return "fire";
            if (em.HasComponent<Game.Vehicles.PoliceCar>(v) || em.HasComponent<Game.Vehicles.PrisonerTransport>(v)) return "police";
            if (em.HasComponent<Game.Vehicles.PostVan>(v)) return "post";
            if (em.HasComponent<Game.Vehicles.MaintenanceVehicle>(v)) return "maintenance";
            if (em.HasComponent<Game.Vehicles.EvacuatingTransport>(v)) return "evacuation";
            return null;
        }

        /// <summary>car | taxi | truck | transit | service.&lt;service&gt; | other</summary>
        public static string KindOf(Entity v)
        {
            var em = G.EM;
            var s = ServiceOf(v); if (s != null) return "service." + s;
            if (em.HasComponent<Game.Vehicles.PersonalCar>(v)) return "car";
            if (em.HasComponent<Game.Vehicles.Taxi>(v)) return "taxi";
            if (em.HasComponent<Game.Vehicles.DeliveryTruck>(v) || em.HasComponent<Game.Vehicles.CargoTransport>(v)) return "truck";
            if (em.HasComponent<Game.Vehicles.PublicTransport>(v) || em.HasComponent<Game.Vehicles.PassengerTransport>(v)) return "transit";
            return "other";
        }

        public static void Inc(Dictionary<string, int> d, string k, int n = 1) => d[k] = d.TryGetValue(k, out var v) ? v + n : n;
    }

    /// <summary>Maps points to places: the district they lie in, else a 1 km grid cell. Build one per request (district polygons are cached in it).</summary>
    public sealed class PlaceIndex
    {
        public const float Cell = 1000f, MapEdge = 7168f - 300f;   // playable map is 14336 m wide
        readonly List<(string name, (float x, float z)[] poly, Bounds2 box)> m_Districts = new List<(string, (float x, float z)[], Bounds2)>();

        public PlaceIndex()
        {
            var em = G.EM; var names = G.Sys<Game.UI.NameSystem>();
            var q = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Game.Areas.District>(), ComponentType.ReadOnly<Game.Areas.Node>() }, None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() } });
            using (var es = q.ToEntityArray(Allocator.Temp))
                foreach (var d in es)
                {
                    var nodes = em.GetBuffer<Game.Areas.Node>(d, true);
                    if (nodes.Length < 3) continue;
                    var poly = new (float x, float z)[nodes.Length];
                    float2 mn = float.MaxValue, mx = float.MinValue;
                    for (int i = 0; i < nodes.Length; i++) { var np = nodes[i].m_Position.xz; poly[i] = (np.x, np.y); mn = math.min(mn, np); mx = math.max(mx, np); }
                    string name; try { name = names.GetRenderedLabelName(d); } catch { name = Ids.Of(d); }
                    m_Districts.Add((name, poly, new Bounds2(mn, mx)));
                }
        }

        public string DistrictAt(float2 p)
        {
            foreach (var d in m_Districts)
                if (p.x >= d.box.min.x && p.x <= d.box.max.x && p.y >= d.box.min.y && p.y <= d.box.max.y && SenseMath.Inside(d.poly, p.x, p.y)) return d.name;
            return null;
        }

        /// <summary>Place key + label for a point; outside = the trip end is an outside connection.</summary>
        public (string key, string label, string kind) Of(float2 p, bool outside)
        {
            int2 c = (int2)math.floor(p / Cell);
            outside |= math.cmax(math.abs(p)) > MapEdge;   // trip ends out at the map border come from / go to a neighbour city
            if (outside) return ($"outside:{c.x}:{c.y}", $"outside connection near ({c.x * Cell + Cell / 2:0}, {c.y * Cell + Cell / 2:0})", "outside");
            var d = DistrictAt(p);
            if (d != null) return ("district:" + d, d, "district");
            return ($"cell:{c.x}:{c.y}", $"1 km cell around ({c.x * Cell + Cell / 2:0}, {c.y * Cell + Cell / 2:0})", "cell");
        }
    }

    /// <summary>Counts trip ends per place and remembers their mean position.</summary>
    public sealed class PlaceTally
    {
        sealed class Acc { public string label, kind; public float2 sum; public int n; public Dictionary<string, int> kinds = new Dictionary<string, int>(); }
        readonly Dictionary<string, Acc> m = new Dictionary<string, Acc>();
        public int Total;
        public void Add((string key, string label, string kind) place, float2 p, string kind = null)
        {
            if (!m.TryGetValue(place.key, out var a)) m[place.key] = a = new Acc { label = place.label, kind = place.kind };
            a.sum += p; a.n++; Total++;
            if (kind != null) SenseUtil.Inc(a.kinds, kind);
        }
        public Place PlaceOf(string key) { var a = m[key]; return new Place { key = key, label = a.label, kind = a.kind, at = SenseUtil.Geo(a.sum / a.n) }; }
        public List<PlaceCount> Top(int n, bool withKinds = false) => m.OrderByDescending(kv => kv.Value.n).Take(n).Select(kv => new PlaceCount
        {
            place = PlaceOf(kv.Key), count = kv.Value.n, share = Total > 0 ? (float)Math.Round((double)kv.Value.n / Total, 3) : 0,
            byKind = withKinds ? kv.Value.kinds : null,
        }).ToList();
    }
}
