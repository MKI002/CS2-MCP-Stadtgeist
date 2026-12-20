using System;
using System.Linq;
using ClaudeCity.Geist.Workbench;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Tests
{
    /// <summary>"Tried here before" like the lab: same steps with the same arguments; an apply that failed measured nothing.</summary>
    public static class WorkbenchHistoryTests
    {
        static (Snapshot s, Candidate c) RoundaboutCase()
        {
            var s = JObject.Parse(Repo.Read("fixtures", "workbench", "wb-F3-balanced-crossing.json"))["Snapshot"].ToObject<Snapshot>();
            var c = Ladder.Run(s, Generators.Pure()).Candidates.First(x => x.Title.Contains("roundabout"));
            return (s, c);
        }

        static HistoryEntry Entry(Snapshot s, Candidate c, string result, Action<JObject> change = null)
        {
            var k = ToContract.One(c, s.Problem.Id, 1, s);
            if (change != null) change(k.steps[0].args);
            return new HistoryEntry { Id = "exp-9", Signature = c.Signature, Result = result, X = c.MeasureX, Z = c.MeasureZ, Time = DateTime.Now.AddHours(-1), Candidate = k };
        }

        [Test]
        public static void AFailedApplyIsNoTry()
        {
            var (s, c) = RoundaboutCase();
            s.History.Add(Entry(s, c, "failed"));
            var again = Ladder.Run(s, Generators.Pure()).Candidates.First(x => x.Title == c.Title);
            Assert.True(!again.Blocked, "one failed apply measured nothing: " + again.TriedBefore);
            s.History.Add(Entry(s, c, "failed"));
            again = Ladder.Run(s, Generators.Pure()).Candidates.First(x => x.Title == c.Title);
            Assert.True(again.Blocked, "the very same steps failed twice: the tool can't do it here");
        }

        [Test]
        public static void SameStepsMeasuredBlockChangedStepsDoNot()
        {
            var (s, c) = RoundaboutCase();
            s.History.Add(Entry(s, c, "rolled-back"));
            Assert.True(Ladder.Run(s, Generators.Pure()).Candidates.First(x => x.Title == c.Title).Blocked, "same steps, measured, rolled back: blocked");
            s.History.Clear();
            s.History.Add(Entry(s, c, "rolled-back", a => a["size"] = "large"));
            Assert.True(!Ladder.Run(s, Generators.Pure()).Candidates.First(x => x.Title == c.Title).Blocked, "different arguments: a different try");
        }
    }
}
