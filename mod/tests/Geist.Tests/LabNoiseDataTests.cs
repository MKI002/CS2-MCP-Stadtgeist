using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Geist.Lab;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Tests
{
    /// <summary>The placebo study from the real game (fixtures/geist/lab/noise_*.jsonl: back-to-back windows at 6 places of
    /// "Grantley Labor", nothing changed). Every possible before-after experiment cut out of it must read "no effect".</summary>
    public static class LabNoiseDataTests
    {
        public static readonly string[] Hotspots = { "HS1", "HS2", "HW" }, Controls = { "C1", "C2", "C3" };
        public static readonly string[] Keys = { Metrics.TrafficStuckShare, "traffic.badness", "traffic.turnover", Metrics.TrafficFlow };

        public static Dictionary<string, SortedDictionary<int, JObject>> Load(string file)
        {
            var d = new Dictionary<string, SortedDictionary<int, JObject>>();
            foreach (var l in File.ReadAllLines(Repo.Path("fixtures", "geist", "lab", file)).Where(x => x.Trim().Length > 0))
            {
                var j = JObject.Parse(l); var s = (string)j["site"];
                if (!d.TryGetValue(s, out var m)) d[s] = m = new SortedDictionary<int, JObject>();
                m[(int)j["round"]] = j;
            }
            return d;
        }

        public static double Value(JObject r, string key)
        {
            double delay = (double)r["delayIndex"], stuck = (double)r["stoppedShare"], veh = (double)r["vehiclesAvg"], tp = (double)r["throughputPerHour"];
            switch (key)
            {
                case Metrics.TrafficStuckShare: return stuck;
                case "traffic.badness": return delay + 0.5 * stuck + 0.02 * (double)r["bottlenecksMax"] + 0.05 * (double)r["accidentsMax"];
                case "traffic.turnover": return tp / Math.Max(1, veh);
                case Metrics.TrafficFlow: return tp;
                default: throw new ArgumentException(key);
            }
        }

        /// <summary>Pooled control value of a round (vehicle-weighted like the lab's pooled accumulator).</summary>
        static double? Control(Dictionary<string, SortedDictionary<int, JObject>> d, int round, string key, string except)
        {
            var rs = Controls.Where(c => c != except && d.ContainsKey(c) && d[c].ContainsKey(round)).Select(c => d[c][round]).ToList();
            if (rs.Count == 0) return null;
            if (key == Metrics.TrafficFlow) return rs.Sum(r => Value(r, key));
            double w = rs.Sum(r => (double)r["vehiclesAvg"]);
            return w > 0 ? rs.Sum(r => Value(r, key) * (double)r["vehiclesAvg"]) / w : (double?)null;
        }

        /// <summary>All before-after cuts: k windows, settle windows, k windows.</summary>
        public static IEnumerable<(List<Window> a, List<Window> b)> Cuts(Dictionary<string, SortedDictionary<int, JObject>> d, string site, string key, int k, int settle, bool controls)
        {
            var rounds = d[site].Keys.ToList();
            for (int i = 0; i + 2 * k + settle <= rounds.Count; i++)
            {
                Window W(int idx) { int r = rounds[idx]; return new Window(Value(d[site][r], key), controls ? Control(d, r, key, site) : null, (string)d[site][r]["time"]); }
                yield return (Enumerable.Range(i, k).Select(W).ToList(), Enumerable.Range(i + k + settle, k).Select(W).ToList());
            }
        }

        public static NoiseModel Train(Dictionary<string, SortedDictionary<int, JObject>> d, IEnumerable<string> sites, int k, int settle, bool controls)
        {
            var m = new NoiseModel();
            foreach (var s in sites) foreach (var key in Keys) foreach (var (a, b) in Cuts(d, s, key, k, settle, controls))
                        m.Add(key, Designs.BeforeAfter, k + settle, Stats.PlaceboEffect(key, a, b), a.Count, b.Count);
            return m;
        }

        [Test]
        public static void RealPlacebosReadNoEffect()
        {
            if (!File.Exists(Repo.Path("fixtures", "geist", "lab", "noise_1h.jsonl"))) return;
            var d = Load("noise_1h.jsonl");
            int cuts = 0, alarms = 0;
            foreach (var site in Hotspots.Where(d.ContainsKey))
            {
                // leave this place out: the noise model comes from the other places only
                var noise = Train(d, Hotspots.Concat(Controls).Where(s => s != site && d.ContainsKey(s)), 2, 1, true);
                foreach (var key in Keys)
                    foreach (var (a, b) in Cuts(d, site, key, 2, 1, true))
                    {
                        cuts++;
                        var x = Stats.Assess(key, Designs.BeforeAfter, a, b, noise, 3);
                        if (x.better || x.worse) alarms++;
                    }
            }
            Console.WriteLine($"      real placebo cuts: {cuts}, false alarms: {alarms} ({(cuts > 0 ? 100.0 * alarms / cuts : 0):0.0} %)");
            Assert.True(cuts > 0 && alarms <= Math.Max(1, cuts * 0.05), $"real placebos: {alarms}/{cuts} false alarms (<= 5 %)");
        }
        [Test]
        public static void RealPlacebosWithTheDefaultNoise()
        {
            // the defaults the lab starts with (MetricSpec) must already keep false alarms low, for both designs
            if (!File.Exists(Repo.Path("fixtures", "geist", "lab", "noise_1h.jsonl"))) return;
            var d = Load("noise_1h.jsonl"); var noise = new NoiseModel();
            int ba = 0, baAlarm = 0, ab = 0, abAlarm = 0;
            foreach (var site in Hotspots.Where(d.ContainsKey))
                foreach (var key in Keys)
                {
                    foreach (var (a, b) in Cuts(d, site, key, 2, 1, true)) { ba++; var x = Stats.Assess(key, Designs.BeforeAfter, a, b, noise, 3); if (x.better || x.worse) baAlarm++; }
                    var r = d[site].Keys.ToList();
                    for (int i = 0; i + 3 < r.Count; i++)
                    {
                        Window W(int j) => new Window(Value(d[site][r[i + j]], key));
                        ab++; var x = Stats.Assess(key, Designs.Crossover, new[] { W(0), W(3) }, new[] { W(1), W(2) }, noise, 2);
                        if (x.better || x.worse) abAlarm++;
                    }
                }
            Console.WriteLine($"      default noise: before-after {baAlarm}/{ba} false alarms, A B B A {abAlarm}/{ab}");
            Assert.True(baAlarm <= Math.Max(1, ba * 0.05) && abAlarm <= Math.Max(1, ab * 0.05), "default noise model: <= 5 % false alarms on real placebos");
        }
    }
}
