using System;
using System.IO;
using System.Linq;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Geist.Journal;
using ClaudeCity.Geist.Plan;

namespace ClaudeCity.Geist.Tests
{
    public static class JournalTests
    {
        static JournalStore Fresh(string name)
        {
            var dir = Path.Combine(Path.GetTempPath(), "geist-journal-tests", name + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            return new JournalStore(dir, "Test City");
        }

        static JournalEntry Exp(float x, float z, string path, string summary, string outcome, float before, float after, string time) => new JournalEntry
        {
            kind = JournalKinds.Experiment, domain = Domains.Traffic, issueType = "traffic", at = new GeoPoint(x, z), radius = 40,
            title = summary + " at the junction", reason = "queue 0.8, four similar flows",
            action = new JournalAction { path = path, summary = summary, level = 3 },
            result = new JournalResult { outcome = outcome, metric = "flow", before = before, after = after, delta = after - before, confidence = 0.8f },
            time = time,
        };

        [Test]
        public static void AnswersWhatWasTriedAtThisJunction()
        {
            var j = Fresh("tried");
            j.Append(new JournalEntry { kind = JournalKinds.Goal, title = "10 000 residents, money stable, happiness >= 4/5" }, 0, null);
            j.Append(Exp(1000, 500, "/traffic/control", "traffic lights", "rolled-back", 0.40f, 0.37f, "2026-11-08T10:00:00Z"), 4000, null);
            j.Append(Exp(1010, 505, "/build/roundabout", "roundabout r=32", "kept", 0.40f, 0.61f, "2026-11-08T11:00:00Z"), 4100, null);
            j.Append(Exp(3000, 3000, "/build/roundabout", "roundabout elsewhere", "kept", 0.5f, 0.7f, "2026-11-08T11:30:00Z"), 4200, null);
            var t = j.Tried(new P2(1000, 500), 60, 4300);
            Assert.Equal(2, t.tried.Count, "two measures at this junction");
            var lights = t.tried.Single(x => x.action == "/traffic/control");
            Assert.Equal("rolled-back", lights.lastOutcome);
            Assert.True(!lights.situationChanged && lights.advice.StartsWith("don't repeat"), "same situation: don't repeat");
            Assert.True(t.tried.Single(x => x.action == "/build/roundabout").lastOutcome == "kept", "roundabout kept");
            Assert.True(t.summary.Contains("traffic lights") && t.summary.Contains("roundabout"), "summary names both: " + t.summary);
            // population grew 50 %: may retry
            Assert.True(j.Tried(new P2(1000, 500), 60, 7000).tried.Single(x => x.action == "/traffic/control").advice.StartsWith("may retry"), "grown city may retry");
            // the metric moved a lot since the baseline: may retry
            Assert.True(j.Tried(new P2(1000, 500), 60, 4300, metricNow: 0.2f).tried.Single(x => x.action == "/traffic/control").situationChanged, "metric moved");
        }

        [Test]
        public static void QueriesByPlaceTypeKindTimeAndText()
        {
            var j = Fresh("query");
            j.Append(Exp(1000, 500, "/traffic/control", "traffic lights", "rolled-back", 0.4f, 0.37f, "2026-11-08T10:00:00Z"), 4000, null);
            j.Append(new JournalEntry { kind = JournalKinds.Decision, domain = Domains.Services, issueType = "garbage", at = new GeoPoint(1020, 480), title = "second landfill", reason = "trucks stuck on A3", time = "2026-11-08T12:00:00Z" }, 4000, null);
            Assert.Equal(2, j.Query(new JournalQuery { at = new P2(1000, 500), radius = 100 }).total, "both near");
            Assert.Equal(0, j.Query(new JournalQuery { at = new P2(5000, 500), radius = 100 }).total, "nothing far away");
            Assert.Equal(1, j.Query(new JournalQuery { issueType = "garbage" }).total, "by issue type");
            Assert.Equal(1, j.Query(new JournalQuery { issueType = Domains.Traffic }).total, "by domain");
            Assert.Equal(1, j.Query(new JournalQuery { kind = "decision" }).total, "by kind");
            Assert.Equal(1, j.Query(new JournalQuery { since = new DateTime(2026, 11, 8, 11, 0, 0, DateTimeKind.Utc) }).total, "by time");
            Assert.Equal(1, j.Query(new JournalQuery { text = "stuck" }).total, "by text");
            Assert.Equal("second landfill", j.Query(new JournalQuery()).entries[0].title, "newest first");
            Assert.Equal("j-000002", j.Query(new JournalQuery()).entries[0].id, "ids count up");
        }

        [Test]
        public static void CompactionKeepsLessonsAndTheAnswer()
        {
            var j = Fresh("compact"); j.CompactAbove = 50; j.KeepRecent = 10;
            j.Append(new JournalEntry { kind = JournalKinds.Goal, title = "goal" }, 0, null);
            for (int i = 0; i < 30; i++) j.Append(Exp(1000, 500, "/traffic/control", "traffic lights", "rolled-back", 0.4f, 0.38f, $"2026-11-08T10:{i:00}:00Z"), 4000, null);
            for (int i = 0; i < 30; i++) j.Append(new JournalEntry { kind = JournalKinds.Observation, at = new GeoPoint(9000, 9000), issueType = "power", title = "power ok " + i, time = $"2026-11-08T11:{i:00}:00Z" }, 4000, null);
            Assert.True(j.Entries().Count <= 50, $"compacted automatically (live {j.Entries().Count})");
            Assert.True(j.Entries().Any(e => e.kind == JournalKinds.Goal), "goal stays raw");
            var lights = j.Tried(new P2(1000, 500), 60, 4000).tried.Single();
            Assert.Equal("rolled-back", lights.lastOutcome); Assert.Equal(30, lights.count, "every attempt counted");
            var next = j.Append(new JournalEntry { kind = JournalKinds.Note, title = "after compaction" }, 0, null);
            Assert.Equal("j-000062", next.id, "ids keep counting after archiving");
        }

        [Test]
        public static void SurvivesReloadAndATornLine()
        {
            var dir = Path.Combine(Path.GetTempPath(), "geist-journal-tests", "reload-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            new JournalStore(dir, "Test City").Append(new JournalEntry { kind = JournalKinds.Note, title = "a" }, 0, null);
            File.AppendAllText(Path.Combine(dir, "Test_City.jsonl"), "{\"kind\":\"note\",\"tit");   // crash mid-write
            var again = new JournalStore(dir, "Test City");                                            // what a hot reload does
            Assert.Equal(1, again.Entries().Count, "entry back after reload, torn line skipped");
            Assert.Equal("j-000002", again.Append(new JournalEntry { kind = JournalKinds.Note, title = "b" }, 0, null).id, "next id");
            Assert.Equal(2, new JournalStore(dir, "Test City").Entries().Count, "the line after the torn one is intact");
        }
    }
}

namespace ClaudeCity.Geist.Tests
{
    public static class LegacyImportTests
    {
        [Test]
        public static void TrafficDoctorHistoryBecomesExperimentsPerJunction()
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "geist-journal-tests", "import-" + System.Guid.NewGuid().ToString("N").Substring(0, 6));
            var j = new JournalStore(dir, "Grantley");
            int n = 0;
            foreach (var line in System.IO.File.ReadAllLines(Repo.Path("fixtures", "geist", "plan", "traffic-fix-history.jsonl")))
                foreach (var e in LegacyImport.FromTrafficFix(Newtonsoft.Json.Linq.JObject.Parse(line))) { e.population = -1; j.Append(e, 0, e.gameTime); n++; }
            Assert.True(n >= 6, $"entries imported ({n})");
            var any = j.Entries().First(e => e.radius <= 30);
            var t = j.Tried(P2.Of(any.at), 40, 200000);
            Assert.True(t.tried.Count > 0 && t.tried.All(x => x.action.StartsWith("traffic-doctor:")), "tried answers from the doctor's history: " + t.summary);
            Assert.True(t.tried.All(x => !x.situationChanged || x.lastOutcome == "kept"), "unknown population does not count as change");
        }
    }
}
