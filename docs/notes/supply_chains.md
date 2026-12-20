# Building needs & supply chains (advisor) - from decompiled Game.*

Source root: /home/claude/gamesrc/Game/Game. Complements notes/upkeep.md (budget math) and notes/specialized_industry.md
(placing extractor placeholders / drawing lots). "Per month" in UI = 1 simulation day = 262144 frames.

## TL;DR
- A service building's material needs (coal, petrochemicals, food, pharmaceuticals...) are the non-Money entries of the
  prefab buffer `Game.Prefabs.ServiceUpkeepData` (`m_Upkeep: ResourceStack{m_Resource, m_Amount}` per month, `m_ScaleWithUsage`),
  plus the same buffer on installed upgrades. `IsMaterialResource` = `ResourceData.m_Weight > 0`.
- The city pays fuel through the budget at static market price (`ResourceData.m_Price.x + .y`) no matter where it comes from.
  Physically the building buys with `ResourceBuyer{Flags = Industrial | Import}` from local industry, warehouses, cargo stations
  or outside connections. Import vs. local does not change the city's bill. It changes availability, truck traffic, trade balance
  and whether local companies earn (and pay tax on) the money.
- City-wide per resource: `CityProductionStatisticSystem` (production, consumption, import/export, service upkeep and citizen usage),
  `TradeSystem` (import/export unit costs), `CountCityStoredResourceSystem` (stock), `CityProductionCapacityCalculationSystem` (capacity).
  This is exactly what the Economy panel -> Production tab reads (`UI/InGame/ProductionUISystem.cs`, group "production").
- Extractor resource R: company prefab with `ExtractorCompanyData` + `IndustrialProcessData.m_Output.m_Resource == R`; placeholder =
  building prefab with `PlaceholderBuildingData.m_Type == BuildingType.ExtractorBuilding` and `BuildingPropertyData.m_AllowedManufactured & R`.
  Needs a deposit iff `ExtractorCompanySystem.GetRequiredMapFeature(R, lotPrefab, ...) != MapFeature.None` (Coal/Ore use `MapFeature.Ore`).

## 1. Service buildings: consumption, purchase, money

### Prefab data
- `Prefabs/CityServiceBuilding.cs`: `ServiceUpkeepItem[] m_Upkeeps` (`m_Resources: ResourceStackInEditor`, `m_ScaleWithUsage`)
  -> `Initialize` fills `DynamicBuffer<ServiceUpkeepData>` on the prefab entity. `BuildingInitializeSystem` (~l.1165-1222) adds
  `ServiceConsumption.m_Upkeep` as a `Resource.Money` entry. So the buffer = money + fuel/material entries.
- `Prefabs/ServiceUpkeepData.cs`: `ResourceStack m_Upkeep; bool m_ScaleWithUsage; ApplyServiceUsage(float scale)`.
- `Prefabs/ResourceConsumer.cs` (component, requires CityServiceBuilding) -> prefab `ResourceConsumerData{m_NoResourceNotificationPrefab}`,
  instance `Game.Buildings.ResourceConsumer{byte m_ResourceAvailability}` (0..255 = stock / target).
- `Prefabs/ResourceConsumption.cs` (`ResourceConsumptionItem[]`) is a dead component: it adds no ECS data. Ignore it.
- `UpkeepModifierData` buffer on upgrade prefabs (`m_Resource`, `m_Multiplier`, `.Transform(x)`) changes physical consumption only.
- Power plant: `PowerPlantData{m_ElectricityProduction}`. Fuel is NOT in PowerPlantData; it is the ServiceUpkeepData material entry
  (e.g. Coal, usually m_ScaleWithUsage). Other generators: `GarbagePoweredData{m_Capacity, m_ProductionPerUnit}`, `WindPoweredData`,
  `SolarPoweredData`, `WaterPoweredData`, `GroundWaterPoweredData`. These have no material fuel.

### Consumption tick: `Simulation/CityServiceUpkeepSystem.cs` (64 updates/day; query CityServiceUpkeep + Resources + PrefabRef)
```csharp
GetUpkeepWithUsageScale(list, ..., entity, prefab, mainBuildingDisabled:false); // prefab + upgrades, x ServiceUsage.m_Usage if m_ScaleWithUsage
GetStorageTargets(targets, mods, entity, prefab);   // target stock = monthly upkeep amount (x UpkeepModifier) per material
TickConsumer(...)  // per material: AddResources(res, -RoundToIntRandom(amount*mod/64), resources)
reference.m_ResourceAvailability = GetResourceAvailability(list, resources, targets); // min over materials of 255*stock/target
// if stock < target (minus loads already on own trucks) and storage room (StorageLimitData.m_Limit if any):
//   probability 1 at <25% stock, 0 at >=90%
m_CommandBuffer.AddComponent(entity, new ResourceBuyer{ m_Payer = entity, m_AmountNeeded = min(missing, truckMax),
     m_Flags = SetupTargetFlags.Industrial | SetupTargetFlags.Import, m_ResourceNeeded = resource });
```
Effects of running dry (`m_ResourceAvailability == 0`):
- PowerPlantAISystem: `GetPowerPlantProduction` returns 0 and `ServiceUsage` = 0. The EfficiencyFactor index 17 (`MaterialSupply`) gets the
  shortfall. The NoResource notification icon is shown.
- HospitalAISystem: treatment x `(1 - HealthcareParameterData.m_NoResourceTreatmentPenalty)`.
- EmergencyShelterAISystem: factor 0 (no service). BatteryAISystem: the battery is not operational.
Caveat: `TickConsumer` adds `num3` to the ServiceUpkeep usage accumulator after `num3` has been turned into a stock percentage.
`CityResourceUsage.m_ServiceUpkeep` therefore looks wrong (a game bug or decompile artefact). Compute service consumption yourself (see 3).

### Buying: `Simulation/ResourceBuyerSystem.cs` + `Simulation/ResourcePathfindSetup.cs`
- The pathfind target type is `SetupTargetType.ResourceSeller`. With the `Industrial` flag, valid sellers are industrial companies (IndustrialProcessData, no
  ServiceAvailable, not storage) whose `m_Output & resource`. With the `Import` flag, valid sellers are outside connections (`Game.Objects.OutsideConnection`),
  cargo stations, and storage companies (warehouses). Outside connections get a pathfind cost penalty:
  `kOutsideConnectionAmountBasedPenalty (0.03) * amount` + `TradeCost.m_BuyCost * amount * 0.01`. So a nearby local producer with stock
  wins over an import.
- On arrival (`BuyJob`):
  `price = GetIndustrialPrice(res) * amount` (`ResourceData.m_Price.x`) `+ amount * seller TradeCost.m_BuyCost`
  (an outside connection's TradeCost is set by TradeSystem). The price is taken from the **building's own** `Resources` Money. It is not `PlayerMoney`.
  The seller gets the money only if it is a company (not storage or OC). `SaleFlags.ImportFromOC` marks imports.
- The buyer gets `CurrentTrading` buffer `{m_TradingResource, m_TradingResourceAmount, m_TradingStartFrameIndex,
  m_OutsideConnectionType}` (None = local seller) while the trip runs. It also gets `TripNeeded{Purpose.CompanyShopping or Shopping, m_TargetAgent = seller}`.
  The building sends its OWN truck (`OwnedVehicle` -> `Game.Vehicles.DeliveryTruck{m_State has Buying, m_Resource, m_Amount}`, `Target.m_Target = seller`).
  **Per-building import detection:** look at the OwnedVehicle trucks with Buying flag, or at CurrentTrading. The source is an import if
  `em.HasComponent<Game.Objects.OutsideConnection>(target)`.
- City money: `CityServiceBudgetSystem` charges material upkeep = `amount(usage-scaled) * GetMarketPrice(res)` (`m_Price.x + m_Price.y`),
  without budget scaling. Import vs local does not change this. Details are in notes/upkeep.md. The per-service totals are in
  `CollectedCityServiceUpkeepData{m_Resource, m_Amount, m_Cost, m_FullCost}` on the service prefab entity. The UI building panel
  (`UI/InGame/UpkeepSection.cs`) shows `price = round(amount * GetMarketPrice)` x usage for each material.
- Service buildings that PRODUCE resources: `Prefabs/ResourceProducer.cs` -> `ResourceProductionData{m_Type, m_ProductionRate, m_StorageCapacity}`
  buffer. `Simulation/ResourceProducerSystem.cs` adds a `ResourceExporter` when stock >= min(20000, capacity). Building Money above 10000
  goes to `PlayerMoney`.
- Demand side: `IndustrialDemandSystem` adds every service building's non-Money `ServiceUpkeepData` amounts (and those of active upgrades) to
  `m_ResourceDemands[res]`. So a coal plant raises industrial demand for Coal. Coal is only produced on extractor placeholders, though.

## 2. Companies: inputs/outputs, extractors

- `Prefabs/ProcessingCompany.cs` (`IndustrialProcess process {m_Input1, m_Input2, m_Output: ResourceStackInEditor, m_MaxWorkersPerCell}`, `transports`)
  -> `IndustrialProcessData{ResourceStack m_Input1, m_Input2, m_Output; int m_WorkPerUnit; float m_MaxWorkersPerCell; byte m_IsImport(unused)}`.
  Archetype: `BuyingCompany` if inputs, `ResourceSeller`, `TradeCost`, `CompanyStatisticData`, `OfficeCompany` for immaterial outputs.
- Classification (same as ProductionUISystem queries):
  - industrial producer = IndustrialProcessData, no `ServiceCompanyData`, no `StorageCompanyData`;
  - commercial = IndustrialProcessData + `ServiceCompanyData`;
  - warehouse = `StorageCompanyData{m_StoredResources, m_TransportInterval}`;
  - extractor = + `ExtractorCompanyData` (prefab) / `Game.Companies.ExtractorCompany` (instance). Extractors have no inputs.
- Producer formulas: `EconomyUtils.GetCompanyProductionPerDay(...)`, `GetCompanyProfitPerUnit`, `GetCompanyMaxProfitPerDay`. Prices:
  `EconomyUtils.GetIndustrialPrice` = `m_Price.x`, `GetServicePrice` = `.y`, `GetMarketPrice` = `.x + .y`. They are static and come from `ResourcePrefab`.
  `GetTransportCost(dist, res, amt, weight) = round(dist*0.03*weight*(1+amt/1000))`.
- `ResourceData` (on the resource prefab, `ResourceSystem.GetPrefabs()[Resource]`): `m_Price, m_IsProduceable, m_IsTradable, m_IsMaterial,
  m_IsLeisure, m_Weight, m_RequireTemperature, m_RequiredTemperature, m_RequireNaturalResource, m_NeededWorkPerUnit`.
- Production chain graph, built at runtime like `ProductionUISystem.BuildProductionChain`: for each company prefab with IndustrialProcessData,
  output -> (input1, input2). Iterate `ResourceIterator.GetIterator()` for all resources. Resource names come from `Enum.GetName(typeof(Resource), r)`.
- Extractor <-> placeholder <-> resource:
  - placeholder prefab: `PlaceholderBuildingData{m_ZonePrefab, m_Type == BuildingType.ExtractorBuilding}` + `BuildingPropertyData.m_AllowedManufactured`
    = the resource (e.g. "Ore Area Placeholder - Coal" -> Coal; "- Stone" -> Stone; "- Ore" -> Ore; "Oil Area Placeholder" -> Oil;
    "Agriculture Area Placeholder - Grain/Livestock/Vegetable/Cotton"; "Forestry Area Placeholder" -> Wood). Read it at runtime and do not trust names.
  - lot prefab: placeholder prefab `DynamicBuffer<Game.Prefabs.SubArea>.m_Prefab` with `ExtractorAreaData{m_MapFeature, m_RequireNaturalResource,
    m_ObjectSpawnFactor, m_MaxObjectArea, m_WorkAmountFactor}` + `LotData.m_MaxRadius`.
  - deposit requirement: `ExtractorCompanySystem.GetRequiredMapFeature(Resource output, Entity lotPrefab, ResourcePrefabs, ComponentLookup<ResourceData>,
    ComponentLookup<ExtractorAreaData>)` returns `ExtractorAreaData.m_MapFeature` iff `ResourceData.m_RequireNaturalResource && ExtractorAreaData.m_RequireNaturalResource`.
    Otherwise it returns `MapFeature.None`. Whether Stone needs Ore deposits is asset data: check `ResourceData(Stone).m_RequireNaturalResource` at runtime.
    The mod's `Query/Resources.FeatureFromName` assumes yes for Stone.
  - hub growables (IndustrialOreHub.., IndustrialAgricultureHub..) attach to the placeholder. The company resource is the best of
    `hub.m_AllowedManufactured & placeholder.m_AllowedManufactured`, scored by
    `ExtractorCompanySystem.GetBestConcentration(...)`. Zero concentration means no company moves in.
  - live output: placeholder `Attachment.m_Attached` -> hub `Renter` -> company `PrefabRef` -> `IndustrialProcessData.m_Output`, plus
    `CompanyStatisticData`, `Employee`. Lot: `Game.Areas.Extractor{m_ResourceAmount, m_MaxConcentration, m_ExtractedAmount, m_WorkAmount,
    m_HarvestedAmount, m_TotalExtracted}`.
  - effective concentration: `GetEffectiveConcentration(ExtractorParameterData, feature, maxConc)` = maxConc / m_FullOre|m_FullOil|m_FullFertility|m_FullFish
    (singleton `ExtractorParameterData`; also m_OreConsumption etc. = depletion rates).
- The live tooltip while placing a placeholder (`UI/Tooltip/TempExtractorTooltipSystem.cs`) shows the city's surplus/deficit for that resource as
  `GetConsumptionProductions()[idx].y - .x` and whether the required map feature exists inside the lot radius (`FindResource`).

## 3. City-wide per-resource numbers (main thread safe: these return copies updated in OnUpdate)
`var cps = World.GetExistingSystemManaged<CityProductionStatisticSystem>();` (32 updates/day, smoothed by
`EconomyParameterData.m_ProductionStatisticsLerpFactor`; values are per month):
- `NativeArray<int2> GetConsumptionProductions()` indexed by `EconomyUtils.GetResourceIndex(res)`: `.x` = consumption by companies (inputs),
  `.y` = production by companies (outputs, incl. extractors). This comes from `CompanyProcessingEvent`s of ProcessingCompanySystem and ExtractorCompanySystem.
  Commercial companies are included too: their input counts in .x and their output resource in .y.
- `GetProductionChains()` -> `NativeParallelHashMap<ProductionChain{m_Consume1,m_Consume2,m_Produce}, ProductionChainValue{m_Consume1,m_Consume2,m_Produce}>`.
  Use it to split production by recipe.
- `NativeArray<CityResourceUsage> GetCityResourceUsages()`, or `GetCityResourceUsages(Consumer c, Resource r)`. Consumers:
  `ServiceUpkeep, Citizens, ImportExport, Retail, Commercial, Industrial(=office consumption), Office, Heating, LevelUp`. Only
  Citizens (ResourceBuyerSystem, LeisureSystem, LodgingProviderSystem), ServiceUpkeep (see caveat), ImportExport (TradeSystem),
  Industrial (OfficeAISystem) and LevelUp (BuildingUpkeepSystem) are ever written.
  - `m_ImportExport`: TradeSystem refills each outside-connection storage towards half capacity: `num5 = refill`,
    `accumulator += -num5`. **Negative = net import, positive = net export** (verify the sign once in game).
    StatisticType.Trade events carry `m_Change = num5` (positive = import) and `m_Parameter = resourceIndex`.
- `TradeSystem` (`ITradeSystem`): `float GetBestTradePriceAmongTypes(Resource r, OutsideConnectionTransferType types, bool import,
  DynamicBuffer<CityModifier> cityEffects)` gives the per-unit trade surcharge (types: Road=1, Train=2, Air=4, Ship=0x10, All=0x17).
  Formula (`CalculateTradeCost`): `weightCost(type) * ResourceData.m_Weight`, times `1 + distanceCost(type) * max(50, sqrt(|balance|))` when the
  balance is negative for imports or positive for exports. `OutsideTradeParameterData` singleton. The trade balance array is private (serialized). Read
  per-OC `DynamicBuffer<TradeCost>` (`EconomyUtils.GetTradeCost(res, buf)` -> `m_BuyCost`, `m_SellCost`) on OC storage companies instead.
- `CountCityStoredResourceSystem.GetCityStoredResources()[idx]` = stock in the city.
- `CityProductionCapacityCalculationSystem.GetProductionCapacity(res)` = max possible output (max of capacity and current production).
- `CountCompanyDataSystem.GetIndustrialCompanyDatas(out deps)` (`m_Production, m_Demand, m_ProductionCompanies, m_CurrentProductionWorkers...`) and
  `GetCommercialCompanyDatas`. `IndustrialDemandSystem.GetResourceDemands/GetIndustrialResourceDemands/GetBuildingDemands/GetStorageCompanyDemands(out deps)`
  (call `deps.Complete()` first). `ProductionChainDataSystem` is an empty stub.

### Recipe for GET /economy/resources
```csharp
var rp = G.Sys<ResourceSystem>().GetPrefabs(); var cps = G.Sys<CityProductionStatisticSystem>();
var cp = cps.GetConsumptionProductions(); var use = cps.GetCityResourceUsages();
var stored = G.Sys<CountCityStoredResourceSystem>().GetCityStoredResources();
var cap = G.Sys<CityProductionCapacityCalculationSystem>(); var trade = G.Sys<TradeSystem>();
var mods = em.GetBuffer<CityModifier>(G.Sys<CitySystem>().City, true);
// service consumption computed directly (accumulator is unreliable):
//   foreach e in query<CityServiceUpkeep, PrefabRef> excl Deleted/Temp: CityServiceUpkeepSystem-style list (prefab+upgrades, xServiceUsage) -> svc[res]+=amount
var it = ResourceIterator.GetIterator();
while (it.Next()) { var r = it.resource; int i = EconomyUtils.GetResourceIndex(r);
  var rd = em.GetComponentData<ResourceData>(rp[r]);
  row = { name = r.ToString(), produced = cp[i].y, consumedByCompanies = cp[i].x, consumedByCitizens = use[i].m_Citizens,
          consumedByServices = svc[i], importExport = use[i].m_ImportExport /* <0 import */, stored = stored[i],
          capacity = cap.GetProductionCapacity(r), priceIndustrial = rd.m_Price.x, priceMarket = rd.m_Price.x + rd.m_Price.y,
          importSurcharge = trade.GetBestTradePriceAmongTypes(r, OutsideConnectionTransferType.All, true, mods),
          exportSurcharge = trade.GetBestTradePriceAmongTypes(r, OutsideConnectionTransferType.All, false, mods),
          weight = rd.m_Weight, tradable = rd.m_IsTradable,
          balance = cp[i].y - (cp[i].x + use[i].m_Citizens + svc[i]),
          localSources = <section 4 for extractor resources / producing company prefabs + inputs from chain graph> };
}
```

## 4. Natural resources on owned land
- Map tiles: `Game.Areas.MapTile` entities. Owned = no `Game.Common.Native`. Buffer `DynamicBuffer<MapFeatureElement>{m_Amount, m_RenewalRate}`
  is indexed by `(int)MapFeature`: Area 0, BuildableLand 1, FertileLand 2, Forest 3, Oil 4, Ore 5, SurfaceWater 6, GroundWater 7, Fish 8.
  The game's own sum is `UI/InGame/NaturalResourcesInfoviewUISystem.cs` (query MapTile + MapFeatureElement, Exclude<Native>; bindings
  "naturalResourceInfo".availableOre/Oil/Fertility/Fish/Forest + *ExtractionRate + *RenewalRate). Ore uses the Coal icon in the UI
  (`MapTilesUISystem`: `MapFeature.Ore => "Ore", "Media/Game/Icons/Coal.svg"`). There is no separate coal deposit: Coal and Ore placeholders both mine `MapFeature.Ore`.
  Fertile land amount -> area via `NaturalResourceSystem.ResourceAmountToArea`. Unowned tiles keep the buffer too, which helps when choosing tiles to buy.
- Cell map: `NaturalResourceSystem : CellMapSystem<NaturalResourceCell>` (kTextureSize 256 over kMapSize 14336 m, cells ~56 m).
  `GetData(true, out deps)` -> `CellMapData.m_Buffer`. Cell `{m_Fertility, m_Ore, m_Oil, m_Fish : NaturalResourceAmount{ushort m_Base, m_Used}}`.
  Static helpers `NaturalResourceSystem.GetOreAmount/GetOilAmount/GetFertilityAmount(float3, map)`. Remaining = Base - Used. For Ore and Oil
  apply city modifiers `CityModifierType.OreResourceAmount/OilResourceAmount` to Base (as the tooltip does). The mod already wraps this in `Query/Resources.cs`.
- Forest: trees inside the lot (no cell map). Fish: cell map + water lots.
- Unlocks: placeholder prefab has enableable `Locked`; `UnlockRequirement` buffer -> `ProgressionUtils.GetRequiredMilestone(em, prefab)`
  (see notes/management.md). Observed on this save: Coal/Stone placeholders unlocked, Ore = Milestone 3, Oil = Milestone 4.

## 5. Other per-building needs
- Workers: prefab `WorkplaceData{m_Complexity(Manual/Simple/Complex/Hitech), m_MaxWorkers, m_MinimumWorkersLimit, m_EveningShiftProbability, m_NightShiftProbability}`
  (CombineStats with upgrades). Instance `Game.Companies.WorkProvider{m_MaxWorkers}` (on the service building, or on the company for zoned buildings) +
  `DynamicBuffer<Employee>{m_Worker, byte m_Level}`. Education split: `EconomyUtils.CalculateNumberOfWorkplaces(maxWorkers, complexity,
  PropertyUtils.GetBuildingLevel(prefab, ...))` -> `Workplaces{m_Uneducated, m_PoorlyEducated, m_Educated, m_WellEducated, m_HighlyEducated}`.
  Wages: `EconomyParameterData.GetWage(level, cityServiceJob)`. City summary: `CityServiceBudgetSystem.GetWorkersAndWorkplaces(buildingPrefab)`.
- Utilities: prefab `ConsumptionData{m_Upkeep, m_ElectricityConsumption, m_WaterConsumption, m_GarbageAccumulation, m_TelecomNeed}`.
  Instance `ElectricityConsumer{m_WantedConsumption, m_FulfilledConsumption, m_Flags(Connected, NoElectricityWarning, BottleneckWarning)}`,
  `WaterConsumer{m_WantedConsumption, m_FulfilledFresh, m_FulfilledSewage, m_Flags(WaterConnected, SewageConnected), m_Pollution}`,
  `GarbageProducer{m_Garbage, m_CollectionRequest}`, `MailProducer{m_SendingMail, m_ReceivingMail}` (prefab `MailAccumulationData{m_RequireCollect, m_AccumulationRate}`).
  Deathcare is a household need: count `Renter`s or `HouseholdCitizen`s. It is not a building property.
- Why it underperforms: `DynamicBuffer<Game.Buildings.Efficiency>{m_Factor: EfficiencyFactor, m_Efficiency}`. The factors are Destroyed, Abandoned, Disabled,
  Fire, ServiceBudget, NotEnoughEmployees, SickEmployees, EmployeeHappiness, ElectricitySupply, ElectricityFee, WaterSupply, DirtyWater,
  SewageHandling, WaterFee, Garbage, Telecom, Mail, MaterialSupply, WindSpeed, WaterDepth, SunIntensity, NaturalResources, CityModifier*,
  SpecializationBonus, ..., LackResources (companies without inputs), GateBypass. `BuildingUtils.GetEfficiency(buffer)`. Notification icons are in the `IconElement` buffer.
- Placement/connection: prefab `BuildingData{int2 m_LotSize, BuildingFlags m_Flags}`. Flags include RequireRoad, NoRoadConnection, Left/Right/BackAccess,
  HasLowVoltageNode, HasWaterNode, HasSewageNode, CanBeOnRoad, CanBeRoadSide, RequireAccess, HasResourceNode...
  `PlaceableObjectData{m_ConstructionCost, m_XPReward, Game.Objects.PlacementFlags m_Flags}`. PlacementFlags include RoadSide, OnGround, Shoreline, Floating, Hovering,
  Underwater, Waterway, RoadNode, Unique, Attached, RequirePedestrian... Instance `Building.m_RoadEdge == Entity.Null` means not connected to a road.
- Pollution: prefab `PollutionData{m_GroundPollution, m_AirPollution, m_NoisePollution, m_ScaleWithRenters}` (CombineStats upgrades).
- Coverage provided: prefab `CoverageData{CoverageService m_Service (Healthcare, FireRescue, Police, Park, PostService, Education, EmergencyShelter,
  Welfare), m_Range, m_Capacity, m_Magnitude}` + service-specific data (HospitalData, SchoolData, DeathcareFacilityData, GarbageFacilityData,
  EmergencyShelterData, PowerPlantData...). Service group: `ServiceObjectData.m_Service`.

## Recipe: GET /building/needs?prefab=...|id=...
1. Resolve `prefab` (by name via PrefabSystem) and optional `entity` (placed; prefab = PrefabRef). For upgrades also walk `InstalledUpgrade`.
2. materials = ServiceUpkeepData entries with Resource != Money and IsMaterialResource. For each:
   - `monthly = amount * UpkeepModifier * (scaleWithUsage ? ServiceUsage.m_Usage : 1)` (prefab-only: amount at full use).
   - `costPerMonth = monthly * GetMarketPrice(res)` (what the budget charges).
   - `importSurchargePerUnit = TradeSystem.GetBestTradePriceAmongTypes(res, All, true, mods)`. This is paid from the building's own money, not the city's.
   - `stock = EconomyUtils.GetResources(res, em.GetBuffer<Resources>(entity))`, `availability = ResourceConsumer.m_ResourceAvailability/255`.
   - `source now`: own trucks (`OwnedVehicle` -> DeliveryTruck with Buying flag, `Target.m_Target` has OutsideConnection ? "import" : seller prefab name)
     or `CurrentTrading.m_OutsideConnectionType != None`.
   - `city`: row from /economy/resources (local production .y vs total consumption, importExport).
   - `localOptions`: extractor placeholders with `m_AllowedManufactured & res` (Locked? required milestone; required MapFeature via
     GetRequiredMapFeature; owned-tile MapFeatureElement[feature] total; best cell spots via Query/Resources). Otherwise the producing company prefabs
     (output == res), their inputs recursively, and whether they are industrial (zone industrial; demand from IndustrialDemandSystem) or office.
3. money upkeep: Money entries + wages (see notes/upkeep.md); power output: PowerPlantData/ElectricityProducer{m_Capacity, m_LastProduction}.
4. workers, utilities, garbage, mail, placement flags, pollution, coverage, efficiency factors as in section 5.
