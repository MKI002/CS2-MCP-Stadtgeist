using System;
using System.IO;
using System.Linq;
using ClaudeCity.Geist.Workbench;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Tests
{
    /// <summary>Workbench (thread C) against the failure cases in fixtures/workbench: each must yield a good player's fix,
    /// including at least one rebuild (rung 4) and one removal (rung 5), and the ladder must pick the expected rung.</summary>
    public static class WorkbenchTests
    {
        static (Snapshot s, JObject expect, string name) Load(string file)
        {
            var j = JObject.Parse(File.ReadAllText(file));
            var s = j["Snapshot"].ToObject<Snapshot>();
            s.Locked = s.Locked ?? new System.Collections.Generic.HashSet<string>();
            return (s, (JObject)j["Expect"], Path.GetFileNameWithoutExtension(file));
        }

        static string[] Files => Directory.GetFiles(Repo.Path("fixtures", "workbench"), "*.json").OrderBy(f => f).ToArray();

        [Test]
        public static void EveryFailureCaseGetsTheExpectedCandidates()
        {
            Assert.True(Files.Length >= 13, "the failure cases plus the workbench cases");
            foreach (var f in Files)
            {
                var (s, ex, name) = Load(f);
                var res = Ladder.Run(s, Generators.Pure());
                Assert.True(res.Errors.Count == 0, $"{name}: generator errors {string.Join("; ", res.Errors)}");
                string Dump() => string.Join("\n  ", res.Candidates.Select(c => $"{(int)c.Rung} {c.Generator} '{c.Title}' v={c.Effect.Value:0.00} viable={c.Viable} {c.WhyNot ?? c.Gate ?? (c.Blocked ? "blocked" : "")}"));
                foreach (var h in ex["Has"] ?? new JArray())
                {
                    int rung = (int)h["Rung"]; string gen = (string)h["Generator"], has = (string)h["TitleContains"]; bool? viable = (bool?)h["Viable"];
                    Assert.True(res.Candidates.Any(c => (int)c.Rung == rung && (gen == null || c.Generator == gen) && (has == null || c.Title.Contains(has)) && (viable == null || c.Viable == viable)),
                        $"{name}: a rung-{rung} candidate {gen} '{has}' viable={viable}\n  {Dump()}");
                }
                foreach (var b in ex["Blocked"] ?? new JArray())
                    Assert.True(res.Candidates.Any(c => c.Title.Contains((string)b) && c.Blocked), $"{name}: '{b}' blocked by the journal\n  {Dump()}");
                Assert.True(res.Candidates.Any(c => c.Rung == Rung.Rebuild), $"{name}: at least one rebuild\n  {Dump()}");
                Assert.True(res.Candidates.Any(c => c.Rung == Rung.Removal), $"{name}: at least one removal\n  {Dump()}");
                if (ex["Never"] != null)
                    Assert.True(!res.Candidates.Any(c => c.Steps.Any(st => Newtonsoft.Json.JsonConvert.SerializeObject(st.Args).Contains((string)ex["Never"]))), $"{name}: no candidate does '{ex["Never"]}'");
                if (ex["Current"] != null) Assert.Equal((int)ex["Current"], (int)res.Current, $"{name}: rung now ({res.Why})\n  {Dump()}");
                // every candidate carries what the contract promises
                foreach (var c in res.Candidates)
                {
                    Assert.True(!string.IsNullOrEmpty(c.Effect.Reasoning), $"{name}: '{c.Title}' explains its effect");
                    Assert.True(!c.Feasible || c.Steps.Count > 0, $"{name}: feasible '{c.Title}' has steps");
                }
            }
        }

        [Test]
        public static void RemovalIsGatedWhileALowerRungIsEnough()
        {
            var (s, _, _) = Load(Files.First(f => f.Contains("wb-F1")));
            var res = Ladder.Run(s, Generators.Pure());
            Assert.True(res.Candidates.Where(c => c.Rung == Rung.Removal).All(c => c.Gate != null || !c.Feasible), "F1 removal waits for rung 3");
        }

        [Test]
        public static void SameThingSamePlaceIsBlockedUntilTheSituationChanges()
        {
            var (s, _, _) = Load(Files.First(f => f.Contains("wb-F4")));
            s.Problem.Severity = 140;   // much worse than when it was tried (90)
            var res = Ladder.Run(s, Generators.Pure());
            var rb = res.Candidates.First(c => c.Title.StartsWith("large roundabout"));
            Assert.True(!rb.Blocked && rb.TriedBefore.Contains("situation changed"), "a measurably changed situation unblocks it: " + rb.TriedBefore);
        }

        [Test]
        public static void EmptyMapGetsThePlansNextPhaseInPlaybookOrder()
        {
            var plan = JObject.Parse(Repo.Read("fixtures", "geist", "samples", "GET_geist_plan.json")).ToObject<ClaudeCity.Geist.Contracts.MasterPlan>();
            var s = new Snapshot { Problem = new Problem { Id = "population:growth-goal:city", Kind = "growth", Severity = 90 }, Plan = plan, Population = 0, WindX = 1, WindZ = 0 };
            s.Owned.Add(new Rect { X0 = -3000, Z0 = -3000, X1 = 3000, Z1 = 3000 });
            for (int i = -2900; i <= 2900; i += 100) s.Shore.Add(new Node { Id = "sh" + i, X = 2900, Z = i });   // a river along the east edge
            s.CleanGround.Add(new Node { Id = "gw", X = -600, Z = 400 });
            var res = Ladder.Run(s, Generators.Pure());
            var c = res.Candidates.Single(x => x.Generator == "plan-phase");
            Assert.True(c.Viable && c.Rung == Rung.NetworkAdd && c.Reversible == Reversibility.Load, "a viable rung-3 phase candidate, rolled back by load: " + c.WhyNot);
            var paths = c.Steps.Select(st => st.Path).ToList();
            int Last(string q) => paths.LastIndexOf(q);
            int First(string q) => paths.IndexOf(q);
            // no road exists yet: nothing can be checked early, so roads and grid come first, then the plants, then zones
            Assert.True(First("/build/net") == 0 && First("/build/net") < First("/build/grid/boulevard") && Last("/build/grid/boulevard") < First("/build/shore-pump") && Last("/build/grid/boulevard") < First("/build/place") && Last("/build/place") < First("/build/zone/road") && !c.Steps.Any(st => st.Check),
                "roads, grid, supply, zones in that order: " + string.Join(" ", paths));
            var list = ToContract.List(res, s.Problem.Id, s);
            var k = list.candidates.Single(x => x.generator == "plan-phase");
            Assert.True(k.metrics.Contains("population") && k.metrics.Contains("economy.balance") && k.reversible == "load", "slow metrics and load rollback");
            // corridors on the map and power/water/sewage running: they are not built again
            s.PlanBuilt.UnionWith(plan.corridors.Select(x => x.id)); s.Supplied.UnionWith(new[] { "power", "water", "sewage" });
            var again = Ladder.Run(s, Generators.Pure()).Candidates.Single(x => x.Generator == "plan-phase");
            Assert.True(!again.Steps.Any(st => st.Path == "/build/net" || st.Path == "/build/place" || st.Path == "/build/shore-pump"), "built corridors and running supply are not built again: " + string.Join(" ", again.Steps.Select(st => st.Path)));
        }

        [Test]
        public static void StagesFitTheTreasuryAndALoanIsItsOwnCandidate()
        {
            var plan = JObject.Parse(Repo.Read("fixtures", "geist", "samples", "GET_geist_plan.json")).ToObject<ClaudeCity.Geist.Contracts.MasterPlan>();
            var s = new Snapshot { Problem = new Problem { Id = "traffic:no-roads:city", Kind = "growth", Severity = 90 }, Plan = plan, Money = 1000000, Theme = "NA" };
            s.Owned.Add(new Rect { X0 = -3000, Z0 = -3000, X1 = 3000, Z1 = 3000 });
            // the map's starter stub reaches right into the first district and the plan counts it as a built corridor:
            // that is not a built stage
            var first = plan.districts.First(); double fx = first.polygon.Average(q => q.x), fz = first.polygon.Average(q => q.z);
            s.Shore.Add(new Node { Id = "a", X = fx + 500, Z = fz + 100 }); s.Shore.Add(new Node { Id = "b", X = fx + 500, Z = fz - 300 });
            s.CleanGround.Add(new Node { Id = "gw", X = fx - 300, Z = fz - 150 });
            s.OutsideAccess.Add(new Node { Id = "s1", X = fx + 5, Z = fz });
            s.Nodes.Add(new Node { Id = "s0", X = fx + 180, Z = fz }); s.Nodes.Add(new Node { Id = "s1", X = fx + 5, Z = fz });
            s.Segs.Add(new Seg { Id = "stub", A = "s0", B = "s1", Prefab = "Medium Road", Cls = 1, Length = 175 });
            s.Reindex();
            s.PlanBuilt.UnionWith(plan.corridors.Select(k => k.id));
            var res = Ladder.Run(s, Generators.Pure());
            var c = res.Candidates.Single(x => x.Generator == "plan-phase");
            Assert.True(c.Title.Contains("stage 1"), "an empty map (a stub, nothing else) is stage 1: " + c.Title);
            // the stub exists now: plants it reaches go first and are dry-run (Check) before the stage is offered
            int firstCheck = c.Steps.FindIndex(st => st.Check), lastCheck = c.Steps.FindLastIndex(st => st.Check);
            Assert.True(firstCheck == 0 && c.Steps.Take(lastCheck + 1).All(st => st.Check || st.Path == "/build/place"), "risky plant steps first, checked: " + string.Join(" ", c.Steps.Select(st => st.Path + (st.Check ? "*" : ""))));
            Assert.True(c.Viable && c.Cost <= 0.7 * s.Money + 1, $"stage 1 viable within 70 % of the money: cost {c.Cost}, {c.WhyNot} {c.Detail}");
            Assert.True(c.Steps.Count(st => st.Path == "/build/grid/boulevard" && JObject.FromObject(st.Args)["width"].Value<double>() <= 300) == 1, "stage 1 starts with a ~300 m grid: " + c.Detail);
            var zones = c.Steps.Where(st => st.Path == "/build/zone/road").Select(st => (string)JObject.FromObject(st.Args)["zone"]).ToList();
            Assert.True(zones.Count > 0 && zones.All(z => !z.StartsWith("EU")), "zones in the map's theme: " + string.Join(", ", zones));
            // shore plants via shore-pump (x,z), the rest via place (at)
            var places = c.Steps.Where(st => st.Path == "/build/place" || st.Path == "/build/shore-pump").Select(st => { var a = JObject.FromObject(st.Args); if (a["at"] == null) a["at"] = new JObject { ["x"] = a["x"], ["z"] = a["z"] }; return a; }).ToList();
            Assert.True(places.Where(p => ((string)p["prefab"]).StartsWith("Sewage") || ((string)p["prefab"]).StartsWith("WaterPumping")).All(p => c.Steps.Any(st => st.Path == "/build/shore-pump" && (string)JObject.FromObject(st.Args)["prefab"] == (string)p["prefab"])), "shore plants go through /build/shore-pump");
            var outlet = places.FirstOrDefault(p => ((string)p["prefab"]).StartsWith("Sewage")); var intake = places.FirstOrDefault(p => ((string)p["prefab"]).Contains("Water") || ((string)p["prefab"]).Contains("Groundwater"));
            Assert.True(outlet != null && intake != null, "outlet and intake placed: " + c.Detail);
            Assert.True(Geo.Dist((double)outlet["at"]["x"], (double)outlet["at"]["z"], (double)intake["at"]["x"], (double)intake["at"]["z"]) >= 300, "intake at least 300 m from the outlet: " + c.Detail);
            // poor: the essentials alone exceed 70 % -> a separate rung-1 loan, never inside the stage
            s.Money = 50000;
            var poor = Ladder.Run(s, Generators.Pure());
            Assert.True(poor.Candidates.Any(x => x.Generator == "loan" && x.Rung == Rung.Settings && x.Steps.Single().Path == "/economy/loan"), "loan as its own rung-1 candidate");
            Assert.True(!poor.Candidates.Single(x => x.Generator == "plan-phase").Steps.Any(st => st.Path == "/economy/loan"), "no implicit loan");
        }

        [Test]
        public static void SupplyOnEmptyLandOffersAnOwnPlant()
        {
            var s = new Snapshot { Problem = new Problem { Id = "utilities:no-power:x", Kind = "utilities", X = 100, Z = 100, Severity = 70 } };
            s.Utilities.Add(new UtilityGap { Kind = "power", Buildings = 10, X = 100, Z = 100, NetX = double.NaN, NetZ = double.NaN });
            var res = Ladder.Run(s, Generators.Pure());
            Assert.True(res.Candidates.Any(c => c.Viable && c.Steps.Any(st => st.Path == "/build/place")) && !res.Candidates.Any(c => c.Title.Contains("budget")), "an own plant, no line from nowhere, no budget: " + string.Join("; ", res.Candidates.Select(c => c.Title)));
        }

        [Test]
        public static void UnknownIssueKindSaysSoInsteadOfGuessing()
        {
            var res = Ladder.Run(new Snapshot { Problem = new Problem { Id = "traffic:dead-end:x", Kind = "other:dead-end" } }, Generators.Pure());
            Assert.True(res.Candidates.Count == 0 && res.Why.Contains("claude"), "no candidates and a pointer to Claude's own idea: " + res.Why);
        }

        [Test]
        public static void ContractOutputSerializes()
        {
            foreach (var f in Files)
            {
                var (s, _, name) = Load(f);
                var list = ToContract.List(Ladder.Run(s, Generators.Pure()), s.Problem.Id, s);
                var json = JObject.Parse(JsonConvert.SerializeObject(list));
                Assert.True(json["candidates"].Count() > 0 && json["rungNow"] != null, name + " contract json");
                Assert.True(json["candidates"].All(c => ((string)c["id"]).StartsWith(s.Problem.Id + "/")), name + " candidate ids");
                Assert.True(json["candidates"].All(c => c["steps"].All(st => st["path"] != null)), name + " step paths");
                // ids change when the lab loads a safety save: junctions by position, the remaining ids with their place
                foreach (var st in json["candidates"].SelectMany(c => c["steps"]))
                {
                    var path = (string)st["path"];
                    if ((path == "/build/traffic-control" && st["args"]["segment"] == null) || path == "/build/roundabout/vanilla" || path == "/traffic/optimize-junction")
                        Assert.True(st["args"]["node"] == null && st["args"]["x"] != null, $"{name}: {path} by position: {st["args"]}");
                    if (st["args"]["node"] != null || st["args"]["building"] != null || st["args"]["id"] != null)
                        Assert.True(st["idsAt"] != null && st["idsAt"].HasValues, $"{name}: {path} lists where its ids are: {st}");
                }
                // undo steps only with real ids: no made-up "<building>:<prefab>" targets, no line names where an id is needed
                foreach (var c in json["candidates"].Where(c => c["undo"] != null && c["undo"].Type != JTokenType.Null))
                {
                    Assert.Equal("action", (string)c["reversible"], name + " undo means reversible=action");
                    foreach (var u in c["undo"])
                    {
                        var targets = u["args"]?["targets"];
                        Assert.True(targets == null || targets.All(x => System.Text.RegularExpressions.Regex.IsMatch((string)x, @"^\w+(:\d+)?$")), $"{name}: undo targets are ids: {targets}");
                        Assert.True((string)u["path"] != "/transit/line/delete" || u["args"]?["id"] != null, name + ": line delete needs an id");
                    }
                }
            }
        }
    }
}
