using System;
using System.Linq;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Geist.Lab;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Tests
{
    /// <summary>POST /geist/experiment in both call forms, with the planner's real payloads from the first runner test
    /// (issues.jsonl 11:24 / 11:25: NullReferenceException and TargetParameterCountException).</summary>
    public static class LabRequestTests
    {
        static bool Any(string m) => true;

        const string OwnCandidate = @"{""issueId"":""services:service-outgrown-garbage:b287193-5"",""candidate"":{""generator"":""claude"",""rung"":2,""title"":""Landfill01 in the south at (437,-4225)"",""rationale"":""134k residents around (300,-3300) without their own garbage service"",""steps"":[{""method"":""POST"",""path"":""/build/place"",""args"":{""prefab"":""Landfill01"",""at"":{""x"":437.5,""z"":-4225},""search"":true}}],""metrics"":[""service.backlog.garbage""]},""measureArea"":{""center"":{""x"":300,""z"":-3500},""radius"":1500},""timeoutMs"":60000}";
        const string ById = @"{""issueId"":""traffic:highway-congestion:hs-1207897-3"",""candidateId"":""traffic:highway-congestion:hs-1207897-3/traffic-doctor/1"",""timeoutMs"":60000}";

        [Test]
        public static void OwnCandidateFromThePlanner()
        {
            var raw = JObject.Parse(OwnCandidate);
            var req = raw.ToObject<ExperimentRequest>();
            var p = LabPolicy.PlanRequest(req, raw, req.candidate, raw["candidate"] as JObject, Any);
            Assert.True(!p.placebo && p.design == Designs.BeforeAfter && p.rollback == "load", $"a new landfill: before-after, undone by loading ({p.design}, {p.rollback})");
            Assert.True(p.metrics.SequenceEqual(new[] { "service.backlog.garbage" }) && p.area.radius == 1500, "metrics and area from the request");
            Assert.True(req.candidate.cost != null && req.candidate.affected != null && req.candidate.expected != null, "missing candidate parts filled in");
            Assert.True(p.settleMinutes == 360 && p.measureMinutes == 180, $"a garbage backlog is slow: 6 h settling, 3 h windows ({p.settleMinutes}, {p.measureMinutes})");
            LabPolicy.PlanWindows(p, new NoiseModel());
            Assert.True(p.windowsPerArm >= 2 && p.lag >= 3, $"windows {p.windowsPerArm}, lag {p.lag}");
        }

        [Test]
        public static void CandidateByIdIsLookedUpLater()
        {
            // the request alone has no candidate: the runner looks it up inside the run (the workbench endpoint is a job)
            var raw = JObject.Parse(ById);
            var req = raw.ToObject<ExperimentRequest>();
            Assert.True(req.candidate == null && req.candidateId != null && req.issueId != null, "by-id request parses");
            // every candidate the workbench can hand out (sample) either plans or is refused cleanly - never a crash
            var list = JObject.Parse(Repo.Read("fixtures", "geist", "samples", "GET_geist_issue_candidates.json"));
            int planned = 0, refused = 0;
            foreach (var rc in ((JArray)list["candidates"]).OfType<JObject>())
            {
                try
                {
                    var c = rc.ToObject<Candidate>();
                    var p = LabPolicy.PlanRequest(req, raw, c, rc, Any);
                    LabPolicy.PlanWindows(p, new NoiseModel());
                    planned++;
                }
                catch (LabRequestException) { refused++; }
            }
            Assert.True(planned + refused > 0 && planned > 0, $"sample candidates: {planned} planned, {refused} refused");
        }

        [Test]
        public static void MetricsFollowTheIssue()
        {
            // exp-11 in the game: an office zoning for a job shortage arrived without metrics and was judged on traffic
            var c = new Candidate { generator = "claude", rung = 2, title = "Office High im freien Block", steps = { new ActionStep { path = "/build/zone" } }, measureArea = new Area { center = new GeoPoint(1400, -2190), radius = 300 } };
            var p = LabPolicy.PlanRequest(new ExperimentRequest { issueId = "economy:job-shortage:city" }, null, c, null, Any);
            Assert.True(p.metrics.SequenceEqual(new[] { Metrics.Unemployment }), "job shortage -> unemployment: " + string.Join(",", p.metrics));
            Assert.True(LabPolicy.DefaultMetrics(new Candidate(), "services:service-outgrown-garbage:b287193-5").SequenceEqual(new[] { "service.backlog.garbage" }), "garbage service issue");
            Assert.True(LabPolicy.DefaultMetrics(new Candidate(), "traffic:corridor:c-8_-2").Contains(Metrics.TrafficStuckShare), "traffic issue");
            Assert.True(LabPolicy.DefaultMetrics(new Candidate(), "utilities:power-shortage:x").SequenceEqual(new[] { "icons.Electricity" }), "power shortage");
            try { LabPolicy.PlanRequest(new ExperimentRequest { issueId = "zoning:something:x" }, null, new Candidate { generator = "claude", steps = { new ActionStep { path = "/build/zone" } }, measureArea = c.measureArea }, null, Any); Assert.True(false, "unknown -> refused"); }
            catch (LabRequestException e) { Assert.True(e.Status == 400 && e.Message.Contains("pass metrics"), e.Message); }
        }

        [Test]
        public static void SameActionComparesArguments()
        {
            // exp-12 in the game: removing an all-way stop was blocked as "tried here" because exp-6 had added one
            ActionStep S(bool remove) => new ActionStep { path = "/build/traffic-control", args = new JObject { ["control"] = "All-way Stop", ["node"] = "75999:9", ["remove"] = remove } };
            var add = new Candidate { generator = "claude", steps = { S(false) } }; var rem = new Candidate { generator = "claude", steps = { S(true) } };
            var addAgain = new Candidate { generator = "claude", steps = { S(false) } }; addAgain.steps[0].args["film"] = false;
            Assert.True(!LabPolicy.SameAction(add, rem) && LabPolicy.SameAction(add, addAgain), "add vs remove differ; camera switches don't count");
        }

        [Test]
        public static void IdsAreFoundAgainAfterALoad()
        {
            // exp-18 (F): node 76000:147 was gone after the safety save was loaded. idsAt says where each id was.
            var step = new ActionStep
            {
                path = "/build/upgrade",
                args = new JObject { ["building"] = "103925:19", ["targets"] = new JArray("1:1", "2:1"), ["prefab"] = "Landfill01 Garbage Truck Depot" },
                idsAt = new System.Collections.Generic.Dictionary<string, GeoPoint> { ["building"] = new GeoPoint(440, -4222), ["targets[1]"] = new GeoPoint(10, 20) },
            };
            // the world after the load: the landfill is now 88:3 at the same spot, targets[1] still is 2:1
            var kinds = new System.Collections.Generic.List<string>();
            string Resolve(string old, GeoPoint at, string kind)
            {
                kinds.Add(kind);
                if (at.x == 440) return "88:3";
                if (at.x == 10) return old;
                return null;
            }
            var notes = new System.Collections.Generic.List<string>();
            var a = LabPolicy.ResolveIds(step, Resolve, notes);
            Assert.True((string)a["building"] == "88:3" && (string)a["targets"][1] == "2:1" && (string)a["targets"][0] == "1:1", a.ToString());
            Assert.True((string)step.args["building"] == "103925:19", "the candidate itself stays unchanged (copy)");
            Assert.True(kinds.SequenceEqual(new[] { "building", "any" }) && notes.Count == 1, string.Join(",", kinds));
            try { LabPolicy.ResolveIds(step, (o, at, k) => null); Assert.True(false, "gone -> refused"); }
            catch (LabRequestException e) { Assert.True(e.Status == 409 && e.Message.Contains("is gone"), e.Message); }
            Assert.True(LabPolicy.IdKind("node") == "node" && LabPolicy.IdKind("segments[3]") == "net" && LabPolicy.IdKind("stop") == "stop", "kinds by name");
            var none = new ActionStep { path = "/x", args = new JObject { ["node"] = "5:5" } };
            Assert.True((string)LabPolicy.ResolveIds(none, (o, at, k) => throw new Exception("not called")).GetValue("node") == "5:5", "no idsAt: args as they are");
        }

        [Test]
        public static void BuildUpKeepsWhatItBuilt()
        {
            // exp-22: roads and zones for an empty map were loaded away because "population +2 %, z 0.7" read as no effect
            var c = new Candidate { generator = "claude", rung = 3, title = "Roads and zones", reversible = Reversibility.Load, steps = { new ActionStep { path = "/build/net" }, new ActionStep { path = "/build/zone" } }, measureArea = new Area { center = new GeoPoint(0, 0), radius = 500 } };
            var p = LabPolicy.PlanRequest(new ExperimentRequest { issueId = "population:below-goal:city" }, null, c, null, Any);
            Assert.True(p.design == Designs.BuildUp && p.rollback == "action", $"build-up: {p.design}, {p.rollback}");
            c.cost.gameMinutes = 720;
            Assert.Equal(120f, LabPolicy.PlanRequest(new ExperimentRequest { issueId = "population:below-goal:city" }, null, c, null, Any).settleMinutes, "build-up settles 2 game hours, whatever the candidate says");
            Assert.True(LabPolicy.IsBuildUp("zoning:residential-capacity:x") && LabPolicy.IsBuildUp("utilities:no-power-source:city") && LabPolicy.IsBuildUp("utilities:no-sewage-outlet:city")
                && LabPolicy.IsBuildUp("traffic:no-outside-connection:city") && !LabPolicy.IsBuildUp("utilities:no-water-pressure:x") && !LabPolicy.IsBuildUp("traffic:corridor:c-8_-2"), "build-up issues");
            var b = new Bounds { minHappiness = 4, minMoney = 0 };
            Assert.True(LabPolicy.BuildUpHarm(50000, 0, 0, b, 0) == null, "empty map, money fine: no harm, keep");
            Assert.True(LabPolicy.BuildUpHarm(-10, 4.5, 4.5, b, 100) != null, "money under the floor");
            Assert.True(LabPolicy.BuildUpHarm(1000, 4.2, 3.6, b, 500) != null && LabPolicy.BuildUpHarm(1000, 3.5, 3.4, b, 500) == null, "happiness only counts when the change pushed it under the goal");
            var pop = Stats.Assess(Metrics.Population, Designs.BeforeAfter, new[] { new Window(0) }, new[] { new Window(240) }, new NoiseModel(), 3);
            Assert.True(pop.better && pop.effect == 240, $"population from 0: absolute growth ({pop.effect}, {pop.verdict})");
        }

        [Test]
        public static void LoadSwitchDefaultsToAllowed()
        {
            var f = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "geist-lab-settings-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                GeistSettings.Load(f);
                Assert.True(GeistSettings.LabMayLoad, "no setting: the lab may load (default true)");
                GeistSettings.Set(GeistSettings.LabAllowLoad, false);
                Assert.True(!GeistSettings.LabMayLoad, "geist.lab.allowLoad=false: never load");
                GeistSettings.Load(f);
                Assert.True(!GeistSettings.LabMayLoad, "survives a reload of the settings file");
            }
            finally { try { System.IO.File.Delete(f); } catch { } GeistSettings.Load(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "geist-none-" + Guid.NewGuid().ToString("N") + ".json")); }
        }

        [Test]
        public static void TrafficMeasurementScalesWithTraffic()
        {
            // busy big city: 300 m with 150 cars stays, window 60 min
            var busy = LabPolicy.ScaleTraffic(300, 60, false, 120000, r => r * 0.5);
            Assert.True(busy.radius == 300 && busy.window == 60, $"busy: {busy.radius} m, {busy.window} min");
            // quiet suburb: grows until ~60 cars or 600 m, longer window
            var quiet = LabPolicy.ScaleTraffic(300, 60, false, 120000, r => r * 0.1);
            Assert.True(quiet.radius == 600 && quiet.window >= 90 && quiet.window <= 180, $"quiet: {quiet.radius} m, {quiet.window} min, {quiet.vehicles} cars");
            // small town: at least 90 min
            Assert.True(LabPolicy.ScaleTraffic(300, 60, false, 15000, r => 200).window == 90, "small town window");
            // explicit window stays
            Assert.True(LabPolicy.ScaleTraffic(300, 45, true, 120000, r => 10).window == 45, "explicit window");
        }

        [Test]
        public static void GatesNeedOverrideWithReason()
        {
            var rc = JObject.Parse(@"{""id"":""x/removal/1"",""generator"":""removal"",""rung"":5,""blocked"":true,""gate"":""rung5-needs-lower-rungs-exhausted"",""whyNot"":""lower rungs not tried"",""steps"":[{""path"":""/bulldoze"",""args"":{}}],""measureArea"":{""center"":{""x"":0,""z"":0},""radius"":300}}");
            var c = rc.ToObject<Candidate>();
            try { LabPolicy.PlanRequest(new ExperimentRequest(), new JObject(), c, rc, Any); Assert.True(false, "blocked must be refused"); }
            catch (LabRequestException e) { Assert.True(e.Status == 422 && e.Message.Contains("lower rungs not tried") && JObject.FromObject(e.Details)["gate"].ToString() == "rung5-needs-lower-rungs-exhausted", e.Message); }
            try { LabPolicy.PlanRequest(new ExperimentRequest(), new JObject { ["override"] = true }, c, rc, Any); Assert.True(false, "override without reason is refused"); }
            catch (LabRequestException e) { Assert.Equal(422, e.Status, "override alone"); }
            var p = LabPolicy.PlanRequest(new ExperimentRequest(), new JObject { ["override"] = true, ["reason"] = "the player wants it" }, c, rc, Any);
            Assert.True(p.overrideReason == "the player wants it" && p.rollback == "load", "override with a reason runs, undone by loading");
            var shore = new Candidate { generator = "claude", steps = { new ActionStep { path = "/build/place", args = new JObject { ["prefab"] = "SewageOutlet01" } } }, measureArea = new Area { center = new GeoPoint(0, 0), radius = 300 } };
            try { LabPolicy.PlanRequest(new ExperimentRequest(), new JObject(), shore, null, Any); Assert.True(false, "known to fail -> refused"); }
            catch (LabRequestException e) { Assert.True(e.Status == 422 && JObject.FromObject(e.Details)["gate"].ToString() == "known-to-fail" && e.Message.Contains("shore-pump"), e.Message); }
            try { LabPolicy.PlanRequest(new ExperimentRequest(), new JObject(), new Candidate { steps = null }, null, Any); Assert.True(false, "no area"); }
            catch (LabRequestException e) { Assert.Equal(400, e.Status, "no measureArea"); }
        }
    }
}
