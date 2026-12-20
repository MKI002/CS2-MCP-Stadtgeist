using System;
using System.Collections.Generic;
using System.Linq;

namespace ClaudeCity.Geist.Workbench
{
    public interface IGenerator
    {
        string Name { get; }
        bool Handles(Problem p);
        IEnumerable<Candidate> Generate(Snapshot s);
    }

    public sealed class RungReport { public Rung Rung; public int Candidates, Viable; public double Best; public string BestTitle, Note; }

    public sealed class Result
    {
        public Problem Problem;
        public Rung Current; public string Why;
        public List<RungReport> Rungs = new List<RungReport>();
        public List<Candidate> Candidates = new List<Candidate>();
        public List<string> Errors = new List<string>();
    }

    /// <summary>
    /// Which rung is up: the cheapest rung whose best untried candidate is expected to remove enough of the problem.
    /// A higher rung only with a stated reason (lower rungs empty, too weak, or already tried); removal and demolishing
    /// protected buildings only for a big problem whose lower rungs are exhausted, and only after a safety save.
    /// </summary>
    public static class Ladder
    {
        // ponytail: fixed thresholds; tune once the lab has real kept/rolled-back numbers
        public const double Enough = 0.35;          // expected relief x confidence a rung must offer
        public const double BigProblem = 60;        // severity from which removal / protected demolition may be gated open
        public const double Changed = 0.3;          // severity change that counts as "the situation changed measurably"
        public const double SamePlace = 60;         // m

        public static Result Run(Snapshot s, IEnumerable<IGenerator> gens)
        {
            var res = new Result { Problem = s.Problem };
            var all = new List<Candidate>();
            foreach (var g in gens.Where(g => g.Handles(s.Problem)))
            {
                try { foreach (var c in g.Generate(s)) { c.Generator = c.Generator ?? g.Name; all.Add(c); } }
                catch (Exception e) { res.Errors.Add(g.Name + ": " + e.Message); }
            }
            if (!gens.Any(g => g.Handles(s.Problem))) { res.Why = $"no workbench generator for '{s.Problem.Kind}' yet: Claude's own idea (generator 'claude') is the way"; return res; }
            // the same action proposed by two generators is one candidate (keep the better-argued one)
            res.Candidates = all.GroupBy(c => c.Rung + "|" + c.Title).Select(gr => gr.OrderByDescending(c => c.Effect.Value).First()).ToList();
            foreach (var c in res.Candidates) Annotate(s, c);
            Decide(s, res);
            res.Candidates = res.Candidates.OrderBy(c => c.Rung).ThenByDescending(c => c.Viable).ThenByDescending(Score).ThenBy(c => c.Cost).ToList();
            return res;
        }

        // ponytail: disruption weights are guesses (a home ~ 0.3 % relief); Decide.cs has the money-based equivalents
        public static double Score(Candidate c) => c.Effect.Value - 0.003 * c.HomesLost - 0.0015 * c.JobsLost - 0.05 * c.Protected.Count;

        /// <summary>Steps that are known to fail: shore plants placed with /build/place (they need the bank road that
        /// /build/shore-pump lays). Null = fine. Also for the lab, on candidates Claude writes himself.</summary>
        public static string KnownToFail(IEnumerable<(string path, string prefab)> steps)
        {
            var bad = steps.FirstOrDefault(st => st.path == "/build/place" && st.prefab != null && (st.prefab.StartsWith("SewageOutlet") || st.prefab.StartsWith("WaterPumpingStation")));
            return bad.path == null ? null : $"use /build/shore-pump for {bad.prefab} (/build/place can't lay the bank road a shore plant needs)";
        }
        public static string KnownToFail(ClaudeCity.Geist.Contracts.Candidate c) =>
            c?.steps == null ? null : KnownToFail(c.steps.Select(st => (st.path, (string)st.args?["prefab"])));

        static void Annotate(Snapshot s, Candidate c)
        {
            c.Id = c.Id ?? Hash(c.Signature + "@" + Math.Round(c.MeasureX) + "," + Math.Round(c.MeasureZ));
            var fail = KnownToFail(c.Steps.Select(st => (st.Path, (string)Newtonsoft.Json.Linq.JObject.FromObject(st.Args ?? new object())["prefab"])));
            if (fail != null && c.Feasible) { c.Feasible = false; c.WhyNot = fail; }
            c.PlanConflicts = s.PlanConflicts(c) ?? new List<Conflict>();
            // rebuilding a junction resets the Traffic mod's lane settings there (Road Builder / net replace drop them)
            if (c.Rung >= Rung.NetworkAdd)
                foreach (var n in c.Touches.Select(s.N).Where(n => n != null && n.LaneSettings))
                    c.PlanConflicts.Add(new Conflict { Kind = "adapter-reset", What = $"junction {n.Id} has Traffic mod lane settings that the rebuild resets; re-apply them afterwards" });
            if (c.Cost > 0) c.Prereqs.Add(new Prereq { Kind = "money", What = $"{c.Cost:0}", Met = s.Money >= c.Cost, How = s.Money >= c.Cost ? null : "wait for income or take a loan" });
            if (c.Rung >= Rung.Rebuild || c.Protected.Count > 0 || c.HomesLost > 0) c.Prereqs.Add(new Prereq { Kind = "safetySave", What = "safety save before applying", Met = false, How = "the lab saves first" });
            // the same thing = the same steps with the same arguments (like the lab's rule); an apply that failed measured
            // nothing and is no "try", unless the very same steps already failed twice (then the tool can't do it here)
            ClaudeCity.Geist.Contracts.Candidate mine = null;
            bool Same(HistoryEntry h)
            {
                if (Geo.Dist(h.X, h.Z, c.MeasureX, c.MeasureZ) >= SamePlace) return false;
                if (h.Candidate == null) return h.Signature == c.Signature;
                mine = mine ?? ToContract.One(c, s.Problem.Id, 0, s);
                return ClaudeCity.Geist.Lab.LabPolicy.SameAction(h.Candidate, mine);
            }
            bool Measured(string r) => r == "kept" || r == "rolled-back" || r == "rolledBack" || r == "no-effect";
            var tries = s.History.Where(Same).OrderByDescending(h => h.Time).ToList();
            var failedTwice = tries.Count(h => h.Result == "failed") >= 2 ? tries.First(h => h.Result == "failed") : null;
            var same = tries.FirstOrDefault(h => Measured(h.Result)) ?? failedTwice;
            if (same == null && tries.Count > 0) c.TriedBefore = $"{tries[0].Result} {tries[0].Time:yyyy-MM-dd HH:mm} (nothing was measured, so it doesn't block)";
            if (same != null)
            {
                c.TriedBefore = $"{same.Result} {same.Time:yyyy-MM-dd HH:mm} at severity {same.SeverityAt:0}";
                c.TriedId = same.Id;
                // without the severity of then (older journal entries), a week counts as "things changed"
                bool changed = same.SeverityAt > 0 ? Math.Abs(s.Problem.Severity - same.SeverityAt) / same.SeverityAt > Changed : (DateTime.Now - same.Time).TotalDays > 7;
                c.Blocked = !changed;
                if (changed) c.TriedBefore += $"; severity is {s.Problem.Severity:0} now, so the situation changed";
            }
        }

        static void Decide(Snapshot s, Result res)
        {
            var failedLow = new List<string>();
            Rung? current = null; RungReport bestAny = null;
            foreach (Rung r in Enum.GetValues(typeof(Rung)))
            {
                var mine = res.Candidates.Where(c => c.Rung == r).ToList();
                // gates are decided with what the rungs below offered
                bool lowerExhausted = res.Rungs.All(x => x.Best < Enough);
                foreach (var c in mine.Where(c => c.Rung == Rung.Removal || c.Protected.Count > 0))
                {
                    string rule = c.Protected.Count > 0 ? "protected-building" : "rung5-needs-lower-rungs-exhausted";
                    if (s.Problem.Severity < BigProblem) c.Gate = $"{(c.Protected.Count > 0 ? rule : "rung5-needs-big-problem")}: only for a big problem (severity {s.Problem.Severity:0} < {BigProblem:0})";
                    else if (!lowerExhausted) c.Gate = $"{rule}: a lower rung still offers enough: " + string.Join(", ", res.Rungs.Where(x => x.Best >= Enough).Select(x => $"rung {(int)x.Rung} '{x.BestTitle}'"));
                }
                var viable = mine.Where(c => c.Viable).ToList();
                var best = viable.OrderByDescending(Score).FirstOrDefault();
                var rep = new RungReport { Rung = r, Candidates = mine.Count, Viable = viable.Count, Best = best?.Effect.Value ?? 0, BestTitle = best?.Title };
                rep.Note = mine.Count == 0 ? "no candidates"
                    : viable.Count == 0 ? "nothing viable: " + string.Join("; ", mine.Select(c => c.Title + " - " + (c.WhyNot ?? c.Gate ?? (c.Blocked ? "tried before: " + c.TriedBefore : "prerequisite missing: " + string.Join(", ", c.Prereqs.Where(p => !p.Met && p.Kind != "safetySave").Select(p => p.Kind + " " + p.What))))).Take(4))
                    : best.Effect.Value >= Enough ? $"'{best.Title}' expects {best.Effect.Relief:P0} relief at {best.Effect.Confidence:P0} confidence"
                    : $"best '{best.Title}' only {best.Effect.Value:P0} (needs {Enough:P0})";
                res.Rungs.Add(rep);
                if (current == null && best != null && best.Effect.Value >= Enough) current = r;
                if (current == null) failedLow.Add($"rung {(int)r}: {rep.Note}");
                if (best != null && (bestAny == null || rep.Best > bestAny.Best)) bestAny = rep;
            }
            if (current != null)
            {
                res.Current = current.Value;
                res.Why = res.Rungs.First(x => x.Rung == current).Note + (failedLow.Count > 0 ? ". Lower rungs: " + string.Join(" | ", failedLow) : ", the cheapest rung that is enough");
            }
            else if (bestAny != null)
            {
                res.Current = bestAny.Rung;
                res.Why = $"no rung is expected to be enough on its own; rung {(int)bestAny.Rung} offers the most. " + string.Join(" | ", failedLow);
            }
            else { res.Current = Rung.Settings; res.Why = "no viable candidate on any rung: " + string.Join(" | ", failedLow); }
        }

        static string Hash(string s)
        {
            unchecked { ulong h = 1469598103934665603; foreach (char ch in s) { h ^= ch; h *= 1099511628211; } return h.ToString("x16").Substring(0, 10); }
        }
    }
}
