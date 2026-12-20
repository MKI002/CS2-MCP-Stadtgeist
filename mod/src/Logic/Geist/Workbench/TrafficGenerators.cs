using System;
using System.Collections.Generic;
using System.Linq;

namespace ClaudeCity.Geist.Workbench
{
    /// <summary>What every traffic generator needs about the hotspot: its segments, junctions and how many cars too many.</summary>
    public sealed class Hot
    {
        public HashSet<string> Segs, Nodes;
        public double Excess;   // vehicles per hour above what the hotspot carries (what a fix has to take away or add)
        public Hot(Snapshot s)
        {
            var p = s.Problem;
            Segs = new HashSet<string>(p.Segs.Where(id => s.S(id) != null));
            if (Segs.Count == 0)
                foreach (var g in s.Segs) { var (x, z) = s.Mid(g); if (Geo.Dist(x, z, p.X, p.Z) <= p.Radius && g.Capacity > 0 && g.Flow / g.Capacity > 0.9) Segs.Add(g.Id); }
            Nodes = new HashSet<string>(p.Nodes.Where(id => s.N(id) != null));
            if (Nodes.Count == 0)
                foreach (var id in Segs) { var g = s.S(id); foreach (var n in new[] { g.A, g.B }) if (s.Degree(n) >= 3) Nodes.Add(n); }
            // the same cars pass every segment of a corridor: the worst segment is the excess, not the sum
            Excess = Segs.Select(s.S).Select(g => Math.Max(0, g.Flow - g.Capacity)).DefaultIfEmpty(0).Max();
            if (p.DemandVph > 0) Excess = Math.Max(Excess, p.DemandVph - Segs.Select(s.S).Select(g => g.Capacity).DefaultIfEmpty(0).Max());
            if (Excess < 50) Excess = Math.Max(50, Segs.Select(s.S).Sum(g => g.Flow) * 0.15);   // jammed by junction delay, not volume
        }
        public double Relief(double vph) => Math.Max(0, Math.Min(1, vph / Excess));
        public bool Uses(Snapshot s, Route r) => r.Segs.Any(Segs.Contains) || Geo.NodesOf(s, r.Segs).Any(Nodes.Contains);
    }

    static class Roads
    {
        public static readonly Dictionary<string, string> Bigger = new Dictionary<string, string>
        {
            ["Gravel Road"] = "Small Road", ["Small Road"] = "Medium Road", ["Medium Road"] = "Large Road",
            ["Small Road Oneway"] = "Medium Road Oneway", ["Medium Road Oneway"] = "Large Road Oneway",
        };
        // ponytail: rough per-lane capacities and $/m; the game's real cost comes from the prefab when the lab dry-runs it
        public static double LaneCap(int cls) => cls >= 3 ? 1800 : cls == 2 ? 900 : cls == 1 ? 700 : 500;
        public static double CostPerM(int cls) => cls >= 3 ? 900 : cls == 2 ? 450 : cls == 1 ? 300 : 200;
        public static int ClsOf(string prefab) => prefab == null ? 0 : prefab.Contains("Highway") ? 3 : prefab.StartsWith("Large") ? 2 : prefab.StartsWith("Medium") ? 1 : 0;
        public static int LanesOf(string prefab) => prefab == null ? 2 : prefab.Contains("Highway") ? 4 : prefab.StartsWith("Large") ? 6 : prefab.StartsWith("Medium") ? 4 : 2;
        public static object P(Node n) => new { x = Math.Round(n.X), z = Math.Round(n.Z) };
        public static object P(double x, double z) => new { x = Math.Round(x), z = Math.Round(z) };
        public static string Problem(Snapshot s, IList<(double, double)> pts, double w) => s.RouteProblem != null ? s.RouteProblem(pts, w) : Geo.RouteProblem(s, pts, w);
        /// <summary>Real prefab names (as GET /prefabs lists them) of the plants for a utility, best first.</summary>
        public static string[] Plants(string kind) => kind == "power" ? new[] { "WindTurbine01", "SmallCoalPowerPlant01", "CoalPowerPlant01", "GasPowerPlant01", "SolarPowerStation01" }
            : kind == "sewage" ? new[] { "SewageOutlet01" } : new[] { "WaterPumpingStation01", "GroundwaterPumpingStation01", "WaterTower01" };

        /// <summary>A planned road type that isn't unlocked yet falls back to the biggest unlocked one (the plan's
        /// upgradeTo takes it up later); null when not even a small road is unlocked.</summary>
        public static readonly string[] Ladder = { "Highway Oneway - 2 lanes", "Highway Twoway - 2 lanes", "Large Road", "Medium Road", "Small Road" };
        public static string Usable(Snapshot s, string prefab)
        {
            if (!s.IsLocked(prefab)) return prefab;
            int i = Array.IndexOf(Ladder, prefab); if (i < 0) i = prefab.Contains("Highway") ? 0 : prefab.StartsWith("Large") ? 2 : prefab.StartsWith("Medium") ? 3 : 4;
            return Ladder.Skip(i + 1).FirstOrDefault(x => !s.IsLocked(x));
        }

        public static Prereq Unlock(Snapshot s, string prefab) => new Prereq { Kind = "unlock", What = prefab, Met = !s.IsLocked(prefab), How = s.IsLocked(prefab) ? "unlock it in the development tree / reach its milestone" : null };
    }

    /// <summary>Rung 1-4 at the hotspot's busiest junctions: control, turn bans, roundabout, interchange, flyover for one
    /// dominant turn ("Entflechtung"), chosen from the turning flows like a player reading the traffic view.</summary>
    public sealed class JunctionGenerator : IGenerator
    {
        public string Name => "junction-redesign";
        public bool Handles(Problem p) => p.Kind == "traffic" || p.Kind == "junction";

        public IEnumerable<Candidate> Generate(Snapshot s)
        {
            var hot = new Hot(s);
            var nodes = hot.Nodes.Select(s.N).Where(n => s.Degree(n.Id) >= 3)
                .OrderByDescending(n => Inflow(s, n)).Take(3).ToList();
            foreach (var n in nodes)
                foreach (var c in ForNode(s, hot, n)) { c.MeasureX = n.X; c.MeasureZ = n.Z; c.MeasureRadius = 250; c.Touches.Add(n.Id); yield return c; }
        }

        static double Inflow(Snapshot s, Node n)
        {
            var mv = s.Movements.Where(m => m.Node == n.Id).ToList();
            return mv.Count > 0 ? mv.Sum(m => m.Vph) : s.At(n.Id).Sum(g => g.Flow) / 2;
        }

        static IEnumerable<Candidate> ForNode(Snapshot s, Hot hot, Node n)
        {
            var legs = s.At(n.Id).ToList();
            var mv = s.Movements.Where(m => m.Node == n.Id).ToList();
            double V = Inflow(s, n);
            bool legsKnown = mv.Count > 0 && mv.All(m => m.From != null);   // live turn counts have no legs: volume only
            var armIn = legs.Select(g => legsKnown ? mv.Where(m => m.From == g.Id).Sum(m => m.Vph) : g.Flow / 2).OrderByDescending(v => v).ToList();
            double balance = armIn.Count >= 2 && armIn[0] > 0 ? armIn.Skip(1).Sum() / (armIn[0] * (armIn.Count - 1)) : 1;
            double left = mv.Where(m => m.Turn == "L").Sum(m => m.Vph);
            int topCls = legs.Max(g => g.Cls), highways = legs.Count(g => g.Cls >= 3);
            string where = $"junction {n.Id} ({n.X:0},{n.Z:0})";

            // 1. the control a good player would pick for these volumes
            string want = V < 500 ? "none" : V < 900 && balance > 0.6 ? "All-way Stop" : "Traffic Lights";
            if (highways == 0 && want != Norm(n.Control))
            {
                var c = new Candidate { Rung = Rung.Settings, Title = $"set {want} at {where}", Detail = $"{V:0} veh/h, arm balance {balance:0.00}, now {n.Control}" };
                c.Effect = new Effect { Relief = 0.2, Confidence = 0.45, Reasoning = $"{V:0} veh/h with arm balance {balance:0.00} fits {want} better than {n.Control}; controls only help with junction delay, not volume" };
                if (want == "none") c.Steps.Add(new Step("/build/traffic-control", new { control = n.Control, node = n.Id, remove = true }));
                else c.Steps.Add(new Step("/build/traffic-control", new { control = want, node = n.Id }));
                c.Undo.Add(n.Control == "none" ? new Step("/build/traffic-control", new { control = want, node = n.Id, remove = true }) : new Step("/build/traffic-control", new { control = n.Control, node = n.Id }));
                yield return c;
            }

            // 1. turn bans: a heavy left turn that has a detour around the block
            foreach (var m in mv.Where(m => m.From != null && m.Turn == "L" && m.Vph >= 0.2 * V && m.Vph >= 150).OrderByDescending(m => m.Vph).Take(2))
            {
                var from = s.S(m.From); var to = s.S(m.To);
                if (from == null || to == null) continue;
                string fFar = from.A == n.Id ? from.B : from.A, tFar = to.A == n.Id ? to.B : to.A;
                var skip = new HashSet<string>(legs.Select(g => g.Id));
                var detour = Geo.Path(s, fFar, tFar, skip);
                var c = new Candidate { Rung = Rung.Settings, Title = $"forbid left turn {m.From}->{m.To} at {where}" };
                double direct = from.TravelTime + to.TravelTime, alt = detour == null ? double.MaxValue : Geo.Time(s, detour);
                if (detour == null) { c.Feasible = false; c.WhyNot = "no way around the block for the banned turn"; }
                else if (alt > 4 * direct + 60) { c.Feasible = false; c.WhyNot = $"the detour takes {alt:0} s instead of {direct:0} s"; }
                c.Effect = new Effect { Relief = hot.Relief(m.Vph * 0.6), Confidence = 0.4, Reasoning = $"{m.Vph:0} veh/h turn left across the opposing flow ({m.Vph / Math.Max(1, V):P0} of the junction); banning it sends them around the block ({(detour == null ? "none" : $"{alt:0} s vs {direct:0} s")}) and frees the conflict" };
                c.Steps.Add(new Step("/build/traffic-control", new { control = "Forbid Left Turn", node = n.Id, segment = m.From }));
                c.Undo.Add(new Step("/build/traffic-control", new { control = "Forbid Left Turn", node = n.Id, segment = m.From, remove = true }));
                yield return c;
            }

            // 2. roundabout: balanced, at-grade, mid volume, 3-5 arms
            if (highways == 0 && legs.Count >= 3 && legs.Count <= 5 && V >= 500 && n.Control != "Roundabout")
            {
                string size = V < 1200 ? "small" : V < 2200 ? "medium" : "large";
                var c = new Candidate { Rung = Rung.SmallBuild, Title = $"{size} roundabout at {where}", Cost = size == "small" ? 15000 : size == "medium" ? 30000 : 50000 };
                double fit = balance >= 0.35 && V <= 3000 ? 0.55 : 0.2;
                c.Effect = new Effect { Relief = fit, Confidence = balance >= 0.6 ? 0.7 : balance >= 0.35 ? 0.55 : 0.3, Reasoning = $"{legs.Count} arms, {V:0} veh/h, arm balance {balance:0.00}: " + (fit > 0.3 ? "balanced flows keep moving through a roundabout instead of waiting for a phase" : "one road dominates, so a roundabout would starve the minor arms") };
                if (size != "small") c.Prereqs.Add(Roads.Unlock(s, "RoundaboutsNode"));   // medium and up need this dev-tree node
                var clear = s.Buildings.Where(b => Geo.Dist(b.X, b.Z, n.X, n.Z) < (size == "small" ? 18 : size == "medium" ? 26 : 34) + Math.Max(b.W, b.D) / 2).ToList();
                Affect(c, clear);
                c.Steps.Add(new Step("/build/roundabout/vanilla", new { node = n.Id, size }));
                c.Undo.Add(new Step("/build/roundabout/remove", new { node = n.Id, control = n.Control == "none" ? "No Lights" : n.Control }));
                c.Reversible = clear.Count > 0 ? Reversibility.Load : Reversibility.Full;
                yield return c;
            }

            // 4. interchange: a highway crossing at grade, or two arterials beyond what any at-grade junction carries
            if (highways >= 1 && legs.Any(g => g.Cls < 3) || topCls >= 2 && V > 3000)
            {
                string type = highways >= 2 && legs.Count(g => g.Cls >= 3) == legs.Count ? "cloverleaf" : "diamond";
                var c = new Candidate { Rung = Rung.Rebuild, Title = $"{type} interchange at {where}", Cost = type == "cloverleaf" ? 900000 : 450000, Reversible = Reversibility.Load };
                c.Effect = new Effect { Relief = 0.75, Confidence = 0.55, Reasoning = $"{V:0} veh/h" + (highways > 0 ? " where a highway meets local roads at grade; separating the levels removes every crossing conflict" : " is more than an at-grade junction carries (~3000 veh/h); a grade-separated interchange lets the through road flow freely") };
                Affect(c, s.Buildings.Where(b => Geo.Dist(b.X, b.Z, n.X, n.Z) < (type == "cloverleaf" ? 160 : 110)));
                c.Prereqs.Add(Roads.Unlock(s, "Highway Oneway - 1 lane"));
                c.Steps.Add(new Step("/build/interchange", new { type, at = Roads.P(n) }));
                c.Detail = "the lab's dry run reports every conflict (land, water, buildings, clearance)";
                yield return c;
            }

            // 4. flyover for one dominant turn
            var dom = mv.Where(m => m.From != null && (m.Turn == "L" || m.Turn == "R") && m.Vph >= 0.35 * V && m.Vph >= 500).OrderByDescending(m => m.Vph).FirstOrDefault();
            if (dom != null)
            {
                var from = s.S(dom.From); var to = s.S(dom.To);
                var a = s.N(from.A == n.Id ? from.B : from.A); var b = s.N(to.A == n.Id ? to.B : to.A);
                var pts = new List<(double, double)> { (a.X, a.Z), (b.X, b.Z) };
                string prefab = from.Cls >= 3 ? "Highway Oneway - 1 lane" : "Medium Road Oneway";
                var c = new Candidate { Rung = Rung.Rebuild, Title = $"flyover for the {dom.Turn} turn {dom.From}->{dom.To} at {where}", Cost = Geo.Dist(a, b) * Roads.CostPerM(2) * 2, Reversible = Reversibility.Full };
                var why = Roads.Problem(s, pts, 12);
                if (why != null) { c.Feasible = false; c.WhyNot = why; }
                c.Effect = new Effect { Relief = hot.Relief(dom.Vph * 0.85), Confidence = 0.5, Reasoning = $"{dom.Vph:0} veh/h ({dom.Vph / V:P0} of the junction) make the same turn; a separate elevated ramp takes them out of the junction entirely" };
                c.Prereqs.Add(Roads.Unlock(s, prefab));
                c.Steps.Add(new Step("/build/net", new { prefab, points = new[] { Roads.P(a), Roads.P(b) }, elevation = 10 }));
                yield return c;
            }
        }

        static string Norm(string c) => c == null || c == "No Lights" ? "none" : c;

        public static void Affect(Candidate c, IEnumerable<Building> bs)
        {
            foreach (var b in bs)
            {
                if (b.Protected) c.Protected.Add(b.Name ?? b.Id); else c.Buildings.Add(b.Id);
                c.HomesLost += b.Homes; c.JobsLost += b.Jobs;
            }
        }
    }

    /// <summary>Rung 3: the missing link where the through traffic comes from. Groups the routes crossing the hotspot by
    /// where they start and end, and connects their last node before the hotspot to their first node after it.</summary>
    public sealed class SourceDiversionGenerator : IGenerator
    {
        public string Name => "source-link";
        public bool Handles(Problem p) => p.Kind == "traffic" || p.Kind == "junction";

        public IEnumerable<Candidate> Generate(Snapshot s)
        {
            var hot = new Hot(s); var p = s.Problem;
            var through = s.Routes.Where(r => hot.Uses(s, r)).ToList();
            if (through.Count == 0) yield break;
            double R = Math.Max(150, p.Radius);
            var seen = new HashSet<string>();
            var bundles = through.GroupBy(r => (r.FromArea ?? Cell(r.FromX, r.FromZ)) + ">" + (r.ToArea ?? Cell(r.ToX, r.ToZ)))
                .Select(g => (key: g.Key, routes: g.ToList(), vph: g.Sum(r => r.Vph))).OrderByDescending(b => b.vph).Take(4);
            foreach (var bd in bundles)
            {
                var r = bd.routes.OrderByDescending(x => x.Vph).First();
                var nodes = Geo.NodesOf(s, r.Segs);
                int enter = nodes.FindIndex(id => Near(s, id, p, R)); int leave = nodes.FindLastIndex(id => Near(s, id, p, R));
                if (enter <= 0 || leave < 0 || leave >= nodes.Count - 1) continue;   // starts or ends inside: not through traffic
                // the farthest-upstream / -downstream pair whose straight link misses the hotspot and is short enough
                (Node u, Node v, double gain)? best = null; string lastWhy = null;
                for (int i = enter - 1; i >= 0; i--)
                    for (int j = leave + 1; j < nodes.Count; j++)
                    {
                        var u = s.N(nodes[i]); var v = s.N(nodes[j]);
                        double len = Geo.Dist(u, v);
                        if (len > 2500 || len < 60 || Geo.PointSeg(p.X, p.Z, u.X, u.Z, v.X, v.Z) < R * 0.8) continue;
                        if (s.Segs.Any(g => (g.A == u.Id && g.B == v.Id) || (g.B == u.Id && g.A == v.Id))) continue;
                        double oldT = Geo.Time(s, r.Segs.Skip(i).Take(j - i)), newT = len / 13.9 * 1.1;
                        var why = Roads.Problem(s, new List<(double, double)> { (u.X, u.Z), (v.X, v.Z) }, 16);
                        if (why != null) { lastWhy = why; continue; }
                        if (newT < oldT && (best == null || oldT - newT > best.Value.gain)) best = (u, v, oldT - newT);
                    }
                if (best == null)
                {
                    if (lastWhy != null) yield return new Candidate { Rung = Rung.NetworkAdd, Title = $"new link for {bd.key} traffic", Feasible = false, WhyNot = "every straight link around the hotspot is blocked: " + lastWhy, MeasureX = p.X, MeasureZ = p.Z, MeasureRadius = R * 2 };
                    continue;
                }
                var (bu, bv, gain) = best.Value;
                if (!seen.Add(bu.Id + bv.Id)) continue;
                // a trip takes the link when "its way to u + link + its way from v" beats its current route and skips the hotspot
                double linkT = Geo.Dist(bu, bv) * 1.1 / 13.9, moved = 0;
                foreach (var x in through)
                {
                    var ns = Geo.NodesOf(s, x.Segs); int iu = ns.IndexOf(bu.Id), iv = ns.IndexOf(bv.Id);
                    if (iu < 0 || iv <= iu) continue;
                    var skipped = x.Segs.Skip(iu).Take(iv - iu).ToList();
                    if (linkT < Geo.Time(s, skipped) && skipped.Any(hot.Segs.Contains)) moved += x.Vph;
                }
                double L = Geo.Dist(bu, bv);
                string prefab = bd.vph > 1200 ? "Large Road" : bd.vph > 600 ? "Medium Road" : "Small Road";
                var c = new Candidate
                {
                    Rung = Rung.NetworkAdd, Title = $"{prefab} link ({bu.X:0},{bu.Z:0})->({bv.X:0},{bv.Z:0}) for {bd.key} through traffic",
                    Cost = L * Roads.CostPerM(Roads.ClsOf(prefab)), Reversible = Reversibility.Full,
                    MeasureX = p.X, MeasureZ = p.Z, MeasureRadius = Math.Max(R * 2, L / 2), Touches = { bu.Id, bv.Id },
                };
                c.Effect = new Effect { Relief = hot.Relief(moved), Confidence = s.Routes.Count > 0 ? 0.55 : 0.3, Reasoning = $"{bd.vph:0} veh/h go {bd.key} straight through the hotspot; a {L:0} m link from where they come from saves them ~{gain:0} s, so ~{moved:0} veh/h would leave the hotspot (cause upstream, not at the symptom)" };
                c.Prereqs.Add(Roads.Unlock(s, prefab));
                c.Steps.Add(new Step("/build/net", new { prefab, points = new[] { Roads.P(bu), Roads.P(bv) }, mode = "straight" }));
                c.Reversible = Reversibility.Load;   // ponytail: no undo step (the new entity id is unknown before it exists); the lab restores the safety save
                yield return c;
            }
        }

        static bool Near(Snapshot s, string id, Problem p, double R) { var n = s.N(id); return Geo.Dist(n.X, n.Z, p.X, p.Z) <= R; }
        static string Cell(double x, double z) => $"[{Math.Floor(x / 500) * 500:0},{Math.Floor(z / 500) * 500:0}]";
    }

    /// <summary>Rung 4: road hierarchy. A corridor over capacity becomes the next bigger type; a local street used as
    /// a rat run gets downgraded to one-way so through traffic returns to the arterial that should carry it.</summary>
    public sealed class HierarchyGenerator : IGenerator
    {
        public string Name => "hierarchy";
        public bool Handles(Problem p) => p.Kind == "traffic" || p.Kind == "junction";

        public IEnumerable<Candidate> Generate(Snapshot s)
        {
            var hot = new Hot(s); var p = s.Problem;
            // upgrade the overloaded corridor
            var up = hot.Segs.Select(s.S).Where(g => g.Prefab != null && Roads.Bigger.ContainsKey(g.Prefab) && g.Flow > g.Capacity * 0.9).ToList();
            if (up.Count > 0)
            {
                var c = new Candidate { Rung = Rung.Rebuild, Title = $"upgrade {up.Count} corridor segment(s) to the next road class", MeasureX = p.X, MeasureZ = p.Z, MeasureRadius = p.Radius * 1.5, Reversible = Reversibility.Load };
                double added = double.MaxValue;   // the corridor grows by its narrowest upgraded segment
                foreach (var g in up)
                {
                    var to = Roads.Bigger[g.Prefab]; added = Math.Min(added, (Roads.LanesOf(to) - g.Lanes) * Roads.LaneCap(Roads.ClsOf(to)) / 2);
                    c.Cost += g.Length * Roads.CostPerM(Roads.ClsOf(to)); c.Touches.Add(g.A); c.Touches.Add(g.B);
                    var (x, z) = s.Mid(g);
                    c.Steps.Add(new Step("/build/net/replace-checked", new { items = new[] { new { x = Math.Round(x), z = Math.Round(z), prefab = to } }, avoidBuildings = true }));
                    c.Undo.Add(new Step("/build/net/replace-checked", new { items = new[] { new { x = Math.Round(x), z = Math.Round(z), prefab = g.Prefab } } }));
                    if (s.IsLocked(to)) c.Prereqs.Add(Roads.Unlock(s, to));
                }
                var stuck = hot.Segs.Select(s.S).Where(g => g.Flow > g.Capacity && !up.Contains(g)).ToList();
                if (stuck.Count > 0) { added = 0; c.Detail = $"{stuck.Count} overloaded segment(s) have no bigger type and stay the bottleneck; "; }
                c.Detail += string.Join(", ", up.GroupBy(g => g.Prefab + " -> " + Roads.Bigger[g.Prefab]).Select(gr => $"{gr.Count()} x {gr.Key}"));
                c.Effect = new Effect { Relief = hot.Relief(added), Confidence = 0.4, Reasoning = $"the corridor carries {up.Average(g => g.Flow):0} veh/h on {up.Average(g => g.Capacity):0} capacity; a bigger class adds ~{added:0} veh/h (growables the wider road would hit are skipped, so it may stay partial)" };
                c.HomesLost = up.Sum(g => g.Homes) / 4;   // ponytail: a wider road takes about a quarter of the lots along it
                yield return c;
            }
            // rat runs: local streets with homes carrying mostly through traffic towards the hotspot
            foreach (var g in s.Segs.Where(g => g.Cls == 0 && g.Homes > 0 && g.Flow >= 250 && !hot.Segs.Contains(g.Id)))
            {
                var (x, z) = s.Mid(g);
                if (Geo.Dist(x, z, p.X, p.Z) > p.Radius * 3) continue;
                var users = s.Routes.Where(r => r.Segs.Contains(g.Id)).ToList();
                double thr = users.Where(r => hot.Uses(s, r)).Sum(r => r.Vph), all = users.Sum(r => r.Vph);
                if (users.Count > 0 && thr < 0.5 * all) continue;
                var c = new Candidate { Rung = Rung.Rebuild, Title = $"downgrade rat run {g.Id} ({g.Prefab}) to one-way", MeasureX = x, MeasureZ = z, MeasureRadius = p.Radius * 2, Cost = g.Length * 50, Reversible = Reversibility.Full };
                var a = s.N(g.A); var b = s.N(g.B);
                // keep the direction leaving the hotspot, so cars can't use it to cut in
                var away = Geo.Dist(a.X, a.Z, p.X, p.Z) < Geo.Dist(b.X, b.Z, p.X, p.Z) ? b : a;
                // replace-checked by position (ids change when the lab loads a safety save); flow points away from the hotspot
                var from = away == a ? b : a;
                c.Steps.Add(new Step("/build/net/replace-checked", new { items = new[] { new { x = Math.Round(x), z = Math.Round(z), prefab = g.Prefab.Contains("Oneway") ? g.Prefab : g.Prefab + " Oneway", flow = new { x = Math.Round(away.X - from.X), z = Math.Round(away.Z - from.Z) } } } }));
                c.Undo.Add(new Step("/build/net/replace-checked", new { items = new[] { new { x = Math.Round(x), z = Math.Round(z), prefab = g.Prefab } } }));
                c.Effect = new Effect { Relief = hot.Relief(Math.Max(thr, g.Flow * 0.5) * 0.5), Confidence = users.Count > 0 ? 0.4 : 0.25, Reasoning = $"{g.Flow:0} veh/h through a street with {g.Homes} homes, {(users.Count > 0 ? $"{thr / Math.Max(1, all):P0}" : "most likely mostly")} heading into the hotspot; one-way away from it ends the shortcut that feeds the jam and gives the street back to residents" };
                yield return c;
            }
        }
    }

    /// <summary>Rung 5: removal / Braess. A short local link that pulls traffic into the hotspot (a shortcut feeding the
    /// jammed junction) can make the whole network faster when it's gone - if nothing gets cut off.</summary>
    public sealed class RemovalGenerator : IGenerator
    {
        public string Name => "removal";
        public bool Handles(Problem p) => p.Kind == "traffic" || p.Kind == "junction";

        public IEnumerable<Candidate> Generate(Snapshot s)
        {
            var hot = new Hot(s); var p = s.Problem;
            int comps = Components(s, null);
            // a hotspot segment only as an arm of a 4+-way junction (closing it turns the crossing into a T)
            bool Arm(Seg g) => p.Kind == "junction" && hot.Nodes.Any(n => (g.A == n || g.B == n) && s.Degree(n) >= 4);
            var cands = s.Segs.Where(g => g.Cls <= 1 && (g.Length <= 450 || Arm(g)) && (!hot.Segs.Contains(g.Id) || Arm(g)) && !g.Bridge
                    && (hot.Nodes.Contains(g.A) || hot.Nodes.Contains(g.B) || Geo.Dist(s.Mid(g).x, s.Mid(g).z, p.X, p.Z) <= p.Radius * 1.5))
                .OrderByDescending(g => g.Flow).Take(8).ToList();
            foreach (var g in cands)
            {
                var (x, z) = s.Mid(g);
                var c = new Candidate { Rung = Rung.Removal, Title = $"remove link {g.Id} ({g.Prefab}, {g.Length:0} m)", MeasureX = p.X, MeasureZ = p.Z, MeasureRadius = p.Radius * 2, Cost = g.Length * 20, Reversible = Reversibility.Full, Touches = { g.A, g.B } };
                var skip = new HashSet<string> { g.Id };
                if (Components(s, skip) > comps) { c.Feasible = false; c.WhyNot = "removing it would cut part of the network off"; }
                if (g.Homes + g.Jobs > 0) { c.HomesLost = g.Homes; c.JobsLost = g.Jobs; c.Detail = $"{g.Homes} homes / {g.Jobs} jobs along it would lose their road"; }
                double moved, worse = 0;
                var users = s.Routes.Where(r => r.Segs.Contains(g.Id)).ToList();
                if (users.Count > 0)
                {
                    moved = 0;
                    foreach (var r in users)
                    {
                        var ns = Geo.NodesOf(s, r.Segs);
                        var path = Geo.Path(s, ns[0], ns[ns.Count - 1], skip);
                        if (path == null) { worse = double.MaxValue; break; }
                        double before = Geo.Time(s, r.Segs), after = Geo.Time(s, path);
                        worse = Math.Max(worse, after / Math.Max(1, before));
                        if (hot.Uses(s, r) && !path.Any(hot.Segs.Contains)) moved += r.Vph;
                        else if (hot.Uses(s, r)) moved += r.Vph * 0.3;   // still passes, but no longer turns in from the side
                    }
                    c.Effect = new Effect { Relief = hot.Relief(moved), Confidence = 0.4, Reasoning = $"{users.Sum(r => r.Vph):0} veh/h use this shortcut, {moved:0} veh/h of them end up in the hotspot; without it they take routes that avoid the jammed junction (worst detour x{(worse == double.MaxValue ? 0 : worse):0.0})" };
                    if (worse > 1.6) { c.Feasible = false; c.WhyNot = worse == double.MaxValue ? "some trips would have no way left" : $"trips through it would take {worse:0.0}x as long"; }
                }
                else
                {
                    bool feeds = hot.Nodes.Contains(g.A) || hot.Nodes.Contains(g.B);
                    c.Effect = new Effect { Relief = hot.Relief(feeds ? g.Flow * 0.4 : g.Flow * 0.15), Confidence = 0.25, Reasoning = $"{g.Flow:0} veh/h on a short link {(feeds ? "that turns straight into the jammed junction" : "near the hotspot")}; without route data the gain is a guess (Braess: fewer conflicting turns can beat more capacity), so the lab must measure it" };
                }
                var a = s.N(g.A); var b = s.N(g.B);
                c.Steps.Add(new Step("/build/bulldoze", new { targets = new[] { g.Id } }));
                c.Undo.Add(new Step("/build/net", new { prefab = g.Prefab, points = new[] { Roads.P(a), Roads.P(b) } }));
                yield return c;
            }
        }

        /// <summary>Connected components among nodes that have any segment (isolated leftovers of a removal count).</summary>
        static int Components(Snapshot s, ISet<string> skip)
        {
            var adj = new Dictionary<string, List<string>>();
            foreach (var g in s.Segs) { if (!adj.ContainsKey(g.A)) adj[g.A] = new List<string>(); if (!adj.ContainsKey(g.B)) adj[g.B] = new List<string>(); if (skip != null && skip.Contains(g.Id)) continue; adj[g.A].Add(g.B); adj[g.B].Add(g.A); }
            var seen = new HashSet<string>(); int n = 0;
            foreach (var k in adj.Keys)
            {
                if (!seen.Add(k)) continue; n++;
                var st = new Stack<string>(); st.Push(k);
                while (st.Count > 0) foreach (var o in adj[st.Pop()]) if (seen.Add(o)) st.Push(o);
            }
            return n;
        }
    }

    /// <summary>Rung 1 with the Traffic mod (krzychu124): lane connections that give a dominant turn its own lanes, and
    /// priority signs for a main road. Only offered as available when the adapter's capability is there.</summary>
    public sealed class TrafficModGenerator : IGenerator
    {
        public string Name => "traffic-adapter";
        public bool Handles(Problem p) => p.Kind == "traffic" || p.Kind == "junction";

        public IEnumerable<Candidate> Generate(Snapshot s)
        {
            var hot = new Hot(s);
            bool lanes = s.Capabilities.Contains("traffic.laneConnections"), prio = s.Capabilities.Contains("traffic.priorities");
            foreach (var n in hot.Nodes.Select(s.N).Where(n => s.Degree(n.Id) >= 3).Take(3))
            {
                var mv = s.Movements.Where(m => m.Node == n.Id).ToList(); double V = mv.Sum(m => m.Vph);
                var dom = mv.Where(m => m.From != null && m.Turn != "S" && m.Vph >= 0.3 * V && m.Vph >= 200).OrderByDescending(m => m.Vph).FirstOrDefault();
                if (dom != null)
                {
                    var c = new Candidate { Rung = Rung.Settings, Title = $"lane connections for the {dom.Turn} turn {dom.From}->{dom.To} at junction {n.Id}", MeasureX = n.X, MeasureZ = n.Z, MeasureRadius = 250, Touches = { n.Id } };
                    c.Prereqs.Add(new Prereq { Kind = "capability", What = "traffic.laneConnections", Met = lanes, How = lanes ? null : "Traffic mod adapter not available" });
                    c.Effect = new Effect { Relief = hot.Relief(dom.Vph * 0.35), Confidence = 0.4, Reasoning = $"{dom.Vph:0} veh/h ({dom.Vph / Math.Max(1, V):P0}) make this turn; giving it two lanes and keeping straight traffic out of them stops the turn queue blocking the through lanes" };
                    c.Steps.Add(new Step("/geist/adapters/traffic/lane-connections", new { node = n.Id, from = dom.From, to = dom.To, lanes = 2 }));
                    c.Undo.Add(new Step("/geist/adapters/traffic/lane-connections", new { node = n.Id, reset = true }));
                    yield return c;
                }
                var legs = s.At(n.Id).OrderByDescending(g => g.Flow).ToList();
                if (legs.Count >= 3 && legs[1].Flow > 0 && legs[2].Flow < 0.35 * legs[1].Flow && n.Control != "Traffic Lights")
                {
                    var c = new Candidate { Rung = Rung.Settings, Title = $"priority for the main road through junction {n.Id}", MeasureX = n.X, MeasureZ = n.Z, MeasureRadius = 250, Touches = { n.Id } };
                    c.Prereqs.Add(new Prereq { Kind = "capability", What = "traffic.priorities", Met = prio, How = prio ? null : "Traffic mod adapter not available" });
                    c.Effect = new Effect { Relief = 0.15, Confidence = 0.35, Reasoning = $"the two main legs carry {legs[0].Flow:0}/{legs[1].Flow:0} veh/h, the side legs at most {legs[2].Flow:0}; priority signs keep the main flow from stopping for them" };
                    c.Steps.Add(new Step("/geist/adapters/traffic/priority", new { node = n.Id, main = new[] { legs[0].Id, legs[1].Id } }));
                    c.Undo.Add(new Step("/geist/adapters/traffic/priority", new { node = n.Id, reset = true }));
                    yield return c;
                }
            }
        }
    }
}
