using System.Collections.Generic;
using System.Linq;

namespace ClaudeCity.Coverage
{
    /// <summary>
    /// Reusable cost-benefit ranking: every option says what it costs (money), what it gains (in the caller's unit, valued at
    /// 'valuePerUnit' money each) and what it breaks (homes, jobs, roads cut). Highest net value wins; the reasoning is kept.
    /// </summary>
    public static class Decide
    {
        // ponytail: fixed weights for what disruption is worth in money; tune here if the choices feel wrong
        public const float HomeValue = 6000, JobValue = 3000, RoadCutValue = 150000, DistanceValuePerKm = 0.25f;

        public sealed class Option
        {
            public string Name, Summary; public bool Feasible = true; public string WhyNot;
            public float Cost, Gain, HomesLost, JobsLost, RoadsCut, DistanceKm;
            public List<(string path, object args)> Steps = new List<(string, object)>();
            public float Score(float valuePerUnit) => Gain * valuePerUnit * (1 - DistanceValuePerKm * DistanceKm) - Cost - HomesLost * HomeValue - JobsLost * JobValue - RoadsCut * RoadCutValue;
        }

        public static List<Option> Rank(IEnumerable<Option> options, float valuePerUnit) =>
            options.OrderByDescending(o => o.Feasible).ThenByDescending(o => o.Score(valuePerUnit)).ToList();

        public static object Explain(IEnumerable<Option> ranked, float valuePerUnit) => ranked.Select(o => new
        {
            option = o.Name, o.Feasible, whyNot = o.WhyNot, o.Summary, score = (int)o.Score(valuePerUnit),
            cost = (int)o.Cost, gain = (int)o.Gain, homesLost = (int)o.HomesLost, jobsLost = (int)o.JobsLost, roadsCut = (int)o.RoadsCut, distanceKm = System.Math.Round(o.DistanceKm, 2),
            steps = o.Steps.Select(s => s.path).ToList(),
        }).ToList();
    }
}
