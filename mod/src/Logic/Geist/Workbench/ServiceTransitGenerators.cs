using System;
using System.Collections.Generic;
using System.Linq;

namespace ClaudeCity.Geist.Workbench
{
    /// <summary>
    /// A service that can't keep up (backlog, slow response): budget (1), upgrade or a second site where the unserved
    /// demand is (2), a second exit when its vehicles leave into a jam (3), moving it with the Move tool (4).
    /// </summary>
    public sealed class ServiceGenerator : IGenerator
    {
        public string Name => "service";
        public bool Handles(Problem p) => p.Kind == "service";

        public IEnumerable<Candidate> Generate(Snapshot s)
        {
            var p = s.Problem;
            var site = s.Services.FirstOrDefault(x => x.Id == p.ServiceId)
                ?? s.Services.Where(x => p.ServiceKind == null || x.Kind == p.ServiceKind).OrderBy(x => Geo.Dist(x.X, x.Z, p.X, p.Z)).FirstOrDefault();
            if (site == null) yield break;
            var dem = s.Demand.Where(d => d.Kind == null || d.Kind == site.Kind).ToList();
            double need = Math.Max(site.Usage + site.Backlog, dem.Sum(d => d.Amount));
            double gap = Math.Max(1, need - site.Capacity);
            string at = $"{site.Kind} {site.Id} ({site.X:0},{site.Z:0})";
            Candidate C(Rung r, string gen, string title) => new Candidate { Rung = r, Generator = gen, Title = title, MeasureX = site.X, MeasureZ = site.Z, MeasureRadius = 1500, Effect = new Effect { Metric = "service.backlog." + site.Kind } };

            // 1. budget
            if (site.Budget < 120)
            {
                var c = C(Rung.Settings, "budget", $"raise the {site.Kind} budget to 120%");
                c.Effect.Relief = Math.Min(1, site.Capacity * (120 - site.Budget) / 100 / gap); c.Effect.Confidence = 0.4;
                c.Effect.Reasoning = $"more budget means more vehicles / staff on the same buildings (+{(120 - site.Budget):0}% of {site.Capacity:0}) against a gap of {gap:0}; costs upkeep city-wide";
                c.Upkeep = site.Cost * 0.002 * (120 - site.Budget);
                c.Steps.Add(new Step("/economy/services", new { service = site.Kind, budget = 120 }));
                c.Undo.Add(new Step("/economy/services", new { service = site.Kind, budget = site.Budget }));
                yield return c;
            }
            // 2. upgrades on the existing building
            foreach (var u in site.Upgrades.OrderByDescending(u => u.Adds).Take(2))
            {
                // an upgrade that needs the lots beside the building means clearing them: that's a rebuild, not a small build
                var c = C(u.NeedsLand ? Rung.Rebuild : Rung.SmallBuild, u.NeedsLand ? "service-solve" : "service-expand", u.NeedsLand ? $"clear the lots beside {at} and install {u.Prefab}" : $"install {u.Prefab} on {at}");
                c.Cost = u.Cost; c.Reversible = Reversibility.Full;
                c.Effect.Relief = Math.Min(1, u.Adds / gap); c.Effect.Confidence = 0.6;
                c.Effect.Reasoning = $"adds {u.Adds:0} capacity to a building {need:0} people/units need and that has {site.Capacity:0}" + (u.NeedsLand ? "; it needs free land beside the building (service/solve checks what's in the way)" : "");
                c.Prereqs.Add(Roads.Unlock(s, u.Prefab));
                c.Steps.Add(u.NeedsLand ? new Step("/build/service/solve", new { building = site.Id }) : new Step("/build/upgrade", new { building = site.Id, prefab = u.Prefab }));
                if (u.NeedsLand) c.Reversible = Reversibility.Load;
                c.Reversible = Reversibility.Load;   // ponytail: no undo step (the new entity id is unknown before it exists); the lab restores the safety save
                yield return c;
            }
            // where the demand is that this site serves badly: weighted centroid of demand farther than 1 km
            var far = dem.Where(d => Geo.Dist(d.X, d.Z, site.X, site.Z) > 1000).ToList();
            double farAmt = far.Sum(d => d.Amount), allAmt = Math.Max(1, dem.Sum(d => d.Amount));
            (double x, double z) cen = farAmt > 0 ? (far.Sum(d => d.X * d.Amount) / farAmt, far.Sum(d => d.Z * d.Amount) / farAmt) : (site.X, site.Z);
            (double x, double z) all = (dem.Sum(d => d.X * d.Amount) / allAmt, dem.Sum(d => d.Z * d.Amount) / allAmt);
            if (need > site.Capacity)
            {
                bool farOff = farAmt >= 0.25 * allAmt;
                if (!farOff) cen = all;
                var c = C(Rung.SmallBuild, "service-second", $"second {site.Kind} ({site.Prefab}) near ({cen.x:0},{cen.z:0})");
                c.Cost = site.Cost; c.Upkeep = site.Cost * 0.05; c.Reversible = Reversibility.Full;
                c.Effect.Relief = Math.Min(1, Math.Min(site.Capacity, farOff ? farAmt : gap) / gap); c.Effect.Confidence = farOff ? 0.55 : 0.5;
                c.Effect.Reasoning = farOff ? $"{farAmt / allAmt:P0} of the demand ({farAmt:0}) lives more than 1 km away around ({cen.x:0},{cen.z:0}); a second site there serves it directly and frees the first one"
                    : $"the area needs {need:0} and this site has {site.Capacity:0}; a second building closes the gap of {gap:0} when upgrades can't";
                c.Steps.Add(new Step("/build/place", new { prefab = site.Prefab, at = Roads.P(cen.x, cen.z), search = true }));
                c.MeasureX = cen.x; c.MeasureZ = cen.z;
                yield return c;
            }
            // 3. its vehicles leave into a jam: a second exit onto a free road
            var acc = s.S(site.AccessSeg);
            if (acc != null && acc.SpeedRatio < 0.5)
            {
                var exit = Geo.Nearest(s, site.X, site.Z, n => n.Id != acc.A && n.Id != acc.B && s.At(n.Id).All(g => g.SpeedRatio >= 0.7) && s.At(n.Id).Any(g => g.Cls >= 1));
                var c = C(Rung.NetworkAdd, "service-exit", $"second exit for {at} away from jammed {acc.Id}");
                if (exit == null || Geo.Dist(exit.X, exit.Z, site.X, site.Z) > 600) { c.Feasible = false; c.WhyNot = "no free-flowing collector within 600 m"; }
                else
                {
                    var pts = new List<(double, double)> { (site.X, site.Z), (exit.X, exit.Z) };
                    var why = Roads.Problem(s, pts, 12); if (why != null && !why.Contains(site.Id)) { c.Feasible = false; c.WhyNot = why; }
                    c.Cost = Geo.Dist(exit.X, exit.Z, site.X, site.Z) * Roads.CostPerM(0);
                    c.Steps.Add(new Step("/build/net", new { prefab = "Small Road", points = new[] { Roads.P(site.X, site.Z), Roads.P(exit) }, connectFrom = site.Id }));
                    c.Reversible = Reversibility.Load;   // ponytail: no undo step (the new entity id is unknown before it exists); the lab restores the safety save
                }
                c.Effect.Relief = 0.4; c.Effect.Confidence = 0.4;
                c.Effect.Reasoning = $"its access road {acc.Id} runs at {acc.SpeedRatio:P0} of free speed, so vehicles sit in traffic before they reach anyone; the cause is the road, not the building";
                yield return c;
            }
            // 4. move it to where the demand is
            double moveGain = Geo.Dist(site.X, site.Z, all.x, all.z);
            if (moveGain > 600)
            {
                var c = C(Rung.Rebuild, "service-move", $"move {at} to ({all.x:0},{all.z:0})");
                c.Cost = site.Cost * 0.1; c.Reversible = Reversibility.Full;
                c.Effect.Relief = Math.Min(0.8, moveGain / 2500) * (1 - Math.Min(1, gap / need));   // moving shortens trips, it adds no capacity c.Effect.Confidence = 0.45;
                c.Effect.Reasoning = $"the demand it serves is centred {moveGain:0} m away at ({all.x:0},{all.z:0}); with the Move tool it keeps its upgrades and drives much shorter trips";
                c.Steps.Add(new Step("/build/move", new { id = site.Id, to = Roads.P(all.x, all.z), search = true }));
                c.Undo.Add(new Step("/build/move", new { id = site.Id, to = Roads.P(site.X, site.Z) }));
                c.MeasureX = all.x; c.MeasureZ = all.z;
                yield return c;
            }
            // 5. replace by the bigger variant on the same lot (demolish, then place)
            if (site.BiggerPrefab != null)
            {
                var c = C(Rung.Removal, "service-replace", $"replace {at} by a {site.BiggerPrefab} on the same site");
                c.Cost = site.BiggerCost; c.Reversible = Reversibility.Load; c.Protected.Add(site.Id);
                c.Effect.Relief = Math.Min(1, (site.BiggerCapacity - site.Capacity) / gap); c.Effect.Confidence = 0.5;
                c.Effect.Reasoning = $"the {site.BiggerPrefab} holds {site.BiggerCapacity:0} instead of {site.Capacity:0}; worth it when the old building can't grow (no room for upgrades) and a second site has no land";
                c.Steps.Add(new Step("/build/bulldoze", new { targets = new[] { site.Id }, allowDemolish = true }));
                c.Steps.Add(new Step("/build/place", new { prefab = site.BiggerPrefab, at = Roads.P(site.X, site.Z), search = true }));
                yield return c;
            }
            // 5. replace: a new one where the demand is, then demolish the old site (when moving can't keep it whole)
            if (moveGain > 600)
            {
                var c = C(Rung.Removal, "service-replace", $"replace {at} by a new {site.Prefab} near ({all.x:0},{all.z:0}) and demolish the old one");
                c.Cost = site.Cost; c.Reversible = Reversibility.None;
                c.Protected.Add(site.Id);   // a service building: demolishing it is the protected kind
                c.Effect.Relief = Math.Min(0.85, moveGain / 2200) * (1 - Math.Min(1, gap / need)); c.Effect.Confidence = 0.4;
                c.Effect.Reasoning = $"same gain as moving it ({moveGain:0} m closer to the demand), for buildings the Move tool can't relocate (no room for the whole lot there); the old site is only demolished after the new one runs";
                c.Steps.Add(new Step("/build/place", new { prefab = site.Prefab, at = Roads.P(all.x, all.z), search = true }));
                c.Steps.Add(new Step("/build/bulldoze", new { targets = new[] { site.Id }, allowDemolish = true }));
                c.MeasureX = all.x; c.MeasureZ = all.z;
                yield return c;
            }
        }
    }

    /// <summary>
    /// Public transport as a traffic fix: more vehicles on a line already along the busiest trip bundle (1), a new bus
    /// line with stops along it (2), tram tracks on a wide road it uses (4).
    /// </summary>
    public sealed class TransitGenerator : IGenerator
    {
        public string Name => "transit";
        public bool Handles(Problem p) => p.Kind == "traffic" || p.Kind == "transit";

        public IEnumerable<Candidate> Generate(Snapshot s)
        {
            var hot = new Hot(s); var p = s.Problem;
            var bundles = s.Routes.Where(r => hot.Uses(s, r) && r.Segs.Count >= 2)
                .GroupBy(r => (r.FromArea ?? $"{Math.Round(r.FromX / 500)},{Math.Round(r.FromZ / 500)}") + ">" + (r.ToArea ?? $"{Math.Round(r.ToX / 500)},{Math.Round(r.ToZ / 500)}"))
                .Select(g => (key: g.Key, vph: g.Sum(r => r.Vph), main: g.OrderByDescending(r => r.Vph).First()))
                .Where(b => b.vph >= 300 && Geo.Time(s, b.main.Segs) > 0 && b.main.Segs.Sum(id => s.S(id).Length) >= 1200)
                .OrderByDescending(b => b.vph).Take(2).ToList();
            foreach (var b in bundles)
            {
                var segs = b.main.Segs; double len = segs.Sum(id => s.S(id).Length);
                var line = s.Lines.Select(l => (l, cover: segs.Count(l.Segs.Contains) / (double)segs.Count)).Where(x => x.cover >= 0.6).OrderByDescending(x => x.cover).FirstOrDefault().l;
                if (line != null)
                {
                    double load = line.Riders / Math.Max(1, line.Vehicles * line.CapacityPerVehicle);
                    var c = new Candidate { Rung = Rung.Settings, Title = $"more vehicles on {line.Id} ({line.Vehicles} -> {line.Vehicles + Math.Max(2, line.Vehicles / 2)})", MeasureX = p.X, MeasureZ = p.Z, MeasureRadius = p.Radius * 2 };
                    c.Effect = new Effect { Relief = hot.Relief(b.vph * (load > 0.8 ? 0.12 : 0.05)), Confidence = 0.35, Reasoning = $"{line.Id} already runs along the {b.key} trips ({b.vph:0} veh/h) and is {load:P0} full; a shorter wait moves some drivers onto it" };
                    c.Upkeep = Math.Max(2, line.Vehicles / 2) * 400;
                    c.Steps.Add(new Step("/transit/line/set", new { id = line.Id, vehicles = line.Vehicles + Math.Max(2, line.Vehicles / 2) }));
                    c.Undo.Add(new Step("/transit/line/set", new { id = line.Id, vehicles = line.Vehicles }));
                    yield return c;
                    continue;
                }
                // stops every ~450 m at junctions along the trip
                var nodes = Geo.NodesOf(s, segs); var stops = new List<Node> { s.N(nodes[0]) }; double acc = 0;
                for (int i = 1; i < nodes.Count; i++) { acc += s.S(segs[i - 1]).Length; if (acc >= 450 || i == nodes.Count - 1) { stops.Add(s.N(nodes[i])); acc = 0; } }
                {
                    var c = new Candidate { Rung = Rung.SmallBuild, Title = $"bus line for the {b.key} trips ({stops.Count} stops, {len:0} m)", Cost = stops.Count * 2 * 1500, Upkeep = 3 * 400, MeasureX = p.X, MeasureZ = p.Z, MeasureRadius = p.Radius * 2 };
                    c.Effect = new Effect { Relief = hot.Relief(b.vph * 0.15), Confidence = 0.35, Reasoning = $"{b.vph:0} veh/h make the same {len:0} m trip through the hotspot; a direct bus usually takes 10-20 % of such a bundle off the road" };
                    c.Prereqs.Add(new Prereq { Kind = "building", What = "Bus Depot", Met = s.Services.Any(x => x.Kind == "bus depot"), How = "place a Bus Depot first" });
                    foreach (var st in stops) c.Steps.Add(new Step("/build/place", new { prefab = "EU_BusStop01", at = Roads.P(st), search = true }));
                    c.Steps.Add(new Step("/transit/line", new { prefab = "Bus Line", points = stops.Select(Roads.P).ToArray(), name = "Geist " + b.key }));
                    c.Reversible = Reversibility.Load;   // ponytail: no undo step (the new entity id is unknown before it exists); the lab restores the safety save
                    yield return c;
                }
                var wide = segs.Select(s.S).Where(g => g.Cls == 2 && g.Lanes >= 4).ToList();
                if (wide.Sum(g => g.Length) >= 0.5 * len)
                {
                    var c = new Candidate { Rung = Rung.Rebuild, Title = $"tram on the {wide.Count} wide segment(s) of the {b.key} trips", Cost = wide.Sum(g => g.Length) * 250, Upkeep = 3 * 800, Reversible = Reversibility.Load, MeasureX = p.X, MeasureZ = p.Z, MeasureRadius = p.Radius * 2 };
                    c.Effect = new Effect { Relief = hot.Relief(b.vph * 0.25), Confidence = 0.3, Reasoning = $"the trips run {wide.Sum(g => g.Length) / len:P0} of their way on large roads; tracks in the road carry far more than buses without new land" };
                    c.Prereqs.Add(Roads.Unlock(s, "Double Tram Track"));
                    c.Prereqs.Add(new Prereq { Kind = "building", What = "Tram Depot", Met = s.Services.Any(x => x.Kind == "tram depot"), How = "place a Tram Depot first" });
                    c.Steps.Add(new Step("/build/net/replace", new { prefab = "Double Tram Track", segments = wide.Select(g => g.Id).ToArray() }));
                    yield return c;
                }
            }
        }
    }

    public static class Generators
    {
        /// <summary>The pure generators (offline and in game). The game adds the existing planners (Game/LegacyGenerators.cs).</summary>
        public static List<IGenerator> Pure() => new List<IGenerator>
        {
            new JunctionGenerator(), new TrafficModGenerator(), new SourceDiversionGenerator(), new HierarchyGenerator(), new RemovalGenerator(),
            new ServiceGenerator(), new TransitGenerator(), new HighwayAccessGenerator(),
            new UtilityGenerator(), new JobsGenerator(), new InputsGenerator(), new NuisanceGenerator(), new StopsGenerator(), new PlanPhaseGenerator(),
        };
    }
}
