using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Contracts
{
    /// <summary>Something the conductor should wake up for (GET /geist/events?since=&lt;seq&gt;&amp;wait=&lt;s&gt;).</summary>
    public sealed class GeistEvent
    {
        public int seq;                // increasing per mod load; a smaller seq than the last seen = the mod reloaded, re-read state
        public string time, gameTime;
        public string type;            // EventTypes.*
        public string text;            // one line, English
        public string issueId, experimentId;
        public float? value;           // the number that crossed a threshold
        public JObject data;           // type-specific extras
    }

    public static class EventTypes
    {
        public const string TopIssueChanged = "issue.top",      // a different issue is now #1
            IssueNew = "issue.new",                               // a new issue above the wake threshold
            IssueResolved = "issue.resolved",
            BoundViolated = "bound.violated",                     // money / happiness bound broken
            PathfindSpike = "pathfind.spike",
            ExperimentDone = "experiment.done",                   // kept / rolledBack / failed
            Milestone = "city.milestone",
            SignatureUnlocked = "city.signature",
            PlanRevisionDue = "plan.revise",                      // e.g. population doubled
            GameLoaded = "game.loaded";
    }

    /// <summary>GET /geist/events response. Returns at once when events newer than since exist, else after up to wait seconds (max 25).</summary>
    public sealed class EventBatch
    {
        public int seq;                // last seq; pass it as since next time
        public List<GeistEvent> events = new List<GeistEvent>();
        public bool? stub;
    }
}
