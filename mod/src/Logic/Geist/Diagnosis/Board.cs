using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using ClaudeCity.Geist.Contracts;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Diagnosis
{
    /// <summary>
    /// The problem board: keeps the latest answer of every supplier, turns them into one ranked list of problems with
    /// causes, keeps each problem's history across updates (and after it is solved), and raises debounced events for the
    /// conductor. Pure: the caller passes the in-game hour and the clock strings.
    /// </summary>
    public sealed class Board
    {
        public Goal goal = new Goal { population = 10000 };
        /// <summary>Money must last this many in-game days at the current trend, else the money bound counts as broken.</summary>
        public double MinRunwayDays = 30;
        public readonly EventBus Bus;
        readonly Dictionary<string, JToken> m_Sources = new Dictionary<string, JToken>();
        readonly Dictionary<string, double> m_SourceHour = new Dictionary<string, double>();
        readonly Dictionary<string, Problem> m_Open = new Dictionary<string, Problem>();
        readonly Dictionary<string, int> m_Missed = new Dictionary<string, int>();
        readonly Dictionary<string, (JToken data, string sig, List<Problem> ps)> m_Ingested = new Dictionary<string, (JToken, string, List<Problem>)>();
        readonly List<Problem> m_Resolved = new List<Problem>();
        public double LastHour = double.NaN;
        public string LastGameTime, LastTime;

        public const int MaxResolved = 300, MaxHistory = 48;
        /// <summary>Evaluations a problem must be missing before it counts as solved (one noisy reading doesn't close it).</summary>
        public const int ResolveAfterMisses = 2;

        public Board(EventBus bus = null) { Bus = bus ?? EventBus.Shared; }

        public void Set(string source, JToken data, double hour) { m_Sources[source] = data; m_SourceHour[source] = hour; }
        public JToken Source(string s) => m_Sources.TryGetValue(s, out var t) ? t : null;
        public IReadOnlyDictionary<string, double> SourceHours => m_SourceHour;
        public IEnumerable<Problem> Open => m_Open.Values;
        public IEnumerable<Problem> Resolved => m_Resolved;
        public Problem Get(string id) => m_Open.TryGetValue(id, out var p) ? p : m_Resolved.LastOrDefault(r => r.id == id);

        /// <summary>Everything the stored sources say right now, linked and scored; updates history and raises events.</summary>
        public List<Problem> Evaluate(double hour, string gameTime = null, string time = null)
        {
            time = time ?? DateTime.Now.ToString("s");
            // ponytail: re-ingests every stored answer each time (pure JSON work, a few ms); the expensive part, asking the
            // game, is what the collector spreads out. Cache per source if this ever shows up in GET /perf.
            var ictx = new Ingest.Ctx { targetPopulation = goal?.population ?? 10000, minHappiness = Stars.ToHappiness(goal?.bounds?.minHappiness ?? 4), minRunwayDays = MinRunwayDays, population = PopulationNow(), moneyHistory = Source(Ingest.MoneyHistory), populationHistory = Source(Ingest.PopulationHistory) };
            foreach (var s in m_Sources.Keys) ictx.present.Add(s);
            // ingest only what changed: a source's problems are cached until its answer or the context it reads changes
            string ctxSig = $"{ictx.population}|{ictx.targetPopulation}|{ictx.minHappiness}|{ictx.minRunwayDays}|{RuntimeHelpers.GetHashCode(ictx.moneyHistory)}|{RuntimeHelpers.GetHashCode(ictx.populationHistory)}";
            string presentSig = string.Join(",", m_Sources.Keys.OrderBy(k => k, StringComparer.Ordinal));
            var fresh = new List<Problem>();
            foreach (var kv in m_Sources)
            {
                string sig = Ingest.ContextFree.Contains(kv.Key) ? "" : kv.Key == Ingest.Audit ? presentSig : ctxSig;
                if (!m_Ingested.TryGetValue(kv.Key, out var c) || !ReferenceEquals(c.data, kv.Value) || c.sig != sig)
                    m_Ingested[kv.Key] = c = (kv.Value, sig, Ingest.From(kv.Key, kv.Value, ictx));
                fresh.AddRange(c.ps.Select(p => p.Copy()));
            }
            if (goal?.bounds != null && !goal.bounds.moneyStable) foreach (var p in fresh.Where(p => p.kind == "money-falling" && p.tier == Tier.Limit)) p.tier = Tier.Goal;
            fresh = fresh.GroupBy(p => p.id).Select(g => g.OrderByDescending(p => p.confidence).First()).ToList();
            Causes.Apply(fresh, new Causes.Ctx
            {
                labor = Source(Ingest.Labor), demand = Source(Ingest.Demand), services = Source(Ingest.ServiceSenses), resources = Source(Ingest.Resources),
                utilities = Source(Ingest.Utilities), upkeep = Source(Ingest.Upkeep), population = PopulationNow(), targetPopulation = goal?.population ?? 10000,
                recentJams = m_Resolved.Where(r => Causes.IsJam(r) && r.kind != "corridor" && hour - r.lastHour <= 48).ToList(),
            });
            Causes.PickPrimary(fresh);

            var newIds = new List<string>();
            foreach (var p in fresh)
            {
                if (m_Open.TryGetValue(p.id, out var old)) { p.firstHour = old.firstHour; p.firstSeen = old.firstSeen; p.history = old.history; }
                else
                {
                    var back = m_Resolved.FindLastIndex(r => r.id == p.id);
                    if (back >= 0) { var r = m_Resolved[back]; p.firstHour = r.firstHour; p.firstSeen = r.firstSeen; p.history = r.history; p.evidence.Add($"came back (was solved at {r.lastSeen})"); m_Resolved.RemoveAt(back); }
                    else { p.firstHour = hour; p.firstSeen = time; }
                    newIds.Add(p.id);
                }
                p.lastHour = hour; p.lastSeen = time; p.trend = Trend(p, hour);
            }
            Score(fresh, PopulationNow());
            ActionPolicy.Mark(fresh, PopulationNow(), EffectivePolicy(), m_Policy);
            foreach (var p in fresh)
            {
                var last = p.history.LastOrDefault();
                if (last == null || hour - last.hour >= 0.25) p.history.Add(new Sample { hour = Math.Round(hour, 2), time = time, gameTime = gameTime, severity = Math.Round(p.severity * 100, 1), priority = Math.Round(p.priority, 1), magnitude = Math.Round(p.Magnitude, 1) });
                if (p.history.Count > MaxHistory) p.history.RemoveAt(0);
            }

            // solved: missing for a few evaluations in a row
            var now = fresh.ToDictionary(p => p.id);
            var resolvedNow = new List<Problem>();
            foreach (var old in m_Open.Values.ToList())
            {
                if (now.ContainsKey(old.id)) { m_Missed.Remove(old.id); continue; }
                int miss = (m_Missed.TryGetValue(old.id, out var m) ? m : 0) + 1;
                if (miss < ResolveAfterMisses) { m_Missed[old.id] = miss; now[old.id] = old; continue; }   // keep it one more round
                m_Missed.Remove(old.id); old.state = "resolved"; m_Resolved.Add(old); resolvedNow.Add(old);
                if (m_Resolved.Count > MaxResolved) m_Resolved.RemoveAt(0);
            }
            m_Open.Clear();
            foreach (var p in now.Values) { if (p.causeId != null && !now.ContainsKey(p.causeId)) p.causeId = null; m_Open[p.id] = p; }
            foreach (var p in m_Open.Values) p.symptoms = m_Open.Values.Where(s => s.causeId == p.id).Select(s => s.id).ToList();
            CapSymptoms();
            LastHour = hour; LastGameTime = gameTime; LastTime = time;
            Events(hour, gameTime, newIds, resolvedNow);
            return Ranked();
        }

        readonly ActionPolicy.State m_Policy = new ActionPolicy.State();
        /// <summary>The goal's policy with target and sprint start taken from the goal population.</summary>
        public Policy EffectivePolicy()
        {
            var p = goal?.policy ?? new Policy();
            int target = goal?.population ?? p.target;
            if (goal?.policy == null || p.target != target) { p = Newtonsoft.Json.JsonConvert.DeserializeObject<Policy>(Newtonsoft.Json.JsonConvert.SerializeObject(p)); p.target = target; p.sprintFrom = (int)(0.85 * target); }
            return p;
        }

        double PopulationNow() => (double?)Source(Ingest.City)?["population"] ?? 0;

        /// <summary>Roots (no primary cause) by priority; their symptoms hang below them.</summary>
        public List<Problem> Ranked() => m_Open.Values.Where(p => p.causeId == null).OrderByDescending(p => p.priority).ToList();

        /// <summary>Relative change of magnitude per in-game day, from the history of the last two days (0 if too short).</summary>
        static double Trend(Problem p, double hour)
        {
            var then = p.history.FirstOrDefault(h => hour - h.hour <= 48 && hour - h.hour >= 3);
            if (then == null) return 0;
            double days = (hour - then.hour) / 24;
            double rel = (p.Magnitude - then.magnitude) / Math.Max(1, then.magnitude) / days;
            return Math.Round(Math.Max(-1, Math.Min(2, rel)), 2);
        }

        // -------------------------------------------------------------------------------------------------------------
        // Priority
        // -------------------------------------------------------------------------------------------------------------
        public const double TierStep = 1000;

        /// <summary>
        /// priority = 1000 x tier + score; score = 1000 x severity x reach x trend x confidence x (0.5 + 0.5 solvability), capped at 999.
        /// tier = the highest tier the problem threatens itself or through what it causes; reach includes its symptoms' reach.
        /// </summary>
        public static void Score(List<Problem> ps, double population)
        {
            var reach = new Dictionary<string, Reach>(); var tier = new Dictionary<string, Tier>();
            var bySymptomOf = ps.Where(s => s.causeId != null).ToLookup(s => s.causeId);
            (Reach, Tier) Agg(Problem p, int depth)
            {
                if (reach.TryGetValue(p.id, out var r)) return (r, tier[p.id]);
                r = new Reach { citizens = p.reach.citizens, trips = p.reach.trips, buildings = p.reach.buildings }; var t = p.tier;
                if (depth < 12)
                    foreach (var s in bySymptomOf[p.id])
                    {
                        var (sr, st) = Agg(s, depth + 1);
                        double c = s.causes.First(l => l.id == p.id).confidence;
                        r.citizens += sr.citizens * c; r.trips += sr.trips * c; r.buildings += sr.buildings * c;
                        if (st > t) t = st;
                    }
                reach[p.id] = r; tier[p.id] = t; return (r, t);
            }
            double scale = Math.Log10(1 + Math.Max(population, 1000));
            foreach (var p in ps)
            {
                var (r, t) = Agg(p, 0);
                p.effectiveTier = t;
                double reachF = Math.Max(0.05, Math.Min(1, Math.Log10(1 + r.People) / scale));
                double trendF = Math.Max(0.5, Math.Min(2, 1 + p.trend));
                double solvF = 0.5 + 0.5 * p.solvability;
                p.score = Math.Min(999, 1000 * p.severity * reachF * trendF * p.confidence * solvF);
                p.priority = Math.Round(TierStep * (int)t + p.score, 1);
                p.formula = $"{(int)t} x 1000 ({t}{(t != p.tier ? " through what it causes" : "")}) + 1000 x severity {p.severity:0.##} x reach {reachF:0.##} ({r.People:0} people) x trend {trendF:0.##} x confidence {p.confidence:0.##} x solvability {solvF:0.##} = {p.priority:0.#}";
            }
        }

        /// <summary>A symptom never ranks above its cause: the board's order then reads cause first.</summary>
        void CapSymptoms()
        {
            double Cap(Problem p, int depth)
            {
                if (p.causeId == null || depth > 12 || !m_Open.TryGetValue(p.causeId, out var c)) return p.priority;
                double max = Cap(c, depth + 1) - 0.1;
                if (p.priority > max) { p.formula += $"; capped at {max:0.#} below its cause"; p.priority = Math.Round(max, 1); }
                return p.priority;
            }
            foreach (var p in m_Open.Values) Cap(p, 0);
        }

        // -------------------------------------------------------------------------------------------------------------
        // Events for the conductor (debounced)
        // -------------------------------------------------------------------------------------------------------------
        string m_Top, m_TopCandidate; int m_TopCandidateSeen;
        readonly Dictionary<string, int> m_BoundSeen = new Dictionary<string, int>();
        readonly HashSet<string> m_BoundActive = new HashSet<string>();
        readonly HashSet<string> m_Announced = new HashSet<string>();
        double m_PathEventAt = double.NegativeInfinity, m_PathBaseline = double.NaN;
        readonly Dictionary<string, (double hour, double magnitude)> m_RisingAt = new Dictionary<string, (double, double)>();
        /// <summary>Event type for a problem that doubled within a day (new enum value, listed in contracts.md).</summary>
        public const string IssueRising = "issue.rising";
        public const double RisingMinPeople = 200;
        /// <summary>A new #1 must lead this many evaluations in a row (and beat the old #1 by 10 %); a bound must be broken this many in a row.</summary>
        public const int TopConfirm = 2, BoundConfirm = 2;

        void Events(double hour, string gameTime, List<string> newIds, List<Problem> resolvedNow)
        {
            var ranked = Ranked();
            var top = ranked.FirstOrDefault();
            if (top != null && top.id != m_Top)
            {
                if (top.id == m_TopCandidate) m_TopCandidateSeen++; else { m_TopCandidate = top.id; m_TopCandidateSeen = 1; }
                bool oldGone = m_Top == null || !m_Open.TryGetValue(m_Top, out var old) || old.causeId != null;
                bool clearlyWorse = oldGone || top.priority > m_Open[m_Top].priority * 1.1;
                if (m_TopCandidateSeen >= TopConfirm && clearlyWorse)
                {
                    m_Top = top.id; m_TopCandidate = null;
                    Bus.Raise(EventTypes.TopIssueChanged, $"Top problem now: {top.title}", top.id, (float)top.priority, gameTime: gameTime);
                }
            }
            else m_TopCandidate = null;

            // new problems that matter at once: goal or bound tier, announced once per id
            foreach (var id in newIds)
                if (m_Open.TryGetValue(id, out var p) && p.causeId == null && p.effectiveTier >= Tier.Goal && m_Announced.Add(id))
                    Bus.Raise(EventTypes.IssueNew, $"New problem: {p.title}", id, (float)p.priority, gameTime: gameTime);
            foreach (var p in resolvedNow.Where(p => m_Announced.Remove(p.id) || p.id == m_Top))
                Bus.Raise(EventTypes.IssueResolved, $"Solved: {p.title}", p.id, gameTime: gameTime);
            if (m_Top != null && !m_Open.ContainsKey(m_Top)) m_Top = null;

            // F1: a problem that at least doubled within 3..24 game hours wakes the conductor long before it is huge. Only real
            // size (>= 200 people, +100), only when its root cause is in the top 10, one per evaluation; again for the same root only
            // after 6 game hours or once it doubled again since the last event.
            var top10 = ranked.Take(10).ToList(); double cut = top10.Count == 10 ? top10[9].priority : double.NegativeInfinity;
            Problem RootOf(Problem p) { for (int i = 0; i < 12 && p.causeId != null && m_Open.TryGetValue(p.causeId, out var c); i++) p = c; return p; }
            var rise = m_Open.Values.Where(p => p.reach.People >= RisingMinPeople && !m_Missed.ContainsKey(p.id))
                .Select(p => (p, then: p.history.FirstOrDefault(h => hour - h.hour <= 24 && hour - h.hour >= 3), root: RootOf(p)))
                .Where(x => x.then != null && x.then.magnitude > 0 && x.p.Magnitude >= 2 * x.then.magnitude && x.p.Magnitude - x.then.magnitude >= 100 && x.root.priority >= cut
                         && !(m_RisingAt.TryGetValue(x.root.id, out var last) && hour - last.hour < 6 && x.p.Magnitude < 2 * last.magnitude))
                .OrderByDescending(x => x.p.Magnitude / x.then.magnitude).FirstOrDefault();
            if (rise.p != null)
            {
                m_RisingAt[rise.root.id] = (hour, rise.p.Magnitude);
                Bus.Raise(IssueRising, $"Getting worse fast: {rise.p.title} (x{rise.p.Magnitude / rise.then.magnitude:0.0} in {hour - rise.then.hour:0} game hours)" + (rise.root != rise.p ? $"; cause: {rise.root.title}" : ""),
                    rise.root.id, (float)Math.Round(rise.p.Magnitude / rise.then.magnitude, 2), JObject.FromObject(new { symptom = rise.p.id, cause = rise.root.id }), gameTime: gameTime);
            }

            // bounds: problems whose own tier is Limit; broken after BoundConfirm readings in a row, healed after BoundConfirm misses
            var broken = m_Open.Values.Where(p => p.tier == Tier.Limit && !m_Missed.ContainsKey(p.id)).ToDictionary(p => p.id);
            foreach (var id in broken.Keys)
            {
                m_BoundSeen[id] = Math.Max(0, m_BoundSeen.TryGetValue(id, out var n) ? n : 0) + 1;
                if (m_BoundSeen[id] >= BoundConfirm && m_BoundActive.Add(id))
                {
                    var p = broken[id]; bool happy = p.domain == Domains.Happiness;
                    double avg = (double?)Source(Ingest.Happiness)?["averageHappiness"] ?? 0;
                    Bus.Raise(EventTypes.BoundViolated, p.title, id, happy ? (float)Math.Round(Stars.FromHappiness((float)avg), 2) : (float?)((double?)Source(Ingest.Budget)?["money"] ?? 0),
                        JObject.FromObject(happy ? (object)new { bound = "minHappiness", limit = goal?.bounds?.minHappiness ?? 4, gameHappiness = avg } : new { bound = "moneyStable", limit = goal?.bounds?.minMoney ?? 0 }), gameTime: gameTime);
                }
            }
            foreach (var id in m_BoundSeen.Keys.ToList().Where(id => !broken.ContainsKey(id)))
            {
                if (!m_BoundActive.Contains(id)) { m_BoundSeen.Remove(id); continue; }
                m_BoundSeen[id] = Math.Min(0, m_BoundSeen[id]) - 1;
                if (m_BoundSeen[id] <= -BoundConfirm) { m_BoundActive.Remove(id); m_BoundSeen.Remove(id); Bus.Raise(EventTypes.IssueResolved, $"Bound holds again: {id}", id, gameTime: gameTime); }
            }

            // pathfinding failures (senses): rate at least doubled over its baseline, at most one event per 2 in-game hours
            var pf = Source(Ingest.Pathfinding);
            if (pf != null)
            {
                double rate = (double?)pf["failuresPerHour"] ?? 0;
                double baseline = double.IsNaN(m_PathBaseline) ? rate : m_PathBaseline;
                m_PathBaseline = double.IsNaN(m_PathBaseline) ? rate : m_PathBaseline + (rate - m_PathBaseline) * 0.1;   // slow average of earlier readings
                if (rate >= Math.Max(20, 2 * baseline) && hour - m_PathEventAt >= 2)
                {
                    m_PathEventAt = hour;
                    var worst = m_Open.Values.Where(p => p.kind == "pathfind-failures").OrderByDescending(p => p.reach.trips).FirstOrDefault();
                    Bus.Raise(EventTypes.PathfindSpike, $"{rate:0} failed routes per hour (usually {baseline:0})" + (worst?.at != null ? $", most around ({worst.at.x:0},{worst.at.z:0})" : ""), worst?.id, (float)rate,
                        JObject.FromObject(new { baselinePerHour = baseline }), gameTime: gameTime);
                }
            }
        }

        // -------------------------------------------------------------------------------------------------------------
        // Output: the contract's IssueBoard
        // -------------------------------------------------------------------------------------------------------------
        /// <summary>The top 'limit' root problems, each followed by its symptoms (all levels), as contract Issues ordered by priority.</summary>
        public IssueBoard ToBoard(int limit = 20, string domain = null, bool includeResolved = false)
        {
            var pick = new List<Problem>();
            void Add(Problem p, int depth) { if (pick.Contains(p)) return; pick.Add(p); if (depth < 12) foreach (var s in m_Open.Values.Where(s => s.causeId == p.id)) Add(s, depth + 1); }
            foreach (var r in Ranked().Where(r => domain == null || r.domain == domain || m_Open.Values.Any(s => s.causeId == r.id && s.domain == domain)).Take(Math.Max(1, limit))) Add(r, 0);
            var ids = new HashSet<string>(pick.Select(p => p.id));
            // causes first (their order = priority), then every symptom below the last cause: the first N issues are N different
            // problems. A symptom's own rating stays in its evidence (geist/scoring); its priority here is the board order.
            var roots = pick.Where(p => p.causeId == null || !ids.Contains(p.causeId)).OrderByDescending(p => p.priority).ToList();
            var syms = pick.Except(roots).OrderByDescending(p => p.priority).ToList();
            var issues = roots.Select(p => ToIssue(p, ids)).ToList();
            float floor = issues.Count > 0 ? issues.Min(i => i.priority) : 0;
            for (int k = 0; k < syms.Count; k++) { var i = ToIssue(syms[k], ids); i.priority = (float)Math.Round(Math.Min(i.priority, floor - 0.1 - 0.01 * k), 2); issues.Add(i); }
            foreach (var i in issues) i.symptoms = issues.Where(s => s.causedBy.Any(c => c.issueId == i.id)).Select(s => s.id).ToList();
            if (includeResolved) issues.AddRange(m_Resolved.AsEnumerable().Reverse().Take(50).Select(p => ToIssue(p, new HashSet<string>())));
            return new IssueBoard { time = LastTime, gameTime = LastGameTime, goal = goal, issues = issues };
        }

        public static Issue ToIssue(Problem p, HashSet<string> onBoard)
        {
            var i = new Issue
            {
                id = p.id, domain = p.domain, kind = p.kind, title = p.title,
                where = p.at == null ? null : new Area { center = new GeoPoint((float)Math.Round(p.at.x), (float)Math.Round(p.at.z)), radius = (float)Math.Round(p.at.radius) },
                severity = (float)Math.Round(p.severity * 100, 1),
                reach = new Contracts.Reach { citizens = (int)Math.Round(p.reach.citizens), trips = (int)Math.Round(p.reach.trips), buildings = (int)Math.Round(p.reach.buildings) },
                trend = TrendPerHour(p), solvability = (float)p.solvability, confidence = (float)p.confidence, priority = (float)p.priority,
                status = p.state == "resolved" ? IssueStatus.Resolved : IssueStatus.Open, boundViolated = p.tier == Tier.Limit,
                causedBy = p.causes.Where(l => onBoard.Contains(l.id)).OrderByDescending(l => l.id == p.causeId).ThenByDescending(l => l.confidence)
                    .Select(l => new CauseLink { issueId = l.id, confidence = (float)l.confidence, rule = l.rule, reason = l.why }).ToList(),
                evidence = p.evidence.Distinct().Take(8).Select(e => new Evidence { source = p.source, fact = e }).ToList(),
                history = p.history.Select(h => new IssueSample { time = h.time, gameTime = h.gameTime, severity = (float)h.severity }).ToList(),
                firstSeen = p.firstSeen, lastSeen = p.lastSeen, act = p.act, actReason = p.actReason,
            };
            if (p.remedy != null) i.evidence.Add(new Evidence { source = p.source, fact = "suggested fix: " + p.remedy });
            i.evidence.Add(new Evidence { source = "geist/scoring", fact = p.formula, value = (float)p.priority, metric = "priority" });
            return i;
        }

        /// <summary>Contract trend: severity change (0..100) per game hour over the stored history.</summary>
        static float TrendPerHour(Problem p)
        {
            var a = p.history.FirstOrDefault(h => p.lastHour - h.hour <= 48); var b = p.history.LastOrDefault();
            if (a == null || b == null || b.hour - a.hour < 1) return 0;
            return (float)Math.Round((b.severity - a.severity) / (b.hour - a.hour), 2);
        }

        // -------------------------------------------------------------------------------------------------------------
        // Survive a Logic hot reload (the game side keeps this string in AppDomain data)
        // -------------------------------------------------------------------------------------------------------------
        public string Export() => Newtonsoft.Json.JsonConvert.SerializeObject(new
        {
            open = m_Open.Values, resolved = m_Resolved.Skip(Math.Max(0, m_Resolved.Count - 100)),   // raw is [JsonIgnore]
            top = m_Top, announced = m_Announced, bounds = m_BoundActive,
        });

        public void Import(string json)
        {
            if (string.IsNullOrEmpty(json)) return;
            var j = JObject.Parse(json);
            foreach (var p in (j["open"] as JArray ?? new JArray()).Select(t => t.ToObject<Problem>())) m_Open[p.id] = p;
            foreach (var p in (j["resolved"] as JArray ?? new JArray()).Select(t => t.ToObject<Problem>())) m_Resolved.Add(p);
            m_Top = (string)j["top"];
            foreach (var s in j["announced"] as JArray ?? new JArray()) m_Announced.Add((string)s);
            foreach (var s in j["bounds"] as JArray ?? new JArray()) { m_BoundActive.Add((string)s); m_BoundSeen[(string)s] = BoundConfirm; }
        }
    }
}
