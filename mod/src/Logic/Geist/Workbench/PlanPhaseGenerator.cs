using System;
using System.Collections.Generic;
using System.Linq;
using C = ClaudeCity.Geist.Contracts;

namespace ClaudeCity.Geist.Workbench
{
    /// <summary>
    /// Rung 3: the master plan's next phase, built in stages the treasury can carry (about 70 % of the money per stage).
    /// Stage 1 on an empty map: the entrance from the nearest road end, one main axis, a ~300 m grid, power / water /
    /// sewage at sensible spots, and the first homes. Later stages: more main roads, bigger grids, the other districts.
    /// Order on the map stays the playbook's: roads, grid, supply, zones. Growth is slow to measure: population and
    /// economy.balance; rollback by load. A loan is never implicit: it is its own rung-1 candidate.
    /// </summary>
    public sealed class PlanPhaseGenerator : IGenerator
    {
        public string Name => "plan-phase";
        public bool Handles(Problem p) => p.Kind == "growth";

        public const double MoneyShare = 0.7;
        static readonly HashSet<string> Urban = new HashSet<string> { "core", "residential-high", "residential-medium", "residential-low", "commercial", "office", "industry" };

        /// <summary>Zone types for a district role, best first, in the map's theme (EU / NA); the first unlocked one is zoned.</summary>
        public static string[] ZonesOf(string role, string theme = "EU") => (role switch
        {
            "residential-high" => new[] { "@ Residential High", "@ Residential Medium", "@ Residential Low" },
            "residential-medium" => new[] { "@ Residential Medium", "@ Residential Medium Row", "@ Residential Low" },
            "core" => new[] { "@ Residential Mixed", "@ Residential Medium", "@ Residential Low" },
            "residential-low" => new[] { "@ Residential Low" },
            "commercial" => new[] { "@ Commercial High", "@ Commercial Low" },
            "office" => new[] { "Office High", "Office Low", "@ Commercial Low" },
            "industry" => new[] { "Industrial Manufacturing" },
            _ => new string[0],
        }).Select(z => z.Replace("@", theme)).ToArray();
        public static string ZoneOf(Snapshot s, string role) => ZonesOf(role, s.Theme).FirstOrDefault(z => !s.IsLocked(z));

        /// <summary>The phase to build now: the first one whose corridors aren't all built, among phases the city hasn't outgrown.</summary>
        public static C.Phase Next(C.MasterPlan plan, int population, ISet<string> built) =>
            plan.phases.FirstOrDefault(ph => plan.corridors.Any(c => c.phase == ph.id && c.kind != "rail" && !built.Contains(c.id)) || population < ph.population && plan.districts.Any(d => d.phase == ph.id));

        // one piece of a stage: what it costs, where it goes in the playbook order, and its steps
        sealed class Item
        {
            public int Order; public bool Essential; public double Cost, Upkeep; public string Part;
            public List<Step> Steps = new List<Step>(); public List<Prereq> Prereqs = new List<Prereq>();
            public List<((double x, double z) a, (double x, double z) b)> Lines = new List<((double, double), (double, double))>();   // roads it builds
            public (double x, double z)? Spot;   // a plant: needs a road to it
            public double Dist;                  // a main road: how far it passes from the first district
            public bool FromExisting;            // an early plant: its road comes from a road that exists now
        }
        const int Shore = -1, Roads_ = 0, Grid = 1, Supply = 2, Zones = 3;   // shore plants first: if the bank fails, little is rolled back
        public static bool OnShore(string prefab) => prefab.StartsWith("SewageOutlet") || prefab.StartsWith("WaterPumpingStation");

        public IEnumerable<Candidate> Generate(Snapshot s)
        {
            var plan = s.Plan;
            if (plan == null || plan.phases.Count == 0)
            {
                yield return new Candidate { Rung = Rung.NetworkAdd, Generator = Name, Title = "build the next master-plan phase", Feasible = false, WhyNot = "no master plan yet: POST /geist/plan makes one from the goal and the map", Effect = new Effect { Reasoning = "nothing to build without a plan" } };
                yield break;
            }
            var ph = Next(plan, s.Population, s.PlanBuilt);
            if (ph == null)
            {
                yield return new Candidate { Rung = Rung.NetworkAdd, Generator = Name, Title = "build the next master-plan phase", Feasible = false, WhyNot = "every phase is built; a milestone revision (POST /geist/plan/revise) plans the next", Effect = new Effect { Reasoning = "plan complete" } };
                yield break;
            }
            var cen = plan.basis?.center ?? new C.GeoPoint((float)s.Problem.X, (float)s.Problem.Z);
            var dists = plan.districts.Where(d => d.phase == ph.id && Urban.Contains(d.role) && d.polygon.Count >= 3).OrderBy(d => d.role == "core" ? 0 : d.role.StartsWith("residential") ? 1 : 2).ToList();
            var first = dists.FirstOrDefault(d => d.role == "core" || d.role.StartsWith("residential")) ?? dists.FirstOrDefault();
            double tx = first != null ? first.polygon.Average(q => q.x) : cen.x, tz = first != null ? first.polygon.Average(q => q.z) : cen.z;
            // what is really on the map, not the plan's bookkeeping (a map's starter stub can count as a built corridor):
            // stage 1 is done when the first district has its first grid (~1400 m of local road in 250 m) and power,
            // water and sewage run
            double localLen = s.Segs.Where(g => g.Cls < 3 && Geo.Dist(s.Mid(g).x, s.Mid(g).z, tx, tz) < 250).Sum(g => g.Length);
            bool reached = localLen >= 800;
            bool stage1Done = reached && new[] { "power", "water", "sewage" }.All(s.Supplied.Contains);
            int stage = stage1Done ? 2 + (int)(localLen / 2000) : 1;   // ponytail: a stage label, ~2 km more local road per stage
            double cap = Math.Max(400, Math.Min(1200, Math.Sqrt(ph.population) * 6));   // ponytail: 10 000 residents ~ 600 m of grid
            var items = new List<Item>();

            // ---- the entrance: from the nearest existing road end to the first district (essential on an empty map)
            var acc0 = s.OutsideAccess.OrderBy(n => Geo.Dist(n.X, n.Z, tx, tz)).FirstOrDefault();
            if (!reached && acc0 != null && Geo.Dist(acc0.X, acc0.Z, tx, tz) > 60)   // a stub ending at the district needs no entrance
            {
                var acc = acc0;
                string prefab = Roads.Usable(s, "Medium Road") ?? "Small Road";
                double len = Geo.Dist(acc.X, acc.Z, tx, tz);
                var it = new Item { Order = Roads_, Essential = true, Cost = len * Roads.CostPerM(Roads.ClsOf(prefab)), Part = $"entrance from the road end at ({acc.X:0},{acc.Z:0}), {len:0} m" };
                if (!s.OwnedLine(acc.X, acc.Z, tx, tz)) it.Prereqs.Add(new Prereq { Kind = "tile", What = $"tiles along the entrance ({acc.X:0},{acc.Z:0}) -> ({tx:0},{tz:0})", Met = false, How = "buy them (POST /map/tiles/buy) or move the plan centre onto owned land" });
                it.Steps.Add(new Step("/build/net", new { prefab, points = new[] { Roads.P(acc.X, acc.Z), Roads.P(tx, tz) }, mode = "straight", allowHighwayJunction = true }));
                it.Lines.Add(((acc.X, acc.Z), (tx, tz)));
                items.Add(it);
            }

            // ---- supply before anyone moves in (essential), each at a spot that suits it
            var spots = new Dictionary<string, (double x, double z)>();
            foreach (var kind in new[] { "sewage", "water", "power" })
            {
                if (s.Supplied.Contains(kind)) continue;
                var (prefab, at, why) = Sites.For(s, kind, tx, tz, spots);
                if (at == null) { items.Add(new Item { Order = Supply, Part = $"{kind} skipped: {why}" }); continue; }
                spots[kind] = at.Value;
                bool shore = OnShore(prefab);
                // the steps most likely to fail go first, so a failure costs little: a plant is early when a road that exists
                // NOW reaches it (shore-pump links its bank road within 500 m; other plants get a spur from it); the workbench
                // dry-runs early steps before it offers the stage. Otherwise right after the stage's roads and grid.
                double nearExisting = NearestExisting(s, at.Value);
                bool early = nearExisting < (shore ? 450 : 600);
                var it = new Item { Order = early ? Shore : Supply, Essential = true, Cost = s.PrefabCost.TryGetValue(prefab, out var pc) ? pc : 50000, Upkeep = 1500, Part = $"{prefab} at ({at.Value.x:0},{at.Value.z:0}): {why}", Spot = shore ? null : at, FromExisting = early };
                it.Prereqs.Add(Roads.Unlock(s, prefab));
                // a shore plant lays its own bank road and links it to the nearest local road; others get a short road below
                // a groundwater pump must stay on the checked spot: a small search radius, so it can't drift off the groundwater
                it.Steps.Add(shore ? new Step("/build/shore-pump", new { x = Math.Round(at.Value.x), z = Math.Round(at.Value.z), prefab }) { Check = early }
                    : prefab.StartsWith("Groundwater") ? new Step("/build/place", new { prefab, at = Roads.P(at.Value.x, at.Value.z), search = true, searchRadius = 30 })
                    : new Step("/build/place", new { prefab, at = Roads.P(at.Value.x, at.Value.z), search = true, searchRadius = 30 }));
                items.Add(it);
            }

            // ---- grids and zones per district: the first district's are essential (stage 1: a ~300 m start)
            foreach (var d in dists)
            {
                bool isFirst = d == first;
                double size = isFirst && !stage1Done ? 300 : cap;
                double x0 = d.polygon.Min(q => q.x), x1 = d.polygon.Max(q => q.x), z0 = d.polygon.Min(q => q.z), z1 = d.polygon.Max(q => q.z);
                double w = Math.Min(size, x1 - x0 - 60), dp = Math.Min(size, z1 - z0 - 60);
                double gx = isFirst ? tx : (x0 + x1) / 2, gz = isFirst ? tz : (z0 + z1) / 2;
                if (w >= 200 && dp >= 200)
                {
                    if (!new[] { (-1, -1), (-1, 1), (1, -1), (1, 1), (0, 0) }.All(o => s.OwnedAt(gx + o.Item1 * w / 2, gz + o.Item2 * dp / 2)))
                        items.Add(new Item { Order = Grid, Part = $"grid {d.name ?? d.id} skipped: not on owned land" });
                    else
                    {
                        var it = new Item { Order = Grid, Essential = isFirst, Cost = w * dp / 112 * 2 * Roads.CostPerM(0), Part = $"{w:0}x{dp:0} m grid in {d.name ?? d.id}" };
                        it.Steps.Add(new Step("/build/grid/boulevard", new { center = Roads.P(gx, gz), width = Math.Round(w), depth = Math.Round(dp), arterialPrefab = Roads.Usable(s, "Large Road") ?? "Small Road", localPrefab = "Small Road" }));
                        double hw = w / 2, hd = dp / 2;
                        it.Lines.AddRange(new[] { ((gx - hw, gz - hd), (gx + hw, gz - hd)), ((gx + hw, gz - hd), (gx + hw, gz + hd)), ((gx + hw, gz + hd), (gx - hw, gz + hd)), ((gx - hw, gz + hd), (gx - hw, gz - hd)) });
                        items.Add(it);
                    }
                }
                var zone = ZoneOf(s, d.role);
                if (zone == null) continue;
                var pts = new[] { (0, 0), (1, 0), (-1, 0), (0, 1), (0, -1) }.Where(o => s.OwnedAt(gx + o.Item1 * 112, gz + o.Item2 * 112)).Select(o => Roads.P(gx + o.Item1 * 112, gz + o.Item2 * 112)).ToArray();
                if (pts.Length == 0) continue;
                var zi = new Item { Order = Zones, Essential = isFirst, Part = $"{zone} in {d.name ?? d.id}" };
                zi.Steps.Add(new Step("/build/zone/road", new { zone, points = pts, side = "both" }));
                items.Add(zi);
            }

            // ---- main roads of the phase, nearest to the first district first (the first one is the main axis)
            var area = new List<(double x, double z, double r)> { (cen.x, cen.z, ph.radius ?? 1500) };
            foreach (var d in dists) { double dx = d.polygon.Average(q => q.x), dz = d.polygon.Average(q => q.z); area.Add((dx, dz, Math.Min(d.polygon.Max(q => Geo.Dist(q.x, q.z, dx, dz)), cap * 0.75))); }
            var runs = new List<(string id, string prefab, (double x, double z) a, (double x, double z) b)>();
            foreach (var k in plan.corridors.Where(k => k.phase == ph.id && !s.PlanBuilt.Contains(k.id) && k.points.Count >= 2 && k.kind != "rail" && k.kind != "transit"))
            {
                string planned = k.prefab ?? (k.kind == "highway" ? "Highway Oneway - 2 lanes" : k.kind == "arterial" ? "Large Road" : "Medium Road");
                string prefab = Roads.Usable(s, planned);
                if (prefab == null) continue;
                foreach (var (a, b) in Clip(k.points, area, s.OwnedAt)) runs.Add((k.id + (prefab != planned ? $" as {prefab} until {planned} is unlocked" : ""), prefab, a, b));
            }
            foreach (var r in runs.OrderBy(r => Geo.PointSeg(tx, tz, r.a.x, r.a.z, r.b.x, r.b.z)))
            {
                double len = Geo.Dist(r.a.x, r.a.z, r.b.x, r.b.z);
                var it = new Item { Order = Roads_, Cost = len * Roads.CostPerM(Roads.ClsOf(r.prefab)), Part = $"{r.id} ({len:0} m)", Dist = Geo.PointSeg(tx, tz, r.a.x, r.a.z, r.b.x, r.b.z) };
                it.Steps.Add(new Step("/build/net", new { prefab = r.prefab, points = new[] { Roads.P(r.a.x, r.a.z), Roads.P(r.b.x, r.b.z) }, mode = "straight" }));
                it.Lines.Add((r.a, r.b));
                items.Add(it);
            }

            // ---- what fits: essentials always, the rest in priority order while the stage stays within 70 % of the money
            double budget = s.Money * MoneyShare, essential = items.Where(i => i.Essential).Sum(i => i.Cost), spent = essential;
            var take = items.Where(i => i.Essential || i.Steps.Count == 0).ToList();
            bool axis = false;
            foreach (var it in items.Where(i => !i.Essential && i.Steps.Count > 0))
            {
                // stage 1 takes one main axis besides the essentials; later stages as much as the money allows
                if (stage == 1 && it.Order == Roads_ && (axis || it.Dist > 250)) continue;   // the axis must run through the first blocks
                if (spent + it.Cost > budget) continue;
                take.Add(it); spent += it.Cost; if (it.Order == Roads_) axis = true;
            }
            // plants need a road: a short small road from the nearest road of this stage (or the city) to each plant
            var existing = s.Segs.Where(g => g.Cls < 3).Select(g => { var na = s.N(g.A); var nb = s.N(g.B); return ((na.X, na.Z), (nb.X, nb.Z)); }).ToList();
            var lines = take.SelectMany(i => i.Lines).Concat(existing).ToList();
            foreach (var it in take.Where(i => i.Spot != null))
            {
                var pool = it.FromExisting ? existing : lines;
                if (pool.Count == 0) continue;
                var sp = it.Spot.Value;
                var near = pool.Select(l => Nearest(sp, l.Item1, l.Item2)).OrderBy(q => Geo.Dist(q.x, q.z, sp.x, sp.z)).First();
                double len = Geo.Dist(near.x, near.z, sp.x, sp.z);
                if (len <= 40) continue;
                // the spur stops at the lot's edge (30 m short of its centre), so the road doesn't run over the plant's lot
                var end = (x: sp.x + (near.x - sp.x) * 30 / len, z: sp.z + (near.z - sp.z) * 30 / len);
                it.Steps.Insert(0, new Step("/build/net", new { prefab = "Small Road", points = new[] { Roads.P(near.x, near.z), Roads.P(end.x, end.z) }, mode = "straight" }) { Check = it.FromExisting });
                it.Cost += len * Roads.CostPerM(0); spent += len * Roads.CostPerM(0);
                it.Part += $" (+{len:0} m road to it)";
                if (!s.OwnedLine(near.x, near.z, sp.x, sp.z)) it.Prereqs.Add(new Prereq { Kind = "tile", What = $"tiles along the road to ({sp.x:0},{sp.z:0})", Met = false });
            }
            var c = new Candidate
            {
                Rung = Rung.NetworkAdd, Generator = Name, Title = $"build master-plan phase {ph.id}, stage {stage} (up to {ph.population} residents)", Reversible = Reversibility.Load,
                Effect = new Effect { Metric = "population", Confidence = 0.6 }, MeasureX = cen.x, MeasureZ = cen.z, MeasureRadius = ph.radius ?? 2000,
                Cost = Math.Round(spent), Upkeep = take.Sum(i => i.Upkeep),
            };
            foreach (var it in take.OrderBy(i => i.Order)) { c.Steps.AddRange(it.Steps); c.Prereqs.AddRange(it.Prereqs); }
            // build-up without reloading: counter-actions for every step, in reverse order (zones, plants, grid, roads).
            // A shore plant has none we can trust (where its bank road and building end up is decided at build time).
            bool all = true;
            foreach (var st in Enumerable.Reverse(c.Steps))
            {
                var u = Undo(st);
                if (u != null) c.Undo.Add(u);
                else if (st.Path == "/build/grid/boulevard") st.UndoFromDryRun = true;
                else all = false;
            }
            c.Reversible = all && !c.Steps.Any(st => st.UndoFromDryRun) ? Reversibility.Full : Reversibility.Load;
            if (c.Steps.Count == 0) { c.Feasible = false; c.WhyNot = $"phase {ph.id} has nothing left to build here"; }
            c.Effect.Relief = Math.Min(1, (ph.population - s.Population) / (double)Math.Max(1, ph.population));
            c.Effect.Reasoning = $"stage {stage} of the plan's phase {ph.id} (room for {ph.population} residents, now {s.Population}): roads, grid and supply come before the zones, so homes only grow where everything is connected; sized to {MoneyShare:P0} of the money ({budget:0}), the board asks for the next stage while the goal is open";
            c.Detail = string.Join(", ", take.OrderBy(i => i.Order).Select(i => i.Part)) + (items.Count > take.Count ? $"; later stages: {items.Count - take.Count} more piece(s)" : "");
            yield return c;

            // a loan only as its own decision, when even the essentials don't fit
            if (essential > budget && s.Money < 1e8)
            {
                double amount = Math.Ceiling((essential - budget) / 100000 + 1) * 100000;
                var loan = new Candidate
                {
                    Rung = Rung.Settings, Generator = "loan", Title = $"take a loan of {amount:0} for stage {stage} of phase {ph.id}", Reversible = Reversibility.Load,
                    MeasureX = cen.x, MeasureZ = cen.z, MeasureRadius = ph.radius ?? 2000,
                    Effect = new Effect { Metric = "economy.money", Relief = 0.5, Confidence = 0.5, Reasoning = $"the essentials of the stage cost {essential:0}, {MoneyShare:P0} of the money is {budget:0}; a loan bridges it, costs interest, and is only worth it when the stage pays back through taxes" },
                };
                loan.Steps.Add(new Step("/economy/loan", new { amount }));
                yield return loan;
            }
        }

        /// <summary>The counter-action of one build-up step, or null when there is none we can trust.</summary>
        public static Step Undo(Step st)
        {
            var a = JObjectOf(st.Args);
            switch (st.Path)
            {
                case "/build/net":
                    // remove what the road built: points along it, not its ends (they may sit on a road that was there before)
                    var pts = a["points"] as Newtonsoft.Json.Linq.JArray; if (pts == null || pts.Count < 2) return null;
                    return new Step("/build/bulldoze", new { points = Along(pts.Select(p => ((double)p["x"], (double)p["z"])).ToList()).Select(p => Roads.P(p.x, p.z)).ToArray() });
                case "/build/zone/road":
                    return new Step("/build/zone/road", new { zone = "None", points = a["points"], side = "both", overwrite = true });
                case "/build/place":
                    return (double?)a["searchRadius"] <= 30 ? new Step("/build/bulldoze", new { points = new[] { a["at"] } }) : null;
                default: return null;
            }
        }

        public static List<(double x, double z)> Along(List<(double x, double z)> pts, double step = 60, double skipEnds = 30)
        {
            var res = new List<(double, double)>();
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                double len = Geo.Dist(pts[i].x, pts[i].z, pts[i + 1].x, pts[i + 1].z);
                for (double d = skipEnds; d <= len - skipEnds; d += step)
                    res.Add((pts[i].x + (pts[i + 1].x - pts[i].x) * d / len, pts[i].z + (pts[i + 1].z - pts[i].z) * d / len));
            }
            return res;
        }

        static Newtonsoft.Json.Linq.JObject JObjectOf(object o) => o as Newtonsoft.Json.Linq.JObject ?? Newtonsoft.Json.Linq.JObject.FromObject(o);

        static double NearestExisting(Snapshot s, (double x, double z) p) =>
            s.Segs.Where(g => g.Cls < 3).Select(g => { var a = s.N(g.A); var b = s.N(g.B); return Geo.PointSeg(p.x, p.z, a.X, a.Z, b.X, b.Z); }).DefaultIfEmpty(double.MaxValue).Min();

        static (double x, double z) Nearest((double x, double z) p, (double x, double z) a, (double x, double z) b)
        {
            double dx = b.x - a.x, dz = b.z - a.z, l2 = dx * dx + dz * dz;
            double t = l2 < 1e-9 ? 0 : Math.Max(0, Math.Min(1, ((p.x - a.x) * dx + (p.z - a.z) * dz) / l2));
            return (a.x + t * dx, a.z + t * dz);
        }

        /// <summary>The parts of a polyline inside any of the circles, as straight runs (>= 60 m).</summary>
        public static List<((double x, double z) a, (double x, double z) b)> Clip(List<C.GeoPoint> pts, List<(double x, double z, double r)> area, Func<double, double, bool> owned = null)
        {
            var runs = new List<((double, double), (double, double))>();
            bool In(double x, double z) => area.Any(c => Geo.Dist(x, z, c.x, c.z) <= c.r) && (owned == null || owned(x, z));
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                double ax = pts[i].x, az = pts[i].z, bx = pts[i + 1].x, bz = pts[i + 1].z, len = Geo.Dist(ax, az, bx, bz);
                int n = Math.Max(1, (int)(len / 20));
                (double, double)? start = null, last = null;
                for (int k = 0; k <= n; k++)
                {
                    double t = k / (double)n, x = ax + (bx - ax) * t, z = az + (bz - az) * t;
                    if (In(x, z)) { start ??= (x, z); last = (x, z); }
                    else if (start != null) { runs.Add((start.Value, last.Value)); start = null; }
                }
                if (start != null) runs.Add((start.Value, last.Value));
            }
            return runs.Where(r => Geo.Dist(r.Item1.Item1, r.Item1.Item2, r.Item2.Item1, r.Item2.Item2) >= 60).ToList();
        }
    }

    /// <summary>
    /// Where a utility plant goes, like a careful player: the sewage outlet on the shore far from the homes and downwind,
    /// the water intake at least 300 m from the outlet (clean groundwater first, else the shore away from the outlet), the
    /// wind turbine at the edge of the owned land, away from the homes. Only on owned land.
    /// </summary>
    public static class Sites
    {
        public const double OutletFromHomes = 400, IntakeFromOutlet = 300, TurbineFromHomes = 350;

        public static (string prefab, (double x, double z)? at, string why) For(Snapshot s, string kind, double hx, double hz, IDictionary<string, (double x, double z)> placed)
        {
            double Down(double x, double z) => (x - hx) * s.WindX + (z - hz) * s.WindZ;   // > 0 = downwind of the homes
            var shore = s.Shore.Where(n => s.OwnedAt(n.X, n.Z)).ToList();
            if (kind == "sewage")
            {
                string pf = Zone.Plant(s, "sewage");
                // far enough from the homes and downwind, but no farther than that (every metre is road to build)
                var best = shore.Where(n => Geo.Dist(n.X, n.Z, hx, hz) >= OutletFromHomes).OrderByDescending(n => Down(n.X, n.Z) > 0).ThenBy(n => Geo.Dist(n.X, n.Z, hx, hz)).FirstOrDefault()
                    ?? shore.OrderByDescending(n => Geo.Dist(n.X, n.Z, hx, hz)).FirstOrDefault();
                return best == null ? (pf, null, "no owned shore for an outlet") : (pf, (best.X, best.Z), $"on the shore {Geo.Dist(best.X, best.Z, hx, hz):0} m from the homes{(Down(best.X, best.Z) > 0 ? ", downwind" : "")}");
            }
            if (kind == "water")
            {
                bool Far(double x, double z) => !placed.TryGetValue("sewage", out var o) || Geo.Dist(x, z, o.x, o.z) >= IntakeFromOutlet;
                if (!s.IsLocked("GroundwaterPumpingStation01"))
                {
                    // the lot must be free too (a groundwater spot under a highway is no spot); it gets its own spur road
                    foreach (var g in s.CleanGround.Where(n => s.OwnedAt(n.X, n.Z) && Far(n.X, n.Z) && Geo.Dist(n.X, n.Z, hx, hz) >= 200).OrderBy(n => Geo.Dist(n.X, n.Z, hx, hz)).Take(25))
                    {
                        var free = s.Free(g.X, g.Z, 48);
                        if (free != null && Geo.Dist(free.Value.x, free.Value.z, g.X, g.Z) <= 20) return ("GroundwaterPumpingStation01", free, "on clean groundwater with a free 48 m lot, away from the outlet");
                    }
                }
                string pf = Zone.Plant(s, "water");
                var w = shore.Where(n => Far(n.X, n.Z)).OrderBy(n => Down(n.X, n.Z)).ThenBy(n => Geo.Dist(n.X, n.Z, hx, hz)).FirstOrDefault();
                return w == null ? (pf, null, "no owned shore or clean groundwater at least 300 m from the outlet") : (pf, (w.X, w.Z), "on the shore upwind, at least 300 m from the outlet");
            }
            {
                string pf = Zone.Plant(s, "power");
                // the edge of the settlement, not of the map: a ring 350-700 m out, downwind first, the nearest owned spot
                var edge = Ring(hx, hz).Where(p => s.OwnedAt(p.x, p.z) && !s.Shore.Any(n => Geo.Dist(n.X, n.Z, p.x, p.z) < 30))
                    .OrderByDescending(p => Down(p.x, p.z) > 0).ThenBy(p => Geo.Dist(p.x, p.z, hx, hz)).Take(40)
                    .Select(p => s.Free(p.x, p.z, 32)).FirstOrDefault(p => p != null && Geo.Dist(p.Value.x, p.Value.z, hx, hz) >= TurbineFromHomes);
                return edge == null ? (pf, null, "no owned land 350-700 m from the homes") : (pf, edge, $"at the edge of the settlement, {Geo.Dist(edge.Value.x, edge.Value.z, hx, hz):0} m from the homes{(Down(edge.Value.x, edge.Value.z) > 0 ? ", downwind" : "")}");
            }
        }

        static IEnumerable<(double x, double z)> Ring(double hx, double hz)
        {
            for (double r = TurbineFromHomes; r <= 700; r += 50)
                for (int k = 0; k < 16; k++) yield return (hx + r * Math.Cos(k * Math.PI / 8), hz + r * Math.Sin(k * Math.PI / 8));
        }
    }
}
