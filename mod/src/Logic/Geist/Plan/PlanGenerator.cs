using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Geist.Contracts;

namespace ClaudeCity.Geist.Plan
{
    /// <summary>Cell roles of the planning raster.</summary>
    public enum Role : byte { None, Water, Core, High, Medium, Low, Industry, Green, Agriculture, Forestry, Ore, Oil }

    /// <summary>The generated plan plus the raster it came from (tests and the export use the raster; the plan is what gets stored).</summary>
    public sealed class PlanResult
    {
        public MasterPlan plan;
        public Role[] roles;
        public int[] phase;        // phase index per cell, -1 = none
        public List<string> notes = new List<string>();
    }

    /// <summary>
    /// Master plan from goal + map. Deterministic, pure (no game types), ~100 ms on a full map.
    /// Order: buildability -> center -> homes grow outwards by travel cost (core, high, medium, low) -> industry in the lee wedge behind
    /// a green buffer -> extraction on its resources -> districts traced from the raster -> highway ring + spurs, arterial grid,
    /// rail, junction sites, transit backbone.
    /// </summary>
    public static class PlanGenerator
    {
        // Residents per 128 m cell at the final density, before the gross factor (roads, services, parks): low ~40 houses, medium
        // ~40 row houses / small blocks, high 6-8 towers, core mixed with shops and offices. Calibrated on Grantley (213k residents
        // on 1064 cells with buildings or roads = 200 per cell over everything incl. industry; this mix gives ~340 per home cell).
        // ponytail: one calibration city; re-check on the next grown city (GET /geist/plan/input: population / cells with Built|Road).
        public const double CapCore = 1600, CapHigh = 1800, CapMedium = 500, CapLow = 150, Gross = 0.55;
        public const double JobsPerResident = 0.5, IndustryShare = 0.3, JobsPerIndustryCell = 250;
        public const double ArterialSpacing = 448;   // 4 blocks of 112 m, as POST /build/grid/boulevard
        public const float ReserveHighway = 70, ReserveArterial = 44, ReserveCollector = 28, ReserveRail = 40;
        static readonly double[] RoleShare = { 0.15, 0.45, 0.30, 0.10 };   // core, high, medium, low share of the final residents
        static readonly double WedgeCos = Math.Cos(60 * Math.PI / 180), PlumeCos = Math.Cos(25 * Math.PI / 180);

        /// <param name="previous">the plan this one revises: its center, grid angle and lee side stay, so built roads keep fitting</param>
        public static PlanResult Generate(MapInput m, Goal goal, string now = null, MasterPlan previous = null)
        {
            var g = new Gen(m, goal ?? new Goal(), previous);
            g.Run();
            g.plan.created = now ?? DateTime.UtcNow.ToString("o");
            return new PlanResult { plan = g.plan, roles = g.role, phase = g.phaseOf, notes = g.notes };
        }

        public static bool IsHome(Role r) => r == Role.Core || r == Role.High || r == Role.Medium || r == Role.Low;
        public static bool IsUrban(Role r) => IsHome(r) || r == Role.Industry || r == Role.Green;

        public static string RoleName(Role r)
        {
            switch (r)
            {
                case Role.Core: return "core"; case Role.High: return "residential-high"; case Role.Medium: return "residential-medium";
                case Role.Low: return "residential-low"; case Role.Industry: return "industry"; case Role.Green: return "green";
                case Role.Agriculture: return "agriculture"; case Role.Forestry: return "forestry"; case Role.Ore: return "ore"; case Role.Oil: return "oil";
                default: return null;
            }
        }
        public static Role RoleOf(string name) { foreach (Role r in Enum.GetValues(typeof(Role))) if (RoleName(r) == name) return r; return Role.None; }

        sealed class Gen
        {
            readonly MapInput m; readonly Goal goal;
            public readonly MasterPlan plan = new MasterPlan();
            public readonly List<string> notes = new List<string>();
            public Role[] role; public int[] phaseOf;
            bool[] buildable, passable; float[] slope; double[] cost;
            P2 center, windDir; double s, rWedge; int target;
            readonly List<int> industry = new List<int>();
            List<int> phasePop;
            readonly List<(Corridor c, List<P2> pts)> corr = new List<(Corridor, List<P2>)>();
            List<P2> ring;
            double alpha;

            readonly MasterPlan prev;
            public Gen(MapInput m, Goal goal, MasterPlan prev) { this.m = m; this.goal = goal; this.prev = prev; }

            public void Run()
            {
                int n = m.w * m.h; s = m.cell * m.cell / (128.0 * 128.0);
                role = new Role[n]; phaseOf = Enumerable.Repeat(-1, n).ToArray();
                target = goal.reserveFor ?? 250000;
                int want = goal.population ?? 10000;
                if (want > target) target = want;
                Terrain(); Center(); Cost(); Phases(want); Wind(phasePop[0]);
                Pocket(); Homes(); Industry(); Homes(); Extraction(); Districts();
                Highways(); Arterials(); Entrance(); Rail(); Sites(); Majors(); Transit();
                Basis();
                plan.revisions.Add(new PlanRevision { revision = 1, population = m.population, trigger = "created", changes = new List<string>(notes) });
                plan.revision = 1;
            }

            // ---------- land ----------
            void Terrain()
            {
                int n = m.w * m.h; buildable = new bool[n]; passable = new bool[n]; slope = new float[n];
                for (int j = 0; j < m.h; j++) for (int i = 0; i < m.w; i++)
                {
                    int k = m.Index(i, j); float sl = 0;
                    foreach (var (a, b) in N4(i, j)) sl = Math.Max(sl, Math.Abs(m.height[k] - m.height[m.Index(a, b)]) / (float)m.cell);
                    slope[k] = sl;
                    bool land = m.water[k] < 0.5f, inMap = !m.Has(k, CellFlag.Edge) && m.Has(k, CellFlag.Owned | CellFlag.Buyable);
                    passable[k] = inMap;
                    buildable[k] = inMap && land && sl < 0.12f;
                    if (!land) role[k] = Role.Water;
                }
            }

            void Center()
            {
                if (prev?.basis?.center != null && m.Cell(P2.Of(prev.basis.center), out int pi, out int pj) && buildable[m.Index(pi, pj)]
                    && (m.Has(m.Index(pi, pj), CellFlag.Owned) || !Cells().Any(k => m.Has(k, CellFlag.Owned)))) { center = P2.Of(prev.basis.center); return; }   // an old center off the owned land is not kept
                // the city starts on land it owns: prefer owned built-up land, else the owned land next to the local roads already
                // laid there (the access from the highway ramp), else the middle of the owned land; never on the highway itself
                var owned = Cells().Where(k => m.Has(k, CellFlag.Owned) && buildable[k] && !m.Has(k, CellFlag.Highway)).ToList();
                var built = Cells().Where(k => m.Has(k, CellFlag.Built) && buildable[k] && (owned.Count == 0 || m.Has(k, CellFlag.Owned))).ToList();
                var access = m.nets.Where(n => n.kind == "road").SelectMany(n => n.points).ToList();
                P2 aim;
                if (built.Count > 0) aim = Mean(built);
                else if (access.Count > 0) aim = new P2(access.Average(p => p.x), access.Average(p => p.z));
                else if (owned.Count > 0) aim = Mean(owned);
                else aim = new P2(m.min.x + m.w * m.cell / 2, m.min.z + m.h * m.cell / 2);
                var pool = built.Count > 0 ? built : owned.Count > 0 ? owned : Cells().Where(k => buildable[k]).ToList();
                if (pool.Count == 0) throw new ArgumentException("the map has no buildable land");
                // keep the center a little off the highway (its ramps and noise), but close to the access
                var hw = m.nets.Where(n => n.kind == "highway").ToList();
                double HwDist(P2 p) => hw.Count == 0 ? double.MaxValue : hw.Min(n => Geo.PolyDist(p, n.points, out _));
                var off = pool.Where(k => HwDist(Pos(k)) >= 250).ToList(); if (off.Count > 0) pool = off;
                int best = pool.OrderBy(k => P2.Dist(Pos(k), aim)).ThenBy(k => k).First();
                center = Pos(best);
            }

            void Cost()
            {
                // travel cost from the center: distance, steep land x3, water (bridges) x6, not-owned land x1.2
                cost = Enumerable.Repeat(double.MaxValue, m.w * m.h).ToArray();
                m.Cell(center, out int ci, out int cj); int c0 = m.Index(ci, cj);
                var open = new SortedSet<(double, int)> { (0, c0) }; cost[c0] = 0;
                while (open.Count > 0)
                {
                    var (d, k) = open.Min; open.Remove(open.Min);
                    if (d > cost[k]) continue;
                    int i = k % m.w, j = k / m.w;
                    foreach (var (a, b) in N4(i, j))
                    {
                        int q = m.Index(a, b); if (!passable[q]) continue;
                        double step = m.cell * (role[q] == Role.Water ? 6 : slope[q] >= 0.12f ? 3 : 1 + slope[q] * 8) * (m.Has(q, CellFlag.Owned) ? 1 : 1.2);
                        if (d + step < cost[q]) { open.Remove((cost[q], q)); cost[q] = d + step; open.Add((cost[q], q)); }
                    }
                }
            }

            void Phases(int want)
            {
                // small first steps even for a big goal: the first phase must fit the land the city owns at the start
                var pops = new SortedSet<int> { want, target };
                foreach (var p in new[] { 10000, 25000, 50000, 100000 }) if (p < target) pops.Add(p);
                phasePop = pops.ToList();
                for (int i = 0; i < phasePop.Count; i++) plan.phases.Add(new Phase { id = "P" + (i + 1), population = phasePop[i] });
            }

            void Wind(int want)
            {
                windDir = prev?.basis?.wind != null && P2.Of(prev.basis.wind).Len > 0.5 ? P2.Of(prev.basis.wind).Norm : m.wind.Len > 0.05 ? m.wind.Norm : default;
                if (windDir.Len < 0.5)
                {
                    // calm: industry towards the nearest highway link (logistics), else east
                    var hw = m.links.Where(l => l.kind == "road").OrderByDescending(l => l.highway).ThenBy(l => P2.Dist(l.at, center)).FirstOrDefault();
                    windDir = hw != null ? (hw.at - center).Norm : new P2(1, 0);
                    notes.Add("almost no wind: industry side picked towards the highway link");
                }
                // homes may reach this far into the lee wedge: the area the first phase needs at medium density
                double cells = want / (CapMedium * s * Gross);
                rWedge = Math.Max(500, Math.Sqrt(cells * m.cell * m.cell / Math.PI));
            }

            double Lee(int k) { var d = Pos(k) - center; return d.Len < 1 ? 0 : P2.Dot(d.Norm, windDir); }

            bool InPlume(P2 p)
            {
                double reach = plan.rules.industryPlume;
                foreach (var q in industry)
                {
                    var d = p - Pos(q); double l = d.Len;
                    if (l < 1 || l > reach) continue;
                    if (P2.Dot(d * (1 / l), windDir) > PlumeCos || l < plan.rules.minBuffer) return true;
                }
                return false;
            }

            // ---------- homes, industry, extraction ----------
            double homesPlaced, homesInitial; bool s_SpillNoted;
            void Homes()
            {
                var order = Cells().Where(k => buildable[k] && role[k] == Role.None && cost[k] < double.MaxValue
                        && !m.Has(k, CellFlag.Ore | CellFlag.Oil) && !(Lee(k) > WedgeCos && P2.Dist(Pos(k), center) > rWedge) && !InPlume(Pos(k)))
                    .OrderBy(k => cost[k]).ThenBy(k => k);
                // a cell's role follows the share of the final residents placed before it; phases follow early (medium) densities.
                // The first phase stays on land the city owns (tiles are bought from P2 on).
                bool anyOwned = Cells().Any(k => m.Has(k, CellFlag.Owned));
                var list = order.ToList();
                var seq = anyOwned ? list.Where(k => m.Has(k, CellFlag.Owned)).Concat(list.Where(k => !m.Has(k, CellFlag.Owned))) : list;
                foreach (int k in seq)
                {
                    if (role[k] != Role.None) continue;
                    if (anyOwned && homesInitial < phasePop[0] && !m.Has(k, CellFlag.Owned) && !s_SpillNoted) { s_SpillNoted = true; notes.Add("the owned land is too small for the first phase: buy tiles early"); }
                    if (homesPlaced >= target) break;
                    double f = homesPlaced / target; Role r = f < RoleShare[0] ? Role.Core : f < RoleShare[0] + RoleShare[1] ? Role.High : f < 1 - RoleShare[3] ? Role.Medium : Role.Low;
                    role[k] = r; homesPlaced += Cap(r);
                    homesInitial += Math.Min(Cap(r), CapMedium * s * Gross);
                    int p = 0; while (p < phasePop.Count - 1 && homesInitial > phasePop[p]) p++;
                    phaseOf[k] = p;
                }
            }
            double Cap(Role r) => s * Gross * (r == Role.Core ? CapCore : r == Role.High ? CapHigh : r == Role.Medium ? CapMedium : r == Role.Low ? CapLow : 0);

            /// <summary>First-phase industry on owned land: the owned cells furthest downwind, ~jobs for the first phase.</summary>
            void Pocket()
            {
                if (!Cells().Any(k => m.Has(k, CellFlag.Owned))) return;
                double perCell = JobsPerIndustryCell * s; int n = (int)Math.Ceiling(phasePop[0] * JobsPerResident * IndustryShare / perCell);
                var cand = Cells().Where(k => m.Has(k, CellFlag.Owned) && buildable[k] && role[k] == Role.None && !m.Has(k, CellFlag.Highway) && Lee(k) > 0.5 && P2.Dist(Pos(k), center) >= 400)
                    .OrderByDescending(k => P2.Dot(Pos(k) - center, windDir)).ThenBy(k => k).ToList();
                if (cand.Count == 0) { notes.Add("no owned land downwind of the center: first-phase jobs come from commerce/offices or industry after buying tiles"); return; }
                var first = Pos(cand[0]);
                foreach (int k in cand.Where(k => P2.Dist(Pos(k), first) <= 400).Take(n)) { role[k] = Role.Industry; industry.Add(k); phaseOf[k] = 0; }
            }

            void Industry()
            {
                if (homesPlaced < target) notes.Add($"the map only has room for about {homesPlaced:0} residents in the plan");
                double jobs = target * JobsPerResident * IndustryShare, perCell = JobsPerIndustryCell * s, placed = industry.Count * perCell;
                var order = Cells().Where(k => buildable[k] && role[k] == Role.None && cost[k] < double.MaxValue && Lee(k) > WedgeCos
                        && P2.Dist(Pos(k), center) >= rWedge + plan.rules.minBuffer).OrderBy(k => cost[k]).ThenBy(k => k).ToList();
                foreach (int k in order)
                {
                    if (placed >= jobs) break;
                    role[k] = Role.Industry; industry.Add(k); placed += perCell;
                    phaseOf[k] = Math.Min(phasePop.Count - 1, (int)(placed / jobs * phasePop.Count));
                    if (phaseOf[k] == 0 && Cells().Any(q => m.Has(q, CellFlag.Owned)) && !m.Has(k, CellFlag.Owned)) phaseOf[k] = Math.Min(1, phasePop.Count - 1);   // not owned: from P2 on
                }
                if (placed < jobs) notes.Add($"lee side holds industry for {placed:0} of {jobs:0} jobs; offices/commerce must carry the rest");
                // homes that the plume would reach become green (the second Homes() pass places their residents elsewhere)
                foreach (int k in Cells().Where(k => IsHome(role[k]) && InPlume(Pos(k))).ToList())
                {
                    homesPlaced -= Cap(role[k]); role[k] = Role.Green; phaseOf[k] = -1;
                }
                // green buffer around the industry
                foreach (int k in Cells().Where(k => buildable[k] && role[k] == Role.None).ToList())
                    if (industry.Any(q => P2.Dist(Pos(q), Pos(k)) <= plan.rules.minBuffer)) role[k] = Role.Green;
                // the outer homes now come after the green cells: phases stay as assigned, Homes() appends the rest
            }

            void Extraction()
            {
                foreach (int k in Cells())
                {
                    if (!buildable[k] || role[k] != Role.None) continue;
                    if (m.Has(k, CellFlag.Oil)) role[k] = Role.Oil;
                    else if (m.Has(k, CellFlag.Ore)) role[k] = Role.Ore;
                    else if (m.Has(k, CellFlag.Forest)) role[k] = Role.Forestry;
                    else if (m.Has(k, CellFlag.Fertile)) role[k] = Role.Agriculture;
                    else continue;
                    phaseOf[k] = Math.Min(1, phasePop.Count - 1);
                }
            }

            // ---------- districts ----------
            void Districts()
            {
                var used = new HashSet<string>(); int id = 0;
                var groups = new Dictionary<(Role, int), List<int>>();
                foreach (int k in Cells())
                {
                    var r = role[k]; if (r == Role.None || r == Role.Water || r == Role.Green) continue;
                    int sector = IsHome(r) && r != Role.Core ? Sector(Pos(k)) : 0;
                    var key = (r, sector);
                    if (!groups.TryGetValue(key, out var l)) groups[key] = l = new List<int>();
                    l.Add(k);
                }
                foreach (var kv in groups.OrderBy(kv => kv.Key.Item1).ThenBy(kv => kv.Key.Item2))
                    foreach (var comp in Components(kv.Value).OrderByDescending(c => c.Count))
                    {
                        if (comp.Count < 3) continue;
                        var r = kv.Key.Item1;
                        var outline = Outline(comp);
                        var mid = Mean(comp);
                        string name = (r == Role.Core ? "" : Title(Geo.Compass(mid - center)) + " ") + Suffix(r);
                        for (int dup = 2; !used.Add(name.Trim()); dup++) name = $"{name.Split('#')[0].Trim()} #{dup}";
                        double cap = comp.Sum(k => Cap(role[k]));
                        plan.districts.Add(new PlanDistrict
                        {
                            id = "D" + (++id), name = name.Trim(), role = RoleName(r),
                            polygon = outline.Select(p => p.Geo).ToList(),
                            phase = plan.phases[comp.Min(k => Math.Max(0, phaseOf[k]))].id,
                            capacity = IsHome(r) ? (int)(Math.Round(cap / 10) * 10) : r == Role.Industry ? (int)(comp.Count * JobsPerIndustryCell * s) : 0,
                            density = r == Role.Core || r == Role.High ? "high" : r == Role.Medium ? "medium" : r == Role.Low ? "low" : null,
                            why = Why(r, comp),
                        });
                    }
            }

            string Why(Role r, List<int> cells)
            {
                double d = P2.Dist(Mean(cells), center);
                switch (r)
                {
                    case Role.Core: return "center of the city: shops, offices and dense homes; starts at medium density and densifies later";
                    case Role.Industry: return $"in the lee ({Geo.Compass(windDir)} of the center, the wind blows smoke away from homes), {plan.rules.minBuffer:0} m green buffer to homes";
                    case Role.Agriculture: case Role.Forestry: case Role.Ore: case Role.Oil:
                        bool upwind = cells.Any(k => Lee(k) < -0.5 && d < 3000) && (r == Role.Ore || r == Role.Oil);
                        return $"on its {RoleName(r)} resource{(upwind ? "; upwind of homes, keep a green buffer" : "")}";
                    default: return $"{RoleName(r).Replace("residential-", "")} density homes, {d:0} m from the center";
                }
            }

            static string Suffix(Role r)
            {
                switch (r)
                {
                    case Role.Core: return "Downtown"; case Role.High: return "Heights"; case Role.Medium: return "Quarter"; case Role.Low: return "Gardens";
                    case Role.Industry: return "Works"; case Role.Agriculture: return "Farms"; case Role.Forestry: return "Woods"; case Role.Ore: return "Mines"; case Role.Oil: return "Oilfield";
                    default: return "Area";
                }
            }
            static string Title(string s) => string.Join("-", s.Split('-').Select(w => w.Length > 0 ? char.ToUpper(w[0]) + w.Substring(1) : w));
            int Sector(P2 p) { var d = p - center; double a = Math.Atan2(d.z, d.x) * 180 / Math.PI + 360 + 30; return (int)(a / 60) % 6; }

            List<List<int>> Components(List<int> cells)
            {
                var set = new HashSet<int>(cells); var res = new List<List<int>>();
                foreach (int start in cells)
                {
                    if (!set.Remove(start)) continue;
                    var comp = new List<int> { start }; var st = new Stack<int>(); st.Push(start);
                    while (st.Count > 0) { int k = st.Pop(); foreach (var (a, b) in N4(k % m.w, k / m.w)) { int q = m.Index(a, b); if (set.Remove(q)) { comp.Add(q); st.Push(q); } } }
                    res.Add(comp);
                }
                return res;
            }

            /// <summary>Outer boundary of a 4-connected cell set as an orthogonal polygon (holes are ignored).</summary>
            List<P2> Outline(List<int> cells)
            {
                var set = new HashSet<int>(cells);
                bool In(int i, int j) => i >= 0 && j >= 0 && i < m.w && j < m.h && set.Contains(m.Index(i, j));
                // directed boundary edges between grid corners (corner (i,j) = lower-left of cell (i,j)), cell on the left
                var next = new Dictionary<(int, int), List<(int, int)>>();
                void Add((int, int) a, (int, int) b) { if (!next.TryGetValue(a, out var l)) next[a] = l = new List<(int, int)>(); l.Add(b); }
                foreach (int k in cells)
                {
                    int i = k % m.w, j = k / m.w;
                    if (!In(i, j - 1)) Add((i, j), (i + 1, j));
                    if (!In(i + 1, j)) Add((i + 1, j), (i + 1, j + 1));
                    if (!In(i, j + 1)) Add((i + 1, j + 1), (i, j + 1));
                    if (!In(i - 1, j)) Add((i, j + 1), (i, j));
                }
                List<(int, int)> best = null;
                while (next.Count > 0)
                {
                    var start = next.Keys.OrderBy(c => c.Item2).ThenBy(c => c.Item1).First();
                    var loop = new List<(int, int)>(); var cur = start;
                    while (next.TryGetValue(cur, out var outs))
                    {
                        loop.Add(cur); var nx = outs[outs.Count - 1]; outs.RemoveAt(outs.Count - 1); if (outs.Count == 0) next.Remove(cur);
                        cur = nx; if (cur.Equals(start)) break;
                    }
                    if (best == null || loop.Count > best.Count) best = loop;
                }
                var pts = best.Select(c => new P2(m.min.x + c.Item1 * m.cell, m.min.z + c.Item2 * m.cell)).ToList();
                // drop collinear corners
                var o = new List<P2>();
                for (int a = 0; a < pts.Count; a++)
                {
                    var p0 = pts[(a + pts.Count - 1) % pts.Count]; var p1 = pts[a]; var p2 = pts[(a + 1) % pts.Count];
                    if (Math.Abs((p1.x - p0.x) * (p2.z - p1.z) - (p1.z - p0.z) * (p2.x - p1.x)) > 1e-6) o.Add(p1);
                }
                return o;
            }

            // ---------- network ----------
            int corrId;
            Corridor AddCorridor(string prefix, string kind, List<P2> pts, float reserve, int phase, string prefab, string upgradeTo, string why)
            {
                var c = new Corridor { id = prefix + (++corrId), kind = kind, points = pts.Select(p => p.Geo).ToList(), reserve = reserve, phase = phase < 0 ? "P0" : plan.phases[phase].id, prefab = prefab, upgradeTo = upgradeTo, why = why };
                plan.corridors.Add(c); corr.Add((c, pts)); return c;
            }
            int PhaseIdx(string p) => p == "P0" ? -1 : int.Parse(p.Substring(1)) - 1;
            int PhaseAtPop(int pop) { int i = 0; while (i < phasePop.Count - 1 && phasePop[i] < pop) i++; return i; }

            void Highways()
            {
                foreach (var nl in m.nets.Where(x => x.kind == "highway" && x.points.Count >= 2))
                    AddCorridor("H", "highway", nl.points, ReserveHighway, -1, null, null, "existing highway: kept free on both sides for more lanes and ramps");
                // ring around the full city: furthest planned urban cell per 5 degrees + 250 m, smoothed, kept on land where possible
                const int bins = 72; var r = new double[bins];
                foreach (int k in Cells()) if (IsUrban(role[k]))
                {
                    var d = Pos(k) - center; int b = ((int)Math.Floor((Math.Atan2(d.z, d.x) * 180 / Math.PI + 360) / 5)) % bins;
                    r[b] = Math.Max(r[b], d.Len + m.cell * 0.7);
                }
                if (r.All(x => x == 0)) return;
                for (int b = 0; b < bins; b++) if (r[b] == 0) { int a = b, c = b; while (r[(a + bins - 1) % bins] == 0) a--; while (r[(c + 1) % bins] == 0) c++; r[b] = Math.Max(r[(a + bins - 1) % bins], r[(c + 1) % bins]); }
                var sm = new double[bins];
                for (int b = 0; b < bins; b++) { double sum = 0; for (int o = -3; o <= 3; o++) sum = Math.Max(sum, r[(b + o + bins) % bins]); sm[b] = sum + 250; }
                var pts = new List<P2>();
                for (int b = 0; b <= bins; b++)
                {
                    double ang = (b % bins) * 5 + 2.5; var dir = P2.Dir(ang); double rad = sm[b % bins];
                    var p = center + dir * rad;
                    for (int t = 1; t <= 6 && (!OnMap(p, 150) || IsWater(p)); t++) { var q = center + dir * (rad + (t % 2 == 1 ? 1 : -1) * ((t + 1) / 2) * 100); if (OnMap(q, 150) && !IsWater(q)) { p = q; break; } }
                    while (!OnMap(p, 150) && P2.Dist(p, center) > 200) p = p - dir * 50;
                    pts.Add(p);
                }
                ring = Geo.Simplify(pts, 60); ring[ring.Count - 1] = ring[0];
                int ringPhase = PhaseAtPop(50000);
                AddCorridor("H", "highway", ring, ReserveHighway, ringPhase, "Highway Oneway - 2 lanes", "Highway Oneway - 3 lanes",
                    "ring road around the whole planned city: through traffic and trips between districts stay out of the neighbourhoods (build as a one-way pair)");
                // spurs from highway links that no existing highway serves
                bool anyHighway = m.nets.Any(x => x.kind == "highway");
                foreach (var l in m.links.Where(l => l.kind == "road" && l.highway))
                {
                    if (m.nets.Where(x => x.kind == "highway").Any(x => Geo.PolyDist(l.at, x.points, out _) < 300)) continue;
                    Geo.PolyDist(l.at, ring, out int seg); Geo.SegDist(l.at, ring[seg], ring[seg + 1], out double t);
                    var to = ring[seg] + (ring[seg + 1] - ring[seg]) * t;
                    AddCorridor("H", "highway", new List<P2> { l.at, to }, ReserveHighway, anyHighway ? ringPhase : 0, "Highway Oneway - 2 lanes", null, "link from the outside highway connection to the ring");
                }
            }

            void Arterials()
            {
                // align the grid to the longest existing highway/road near the center, else north-south/east-west
                alpha = 0; double bestLen = 0;
                var pa = prev?.corridors.FirstOrDefault(c => c.kind == "arterial" && c.points.Count >= 2);
                if (pa != null) { alpha = Math.Atan2(pa.points[1].z - pa.points[0].z, pa.points[1].x - pa.points[0].x) * 180 / Math.PI; bestLen = double.MaxValue; }
                foreach (var nl in m.nets) for (int i = 0; i + 1 < nl.points.Count; i++)
                {
                    var a = nl.points[i]; var b = nl.points[i + 1]; double l = P2.Dist(a, b);
                    if (pa == null && l > bestLen && Geo.SegDist(center, a, b, out _) < 2500) { bestLen = l; alpha = Math.Atan2(b.z - a.z, b.x - a.x) * 180 / Math.PI; }
                }
                alpha = ((alpha % 90) + 90) % 90;
                bool anyOwnedLand = Cells().Any(k => m.Has(k, CellFlag.Owned));
                double reach = Cells().Where(k => IsUrban(role[k])).Select(k => P2.Dist(Pos(k), center)).DefaultIfEmpty(0).Max() + 300;
                int K = (int)(reach / ArterialSpacing) + 1;
                foreach (double ang in new[] { alpha, alpha + 90 })
                {
                    var dir = P2.Dir(ang); var perp = dir.Perp;
                    // every 448 m a main road, half-way between two of them a collector (hierarchy: highway > main road > collector > local streets)
                    for (int h = -2 * K; h <= 2 * K; h++)
                    {
                        bool collector = h % 2 != 0;
                        var o = center + perp * (h * ArterialSpacing / 2);
                        // a main road along an existing highway would sit in its reserve: the highway already serves that line
                        if (m.nets.Any(nl => nl.kind == "highway" && Enumerable.Range(0, nl.points.Count - 1).Any(i =>
                                Geo.Angle(nl.points[i + 1] - nl.points[i], dir) < 15 && Geo.SegDist(o, nl.points[i], nl.points[i + 1], out _) < 200))) continue;
                        var run = new List<P2>(); int gap = 0, minPhase = int.MaxValue; bool runEarly = false;
                        void Flush()
                        {
                            if (collector && run.Count >= 2 && P2.Dist(run[0], run[run.Count - 1]) >= (runEarly ? 200 : 300))
                                AddCorridor("C", "collector", new List<P2> { run[0], run[run.Count - 1] }, ReserveCollector, minPhase == int.MaxValue ? phasePop.Count - 1 : minPhase,
                                    "Medium Road", null, "collector half-way between two main roads: gathers the local streets of the blocks and feeds the main roads; never joins a highway");
                            else if (!collector && run.Count >= 2 && P2.Dist(run[0], run[run.Count - 1]) >= (runEarly ? 250 : 500))
                                AddCorridor("A", "arterial", Extend(new List<P2> { run[0], run[run.Count - 1] }), ReserveArterial, minPhase == int.MaxValue ? phasePop.Count - 1 : minPhase,
                                    "Large Road", null, $"main road every {ArterialSpacing:0} m: carries the district's traffic to the highway exits and the ring; {ReserveArterial:0} m kept free for six lanes and a tram");
                            run.Clear(); gap = 0; minPhase = int.MaxValue;
                        }
                        for (double t = -reach; t <= reach; t += m.cell / 2)
                        {
                            var p = o + dir * t;
                            if (m.Cell(p, out int ci, out int cj) && IsUrban(role[m.Index(ci, cj)]))
                            {
                                // a first-phase road stays on owned land: the line is split where it leaves it
                                int q = m.Index(ci, cj); bool early = phaseOf[q] == 0 && (m.Has(q, CellFlag.Owned) || !anyOwnedLand);
                                if (run.Count > 0 && early != runEarly) { var last = run[run.Count - 1]; Flush(); run.Add(last); }
                                runEarly = early;
                                run.Add(p); gap = 0; int ph = phaseOf[q]; if (ph >= 0) minPhase = Math.Min(minPhase, early ? 0 : Math.Max(ph, anyOwnedLand ? 1 : 0));
                            }
                            else if (run.Count > 0 && ++gap > 3) Flush();
                        }
                        Flush();
                    }
                }
            }

            /// <summary>The city entrance: from the local road already laid on owned land (the access off the highway ramp) to the center.</summary>
            void Entrance()
            {
                var roads = m.nets.Where(n => n.kind == "road" && n.points.Count >= 2).ToList();
                if (roads.Count == 0) return;
                var from = roads.SelectMany(n => n.points).OrderBy(p => P2.Dist(p, center)).First();
                if (P2.Dist(from, center) < 60) return;
                AddCorridor("A", "arterial", new List<P2> { from, center }, ReserveArterial, 0, "Large Road", null,
                    "city entrance: from the existing access road off the highway ramp straight to the center");
            }

            /// <summary>Lengthen an arterial to the ring when the ring is within 700 m of an end.</summary>
            List<P2> Extend(List<P2> l)
            {
                if (ring == null) return l;
                var dir = (l[1] - l[0]).Norm;
                for (int e = 0; e < 2; e++)
                {
                    var end = l[e]; var d = e == 0 ? dir * -1 : dir;
                    for (int i = 0; i + 1 < ring.Count; i++)
                        if (Geo.Cross(end, end + d * 700, ring[i], ring[i + 1], out var at)) { l[e] = at + d * 5; break; }   // 5 m past the ring so the crossing is found
                }
                return l;
            }

            P2 station;
            void Rail()
            {
                foreach (var nl in m.nets.Where(x => x.kind == "rail" && x.points.Count >= 2))
                    AddCorridor("R", "rail", nl.points, ReserveRail, -1, null, null, "existing railway, kept free for more tracks");
                station = center + P2.Dir(alpha) * 300;
                var trains = m.links.Where(l => l.kind == "train").ToList();
                if (trains.Count == 0) { notes.Add("no outside rail connection: passenger and cargo trains stay local"); return; }
                int p = PhaseAtPop(25000);
                foreach (var l in trains)
                    AddCorridor("R", "rail", new List<P2> { l.at, station }, ReserveRail, p, "Double Train Track", null, "passenger rail from the outside connection to the central station");
                if (industry.Count > 0)
                    AddCorridor("R", "rail", new List<P2> { trains.OrderBy(l => P2.Dist(l.at, Mean(industry))).First().at, Mean(industry) }, ReserveRail, p, "Double Train Track", null, "cargo rail to the industry: goods off the roads");
            }

            void Sites()
            {
                int id = 0;
                void Add(string kind, P2 at, float radius, int phase, string why, params Corridor[] cs) =>
                    plan.sites.Add(new PlanSite { id = "X" + (++id), kind = kind, at = at.Geo, radius = radius, phase = phase < 0 ? "P0" : plan.phases[Math.Min(phase, phasePop.Count - 1)].id, corridors = cs.Select(c => c.id).ToList(), why = why });
                var placed = new List<(P2 at, string corridor)>();
                bool Spaced(P2 at, Corridor c, double min) => !placed.Any(x => P2.Dist(x.at, at) < min);   // any highway: ramps and twin carriageways are separate corridors
                for (int a = 0; a < corr.Count; a++) for (int b = a + 1; b < corr.Count; b++)
                {
                    var (ca, pa) = corr[a]; var (cb, pb) = corr[b];
                    foreach (var at in Crossings(pa, pb))
                    {
                        if (ca.phase == "P0" && cb.phase == "P0") continue;   // existing nets meeting: their junction exists already
                        if (plan.sites.Any(x => P2.Dist(P2.Of(x.at), at) < Math.Max(x.radius, 60))) continue;   // the twin carriageway of a crossing already has its site
                        int ph = Math.Max(PhaseIdx(ca.phase), PhaseIdx(cb.phase));
                        string k1 = ca.kind, k2 = cb.kind;
                        if (k1 == "highway" && k2 == "highway")
                        {
                            Add("interchange", at, 320, ph, "highway meets highway: room for a full interchange (cloverleaf or stack)", ca, cb);
                            placed.Add((at, ca.id)); placed.Add((at, cb.id));
                        }
                        else if (k1 == "highway" || k2 == "highway")
                        {
                            var hw = k1 == "highway" ? ca : cb; var other = hw == ca ? cb : ca;
                            if (other.kind == "rail") continue;
                            if (other.kind == "collector") { other.why += $"; crosses {hw.id} at {at} on a bridge"; continue; }   // collectors never get an exit
                            if (!Spaced(at, hw, 1200)) { other.why += $"; crosses {hw.id} at {at} on a bridge (no exit there)"; continue; }   // too close to the last exit: an overpass, no reserve needed
                            Add("interchange", at, 180, ph, "exit from the highway to a main road (diamond), spaced at least 1.2 km from the next", ca, cb);
                            placed.Add((at, hw.id));
                        }
                        else if (k1 == "arterial" && k2 == "arterial")
                            Add("roundabout", at, 45, ph, "main roads cross: room for a roundabout or a widened junction, decided by measured flows", ca, cb);
                    }
                }
                // a main road that reaches a highway where no exit is planned stops 80 m short of it (no at-grade highway junction)
                foreach (var (c, pts) in corr.Where(x => x.c.kind == "arterial" || x.c.kind == "collector"))
                    for (int e = 0; e < 2; e++)
                    {
                        var end = pts[e == 0 ? 0 : pts.Count - 1];
                        bool onHighway = corr.Any(h => h.c.kind == "highway" && Geo.PolyDist(end, h.pts, out _) < 30);
                        if (!onHighway || plan.sites.Any(s => s.kind == "interchange" && P2.Dist(end, P2.Of(s.at)) < s.radius)) continue;
                        var inward = (pts[e == 0 ? 1 : pts.Count - 2] - end).Norm;
                        pts[e == 0 ? 0 : pts.Count - 1] = end + inward * 80;
                        c.points = pts.Select(p => p.Geo).ToList();
                    }
                Add("station", station, 150, PhaseAtPop(25000), "central station: rail, tram and buses meet here");
                if (industry.Count > 0) Add("hub", Mean(industry), 150, PhaseAtPop(25000), "cargo terminal next to the industry");
            }

            // ---------- major interchanges ----------
            /// <summary>Ramp metres of an interchange design (both directions, incl. loops and collector-distributor lanes).</summary>
            static float RampLength(string design)
            {
                switch (design)
                {
                    case "diamond": return 1200; case "trumpet": return 1500; case "parclo": return 1900;
                    case "cloverleaf": return 3200; case "turbine": return 4200; case "stack": return 4800; default: return 1500;
                }
            }
            // ponytail: flat money per ramp metre incl. bridges; the Werkbank's dry run prices the real pieces
            const float CostPerRampMetre = 600;

            /// <summary>
            /// The 2-3 big interchanges that tie the city to the highways, with a build order and a design per phase that grows inside
            /// one reserved site: (1) the main entrance next to the access road on owned land, (2) the industry / freight exit,
            /// (3) where the ring meets the highway (else a second city exit). Each site reserves the radius of its final stage.
            /// </summary>
            void Majors()
            {
                var exits = plan.sites.Where(x => x.kind == "interchange").ToList();
                var access = m.nets.Where(n => n.kind == "road").SelectMany(n => n.points).ToList();
                var hwCorr = corr.Where(x => x.c.kind == "highway").ToList();
                if (exits.Count == 0 && (access.Count == 0 || hwCorr.Count == 0)) return;
                int nextId = plan.sites.Count;
                var chosen = new List<PlanSite>();

                // (1) main entrance: at the existing ramp / access road if there is one, else the exit nearest the center
                PlanSite main = null;
                if (access.Count > 0 && hwCorr.Count > 0)
                {
                    var a = access.OrderBy(p => hwCorr.Min(h => Geo.PolyDist(p, h.pts, out _))).First();
                    main = exits.Where(x => P2.Dist(P2.Of(x.at), a) < 500).OrderBy(x => P2.Dist(P2.Of(x.at), a)).FirstOrDefault();
                    if (main == null)
                    {
                        var h = hwCorr.OrderBy(x => Geo.PolyDist(a, x.pts, out _)).First();
                        Geo.PolyDist(a, h.pts, out int seg); Geo.SegDist(a, h.pts[seg], h.pts[seg + 1], out double t);
                        var at = h.pts[seg] + (h.pts[seg + 1] - h.pts[seg]) * t;
                        main = new PlanSite { id = "X" + (++nextId), kind = "interchange", at = at.Geo, radius = 180, phase = "P1", corridors = new List<string> { h.c.id } };
                        plan.sites.Add(main); exits.Add(main);
                    }
                }
                main = main ?? exits.OrderBy(x => P2.Dist(P2.Of(x.at), center)).First();
                Stage(main, 1, "main city entrance: the first exit, at the access road",
                    ("diamond", 0, "two slip ramps each way, junctions on the main road; enough for the first phases"),
                    ("parclo", PhaseAtPop(50000), "loops replace the left turns: no traffic lights on the main road"),
                    ("cloverleaf", PhaseAtPop(100000), "full cloverleaf with collector-distributor lanes: no weaving on the highway"));
                chosen.Add(main);

                // (2) freight: the exit nearest the industry, away from the main entrance
                if (industry.Count > 0)
                {
                    var ind = Mean(industry);
                    var freight = exits.Where(x => !chosen.Contains(x) && P2.Dist(P2.Of(x.at), P2.Of(main.at)) >= 1500).OrderBy(x => P2.Dist(P2.Of(x.at), ind)).FirstOrDefault();
                    if (freight != null)
                    {
                        Stage(freight, 2, "freight exit for the industry: trucks stay off the city streets",
                            ("diamond", PhaseAtPop(25000), "when the industry outgrows the main entrance"),
                            ("parclo", PhaseAtPop(100000), "loops for the heavy left-turning truck flows"));
                        chosen.Add(freight);
                    }
                }

                // (3) system interchange: the ring meets the highway; else a second city exit, spaced from the others
                var system = exits.Where(x => !chosen.Contains(x) && x.radius >= 300).OrderBy(x => P2.Dist(P2.Of(x.at), center)).FirstOrDefault()
                          ?? exits.Where(x => !chosen.Contains(x) && chosen.All(c => P2.Dist(P2.Of(c.at), P2.Of(x.at)) >= 1500)).OrderBy(x => P2.Dist(P2.Of(x.at), center)).FirstOrDefault();
                if (system == null) return;
                if (system.radius >= 300)
                    Stage(system, chosen.Count + 1, "system interchange: the ring meets the highway, through traffic bypasses the city",
                        ("cloverleaf", PhaseAtPop(50000), "all eight movements free-flowing when the ring opens"),
                        ("turbine", PhaseAtPop(250000), "high-capacity turbine replaces the loops (no weaving) for the full city"));
                else
                    Stage(system, chosen.Count + 1, "second city exit: spreads the load so the main entrance never jams",
                        ("diamond", PhaseAtPop(50000), "when the main entrance passes ~70 % of its capacity"),
                        ("parclo", PhaseAtPop(100000), "loops for the main turning flows"));
            }

            void Stage(PlanSite s, int order, string role, params (string design, int phase, string note)[] stages)
            {
                s.order = order;
                s.stages = stages.Select(x => new SiteStage
                {
                    phase = plan.phases[Math.Min(x.phase, phasePop.Count - 1)].id, design = x.design, note = x.note,
                    radius = x.design == "diamond" ? 180 : x.design == "trumpet" ? 220 : x.design == "parclo" ? 240 : x.design == "cloverleaf" ? 300 : 380,
                    rampLength = RampLength(x.design), cost = RampLength(x.design) * CostPerRampMetre,
                }).ToList();
                s.design = s.stages[0].design; s.phase = s.stages[0].phase; s.cost = s.stages[0].cost;
                s.radius = Math.Max(s.radius, s.stages.Max(x => x.radius));   // reserve the final form now, so it can grow in place
                s.why = $"major interchange {order}: {role}; grows " + string.Join(" -> ", s.stages.Select(x => $"{x.design} ({x.phase})"));
            }

            IEnumerable<P2> Crossings(List<P2> a, List<P2> b)
            {
                for (int i = 0; i + 1 < a.Count; i++) for (int j = 0; j + 1 < b.Count; j++)
                    if (Geo.Cross(a[i], a[i + 1], b[j], b[j + 1], out var at)) yield return at;
            }

            void Transit()
            {
                // the two main roads through the center carry the backbone: buses first, a tram at 25k, a subway under it at 100k
                var axes = corr.Where(x => x.c.kind == "arterial").OrderBy(x => Geo.PolyDist(center, x.pts, out _)).ThenByDescending(x => Geo.Length(x.pts))
                    .Take(4).Where(x => Geo.PolyDist(center, x.pts, out _) < ArterialSpacing * 0.6).ToList();
                var chosen = new List<(Corridor c, List<P2> pts)>();
                foreach (var a in axes) if (chosen.All(c => Geo.Angle(c.pts[1] - c.pts[0], a.pts[1] - a.pts[0]) > 45)) chosen.Add(a);
                int id = 0;
                foreach (var (c, pts) in chosen)
                {
                    var dir = (pts[1] - pts[0]).Norm;
                    var stops = plan.sites.Where(x => x.kind == "roundabout" && x.corridors.Contains(c.id) || x.kind == "station" && Geo.PolyDist(P2.Of(x.at), pts, out _) < 60)
                        .Select(x => P2.Of(x.at)).Concat(new[] { pts[0], pts[pts.Count - 1] }).OrderBy(p => P2.Dot(p - pts[0], dir)).Select(p => p.Geo).ToList();
                    foreach (var (mode, pop) in new[] { ("bus", 0), ("tram", 25000), ("subway", 100000) })
                    {
                        if (pop > target) continue;
                        plan.transit.Add(new PlannedLine { id = "T" + (++id), mode = mode, corridor = c.id, stops = stops, phase = plan.phases[Math.Max(PhaseIdx(c.phase), PhaseAtPop(pop))].id });
                    }
                }
            }

            void Basis()
            {
                plan.goal = goal;
                plan.basis = new PlanBasis
                {
                    population = m.population, wind = windDir.Geo, center = center.Geo, cell = (float)m.cell,
                    bounds = new PlanBounds { min = m.min.Geo, max = new P2(m.min.x + m.w * m.cell, m.min.z + m.h * m.cell).Geo },
                };
                plan.city = m.city;
                for (int p = 0; p < plan.phases.Count; p++)
                {
                    var cells = Cells().Where(k => phaseOf[k] >= 0 && phaseOf[k] <= p && IsHome(role[k])).ToList();
                    plan.phases[p].radius = cells.Count == 0 ? (float?)null : (float)Math.Round(cells.Max(k => P2.Dist(Pos(k), center)) + m.cell / 2);
                }
                notes.Insert(0, $"{plan.districts.Count} districts, {plan.corridors.Count} corridors, {plan.sites.Count} sites for {target:N0} residents; industry {Geo.Compass(windDir)} of the center (downwind)");
            }

            // ---------- helpers ----------
            IEnumerable<int> Cells() { for (int k = 0; k < m.w * m.h; k++) yield return k; }
            P2 Pos(int k) => m.Center(k % m.w, k / m.w);
            P2 Mean(List<int> ks) { double x = 0, z = 0; foreach (int k in ks) { var p = Pos(k); x += p.x; z += p.z; } return new P2(x / ks.Count, z / ks.Count); }
            IEnumerable<(int, int)> N4(int i, int j)
            {
                if (i > 0) yield return (i - 1, j); if (i < m.w - 1) yield return (i + 1, j);
                if (j > 0) yield return (i, j - 1); if (j < m.h - 1) yield return (i, j + 1);
            }
            bool OnMap(P2 p, double margin) => m.Cell(p, out int i, out int j) && passable[m.Index(i, j)]
                && p.x > m.min.x + margin && p.z > m.min.z + margin && p.x < m.min.x + m.w * m.cell - margin && p.z < m.min.z + m.h * m.cell - margin;
            bool IsWater(P2 p) => m.Cell(p, out int i, out int j) && role[m.Index(i, j)] == Role.Water;
        }
    }
}
