using System.Linq;
using ClaudeCity.Geist.Diagnosis;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Tests
{
    public static class UpkeepIssueTests
    {
        [Test] public static void HalfZonedBlocksBecomeAnIssue()
        {
            var b = new Board(new EventBus());
            b.Set(Ingest.City, JObject.FromObject(new { population = 8600 }), 0);
            b.Set(Ingest.Upkeep, JObject.FromObject(new { halfZoned = new[] { new { x = -1800, z = -420, blocks = 6, cells = 175 }, new { x = 300, z = 300, blocks = 1, cells = 4 } } }), 0);
            b.Evaluate(0);
            var all = b.ToBoard(50).issues.Where(i => i.kind == "half-zoned").ToList();
            Assert.Equal(1, all.Count, "175 empty cells are an issue, 4 are not");
            Assert.True(all[0].title.Contains("175"), all[0].title);
        }

        [Test] public static void RoadGapsAndUnspentPointsBecomeIssues()
        {
            var b = new Board(new EventBus());
            b.Set(Ingest.City, JObject.FromObject(new { population = 7800 }), 0);
            b.Set(Ingest.Upkeep, JObject.FromObject(new
            {
                roadGaps = new[] { new { id = "123:1", prefab = "Small Road", x = -1360.0, z = 1420.0, toX = -1358.0, toZ = 1440.0, gap = 20.1 } },
                devPoints = new { points = 22, buyable = new[] { new { node = "Water Pipes", service = "Water", cost = 2 } } },
            }), 0);
            b.Evaluate(0);
            var gap = b.Get("traffic:road-gap:e123-1");
            Assert.True(gap != null && gap.title.Contains("20") && gap.remedy.Contains("(-1358,1440)"), "road gap issue with the join points");
            var dev = b.Get("economy:unspent-dev-points:city");
            Assert.True(dev != null && dev.title.StartsWith("22"), "22 unspent points are an issue");
            b.Set(Ingest.Upkeep, JObject.FromObject(new { devPoints = new { points = 1, buyable = new object[0] } }), 1);
            b.Evaluate(1); b.Evaluate(2);   // resolved after two rounds without it
            Assert.True(b.Get("economy:unspent-dev-points:city")?.state == "resolved", "points nothing can be bought with are no issue");
        }
    }
}
