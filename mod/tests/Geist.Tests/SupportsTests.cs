using System;
using System.Linq;
using ClaudeCity.Geist.Build;

namespace ClaudeCity.Geist.Tests
{
    public static class SupportsTests
    {
        static void Valid(System.Collections.Generic.List<double> st, double len, double span, Func<double, bool> free, string what)
        {
            Assert.True(st != null, what + ": a plan exists");
            var all = new[] { 0.0 }.Concat(st).Concat(new[] { len }).ToList();
            for (int i = 1; i < all.Count; i++) Assert.True(all[i] - all[i - 1] <= span + 1e-6, $"{what}: piece {i} {all[i] - all[i - 1]:0.#} m <= span {span}");
            Assert.True(st.All(free), what + ": every support on free ground");
        }

        [Test]
        public static void ShortLegNeedsNoSupport() => Assert.Equal(0, Supports.Stations(100, 110, _ => true).Count, "100 m under a 110 m span");

        [Test]
        public static void PylonSlidesOffTheStreet()
        {
            // 220 m power line, span 110: the game would put its pylon at 110 m, right on a 16 m wide street at 102-118 m
            Func<double, bool> free = d => d < 96 || d > 124;
            var st = Supports.Stations(220, 110, free);
            Valid(st, 220, 110, free, "street in the middle");
            Assert.True(st.Count <= 2, "no more pylons than needed (one cannot span 124 m)");
        }

        [Test]
        public static void GridOfStreetsEvery100mGetsPylonsBetweenThem()
        {
            // a line across a grid: streets (16 m + clearance) every 100 m, 1 km long
            Func<double, bool> free = d => { double m = d % 100; return m > 14 && m < 86; };
            var st = Supports.Stations(1000, 110, free);
            Valid(st, 1000, 110, free, "grid");
        }

        [Test]
        public static void ElevatedRoadOverAWideHighwayAddsSupports()
        {
            // raised road (span 74) over a 60 m wide road band: supports either side of it, none inside
            Func<double, bool> free = d => d < 70 || d > 130;
            var st = Supports.Stations(200, 74, free);
            Valid(st, 200, 74, free, "wide band");
        }

        [Test]
        public static void NoRoomIsReportedNotGuessed() => Assert.True(Supports.Stations(300, 110, d => d < 20 || d > 280) == null, "a 260 m band cannot be spanned with 110 m pieces");
    }
}
