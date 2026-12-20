using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Actions;
using ClaudeCity.Core;
using Unity.Mathematics;

namespace ClaudeCity.Geist.Workbench
{
    /// <summary>
    /// The existing planners behind the workbench's generator interface. They only plan here (nothing is built); their
    /// endpoints keep working exactly as before. Their steps call the same endpoints the planners use themselves.
    /// </summary>
    public static class LegacyGenerators
    {
        public static List<IGenerator> All() => new List<IGenerator> { new TrafficDoctorGenerator(), new ServiceSolveGenerator(), new TransitPlannerGenerator(), new HousekeepingGenerator() };
    }

    /// <summary>The traffic doctor's ladder (controls, A/B trial = optimize-junction, corridor upgrade, one-way pair,
    /// bypass, highway link) for the issue's hotspot.</summary>
    public sealed class TrafficDoctorGenerator : IGenerator
    {
        public string Name => "traffic-doctor";
        public bool Handles(Problem p) => p.Kind == "traffic" || p.Kind == "junction";

        // ponytail: the doctor has no effect model of its own; these are the shares its steps typically kept in
        // GET /traffic/fix/history (controls rarely, structure more often). Replace with journal statistics when E has them.
        static readonly Dictionary<string, (Rung rung, double relief, string gen)> s_Map = new Dictionary<string, (Rung, double, string)>
        {
            ["controls"] = (Rung.Settings, 0.25, "traffic-doctor"), ["trial"] = (Rung.Settings, 0.2, "optimize-junction"),
            ["upgrade"] = (Rung.Rebuild, 0.4, "traffic-doctor"), ["one-way-pair"] = (Rung.Rebuild, 0.45, "traffic-doctor"),
            ["bypass-road"] = (Rung.NetworkAdd, 0.45, "traffic-doctor"), ["highway-link"] = (Rung.NetworkAdd, 0.4, "traffic-doctor"),
        };

        public IEnumerable<Candidate> Generate(Snapshot s)
        {
            var p = s.Problem;
            var h = TrafficDoctor.AdHoc(new float2((float)p.X, (float)p.Z));
            foreach (var sp in TrafficDoctor.Plan(h))
            {
                if (!s_Map.TryGetValue(sp.name, out var m)) continue;
                var c = new Candidate
                {
                    Rung = m.rung, Generator = m.gen, Title = $"traffic doctor: {sp.name} at ({h.center.x:0},{h.center.y:0})", Detail = sp.detail,
                    Feasible = sp.ok, WhyNot = sp.ok ? null : sp.detail, MeasureX = h.center.x, MeasureZ = h.center.y, MeasureRadius = math.max(250, h.radius * 2),
                    Effect = new Effect { Relief = m.relief, Confidence = 0.4, Reasoning = $"the traffic doctor's {sp.name} step for this hotspot: {sp.detail}" },
                    Reversible = m.rung == Rung.Settings ? Reversibility.Full : Reversibility.Load,
                };
                foreach (var n in h.nodes) c.Touches.Add(Ids.Of(n));
                switch (sp.name)
                {
                    case "controls":
                        foreach (var x in sp.preds)
                        {
                            var at = G.EM.GetComponentData<Game.Net.Node>(x.node).m_Position;
                            if (x.control == "Roundabout") c.Steps.Add(new Step("/build/roundabout/vanilla", new { node = Ids.Of(x.node), size = x.size ?? "small" }));
                            else if (x.control == "No Lights") c.Steps.Add(new Step("/build/traffic-control", new { control = x.current, node = Ids.Of(x.node), remove = true }));
                            else c.Steps.Add(new Step("/build/traffic-control", new { control = x.control, node = Ids.Of(x.node) }));
                            if (x.control == "Roundabout") c.Rung = Rung.SmallBuild;
                        }
                        break;
                    case "trial":
                        foreach (var x in sp.preds) c.Steps.Add(new Step("/traffic/optimize-junction", new { node = Ids.Of(x.node), variants = new[] { "current", x.control } }));
                        c.Title = $"optimize-junction A/B at {string.Join(", ", sp.preds.Select(x => Ids.Of(x.node)))}";
                        break;
                    case "upgrade":
                    case "one-way-pair":
                        c.Steps.Add(new Step("/build/net/replace-checked", new
                        {
                            items = sp.replace.Select(x => new { x = math.round(x.p.x), z = math.round(x.p.z), prefab = x.to, flow = x.flow.HasValue ? new { x = x.flow.Value.x, z = x.flow.Value.y } : null }).ToArray(),
                            avoidBuildings = true,
                        }));
                        c.Undo.AddRange(new[] { new Step("/build/net/replace-checked", new { items = sp.replace.Select(x => new { x = math.round(x.p.x), z = math.round(x.p.z), prefab = x.from }).ToArray() }) });
                        break;
                    default:
                        if (sp.route != null) c.Steps.Add(new Step("/build/net", new { prefab = sp.prefab, points = sp.route.Select(q => new { x = math.round(q.x), z = math.round(q.z) }).ToArray() }));
                        break;
                }
                if (c.Feasible && c.Steps.Count == 0) { c.Feasible = false; c.WhyNot = "nothing to do: " + sp.detail; }
                yield return c;
            }
        }
    }

    /// <summary>service/solve's weighed options (upgrade with clearing, move, second building) for the issue's building.</summary>
    public sealed class ServiceSolveGenerator : IGenerator
    {
        public string Name => "service-solve";
        public bool Handles(Problem p) => p.Kind == "service";
        public IEnumerable<Candidate> Generate(Snapshot s) => s.Problem.ServiceId == null ? new List<Candidate>() : Coverage.ServicePlanner.GeistSolveOptions(s.Problem.ServiceId);
    }

    /// <summary>The transit planner's congested big-road corridors near a traffic hotspot: tram tracks on them (rung 4).</summary>
    public sealed class TransitPlannerGenerator : IGenerator
    {
        public string Name => "transit";
        public bool Handles(Problem p) => p.Kind == "traffic";

        public IEnumerable<Candidate> Generate(Snapshot s)
        {
            var p = s.Problem;
            var near = Coverage.TransitPlanner.Corridors(30).Where(x => math.distance(Positions.Of(x.seg).xz, new float2((float)p.X, (float)p.Z)) < p.Radius * 3).ToList();
            if (near.Count == 0) yield break;
            var c = new Candidate
            {
                Rung = Rung.Rebuild, Generator = "transit", Title = $"tram tracks on {near.Count} congested large-road segment(s) near the hotspot (transit planner)",
                Cost = near.Sum(x => x.length) * 250, Upkeep = 2400, Reversible = Reversibility.Load, MeasureX = p.X, MeasureZ = p.Z, MeasureRadius = p.Radius * 2,
                Effect = new Effect { Relief = 0.25, Confidence = 0.3, Reasoning = $"the transit planner sees {near.Count} big-road segment(s) here at {near.Average(x => x.congestion):P0} congestion; trams on them carry far more than buses without new land" },
            };
            c.Prereqs.Add(Roads.Unlock(s, "Double Tram Track"));
            c.Steps.Add(new Step("/build/net/replace", new { prefab = "Double Tram Track", segments = near.Select(x => Ids.Of(x.seg)).ToArray() }));
            yield return c;
        }
    }
}
