using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ClaudeCity.Geist.Contracts;
using Newtonsoft.Json.Linq;

// Pure lab decisions (no Unity / Game types): which design, how to roll back, keep or not, who may run in parallel,
// the one-line summary of each step and whether the camera follows it. Tested offline in mod/tests/Geist.Tests.
namespace ClaudeCity.Geist.Lab
{
    /// <summary>A request the lab refuses (status 400 / 422), with details for the caller (whyNot, gate).</summary>
    public sealed class LabRequestException : Exception
    {
        public int Status; public object Details;
        public LabRequestException(int status, string message, object details = null) : base(message) { Status = status; Details = details; }
    }

    /// <summary>What the lab will do with a request: area, metrics, design, rollback, timing.</summary>
    public sealed class LabPlan
    {
        public Area area; public List<string> metrics; public bool placebo; public string design, rollback, overrideReason;
        public float settleMinutes, measureMinutes; public int windowsPerArm, lag; public Candidate candidate;
    }

    public static class LabPolicy
    {
        public static float DefaultWindowMinutes = 60;
        public const float BuildUpSettleMinutes = 120;   // the placebo study: 30-min windows are almost twice as noisy
        static readonly int[] SettleByRung = { 30, 30, 45, 90, 120, 120 };

        static readonly List<string> TrafficDefaults = new List<string> { "traffic.badness", Metrics.TrafficStuckShare, "traffic.turnover", Metrics.TrafficFlow };
        static readonly string[] Services = { "garbage", "deathcare", "healthcare", "police", "fire", "post" };

        /// <summary>Metrics when neither request nor candidate names any: from the issue ("domain:kind:..."), else the
        /// generator. null = the lab can't tell what success would look like (the request is refused).</summary>
        public static List<string> DefaultMetrics(Candidate c, string issueId = null)
        {
            var parts = (issueId ?? c.issueId ?? "").Split(':');
            string domain = parts[0], kind = parts.Length > 1 ? parts[1] : "";
            string svc = Services.FirstOrDefault(x => kind.Contains(x) || (c.generator ?? "").Contains(x) || (c.title ?? "").ToLowerInvariant().Contains(x));
            switch (domain)
            {
                case Domains.Traffic: return TrafficDefaults;
                case Domains.Transit: return new List<string> { "traffic.badness", Metrics.TrafficFlow };
                case Domains.Services: return svc != null ? new List<string> { Metrics.ServiceBacklog + "." + svc } : null;
                case Domains.Happiness: return new List<string> { Metrics.Happiness };
                case Domains.Population: return new List<string> { Metrics.Population };
                case Domains.Economy:
                    return kind.Contains("job") || kind.Contains("unemploy") || kind.Contains("labor") || kind.Contains("worker")
                        ? new List<string> { Metrics.Unemployment } : new List<string> { Metrics.Balance };
                case Domains.Utilities:
                    var icon = kind.Contains("power") || kind.Contains("electric") ? "Electricity" : kind.Contains("sewage") ? "Sewage" : kind.Contains("water") ? "Water" : null;
                    return icon != null ? new List<string> { Metrics.ProblemIcons + "." + icon } : null;
            }
            // no issue domain: the generator says what it is about
            var g = c.generator ?? "";
            if (g.StartsWith("service") || g == "budget") return svc != null ? new List<string> { Metrics.ServiceBacklog + "." + svc } : null;
            if (g == "traffic-doctor" || g == "optimize-junction" || g == "roundabout" || g == "interchange" || g == "junction-redesign" || g == "hierarchy" || g == "source-link" || g == "removal" || g == "traffic-adapter" || g == "placebo")
                return TrafficDefaults;
            return null;
        }

        /// <summary>Slow metrics (backlogs, happiness, money, jobs) move over game days: longer windows and settling.</summary>
        public static bool Slow(string metric) => !metric.StartsWith("traffic.");

        /// <summary>Checks a POST /geist/experiment request for a known candidate and plans it (pure: the game side only adds
        /// the id, the visibility and the noise model). Throws LabRequestException for what can't run. Fills missing
        /// candidate parts (cost, affected, expected, reversible) so nothing later trips over a null.</summary>
        public static LabPlan PlanRequest(ExperimentRequest req, JObject raw, Candidate cand, JObject rawCand, Func<string, bool> measurable)
        {
            if (cand == null) throw new LabRequestException(400, "missing candidate");
            raw = raw ?? new JObject();
            cand.cost = cand.cost ?? new Cost(); cand.affected = cand.affected ?? new Affected(); cand.expected = cand.expected ?? new List<Effect>();
            cand.reversible = cand.reversible ?? Reversibility.Action; cand.metrics = cand.metrics ?? new List<string>();
            if (cand.steps != null && cand.steps.Any(x => x == null || string.IsNullOrEmpty(x.path))) throw new LabRequestException(400, "every step needs a path");
            // the workbench's gates: infeasible or blocked candidates only with override=true plus a reason
            bool feasible = (bool?)rawCand?["feasible"] ?? true, blocked = (bool?)rawCand?["blocked"] ?? false;
            bool ovr = (bool?)raw["override"] == true; string ovrReason = (string)raw["reason"];
            if ((!feasible || blocked) && !(ovr && !string.IsNullOrWhiteSpace(ovrReason)))
                throw new LabRequestException(422, $"candidate {(blocked ? "blocked" : "not feasible")}: {(string)rawCand?["whyNot"] ?? (string)rawCand?["gate"] ?? "no reason given"} (override=true with a reason to run it anyway)",
                    new { whyNot = (string)rawCand?["whyNot"], gate = (string)rawCand?["gate"] });
            // steps the workbench knows will fail (e.g. a shore plant via /build/place): refused like feasible=false, nothing built
            string ktf = null;
            try { ktf = Workbench.Ladder.KnownToFail(cand); } catch { }
            if (ktf != null && !(ovr && !string.IsNullOrWhiteSpace(ovrReason)))
                throw new LabRequestException(422, "candidate not feasible: " + ktf + " (override=true with a reason to run it anyway)", new { whyNot = ktf, gate = "known-to-fail" });
            var area = req.measureArea ?? cand.measureArea ?? throw new LabRequestException(400, "no measureArea (neither in the request nor in the candidate)");
            if (area.center == null || area.radius <= 0) throw new LabRequestException(400, "measureArea needs center and radius");
            area.radius = Math.Max(80, Math.Min(1500, area.radius));
            var metrics = (req.metrics != null && req.metrics.Count > 0 ? req.metrics : cand.metrics.Count > 0 ? cand.metrics : DefaultMetrics(cand, req.issueId))?.Distinct().ToList();
            if (metrics == null || metrics.Count == 0)
                throw new LabRequestException(400, $"no metrics: the lab can't tell what success means for issue '{req.issueId ?? cand.issueId}' / generator '{cand.generator}' (pass metrics, e.g. economy.unemployment, service.backlog.garbage, traffic.stuckShare)");
            var bad = metrics.Where(m => !measurable(m)).ToList();
            if (bad.Count > 0) throw new LabRequestException(400, "can't measure: " + string.Join(", ", bad) + " (no probe for it yet)");
            var p = new LabPlan { area = area, metrics = metrics, candidate = cand };
            p.placebo = cand.generator == "placebo" || cand.steps == null || cand.steps.Count == 0;
            // a placebo is measured like the change it stands in for: before-after unless design=crossover is asked for
            p.design = p.placebo ? ((string)raw["design"] == Designs.Crossover ? Designs.Crossover : Designs.BeforeAfter) : ChooseDesign(cand);
            p.rollback = p.placebo ? null : ChooseRollback(cand);
            // building the city up: no baseline, never loading because nothing measurable happened yet
            if (!p.placebo && IsBuildUp(req.issueId ?? cand.issueId)) { p.design = Designs.BuildUp; p.rollback = "action"; }
            if (ovr && !string.IsNullOrWhiteSpace(ovrReason)) p.overrideReason = ovrReason;
            p.settleMinutes = req.settleMinutes ?? (cand.cost.gameMinutes > 0 ? cand.cost.gameMinutes : SettleByRung[Math.Max(0, Math.Min(5, cand.rung))]);
            p.measureMinutes = Math.Max(30, req.measureMinutes ?? DefaultWindowMinutes);
            // a garbage depot doesn't clear a backlog in an hour: slow metrics get 3-hour windows and at least 6 hours to settle
            if (metrics.All(Slow) && !p.placebo)
            {
                if (!req.measureMinutes.HasValue) p.measureMinutes = 180;
                if (!req.settleMinutes.HasValue) p.settleMinutes = Math.Max(p.settleMinutes, 360);
            }
            // build-up only checks for harm afterwards: two game hours are enough (at 0 residents there is nothing to watch)
            if (p.design == Designs.BuildUp && !req.settleMinutes.HasValue) p.settleMinutes = BuildUpSettleMinutes;
            return p;
        }

        /// <summary>What kind of object an id argument names (from its name): node, net (segment), building, stop, any.</summary>
        public static string IdKind(string arg)
        {
            var a = (arg ?? "").Split('[')[0].ToLowerInvariant();
            if (a == "node" || a == "nodes" || a == "junction") return "node";
            if (a == "segment" || a == "segments" || a == "edge" || a == "edges") return "net";
            if (a == "building" || a == "buildings" || a == "upgradeof" || a == "owner") return "building";
            if (a == "stop" || a == "stops") return "stop";
            return "any";
        }

        /// <summary>
        /// Entity ids change when a save is loaded (ActionStep.idsAt): returns the step's args with every
        /// id listed in idsAt re-resolved at its position. resolve(oldId, at, kind) gives the id to use now (the old one when
        /// it still is the object there) or null. Keys are arg names, "name[i]" for arrays. Throws LabRequestException 409
        /// when an object can't be found again.
        /// </summary>
        public static JObject ResolveIds(ActionStep s, Func<string, GeoPoint, string, string> resolve, List<string> notes = null)
        {
            var args = (JObject)(s.args?.DeepClone() ?? new JObject());
            if (s.idsAt == null || s.idsAt.Count == 0) return args;
            foreach (var kv in s.idsAt)
            {
                string name = kv.Key; int idx = -1;
                int br = name.IndexOf('[');
                if (br > 0 && name.EndsWith("]") && int.TryParse(name.Substring(br + 1, name.Length - br - 2), out var i)) { idx = i; name = name.Substring(0, br); }
                JToken tok = idx >= 0 ? (args[name] as JArray)?.ElementAtOrDefault(idx) : args[name];
                if (tok == null || tok.Type != JTokenType.String) continue;
                string old = (string)tok, now = resolve(old, kv.Value, IdKind(name));
                if (now == null) throw new LabRequestException(409, $"{s.path}: the object {kv.Key}={old} at ({kv.Value.x:0},{kv.Value.z:0}) is gone (after loading a save?)");
                if (now == old) continue;
                if (idx >= 0) ((JArray)args[name])[idx] = now; else args[name] = now;
                notes?.Add($"{s.path}: {kv.Key} {old} -> {now} (same place)");
            }
            return args;
        }

        /// <summary>The same change as before: same generator and the same steps with the same arguments (camera / dry-run
        /// switches ignored). Adding and removing a junction control are different actions.</summary>
        public static bool SameAction(Candidate a, Candidate b)
        {
            if (a == null || b == null || a.generator != b.generator) return false;
            var sa = a.steps ?? new List<ActionStep>(); var sb = b.steps ?? new List<ActionStep>();
            if (sa.Count != sb.Count) return false;
            JObject Clean(JObject o) { var c = (JObject)(o?.DeepClone() ?? new JObject()); foreach (var k in new[] { "film", "previous", "dryRun", "async", "timeoutMs" }) c.Remove(k); return c; }
            return sa.Zip(sb, (x, y) => x.path == y.path && JToken.DeepEquals(Clean(x.args), Clean(y.args))).All(v => v);
        }

        /// <summary>
        /// Traffic measurement sized to the traffic there (from 10 000 residents): an area with few cars grows (x1.5 steps,
        /// up to 600 m) until about 60 cars are in it, and the window gets longer when cars are few (60 min at 120+ cars, up to
        /// 180 min; at least 90 min under 30 000 residents, where traffic comes in small waves). An explicit window stays.
        /// vehiclesAt(radius) = cars in the area right now.
        /// </summary>
        public static (float radius, float window, double vehicles) ScaleTraffic(float radius, float window, bool windowGiven, double population, Func<float, double> vehiclesAt)
        {
            double v = vehiclesAt(radius);
            while (v < 60 && radius < 600) { radius = Math.Min(600, radius * 1.5f); v = vehiclesAt(radius); }
            if (!windowGiven)
            {
                double w = 60 * Math.Sqrt(120 / Math.Max(20, v));
                if (population < 30000) w = Math.Max(w, 90);
                window = (float)(Math.Round(Math.Max(60, Math.Min(180, w)) / 30) * 30);
            }
            return (radius, window, v);
        }

        /// <summary>Windows per arm and the lag between the arms, from the expected effect and the noise.</summary>
        public static void PlanWindows(LabPlan p, NoiseModel noise)
        {
            int settleW = (int)Math.Ceiling(p.settleMinutes / p.measureMinutes);
            var exp1 = p.candidate?.expected?.FirstOrDefault(e => e.metric == p.metrics[0])?.change ?? 0;
            p.windowsPerArm = p.design == Designs.Crossover ? 1 : Math.Max(2, Math.Min(3, Stats.WindowsNeeded(p.metrics[0], p.design, exp1, noise, settleW + 2)));
            p.lag = p.design == Designs.Crossover ? 2 : settleW + p.windowsPerArm;
        }

        // ---------------------------------------------------------------------------------------------------------
        // Design and rollback
        // ---------------------------------------------------------------------------------------------------------

        /// <summary>Issues of building the city up (no residents yet and their causes): such experiments keep what they built.</summary>
        public static readonly string[] BuildUpIssues = { "population:below-goal", "zoning:residential-capacity", "utilities:no-", "traffic:no-roads", "traffic:no-outside-connection" };

        public static bool IsBuildUp(string issueId) => issueId != null && BuildUpIssues.Any(p => issueId.StartsWith(p, StringComparison.OrdinalIgnoreCase)
            && (!p.StartsWith("utilities:no-") || issueId.Contains("-source") || issueId.Contains("-outlet")));

        /// <summary>Harm check after a build-up step: the money floor or the happiness goal broken because of the change
        /// (happiness counts only when it was at or above the goal before and is below it now). null = no harm.</summary>
        public static string BuildUpHarm(double moneyAfter, double happinessBefore, double happinessAfter, Bounds b, int population)
        {
            b = b ?? new Bounds();
            if (moneyAfter < b.minMoney) return $"money {moneyAfter:0} is under the floor {b.minMoney}";
            if (population > 0 && happinessBefore >= b.minHappiness && happinessAfter < b.minHappiness)
                return $"happiness fell under the goal ({happinessBefore:0.0} -> {happinessAfter:0.0} stars, goal {b.minHappiness:0.0})";
            return null;
        }

        /// <summary>Crossover (A B B A) only where undo is a clean, cheap counter-action and the effect shows within a
        /// window or two: settings, junction controls, policies, budgets, small builds. Everything else before-after.</summary>
        public static string ChooseDesign(Candidate c)
        {
            if (c == null) return Designs.BeforeAfter;
            bool cleanUndo = c.reversible == Reversibility.Action && (c.undo != null && c.undo.Count > 0 || InverseKnown(c.steps));
            return cleanUndo && c.rung <= 2 && c.cost.demolishedBuildings == 0 && c.cost.gameMinutes <= 90 ? Designs.Crossover : Designs.BeforeAfter;
        }

        /// <summary>Steps the lab can undo itself without the candidate spelling out the undo.</summary>
        public static bool InverseKnown(List<ActionStep> steps) => steps != null && steps.Count > 0 && steps.All(s => Inverse(s) != null);

        /// <summary>The counter-action of a step, or null when there is none the lab trusts. Settings record their old value
        /// in args.previous (the runner fills it in before applying).</summary>
        public static ActionStep Inverse(ActionStep s)
        {
            if (s == null || s.path == null) return null;
            var a = s.args ?? new Newtonsoft.Json.Linq.JObject();
            Newtonsoft.Json.Linq.JObject With(params (string k, Newtonsoft.Json.Linq.JToken v)[] kv)
            { var o = (Newtonsoft.Json.Linq.JObject)a.DeepClone(); foreach (var p in kv) o[p.k] = p.v; o.Remove("previous"); return o; }
            switch (s.path)
            {
                case "/build/traffic-control":
                    return new ActionStep { path = s.path, args = With(("remove", !(bool?)a["remove"] ?? true)), note = "undo: " + s.note };
                case "/set/policy": case "/policy": case "/economy/policy":
                    if (a["active"] == null) return null;
                    return new ActionStep { path = s.path, args = With(("active", !(bool)a["active"])), note = "undo: " + s.note };
                case "/economy/services": case "/economy/fees": case "/economy/taxes":
                    if (a["previous"] is Newtonsoft.Json.Linq.JObject prev) { var o = (Newtonsoft.Json.Linq.JObject)a.DeepClone(); o.Remove("previous"); o.Merge(prev); return new ActionStep { path = s.path, args = o, note = "undo: " + s.note }; }
                    return null;
                default: return null;
            }
        }

        /// <summary>How a failed or rejected change is undone. Counter-action when the candidate is reversible by action
        /// and the undo steps exist; loading the safety save for demolitions, rebuilds, unknown steps, or when the
        /// counter-action itself failed.</summary>
        public static string ChooseRollback(Candidate c, bool undoFailed = false)
        {
            if (undoFailed) return "load";
            if (c == null) return "load";
            if (c.reversible == Reversibility.Action && (c.undo != null && c.undo.Count > 0 || InverseKnown(c.steps)) && c.cost.demolishedBuildings == 0) return "action";
            return "load";
        }

        // ---------------------------------------------------------------------------------------------------------
        // Decision
        // ---------------------------------------------------------------------------------------------------------

        public sealed class Decision
        {
            public string verdict;        // keep | rollback | inconclusive
            public string reason;
            public double confidence;
            public bool moreWindows;      // worth one more after-window before deciding
        }

        /// <summary>Keep only what measurably helps and hurts nothing around it. 'decide' = the candidate's metrics at the
        /// target; 'side' = the same metrics in the ring around it plus city-wide guards. No clear effect = rollback (a
        /// neutral change still costs money and blocks the place for the next idea), unless more windows can settle it.</summary>
        public static Decision Decide(IList<Assessment> decide, IList<Assessment> side, int windowsAfter, int maxWindows, bool keepIfNeutral = false)
        {
            var d = new Decision();
            if (decide == null || decide.Count == 0) return new Decision { verdict = "inconclusive", reason = "nothing was measured", confidence = 0 };
            // several metrics each get a 5 % chance of a false alarm: raise the bar with their number (Bonferroni-like,
            // 4 metrics -> z 2.5), so a placebo with 4 target and 4 ring metrics still reads "no effect"
            decide = decide.Select(x => Family(x, decide.Count)).ToList();
            side = (side ?? new List<Assessment>()).Select(x => Family(x, side.Count)).ToList();
            var worseSide = (side ?? new List<Assessment>()).Where(x => x.worse).ToList();
            var worse = decide.Where(x => x.worse).ToList();
            var better = decide.Where(x => x.better).ToList();
            var unclear = decide.Where(x => x.verdict == "unclear").ToList();
            if (worse.Count > 0)
                return new Decision { verdict = "rollback", reason = "worse: " + Describe(worse), confidence = worse.Max(x => x.confidence) };
            if (better.Count > 0 && worseSide.Count > 0)
                return new Decision { verdict = "rollback", reason = $"better here ({Describe(better)}) but worse around it ({Describe(worseSide)}): the problem only moved", confidence = worseSide.Max(x => x.confidence) };
            if (better.Count > 0)
                return new Decision { verdict = "keep", reason = "better: " + Describe(better), confidence = better.Max(x => x.confidence) };
            if (unclear.Count > 0 && windowsAfter < maxWindows)
                return new Decision { verdict = "inconclusive", reason = "a hint of an effect (" + Describe(unclear) + "), measuring once more", confidence = unclear.Max(x => x.confidence), moreWindows = true };
            if (keepIfNeutral && worseSide.Count == 0)
                return new Decision { verdict = "keep", reason = "no measurable effect, kept because the plan wants it", confidence = 1 - decide.Max(x => x.confidence) };
            return new Decision { verdict = "rollback", reason = "no effect beyond the noise (" + Describe(decide) + ")", confidence = 1 - decide.Max(x => x.confidence) };
        }

        public static double FamilyZ(int metrics) => Math.Min(2.8, Stats.ZSure + 0.17 * Math.Max(0, metrics - 1));

        static Assessment Family(Assessment a, int metrics)
        {
            double zf = FamilyZ(metrics);
            if (Math.Abs(a.z) >= zf || !(a.better || a.worse)) return a;
            return new Assessment { metric = a.metric, before = a.before, after = a.after, effect = a.effect, relative = a.relative, noise = a.noise, z = a.z, practical = a.practical,
                significant = false, better = false, worse = false, verdict = a.practical && Math.Abs(a.z) >= Stats.ZHint ? "unclear" : "no effect", confidence = a.confidence };
        }

        static string Describe(IEnumerable<Assessment> l) => string.Join(", ", l.Select(x => $"{x.metric} {Pct(x.relative)} (z {x.z.ToString("0.0", CultureInfo.InvariantCulture)})"));
        public static string Pct(double rel) => (rel >= 0 ? "+" : "") + (rel * 100).ToString("0", CultureInfo.InvariantCulture) + " %";

        public static MetricDelta ToDelta(Assessment a) => new MetricDelta
        {
            metric = a.metric, before = (float)a.before, after = (float)a.after, delta = (float)(a.after - a.before),
            relative = (float)a.relative, noise = (float)a.noise, significant = a.significant, better = a.better,
        };

        // ---------------------------------------------------------------------------------------------------------
        // Parallel experiments
        // ---------------------------------------------------------------------------------------------------------

        /// <summary>Extra distance between two experiments' areas so traffic shifting out of one doesn't reach the other.</summary>
        public const float Margin = 400;

        /// <summary>How far an object may be from its idsAt position and still be the same object.</summary>
        public const float SamePlace = 8;

        /// <summary>Two experiments may run at once when their areas (incl. the ring around each) are apart, and - when
        /// route data exists - few trips link them. 'linkShare' = share of trips through A that also pass B (null = unknown).</summary>
        public static bool Independent(Area a, Area b, double? linkShare = null, float ring = 400)
        {
            if (a?.center == null || b?.center == null) return false;
            double d = Dist(a.center, b.center);
            if (d < a.radius + b.radius + 2 * ring + Margin) return false;
            return !(linkShare >= 0.10);
        }

        public static double Dist(GeoPoint p, GeoPoint q) => Math.Sqrt((p.x - q.x) * (p.x - q.x) + (p.z - q.z) * (p.z - q.z));

        /// <summary>Control areas: busy enough to carry the city's daily rhythm, far from the target and from every other
        /// running experiment, at a traffic level like the target's. 'sites' = sampled areas with their vehicle count.</summary>
        public static List<Area> PickControls(Area target, double targetVehicles, IEnumerable<(Area area, double vehicles)> sites, IEnumerable<Area> busy, int want = 2)
        {
            var b = (busy ?? Enumerable.Empty<Area>()).ToList();
            return sites
                .Where(s => s.vehicles >= 40 && Dist(s.area.center, target.center) > target.radius + s.area.radius + 800)
                .Where(s => b.All(x => Dist(s.area.center, x.center) > x.radius + s.area.radius + Margin))
                .OrderBy(s => Math.Abs(Math.Log((s.vehicles + 10) / (targetVehicles + 10))))
                .Take(want).Select(s => s.area).ToList();
        }

        // ---------------------------------------------------------------------------------------------------------
        // One-line summaries and camera
        // ---------------------------------------------------------------------------------------------------------

        /// <summary>Visible failed tries per issue before the lab goes quiet (no camera, no lines) until it has a winner.</summary>
        public const int MaxVisibleFailures = 2;

        public static bool Visible(int visibleFailuresSoFar, bool requestedQuiet) => !requestedQuiet && visibleFailuresSoFar < MaxVisibleFailures;

        /// <summary>One line before: the problem with its number, and what is being tried. English, game only.</summary>
        public static string LineBefore(string place, string problem, string tryWhat)
        {
            var s = string.IsNullOrWhiteSpace(place) ? "" : place.Trim() + ": ";
            if (!string.IsNullOrWhiteSpace(problem)) s += problem.Trim().TrimEnd('.') + ". ";
            return Clip(s + "Trying " + Lower(tryWhat).TrimEnd('.') + ".");
        }

        /// <summary>One line after, always with a number.</summary>
        public static string LineAfter(string tryWhat, Assessment main, string verdict)
        {
            string what = Cap(tryWhat).TrimEnd('.');
            if (main == null) return Clip(what + ": couldn't measure it" + (verdict == "keep" ? ", keeping it." : ", undoing it."));
            string num = $"{Label(main.metric)} {Fmt(main.before, main.metric)} -> {Fmt(main.after, main.metric)} ({Pct(main.relative)})";
            string tail = verdict == "keep" ? "Keeping it!" : main.verdict == "worse" ? "That made it worse, undoing it." : "No real change, undoing it.";
            return Clip($"{what}: {num}. {tail}");
        }

        /// <summary>Line for a rollback by loading the safety save (said while the camera is away).</summary>
        public static string LineLoad(string tryWhat) => Clip($"Rewinding the city to before the {Lower(tryWhat).TrimEnd('.')}, back to the drawing board.");

        static string Label(string metric)
        {
            var m = NoiseModel.Family(metric);
            switch (m)
            {
                case Metrics.TrafficStuckShare: return "stuck cars";
                case "traffic.delayIndex": return "delay";
                case "traffic.badness": return "congestion";
                case Metrics.TrafficFlow: return "cars/h";
                case Metrics.TrafficAvgSpeed: return "speed";
                case Metrics.TrafficJunctionWait: return "waiting at junctions";
                case Metrics.Happiness: return "happiness";
                case Metrics.Balance: return "monthly balance";
                default: return m.StartsWith(Metrics.ServiceBacklog) ? m.Substring(Metrics.ServiceBacklog.Length).TrimStart('.') + " backlog"
                              : m.StartsWith(Metrics.ProblemIcons) ? m.Substring(Metrics.ProblemIcons.Length).TrimStart('.') + " warnings" : m;
            }
        }
        static string Fmt(double v, string metric)
        {
            var m = NoiseModel.Family(metric);
            var ci = CultureInfo.InvariantCulture;
            if (m == Metrics.TrafficStuckShare || m == "traffic.delayIndex") return (v * 100).ToString("0", ci) + " %";
            if (m == Metrics.Happiness) return v.ToString("0.0", ci);
            if (Math.Abs(v) >= 10000) return (v / 1000).ToString("0", ci) + "k";
            return v.ToString(Math.Abs(v) < 10 ? "0.00" : "0", ci);
        }
        /// <summary>Viewers don't read entity ids or coordinates: "set none at junction 1207952:3 (-4504,-201)" -> "set none at junction".</summary>
        public static string Spoken(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            s = System.Text.RegularExpressions.Regex.Replace(s, @"\s*\(\s*-?\d+(\.\d+)?\s*,\s*-?\d+(\.\d+)?\s*\)", "");
            s = System.Text.RegularExpressions.Regex.Replace(s, @"\s*\b\d+:\d+\b", "");
            return System.Text.RegularExpressions.Regex.Replace(s, @"\s{2,}", " ").Trim();
        }
        static string Lower(string s) { s = Spoken(s); return string.IsNullOrEmpty(s) ? "a change" : char.ToLowerInvariant(s[0]) + s.Substring(1); }
        static string Cap(string s) { s = Spoken(s); return string.IsNullOrEmpty(s) ? "The change" : char.ToUpperInvariant(s[0]) + s.Substring(1); }
        static string Clip(string s) => s.Length <= 140 ? s : s.Substring(0, 137) + "...";
    }
}
