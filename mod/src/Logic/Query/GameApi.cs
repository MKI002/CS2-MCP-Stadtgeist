using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Game.Buildings;
using Game.City;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Simulation;
using Game.Tools;
using Game.UI.InGame;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Query
{
    public sealed class PrefabApi
    {
        static string KindOf(PrefabBase p)
        {
            switch (p)
            {
                case RoadPrefab _: return "road";
                case PowerLinePrefab _: return "power-line";
                case PipelinePrefab _: return "pipe";
                case TrackPrefab _: return "track";
                case PathwayPrefab _: return "path";
                case NetPrefab _: return "net";
                case ZonePrefab _: return "zone";
                case BuildingPrefab b: return b.GetComponent<Game.Prefabs.ServiceUpgrade>() != null ? "service-upgrade" : b.GetComponent<SpawnableBuilding>() != null ? "growable" : b.GetComponent<CityServiceBuilding>() != null || b.GetComponent<ServiceObject>() != null ? "service-building" : "building";
                case BuildingExtensionPrefab _: return "building-extension";
                case RoutePrefab _: return "transit-line";
                case DistrictPrefab _: return "district";
                case AreaPrefab _: return "area";
                case PolicyPrefab _: return "policy";
                case DevTreeNodePrefab _: return "dev-node";
                case StaticObjectPrefab so: return so.GetComponent<TransportStop>() != null ? "transit-stop" : so.GetComponent<TreeObject>() != null ? "tree" : so.GetComponent<PlantObject>() != null ? "plant" : "prop";
                default: return p.GetType().Name;
            }
        }

        [Api("GET /prefabs", "Search everything you can build or use: roads, power lines, pipes, zones, service buildings, upgrades, signature buildings, parks, transit stops/lines, trees, policies... with lock state, cost, upkeep and size. Growables (houses/shops that spawn on zones) are hidden unless kind=growable.",
            Args = "query (name substring); kind (road|power-line|pipe|track|zone|service-building|service-upgrade|building|transit-stop|transit-line|tree|prop|district|policy|dev-node|growable); unlocked (true = only usable now); limit (default 60)")]
        object Search(ApiRequest r)
        {
            G.RequireCity();
            var em = G.EM;
            string q = r.Str("query"), kind = r.Str("kind");
            bool onlyUnlocked = r.Bool("unlocked", false);
            var res = new List<object>();
            foreach (var (name, e, p) in G.AllPrefabs())
            {
                if (q != null && name.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) continue;
                string k = KindOf(p);
                // without an explicit kind only list things that appear in the game's build menus
                if (kind == null && !em.HasComponent<UIObjectData>(e) && k != "policy" && k != "dev-node") continue;
                if (kind != null ? !k.Equals(kind, StringComparison.OrdinalIgnoreCase) : (k == "growable" || k == "prop" || k == "tree" && q == null || k.EndsWith("Prefab"))) continue;
                bool locked = G.IsLocked(e);
                if (onlyUnlocked && locked) continue;
                uint cost = em.HasComponent<PlaceableObjectData>(e) ? em.GetComponentData<PlaceableObjectData>(e).m_ConstructionCost
                          : em.HasComponent<PlaceableNetData>(e) ? em.GetComponentData<PlaceableNetData>(e).m_DefaultConstructionCost : 0;
                if (em.HasComponent<ServiceUpgradeData>(e)) cost = (uint)em.GetComponentData<ServiceUpgradeData>(e).m_UpgradeCost;
                int? upkeep = em.HasComponent<ConsumptionData>(e) ? em.GetComponentData<ConsumptionData>(e).m_Upkeep : (int?)null;
                int2? lot = em.HasComponent<BuildingData>(e) ? em.GetComponentData<BuildingData>(e).m_LotSize : (int2?)null;
                float? width = em.HasComponent<NetGeometryData>(e) ? em.GetComponentData<NetGeometryData>(e).m_DefaultWidth : (float?)null;
                string group = em.HasComponent<UIObjectData>(e) ? G.PrefabName(em.GetComponentData<UIObjectData>(e).m_Group) : null;
                res.Add(new { name, kind = k, locked, cost = cost > 0 ? (uint?)cost : null, upkeep, lotCells = lot, width, menu = group, unlock = locked ? ProgressionApi.WhyLocked(e) : null });
                if (res.Count >= r.Int("limit", 60)) break;
            }
            return res;
        }

        [Api("GET /prefab", "Details of one prefab: size/footprint (incl. 3D model size like wind turbine rotors), placement rules (road side, shoreline, water), cost, upkeep, consumption, unlock requirements, upgrades it accepts, and effects (local effects with radius, city-wide effects, attractiveness, leisure, pollution) that decide where it should go.", Args = "name; components (bool, debug: list the prefab's ECS components)")]
        object Detail(ApiRequest r)
        {
            G.RequireCity();
            var p = G.FindPrefab<PrefabBase>(r.Require("name"));
            var e = G.EntityOf(p); var em = G.EM;
            var d = new Dictionary<string, object> { ["name"] = p.name, ["kind"] = KindOf(p), ["locked"] = G.IsLocked(e) };
            if (G.IsLocked(e)) d["unlock"] = ProgressionApi.Requirements(e);
            if (em.HasComponent<ObjectGeometryData>(e)) { var g = em.GetComponentData<ObjectGeometryData>(e); d["modelSizeMeters"] = g.m_Size; d["note"] = "keep at least modelSize apart for things with large moving parts (e.g. wind turbines)"; }
            if (em.HasComponent<BuildingData>(e)) { var b = em.GetComponentData<BuildingData>(e); d["lotCells"] = b.m_LotSize; d["lotMeters"] = (float2)b.m_LotSize * 8; }
            if (em.HasComponent<PlaceableObjectData>(e)) { var po = em.GetComponentData<PlaceableObjectData>(e); d["cost"] = po.m_ConstructionCost; d["placement"] = po.m_Flags.ToString(); d["xpReward"] = po.m_XPReward; }
            if (em.HasComponent<PlaceableNetData>(e)) { var pn = em.GetComponentData<PlaceableNetData>(e); d["costPerSegment"] = pn.m_DefaultConstructionCost; d["upkeep"] = pn.m_DefaultUpkeepCost; d["elevationRange"] = new[] { pn.m_ElevationRange.min, pn.m_ElevationRange.max }; }
            if (em.HasComponent<NetGeometryData>(e)) { var ng = em.GetComponentData<NetGeometryData>(e); d["width"] = ng.m_DefaultWidth; d["maxSlope"] = ng.m_MaxSlopeSteepness; }
            if (em.HasComponent<ConsumptionData>(e)) { var c = em.GetComponentData<ConsumptionData>(e); d["upkeep"] = c.m_Upkeep; d["electricity"] = c.m_ElectricityConsumption; d["water"] = c.m_WaterConsumption; d["garbage"] = c.m_GarbageAccumulation; }
            if (em.HasComponent<ServiceUpgradeData>(e)) d["upgradeCost"] = em.GetComponentData<ServiceUpgradeData>(e).m_UpgradeCost;
            if (em.HasBuffer<BuildingUpgradeElement>(e)) d["upgrades"] = em.GetBuffer<BuildingUpgradeElement>(e).AsNativeArray().ToArray().Select(u => new { name = G.PrefabName(u.m_Upgrade), locked = G.IsLocked(u.m_Upgrade) }).ToList();
            if (em.HasBuffer<ServiceUpgradeBuilding>(e)) d["upgradeFor"] = em.GetBuffer<ServiceUpgradeBuilding>(e).AsNativeArray().ToArray().Select(u => G.PrefabName(u.m_Building)).ToList();
            // stamps (interchanges...): their road pieces in the stamp's own frame (x right, z forward), with open ends
            if (em.HasBuffer<Game.Prefabs.SubNet>(e))
            {
                var subs = em.GetBuffer<Game.Prefabs.SubNet>(e, true).AsNativeArray().ToArray();
                var nodeUse = new Dictionary<int, int>();
                foreach (var sn in subs) foreach (int ni in new[] { sn.m_NodeIndex.x, sn.m_NodeIndex.y }) nodeUse[ni] = nodeUse.TryGetValue(ni, out var c) ? c + 1 : 1;
                d["pieces"] = subs.Select(sn => new
                {
                    net = G.PrefabName(sn.m_Prefab),
                    a = new { x = Math.Round(sn.m_Curve.a.x, 1), y = Math.Round(sn.m_Curve.a.y, 1), z = Math.Round(sn.m_Curve.a.z, 1) },
                    d = new { x = Math.Round(sn.m_Curve.d.x, 1), y = Math.Round(sn.m_Curve.d.y, 1), z = Math.Round(sn.m_Curve.d.z, 1) },
                    openEnds = (nodeUse[sn.m_NodeIndex.x] == 1 ? "a" : "") + (nodeUse[sn.m_NodeIndex.y] == 1 ? "d" : ""),
                }).ToList();
            }
            if (em.HasComponent<WaterPipeConnectionData>(e)) { var w = em.GetComponentData<WaterPipeConnectionData>(e); d["pipes"] = new { fresh = w.m_FreshCapacity, sewage = w.m_SewageCapacity, storm = w.m_StormCapacity }; }
            var fx = Effects(e);
            if (fx.Count > 0) d["effects"] = fx;
            if (r.Bool("components")) d["components"] = em.GetComponentTypes(e).Select(t => t.GetManagedType()?.Name).Where(n => n != null).OrderBy(n => n).ToList();
            return d;
        }

        /// <summary>What a building does to its surroundings and the city: local effects (radius), city-wide effects,
        /// attractiveness, leisure, pollution. Decides WHERE it should go (e.g. wellbeing near homes, crime reduction where crime is high).</summary>
        public static Dictionary<string, object> Effects(Entity prefab)
        {
            var em = G.EM; var fx = new Dictionary<string, object>();
            if (em.HasBuffer<LocalModifierData>(prefab))
                fx["local"] = em.GetBuffer<LocalModifierData>(prefab, true).AsNativeArray().ToArray().Select(m => new { type = m.m_Type.ToString(), delta = m.m_Delta.max, mode = m.m_Mode.ToString(), radiusMeters = m.m_Radius.max, overlap = m.m_RadiusCombineMode.ToString() }).ToList();
            if (em.HasBuffer<CityModifierData>(prefab))
                fx["citywide"] = em.GetBuffer<CityModifierData>(prefab, true).AsNativeArray().ToArray().Select(m => new { type = m.m_Type.ToString(), value = m.m_Range.max, mode = m.m_Mode.ToString() }).ToList();
            if (em.HasComponent<AttractionData>(prefab)) fx["attractiveness"] = em.GetComponentData<AttractionData>(prefab).m_Attractiveness;
            if (em.HasComponent<LeisureProviderData>(prefab)) { var l = em.GetComponentData<LeisureProviderData>(prefab); fx["leisure"] = new { type = l.m_LeisureType.ToString(), l.m_Efficiency }; }
            if (em.HasComponent<PollutionData>(prefab)) { var pd = em.GetComponentData<PollutionData>(prefab); if (pd.m_AirPollution + pd.m_GroundPollution + pd.m_NoisePollution > 0) fx["pollution"] = new { air = pd.m_AirPollution, ground = pd.m_GroundPollution, noise = pd.m_NoisePollution }; }
            return fx;
        }
    }

    public sealed class EntityApi
    {
        [Api("GET /entity", "Inspect anything by id: building (kind, level, condition, residents/workers, efficiency, upgrades, district), road segment, area, line.", Args = "id")]
        object Inspect(ApiRequest r)
        {
            G.RequireCity();
            var e = G.RequireEntity(r.Require("id"));
            var em = G.EM;
            var d = new Dictionary<string, object> { ["id"] = Ids.Of(e), ["prefab"] = G.NameOfPrefabOf(e), ["name"] = G.Sys<Game.UI.NameSystem>().GetRenderedLabelName(e) };
            if (em.HasComponent<Game.Objects.Transform>(e)) d["object"] = Scan.DescribeObject(e);
            if (em.HasComponent<Game.Net.Edge>(e) || em.HasComponent<Game.Net.Node>(e)) d["net"] = Scan.DescribeNet(e);
            if (em.HasBuffer<Efficiency>(e)) d["efficiencyPercent"] = Math.Round(BuildingUtils.GetEfficiency(em.GetBuffer<Efficiency>(e, true)) * 100);
            if (em.HasBuffer<Renter>(e)) d["renters"] = em.GetBuffer<Renter>(e).Length;
            if (em.HasComponent<BuildingCondition>(e)) d["condition"] = em.GetComponentData<BuildingCondition>(e).m_Condition;
            if (em.HasBuffer<InstalledUpgrade>(e)) d["upgrades"] = em.GetBuffer<InstalledUpgrade>(e).AsNativeArray().ToArray().Select(u => G.NameOfPrefabOf(u.m_Upgrade)).ToList();
            if (em.HasComponent<Game.Areas.CurrentDistrict>(e)) { var di = em.GetComponentData<Game.Areas.CurrentDistrict>(e).m_District; if (di != Entity.Null) d["district"] = G.Sys<Game.UI.NameSystem>().GetRenderedLabelName(di); }
            if (em.HasBuffer<Game.Notifications.IconElement>(e)) d["problems"] = em.GetBuffer<Game.Notifications.IconElement>(e).AsNativeArray().ToArray().Select(i => G.NameOfPrefabOf(i.m_Icon)).ToList();
            return d;
        }

        [Api("POST /select", "Select an entity in the game (opens its info panel for viewers), optionally gliding the camera to it. Without id: deselect (closes the info panel).", Args = "id; look (default true)")]
        object Select(ApiRequest r)
        {
            G.RequireCity();
            if (!r.Has("id")) { G.Tools.selected = Entity.Null; return new { selected = (string)null }; }
            var e = G.RequireEntity(r.Require("id"));
            G.Tools.selected = e;
            if (r.Bool("look", true)) Director.DirectorSystem.Instance?.SetFollowTarget(Actions.Positions.Of(e), 60);
            return new { selected = Ids.Of(e) };
        }

        [Api("POST /name", "Rename an entity: district, building, transit line, road (renames the whole street), or the city (id='city').", Args = "id; name")]
        object Rename(ApiRequest r)
        {
            G.RequireCity();
            if (r.Require("id") == "city") { G.Sys<CityConfigurationSystem>().cityName = r.Require("name"); return new { city = r.Str("name") }; }
            var e = G.RequireEntity(r.Str("id"));
            if (G.EM.HasComponent<Game.Net.Aggregated>(e)) e = G.EM.GetComponentData<Game.Net.Aggregated>(e).m_Aggregate;
            G.Sys<Game.UI.NameSystem>().SetCustomName(e, r.Require("name"));
            return new { renamed = Ids.Of(e), name = r.Str("name") };
        }
    }

    public sealed class SimulationApi
    {
        static uint s_StopAt;
        [Api("POST /simulation", "Set simulation speed (0 = pause, 1, 2, 4; up to 8) .", Args = "speed")]
        object Speed(ApiRequest r) { G.RequireCity(); if (Core.AutoPilot.PauseHold) throw new ApiException(409, "a road demolition is running with the simulation paused; try again when it has finished"); var s = G.Sys<SimulationSystem>(); s.selectedSpeed = math.clamp(r.Float("speed", 1), 0, 8); s_StopAt = 0; return new { speed = s.selectedSpeed }; }

        [Api("POST /simulation/run", "Run the simulation for N in-game hours at a speed, then go back to the normal idle speed (or pause with pause=true). Returns immediately unless wait=true (then waits until done, max ~10 min).", Args = "hours (default 24); speed (default 4); wait (default false); pause (default false: pause when done)")]
        IEnumerator Run(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            if (Core.AutoPilot.PauseHold) throw new ApiException(409, "a road demolition is running with the simulation paused; try again when it has finished");
            var s = G.Sys<SimulationSystem>();
            uint frames = (uint)(math.clamp(r.Float("hours", 24), 0.1f, 240) * 262144f / 24f);
            s_StopAt = s.frameIndex + frames; s_ThenPause = r.Bool("pause", false);
            s.selectedSpeed = math.clamp(r.Float("speed", 4), 0.5f, 8);
            Watcher.Ensure();
            if (r.Bool("wait", false)) yield return new WaitUntil(() => s.frameIndex >= s_StopAt || s_StopAt == 0, 600);
            yield return new { running = s.selectedSpeed > 0, untilFrame = s_StopAt, frame = s.frameIndex, date = G.Sys<TimeSystem>().GetCurrentDateTime().ToString("yyyy-MM-dd HH:mm") };
        }

        /// <summary>Pauses the sim when a timed run finishes (checked every frame by ApiSystem via a parallel job).</summary>
        static bool s_ThenPause;
        static class Watcher
        {
            static bool s_On;
            public static void Ensure()
            {
                if (s_On) return; s_On = true;
                ApiSystem.Instance.Background(Loop());
            }
            static IEnumerator Loop()
            {
                while (true)
                {
                    var s = G.CityLoaded ? G.Sys<SimulationSystem>() : null;
                    // done: pause only if asked; otherwise back to the idle speed so the city keeps living
                    if (s != null && s_StopAt != 0 && s.frameIndex >= s_StopAt) { s.selectedSpeed = s_ThenPause ? 0 : Core.AutoPilot.AutoSpeed ? Core.AutoPilot.IdleSpeed : 1; s_StopAt = 0; }
                    yield return new WaitFrames(10);
                }
            }
        }

        [Api("POST /game/save", "Save the game under a name.", Args = "name")]
        object Save(ApiRequest r)
        {
            G.RequireCity();
            if (!Player.AllowSaving) return new { ok = true, saved = false, skipped = "saving is turned off by the player in " + Player.Where };   // safety saves inside actions skip too
            string name = r.Str("name", "ClaudeCity " + DateTime.Now.ToString("yyyy-MM-dd HH-mm"));
            var menu = G.Sys<Game.UI.Menu.MenuUISystem>();
            var info = menu.GetSaveInfo(false);
            Colossal.TaskManager.instance.EnqueueTask("SaveLoadGame", async () =>
            {
                UnityEngine.RenderTexture preview = null;
                try
                {
                    // same as the game's own Save button: a real preview image is required
                    preview = Game.UI.ScreenCaptureHelper.CreateRenderTarget("SaveGamePanel", 680, 383);
                    Game.UI.ScreenCaptureHelper.CaptureScreenshot(UnityEngine.Camera.main, preview, new Game.UI.Menu.MenuHelpers.SaveGamePreviewSettings());
                    await GameManager.instance.Save(name, info, Colossal.IO.AssetDatabase.AssetDatabase.user, preview);
                    Mod.Log.Info("saved " + name);
                }
                catch (Exception e) { Mod.Log.Warn("save failed: " + e); }
                finally { if (preview != null) UnityEngine.Object.Destroy(preview); }
            }, 1);
            return new { saving = name };
        }
    }

    public sealed class UiApi
    {
        [Api("POST /ui/panel", "Open or close a game panel for viewers: Economy (tabs Budget=0, Loan=1, Taxation=2, Services=3, Production=4), Progression (Development=0, Milestones=1), CityInfo (Demand=0, Policies=1), Statistics, TransportationOverview, Infoview menu.", Args = "panel (Economy|Progression|CityInfo|Statistics|TransportationOverview|InfoviewMenu); tab; close (bool)")]
        object Panel(ApiRequest r)
        {
            G.RequireCity();
            string full = "Game.UI.InGame." + r.Require("panel") + (r.Str("panel").EndsWith("Panel") || r.Str("panel") == "InfoviewMenu" ? "" : "Panel");
            if (r.Bool("close")) UI.ClosePanel(full); else UI.ShowPanel(full, r.Int("tab", -1));
            return new { panel = full, open = !r.Bool("close") };
        }

        [Api("POST /ui/infoview", "Show an info view (map overlay) like Electricity, Water, Traffic, Pollution, LandValue, Education, Healthcare..., or name='none' to close.", Args = "name")]
        object Infoview(ApiRequest r)
        {
            G.RequireCity();
            string name = r.Require("name");
            if (name.Equals("none", StringComparison.OrdinalIgnoreCase)) { G.Tools.infoview = null; return new { infoview = (string)null }; }
            var p = G.FindPrefab<InfoviewPrefab>(name, false) ?? G.AllPrefabs().Select(x => x.prefab).OfType<InfoviewPrefab>().FirstOrDefault(x => x.name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0);
            if (p == null) throw new ApiException(404, "unknown infoview. Options: " + string.Join(", ", G.AllPrefabs().Select(x => x.prefab).OfType<InfoviewPrefab>().Select(x => x.name)));
            G.Tools.infoview = p;
            return new { infoview = p.name };
        }
    }
}
