using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Contracts
{
    /// <summary>One way to solve an issue (GET /geist/issue/candidates). The lab runs its steps as an experiment.</summary>
    public sealed class Candidate
    {
        public string id;              // unique: "<issueId>/<generator>/<n>"
        public string issueId;
        public string generator;       // traffic-doctor, optimize-junction, roundabout, interchange, boulevard-grid, superblock,
                                       // service-solve, service-expand, transit, source-link, hierarchy, junction-redesign,
                                       // service-move, removal, policy, budget, claude (Claude's own idea)
        public int rung;               // 1 settings, 2 small builds, 3 network additions, 4 rebuild, 5 removal / Braess
        public string title;           // one line, English
        public string rationale;       // why it should work (cause it addresses)
        public Cost cost = new Cost();
        public List<Effect> expected = new List<Effect>();
        public Affected affected = new Affected();
        public string reversible = Reversibility.Action;
        public List<ActionStep> steps = new List<ActionStep>();   // what the lab executes, in order
        public List<ActionStep> undo;                             // counter-actions when reversible == action (null = lab decides)
        public List<Prerequisite> prerequisites = new List<Prerequisite>();
        public List<PlanConflict> planConflicts = new List<PlanConflict>();
        public List<string> triedBefore = new List<string>();     // journal entry ids of earlier tries at this place
        public Area measureArea;       // where the lab should measure (default: issue.where)
        public List<string> metrics = new List<string>();         // Metric keys that decide success
        // added:
        public float confidence;       // 0..1: how sure the expected effect is (expected[].change is already weighted by it)
        public bool feasible = true;   // false: whyNot says what stops it (kept in the list so Claude sees the option)
        public string whyNot;
        public string gate;            // set: the ladder doesn't allow it yet (removal / protected demolition), says why
        public bool blocked;           // tried at this place before and the situation hasn't changed measurably
        public List<string> touches;   // junction / segment ids the change rebuilds
    }

    public static class Reversibility
    {
        public const string Action = "action",  // a counter-action restores the old state (setting, upgrade, small build)
            Load = "load",                       // only loading the safety save restores it (demolition, rebuild)
            None = "none";
    }

    /// <summary>One mod API call. Every build step must accept dryRun=true (the lab dry-runs before applying).</summary>
    public sealed class ActionStep
    {
        public string method = "POST";
        public string path;            // existing mod endpoint, e.g. "/build/roundabout"
        public JObject args;           // its JSON body
        public string note;            // what this step does, English
        // added: where each entity id in args is, so the lab can
        // find it again after loading a safety save (ids change on load). Key: arg name, "name[i]" for arrays.
        public Dictionary<string, GeoPoint> idsAt;
    }

    public sealed class Cost
    {
        public int money;              // one-off build cost
        public int upkeepPerMonth;     // added upkeep (negative = saves)
        public int demolishedBuildings;
        public float gameMinutes;      // time until the effect can be measured (settle)
    }

    public sealed class Effect
    {
        public string metric;          // Metric key
        public float change;           // expected relative change (-0.3 = 30 % less)
        public string reason;
    }

    public sealed class Affected
    {
        public int buildings, zonedCells, households;
        public List<string> protectedBuildings = new List<string>();   // entity ids of services, landmarks, signatures, plops
    }

    public sealed class Prerequisite
    {
        public string kind;            // unlock | money | tile | capability | policy
        public string what;            // e.g. "Roundabout", "15000", "tile 12:7", "traffic.laneConnections"
        public bool met;
    }

    /// <summary>GET /geist/issue/candidates response.</summary>
    public sealed class CandidateList
    {
        public string issueId;
        public int rungNow;            // the rung the ladder logic recommends trying now
        public string rungReason;
        public List<Candidate> candidates = new List<Candidate>();
        public bool? stub;
    }
}
