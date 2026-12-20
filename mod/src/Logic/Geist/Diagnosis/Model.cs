using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

// The board's working model. Pure (no Unity / game types): compiles into mod/tests/Geist.Tests. What leaves the mod is the
// contract type Contracts.Issue (Board.ToIssue); this model carries what the board needs on top (tier, magnitude, raw data).
namespace ClaudeCity.Geist.Diagnosis
{
    /// <summary>Which rule a problem threatens. Bounds beat the goal, the goal beats comfort.</summary>
    public enum Tier { Comfort = 0, Goal = 1, Limit = 2 }

    public sealed class Loc
    {
        public double x, z, radius;
        public Loc() { }
        public Loc(double x, double z, double radius = 300) { this.x = x; this.z = z; this.radius = radius; }
        public double Dist(Loc o) => Math.Sqrt((x - o.x) * (x - o.x) + (z - o.z) * (z - o.z));
        /// <summary>Two places overlap when their circles touch (plus some slack).</summary>
        public bool Near(Loc o, double slack = 0) => o != null && Dist(o) <= radius + o.radius + slack;
        public static Loc From(JToken t, double radius = 300)
        {
            if (t == null || t.Type != JTokenType.Object || t["x"] == null || t["z"] == null) return null;
            return new Loc((double)t["x"], (double)t["z"], t["radius"] != null && t["radius"].Type != JTokenType.Null ? (double)t["radius"] : radius);
        }
    }

    /// <summary>Who a problem hurts: citizens, trips per hour, buildings. Unknown = 0.</summary>
    public sealed class Reach
    {
        public double citizens, trips, buildings;
        /// <summary>One number in people: citizens, else buildings x 8 (a typical building's occupants), plus half the trips per hour.</summary>
        [JsonIgnore] public double People => Math.Max(citizens, buildings * 8) + trips * 0.5;
        public void Add(Reach r) { citizens += r.citizens; trips += r.trips; buildings += r.buildings; }
    }

    /// <summary>One point of a problem's history.</summary>
    public sealed class Sample { public double hour, severity, priority, magnitude; public string time, gameTime; }

    public sealed class Problem
    {
        /// <summary>Stable across updates: "domain:kind:place" (place = ~600 m cell "c3_-2", a supplier id, or "city").</summary>
        public string id;
        public string domain;      // Contracts.Domains
        public string kind;        // no ':' inside (it is part of the id)
        public string title;
        public Loc at;             // null = city-wide
        public Tier tier;
        public double severity;    // 0..1: how bad for each one affected
        public Reach reach = new Reach();
        public double solvability; // 0..1: how likely our tools fix it
        public double confidence;  // 0..1: how sure we are it is real
        public string source;      // supplier endpoint that produced it ("/audit", ...), "rules" for causes the rules inferred
        public List<string> evidence = new List<string>();
        public string remedy;      // the supplier's own fix hint, if any
        [JsonIgnore] public JToken raw;   // the supplier's record (for the workbench; GET /geist/issue adds it, Export leaves it out)

        // filled by the board
        public double trend;       // relative change of magnitude per in-game day (+0.5 = 50 % worse per day)
        public Tier effectiveTier; // own tier or the highest tier of anything it causes
        public double score, priority;
        public string causeId;     // primary cause (this problem is listed under it)
        public List<Link> causes = new List<Link>();
        public List<string> symptoms = new List<string>();
        public double firstHour, lastHour;
        public string firstSeen, lastSeen;   // real time ISO 8601
        public string state = "open";        // open | resolved
        public List<Sample> history = new List<Sample>();
        public string formula;               // the priority calculation, spelled out
        public bool act; public string actReason;  // ActionPolicy: work on it now, and why (not)

        [JsonIgnore] public double Magnitude => severity * Math.Max(1, reach.People);

        /// <summary>A fresh copy of what Ingest produced (the board's rules then add links/evidence to the copy, never to the cached original).</summary>
        public Problem Copy()
        {
            var c = (Problem)MemberwiseClone();
            c.reach = new Reach { citizens = reach.citizens, trips = reach.trips, buildings = reach.buildings };
            c.evidence = new List<string>(evidence); c.causes = new List<Link>(); c.symptoms = new List<string>(); c.history = new List<Sample>();
            return c;
        }
    }

    /// <summary>"symptom is caused by cause", with the rule that said so and how sure it is.</summary>
    public sealed class Link { public string id, rule, why; public double confidence; }
}
