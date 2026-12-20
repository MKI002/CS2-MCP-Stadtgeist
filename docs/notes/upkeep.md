# ServiceUpkeep: how CS2 computes it (from decompiled Game.*)

Source root: /home/claude/gamesrc/Game/Game

## TL;DR
`ExpenseSource.ServiceUpkeep` (budget panel, "per month") is **not** the sum of the prefab money upkeep values. For each service it equals:

```
service_upkeep = CollectedCityServiceBudgetData.m_BaseCost                      // net/road maintenance, NOT budget-scaled
               + Σ over CollectedCityServiceUpkeepData entries:
                   Money    -> round(m_FullCost * budget% / 100)              // base money upkeep (+city modifier) + WAGES of current employees
                   material -> m_FullCost                                    // e.g. Coal/Petrochemicals: amount * market price, NOT budget-scaled
```
and ServiceUpkeep = Σ over all services. The 299k vs ~100k gap is: wages of hired staff (budget-scaled), fuel/material upkeep valued at market price (e.g. the coal plant's coal), upgrade upkeep, and road maintenance.

A budget "month" = one simulation day (262144 frames). `BudgetApplySystem` (kUpdatesPerDay = 1024) subtracts `expense/1024` from `PlayerMoney` every 256 frames.

## 1. Where it is summed
`Game/Simulation/CityServiceBudgetSystem.cs` (runs every frame, `UpdateAfter<CityServiceBudgetSystem>(SystemUpdatePhase.ModificationEnd)` in `Common/SystemOrder.cs:302`).

OnUpdate order:
1. `UpdateDataJob` (uses the previous frame's collected data) copies the per-service `CollectedCityServiceBudgetData` + `CollectedCityServiceUpkeepData` into `m_CityServiceBudgets` (NativeParallelHashMap<Entity,…>), `m_CityServiceUpkeeps` (NativeList) and `m_CityServiceUpkeepIndices` (Entity -> int2(start,count)), then fills `m_ExpensesTemp[]`:
   ```csharp
   case ExpenseSource.ServiceUpkeep:
     for each service l:
       int serviceBudget = GetServiceBudget(svc, …);
       m_Expenses[k] += GetEstimatedServiceUpkeep(m_CityServiceBudgets[svc], m_CityServiceUpkeepIndices[svc], serviceBudget, m_CityServiceUpkeeps);
   ```
   ```csharp
   private static int GetEstimatedServiceUpkeep(CollectedCityServiceBudgetData data, int2 indices, int budget, NativeList<CollectedCityServiceUpkeepData> upkeeps) {
     int num = data.m_BaseCost;
     for (i in indices) { var u = upkeeps[i]; int n2 = round(u.m_FullCost);
       if (u.m_Resource == Resource.Money) n2 = round(n2 * (budget/100f));
       num += n2; }
     return num; }
   ```
2. `ClearServiceDataJob` zeroes `CollectedCityServiceBudgetData` and clears the `CollectedCityServiceUpkeepData` buffer on every service entity.
3. `CityServiceBudgetJob` over `m_UpkeepGroup` = all entities with `CityServiceUpkeep` + `PrefabRef`, excluding Deleted/Temp (note: Destroyed is NOT excluded here). Per building:
   ```csharp
   service = ServiceObjectData(prefab).m_Service;  budgetData.m_Count++;
   if (prefab has ServiceUpkeepData) {
     bool inactive = has Building && BuildingUtils.CheckOption(building, BuildingOption.Inactive);
     CityServiceUpkeepSystem.GetUpkeepWithUsageScale(list, …, entity, prefab, inactive);   // prefab + installed upgrades
     int wages = CityServiceUpkeepSystem.GetUpkeepOfEmployeeWage(employeeBufs, entity, econParams, inactive);
     foreach (u in list) {
       float value = u.amount * EconomyUtils.GetMarketPrice(u.resource, …);   // ResourceData.m_Price.x + .y
       float f = value;
       if (u.resource == Resource.Money) {
         CityUtils.ApplyModifier(ref value, cityModifiers, CityModifierType.CityServiceBuildingBaseUpkeepCost);
         value += wages;            // wages ride on the Money entry
         if (inactive) value *= 0.1f;
         f = value * (budget/100f);
       }
       if (amount > 0) { e = GetOrCreate(serviceBuffer, resource);
         e.m_Amount += amount; e.m_Cost += round(f); e.m_FullCost += round(value); }
     } }
   ```
4. `CollectServiceBuildingBudgetDatasJob` -> `CollectedServiceBuildingBudgetData` on each **building prefab** (m_Count, m_Workers, m_Workplaces).
5. `NetServiceBudgetJob` over `m_NetUpkeepQuery` = Composition + UpdateFrame, Exclude Owner/Deleted/Destroyed/Native/Temp:
   ```csharp
   if (PlaceableNetComposition on composition.m_Edge && ServiceObjectData on prefab)
     budgetData[service].m_BaseCost += NetUtils.GetUpkeepCost(curve, placeableNetComposition);
   // NetUtils.GetUpkeepCost: max(1, round( max(1, round(curve.m_Length/8)) * m_UpkeepCost ))
   ```
   `m_UpkeepCost` = sum of `PlaceableNetPieceData.m_UpkeepCost` of the composition pieces (NetCompositionHelpers.cs:1178), possibly scaled by `PlaceableNetPieceGlobalMode.m_UpkeepCostMultiplier`.

`CollectedCityServiceBudgetData.m_Wages / m_FullWages` are legacy and never written (always 0). `m_BaseCost` is only the net (road) cost.

### What is included in a building's upkeep
- **Base money upkeep**: `ServiceUpkeepData` buffer on the prefab. Created by `CityServiceBuilding.Initialize` (from `m_Upkeeps` items, any resource, with `m_ScaleWithUsage`) and by `BuildingInitializeSystem` (~l.1165-1222) which adds `ServiceConsumption.m_Upkeep` as a Money entry (ScaleWithUsage=false). Game mode `ServiceConsumptionGlobalMode.m_UpkeepMultiplier` scales Money entries.
- **Upgrades** (`InstalledUpgrade` buffer on the owner): `GetUpkeepWithUsageScale` adds each upgrade prefab's ServiceUpkeepData. Inactive upgrade: money `(amount+5)/10`, material entries skipped. Upgrades themselves do not carry `CityServiceUpkeep` (components are added to the owner, `ServiceUpgradeSystem.UpgradeInstalled`), so no double counting.
- **Usage scaling**: entries with `m_ScaleWithUsage` are multiplied by `ServiceUsage.m_Usage` of the building (or of the upgrade entity). Set by e.g. PowerPlantAISystem (`lastProduction/capacity`, 0 if out of fuel), SchoolAISystem (students/capacity), HospitalAISystem (patients/capacity), BatteryAISystem, EmergencyShelterAISystem.
- **Wages**: `GetUpkeepOfEmployeeWage` = Σ over the `Employee` buffer of `EconomyParameterData.GetWage(level, cityServiceJob:true)` = `m_WageN * m_CityServiceWageAdjustment` (default 0.5). Only actual hired workers count, so upkeep keeps rising after placement as the building staffs up. Only added if the building has a Money upkeep entry (added once per Money entry).
- **City modifier** `CityServiceBuildingBaseUpkeepCost` (#38): `value += delta.x; value += value*delta.y` — applied to base money upkeep only (before wages).
- **Budget %**: scales only Money (base + wages). Not materials, not roads.
- **Inactive building** (BuildingOption.Inactive): wages = 0, money ×0.1. Material entries still listed, but ScaleWithUsage ones go to ~0 because usage drops.
- NOT included: `UpkeepModifierData` (upgrade multipliers on resource consumption) — only used by the physical consumer tick, not by the budget.
- Not in ServiceUpkeep: ImportElectricity/ImportWater/ExportSewage, Import*Service, LoanInterest, MapTileUpkeep, subsidies (separate ExpenseSource rows).

## 2. Resource (fuel) upkeep pricing
- Budget: material entries cost `amount (monthly, usage-scaled) × EconomyUtils.GetMarketPrice(resource)` = `ResourceData.m_Price.x + m_Price.y`. Prices are static (`ResourceSystem` sets `m_Price = ResourcePrefab.m_InitialPrice`; nothing changes them at runtime). Not budget-scaled, no import surcharge, no ImportCost modifier. This is charged from city money through the budget regardless of where the coal comes from.
- Physical side, `CityServiceUpkeepSystem` (64 updates/day): `TickConsumer` removes `amount*modifier/64` of each material (`ResourceData.m_Weight > 0`, `IsMaterialResource`) from the building's `Resources` buffer; Money entries are NOT deducted here. When stock < target, it adds `ResourceBuyer{ m_Payer = building, m_Flags = Industrial | Import }` -> trucks bring it from local industry or outside connection. `ResourceBuyerSystem` deducts the purchase price from the **building's own** Resources money, not `PlayerMoney`. So the city effectively pays fuel once, via the budget estimate. Running out of fuel -> `ResourceConsumer.m_ResourceAvailability = 0` -> power plant usage 0 -> usage-scaled fuel cost 0 (plus "no resource" notification).

## 3. Runtime access (main thread, EntityManager)
- Service entities = service **prefab** entities with `ServiceData` + `CollectedCityServiceBudgetData` + `CollectedCityServiceUpkeepData` (+ `PrefabData`). Name: `prefabSystem.GetPrefab<ServicePrefab>(entity).name`.
- `CityServiceBudgetSystem` public API (all `m_TempArrayDeps.Complete()` internally, safe on main thread):
  - `GetExpense(ExpenseSource.ServiceUpkeep)` -> city total (positive number).
  - `GetEstimatedServiceBudget(Entity servicePrefab, out int upkeep)` -> exactly the per-service amount that is summed.
  - `GetServiceBudget(servicePrefab)` (%; 0 if service not collected), `SetServiceBudget(servicePrefab, pct)` (no clamping in C#; UI clamps), `GetServiceEfficiency(servicePrefab, budgetPct)` (evaluates `BuildingEfficiencyParameterData.m_ServiceBudgetEfficiencyFactor`).
  - `GetNumberOfServiceBuildings(buildingPrefab)`, `GetWorkersAndWorkplaces(buildingPrefab)`, `GetServiceBuildings(servicePrefab)` (building prefabs of a service).
- Per resource breakdown: `em.GetBuffer<CollectedCityServiceUpkeepData>(svc, true)`: `m_Resource`, `m_Amount` (monthly units), `m_FullCost` (at 100 %; Money includes wages), `m_Cost` (budget-scaled for Money; = FullCost for materials). `em.GetComponentData<CollectedCityServiceBudgetData>(svc)`: `m_BaseCost` (roads/nets), `m_Count`.

### Recipe
```csharp
var budgetSys = World.GetExistingSystemManaged<CityServiceBudgetSystem>();
var resSys    = World.GetExistingSystemManaged<ResourceSystem>();
var prefabSys = World.GetExistingSystemManaged<PrefabSystem>();
var city      = World.GetExistingSystemManaged<CitySystem>().City;
var econ      = em.CreateEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()).GetSingleton<EconomyParameterData>();
var budgetEnt = em.CreateEntityQuery(ComponentType.ReadOnly<ServiceBudgetData>()).GetSingletonEntity();
var budgets   = em.GetBuffer<ServiceBudgetData>(budgetEnt, true);      // m_Service -> m_Budget (default 100 if absent)
var mods      = em.GetBuffer<CityModifier>(city, true);
ResourcePrefabs rp = resSys.GetPrefabs();

// A) per service (matches the budget exactly)
int total = budgetSys.GetExpense(ExpenseSource.ServiceUpkeep);
foreach (svc in query<ServiceData, CollectedCityServiceBudgetData, PrefabData>) {
  budgetSys.GetEstimatedServiceBudget(svc, out int upkeep);
  int pct = budgetSys.GetServiceBudget(svc);
  var bd = em.GetComponentData<CollectedCityServiceBudgetData>(svc);   // bd.m_BaseCost = roads, bd.m_Count = buildings
  foreach (var u in em.GetBuffer<CollectedCityServiceUpkeepData>(svc, true))
     cost = u.m_Resource == Resource.Money ? round(u.m_FullCost*pct/100f) : u.m_FullCost;
}

// B) per building (re-implementation of CityServiceBudgetJob)
foreach (e in query<CityServiceUpkeep, PrefabRef>, Exclude<Deleted>, Exclude<Temp>) {
  prefab = PrefabRef.m_Prefab; if (!em.TryGetComponent<ServiceObjectData>(prefab, out sod)) continue;
  pct = budget for sod.m_Service (100 default);
  inactive = em.TryGetComponent<Building>(e, out b) && BuildingUtils.CheckOption(b, BuildingOption.Inactive);
  items = prefab ServiceUpkeepData (×ServiceUsage.m_Usage if m_ScaleWithUsage)
        + for each InstalledUpgrade (skip if no ServiceUpkeepData): money (amount+5)/10 if upgrade Inactive && !inactive;
          material skipped if upgrade Inactive; ×upgrade's ServiceUsage if ScaleWithUsage; merge same (resource,scaleFlag).
  wages = inactive ? 0 : Σ em.GetBuffer<Employee>(e)[i] -> econ.GetWage(m_Level, true);
  foreach item: v = amount * EconomyUtils.GetMarketPrice(res, rp, em);
     if Money: CityUtils.ApplyModifier(ref v, mods, CityModifierType.CityServiceBuildingBaseUpkeepCost); v += wages; if (inactive) v *= 0.1f;
               cost = v*pct/100  (report base vs wages separately)
     else cost = v   (fuel/material)
}
// (Alternatively call the public statics CityServiceUpkeepSystem.GetUpkeepWithUsageScale / GetUpkeepOfEmployeeWage with
//  GetBufferLookup/GetComponentLookup(isReadOnly:true) from your SystemBase after CompleteDependency().)

// C) roads / nets
foreach (edge in query<Composition, Curve, PrefabRef, UpdateFrame>, Exclude<Owner,Deleted,Destroyed,Native,Temp>) {
  if (!em.HasComponent<ServiceObjectData>(prefab)) continue;
  if (!em.TryGetComponent<PlaceableNetComposition>(composition.m_Edge, out var pnc)) continue;
  cost = NetUtils.GetUpkeepCost(curve, pnc);   // per month, not budget-scaled; group by prefab name / service
}
```
Sanity check: Σ B (per service) + Σ C (per service) == GetEstimatedServiceBudget(svc) ±rounding (B is rounded per building, game rounds per building too).
Verify `GetMarketPrice(Resource.Money)` == 1 at runtime (the budget multiplies money by it; the info panel UpkeepSection doesn't).

## 4. Reducing costs (game mechanics)
- **Budget slider** scales base money upkeep + wages linearly; efficiency = `m_ServiceBudgetEfficiencyFactor.Evaluate(pct/100)` (`CityServiceEfficiencySystem`, sets EfficiencyFactor.ServiceBudget; only for buildings with a Money upkeep entry). Query the curve with `GetServiceEfficiency(svc, pct)` to show tradeoffs. Does not touch fuel or road costs.
- **Turn buildings/upgrades off** (Inactive): building money ×0.1 and wages 0; inactive upgrade money ÷10 and its materials dropped.
- **Fuel**: coal/gas plants charge fuel at market price × usage (production/capacity). Don't overbuild thermal plants; prefer wind/solar/hydro (no material upkeep); compare with `ImportElectricity` cost. Surplus production that is exported still burns fuel (income goes to ExportElectricity).
- **Wages** are often the biggest chunk: fewer/smaller staffed buildings; wages are per actual employee level (`m_WageN * m_CityServiceWageAdjustment`).
- **Roads**: ≈ round(len/8) × composition upkeep per segment; avoid oversized roads/upgrades (pieces add upkeep), remove unused roads. Not affected by budget.
- **Fees** don't change upkeep; they add income (FeeEducation/Healthcare/Electricity/Water/Garbage) and raise/lower consumption (e.g. electricity/water fee efficiency factors in ServiceFeeSystem.GetEfficiencyMultiplier), which indirectly lowers usage-scaled plant fuel.
- **Policies / city modifiers**: `CityModifierType.CityServiceBuildingBaseUpkeepCost` reduces base money upkeep (not wages); `CityServiceImportCost` reduces outside-service import fees. Read the city's `CityModifier` buffer at index 38 to see the active delta. Which policies/buildings grant it is asset data, not in code.
- **Usage-scaled upkeep** (m_ScaleWithUsage) drops when buildings are under-used — check the flag per prefab item.
