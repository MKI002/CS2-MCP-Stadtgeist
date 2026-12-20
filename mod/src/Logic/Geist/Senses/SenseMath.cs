using System;
using System.Collections.Generic;
using System.Linq;

namespace ClaudeCity.Geist.Senses
{
    /// <summary>The game-free arithmetic of the senses (tested offline in Geist.Tests/SensesTests.cs).</summary>
    public static class SenseMath
    {
        /// <summary>Point in polygon (even-odd rule), polygon as (x, z) corners.</summary>
        public static bool Inside((float x, float z)[] poly, float x, float z)
        {
            bool inside = false;
            for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
                if ((poly[i].z > z) != (poly[j].z > z) && x < (poly[j].x - poly[i].x) * (z - poly[i].z) / (poly[j].z - poly[i].z) + poly[i].x) inside = !inside;
            return inside;
        }

        /// <summary>Hours with the same traffic pattern as 'hour': itself and its neighbours inside the same game day bucket
        /// (the game keeps traffic for 4 buckets centred on 0, 6, 12, 18 h).</summary>
        public static List<int> ComparableHours(int hour)
        {
            int Bucket(int h) => (int)Math.Round(h / 6.0, MidpointRounding.AwayFromZero) % 4;
            int b = Bucket(hour);
            return new[] { hour - 1, hour, hour + 1 }.Select(x => (x + 24) % 24).Where(x => Bucket(x) == b).ToList();
        }
    }
}
