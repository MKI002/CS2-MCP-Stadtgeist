using System.Collections.Generic;

namespace ClaudeCity.Geist.Contracts
{
    /// <summary>A measured change (POST /geist/experiment, GET /geist/experiment?id=).</summary>
    public sealed class Experiment
    {
        public string id;              // "exp-<n>"
        public string issueId;
        public string candidateId;     // null when Claude sent its own steps
        public Candidate candidate;    // the candidate as executed (copied, so the record stays valid)
        public string status = ExperimentStatus.Queued;
        public string statusText;      // human-readable progress, English
        public Area measureArea;
        public List<string> metrics = new List<string>();
        public string safetySave;      // save name taken before applying
        public float settleMinutes;    // game minutes waited after applying before measuring
        public float measureMinutes;   // game minutes measured (baseline and after each)
        public List<Measurement> baseline = new List<Measurement>();
        public List<Measurement> after = new List<Measurement>();
        public ExperimentResult result;  // set once decided
        public string created, updated;  // real time ISO 8601
        public string narrationBefore;   // one-line summary before ("Station junction: 70% stuck. Trying a roundabout.")
        public string narrationAfter;    // one-line summary after, with a number
    }

    public static class ExperimentStatus
    {
        public const string Queued = "queued", Baseline = "baseline", Saving = "saving", Applying = "applying",
            Settling = "settling", Measuring = "measuring", Deciding = "deciding",
            Kept = "kept", RolledBack = "rolled-back", Failed = "failed", Cancelled = "cancelled";
        public static bool IsFinal(string s) => s == Kept || s == RolledBack || s == Failed || s == Cancelled;
    }

    public sealed class ExperimentResult
    {
        public string verdict;         // keep | rollback | inconclusive
        public string reason;
        public float confidence;       // 0..1
        public List<MetricDelta> effect = new List<MetricDelta>();       // on the decision metrics
        public List<MetricDelta> sideEffects = new List<MetricDelta>();  // around the measure area
        public string rollback;        // action | load | null (kept)
    }

    /// <summary>One metric value over a window.</summary>
    public sealed class Measurement
    {
        public string metric;          // Metric key, see Metrics
        public float value;
        public string unit;            // "share", "vehicles", "km/h", "minutes", "money", "stars", "count"
        public int samples;            // n
        public float stdev;            // spread over the samples (noise)
        public Area area;              // null = city-wide
        public string time, gameTime;  // end of the window
        public float windowMinutes;    // game minutes covered
    }

    public sealed class MetricDelta
    {
        public string metric;
        public float before, after;
        public float delta;            // after - before
        public float relative;         // delta / |before| (0 when before == 0)
        public float noise;            // typical spread without any change
        public bool significant;       // |delta| clearly above noise
        public bool better;            // in the metric's good direction
    }

    /// <summary>Metric keys. "lower" = lower is better.</summary>
    public static class Metrics
    {
        public const string TrafficStuckShare = "traffic.stuckShare",       // lower; share of vehicles stopped in the area
            TrafficAvgSpeed = "traffic.avgSpeed",                            // higher; km/h
            TrafficFlow = "traffic.flow",                                    // higher; vehicles per game hour through the area
            TrafficJunctionWait = "traffic.junctionWait",                    // lower; seconds at the worst junction
            PathfindFailures = "pathfind.failures",                          // lower; per game hour
            ServiceBacklog = "service.backlog",                              // lower; + ".<service>": garbage, deathcare, fire, police, healthcare, post
            ServiceResponse = "service.responseMinutes",                     // lower; + ".<service>"
            Happiness = "happiness",                                         // higher; stars 1..5
            Balance = "economy.balance",                                     // higher; money per month
            Money = "economy.money",                                         // higher
            Population = "population",                                       // higher
            ProblemIcons = "icons",                                          // lower; + ".<icon type>"
            Unemployment = "economy.unemployment";                           // lower; share
        public static bool LowerIsBetter(string key) =>
            !(key.StartsWith(TrafficAvgSpeed) || key.StartsWith(TrafficFlow) || key.StartsWith(Happiness) || key.StartsWith(Balance) || key.StartsWith(Money) || key.StartsWith(Population));
    }

    /// <summary>POST /geist/experiment body: run a candidate (by id) or Claude's own steps.</summary>
    public sealed class ExperimentRequest
    {
        public string issueId;
        public string candidateId;     // either this ...
        public Candidate candidate;    // ... or a full candidate (generator "claude" for own ideas)
        public List<string> metrics;   // override the candidate's metrics
        public Area measureArea;
        public float? settleMinutes, measureMinutes;
        public bool dryRun;            // validate and plan only, change nothing
        public bool quiet;             // no summary lines / camera (silent re-tests after 1-2 visible tries)
    }
}
