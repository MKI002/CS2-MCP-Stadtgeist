using ClaudeCity.Geist.Build;

namespace ClaudeCity.Geist.Tests
{
    public static class ShapeTests
    {
        [Test] public static void WashingtonStreetIsCrooked()
        {
            // 600 m with a 20 m bow: one quadratic piece whose control point sits 40 m off the chord
            var line = Shape.SampleCurve(new[] { (0.0, 0.0), (300.0, 40.0), (600.0, 0.0) });
            Assert.True(Shape.NearlyStraight(line) != null, "a 20 m bow over 600 m reads as crooked");
        }

        [Test] public static void StraightAndClearCurvesAreFine()
        {
            Assert.True(Shape.NearlyStraight(new[] { (0.0, 0.0), (300.0, 0.3), (600.0, 0.0) }) == null, "within half a metre is straight");
            Assert.True(Shape.NearlyStraight(Shape.SampleCurve(new[] { (0.0, 0.0), (300.0, 120.0), (600.0, 0.0) })) == null, "a 60 m bow over 600 m is a clear curve");
            Assert.True(Shape.NearlyStraight(new[] { (0.0, 0.0), (200.0, 0.0), (200.0, 200.0) }) == null, "an L is a clear bend");
        }

        [Test] public static void KinkedStraightChainIsCrooked()
            => Assert.True(Shape.NearlyStraight(new[] { (0.0, 0.0), (250.0, 8.0), (500.0, 0.0) }) != null, "an 8 m kink in a 500 m street");
    }
}
