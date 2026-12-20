using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Actions;
using ClaudeCity.Core;
using Colossal.Entities;
using Game.Areas;
using Game.Buildings;
using Game.City;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using CityResourceUsage = Game.Simulation.CityProductionStatisticSystem.CityResourceUsage;
using EcoResources = Game.Economy.Resources;

namespace ClaudeCity.Query
{
    /// <summary>
    /// Planning helpers: what a building needs (money, fuel/materials, workers, utilities) and where the
    /// city gets each resource from (local production vs import, deposits on owned land). Read-only.
    /// See notes/supply_chains.md and notes/upkeep.md.
    /// </summary>
    public sealed class NeedsApi
    {
        // =====================================================================================================
        // shared economy context (built once per request)
        // =====================================================================================================
        sealed class Placeholder
        {
            public Entity entity; public string name; public Resource allowed; public Entity lot;
            public bool locked; public int milestone; public string why;
        }

        sealed class Producer { public string name; public string kind; public Resource output, in1, in2; }

        sealed class Eco
        {
            public EntityManager em;
            public ResourcePrefabs rp;
            public NativeArray<int2> cp;
            public NativeArray<CityResourceUsage> use;
            public NativeArray<int> stored;
            public CityProductionCapacityCalculationSystem cap;
            public TradeSystem trade;
            public Entity city;
            float[] m_Owned, m_Unowned;
            List<Placeholder> m_Placeholders;
            List<Producer> m_Producers;
            Dictionary<Resource, int> m_Svc;

            public Eco()
            {
                em = G.EM;
                try { rp = G.Sys<ResourceSystem>().GetPrefabs(); } catch { }
                try
                {
                    var cps = G.Sys<CityProductionStatisticSystem>();
                    cp = cps.GetConsumptionProductions(); use = cps.GetCityResourceUsages();
                }
                catch { }
                try { stored = G.Sys<CountCityStoredResourceSystem>().GetCityStoredResources(); } catch { }
                try { cap = G.Sys<CityProductionCapacityCalculationSystem>(); } catch { }
                try { trade = G.Sys<TradeSystem>(); } catch { }
                try { city = G.Sys<CitySystem>().City; } catch { }
            }

            // ---- resource data -------------------------------------------------------------------------
            public bool Data(Resource r, out ResourceData rd)
            {
                rd = default;
                try { var e = rp[r]; return e != Entity.Null && em.TryGetComponent(e, out rd); } catch { return false; }
            }
            public float MarketPrice(Resource r) => Data(r, out var rd) ? rd.m_Price.x + rd.m_Price.y : 0f;
            public bool IsMaterial(Resource r) => Data(r, out var rd) && rd.m_Weight > 0f;

            static int Idx(Resource r) => EconomyUtils.GetResourceIndex(r);
            public int2 ConsProd(Resource r) { int i = Idx(r); return cp.IsCreated && i >= 0 && i < cp.Length ? cp[i] : default; }
            public CityResourceUsage Usage(Resource r) { int i = Idx(r); return use.IsCreated && i >= 0 && i < use.Length ? use[i] : default; }
            public int Stored(Resource r) { int i = Idx(r); return stored.IsCreated && i >= 0 && i < stored.Length ? stored[i] : 0; }
            public int Capacity(Resource r) { try { return cap != null ? cap.GetProductionCapacity(r) : 0; } catch { return 0; } }

            public float? TradeSurcharge(Resource r, bool import)
            {
                try
                {
                    if (trade == null || city == Entity.Null || !em.HasBuffer<CityModifier>(city)) return null;
                    float v = trade.GetBestTradePriceAmongTypes(r, OutsideConnectionTransferType.All, import, em.GetBuffer<CityModifier>(city, true));
                    if (float.IsNaN(v) || float.IsInfinity(v) || math.abs(v) > 1e7f) return null;
                    return (float)Math.Round(v, 3);
                }
                catch { return null; }
            }

            // ---- natural resources on map tiles ----------------------------------------------------------
            void EnsureFeatures()
            {
                if (m_Owned != null) return;
                int n = (int)MapFeature.Count;
                m_Owned = new float[n]; m_Unowned = new float[n];
                try
                {
                    var q = em.CreateEntityQuery(ComponentType.ReadOnly<MapTile>(), ComponentType.ReadOnly<MapFeatureElement>());
                    using (var arr = q.ToEntityArray(Allocator.Temp))
                        foreach (var t in arr)
                        {
                            var buf = em.GetBuffer<MapFeatureElement>(t, true);
                            var dst = em.HasComponent<Native>(t) ? m_Unowned : m_Owned;
                            for (int i = 0; i < n && i < buf.Length; i++) dst[i] += buf[i].m_Amount;
                        }
                }
                catch { }
            }
            public float Owned(MapFeature f) { EnsureFeatures(); int i = (int)f; return i >= 0 && i < m_Owned.Length ? m_Owned[i] : 0; }
            public float Unowned(MapFeature f) { EnsureFeatures(); int i = (int)f; return i >= 0 && i < m_Unowned.Length ? m_Unowned[i] : 0; }

            // ---- extractor placeholders ------------------------------------------------------------------
            public List<Placeholder> Placeholders
            {
                get
                {
                    if (m_Placeholders != null) return m_Placeholders;
                    m_Placeholders = new List<Placeholder>();
                    try
                    {
                        var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlaceholderBuildingData>(), ComponentType.ReadOnly<BuildingPropertyData>(), ComponentType.ReadOnly<PrefabData>());
                        using (var arr = q.ToEntityArray(Allocator.Temp))
                            foreach (var e in arr)
                            {
                                try
                                {
                                    if (em.GetComponentData<PlaceholderBuildingData>(e).m_Type != BuildingType.ExtractorBuilding) continue;
                                    var p = new Placeholder { entity = e, name = G.PrefabName(e), allowed = em.GetComponentData<BuildingPropertyData>(e).m_AllowedManufactured, locked = G.IsLocked(e) };
                                    if (p.name == null || p.allowed == Resource.NoResource) continue;
                                    if (em.HasBuffer<Game.Prefabs.SubArea>(e))
                                        foreach (var sa in em.GetBuffer<Game.Prefabs.SubArea>(e, true))
                                            if (em.HasComponent<ExtractorAreaData>(sa.m_Prefab)) { p.lot = sa.m_Prefab; break; }
                                    if (p.locked)
                                    {
                                        try { p.milestone = Game.UI.InGame.ProgressionUtils.GetRequiredMilestone(em, e); } catch { }
                                        try { p.why = ProgressionApi.WhyLocked(e); } catch { }
                                    }
                                    m_Placeholders.Add(p);
                                }
                                catch { }
                            }
                    }
                    catch { }
                    return m_Placeholders;
                }
            }

            /// <summary>ExtractorCompanySystem.GetRequiredMapFeature, via EntityManager.</summary>
            public MapFeature RequiredFeature(Resource r, Entity lot)
            {
                try
                {
                    if (!Data(r, out var rd) || !rd.m_RequireNaturalResource) return MapFeature.None;
                    if (lot == Entity.Null || !em.TryGetComponent<ExtractorAreaData>(lot, out var ead) || !ead.m_RequireNaturalResource) return MapFeature.None;
                    return ead.m_MapFeature;
                }
                catch { return MapFeature.None; }
            }

            public List<Placeholder> ExtractorsFor(Resource r) => Placeholders.Where(p => (p.allowed & r) != 0).ToList();

            // ---- company prefabs (production chain graph) ------------------------------------------------
            public List<Producer> Producers
            {
                get
                {
                    if (m_Producers != null) return m_Producers;
                    m_Producers = new List<Producer>();
                    try
                    {
                        var q = em.CreateEntityQuery(ComponentType.ReadOnly<IndustrialProcessData>(), ComponentType.ReadOnly<PrefabData>());
                        using (var arr = q.ToEntityArray(Allocator.Temp))
                            foreach (var e in arr)
                            {
                                try
                                {
                                    if (em.HasComponent<StorageCompanyData>(e)) continue;
                                    var ip = em.GetComponentData<IndustrialProcessData>(e);
                                    if (ip.m_Output.m_Resource == Resource.NoResource) continue;
                                    string kind = em.HasComponent<ServiceCompanyData>(e) ? "commercial"
                                                : em.HasComponent<ExtractorCompanyData>(e) ? "extractor"
                                                : !IsMaterial(ip.m_Output.m_Resource) ? "office" : "industrial";
                                    m_Producers.Add(new Producer { name = G.PrefabName(e), kind = kind, output = ip.m_Output.m_Resource, in1 = ip.m_Input1.m_Resource, in2 = ip.m_Input2.m_Resource });
                                }
                                catch { }
                            }
                    }
                    catch { }
                    return m_Producers;
                }
            }

            /// <summary>Recipes (non-commercial, non-extractor) that output r, grouped by inputs.</summary>
            public List<Dictionary<string, object>> Recipes(Resource r)
            {
                return Producers.Where(p => p.output == r && (p.kind == "industrial" || p.kind == "office"))
                    .GroupBy(p => (p.kind, p.in1, p.in2))
                    .Select(g =>
                    {
                        var inputs = new List<string>();
                        if (g.Key.in1 != Resource.NoResource) inputs.Add(g.Key.in1.ToString());
                        if (g.Key.in2 != Resource.NoResource && g.Key.in2 != g.Key.in1) inputs.Add(g.Key.in2.ToString());
                        var d = new Dictionary<string, object> { ["kind"] = g.Key.kind, ["inputs"] = inputs, ["companyPrefabs"] = g.Count() };
                        d["examples"] = g.Select(p => p.name).Where(n => n != null).OrderBy(n => n).Take(2).ToList();
                        // local availability of each input (city production per month)
                        if (inputs.Count > 0)
                            d["inputsProducedLocally"] = inputs.ToDictionary(n => n, n => Enum.TryParse<Resource>(n, out var ir) ? ConsProd(ir).y : 0);
                        return d;
                    }).ToList();
            }

            // ---- service building material consumption (accumulator in the game is unreliable) ----------
            public Dictionary<Resource, int> ServiceConsumption
            {
                get
                {
                    if (m_Svc != null) return m_Svc;
                    m_Svc = new Dictionary<Resource, int>();
                    try
                    {
                        var q = em.CreateEntityQuery(new EntityQueryDesc
                        {
                            All = new[] { ComponentType.ReadOnly<CityServiceUpkeep>(), ComponentType.ReadOnly<PrefabRef>() },
                            None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
                        });
                        using (var arr = q.ToEntityArray(Allocator.Temp))
                            foreach (var e in arr)
                            {
                                try
                                {
                                    var prefab = em.GetComponentData<PrefabRef>(e).m_Prefab;
                                    foreach (var u in Upkeeps(em, e, prefab, Inactive(em, e)))
                                    {
                                        if (u.res == Resource.Money || u.amount <= 0) continue;
                                        m_Svc.TryGetValue(u.res, out int v); m_Svc[u.res] = v + u.amount;
                                    }
                                }
                                catch { }
                            }
                    }
                    catch { }
                    return m_Svc;
                }
            }
        }

        // =====================================================================================================
        // upkeep list (re-implementation of CityServiceUpkeepSystem.GetUpkeepWithUsageScale with EntityManager)
        // =====================================================================================================
        struct Upkeep { public Resource res; public int amount; public int full; public bool scale; }

        static bool Inactive(EntityManager em, Entity e)
            => e != Entity.Null && em.TryGetComponent<Building>(e, out var b) && BuildingUtils.CheckOption(b, BuildingOption.Inactive);

        static void Merge(List<Upkeep> list, Upkeep u)
        {
            for (int i = 0; i < list.Count; i++)
                if (list[i].res == u.res && list[i].scale == u.scale)
                {
                    var x = list[i]; x.amount += u.amount; x.full += u.full; list[i] = x; return;
                }
            list.Add(u);
        }

        /// <summary>Upkeep entries (prefab + installed upgrades), usage-scaled when entity is a placed building.</summary>
        static List<Upkeep> Upkeeps(EntityManager em, Entity entity, Entity prefab, bool mainDisabled)
        {
            var list = new List<Upkeep>();
            if (prefab != Entity.Null && em.HasBuffer<ServiceUpkeepData>(prefab))
                foreach (var it in em.GetBuffer<ServiceUpkeepData>(prefab, true))
                {
                    int amt = it.m_Upkeep.m_Amount;
                    if (it.m_ScaleWithUsage && entity != Entity.Null && em.TryGetComponent<ServiceUsage>(entity, out var su)) amt = (int)(amt * su.m_Usage);
                    list.Add(new Upkeep { res = it.m_Upkeep.m_Resource, amount = amt, full = it.m_Upkeep.m_Amount, scale = it.m_ScaleWithUsage });
                }
            if (entity == Entity.Null || !em.HasBuffer<InstalledUpgrade>(entity)) return list;
            foreach (var iu in em.GetBuffer<InstalledUpgrade>(entity, true).AsNativeArray().ToArray())
            {
                bool off = BuildingUtils.CheckOption(iu, BuildingOption.Inactive);
                if (!em.TryGetComponent<PrefabRef>(iu.m_Upgrade, out var pr) || !em.HasBuffer<ServiceUpkeepData>(pr.m_Prefab)) continue;
                foreach (var it in em.GetBuffer<ServiceUpkeepData>(pr.m_Prefab, true).AsNativeArray().ToArray())
                {
                    int amt = it.m_Upkeep.m_Amount, full = amt;
                    if (it.m_Upkeep.m_Resource == Resource.Money) { if (!mainDisabled && off) amt = full = (amt + 5) / 10; }
                    else if (off) continue;
                    if (it.m_ScaleWithUsage && em.TryGetComponent<ServiceUsage>(iu.m_Upgrade, out var su)) amt = (int)(amt * su.m_Usage);
                    Merge(list, new Upkeep { res = it.m_Upkeep.m_Resource, amount = amt, full = full, scale = it.m_ScaleWithUsage });
                }
            }
            return list;
        }

        static float UpkeepMultiplier(EntityManager em, Entity entity, Resource r)
        {
            float m = 1f;
            try
            {
                if (entity == Entity.Null || !em.HasBuffer<InstalledUpgrade>(entity)) return 1f;
                foreach (var iu in em.GetBuffer<InstalledUpgrade>(entity, true).AsNativeArray().ToArray())
                {
                    if (!em.TryGetComponent<PrefabRef>(iu.m_Upgrade, out var pr) || !em.HasBuffer<UpkeepModifierData>(pr.m_Prefab)) continue;
                    foreach (var md in em.GetBuffer<UpkeepModifierData>(pr.m_Prefab, true).AsNativeArray().ToArray())
                        if (md.m_Resource == r) m *= md.m_Multiplier;
                }
            }
            catch { }
            return m;
        }

        // =====================================================================================================
        // helpers
        // =====================================================================================================
        static void Try(Dictionary<string, object> d, string key, Func<object> f)
        {
            try { var v = f(); if (v != null) d[key] = v; }
            catch (Exception ex) { d[key + "Error"] = ex.GetType().Name + ": " + ex.Message; }
        }

        static string KindOf(EntityManager em, Entity p)
        {
            if (em.HasComponent<ServiceUpgradeData>(p)) return "service-upgrade";
            if (em.TryGetComponent<PlaceholderBuildingData>(p, out var ph)) return ph.m_Type == BuildingType.ExtractorBuilding ? "extractor-placeholder" : "placeholder";
            if (em.HasComponent<SpawnableBuildingData>(p)) return "growable";
            if (em.HasComponent<ServiceObjectData>(p) && em.HasComponent<BuildingData>(p)) return "service-building";
            if (em.HasComponent<BuildingData>(p)) return "building";
            if (em.HasComponent<IndustrialProcessData>(p)) return "company";
            return G.Prefabs.TryGetPrefab<PrefabBase>(p, out var pb) && pb != null ? pb.GetType().Name : "unknown";
        }

        static object Unlock(Placeholder p)
            => p.locked ? (object)new { locked = true, milestone = p.milestone > 0 ? (int?)p.milestone : null, why = string.IsNullOrEmpty(p.why) ? null : p.why } : new { locked = false };

        static string LockText(Placeholder p)
            => !p.locked ? "unlocked" : p.milestone > 0 ? $"locked: Milestone {p.milestone}" : "locked" + (string.IsNullOrEmpty(p.why) ? "" : " (" + p.why + ")");

        static string N(double v) => Math.Round(v).ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

        static object CityRow(Eco eco, Resource r)
        {
            var cp = eco.ConsProd(r); var u = eco.Usage(r);
            eco.ServiceConsumption.TryGetValue(r, out int svc);
            return new
            {
                produced = cp.y, consumedByCompanies = cp.x, consumedByCitizens = u.m_Citizens, consumedByServices = svc,
                importExport = u.m_ImportExport, stored = eco.Stored(r),
                balance = cp.y - (cp.x + u.m_Citizens + svc),
            };
        }

        /// <summary>Local production potential of a raw (extractable) resource: placeholders, required deposit, owned amount.</summary>
        static Dictionary<string, object> LocalPotential(Eco eco, Resource r, out MapFeature feature, out List<Placeholder> ex)
        {
            feature = MapFeature.None;
            ex = eco.ExtractorsFor(r);
            if (ex.Count == 0) return null;
            foreach (var p in ex) { var f = eco.RequiredFeature(r, p.lot); if (f != MapFeature.None) { feature = f; break; } }
            var d = new Dictionary<string, object>
            {
                ["requiredMapFeature"] = feature == MapFeature.None ? "none" : feature.ToString(),
                ["extractors"] = ex.Select(p => (object)new { placeholder = p.name, unlock = Unlock(p) }).ToList(),
            };
            if (feature != MapFeature.None)
            {
                d["ownedAmount"] = Math.Round(eco.Owned(feature));
                d["unownedAmount"] = Math.Round(eco.Unowned(feature));
            }
            return d;
        }

        // =====================================================================================================
        // GET /building/needs
        // =====================================================================================================
        [Api("GET /building/needs", "Everything a building (prefab or placed) needs, for planning: money upkeep (+wages), fuel/material upkeep with cost, where each material comes from in the city (local production vs import), which extractor/industry could supply it locally and whether owned land has the deposit, workers by education, electricity/water/garbage, pollution, placement flags; for placed buildings also efficiency factors, problems and current material source (import/local).",
            Args = "prefab=<name> OR id=<placed building id>")]
        object Needs(ApiRequest r)
        {
            G.RequireCity();
            var em = G.EM;
            Entity entity = Entity.Null, prefab;
            if (r.Has("id"))
            {
                entity = G.RequireEntity(r.Require("id"), "building");
                prefab = G.PrefabOf(entity);
                if (prefab == Entity.Null) throw new ApiException(400, $"entity {r.Str("id")} has no prefab");
            }
            else prefab = G.EntityOf(G.FindPrefab<PrefabBase>(r.Require("prefab")));

            bool placed = entity != Entity.Null;
            var eco = new Eco();
            var advice = new List<string>();
            var d = new Dictionary<string, object> { ["prefab"] = G.PrefabName(prefab) };
            if (placed) d["id"] = Ids.Of(entity);
            Try(d, "kind", () => KindOf(em, prefab));
            Try(d, "unlock", () =>
            {
                if (!G.IsLocked(prefab)) return new { locked = false };
                int ms = 0; try { ms = Game.UI.InGame.ProgressionUtils.GetRequiredMilestone(em, prefab); } catch { }
                string why = null; try { why = ProgressionApi.WhyLocked(prefab); } catch { }
                return (object)new { locked = true, milestone = ms > 0 ? (int?)ms : null, why = string.IsNullOrEmpty(why) ? null : why };
            });

            bool inactive = false;
            try { inactive = placed && Inactive(em, entity); } catch { }
            if (inactive) d["inactive"] = true;
            List<Upkeep> ups = null;
            try { ups = Upkeeps(em, placed ? entity : Entity.Null, prefab, inactive); }
            catch (Exception ex) { d["upkeepError"] = ex.Message; ups = new List<Upkeep>(); }

            // ---- money -------------------------------------------------------------------------------
            Try(d, "money", () => MoneySection(eco, em, entity, prefab, ups, inactive, advice));

            // ---- materials ---------------------------------------------------------------------------
            var mats = new List<object>();
            foreach (var u in ups)
            {
                if (u.res == Resource.Money) continue;
                var m = new Dictionary<string, object> { ["resource"] = u.res.ToString() };
                try { MaterialEntry(eco, em, entity, u, m, advice); }
                catch (Exception ex) { m["error"] = ex.Message; }
                mats.Add(m);
            }
            if (mats.Count > 0) d["materials"] = mats;

            // ---- output (power plants, resource producers) ---------------------------------------------
            Try(d, "produces", () =>
            {
                var o = new Dictionary<string, object>();
                if (em.TryGetComponent<PowerPlantData>(prefab, out var pp) && pp.m_ElectricityProduction > 0) o["electricityCapacity"] = pp.m_ElectricityProduction;
                if (placed && em.TryGetComponent<ElectricityProducer>(entity, out var ep)) { o["electricityCapacityNow"] = ep.m_Capacity; o["electricityLastProduction"] = ep.m_LastProduction; }
                if (placed && em.TryGetComponent<ServiceUsage>(entity, out var su)) o["usagePercent"] = Math.Round(su.m_Usage * 100);
                if (em.HasBuffer<ResourceProductionData>(prefab))
                    o["resources"] = em.GetBuffer<ResourceProductionData>(prefab, true).AsNativeArray().ToArray()
                        .Select(x => (object)new { resource = x.m_Type.ToString(), rate = x.m_ProductionRate, storage = x.m_StorageCapacity }).ToList();
                return o.Count > 0 ? o : null;
            });

            // ---- company inside (zoned / extractor buildings) -------------------------------------------
            if (placed) Try(d, "companies", () =>
            {
                if (!em.HasBuffer<Renter>(entity)) return null;
                var list = new List<object>();
                foreach (var rn in em.GetBuffer<Renter>(entity, true).AsNativeArray().ToArray())
                {
                    var cpf = G.PrefabOf(rn.m_Renter);
                    if (cpf == Entity.Null || !em.TryGetComponent<IndustrialProcessData>(cpf, out var ip)) continue;
                    var ins = new[] { ip.m_Input1, ip.m_Input2 }.Where(s => s.m_Resource != Resource.NoResource).Select(s => s.m_Resource.ToString()).Distinct().ToList();
                    list.Add(new { id = Ids.Of(rn.m_Renter), prefab = G.PrefabName(cpf), output = ip.m_Output.m_Resource.ToString(), inputs = ins });
                }
                return list.Count > 0 ? list : null;
            });

            // ---- workers -----------------------------------------------------------------------------
            Try(d, "workers", () => WorkersSection(em, entity, prefab));

            // ---- utilities ---------------------------------------------------------------------------
            Try(d, "utilities", () =>
            {
                var o = new Dictionary<string, object>();
                if (em.TryGetComponent<ConsumptionData>(prefab, out var c))
                {
                    o["electricity"] = Math.Round(c.m_ElectricityConsumption, 1); o["water"] = Math.Round(c.m_WaterConsumption, 1);
                    o["garbage"] = Math.Round(c.m_GarbageAccumulation, 1); if (c.m_TelecomNeed > 0) o["telecom"] = Math.Round(c.m_TelecomNeed, 2);
                }
                if (placed)
                {
                    if (em.TryGetComponent<ElectricityConsumer>(entity, out var ec))
                        o["electricityNow"] = new { wanted = ec.m_WantedConsumption, fulfilled = ec.m_FulfilledConsumption, flags = ec.m_Flags.ToString() };
                    if (em.TryGetComponent<WaterConsumer>(entity, out var wc))
                        o["waterNow"] = new { wanted = wc.m_WantedConsumption, fresh = wc.m_FulfilledFresh, sewage = wc.m_FulfilledSewage, flags = wc.m_Flags.ToString() };
                    if (em.TryGetComponent<GarbageProducer>(entity, out var gp)) o["garbageNow"] = gp.m_Garbage;
                }
                return o.Count > 0 ? o : null;
            });

            // ---- pollution ---------------------------------------------------------------------------
            Try(d, "pollution", () => em.TryGetComponent<PollutionData>(prefab, out var p) && (p.m_AirPollution != 0 || p.m_GroundPollution != 0 || p.m_NoisePollution != 0)
                ? new { air = Math.Round(p.m_AirPollution, 1), ground = Math.Round(p.m_GroundPollution, 1), noise = Math.Round(p.m_NoisePollution, 1) } : null);

            // ---- placement ---------------------------------------------------------------------------
            Try(d, "placement", () =>
            {
                var o = new Dictionary<string, object>();
                if (em.TryGetComponent<BuildingData>(prefab, out var bd)) { o["lotCells"] = new[] { bd.m_LotSize.x, bd.m_LotSize.y }; o["buildingFlags"] = bd.m_Flags.ToString(); }
                if (em.TryGetComponent<PlaceableObjectData>(prefab, out var po)) { o["placementFlags"] = po.m_Flags.ToString(); o["cost"] = po.m_ConstructionCost; }
                if (em.TryGetComponent<ServiceUpgradeData>(prefab, out var sud)) o["upgradeCost"] = sud.m_UpgradeCost;
                if (placed && em.TryGetComponent<Building>(entity, out var b)) o["roadConnected"] = b.m_RoadEdge != Entity.Null;
                return o.Count > 0 ? o : null;
            });

            // ---- placed: efficiency / problems / utility connection points --------------------------------
            if (placed)
            {
                Try(d, "efficiency", () =>
                {
                    if (!em.HasBuffer<Efficiency>(entity)) return null;
                    var buf = em.GetBuffer<Efficiency>(entity, true);
                    var f = new Dictionary<string, object>();
                    foreach (var x in buf.AsNativeArray().ToArray())
                        if (math.abs(x.m_Efficiency - 1f) > 0.001f) f[x.m_Factor.ToString()] = Math.Round(x.m_Efficiency * 100);
                    return new { percent = Math.Round(BuildingUtils.GetEfficiency(em.GetBuffer<Efficiency>(entity, true)) * 100), factors = f };
                });
                Try(d, "problems", () => { var p = Connections.Problems(entity); return p.Count > 0 ? p : null; });
                Try(d, "connectionPoints", () =>
                {
                    var s = Connections.Of(entity);
                    return s.Count > 0 ? s.Select(x => (object)new { x.layer, x.connected }).ToList() : null;
                });
                try
                {
                    if (em.TryGetComponent<Game.Buildings.ResourceConsumer>(entity, out var rc) && rc.m_ResourceAvailability == 0 && mats.Count > 0)
                        advice.Add("Out of materials: the building has no stock (power plants then produce nothing). Check the material sources below.");
                }
                catch { }
            }

            if (advice.Count > 0) d["advice"] = advice;
            return d;
        }

        object MoneySection(Eco eco, EntityManager em, Entity entity, Entity prefab, List<Upkeep> ups, bool inactive, List<string> advice)
        {
            bool placed = entity != Entity.Null;
            float moneyPrice = eco.MarketPrice(Resource.Money);
            if (moneyPrice <= 0) moneyPrice = 1f;
            int baseUpkeep = ups.Where(u => u.res == Resource.Money).Sum(u => u.full);
            var o = new Dictionary<string, object> { ["baseUpkeepPerMonth"] = baseUpkeep };
            int materialCost = 0;
            foreach (var u in ups)
                if (u.res != Resource.Money) materialCost += (int)math.round(u.amount * eco.MarketPrice(u.res));
            if (materialCost > 0) o["materialCostPerMonth"] = materialCost;

            // wages at full staff (planning estimate)
            EconomyParameterData econ = default; bool haveEcon = false;
            try
            {
                var q = em.CreateEntityQuery(ComponentType.ReadOnly<EconomyParameterData>());
                if (!q.IsEmptyIgnoreFilter) { econ = q.GetSingleton<EconomyParameterData>(); haveEcon = true; }
            }
            catch { }
            if (haveEcon && baseUpkeep > 0)
                try
                {
                    if (em.TryGetComponent<WorkplaceData>(prefab, out var wd) && wd.m_MaxWorkers > 0)
                    {
                        int lvl = em.TryGetComponent<SpawnableBuildingData>(prefab, out var sb) ? sb.m_Level : 1;
                        var wp = EconomyUtils.CalculateNumberOfWorkplaces(wd.m_MaxWorkers, wd.m_Complexity, lvl);
                        int w = 0; for (int i = 0; i < 5; i++) w += wp[i] * econ.GetWage(i, true);
                        o["wagesAtFullStaffPerMonth"] = w;
                    }
                }
                catch { }

            if (!placed)
            {
                o["estimatedTotalPerMonth"] = baseUpkeep + materialCost + (o.TryGetValue("wagesAtFullStaffPerMonth", out var ws) ? (int)ws : 0);
                o["note"] = "prefab values at 100% budget; materials at full usage and market price; wages assume full staff (budget scales base+wages, not materials)";
                return o;
            }

            // placed: re-implementation of CityServiceBudgetJob for this building (notes/upkeep.md, recipe B)
            int wages = 0;
            if (!inactive && haveEcon && em.HasBuffer<Employee>(entity))
                foreach (var emp in em.GetBuffer<Employee>(entity, true).AsNativeArray().ToArray()) wages += econ.GetWage(emp.m_Level, true);
            o["wagesPerMonth"] = wages;
            int pct = 100;
            try
            {
                if (em.TryGetComponent<ServiceObjectData>(prefab, out var sod) && sod.m_Service != Entity.Null)
                {
                    int b = G.Sys<CityServiceBudgetSystem>().GetServiceBudget(sod.m_Service);
                    if (b > 0) pct = b;
                    o["service"] = G.PrefabName(sod.m_Service);
                }
            }
            catch { }
            o["budgetPercent"] = pct;
            float money = 0;
            foreach (var u in ups)
            {
                if (u.res != Resource.Money) continue;
                float v = u.amount * moneyPrice;
                try { if (eco.city != Entity.Null && em.HasBuffer<CityModifier>(eco.city)) CityUtils.ApplyModifier(ref v, em.GetBuffer<CityModifier>(eco.city, true), CityModifierType.CityServiceBuildingBaseUpkeepCost); } catch { }
                v += wages;
                if (inactive) v *= 0.1f;
                money += v * (pct / 100f);
            }
            if (ups.All(u => u.res != Resource.Money)) o["note"] = "no money upkeep entry: wages are not charged through the service budget for this building";
            o["moneyCostPerMonth"] = (int)math.round(money);
            o["estimatedTotalPerMonth"] = (int)math.round(money) + materialCost;
            if (materialCost > 0 && materialCost > money * 0.5f)
                advice.Add($"Materials are a large part of the running cost ({N(materialCost)}/month of {N(money + materialCost)}). They are billed at market price whether imported or local, and scale with usage: don't run the building far above what's needed.");
            return o;
        }

        static object WorkersSection(EntityManager em, Entity entity, Entity prefab)
        {
            bool placed = entity != Entity.Null;
            if (!em.TryGetComponent<WorkplaceData>(prefab, out var wd)) return null;
            int max = wd.m_MaxWorkers;
            if (placed && em.TryGetComponent<WorkProvider>(entity, out var wpv)) max = wpv.m_MaxWorkers;
            if (max <= 0) return null;
            int lvl = em.TryGetComponent<SpawnableBuildingData>(prefab, out var sb) ? sb.m_Level : 1;
            var wp = EconomyUtils.CalculateNumberOfWorkplaces(max, wd.m_Complexity, lvl);
            var o = new Dictionary<string, object>
            {
                ["max"] = max, ["complexity"] = wd.m_Complexity.ToString(),
                ["byEducation"] = new { uneducated = wp.m_Uneducated, poorlyEducated = wp.m_PoorlyEducated, educated = wp.m_Educated, wellEducated = wp.m_WellEducated, highlyEducated = wp.m_HighlyEducated },
            };
            if (placed && em.HasBuffer<Employee>(entity))
            {
                var lv = new int[5]; int n = 0;
                foreach (var e in em.GetBuffer<Employee>(entity, true).AsNativeArray().ToArray()) { n++; if (e.m_Level < 5) lv[e.m_Level]++; }
                o["employed"] = n;
                o["employedByEducation"] = new { uneducated = lv[0], poorlyEducated = lv[1], educated = lv[2], wellEducated = lv[3], highlyEducated = lv[4] };
            }
            return o;
        }

        static void MaterialEntry(Eco eco, EntityManager em, Entity entity, Upkeep u, Dictionary<string, object> m, List<string> advice)
        {
            bool placed = entity != Entity.Null;
            var res = u.res;
            string rn = res.ToString();
            float price = eco.MarketPrice(res);
            m["amountPerMonth"] = u.amount;
            if (placed && u.scale && u.full != u.amount) m["amountAtFullUsage"] = u.full;
            if (u.scale) m["scalesWithUsage"] = true;
            m["costPerMonth"] = (int)math.round(u.amount * price);
            m["unitPrice"] = Math.Round(price, 2);
            if (placed)
            {
                float mul = UpkeepMultiplier(em, entity, res);
                if (math.abs(mul - 1f) > 0.001f) m["consumptionMultiplier"] = Math.Round(mul, 2);
            }
            var surcharge = eco.TradeSurcharge(res, true);
            if (surcharge.HasValue) m["importSurchargePerUnit"] = surcharge.Value;

            // city-wide numbers
            int2 cp = eco.ConsProd(res); var usage = eco.Usage(res);
            try { m["city"] = CityRow(eco, res); } catch { }

            // building's own stock and current source
            string source = null;
            if (placed)
            {
                try
                {
                    if (em.HasBuffer<EcoResources>(entity)) m["stock"] = EconomyUtils.GetResources(res, em.GetBuffer<EcoResources>(entity, true));
                    if (em.TryGetComponent<Game.Buildings.ResourceConsumer>(entity, out var rc)) m["availabilityPercent"] = Math.Round(rc.m_ResourceAvailability / 2.55);
                }
                catch { }
                try
                {
                    var trips = new List<object>(); int nImp = 0, nLocal = 0;
                    if (em.HasBuffer<Game.Vehicles.OwnedVehicle>(entity))
                        foreach (var ov in em.GetBuffer<Game.Vehicles.OwnedVehicle>(entity, true).AsNativeArray().ToArray())
                        {
                            var v = ov.m_Vehicle;
                            if (!em.TryGetComponent<Game.Vehicles.DeliveryTruck>(v, out var dt)) continue;
                            if ((dt.m_State & Game.Vehicles.DeliveryTruckFlags.Buying) == 0 || (dt.m_Resource & res) == 0) continue;
                            var tgt = em.TryGetComponent<Target>(v, out var t) ? t.m_Target : Entity.Null;
                            bool imp = tgt != Entity.Null && em.HasComponent<Game.Objects.OutsideConnection>(tgt);
                            if (imp) nImp++; else nLocal++;
                            trips.Add(new { from = imp ? "import" : "local", seller = G.NameOfPrefabOf(tgt), amount = dt.m_Amount });
                        }
                    bool? ctImport = null;
                    if (em.HasBuffer<CurrentTrading>(entity))
                        foreach (var ct in em.GetBuffer<CurrentTrading>(entity, true).AsNativeArray().ToArray())
                            if ((ct.m_TradingResource & res) != 0) ctImport = (ctImport ?? false) || ct.m_OutsideConnectionType != OutsideConnectionTransferType.None;
                    if (trips.Count > 0)
                    {
                        m["deliveriesUnderway"] = trips;
                        source = nImp > 0 && nLocal > 0 ? "mixed" : nImp > 0 ? "import" : "local";
                    }
                    else if (ctImport.HasValue) source = ctImport.Value ? "import" : "local";
                    m["currentSource"] = source ?? "unknown (no purchase underway)";
                }
                catch { }
            }

            // local producers
            var lp = new Dictionary<string, object>();
            MapFeature feature = MapFeature.None; List<Placeholder> ex = null;
            try
            {
                var pot = LocalPotential(eco, res, out feature, out ex);
                if (pot != null) foreach (var kv in pot) lp[kv.Key] = kv.Value;
            }
            catch { }
            List<Dictionary<string, object>> recipes = null;
            try { recipes = eco.Recipes(res); if (recipes.Count > 0) lp["companies"] = recipes; } catch { }
            if (lp.Count > 0) m["localProducers"] = lp;
            if (lp.TryGetValue("requiredMapFeature", out var rf)) m["requiredMapFeature"] = rf;
            if (lp.TryGetValue("ownedAmount", out var oa)) m["ownedFeatureAmount"] = oa;

            // ---- advice --------------------------------------------------------------------------------
            try
            {
                eco.ServiceConsumption.TryGetValue(res, out int svc);
                int demand = cp.x + usage.m_Citizens + svc;
                bool importing = source == "import" || source == "mixed" || usage.m_ImportExport < 0 || cp.y < demand;
                string head = importing
                    ? $"{rn} is " + (source == "import" ? "being imported for this building" : $"short locally (city makes {N(cp.y)}/month, uses ~{N(demand)}/month" + (usage.m_ImportExport < 0 ? $", net import ~{N(-usage.m_ImportExport)}/month" : "") + ")") + "."
                    : $"{rn} is produced locally ({N(cp.y)}/month vs ~{N(demand)}/month used).";
                if (!importing) { advice.Add(head); return; }
                if (ex != null && ex.Count > 0)
                {
                    var pick = ex.OrderBy(p => p.locked).First();
                    string names = string.Join(", ", ex.Select(p => $"'{p.name}' ({LockText(p)})"));
                    if (feature == MapFeature.None)
                        advice.Add($"{head} {names} can produce it without a natural deposit (place it with a work area on owned land).");
                    else
                    {
                        float own = eco.Owned(feature), un = eco.Unowned(feature);
                        string share = feature == MapFeature.Ore && (res == Resource.Coal || res == Resource.Ore || res == Resource.Stone) ? " (Coal, Ore and Stone extractors all mine the Ore deposit)" : "";
                        if (own > 0)
                            advice.Add($"{head} Owned land has {feature} deposits (amount {N(own)}){share}: {names} could supply it locally. Draw the work area over the deposit (GET /map/tiles?owned=owned shows which owned tiles have it).");
                        else if (un > 0)
                            advice.Add($"{head} No {feature} deposit on owned land; unowned tiles have {N(un)}. Buy tiles with {feature} (GET /map/tiles) to use {names}, or keep importing.");
                        else
                            advice.Add($"{head} No {feature} deposit on this map: keep importing {rn} (the bill is the same) or consider a building that doesn't need it.");
                    }
                }
                else if (recipes != null && recipes.Count > 0)
                {
                    var r0 = recipes[0];
                    var ins = (List<string>)r0["inputs"];
                    string kind = (string)r0["kind"];
                    advice.Add($"{head} {rn} is made by {kind} companies" + (ins.Count > 0 ? " from " + string.Join(" + ", ins) : "") +
                               $"; they move in when there is {(kind == "office" ? "office" : "industrial")} demand and zoned space" + (ins.Count > 0 ? ", and need their inputs (local or imported)." : "."));
                }
                else advice.Add($"{head} No local producer exists for {rn}: it can only be imported.");
            }
            catch { }
        }

        // =====================================================================================================
        // GET /economy/resources
        // =====================================================================================================
        [Api("GET /economy/resources", "City-wide per-resource economy (per month, like the Economy > Production panel): produced, consumed by companies/citizens/service buildings, import/export (negative = net import), stored, capacity, prices, and for raw resources the local potential (required deposit, owned amount, extractor placeholders).",
            Args = "only (optional comma list of resource names, e.g. Coal,Ore,Petrochemicals); includeZero (bool, default false)")]
        object EconomyResources(ApiRequest r)
        {
            G.RequireCity();
            var eco = new Eco();
            HashSet<Resource> only = null;
            if (r.Has("only"))
            {
                only = new HashSet<Resource>();
                var bad = new List<string>();
                foreach (var s in r.Str("only").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                    if (Enum.TryParse<Resource>(s.Trim(), true, out var res) && res != Resource.NoResource && res != Resource.All && res != Resource.Last) only.Add(res);
                    else bad.Add(s);
                if (bad.Count > 0) throw new ApiException(400, "unknown resource(s): " + string.Join(", ", bad), new { valid = AllResources().Select(x => x.ToString()).ToList() });
            }
            bool includeZero = r.Bool("includeZero", false);
            var rows = new List<object>();
            foreach (var res in AllResources())
            {
                if (only != null ? !only.Contains(res) : res == Resource.Money) continue;
                var row = new Dictionary<string, object> { ["name"] = res.ToString() };
                try
                {
                    var cp = eco.ConsProd(res); var u = eco.Usage(res);
                    eco.ServiceConsumption.TryGetValue(res, out int svc);
                    int st = eco.Stored(res), capv = eco.Capacity(res);
                    if (!includeZero && only == null && cp.x == 0 && cp.y == 0 && u.m_Citizens == 0 && svc == 0 && u.m_ImportExport == 0 && st == 0 && capv == 0) continue;
                    row["produced"] = cp.y; row["consumedByCompanies"] = cp.x; row["consumedByCitizens"] = u.m_Citizens;
                    row["consumedByServices"] = svc; row["importExport"] = u.m_ImportExport; row["stored"] = st; row["capacity"] = capv;
                    row["balance"] = cp.y - (cp.x + u.m_Citizens + svc);
                }
                catch (Exception ex) { row["error"] = ex.Message; }
                Try(row, "price", () =>
                {
                    if (!eco.Data(res, out var rd)) return null;
                    return new { industrial = Math.Round(rd.m_Price.x, 2), market = Math.Round(rd.m_Price.x + rd.m_Price.y, 2) };
                });
                Try(row, "material", () => eco.Data(res, out var rd) ? (object)(rd.m_Weight > 0) : null);
                Try(row, "tradable", () => eco.Data(res, out var rd) ? (object)rd.m_IsTradable : null);
                Try(row, "importSurchargePerUnit", () => eco.TradeSurcharge(res, true));
                Try(row, "localPotential", () => LocalPotential(eco, res, out _, out _));
                Try(row, "producedBy", () =>
                {
                    var rec = eco.Recipes(res);
                    if (rec.Count == 0) return null;
                    return rec.Select(x => (object)(x["kind"] + ": " + (((List<string>)x["inputs"]).Count > 0 ? string.Join(" + ", (List<string>)x["inputs"]) : "no inputs"))).Distinct().ToList();
                });
                rows.Add(row);
            }
            return new
            {
                units = "per month (1 in-game day); importExport < 0 = net import, > 0 = net export; balance = produced - (companies + citizens + services)",
                resources = rows,
            };
        }

        static IEnumerable<Resource> AllResources()
        {
            var it = ResourceIterator.GetIterator();
            while (it.Next()) yield return it.resource;
        }
    }
}
