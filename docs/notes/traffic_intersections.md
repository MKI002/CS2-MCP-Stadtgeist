# Roundabouts, interchanges, elevation, traffic controls, traffic measurement
(decompiled paths relative to /home/claude/gamesrc/Game/Game; prefab names verified live via claude-city find_prefabs on 2026-10-18)

## 1. Roundabouts (vanilla)
- NOT a net prefab and NOT a NetUpgrade. They are `StaticObjectPrefab`s with the `NetObject` component (Prefabs/NetObject.cs)
  whose `m_SetCompositionState` contains `NetPieceRequirements.Roundabout`. NetObject.Initialize: composition flags in
  `CompositionFlags.nodeMask` -> `PlaceableObjectData.m_Flags |= Objects.PlacementFlags.RoadNode` (+NetObject, Attached).
  Live: `SmallRoundabout01..10` (cost 200, island 6x6 m, unlocked without node), `MediumRoundabout01..10` (500),
  `LargeRoundabout01..10` (1000), `XLRoundabout01..10` (1500); menu "RoadsRoundabouts". Medium/Large/XL need dev node
  **RoundaboutsNode** (Roads, cost 1, requires BasicRoadServiceNode). Mod's /prefabs lists them as kind "prop".
- Tool: **ObjectToolSystem, Mode.Create, 1 click**. Snap mask for RoadNode-only objects = `Snap.NetNode` (ObjectToolSystem.GetAvailableSnapMask ~3652).
  SnapNode (ObjectToolSystem.cs:1658) snaps to the hovered node, or—if an edge is hovered—to the nearer of its two end nodes
  (so you cannot put one mid-segment; create a node there first, e.g. by ending/crossing a road there).
  AttachSystem.FindParent (Objects/AttachSystem.cs:232) attaches to a node within node half-width + 10 m.
  Placing on a node that already has a NetObject (another roundabout) replaces it (ObjectToolBaseSystem.cs:464 "upgrade").
  Remove = bulldoze the roundabout object.
- Effect: node gets `Game.Net.Roundabout { float m_Radius }` (Net/Roundabout.cs) via NetComponentsSystem (~90-160) when the
  node composition has `CompositionFlags.General.Roundabout` (0x40). Radius = island radius + ring width:
  GeometrySystem.CalculateMiddleRadius: island = cmax(objSize.xz)/2 + 1; ring width = NetCompositionHelpers.CalculateRoundaboutSize(composition,pieces)
  (= road-lane pieces of the connected roads). Requires connected road prefab with `GeometryFlags.SupportRoundabout` (all RoadPrefabs, trams).
  Ring lanes get `CarLaneFlags.Roundabout`; TrafficLights/AllWayStop/turn bans are stripped at roundabout nodes (CompositionSelectSystem ~903-935).
- Manual ring from one-way roads IS possible with NetToolSystem SimpleCurve (see §3 constraints). Curve =
  `NetUtils.FitCurve(Line(start,ctrl), Line(end,ctrl))` (NetToolSystem.CreateSimpleCurve:3904): with |start-ctrl|=|end-ctrl| it is a
  proper circular-arc cubic (handle = 4/3·tan(θ/4)). For an arc of angle Δ on circle (C,R): ctrl = C + R/cos(Δ/2)·dir(mid-angle). Use Δ<=90°.
  One-way direction = drawing direction (start->end); `CalculatedInverseWeight` only flips for water-flow nets. RHT => draw CCW seen from
  above (x east, z north: E->N->W->S, i.e. increasing atan2(z,x)).
  Priority/yield at ring nodes (LaneSystem.CalculateYieldOffset:5549): an approach lane gets `CarLaneFlags.Yield` only if TWO other edges at the
  node have `RoadComposition.m_Priority` higher by > 0.99. m_Priority (Prefabs/NetCompositionSystem.cs:225) = speedLimit[m/s]
  - 1.25 if gravel + (highway rules ? max(fwdLanes,backLanes) : 0.5·max(fwd,back) + 0.25·(fwd+back)). Equal priorities => uncontrolled.
  Auto traffic lights appear on 3+-way nodes when any connected road has `RoadFlags.PreferTrafficLights` (RoadPrefab.m_TrafficLights) unless
  node Upgraded has RemoveTrafficLights/AllWayStop.
- Errors relevant to rings: road curves do NOT emit TightCurve (only TrackLane curviness does, ValidationHelpers.ValidateLane);
  too-tight road curves give **InvalidShape** (CheckSegmentShape:1803: left/right edge quads fold back => radius < ~half width) and
  OverlapExisting between consecutive arcs/nodes.

## 2. Intersections / interchanges
- `AssetStampPrefab` (Prefabs/AssetStampPrefab.cs: m_Width, m_Depth in 8 m cells, m_ConstructionCost, m_UpKeepCost) + `SubNet` buffer
  (Prefabs/SubNet.cs: m_Prefab, m_Curve (local Bezier, y = elevation), m_NodeIndex, m_ParentMesh, m_Upgrades, `bool2 m_Snapping`).
  Footprint = m_Width*8-0.4 x m_Depth*8-0.4 (ObjectInitializeSystem.cs:964). Flags Stampable|ExclusiveGround|HasLot.
- Menu "RoadsIntersections", all need dev node **IntersectionsNode** (cost 4, requires LargeRoadsNode + HighwaysNode). Live names:
  "Intersection 4 Dumbbell" (8652), "Intersection 5 Trumpet Roundabout" (10936), "Intersection 6 Highway Teardrop Roundabout" (7736),
  "Intersection 7 Single-Point Interchange" (11882), "Intersection 8 Partial Cloverleaf" (12054), "Intersection 9 Cloverleaf" (55254),
  "Intersection 10 Trumpet" (7472, 519.6 x 479.6 m), "Intersection 11 T-interchange" (15468), "Intersection 12 Stack Interchange" (63530),
  "Intersection 13 Roundabout Interchange" (21812). Mod /prefabs: kind=AssetStampPrefab (hidden unless kind given).
- Tool: **ObjectToolSystem**. In game mode allowCreate=false, allowStamp=true -> actualMode forced to **Mode.Stamp** (ObjectToolSystem.cs:2322-2332, 2407).
  1 click; rotate via m_Rotation (as other objects). On apply no stamp object is created in game; its sub-nets are created as ordinary
  nets with `CreationFlags.Stamping` (ObjectToolBaseSystem.UpdateObject:1098, CreateSubNet:1549). Sub-net ends with m_Snapping
  snap to existing nets (Snap.ExistingGeometry; ObjectToolSystem.cs:1015-1040). Otherwise connect afterwards by drawing roads from the
  stamp's dead-end nodes (nodes with 1 ConnectedEdge inside its bounds). Same validation as roads (overlap, slope, money).
- Bridges: "Grand" cable/suspension bridges are RoadPrefabs (e.g. "Suspension Bridge - Highway Oneway - 2 Lanes") drawn with NetTool; GrandBridgeNode.

## 3. Elevation, slope, bridges/tunnels (NetToolSystem)
- Public: `elevation` (m, applied to the NEXT control point; each ControlPoint stores m_Elevation), `elevationStep` (default 10;
  ElevationUp/Down round to step), private `m_DesiredElevation` (re-applied by CheckElevationRange when prefab range changes),
  `underground` (Replace mode only). InitializeRaycast clamps elevation to `PlaceableNetData.m_ElevationRange` (PlaceableNet default
  (-50,50); live roads/highways = [-50,50]). Negative elevation: raycast only CollisionMask.Underground, prefab swapped to
  `PlaceableNetData.m_UndergroundPrefab` if set. Point height = terrain/water height + elevation (AdjustControlPointHeight:1872).
- Snapping to an existing node/edge only if height bands overlap (`NetGeometryData.m_DefaultHeightRange + y`) — so an elevated road
  does not connect to the ground road it crosses; a ramp must click the ground node with elevation 0 (snap overrides elevation).
- NetGeometryData (Prefabs/NetGeometryData.cs): m_DefaultWidth, m_DefaultHeightRange, m_ElevatedHeightRange, m_EdgeLengthRange (roads max 200;
  LongDistance if > 1.1*max but the tool auto-splits), m_ElevatedLength (80 => pillar spacing <= 76 m), m_MinNodeOffset (+width/2 for highway
  rules), **m_ElevationLimit = 4 (roads; paths 2)**, **m_MaxSlopeSteepness** (NetGeometryPrefab default 0.2; live small/oneway/highway = 0.2).
- Composition from elevation (NetCompositionHelpers.GetElevationFlags:1702), L = m_ElevationLimit:
  all elevations >= 2L (8 m) -> `General.Elevated` (bridge deck + pillars; pillars spawn at nodes with elevation >= 2L, GenerateNodesSystem:914);
  >= L (4 m) -> `Side.Raised` (embankment); <= -L -> `Side.Lowered` (cut); all <= -2L and one <= -3L (-12 m) -> `General.Tunnel`.
  RequireElevated nets error **LowElevation** below 2L.
- SteepSlope (Net/ValidationHelpers.cs:1430): error if |Δy|/len_xz of whole edge >= maxSlope+0.0005 or either half >= 2*maxSlope.
  => grade <= 0.2 (use <= 0.12 for safety; climbing 10 m needs >= 50 m, comfortable 80-100 m).
- InvalidShape: edge or node geometry folds (CheckSegmentShape) – tight curves, too-short segments between nodes, nodes too close.
  FixedNodeSize nodes require straight tangents. ShortDistance only for nets with min edge length (roads: 0).
- Crossings: Net validation CheckOverlap: 3D boxes = curve quads with y-range `NetCompositionData.m_HeightRange` (includes clearance volume).
  Overlap at different heights => `NotEnoughClearance` when only clearance parts collide and the upper one is Elevated
  (Segment Intersect:3285 clearanceOnly), else `OverlapExisting`. Same-height crossing of compatible roads => CourseSplitSystem makes an
  intersection node instead (no error). Required vertical separation ~= lower.m_HeightRange.max - upper.m_HeightRange.min
  (read composition data at runtime); in practice upper deck elevation +10 m above a ground road works (default step), keep >= 8 m so the
  deck is "Elevated" (clearance exemption needs Elevated flag).

## 4. Traffic measurement
- `Game.Net.Road` (Net/Road.cs) on edges AND road nodes: float4 m_TrafficFlowDuration0/1, m_TrafficFlowDistance0/1 (0 = start half, 1 = end half;
  float4 = 4 time-of-day slots: x night(00), y morning(06), z day(12), w evening(18)). Updated by Simulation/TrafficFlowSystem (interval 512 frames,
  1/16 of roads per run => each road 32x per game day = every 8192 frames; kTicksPerDay=262144). Lanes: `Game.Net.LaneFlow`
  {float4 m_Duration, m_Distance; float2 m_Next}; m_Next accumulated by CarNavigationSystem.ApplySideEffects (2145):
  m_Next += (duration*min(carMaxSpeed,laneLimit), distance)/laneLength; folded with lerp(t = timeSlotWeight*0.125) => EMA over ~1 game day.
  Road = Σ lane flows (edge lanes weighted to the half they touch; node lanes weight 1, roundabout lanes 1/3).
- `NetUtils.GetTrafficFlowSpeed(Road r)` = saturate((Dist0+Dist1)/(Dur0+Dur1)) per slot (Net/NetUtils.cs:751) = actual speed / free speed.
  0/0 (no traffic) -> saturate(NaN) -> 1 in Unity.Mathematics; guard duration<=0 => 1.
- Infoview "Traffic Flow" colour value per half (Rendering/NetColorSystem.cs:403): s=GetTrafficFlowSpeed(dur_h,dist_h) (float4);
  **v = csum(s)*0.125 + cmin(s)*0.5** (0..1, 1 = free). Node: same with combined halves. Traffic Volume: v = csum(sqrt(dist_h*5.3333))*0.25.
  Road info panel (UI/InGame/RoadSection.cs:75): flow% per slot = speed*100; volume per slot = (Dist0+Dist1)*16*4/24.
  City averages: TrafficFlowSystem.RefreshCityTrafficAverages() -> cityAverageTrafficVolume (and cached flow).
- Current time slot weights (TrafficFlowSystem.OnUpdate): n = TimeSystem.normalizedTime*4; w = saturate(float4(max(n-3,1-n), 1-|n-(1,2,3)|)).
- Live per-lane: edge/node `DynamicBuffer<Game.Net.SubLane>` -> lane entity with `Game.Net.CarLane` {m_SpeedLimit m/s, m_Flags (CarLaneFlags:
  Roundabout, TrafficLights, Yield, Stop, Highway…), m_FlowOffset (byte 0..255 = (1 - flowSpeed·w)·256 used by pathfinding cost)},
  `Curve.m_Length`, `EdgeLane.m_EdgeDelta`, `DynamicBuffer<LaneObject>` {m_LaneObject, m_CurvePosition} = vehicles currently on the lane.
  MasterLane (virtual, skip) / SlaveLane. Parking lanes have ParkingLane, not CarLane.
- Vehicle: `Game.Vehicles.Car`, `CarCurrentLane` {m_Lane, m_CurvePosition, m_LaneFlags}, `Game.Objects.Moving.m_Velocity` (m/s),
  `Game.Vehicles.Blocker` {m_Blocker, m_Type: None/Continuing(queue)/Crossing(yield)/Signal(red)/Temporary/Limit/Caution/Spawn/Oncoming, m_MaxSpeed}.
- Capacity: composition `Composition.m_Edge` -> `DynamicBuffer<NetCompositionLane>`; car lanes = (m_Flags & (Road|Master)) == Road
  (Prefabs/LaneFlags.cs), direction by LaneFlags.Invert. RoadData.m_SpeedLimit (m/s), RoadComposition.m_Priority.
- Gridlock: `Game.Net.Bottleneck` on lanes (Simulation/TrafficBottleneckSystem; groups of >= 50 Continuing-blocked cars; notification when m_Timer>=20,
  TrafficConfigurationData.m_BottleneckNotification). Accidents: `Game.Events.AccidentSite` {m_Event, m_Flags (TrafficAccident=8, Secured…)}
  on the road/edge, vehicles with `Game.Events.InvolvedInAccident`.
- Recipe for radius query at point P, r: Scan.Nets(P,r) edges+nodes with Road. Per edge:
  flowIdx_half = csum(s)*0.125+cmin(s)*0.5 (game's slow index), flowNow = GetTrafficFlowSpeed per slot dotted with slot weights w;
  lanes (fwd/back) from NetCompositionLane; vehicles = Σ LaneObject entries with Car over CarLane sublanes (+ node sublanes);
  live speed ratio = Σ|vel| / Σ min(laneLimit, carMax); stopped = |vel|<1; blocker type histogram; density = vehicles/(lanes·length_km).
  Score (live, sample every ~30 frames for >= 1-2 in-game hours at fixed sim speed): delay index = 1 - Σv/Σvlimit (vehicle-weighted),
  stoppedShare, queue = count Blocker Continuing/Signal/Crossing, throughput = distinct vehicle entities seen on the exit edges per game hour,
  plus game flow index (length-weighted mean of v). Compare before/after at same time of day.

## 5. Traffic controls (NetToolSystem Replace mode with NetUpgrade prefabs, menu "RoadsServices")
- Live names: "Traffic Lights", "All-way Stop", "Crosswalk", "Forbid Left Turn", "Forbid Right Turn", "Forbid Straight",
  "Bicycle Traffic Restriction", "Lighting", "Grass", "Trees", "Wide Sidewalk", "Bikelane", "Bikelane - BothSides", "Sound Barrier" (HighwaysNode), "RoadZones".
- NetUpgrade (Prefabs/NetUpgrade.cs: m_SetState, m_UnsetState, m_Standalone, m_Underground) -> PlaceableNetData.m_SetUpgradeFlags/m_UnsetUpgradeFlags,
  PlacementFlags IsUpgrade|UpgradeOnly, + NodeUpgrade if flags in CompositionFlags.nodeMask (TrafficLights, RemoveTrafficLights, AllWayStop…).
  upgradeOnly => NetToolSystem only offers Mode.Replace. Apply (left) = m_UpgradeNetEdge (add), secondary (right) = m_DowngradeNetEdge (remove)
  (NetToolSystem.UpdateActions ~5542). Press on start, release on end (same frame = single target).
- Node upgrades (Traffic Lights, All-way Stop): FilterRaycastResult keeps the Node hit; click on the intersection node. Stored in
  `Game.Net.Upgraded { CompositionFlags m_Flags }` on the node; CompositionSelectSystem (~896-925): auto lights unless RemoveTrafficLights/AllWayStop,
  explicit TrafficLights forces lights. Resulting node gets `Game.Net.TrafficLights` component and lanes CarLaneFlags.TrafficLights; AllWayStop -> CarLaneFlags.Stop.
  Not allowed on roundabout/level-crossing nodes. Verify by reading node Upgraded/Composition after click.
- Edge-end upgrades (Forbid Left/Right/Straight, Crosswalk add/remove): side flags Side.ForbidLeftTurn 0x1000000, ForbidRightTurn 0x2000000,
  ForbidStraight 0x10000000, AddCrosswalk, RemoveCrosswalk on the edge's Upgraded; which end = which half of the edge you click
  (IsNearEnd, NetToolSystem ~7585). Click the incoming segment in its half nearest the intersection. Effective only at Intersection nodes (not roundabouts).
- No vanilla lane-connector tool (Game.Net.LaneConnection is internal area/building plumbing).

## 6. One-way roads / ramps / unlocks (live)
- Small (width 16, menu RoadsSmallRoads, unlocked): "Small Road Oneway" (2 lanes), "Small Road Oneway - 1 lane", "Small Road Oneway - 3 lanes",
  "Small Road Oneway - Single Sided Parking[ Angled]", "Alley Oneway" (8), "Gravel Road Oneway" (8).
- Medium (24, unlocked): "Medium Road Oneway", "Medium Road Oneway - 5 lanes". Large (32, LargeRoadsNode): "Large Road Oneway", "Large Road Oneway - 7 lanes".
- Highways/ramps (HighwaysNode, cost 2, requires AdvancedRoadServicesNode): "Highway Oneway - 1 lane" (8 m = ramp), "- 2 lanes" (12),
  "- 3 lanes" (16), "- 4 lanes" (20), "- 5 lanes" (24); "Highway Twoway - 2/3/4 lanes", "Highway Twoway Asymmetric - 1+3 / 2+3 lanes".
  Highway rules: RoadFlags.UseHighwayRules, m_MinNodeOffset += width/2, SmoothElevation, no zoning.
- Dev tree Roads: BasicRoadServiceNode(0) -> AdvancedRoadServicesNode(1) -> {HighwaysNode(2), LargeRoadsNode(2)} -> IntersectionsNode(4) -> GrandBridgeNode(8);
  RoundaboutsNode(1, after Basic); ParkingAreasNode(2) -> UndergroundParkingNode(4) -> AutomatedParkingBuildingNode(8).
