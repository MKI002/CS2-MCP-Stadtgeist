using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Actions;
using ClaudeCity.Core;

namespace ClaudeCity.Geist.Workbench
{
    /// <summary>
    /// What the autopilot's timed jobs did (autoDistricts, auditFixes), now on demand for the board's issues
    /// zoning:undistricted, utilities:dangling-network and services:no-road-access. Rung 2, calling exactly the old
    /// endpoints with the old limits (districts only from 150 undistricted cells; access once per building per load).
    /// </summary>
    public sealed class HousekeepingGenerator : IGenerator
    {
        public string Name => "housekeeping";
        public bool Handles(Problem p) => p.Kind.StartsWith("housekeeping:");

        public IEnumerable<Candidate> Generate(Snapshot s)
        {
            var p = s.Problem;
            Candidate C(string gen, string title) => new Candidate
            {
                Rung = Rung.SmallBuild, Generator = gen, Title = title, MeasureX = p.X, MeasureZ = p.Z, MeasureRadius = System.Math.Max(300, p.Radius),
                Reversible = Reversibility.Full, Effect = new Effect { Metric = "icons", Confidence = 0.8 },
            };
            switch (p.Kind)
            {
                case "housekeeping:undistricted":
                {
                    var cells = DistrictAutoActions.Undistricted(out var centre);
                    var c = C("district-auto", $"districts for {cells.Count} zoned cells outside any district");
                    if (cells.Count < AutoPilot.AutoDistrictMinCells) { c.Feasible = false; c.WhyNot = $"only {cells.Count} undistricted cells (the autopilot waited for {AutoPilot.AutoDistrictMinCells})"; }
                    else if (DistrictAutoActions.Plans(cells, centre, 1, 80, 0.3f, DistrictAutoActions.Avoid).Count == 0) { c.Feasible = false; c.WhyNot = "no new district or extension fits (too little built-up land in one piece)"; }
                    c.Effect.Relief = 1; c.Effect.Metric = "zoning.undistricted";
                    c.Effect.Reasoning = "built-up land without a district gets no district policies and no name in the overlay; /build/district/auto draws named districts with fitting policies (max 3 per run)";
                    c.Steps.Add(new Step("/build/district/auto", new { }));
                    yield return c;
                    break;
                }
                case "housekeeping:dangling":
                {
                    int n = PipeCleanup.Dangling().Count;
                    var c = C("pipes-cleanup", $"remove {n} dangling pipe / cable piece(s)");
                    if (n == 0) { c.Feasible = false; c.WhyNot = "nothing dangling right now"; }
                    c.Effect.Relief = 1; c.Effect.Metric = "icons";
                    c.Effect.Reasoning = "pipe and cable ends that connect to nothing (left over from aborted builds) show warning icons and cost upkeep";
                    c.Steps.Add(new Step("/build/pipes/cleanup", new { }));
                    yield return c;
                    break;
                }
                case "housekeeping:dev-points":
                {
                    // one candidate per node buyable now; Claude picks what the city needs next (playtest feedback)
                    var nodes = Build.Upkeep.Buyable(out int pts);
                    foreach (var n in nodes.Take(6))
                    {
                        var c = C("devtree", $"spend {n.cost} of {pts} development points on {n.node} ({n.service})");
                        c.Rung = Rung.Settings; c.Reversible = Reversibility.None; c.Effect.Relief = 1; c.Effect.Metric = "progression.points"; c.Effect.Confidence = 1;
                        c.Effect.Reasoning = "points lying unspent help nobody; every node is a permanent bonus or unlock for its service";
                        c.Steps.Add(new Step("/progression/devtree/unlock", new { node = n.node }));
                        yield return c;
                    }
                    if (nodes.Count == 0) yield return new Candidate { Rung = Rung.Settings, Generator = "devtree", Title = "spend development points", Feasible = false, WhyNot = pts == 0 ? "no points" : $"{pts} point(s), but no node is affordable or unlocked yet", Effect = new Effect { Reasoning = "nothing to buy" } };
                    break;
                }
                case "housekeeping:half-zoned":
                {
                    var hz = Actions.ZoneComplete.HalfZoned(new Unity.Mathematics.float2((float)p.X, (float)p.Z), 200f);
                    var c = C("zone-complete", $"finish {hz.Count} half-zoned block(s) around ({p.X:0},{p.Z:0}): {hz.Sum(h => h.empty.Count)} empty cells");
                    if (hz.Count == 0) { c.Feasible = false; c.WhyNot = "no half-zoned block there any more"; }
                    else c.Steps.Add(new Step("/build/zone/complete", new { x = p.X, z = p.Z, radius = 200 }));
                    c.Effect.Relief = 1; c.Effect.Metric = "zoning.empty";
                    c.Effect.Reasoning = "a street zoned on only part of its blocks looks unfinished and wastes land the roads already serve; each block gets the zone it already has";
                    yield return c;
                    break;
                }
                case "housekeeping:road-gap":
                {
                    var g = Build.Upkeep.RoadGaps().OrderBy(x => (x.end.x - p.X) * (x.end.x - p.X) + (x.end.z - p.Z) * (x.end.z - p.Z)).FirstOrDefault();
                    var c = C("road-gap", g == null ? "join a loose road end" : $"join the loose end of {g.prefab} at ({g.end.x:0},{g.end.z:0}) to the road {g.gap:0.#} m ahead");
                    if (g == null) { c.Feasible = false; c.WhyNot = "no loose road end near a road any more"; }
                    else c.Steps.Add(new Step("/build/net", new { prefab = g.prefab, points = new[] { new { x = g.end.x, z = g.end.z }, new { x = g.to.x, z = g.to.z } }, snap = "exact" }));
                    c.Effect.Relief = 1; c.Effect.Metric = "icons";
                    c.Effect.Reasoning = "a street that stops short of the next road carries no power, water or sewage to its buildings and is a dead end for cars";
                    yield return c;
                    break;
                }
                case "housekeeping:no-road-access":
                {
                    var all = AccessConnect.BuildingsWithoutAccess().Select(Ids.Of).ToList();
                    var ids = p.ServiceId != null && all.Contains(p.ServiceId) ? new List<string> { p.ServiceId } : all;
                    foreach (var id in ids.Take(5))
                    {
                        var c = C("connect-access", $"link the loose entrances of building {id} to the nearest roads");
                        if (AutoPilot.AccessTried.Contains(id)) { c.Blocked = true; c.TriedBefore = "tried this load (once per building per load)"; }
                        c.Effect.Relief = 0.9; c.Effect.Metric = "icons.noCarAccess";
                        c.Effect.Reasoning = "a big building whose entrance roads end loose has parts with 'No Car Access'; /build/connect-access links each loose entrance to the nearest local road";
                        c.Steps.Add(new Step("/build/connect-access", new { building = id }));
                        yield return c;
                    }
                    if (ids.Count == 0) yield return new Candidate { Rung = Rung.SmallBuild, Generator = "connect-access", Title = "connect building entrances", Feasible = false, WhyNot = "no big building without access right now", Effect = new Effect { Reasoning = "nothing to connect" } };
                    break;
                }
            }
        }
    }
}
