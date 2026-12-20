using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Geist.Contracts;

namespace ClaudeCity.Geist.Diagnosis
{
    /// <summary>
    /// Action limits: which open problems Stadtgeist works on now and
    /// which it leaves alone, with the reason. Limit problems always and at once. Goal problems from a score threshold,
    /// confirmed twice in a row, until the score falls below resolveRatio x threshold. Comfort problems only from a higher
    /// threshold and only when nothing else is to do. The phase (by population) can switch tiers off or on.
    /// </summary>
    public sealed class ActionPolicy
    {
        public sealed class State { public readonly Dictionary<string, int> above = new Dictionary<string, int>(); public readonly HashSet<string> acting = new HashSet<string>(); }

        public static string Phase(double population, Policy p) =>
            population < p.foundingUntil ? "founding" : population < p.sprintFrom ? "growth" : population < p.target ? "sprint" : "reached";

        /// <summary>Sets act / actReason on every problem. roots = the board order (causes, no symptoms of an open cause).</summary>
        public static void Mark(IEnumerable<Problem> problems, double population, Policy p, State st, int confirm = 2)
        {
            var list = problems.ToList();
            string phase = Phase(population, p);
            // services grow with the city (playtest: 8 600 residents on one school, one clinic): an outgrown service
            // ranks as comfort on the board but is acted on like a goal problem, also in the sprint
            // a domain the player asked for (policy.focus, playtest feedback: "fix the traffic, perfect flow") is acted on like the goal
            Tier TierOf(Problem x) => x.effectiveTier == Tier.Comfort && (x.domain == Domains.Services && (x.kind ?? "").StartsWith("service-outgrown")
                || p.focus != null && p.focus.Contains(x.domain)) ? Tier.Goal : x.effectiveTier;
            foreach (var pr in list)
            {
                pr.act = false;
                var tier = TierOf(pr);
                double thr = tier == Tier.Goal ? p.goalThreshold : p.comfortThreshold;
                int n = pr.score >= thr ? (st.above.TryGetValue(pr.id, out var c) ? c : 0) + 1 : 0;
                st.above[pr.id] = n;
                if (tier == Tier.Limit) { pr.act = true; pr.actReason = "bound broken: always, at once"; }
                else if (pr.causeId != null) pr.actReason = "symptom: handled through its cause " + pr.causeId;
                else if (tier == Tier.Goal && phase == "founding") { pr.act = true; pr.actReason = "founding phase: build what is needed, no threshold"; }
                else if (tier == Tier.Comfort && (phase == "founding" || phase == "sprint")) pr.actReason = $"{phase} phase: comfort problems wait";
                else if (st.acting.Contains(pr.id) && pr.score >= p.resolveRatio * thr) { pr.act = true; pr.actReason = $"in work until score < {p.resolveRatio * thr:0}"; }
                else if (n >= confirm) { pr.act = true; pr.actReason = $"score {pr.score:0} >= {thr:0} ({n}x in a row)"; }
                else pr.actReason = pr.score >= thr ? $"score {pr.score:0} >= {thr:0}, waiting for confirmation ({n}/{confirm})" : $"score {pr.score:0} < threshold {thr:0}";
            }
            // comfort only when no limit/goal problem is to be worked on; after the goal at most maxComfortAfterGoal of them
            bool otherWork = list.Any(x => x.act && TierOf(x) > Tier.Comfort);
            int comfortLeft = phase == "reached" ? p.maxComfortAfterGoal : int.MaxValue;
            foreach (var pr in list.Where(x => x.act && TierOf(x) == Tier.Comfort).OrderByDescending(x => x.score))
            {
                if (otherWork) { pr.act = false; pr.actReason = "comfort: only when nothing else is open"; }
                else if (comfortLeft-- <= 0) { pr.act = false; pr.actReason = $"goal reached: at most {p.maxComfortAfterGoal} comfort measures"; }
            }
            st.acting.Clear();
            foreach (var pr in list.Where(x => x.act)) st.acting.Add(pr.id);
            foreach (var id in st.above.Keys.Where(k => !list.Any(x => x.id == k)).ToList()) st.above.Remove(id);
        }

        /// <summary>Size of the next growth stage: share of today's population, at least stepMin residents.</summary>
        public static int StageSize(double population, Policy p) => (int)Math.Max(p.stepMin, Math.Round(population * p.stepShare));
    }
}
