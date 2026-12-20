using System;
using System.Collections.Generic;

namespace ClaudeCity.Geist.Build
{
    /// <summary>
    /// Where the supports of a net go: every node of a power line is a pylon, every node of a raised road a pillar. The game
    /// splits a piece longer than its span into equal parts and puts a support at each split, wherever that lands (on a
    /// street, playtest feedback). So the clicks are planned here instead: no piece longer than the span, every support on
    /// free ground. Pure math, so it is tested offline.
    /// </summary>
    public static class Supports
    {
        /// <summary>Distances from the start of a straight leg of length <paramref name="length"/> at which to click supports
        /// (start and end not included), so that no piece is longer than <paramref name="span"/> or shorter than
        /// <paramref name="minGap"/> and <paramref name="free"/> holds at each. Supports stay near even spacing and slide
        /// only as far as needed. Empty when the leg needs none, null when no arrangement fits.</summary>
        public static List<double> Stations(double length, double span, Func<double, bool> free, double minGap = 12)
        {
            if (length <= span) return new List<double>();
            int n0 = (int)Math.Ceiling(length / span);
            // more pieces than needed give each support more room to slide (n0 + 3 is plenty: pieces of 60 % span)
            for (int n = n0; n <= n0 + 3; n++)
            {
                var res = new List<double>(); double prev = 0; bool ok = true;
                for (int k = 1; k < n && ok; k++)
                {
                    double target = length * k / n; ok = false;
                    for (double o = 0; o <= span / 2; o += 2)
                    {
                        foreach (double c in o == 0 ? new[] { target } : new[] { target + o, target - o })
                        {
                            if (c - prev < minGap || c - prev > span || length - c < minGap || !free(c)) continue;
                            res.Add(c); prev = c; ok = true; break;
                        }
                        if (ok) break;
                    }
                }
                if (ok && length - prev <= span) return res;
            }
            return null;
        }
    }
}
