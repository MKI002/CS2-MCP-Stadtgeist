using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Geist.Diagnosis;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Tests
{
    /// <summary>Diagnosis: the problem board against real lab states (fixtures/grantley-labor-*) and the scenario frames in
    /// fixtures/geist/diagnosis (failure-cases.md). "dotnet run -- Diagnosis" runs only these and prints each board.</summary>
    public static class DiagnosisTests
    {
        static readonly Goal Goal250k = new Goal { text = "250k residents, stable money, happiness 4/5", population = 250000, bounds = new Bounds { minHappiness = 4 } };

        static readonly Dictionary<string, string> StateFiles = new Dictionary<string, string>
        {
            ["city"] = Ingest.City, ["audit"] = Ingest.Audit, ["traffic_hotspots"] = Ingest.Hotspots, ["plan_service_review"] = Ingest.ServiceReview, ["city_notifications"] = Ingest.Notifications,
            ["city_happiness"] = Ingest.Happiness, ["city_budget"] = Ingest.Budget, ["city_demand"] = Ingest.Demand, ["city_labor"] = Ingest.Labor,
        };

        /// <summary>A captured city state, evaluated 'evals' times half an hour apart (enough for the debounced events).</summary>
        public static Board FromState(string state, Action<Dictionary<string, JToken>> mutate = null, int evals = 3, EventBus bus = null)
        {
            var src = StateFiles.Where(kv => File.Exists(Repo.Path("fixtures", state, kv.Key + ".json"))).ToDictionary(kv => kv.Value, kv => Fixture.Load(state, kv.Key));
            mutate?.Invoke(src);
            var b = new Board(bus ?? new EventBus()) { goal = Goal250k };
            for (int i = 0; i < evals; i++) { foreach (var kv in src) b.Set(kv.Key, kv.Value, i * 0.5); b.Evaluate(i * 0.5, (string)src[Ingest.City]?["date"]); }
            return b;
        }

        /// <summary>A scenario: frames of endpoint answers (fixtures/geist/diagnosis/name.json).</summary>
        public static Board FromFrames(string name, EventBus bus = null)
        {
            var f = JObject.Parse(Repo.Read("fixtures", "geist", "diagnosis", name + ".json"));
            var b = new Board(bus ?? new EventBus()) { goal = f["goal"].ToObject<Goal>() };
            foreach (var fr in f["frames"])
            {
                double h = (double)fr["hour"];
                foreach (var kv in (JObject)fr["sources"]) b.Set(kv.Key, kv.Value, h);
                b.Evaluate(h, (string)fr["gameTime"]);
            }
            return b;
        }

        static void Print(string title, Board b, int n = 12)
        {
            Console.WriteLine($"  --- {title}");
            int rank = 0;
            foreach (var p in b.Ranked().Take(n))
            {
                Console.WriteLine($"  {++rank,2}. {p.priority,7:0.0} {p.effectiveTier,-7} {p.id}  {p.title}");
                foreach (var s in b.Open.Where(s => s.causeId == p.id).OrderByDescending(s => s.priority).Take(4))
                    Console.WriteLine($"             <- {s.id} ({s.causes.First(l => l.id == p.id).rule})");
            }
        }
        static Problem Root(Board b, Problem p) { for (int i = 0; i < 12 && p?.causeId != null; i++) p = b.Get(p.causeId); return p; }
        static int RankOf(Board b, string idPrefix) => b.Ranked().FindIndex(p => p.id.StartsWith(idPrefix)) + 1;

        // ---------------------------------------------------------------------------------------------------------
        // Real lab city (Grantley Labor, 199 798 people)
        // ---------------------------------------------------------------------------------------------------------
        [Test] public static void LabTopTenReadsLikeAPlanner()
        {
            var b = FromState("grantley-labor-a"); Print("grantley-labor-a (night)", b);
            var top = b.Ranked().Take(10).ToList();
            // F4: unemployment 27 % has its cause (too few jobs) on the board, ranked first among comfort problems
            var unemployment = b.Open.First(p => p.kind == "unemployment");
            Assert.Equal("economy:job-shortage:city", unemployment.causeId, "unemployment is caused by the job shortage");
            Assert.True(RankOf(b, "economy:job-shortage") >= 1 && RankOf(b, "economy:job-shortage") <= 3, "job shortage in the top 3, was " + RankOf(b, "economy:job-shortage"));
            // F1: the hearse backlog (300+ icons) is on the board with capacity as its cause, high up
            var hearse = b.Open.Where(p => p.kind == "deathcare-backlog").OrderByDescending(p => p.reach.buildings).First();
            Assert.True(hearse.reach.buildings >= 100, "hearse backlog counts the icons: " + hearse.reach.buildings);
            Assert.True(b.Get(hearse.causeId)?.kind == "service-outgrown-deathcare" || hearse.causeId == null, "hearses: capacity cause, not traffic (" + hearse.causeId + ")");
            Assert.True(top.Any(p => p.kind == "service-outgrown-deathcare" || p.kind == "deathcare-backlog"), "deathcare in the top 10");
            // F7: the city entrance jam is in the top 10
            Assert.True(top.Any(p => p.id == "traffic:highway-approach:hw-870039-3" || Root(b, b.Get("traffic:highway-approach:hw-870039-3"))?.priority >= top.Last().priority), "the 1.1 km queue at the city entrance is in the top 10");
            // housekeeping never outranks real problems
            Assert.True(!top.Take(5).Any(p => p.kind == "undistricted" || p.kind == "stops-unused"), "no housekeeping in the top 5");
            Assert.True(!b.Open.Any(p => p.tier == Tier.Limit), "happiness 70 = Content = 4/5 and +13 M/month: no bound is broken");
        }

        [Test] public static void LabRushHourKeepsTheSameCauses()
        {
            var a = FromState("grantley-labor-a"); var b = FromState("grantley-labor-b"); Print("grantley-labor-b (rush hour)", b);
            Assert.True(RankOf(b, "economy:job-shortage") <= 3, "job shortage still top 3 at rush hour");
            Assert.True(b.Ranked().Take(10).Count(p => p.domain == Domains.Traffic) >= a.Ranked().Take(10).Count(p => p.domain == Domains.Traffic), "rush hour: traffic ranks at least as high as at night");
        }

        [Test] public static void UnhappyLabLeadsWithTheBoundAndItsChain()
        {
            var bus = new EventBus();
            var b = FromState("grantley-labor-a", s => { s[Ingest.Happiness]["averageHappiness"] = 52; s[Ingest.City]["happiness"] = 52; }, bus: bus);
            Print("grantley-labor-a, happiness 52", b);
            var top = b.Ranked().First();
            Assert.Equal(Tier.Limit, top.effectiveTier, "the #1 problem threatens the happiness bound");
            var below = b.Open.First(p => p.kind == "below-target");
            Assert.True(Root(b, below).kind == "job-shortage", $"happiness bound -> ... -> job shortage (root was {Root(b, below).id})");
            Assert.True(bus.Since(0).events.Any(e => e.type == EventTypes.BoundViolated && e.issueId == below.id), "bound.violated raised");
            Assert.True(bus.Since(0).events.Count(e => e.type == EventTypes.BoundViolated) == 1, "raised once, not every evaluation");
        }

        [Test] public static void BoardIsAValidContract()
        {
            var board = FromState("grantley-labor-a").ToBoard(20);
            var ids = new HashSet<string>(board.issues.Select(i => i.id));
            Assert.True(board.issues.Count >= 10, "at least 10 issues");
            foreach (var i in board.issues)
            {
                Assert.True(Domains.All.Contains(i.domain), i.id + " domain");
                Assert.True(i.id.StartsWith(i.domain + ":" + i.kind + ":"), i.id + " = domain:kind:place");
                Assert.True(i.severity >= 0 && i.severity <= 100 && i.confidence > 0 && i.confidence <= 1, i.id + " ranges");
                foreach (var c in i.causedBy) { Assert.True(ids.Contains(c.issueId), $"{i.id} cause {c.issueId} on the board"); Assert.True(board.issues.First(x => x.id == c.issueId).symptoms.Contains(i.id), "symptoms mirror causedBy"); }
                foreach (var s in i.symptoms) Assert.True(board.issues.Any(x => x.id == s && x.causedBy.Any(c => c.issueId == i.id)), "causedBy mirrors symptoms");
            }
            for (int k = 1; k < board.issues.Count; k++) Assert.True(board.issues[k - 1].priority >= board.issues[k].priority, "sorted by priority");
            Assert.True(board.issues[0].causedBy.Count == 0, "the first issue is a root cause, not a symptom");
            var json = ContractTests.Json(board);
            Assert.True(JObject.Parse(json)["issues"][0]["evidence"] != null, "serializes");
        }

        // ---------------------------------------------------------------------------------------------------------
        // Scenarios from failure-cases.md
        // ---------------------------------------------------------------------------------------------------------
        [Test] public static void F1_HearseBacklogIsCaughtEarlyAtItsCapacityCause()
        {
            var bus = new EventBus();
            var b = FromFrames("f1-hearse-rising", bus); Print("f1-hearse-rising", b, 5);
            var rising = bus.Since(0).events.FirstOrDefault(e => e.type == Board.IssueRising && ((string)e.data?["symptom"] ?? "").Contains("deathcare-backlog"));
            Assert.True(rising != null, "issue.rising for the hearse backlog");
            Assert.True(rising.text.Contains("x"), rising.text);
            // frames 4 h apart: 78 (event) -> 178 (x2.3 since the event: again) -> 259 (x1.5, 4 h: quiet)
            Assert.Equal(2, bus.Since(0).events.Count(e => e.type == Board.IssueRising), "again only after doubling again or 6 game hours, not every frame");
            // the frames are 5 -> 18 -> 78 -> 178 -> 259: it must fire by the third frame (78), long before 259
            Assert.True(new[] { "00:00", "04:00" }.Any(t => rising.gameTime.EndsWith(t)), "fires by the 78-icon frame (04:00), not at 178 or 259: " + rising.gameTime);
            var hearse = b.Open.Where(p => p.kind == "deathcare-backlog").OrderByDescending(p => p.reach.buildings).First();
            Assert.True(b.Get(hearse.causeId)?.kind == "service-outgrown-deathcare", "cause = deathcare capacity, not the jam: " + hearse.causeId);
            Assert.True(Board.ToIssue(hearse, new HashSet<string>()).trend > 0, "trend positive");
        }

        [Test] public static void F2_GarbageTrucksStuckPointAtTheJam()
        {
            var b = FromFrames("f2-garbage-trucks-stuck"); Print("f2-garbage-trucks-stuck", b, 5);
            var garbage = b.Open.First(p => p.kind == "garbage-backlog");
            var cause = b.Get(garbage.causeId);
            Assert.True(cause != null && Causes.IsJam(cause), "garbage is listed under the jam the trucks stand in: " + garbage.causeId);
            Assert.True(garbage.causes.Any(l => l.rule == "service-vehicles-stuck-in-jam" && l.confidence >= 0.8), "rule service-vehicles-stuck-in-jam with high confidence");
            Assert.True(cause.at.Dist(garbage.at) > 400, "the cause lies outside the symptom area (F2: the access road, not the homes)");
        }

        [Test] public static void F3_ThreeSupplyIconsAreOneUnconnectedArea()
        {
            var b = FromFrames("f3-unserviced-area"); Print("f3-unserviced-area", b, 5);
            var area = b.Open.Single(p => p.kind == "unserviced-area");
            Assert.Equal(3, b.Open.Count(p => p.causeId == area.id && (p.kind == "no-water" || p.kind == "no-power" || p.kind == "no-sewage")), "water, power, sewage under one cause");
            Assert.True(RankOf(b, area.id) <= 2, "the unconnected area is among the top 2, was " + RankOf(b, area.id));
            Assert.True(area.effectiveTier == Tier.Goal, "it threatens the goal");
        }

        [Test] public static void F5_WanderingHotspotsAreOneCorridor()
        {
            var b = FromFrames("f5-wandering-jam"); Print("f5-wandering-jam", b, 5);
            var corr = b.Open.Where(p => p.kind == "corridor").ToList();
            Assert.Equal(1, corr.Count, "one corridor problem");
            Assert.True(b.Open.Where(p => p.kind == "congestion").All(h => h.causeId == corr[0].id), "every hotspot sits under the corridor");
            Assert.True(corr[0].evidence.Any(e => e.Contains("moved")), "the corridor knows the jam moved along it");
        }

        [Test] public static void DoD_MoneyBoundBreaksAndLeads()
        {
            var bus = new EventBus();
            var b = FromFrames("dod-money-falling", bus); Print("dod-money-falling", b, 5);
            var top = b.Ranked().First();
            Assert.Equal("economy:money-falling:city", top.id, "money falling leads");
            Assert.True(bus.Since(0).events.Any(e => e.type == EventTypes.BoundViolated && e.issueId == top.id), "bound.violated for money");
            Assert.True(top.causes.Any(l => l.rule == "money-imports") || b.Open.Any(p => p.causeId == top.id), "money has causes on the board (imports / oversized)");
        }

        [Test] public static void LabWithSensesShowsDistinctProblemsFirst()
        {
            // real Thread-A answers recorded from Grantley Labor (fixtures/geist/diagnosis/labor-*.json)
            var b = FromState("grantley-labor-a", s =>
            {
                s[Ingest.Pathfinding] = JToken.Parse(Repo.Read("fixtures", "geist", "diagnosis", "labor-pathfail.json"));
                s[Ingest.ServiceSenses] = JToken.Parse(Repo.Read("fixtures", "geist", "diagnosis", "labor-services.json"));
            });
            Print("grantley-labor-a + Thread-A senses", b);
            var board = b.ToBoard(20);
            var first = board.issues.Take(10).ToList();
            Assert.True(first.All(i => !i.causedBy.Any(c => b.Get(i.id).causeId == c.issueId)), "the first 10 issues are causes, symptoms come after");
            Assert.True(first.Count(i => i.kind == "pathfind-failures") <= 1, "failed routes are one city-wide issue, not one per district");
            Assert.True(!first.Any(i => i.kind == "congestion" && b.Get(i.id).causeId != null), "a hotspot inside a corridor is not listed next to it");
            var hearse = b.Open.Where(p => p.kind == "deathcare-backlog").OrderByDescending(p => p.reach.buildings).First();
            Assert.True(hearse.causes.Any(l => l.rule == "service-capacity" && l.confidence >= 0.85), "senses: 606 of 693 deathcare cases have no vehicle -> capacity");
            var pf = b.Open.Single(p => p.kind == "pathfind-failures" && p.at == null);
            Assert.True(pf.causes.Any(l => l.rule == "pathfind-shortage"), "failed searches are traced to shortages (jobs, schools ...)");
        }

        /// <summary>The game evaluates in a frame: the whole re-ingest + rules + scoring must stay small (Mono is ~3-5x slower than this).</summary>
        [Test] public static void EvaluateIsCheap()
        {
            var b = FromState("grantley-labor-b", s =>
            {
                s[Ingest.Pathfinding] = JToken.Parse(Repo.Read("fixtures", "geist", "diagnosis", "labor-pathfail.json"));
                s[Ingest.ServiceSenses] = JToken.Parse(Repo.Read("fixtures", "geist", "diagnosis", "labor-services.json"));
            });
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 10; i++) b.Evaluate(10 + i * 0.1);
            double eval = sw.Elapsed.TotalMilliseconds / 10; sw.Restart();
            for (int i = 0; i < 10; i++) b.Export();
            double export = sw.Elapsed.TotalMilliseconds / 10;
            Console.WriteLine($"  Evaluate {eval:0.0} ms, Export {export:0.0} ms, {b.Open.Count()} open problems");
            var ctx = new Ingest.Ctx { population = 200000 };
            foreach (var k in b.SourceHours.Keys) ctx.present.Add(k);
            foreach (var k in b.SourceHours.Keys.ToList())
            {
                sw.Restart(); List<Problem> ps = null; for (int i = 0; i < 10; i++) ps = Ingest.From(k, b.Source(k), ctx);
                Console.WriteLine($"    ingest {k}: {sw.Elapsed.TotalMilliseconds / 10:0.00} ms, {ps.Count} problems");
            }
            var all = b.SourceHours.Keys.SelectMany(k => Ingest.From(k, b.Source(k), ctx)).ToList();
            var cctx = new Causes.Ctx { labor = b.Source(Ingest.Labor), demand = b.Source(Ingest.Demand), services = b.Source(Ingest.ServiceSenses) };
            Causes.Apply(all.Select(p => p.Copy()).ToList(), cctx);
            sw.Restart(); for (int i = 0; i < 10; i++) { var l = all.Select(p => p.Copy()).ToList(); Causes.Apply(l, cctx); Causes.PickPrimary(l); }
            Console.WriteLine($"    causes (warm): {sw.Elapsed.TotalMilliseconds / 10:0.00} ms on {all.Count}");
            sw.Restart(); for (int i = 0; i < 10; i++) Board.Score(b.Open.ToList(), 200000);
            Console.WriteLine($"    score: {sw.Elapsed.TotalMilliseconds / 10:0.00} ms");
            Assert.True(eval < 10 && export < 30, $"Evaluate under 10 ms, Export under 30 ms here (was {eval:0.0} / {export:0.0})");
        }

        [Test] public static void DeathcareFailsAndHospitalTripsFailAreCapacity()
        {
            // senses: Grantley Labor 2029-01-07: deathcare 1148 open requests, 1137 failing, 5 of 99 hearses stuck; 87 % of hospital trips fail
            var b = FromState("grantley-labor-b", s =>
            {
                s[Ingest.ServiceSenses] = JToken.Parse(Repo.Read("fixtures", "geist", "senses", "services.json"));
                s[Ingest.Pathfinding] = JToken.Parse(Repo.Read("fixtures", "geist", "senses", "pathfail.json"));
            });
            Print("grantley-labor-b + senses fixtures (A)", b, 8);
            var hearse = b.Open.Where(p => p.kind == "deathcare-backlog").OrderByDescending(p => p.reach.buildings).First();
            var cap = hearse.causes.FirstOrDefault(l => l.rule == "service-capacity");
            Assert.True(cap != null && cap.confidence >= 0.85 && hearse.causeId == cap.id, "deathcare: capacity is the primary cause with high confidence");
            Assert.True(!hearse.causes.Any(l => l.rule.StartsWith("service-near-jam") || l.rule.StartsWith("service-vehicles-stuck")), "not traffic: 5 of 99 hearses stuck");
            Assert.True(hearse.evidence.Any(e => e.Contains("failed by the dispatcher")), "the failing requests are in the evidence");
            Assert.True(RankOf(b, hearse.causeId) <= 3, $"1640 dead waiting for transport: the deathcare shortage is a top-3 problem (rank {RankOf(b, hearse.causeId)})");
            var pf = b.Open.Single(p => p.kind == "pathfind-failures" && p.at == null);
            Assert.True(pf.causes.Any(l => l.rule == "pathfind-shortage" && b.Get(l.id).kind.Contains("healthcare")), "hospital trips that fail point at the healthcare shortage");
        }

        /// <summary>Fresh map (Cape Coral as recorded at the start: 0 people, demand 100, nothing built), goal 10 000.</summary>
        static Board Fresh(EventBus bus, double roads, double fromOutside, int zonedLow, double perDay = double.NaN, int pop = 0, double power = 0)
        {
            var b = new Board(bus) { goal = new Goal { population = 10000, bounds = new Bounds { minHappiness = 4 } } };
            for (int i = 0; i < 3; i++)
            {
                double h = i * 0.5;
                b.Set(Ingest.City, JObject.FromObject(new { name = "Cape Coral", population = pop, movingIn = 0, happiness = 50, money = 1000000, balancePerMonth = 0, date = "2026-01-06 14:18" }), h);
                b.Set(Ingest.Budget, JObject.FromObject(new { money = 1000000, balance = 0, income = new { }, expenses = new { }, loan = new { amount = 0, dailyPayment = 0 } }), h);
                b.Set(Ingest.Demand, JObject.Parse("{\"residential\":{\"low\":100,\"medium\":0,\"high\":0,\"lowFactors\":{\"BuildingDemand\":100}}}"), h);
                b.Set(Ingest.Happiness, JObject.FromObject(new { averageHappiness = 50, factors = new { } }), h);
                b.Set(Ingest.Utilities, JObject.FromObject(new { electricity = new { production = power, consumption = 0, imported = 0 }, water = new { capacity = 0, consumption = 0 }, sewage = new { capacity = 0, consumption = 0 } }), h);
                b.Set(Ingest.Notifications, JObject.Parse("{\"total\":1,\"counts\":{\"Powerline Not Connected\":1},\"items\":[{\"type\":\"Powerline Not Connected\",\"priority\":\"Warning\",\"at\":{\"x\":-2022.22,\"y\":540.95,\"z\":1515.8}}]}"), h);
                b.Set(Ingest.Upkeep, JObject.FromObject(new { dangling = new object[0], noAccess = new object[0], growth = new { roadsOwned = roads, roadsFromOutside = fromOutside, outsideRoadConnections = 2, residentialVacantCells = new { low = zonedLow, medium = 0, high = 0, other = 0 } } }), h);
                if (!double.IsNaN(perDay)) b.Set(Ingest.PopulationHistory, JObject.FromObject(new { points = Enumerable.Range(0, 9).Select(k => new { daysAgo = (8 - k) / 4.0, value = pop - perDay * (8 - k) / 4.0 }) }), h);
                b.Evaluate(h, "2026-01-06 14:18");
            }
            return b;
        }

        [Test] public static void EmptyMapLeadsWithTheGoalAndItsCauses()
        {
            var bus = new EventBus();
            var b = Fresh(bus, roads: 0, fromOutside: 0, zonedLow: 0); Print("fresh map, nothing built", b, 6);
            var top = b.Ranked().First();
            Assert.Equal("population:below-goal:city", top.id, "0 of 10 000 people is problem #1");
            Assert.Equal(Tier.Goal, top.tier, "goal tier");
            foreach (var c in new[] { "traffic:no-roads:city", "utilities:no-power-source:city", "utilities:no-water-source:city", "utilities:no-sewage-outlet:city" })
                Assert.True(top.causes.Any(l => l.id == c), "cause on the board: " + c);
            Assert.Equal("traffic:no-roads:city", top.causes.OrderByDescending(l => l.confidence).First().id, "roads first");
            var board = b.ToBoard(10);
            Assert.Equal("population:below-goal:city", board.issues[0].id, "first on GET /geist/issues");
            Assert.True(board.issues[0].causedBy.Count >= 4 && board.issues.Skip(1).Take(4).All(i => i.symptoms.Contains("population:below-goal:city")), "its causes follow it, linked both ways");
            Assert.True(bus.Since(0).events.Any(e => e.type == EventTypes.IssueNew && e.issueId == top.id) && bus.Since(0).events.Any(e => e.type == EventTypes.TopIssueChanged && e.issueId == top.id), "issue.new and issue.top for it");
        }

        [Test] public static void GoalCausesFollowWhatIsBuilt()
        {
            var b = Fresh(new EventBus(), roads: 40, fromOutside: 0, zonedLow: 0);
            Assert.True(b.Get("traffic:no-outside-connection:city") != null && b.Get("traffic:no-roads:city") == null, "roads not linked to the highway: no-outside-connection");
            b = Fresh(new EventBus(), roads: 40, fromOutside: 40, zonedLow: 0, power: 500);
            var goal = b.Get("population:below-goal:city");
            Assert.True(goal.causes.Any(l => l.id == "zoning:residential-capacity:city") && b.Get("traffic:no-outside-connection:city") == null && b.Get("utilities:no-power-source:city") == null, "connected, powered, but no homes zoned: residential capacity");
            b = Fresh(new EventBus(), roads: 400, fromOutside: 400, zonedLow: 30000, perDay: 400, pop: 3000, power: 500);
            Assert.True(b.Get("population:below-goal:city") == null, "growing 400/day toward the goal: no goal issue");
            b = Fresh(new EventBus(), roads: 400, fromOutside: 400, zonedLow: 30000, perDay: 10, pop: 3000, power: 500);
            Assert.True(b.Get("population:below-goal:city") != null, "stuck at 3000 (+10/day): goal issue");
        }

        [Test] public static void TimerJobsBecomeIssues()
        {
            var b = new Board(new EventBus());
            b.Set(Ingest.City, JObject.FromObject(new { population = 5000 }), 0);
            b.Set(Ingest.Upkeep, JObject.FromObject(new { dangling = new[] { new { id = "1:1", prefab = "Water Pipe", x = 10, z = 20 } }, noAccess = new[] { new { id = "77:2", prefab = "Hospital01", x = 500, z = 600 } } }), 0);
            b.Set(Ingest.Audit, JArray.FromObject(new[] { new { key = "undistricted", text = "149 zoned cells are not in any district", count = 149 } }), 0);
            b.Evaluate(0);
            Assert.True(b.Get("utilities:dangling-network:city") != null, "utilities:dangling-network");
            Assert.True(b.Get("services:no-road-access:b77-2") != null, "services:no-road-access per building");
            Assert.True(b.Get("zoning:undistricted:city") == null, "under 150 cells: no issue");
            b.Set(Ingest.Audit, JArray.FromObject(new[] { new { key = "undistricted", text = "150 zoned cells are not in any district", count = 150 } }), 1);
            b.Evaluate(1);
            Assert.True(b.Get("zoning:undistricted:city") != null, "from 150 cells: zoning:undistricted");
        }

        // ---------------------------------------------------------------------------------------------------------
        // Mechanics
        // ---------------------------------------------------------------------------------------------------------
        [Test] public static void ProblemsResolveAfterTwoMissesAndKeepHistory()
        {
            var bus = new EventBus();
            var b = new Board(bus) { goal = new Goal { population = 1000 } };   // goal reached: only the icons matter here
            JToken City(int pop) => JObject.FromObject(new { population = pop });
            JToken Icons(int n) => JObject.FromObject(new { items = Enumerable.Range(0, n).Select(i => new { type = "Garbage Notification", priority = "Warning", at = new { x = 100 + i, z = 100 } }) });
            for (int h = 0; h < 4; h++) { b.Set(Ingest.City, City(5000), h); b.Set(Ingest.Notifications, Icons(10), h); b.Evaluate(h); }
            var id = b.Open.Single().id;
            b.Set(Ingest.Notifications, Icons(0), 4); b.Evaluate(4);
            Assert.True(b.Get(id).state == "open", "one miss keeps it open");
            b.Evaluate(5);
            Assert.True(b.Get(id).state == "resolved" && b.Get(id).history.Count >= 4, "two misses resolve it, history kept");
            b.Set(Ingest.Notifications, Icons(10), 6); b.Evaluate(6);
            Assert.True(b.Get(id).state == "open" && b.Get(id).evidence.Any(e => e.StartsWith("came back")), "it comes back with its old history");
        }

        [Test] public static void TopEventIsDebounced()
        {
            var bus = new EventBus(); var b = new Board(bus) { goal = new Goal { population = 1000 } };   // goal reached: only the icons matter here
            b.Set(Ingest.City, JObject.FromObject(new { population = 5000 }), 0);
            JToken Ic(string t, int n, int x) => new JArray(Enumerable.Range(0, n).Select(i => JObject.FromObject(new { type = t, priority = "Warning", at = new { x = x + i, z = 0 } })));
            void Frame(double h, int garbage, int hearse) { b.Set(Ingest.Notifications, new JObject { ["items"] = new JArray(Ic("Garbage Notification", garbage, 0).Concat(Ic("Hearse Notification", hearse, 5000))) }, h); b.Evaluate(h); }
            Frame(0, 50, 5); Frame(1, 50, 5);
            int tops = bus.Since(0).events.Count(e => e.type == EventTypes.TopIssueChanged);
            Assert.Equal(1, tops, "first #1 announced once after two readings");
            Frame(2, 50, 60);   // one reading with hearses ahead: not yet
            Assert.Equal(1, bus.Since(0).events.Count(e => e.type == EventTypes.TopIssueChanged), "a single reading does not switch #1");
            Frame(3, 50, 60);
            Assert.Equal(2, bus.Since(0).events.Count(e => e.type == EventTypes.TopIssueChanged), "two readings do");
        }

        [Test] public static void StarsFollowTheGamesHappinessLevels()
        {
            Assert.Equal(55f, Stars.ToHappiness(4), "4/5 = Content = above 55");
            Assert.Equal(70f, Stars.ToHappiness(5), "5/5 = Happy = above 70");
            Assert.True((int)Stars.FromHappiness(70) == 4 && (int)Stars.FromHappiness(71) == 5 && (int)Stars.FromHappiness(52) == 3 && (int)Stars.FromHappiness(25) == 1, "game levels: 70 Content, 71 Happy, 52 Neutral, 25 Depressed");
        }

        [Test] public static void ExportImportSurvivesAReload()
        {
            var b = FromState("grantley-labor-a");
            var c = new Board(new EventBus()) { goal = Goal250k }; c.Import(b.Export());
            Assert.Equal(b.Open.Count(), c.Open.Count(), "open problems survive");
            Assert.True(c.Open.All(p => p.history.Count > 0), "with their history");
        }
    }
}
