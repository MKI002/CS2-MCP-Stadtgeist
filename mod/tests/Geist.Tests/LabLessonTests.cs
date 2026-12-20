using System.Linq;
using ClaudeCity.Geist.Lab;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Tests
{
    /// <summary>Failed lab steps become map-independent lessons. Error shapes from issues.jsonl.</summary>
    public static class LabLessonTests
    {
        [Test]
        public static void CauseComesFromTheGamesErrorType()
        {
            var details = JObject.Parse(@"{""errors"":[{""type"":""NoGroundWater"",""severity"":""error"",""advice"":""no groundwater here (check the groundwater map)"",""at"":{""x"":-1895.0,""y"":513.41,""z"":108.0}}],""warnings"":[],""cost"":40000,""applyAllowed"":false}");
            var msg = "no valid spot for 'GroundwaterPumpingStation01' near (-1890,112) after 1 tries. Last problem: NoGroundWater at (-1895,108) -> no groundwater here";
            var l = LabLessons.ForFailure("/build/place", new JObject { ["prefab"] = "GroundwaterPumpingStation01", ["at"] = new JObject { ["x"] = -1890, ["z"] = 112 } }, 422, msg, details, "Cape Coral");
            Assert.Equal("/build/place|GroundwaterPumpingStation|NoGroundWater", (string)l["key"], "key");
            Assert.True(!((string)l["message"]).Contains("-1890") && !l["context"].ToString().Contains("-1895"), "no coordinates in the lesson: " + l);
            Assert.True((int)l["context"]["cost"] == 40000 && l["context"]["errors"].Values<string>().SequenceEqual(new[] { "NoGroundWater" }) && (string)l["context"]["advice"] != null, l["context"].ToString());
        }

        [Test]
        public static void CauseFromTheMessageWhenNoTypeIsGiven()
        {
            Assert.Equal("ShoreRequired", LabLessons.Cause(422, "'SewageOutlet01' needs a shore with a road on its land side, but no road runs within ~28 m of the water's edge near (-793,706).", null), "shore");
            Assert.Equal("NoGroundWater", LabLessons.Cause(422, "no valid spot ... Last problem:  (needs road access: put it next to a road) | no groundwater near (-1690,260)", new JArray("x")), "no type, phrase");
            Assert.Equal("Locked", LabLessons.Cause(403, "prefab locked", null), "403");
            Assert.Equal("TargetGone", LabLessons.Cause(409, "/build/upgrade: the object building=103925:19 at (440,-4222) is gone (after loading a save?)", null), "idsAt");
        }

        [Test]
        public static void PrefabKindAndFix()
        {
            Assert.Equal("GroundwaterPumpingStation", LabLessons.PrefabKind("GroundwaterPumpingStation01"), "kind");
            Assert.Equal("SewageOutlet", LabLessons.PrefabKind("SewageOutlet01"), "kind 2");
            Assert.Equal("Landfill", LabLessons.PrefabKind("Landfill01"), "kind 3");
            var fix = LabLessons.FixFor("/build/shore-pump", new JObject { ["x"] = 1, ["z"] = 2, ["prefab"] = "SewageOutlet01", ["at"] = new JObject { ["x"] = 1, ["z"] = 2 }, ["film"] = false });
            Assert.True((string)fix["action"] == "/build/shore-pump" && (string)fix["argKinds"]["at"] == "position" && fix["argKinds"]["film"] == null, fix.ToString());
        }
    }
}
