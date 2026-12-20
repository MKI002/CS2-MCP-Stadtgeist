using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ClaudeCity.Geist.Contracts;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Diagnosis
{
    /// <summary>
    /// Turns each supplier's answer (the JSON of the existing endpoint, unchanged) into problems of one shape.
    /// Source names are the endpoints themselves, so a fixture is just recorded endpoint answers (fixtures/geist/diagnosis).
    /// </summary>
    public static class Ingest
    {
        public const double Cell = 600;
        public const int UndistrictedMin = 150;   // zoned cells outside districts before it is an issue (the autopilot's old threshold)   // problems of one kind within a 600 m cell are one problem

        // supplier endpoints the board reads (Collector.Game.cs fetches them; fixtures record them under these names)
        public const string City = "/city", Budget = "/city/budget", MoneyHistory = "/city/statistics/history?type=Money", PopulationHistory = "/city/statistics/history?type=Population", Happiness = "/city/happiness",
            Demand = "/city/demand", Labor = "/city/labor", Utilities = "/city/services", Notifications = "/city/notifications", Audit = "/audit",
            Hotspots = "/traffic/hotspots", ServiceReview = "/plan/service/review",
            Resources = "/economy/resources",
            Pathfinding = "/geist/senses/pathfail", ServiceSenses = "/geist/senses/services",   // senses: (Contracts/Senses.cs)
            Upkeep = "geist:upkeep";   // in-process read of loose networks and buildings without access (no endpoint)

        /// <summary>Sources whose problems don't depend on the context (population, goal, other sources): cached until their answer changes.</summary>
        public static readonly HashSet<string> ContextFree = new HashSet<string> { Notifications, Hotspots, ServiceReview, Pathfinding, Upkeep, Resources, ServiceSenses, MoneyHistory, PopulationHistory };

        public sealed class Ctx
        {
            public int targetPopulation = 10000;
            public double minHappiness = 55;     // game scale 0..100
            public double minRunwayDays = 30;
            public double population;
            public JToken moneyHistory, populationHistory;
            public HashSet<string> present = new HashSet<string>();
            public bool Has(string source) => present.Contains(source);
        }

        public static string Key(string s) => Regex.Replace(s ?? "", "[^A-Za-z0-9_-]+", "-").Trim('-');
        public static string Place(Loc at) => at == null ? "city" : $"c{(int)Math.Floor(at.x / Cell)}_{(int)Math.Floor(at.z / Cell)}";
        public static string Id(string domain, string kind, string place) => $"{domain}:{kind}:{place}";

        static Problem P(string source, string domain, string kind, string title, Loc at, Tier tier, double severity, double solv, double conf, string remedy = null, JToken raw = null, string place = null)
            => new Problem { id = Id(domain, kind, place ?? Place(at)), source = source, domain = domain, kind = kind, title = title, at = at, tier = tier, severity = Clamp01(severity), solvability = solv, confidence = conf, remedy = remedy, raw = raw };

        public static double Clamp01(double v) => double.IsNaN(v) ? 0 : v < 0 ? 0 : v > 1 ? 1 : v;
        static double D(JToken t, string k, double def = 0) { var v = t?[k]; return v == null || v.Type == JTokenType.Null ? def : (double)v; }

        public static List<Problem> From(string source, JToken data, Ctx ctx)
        {
            if (data == null || data.Type == JTokenType.Null) return new List<Problem>();
            switch (source)
            {
                case Notifications: return FromNotifications(data);
                case Audit: return FromAudit(data, ctx);
                case Hotspots: return FromHotspots(data);
                case ServiceReview: return FromServiceReview(data);
                case Happiness: return FromHappiness(data, ctx);
                case Budget: return FromBudget(data, ctx);
                case Demand: return FromDemand(data, ctx);
                case Labor: return FromLabor(data, ctx);
                case Utilities: return FromUtilities(data, ctx);
                case Pathfinding: return FromPathfinding(data);
                case Upkeep: return FromUpkeep(data);
                case City: return FromCity(data, ctx);
                default: return new List<Problem>();   // context-only sources (city, money history, resources, service senses)
            }
        }

        // ---------------------------------------------------------------------------------------------------------
        // Problem icons: what the game itself marks on buildings and roads
        // ---------------------------------------------------------------------------------------------------------
        public sealed class IconKind { public string match, domain, kind; public Tier tier; public double severity, solv, link = 400; }
        // first match wins; substring of the icon prefab name (case-insensitive)
        public static readonly IconKind[] Icons =
        {
            new IconKind { match = "Leveling", kind = null },   // construction in progress, not a problem
            new IconKind { match = "No Vehicles", domain = Domains.Services, kind = "no-vehicles", tier = Tier.Comfort, severity = 0.6, solv = 0.8, link = 1000 },
            new IconKind { match = "Weather Destroyed", domain = Domains.Population, kind = "weather-destroyed", tier = Tier.Comfort, severity = 0.5, solv = 0.7 },
            new IconKind { match = "Pipeline Not Connected - Sewage", domain = Domains.Utilities, kind = "loose-sewage-pipe", tier = Tier.Comfort, severity = 0.3, solv = 0.9 },
            new IconKind { match = "Pipeline Not Connected", domain = Domains.Utilities, kind = "loose-pipe", tier = Tier.Comfort, severity = 0.3, solv = 0.9 },
            new IconKind { match = "Powerline Not Connected", domain = Domains.Utilities, kind = "loose-powerline", tier = Tier.Comfort, severity = 0.3, solv = 0.9 },
            new IconKind { match = "Track Not Connected", domain = Domains.Transit, kind = "loose-track", tier = Tier.Comfort, severity = 0.3, solv = 0.8 },
            new IconKind { match = "Sewage", domain = Domains.Utilities, kind = "no-sewage", tier = Tier.Goal, severity = 0.8, solv = 0.9, link = 600 },
            new IconKind { match = "Water Pollution", domain = Domains.Environment, kind = "water-pollution", tier = Tier.Comfort, severity = 0.5, solv = 0.6 },
            new IconKind { match = "Dirty Water", domain = Domains.Utilities, kind = "dirty-water", tier = Tier.Goal, severity = 0.8, solv = 0.7 },
            new IconKind { match = "Water", domain = Domains.Utilities, kind = "no-water", tier = Tier.Goal, severity = 0.9, solv = 0.9, link = 600 },
            new IconKind { match = "Electricity", domain = Domains.Utilities, kind = "no-power", tier = Tier.Goal, severity = 0.9, solv = 0.9, link = 600 },
            new IconKind { match = "Bottleneck", domain = Domains.Traffic, kind = "bottleneck-sign", tier = Tier.Comfort, severity = 0.5, solv = 0.6 },
            new IconKind { match = "Traffic Jam", domain = Domains.Traffic, kind = "bottleneck-sign", tier = Tier.Comfort, severity = 0.5, solv = 0.6 },
            new IconKind { match = "Accident", domain = Domains.Traffic, kind = "accident", tier = Tier.Comfort, severity = 0.3, solv = 0.5 },
            new IconKind { match = "Car Access", domain = Domains.Traffic, kind = "no-road-access", tier = Tier.Goal, severity = 0.9, solv = 0.8 },
            new IconKind { match = "Pedestrian Access", domain = Domains.Traffic, kind = "no-path-access", tier = Tier.Comfort, severity = 0.5, solv = 0.8 },
            new IconKind { match = "Train Access", domain = Domains.Transit, kind = "no-train-access", tier = Tier.Comfort, severity = 0.4, solv = 0.7 },
            new IconKind { match = "Dead End", domain = Domains.Traffic, kind = "dead-end", tier = Tier.Comfort, severity = 0.3, solv = 0.8 },
            new IconKind { match = "Garbage", domain = Domains.Services, kind = "garbage-backlog", tier = Tier.Comfort, severity = 0.5, solv = 0.8, link = 1000 },
            new IconKind { match = "Hearse", domain = Domains.Services, kind = "deathcare-backlog", tier = Tier.Comfort, severity = 0.5, solv = 0.8, link = 1000 },
            new IconKind { match = "Ambulance", domain = Domains.Services, kind = "healthcare-backlog", tier = Tier.Comfort, severity = 0.6, solv = 0.8, link = 1000 },
            new IconKind { match = "Fire", domain = Domains.Services, kind = "fire", tier = Tier.Comfort, severity = 0.9, solv = 0.7, link = 1000 },
            new IconKind { match = "Crime", domain = Domains.Services, kind = "crime", tier = Tier.Comfort, severity = 0.4, solv = 0.7, link = 1000 },
            new IconKind { match = "Police", domain = Domains.Services, kind = "crime", tier = Tier.Comfort, severity = 0.4, solv = 0.7, link = 1000 },
            new IconKind { match = "Mail", domain = Domains.Services, kind = "mail-backlog", tier = Tier.Comfort, severity = 0.2, solv = 0.8, link = 1000 },
            new IconKind { match = "No Inputs", domain = Domains.Economy, kind = "no-inputs", tier = Tier.Comfort, severity = 0.5, solv = 0.5, link = 800 },
            new IconKind { match = "No Customers", domain = Domains.Economy, kind = "no-customers", tier = Tier.Comfort, severity = 0.4, solv = 0.5, link = 800 },
            new IconKind { match = "Workers", domain = Domains.Economy, kind = "no-workers", tier = Tier.Comfort, severity = 0.4, solv = 0.5 },
            new IconKind { match = "Noise", domain = Domains.Environment, kind = "noise", tier = Tier.Comfort, severity = 0.3, solv = 0.5 },
            new IconKind { match = "Pollution", domain = Domains.Environment, kind = "pollution", tier = Tier.Comfort, severity = 0.4, solv = 0.5 },
            new IconKind { match = "Condemned", domain = Domains.Population, kind = "condemned", tier = Tier.Goal, severity = 0.7, solv = 0.4 },
            new IconKind { match = "Collapsed", domain = Domains.Population, kind = "collapsed", tier = Tier.Goal, severity = 0.7, solv = 0.6 },
            new IconKind { match = "Abandoned", domain = Domains.Population, kind = "abandoned", tier = Tier.Goal, severity = 0.6, solv = 0.5 },
            new IconKind { match = "Rent", domain = Domains.Population, kind = "high-rent", tier = Tier.Comfort, severity = 0.4, solv = 0.4 },
        };
        public static IconKind IconOf(string prefab)
        {
            var k = prefab == null ? null : Icons.FirstOrDefault(x => prefab.IndexOf(x.match, StringComparison.OrdinalIgnoreCase) >= 0);
            return k?.kind == null ? null : k;
        }

        /// <summary>Severity of an icon cluster: the kind's base, growing with the number of buildings (1 -> 55 %, 10 -> 71 %, 300+ -> 100 % of base).</summary>
        public const int GoalIconMin = 10;
        public static double IconSeverity(IconKind k, int count) => k.severity * (0.5 + 0.5 * Math.Min(1, Math.Log10(1 + count) / 2.5));

        static Problem IconProblem(string source, IconKind k, string type, List<(double x, double z)> pts, int count, JToken raw)
        {
            double cx = pts.Count > 0 ? pts.Average(p => p.x) : 0, cz = pts.Count > 0 ? pts.Average(p => p.z) : 0;
            var at = pts.Count == 0 ? null : new Loc(cx, cz, Math.Max(150, pts.Max(p => Math.Sqrt((p.x - cx) * (p.x - cx) + (p.z - cz) * (p.z - cz))) + 100));
            // stable place: the 1.5 km cell of the member nearest the centre (a growing cluster keeps its id)
            var medoid = pts.Count == 0 ? default : pts.OrderBy(p => (p.x - cx) * (p.x - cx) + (p.z - cz) * (p.z - cz)).First();
            var tier = k.tier == Tier.Goal && count < GoalIconMin ? Tier.Comfort : k.tier;   // a handful of icons doesn't threaten the goal
            var p0 = P(source, k.domain, k.kind, $"{count} x '{type}'" + (at != null ? $" around ({cx:0},{cz:0})" : " (city-wide)"), at, tier, IconSeverity(k, count), k.solv, 0.95, raw: raw,
                place: pts.Count == 0 ? "city" : $"k{(int)Math.Floor(medoid.x / 1500)}_{(int)Math.Floor(medoid.z / 1500)}");
            p0.reach.buildings = count;
            p0.evidence.Add($"the game shows '{type}' on {count} building(s)/road(s) here");
            return p0;
        }

        /// <summary>Single-linkage clusters: points closer than 'link' metres end up together (union-find, O(n^2); the caller caps n).</summary>
        public static List<List<int>> Clusters(IList<(double x, double z)> pts, double link)
        {
            var parent = Enumerable.Range(0, pts.Count).ToArray();
            int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
            for (int i = 0; i < pts.Count; i++)
                for (int j = i + 1; j < pts.Count; j++)
                {
                    double dx = pts[i].x - pts[j].x, dz = pts[i].z - pts[j].z;
                    if (dx * dx + dz * dz <= link * link) parent[Find(i)] = Find(j);
                }
            return Enumerable.Range(0, pts.Count).GroupBy(Find).Select(g => g.ToList()).ToList();
        }

        static List<Problem> FromNotifications(JToken data)
        {
            var res = new List<Problem>();
            var items = data["items"] as JArray ?? new JArray();
            foreach (var g in items.Where(i => i["at"] != null && (string)i["priority"] != "Info").GroupBy(i => (string)i["type"]))
            {
                var k = IconOf(g.Key); if (k == null) continue;
                var list = g.Take(1500).ToList();   // ponytail: O(n^2) clustering; 1500 icons of one type = ~1 M distance checks
                var pts = list.Select(i => (D(i["at"], "x"), D(i["at"], "z"))).ToList();
                foreach (var c in Clusters(pts, k.link))
                    res.Add(IconProblem(Notifications, k, g.Key, c.Select(i => pts[i]).ToList(), c.Count, new JArray(c.Take(10).Select(i => list[i]))));
            }
            // icons beyond the listed items (the endpoint lists the top N): the rest goes to the biggest cluster of that type,
            // or becomes one city-wide problem when none of them was listed, so totals stay right
            if (data["counts"] is JObject counts)
                foreach (var kv in counts)
                {
                    var k = IconOf(kv.Key); if (k == null) continue;
                    int listed = items.Count(i => (string)i["type"] == kv.Key), rest = (int)kv.Value - listed;
                    if (rest <= 0) continue;
                    var big = res.Where(p => p.kind == k.kind && p.title.Contains("'" + kv.Key + "'")).OrderByDescending(p => p.reach.buildings).FirstOrDefault();
                    if (big != null) { big.reach.buildings += rest; big.severity = Math.Max(big.severity, IconSeverity(k, (int)big.reach.buildings)); big.evidence.Add($"plus {rest} more '{kv.Key}' not listed by the endpoint (city-wide {kv.Value})"); }
                    else res.Add(IconProblem(Notifications, k, kv.Key, new List<(double, double)>(), rest, null));
                }
            return Merge(res);
        }

        /// <summary>Same id twice (e.g. two icon names of one kind in one cell): one problem, reach added.</summary>
        static List<Problem> Merge(List<Problem> ps)
        {
            var res = new List<Problem>();
            foreach (var g in ps.GroupBy(p => p.id))
            {
                var a = g.First();
                foreach (var b in g.Skip(1)) { a.reach.Add(b.reach); a.evidence.AddRange(b.evidence); a.severity = Math.Max(a.severity, b.severity); }
                res.Add(a);
            }
            return res;
        }

        // ---------------------------------------------------------------------------------------------------------
        // GET /audit: the mod's own city check
        // ---------------------------------------------------------------------------------------------------------
        static List<Problem> FromAudit(JToken data, Ctx ctx)
        {
            var res = new List<Problem>();
            foreach (var f in data as JArray ?? new JArray())
            {
                string key = (string)f["key"] ?? ""; int count = (int)D(f, "count"); string text = (string)f["text"];
                var where = (f["where"] as JArray ?? new JArray()).Where(w => w.Type == JTokenType.Object && w["x"] != null).ToList();
                var first = where.Count > 0 ? Loc.From(where[0]) : null;
                string sub = key.Contains(":") ? key.Substring(key.IndexOf(':') + 1) : "";
                Problem Add(string domain, string kind, Tier tier, double sev, double solv, double conf, Loc at = null)
                {
                    var p = P(Audit, domain, kind, text, at, tier, sev, solv, conf, ExtractFix(text), f);
                    p.evidence.Add(text); res.Add(p); return p;
                }
                if (key.StartsWith("icon:", StringComparison.Ordinal))
                {
                    if (ctx.Has(Notifications)) continue;   // the notifications supplier has every icon with its place
                    var k = IconOf(sub); if (k == null) continue;
                    var pts = where.Select(w => (D(w, "x"), D(w, "z"))).ToList();
                    var cl = Clusters(pts, k.link).OrderByDescending(c => c.Count).ToList();
                    // the audit lists at most 5 places: the unlisted rest goes to the biggest cluster
                    for (int ci = 0; ci < cl.Count; ci++)
                        res.Add(IconProblem(Audit, k, sub, cl[ci].Select(i => pts[i]).ToList(), ci == 0 ? Math.Max(cl[0].Count, count - (where.Count - cl[0].Count)) : cl[ci].Count, f));
                    if (cl.Count == 0) res.Add(IconProblem(Audit, k, sub, pts, count, f));
                }
                else if (key.StartsWith("service-outgrown:", StringComparison.Ordinal)) { if (!ctx.Has(ServiceReview)) Add(Domains.Services, "service-outgrown-" + Key(sub), Tier.Comfort, 0.5, 0.8, 0.7, first).reach.buildings = count; }
                else if (key == "traffic-hotspots" || key == "highway-approaches")
                {
                    if (ctx.Has(Hotspots)) continue;
                    foreach (var w in where)
                    {
                        var p = P(Audit, Domains.Traffic, key == "highway-approaches" ? "highway-approach" : "congestion", text, Loc.From(w, 300), Tier.Comfort, Math.Min(1, D(w, "severity") / 100), 0.7, 0.7, raw: w,
                            place: w["id"] != null ? Key((string)w["id"]) : null);
                        p.reach.trips = D(w, "severity") * 10; p.evidence.Add(text); res.Add(p);
                    }
                }
                else if (key.StartsWith("chirper:", StringComparison.Ordinal))
                {
                    var spots = where.Count > 0 ? where : new List<JToken> { null };
                    foreach (var w in spots)
                    {
                        double n = w != null ? D(w, "chirps", 1) : count;
                        var p = P(Audit, TopicDomain(sub), "complaints-" + Key(sub), $"{n:0} chirps complain about {sub}" + (w != null ? $" around ({D(w, "x"):0},{D(w, "z"):0})" : " (city-wide)"),
                            w != null ? Loc.From(w, 400) : null, Tier.Comfort, 0.3, 0.5, 0.45, ExtractFix(text), f);
                        p.reach.citizens = n * 25;   // ponytail: one chirp speaks for ~25 people; calibrate against Chirper volume if it misranks
                        p.evidence.Add(text); res.Add(p);
                    }
                }
                else if (key.StartsWith("noise-homes:", StringComparison.Ordinal))
                    foreach (var w in where)
                    {
                        var p = P(Audit, Domains.Environment, "noise-source-" + Key(sub), $"{D(w, "homes"):0} homes suffer noise from {w["source"]} ({sub})", Loc.From(w, 400), Tier.Comfort, 0.4, 0.5, 0.8, ExtractFix(text), w);
                        p.reach.buildings = D(w, "homes"); p.evidence.Add(text); res.Add(p);
                    }
                else if (key.StartsWith("overzoned:", StringComparison.Ordinal)) Add(Domains.Zoning, "overzoned-" + Key(sub), Tier.Comfort, 0.15, 0.9, 0.9).reach.buildings = count / 10.0;
                else if (key == "dead-end-highway") Add(Domains.Traffic, key, Tier.Comfort, 0.4, 0.7, 0.6, first).reach.buildings = count;
                else if (key.StartsWith("highway-geometry", StringComparison.Ordinal)) Add(Domains.Traffic, "highway-geometry", Tier.Comfort, 0.3, 0.5, 0.7, first).reach.buildings = count;
                else if (key == "stops-unused") Add(Domains.Transit, key, Tier.Comfort, 0.1, 0.9, 0.9).reach.buildings = count;
                else if (key == "undistricted") { if (count >= UndistrictedMin) Add(Domains.Zoning, key, Tier.Comfort, 0.05, 0.9, 0.9).reach.buildings = count / 10.0; }
                else if (key.StartsWith("work-areas", StringComparison.Ordinal) || key.StartsWith("extractor-cluster", StringComparison.Ordinal)) Add(Domains.Zoning, Key(key), Tier.Comfort, 0.2, 0.7, 0.8, first).reach.buildings = count;
                else Add(Domains.Zoning, Key(key), Tier.Comfort, 0.2, 0.5, 0.6, first).reach.buildings = count;
            }
            return Merge(res);
        }

        static string ExtractFix(string text)
        {
            if (text == null) return null;
            int i = text.IndexOf("Fix:", StringComparison.Ordinal);
            if (i >= 0) return text.Substring(i + 4).Trim();
            i = text.IndexOf(": ", StringComparison.Ordinal);
            return i >= 0 && i < text.Length - 2 ? text.Substring(i + 2).Trim() : null;
        }

        public static string TopicDomain(string topic)
        {
            switch (topic)
            {
                case "traffic": case "cycling": return Domains.Traffic;
                case "noise": case "pollution": return Domains.Environment;
                case "garbage": case "health": case "deathcare": case "crime": case "fire": case "post": case "education": return Domains.Services;
                case "electricity": case "water": return Domains.Utilities;
                case "housing": return Domains.Population;
                case "jobs": case "taxes": return Domains.Economy;
                case "transit": return Domains.Transit;
                default: return Domains.Happiness;
            }
        }

        // ---------------------------------------------------------------------------------------------------------
        // GET /traffic/hotspots
        // ---------------------------------------------------------------------------------------------------------
        static List<Problem> FromHotspots(JToken data)
        {
            var res = new List<Problem>();
            foreach (var h in data["hotspots"] as JArray ?? new JArray())
            {
                bool q = (bool?)h["qualifies"] ?? false; double sev = D(h, "severity");
                if (!q && sev < 20) continue;   // the doctor itself leaves these alone
                string kind = (string)h["kind"] == "highway-approach" ? "highway-approach" : (string)h["kind"] == "highway" ? "highway-congestion" : "congestion";
                double sr = D(h, "speedRatio", 1);
                var at = Loc.From(h["at"], Math.Max(150, D(h, "radius", 200)));
                string remedy = (string)h["suggestedRemedy"];
                // the doctor's own ladder (controls .. bypass) is used up here; the workbench's rungs 3-5 still can, so only a little less solvable
                bool exhausted = remedy != null && remedy.StartsWith("every applicable step", StringComparison.Ordinal);
                var p = P(Hotspots, Domains.Traffic, kind, $"traffic jam ({kind}) around ({at?.x:0},{at?.z:0}): {D(h, "lengthM"):0} m, speed {sr:P0} of the limit", at, Tier.Comfort,
                    // how bad: slowdown, stopped cars, the queue (a highway approach backs up at decent speed), and the doctor's own severity (~ vehicles stuck)
                    new[] { 1 - sr, D(h, "stopped") / 40, kind == "highway-approach" ? D(h, "lengthM") / 1500 : 0, sev / 150 }.Max(), exhausted ? 0.5 : 0.7, q ? 0.85 : 0.5, remedy, h, place: h["id"] != null ? Key((string)h["id"]) : null);
                p.reach.trips = D(h, "volumePerHour");
                foreach (var w in h["why"] as JArray ?? new JArray()) p.evidence.Add((string)w);
                if (h["alreadyTried"] is JArray tried && tried.Count > 0) p.evidence.Add("already tried here: " + string.Join(", ", tried));
                if (exhausted) p.evidence.Add("the traffic doctor's ladder is used up here: needs rung 3+ (network, rebuild, removal)");
                res.Add(p);
            }
            return res;
        }

        // ---------------------------------------------------------------------------------------------------------
        // GET /plan/service/review
        // ---------------------------------------------------------------------------------------------------------
        public const double ServiceCluster = 2000;   // outgrown buildings of one service closer than this are one shortage

        static List<Problem> FromServiceReview(JToken data)
        {
            var res = new List<Problem>();
            var all = (data as JArray ?? new JArray()).ToList();
            foreach (var g in all.Where(f => (string)f["verdict"] == "outgrown" && Loc.From(f["where"]) != null).GroupBy(f => Key((string)f["service"])))
            {
                var list = g.ToList(); var pts = list.Select(f => (D(f["where"], "x"), D(f["where"], "z"))).ToList();
                foreach (var c in Clusters(pts, ServiceCluster))
                {
                    var m = c.Select(i => list[i]).ToList();
                    double cap = m.Sum(f => D(f, "capacity")), need = m.Sum(f => D(f, "need"));
                    double cx = m.Average(f => D(f["where"], "x")), cz = m.Average(f => D(f["where"], "z"));
                    var medoid = m.OrderBy(f => Math.Pow(D(f["where"], "x") - cx, 2) + Math.Pow(D(f["where"], "z") - cz, 2)).First();
                    var at = new Loc(cx, cz, Math.Max(1000, m.Max(f => Math.Sqrt(Math.Pow(D(f["where"], "x") - cx, 2) + Math.Pow(D(f["where"], "z") - cz, 2))) + 1000));
                    string title = m.Count == 1 ? (string)medoid["text"] : $"{m.Count} {g.Key} buildings around ({cx:0},{cz:0}) are outgrown: capacity {cap:0}, the area needs ~{need:0}";
                    var p = P(ServiceReview, Domains.Services, "service-outgrown-" + g.Key, title, at, Tier.Comfort, Math.Min(1, Math.Max(0.2, (need - cap) / Math.Max(1, cap))), 0.8, 0.75,
                        (string)medoid["proposal"], new JArray(m), "b" + Key((string)medoid["building"]));
                    p.reach.citizens = Math.Max(need - cap, 0) * 2 + need * 0.2; p.reach.buildings = m.Count;
                    foreach (var f in m.OrderByDescending(f => D(f, "need") - D(f, "capacity")).Take(8)) p.evidence.Add((string)f["text"]);
                    res.Add(p);
                }
            }
            foreach (var f in all)
            {
                string verdict = (string)f["verdict"], svc = Key((string)f["service"]), b = "b" + Key((string)f["building"]);
                var at = Loc.From(f["where"], 1000);
                if (verdict == "missing")
                {
                    var p = P(ServiceReview, Domains.Services, "service-missing-" + svc, (string)f["text"], null, Tier.Goal, Clamp01(0.4 + D(f, "need") / 4000), 0.85, 0.8, (string)f["proposal"], f);
                    p.reach.citizens = D(f, "need") * 3; p.evidence.Add((string)f["text"]); res.Add(p);
                }
                if (verdict == "oversized")
                {
                    var p = P(ServiceReview, Domains.Economy, "service-oversized-" + svc, (string)f["text"], at, Tier.Comfort, 0.15, 0.6, 0.6, (string)f["proposal"], f, b);
                    p.reach.buildings = 1; p.evidence.Add((string)f["text"]); res.Add(p);
                }
            }
            return res;
        }

        // ---------------------------------------------------------------------------------------------------------
        // City-wide numbers: happiness, money, demand, labor, utilities
        // ---------------------------------------------------------------------------------------------------------
        static List<Problem> FromHappiness(JToken data, Ctx ctx)
        {
            var res = new List<Problem>();
            double avg = D(data, "averageHappiness", 100);
            if (ctx.population >= 200 && avg <= ctx.minHappiness)
            {
                var p = P(Happiness, Domains.Happiness, "below-target", $"happiness {avg:0} is at or below the target (above {ctx.minHappiness:0})", null, Tier.Limit,
                    0.3 + 0.7 * Clamp01((ctx.minHappiness + 1 - avg) / 20), 0.6, 0.95, raw: data);
                p.reach.citizens = ctx.population; p.evidence.Add($"average happiness {avg:0}, bound: above {ctx.minHappiness:0}"); res.Add(p);
            }
            if (data["factors"] is JObject fs)
                foreach (var kv in fs)
                {
                    double v = (double)kv.Value; if (v >= -1) continue;
                    var p = P(Happiness, Domains.Happiness, "factor-" + Key(kv.Key), $"happiness factor {kv.Key} is {v:0}", null, Tier.Comfort, Math.Min(1, -v / 8), 0.6, 0.9, raw: new JObject { [kv.Key] = kv.Value });
                    p.reach.citizens = ctx.population; p.evidence.Add($"the Happiness panel shows {kv.Key} {v:0}"); res.Add(p);
                }
            return res;
        }

        /// <summary>Money: the monthly balance and, when known, the money curve (per in-game day) decide the runway.</summary>
        static List<Problem> FromBudget(JToken data, Ctx ctx)
        {
            var res = new List<Problem>();
            double money = D(data, "money"), bal = D(data, "balance", D(data, "balancePerMonth"));
            double slope = MoneySlopePerDay(ctx.moneyHistory);   // NaN when unknown
            double perDay = !double.IsNaN(slope) ? slope : bal;   // the game's "month" is one in-game day (GET /economy/resources says so)
            // a falling money curve with a positive running balance is construction spending, not a money problem
            if (bal >= 0 && money >= 0) return res;
            double runway = perDay < 0 ? Math.Max(0, money) / -perDay : double.PositiveInfinity;
            bool limit = money < 0 || (bal < 0 && perDay < 0 && runway < ctx.minRunwayDays * 3);
            var p = P(Budget, Domains.Economy, "money-falling", $"money is falling: balance {bal:0}/month" + (double.IsNaN(slope) ? "" : $", {slope:0}/day") + (double.IsInfinity(runway) ? "" : $", runs out in ~{runway:0} days"),
                null, limit ? Tier.Limit : Tier.Goal, double.IsInfinity(runway) ? 0.2 : Clamp01(ctx.minRunwayDays * 2 / Math.Max(1, runway)), 0.7, double.IsNaN(slope) ? 0.6 : 0.9, raw: data);
            p.reach.citizens = Math.Max(ctx.population, 1000);
            p.evidence.Add($"money {money:0}, monthly balance {bal:0}");
            if (data["expenses"] is JObject ex && ex.Count > 0)
                p.evidence.Add("biggest expenses: " + string.Join(", ", ex.Properties().OrderByDescending(x => Math.Abs((double)x.Value)).Take(3).Select(x => $"{x.Name} {Math.Abs((double)x.Value):0}")));
            if (D(data["loan"], "dailyPayment") > 0) p.evidence.Add($"loan payment {D(data["loan"], "dailyPayment"):0}/day");
            res.Add(p);
            return res;
        }

        /// <summary>
        /// The goal itself: fewer people than the goal and the city doesn't get there on its own (population per game day from
        /// GET /city/statistics/history?type=Population, else people moving in). Goal tier; Causes names why (roads, outside
        /// connection, residential zoning, power/water/sewage, demand). On an empty map it is problem #1.
        /// </summary>
        static List<Problem> FromCity(JToken data, Ctx ctx)
        {
            var res = new List<Problem>();
            // unlocked signature buildings belong in the city (playtest feedback): free, attractive, part of what makes it a city
            foreach (var name in (data["signaturesToPlace"] as JArray ?? new JArray()).Select(x => (string)x).Where(x => x != null))
            {
                var sp = P(City, Domains.Happiness, "signature-unplaced", $"signature building {name} is unlocked but not placed", null, Tier.Goal, 0.55, 0.9, 0.95,
                    $"place it where its wellbeing effect reaches the most homes (GET /plan/effect prefab={name}, then plan_site / place)", new JValue(name), "s" + Key(name));
                sp.reach.citizens = 500; sp.evidence.Add("GET /city lists it under signaturesToPlace");
                res.Add(sp);
            }
            double pop = D(data, "population"), gap = ctx.targetPopulation - pop, movingIn = D(data, "movingIn");
            if (gap <= 0) return res;
            double perDay = MoneySlopePerDay(ctx.populationHistory);   // same least squares, on the population curve
            double needed = Math.Max(50, gap * 0.02);   // reaching the goal within ~50 game days counts as growing on its own
            bool growing = !double.IsNaN(perDay) ? perDay >= needed : movingIn >= Math.Max(20, gap * 0.002);
            if (growing) return res;
            var p = P(City, Domains.Population, "below-goal", $"population {pop:N0} of {ctx.targetPopulation:N0}: the city doesn't get there on its own" + (double.IsNaN(perDay) ? $" ({movingIn:0} moving in)" : $" ({perDay:+0;-0}/day, needs about {needed:0}/day)"),
                null, Tier.Goal, 0.5 + 0.5 * Clamp01(gap / ctx.targetPopulation), 0.95, 0.95, raw: data);
            p.reach.citizens = gap;
            p.evidence.Add($"population {pop:0}, goal {ctx.targetPopulation}, moving in {movingIn:0}" + (double.IsNaN(perDay) ? "" : $", growth {perDay:0}/game day"));
            res.Add(p);
            return res;
        }

        /// <summary>Least-squares slope of money over the history points (daysAgo, value), per in-game day. NaN if too few.</summary>
        public static double MoneySlopePerDay(JToken hist)
        {
            var pts = (hist?["points"] as JArray)?.Select(p => (x: -D(p, "daysAgo"), y: D(p, "value"))).ToList();
            if (pts == null || pts.Count < 4) return double.NaN;
            double mx = pts.Average(p => p.x), my = pts.Average(p => p.y), sxx = pts.Sum(p => (p.x - mx) * (p.x - mx));
            return sxx <= 1e-9 ? double.NaN : pts.Sum(p => (p.x - mx) * (p.y - my)) / sxx;
        }

        static List<Problem> FromDemand(JToken data, Ctx ctx)
        {
            var res = new List<Problem>();
            var r = data["residential"]; if (r == null) return res;
            double best = new[] { D(r, "low"), D(r, "medium"), D(r, "high") }.Max();
            if (ctx.population >= ctx.targetPopulation || best >= 15) return res;
            var p = P(Demand, Domains.Population, "growth-stalled", $"residential demand is only {best:0}/100 while the goal is {ctx.targetPopulation} people ({ctx.population:0} now)", null, Tier.Goal,
                0.4 + 0.6 * Clamp01((15 - best) / 30), 0.5, 0.85, raw: r);
            p.reach.citizens = Math.Max(0, ctx.targetPopulation - ctx.population);
            p.evidence.Add($"residential demand low {D(r, "low"):0}, medium {D(r, "medium"):0}, high {D(r, "high"):0}");
            res.Add(p);
            return res;
        }

        /// <summary>Negative residential demand factors (game's DemandFactor names), worst first.</summary>
        public static List<(string factor, double value)> NegativeResidentialFactors(JToken demand)
        {
            var r = demand?["residential"]; var sum = new Dictionary<string, double>();
            if (r == null) return new List<(string, double)>();
            foreach (var k in new[] { "lowFactors", "mediumFactors", "highFactors" })
                if (r[k] is JObject o) foreach (var kv in o) sum[kv.Key] = (sum.TryGetValue(kv.Key, out var v) ? v : 0) + (double)kv.Value;
            return sum.Where(kv => kv.Value < 0).OrderBy(kv => kv.Value).Select(kv => (kv.Key, kv.Value)).ToList();
        }

        static List<Problem> FromLabor(JToken data, Ctx ctx)
        {
            var res = new List<Problem>();
            double u = D(data, "unemploymentPercent"), workable = D(data, "workable", D(data, "workers")), homeless = D(data, "homeless");
            var free = data["freeJobs"];
            if (ctx.population >= 500 && u >= 8)
            {
                var p = P(Labor, Domains.Economy, "unemployment", $"unemployment is {u:0.#} %", null, Tier.Comfort, Clamp01((u - 4) / 20), 0.5, 0.9, raw: data);
                p.reach.citizens = workable * u / 100; p.evidence.Add($"{u:0.#} % unemployed, free jobs {D(free, "total"):0}"); res.Add(p);
            }
            if (ctx.population >= 500 && u < 4 && D(free, "total") > Math.Max(50, D(data, "workers") * 0.15))
            {
                var p = P(Labor, Domains.Economy, "worker-shortage", $"{D(free, "total"):0} jobs stay empty (unemployment only {u:0.#} %)", null, Tier.Comfort, Clamp01(D(free, "total") / Math.Max(1, D(data, "workers")) * 2), 0.5, 0.8, raw: data);
                p.reach.buildings = D(free, "total") / 10; p.evidence.Add("companies can't find workers"); res.Add(p);
            }
            if (ctx.population >= 500 && homeless >= Math.Max(20, ctx.population * 0.005))
            {
                var p = P(Labor, Domains.Population, "homelessness", $"{homeless:0} homeless citizens", null, Tier.Comfort, Clamp01(homeless / ctx.population * 20), 0.5, 0.9, raw: data);
                p.reach.citizens = homeless; p.evidence.Add($"{homeless:0} homeless"); res.Add(p);
            }
            return res;
        }

        static List<Problem> FromUtilities(JToken data, Ctx ctx)
        {
            var res = new List<Problem>();
            foreach (var (k, kind, prodKey) in new[] { ("electricity", "power-deficit", "production"), ("water", "water-deficit", "capacity"), ("sewage", "sewage-deficit", "capacity") })
            {
                var s = data[k]; if (s == null) continue;
                double prod = D(s, prodKey), use = D(s, "consumption"), imported = D(s, "imported");
                if (use > 0 && prod < use * 0.98)
                {
                    var p = P(Utilities, Domains.Utilities, kind, $"{k}: {prod:0} produced for {use:0} used" + (imported > 0 ? $" ({imported:0} imported)" : ""), null, Tier.Goal, Clamp01(1 - prod / use) * (imported >= use - prod ? 0.4 : 1), 0.9, 0.95, raw: s);
                    p.reach.citizens = ctx.population * Clamp01(1 - prod / use) + 1; p.evidence.Add($"{k} production {prod:0}, use {use:0}"); res.Add(p);
                }
            }
            return res;
        }

        /// <summary>
        /// senses: GET /geist/senses/pathfail (PathFailureSenses): ONE city-wide problem (failed route searches, with the districts
        /// and the asking systems as evidence) plus a problem of its own only for a place far above the others (3 x the mean, >= 100).
        /// Most failures are capacity, not roads (no free job, no school seat): Causes links those shares to their shortages.
        /// </summary>
        static List<Problem> FromPathfinding(JToken data)
        {
            var res = new List<Problem>();
            double failures = D(data, "failures"), queries = D(data, "queries"), perHour = D(data, "failuresPerHour");
            if (failures < 20 || queries <= 0) return res;
            double share = failures / queries;
            var spots = (data["hotspots"] as JArray ?? new JArray()).Where(h => D(h, "count") > 0).ToList();
            var p = P(Pathfinding, Domains.Traffic, "pathfind-failures", $"{failures:0} of {queries:0} route searches failed ({share:P0}) in {D(data, "windowMinutes"):0} game minutes", null, Tier.Comfort,
                Math.Min(1, share * 2), 0.6, 0.8, raw: data);
            p.reach.trips = perHour;
            foreach (var g in (data["bySource"] as JArray ?? new JArray()).OrderByDescending(g => D(g, "failures")).Take(5))
                p.evidence.Add($"{g["system"]} -> {g["destination"]}: {D(g, "failures"):0} failed ({D(g, "failShare"):P0} of its searches)");
            if (spots.Count > 0) p.evidence.Add("most at: " + string.Join(", ", spots.OrderByDescending(h => D(h, "count")).Take(6).Select(h => $"{(string)h["place"]?["label"]} {D(h, "count"):0}")));
            res.Add(p);
            double mean = spots.Count > 0 ? spots.Average(h => D(h, "count")) : 0;
            foreach (var h in spots.Where(h => spots.Count >= 3 && D(h, "count") >= Math.Max(100, 3 * mean)))
            {
                var place = h["place"]; var at = Loc.From(place?["at"], 400); double n = D(h, "count");
                var q = P(Pathfinding, Domains.Traffic, "pathfind-failures", $"{n:0} trips can't find a way near {(string)place?["label"] ?? "?"} ({n / Math.Max(1, mean):0.0} x the city average)", at, Tier.Comfort, Ingest.Clamp01(n / 300), 0.6, 0.8, raw: h,
                    place: place?["key"] != null ? Key((string)place["key"]) : null);
                q.reach.trips = n; q.evidence.Add($"{n:0} failed routes here, city average per place {mean:0}"); res.Add(q);
            }
            return Merge(res);
        }

        /// <summary>
        /// Housekeeping the autopilot used to do on a timer (now an issue the workbench answers): loose pipes/cables nobody
        /// uses, and big (non-growable) buildings no road reaches. Source = Collector's in-process read (DiagnosisApi.Game.cs):
        /// { dangling:[{id,prefab,x,z}], noAccess:[{id,prefab,x,z}] }.
        /// </summary>
        static List<Problem> FromUpkeep(JToken data)
        {
            var res = new List<Problem>();
            var dangling = data["dangling"] as JArray ?? new JArray();
            if (dangling.Count > 0)
            {
                var at = new Loc(dangling.Average(d => D(d, "x")), dangling.Average(d => D(d, "z")), 300);
                var p = P(Upkeep, Domains.Utilities, "dangling-network", $"{dangling.Count} pipe/cable piece(s) end loose and serve nothing", null, Tier.Comfort, 0.25, 0.95, 0.95,
                    "remove them (POST /build/pipes/cleanup)", data["dangling"]);
                p.reach.buildings = dangling.Count;
                p.evidence.Add("loose: " + string.Join(", ", dangling.Take(8).Select(d => $"{d["prefab"]} at ({D(d, "x"):0},{D(d, "z"):0})")));
                res.Add(p);
            }
            foreach (var b in data["noAccess"] as JArray ?? new JArray())
            {
                var at = Loc.From(b, 150);
                var p = P(Upkeep, Domains.Services, "no-road-access", $"{b["prefab"]} at ({D(b, "x"):0},{D(b, "z"):0}) has no road to its entrance", at, Tier.Comfort, 0.8, 0.85, 0.95,
                    "link or extend a road to its entrance (POST /build/connect-access)", b, "b" + Key((string)b["id"]));
                p.reach.buildings = 20;   // ponytail: a big building serves a neighbourhood; ~20 buildings' worth until its real catchment is known
                p.evidence.Add($"the game shows 'No Car Access' on {b["prefab"]} ({b["id"]})");
                res.Add(p);
            }
            // a road ending a few metres short of another road gets no power, water, sewage or cars (playtest feedback)
            foreach (var g in data["roadGaps"] as JArray ?? new JArray())
            {
                var p = P(Upkeep, Domains.Traffic, "road-gap", $"{g["prefab"]} ends {D(g, "gap"):0.#} m short of a road at ({D(g, "x"):0},{D(g, "z"):0}): not joined, so no power, water or sewage get through", Loc.From(g, 100), Tier.Goal, 0.7, 0.95, 0.9,
                    $"join it: POST /build/net from ({D(g, "x"):0.#},{D(g, "z"):0.#}) to ({D(g, "toX"):0.#},{D(g, "toZ"):0.#})", g, "e" + Key((string)g["id"]));
                p.reach.buildings = 10;   // ponytail: a cut-off street serves a block or two; refine with the buildings along it if it matters
                p.evidence.Add($"loose end of {g["id"]} at ({D(g, "x"):0},{D(g, "z"):0}), nearest road {D(g, "gap"):0.#} m ahead at ({D(g, "toX"):0},{D(g, "toZ"):0})");
                res.Add(p);
            }
            // half-zoned blocks (playtest: "only zoning half the available space"): zones without gaps
            foreach (var hz in (data["halfZoned"] as JArray ?? new JArray()).Where(h => D(h, "cells") >= 12))
            {
                var p = P(Upkeep, Domains.Zoning, "half-zoned", $"{D(hz, "blocks"):0} zone block(s) around ({D(hz, "x"):0},{D(hz, "z"):0}) are only partly zoned: {D(hz, "cells"):0} cells left empty", Loc.From(hz, 200), Tier.Goal,
                    Clamp01(0.3 + D(hz, "cells") / 600), 0.95, 0.9, $"POST /build/zone/complete x={D(hz, "x"):0} z={D(hz, "z"):0} radius=200", hz);
                p.reach.buildings = D(hz, "cells") / 4;   // ponytail: ~4 cells per growable
                p.evidence.Add($"{D(hz, "cells"):0} empty cells in {D(hz, "blocks"):0} block(s) that are zoned elsewhere");
                res.Add(p);
            }
            // development points nobody spends (playtest: 22 points left lying): spend them as they come (goal tier: it costs
            // nothing, so the sprint phase must not hold it back like comfort work)
            var dev = data["devPoints"];
            if (dev != null && D(dev, "points") > 0 && (dev["buyable"] as JArray)?.Count > 0)
            {
                var nodes = (JArray)dev["buyable"];
                var p = P(Upkeep, Domains.Economy, "unspent-dev-points", $"{D(dev, "points"):0} development point(s) unspent; {nodes.Count} node(s) can be bought now", null, Tier.Goal, Clamp01(0.3 + D(dev, "points") / 40), 1, 1,
                    "POST /progression/devtree/unlock {node} - pick what the city needs next", dev);
                p.evidence.Add("buyable: " + string.Join(", ", nodes.Take(8).Select(n => $"{n["node"]} ({n["service"]}, {n["cost"]})")));
                res.Add(p);
            }
            return res;
        }
    }
}
