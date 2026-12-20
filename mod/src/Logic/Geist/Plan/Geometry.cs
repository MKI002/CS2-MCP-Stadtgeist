using System;
using System.Collections.Generic;
using ClaudeCity.Geist.Contracts;

// Pure geometry for the planner: no game or Unity types, testable offline (mod/tests/Geist.Tests).
namespace ClaudeCity.Geist.Plan
{
    public struct P2
    {
        public double x, z;
        public P2(double x, double z) { this.x = x; this.z = z; }
        public static P2 operator +(P2 a, P2 b) => new P2(a.x + b.x, a.z + b.z);
        public static P2 operator -(P2 a, P2 b) => new P2(a.x - b.x, a.z - b.z);
        public static P2 operator *(P2 a, double k) => new P2(a.x * k, a.z * k);
        public double Len => Math.Sqrt(x * x + z * z);
        public P2 Norm => Len < 1e-9 ? new P2(0, 0) : this * (1 / Len);
        public P2 Perp => new P2(-z, x);
        public static double Dot(P2 a, P2 b) => a.x * b.x + a.z * b.z;
        public static double Dist(P2 a, P2 b) => (a - b).Len;
        public static P2 Dir(double deg) => new P2(Math.Cos(deg * Math.PI / 180), Math.Sin(deg * Math.PI / 180));
        public GeoPoint Geo => new GeoPoint((float)Math.Round(x, 1), (float)Math.Round(z, 1));
        public static P2 Of(GeoPoint g) => new P2(g.x, g.z);
        public override string ToString() => $"({x:0},{z:0})";
    }

    public static class Geo
    {
        /// <summary>Distance from p to segment a-b, and the position along it (0..1).</summary>
        public static double SegDist(P2 p, P2 a, P2 b, out double t)
        {
            var ab = b - a; double l2 = P2.Dot(ab, ab);
            t = l2 < 1e-9 ? 0 : Math.Max(0, Math.Min(1, P2.Dot(p - a, ab) / l2));
            return P2.Dist(p, a + ab * t);
        }

        /// <summary>Distance from p to a polyline, and the index of the nearest piece.</summary>
        public static double PolyDist(P2 p, IList<P2> pts, out int seg)
        {
            double best = double.MaxValue; seg = -1;
            if (pts.Count == 1) { seg = 0; return P2.Dist(p, pts[0]); }
            for (int i = 0; i + 1 < pts.Count; i++) { double d = SegDist(p, pts[i], pts[i + 1], out _); if (d < best) { best = d; seg = i; } }
            return best;
        }

        public static bool InPolygon(P2 p, IList<P2> poly)
        {
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
                if ((poly[i].z > p.z) != (poly[j].z > p.z) && p.x < (poly[j].x - poly[i].x) * (p.z - poly[i].z) / (poly[j].z - poly[i].z) + poly[i].x) inside = !inside;
            return inside;
        }

        /// <summary>Angle in degrees between two undirected lines, 0..90 (0 = parallel).</summary>
        public static double Angle(P2 a, P2 b)
        {
            double c = Math.Abs(P2.Dot(a.Norm, b.Norm));
            return Math.Acos(Math.Min(1, c)) * 180 / Math.PI;
        }

        /// <summary>Intersection point of segments a-b and c-d, if they cross.</summary>
        public static bool Cross(P2 a, P2 b, P2 c, P2 d, out P2 at)
        {
            at = default;
            var r = b - a; var s = d - c; double den = r.x * s.z - r.z * s.x;
            if (Math.Abs(den) < 1e-9) return false;
            double t = ((c.x - a.x) * s.z - (c.z - a.z) * s.x) / den, u = ((c.x - a.x) * r.z - (c.z - a.z) * r.x) / den;
            if (t < 0 || t > 1 || u < 0 || u > 1) return false;
            at = a + r * t; return true;
        }

        public static double Length(IList<P2> pts) { double l = 0; for (int i = 0; i + 1 < pts.Count; i++) l += P2.Dist(pts[i], pts[i + 1]); return l; }

        /// <summary>Douglas-Peucker: drop points closer than tol to the line between their neighbours.</summary>
        public static List<P2> Simplify(IList<P2> pts, double tol)
        {
            if (pts.Count < 3) return new List<P2>(pts);
            var keep = new bool[pts.Count]; keep[0] = keep[pts.Count - 1] = true;
            var stack = new Stack<(int, int)>(); stack.Push((0, pts.Count - 1));
            while (stack.Count > 0)
            {
                var (a, b) = stack.Pop(); double dmax = 0; int idx = -1;
                for (int i = a + 1; i < b; i++) { double d = SegDist(pts[i], pts[a], pts[b], out _); if (d > dmax) { dmax = d; idx = i; } }
                if (idx >= 0 && dmax > tol) { keep[idx] = true; stack.Push((a, idx)); stack.Push((idx, b)); }
            }
            var o = new List<P2>(); for (int i = 0; i < pts.Count; i++) if (keep[i]) o.Add(pts[i]);
            return o;
        }

        public static string Compass(P2 v)
        {
            if (v.Len < 1e-6) return "calm";
            double a = Math.Atan2(v.x, v.z) * 180 / Math.PI; if (a < 0) a += 360;   // 0 = +z (north), 90 = +x (east), like Query.Environment
            string[] n = { "north", "north-east", "east", "south-east", "south", "south-west", "west", "north-west" };
            return n[(int)Math.Round(a / 45) % 8];
        }
    }
}
