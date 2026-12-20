using System;
using System.Collections.Generic;
using System.Linq;

// Pure lab statistics (no Unity / Game types): compiled into mod/tests/Geist.Tests and tested offline.
// All numbers below come from a placebo study (Grantley Labor, 30 x 1 h at 6 places).
namespace ClaudeCity.Geist.Lab
{
    /// <summary>How an experiment is measured.</summary>
    public static class Designs
    {
        /// <summary>Cheap, cleanly reversible change: A B B A (baseline, change, change, undo). Drift (rush hour building up,
        /// the city growing) hits both arms equally and cancels, as in /traffic/optimize-junction. 2.5 x less noise than
        /// before-after in the placebo study.</summary>
        public const string Crossover = "crossover";
        /// <summary>Building the city up: no baseline, no loading; what was built stays, and after
        /// settling the lab only checks for harm (money under the floor, happiness under the goal because of it).</summary>
        public const string BuildUp = "build-up";
        /// <summary>Everything else: k windows before, k after. Only big effects clear the noise (time of day moves a
        /// hotspot's stuck share between 24 % and 50 %).</summary>
        public const string BeforeAfter = "before-after";
    }

    /// <summary>One window's value at the target and, measured at the same time, at the control areas (null = none).</summary>
    public struct Window
    {
        public double target; public double? control; public string time;
        public Window(double t, double? c = null, string time = null) { target = t; control = c; this.time = time; }
    }

    /// <summary>What a metric looks like to the statistics.</summary>
    public sealed class MetricSpec
    {
        public string key;
        public bool lowerIsBetter;
        public double epsilon;       // values are compared on ln(v + epsilon): relative changes, safe near 0
        public double minEffect;     // smallest relative change worth keeping a change for (0.05 = 5 %)
        public double sigmaBA;       // std of the before-after effect (ln), 2 windows per arm, lag 3 windows, no change
        public double sigmaABBA;     // std of the A B B A effect (ln), no change
        public bool useControl;      // subtract the control areas: only where the study showed it removes noise
        public static MetricSpec For(string key)
        {
            var k = NoiseModel.Family(key);
            MetricSpec S(bool lower, double eps, double min, double ba, double abba, bool ctl = false) =>
                new MetricSpec { key = key, lowerIsBetter = lower, epsilon = eps, minEffect = min, sigmaBA = ba, sigmaABBA = abba, useControl = ctl };
            // measured (placebo study, hotspots pooled); congestion is local, so controls only add their own noise there.
            // A B B A values are for the lab's real spacing (settle gaps: windows at 0, 2, 3, 4 h), all six places pooled.
            // Flow follows the whole city's demand rhythm: controls cut its before-after noise from 0.31 to 0.19.
            if (k == Contracts.Metrics.TrafficStuckShare) return S(true, 0.02, 0.10, 0.41, 0.30);
            if (k == "traffic.badness") return S(true, 0.02, 0.05, 0.22, 0.10);
            if (k == "traffic.delayIndex") return S(true, 0.02, 0.05, 0.13, 0.057);
            if (k == "traffic.turnover") return S(false, 0.1, 0.05, 0.25, 0.12);
            if (k == Contracts.Metrics.TrafficFlow) return S(false, 10, 0.05, 0.19, 0.16, ctl: true);
            // not measured yet: conservative guesses until placebos teach the NoiseModel
            if (k == Contracts.Metrics.TrafficAvgSpeed) return S(false, 1, 0.05, 0.15, 0.06);
            if (k == Contracts.Metrics.TrafficJunctionWait) return S(true, 1, 0.10, 0.50, 0.25);
            if (k.StartsWith(Contracts.Metrics.Happiness)) return S(false, 0.1, 0.01, 0.03, 0.02);
            if (k.StartsWith(Contracts.Metrics.Balance)) return S(false, 1000, 0.02, 0.10, 0.06);
            if (k.StartsWith(Contracts.Metrics.Unemployment)) return S(true, 0.01, 0.05, 0.10, 0.06);
            if (k.StartsWith(Contracts.Metrics.Population)) return S(false, 100, 0.005, 0.02, 0.01);
            if (k.StartsWith(Contracts.Metrics.ServiceBacklog) || k.StartsWith(Contracts.Metrics.ProblemIcons) || k.StartsWith(Contracts.Metrics.PathfindFailures))
                return S(true, 1, 0.15, 0.40, 0.25, ctl: true);
            return S(Contracts.Metrics.LowerIsBetter(key), 1, 0.10, 0.40, 0.25);
        }
        public double F(double v) => Math.Log(Math.Max(0, v) + epsilon);
    }

    /// <summary>Typical effect a metric shows when nothing was changed (ln scale), per design, lag and windows per arm.
    /// Starts from MetricSpec; every placebo teaches it more (GET /geist/lab/noise).</summary>
    public sealed class NoiseModel
    {
        // key: family|design|lag|k -> observed placebo effects, most recent last
        public Dictionary<string, List<double>> observed = new Dictionary<string, List<double>>();
        public const int Keep = 200, MinForOwn = 6;

        static string K(string metric, string design, int lag, int k) => Family(metric) + "|" + design + "|" + (design == Designs.Crossover ? 0 : Math.Max(1, Math.Min(lag, 8))) + "|" + Math.Max(1, Math.Min(k, 3));

        public void Add(string metric, string design, int lag, double placeboEffect, int kBefore = 2, int kAfter = 2)
        {
            if (double.IsNaN(placeboEffect) || double.IsInfinity(placeboEffect)) return;
            var key = K(metric, design, lag, Math.Min(kBefore, kAfter));
            if (!observed.TryGetValue(key, out var l)) observed[key] = l = new List<double>();
            l.Add(placeboEffect); if (l.Count > Keep) l.RemoveAt(0);
        }

        /// <summary>Std of the effect statistic. Conservative on purpose (a placebo must reliably read "no effect"): the
        /// larger of classic and robust (MAD) spread, widened for a small sample, never under half the default.</summary>
        public double Sigma(string metric, string design, int lag, int kBefore, int kAfter, out int n)
        {
            var spec = MetricSpec.For(metric);
            int k = Math.Min(kBefore, kAfter);
            double def;
            if (design == Designs.Crossover) def = spec.sigmaABBA * (k >= 2 ? 1 : 1.3);
            else
                // drift grows with the time between the arms like lag^0.6 (fits lags 1..4 of the study within 5 %);
                // averaging adjacent windows barely helps (they drift together): 1 window per arm is only 10 % noisier
                def = spec.sigmaBA * Math.Pow(Math.Max(1, lag) / 3.0, 0.6) * (k >= 2 ? 1 : 1.1);
            n = 0;
            if (observed.TryGetValue(K(metric, design, lag, k), out var l) && l.Count >= MinForOwn)
            {
                n = l.Count;
                double own = Math.Max(Stats.RobustStd(l), Stats.Std(l)) * (1 + 1 / Math.Sqrt(2.0 * (l.Count - 1)));
                return Math.Max(own, 0.5 * def);
            }
            return def;
        }

        /// <summary>"traffic.stuckShare.ring" and "traffic.stuckShare" share their noise.</summary>
        public static string Family(string metric)
        {
            foreach (var s in new[] { ".ring", ".control", ".city" }) if (metric.EndsWith(s)) return metric.Substring(0, metric.Length - s.Length);
            return metric;
        }
    }

    public sealed class Assessment
    {
        public string metric;
        public double before, after;       // raw means at the target
        public double effect;              // ln-scale effect (control-adjusted where the metric uses controls): > 0 = went up
        public double relative;            // exp(effect) - 1
        public double noise;               // std of 'effect' expected without any change
        public double z;                   // effect / noise, signed so that > 0 = better
        public bool significant, better, worse, practical;
        public string verdict;             // better | worse | no effect | unclear
        public double confidence;          // two-sided: how sure the change is real (0..1)
    }

    public static class Stats
    {
        public const double ZSure = 2.0, ZHint = 1.0;

        public static double Mean(IEnumerable<double> x) { var l = x.ToList(); return l.Count == 0 ? double.NaN : l.Average(); }
        public static double Std(IList<double> x)
        {
            if (x.Count < 2) return 0;
            double m = x.Average();
            return Math.Sqrt(x.Sum(v => (v - m) * (v - m)) / (x.Count - 1));
        }
        public static double Median(IEnumerable<double> x)
        {
            var s = x.OrderBy(v => v).ToList(); if (s.Count == 0) return double.NaN;
            return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
        }
        /// <summary>1.4826 x median absolute deviation (= std for normal data, ignores a few wild values).</summary>
        public static double RobustStd(IList<double> x)
        {
            if (x.Count < 2) return 0;
            double med = Median(x), mad = Median(x.Select(v => Math.Abs(v - med)));
            double r = 1.4826 * mad;
            return r > 0 ? r : Std(x);
        }
        /// <summary>erf by Abramowitz-Stegun 7.1.26 (|error| &lt; 1.5e-7), enough for a confidence.</summary>
        public static double Erf(double x)
        {
            double t = 1 / (1 + 0.3275911 * Math.Abs(x));
            double y = 1 - (((((1.061405429 * t - 1.453152027) * t) + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * Math.Exp(-x * x);
            return x >= 0 ? y : -y;
        }
        public static double Confidence(double z) => Erf(Math.Abs(z) / Math.Sqrt(2));

        static double Arm(MetricSpec spec, IList<Window> w, bool ctl) => Mean(w.Select(x => spec.F(x.target) - (ctl ? spec.F(x.control.Value) : 0)));
        static bool UsesControl(MetricSpec spec, IList<Window> a, IList<Window> b) => spec.useControl && a.Concat(b).All(w => w.control.HasValue);

        /// <summary>
        /// Effect of a change on one metric: mean ln(v + eps) after minus before at the target (minus the same at the
        /// control areas for metrics that use them). crossover: 'before' = the A windows (first and last), 'after' = the B
        /// windows (middle). lag = windows between the middle of the arms.
        /// </summary>
        public static Assessment Assess(string metric, string design, IList<Window> before, IList<Window> after, NoiseModel noise, int lag)
        {
            var spec = MetricSpec.For(metric);
            var a = new Assessment { metric = metric, before = Mean(before.Select(w => w.target)), after = Mean(after.Select(w => w.target)) };
            if (before.Count == 0 || after.Count == 0) { a.verdict = "unclear"; return a; }
            if (NoiseModel.Family(metric) == Contracts.Metrics.Population && a.before <= 0)
            {
                // growth from nothing (an empty map): absolute residents, not a ratio
                a.effect = a.after - a.before; a.relative = a.after > 0 ? 1 : 0; a.noise = 5;
                a.z = a.noise > 0 ? a.effect / a.noise : 0;
                a.significant = Math.Abs(a.z) >= ZSure; a.practical = Math.Abs(a.effect) >= 10;
                a.better = a.significant && a.z > 0 && a.practical; a.worse = a.significant && a.z < 0 && a.practical;
                a.verdict = a.better ? "better" : a.worse ? "worse" : "no effect"; a.confidence = Confidence(a.z);
                return a;
            }
            bool ctl = UsesControl(spec, before, after);
            a.effect = Arm(spec, after, ctl) - Arm(spec, before, ctl);
            a.relative = Math.Exp(a.effect) - 1;
            a.noise = noise.Sigma(metric, design, lag, before.Count, after.Count, out _);
            double signedGood = spec.lowerIsBetter ? -a.effect : a.effect;
            a.z = a.noise > 0 ? signedGood / a.noise : 0;
            a.significant = Math.Abs(a.z) >= ZSure;
            a.practical = Math.Abs(a.relative) >= spec.minEffect;
            a.better = a.significant && a.z > 0 && a.practical;
            a.worse = a.significant && a.z < 0 && a.practical;
            a.verdict = a.better ? "better" : a.worse ? "worse" : Math.Abs(a.z) >= ZHint && a.practical ? "unclear" : "no effect";
            a.confidence = Confidence(a.z);
            return a;
        }

        /// <summary>Placebo effect on the same scale as Assess (teaches the NoiseModel).</summary>
        public static double PlaceboEffect(string metric, IList<Window> first, IList<Window> second)
        {
            var spec = MetricSpec.For(metric);
            bool ctl = UsesControl(spec, first, second);
            return Arm(spec, second, ctl) - Arm(spec, first, ctl);
        }

        /// <summary>Smallest relative change the design can tell from noise (z = 2), e.g. 0.36 = a 36 % change.</summary>
        public static double Detectable(string metric, string design, NoiseModel noise, int lag, int k) => 1 - Math.Exp(-ZSure * noise.Sigma(metric, design, lag, k, k, out _));

        /// <summary>Windows per arm (1..maxK) so the expected effect clears the noise with margin (z 2.5); maxK when it can't.</summary>
        public static int WindowsNeeded(string metric, string design, double expectedRelative, NoiseModel noise, int lag, int maxK = 3)
        {
            if (expectedRelative == 0 || double.IsNaN(expectedRelative)) return 2;
            double e = Math.Abs(Math.Log(1 + Math.Max(-0.95, expectedRelative)));
            for (int k = 1; k <= maxK; k++) if (e / noise.Sigma(metric, design, lag + k - 1, k, k, out _) >= 2.5) return k;
            return maxK;
        }
    }
}
