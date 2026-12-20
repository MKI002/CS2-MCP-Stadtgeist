using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClaudeCity.Geist.Contracts;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Tests
{
    public static class ContractTests
    {
        // the mod's response settings (Core ApiResponse.Settings) minus the game converters
        public static readonly JsonSerializerSettings Mod = new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore, ReferenceLoopHandling = ReferenceLoopHandling.Ignore };
        public static string Json(object o) => JsonConvert.SerializeObject(o, Formatting.Indented, Mod);

        public static readonly Dictionary<string, object> Endpoints = new Dictionary<string, object>
        {
            ["GET_geist_issues"] = Samples.Board, ["GET_geist_issue_candidates"] = Samples.Candidates, ["GET_geist_experiment"] = Samples.Experiment,
            ["GET_geist_plan"] = Samples.Plan, ["GET_geist_journal"] = Samples.Journal, ["GET_geist_events"] = Samples.Events, ["GET_geist_capabilities"] = Samples.Capabilities,
        };

        [Test] public static void SamplesRoundTrip()
        {
            foreach (var kv in Endpoints)
            {
                string a = Json(kv.Value);
                string b = Json(JsonConvert.DeserializeObject(a, kv.Value.GetType(), Mod));
                Assert.True(a == b, kv.Key + " survives a JSON round trip");
            }
        }

        [Test] public static void CauseLinksPointAtBoardIssues()
        {
            var b = Samples.Board; var ids = new HashSet<string>(b.issues.Select(i => i.id));
            foreach (var i in b.issues)
            {
                foreach (var c in i.causedBy) { Assert.True(ids.Contains(c.issueId), $"{i.id} cause {c.issueId} is on the board"); Assert.True(b.issues.First(x => x.id == c.issueId).symptoms.Contains(i.id), $"{c.issueId} lists {i.id} as symptom"); }
                foreach (var s in i.symptoms) Assert.True(b.issues.Any(x => x.id == s && x.causedBy.Any(c => c.issueId == i.id)), $"{s} names {i.id} in causedBy");
                Assert.True(Domains.All.Contains(i.domain), i.id + " has a known domain");
            }
        }

        [Test] public static void CandidatesAreRunnable()
        {
            foreach (var c in Samples.Candidates.candidates)
            {
                Assert.True(c.rung >= 1 && c.rung <= 5, c.id + " rung 1..5");
                Assert.True(c.steps.Count > 0 && c.steps.All(s => s.path != null && s.path.StartsWith("/")), c.id + " has steps with paths");
                Assert.True(new[] { Reversibility.Action, Reversibility.Load, Reversibility.None }.Contains(c.reversible), c.id + " reversibility");
            }
        }

        [Test] public static void ModFieldNamesAreTheJsonKeys()
        {
            var j = JObject.Parse(Json(Samples.Board));
            Assert.True(j["issues"][0]["causedBy"] != null && j["issues"][0]["severity"] != null, "camelCase field names are emitted verbatim");
            Assert.True(j["issues"][0]["experimentId"] == null, "null fields are left out");
        }

        [Test] public static void LowerIsBetter()
        {
            Assert.True(Metrics.LowerIsBetter(Metrics.TrafficStuckShare) && Metrics.LowerIsBetter(Metrics.ServiceBacklog + ".garbage"), "stuck share and backlog: lower is better");
            Assert.True(!Metrics.LowerIsBetter(Metrics.TrafficAvgSpeed) && !Metrics.LowerIsBetter(Metrics.Happiness), "speed and happiness: higher is better");
        }

        [Test] public static void SampleFilesAreCurrent()
        {
            foreach (var kv in Endpoints)
            {
                string f = Repo.Path("fixtures", "geist", "samples", kv.Key + ".json");
                Assert.True(File.Exists(f) && File.ReadAllText(f).Replace("\r\n", "\n").TrimEnd() == Json(kv.Value).Replace("\r\n", "\n").TrimEnd(), $"{f} matches Samples (regenerate: dotnet run -- --samples)");
            }
        }

        /// <summary>dotnet run -- --samples : rewrite fixtures/geist/samples/*.json from Contracts.Samples.</summary>
        public static void WriteSamples()
        {
            string dir = Repo.Path("fixtures", "geist", "samples"); Directory.CreateDirectory(dir);
            foreach (var kv in Endpoints) File.WriteAllText(Path.Combine(dir, kv.Key + ".json"), Json(kv.Value) + "\n");
        }
    }
}
