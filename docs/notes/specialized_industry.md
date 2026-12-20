# Specialized industry (farms / forestry / ore / oil) - how the player builds it

Sources: decompiled Game.dll (paths relative to /home/claude/gamesrc/Game/Game) + live prefab list from the running game.

## TL;DR
Specialized industry is NOT zoned and NOT drawn first. The player PLACES A PLACEHOLDER BUILDING
(ObjectToolSystem) from toolbar category `ZonesExtractors` (the "Specialized Industry" tab), the game
immediately hands over to AreaToolSystem (Mode.Edit, `recreate` = the building's new Lot) and the player
draws the work area polygon starting from the building's edge, closing on Node0. A growable hub
(IndustrialAgricultureHubXX_L1 etc.) is auto-attached to the placeholder; an ExtractorCompany later rents it.

## 1. UI / prefabs / tool
Placeable prefabs (BuildingPrefab + `PlaceholderBuilding` component, `PlaceholderBuildingData.m_Type == BuildingType.ExtractorBuilding`,
UIObjectData group = UIAssetCategoryPrefab `ZonesExtractors`; its `UIAssetCategoryData.m_Menu` is the zoning menu):

| prefab | lot cells | unlock (this save) |
|---|---|---|
| Agriculture Area Placeholder - Grain / - Livestock / - Vegetable / - Cotton | 6x6 | unlocked |
| Forestry Area Placeholder | 4x4 | unlocked |
| Ore Area Placeholder - Coal / - Stone | 6x10 | unlocked |
| Ore Area Placeholder - Ore | 6x10 | Milestone 3 |
| Oil Area Placeholder | 8x6 | Milestone 4 |

Placement: "RoadSide, OnGround", cost 0. Tool = ObjectToolSystem (Mode.Create), 1 apply click.
"Industrial Agriculture/Forestry/Oil/Ore" ZonePrefabs are only referenced by `PlaceholderBuilding.m_ZoneType`; never painted.
Lot prefabs "Agriculture Lot", "Forestry Lot", "Ore Lot", "Oil Lot" (+ "- Field"/"- Navigation" variants) are the placeholders'
prefab SubAreas (LotPrefab + ExtractorArea). "Extractor Lot" in menu "Areas" is a generic lot, not the player's path.
"ExtractorAgricultureGreenhouse0x / CattleShed / ChickenCoop / OreDriftMine / OreShaftMine / OilPump / OilDrillingRig" are
decoration objects spawned INSIDE the lot by AreaSpawnSystem (lot prefab SubObjects, area ∝ extracted amount) - don't place them.

### Click sequence (vanilla)
1. Select placeholder prefab -> ObjectToolSystem previews the placeholder plus an attached L1 growable
   (Tools/ObjectToolSystem.cs ~4366: `PlaceholderBuildingData` -> `m_BuildingQuery.SetSharedComponentFilter(new BuildingSpawnGroupData(zoneData.m_ZoneType))`
   -> `FindAttachmentBuildingJob` picks a level-1 `SpawnableBuildingData` whose lot fits, offset to the back).
2. Click (apply) on a valid road-side spot. In the apply branch (~3970):
```csharp
base.applyMode = ApplyMode.Apply;            // building + default lot ARE created now
if (IsGame() && !m_LotQuery.IsEmptyIgnoreFilter)
  foreach temp lot with TempFlags.Create && !AreaFlags.Slave:
    if (!lotPrefab.m_AllowOverlap) {
      m_AreaToolSystem.recreate = entity; m_AreaToolSystem.prefab = lotPrefab;
      m_AreaToolSystem.mode = AreaToolSystem.Mode.Edit; m_ToolSystem.activeTool = m_AreaToolSystem; return; }
```
3. AreaToolSystem.OnUpdate (Tools/AreaToolSystem.cs ~3079): while `recreate` has Node buffer it forces `m_State = State.Create`
   and seeds control points `[Node0, Node1, midpoint(cursor)]`. So the first edge (Node0->Node1, at the building) is fixed.
4. Each apply click adds a vertex (must be >= minNodeDistance from previous: Lot snapDistance 8 -> `GetMinNodeDistance` = 4 m).
5. Close: aim at Node0 (snaps), click. Complete when >=4 control points and last == first
   (GenerateAreasSystem: `dynamicBuffer.Length >= 4 && [0]==[last]` -> AreaFlags.Complete). Apply branch (~3505):
   all temp areas Complete -> ApplyMode.Apply, telemetry "specialized_industry", then because `recreate != Null`
   -> `activeTool = m_ObjectToolSystem` (or DefaultTool if ObjectTool was in Move mode).
6. Secondary/cancel in Create with <=2 control points -> back to ObjectToolSystem; the already-applied default lot stays.
   (Each secondary press removes the last vertex first.)
The new area def has `CreationFlags.Recreate`, `m_Original = recreate` -> TempFlags.Modify (it edits the lot just created).

## 2. Zones / hub / work area relationships
- Placeholder building (the "main building", parent) owns the Lot: `Game.Areas.SubArea` buffer on the placeholder -> area entity
  (`Owner.m_Owner` = placeholder). The lot is drawn by the player (seeded from prefab SubArea/SubAreaNode, then reshaped).
- Growable hub (IndustrialAgricultureHub01_L1.. etc.) = separate building with `Attached.m_Parent = placeholder`
  (placeholder has `Attachment.m_Attached = hub`). Objects/AttachSystem keeps it attached.
  Buildings/ZoneCheckSystem.ValidateAttachedParent: hub is valid iff parent's `PlaceholderBuildingData.m_ZonePrefab == hub SpawnableBuildingData.m_ZonePrefab`
  -> that's the only role of the "Industrial Agriculture" etc. zones (+ Zones/CellOccupyJobs override zone under the placeholder).
- Hub prefab has BuildingPropertyData.m_AllowedManufactured = extractor resource -> archetype gets `ExtractorProperty`
  (Prefabs/BuildingProperties.cs). Free extractor properties are matched to companies in
  Buildings/PropertyUtils.ExtractorFindCompanyJob: resource = best of (hub.allowed & placeholder.allowed) scored by
  `ExtractorCompanySystem.GetBestConcentration(resource, attached.m_Parent, ...)`; **concentration 0 -> NegativeInfinity -> no company moves in**.
- Companies: Simulation/IndustrialSpawnSystem spawns one waiting ExtractorCompany per material resource when none is waiting
  and industrial+storage+office company demand > 0.
- Production: Simulation/ExtractorCompanySystem: per company -> property -> `Attached.m_Parent` -> SubArea lots (+ InstalledUpgrades' lots)
  -> `ProcessArea` per lot; efficiency factor `EfficiencyFactor.NaturalResources = concentration`.

## 3. Constraints / validation
Area validation = Areas/ValidationHelpers.ValidateArea/ValidateTriangle (errors block GetAllowApply, i.e. every click):
- InvalidShape: any node closer than 4 m to a non-adjacent edge, self-intersection, AreaFlags.NoTriangles.
- LongDistance: any node farther than `LotData.m_MaxRadius` (LotPrefab default 200 m; per prefab) from the placeholder's Transform.
  Tooltip TempExtractorTooltipSystem shows the radius.
- OverlapExisting: overlapping another Lot (other work areas, landfill/storage lots) unless m_AllowOverlap; if the lot
  prefab has GeometryFlags.PhysicalGeometry also buildings/nets (check AreaGeometryData.m_Flags at runtime).
- ExceedsCityLimits: triangle intersects a Native (unowned) MapTile (ProtectedArea).
- InWater / NoWater: only for PhysicalGeometry lots (RequireWater variants = "- Navigation"/fish).
- Placeholder building itself: object validation (OverlapExisting, InWater, NoRoadAccess warning, SteepSlope...).
- Natural resource is NOT a validation error: TempExtractorTooltipSystem only shows "Tools.EXTRACTOR_MAP_FEATURE_REQUIRED_MISSING"
  (warning tooltip) / "..._AVAILABLE", plus "EXTRACTOR_CLIMATE_REQUIRED_(UN)AVAILABLE" when ResourceData.m_RequireTemperature.
  But economically it is mandatory when `ResourceData.m_RequireNaturalResource` && `ExtractorAreaData.m_RequireNaturalResource`:
  zero concentration -> no company, no production. Climate below ResourceData.m_RequiredTemperature -> also zero.
- Resource per lot: Areas/AreaResourceSystem fills `Extractor.m_ResourceAmount` / `m_MaxConcentration`:
  Forest = existing trees inside the lot (WoodResource buffer) -> draw forestry lots over forest;
  FertileLand/Ore/Oil/Fish = NaturalResourceSystem cell map. Query before drawing:
  `var map = G.Sys<NaturalResourceSystem>().GetData(true, out var dep); dep.Complete();`
  `NaturalResourceSystem.GetFertilityAmount/GetOreAmount/GetOilAmount(pos, map.m_Buffer)` -> (m_Base - m_Used) > 0.
  Map tiles also have `MapFeatureElement` buffers (index = (int)MapFeature) for coarse search.
- Production area: ExtractorAreaData.m_MaxObjectArea / m_ObjectSpawnFactor control spawned decoration; bigger lot over richer
  resource = more output (concentration is surface-area-weighted average).

## 4. Detecting the result
- Placeholder buildings: Building + PrefabRef where prefab has PlaceholderBuildingData{m_Type==ExtractorBuilding}
  (+ BuildingPropertyData.m_AllowedManufactured = resource family).
- Work areas: placeholder `DynamicBuffer<Game.Areas.SubArea>` -> area with `Game.Areas.Lot`, `Game.Areas.Extractor`
  (m_ResourceAmount, m_MaxConcentration, m_ExtractedAmount, m_TotalExtracted, m_WorkAmount), `Game.Areas.Geometry`
  (m_SurfaceArea, m_CenterPosition, m_Bounds), `Area.m_Flags` (Complete, CounterClockwise), `Node` buffer, PrefabRef -> ExtractorAreaData.m_MapFeature.
  Global list: query {Lot, Extractor, Owner} excluding Temp/Deleted.
- Hub: `Attachment.m_Attached` on the placeholder (or query Attached.m_Parent == placeholder) -> building with ExtractorProperty,
  SpawnableBuildingData.m_Level (L1..L5), `Renter` buffer -> company with `Game.Companies.ExtractorCompany`, PrefabRef ->
  IndustrialProcessData.m_Output.m_Resource; `Employee` buffer; `CompanyStatisticData`; `Resources` buffer;
  hub `Efficiency` buffer (EfficiencyFactor.NaturalResources). No renter after a few in-game hours = no resource / no demand.
- Mod already: WorldApi area type "extractor-lot"; Scan kind "extractor" (ExtractorProperty).

## 5. Recipe for the mod (/build/place already implements most of it)
1. Pick prefab from the table (check `Locked`). Pick site: road-side, owned tiles, resource present
   (fertility/ore/oil via NaturalResourceSystem; forestry: existing trees), within ~150 m of the road spot, no other lots.
2. `Driver.SelectPrefab(placeholder)` -> wait 3 frames -> glide to road-side spot -> wait 2-3 frames -> read errors
   (no Error, no NoRoadAccess warning) -> click Apply.
3. Wait 4-6 frames; expect `ToolSystem.activeTool == AreaToolSystem`, `areaTool.recreate != Null`, `areaTool.mode == Edit`.
   Read Node0/Node1 from `recreate`'s Node buffer.
4. Vertices: order them so the ring is Node0 -> Node1 -> p1 -> ... -> pk -> Node0 without crossing: p1 near Node1 side, pk near
   Node0 side, all on the side away from the road/building (direction = away from building centre). Each >= 8 m apart (4 m min),
   each >= 4 m from every non-adjacent edge, all within m_MaxRadius of the building. For each: glide, wait 3 frames,
   check `m_ApplyAction.shouldBeEnabled` / no errors, click.
5. Close: glide exactly to Node0, wait 3 frames (tooltip CompleteArea), click. Wait 5 frames: activeTool returns to ObjectTool
   -> press Cancel / switch tool to stop placing more.
   To keep the default lot instead: secondary click once (<=2 points) right after handover.
6. Verify: new placeholder near spot; its SubArea lot has AreaFlags.Complete, Extractor.m_ResourceAmount > 0 (updates within
   a few frames/sim ticks); hub attached (Attachment); after some sim time hub Renter has an ExtractorCompany.
Pitfalls: clockwise/counter-clockwise doesn't matter (CounterClockwise flag computed); clicking on a vertex/too-close point is
dropped by the minNodeDistance check; any Error anywhere blocks clicks (global GetAllowApply); unowned tile -> ExceedsCityLimits;
overlapping another work area -> OverlapExisting; node > m_MaxRadius -> LongDistance; drawing over no resource silently yields a dead
industry; Ore/Oil placeholders locked until Milestone 3/4; secondary click deletes the last vertex (and at <=2 exits).
