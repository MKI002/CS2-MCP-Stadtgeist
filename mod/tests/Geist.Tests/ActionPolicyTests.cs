using System.Linq;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Geist.Diagnosis;

namespace ClaudeCity.Geist.Tests
{
    /// <summary>Action limits: thresholds, confirmation, hysteresis, phases, comfort rule.</summary>
    public static class ActionPolicyTests
    {
        static Problem P(string id, Tier t, double score) => new Problem { id = id, tier = t, effectiveTier = t, score = score };

        [Test] public static void GoalNeedsTwoReadingsAboveThresholdAndStopsBelowSixtyPercent()
        {
            var pol = new Policy(); var st = new ActionPolicy.State();
            var jam = P("traffic:jam:a", Tier.Goal, 280);
            ActionPolicy.Mark(new[] { jam }, 5000, pol, st); Assert.True(!jam.act, "first reading only: " + jam.actReason);
            ActionPolicy.Mark(new[] { jam }, 5000, pol, st); Assert.True(jam.act, "second reading: " + jam.actReason);
            jam.score = 160; ActionPolicy.Mark(new[] { jam }, 5000, pol, st); Assert.True(jam.act, "160 >= 150 stays in work");
            jam.score = 140; ActionPolicy.Mark(new[] { jam }, 5000, pol, st); Assert.True(!jam.act, "below 60 % of 250 = done");
            var small = P("traffic:jam:b", Tier.Goal, 180);
            ActionPolicy.Mark(new[] { small }, 5000, pol, st); ActionPolicy.Mark(new[] { small }, 5000, pol, st);
            Assert.True(!small.act && small.actReason.Contains("< threshold"), "180 stays: " + small.actReason);
        }

        [Test] public static void LimitAlwaysFoundingWithoutThresholdComfortOnlyWhenIdle()
        {
            var pol = new Policy(); var st = new ActionPolicy.State();
            var money = P("economy:money-falling:city", Tier.Limit, 50);
            ActionPolicy.Mark(new[] { money }, 5000, pol, st); Assert.True(money.act, "limit at once");
            var need = P("utilities:no-water:city", Tier.Goal, 30);
            ActionPolicy.Mark(new[] { need }, 400, pol, st); Assert.True(need.act, "founding: " + need.actReason);
            var noise = P("comfort:noise:a", Tier.Comfort, 700); var jam = P("traffic:jam:a", Tier.Goal, 300);
            for (int i = 0; i < 2; i++) ActionPolicy.Mark(new[] { noise, jam }, 5000, pol, st);
            Assert.True(jam.act && !noise.act, "comfort waits while a goal problem is open: " + noise.actReason);
            for (int i = 0; i < 2; i++) ActionPolicy.Mark(new[] { noise }, 5000, pol, st);
            Assert.True(noise.act, "comfort alone >= 500: " + noise.actReason);
            ActionPolicy.Mark(new[] { noise }, 9000, pol, st); Assert.True(!noise.act, "sprint ignores comfort");
            Assert.Equal(750, ActionPolicy.StageSize(5000, pol), "15 % of 5000"); Assert.Equal(300, ActionPolicy.StageSize(1200, pol), "at least 300");
        }
    }
}
