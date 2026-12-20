using System.Collections.Generic;

// Stadtgeist contracts: the shared language of all Geist threads. Plain classes with public camelCase fields, because the
// mod serializes field names verbatim (Newtonsoft, no naming strategy) - the C# field name IS the JSON key.
// Pure: no Unity / Game / ClaudeCity.Core types, so mod/tests/Geist.Tests compiles them without the game.
// Add fields freely; never rename or retype one.
namespace ClaudeCity.Geist.Contracts
{
    /// <summary>World position in meters (x = east/west, z = north/south, y = height, optional).</summary>
    public sealed class GeoPoint
    {
        public float x, z;
        public float? y;
        public GeoPoint() { }
        public GeoPoint(float x, float z) { this.x = x; this.z = z; }
    }

    /// <summary>Where something is: a circle (center + radius) or a polygon, optionally named after a district.</summary>
    public sealed class Area
    {
        public GeoPoint center;
        public float radius;
        public List<GeoPoint> polygon;    // null = circle
        public string district;           // district name, if the area is (inside) one
        public List<string> entities;     // optional game entity ids "index:version" (segments, buildings) that define it
    }

    /// <summary>Problem domains (Issue.domain, Candidate/Metric prefixes).</summary>
    public static class Domains
    {
        public const string Traffic = "traffic", Transit = "transit", Services = "services", Utilities = "utilities",
            Economy = "economy", Happiness = "happiness", Zoning = "zoning", Environment = "environment", Population = "population";
        public static readonly string[] All = { Traffic, Transit, Services, Utilities, Economy, Happiness, Zoning, Environment, Population };
    }

    /// <summary>The goal from the player's prompt, translated into a target and hard bounds.</summary>
    public sealed class Goal
    {
        public string text;                 // the prompt, verbatim: "bau eine Stadt mit 10 000 Einwohnern"
        public int? population;             // target residents
        public int? reserveFor;             // plan leaves room for this many (e.g. 250000)
        public string speed;                // "asap" | "steady"
        public Bounds bounds = new Bounds();
        public Policy policy;               // Action limits; null = defaults
    }

    /// <summary>Action limits (playtest feedback). Start values, calibrated on the first test run (A10).</summary>
    public sealed class Policy
    {
        public float goalThreshold = 250;     // goal-tier problems are worked on from this score (confirmed twice)
        public float comfortThreshold = 500;  // comfort-tier problems from this score, only when nothing else is open
        public float resolveRatio = 0.6f;     // a problem in work counts as done below resolveRatio x threshold
        public int foundingUntil = 1000;      // founding phase: no threshold, build what is needed
        public int sprintFrom = 8500;         // sprint phase: comfort ignored (set from the goal: 85 % of the target)
        public int target = 10000;            // goal population (set from the goal)
        public int maxComfortAfterGoal = 3;
        public float stepShare = 0.15f;       // a growth stage makes room for at most this share of today's population
        public int stepMin = 300;
        public float builtShare = 0.7f;       // the next stage starts once the previous one is this full
        public int maxExperiments = 2;        // at most one stage + one repair at a time
        public string[] focus = new string[0]; // domains the player asked for (e.g. "traffic"): their comfort problems count as goal problems
    }

    /// <summary>Hard limits that must never be violated (they outrank the goal).</summary>
    public sealed class Bounds
    {
        public float minHappiness = 4;      // 1..5 stars after the game's happiness levels (Stars.FromHappiness): 4 = Content = game happiness above 55
        public bool moneyStable = true;     // no lasting negative balance
        public int minMoney = 0;            // cash floor
    }

    /// <summary>
    /// Game happiness (0..100, GET /city/happiness averageHappiness) in stars after the game's own levels
    /// (Game.Citizens.CitizenUtils.GetHappinessKey): &lt;= 25 Depressed = 1, &lt;= 40 Sad = 2, &lt;= 55 Neutral = 3, &lt;= 70 Content = 4,
    /// &gt; 70 Happy = 5. The one conversion every Geist part uses.
    /// </summary>
    public static class Stars
    {
        /// <summary>Stars with a fraction inside the level (continuous, for measuring): 70 -> 4.99, 52 -> 3.8. (int) gives the level.</summary>
        public static float FromHappiness(float h) => h > 70 ? 5 : h > 55 ? 4 + 0.99f * (h - 55) / 15 : h > 40 ? 3 + 0.99f * (h - 40) / 15 : h > 25 ? 2 + 0.99f * (h - 25) / 15 : 1 + 0.99f * System.Math.Max(0, h) / 25;
        /// <summary>The game happiness a star level needs to be exceeded: 4 -> 55 (the bound holds above it), 5 -> 70.</summary>
        public static float ToHappiness(float stars)
        {
            float[] at = { 0, 0, 25, 40, 55, 70 };
            if (stars <= 1) return 0; if (stars >= 5) return 70;
            int i = (int)stars; return at[i] + (at[i + 1] - at[i]) * (stars - i);
        }
    }
}
