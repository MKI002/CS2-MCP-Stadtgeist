using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Colossal.Entities;
using ClaudeCity.Geist.Contracts;
using Game.Pathfind;
using Game.Simulation;
using HarmonyLib;
using Unity.Collections;
using Unity.Entities;

namespace ClaudeCity.Geist.Senses
{
    /// <summary>
    /// Trips the pathfinder could not route. Counts come from the game's own per-requester statistics
    /// (PathfindResultSystem.queryStats: queries and successes per asking system and target types); WHO failed comes
    /// from a prefix on PathfindResultSystem.ProcessResults that notes the owner of every finished, empty path result
    /// (owner = citizen, vehicle, service request, company...). Positions are resolved only when asked (reading other
    /// entities inside the system's update would force job sync points).
    /// </summary>
    public static class PathFail
    {
        const string HarmonyId = "claudecity.geist.senses.pathfail";
        const int Keep = 4000;
        struct Fail { public Entity owner; public uint frame; public string system; public SetupTargetType origin, dest; }
        static readonly Fail[] s_Ring = new Fail[Keep];
        static int s_Next, s_Count;
        public static bool Installed { get; private set; }

        // hourly snapshots of queryStats totals (queries, failures) for a per-hour rate
        static readonly List<(uint frame, Dictionary<string, (int q, int s)> stats)> s_Snaps = new List<(uint, Dictionary<string, (int, int)>)>();
        static uint s_NextSnap;

        public static void Install()
        {
            var h = new Harmony(HarmonyId);
            h.UnpatchAll(HarmonyId);
            var m = AccessTools.Method(typeof(PathfindResultSystem), "ProcessResults", new[] { typeof(PathfindQueueSystem.ActionList<PathfindAction>), typeof(Unity.Jobs.JobHandle).MakeByRefType(), typeof(Unity.Jobs.JobHandle) });
            if (m == null) { Mod.Log.Warn("geist pathfail: ProcessResults(PathfindAction) not found, failure locations off"); return; }
            h.Patch(m, prefix: new HarmonyMethod(typeof(PathFail), nameof(Pre)));
            Installed = true;
        }

        static void Pre(PathfindQueueSystem.ActionList<PathfindAction> list)
        {
            try
            {
                uint frame = 0; bool frameRead = false;
                var items = list.m_Items;
                for (int i = 0; i < items.Count; i++)
                {
                    var it = items[i];
                    if ((it.m_Flags & PathFlags.Scheduled) == 0) continue;
                    var d = it.m_Action.readOnlyData;
                    if (d.m_State != PathfindActionState.Completed || (d.m_Parameters.m_PathfindFlags & PathfindFlags.SkipPathfind) != 0 || d.m_Result.Length == 0) continue;
                    if (d.m_Result[d.m_Result.Length - 1].m_PathLength != 0) continue;
                    if (!frameRead) { frame = SenseUtil.Frame; frameRead = true; }
                    s_Ring[s_Next] = new Fail { owner = it.m_Owner, frame = frame, system = it.m_System?.GetType().Name ?? "?", origin = d.m_OriginType, dest = d.m_DestinationType };
                    s_Next = (s_Next + 1) % Keep; if (s_Count < Keep) s_Count++;
                }
            }
            catch { }   // never break the game's pathfinding
        }

        static Dictionary<string, (int q, int s)> Stats()
        {
            var d = new Dictionary<string, (int, int)>();
            foreach (var kv in G.Sys<PathfindResultSystem>().queryStats)
            {
                if (kv.Key.m_QueryType != PathfindResultSystem.QueryType.Pathfind) continue;
                var k = $"{kv.Key.m_System?.GetType().Name ?? "?"}|{kv.Key.m_OriginType}|{kv.Key.m_DestinationType}";
                var cur = d.TryGetValue(k, out var c) ? c : (0, 0);
                d[k] = (cur.Item1 + kv.Value.m_QueryCount, cur.Item2 + kv.Value.m_SuccessCount);
            }
            return d;
        }

        /// <summary>Every in-game hour: snapshot the statistics (the window for the hourly failure rate).</summary>
        public static void Tick()
        {
            uint f = SenseUtil.Frame; uint hour = (uint)(60 * SenseUtil.FramesPerGameMinute);
            if (f < s_NextSnap && s_NextSnap - f <= hour) return;
            s_NextSnap = f + hour;
            if (s_Snaps.Count > 0 && s_Snaps[s_Snaps.Count - 1].frame > f) s_Snaps.Clear();   // game reloaded
            s_Snaps.Add((f, Stats()));
            if (s_Snaps.Count > 25) s_Snaps.RemoveAt(0);
        }

        static string KindOf(Entity e)
        {
            var em = G.EM;
            if (!em.Exists(e)) return "gone";
            if (em.HasComponent<Game.Vehicles.Vehicle>(e)) return "vehicle." + SenseUtil.KindOf(e);
            if (em.HasComponent<Game.Creatures.Creature>(e) || em.HasComponent<Game.Citizens.Citizen>(e)) return "citizen";
            if (em.HasComponent<ServiceRequest>(e)) return "request";
            if (em.HasComponent<Game.Companies.CompanyData>(e)) return "company";
            if (em.HasComponent<Game.Buildings.Building>(e)) return "building";
            return "other";
        }

        /// <summary>windowHours: how far back (game hours, default 1, max 24).</summary>
        public static PathFailureSenses Read(float windowHours = 1, int hotspots = 8)
        {
            Tick(); var em = G.EM; uint f = SenseUtil.Frame;
            var res = new PathFailureSenses { gameTime = SenseUtil.GameTime() };

            // rate per source from the game's statistics: now minus the snapshot nearest to windowHours ago
            var now = Stats();
            uint want = f - (uint)Math.Min(f, windowHours * 60 * SenseUtil.FramesPerGameMinute);
            var basis = s_Snaps.Where(s => s.frame <= f).OrderBy(s => Math.Abs((long)s.frame - want)).Select(s => (s.frame, s.stats)).FirstOrDefault();
            if (basis.stats == null) basis = (f, now);
            float window = SenseUtil.Minutes(f - basis.frame);
            res.windowMinutes = (float)Math.Round(window, 1);
            foreach (var kv in now)
            {
                var b = basis.stats.TryGetValue(kv.Key, out var x) ? x : (0, 0);
                int q = kv.Value.q - b.Item1, s = kv.Value.s - b.Item2;
                if (q < 0) { q = kv.Value.q; s = kv.Value.s; }   // statistics were cleared (load)
                if (q == 0) continue;
                var p = kv.Key.Split('|');
                res.queries += q; res.failures += q - s;
                if (q - s > 0) res.bySource.Add(new PathFailGroup { system = p[0], origin = p[1], destination = p[2], queries = q, failures = q - s, failShare = (float)Math.Round((double)(q - s) / q, 3) });
            }
            res.bySource = res.bySource.OrderByDescending(g => g.failures).ToList();
            res.failuresPerHour = window >= 1 ? (float)Math.Round(res.failures / (window / 60f), 1) : 0;

            // where: owners of the failures in the window, by place
            var places = new PlaceIndex(); var tally = new PlaceTally();
            uint from = f - (uint)Math.Min(f, Math.Max(window, 60) * SenseUtil.FramesPerGameMinute);
            var seen = new HashSet<Entity>();
            for (int i = 0; i < s_Count; i++)
            {
                var x = s_Ring[i];
                if (x.frame < from || x.frame > f || !seen.Add(x.owner)) continue;
                var kind = KindOf(x.owner);
                SenseUtil.Inc(res.failedNow, kind);
                if (SenseUtil.TryPos(RequestTarget(x.owner), out var pos)) tally.Add(places.Of(pos, false), pos, kind);
            }
            res.hotspots = tally.Top(hotspots, true);
            if (!Installed) res.failedNow["locationsUnavailable"] = 1;

            // service requests the dispatcher keeps failing (no reachable vehicle)
            var rq = em.CreateEntityQuery(ComponentType.ReadOnly<ServiceRequest>());
            using (var es = rq.ToEntityArray(Allocator.Temp))
            using (var sr = rq.ToComponentDataArray<ServiceRequest>(Allocator.Temp))
                for (int i = 0; i < es.Length; i++)
                    if (sr[i].m_FailCount > 0) SenseUtil.Inc(res.serviceRequestsFailing, RequestType(es[i]));

            // the game's own counters of residents removed for having no path (since the city was loaded)
            try
            {
                var fld = AccessTools.Field(typeof(Game.Simulation.ResidentAISystem), "m_DeletedResidents");
                var arr = (NativeArray<int>)fld.GetValue(G.Sys<Game.Simulation.ResidentAISystem>());
                var names = new[] { "StuckLoop", "NoPathToHome", "NoPathToHome_AlreadyOutside", "WaitingHome_AlreadyOutside", "NoPath_AlreadyMovingAway", "InvalidVehicleTarget", "Dead" };
                for (int i = 0; i < Math.Min(arr.Length, names.Length); i++) if (arr[i] > 0) res.residentsRemoved[names[i]] = arr[i];
            }
            catch { }
            return res;
        }

        static Entity RequestTarget(Entity e)
        {
            var em = G.EM;
            if (em.TryGetComponent<GarbageCollectionRequest>(e, out var g)) return g.m_Target;
            if (em.TryGetComponent<HealthcareRequest>(e, out var h)) return h.m_Citizen;
            if (em.TryGetComponent<FireRescueRequest>(e, out var fr)) return fr.m_Target;
            if (em.TryGetComponent<PoliceEmergencyRequest>(e, out var p)) return p.m_Site;
            if (em.TryGetComponent<PostVanRequest>(e, out var pv)) return pv.m_Target;
            return e;
        }

        static string RequestType(Entity e)
        {
            var em = G.EM;
            if (em.HasComponent<GarbageCollectionRequest>(e)) return "garbage";
            if (em.TryGetComponent<HealthcareRequest>(e, out var h)) return h.m_Type == HealthcareRequestType.Hearse ? "deathcare" : "healthcare";
            if (em.HasComponent<FireRescueRequest>(e)) return "fire";
            if (em.HasComponent<PoliceEmergencyRequest>(e) || em.HasComponent<PolicePatrolRequest>(e)) return "police";
            if (em.HasComponent<PostVanRequest>(e) || em.HasComponent<MailTransferRequest>(e)) return "post";
            if (em.HasComponent<GoodsDeliveryRequest>(e)) return "goods";
            if (em.HasComponent<TaxiRequest>(e)) return "taxi";
            if (em.HasComponent<TransportVehicleRequest>(e)) return "transit";
            if (em.HasComponent<MaintenanceRequest>(e)) return "maintenance";
            return "other";
        }
    }
}
