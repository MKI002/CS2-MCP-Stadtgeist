using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Geist.Contracts;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Plan
{
    /// <summary>POST /geist/plan/check result.</summary>
    public sealed class PlanCheckResult
    {
        public string verdict = "ok";    // ok | warn | block
        public string path;
        public List<PlanConflict> conflicts = new List<PlanConflict>();
        public string summary;
    }

    /// <summary>
    /// Does a planned build action break the master plan? Pure: takes the action as its endpoint path + JSON args (what the Werkbank's
    /// dry-run plan or a /build/* request carries). Hard ("block"): a placed building inside a corridor's kept-free width or a junction /
    /// station site - those can't be replaced later without demolishing a placed building. Everything else warns with a reason:
    /// roads lengthwise in a corridor or of the wrong class, local roads touching a highway outside an interchange site, homes in the
    /// smoke of planned industry (or industry upwind of homes), zones that don't fit the district's role, building far ahead of its phase.
    /// Zoning inside a corridor only warns: growables are replaced when the road is widened (playbook: roads may replace growables).
    /// </summary>
    public static class PlanCheck
    {
        const double BuildingRadius = 20;   // ponytail: footprint unknown without the prefab; ~a small service building

        public static PlanCheckResult Check(MasterPlan plan, string path, JObject args, int population = 0)
        {
            var res = new PlanCheckResult { path = path };
            if (plan == null || path == null) return Done(res);
            args = args ?? new JObject();
            string prefab = (string)args["prefab"] ?? "";
            if (path.StartsWith("/build/net")) Net(plan, path, args, prefab, res);
            else if (path == "/build/place" || path == "/build/plop" || path == "/build/move")
            {
                var at = Pt(args[path == "/build/move" ? "to" : "at"]);
                if (at.HasValue && !IsRoadSide(prefab)) Building(plan, at.Value, prefab, population, res);
            }
            else if (path.StartsWith("/build/zone")) Zone(plan, path, args, population, res);
            else if (path.StartsWith("/build/grid/boulevard")) Grid(plan, args, res);
            return Done(res);
        }

        static PlanCheckResult Done(PlanCheckResult r)
        {
            r.verdict = r.conflicts.Any(c => c.severity == "block") ? "block" : r.conflicts.Count > 0 ? "warn" : "ok";
            r.summary = r.conflicts.Count == 0 ? "fits the master plan" : string.Join(" ", r.conflicts.Select(c => c.reason));
            return r;
        }

        static void Add(PlanCheckResult r, string rule, string severity, string reason, string planRef)
        {
            if (r.conflicts.Any(c => c.rule == rule && c.planRef == planRef)) return;
            r.conflicts.Add(new PlanConflict { rule = rule, severity = severity, reason = reason, planRef = planRef });
        }

        // ---------- buildings ----------
        static void Building(MasterPlan plan, P2 at, string prefab, int population, PlanCheckResult r)
        {
            foreach (var c in plan.corridors)
            {
                double d = Geo.PolyDist(at, Pts(c), out _);
                if (d < c.reserve / 2 + BuildingRadius)
                    Add(r, "corridor", "block", $"{Label(prefab)} at {at} would sit {d:0} m from the centre of {c.kind} corridor {c.id}, which keeps {c.reserve:0} m free ({c.why}).", c.id);
            }
            foreach (var s in plan.sites)
            {
                double d = P2.Dist(at, P2.Of(s.at));
                if (d < s.radius + BuildingRadius && !(s.kind == "station" && IsTransit(prefab)) && !(s.kind == "hub" && IsCargo(prefab)))
                    Add(r, "site", "block", $"{Label(prefab)} at {at} lies in {s.kind} site {s.id} (radius {s.radius:0} m, {s.phase}): {s.why}.", s.id);
            }
            Phase(plan, at, population, r);
        }

        // ---------- roads ----------
        static void Net(MasterPlan plan, string path, JObject args, string prefab, PlanCheckResult r)
        {
            var cls = RoadClass(prefab);
            if (cls < 0) return;   // pipes, power lines, unknown: not part of the road plan
            var pts = path == "/build/net/arc" ? Arc(args) : PtsOf(args["points"]);
            if (path == "/build/net/replace-checked") pts = (args["items"] as JArray ?? new JArray()).Select(Pt).Where(p => p.HasValue).Select(p => p.Value).ToList();
            if (pts.Count == 0) return;
            if (path == "/build/net/grid") { var a = Pt(args["from"]); var b = Pt(args["to"]); if (a.HasValue && b.HasValue) pts = Rect(a.Value, b.Value, 64); }
            var samples = Densify(pts, 32);
            bool isRail = cls == 9;
            bool inInterchange = samples.Count(p => plan.sites.Any(st => st.kind == "interchange" && P2.Dist(p, P2.Of(st.at)) < st.radius)) > samples.Count / 2;   // ramps
            if (cls == 4 && !inInterchange && !plan.corridors.Any(c => c.kind == "highway" && samples.Count(p => Geo.PolyDist(p, Pts(c), out _) < c.reserve) > samples.Count / 2))
                Add(r, "hierarchy", "warn", $"{prefab} is not on a planned highway corridor: highways belong on the ring and the links to the outside connections.", null);
            foreach (var c in plan.corridors)
            {
                var cp = Pts(c);
                int inside = samples.Count(p => Geo.PolyDist(p, cp, out _) < c.reserve / 2);
                if (inside == 0) continue;
                bool lengthwise = inside >= Math.Max(3, samples.Count * 0.6) && Geo.Length(pts) > 60 && Parallel(pts, cp);
                bool sameKind = c.kind == "rail" ? isRail : c.kind == "highway" ? cls == 4 : !isRail && cls != 4;
                if (lengthwise && !sameKind)
                    Add(r, "corridor", "warn", $"{prefab} runs lengthwise inside {c.kind} corridor {c.id}: it would have to make way when {c.id} is built.", c.id);
                else if (lengthwise && (c.kind == "arterial" || c.kind == "collector") && cls < RoadClass(c.prefab))
                    Add(r, "hierarchy", "warn", $"{c.id} is a {(c.kind == "arterial" ? "main road" : "collector")}: build it as {c.prefab}{(c.upgradeTo != null ? $" (later {c.upgradeTo})" : "")}, not {prefab}.", c.id);
            }
            // a local road touching a highway outside an interchange site
            if (cls >= 1 && cls <= 3)
                foreach (var end in new[] { pts[0], pts[pts.Count - 1] })
                    foreach (var c in plan.corridors.Where(c => c.kind == "highway"))
                        if (Geo.PolyDist(end, Pts(c), out _) < 40 && !plan.sites.Any(s => s.kind == "interchange" && P2.Dist(end, P2.Of(s.at)) < s.radius))
                            Add(r, "hierarchy", "warn", $"{prefab} ends on highway {c.id} at {end}: local roads join a highway only through an interchange site.", c.id);
        }

        // ---------- zones ----------
        static void Zone(MasterPlan plan, string path, JObject args, int population, PlanCheckResult r)
        {
            string zone = (string)args["zone"] ?? "";
            if (zone.Equals("None", StringComparison.OrdinalIgnoreCase)) return;
            List<P2> pts;
            if (path == "/build/zone/road") pts = Densify(PtsOf(args["points"]), 32);
            else
            {
                string mode = (string)args["mode"] ?? "rect";
                var a = Pt(args["from"]); var b = Pt(args["to"]);
                pts = mode == "rect" && a.HasValue && b.HasValue ? Rect(a.Value, b.Value, 32) : mode == "paint" ? Densify(PtsOf(args["points"]), 32) : PtsOf(args["at"] is JObject ? new JArray(args["at"]) : null);
            }
            if (pts.Count == 0) return;
            bool home = zone.IndexOf("Residential", StringComparison.OrdinalIgnoreCase) >= 0, ind = zone.IndexOf("Industrial", StringComparison.OrdinalIgnoreCase) >= 0;
            var wind = P2.Of(plan.basis?.wind ?? new GeoPoint(0, 0)).Norm;
            double plume = plan.rules?.industryPlume ?? 700;
            foreach (var c in plan.corridors.Where(c => c.phase != "P0"))
            {
                int n = pts.Count(p => Geo.PolyDist(p, Pts(c), out _) < c.reserve / 2);
                if (n > 0 && n >= pts.Count / 4)
                    Add(r, "corridor", "warn", $"zoning inside planned {c.kind} corridor {c.id} ({c.phase}): what grows there is cleared when {c.id} is built.", c.id);
            }
            foreach (var s in plan.sites.Where(s => s.kind == "interchange" && s.phase != "P0"))
                if (pts.Any(p => P2.Dist(p, P2.Of(s.at)) < s.radius))
                    Add(r, "site", "warn", $"zoning inside interchange site {s.id} ({s.phase}): it will be cleared for the interchange.", s.id);
            foreach (var d in plan.districts)
            {
                var poly = d.polygon.Select(P2.Of).ToList();
                int n = pts.Count(p => Geo.InPolygon(p, poly));
                if (n == 0) continue;
                if (home && (d.role == "industry" || d.role == "ore" || d.role == "oil"))
                    Add(r, "district-role", "warn", $"{zone} in {d.name}, planned as {d.role}.", d.id);
                else if (ind && (d.role == "core" || d.role.StartsWith("residential")))
                    Add(r, "district-role", "warn", $"{zone} in {d.name}, planned for homes ({d.role}); industry belongs in the lee.", d.id);
                else if (!home && !ind && (d.role == "agriculture" || d.role == "forestry" || d.role == "ore" || d.role == "oil") && n > pts.Count / 2)
                    Add(r, "district-role", "warn", $"{zone} on {d.name}'s {d.role} resource.", d.id);
                if (home || ind) Phase(plan, Center(pts), population, r);
            }
            if (wind.Len > 0.5)
                foreach (var d in plan.districts)
                {
                    var poly = d.polygon.Select(P2.Of).ToList();
                    if (home && d.role == "industry" && pts.Any(p => InPlume(p, poly, wind * -1, plume)))
                        Add(r, "leeward", "warn", $"{zone} would lie in the smoke of {d.name} (within {plume:0} m downwind of the planned industry).", d.id);
                    if (ind && (d.role == "core" || d.role.StartsWith("residential")) && pts.Any(p => InPlume(p, poly, wind, plume)))
                        Add(r, "leeward", "warn", $"{zone} upwind of {d.name}: its smoke would drift over the homes.", d.id);
                }
        }

        /// <summary>Walk from p along dir (and +-20 degrees) up to reach; true when a ray enters the polygon.</summary>
        static bool InPlume(P2 p, List<P2> poly, P2 dir, double reach)
        {
            foreach (double a in new[] { -20.0, 0, 20 })
            {
                double rad = a * Math.PI / 180; var d = new P2(dir.x * Math.Cos(rad) - dir.z * Math.Sin(rad), dir.x * Math.Sin(rad) + dir.z * Math.Cos(rad));
                for (double t = 25; t <= reach; t += 50) if (Geo.InPolygon(p + d * t, poly)) return true;
            }
            return false;
        }

        static void Grid(MasterPlan plan, JObject args, PlanCheckResult r)
        {
            var a = Pt(args["from"]); var b = Pt(args["to"]); var c = Pt(args["center"]);
            List<P2> area = a.HasValue && b.HasValue ? Rect(a.Value, b.Value, 64)
                : c.HasValue ? Rect(c.Value - new P2(((double?)args["width"] ?? 600) / 2, ((double?)args["depth"] ?? 600) / 2), c.Value + new P2(((double?)args["width"] ?? 600) / 2, ((double?)args["depth"] ?? 600) / 2), 64) : new List<P2>();
            foreach (var s in plan.sites.Where(s => s.kind == "interchange" || s.kind == "station"))
                if (area.Any(p => P2.Dist(p, P2.Of(s.at)) < s.radius))
                    Add(r, "site", "warn", $"the street grid covers {s.kind} site {s.id}: leave it out (avoid box) so the {s.kind} keeps its room.", s.id);
        }

        static void Phase(MasterPlan plan, P2 at, int population, PlanCheckResult r)
        {
            if (population <= 0) return;
            var d = plan.districts.FirstOrDefault(x => Geo.InPolygon(at, x.polygon.Select(P2.Of).ToList()));
            var ph = d == null ? null : plan.phases.FirstOrDefault(p => p.id == d.phase);
            if (ph != null && plan.phases.IndexOf(ph) > 0 && ph.population > Math.Max(4 * population, plan.phases[0].population))
                Add(r, "phase", "warn", $"{d.name} is planned for {ph.id} ({ph.population:N0} residents); at {population:N0} building there spreads the city thin.", d.id);
        }

        // ---------- helpers ----------
        /// <summary>0 path, 1 small, 2 medium, 3 large/avenue, 4 highway, 9 rail/tram track, -1 not a road (pipes, power, unknown).</summary>
        public static int RoadClass(string prefab)
        {
            var p = (prefab ?? "").ToLowerInvariant();
            if (p.Contains("pipe") || p.Contains("power") || p.Contains("cable") || p.Contains("line")) return -1;
            if (p.Contains("highway")) return 4;
            if (p.Contains("track")) return 9;
            if (p.Contains("large") || p.Contains("avenue") || p.Contains("boulevard")) return 3;
            if (p.Contains("medium")) return 2;
            if (p.Contains("small") || p.Contains("alley")) return 1;
            if (p.Contains("path") || p.Contains("pedestrian")) return 0;
            return p.Contains("road") ? 2 : -1;
        }
        static bool IsRoadSide(string prefab) { var p = (prefab ?? "").ToLowerInvariant(); return p.Contains("stop") || p.Contains("tree") || p.Contains("prop") || p.Contains("sign"); }
        static bool IsTransit(string prefab) { var p = (prefab ?? "").ToLowerInvariant(); return p.Contains("station") || p.Contains("depot") || p.Contains("terminal") || p.Contains("hub"); }
        static bool IsCargo(string prefab) { var p = (prefab ?? "").ToLowerInvariant(); return p.Contains("cargo") || p.Contains("harbor") || p.Contains("terminal") || p.Contains("depot"); }
        static string Label(string prefab) => string.IsNullOrEmpty(prefab) ? "the building" : prefab;
        static List<P2> Pts(Corridor c) => c.points.Select(P2.Of).ToList();
        static P2 Center(List<P2> ps) => new P2(ps.Average(p => p.x), ps.Average(p => p.z));

        static bool Parallel(List<P2> road, List<P2> corridor)
        {
            var d = road[road.Count - 1] - road[0];
            var mid = road[0] + d * 0.5; Geo.PolyDist(mid, corridor, out int seg);
            return seg >= 0 && seg + 1 < corridor.Count ? Geo.Angle(d, corridor[seg + 1] - corridor[seg]) < 20 : true;
        }

        static P2? Pt(JToken t)
        {
            if (!(t is JObject o) || o["x"] == null || o["z"] == null) return null;
            try { return new P2((double)o["x"], (double)o["z"]); } catch { return null; }
        }
        static List<P2> PtsOf(JToken t) => (t as JArray ?? new JArray()).Select(Pt).Where(p => p.HasValue).Select(p => p.Value).ToList();

        static List<P2> Arc(JObject a)
        {
            var c = Pt(a["center"]); if (!c.HasValue) return new List<P2>();
            double r = (double?)a["radius"] ?? 0, from = (double?)a["from"] ?? 0, to = (double?)a["to"] ?? 0;
            bool cw = (bool?)a["clockwise"] ?? false;
            double sweep = cw ? -(((from - to) % 360 + 360) % 360) : ((to - from) % 360 + 360) % 360;
            var o = new List<P2>(); int n = Math.Max(2, (int)(Math.Abs(sweep) / 10) + 1);
            for (int i = 0; i < n; i++) o.Add(c.Value + P2.Dir(from + sweep * i / (n - 1)) * r);
            return o;
        }

        static List<P2> Densify(List<P2> pts, double step)
        {
            if (pts.Count < 2) return new List<P2>(pts);
            var o = new List<P2> { pts[0] };
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                double l = P2.Dist(pts[i], pts[i + 1]); int n = Math.Max(1, (int)Math.Ceiling(l / step));
                for (int k = 1; k <= n; k++) o.Add(pts[i] + (pts[i + 1] - pts[i]) * ((double)k / n));
            }
            return o;
        }

        static List<P2> Rect(P2 a, P2 b, double step)
        {
            var o = new List<P2>();
            double x0 = Math.Min(a.x, b.x), x1 = Math.Max(a.x, b.x), z0 = Math.Min(a.z, b.z), z1 = Math.Max(a.z, b.z);
            step = Math.Max(step, Math.Sqrt((x1 - x0) * (z1 - z0) / 400));   // at most ~400 samples
            for (double x = x0; x <= x1 + 1e-6; x += step) for (double z = z0; z <= z1 + 1e-6; z += step) o.Add(new P2(x, z));
            return o;
        }
    }
}
