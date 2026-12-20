using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Query;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Coverage
{
    /// <summary>When a service building is outgrown: weigh upgrading it (clearing what's in the way), moving it, or a second building.</summary>
    public sealed partial class ServicePlanner
    {
        static float ValuePerUnit(Kind k)
        {
            var v = Variants(k).Where(x => x.cap > 0 && x.cost > 0).ToList();
            // an unmet place is worth twice what the cheapest building charges for it, so filling a real gap pays off
            return 2f * (v.Count == 0 ? 100 : v.Min(x => x.cost / (float)x.cap));
        }

        static int Cost(Entity prefab) => G.EM.HasComponent<PlaceableObjectData>(prefab) ? (int)G.EM.GetComponentData<PlaceableObjectData>(prefab).m_ConstructionCost : 0;

        /// <summary>What sits where an upgrade lot would go on each side of the building: homes/jobs to clear, roads to cut, or a hard blocker.</summary>
        static List<Decide.Option> UpgradeOptions(Kind k, Entity b, float gap)
        {
            var em = G.EM; var opts = new List<Decide.Option>();
            var pf = G.PrefabOf(b);
            var tr = em.GetComponentData<Game.Objects.Transform>(b);
            var lot = em.GetComponentData<BuildingData>(pf).m_LotSize;
            var access = em.GetComponentData<Game.Buildings.Building>(b).m_RoadEdge;
            foreach (var p in UpgradePlan(k, new[] { b }, gap))
            {
                var ul = em.HasComponent<BuildingData>(p.upgrade) ? em.GetComponentData<BuildingData>(p.upgrade).m_LotSize : new int2(2, 2);
                float uHalf = math.max(ul.x, ul.y) * 4f;
                if (!p.placeable)
                {
                    opts.Add(new Decide.Option { Name = $"install {G.PrefabName(p.upgrade)}", Summary = "fixed-position upgrade, needs no extra land", Cost = Cost(p.upgrade), Gain = p.adds, Steps = { ("/build/upgrade", new { building = Ids.Of(b), prefab = G.PrefabName(p.upgrade) }) } });
                    continue;
                }
                Decide.Option best = null;
                foreach (var (dir, name) in new[] { (new float3(0, 0, -1), "back"), (new float3(1, 0, 0), "right"), (new float3(-1, 0, 0), "left"), (new float3(0, 0, 1), "front") })
                {
                    var d = math.rotate(tr.m_Rotation, dir);
                    float half = (dir.x != 0 ? lot.x : lot.y) * 4f;
                    var c = tr.m_Position + d * (half + uHalf);
                    var o = new Decide.Option { Name = $"install {G.PrefabName(p.upgrade)} on the {name} side", Cost = Cost(p.upgrade), Gain = p.adds };
                    var clear = new List<string>();
                    foreach (var e in Scan.Objects(c.xz, uHalf + 6))
                    {
                        if (e == b || !em.HasComponent<Game.Buildings.Building>(e) || em.HasComponent<Game.Common.Owner>(e)) continue;
                        var ep = Actions.Positions.Of(e);
                        var elot = em.HasComponent<BuildingData>(G.PrefabOf(e)) ? em.GetComponentData<BuildingData>(G.PrefabOf(e)).m_LotSize : new int2(1, 1);
                        if (math.distance(ep.xz, c.xz) > uHalf + math.max(elot.x, elot.y) * 4f - 2) continue;
                        if (Actions.Driver.IsProtected(e)) { o.Feasible = false; o.WhyNot = $"{G.NameOfPrefabOf(e)} ({Ids.Of(e)}) is in the way and isn't a growable"; break; }
                        var bp = em.HasComponent<BuildingPropertyData>(G.PrefabOf(e)) ? em.GetComponentData<BuildingPropertyData>(G.PrefabOf(e)) : default;
                        o.HomesLost += bp.m_ResidentialProperties;
                        o.JobsLost += em.HasComponent<Game.Buildings.ResidentialProperty>(e) ? 0 : 10;
                        clear.Add(Ids.Of(e));
                    }
                    foreach (var e in Scan.Nets(c.xz, uHalf + 4))
                    {
                        if (!o.Feasible || !em.HasComponent<Game.Net.Road>(e) || !em.HasComponent<Game.Net.Edge>(e)) continue;
                        if (Colossal.Mathematics.MathUtils.Distance(em.GetComponentData<Game.Net.Curve>(e).m_Bezier.xz, c.xz, out _) > uHalf) continue;
                        if (e == access) { o.Feasible = false; o.WhyNot = "the building's own access road is on that side"; break; }
                        // ponytail: cutting a road is only allowed for a segment whose both ends stay connected elsewhere (no dead end
                        // created); real rerouting with new segments is not attempted
                        var edge = em.GetComponentData<Game.Net.Edge>(e);
                        int Links(Entity n) => em.HasBuffer<Game.Net.ConnectedEdge>(n) ? em.GetBuffer<Game.Net.ConnectedEdge>(n).Length : 0;
                        if (Links(edge.m_Start) < 3 || Links(edge.m_End) < 3) { o.Feasible = false; o.WhyNot = $"a road ({Ids.Of(e)}) is in the way and removing it would leave a dead end"; break; }
                        o.RoadsCut++; clear.Add(Ids.Of(e));
                    }
                    if (clear.Count > 0) o.Steps.Add(("/build/bulldoze", new { targets = clear, allowDemolish = true }));
                    o.Steps.Add(("/build/upgrade", new { building = Ids.Of(b), prefab = G.PrefabName(p.upgrade) }));
                    o.Summary = clear.Count == 0 ? "free land on that side" : $"clears {clear.Count} thing(s): {o.HomesLost:0} homes, ~{o.JobsLost:0} jobs, {o.RoadsCut:0} road segment(s)";
                    if (best == null || (o.Feasible && (!best.Feasible || o.Score(1) > best.Score(1)))) best = o;
                }
                if (best != null) opts.Add(best);
            }
            return opts;
        }

        static List<Decide.Option> Options(Kind k, Entity b, float gap)
        {
            var em = G.EM;
            var opts = UpgradeOptions(k, b, gap);
            if (opts.Count == 0) opts.Add(new Decide.Option { Name = "upgrade it", Feasible = false, WhyNot = FreeUpgrades(k, b).Count == 0 ? "no upgrade left that adds " + k.Unit + " (all installed, or none exists for " + G.NameOfPrefabOf(b) + ")" : "its remaining upgrades are still locked" });
            var c = Actions.Positions.Of(b).xz;
            var vars = Variants(k).Where(v => !v.locked).ToList();
            // move it somewhere with room for the building plus its biggest upgrade
            var up = UpgradePlan(k, new[] { b }, gap).FirstOrDefault(u => u.placeable);
            if (up.upgrade == Entity.Null) opts.Add(new Decide.Option { Name = "move it with room for an upgrade", Feasible = false, WhyNot = "no placeable upgrade left, so moving it gains nothing" });
            if (up.upgrade != Entity.Null)
            {
                var fp = SiteFinder.FootprintOf(G.PrefabOf(b)); var ufp = SiteFinder.FootprintOf(up.upgrade);
                var site = SiteFinder.Find(c, fp.x + ufp.x + 8, math.max(fp.y, ufp.y), 800, true, null, 1).FirstOrDefault();
                var o = new Decide.Option { Name = $"move it with room for {G.PrefabName(up.upgrade)}", Cost = Cost(G.PrefabOf(b)) * 0.1f + Cost(up.upgrade), Gain = up.adds };
                if (site == null) { o.Feasible = false; o.WhyNot = "no free road-side spot with enough room within 800 m"; }
                else
                {
                    o.DistanceKm = math.distance(site.pos.xz, c) / 1000f;
                    o.Summary = $"to ({site.pos.x:0},{site.pos.z:0}), {o.DistanceKm * 1000:0} m away";
                    o.Steps.Add(("/build/move", new { id = Ids.Of(b), to = new { x = site.pos.x, z = site.pos.z } }));
                    o.Steps.Add(("/build/upgrade", new { building = Ids.Of(b), prefab = G.PrefabName(up.upgrade) }));
                }
                opts.Add(o);
            }
            // a second building nearby
            var pick = vars.FirstOrDefault(v => v.cap >= gap); if (pick.e == Entity.Null && vars.Count > 0) pick = vars.Last();
            if (pick.e == Entity.Null) opts.Add(new Decide.Option { Name = $"build a second {k.Name}", Feasible = false, WhyNot = $"no unlocked {k.Name} building to place" });
            if (pick.e != Entity.Null)
            {
                var fp = SiteFinder.FootprintOf(pick.e);
                var site = SiteFinder.Find(c, fp.x, fp.y, 400, true, null, 1).FirstOrDefault() ?? SiteFinder.Find(c, fp.x, fp.y, 1000, true, null, 1).FirstOrDefault();
                var o = new Decide.Option { Name = $"build a second {k.Name}: {pick.name}", Cost = pick.cost, Gain = math.min(pick.cap, gap * 1.5f) };
                if (site == null) { o.Feasible = false; o.WhyNot = $"no free road-side {fp.x:0}x{fp.y:0} m spot for it within 1 km"; }
                else
                {
                    o.DistanceKm = math.distance(site.pos.xz, c) / 1000f;
                    o.Summary = $"at ({site.pos.x:0},{site.pos.z:0}), {o.DistanceKm * 1000:0} m away, {pick.cap} {k.Unit}";
                    o.Steps.Add(("/build/place", new { prefab = pick.name, at = new { x = site.pos.x, z = site.pos.z }, autoSize = false }));
                }
                opts.Add(o);
            }
            return opts;
        }

        [Api("POST /build/service/solve", "Smart fix for an outgrown service building: weighs (a) installing an upgrade after clearing what's in the way (growable homes/shops, a road segment whose ends stay connected), (b) moving the building to a spot with room, (c) a second building nearby, on cost, capacity gained, homes/jobs lost, roads cut and distance; then carries out the best plan step by step and checks the building still has road access. dryRun=true only returns the ranked options with their reasoning.",
            Exclusive = true, Args = "building (id) OR service + x,z (picks the fullest building of that service nearby); dryRun (default false)")]
        IEnumerator Solve(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            var em = G.EM;
            Entity b; Kind k;
            if (r.Has("building")) { b = G.RequireEntity(r.Str("building"), "building"); k = s_Kinds.FirstOrDefault(x => x.IsPrefab(G.PrefabOf(b))) ?? throw new ApiException(400, "not a service building the planner knows"); }
            else
            {
                k = KindOf(r.Require("service"));
                var c0 = new float2(r.RequireFloat("x"), r.RequireFloat("z"));
                b = Existing(k, c0, 1000).OrderByDescending(e => { var u = k.Usage(e); int cp = k.Capacity(e, G.PrefabOf(e)); return u.HasValue && cp > 0 ? u.Value / (float)cp : 0; }).FirstOrDefault();
                if (b == Entity.Null) throw new ApiException(404, $"no {k.Name} building within 1 km; use /plan/service to place one");
            }
            var c = Actions.Positions.Of(b).xz;
            var near = Existing(k, c, 1000);
            int have = near.Sum(e => k.Capacity(e, G.PrefabOf(e)));
            float gap = Adjust(k, PeopleAround(c, 1000), have, near.Select(e => k.Usage(e)).ToList()) - have;
            if (gap <= 0) gap = math.max(1, k.Capacity(b, G.PrefabOf(b)) * 0.25f);   // asked anyway: plan for a quarter more
            float vpu = ValuePerUnit(k);
            var ranked = Decide.Rank(Options(k, b, gap), vpu);
            var explain = Decide.Explain(ranked, vpu);
            var bestOpt = ranked.FirstOrDefault(o => o.Feasible);
            if (r.Bool("dryRun") || bestOpt == null)
            {
                if (bestOpt == null && !r.Bool("dryRun")) throw new ApiException(422, "no workable option: " + string.Join("; ", ranked.Select(o => o.Name + " - " + (o.WhyNot ?? "?"))), explain);
                yield return new { building = Ids.Of(b), service = k.Name, gap = math.round(gap), valuePerUnit = math.round(vpu), chosen = bestOpt?.Name, options = explain };
                yield break;
            }
            int AreaCap() => Existing(k, c, 1000).Sum(e => k.Capacity(e, G.PrefabOf(e)));
            int capBefore = k.Capacity(b, G.PrefabOf(b)), areaBefore = AreaCap();
            var done = new List<string>(); var created = new List<string>();
            foreach (var (path, args) in bestOpt.Steps)
            {
                var o = new Sub.Outcome();
                yield return Sub.Run(path, args, ctx, o);
                if (!o.Ok) throw new ApiException(422, $"plan '{bestOpt.Name}' stopped at {path}: {o.Message} (done: {string.Join(", ", done)})", explain);
                done.Add(path);
                if (path == "/build/place" && o.Result != null)
                    try { foreach (var pl in Newtonsoft.Json.Linq.JObject.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(o.Result, ApiResponse.Settings))["placed"] ?? new Newtonsoft.Json.Linq.JArray()) created.Add((string)pl["id"]); } catch { }
            }
            yield return new WaitFrames(20);
            bool roadOk = !G.Alive(b) || em.GetComponentData<Game.Buildings.Building>(b).m_RoadEdge != Entity.Null;
            if (!roadOk) ctx.Note("warning: the building has no road access after the change; connect it (build_net) or move it");
            yield return new { ok = true, building = Ids.Of(b), service = k.Name, chosen = bestOpt.Name, why = bestOpt.Summary, capacityBefore = capBefore, capacityAfter = G.Alive(b) ? k.Capacity(b, G.PrefabOf(b)) : 0, areaCapacityBefore = areaBefore, areaCapacityAfter = AreaCap(), newBuildings = created, roadAccess = roadOk, options = explain, log = ctx.Log };
        }
    }
}
