using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Colossal.Entities;
using ClaudeCity.Geist.Contracts;
using Game.Common;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Geist.Senses
{
    /// <summary>
    /// City services as a dispatcher sees them: every open service request (the game creates one per building / citizen
    /// that needs a truck, hearse, ambulance, fire engine, police car or post van; it disappears once served) is tracked
    /// from appearance to disappearance, which gives the backlog and the response time. Service vehicles standing in a
    /// queue (stopped behind something, not working at a stop) are followed with how long they have stood.
    /// </summary>
    public static class ServiceSense
    {
        public static readonly string[] Services = { "garbage", "deathcare", "healthcare", "fire", "police", "post" };
        const uint TickFrames = 256;   // ~1.4 game minutes
        const int KeepDone = 3000;
        const float WindowMinutes = 360;   // response time = mean over the last 6 game hours

        static World s_World;
        static EntityQuery s_Garbage, s_Health, s_Fire, s_Police, s_Post, s_Vehicles;
        static readonly Dictionary<Entity, (string svc, uint first)> s_Open = new Dictionary<Entity, (string, uint)>();
        static readonly List<(string svc, uint end, float minutes)> s_Done = new List<(string, uint, float)>();
        static readonly Dictionary<Entity, uint> s_StoppedSince = new Dictionary<Entity, uint>();
        static List<(Entity v, string svc, float2 at, Entity lane, string blocker, uint since, Entity target)> s_Stuck = new List<(Entity, string, float2, Entity, string, uint, Entity)>();
        static uint s_NextTick, s_TrackSince;
        static int s_ActiveVehicles; static readonly Dictionary<string, int> s_ActiveBySvc = new Dictionary<string, int>();

        static void Queries()
        {
            if (s_World == G.World) return;
            s_World = G.World; var em = G.EM;
            EntityQuery Q(params ComponentType[] all) => em.CreateEntityQuery(new EntityQueryDesc { All = all, None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() } });
            s_Garbage = Q(ComponentType.ReadOnly<GarbageCollectionRequest>(), ComponentType.ReadOnly<ServiceRequest>());
            s_Health = Q(ComponentType.ReadOnly<HealthcareRequest>(), ComponentType.ReadOnly<ServiceRequest>());
            s_Fire = Q(ComponentType.ReadOnly<FireRescueRequest>(), ComponentType.ReadOnly<ServiceRequest>());
            s_Police = Q(ComponentType.ReadOnly<PoliceEmergencyRequest>(), ComponentType.ReadOnly<ServiceRequest>());
            s_Post = Q(ComponentType.ReadOnly<PostVanRequest>(), ComponentType.ReadOnly<ServiceRequest>());
            s_Vehicles = em.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Vehicles.Car>(), ComponentType.ReadOnly<Game.Objects.Transform>() },
                Any = new[] { ComponentType.ReadOnly<Game.Vehicles.GarbageTruck>(), ComponentType.ReadOnly<Game.Vehicles.Hearse>(), ComponentType.ReadOnly<Game.Vehicles.Ambulance>(), ComponentType.ReadOnly<Game.Vehicles.FireEngine>(),
                              ComponentType.ReadOnly<Game.Vehicles.PoliceCar>(), ComponentType.ReadOnly<Game.Vehicles.PrisonerTransport>(), ComponentType.ReadOnly<Game.Vehicles.PostVan>(), ComponentType.ReadOnly<Game.Vehicles.MaintenanceVehicle>(), ComponentType.ReadOnly<Game.Vehicles.PublicTransport>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Game.Vehicles.ParkedCar>() },
            });
            s_Open.Clear(); s_Done.Clear(); s_StoppedSince.Clear(); s_Stuck.Clear(); s_TrackSince = 0;
        }

        /// <summary>Open requests right now: entity, service, whether it was made by a facility looking for work (skipped).</summary>
        static IEnumerable<(Entity e, string svc)> OpenRequests()
        {
            var em = G.EM;
            IEnumerable<(Entity, string)> Of(EntityQuery q, Func<Entity, string> svc)
            {
                using (var es = q.ToEntityArray(Allocator.Temp))
                using (var sr = q.ToComponentDataArray<ServiceRequest>(Allocator.Temp))
                    for (int i = 0; i < es.Length; i++)
                        if ((sr[i].m_Flags & ServiceRequestFlags.Reversed) == 0) { var s = svc(es[i]); if (s != null) yield return (es[i], s); }
            }
            foreach (var x in Of(s_Garbage, e => "garbage")) yield return x;
            foreach (var x in Of(s_Health, e => em.GetComponentData<HealthcareRequest>(e).m_Type == HealthcareRequestType.Hearse ? "deathcare" : "healthcare")) yield return x;
            foreach (var x in Of(s_Fire, e => "fire")) yield return x;
            foreach (var x in Of(s_Police, e => (em.GetComponentData<PoliceEmergencyRequest>(e).m_Purpose & Game.Prefabs.PolicePurpose.Emergency) != 0 ? "police" : null)) yield return x;
            foreach (var x in Of(s_Post, e => "post")) yield return x;
        }

        /// <summary>Called every frame by the senses sampler; does work every ~1.4 game minutes.</summary>
        public static void Tick()
        {
            Queries();
            uint f = SenseUtil.Frame;
            if (f < s_NextTick && s_NextTick - f <= TickFrames) return;   // (also re-arms when the frame counter jumped back on load)
            s_NextTick = f + TickFrames;
            var em = G.EM;

            // requests: appear -> open, gone -> done (response time known only for ones we saw appear)
            bool first = s_TrackSince == 0;
            if (first) s_TrackSince = f;
            var now = new HashSet<Entity>();
            foreach (var (e, svc) in OpenRequests())
            {
                now.Add(e);
                if (!s_Open.ContainsKey(e)) s_Open[e] = (svc, first ? 0u : f);
            }
            foreach (var e in s_Open.Keys.Where(k => !now.Contains(k)).ToList())
            {
                var o = s_Open[e]; s_Open.Remove(e);
                if (o.first != 0) s_Done.Add((o.svc, f, SenseUtil.Minutes(f - o.first)));
            }
            if (s_Done.Count > KeepDone) s_Done.RemoveRange(0, s_Done.Count - KeepDone);

            // service vehicles: stopped behind something (queue / red light / jam), not working at a stop
            var stuck = new List<(Entity, string, float2, Entity, string, uint, Entity)>();
            s_ActiveBySvc.Clear(); s_ActiveVehicles = 0;
            using (var vs = s_Vehicles.ToEntityArray(Allocator.Temp))
                foreach (var v in vs)
                {
                    var svc = SenseUtil.ServiceOf(v) ?? (em.HasComponent<Game.Vehicles.PublicTransport>(v) ? "transit" : null);
                    if (svc == null) continue;
                    s_ActiveVehicles++; SenseUtil.Inc(s_ActiveBySvc, svc);
                    float speed = em.TryGetComponent<Game.Objects.Moving>(v, out var mv) ? math.length(mv.m_Velocity) : 0;
                    var bl = em.TryGetComponent<Game.Vehicles.Blocker>(v, out var b) ? b.m_Type : Game.Vehicles.BlockerType.None;
                    if (speed >= 1f || bl == Game.Vehicles.BlockerType.None || bl == Game.Vehicles.BlockerType.Spawn) { s_StoppedSince.Remove(v); continue; }
                    if (!s_StoppedSince.TryGetValue(v, out var since)) s_StoppedSince[v] = since = f;
                    var lane = em.TryGetComponent<Game.Vehicles.CarCurrentLane>(v, out var cl) ? cl.m_Lane : Entity.Null;
                    var tgt = em.TryGetComponent<Target>(v, out var t) ? t.m_Target : Entity.Null;
                    stuck.Add((v, svc, em.GetComponentData<Game.Objects.Transform>(v).m_Position.xz, lane, bl.ToString(), since, tgt));
                }
            foreach (var v in s_StoppedSince.Keys.Where(k => !em.Exists(k)).ToList()) s_StoppedSince.Remove(v);
            s_Stuck = stuck;
        }

        static StuckVehicle Describe((Entity v, string svc, float2 at, Entity lane, string blocker, uint since, Entity target) s)
        {
            var em = G.EM;
            Entity seg = s.lane != Entity.Null && em.Exists(s.lane) && em.TryGetComponent<Owner>(s.lane, out var o) ? o.m_Owner : Entity.Null;
            return new StuckVehicle
            {
                id = Ids.Of(s.v), kind = em.Exists(s.v) ? G.NameOfPrefabOf(s.v) : null, service = s.svc, at = SenseUtil.Geo(s.at),
                segment = Ids.Of(seg), road = seg != Entity.Null ? G.NameOfPrefabOf(seg) : null, blockedBy = s.blocker,
                stoppedMinutes = (float)Math.Round(SenseUtil.Minutes(SenseUtil.Frame - s.since), 1), target = Ids.Of(s.target),
            };
        }

        /// <summary>Service vehicles (and buses) queued within radius of a point, longest standing first.</summary>
        public static List<StuckVehicle> StuckNear(float2 c, float r) =>
            s_Stuck.Where(s => math.distance(s.at, c) <= r).OrderBy(s => s.since).Take(40).Select(Describe).ToList();

        static Entity RequestPlace(Entity req)
        {
            var em = G.EM;
            if (em.TryGetComponent<GarbageCollectionRequest>(req, out var g)) return g.m_Target;
            if (em.TryGetComponent<HealthcareRequest>(req, out var h)) return h.m_Citizen;
            if (em.TryGetComponent<FireRescueRequest>(req, out var fr)) return fr.m_Target;
            if (em.TryGetComponent<PoliceEmergencyRequest>(req, out var p)) return p.m_Site != Entity.Null ? p.m_Site : p.m_Target;
            if (em.TryGetComponent<PostVanRequest>(req, out var pv)) return pv.m_Target;
            return Entity.Null;
        }

        public static ServiceSenses Read(int hotspots = 5, int stuckPerService = 10)
        {
            Tick(); var em = G.EM; uint f = SenseUtil.Frame;
            var places = new PlaceIndex();
            var res = new ServiceSenses { gameTime = SenseUtil.GameTime(), trackedMinutes = s_TrackSince == 0 ? 0 : (float)Math.Round(SenseUtil.Minutes(f - s_TrackSince), 1) };
            foreach (var svc in Services)
            {
                var st = new ServiceState { service = svc };
                var tally = new PlaceTally(); uint oldest = uint.MaxValue;
                foreach (var kv in s_Open.Where(k => k.Value.svc == svc))
                {
                    if (!em.Exists(kv.Key)) continue;
                    st.backlog++;
                    if (!em.HasComponent<Dispatched>(kv.Key)) st.waitingNotDispatched++;
                    if (em.TryGetComponent<ServiceRequest>(kv.Key, out var sr) && sr.m_FailCount > 0) st.failingRequests++;
                    if (kv.Value.first != 0) oldest = Math.Min(oldest, kv.Value.first);
                    if (SenseUtil.TryPos(RequestPlace(kv.Key), out var p)) tally.Add(places.Of(p, false), p);
                }
                if (oldest != uint.MaxValue) st.oldestWaitMinutes = (float)Math.Round(SenseUtil.Minutes(f - oldest), 1);
                var done = s_Done.Where(d => d.svc == svc && SenseUtil.Minutes(f - d.end) <= WindowMinutes).ToList();
                st.responseSamples = done.Count;
                if (done.Count > 0) st.responseMinutes = (float)Math.Round(done.Average(d => d.minutes), 1);
                st.vehiclesActive = s_ActiveBySvc.TryGetValue(svc, out var a) ? a : 0;
                var mine = s_Stuck.Where(s => s.svc == svc).OrderBy(s => s.since).ToList();
                st.vehiclesStuck = mine.Count;
                st.stuck = mine.Take(stuckPerService).Select(Describe).ToList();
                st.backlogHotspots = tally.Top(hotspots);
                res.services.Add(st);
            }
            try { Extras(res); } catch (Exception e) { Mod.Log.Warn("geist services extras: " + e.Message); }
            return res;
        }

        /// <summary>What piles up while waiting: garbage over the request limit, dead waiting for a hearse, sick waiting, fires.</summary>
        static void Extras(ServiceSenses res)
        {
            var em = G.EM; var by = res.services.ToDictionary(s => s.service);
            var gq = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Buildings.GarbageProducer>());
            int limit = 0;
            var pq = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Prefabs.GarbageParameterData>());
            if (!pq.IsEmptyIgnoreFilter) limit = pq.GetSingleton<Game.Prefabs.GarbageParameterData>().m_WarningGarbageLimit;
            long units = 0; int over = 0;
            using (var gs = gq.ToComponentDataArray<Game.Buildings.GarbageProducer>(Allocator.Temp))
                foreach (var g in gs) { units += g.m_Garbage; if (limit > 0 && g.m_Garbage >= limit) over++; }
            by["garbage"].extra["garbageUnits"] = units; by["garbage"].extra["buildingsOverWarningLimit"] = over;

            var hq = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Citizens.HealthProblem>());
            int dead = 0, sick = 0;
            using (var hs = hq.ToComponentDataArray<Game.Citizens.HealthProblem>(Allocator.Temp))
                foreach (var h in hs)
                {
                    if ((h.m_Flags & Game.Citizens.HealthProblemFlags.RequireTransport) == 0) continue;
                    if ((h.m_Flags & Game.Citizens.HealthProblemFlags.Dead) != 0) dead++; else sick++;
                }
            by["deathcare"].extra["deadWaitingForTransport"] = dead;
            by["healthcare"].extra["patientsWaitingForTransport"] = sick;

            var fq = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Events.OnFire>());
            by["fire"].extra["buildingsOnFire"] = fq.CalculateEntityCount();
        }

        /// <summary>Open requests of one service whose case lies inside an area (metric service.backlog.&lt;svc&gt; for an area).</summary>
        public static double BacklogIn(Area a, string svc)
        {
            Tick(); var em = G.EM; var c = new float2(a.center.x, a.center.z); float r2 = a.radius * a.radius; int n = 0;
            foreach (var kv in s_Open)
                if (kv.Value.svc == svc && em.Exists(kv.Key) && SenseUtil.TryPos(RequestPlace(kv.Key), out var p) && math.distancesq(p, c) <= r2) n++;
            return n;
        }

        /// <summary>Metric values for the lab: service.backlog.&lt;svc&gt; and service.responseMinutes.&lt;svc&gt;.</summary>
        public static Dictionary<string, float> Metrics()
        {
            var d = new Dictionary<string, float>();
            foreach (var s in Read(0, 0).services)
            {
                d[$"service.backlog.{s.service}"] = s.backlog;
                if (s.responseMinutes.HasValue) d[$"service.responseMinutes.{s.service}"] = s.responseMinutes.Value;
            }
            return d;
        }
    }
}
