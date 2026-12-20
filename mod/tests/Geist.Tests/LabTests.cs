using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Geist.Lab;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Tests
{
    public static class LabTests
    {
        // A synthetic city: every window shares a city-wide rhythm (time of day, growth) that the target and the control
        // both feel, plus independent local noise. Values are on the raw scale (stuck share ~0.3).
        static (List<Window> a, List<Window> b) Arms(Random rnd, int k, double realEffect, double drift, double localSigma, bool controls = true)
        {
            var a = new List<Window>(); var b = new List<Window>();
            for (int i = 0; i < 2 * k + 1; i++)
            {
                if (i == k) continue;   // settle window between the arms
                double city = Math.Exp(drift * i / (2.0 * k));
                double t = 0.3 * city * Math.Exp(Gauss(rnd) * localSigma) * (i > k ? Math.Exp(realEffect) : 1);
                double c = 0.2 * city * Math.Exp(Gauss(rnd) * localSigma * 0.5);
                (i < k ? a : b).Add(new Window(t, controls ? c : (double?)null));
            }
            return (a, b);
        }
        /// <summary>The lab's real workflow: placebos first, they teach the noise model.</summary>
        static NoiseModel Trained(Random rnd, double localSigma, double drift, bool controls = true)
        {
            var m = new NoiseModel();
            for (int i = 0; i < 40; i++) { var (a, b) = Arms(rnd, 2, 0, drift, localSigma, controls); m.Add(Metrics.TrafficStuckShare, Designs.BeforeAfter, 3, Stats.PlaceboEffect(Metrics.TrafficStuckShare, a, b), a.Count, b.Count); }
            return m;
        }
        static double Gauss(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

        [Test]
        public static void PlaceboIsNoEffect()
        {
            var rnd = new Random(7); var noise = Trained(new Random(70), 0.12, 0.3); int alarms = 0;
            for (int n = 0; n < 400; n++)
            {
                var (a, b) = Arms(rnd, 2, 0, 0.3, 0.12);
                var x = Stats.Assess(Metrics.TrafficStuckShare, Designs.BeforeAfter, a, b, noise, 3);
                if (x.better || x.worse) alarms++;
            }
            Assert.True(alarms <= 400 * 0.05, $"placebo false alarms {alarms}/400 <= 5 %");
        }

        [Test]
        public static void RealFixIsBetter()
        {
            var rnd = new Random(11); var noise = Trained(new Random(110), 0.12, 0); int found = 0;
            for (int n = 0; n < 200; n++)
            {
                var (a, b) = Arms(rnd, 2, Math.Log(0.5), 0, 0.12);   // stuck share halves (drift: ControlsCancelTheCityRhythm, real data: LabNoiseDataTests)
                var x = Stats.Assess(Metrics.TrafficStuckShare, Designs.BeforeAfter, a, b, noise, 3);
                if (x.better) found++;
                Assert.True(!x.worse, "a real improvement is never called worse");
            }
            Assert.True(found >= 190, $"halving stuck cars found {found}/200");
        }

        static List<Window> Flip(List<Window> w) => w.Select(x => new Window(1000 / x.target, x.control.HasValue ? 1000 / x.control.Value : (double?)null)).ToList();

        [Test]
        public static void ControlsCancelTheCityRhythm()
        {
            // night falls: the whole city's flow -60 % between the arms, no real effect (flow is the metric that uses controls)
            var rnd = new Random(3); var noise = new NoiseModel(); int withC = 0, without = 0;
            for (int n = 0; n < 200; n++)
            {
                var (a, b) = Arms(rnd, 2, 0, Math.Log(1.6) * 2, 0.08);
                if (Stats.Assess(Metrics.TrafficFlow, Designs.BeforeAfter, Flip(a), Flip(b), noise, 3).worse) withC++;
                var (a2, b2) = Arms(new Random(n), 2, 0, Math.Log(1.6) * 2, 0.08, controls: false);
                if (Stats.Assess(Metrics.TrafficFlow, Designs.BeforeAfter, Flip(a2), Flip(b2), noise, 3).worse) without++;
            }
            Assert.True(withC <= 10, $"with controls: rush hour mistaken for a worse change {withC}/200");
            Assert.True(without > 100, $"without controls the same rush hour looks worse ({without}/200): controls matter");
        }

        [Test]
        public static void CrossoverCancelsLinearDrift()
        {
            // A B B A with traffic growing 10 % per window and no effect: arms average out
            var w = new[] { 1.0, 1.1, 1.2, 1.3 }.Select(f => 0.3 * f).ToArray();
            var a = new List<Window> { new Window(w[0]), new Window(w[3]) }; var b = new List<Window> { new Window(w[1]), new Window(w[2]) };
            var x = Stats.Assess(Metrics.TrafficStuckShare, Designs.Crossover, a, b, new NoiseModel(), 2);
            Assert.Equal("no effect", x.verdict, "ABBA under linear drift");
        }

        [Test]
        public static void NoiseModelLearnsFromPlacebos()
        {
            var m = new NoiseModel(); var rnd = new Random(5);
            for (int i = 0; i < 60; i++) m.Add(Metrics.TrafficStuckShare, Designs.BeforeAfter, 3, Gauss(rnd) * 0.2, 2, 2);
            double s = m.Sigma(Metrics.TrafficStuckShare + ".ring", Designs.BeforeAfter, 3, 2, 2, out int n);
            Assert.True(n == 60 && s > 0.2 && s < 0.3, $"learned sigma {s:0.000} from {n} placebos (true 0.2); ring shares the family");
            double d1 = m.Sigma(Metrics.TrafficStuckShare, Designs.BeforeAfter, 1, 2, 2, out _), d6 = m.Sigma(Metrics.TrafficStuckShare, Designs.BeforeAfter, 6, 2, 2, out _);
            Assert.True(d1 > 0 && d6 > d1, "unknown lag falls back to the default, which grows with the lag");
        }

        [Test]
        public static void ProblemThatOnlyMovedIsRolledBack()
        {
            var better = new Assessment { metric = Metrics.TrafficStuckShare, better = true, significant = true, practical = true, verdict = "better", z = 3, relative = -0.4, confidence = 0.99 };
            var worseRing = new Assessment { metric = Metrics.TrafficStuckShare + ".ring", worse = true, significant = true, practical = true, verdict = "worse", z = -2.5, relative = 0.3, confidence = 0.98 };
            Assert.Equal("rollback", LabPolicy.Decide(new[] { better }, new[] { worseRing }, 2, 4).verdict, "better inside, worse around");
            Assert.Equal("keep", LabPolicy.Decide(new[] { better }, new Assessment[0], 2, 4).verdict, "better, nothing worse");
            var hint = new Assessment { metric = Metrics.TrafficStuckShare, verdict = "unclear", z = 1.4, relative = -0.2, confidence = 0.84 };
            var d = LabPolicy.Decide(new[] { hint }, null, 2, 4);
            Assert.True(d.verdict == "inconclusive" && d.moreWindows, "a hint asks for one more window");
            Assert.Equal("rollback", LabPolicy.Decide(new[] { hint }, null, 4, 4).verdict, "out of windows: neutral is rolled back");
        }

        [Test]
        public static void ManyMetricsRaiseTheBar()
        {
            // exp-3 in the game: a placebo whose ring showed z -2.2 on one of four metrics must not read "the problem moved"
            Assessment A(string m, double z) => new Assessment { metric = m, z = z, relative = z > 0 ? -0.3 : 0.3, practical = true, significant = Math.Abs(z) >= 2, better = z >= 2, worse = z <= -2, verdict = z >= 2 ? "better" : z <= -2 ? "worse" : "no effect", confidence = Stats.Confidence(z) };
            var decide = new[] { A("traffic.badness", -1.6), A(Metrics.TrafficStuckShare, -1.8), A("traffic.turnover", -0.2), A(Metrics.TrafficFlow, 1.9) };
            var ring = new[] { A("traffic.badness.ring", -2.2), A("traffic.stuckShare.ring", -1.9), A("traffic.turnover.ring", -1.0), A("traffic.flow.ring", 1.5) };
            var d = LabPolicy.Decide(decide, ring, 2, 2);
            Assert.True(d.verdict == "rollback" && d.reason.StartsWith("no effect"), d.reason);
            Assert.True(Math.Abs(LabPolicy.FamilyZ(4) - 2.51) < 0.01 && LabPolicy.FamilyZ(1) == 2 && LabPolicy.FamilyZ(20) == 2.8, "family threshold");
            var real = new[] { A("traffic.badness", 3.1), A(Metrics.TrafficStuckShare, 2.7), A("traffic.turnover", 0.5), A(Metrics.TrafficFlow, 0.3) };
            Assert.Equal("keep", LabPolicy.Decide(real, ring, 2, 2).verdict, "a clear win still wins");
        }

        static Candidate Cand(int rung, string reversible, int demolished, params ActionStep[] steps) =>
            new Candidate { rung = rung, reversible = reversible, cost = new Cost { demolishedBuildings = demolished }, steps = steps.ToList() };

        [Test]
        public static void DesignAndRollbackFollowTheChange()
        {
            var lights = new ActionStep { path = "/build/traffic-control", args = new JObject { ["control"] = "Traffic Lights", ["node"] = "1:1" } };
            var c1 = Cand(1, Reversibility.Action, 0, lights);
            Assert.Equal(Designs.Crossover, LabPolicy.ChooseDesign(c1), "junction control");
            Assert.Equal("action", LabPolicy.ChooseRollback(c1), "junction control undo");
            Assert.True((bool)LabPolicy.Inverse(lights).args["remove"], "inverse removes the control");
            var road = new ActionStep { path = "/build/net", args = new JObject() };
            var c3 = Cand(3, Reversibility.Action, 0, road);
            Assert.Equal(Designs.BeforeAfter, LabPolicy.ChooseDesign(c3), "new road: no trusted inverse");
            Assert.Equal("load", LabPolicy.ChooseRollback(c3), "new road without undo steps loads");
            c3.undo = new List<ActionStep> { new ActionStep { path = "/bulldoze" } };
            Assert.Equal("action", LabPolicy.ChooseRollback(c3), "with undo steps: counter-action");
            var c5 = Cand(5, Reversibility.Load, 12, new ActionStep { path = "/bulldoze" });
            Assert.Equal("load", LabPolicy.ChooseRollback(c5), "demolition");
            Assert.Equal("load", LabPolicy.ChooseRollback(c1, undoFailed: true), "failed counter-action falls back to load");
        }

        [Test]
        public static void ParallelOnlyWhenApart()
        {
            Area A(float x, float z, float r = 300) => new Area { center = new GeoPoint(x, z), radius = r };
            Assert.True(!LabPolicy.Independent(A(0, 0), A(1500, 0)), "1.5 km with 300 m areas and rings: too close");
            Assert.True(LabPolicy.Independent(A(0, 0), A(3000, 0)), "3 km apart");
            Assert.True(!LabPolicy.Independent(A(0, 0), A(3000, 0), 0.25), "far apart but a quarter of the trips link them");
            var controls = LabPolicy.PickControls(A(0, 0), 200, new[] { (A(500, 0), 200.0), (A(4000, 0), 30.0), (A(5000, 0), 180.0), (A(-6000, 0), 900.0) }, new[] { A(5200, 0) }, 2);
            Assert.True(controls.Count == 1 && controls[0].center.x == -6000, "controls: far, busy, not near a running experiment");
        }

        [Test]
        public static void NarrationIsShortAndHasANumber()
        {
            Assert.True(LabPolicy.Visible(0, false) && LabPolicy.Visible(1, false) && !LabPolicy.Visible(2, false) && !LabPolicy.Visible(0, true), "at most 2 visible failures");
            var before = LabPolicy.LineBefore("Station junction", "72 % of cars stuck", "A roundabout");
            Assert.Equal("Station junction: 72 % of cars stuck. Trying a roundabout.", before, "line before");
            var a = new Assessment { metric = Metrics.TrafficStuckShare, before = 0.72, after = 0.31, relative = 0.31 / 0.72 - 1, verdict = "better" };
            var after = LabPolicy.LineAfter("a roundabout", a, "keep");
            Assert.True(after.Contains("72 %") && after.Contains("31 %") && after.Length <= 140, after);
            Assert.Equal("Around (-4504, -201): 18 % of cars stuck. Trying set none at junction.", LabPolicy.LineBefore("Around (-4504, -201)", "18 % of cars stuck", "set none at junction 1207952:3 (-4504,-201)"), "ids and coordinates are not spoken");
            Assert.True(LabPolicy.LineAfter("x", new Assessment { metric = "traffic.badness", before = 1, after = 1, verdict = "no effect" }, "rollback").Contains("undoing"), "rollback line");
        }

        [Test]
        public static void ConfidenceIsMonotone()
        {
            Assert.True(Math.Abs(Stats.Confidence(1.96) - 0.95) < 0.002, "z 1.96 = 95 %");
            Assert.True(Stats.Confidence(0) < 0.01 && Stats.Confidence(3) > 0.99, "0 and 3");
            Assert.Equal(1, Stats.WindowsNeeded(Metrics.TrafficStuckShare, Designs.Crossover, -0.7, new NoiseModel(), 2), "big expected effect: one window");
            Assert.True(Stats.WindowsNeeded(Metrics.TrafficStuckShare, Designs.BeforeAfter, -0.05, new NoiseModel(), 2) == 3, "tiny effect: the maximum");
            double ba = Stats.Detectable("traffic.badness", Designs.BeforeAfter, new NoiseModel(), 3, 2), ab = Stats.Detectable("traffic.badness", Designs.Crossover, new NoiseModel(), 2, 2);
            Assert.True(ba > 0.3 && ab < 0.2, $"before-after detects only big changes ({ba:P0}), A B B A small ones ({ab:P0})");
        }
    }
}
