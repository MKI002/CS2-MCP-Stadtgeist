using System;
using System.Collections.Generic;

namespace ClaudeCity.Geist.Build
{
    /// <summary>
    /// Playbook rule (playtest, "Washington Street is crooked"): a street is either exactly straight or clearly
    /// curved. A route that strays from its straight line by more than half a metre but less than 6 % of its length (a 20 m
    /// bow on 600 m) reads as a mistake, not as a design. Pure math, tested offline.
    /// </summary>
    public static class Shape
    {
        public const double StraightTolerance = 0.5, MinBow = 0.06;

        /// <summary>Largest distance of the centre line from the straight line between its ends, and that line's length.</summary>
        public static (double bow, double chord) Bow(IList<(double x, double z)> line)
        {
            var a = line[0]; var b = line[line.Count - 1];
            double dx = b.x - a.x, dz = b.z - a.z, len = Math.Sqrt(dx * dx + dz * dz), bow = 0;
            if (len < 1e-6) return (0, 0);
            foreach (var p in line) bow = Math.Max(bow, Math.Abs((p.x - a.x) * dz - (p.z - a.z) * dx) / len);
            return (bow, len);
        }

        /// <summary>Null when the route is straight or clearly curved; else why it looks crooked.</summary>
        public static string NearlyStraight(IList<(double x, double z)> line)
        {
            var (bow, chord) = Bow(line);
            if (chord < 40 || bow <= StraightTolerance || bow >= MinBow * chord) return null;
            return $"the route bows only {bow:0.#} m away from a straight line over {chord:0} m ({bow / chord:P1}): that reads as a crooked street. " +
                   $"Make it exactly straight (two points, mode straight) or clearly curved (at least {MinBow * chord:0} m, {MinBow:P0} of its length), or pass gentleCurve:true";
        }

        /// <summary>Quadratic curve pieces (start, control, end, control, end...) as a sampled centre line.</summary>
        public static List<(double x, double z)> SampleCurve(IList<(double x, double z)> pts, int perPiece = 16)
        {
            var res = new List<(double x, double z)> { pts[0] };
            for (int i = 0; i + 2 < pts.Count; i += 2)
                for (int k = 1; k <= perPiece; k++)
                {
                    double t = (double)k / perPiece, u = 1 - t;
                    res.Add((u * u * pts[i].x + 2 * u * t * pts[i + 1].x + t * t * pts[i + 2].x, u * u * pts[i].z + 2 * u * t * pts[i + 1].z + t * t * pts[i + 2].z));
                }
            return res;
        }
    }
}
