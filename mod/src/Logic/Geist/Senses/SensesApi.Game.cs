using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Colossal.Entities;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Query;
using Game.Net;
using Unity.Mathematics;

namespace ClaudeCity.Geist.Senses
{
    /// <summary>Senses endpoints (/geist/senses/*) and the per-frame sampler behind them.</summary>
    public sealed class SensesApi
    {
        /// <summary>Called from LogicEntry.Init: chains the sampler onto the core's per-frame hook and patches the pathfinder results.</summary>
        public static void Install()
        {
            var prev = Hooks.OnUpdate;
            Hooks.OnUpdate = busy => { prev?.Invoke(busy); Tick(); };
            try { PathFail.Install(); } catch (Exception e) { Mod.Log.Warn("geist pathfail patch: " + e.Message); }
            // lab hooks (lab): coupling of two areas through trips, service backlog inside an area
            Lab.LabProbe.LinkShare = Senses.Routes.LinkShare;
            Lab.LabProbe.Probes[Contracts.Metrics.ServiceBacklog] = (a, m) => m.Length > Contracts.Metrics.ServiceBacklog.Length + 1 ? ServiceSense.BacklogIn(a, m.Substring(Contracts.Metrics.ServiceBacklog.Length + 1)) : (double?)null;
        }

        static bool s_Broken;
        static void Tick()
        {
            if (s_Broken || !G.CityLoaded) return;
            long t0 = Perf.Now();
            try { ServiceSense.Tick(); PathFail.Tick(); Flow.Tick(); }
            catch (Exception e) { s_Broken = true; Mod.Log.Warn("geist senses sampler stopped: " + e); }   // one log line, not one per frame
            Perf.Add("geist.senses", t0);
        }

        [Api("GET /geist/senses/routes", "Who drives through a junction / segment / area: vehicles by kind (car, taxi, truck, transit, service.garbage ...), share of THROUGH traffic (origin and destination both farther than throughRadius from the center), biggest origin -> destination pairs by district / outside connection / 1 km cell, and service vehicles stuck there. Samples the cars on the lanes for 'minutes' game minutes (0 = one snapshot; a 30-minute survey takes ~10 s real time at full speed). Not exclusive.",
            Args = "node | segment | segments [ids] | x,z,radius (default 150); minutes (game minutes, default 20, max 240); throughRadius (default max(500, radius + 300): both trip ends beyond it = through); top (default 10)")]
        IEnumerator Routes(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            var (nets, c, rad) = Senses.Routes.Resolve(r);
            if (nets.Count == 0) throw new ApiException(404, $"no road segment or node around ({c.x:0},{c.y:0})");
            RouteSurvey res = null;
            yield return Senses.Routes.Survey(nets, c, rad, math.clamp(r.Float("minutes", 20), 0, 240), r.Float("throughRadius", math.max(500, rad + 300)), math.clamp(r.Int("top", 10), 1, 50), s => res = s);
            ctx.Result = res;
        }

        [Api("GET /geist/senses/services", "Per city service (garbage, deathcare, healthcare, fire, police, post): open requests (backlog), not yet dispatched, failing (dispatcher found no reachable vehicle), mean response time in game minutes over the last 6 game hours, the oldest open request, active and STUCK vehicles (standing in a queue, not working) with where and for how long, and where the waiting cases are.",
            Args = "hotspots (default 5); stuck (vehicles listed per service, default 10)")]
        object Services(ApiRequest r) { G.RequireCity(); return ServiceSense.Read(r.Int("hotspots", 5), r.Int("stuck", 10)); }

        [Api("GET /geist/senses/pathfail", "Trips the pathfinder could not route: failures per game hour (city-wide, from the game's own statistics per requesting system), which requesters fail, where the failing citizens / vehicles / service requests are, service requests the dispatcher keeps failing, and residents the game removed for having no path home.",
            Args = "hours (window, game hours, default 1, max 24); hotspots (default 8)")]
        object PathFails(ApiRequest r) { G.RequireCity(); return PathFail.Read(math.clamp(r.Float("hours", 1), 0.1f, 24), r.Int("hotspots", 8)); }

        [Api("GET /geist/senses/flow", "Traffic per road segment over the day: the game's own memory (speed share and volume for 4 day buckets centred on 0, 6, 12, 18 h) plus an own count of cars per game hour (latest day). comparableHours = hours with the same traffic pattern as now, for a fair before/after baseline.",
            Args = "segment | segments [ids] | x,z,radius (default 300); limit (default 30, busiest first)")]
        object FlowGet(ApiRequest r)
        {
            G.RequireCity();
            List<Unity.Entities.Entity> edges;
            if (r.Has("segments") || r.Has("segment")) edges = Senses.Routes.Resolve(r).nets;
            else edges = Scan.Nets(new float2(r.RequireFloat("x"), r.RequireFloat("z")), math.clamp(r.Float("radius", 300), 20, 5000)).Where(e => G.EM.HasComponent<Road>(e)).ToList();
            return Flow.Read(edges, math.clamp(r.Int("limit", 30), 1, 500));
        }

        [Api("GET /geist/senses/fields", "Land value, noise, air / ground pollution and groundwater pollution at a point (radius 0) or over a circle: mean, max, p90 and the worst spot (lowest for land value).",
            Args = "x,z; radius (default 0 = the point, max 3000)")]
        object FieldsGet(ApiRequest r) { G.RequireCity(); return Fields.Read(new float2(r.RequireFloat("x"), r.RequireFloat("z")), math.clamp(r.Float("radius", 0), 0, 3000)); }

        [Api("GET /geist/senses/metrics", "The senses' numbers as lab metric keys: pathfind.failures (per game hour) and service.backlog.<svc> / service.responseMinutes.<svc>.")]
        object Metrics(ApiRequest r)
        {
            G.RequireCity();
            var d = ServiceSense.Metrics();
            d[Contracts.Metrics.PathfindFailures] = PathFail.Read(1, 0).failuresPerHour;
            return d;
        }
    }
}
