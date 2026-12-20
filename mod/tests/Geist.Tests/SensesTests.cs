using ClaudeCity.Geist.Senses;

namespace ClaudeCity.Geist.Tests
{
    public static class SensesTests
    {
        [Test] public static void PointInDistrictPolygon()
        {
            var l = new (float x, float z)[] { (0, 0), (100, 0), (100, 50), (50, 50), (50, 100), (0, 100) };   // L shape
            Assert.True(SenseMath.Inside(l, 25, 75), "inside the upright of the L");
            Assert.True(!SenseMath.Inside(l, 75, 75), "outside in the notch of the L");
            Assert.True(!SenseMath.Inside(l, -1, 10), "outside left");
        }

        [Test] public static void ComparableHoursStayInTheDayBucket()
        {
            Assert.Equal("7,8", string.Join(",", SenseMath.ComparableHours(8)), "08:00 (09:00 already weighs noon as much as morning)");
            Assert.Equal("23,0,1", string.Join(",", SenseMath.ComparableHours(0)), "midnight wraps");
            Assert.Equal("9,10", string.Join(",", SenseMath.ComparableHours(9)), "09:00 rounds into the noon bucket");
        }
    }
}
