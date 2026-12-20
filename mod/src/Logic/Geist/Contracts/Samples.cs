using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Contracts
{
    /// <summary>Example data for the stub endpoints. One causal chain:
    /// congested corridor (cause) -> garbage trucks stuck -> garbage piling up -> happiness dropping (symptoms).</summary>
    public static class Samples
    {
        const string T = "2026-11-08T10:00:00", GT = "2027-03-14 08:30";
        static Area Corridor => new Area { center = new GeoPoint(-420, 310), radius = 180, district = "Harbor Flats", entities = new List<string> { "18233:1", "18240:1" } };

        public static Goal Goal => new Goal { text = "Build a city of 10 000 residents, money stable, happiness at least 4/5", population = 10000, speed = "asap" };

        public static IssueBoard Board => new IssueBoard
        {
            time = T, gameTime = GT, goal = Goal, stub = true,
            issues = new List<Issue>
            {
                new Issue
                {
                    id = "traffic:congestion:corridor-18233", domain = Domains.Traffic, kind = "congestion",
                    title = "Harbor Road corridor jammed: 62% of vehicles stopped", where = Corridor,
                    severity = 71, reach = new Reach { citizens = 4200, trips = 1900, buildings = 310 }, trend = 3.5f,
                    solvability = 0.7f, confidence = 0.85f, priority = 88,
                    symptoms = new List<string> { "services:garbage-backlog:harbor-flats" },
                    evidence = new List<Evidence>
                    {
                        new Evidence { source = "/traffic/hotspots", fact = "corridor 3: 46 vehicles stuck over 900 m", value = 46, metric = Metrics.TrafficStuckShare },
                        new Evidence { source = "senses/routes", fact = "58% of trips through it are through-traffic from the north-east suburbs" },
                    },
                    history = new List<IssueSample> { new IssueSample { time = "2026-11-08T09:40:00", gameTime = "2027-03-14 06:30", severity = 64 }, new IssueSample { time = T, gameTime = GT, severity = 71 } },
                    firstSeen = "2026-11-08T09:40:00", lastSeen = T,
                },
                new Issue
                {
                    id = "services:garbage-backlog:harbor-flats", domain = Domains.Services, kind = "garbage-backlog",
                    title = "Garbage piling up in Harbor Flats: 38 buildings", where = new Area { center = new GeoPoint(-380, 360), radius = 300, district = "Harbor Flats" },
                    severity = 45, reach = new Reach { citizens = 1500, buildings = 38 }, trend = 1.2f, solvability = 0.8f, confidence = 0.75f, priority = 52,
                    causedBy = new List<CauseLink> { new CauseLink { issueId = "traffic:congestion:corridor-18233", confidence = 0.8f, rule = "service-vehicles-stuck-on-corridor", reason = "7 of 9 garbage trucks of the landfill are stuck on the Harbor Road corridor" } },
                    symptoms = new List<string> { "happiness:low:harbor-flats" },
                    evidence = new List<Evidence> { new Evidence { source = "/city/notifications", fact = "38 garbage icons", value = 38, metric = Metrics.ProblemIcons + ".garbage" } },
                    firstSeen = "2026-11-08T09:52:00", lastSeen = T,
                },
                new Issue
                {
                    id = "happiness:low:harbor-flats", domain = Domains.Happiness, kind = "low-happiness",
                    title = "Happiness in Harbor Flats at 3.4/5 (target 4)", where = new Area { center = new GeoPoint(-380, 360), radius = 300, district = "Harbor Flats" },
                    severity = 40, reach = new Reach { citizens = 1500 }, trend = 0.4f, solvability = 0.6f, confidence = 0.7f, priority = 47, boundViolated = true,
                    causedBy = new List<CauseLink> { new CauseLink { issueId = "services:garbage-backlog:harbor-flats", confidence = 0.7f, rule = "happiness-factor-garbage", reason = "garbage is the largest negative happiness factor here (-9)" } },
                    firstSeen = "2026-11-08T09:55:00", lastSeen = T,
                },
            },
        };

        public static CandidateList Candidates => new CandidateList
        {
            issueId = "traffic:congestion:corridor-18233", rungNow = 3, stub = true,
            rungReason = "rung 1 tried here before (journal j-000012: traffic lights, no effect); 58% through-traffic points at a missing link at the source",
            candidates = new List<Candidate>
            {
                new Candidate
                {
                    id = "traffic:congestion:corridor-18233/source-link/1", issueId = "traffic:congestion:corridor-18233", generator = "source-link", rung = 3,
                    title = "Link the north-east suburbs straight to the highway",
                    rationale = "58% of the corridor's trips come from the north-east suburbs and only cross it to reach the highway; a 600 m collector gives them a direct way",
                    cost = new Cost { money = 42000, upkeepPerMonth = 380, gameMinutes = 120 },
                    expected = new List<Effect> { new Effect { metric = Metrics.TrafficStuckShare, change = -0.4f, reason = "through-traffic leaves the corridor" } },
                    affected = new Affected { buildings = 3, zonedCells = 24 },
                    reversible = Reversibility.Action,
                    steps = new List<ActionStep> { new ActionStep { path = "/build/net", args = JObject.FromObject(new { prefab = "Medium Road", points = new[] { new { x = -150, z = 620 }, new { x = 420, z = 640 } } }), note = "collector from the suburbs to the interchange" } },
                    undo = new List<ActionStep> { new ActionStep { path = "/build/bulldoze", args = JObject.FromObject(new { kind = "net", x = 135, z = 630, radius = 290 }), note = "remove the new collector" } },
                    prerequisites = new List<Prerequisite> { new Prerequisite { kind = "money", what = "42000", met = true } },
                    measureArea = Corridor, metrics = new List<string> { Metrics.TrafficStuckShare, Metrics.TrafficAvgSpeed },
                },
                new Candidate
                {
                    id = "traffic:congestion:corridor-18233/removal/1", issueId = "traffic:congestion:corridor-18233", generator = "removal", rung = 5,
                    title = "Cut the residential shortcut through Elm Street (Braess)",
                    rationale = "drivers leave the corridor through Elm Street and merge back at the worst junction; without the shortcut the junction keeps a free right turn",
                    cost = new Cost { money = 0, upkeepPerMonth = -60, gameMinutes = 90 },
                    expected = new List<Effect> { new Effect { metric = Metrics.TrafficJunctionWait, change = -0.3f, reason = "merge conflict removed" } },
                    reversible = Reversibility.Load,
                    steps = new List<ActionStep> { new ActionStep { path = "/build/bulldoze", args = JObject.FromObject(new { kind = "net", segment = "18301:1" }), note = "remove the Elm Street link segment" } },
                    planConflicts = new List<PlanConflict> { new PlanConflict { rule = "hierarchy", severity = "warn", reason = "Elm Street feeds collector C2 in plan revision 1", planRef = "C2" } },
                    triedBefore = new List<string>(), measureArea = Corridor, metrics = new List<string> { Metrics.TrafficJunctionWait, Metrics.TrafficStuckShare },
                },
            },
        };

        public static Experiment Experiment => new Experiment
        {
            id = "exp-1", issueId = "traffic:congestion:corridor-18233", candidateId = "traffic:congestion:corridor-18233/source-link/1",
            status = ExperimentStatus.Kept, statusText = "kept: stuck share 62% -> 31%", measureArea = Corridor,
            metrics = new List<string> { Metrics.TrafficStuckShare, Metrics.TrafficAvgSpeed }, safetySave = "Claude autosave 2",
            settleMinutes = 120, measureMinutes = 60,
            baseline = new List<Measurement> { new Measurement { metric = Metrics.TrafficStuckShare, value = 0.62f, unit = "share", samples = 6, stdev = 0.04f, area = Corridor, time = T, gameTime = GT, windowMinutes = 60 } },
            after = new List<Measurement> { new Measurement { metric = Metrics.TrafficStuckShare, value = 0.31f, unit = "share", samples = 6, stdev = 0.05f, area = Corridor, time = "2026-11-08T10:25:00", gameTime = "2027-03-15 08:30", windowMinutes = 60 } },
            result = new ExperimentResult
            {
                verdict = "keep", confidence = 0.9f, reason = "stuck share halved, well above the 0.06 noise; no side effect above noise",
                effect = new List<MetricDelta> { new MetricDelta { metric = Metrics.TrafficStuckShare, before = 0.62f, after = 0.31f, delta = -0.31f, relative = -0.5f, noise = 0.06f, significant = true, better = true } },
            },
            created = T, updated = "2026-11-08T10:25:00",
            narrationBefore = "Harbor Road: 62% stuck, most of it just passing through. Giving the suburbs their own road.",
            narrationAfter = "Harbor Road: stuck traffic down from 62% to 31%.",
        };

        public static MasterPlan Plan => new MasterPlan
        {
            version = 1, revision = 1, city = "Teststadt", created = T, stub = true,
            goal = new Goal { text = Goal.text, population = 10000, reserveFor = 250000, speed = "asap" },
            basis = new PlanBasis { population = 6400, wind = new GeoPoint(0.7f, -0.2f), center = new GeoPoint(120, -300), bounds = new PlanBounds { min = new GeoPoint(-3000, -3000), max = new GeoPoint(3000, 3000) } },
            phases = new List<Phase> { new Phase { id = "P1", population = 10000, radius = 1400 }, new Phase { id = "P2", population = 50000 } },
            corridors = new List<Corridor>
            {
                new Corridor { id = "A1", kind = "arterial", points = new List<GeoPoint> { new GeoPoint(-900, 300), new GeoPoint(900, 300) }, reserve = 40, phase = "P1", prefab = "Four-Lane Road", upgradeTo = "Six-Lane Road", why = "east-west spine through Harbor Flats" },
                new Corridor { id = "C2", kind = "collector", points = new List<GeoPoint> { new GeoPoint(-150, 620), new GeoPoint(420, 640) }, reserve = 25, phase = "P1", prefab = "Medium Road", why = "takes the north-east suburbs to the highway" },
            },
            sites = new List<PlanSite> { new PlanSite { id = "X1", kind = "interchange", at = new GeoPoint(450, 650), radius = 180, phase = "P2", corridors = new List<string> { "C2" }, why = "highway access for the north-east" } },
            districts = new List<PlanDistrict> { new PlanDistrict { id = "D1", name = "Harbor Flats", role = "residential-medium", polygon = new List<GeoPoint> { new GeoPoint(-680, 60), new GeoPoint(-80, 60), new GeoPoint(-80, 660), new GeoPoint(-680, 660) }, phase = "P1", capacity = 6000, why = "flat land upwind of the port industry" } },
            transit = new List<PlannedLine> { new PlannedLine { id = "T1", mode = "bus", corridor = "A1", stops = new List<GeoPoint> { new GeoPoint(-400, 300), new GeoPoint(0, 300), new GeoPoint(400, 300) }, phase = "P1" } },
            revisions = new List<PlanRevision> { new PlanRevision { revision = 1, population = 0, trigger = "initial plan from goal and map", changes = new List<string> { "spine A1", "district D1" } } },
        };

        public static JournalPage Journal => new JournalPage
        {
            total = 2, stub = true,
            entries = new List<JournalEntry>
            {
                new JournalEntry
                {
                    id = "j-000013", time = T, gameTime = GT, population = 6400, kind = JournalKinds.Decision, issueType = "traffic", at = Corridor.center, radius = 180,
                    title = "Try a source link instead of more junction work", reason = "58% through-traffic from the north-east; junction fixes already failed (j-000012)",
                    action = new JournalAction { path = "/build/net", summary = "collector C2 to the interchange", level = 3, generator = "source-link" },
                    refs = new JournalRefs { issue = "traffic:congestion:corridor-18233", candidate = "traffic:congestion:corridor-18233/source-link/1", planRevision = 1 },
                },
                new JournalEntry
                {
                    id = "j-000012", time = "2026-11-08T09:10:00", gameTime = "2027-03-10 17:00", population = 6200, kind = JournalKinds.Experiment, issueType = "traffic", at = new GeoPoint(-380, 330), radius = 60, entities = new List<string> { "18240:1" },
                    title = "Traffic lights at Harbor Rd / Elm St", reason = "stuck share 0.58 -> 0.57, inside noise 0.06",
                    action = new JournalAction { path = "/traffic/control", summary = "traffic lights", level = 1, generator = "traffic-doctor" },
                    result = new JournalResult { outcome = "no-effect", metric = Metrics.TrafficStuckShare, before = 0.58f, after = 0.57f, delta = -0.01f, confidence = 0.8f },
                    refs = new JournalRefs { issue = "traffic:congestion:corridor-18233", experiment = "exp-0" }, tags = new List<string> { "junction" },
                },
            },
        };

        public static EventBatch Events => new EventBatch
        {
            seq = 2, stub = true,
            events = new List<GeistEvent>
            {
                new GeistEvent { seq = 1, time = T, gameTime = GT, type = EventTypes.TopIssueChanged, text = "Top problem now: Harbor Road corridor jammed", issueId = "traffic:congestion:corridor-18233", value = 88 },
                new GeistEvent { seq = 2, time = T, gameTime = GT, type = EventTypes.BoundViolated, text = "Happiness in Harbor Flats below 4/5", issueId = "happiness:low:harbor-flats", value = 3.4f, data = JObject.FromObject(new { bound = "minHappiness", limit = 4 }) },
            },
        };

        public static Capabilities Capabilities => new Capabilities
        {
            gameVersion = "1.x (stub)", modVersion = "stub", logicVersion = "stub", stub = true,
            mods = new List<ModInfo> { new ModInfo { id = "ClaudeCity", name = "ClaudeCity", version = "1.1.0", enabled = true } },
            features = new Dictionary<string, bool> { ["traffic.laneConnections"] = false, ["traffic.priorities"] = false, ["vanilla.roundabout"] = true },
        };
    }
}
