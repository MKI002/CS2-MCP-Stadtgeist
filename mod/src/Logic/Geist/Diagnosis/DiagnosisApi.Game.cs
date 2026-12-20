using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Geist.Contracts;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Diagnosis
{
    /// <summary>
    /// Game side of the problem board: a collector that asks the existing read endpoints one at a time (spread out, the
    /// expensive ones only while no action runs), GET /geist/issues and GET /geist/events. The board itself is pure (Board.cs).
    /// Runs while geist.enabled, and for 10 minutes after anyone reads /geist/issues.
    /// </summary>
    public sealed class DiagnosisApi
    {
        sealed class Src { public string key, path, query; public float every; public bool idleOnly; public float due; }
        // the service review froze Grantley Labor for 7 s: never right after a (re)load, first after 15 min of play
        static float FirstReview => UnityEngine.Time.realtimeSinceStartup + 900;
        // every = real seconds between reads; idleOnly = only while no exclusive action runs (they cost a visible hitch)
        static readonly Src[] s_Sources =
        {
            new Src { key = Ingest.City, path = "/city", every = 60 },   // ~19 ms in game (it lists unplaced signature buildings)
            new Src { key = Ingest.Budget, path = "/city/budget", every = 60 },
            new Src { key = Ingest.MoneyHistory, path = "/city/statistics/history", query = "type=Money&days=2", every = 120 },
            new Src { key = Ingest.PopulationHistory, path = "/city/statistics/history", query = "type=Population&days=2", every = 120 },
            new Src { key = Ingest.Happiness, path = "/city/happiness", every = 60 },
            new Src { key = Ingest.Demand, path = "/city/demand", every = 60 },
            new Src { key = Ingest.Labor, path = "/city/labor", every = 60 },
            new Src { key = Ingest.Utilities, path = "/city/services", every = 60 },
            new Src { key = Ingest.Notifications, path = "/city/notifications", query = "limit=1500", every = 60 },
            new Src { key = Ingest.Hotspots, path = "/traffic/hotspots", query = "limit=20&plan=false", every = 180, idleOnly = true },   // ~150 ms (a traffic snapshot)
            new Src { key = Ingest.ServiceSenses, path = "/geist/senses/services", every = 120 },
            new Src { key = Ingest.Pathfinding, path = "/geist/senses/pathfail", every = 120 },
            new Src { key = Ingest.Audit, path = "/audit", every = 600, idleOnly = true },
            new Src { key = Ingest.Upkeep, path = null, every = 300 },   // loose networks, buildings without road, roads/zoning for growth (in-process)
            new Src { key = Ingest.Resources, path = "/economy/resources", every = 600, idleOnly = true },
            // ponytail: the full service review froze Grantley Labor for 5.7 s (it is why AuditApi caches it for 30 min): every 2 h
            // here; make ServicePlanner.Review incremental if that is still too often
            new Src { key = Ingest.ServiceReview, path = "/plan/service/review", every = 7200, idleOnly = true, due = FirstReview },
        };
        const float Spacing = 2f;        // at most one read every 2 s real time
        const float EvaluateEvery = 10f;  // re-rank at most every 10 s (only when something was read)
        const float SaveEvery = 300f;     // copy the board into AppDomain data (survives a Logic reload) every 5 min (~20 ms on Mono)
        const string SaveKey = "claudecity.geist.board";

        static Board s_Board;
        static float s_NextRead, s_WatchedUntil = -1, s_NextEval, s_NextSave;
        static bool s_Dirty;
        public static Board Board
        {
            get
            {
                if (s_Board != null) return s_Board;
                s_Board = new Board(EventBus.Shared);
                try { s_Board.Import(AppDomain.CurrentDomain.GetData(SaveKey) as string); } catch (Exception e) { Mod.Log.Warn("geist board restore: " + e.Message); }
                EventBus.Shared.GameTime = () => { try { return G.Sys<Game.Simulation.TimeSystem>().GetCurrentDateTime().ToString("yyyy-MM-dd HH:mm"); } catch { return null; } };
                return s_Board;
            }
        }

        /// <summary>Per frame (LogicEntry hooks it next to the autopilot): one supplier read when one is due.</summary>
        public static void Update(bool busy)
        {
            if (!G.CityLoaded) return;
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (!GeistSettings.IsEnabled && now > s_WatchedUntil) return;
            if (s_Dirty && now >= s_NextEval) { Evaluate(now); return; }   // one piece of work per frame
            if (now < s_NextRead) return;
            s_NextRead = now + Spacing;
            var src = s_Sources.Where(s => now >= s.due && (!busy || !s.idleOnly)).OrderBy(s => s.due).FirstOrDefault();
            if (src == null) return;
            src.due = now + src.every;
            long t0 = Perf.Now();
            try
            {
                if (src.key == Ingest.Audit) SkipAuditServiceReview();
                var data = src.path == null ? ReadUpkeep() : Fetch(src.path, src.query);
                if (data == null) { src.due = now + 600; return; }   // endpoint not there (yet): look again later
                Board.Set(src.key, data, GameHour(out _));
                s_Dirty = true;
            }
            catch (Exception e) { Mod.Log.Warn($"geist diagnosis {src.path}: {e.Message}"); }
            finally { Perf.Add("geist " + src.path, t0); }
        }

        static void Evaluate(float now)
        {
            long t0 = Perf.Now();
            try
            {
                s_Dirty = false; s_NextEval = now + EvaluateEvery;
                var b = Board; double hour = GameHour(out string gt);
                ApplyGoal(b);
                b.Evaluate(hour, gt, DateTime.Now.ToString("s"));
                if (now >= s_NextSave) { s_NextSave = now + SaveEvery; AppDomain.CurrentDomain.SetData(SaveKey, b.Export()); }
            }
            catch (Exception e) { Mod.Log.Warn("geist diagnosis evaluate: " + e.Message); }
            finally { Perf.Add("geist evaluate", t0); }
        }

        /// <summary>
        /// GET /audit re-runs the full service review (5-7 s freeze) when its own 30-min timer ran out. The board reads the review
        /// itself (every 2 h), so the audit must not: mark the audit's review as just done before reading it.
        /// </summary>
        static void SkipAuditServiceReview()
        {
            // ponytail: reflection on AuditApi's private timer; a public switch in AuditApi is cleaner if anyone touches that file
            try { typeof(Query.AuditApi).GetField("s_ServiceAt", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)?.SetValue(null, UnityEngine.Time.realtimeSinceStartup); }
            catch (Exception e) { Mod.Log.Warn("geist: cannot skip the audit's service review: " + e.Message); }
        }

        /// <summary>Calls a read endpoint in-process and returns its JSON exactly as HTTP would (null if absent or a job).</summary>
        static JToken Fetch(string path, string query)
        {
            var route = Router.Find("GET", path);
            if (route == null || route.IsJob) return null;
            object o;
            try { o = route.Method.Invoke(route.Target, new object[] { new ApiRequest("GET", path, query ?? "", "") }); }
            catch (System.Reflection.TargetInvocationException tie) when (tie.InnerException is ApiException ae && ae.Status == 409) { return null; }   // no city
            return JToken.Parse(JsonConvert.SerializeObject(o, ApiResponse.Settings));
        }

        /// <summary>What the autopilot's audit fixes acted on, as data: loose pipes/cables (PipeCleanup) and big buildings without road (AccessConnect).</summary>
        static JToken ReadUpkeep()
        {
            JObject Item(Unity.Entities.Entity e) { var p = Actions.Positions.Of(e); return new JObject { ["id"] = Ids.Of(e), ["prefab"] = G.NameOfPrefabOf(e), ["x"] = Math.Round(p.x), ["z"] = Math.Round(p.z) }; }
            return new JObject
            {
                ["dangling"] = new JArray(Actions.PipeCleanup.Dangling().Take(200).Select(Item)),
                ["noAccess"] = new JArray(Actions.AccessConnect.BuildingsWithoutAccess().Take(50).Select(Item)),
                ["growth"] = Growth(),
                ["roadGaps"] = new JArray(Build.Upkeep.RoadGaps().Select(g => new JObject { ["id"] = Ids.Of(g.edge), ["prefab"] = g.prefab, ["x"] = Math.Round(g.end.x, 1), ["z"] = Math.Round(g.end.z, 1), ["toX"] = Math.Round(g.to.x, 1), ["toZ"] = Math.Round(g.to.z, 1), ["gap"] = Math.Round(g.gap, 1) })),
                ["devPoints"] = DevPoints(),
                ["halfZoned"] = new JArray(Actions.ZoneComplete.HalfZoned(Unity.Mathematics.float2.zero, 100000f)
                    .GroupBy(h => ((int)Math.Floor(h.at.x / 300), (int)Math.Floor(h.at.z / 300)))
                    .Select(g => new JObject { ["x"] = Math.Round(g.Average(h => h.at.x)), ["z"] = Math.Round(g.Average(h => h.at.z)), ["blocks"] = g.Count(), ["cells"] = g.Sum(h => h.empty.Count) })
                    .OrderByDescending(o => (int)o["cells"]).Take(20)),
            };
        }

        static JObject DevPoints()
        {
            var nodes = Build.Upkeep.Buyable(out int pts);
            return new JObject { ["points"] = pts, ["buyable"] = new JArray(nodes.Take(12).Select(n => new JObject { ["node"] = n.node, ["service"] = n.service, ["cost"] = n.cost })) };
        }

        /// <summary>
        /// What growth needs on the ground: road pieces on the city's own tiles, how many of them a car from a road outside
        /// connection can reach (undirected walk over the road network, one-ways ignored), and empty residential zoning by density.
        /// </summary>
        static JObject Growth()
        {
            var em = G.EM;
            var edges = em.CreateEntityQuery(new Unity.Entities.EntityQueryDesc { All = new[] { Unity.Entities.ComponentType.ReadOnly<Game.Net.Edge>(), Unity.Entities.ComponentType.ReadOnly<Game.Net.Curve>(), Unity.Entities.ComponentType.ReadOnly<Game.Prefabs.PrefabRef>() }, None = new[] { Unity.Entities.ComponentType.ReadOnly<Game.Common.Deleted>(), Unity.Entities.ComponentType.ReadOnly<Game.Tools.Temp>() } });
            var owned = new HashSet<Unity.Entities.Entity>(); var roadEdges = new List<Unity.Entities.Entity>();
            using (var arr = edges.ToEntityArray(Unity.Collections.Allocator.Temp))
                foreach (var e in arr)
                {
                    if (Query.Scan.NetLayer(G.PrefabOf(e)) != "road") continue;
                    roadEdges.Add(e);
                    var m = Colossal.Mathematics.MathUtils.Position(em.GetComponentData<Game.Net.Curve>(e).m_Bezier, 0.5f);
                    if (Query.Resources.IsOwned(m.x, m.z)) owned.Add(e);
                }
            // start: road nodes at road outside connections (the open ends at the map edge)
            var starts = new List<Unity.Entities.Entity>(); int outs = 0;
            var oq = em.CreateEntityQuery(Unity.Entities.ComponentType.ReadOnly<Game.Objects.OutsideConnection>(), Unity.Entities.ComponentType.ReadOnly<Game.Prefabs.PrefabRef>(), Unity.Entities.ComponentType.Exclude<Game.Common.Deleted>());
            using (var arr = oq.ToEntityArray(Unity.Collections.Allocator.Temp))
                foreach (var c in arr)
                {
                    var pf = G.PrefabOf(c);
                    if (!em.HasComponent<Game.Prefabs.OutsideConnectionData>(pf) || (em.GetComponentData<Game.Prefabs.OutsideConnectionData>(pf).m_Type & Game.Prefabs.OutsideConnectionTransferType.Road) == 0) continue;
                    outs++;
                    var p = Actions.Positions.Of(c).xz;
                    starts.AddRange(Query.Scan.Nets(p, 200, nodes: true).Where(n => em.HasComponent<Game.Net.Node>(n) && Query.Scan.NetLayer(G.PrefabOf(n)) == "road"));
                }
            var seenNodes = new HashSet<Unity.Entities.Entity>(starts); var queue = new Queue<Unity.Entities.Entity>(starts); int reached = 0; var seenEdges = new HashSet<Unity.Entities.Entity>();
            while (queue.Count > 0 && seenEdges.Count < 200000)
            {
                var n = queue.Dequeue();
                if (!em.HasBuffer<Game.Net.ConnectedEdge>(n)) continue;
                foreach (var ce in em.GetBuffer<Game.Net.ConnectedEdge>(n, true))
                {
                    var e = ce.m_Edge;
                    if (!seenEdges.Add(e) || !em.HasComponent<Game.Net.Edge>(e) || Query.Scan.NetLayer(G.PrefabOf(e)) != "road") continue;
                    if (owned.Contains(e)) reached++;
                    var ed = em.GetComponentData<Game.Net.Edge>(e);
                    foreach (var o in new[] { ed.m_Start, ed.m_End }) if (seenNodes.Add(o)) queue.Enqueue(o);
                }
            }
            var vac = new JObject { ["low"] = 0, ["medium"] = 0, ["high"] = 0, ["other"] = 0 };
            foreach (var (name, e, pf) in G.AllPrefabs())
            {
                if (!(pf is Game.Prefabs.ZonePrefab z) || G.IsLocked(e) || name.IndexOf("Residential", StringComparison.OrdinalIgnoreCase) < 0) continue;
                string k = name.IndexOf("Low", StringComparison.OrdinalIgnoreCase) >= 0 && name.IndexOf("LowRent", StringComparison.OrdinalIgnoreCase) < 0 ? "low"
                         : name.IndexOf("Medium", StringComparison.OrdinalIgnoreCase) >= 0 ? "medium" : name.IndexOf("High", StringComparison.OrdinalIgnoreCase) >= 0 ? "high" : "other";
                vac[k] = (int)vac[k] + Actions.ZoneActions.VacantCells(z);
            }
            return new JObject { ["roadsOwned"] = owned.Count, ["roadsFromOutside"] = reached, ["outsideRoadConnections"] = outs, ["residentialVacantCells"] = vac };
        }

        static double GameHour(out string gameTime)
        {
            var t = G.Sys<Game.Simulation.TimeSystem>().GetCurrentDateTime();
            gameTime = t.ToString("yyyy-MM-dd HH:mm");
            return (t - new DateTime(2000, 1, 1)).TotalHours;
        }

        /// <summary>The goal comes from GET /geist/goal when that endpoint exists.</summary>
        static float s_GoalAt = -1;
        static void ApplyGoal(Board b)
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (s_GoalAt >= 0 && now - s_GoalAt < 60) return;
            s_GoalAt = now;
            try { var g = Fetch("/geist/goal", ""); if (g != null && g.Type == JTokenType.Object) b.goal = g.ToObject<Goal>(); } catch { }   // 404 = no goal set: keep the default
        }

        /// <summary>Refresh the cheap sources at once (first read of /geist/issues, or refresh=true); the expensive ones follow in Update.</summary>
        static void Prime()
        {
            var b = Board; double hour = GameHour(out string gt);
            ApplyGoal(b);
            foreach (var s in s_Sources.Where(s => !s.idleOnly))
            {
                try { var d = s.path == null ? ReadUpkeep() : Fetch(s.path, s.query); if (d != null) { b.Set(s.key, d, hour); s.due = UnityEngine.Time.realtimeSinceStartup + s.every; } }
                catch (Exception e) { Mod.Log.Warn($"geist diagnosis {s.path}: {e.Message}"); }
            }
            b.Evaluate(hour, gt, DateTime.Now.ToString("s"));
            s_Dirty = false;
        }

        [Api("GET /geist/issues", "The city-wide problem board, ranked: bounds (money, happiness) before the goal before comfort; each issue with domain, place, severity 0..100, reach, trend, solvability, confidence, priority (formula in evidence), causedBy/symptoms (symptoms are listed under their root cause) and history. Kept current while geist.enabled (and 10 min after each read). refresh=true reads every supplier now.",
            Args = "domain (optional), limit (root problems, default 20; their symptoms come along), includeResolved (default false), refresh (default false)")]
        object Issues(ApiRequest r)
        {
            G.RequireCity();
            s_WatchedUntil = UnityEngine.Time.realtimeSinceStartup + 600;
            if (r.Bool("refresh", false) || Board.SourceHours.Count == 0) Prime();
            return Board.ToBoard(r.Int("limit", 20), r.Str("domain"), r.Bool("includeResolved", false));
        }

        [Api("GET /geist/issue", "One problem of the board (also a solved one) with its causes, symptoms, evidence and history, plus the supplier record it came from (raw).", Args = "id")]
        object Issue(ApiRequest r)
        {
            var p = Board.Get(r.Require("id")) ?? throw new ApiException(404, $"no issue '{r.Str("id")}' (GET /geist/issues)");
            var ids = new System.Collections.Generic.HashSet<string>(Board.Open.Select(x => x.id));
            var i = JObject.FromObject(Board.ToIssue(p, ids), JsonSerializer.Create(ApiResponse.Settings));
            i["symptoms"] = new JArray(p.symptoms); i["raw"] = p.raw;
            return i;
        }

        [Api("GET /geist/events", "Long-poll for planner events: issue.top (new #1), issue.new, issue.rising (doubled within a day), issue.resolved, bound.violated (money / happiness), pathfind.spike, plus experiment/plan events of the other Geist parts. Returns at once when events after 'since' exist, else after up to 'wait' seconds (max 25). A seq lower than the last one seen means the logic reloaded: re-read the board.",
            Args = "since (default 0), wait (seconds, default 0, max 25)")]
        IEnumerator Events(ApiRequest r, JobContext ctx)
        {
            int since = r.Int("since");
            var _ = Board;   // the board raises into EventBus.Shared; make sure it exists
            if (EventBus.Shared.Seq <= since)
                yield return new WaitUntil(() => EventBus.Shared.Seq > since, Math.Min(25, Math.Max(0, r.Float("wait"))));
            ctx.Result = EventBus.Shared.Since(since);
        }
    }
}
