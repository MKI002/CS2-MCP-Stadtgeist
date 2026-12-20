using System;
using System.IO;
using System.Linq;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Geist.Journal;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Tests
{
    public static class LessonTests
    {
        static LessonStore Fresh() => new LessonStore(Path.Combine(Path.GetTempPath(), "geist-lessons-tests", Guid.NewGuid().ToString("N").Substring(0, 6), "lessons.jsonl"));

        [Test]
        public static void SameKeyCountsUpAcrossCities()
        {
            var s = Fresh();
            var a = s.Upsert(new Lesson { action = "/build/place", prefab = "Groundwater Pumping Station", prefabKind = "GroundwaterPumpingStation", cause = "NoGroundWater", message = "no groundwater", context = JObject.FromObject(new { groundwater = 0.1 }) }, "Cape Coral");
            Assert.Equal("/build/place|GroundwaterPumpingStation|NoGroundWater", a.key);
            Assert.Equal("open", a.status); Assert.Equal(1, a.count);
            var b = s.Upsert(new Lesson { key = a.key, context = JObject.FromObject(new { groundwater = 0.05, milestone = 2 }) }, "Grantley Labor");
            Assert.Equal(a.id, b.id, "same lesson");
            Assert.Equal(2, b.count); Assert.True(b.cities.SequenceEqual(new[] { "Cape Coral", "Grantley Labor" }), "both cities");
            Assert.Equal(0.05, (double)b.context["groundwater"], "newest measurement"); Assert.Equal(2, (int)b.context["milestone"], "context merged");
            var c = s.Upsert(new Lesson { key = a.key, count = 0, fix = "/build/place WaterPumpingStation on the shore (prefabKind WaterPumpingStation)" }, "Cape Coral");
            Assert.Equal(2, c.count, "fix only: no new occurrence"); Assert.True(c.fix.Contains("shore"), "fix kept");
            var d = s.Upsert(new Lesson { key = a.key, count = 0, status = "rule", rule = "Workbench KnownToFail.Groundwater @abc123" }, null);
            Assert.Equal("rule", d.status); Assert.True(d.fix != null, "fix survives a status update");
        }

        [Test]
        public static void QueryAndReload()
        {
            var s = Fresh();
            s.Upsert(new Lesson { action = "/build/place", prefabKind = "WindTurbine", cause = "Slope" }, "A");
            s.Upsert(new Lesson { action = "/build/net", prefabKind = "Highway", cause = "NotOwned" }, "A");
            s.Upsert(new Lesson { action = "/build/net", prefabKind = "Highway", cause = "NotOwned" }, "B");
            var again = new LessonStore(s.FilePath);   // a hot reload / another city
            Assert.Equal(2, again.All().Count, "both lessons back");
            Assert.Equal("NotOwned", again.Query().lessons[0].cause, "most frequent first");
            Assert.Equal(1, again.Query(action: "/build/place").total, "by action");
            Assert.Equal(1, again.Query(prefabKind: "highway").total, "by prefabKind (case-insensitive)");
            Assert.Equal(2, again.Query(status: "open").total, "by status");
            bool threw = false;
            try { again.Upsert(new Lesson { message = "x" }, "A"); } catch (ArgumentException) { threw = true; }
            Assert.True(threw, "missing key/action/cause must fail");
        }
    }
}
