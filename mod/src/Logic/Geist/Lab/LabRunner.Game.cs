using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClaudeCity.Actions;
using ClaudeCity.Core;
using ClaudeCity.Geist.Contracts;
using Game.City;
using Game.Notifications;
using Game.Prefabs;
using Game.Simulation;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Geist.Lab
{
    /// <summary>What the lab knows about an experiment beyond the contract (returned as "lab" next to it).</summary>
    public sealed class LabExtras
    {
        public string design, rollback, city;
        public bool visible, placebo, loadType;
        public List<Area> controls = new List<Area>();
        public float ring = 400;
        public int windowsPerArm, lag;
        public List<LabWindow> windows = new List<LabWindow>();
        public List<string> log = new List<string>();
        public string waitingFor;
        public string overrideReason;   // override=true + reason: started although the workbench gated it
        public bool rollbackSkipped;    // a load was needed but geist.lab.allowLoad=false: the change stayed
    }

    /// <summary>One measured window: arm A (before / without) or B (after / with), values per metric for target, ring, control.</summary>
    public sealed class LabWindow
    {
        public string arm; public int index; public string gameTime; public float hours; public double vehicles;
        public Dictionary<string, double> target = new Dictionary<string, double>(), ring = new Dictionary<string, double>(), control = new Dictionary<string, double>();
        public bool lowTraffic;
    }

    public sealed class LabRecord { public Experiment exp; public LabExtras lab = new LabExtras(); }

    // =====================================================================================================
    // Store: one JSON file per experiment, shared by every loaded Logic copy (a hot reload doesn't stop a running one)
    // =====================================================================================================
    public static class LabStore
    {
        static readonly object s_Lock = new object();
        public static string Dir { get { var d = Path.Combine(LogicLoader.Dir, "geist", "lab"); Directory.CreateDirectory(d); return d; } }
        static string F(string id) => Path.Combine(Dir, id + ".json");
        public static void Save(LabRecord r)
        {
            r.exp.updated = DateTime.Now.ToString("s");
            lock (s_Lock) File.WriteAllText(F(r.exp.id), JsonConvert.SerializeObject(r, Formatting.Indented));
        }
        public static LabRecord Load(string id) { try { var r = File.Exists(F(id)) ? JsonConvert.DeserializeObject<LabRecord>(File.ReadAllText(F(id))) : null; return r?.exp?.id != null ? r : null; } catch { return null; } }
        /// <summary>Experiments of the city that is loaded now (lab.city); allCities = every city's. Another city's experiments
        /// must never queue, block, gate or be cancelled by this one's.</summary>
        public static List<LabRecord> All(bool allCities = false)
        {
            string city = allCities ? null : CurrentCity();
            return Directory.GetFiles(Dir, "exp-*.json").Select(f => Load(Path.GetFileNameWithoutExtension(f)))
                .Where(x => x?.exp?.id != null && (allCities || string.Equals(x.lab?.city, city, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(x => Num(x.exp.id)).ToList();
        }
        public static string CurrentCity() { try { return G.CityLoaded ? G.Sys<CityConfigurationSystem>().cityName : null; } catch { return null; } }
        public static int Num(string id) => int.TryParse(id?.Replace("exp-", ""), out var n) ? n : 0;
        public static string NextId() { lock (s_Lock) { int n = Directory.GetFiles(Dir, "exp-*.json").Select(f => Num(Path.GetFileNameWithoutExtension(f))).DefaultIfEmpty(0).Max() + 1; File.WriteAllText(F("exp-" + n), "{}"); return "exp-" + n; } }

        static string NoiseFile => Path.Combine(Dir, "noise.json");
        public static NoiseModel Noise()
        {
            try { if (File.Exists(NoiseFile)) return JsonConvert.DeserializeObject<NoiseModel>(File.ReadAllText(NoiseFile)) ?? new NoiseModel(); } catch { }
            return new NoiseModel();
        }
        public static void SaveNoise(NoiseModel m) { lock (s_Lock) File.WriteAllText(NoiseFile, JsonConvert.SerializeObject(m)); }
    }

    // =====================================================================================================
    // Probe: measures windows over game time, for target, ring and control areas at once
    // =====================================================================================================
    public static class LabProbe
    {
        /// <summary>Extra metric sources (senses: pathfind.failures, service.responseMinutes ...): key prefix -> value in area (null = n/a).</summary>
        public static readonly Dictionary<string, Func<Area, string, double?>> Probes = new Dictionary<string, Func<Area, string, double?>>
        {
            // the senses (city-wide numbers)
            [Metrics.PathfindFailures] = (a, m) => Senses.PathFail.Read(1, 0).failuresPerHour,
            [Metrics.ServiceResponse] = (a, m) => Senses.ServiceSense.Metrics().TryGetValue(m, out var v) ? v : (double?)null,
        };
        /// <summary>Senses hook: share of trips through area a that also pass area b (null = unknown).</summary>
        public static Func<Area, Area, double?> LinkShare;

        public static readonly Dictionary<string, string[]> ServiceIcons = new Dictionary<string, string[]>
        {
            ["garbage"] = new[] { "Garbage" }, ["deathcare"] = new[] { "Hearse", "Dead" }, ["healthcare"] = new[] { "Ambulance", "Sick" },
            ["police"] = new[] { "Police", "Crime" }, ["fire"] = new[] { "Fire", "Burning" }, ["post"] = new[] { "Mail", "Post" },
        };
        public static bool CityWide(string m) => m.StartsWith(Metrics.PathfindFailures) || m.StartsWith(Metrics.ServiceResponse) || m.StartsWith(Metrics.Happiness) || m.StartsWith(Metrics.Balance) || m.StartsWith(Metrics.Money) || m.StartsWith(Metrics.Population) || m.StartsWith(Metrics.Unemployment);
        public static bool IsTraffic(string m) => m.StartsWith("traffic.");

        sealed class Acc
        {
            public double speed, limit, stopped, veh, wait; public int samples, bottlenecks, accidents;
            public readonly HashSet<Entity> seen = new HashSet<Entity>();
            public readonly Dictionary<string, double> sums = new Dictionary<string, double>(); public int other;
            public void Add(Traffic.Snapshot s, Traffic.Snapshot minus = null)
            {
                samples++;
                speed += s.speedSum - (minus?.speedSum ?? 0); limit += s.limitSum - (minus?.limitSum ?? 0);
                stopped += s.stopped - (minus?.stopped ?? 0); veh += s.vehicles - (minus?.vehicles ?? 0); wait += s.nodeStopped - (minus?.nodeStopped ?? 0);
                bottlenecks = math.max(bottlenecks, s.bottlenecks - (minus?.bottlenecks ?? 0)); accidents = math.max(accidents, s.accidents - (minus?.accidents ?? 0));
                foreach (var v in s.seen) if (minus == null || !minus.seen.Contains(v)) seen.Add(v);
            }
            public void AddValue(string k, double v) => sums[k] = (sums.TryGetValue(k, out var o) ? o : 0) + v;
            public Dictionary<string, double> Result(IEnumerable<string> metrics, float hours)
            {
                var d = new Dictionary<string, double>();
                double vehAvg = samples > 0 ? veh / samples : 0, flow = hours > 0 ? seen.Count / hours : 0;
                double delay = limit > 0 ? 1 - speed / limit : 0, stuck = veh > 0 ? stopped / veh : 0;
                foreach (var m in metrics)
                {
                    var f = NoiseModel.Family(m);
                    if (f == Metrics.TrafficStuckShare) d[m] = stuck;
                    else if (f == "traffic.delayIndex") d[m] = delay;
                    else if (f == "traffic.badness") d[m] = delay + 0.5 * stuck + 0.02 * bottlenecks + 0.05 * accidents;
                    else if (f == Metrics.TrafficAvgSpeed) d[m] = veh > 0 ? speed / veh * 3.6 : 0;
                    else if (f == Metrics.TrafficFlow) d[m] = flow;
                    else if (f == "traffic.turnover") d[m] = flow / Math.Max(1, vehAvg);
                    else if (f == Metrics.TrafficJunctionWait) d[m] = samples > 0 ? wait / samples : 0;
                    else if (sums.TryGetValue(f, out var s) && other > 0) d[m] = s / other;
                }
                d["vehicles"] = vehAvg;
                return d;
            }
        }

        static float2 C(Area a) => new float2(a.center.x, a.center.z);

        static double IconsIn(Area a, string[] names, List<(float3 at, string name)> icons)
        {
            var c = C(a); float r = a.radius;
            return icons.Count(i => math.distance(i.at.xz, c) <= r && names.Any(n => i.name.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0));
        }
        static List<(float3, string)> Icons()
        {
            var em = G.EM; var l = new List<(float3, string)>();
            var q = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Icon>(), ComponentType.ReadOnly<PrefabRef>() }, None = new[] { ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<Game.Common.Deleted>() } });
            using (var arr = q.ToEntityArray(Allocator.Temp))
                foreach (var e in arr) { var ic = em.GetComponentData<Icon>(e); if (ic.m_ClusterLayer != IconClusterLayer.Marker) l.Add((ic.m_Location, G.NameOfPrefabOf(e) ?? "?")); }
            return l;
        }

        static double? CityValue(string m)
        {
            var em = G.EM; var cs = G.Sys<CitySystem>();
            var pop = em.HasComponent<Population>(cs.City) ? em.GetComponentData<Population>(cs.City) : default;
            if (m.StartsWith(Metrics.Happiness)) return Stars.FromHappiness(pop.m_AverageHappiness);
            if (m.StartsWith(Metrics.Population)) return pop.m_Population;
            if (m.StartsWith(Metrics.Money)) return cs.moneyAmount;
            if (m.StartsWith(Metrics.Balance)) return G.Sys<CityServiceBudgetSystem>().GetBalance();
            if (m.StartsWith(Metrics.Unemployment)) return G.Sys<CountHouseholdDataSystem>().UnemploymentRate / 100.0;
            return null;
        }

        /// <summary>Value of a non-traffic metric in an area right now (null = this metric can't be measured here).</summary>
        static double? Other(string m, Area a, List<(float3, string)> icons)
        {
            if (CityWide(m)) return CityValue(m);
            if (m.StartsWith(Metrics.ProblemIcons)) { var t = m.Length > Metrics.ProblemIcons.Length ? m.Substring(Metrics.ProblemIcons.Length + 1) : ""; return IconsIn(a, new[] { t }, icons); }
            if (m.StartsWith(Metrics.ServiceBacklog))
            {
                var svc = m.Length > Metrics.ServiceBacklog.Length ? m.Substring(Metrics.ServiceBacklog.Length + 1) : "";
                if (ServiceIcons.TryGetValue(svc, out var names)) return IconsIn(a, names, icons);
            }
            foreach (var p in Probes) if (m.StartsWith(p.Key)) return p.Value(a, m);
            return null;
        }

        public static bool Measurable(string m) => IsTraffic(m) || CityWide(m) || m.StartsWith(Metrics.ProblemIcons)
            || m.StartsWith(Metrics.ServiceBacklog) && ServiceIcons.ContainsKey(m.Substring(Math.Min(m.Length, Metrics.ServiceBacklog.Length + 1)))
            || Probes.Keys.Any(m.StartsWith);

        /// <summary>Measure one window of 'hours' game time. Samples every ~24 frames (as /traffic/measure). Ring = the annulus
        /// target.radius .. +ring; control = all control areas pooled.</summary>
        public static IEnumerator Window(Area target, float ring, List<Area> controls, List<string> metrics, float hours, Action<LabWindow> done)
        {
            var sim = G.Sys<SimulationSystem>();
            uint start = sim.frameIndex, frames = (uint)(hours * 262144f / 24f), last = 0;
            if (sim.selectedSpeed <= 0) sim.selectedSpeed = 1;
            var fams = metrics.Select(NoiseModel.Family).Distinct().ToList();
            bool traffic = fams.Any(IsTraffic), other = fams.Any(m => !IsTraffic(m));
            var tA = new Acc(); var rA = new Acc(); var cA = new Acc();
            var w = new LabWindow();
            try { w.gameTime = G.Sys<TimeSystem>().GetCurrentDateTime().ToString("yyyy-MM-dd HH:mm"); } catch { }
            float realStart = UnityEngine.Time.realtimeSinceStartup; int ticks = 0;
            AutoPilot.Measuring++;
            try
            {
                while (sim.frameIndex - start < frames)
                {
                    if (UnityEngine.Time.realtimeSinceStartup - realStart > 900) break;
                    if (last == 0 || sim.frameIndex - last >= 24)
                    {
                        last = sim.frameIndex; ticks++;
                        if (traffic)
                        {
                            var small = Traffic.Take(C(target), target.radius);
                            tA.Add(small);
                            if (ring > 0) rA.Add(Traffic.Take(C(target), target.radius + ring), small);
                            foreach (var c in controls) cA.Add(Traffic.Take(C(c), c.radius));
                        }
                        if (other && ticks % 5 == 1)   // icons and budgets move slowly: every 5th tick is plenty
                        {
                            var icons = fams.Any(m => m.StartsWith(Metrics.ProblemIcons) || m.StartsWith(Metrics.ServiceBacklog)) ? Icons() : null;
                            tA.other++; rA.other++; cA.other++;
                            foreach (var m in fams.Where(x => !IsTraffic(x)))
                            {
                                var v = Other(m, target, icons); if (v.HasValue) tA.AddValue(m, v.Value);
                                if (!CityWide(m))
                                {
                                    if (ring > 0) { var big = Other(m, new Area { center = target.center, radius = target.radius + ring }, icons); if (big.HasValue && v.HasValue) rA.AddValue(m, big.Value - v.Value); }
                                    if (controls.Count > 0) { double s = 0; bool any = false; foreach (var c in controls) { var cv = Other(m, c, icons); if (cv.HasValue) { s += cv.Value; any = true; } } if (any) cA.AddValue(m, s); }
                                }
                            }
                        }
                    }
                    yield return new WaitFrames(2);
                }
            }
            finally { AutoPilot.Measuring = math.max(0, AutoPilot.Measuring - 1); }
            w.hours = (sim.frameIndex - start) * 24f / 262144f;
            var all = metrics.Select(NoiseModel.Family).Distinct().ToList();
            w.target = tA.Result(all, w.hours); w.vehicles = w.target["vehicles"]; w.target.Remove("vehicles");
            if (ring > 0) { w.ring = rA.Result(all.Where(m => !CityWide(m)), w.hours); w.ring.Remove("vehicles"); }
            if (controls.Count > 0) { w.control = cA.Result(all.Where(m => !CityWide(m)), w.hours); w.control.Remove("vehicles"); }
            w.lowTraffic = traffic && w.vehicles < 30;
            done(w);
        }

        /// <summary>Busy areas across the city (for control areas): a coarse grid of 350 m circles over the road network.</summary>
        public static List<(Area area, double vehicles)> Sites(float step = 750, float radius = 350)
        {
            var l = new List<(Area, double)>();
            var em = G.EM; float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Net.Node>(), ComponentType.ReadOnly<Game.Net.ConnectedEdge>());
            using (var nodes = q.ToComponentDataArray<Game.Net.Node>(Allocator.Temp))
                foreach (var n in nodes) { minX = math.min(minX, n.m_Position.x); maxX = math.max(maxX, n.m_Position.x); minZ = math.min(minZ, n.m_Position.z); maxZ = math.max(maxZ, n.m_Position.z); }
            if (minX > maxX) return l;
            for (float x = minX + radius; x <= maxX; x += step)
                for (float z = minZ + radius; z <= maxZ; z += step)
                {
                    var s = Traffic.Take(new float2(x, z), radius);
                    if (s.vehicles >= 40) l.Add((new Area { center = new GeoPoint(x, z), radius = radius }, s.vehicles));
                }
            return l;
        }
    }

    // =====================================================================================================
    // Runner
    // =====================================================================================================
    public static class LabRunner
    {
        /// <summary>The lab may rewind by loading a save: geist.lab.allowLoad, and the player allows saving and loading (Options → ClaudeCity).</summary>
        static bool LabMayLoad => GeistSettings.LabMayLoad && Player.AllowSaving;

        public static LabRecord Start(ExperimentRequest req, JObject raw = null)
        {
            G.RequireCity();
            raw = raw ?? new JObject();
            if (req.candidate == null)
            {
                if (req.candidateId == null) throw new ApiException(400, "missing candidate or candidateId");
                if (req.issueId == null) throw new ApiException(400, "candidateId needs the issueId it belongs to");
                if (req.dryRun) throw new ApiException(400, "dryRun needs the full candidate (candidateId is looked up while the experiment runs)");
                // the workbench endpoint is a job (it may survey routes first): look the candidate up inside the run
                var pending = new LabRecord { lab = new LabExtras { city = LabStore.CurrentCity() }, exp = new Experiment { id = LabStore.NextId(), issueId = req.issueId, candidateId = req.candidateId, measureArea = req.measureArea, status = ExperimentStatus.Queued, statusText = "looking up the candidate", created = DateTime.Now.ToString("s") } };
                LabStore.Save(pending);
                ApiSystem.Instance.Background(Run(pending, req, raw));
                return pending;
            }
            var rec = Prepare(new LabRecord(), req, raw, req.candidate, raw["candidate"] as JObject);
            if (req.dryRun) return rec;
            LabStore.Save(rec);
            ApiSystem.Instance.Background(Run(rec, req, raw));
            return rec;
        }

        /// <summary>Checks and plans an experiment for a known candidate (throws ApiException 4xx when it can't run).</summary>
        /// <summary>Below this many residents non-traffic experiments run as build-up (see Prepare).</summary>
        public static int EarlyCityPopulation = 10000;
        /// <summary>A change to how traffic flows (controls, junctions, roads replaced): measured even in a young town.</summary>
        static bool TrafficChange(Candidate c) => new[] { "traffic", "optimize-junction", "roundabout", "junction-redesign", "hierarchy", "interchange" }.Any(g => (c.generator ?? "").StartsWith(g))
            || (c.steps?.Count > 0 && c.steps.All(st => (st.path ?? "").StartsWith("/build/traffic-control") || (st.path ?? "").StartsWith("/traffic/") || (st.path ?? "").StartsWith("/build/roundabout") || (st.path ?? "").StartsWith("/build/net/replace")));

        static LabRecord Prepare(LabRecord into, ExperimentRequest req, JObject raw, Candidate cand, JObject rawCand)
        {
            LabPlan p;
            try { p = LabPolicy.PlanRequest(req, raw, cand, rawCand, LabProbe.Measurable); }
            catch (LabRequestException e) { throw new ApiException(e.Status, e.Message, e.Details); }
            // first phase (under 10 000 residents): a young town is too small and noisy to measure single buildings, and every
            // measuring run blocks its area; so everything but traffic is built like build-up (kept unless a bound breaks)
            double population = City(Metrics.Population);
            if (!p.placebo && p.design != Designs.BuildUp && population < EarlyCityPopulation && !TrafficChange(cand))
            { p.design = Designs.BuildUp; p.rollback = "action"; if (!req.settleMinutes.HasValue) p.settleMinutes = LabPolicy.BuildUpSettleMinutes; }
            // from 10 000 residents: traffic area and window sized to the traffic there
            if (p.design != Designs.BuildUp && population >= EarlyCityPopulation && p.metrics.Any(LabProbe.IsTraffic))
            {
                var c0 = new float2(p.area.center.x, p.area.center.z);
                var sc = LabPolicy.ScaleTraffic(p.area.radius, p.measureMinutes, req.measureMinutes.HasValue, population, rr => Traffic.Take(c0, rr).vehicles);
                p.area.radius = sc.radius; p.measureMinutes = sc.window;
            }
            var rec = into;
            rec.exp = rec.exp ?? new Experiment { id = req.dryRun ? "dry-run" : LabStore.NextId(), created = DateTime.Now.ToString("s") };
            var ex = rec.exp;
            ex.issueId = req.issueId ?? cand.issueId; ex.candidateId = cand.id ?? req.candidateId; ex.candidate = cand; ex.measureArea = p.area; ex.metrics = p.metrics;
            ex.status = ExperimentStatus.Queued; ex.statusText = "queued";
            ex.settleMinutes = p.settleMinutes; ex.measureMinutes = p.measureMinutes;
            var lab = rec.lab;
            lab.placebo = p.placebo; lab.design = p.design; lab.rollback = p.rollback; lab.loadType = p.rollback == "load"; lab.overrideReason = p.overrideReason;
            lab.city = LabStore.CurrentCity();
            int failures = LabStore.All().Count(r => r.exp.issueId == rec.exp.issueId && r.exp.issueId != null && r.lab.visible && r.exp.status == ExperimentStatus.RolledBack);
            lab.visible = !p.placebo && LabPolicy.Visible(failures, req.quiet);
            LabPolicy.PlanWindows(p, LabStore.Noise());
            lab.windowsPerArm = p.windowsPerArm; lab.lag = p.lag;
            return rec;
        }

        /// <summary>The workbench's candidate by id: first without a new route survey (fast), then with one.</summary>
        static IEnumerator FetchCandidate(string issueId, string candidateId, JobContext ctx, Action<JObject> got)
        {
            foreach (var survey in new int?[] { 0, null })
            {
                var o = new Sub.Outcome();
                var args = new JObject { ["id"] = issueId }; if (survey.HasValue) args["survey"] = survey.Value;
                yield return Sub.Run("/geist/issue/candidates", args, ctx, o);
                if (!o.Ok) throw new ApiException(o.Error is ApiException ae ? ae.Status : 500, "workbench: " + o.Message);
                var list = JToken.FromObject(o.Result, JsonSerializer.Create(ApiResponse.Settings));
                var c = (list?["candidates"] as JArray)?.OfType<JObject>().FirstOrDefault(x => (string)x["id"] == candidateId);
                if (c != null) { got(c); yield break; }
            }
            got(null);
        }

        /// <summary>Project rule: never the same thing at the same place twice unless the situation measurably changed.
        /// Compares this baseline with the baseline of the last rolled-back try of the same generator here.</summary>
        static string TriedHereUnchanged(LabRecord r, NoiseModel noise)
        {
            var e = r.exp; var m = e.metrics[0];
            var prev = LabStore.All().Where(o => o.exp.id != e.id && o.exp.status == ExperimentStatus.RolledBack && !o.lab.placebo && (o.exp.result?.effect?.Count ?? 0) > 0   // a try that measured nothing wasn't a try
                   
                    && LabPolicy.SameAction(o.exp.candidate, e.candidate)
                    && o.exp.measureArea?.center != null && LabPolicy.Dist(o.exp.measureArea.center, e.measureArea.center) < 150 && o.exp.metrics.Contains(m))
                .FirstOrDefault();
            if (prev == null) return null;
            var a = Arm(prev, "A", m); var b = Arm(r, "A", m);
            if (a.Count == 0 || b.Count == 0) return null;
            var x = Stats.Assess(m, Designs.BeforeAfter, a.Select(w => new Window(w.target)).ToList(), b.Select(w => new Window(w.target)).ToList(), noise, 6);
            return x.significant ? null : $"{prev.exp.id} tried this here and was rolled back; {m} is unchanged since ({x.before:0.###} -> {x.after:0.###}, z {x.z:0.0})";
        }

        /// <summary>Project rule for tearing down quarters, main roads or protected buildings: a big measured problem, lower
        /// rungs exhausted here, a measured gain (the experiment itself) and a safety save (load-type rollback).</summary>
        static string DemolitionRule(LabRecord r)
        {
            var c = r.exp.candidate;
            bool heavy = (c.cost?.demolishedBuildings ?? 0) > 0 && (c.rung >= 4 || (c.affected?.protectedBuildings?.Count ?? 0) > 0);
            if (!heavy) return null;
            var m = r.exp.metrics[0]; var a = Arm(r, "A", m);
            double v = a.Count > 0 ? a.Average(w => w.target) : 0; var f = NoiseModel.Family(m);
            bool big = f == Metrics.TrafficStuckShare ? v >= 0.25 : f == "traffic.badness" ? v >= 0.8 : f == "traffic.delayIndex" ? v >= 0.6 : f.StartsWith(Metrics.ServiceBacklog) ? v >= 20 : true;
            if (!big) return $"protected-building: demolition needs a big measured problem, but {m} is only {v:0.###}";
            bool lowerTried = LabStore.All().Any(o => o.exp.issueId == r.exp.issueId && r.exp.issueId != null && ExperimentStatus.IsFinal(o.exp.status) && o.exp.status != ExperimentStatus.Kept && (o.exp.candidate?.rung ?? 9) < c.rung);
            if (!lowerTried) return "rung5-needs-lower-rungs-exhausted: no lower-rung try for this issue has been measured and failed yet";
            return null;
        }

        // ---------------------------------------------------------------------------------------------------------

        static void Note(LabRecord r, string s) { r.lab.log.Add(DateTime.Now.ToString("HH:mm:ss") + " " + s); Mod.Log.Info($"[lab {r.exp.id}] {s}"); }
        static void Status(LabRecord r, string status, string text) { r.exp.status = status; r.exp.statusText = text; Note(r, status + ": " + text); LabStore.Save(r); }

        /// <summary>POST /geist/experiment/cancel only writes the file: the run checks it before every step that changes the city.</summary>
        static bool CancelRequested(LabRecord r) => LabStore.Load(r.exp.id)?.exp.status == ExperimentStatus.Cancelled;

        static List<Area> Footprint(LabRecord r) => new[] { new Area { center = r.exp.measureArea.center, radius = r.exp.measureArea.radius + r.lab.ring } }.Concat(r.lab.controls).ToList();

        /// <summary>Earlier experiments still running that this one must not overlap with.</summary>
        static string Blocker(LabRecord me)
        {
            foreach (var o in LabStore.All().Where(x => LabStore.Num(x.exp.id) < LabStore.Num(me.exp.id) && !ExperimentStatus.IsFinal(x.exp.status)))
            {
                // with loading switched off (geist.lab.allowLoad=false) nothing rewinds the city, so load-type runs need not run alone
                if (LabMayLoad && (o.lab.loadType || me.lab.loadType)) return $"{o.exp.id} ({(o.lab.loadType ? "it" : "this one")} may rewind the city by loading a save)";
                // build-up experiments measure nothing, so they don't disturb each other; against measuring ones the area rule stays
                if (o.lab.design == Designs.BuildUp && me.lab.design == Designs.BuildUp) continue;
                if (!LabPolicy.Independent(o.exp.measureArea, me.exp.measureArea, LabProbe.LinkShare?.Invoke(o.exp.measureArea, me.exp.measureArea), me.lab.ring)) return $"{o.exp.id} (areas too close)";
            }
            if (LabMayLoad && me.lab.loadType && AutoPilot.Project != null && !((string)AutoPilot.Project["name"] ?? "").StartsWith("lab ")) return "the open project '" + AutoPilot.Project["name"] + "'";
            return null;
        }

        static IEnumerator WaitGame(float minutes)
        {
            var sim = G.Sys<SimulationSystem>(); uint start = sim.frameIndex, frames = (uint)(minutes / 60f * 262144f / 24f);
            AutoPilot.Measuring++;
            try
            {
                if (sim.selectedSpeed <= 0) sim.selectedSpeed = 1;
                yield return new WaitUntil(() => sim.frameIndex - start >= frames, 900);
            }
            finally { AutoPilot.Measuring = math.max(0, AutoPilot.Measuring - 1); }
        }

        /// <summary>Runs the steps in order; outcome.Result = how many were applied (so a refused first step needs no rollback).</summary>
        /// <param name="failures">non-null = keep going after a failed step (build-up: zones don't need the pump); each failure
        /// is added as "step n (path): reason" and outcome.Ok ends false when any failed.</param>
        static IEnumerator Steps(LabRecord r, List<ActionStep> steps, bool dryRun, bool quiet, Sub.Outcome outcome, JobContext ctx, List<string> failures = null)
        {
            outcome.Ok = true; int applied = 0, n = 0; outcome.Result = 0;
            // quiet = no film and no lab lines for these steps only. The lab never switches the camera director
            // globally: the planner builds elsewhere meanwhile, and its work camera must not be taken away.
            try
            {
                foreach (var s in steps)
                {
                    n++;
                    // ids change when a save was loaded: find each object again at its place (ActionStep.idsAt)
                    JObject args; var moved = new List<string>();
                    try { args = LabPolicy.ResolveIds(s, ResolveId, moved); }
                    catch (LabRequestException ex)
                    {
                        outcome.Ok = false; outcome.Error = outcome.Error ?? new ApiException(ex.Status, ex.Message); Note(r, ex.Message);
                        if (failures != null) { failures.Add($"step {n} ({s.path}): {ex.Message}"); continue; }
                        yield break;
                    }
                    foreach (var m in moved) Note(r, m);
                    args.Remove("previous");
                    if (dryRun)
                    {
                        // only endpoints that document dryRun honour it; any other one would build for real
                        var route = Router.Find("POST", s.path);
                        if (route == null) { outcome.Ok = false; outcome.Error = new ApiException(404, "unknown step " + s.path); yield break; }
                        if (!SupportsDryRun(route)) { Note(r, $"dry run: {s.path} has no dryRun, checked when applied"); continue; }
                        args["dryRun"] = true;
                    }
                    if (quiet) args["film"] = false;
                    var o = new Sub.Outcome();
                    yield return TrafficDoctor.Queue(s.path, args, ctx, o);
                    if (!o.Ok || o.Result is JObject jf && (bool?)jf["ok"] == false)
                    {
                        var err = o.Ok ? new ApiException(422, (string)((JObject)o.Result)["error"] ?? (string)((JObject)o.Result)["why"] ?? "ok:false", o.Result) : o.Error;
                        outcome.Ok = false; outcome.Error = outcome.Error ?? err;
                        Note(r, $"{(dryRun ? "dry run of " : "")}{s.path} failed: {err?.Message}");
                        // learning loop: every failed step becomes a map-independent lesson
                        LessonFailed(r, s.path, args, err, dryRun);
                        if (failures != null) { failures.Add($"step {n} ({s.path}): {err?.Message}"); continue; }
                        yield break;
                    }
                    Note(r, $"{(dryRun ? "dry run " : "")}{s.path}: ok");
                    // partly built (e.g. a road upgrade that left narrow spots): say so in the result line, not just "ok"
                    if (!dryRun && o.Result is JObject jp && (bool?)jp["partial"] == true)
                    {
                        string what = $"PARTLY built by {s.path}: {(jp["done"] as JArray)?.Count ?? 0} of {(int?)jp["of"] ?? 0}; not replaced: " + string.Join("; ", (jp["notReplaced"] as JArray ?? new JArray()).Select(t => $"({t["x"]},{t["z"]}) {t["now"]}"));
                        Note(r, what); s_Partial[r.exp.id] = what;
                    }
                    outcome.Result = ++applied;
                    if (!dryRun) LessonFixed(r, s.path, args);
                }
            }
            finally { }
        }

        /// <summary>The id to use now for an object that was at 'at': the old id when it still is that object (alive and
        /// within 8 m), else the nearest object of the same kind within 8 m (node / segment / building / stop), else null:
        /// the step then fails instead of touching some other object.</summary>
        static string ResolveId(string oldId, GeoPoint at, string kind)
        {
            var em = G.EM; var p = new float2(at.x, at.z);
            Entity old = Entity.Null;
            try { old = Ids.Parse(oldId); } catch { }
            float R = LabPolicy.SamePlace;
            if (G.Alive(old) && (em.HasComponent<Game.Net.Edge>(old) ? Query.Scan.DistanceToCurve(old, p) : math.distance(Positions.Of(old).xz, p)) <= R) return oldId;
            Entity best = Entity.Null; float bestD = R + 0.01f;
            void Try(Entity e, float d) { if (d < bestD) { bestD = d; best = e; } }
            if (kind == "node" || kind == "net" || kind == "any")
                foreach (var e in Query.Scan.Nets(p, R + 20, nodes: true))
                {
                    bool node = em.HasComponent<Game.Net.Node>(e), edge = em.HasComponent<Game.Net.Edge>(e);
                    if (kind == "node" && node) Try(e, math.distance(em.GetComponentData<Game.Net.Node>(e).m_Position.xz, p));
                    else if (kind == "net" && edge) Try(e, Query.Scan.DistanceToCurve(e, p));
                    else if (kind == "any" && (node || edge)) Try(e, node ? math.distance(em.GetComponentData<Game.Net.Node>(e).m_Position.xz, p) : Query.Scan.DistanceToCurve(e, p));
                }
            if (kind == "building" || kind == "any") { var b = Query.Scan.BuildingAt(p, R); if (b != Entity.Null) Try(b, 0); }   // inside or within 8 m of its footprint
            if (kind == "stop")
                foreach (var e in Query.Scan.Objects(p, R + 20))
                    if (em.HasComponent<Game.Routes.TransportStop>(e)) Try(e, math.distance(Positions.Of(e).xz, p));
            return best == Entity.Null ? null : Ids.Of(best);
        }

        static Goal Goal()
        {
            try
            {
                var route = Router.Find("GET", "/geist/goal");
                if (route == null || route.IsJob) return null;
                var g = route.Method.Invoke(route.Target, new object[] { new ApiRequest("GET", "/geist/goal", "", "") });
                return g as Goal ?? JToken.FromObject(g).ToObject<Goal>();
            }
            catch { return null; }   // no goal set: Bounds defaults
        }

        static double City(string metric)
        {
            var em = G.EM; var cs = G.Sys<CitySystem>();
            var pop = em.HasComponent<Population>(cs.City) ? em.GetComponentData<Population>(cs.City) : default;
            if (metric == Metrics.Population) return pop.m_Population;
            if (metric == Metrics.Money) return cs.moneyAmount;
            if (metric == Metrics.Happiness) return Stars.FromHappiness(pop.m_AverageHappiness);
            return 0;
        }

        static Measurement M(string metric, double v) => new Measurement { metric = metric, value = (float)v, samples = 1, time = DateTime.Now.ToString("s") };

        // ---------------------------------------------------------------------------------------------------------
        // Lessons (E's /geist/lessons): failures with their cause, and the fix once the same prefab kind works
        // ---------------------------------------------------------------------------------------------------------

        static Route LessonRoute(string method)
        {
            var route = Router.Find(method, "/geist/lessons");
            return route != null && string.Equals(route.Info.Method, method, StringComparison.OrdinalIgnoreCase) ? route : null;
        }

        static void PostLesson(LabRecord r, JObject body)
        {
            var route = LessonRoute("POST");
            if (route == null) { Note(r, "lesson not recorded (no POST /geist/lessons yet): " + (string)body["key"]); return; }
            var req = new ApiRequest("POST", "/geist/lessons", "", body.ToString(Formatting.None));
            try
            {
                if (route.IsJob) ApiSystem.Instance.Background(Sub.Run("/geist/lessons", body, new JobContext(), new Sub.Outcome()));
                else route.Method.Invoke(route.Target, new object[] { req });
                Note(r, "lesson: " + (string)body["key"] + (body["fix"] != null ? " (fix)" : ""));
            }
            catch (Exception ex) { Note(r, "lesson not recorded: " + (ex.InnerException ?? ex).Message); }
        }

        static void LessonFailed(LabRecord r, string path, JObject args, Exception err, bool dryRun)
        {
            try
            {
                var ae = err as ApiException;
                JToken details = ae?.Details == null ? null : ae.Details as JToken ?? JToken.FromObject(ae.Details, JsonSerializer.Create(ApiResponse.Settings));
                var body = LabLessons.ForFailure(path, args, ae?.Status ?? 500, err?.Message, details, LabStore.CurrentCity(),
                    new Dictionary<string, object> { ["dryRun"] = dryRun, ["experiment"] = r.exp.id, ["rung"] = r.exp.candidate?.rung, ["population"] = City(Metrics.Population) });
                PostLesson(r, body);
            }
            catch (Exception ex) { Note(r, "lesson not recorded: " + ex.Message); }
        }

        /// <summary>A step of a prefab kind that failed before now worked: add how (action + argument kinds) to its open lessons.</summary>
        static void LessonFixed(LabRecord r, string path, JObject args)
        {
            try
            {
                string kind = LabLessons.PrefabKind((string)args?["prefab"]);
                var get = LessonRoute("GET");
                if (kind == null || get == null || get.IsJob) return;
                var res = get.Method.Invoke(get.Target, new object[] { new ApiRequest("GET", "/geist/lessons", "status=open&prefabKind=" + Uri.EscapeDataString(kind), "") });
                var tok = JToken.FromObject(res, JsonSerializer.Create(ApiResponse.Settings));
                var open = (tok as JArray ?? tok?["lessons"] as JArray ?? tok?["entries"] as JArray)?.OfType<JObject>()
                    .Where(l => (string)l["prefabKind"] == kind && (string)l["status"] != "rule" && l["fix"]?.Type != JTokenType.Object).ToList();
                if (open == null) return;
                foreach (var l in open) PostLesson(r, new JObject { ["key"] = l["key"], ["fix"] = LabLessons.FixFor(path, args) });
            }
            catch (Exception ex) { Note(r, "lesson fix not recorded: " + (ex.InnerException ?? ex).Message); }
        }

        static bool SupportsDryRun(Route route) => (route.Info.Args ?? "").IndexOf("dryRun", StringComparison.OrdinalIgnoreCase) >= 0;

        static List<ActionStep> UndoSteps(Candidate c) => c.undo != null && c.undo.Count > 0 ? c.undo : Enumerable.Reverse(c.steps ?? new List<ActionStep>()).Select(LabPolicy.Inverse).Where(x => x != null).ToList();

        static IEnumerator Measure(LabRecord r, string arm, int index, Action<LabWindow> got)
        {
            LabWindow w = null;
            // the camera watches what is measured (playtest: "when you're measuring traffic, please put the camera at it");
            // a build action that starts meanwhile frames itself as before
            var dir = ClaudeCity.Director.DirectorSystem.Instance; var ma = r.exp.measureArea;
            if (dir != null && dir.AutoFollow && ma != null) dir.SetFollowTarget(G.Ground(ma.center.x, ma.center.z), Math.Max(150f, ma.radius), pitch: 55);
            yield return LabProbe.Window(r.exp.measureArea, r.lab.ring, r.lab.controls, r.exp.metrics, r.exp.measureMinutes / 60f, x => w = x);
            w.arm = arm; w.index = index;
            r.lab.windows.Add(w);
            var list = arm == "A" ? r.exp.baseline : r.exp.after;
            foreach (var kv in w.target) list.Add(new Measurement { metric = kv.Key, value = (float)kv.Value, samples = 1, area = r.exp.measureArea, gameTime = w.gameTime, time = DateTime.Now.ToString("s"), windowMinutes = w.hours * 60 });
            Note(r, $"window {arm}{index} ({w.gameTime}, {w.vehicles:0} cars): " + string.Join(", ", w.target.Select(kv => $"{kv.Key} {kv.Value:0.###}")) + (w.control.Count > 0 ? " | control " + string.Join(", ", w.control.Select(kv => $"{kv.Key} {kv.Value:0.###}")) : ""));
            LabStore.Save(r);
            got(w);
        }

        static IList<Window> Arm(LabRecord r, string arm, string metric, string where = "target")
        {
            return r.lab.windows.Where(w => w.arm == arm && !w.lowTraffic).Select(w =>
            {
                var src = where == "ring" ? w.ring : w.target;
                if (!src.TryGetValue(metric, out var v)) return (Window?)null;
                double? c = !LabProbe.CityWide(metric) && w.control.TryGetValue(metric, out var cv) ? cv : (double?)null;
                return new Window(v, c, w.gameTime);
            }).Where(x => x.HasValue).Select(x => x.Value).ToList();
        }

        static (List<Assessment> decide, List<Assessment> side) AssessAll(LabRecord r, NoiseModel noise)
        {
            var decide = new List<Assessment>(); var side = new List<Assessment>();
            foreach (var m in r.exp.metrics)
            {
                var a = Arm(r, "A", m); var b = Arm(r, "B", m);
                if (a.Count == 0 || b.Count == 0) continue;
                decide.Add(Stats.Assess(m, r.lab.design, a, b, noise, r.lab.lag));
                if (!LabProbe.CityWide(m) && r.lab.ring > 0)
                {
                    var ra = Arm(r, "A", m, "ring"); var rb = Arm(r, "B", m, "ring");
                    if (ra.Count > 0 && rb.Count > 0) { var s = Stats.Assess(m, r.lab.design, ra, rb, noise, r.lab.lag); s.metric = m + ".ring"; side.Add(s); }
                }
            }
            return (decide, side);
        }

        static void Think(LabRecord r, string text) { if (r.lab.visible && !string.IsNullOrEmpty(text)) Mod.Log.Info("lab: " + text); }

        static string Place(Area a) => !string.IsNullOrEmpty(a.district) ? a.district : $"Around ({a.center.x:0}, {a.center.z:0})";

        static string ProblemLine(LabRecord r)
        {
            var m = r.exp.metrics[0]; var a = Arm(r, "A", m);
            if (a.Count == 0) return null;
            double v = a.Average(x => x.target);
            var f = NoiseModel.Family(m);
            if (f == Metrics.TrafficStuckShare) return $"{v * 100:0} % of cars stuck";
            if (f == "traffic.badness" || f == "traffic.delayIndex") { var s = Arm(r, "A", Metrics.TrafficStuckShare); return s.Count > 0 ? $"{s.Average(x => x.target) * 100:0} % of cars stuck" : $"cars at {(1 - Math.Min(1, v)) * 100:0} % of the speed limit"; }
            if (f.StartsWith(Metrics.ServiceBacklog)) return $"{v:0} {f.Substring(Metrics.ServiceBacklog.Length + 1)} warnings";
            return $"{f} {v:0.##}";
        }

        // ---------------------------------------------------------------------------------------------------------

        static IEnumerator Run(LabRecord r, ExperimentRequest req, JObject raw)
        {
            var ctx = new JobContext(); var e = r.exp; var lab = r.lab; var cand = e.candidate;
            var noise = LabStore.Noise();
            bool changed = false, projectOpened = false;
            IEnumerator body = Body();
            // the body's own exceptions end as 'failed' (and anything applied is undone) instead of vanishing in the background job
            var stack = new Stack<IEnumerator>(); stack.Push(body);
            Exception failure = null;
            while (stack.Count > 0)
            {
                object cur;
                try { if (!stack.Peek().MoveNext()) { stack.Pop(); continue; } cur = stack.Peek().Current; }
                catch (Exception ex) { failure = ex; break; }
                if (cur is IEnumerator n) { stack.Push(n); continue; }
                yield return cur;
            }
            if (failure != null)
            {
                Note(r, "error: " + failure.Message); Mod.Log.Warn($"lab {e.id}: {failure}");
                if (changed) yield return RollBack(r, ctx, "error: " + failure.Message);
                Finish(r, ExperimentStatus.Failed, "failed: " + failure.Message);
            }
            if (projectOpened && ((string)AutoPilot.Project?["name"] ?? "") == "lab " + e.id) { AutoPilot.Project = null; AutoPilot.ReleaseHeld(); }

            // Building the city up: no baseline, no loading for "no effect"; what was built stays, a failed step
            // is reported ("partial"); after settling only harm (money floor, happiness under the goal because of it) removes
            // the change: counter-action first, loading the safety save only as the last resort.
            IEnumerator BuildUp()
            {
                var goal = Goal();
                double pop0 = City(Metrics.Population), money0 = City(Metrics.Money), happy0 = City(Metrics.Happiness);
                e.baseline.AddRange(new[] { M(Metrics.Population, pop0), M(Metrics.Money, money0), M(Metrics.Happiness, happy0) });
                Status(r, ExperimentStatus.Saving, "safety save (only for real harm)");
                e.safetySave = "Stadtgeist safety " + (LabStore.Num(e.id) % 3 + 1);
                var ok = new bool[1];
                yield return LabGame.Save(e.safetySave, ok, s => Note(r, s));
                if (!ok[0]) { Note(r, "warning: safety save failed; harm would be undone by counter-action only"); e.safetySave = null; }
                if (CancelRequested(r)) { Finish(r, ExperimentStatus.Cancelled, "cancelled before building (nothing changed)"); yield break; }
                e.narrationBefore = LabPolicy.LineBefore(Place(e.measureArea), null, cand.title);
                Think(r, e.narrationBefore);
                Status(r, ExperimentStatus.Applying, cand.title);
                var ap = new Sub.Outcome(); var failed = new List<string>();
                changed = true;
                // independent steps go on after one fails (zones don't need the pump); a step that needed a failed one fails itself
                yield return Steps(r, cand.steps, false, !lab.visible, ap, ctx, failed);
                int built = ap.Result as int? ?? 0;
                string partial = failed.Count == 0 ? null : $"{failed.Count} of {cand.steps.Count} step(s) failed: " + string.Join("; ", failed);
                if (partial != null && built == 0)
                {
                    changed = false;
                    e.result = new ExperimentResult { verdict = "rollback", reason = partial };
                    Finish(r, ExperimentStatus.Failed, "nothing was built: " + partial);
                    yield break;
                }
                Status(r, ExperimentStatus.Settling, $"letting the city react ({e.settleMinutes:0} game minutes)");
                yield return WaitGame(e.settleMinutes);
                double pop1 = City(Metrics.Population), money1 = City(Metrics.Money), happy1 = City(Metrics.Happiness);
                e.after.AddRange(new[] { M(Metrics.Population, pop1), M(Metrics.Money, money1), M(Metrics.Happiness, happy1) });
                var effect = new List<MetricDelta>
                {
                    new MetricDelta { metric = Metrics.Population, before = (float)pop0, after = (float)pop1, delta = (float)(pop1 - pop0), relative = pop0 > 0 ? (float)(pop1 / pop0 - 1) : 0, better = pop1 > pop0 },
                    new MetricDelta { metric = Metrics.Money, before = (float)money0, after = (float)money1, delta = (float)(money1 - money0), relative = money0 != 0 ? (float)(money1 / money0 - 1) : 0, better = money1 >= money0 },
                    new MetricDelta { metric = Metrics.Happiness, before = (float)happy0, after = (float)happy1, delta = (float)(happy1 - happy0), better = happy1 >= happy0 },
                };
                string harm = LabPolicy.BuildUpHarm(money1, happy0, happy1, goal?.bounds, (int)pop1);
                if (harm == null)
                {
                    e.result = new ExperimentResult { verdict = partial != null ? "partial" : "keep", reason = (partial != null ? $"built {built} of {cand.steps.Count} steps, kept; " + partial : "built and kept") + $" (build-up: residents {pop0:0} -> {pop1:0}, no harm)", confidence = 1, effect = effect };
                    e.narrationAfter = LabPolicy.Spoken(cand.title) + (pop1 > pop0 ? $": {pop1 - pop0:0} new residents so far." : ": done, the city can grow here now.");
                    Think(r, e.narrationAfter);
                    Finish(r, ExperimentStatus.Kept, e.result.reason);
                    yield break;
                }
                e.result = new ExperimentResult { verdict = "rollback", reason = "build-up step did harm: " + harm, confidence = 1, effect = effect };
                e.narrationAfter = LabPolicy.Spoken(cand.title) + ": that hurt the city, taking it back.";
                Think(r, e.narrationAfter);
                yield return RollBack(r, ctx, e.result.reason);
                Finish(r, ExperimentStatus.RolledBack, e.result.reason);
            }

            IEnumerator Body()
            {
                if (cand == null)
                {
                    JObject rc = null;
                    yield return FetchCandidate(req.issueId, req.candidateId, ctx, x => rc = x);
                    if (rc == null) { Finish(r, ExperimentStatus.Failed, $"no candidate '{req.candidateId}' for issue {req.issueId} (GET /geist/issue/candidates)"); yield break; }
                    try { Prepare(r, req, raw, rc.ToObject<Candidate>(), rc); }
                    catch (ApiException ae) { Finish(r, ExperimentStatus.Failed, ae.Message); yield break; }
                    cand = e.candidate; lab = r.lab;
                    LabStore.Save(r);
                }
                // 1 queue: wait for overlapping or city-rewinding experiments
                string blk;
                while ((blk = Blocker(r)) != null)
                {
                    if (lab.waitingFor != blk) { lab.waitingFor = blk; Status(r, ExperimentStatus.Queued, "waiting for " + blk); }
                    yield return new WaitSeconds(5);
                    if (LabStore.Load(e.id)?.exp.status == ExperimentStatus.Cancelled) { Finish(r, ExperimentStatus.Cancelled, "cancelled while queued"); yield break; }
                }
                lab.waitingFor = null;
                if (lab.loadType) { AutoPilot.Project = new JObject { ["name"] = "lab " + e.id, ["since"] = DateTime.Now.ToString("HH:mm:ss") }; projectOpened = true; }

                // 2 dry run: the steps must be valid before anything is measured (build-up: partial builds are fine, each click is validated)
                if (!lab.placebo && lab.design != Designs.BuildUp)
                {
                    var dry = new Sub.Outcome();
                    yield return Steps(r, cand.steps, true, true, dry, ctx);
                    if (!dry.Ok) { Finish(r, ExperimentStatus.Failed, "dry run failed: " + dry.Message); yield break; }
                }

                if (lab.design == Designs.BuildUp) { yield return BuildUp(); yield break; }

                // 3 control areas (before-after only): where the whole city's rhythm is measured meanwhile
                if (lab.design == Designs.BeforeAfter && e.metrics.Any(m => !LabProbe.CityWide(m) && MetricSpec.For(m).useControl))
                {
                    var t0 = Traffic.Take(new float2(e.measureArea.center.x, e.measureArea.center.z), e.measureArea.radius);
                    var busy = LabStore.All().Where(x => x.exp.id != e.id && !ExperimentStatus.IsFinal(x.exp.status)).SelectMany(Footprint).ToList();
                    lab.controls = LabPolicy.PickControls(e.measureArea, t0.vehicles, LabProbe.Sites(), busy);
                    Note(r, "controls: " + (lab.controls.Count == 0 ? "none found (before-after without controls)" : string.Join("; ", lab.controls.Select(c => $"({c.center.x:0},{c.center.z:0}) r{c.radius:0}"))));
                }

                // 4 baseline
                int k = lab.windowsPerArm;
                for (int i = 0; i < k; i++)
                {
                    Status(r, ExperimentStatus.Baseline, $"baseline window {i + 1}/{k}");
                    LabWindow first = null;
                    if (CancelRequested(r)) { Finish(r, ExperimentStatus.Cancelled, "cancelled during the baseline (nothing changed)"); yield break; }
                    yield return Measure(r, "A", i, w => first = w);
                    if (CancelRequested(r)) { Finish(r, ExperimentStatus.Cancelled, "cancelled during the baseline (nothing changed)"); yield break; }
                    // nothing there yet (an empty map: no people, no traffic, no backlog): a second window of zeros adds nothing
                    if (i == 0 && k > 1 && first != null && first.target.Count > 0 && first.target.Values.All(v => v == 0))
                    {
                        Note(r, "baseline is all zeros (nothing there yet): one baseline window is enough");
                        break;
                    }
                }
                if (r.lab.windows.All(w => w.lowTraffic) && e.metrics.Any(LabProbe.IsTraffic)) { Finish(r, ExperimentStatus.Failed, "too little traffic to judge (under 30 cars in the area); try at a busier time"); yield break; }
                if (!lab.placebo && lab.overrideReason == null)
                {
                    var gate = TriedHereUnchanged(r, noise) is string t ? "tried-here-unchanged: " + t : DemolitionRule(r);
                    if (gate != null) { Finish(r, ExperimentStatus.Failed, "gate " + gate); yield break; }
                }

                // 5 safety save
                if (CancelRequested(r)) { Finish(r, ExperimentStatus.Cancelled, "cancelled before saving (nothing changed)"); yield break; }
                if (!lab.placebo)
                {
                    Status(r, ExperimentStatus.Saving, "safety save");
                    e.safetySave = "Stadtgeist safety " + (LabStore.Num(e.id) % 3 + 1);
                    var ok = new bool[1];
                    yield return LabGame.Save(e.safetySave, ok, s => Note(r, s));
                    if (!ok[0]) { if (lab.loadType) { Finish(r, ExperimentStatus.Failed, "safety save failed and only a load could undo this: not applying"); yield break; } Note(r, "warning: safety save failed, relying on the counter-action"); e.safetySave = null; }
                }

                if (CancelRequested(r)) { Finish(r, ExperimentStatus.Cancelled, "cancelled before applying (nothing changed)"); yield break; }
                // 6 apply (one line before)
                e.narrationBefore = lab.placebo ? null : LabPolicy.LineBefore(Place(e.measureArea), ProblemLine(r), cand.title);
                Think(r, e.narrationBefore);
                if (!lab.placebo)
                {
                    Status(r, ExperimentStatus.Applying, cand.title);
                    var ap = new Sub.Outcome();
                    changed = true;
                    yield return Steps(r, cand.steps, false, !lab.visible, ap, ctx);
                    if (!ap.Ok)
                    {
                        // the mod validates before every click: a refused first step (4xx) built nothing, so nothing to undo
                        bool nothingBuilt = (ap.Result as int? ?? 1) == 0 && ap.Error is ApiException ae && ae.Status >= 400 && ae.Status < 500;
                        if (nothingBuilt) Note(r, "the first step was refused before anything was built: no rollback needed");
                        else yield return RollBack(r, ctx, "a step failed: " + ap.Message);
                        Finish(r, ExperimentStatus.Failed, "applying failed: " + ap.Message); yield break;
                    }
                }

                // 7 settle, measure (crossover: B B, undo, settle, A)
                Status(r, ExperimentStatus.Settling, $"letting traffic find new routes ({e.settleMinutes:0} game minutes)");
                yield return WaitGame(e.settleMinutes);
                int bWindows = lab.design == Designs.Crossover ? 2 : k;
                for (int i = 0; i < bWindows; i++)
                {
                    Status(r, ExperimentStatus.Measuring, $"after window {i + 1}/{bWindows}");
                    yield return Measure(r, "B", i, _ => { });
                }
                if (lab.design == Designs.Crossover)
                {
                    Status(r, ExperimentStatus.Measuring, "switching back for the mirrored window (A B B A)");
                    var u = new Sub.Outcome();
                    yield return Steps(r, UndoSteps(cand), false, true, u, ctx);
                    if (!u.Ok) { yield return RollBack(r, ctx, "the counter-action failed: " + u.Message, forceLoad: true); Finish(r, ExperimentStatus.RolledBack, "counter-action failed, city loaded back"); yield break; }
                    changed = false;
                    yield return WaitGame(e.settleMinutes);
                    yield return Measure(r, "A", 1, _ => { });
                }

                // 8 decide (once more when there is a hint)
                Status(r, ExperimentStatus.Deciding, "comparing with the noise");
                if (e.metrics.Any(LabProbe.IsTraffic) && (r.lab.windows.All(w => w.arm != "A" || w.lowTraffic) || r.lab.windows.All(w => w.arm != "B" || w.lowTraffic)))
                {
                    // e.g. the night came: no judgement possible. A crossover is already back at A; anything else goes back too.
                    if (changed) yield return RollBack(r, ctx, "too little traffic to judge");
                    Finish(r, ExperimentStatus.Failed, "too little traffic to judge (under 30 cars in every window of one arm); try again at a busier time of day");
                    yield break;
                }
                var (decide, side) = AssessAll(r, noise);
                var d = LabPolicy.Decide(decide, side, bWindows, lab.design == Designs.Crossover ? bWindows : k + 2);
                while (d.moreWindows && lab.design == Designs.BeforeAfter)
                {
                    int i = r.lab.windows.Count(w => w.arm == "B");
                    Status(r, ExperimentStatus.Measuring, $"extra after window {i + 1} ({d.reason})");
                    yield return Measure(r, "B", i, _ => { });
                    (decide, side) = AssessAll(r, noise);
                    d = LabPolicy.Decide(decide, side, i + 1, k + 2);
                }
                e.result = new ExperimentResult { verdict = d.verdict == "inconclusive" ? "rollback" : d.verdict, reason = d.reason, confidence = (float)d.confidence, effect = decide.Select(LabPolicy.ToDelta).ToList(), sideEffects = side.Select(LabPolicy.ToDelta).ToList() };
                // the line names stuck cars when measured (everyone sees them), else the first decision metric
                var main = decide.FirstOrDefault(x => x.metric == Metrics.TrafficStuckShare) ?? decide.FirstOrDefault();

                // 9 placebo: no decision to act on, but it teaches the noise model
                if (lab.placebo)
                {
                    foreach (var m in e.metrics)
                    {
                        var a = Arm(r, "A", m); var b = Arm(r, "B", m);
                        if (a.Count > 0 && b.Count > 0) noise.Add(m, lab.design, lab.lag, Stats.PlaceboEffect(m, a, b), a.Count, b.Count);
                    }
                    LabStore.SaveNoise(noise);
                    e.result.rollback = null;
                    bool clean = d.verdict != "keep" && !decide.Any(x => x.worse);
                    // status as a real change with this outcome would end: no effect = rolled back (nothing to undo)
                    Finish(r, clean ? ExperimentStatus.RolledBack : ExperimentStatus.Kept, $"placebo: {(clean ? "no effect, as it should be" : "FALSE ALARM: " + d.reason)}");
                    yield break;
                }

                // 10 keep or roll back (one line after, with a number)
                if (e.result.verdict == "keep")
                {
                    if (lab.design == Designs.Crossover)
                    {
                        var again = new Sub.Outcome();
                        yield return Steps(r, cand.steps, false, !lab.visible, again, ctx);
                        if (!again.Ok) { Finish(r, ExperimentStatus.Failed, "won, but re-applying it failed: " + again.Message); yield break; }
                        changed = true;
                    }
                    e.narrationAfter = LabPolicy.LineAfter(cand.title, main, "keep");
                    // quiet tries show only the winner
                    bool show = true;
                    // a quiet winner is shown with its line only: a camera shot would hold the work camera (Driver.Begin waits for it)
                    if (!lab.visible) lab.visible = true;
                    if (show) Think(r, e.narrationAfter);
                    Finish(r, ExperimentStatus.Kept, d.reason);
                    yield break;
                }
                e.narrationAfter = LabPolicy.LineAfter(cand.title, main, "rollback");
                Think(r, e.narrationAfter);
                if (changed) yield return RollBack(r, ctx, d.reason);
                Finish(r, ExperimentStatus.RolledBack, d.reason);
            }
        }

        /// <summary>Undo: the counter-action when it is clean, else (or when it fails) load the safety save, off camera with a line.</summary>
        static IEnumerator RollBack(LabRecord r, JobContext ctx, string why, bool forceLoad = false)
        {
            var e = r.exp; var cand = e.candidate;
            string how = forceLoad ? "load" : r.lab.rollback;
            if (how == "action" && UndoSteps(cand).Count == 0) { Note(r, "no counter-action known for these steps: loading the safety save"); how = "load"; }
            if (how == "action")
            {
                var u = new Sub.Outcome();
                yield return Steps(r, UndoSteps(cand), false, true, u, ctx);
                if (u.Ok) { e.result = e.result ?? new ExperimentResult { verdict = "rollback", reason = why }; e.result.rollback = "action"; Note(r, "undone by counter-action"); yield break; }
                Note(r, "counter-action failed (" + u.Message + "): loading the safety save");
                how = "load";
            }
            if (!LabMayLoad)
            {
                r.lab.rollbackSkipped = true;
                e.result = e.result ?? new ExperimentResult { verdict = "rollback", reason = why };
                e.result.rollback = "skipped";
                Note(r, "rollback skipped (loading is off: geist.lab.allowLoad=false or the player turned off saving and loading): the change stays");
                yield break;
            }
            if (e.safetySave == null) { Note(r, "no safety save to load: the change stays (journaled as failed rollback)"); yield break; }
            var line = LabPolicy.LineLoad(cand.title);
            if (r.lab.visible) Mod.Log.Info("lab: " + line);
            // every other running experiment measured a city that is about to vanish
            // experiments still queued haven't measured anything yet: they just wait on (the planner needn't start them again)
            foreach (var o in LabStore.All().Where(x => x.exp.id != e.id && !ExperimentStatus.IsFinal(x.exp.status) && x.exp.status != ExperimentStatus.Queued)) { o.exp.status = ExperimentStatus.Cancelled; o.exp.statusText = $"cancelled: {e.id} loaded a save while it was measuring"; LabStore.Save(o); }
            Status(r, ExperimentStatus.Deciding, "loading " + e.safetySave);
            var ok = new bool[1];
            yield return LabGame.Load(e.safetySave, ok, s => Note(r, s));
            e.result = e.result ?? new ExperimentResult { verdict = "rollback", reason = why };
            e.result.rollback = "load";
            Note(r, ok[0] ? "loaded " + e.safetySave : "LOAD FAILED: " + e.safetySave);
        }

        static readonly Dictionary<string, string> s_Partial = new Dictionary<string, string>();
        static void Finish(LabRecord r, string status, string text)
        {
            if (s_Partial.TryGetValue(r.exp.id, out var part)) { text += " | " + part; s_Partial.Remove(r.exp.id); }
            if (r.lab.rollbackSkipped && (status == ExperimentStatus.RolledBack || status == ExperimentStatus.Failed))
            {
                // nothing was undone: say so plainly, in the status, the result and the journal
                text += " | rollback skipped (load disabled): the change stays";
                if (r.exp.result != null) r.exp.result.reason = (r.exp.result.reason ?? "") + " | rollback skipped (load disabled)";
                if (status == ExperimentStatus.RolledBack) status = ExperimentStatus.Kept;
            }
            Status(r, status, text);
            Journal(r);
            var main = r.exp.result?.effect?.FirstOrDefault();
            EventBus.Shared.Raise(EventTypes.ExperimentDone, $"{r.exp.id} {r.exp.status}: {r.exp.candidate?.title} ({text})", r.exp.issueId, main?.relative,
                new JObject { ["status"] = r.exp.status, ["verdict"] = r.exp.result?.verdict, ["placebo"] = r.lab.placebo, ["rollback"] = r.exp.result?.rollback }, r.exp.id);
        }

        /// <summary>Every experiment goes to the planner journal (POST /geist/journal; until then the stub).</summary>
        static void Journal(LabRecord r)
        {
            var e = r.exp; var main = e.result?.effect?.FirstOrDefault();
            var j = new JournalEntry
            {
                kind = JournalKinds.Experiment, domain = e.metrics.Any(LabProbe.IsTraffic) ? Domains.Traffic : e.metrics.Any(m => m.StartsWith("service")) ? Domains.Services : null,
                issueType = e.metrics.Any(LabProbe.IsTraffic) ? "traffic" : "other",
                at = e.measureArea.center, radius = e.measureArea.radius,
                title = (r.lab.placebo ? "Placebo: " : "") + (e.candidate?.title ?? "experiment"),
                reason = (e.result?.reason ?? e.statusText) + (r.lab.overrideReason != null ? " | started despite the workbench's gate: " + r.lab.overrideReason : ""),
                action = new JournalAction { path = e.candidate?.steps?.FirstOrDefault()?.path, summary = e.candidate?.title, level = e.candidate?.rung ?? 0, generator = e.candidate?.generator },
                result = new JournalResult
                {
                    outcome = e.status == ExperimentStatus.Kept ? (r.lab.placebo ? "no-effect" : e.result?.verdict == "partial" ? "partial" : "kept") : e.status == ExperimentStatus.RolledBack ? (e.result?.effect?.Any(x => x.significant) == true ? "rolled-back" : "no-effect") : "failed",
                    metric = main?.metric, before = main?.before ?? 0, after = main?.after ?? 0, delta = main?.delta ?? 0, confidence = e.result?.confidence ?? 0,
                },
                refs = new JournalRefs { issue = e.issueId, candidate = e.candidateId, experiment = e.id },
                tags = new List<string> { "lab", r.lab.design, r.lab.placebo ? "placebo" : "rung-" + (e.candidate?.rung ?? 0) }.Concat(r.lab.rollbackSkipped ? new[] { "rollback-skipped" } : new string[0]).ToList(),
            };
            try
            {
                var route = Router.Find("POST", "/geist/journal");
                if (route != null && !route.IsJob) route.Method.Invoke(route.Target, new object[] { new ApiRequest("POST", "/geist/journal", "", JsonConvert.SerializeObject(j, ApiResponse.Settings)) });
            }
            catch (Exception ex) { Note(r, "journal: " + (ex.InnerException ?? ex).Message); }
        }

        public static void Cancel(string id)
        {
            var r = LabStore.Load(id) ?? throw new ApiException(404, $"no experiment '{id}'");
            if (ExperimentStatus.IsFinal(r.exp.status)) return;
            if (r.exp.status != ExperimentStatus.Queued && r.exp.status != ExperimentStatus.Baseline && r.exp.status != ExperimentStatus.Saving)
                throw new ApiException(409, $"{id} is {r.exp.status}: only experiments that changed nothing yet (queued, baseline, saving) can be cancelled; a running one always ends kept or rolled back");
            var was = r.exp.status;
            r.exp.status = ExperimentStatus.Cancelled; r.exp.statusText = $"cancelled during {was}"; LabStore.Save(r);
        }
    }

    // =====================================================================================================
    // Endpoints
    // =====================================================================================================
    public sealed class LabApi
    {
        static JObject Out(LabRecord r, bool full = true)
        {
            var j = JObject.FromObject(r.exp, JsonSerializer.Create(ApiResponse.Settings));
            j["lab"] = full ? JObject.FromObject(r.lab, JsonSerializer.Create(ApiResponse.Settings)) : new JObject { ["design"] = r.lab.design, ["visible"] = r.lab.visible, ["placebo"] = r.lab.placebo, ["waitingFor"] = r.lab.waitingFor };
            return j;
        }

        [Api("POST /geist/experiment", "Run a candidate as a measured experiment and keep it only if it measurably helps: queue (overlapping areas or a possible city rewind wait), dry run, control areas, baseline windows, safety save, apply (hypothesis line), settle, after windows (crossover A B B A for cheap reversible changes, else before-after against control areas), noise-aware decision incl. the ring around the area, then keep (result line with a number) or roll back (counter-action, or loading the safety save off camera). A candidate without steps (or generator 'placebo') is a placebo: measured the same way, nothing applied, it teaches the noise model. Returns at once (status queued); poll GET /geist/experiment.",
            Args = "issueId; candidateId | candidate (Candidate); metrics; measureArea {center{x,z},radius}; settleMinutes; measureMinutes (window, default 60); dryRun (plan only); quiet (no camera / lines); override + reason (run a gated candidate); design=crossover (placebos only)")]
        object Start(ApiRequest r) => Out(LabRunner.Start(r.Args.ToObject<ExperimentRequest>(), r.Args), false);

        [Api("GET /geist/experiment", "One experiment: status, measurements, result; 'lab' = design, control areas, windows, log.", Args = "id")]
        object Get(ApiRequest r) => Out(LabStore.Load(r.Require("id")) ?? throw new ApiException(404, $"no experiment '{r.Str("id")}'"));

        [Api("GET /geist/experiments", "All experiments, newest first. status=running = not finished yet.", Args = "status (optional: running or an ExperimentStatus); limit (default 50); city=all (default: only the loaded city's experiments)")]
        object List(ApiRequest r) => LabStore.All(r.Str("city") == "all")
            .Where(e => !r.Has("status") || (r.Str("status") == "running" ? !ExperimentStatus.IsFinal(e.exp.status) : e.exp.status == r.Str("status")))
            .Take(r.Int("limit", 50)).Select(e => Out(e, false)).ToList();

        [Api("POST /geist/experiment/cancel", "Cancel a queued experiment (a running one always finishes: kept or rolled back).", Args = "id")]
        object Cancel(ApiRequest r) { LabRunner.Cancel(r.Require("id")); return Out(LabStore.Load(r.Str("id")), false); }

        [Api("GET /geist/lab/noise", "The lab's noise model: typical change of each metric between windows without any change (from placebos), per design and lag.")]
        object Noise(ApiRequest r)
        {
            var n = LabStore.Noise();
            return n.observed.Select(kv => new { key = kv.Key, n = kv.Value.Count, sigma = Math.Round(Stats.RobustStd(kv.Value), 4), mean = Math.Round(kv.Value.Average(), 4) }).OrderBy(x => x.key).ToList();
        }
    }
}
