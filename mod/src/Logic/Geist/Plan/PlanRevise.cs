using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Geist.Contracts;

namespace ClaudeCity.Geist.Plan
{
    /// <summary>Milestone revisions of the master plan: when, and how a new plan inherits what is built.</summary>
    public static class PlanRevise
    {
        /// <summary>Why the plan should be revised now, or null: population doubled since the last revision, a phase was reached, or the goal changed.</summary>
        public static string Due(MasterPlan p, int population, Goal goal)
        {
            if (p == null) return "no plan yet";
            if (goal != null && (Pop(goal) != Pop(p.goal) || Reserve(goal) != Reserve(p.goal))) return "goal changed";
            int last = p.revisions.LastOrDefault()?.population ?? p.basis?.population ?? 0;
            int baseline = Math.Max(last, 1000);
            if (population >= 2 * baseline) return $"population doubled ({last:N0} -> {population:N0})";
            var reached = p.phases.FirstOrDefault(ph => ph.population > last && ph.population <= population);
            if (reached != null) return $"phase {reached.id} reached ({reached.population:N0} residents)";
            return null;
        }

        /// <summary>Target and reserve with the planner's defaults, so a goal file without reserveFor equals a plan that used the default.</summary>
        public static int Pop(Goal g) => g?.population ?? 10000;
        public static int Reserve(Goal g) => Math.Max(g?.reserveFor ?? 250000, Pop(g));

        /// <summary>
        /// Share of a corridor's line that is built: within 15 m of an existing net of its kind (local roads for main roads, the
        /// highway / rail lines for those). Uses the real lines, not the 128 m raster: a road beside the corridor does not count.
        /// </summary>
        public static double BuiltShare(MapInput m, Corridor c)
        {
            string kind = c.kind == "highway" ? "highway" : c.kind == "rail" ? "rail" : "road";
            var nets = m.nets.Where(n => n.kind == kind && n.points.Count >= 2).ToList();
            if (nets.Count == 0) return 0;
            int n = 0, hit = 0;
            for (int i = 0; i + 1 < c.points.Count; i++)
                for (int k = 0; k <= 10; k++)
                {
                    var p = P2.Of(c.points[i]) + (P2.Of(c.points[i + 1]) - P2.Of(c.points[i])) * (k / 10.0); n++;
                    if (nets.Any(x => Geo.PolyDist(p, x.points, out _) < 15)) hit++;
                }
            return n == 0 ? 0 : (double)hit / n;
        }

        /// <summary>
        /// The new plan keeps every corridor of the old one that is built (builtShare >= 0.5) or existed before (P0), with its id;
        /// new corridors that match an old one (same kind, ends within 150 m) take its id. Differences go into the revision entry.
        /// </summary>
        public static MasterPlan Merge(MasterPlan prev, MasterPlan next, Func<Corridor, double> builtShare, int population, string trigger)
        {
            if (prev == null) return next;
            var kept = prev.corridors.Where(c => c.phase == "P0" || builtShare(c) >= 0.5).ToList();
            var idMap = new Dictionary<string, string>();
            var result = new List<Corridor>(kept);
            var taken = new HashSet<string>(kept.Select(k => k.id));
            var fresh = new List<Corridor>();
            foreach (var c in next.corridors)
            {
                var same = kept.FirstOrDefault(k => k.kind == c.kind && Covers(k, c));
                if (same != null) { idMap[c.id] = same.id; continue; }          // already built: the built one stays
                var match = prev.corridors.FirstOrDefault(k => k.kind == c.kind && !taken.Contains(k.id) && (Ends(k, c) < 150 || SameLine(k, c)));
                if (match != null) { taken.Add(match.id); idMap[c.id] = match.id; } else fresh.Add(c);
                result.Add(c);
            }
            foreach (var c in fresh)
            {
                string prefix = c.id.Substring(0, 1); int n = 1;
                while (taken.Contains(prefix + n) || prev.corridors.Any(k => k.id == prefix + n)) n++;
                taken.Add(prefix + n); idMap[c.id] = prefix + n;
            }
            foreach (var c in result.Where(c => !kept.Contains(c))) c.id = idMap[c.id];
            foreach (var s in next.sites) s.corridors = s.corridors.Select(x => idMap.TryGetValue(x, out var to) && to != null ? to : x).Distinct().ToList();
            foreach (var t in next.transit) if (t.corridor != null && idMap.TryGetValue(t.corridor, out var to) && to != null) t.corridor = to;
            next.corridors = result;

            var changes = new List<string>();
            var added = result.Where(c => prev.corridors.All(k => k.id != c.id)).Select(c => c.id).ToList();
            var removed = prev.corridors.Where(k => result.All(c => c.id != k.id)).Select(k => k.id).ToList();
            var moved = result.Where(c => !kept.Contains(c)).Select(c => (c, old: prev.corridors.FirstOrDefault(k => k.id == c.id))).Where(x => x.old != null && Ends(x.old, x.c) > 30).Select(x => x.c.id).ToList();
            if (kept.Count > 0) changes.Add($"kept as built: {string.Join(", ", kept.Select(c => c.id))}");
            if (added.Count > 0) changes.Add($"new corridors: {string.Join(", ", added)}");
            if (moved.Count > 0) changes.Add($"moved (not built yet): {string.Join(", ", moved)}");
            if (removed.Count > 0) changes.Add($"dropped (not built): {string.Join(", ", removed)}");
            var dNew = next.districts.Select(d => d.name).Except(prev.districts.Select(d => d.name)).ToList();
            var dGone = prev.districts.Select(d => d.name).Except(next.districts.Select(d => d.name)).ToList();
            if (dNew.Count > 0) changes.Add($"new districts: {string.Join(", ", dNew)}");
            if (dGone.Count > 0) changes.Add($"districts merged away: {string.Join(", ", dGone)}");
            foreach (var ph in next.phases)
            {
                var old = prev.phases.FirstOrDefault(x => x.id == ph.id);
                if (old?.radius != null && ph.radius != null && Math.Abs(old.radius.Value - ph.radius.Value) > 150) changes.Add($"{ph.id} radius {old.radius:0} -> {ph.radius:0} m");
            }
            if (changes.Count == 0) changes.Add("no change to the layout");
            next.revision = prev.revision + 1;
            next.revisions = new List<PlanRevision>(prev.revisions) { new PlanRevision { revision = next.revision, population = population, trigger = trigger, changes = changes } };
            return next;
        }

        static double Ends(Corridor a, Corridor b)
        {
            var a0 = P2.Of(a.points[0]); var a1 = P2.Of(a.points[a.points.Count - 1]); var b0 = P2.Of(b.points[0]); var b1 = P2.Of(b.points[b.points.Count - 1]);
            return Math.Min(Math.Max(P2.Dist(a0, b0), P2.Dist(a1, b1)), Math.Max(P2.Dist(a0, b1), P2.Dist(a1, b0)));
        }

        /// <summary>Straight corridors on the same grid line (parallel, overlapping, < 30 m apart): the line grew or shrank.</summary>
        static bool SameLine(Corridor a, Corridor b)
        {
            if (a.points.Count != 2 || b.points.Count != 2) return false;
            var a0 = P2.Of(a.points[0]); var a1 = P2.Of(a.points[1]); var b0 = P2.Of(b.points[0]); var b1 = P2.Of(b.points[1]);
            if (Geo.Angle(a1 - a0, b1 - b0) > 3) return false;
            var mid = b0 + (b1 - b0) * 0.5;
            return Geo.SegDist(mid, a0, a1, out double t) < 30 && t > 0 && t < 1;
        }

        /// <summary>Most of b lies within a's kept-free width.</summary>
        static bool Covers(Corridor a, Corridor b)
        {
            var ap = a.points.Select(P2.Of).ToList(); var bp = b.points.Select(P2.Of).ToList();
            int n = 0, inside = 0;
            for (int i = 0; i + 1 < bp.Count; i++)
                for (int k = 0; k <= 10; k++) { n++; if (Geo.PolyDist(bp[i] + (bp[i + 1] - bp[i]) * (k / 10.0), ap, out _) < Math.Max(a.reserve, 60)) inside++; }
            return n > 0 && inside >= n * 0.7;
        }
    }
}
