using System.Linq;
using ClaudeCity.Geist.Workbench;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Tests
{
    public static class WorkbenchLessonTests
    {
        [Test]
        public static void OpenLessonsShapeCandidatesRulesDoNot()
        {
            Candidate C() => new Candidate { Title = "t", Steps = { new Step("/build/place", new { prefab = "WindTurbine02", at = new { x = 1, z = 2 } }) } };
            var lessons = LessonCheck.Parse(JArray.Parse(@"[{""id"":""L-9"",""action"":""/build/place"",""prefabKind"":""WindTurbine"",""cause"":""NoWind"",""message"":""calm valley"",""status"":""open"",""count"":1}]"));
            var c = C(); LessonCheck.Apply(c, lessons);
            Assert.True(!c.Feasible && c.WhyNot.Contains("L-9"), "an open lesson without a fix refuses the candidate: " + c.WhyNot);
            lessons[0].fix = "check wind first"; c = C(); LessonCheck.Apply(c, lessons);
            Assert.True(c.Feasible && c.Detail.Contains("check wind first"), "with a fix it is named");
            lessons[0].status = "rule"; c = C(); LessonCheck.Apply(c, lessons);
            Assert.True(c.Feasible && c.Detail == null, "a rule is in the code already");
            // the seeded lessons are rules (they are fixed in code)
            var seeded = Repo.Read("fixtures", "geist", "lessons.jsonl").Split('\n').Where(l => l.Trim().Length > 0).Select(l => JObject.Parse(l)).ToList();
            Assert.True(seeded.Count >= 3 && seeded.All(l => (string)l["status"] == "rule" && l["rule"] != null), "seeded lessons are rules with a reference");
        }
    }
}
