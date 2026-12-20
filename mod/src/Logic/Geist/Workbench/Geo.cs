using System;
using System.Collections.Generic;
using System.Linq;

namespace ClaudeCity.Geist.Workbench
{
    /// <summary>Plane geometry and shortest paths over a snapshot's road graph.</summary>
    public static class Geo
    {
        public static double Dist(double ax, double az, double bx, double bz) => Math.Sqrt((ax - bx) * (ax - bx) + (az - bz) * (az - bz));
        public static double Dist(Node a, Node b) => Dist(a.X, a.Z, b.X, b.Z);

        /// <summary>Distance from point p to segment ab.</summary>
        public static double PointSeg(double px, double pz, double ax, double az, double bx, double bz)
        {
            double dx = bx - ax, dz = bz - az, l2 = dx * dx + dz * dz;
            double t = l2 < 1e-9 ? 0 : Math.Max(0, Math.Min(1, ((px - ax) * dx + (pz - az) * dz) / l2));
            return Dist(px, pz, ax + t * dx, az + t * dz);
        }

        static double Cross(double ax, double az, double bx, double bz, double cx, double cz) => (bx - ax) * (cz - az) - (bz - az) * (cx - ax);
        public static bool Crosses(double ax, double az, double bx, double bz, double cx, double cz, double dx, double dz)
        {
            double d1 = Cross(cx, cz, dx, dz, ax, az), d2 = Cross(cx, cz, dx, dz, bx, bz), d3 = Cross(ax, az, bx, bz, cx, cz), d4 = Cross(ax, az, bx, bz, dx, dz);
            return d1 * d2 < 0 && d3 * d4 < 0;
        }

        /// <summary>Offline route check: a new road must not run through a building lot or cross an existing road
        /// between nodes (it may start and end on nodes). The game uses its own, stricter check.</summary>
        public static string RouteProblem(Snapshot s, IList<(double x, double z)> pts, double width)
        {
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                var (ax, az) = pts[i]; var (bx, bz) = pts[i + 1];
                foreach (var b in s.Buildings)
                    if (PointSeg(b.X, b.Z, ax, az, bx, bz) < Math.Max(b.W, b.D) / 2 + width / 2)
                        return $"{(b.Protected ? "protected " : "")}building {b.Name ?? b.Id} in the way";
                foreach (var sg in s.Segs)
                {
                    var na = s.N(sg.A); var nb = s.N(sg.B);
                    if (Crosses(ax, az, bx, bz, na.X, na.Z, nb.X, nb.Z) && sg.Cls >= 3) return $"crosses highway {sg.Id} at grade";
                }
            }
            return null;
        }

        /// <summary>Dijkstra by travel time from one node; 'skip' segments are treated as removed. One-way segments run A to B.</summary>
        public static Dictionary<string, (double t, string via)> Paths(Snapshot s, string from, ISet<string> skip = null, Func<Seg, double> cost = null)
        {
            cost = cost ?? (g => g.TravelTime);
            var adj = new Dictionary<string, List<(string to, Seg g)>>();
            foreach (var g in s.Segs)
            {
                if (skip != null && skip.Contains(g.Id)) continue;
                Add(adj, g.A, (g.B, g));
                if (!g.Oneway) Add(adj, g.B, (g.A, g));
            }
            var best = new Dictionary<string, (double t, string via)> { [from] = (0, null) };
            var open = new SortedSet<(double t, string n)> { (0, from) };
            while (open.Count > 0)
            {
                var (t, n) = open.Min; open.Remove(open.Min);
                if (t > best[n].t) continue;
                if (!adj.TryGetValue(n, out var nexts)) continue;
                foreach (var (to, g) in nexts)
                {
                    double nt = t + cost(g);
                    if (best.TryGetValue(to, out var cur) && cur.t <= nt) continue;
                    if (best.ContainsKey(to)) open.Remove((cur.t, to));
                    best[to] = (nt, g.Id); open.Add((nt, to));
                }
            }
            return best;
        }

        static void Add(Dictionary<string, List<(string, Seg)>> adj, string k, (string, Seg) v) { if (!adj.TryGetValue(k, out var l)) adj[k] = l = new List<(string, Seg)>(); l.Add(v); }

        /// <summary>Segment ids of the shortest path from 'from' to 'to' (null when unreachable).</summary>
        public static List<string> Path(Snapshot s, string from, string to, ISet<string> skip = null)
        {
            var p = Paths(s, from, skip);
            if (!p.ContainsKey(to)) return null;
            var segs = new List<string>(); var n = to;
            while (p[n].via != null) { var g = s.S(p[n].via); segs.Add(g.Id); n = g.A == n ? g.B : g.A; }
            segs.Reverse(); return segs;
        }

        public static double Time(Snapshot s, IEnumerable<string> segs) => segs.Sum(id => s.S(id)?.TravelTime ?? 0);

        /// <summary>Nodes of a route in driving order (route segments must be consecutive).</summary>
        public static List<string> NodesOf(Snapshot s, IList<string> segs)
        {
            var res = new List<string>();
            if (segs.Count == 0) return res;
            var first = s.S(segs[0]);
            string start = first.A;
            if (segs.Count > 1) { var sec = s.S(segs[1]); if (first.A == sec.A || first.A == sec.B) start = first.B; }
            res.Add(start); var cur = start;
            foreach (var id in segs) { var g = s.S(id); cur = g.A == cur ? g.B : g.A; res.Add(cur); }
            return res;
        }

        /// <summary>The node nearest to a point (optionally only among a set).</summary>
        public static Node Nearest(Snapshot s, double x, double z, Func<Node, bool> where = null) =>
            s.Nodes.Where(n => where == null || where(n)).OrderBy(n => Dist(n.X, n.Z, x, z)).FirstOrDefault();

        public static double Bearing(Node a, Node b) => Math.Atan2(b.Z - a.Z, b.X - a.X);
    }
}
