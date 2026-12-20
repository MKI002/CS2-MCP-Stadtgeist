using System.Collections.Generic;

namespace ClaudeCity.Geist.Contracts
{
    /// <summary>One problem on the city-wide problem board (GET /geist/issues). Symptoms point at their cause via causedBy.</summary>
    public sealed class Issue
    {
        public string id;              // stable across updates: "<domain>:<kind>:<place key>", e.g. "traffic:congestion:seg-1234"
        public string domain;          // Domains.*
        public string kind;            // e.g. congestion, garbage-backlog, no-power, low-demand, unemployment, deficit
        public string title;           // one line, English, for journal and overlay
        public Area where;             // null = city-wide
        public float severity;         // 0..100: how bad it is right now
        public Reach reach = new Reach();
        public float trend;            // severity change per game hour (+ = getting worse)
        public float solvability;      // 0..1: how likely a candidate can fix it
        public float confidence;       // 0..1: how sure the diagnosis is
        public float priority;         // board order (higher first); formula in Diagnosis/Board.cs
        public string status = IssueStatus.Open;
        public bool boundViolated;     // true if it breaks a hard bound (money, happiness)
        public List<CauseLink> causedBy = new List<CauseLink>();  // what this is a symptom of (other issue ids)
        public List<string> symptoms = new List<string>();        // ids of issues listing this one in causedBy
        public List<Evidence> evidence = new List<Evidence>();    // the facts behind it
        public List<IssueSample> history = new List<IssueSample>();
        public string firstSeen, lastSeen;   // real time, ISO 8601
        public string experimentId;          // set while an experiment works on it
        public bool act;                     // Action limits: work on it now (true) or leave it (false, see actReason)
        public string actReason;
    }

    public static class IssueStatus
    {
        public const string Open = "open", Watching = "watching", Experimenting = "experimenting", Resolved = "resolved", Ignored = "ignored";
    }

    public sealed class Reach
    {
        public int citizens;     // people affected
        public int trips;        // trips / vehicles affected per game hour
        public int buildings;    // buildings affected
    }

    public sealed class CauseLink
    {
        public string issueId;    // the cause
        public float confidence;  // 0..1
        public string rule;       // which linking rule matched, e.g. "garbage-trucks-stuck-on-corridor"
        public string reason;     // one sentence, English
    }

    public sealed class Evidence
    {
        public string source;     // endpoint or feed, e.g. "/traffic/hotspots", "/city/notifications", "chirper"
        public string fact;       // "34 garbage trucks stuck on corridor 3"
        public float? value;
        public string metric;     // Metric key if the fact is a measurement
    }

    public sealed class IssueSample { public string time; public string gameTime; public float severity; }

    /// <summary>GET /geist/issues response.</summary>
    public sealed class IssueBoard
    {
        public string time, gameTime;
        public Goal goal;
        public List<Issue> issues = new List<Issue>();
        public bool? stub;          // true while the endpoint is the Thread-0 stub
    }
}
