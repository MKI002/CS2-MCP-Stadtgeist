using System.Linq;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Geist.Diagnosis;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Tests
{
    /// <summary>playtest feedback: a city is more than growth - services grow with it, signature buildings get placed.</summary>
    public static class CityLifeTests
    {
        [Test] public static void MissingServiceAndUnplacedSignatureAreGoalIssues()
        {
            var b = new Board(new EventBus());
            b.Set(Ingest.City, JObject.FromObject(new { population = 8600, signaturesToPlace = new[] { "NA_ResidentialMediumSignature01" } }), 0);
            b.Set(Ingest.ServiceReview, JArray.FromObject(new[] { new { key = "service-missing:highschool", text = "no highschool building at all", service = "highschool", verdict = "missing", capacity = 0, need = 700, proposal = "place one" } }), 0);
            b.Evaluate(0);
            var hs = b.Get("services:service-missing-highschool:city");
            Assert.True(hs != null && hs.tier == Tier.Goal, "no high school at 8 600 residents is a goal issue");
            var sig = b.Get("happiness:signature-unplaced:sNA_ResidentialMediumSignature01");
            Assert.True(sig != null && sig.tier == Tier.Goal, "an unlocked, unplaced signature building is a goal issue");
        }

        [Test] public static void OutgrownServiceIsWorkedOnInTheSprint()
        {
            var pol = new Policy(); var st = new ActionPolicy.State();
            var school = new Problem { id = "services:service-outgrown-elementary:b1", domain = Domains.Services, kind = "service-outgrown-elementary", tier = Tier.Comfort, effectiveTier = Tier.Comfort, score = 300 };
            for (int i = 0; i < 2; i++) ActionPolicy.Mark(new[] { school }, 9000, pol, st);
            Assert.True(school.act, "outgrown school in the sprint: " + school.actReason);
        }
    }
}
