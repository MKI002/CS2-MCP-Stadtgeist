using System;
using System.Collections.Generic;
using System.Linq;

namespace ClaudeCity.Geist.Workbench
{
    static class Zone
    {
        public static string Prefab(string type) => type == "industry" ? "Industrial Manufacturing" : type == "office" ? "Office Low" : type == "commercial" ? "EU Commercial Low" : "EU Residential Medium";
        public static double JobsPerCell(string type) => type == "office" ? 5 : type == "industry" ? 3 : type == "commercial" ? 2 : 0;
        /// <summary>The first unlocked plant for a utility (the start of a map has only some).</summary>
        public static string Plant(Snapshot s, string kind)
        {
            var opts = Roads.Plants(kind);
            return opts.FirstOrDefault(o => !s.IsLocked(o)) ?? opts[0];
        }
        public static Step Fill(ZoneBlock b, string type) => new Step("/build/zone", new { zone = type == null ? "None" : Prefab(type), mode = "fill", at = Roads.P(b.X, b.Z), replaceBuilt = false });
    }

    /// <summary>Buildings without water / sewage / power: budget (1), a line from the nearest network with spare capacity
    /// (2), an own plant when the network is far or full (2), a backbone into the district (4), and holding back the zoning
    /// until it's supplied (5).</summary>
    public sealed class UtilityGenerator : IGenerator
    {
        public string Name => "utility";
        public bool Handles(Problem p) => p.Kind == "utilities";

        public IEnumerable<Candidate> Generate(Snapshot s)
        {
            var p = s.Problem;
            foreach (var g in s.Utilities.OrderBy(u => Geo.Dist(u.X, u.Z, p.X, p.Z)).Take(3))
            {
                double dist = Geo.Dist(g.X, g.Z, g.NetX, g.NetZ);
                bool noNet = double.IsNaN(g.NetX);   // empty land: no network of this kind anywhere near
                string line = g.NetPrefab ?? (g.Kind == "power" ? "Low-voltage Line" : g.Kind == "sewage" ? "Small Sewage Pipe" : "Small Water Pipe");
                string svc = g.Kind == "power" ? "Electricity" : "Water & Sewage", metric = "icons." + g.Kind;
                Candidate C(Rung r, string title) => new Candidate { Rung = r, Generator = "utility", Title = title, MeasureX = g.X, MeasureZ = g.Z, MeasureRadius = 500, Effect = new Effect { Metric = metric } };
                if (!noNet && g.Surplus <= 0)
                {
                    var c = C(Rung.Settings, $"raise the {svc} budget (the {g.Kind} network has no spare capacity)");
                    c.Effect.Relief = 0.3; c.Effect.Confidence = 0.4; c.Effect.Reasoning = $"{g.Buildings} buildings lack {g.Kind} and the network has no surplus; more budget raises the plants' output until a new plant is built";
                    c.Steps.Add(new Step("/economy/services", new { service = svc, budget = 120 })); c.Undo.Add(new Step("/economy/services", new { service = svc, budget = 100 }));
                    yield return c;
                }
                if (!noNet)
                {
                    var c = C(Rung.SmallBuild, $"{line} from the {g.Kind} network at ({g.NetX:0},{g.NetZ:0}) to the unserved area ({g.X:0},{g.Z:0})");
                    c.Cost = dist * (g.Kind == "power" ? 40 : 60); c.Reversible = Reversibility.Full;
                    c.Effect.Relief = g.Surplus > 0 ? 0.9 : 0.4; c.Effect.Confidence = 0.6;
                    c.Effect.Reasoning = $"{g.Buildings} buildings have no {g.Kind}; the nearest network is {dist:0} m away" + (g.Surplus > 0 ? $" with {g.Surplus:0} spare" : " but has no spare capacity, so a plant is needed too");
                    var why = dist > 3000 ? "the network is more than 3 km away" : null; if (why != null) { c.Feasible = false; c.WhyNot = why; }
                    c.Steps.Add(new Step("/build/net", new { prefab = line, points = new[] { Roads.P(g.NetX, g.NetZ), Roads.P(g.X, g.Z) } }));
                    c.Reversible = Reversibility.Load;   // ponytail: no undo step (the new entity id is unknown before it exists); the lab restores the safety save
                    yield return c;
                }
                if (noNet || dist > 1500 || g.Surplus <= 0)
                {
                    string plant = Zone.Plant(s, g.Kind);
                    var c = C(Rung.SmallBuild, $"own {plant} for the area ({g.X:0},{g.Z:0})");
                    c.Cost = g.Kind == "power" ? 60000 : 50000; c.Upkeep = 1500; c.Reversible = Reversibility.Full;
                    c.Effect.Relief = noNet ? 0.9 : 0.7; c.Effect.Confidence = 0.45; c.Effect.Reasoning = $"the network is {(noNet ? "not there yet" : g.Surplus <= 0 ? "full" : $"{dist:0} m away")}; a local {plant} supplies the {g.Buildings} buildings directly (placement checks groundwater / shore / wind)";
                    c.Prereqs.Add(Roads.Unlock(s, plant));
                    (string prefab, (double x, double z)? at, string why) spot = noNet ? Sites.For(s, g.Kind, g.X, g.Z, new Dictionary<string, (double x, double z)>()) : (plant, null, null);
                    if (spot.at != null) { plant = spot.prefab; c.Detail = spot.why; }
                    double px = spot.at?.x ?? g.X, pz = spot.at?.z ?? g.Z;
                    c.Steps.Add(PlanPhaseGenerator.OnShore(plant) ? new Step("/build/shore-pump", new { x = Math.Round(px), z = Math.Round(pz), prefab = plant }) : new Step("/build/place", new { prefab = plant, at = Roads.P(px, pz), search = true }));
                    yield return c;
                }
                if (!noNet)
                {
                    string trunk = g.Kind == "power" ? "High-voltage Line" : line;
                    var c = C(Rung.Rebuild, $"{(g.Kind == "power" ? "high-voltage backbone with a transformer" : "trunk main")} into the district at ({g.X:0},{g.Z:0})");
                    c.Cost = dist * (g.Kind == "power" ? 120 : 150) + 30000; c.Reversible = Reversibility.Load;
                    c.Effect.Relief = 0.95; c.Effect.Confidence = 0.55;
                    c.Effect.Reasoning = "a backbone sized for the district's growth instead of a single line, so the next blocks are supplied before they're zoned (road, utilities, services, then zones)";
                    c.Prereqs.Add(Roads.Unlock(s, trunk));
                    c.Steps.Add(new Step("/build/net", new { prefab = trunk, points = new[] { Roads.P(g.NetX, g.NetZ), Roads.P(g.X, g.Z) } }));
                    if (g.Kind == "power") c.Steps.Add(new Step("/build/place", new { prefab = "TransformerStation01", at = Roads.P(g.X, g.Z), search = true }));
                    yield return c;
                }
                var blocks = s.Zones.Where(z => z.Empty > 0 && Geo.Dist(z.X, z.Z, g.X, g.Z) < 600).ToList();
                if (blocks.Count > 0)
                {
                    var c = C(Rung.Removal, $"dezone {blocks.Sum(z => z.Empty)} empty cells around ({g.X:0},{g.Z:0}) until {g.Kind} arrives");
                    c.Reversible = Reversibility.Full;
                    c.Effect.Relief = 0.15; c.Effect.Confidence = 0.5; c.Effect.Reasoning = "stops more households moving in without supply while the network is built; doesn't fix the buildings already there";
                    foreach (var z in blocks) c.Steps.Add(Zone.Fill(z, null));
                    yield return c;
                }
            }
        }
    }

    /// <summary>Too few jobs for the workers (unemployment): taxes (1), zone industry / offices on free road frontage (2),
    /// turn empty housing blocks into offices (4), dezone empty housing so the gap stops growing (5). Never "zone more homes".</summary>
    public sealed class JobsGenerator : IGenerator
    {
        public string Name => "jobs";
        public bool Handles(Problem p) => p.Kind == "jobs";

        public IEnumerable<Candidate> Generate(Snapshot s)
        {
            var p = s.Problem; var L = s.Labor;
            double gap = Math.Max(1, L.Workers * (L.Unemployment - 0.08));
            Candidate C(Rung r, string title) => new Candidate { Rung = r, Generator = "zoning", Title = title, MeasureX = p.X, MeasureZ = p.Z, MeasureRadius = Math.Max(2000, p.Radius), Effect = new Effect { Metric = "economy.unemployment" } };
            {
                var c = C(Rung.Settings, "lower industry and office taxes by 2 points");
                double ind = s.Taxes.TryGetValue("Industrial", out var a) ? a : 10, off = s.Taxes.TryGetValue("Office", out var b) ? b : 10;
                c.Effect.Relief = 0.12; c.Effect.Confidence = 0.4; c.Effect.Reasoning = $"unemployment {L.Unemployment:P0}: lower taxes raise industry/office demand, so more workplaces grow on the zones that exist";
                c.Steps.Add(new Step("/economy/taxes", new { area = "Industrial", rate = ind - 2 })); c.Steps.Add(new Step("/economy/taxes", new { area = "Office", rate = off - 2 }));
                c.Undo.Add(new Step("/economy/taxes", new { area = "Industrial", rate = ind })); c.Undo.Add(new Step("/economy/taxes", new { area = "Office", rate = off }));
                yield return c;
            }
            // free road frontage: segments with nothing along them; industry only where the wind carries it away from homes
            var homes = s.Zones.Where(z => z.Type == "residential").ToList();
            double hx = homes.Count > 0 ? homes.Average(z => z.X) : p.X, hz = homes.Count > 0 ? homes.Average(z => z.Z) : p.Z;
            var free = s.Segs.Where(g => g.Cls <= 1 && g.Homes == 0 && g.Jobs == 0 && !s.Zones.Any(z => Geo.Dist(z.X, z.Z, s.Mid(g).x, s.Mid(g).z) < 60)).ToList();
            var lee = free.Where(g => { var (x, z) = s.Mid(g); return (x - hx) * s.WindX + (z - hz) * s.WindZ > 300; }).ToList();
            foreach (var (type, segs) in new[] { ("industry", lee), ("office", free.Except(lee).ToList()) })
            {
                if (segs.Count == 0) continue;
                double cells = segs.Sum(g => g.Length / 8 * 2 * 4);   // both sides, ~4 cells deep
                var c = C(Rung.SmallBuild, $"zone {type} along {segs.Count} free road segment(s)" + (type == "industry" ? " downwind of the homes" : ""));
                c.Effect.Relief = Math.Min(1, cells * Zone.JobsPerCell(type) / gap); c.Effect.Confidence = 0.45;
                c.Effect.Reasoning = $"{L.Unemployment:P0} unemployed (~{gap:0} jobs short of 8 %); ~{cells:0} {type} cells bring ~{cells * Zone.JobsPerCell(type):0} jobs" + (type == "industry" ? ", in the lee so smoke drifts away from homes" : "");
                c.Steps.Add(new Step("/build/zone/road", new { zone = Zone.Prefab(type), segments = segs.Select(g => g.Id).ToArray(), side = "both", force = true }));
                yield return c;
            }
            var empty = homes.Where(z => z.Empty >= 4).OrderByDescending(z => z.Empty).Take(6).ToList();
            if (empty.Count > 0)
            {
                int cells = empty.Sum(z => z.Empty);
                var c = C(Rung.Rebuild, $"rezone {empty.Count} half-empty housing block(s) ({cells} empty cells) to offices");
                c.Effect.Relief = Math.Min(1, cells * Zone.JobsPerCell("office") / gap); c.Effect.Confidence = 0.4; c.Reversible = Reversibility.Full;
                c.Effect.Reasoning = $"{cells} housing cells stand empty while {L.Unemployment:P0} are unemployed; as offices they become ~{cells * 5} jobs next to the workers (built houses keep their zoning)";
                foreach (var z in empty) c.Steps.Add(Zone.Fill(z, "office"));
                yield return c;
                var d = C(Rung.Removal, $"dezone the {cells} empty housing cells");
                d.Effect.Relief = 0.1; d.Effect.Confidence = 0.5; d.Reversible = Reversibility.Full;
                d.Effect.Reasoning = "no new households move in until jobs catch up; slows the problem, doesn't solve it";
                foreach (var z in empty) d.Steps.Add(Zone.Fill(z, null));
                yield return d;
            }
        }
    }

    /// <summary>Industry without inputs: extractor on the resource (2), cargo terminal at the outside rail / port (3),
    /// re-specialise the starving blocks (4), dezone what can't be supplied (5).</summary>
    public sealed class InputsGenerator : IGenerator
    {
        public string Name => "inputs";
        public bool Handles(Problem p) => p.Kind == "inputs";

        public IEnumerable<Candidate> Generate(Snapshot s)
        {
            var p = s.Problem;
            foreach (var sh in s.Shortages.OrderByDescending(x => x.Buildings).Take(2))
            {
                Candidate C(Rung r, string gen, string title) => new Candidate { Rung = r, Generator = gen, Title = title, MeasureX = sh.X, MeasureZ = sh.Z, MeasureRadius = 800, Effect = new Effect { Metric = "icons.noInputs" } };
                if (sh.SiteX != null)
                {
                    var c = C(Rung.SmallBuild, "extractor", $"{sh.Extractor ?? sh.Resource + " extractor"} on the {sh.Resource} at ({sh.SiteX:0},{sh.SiteZ:0})");
                    c.Cost = 80000; c.Effect.Relief = 0.6; c.Effect.Confidence = 0.5; c.Reversible = Reversibility.Full;
                    c.Effect.Reasoning = $"{sh.Buildings} factories lack {sh.Resource} and only {sh.LocalProducers} produce it locally; the map has {sh.Resource} at ({sh.SiteX:0},{sh.SiteZ:0})";
                    c.Steps.Add(new Step("/build/place", new { prefab = sh.Extractor ?? sh.Resource, at = Roads.P(sh.SiteX.Value, sh.SiteZ.Value), search = true }));
                    yield return c;
                }
                if (!sh.CargoTerminal && (sh.OutsideRail || sh.OutsideShip))
                {
                    string t = sh.OutsideRail ? "CargoTrainTerminal01" : "CargoHarbor01";
                    var c = C(Rung.NetworkAdd, "cargo", $"{t} for the industry at ({sh.X:0},{sh.Z:0})");
                    c.Cost = 250000; c.Upkeep = 5000; c.Effect.Relief = 0.55; c.Effect.Confidence = 0.4; c.Reversible = Reversibility.Full;
                    c.Effect.Reasoning = $"{sh.Resource} has to be imported and comes by truck only; a {t} connected to the outside {(sh.OutsideRail ? "rail" : "sea route")} brings it in bulk next to the factories";
                    c.Prereqs.Add(Roads.Unlock(s, t));
                    c.Steps.Add(new Step("/build/place", new { prefab = t, at = Roads.P(sh.X, sh.Z), search = true }));
                    yield return c;
                }
                var starving = s.Zones.Where(z => z.Type == "industry" && Geo.Dist(z.X, z.Z, sh.X, sh.Z) < 700).ToList();
                if (starving.Count > 0)
                {
                    var c = C(Rung.Rebuild, "zoning", $"rezone {starving.Count} starving industry block(s) near ({sh.X:0},{sh.Z:0}) to offices");
                    c.Effect.Relief = 0.5; c.Effect.Confidence = 0.35; c.Reversible = Reversibility.Load;
                    c.Effect.Reasoning = $"these blocks need {sh.Resource} the city can't supply; offices need no goods and keep the jobs (factories already built are replaced over time)";
                    foreach (var z in starving) c.Steps.Add(new Step("/build/zone", new { zone = Zone.Prefab("office"), mode = "fill", at = Roads.P(z.X, z.Z), replaceBuilt = true }));
                    yield return c;
                    var d = C(Rung.Removal, "zoning", $"dezone the {starving.Count} starving industry block(s)");
                    d.Effect.Relief = 0.4; d.Effect.Confidence = 0.35; d.Reversible = Reversibility.Load;
                    foreach (var z in starving) { d.Buildings.Add(z.Id); d.JobsLost += z.Jobs; }
                    d.Effect.Reasoning = "factories that will never get their inputs only produce icons and abandonment; freeing the land lets something that works grow";
                    foreach (var z in starving) d.Steps.Add(new Step("/build/zone", new { zone = "None", mode = "fill", at = Roads.P(z.X, z.Z), replaceBuilt = true }));
                    yield return d;
                }
            }
        }
    }

    /// <summary>Homes in industrial smoke or noise: tree buffer (2), rezone the edge housing to offices as a buffer (4),
    /// remove the industry that causes it (5).</summary>
    public sealed class NuisanceGenerator : IGenerator
    {
        public string Name => "nuisance";
        public bool Handles(Problem p) => p.Kind == "nuisance";

        public IEnumerable<Candidate> Generate(Snapshot s)
        {
            var p = s.Problem;
            var hit = s.Zones.Where(z => z.Type == "residential" && (z.InPlume || z.Noise > 0.3) && Geo.Dist(z.X, z.Z, p.X, p.Z) < Math.Max(600, p.Radius)).ToList();
            var src = s.Zones.Where(z => z.Type == "industry" && Geo.Dist(z.X, z.Z, p.X, p.Z) < Math.Max(900, p.Radius * 1.5)).ToList();
            if (hit.Count == 0 || src.Count == 0) yield break;
            double hx = hit.Average(z => z.X), hz = hit.Average(z => z.Z), ix = src.Average(z => z.X), iz = src.Average(z => z.Z);
            int homes = hit.Sum(z => z.Homes);
            Candidate C(Rung r, string title) => new Candidate { Rung = r, Generator = "zoning", Title = title, MeasureX = hx, MeasureZ = hz, MeasureRadius = 600, Effect = new Effect { Metric = "icons.noise" } };
            {
                var c = C(Rung.SmallBuild, $"tree belt between the industry ({ix:0},{iz:0}) and the homes ({hx:0},{hz:0})");
                c.Cost = 15000; c.Reversible = Reversibility.Full; c.Generator = "landscape";
                c.Effect.Relief = 0.25; c.Effect.Confidence = 0.35; c.Effect.Reasoning = $"{homes} households in {hit.Count} block(s) get noise/smoke from the industry next door; trees damp noise a little, not smoke";
                double mx = (hx + ix) / 2, mz = (hz + iz) / 2, dx = -(iz - hz), dz = ix - hx, l = Math.Max(1, Math.Sqrt(dx * dx + dz * dz));
                c.Steps.Add(new Step("/build/trees", new { points = new[] { Roads.P(mx - dx / l * 150, mz - dz / l * 150), Roads.P(mx + dx / l * 150, mz + dz / l * 150) }, mode = "row" }));
                yield return c;
            }
            {
                var edge = hit.OrderBy(z => Geo.Dist(z.X, z.Z, ix, iz)).Take(3).ToList();
                var c = C(Rung.Rebuild, $"rezone the {edge.Count} housing block(s) closest to the industry to offices (buffer)");
                c.Reversible = Reversibility.Load; c.HomesLost = edge.Sum(z => z.Homes);
                c.Effect.Relief = 0.6; c.Effect.Confidence = 0.5; c.Effect.Reasoning = "offices don't mind noise and smoke; the homes behind them get the distance the plan's buffer rule asks for (~300 m)";
                foreach (var z in edge) c.Steps.Add(new Step("/build/zone", new { zone = Zone.Prefab("office"), mode = "fill", at = Roads.P(z.X, z.Z), replaceBuilt = true }));
                yield return c;
            }
            {
                var near = src.OrderBy(z => Geo.Dist(z.X, z.Z, hx, hz)).Take(3).ToList();
                var c = C(Rung.Removal, $"remove the {near.Count} industry block(s) next to the homes");
                c.Reversible = Reversibility.Load; c.JobsLost = near.Sum(z => z.Jobs); c.Buildings.AddRange(near.Select(z => z.Id));
                c.Effect.Relief = 0.85; c.Effect.Confidence = 0.55; c.Effect.Reasoning = $"the source goes: {c.JobsLost} jobs move to industry zoned in the lee elsewhere; only worth it when the plan has that land";
                foreach (var z in near) c.Steps.Add(new Step("/build/zone", new { zone = "None", mode = "fill", at = Roads.P(z.X, z.Z), replaceBuilt = true }));
                yield return c;
            }
        }
    }

    /// <summary>A jam at the city's highway entrance: a second highway connection elsewhere (3) so not all traffic of the
    /// city uses one ramp. Picks a highway segment far from the jam with a city road close to it.</summary>
    public sealed class HighwayAccessGenerator : IGenerator
    {
        public string Name => "highway-access";
        public bool Handles(Problem p) => p.Kind == "traffic" || p.Kind == "junction";

        public IEnumerable<Candidate> Generate(Snapshot s)
        {
            var hot = new Hot(s); var p = s.Problem;
            bool entrance = hot.Segs.Select(s.S).Any(g => g.Cls >= 3) || hot.Nodes.Any(n => s.At(n).Any(g => g.Cls >= 3));
            if (!entrance) yield break;
            var best = s.Segs.Where(g => g.Cls >= 3 && !hot.Segs.Contains(g.Id))
                .Select(g => { var (x, z) = s.Mid(g); var road = Geo.Nearest(s, x, z, n => s.At(n.Id).All(e => e.Cls < 3) && s.At(n.Id).Any(e => e.Cls >= 1)); return (g, x, z, road, d: road == null ? 1e9 : Geo.Dist(road.X, road.Z, x, z), far: Geo.Dist(x, z, p.X, p.Z)); })
                .Where(t => t.far >= 800 && t.d <= 700).OrderBy(t => t.d).FirstOrDefault();
            if (best.g == null) yield break;
            var c = new Candidate
            {
                Rung = Rung.NetworkAdd, Generator = "interchange", Title = $"second highway connection: diamond at ({best.x:0},{best.z:0}) linked to the city at ({best.road.X:0},{best.road.Z:0})",
                Cost = 450000 + best.d * Roads.CostPerM(1), Reversible = Reversibility.Load, MeasureX = p.X, MeasureZ = p.Z, MeasureRadius = Math.Max(800, p.Radius * 2), Touches = { best.road.Id },
            };
            c.Effect = new Effect { Relief = 0.5, Confidence = 0.45, Reasoning = $"the jam sits at the highway entrance, so every car into or out of this part of the city uses one ramp; a second connection {best.far:0} m away splits that load" };
            // the road crosses over the highway and goes on 150 m, so the interchange has a real crossing to work with
            double ux = best.x - best.road.X, uz = best.z - best.road.Z, ul = Math.Max(1, Math.Sqrt(ux * ux + uz * uz));
            c.Steps.Add(new Step("/build/net", new { prefab = "Medium Road", points = new[] { Roads.P(best.road), Roads.P(best.x - ux / ul * 60, best.z - uz / ul * 60), Roads.P(best.x + ux / ul * 150, best.z + uz / ul * 150) }, elevations = new[] { 0, 10, 0 } }));
            c.Steps.Add(new Step("/build/interchange", new { type = "diamond", at = Roads.P(best.x, best.z) }));
            yield return c;
        }
    }

    /// <summary>Stops nobody serves: one bus line through them, stops and line as one experiment (2); move the stragglers
    /// onto the street of the others so one route reaches them in order (4); remove the ones no line can use (5).</summary>
    public sealed class StopsGenerator : IGenerator
    {
        public string Name => "transit";
        public bool Handles(Problem p) => p.Kind == "transit";

        public IEnumerable<Candidate> Generate(Snapshot s)
        {
            var p = s.Problem;
            var unused = s.Stops.Where(x => x.Line == null && Geo.Dist(x.X, x.Z, p.X, p.Z) <= Math.Max(800, p.Radius)).ToList();
            if (unused.Count == 0) yield break;
            // nearest-neighbour order from the westmost stop: the order the route tool clicks them
            var order = new List<Stop> { unused.OrderBy(x => x.X).First() };
            while (order.Count < unused.Count) { var l = order[order.Count - 1]; order.Add(unused.Except(order).OrderBy(x => Geo.Dist(x.X, x.Z, l.X, l.Z)).First()); }
            Candidate C(Rung r, string title) => new Candidate { Rung = r, Generator = "transit", Title = title, MeasureX = p.X, MeasureZ = p.Z, MeasureRadius = Math.Max(800, p.Radius), Effect = new Effect { Metric = "icons.stops" } };
            {
                var c = C(Rung.SmallBuild, $"bus line through the {order.Count} unused stops");
                c.Effect.Relief = 0.8; c.Effect.Confidence = 0.5; c.Upkeep = 1200; c.Reversible = Reversibility.Full;
                c.Effect.Reasoning = $"{order.Count} stops have no line; one loop through them in street order serves them; stops and line are one experiment, so a line the tool can't route is rolled back as a whole";
                c.Prereqs.Add(new Prereq { Kind = "building", What = "Bus Depot", Met = s.Services.Any(x => x.Kind == "bus depot"), How = "place a Bus Depot first" });
                c.Steps.Add(new Step("/transit/line", new { prefab = "Bus Line", stops = order.Select(x => x.Id).ToArray(), skipUnreachable = false, name = "Geist stops " + p.Id }));
                c.Reversible = Reversibility.Load;   // ponytail: no undo step (the new entity id is unknown before it exists); the lab restores the safety save
                yield return c;
            }
            // stragglers: stops far off the cluster the others form
            double mx = order.Average(x => x.X), mz = order.Average(x => x.Z), typical = order.Average(o => Geo.Dist(o.X, o.Z, mx, mz));
            var strag = order.Where(x => Geo.Dist(x.X, x.Z, mx, mz) > Math.Max(250, typical * 1.5)).ToList();
            if (strag.Count > 0)
            {
                var c = C(Rung.Rebuild, $"move {strag.Count} straggling stop(s) next to the others");
                c.Effect.Relief = 0.5; c.Effect.Confidence = 0.4; c.Reversible = Reversibility.Full;
                c.Effect.Reasoning = "stops far off the street the others line up on force detours the route tool fails on; moved next to it, one line reaches all in order";
                var to = Geo.Nearest(s, mx, mz);
                foreach (var x in strag) { c.Steps.Add(new Step("/build/move", new { id = x.Id, to = to != null ? Roads.P(to) : Roads.P(mx, mz), search = true })); c.Undo.Add(new Step("/build/move", new { id = x.Id, to = Roads.P(x.X, x.Z) })); }
                yield return c;
            }
            {
                var c = C(Rung.Removal, $"remove the {unused.Count} unused stop(s)");
                c.Effect.Relief = 1; c.Effect.Confidence = 0.6; c.Reversible = Reversibility.Full;
                c.Effect.Reasoning = "a stop no line uses costs upkeep and clutters the street; better none until the transit plan puts a line here";
                c.Steps.Add(new Step("/build/bulldoze", new { targets = unused.Select(x => x.Id).ToArray() }));
                foreach (var x in unused) c.Undo.Add(new Step("/build/place", new { prefab = x.Prefab, at = Roads.P(x.X, x.Z) }));
                yield return c;
            }
        }
    }
}
