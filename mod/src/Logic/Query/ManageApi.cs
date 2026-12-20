using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Actions;
using ClaudeCity.Core;
using ClaudeCity.Director;
using ClaudeCity.Input;
using Game.Areas;
using Game.City;
using Game.Policies;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Game.UI.InGame;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Query
{
    public sealed class EconomyApi
    {
        [Api("GET /economy/taxes", "Tax rates and allowed ranges per area (Residential, Commercial, Industrial, Office).")]
        object Taxes(ApiRequest r)
        {
            G.RequireCity();
            var t = G.Sys<TaxSystem>(); t.Readers.Complete();
            return Enum.GetValues(typeof(TaxAreaType)).Cast<TaxAreaType>().Where(a => (int)a >= 1 && (int)a <= 4)
                .ToDictionary(a => a.ToString(), a => { var rg = t.GetTaxRateRange(a); return (object)new { rate = t.GetTaxRate(a), min = rg.x, max = rg.y }; });
        }

        [Api("POST /economy/taxes", "Set a tax rate (percent). Opens the Taxation panel briefly so viewers see it.", Args = "area Residential|Commercial|Industrial|Office; rate; showPanel (default true)")]
        IEnumerator SetTax(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            if (!Enum.TryParse<TaxAreaType>(r.Require("area"), true, out var area)) throw new ApiException(400, "area must be Residential, Commercial, Industrial or Office");
            bool show = r.Bool("showPanel", true);
            if (show) { UI.ShowPanel("Game.UI.InGame.EconomyPanel", 2); yield return new WaitSeconds(0.8f); }
            var t = G.Sys<TaxSystem>(); t.Readers.Complete();
            var rg = t.GetTaxRateRange(area);
            int rate = math.clamp(r.Int("rate"), rg.x, rg.y);
            t.SetTaxRate(area, rate);
            if (show) { yield return new WaitSeconds(1.2f); UI.ClosePanel("Game.UI.InGame.EconomyPanel"); }
            yield return new { area = area.ToString(), rate = t.GetTaxRate(area), range = rg };
        }

        [Api("GET /economy/services", "Every city service with budget %, efficiency, upkeep and building count (Police, Healthcare, Education, Garbage, Electricity, Water...).")]
        object Services(ApiRequest r)
        {
            G.RequireCity();
            var b = G.Sys<CityServiceBudgetSystem>();
            var em = G.EM;
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<ServiceData>(), ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadOnly<UIObjectData>());
            using (var arr = q.ToEntityArray(Allocator.Temp))
                return arr.ToArray().Select(e => new
                {
                    service = G.PrefabName(e), budget = b.GetServiceBudget(e), efficiency = b.GetServiceEfficiency(e, b.GetServiceBudget(e)),
                    adjustable = em.GetComponentData<ServiceData>(e).m_BudgetAdjustable, locked = G.IsLocked(e),
                    buildings = em.HasComponent<Game.Simulation.CollectedCityServiceBudgetData>(e) ? (int?)em.GetComponentData<Game.Simulation.CollectedCityServiceBudgetData>(e).m_Count : null,
                    baseCost = em.HasComponent<Game.Simulation.CollectedCityServiceBudgetData>(e) ? (int?)em.GetComponentData<Game.Simulation.CollectedCityServiceBudgetData>(e).m_BaseCost : null,
                    wages = em.HasComponent<Game.Simulation.CollectedCityServiceBudgetData>(e) ? (int?)em.GetComponentData<Game.Simulation.CollectedCityServiceBudgetData>(e).m_Wages : null,
                    export = em.HasComponent<Game.Simulation.CollectedCityServiceBudgetData>(e) ? (int?)em.GetComponentData<Game.Simulation.CollectedCityServiceBudgetData>(e).m_Export : null,
                }).Where(s => !s.locked).OrderByDescending(s => (s.baseCost ?? 0) + (s.wages ?? 0)).ToList();
        }

        [Api("POST /economy/services", "Set a service budget percent (50-150).", Args = "service (name from GET /economy/services); budget")]
        object SetService(ApiRequest r)
        {
            G.RequireCity();
            var e = G.EntityOf(G.FindPrefab<ServicePrefab>(r.Require("service")));
            var b = G.Sys<CityServiceBudgetSystem>();
            b.SetServiceBudget(e, math.clamp(r.Int("budget", 100), 50, 150));
            return new { service = G.PrefabName(e), budget = b.GetServiceBudget(e), efficiency = b.GetServiceEfficiency(e, b.GetServiceBudget(e)) };
        }

        [Api("GET /economy/fees", "Service fees (electricity, water, healthcare, education, garbage, public transport...).")]
        object Fees(ApiRequest r)
        {
            G.RequireCity();
            var fees = G.EM.GetBuffer<ServiceFee>(G.Sys<CitySystem>().City, true);
            return fees.ToNativeArray(Allocator.Temp).ToArray().ToDictionary(f => f.m_Resource.ToString(), f => Math.Round(f.m_Fee, 2));
        }

        [Api("POST /economy/fees", "Set a service fee.", Args = "resource (Electricity, Water, Healthcare, BasicEducation, SecondaryEducation, HigherEducation, Garbage, PublicTransport...); fee")]
        object SetFee(ApiRequest r)
        {
            G.RequireCity();
            if (!Enum.TryParse<PlayerResource>(r.Require("resource"), true, out var res)) throw new ApiException(400, "unknown resource");
            var fees = G.EM.GetBuffer<ServiceFee>(G.Sys<CitySystem>().City);
            ServiceFeeSystem.SetFee(res, fees, r.Float("fee"));
            return new { resource = res.ToString(), fee = ServiceFeeSystem.GetFee(res, fees) };
        }

        [Api("GET /economy/loan", "Current loan, daily payment, creditworthiness (max loan).")]
        object Loan(ApiRequest r) { G.RequireCity(); var l = G.Sys<LoanSystem>(); return new { amount = l.CurrentLoan.m_Amount, dailyInterestRate = l.CurrentLoan.m_DailyInterestRate, dailyPayment = l.CurrentLoan.m_DailyPayment, creditworthiness = l.Creditworthiness }; }

        [Api("POST /economy/loan", "Set the total loan amount (0 = repay fully). Opens the loan panel briefly.", Args = "amount; showPanel (default true)")]
        IEnumerator SetLoan(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            bool show = r.Bool("showPanel", true);
            if (show) { UI.ShowPanel("Game.UI.InGame.EconomyPanel", 1); yield return new WaitSeconds(0.8f); }
            var l = G.Sys<LoanSystem>();
            l.ChangeLoan(math.clamp(r.Int("amount"), 0, l.Creditworthiness));
            yield return new WaitFrames(3);
            if (show) { yield return new WaitSeconds(1.2f); UI.ClosePanel("Game.UI.InGame.EconomyPanel"); }
            yield return new { amount = l.CurrentLoan.m_Amount, dailyPayment = l.CurrentLoan.m_DailyPayment, creditworthiness = l.Creditworthiness };
        }
    }

    public sealed partial class ProgressionApi
    {
        [Api("GET /progression", "Milestone, XP progress, development points, map tile permits.")]
        object Get(ApiRequest r)
        {
            G.RequireCity();
            var ms = G.Sys<MilestoneSystem>(); var dt = G.Sys<DevTreeSystem>(); var mt = G.Sys<MapTilePurchaseSystem>();
            bool tutorialBlock = false;
            try { tutorialBlock = G.Sys<Game.Tutorials.TutorialSystem>().tutorialIntroUnfinished; } catch { }
            return new
            {
                milestone = Progression.CurrentMilestoneName(), xp = G.Sys<CitySystem>().XP, xpIntoMilestone = ms.currentXP, xpNeeded = ms.requiredXP, nextMilestoneAtXP = ms.nextRequiredXP,
                progressPercent = Math.Round(ms.progress * 100, 1), developmentPoints = dt.points, mapTilePermits = mt.GetAvailableTiles(),
                milestonesBlockedByTutorial = tutorialBlock,
            };
        }

        [Api("GET /progression/devtree", "Development tree nodes per service: cost, unlocked, purchasable now, requirements.", Args = "service (optional filter)")]
        object DevTree(ApiRequest r)
        {
            G.RequireCity();
            var em = G.EM; var dt = G.Sys<DevTreeSystem>();
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<DevTreeNodeData>(), ComponentType.ReadOnly<PrefabData>());
            string filter = r.Str("service");
            using (var arr = q.ToEntityArray(Allocator.Temp))
            {
                var nodes = arr.ToArray().Select(e =>
                {
                    var d = em.GetComponentData<DevTreeNodeData>(e);
                    var reqs = em.HasBuffer<DevTreeNodeRequirement>(e) ? em.GetBuffer<DevTreeNodeRequirement>(e).AsNativeArray().ToArray().Select(x => x.m_Node).Where(x => x != Entity.Null).ToList() : new List<Entity>();
                    bool unlocked = !G.IsLocked(e);
                    bool reqOk = reqs.Count == 0 || reqs.Any(x => !G.IsLocked(x));
                    return new { node = G.PrefabName(e), service = G.PrefabName(d.m_Service), cost = d.m_Cost, unlocked, canBuyNow = !unlocked && reqOk && !G.IsLocked(d.m_Service) && d.m_Cost <= dt.points, requires = reqs.Select(G.PrefabName).ToList() };
                }).Where(n => filter == null || (n.service ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).OrderBy(n => n.service).ThenBy(n => n.cost).ToList();
                return new { points = dt.points, nodes };
            }
        }

        [Api("POST /progression/devtree/unlock", "Spend development points on a node, with the Progression panel open so viewers see it.", Args = "node (name from GET /progression/devtree); showPanel (default true)")]
        IEnumerator Unlock(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            var node = G.FindPrefab<DevTreeNodePrefab>(r.Require("node"));
            var e = G.EntityOf(node);
            if (!G.IsLocked(e)) { yield return new { ok = true, node = node.name, note = "already unlocked" }; yield break; }
            var dt = G.Sys<DevTreeSystem>();
            int before = dt.points;
            bool show = r.Bool("showPanel", true);
            if (show) { UI.ShowPanel("Game.UI.InGame.ProgressionPanel", 0); yield return new WaitSeconds(1f); }
            dt.Purchase(e);
            yield return new WaitFrames(4);
            if (show) { yield return new WaitSeconds(1.2f); UI.ClosePanel("Game.UI.InGame.ProgressionPanel"); }
            if (G.IsLocked(e) && dt.points == before)
                throw new ApiException(422, $"could not unlock {node.name}: costs {G.EM.GetComponentData<DevTreeNodeData>(e).m_Cost} points (have {before}) or its prerequisite/service is still locked");
            yield return new { ok = true, node = node.name, pointsLeft = dt.points };
        }

        [Api("GET /progression/requirements", "Why a prefab (building, zone, road, policy...) is locked and what unlocks it.", Args = "prefab")]
        object Requirements(ApiRequest r)
        {
            G.RequireCity();
            var p = G.FindPrefab<PrefabBase>(r.Require("prefab"));
            return Requirements(G.EntityOf(p));
        }

        public static object Requirements(Entity pe)
        {
            var em = G.EM;
            if (!G.IsLocked(pe)) return new { prefab = G.PrefabName(pe), locked = false };
            var map = new NativeParallelHashMap<Entity, UnlockFlags>(16, Allocator.Temp);
            ProgressionUtils.CollectSubRequirements(em, pe, map);
            var list = new List<object>();
            foreach (var kv in map)
            {
                var k = kv.Key; if (!G.IsLocked(k)) continue;
                if (em.HasComponent<MilestoneData>(k)) list.Add(new { kind = "milestone", name = G.PrefabName(k), index = em.GetComponentData<MilestoneData>(k).m_Index, xpRequired = em.GetComponentData<MilestoneData>(k).m_XpRequried });
                else if (em.HasComponent<DevTreeNodeData>(k)) list.Add(new { kind = "development-tree", name = G.PrefabName(k), cost = em.GetComponentData<DevTreeNodeData>(k).m_Cost });
                else if (em.HasComponent<UnlockRequirementData>(k)) list.Add(new { kind = "requirement", name = G.PrefabName(k), progress = em.GetComponentData<UnlockRequirementData>(k).m_Progress });
                else list.Add(new { kind = "prefab", name = G.PrefabName(k) });
            }
            map.Dispose();
            return new { prefab = G.PrefabName(pe), locked = true, requires = list };
        }

        public static string WhyLocked(Entity prefab)
        {
            try
            {
                var em = G.EM;
                var map = new NativeParallelHashMap<Entity, UnlockFlags>(16, Allocator.Temp);
                ProgressionUtils.CollectSubRequirements(em, prefab, map);
                var parts = new List<string>();
                foreach (var kv in map)
                {
                    if (!G.IsLocked(kv.Key)) continue;
                    if (em.HasComponent<MilestoneData>(kv.Key)) parts.Add($"milestone '{G.PrefabName(kv.Key)}'");
                    else if (em.HasComponent<DevTreeNodeData>(kv.Key)) parts.Add($"development node '{G.PrefabName(kv.Key)}'");
                    else parts.Add($"'{G.PrefabName(kv.Key)}'");
                }
                map.Dispose();
                return parts.Count > 0 ? "Requires: " + string.Join(", ", parts) : "";
            }
            catch { return ""; }
        }

        [Api("GET /map/tiles", "Map tiles near a point (or all): owned, features (buildable, fertile, forest, oil, ore, water, fish), bounds. Plus permits left.", Args = "x,z,radius (optional); owned all|owned|unowned; limit")]
        object Tiles(ApiRequest r)
        {
            G.RequireCity();
            var em = G.EM;
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<MapTile>(), ComponentType.ReadOnly<Game.Areas.Node>());
            float2? c = r.Has("x") ? new float2(r.Float("x"), r.Float("z")) : (float2?)null;
            float rad = r.Float("radius", 3000);
            string own = r.Str("owned", "all");
            var list = new List<(float d, object o)>();
            using (var arr = q.ToEntityArray(Allocator.Temp))
                foreach (var e in arr)
                {
                    bool owned = !em.HasComponent<Game.Common.Native>(e);
                    if (own == "owned" && !owned || own == "unowned" && owned) continue;
                    var nodes = em.GetBuffer<Game.Areas.Node>(e);
                    float2 mn = new float2(float.MaxValue), mx = new float2(float.MinValue);
                    for (int i = 0; i < nodes.Length; i++) { mn = math.min(mn, nodes[i].m_Position.xz); mx = math.max(mx, nodes[i].m_Position.xz); }
                    float2 ctr = (mn + mx) / 2;
                    if (c.HasValue && math.distance(ctr, c.Value) > rad) continue;
                    var feats = new Dictionary<string, double>();
                    if (em.HasBuffer<MapFeatureElement>(e))
                    {
                        var fb = em.GetBuffer<MapFeatureElement>(e);
                        for (int i = 0; i < fb.Length; i++) if (fb[i].m_Amount > 0) feats[((MapFeature)i).ToString()] = Math.Round(fb[i].m_Amount);
                    }
                    // groundwater and ground pollution sampled on a 5x5 grid: where a groundwater pump stays clean
                    float gw = 0, gwDirty = 0; int groundPol = 0, cleanSpots = 0, n = 0;
                    for (int a = 0; a < 5; a++) for (int b = 0; b < 5; b++)
                    {
                        var p = math.lerp(mn, mx, new float2(0.1f + a * 0.2f, 0.1f + b * 0.2f));
                        if (G.WaterDepth(p.x, p.y) > 0.1f) continue;
                        var (lv, pol) = Environment.Groundwater(p.x, p.y); gw += lv; gwDirty = math.max(gwDirty, pol);
                        groundPol = math.max(groundPol, Environment.Pollution(p.x, p.y).ground);
                        if (lv >= 0.3f && pol <= 0.03f) cleanSpots++;
                        n++;
                    }
                    list.Add((c.HasValue ? math.distance(ctr, c.Value) : 0, new { id = Ids.Of(e), owned, center = ctr, min = mn, max = mx, features = feats,
                        groundwater = new { level = n > 0 ? Math.Round(gw / n, 2) : 0, maxPolluted = Math.Round(gwDirty, 2), cleanPumpSpots = cleanSpots, of = n }, groundPollutionMax = groundPol }));
                }
            return new { permitsLeft = G.Sys<MapTilePurchaseSystem>().GetAvailableTiles(), money = G.Sys<CitySystem>().moneyAmount, tiles = list.OrderBy(x => x.d).Take(r.Int("limit", 40)).Select(x => x.o).ToList() };
        }

        [Api("POST /map/tiles/buy", "Buy map tiles with the game's own map-tile view (selection tool clicks each tile, then Purchase), visibly.",
            Exclusive = true, Args = "points [{x,z}] inside the tiles to buy (or tiles [ids])")]
        IEnumerator BuyTiles(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            var em = G.EM;
            var pts = new List<float3>();
            if (r.Has("tiles"))
                foreach (var id in r.Get<string[]>("tiles"))
                {
                    var e = G.RequireEntity(id, "tile");
                    var nodes = em.GetBuffer<Game.Areas.Node>(e); float3 s = 0; for (int i = 0; i < nodes.Length; i++) s += nodes[i].m_Position; pts.Add(G.Ground(s.x / nodes.Length, s.z / nodes.Length));
                }
            if (r.Has("points")) pts.AddRange(Args.Points(r));
            if (pts.Count == 0) throw new ApiException(400, "give points or tiles");
            var mts = G.Sys<MapTilePurchaseSystem>();
            int moneyBefore = G.Sys<CitySystem>().moneyAmount;

            yield return Driver.Begin();
            var dir = DirectorSystem.Instance;
            if (dir != null && dir.AutoFollow) dir.SetFollowTarget(Args.Center(pts), Args.Radius(pts) + 700, pitch: 65);
            mts.selecting = true;
            yield return new WaitFrames(5);
            foreach (var p in pts)
            {
                yield return Driver.Glide(p, speedMps: 1500);
                yield return Driver.Click(Btn.Apply);
                yield return new WaitSeconds(0.4f);
            }
            yield return new WaitFrames(5);
            var status = mts.status; int cost = mts.cost;
            if (status != 0)
            {
                mts.selecting = false;
                yield return Driver.End();
                throw new ApiException(422, $"cannot buy: {status} (cost {cost:N0}, money {moneyBefore:N0}, permits {mts.GetAvailableTiles()})");
            }
            mts.PurchaseSelection();
            yield return new WaitSeconds(0.8f);
            int marked = MapTileApiHelpers.MarkOwnedTilesUpdated();   // the dashed city border didn't grow after a purchase from here (playtest feedback)
            mts.selecting = false;
            yield return Driver.End();
            yield return new { ok = true, cost, moneyAfter = G.Sys<CitySystem>().moneyAmount, permitsLeft = mts.GetAvailableTiles() };
        }
    }

    public sealed class TileBorderApi
    {
        [Api("POST /map/tiles/refresh-border", "Redraw the dashed city border around the owned map tiles (marks every owned tile Updated, so the game rebuilds the border mesh).")]
        object Refresh(ApiRequest r) { G.RequireCity(); return new { ok = true, tiles = MapTileApiHelpers.MarkOwnedTilesUpdated() }; }
    }

    public static class MapTileApiHelpers
    {
        public static int MarkOwnedTilesUpdated()
        {
            var em = G.EM; int n = 0;
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Areas.MapTile>(), ComponentType.ReadOnly<Game.Areas.Area>(), ComponentType.Exclude<Game.Common.Native>());
            using (var arr = q.ToEntityArray(Allocator.Temp))
                foreach (var e in arr) if (!em.HasComponent<Game.Common.Updated>(e)) { em.AddComponent<Game.Common.Updated>(e); n++; }
            return n;
        }
    }

    public sealed class PolicyApi
    {
        [Api("GET /policies", "Policies available for the city (default) or a district/building/line, with active state and slider values.", Args = "target: 'city' or entity id")]
        object List(ApiRequest r)
        {
            G.RequireCity();
            var em = G.EM;
            Entity target = r.Str("target", "city") == "city" ? G.Sys<CitySystem>().City : G.RequireEntity(r.Str("target"));
            bool isCity = target == G.Sys<CitySystem>().City;
            bool isDistrict = em.HasComponent<District>(target);
            bool isRoute = em.HasComponent<Game.Routes.Route>(target);
            var active = new Dictionary<Entity, Policy>();
            if (em.HasBuffer<Policy>(target)) foreach (var p in em.GetBuffer<Policy>(target)) active[p.m_Policy] = p;
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<PolicyData>(), ComponentType.ReadOnly<PrefabData>());
            using (var arr = q.ToEntityArray(Allocator.Temp))
                return arr.ToArray().Where(e =>
                    isCity ? em.HasComponent<CityOptionData>(e) || em.HasBuffer<CityModifierData>(e)
                    : isDistrict ? em.HasComponent<DistrictOptionData>(e) || em.HasBuffer<DistrictModifierData>(e)
                    : isRoute ? em.HasComponent<RouteOptionData>(e) || em.HasBuffer<RouteModifierData>(e)
                    : em.HasComponent<BuildingOptionData>(e) || em.HasBuffer<BuildingModifierData>(e))
                    .Select(e => new
                    {
                        policy = G.PrefabName(e), locked = G.IsLocked(e),
                        active = active.TryGetValue(e, out var p) && (p.m_Flags & PolicyFlags.Active) != 0,
                        value = active.TryGetValue(e, out var p2) ? (float?)p2.m_Adjustment : null,
                        slider = em.HasComponent<PolicySliderData>(e) ? new { min = em.GetComponentData<PolicySliderData>(e).m_Range.min, max = em.GetComponentData<PolicySliderData>(e).m_Range.max, step = em.GetComponentData<PolicySliderData>(e).m_Step } : null,
                    }).OrderBy(x => x.locked).ThenBy(x => x.policy).ToList();
        }

        [Api("POST /policies", "Turn a policy on/off for the city, a district, a building or a transit line (slider policies take a value).", Args = "policy; active (bool); value (slider); target ('city' or id)")]
        object Set(ApiRequest r)
        {
            G.RequireCity();
            var pol = G.FindPrefab<PolicyPrefab>(r.Require("policy"));
            var pe = G.EntityOf(pol);
            if (G.IsLocked(pe)) throw new ApiException(403, $"policy '{pol.name}' is locked. {ProgressionApi.WhyLocked(pe)}");
            var sys = G.Sys<PoliciesUISystem>();
            string t = r.Str("target", "city");
            if (t == "city") sys.SetCityPolicy(pe, r.Bool("active", true), r.Float("value"));
            else sys.SetPolicy(G.RequireEntity(t), pe, r.Bool("active", true), r.Float("value"));
            return new { ok = true, policy = pol.name, active = r.Bool("active", true), target = t };
        }
    }

    public static class UI
    {
        public static void ShowPanel(string fullType, int tab = -1)
        {
            try
            {
                var gp = G.Sys<GamePanelUISystem>();
                if (tab >= 0)
                {
                    var t = typeof(GamePanelUISystem).Assembly.GetType(fullType);
                    var m = typeof(GamePanelUISystem).GetMethods().FirstOrDefault(x => x.Name == "ShowPanel" && x.IsGenericMethodDefinition && x.GetParameters().Length == 1 && x.GetParameters()[0].ParameterType == typeof(int));
                    if (t != null && m != null) { m.MakeGenericMethod(t).Invoke(gp, new object[] { tab }); return; }
                }
                gp.ShowPanel(fullType);
            }
            catch (Exception e) { Mod.Log.Warn("ShowPanel: " + e.Message); }
        }
        public static void ClosePanel(string fullType) { try { G.Sys<GamePanelUISystem>().ClosePanel(fullType); } catch (Exception e) { Mod.Log.Warn("ClosePanel: " + e.Message); } }
    }
}
