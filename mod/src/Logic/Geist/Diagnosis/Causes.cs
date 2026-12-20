using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Geist.Contracts;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Diagnosis
{
    /// <summary>
    /// Rules that say "this symptom comes from that cause". Each rule adds Links to the symptom; PickPrimary then chooses one
    /// primary cause per symptom (highest confidence), breaks any cycle at its weakest link, and the board lists symptoms
    /// under their cause. Rules may create a cause no supplier reports directly (unserviced area, corridor, job shortage...).
    /// Rule names are the CauseLink.rule values.
    /// </summary>
    public static class Causes
    {
        public sealed class Ctx
        {
            public JToken labor, demand, services, resources, utilities, upkeep;   // raw supplier data some rules read (services = senses: ServiceSenses)
            public double population; public int targetPopulation = 10000;
            public List<Problem> recentJams = new List<Problem>();   // congestion solved in the last two game days (wandering jams)
        }

        /// <summary>Service backlog kind -> the service name the review (ServicePlanner) and senses: use.</summary>
        public static readonly Dictionary<string, string> ServiceOf = new Dictionary<string, string>
        {
            ["garbage-backlog"] = "garbage", ["deathcare-backlog"] = "deathcare", ["healthcare-backlog"] = "healthcare", ["fire"] = "fire", ["crime"] = "police", ["mail-backlog"] = "post",
            ["complaints-garbage"] = "garbage", ["complaints-deathcare"] = "deathcare", ["complaints-health"] = "healthcare", ["complaints-fire"] = "fire", ["complaints-crime"] = "police", ["complaints-post"] = "post",
        };
        static readonly string[] SchoolServices = { "elementary", "highschool", "college", "university", "education" };

        /// <summary>Happiness factor (game's CitizenHappinessSystem.HappinessFactor) -> problem kinds that drive it ('*' = prefix).</summary>
        static readonly Dictionary<string, string[]> FactorDrivers = new Dictionary<string, string[]>
        {
            ["Crime"] = new[] { "crime", "complaints-crime", "service-outgrown-police" },
            ["AirPollution"] = new[] { "pollution", "complaints-pollution", "noise-source-industry" },
            ["GroundPollution"] = new[] { "pollution", "complaints-pollution" },
            ["NoisePollution"] = new[] { "noise-source-*", "noise", "complaints-noise" },
            ["Electricity"] = new[] { "power-deficit", "unserviced-area", "no-power" },
            ["Water"] = new[] { "water-deficit", "unserviced-area", "no-water" },
            ["WaterPollution"] = new[] { "dirty-water", "water-pollution" },
            ["Sewage"] = new[] { "sewage-deficit", "unserviced-area", "no-sewage" },
            ["Garbage"] = new[] { "garbage-backlog", "complaints-garbage", "service-outgrown-garbage" },
            ["Healthcare"] = new[] { "healthcare-backlog", "complaints-health", "service-outgrown-healthcare" },
            ["Education"] = new[] { "education-shortage", "service-outgrown-elementary", "service-outgrown-highschool", "service-outgrown-college", "service-outgrown-university", "complaints-education" },
            ["Mail"] = new[] { "mail-backlog", "complaints-post", "service-outgrown-post" },
            ["TrafficPenalty"] = new[] { "corridor", "congestion", "highway-congestion", "highway-approach", "complaints-traffic" },
            ["DeathPenalty"] = new[] { "deathcare-backlog", "complaints-deathcare", "service-outgrown-deathcare" },
            ["Homelessness"] = new[] { "homelessness" },
            ["Unemployment"] = new[] { "unemployment" },
            ["Leisure"] = new[] { "complaints-leisure" },
            ["Entertainment"] = new[] { "complaints-leisure" },
            ["Apartment"] = new[] { "high-rent", "complaints-housing" },
        };

        /// <summary>Residential demand factor (game's DemandFactor) -> problem kinds behind it.</summary>
        static readonly Dictionary<string, string[]> DemandDrivers = new Dictionary<string, string[]>
        {
            ["Taxes"] = new[] { "factor-Tax", "complaints-taxes" },
            ["Unemployment"] = new[] { "unemployment" },
            ["Happiness"] = new[] { "below-target" },
            ["Homelessness"] = new[] { "homelessness" },
            ["EmptyBuildings"] = new[] { "abandoned", "condemned", "high-rent" },
            ["Students"] = new[] { "education-shortage", "service-outgrown-elementary", "service-outgrown-highschool", "service-outgrown-college", "service-outgrown-university" },
        };

        static readonly HashSet<string> Ruins = new HashSet<string> { "collapsed", "abandoned", "condemned", "weather-destroyed" };
        /// <summary>Chirper topics whose problems are not simply "same domain".</summary>
        static readonly Dictionary<string, string[]> ComplaintTargets = new Dictionary<string, string[]>
        {
            ["housing"] = new[] { "homelessness", "high-rent", "growth-stalled", "demand-factor-*" },
            ["jobs"] = new[] { "unemployment", "job-shortage", "education-shortage" },
            ["taxes"] = new[] { "factor-Tax", "demand-factor-Taxes" },
            ["electricity"] = new[] { "power-deficit", "no-power", "unserviced-area", "loose-powerline" },
            ["water"] = new[] { "water-deficit", "sewage-deficit", "no-water", "no-sewage", "dirty-water", "unserviced-area" },
        };

        static bool KindIs(Problem p, string pattern) => pattern.EndsWith("*", StringComparison.Ordinal) ? p.kind.StartsWith(pattern.TrimEnd('*'), StringComparison.Ordinal) : p.kind == pattern;
        public static bool IsJam(Problem p) => p.domain == Domains.Traffic && (p.kind == "congestion" || p.kind == "highway-congestion" || p.kind == "highway-approach" || p.kind == "corridor");
        static string Where(Problem p) => p.at == null ? "city-wide" : $"({p.at.x:0},{p.at.z:0})";
        static double D(JToken t, string k, double def = 0) { var v = t?[k]; return v == null || v.Type == JTokenType.Null ? def : (double)v; }

        static void Link(Problem symptom, Problem cause, string rule, double conf, string why)
        {
            if (symptom == cause) return;
            var old = symptom.causes.FirstOrDefault(l => l.id == cause.id);
            if (old != null) { if (conf > old.confidence) { old.confidence = Math.Round(conf, 2); old.rule = rule; old.why = why; } return; }
            symptom.causes.Add(new Link { id = cause.id, rule = rule, confidence = Math.Round(conf, 2), why = why });
        }

        /// <summary>Adds links (and inferred causes) to the list in place.</summary>
        public static void Apply(List<Problem> all, Ctx ctx)
        {
            ctx = ctx ?? new Ctx();
            Problem Synth(string domain, string kind, string place, string title, Tier tier, double sev, double conf, string remedy, Action<Problem> fill = null)
            {
                var id = Ingest.Id(domain, kind, place);
                var p = all.FirstOrDefault(x => x.id == id);
                if (p != null) return p;
                p = new Problem { id = id, source = "rules", domain = domain, kind = kind, title = title, tier = tier, severity = sev, solvability = 0.6, confidence = conf, remedy = remedy };
                fill?.Invoke(p); all.Add(p); return p;
            }

            // --- one corridor instead of several hotspots that sit along one road (F5: the jam wanders, the cause stays) ------
            var hot = all.Where(p => p.kind == "congestion" && p.at != null).ToList();
            var groups = Ingest.Clusters(hot.Select(h => (h.at.x, h.at.z)).ToList(), 350);
            foreach (var g in groups)
            {
                var members = g.Select(i => hot[i]).ToList();
                var moved = ctx.recentJams.Where(r => r.at != null && members.Any(m => m.at.Dist(r.at) <= 400) && !members.Any(m => m.id == r.id)).ToList();
                if (members.Count + moved.Count < 2) continue;
                double cx = members.Average(m => m.at.x), cz = members.Average(m => m.at.z);
                var key = Ingest.Place(members.OrderBy(m => m.id, StringComparer.Ordinal).First().at);   // a cell, so it doesn't read like one of its hotspots
                var corr = Synth(Domains.Traffic, "corridor", key, $"one congested corridor around ({cx:0},{cz:0}): {members.Count} hotspot(s) now" + (moved.Count > 0 ? $", {moved.Count} more here in the last two days" : ""),
                    Tier.Comfort, members.Max(m => m.severity), 0.8, "look at the flows through the corridor (GET /geist/senses/routes): widen it, add a parallel route or a link at the source (rung 3-4) instead of turning junctions again",
                    p =>
                    {
                        p.at = new Loc(cx, cz, members.Max(m => m.at.Dist(new Loc(cx, cz)) + m.at.radius));
                        p.evidence.Add($"hotspots {string.Join(", ", members.Select(m => m.id.Split(':').Last()))} lie within 350 m of each other");
                        if (moved.Count > 0) p.evidence.Add($"the jam moved along it: solved nearby recently {string.Join(", ", moved.Select(m => m.id.Split(':').Last()).Distinct())}");
                        p.solvability = members.Min(m => m.solvability);
                    });
                foreach (var m in members) Link(m, corr, "hotspot-in-corridor", 0.8, "this hotspot is one spot of the same congested corridor");
            }
            var jams = all.Where(IsJam).ToList();
            JArray svcStates = ctx.services?["services"] as JArray;

            foreach (var s in all.ToList())
            {
                // --- service backlog: capacity, the vehicles stuck in traffic, or a cut network ----------------------------
                if (ServiceOf.TryGetValue(s.kind, out var svc))
                {
                    var st = svcStates?.FirstOrDefault(x => (string)x["service"] == svc);
                    double backlog = D(st, "backlog"), notSent = D(st, "waitingNotDispatched"), failing = D(st, "failingRequests"), active = D(st, "vehiclesActive"), stuckN = D(st, "vehiclesStuck");
                    if (st != null && !s.kind.StartsWith("complaints-", StringComparison.Ordinal))
                    {
                        s.evidence.Add($"{svc}: {backlog:0} cases waiting ({notSent:0} without a vehicle, {failing:0} failed by the dispatcher), response {D(st, "responseMinutes", double.NaN):0} min, oldest {D(st, "oldestWaitMinutes", double.NaN):0} min, {stuckN:0}/{active:0} vehicles stuck");
                        s.severity = Math.Max(s.severity, Math.Max(Ingest.Clamp01(D(st, "oldestWaitMinutes") / 240), backlog >= 50 ? Ingest.Clamp01(failing / Math.Max(1, backlog)) : 0));
                        // the icons show only part of it: the biggest cluster of this service carries the open cases A counts
                        var biggest = all.Where(o => o.kind == s.kind && o.at != null).OrderByDescending(o => o.reach.buildings).FirstOrDefault();
                        if (biggest == s && backlog > s.reach.buildings) { s.evidence.Add($"The service senses count {backlog:0} open {svc} cases city-wide (icons here: {s.reach.buildings:0})"); s.reach.buildings = backlog; }
                    }
                    var outgrown = all.Where(c => c.kind == "service-outgrown-" + svc).ToList();
                    // most cases get no vehicle (or the dispatcher gives up) while few vehicles stand in traffic: too little capacity
                    bool shortOfVehicles = st != null && backlog >= 10 && Math.Max(notSent, failing) >= 0.5 * backlog && (active <= 0 || stuckN / active < 0.25);
                    foreach (var c in outgrown)
                    {
                        bool near = s.at == null || c.at == null || s.at.Near(c.at, 600);
                        double conf = shortOfVehicles ? 0.85 : near ? 0.7 : 0.55;
                        Link(s, c, "service-capacity", conf, near ? $"the {svc} building at {Where(c)} is outgrown by its area" + (shortOfVehicles ? $" and {notSent:0} of {backlog:0} cases have no vehicle" : "")
                            : $"{svc} is short of capacity: the building at {Where(c)} ({s.at.Dist(c.at) / 1000:0.0} km away) is outgrown" + (shortOfVehicles ? $", {notSent:0} of {backlog:0} cases have no vehicle" : ""));
                    }
                    if (shortOfVehicles && outgrown.Count == 0)
                        Link(s, Synth(Domains.Services, svc + "-capacity", "city", $"{svc}: too few vehicles/buildings ({notSent:0} of {backlog:0} cases get no vehicle)", Tier.Comfort, Ingest.Clamp01(notSent / 100), 0.8,
                            $"more {svc} capacity: upgrades first (POST /build/service/expand), else a new building where the cases are", p => { p.reach.buildings = backlog; p.evidence.Add($"/geist/senses/services: {notSent:0} of {backlog:0} {svc} cases wait without a vehicle"); }),
                            "service-capacity", 0.85, $"{notSent:0} of {backlog:0} cases get no vehicle at all");
                    // the vehicles' own position: stuck ones inside a jam point at that jam (even far away from the symptom)
                    bool trafficKnown = false;
                    if (st != null && active > 0)
                    {
                        trafficKnown = true;   // A sees the vehicles: only a real share standing in traffic makes traffic a cause
                        if (stuckN / active >= 0.1)
                        foreach (var v in st["stuck"] as JArray ?? new JArray())
                        {
                            var vp = Loc.From(v["at"], 30);
                            foreach (var j in jams.Where(j => j.at != null && j.at.Near(vp)))
                                Link(s, j, "service-vehicles-stuck-in-jam", Math.Min(0.9, 0.65 + 0.3 * stuckN / active), $"{stuckN:0} of {active:0} {svc} vehicles are stuck, some in this jam");
                        }
                    }
                    if (!trafficKnown && s.at != null)
                        foreach (var j in jams.Where(j => j.at != null && s.at.Near(j.at, 800)))
                            Link(s, j, "service-near-jam", 0.5, $"a traffic jam {s.at.Dist(j.at):0} m away likely slows the {svc} vehicles (not measured)");
                    foreach (var n in all.Where(n => (n.kind == "dead-end" || n.kind == "no-road-access") && s.at != null && s.at.Near(n.at, 200)))
                        Link(s, n, "service-no-route", 0.55, "the road network here is cut, vehicles can't reach it");
                }

                // --- utilities: a city-wide deficit, else the area isn't hooked up, else a loose line nearby -------------
                string deficit = s.kind == "no-power" ? "power-deficit" : s.kind == "no-water" ? "water-deficit" : s.kind == "no-sewage" ? "sewage-deficit" : null;
                if (deficit != null && s.at != null)
                {
                    foreach (var d in all.Where(d => d.kind == deficit)) Link(s, d, "utility-deficit", 0.9, $"the city makes too little ({d.title})");
                    // F3: two or three supply icons over the same area = one area nobody connected
                    var siblings = all.Where(o => o != s && o.at != null && (o.kind == "no-power" || o.kind == "no-water" || o.kind == "no-sewage") && o.kind != s.kind && s.at.Near(o.at)).ToList();
                    if (siblings.Count > 0 && !all.Any(d => d.kind == deficit))
                    {
                        var group = siblings.Append(s).ToList();
                        var area = all.FirstOrDefault(a => a.kind == "unserviced-area" && a.at != null && a.at.Near(s.at))
                            ?? Synth(Domains.Utilities, "unserviced-area", Ingest.Place(s.at), $"area around ({s.at.x:0},{s.at.z:0}) is not connected: {string.Join(", ", group.Select(g => g.kind).Distinct().OrderBy(k => k))}", Tier.Goal, 0.95, 0.85,
                                "run water, sewage and power from the nearest network to this area (rung 2), and zone new areas only after the supply is there",
                                p => { p.at = new Loc(group.Average(g => g.at.x), group.Average(g => g.at.z), group.Max(g => g.at.radius)); p.solvability = 0.9; p.evidence.Add("supply icons of several kinds over the same buildings"); });
                        Link(s, area, "area-not-connected", 0.9, "several supplies are missing on the same buildings: the area was never connected");
                    }
                    string loose = s.kind == "no-power" ? "loose-powerline" : s.kind == "no-sewage" ? "loose-sewage-pipe" : "loose-pipe";
                    foreach (var l in all.Where(l => l.kind == loose && s.at.Near(l.at, 800)))
                        Link(s, l, "utility-disconnected", 0.7, $"a loose line at {Where(l)} is not connected");
                }

                // --- traffic signs and accidents belong to the jam they sit in ---------------------------------------------
                if (s.kind == "bottleneck-sign" || s.kind == "accident" || s.kind == "complaints-traffic" || s.kind == "complaints-cycling")
                    foreach (var j in jams.Where(j => s.at != null && j.at != null && j.kind != "corridor" && s.at.Near(j.at, 150)).OrderBy(j => j.at.Dist(s.at)).Take(1))
                        Link(s, j, "traffic-sign-in-jam", s.kind == "bottleneck-sign" ? 0.95 : 0.8, "it sits inside this jam");

                // --- noise, pollution and ruined homes next to industry (F10) ----------------------------------------------
                if (s.kind == "noise" || s.kind == "complaints-noise" || s.kind == "complaints-pollution" || s.kind == "pollution" || s.kind == "condemned")
                    foreach (var n in all.Where(n => n.kind.StartsWith("noise-source-", StringComparison.Ordinal) && s.at != null && s.at.Near(n.at, 200)))
                        Link(s, n, "next-to-noise-source", s.kind == "condemned" ? 0.55 : 0.8, $"homes sit right next to {n.kind.Substring(13)} without a buffer");

                // --- complaints point at a real problem of their topic nearby ---------------------------------------------
                if (s.kind.StartsWith("complaints-", StringComparison.Ordinal) && s.causes.Count == 0)
                {
                    string topic = s.kind.Substring(11), domain = Ingest.TopicDomain(topic);
                    bool Fits(Problem c) => ComplaintTargets.TryGetValue(topic, out var ks) ? ks.Any(k => KindIs(c, k))
                        : c.domain == domain && !c.kind.StartsWith("complaints-", StringComparison.Ordinal) && !Ruins.Contains(c.kind) && c.source != "rules";
                    foreach (var c in all.Where(c => c != s && Fits(c) && (s.at == null || c.at == null || s.at.Near(c.at, 400))).OrderByDescending(c => c.Magnitude).Take(2))
                        Link(s, c, "complaint-topic", 0.6, $"citizens complain about {topic}, and this is the {domain} problem there");
                }

                // --- happiness ------------------------------------------------------------------------------------------
                if (s.kind == "below-target" && s.domain == Domains.Happiness)
                    foreach (var f in all.Where(f => f.kind.StartsWith("factor-", StringComparison.Ordinal)))
                        Link(s, f, "happiness-factor", 0.5 + 0.4 * f.severity, $"{f.title} pulls happiness down");
                if (s.kind.StartsWith("factor-", StringComparison.Ordinal) && FactorDrivers.TryGetValue(s.kind.Substring(7), out var drivers))
                    foreach (var d in all.Where(d => d != s && drivers.Any(k => KindIs(d, k))).OrderByDescending(d => d.Magnitude).Take(4))
                        Link(s, d, "factor-driver", 0.75, $"{d.title} feeds the {s.kind.Substring(7)} factor");

                // --- growth stalled: the residential demand factors that hold it down --------------------------------------
                if (s.kind == "growth-stalled")
                    foreach (var (factor, value) in Ingest.NegativeResidentialFactors(ctx.demand).Take(4))
                    {
                        var found = DemandDrivers.TryGetValue(factor, out var kinds) ? all.Where(d => d != s && kinds.Any(k => KindIs(d, k))).OrderByDescending(d => d.Magnitude).Take(2).ToList() : new List<Problem>();
                        if (found.Count == 0)
                            found.Add(Synth(Domains.Population, "demand-factor-" + Ingest.Key(factor), "city", $"residential demand factor {factor} is {value:0}", Tier.Comfort, Ingest.Clamp01(-value / 100), 0.8,
                                factor == "Taxes" ? "lower residential taxes a step (GET /economy/taxes)" : factor == "EmptyBuildings" ? "fill or replace empty homes before zoning more" : null,
                                p => p.evidence.Add($"GET /city/demand: residential factor {factor} {value:0}")));
                        foreach (var f in found) Link(s, f, "demand-factor", 0.75, $"residential demand factor {factor} is {value:0}");
                    }

                // --- labor (F4): unemployed + free educated jobs -> schools; few free jobs at all -> jobs -------------------
                if (s.kind == "unemployment" && ctx.labor != null)
                {
                    var free = ctx.labor["freeJobs"];
                    double fe = D(free, "educated"), fw = D(free, "wellEducated"), fh = D(free, "highlyEducated"), fu = D(free, "uneducated") + D(free, "poorlyEducated");
                    double unemployed = s.reach.citizens, jobs = D(ctx.labor["jobs"], "total"), workable = D(ctx.labor, "workable");
                    if (fe + fw + fh > Math.Max(30, unemployed * 0.3) && fu < unemployed * 0.5)
                    {
                        var edu = Synth(Domains.Services, "education-shortage", "city", $"{fe + fw + fh:0} jobs for educated workers stay free while {unemployed:0} people are unemployed: too few educated workers", Tier.Comfort,
                            Ingest.Clamp01((fe + fw + fh) / Math.Max(1, unemployed + fe + fw + fh)), 0.75, "more school capacity (high school, college) and Education policies",
                            p => { p.reach.citizens = unemployed; p.evidence.Add($"free jobs: educated {fe:0}, well educated {fw:0}, highly educated {fh:0}; for low education {fu:0}"); });
                        Link(s, edu, "unemployment-education", 0.75, "the free jobs need more education than the unemployed have");
                        foreach (var school in all.Where(x => SchoolServices.Any(k => x.kind == "service-outgrown-" + k))) Link(edu, school, "education-capacity", 0.7, "this school is full");
                    }
                    else if (fe + fw + fh + fu < unemployed * 0.5)
                    {
                        var short_ = Synth(Domains.Economy, "job-shortage", "city", $"only {fe + fw + fh + fu:0} free jobs for {unemployed:0} unemployed" + (workable > 0 ? $" ({jobs:0} jobs for {workable:0} people of working age)" : ""), Tier.Comfort,
                            Ingest.Clamp01(1 - (fe + fw + fh + fu) / Math.Max(1, unemployed)), 0.8, "create jobs: zone industry / office / commercial where their demand is, get idle industry its inputs; don't zone more homes meanwhile",
                            p => { p.reach.citizens = unemployed; p.evidence.Add($"GET /city/labor: {jobs:0} jobs, {fe + fw + fh + fu:0} free, {workable:0} of working age"); });
                        Link(s, short_, "unemployment-jobs", 0.8, "there are not enough jobs");
                    }
                }
                if (s.kind == "job-shortage")
                {
                    foreach (var o in all.Where(o => o.kind.StartsWith("overzoned-", StringComparison.Ordinal) && o.kind.IndexOf("Residential", StringComparison.OrdinalIgnoreCase) >= 0))
                        Link(s, o, "homes-faster-than-jobs", 0.5, "homes were zoned faster than jobs appeared");
                    foreach (var n in all.Where(n => n.kind == "no-inputs")) Link(s, n, "idle-industry", 0.4, "industry without inputs doesn't work fully and hires less");
                }
                if (s.kind == "no-workers") foreach (var w in all.Where(w => w.kind == "worker-shortage")) Link(s, w, "workers-missing", 0.8, "the city is short of workers");
                if (s.kind == "worker-shortage") foreach (var g in all.Where(g => g.kind == "growth-stalled")) Link(s, g, "workers-growth", 0.6, "too few new residents move in");

                // --- businesses -------------------------------------------------------------------------------------------
                if (s.kind == "no-customers")
                {
                    foreach (var o in all.Where(o => o.kind.StartsWith("overzoned-", StringComparison.Ordinal) && o.kind.IndexOf("Commercial", StringComparison.OrdinalIgnoreCase) >= 0))
                        Link(s, o, "too-many-shops", 0.6, "more commercial land than customers");
                    foreach (var j in jams.Where(j => s.at != null && s.at.Near(j.at, 400))) Link(s, j, "customers-stuck", 0.4, "customers are stuck in traffic nearby");
                }
                if (s.kind == "no-inputs")
                {
                    // F6: inputs the city lacks (consumed by companies, produced locally too little, nothing stored)
                    foreach (var r in (ctx.resources?["resources"] as JArray ?? new JArray())
                                 .Where(r => D(r, "consumedByCompanies") > 0 && D(r, "balance") < 0 && D(r, "stored") < D(r, "consumedByCompanies") * 0.1)
                                 .OrderBy(r => D(r, "balance") / Math.Max(1, D(r, "consumedByCompanies"))).Take(2))
                    {
                        string res = (string)r["name"];
                        var cause = Synth(Domains.Economy, "input-shortage-" + Ingest.Key(res), "city", $"{res}: companies use {D(r, "consumedByCompanies"):0}/day, the city makes {D(r, "produced"):0}, stores {D(r, "stored"):0}", Tier.Comfort,
                            Ingest.Clamp01(-D(r, "balance") / Math.Max(1, D(r, "consumedByCompanies"))), 0.6,
                            $"make {res} locally (extractor on the right deposit / a producer) or bring it in by cargo (train/harbor) near the industry",
                            p => p.evidence.Add($"GET /economy/resources {res}: produced {D(r, "produced"):0}, companies {D(r, "consumedByCompanies"):0}, import/export {D(r, "importExport"):0}, stored {D(r, "stored"):0}"));
                        Link(s, cause, "missing-input", 0.55, $"{res} is short in the city");
                    }
                    foreach (var j in jams.Where(j => s.at != null && s.at.Near(j.at, 1000))) Link(s, j, "cargo-stuck", 0.5, "cargo trucks are slowed by this jam (not measured)");
                }

                // --- empty / ruined buildings -----------------------------------------------------------------------------
                if (s.kind == "abandoned" || s.kind == "condemned" || s.kind == "collapsed")
                {
                    foreach (var u in all.Where(u => (u.kind == "no-power" || u.kind == "no-water" || u.kind == "no-sewage" || u.kind == "no-road-access" || u.kind == "unserviced-area") && s.at != null && s.at.Near(u.at, 300)))
                        Link(s, u, "abandoned-no-supply", 0.7, $"{u.kind} nearby makes people leave");
                    if (s.causes.Count == 0) foreach (var g in all.Where(g => g.kind == "growth-stalled")) Link(s, g, "abandoned-low-demand", 0.4, "few people want to move in");
                }

                if (s.kind == "no-road-access" && s.domain == Domains.Traffic)
                    foreach (var b in all.Where(b => b.kind == "no-road-access" && b.domain == Domains.Services && s.at != null && s.at.Near(b.at)))
                        Link(s, b, "same-building", 0.9, "the icon belongs to this building without road access");

                // --- trips that can't find a way: a cut network nearby ----------------------------------------------------
                if (s.kind == "pathfind-failures" && s.at == null)
                {
                    // who failed to find a way: pupils without a school seat, job seekers without a job ... are shortages, not roads
                    double total = Math.Max(1, (s.raw?["bySource"] as JArray ?? new JArray()).Sum(g => D(g, "failures")));
                    foreach (var g in s.raw?["bySource"] as JArray ?? new JArray())
                    {
                        string sys = (string)g["system"] ?? "", dest = (string)g["destination"] ?? ""; double share = D(g, "failures") / total;
                        string[] kinds = sys.Contains("FindJob") ? new[] { "job-shortage", "unemployment" }
                            : sys.Contains("FindSchool") ? new[] { "education-shortage", "service-outgrown-elementary", "service-outgrown-highschool", "service-outgrown-college", "service-outgrown-university" }
                            : dest.Contains("Hospital") ? new[] { "service-outgrown-healthcare", "healthcare-backlog" }
                            : sys.Contains("PostVan") ? new[] { "service-outgrown-post", "mail-backlog" }
                            : sys.Contains("Garbage") ? new[] { "service-outgrown-garbage", "garbage-backlog" }
                            : sys.Contains("FindProperty") ? new[] { "homelessness", "growth-stalled" } : null;
                        if (kinds == null || share < 0.05) continue;
                        var target = all.Where(c => kinds.Contains(c.kind)).OrderByDescending(c => c.Magnitude).FirstOrDefault();
                        // contributing (< 0.4) unless one shortage explains most failures
                        if (target != null) Link(s, target, "pathfind-shortage", Math.Min(0.8, share >= 0.4 ? 0.3 + share : 0.15 + share), $"{share:P0} of the failed searches are {sys} -> {dest}: {target.title}");
                    }
                }
                if (s.kind == "pathfind-failures" && s.at != null)
                    foreach (var n in all.Where(n => (n.kind == "dead-end" || n.kind == "no-road-access" || n.kind == "dead-end-highway" || n.kind == "loose-track") && s.at != null && s.at.Near(n.at, 400)))
                        Link(s, n, "pathfind-cut", 0.6, $"{n.kind} at {Where(n)} cuts the route");

                // --- the goal: why the city doesn't grow (rule names goal-*). The links stay contributing (< 0.4), so the goal
                //     problem itself stays #1 and lists its causes in causedBy, each of which is a Goal-tier problem of its own.
                if (s.kind == "below-goal" && s.domain == Domains.Population)
                {
                    double gap = Math.Max(1, ctx.targetPopulation - ctx.population);
                    var g = ctx.upkeep?["growth"];
                    Problem Cause(string domain, string kind, string title, double sev, double conf, string remedy, string rule, double link, string why, string ev)
                    {
                        // each cause is a part of the goal problem: rated a notch below it, so the goal stays #1 and its causes follow
                        var c = Synth(domain, kind, "city", title, Tier.Goal, sev * 0.9, conf, remedy, p => { p.reach.citizens = gap * 0.5; p.solvability = 0.9; p.evidence.Add(ev); });
                        Link(s, c, rule, link, why); return c;
                    }
                    if (g != null)
                    {
                        double roads = D(g, "roadsOwned"), linked = D(g, "roadsFromOutside"), outs = D(g, "outsideRoadConnections");
                        if (roads == 0)
                            Cause(Domains.Traffic, "no-roads", "no roads in the city yet: nothing can be zoned or move in", 1, 0.95, "build the main road from the highway / outside connection first, then the street grid",
                                "goal-no-roads", 0.39, "people can only move in along roads", "0 road pieces on the city's own tiles");
                        else if (outs > 0 && linked == 0)
                            Cause(Domains.Traffic, "no-outside-connection", $"the city's {roads:0} road pieces are not connected to the highway / outside connection", 1, 0.9, "connect the street grid to the outside connection road",
                                "goal-no-outside-connection", 0.39, "new residents arrive over the outside connection", $"{roads:0} road pieces on own tiles, none reachable from the {outs:0} road outside connection(s)");
                        // homes: empty residential zoning and what it holds (rough people per cell by density)
                        var vac = g["residentialVacantCells"];
                        if (vac != null && roads > 0)
                        {
                            double cap = D(vac, "low") * 0.5 + D(vac, "medium") * 2 + D(vac, "high") * 6 + D(vac, "other") * 3;   // ponytail: rough people per zoned cell; calibrate against real growth
                            if (cap < gap * 0.3)
                                Cause(Domains.Zoning, "residential-capacity", $"empty residential zoning holds about {cap:N0} people; the goal needs {gap:N0} more", Ingest.Clamp01(1 - cap / (gap * 0.3)), 0.8,
                                    "zone residential along the streets (fill tool, densities after demand)", "goal-zoning", 0.38, "there is not enough zoned land for new homes",
                                    $"vacant residential cells: low {D(vac, "low"):0}, medium {D(vac, "medium"):0}, high {D(vac, "high"):0}, other {D(vac, "other"):0}");
                        }
                    }
                    // supply: nothing produces power / water / takes sewage
                    var u = ctx.utilities;
                    if (u != null)
                    {
                        if (D(u["electricity"], "production") <= 0 && D(u["electricity"], "imported") <= 0)
                            Cause(Domains.Utilities, "no-power-source", "no power: no power plant and nothing imported", 0.9, 0.75, "a power plant (or a line to the outside grid) and power lines along the streets", "goal-no-power", 0.37, "homes need power before people move in", "electricity production 0, imported 0");
                        if (D(u["water"], "capacity") <= 0)
                            Cause(Domains.Utilities, "no-water-source", "no water: no pump or water tower", 0.9, 0.8, "a water pump at clean water and pipes along the streets", "goal-no-water", 0.37, "homes need water before people move in", "water capacity 0");
                        if (D(u["sewage"], "capacity") <= 0)
                            Cause(Domains.Utilities, "no-sewage-outlet", "no sewage: no outlet or treatment plant", 0.8, 0.8, "a sewage outlet downstream of the water intake and pipes along the streets", "goal-no-sewage", 0.37, "homes need sewage before people move in", "sewage capacity 0");
                    }
                    foreach (var o in all.Where(o => o.kind == "growth-stalled" || o.kind == "unserviced-area" || o.kind == "power-deficit" || o.kind == "water-deficit" || o.kind == "sewage-deficit"))
                        Link(s, o, "goal-" + o.kind, 0.36, $"{o.title} holds growth back");
                }

                // --- money ------------------------------------------------------------------------------------------------
                if (s.kind == "money-falling")
                {
                    // contributing causes; one becomes the primary cause only if it explains a big part of the expenses
                    var ex = (s.raw?["expenses"] as JObject)?.Properties().ToDictionary(x => x.Name, x => Math.Abs((double)x.Value)) ?? new Dictionary<string, double>();
                    double total = Math.Max(1, ex.Values.Sum()), imports = ex.Where(x => x.Key.IndexOf("Import", StringComparison.OrdinalIgnoreCase) >= 0).Sum(x => x.Value);
                    foreach (var o in all.Where(o => o.kind.StartsWith("service-oversized-", StringComparison.Ordinal))) Link(s, o, "money-oversized", 0.3, "upkeep of an oversized service building adds to the expenses");
                    foreach (var d in all.Where(d => d.kind == "power-deficit" || d.kind == "water-deficit" || d.kind == "sewage-deficit"))
                        Link(s, d, "money-imports", Math.Min(0.85, imports / total * 2), $"imports are {imports / total:P0} of the expenses");
                    foreach (var g in all.Where(g => g.kind == "growth-stalled")) Link(s, g, "money-tax-base", 0.35, "the tax base doesn't grow");
                }
            }
        }

        /// <summary>Primary cause per symptom: the most confident link (>= 0.4) to a problem that exists; cycles broken at the weakest link.</summary>
        public static void PickPrimary(List<Problem> all)
        {
            var byId = all.ToDictionary(p => p.id);
            foreach (var p in all)
            {
                p.causes.RemoveAll(l => !byId.ContainsKey(l.id));
                p.causeId = p.causes.Where(l => l.confidence >= 0.4).OrderByDescending(l => l.confidence).ThenByDescending(l => byId[l.id].Magnitude).Select(l => l.id).FirstOrDefault();
            }
            // a -> b -> ... -> a: drop the weakest primary link in the loop
            foreach (var p in all)
            {
                var seen = new List<Problem>(); var cur = p;
                while (cur?.causeId != null && !seen.Contains(cur)) { seen.Add(cur); cur = byId[cur.causeId]; }
                if (cur == null || cur.causeId == null || !seen.Contains(cur)) continue;
                var loop = seen.Skip(seen.IndexOf(cur)).ToList();
                var weakest = loop.OrderBy(x => x.causes.First(l => l.id == x.causeId).confidence).First();
                weakest.causes.RemoveAll(l => l.id == weakest.causeId); weakest.causeId = null;
            }
            foreach (var p in all) p.symptoms = all.Where(s => s.causeId == p.id).Select(s => s.id).ToList();
        }
    }
}
