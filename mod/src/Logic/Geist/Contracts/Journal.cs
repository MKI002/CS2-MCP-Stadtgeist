using System.Collections.Generic;

namespace ClaudeCity.Geist.Contracts
{
    /// <summary>One planner-journal entry (GET|POST /geist/journal), one JSON line each.</summary>
    public sealed class JournalEntry
    {
        public string id;              // "j-000123"; filled in on POST
        public string time;            // real time ISO 8601; filled in on POST
        public string gameTime;        // filled in on POST
        public int population;         // filled in on POST
        public string kind;            // JournalKinds.*
        public string domain;          // Domains.* (Issue.domain)
        public string issueType;       // traffic | garbage | power | water | sewage | health | education | police | fire | happiness |
                                       // budget | demand | zoning | transit | other
        public GeoPoint at;
        public float radius;
        public List<string> entities = new List<string>();
        public string title;           // one line
        public string reason;          // why (decision) or what was learned
        public JournalAction action;
        public JournalResult result;
        public JournalRefs refs;
        public List<string> tags = new List<string>();
    }

    public static class JournalKinds
    {
        public const string Goal = "goal", Decision = "decision", Experiment = "experiment", Observation = "observation", Plan = "plan", Note = "note";
    }

    public sealed class JournalAction
    {
        public string path;            // endpoint, e.g. "/build/roundabout"
        public string summary;
        public int level;              // escalation rung 1..5
        public string generator;       // Candidate.generator
    }

    public sealed class JournalResult
    {
        public string outcome;         // kept | rolled-back | no-effect | failed | pending
        public string metric;          // Metric key
        public float before, after, delta;
        public float confidence;
    }

    public sealed class JournalRefs { public string issue, candidate, experiment; public int? planRevision; }

    /// <summary>GET /geist/journal response. Query: x, z, radius, issueType, kind, since, until, text, limit (newest first).</summary>
    public sealed class JournalPage
    {
        public List<JournalEntry> entries = new List<JournalEntry>();
        public int total;
        public bool? stub;
    }
}
