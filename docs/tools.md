# Tool reference

The MCP server `claude-city` offers these 72 tools. Anything without its own tool is reachable through `api` (list every endpoint with `api_help`).


## See the city

| Tool | What it does |
|---|---|
| `status` | Is the game running with a city loaded? Mod version, running action, pacing, and what the player allows (Options → ClaudeCity). |
| `city_overview` | Population, happiness, health, money, monthly balance, unemployment, XP/milestone, date, sim speed. |
| `budget` | Monthly income/expenses by source, balance, loan. |
| `demand` | Zone demand bars (residential low/medium/high, commercial, industrial, office) with the factors explaining them. |
| `happiness` | City happiness factors like the game's panel; negative ones are problems to fix. |
| `labor` | Jobs vs workers by education, unemployment, homelessness, age structure. |
| `utilities` | Electricity, water and sewage production vs consumption. |
| `notifications` | Problem icons over the city (no power/water, garbage, traffic bottlenecks, abandoned, fires...) with counts and locations. |
| `scan_area` | What is in an area: buildings (kind, size, facing), every network (roads, power lines, pipes, tracks) with geometry, zoning summary, districts, map tiles, trees, terrain slope. ALWAYS scan before planning construction. |
| `what_is_at` | Buildings and network pieces right at a point (default radius 25 m). |
| `find_prefabs` | Search buildable things (roads, power lines, pipes, zones, service buildings, upgrades, signature buildings, transit stops/lines, parks, policies, dev-tree nodes) with lock state, cost, upkeep, size. |
| `prefab_info` | Full details of a prefab: footprint and 3D model size, placement rules, cost/upkeep, unlock requirements, upgrades. |
| `inspect` | Inspect an entity by id (building/segment/area/line). |
| `progression` | Milestone, XP progress, development points, map tile permits. |
| `dev_tree` | Development tree nodes with cost / unlocked / buyable now. |
| `map_tiles` | Map tiles near a point with owned flag, features (buildable, fertile, forest, oil, ore, water) and bounds; permits left. |
| `taxes` | Current tax rates and ranges. |
| `service_budgets` | City services with budget %, efficiency. |
| `policies` | Policies for the city or a district/building/line (target id). |

## Stadtgeist planner

| Tool | What it does |
|---|---|
| `geist_issues` | START HERE. The city-wide problem board, most important first: domain, place, severity, reach, trend, solvability, confidence, bound violations, causedBy (the cause behind a symptom) and evidence. Follow causedBy before fixing a symptom. |
| `geist_candidates` | Solution candidates for one issue along the escalation ladder (1 settings, 2 small builds, 3 extend network, 4 rebuild, 5 removal/Braess), each with cost, expected effect, affected buildings, reversibility, prerequisites, plan conflicts and steps; rungNow = the rung to try now. |
| `geist_experiment_start` | Run a change as a measured experiment: baseline, safety save, apply, settle, measure, keep or roll back by itself; you get an experiment.done event. Give candidateId, or your own idea as candidate (generator 'claude'). One experiment per area. dryRun validates only; quiet = no camera (silent re-tests). |
| `geist_experiment` | One experiment's status, measurements and verdict (kept / rolled-back with effect and side effects). |
| `geist_experiments` | Experiments of this session, newest first; status='running' = not finished. |
| `geist_journal` | Planner journal (memory across sessions), newest first. Read it for a place before deciding there: never repeat what was tried unless the situation changed. |
| `geist_tried` | Before acting at a place: what was already tried there, per measure (count, last outcome with numbers, whether the situation changed since) and advice: don't repeat / may retry / kept. |
| `geist_journal_write` | Write a journal entry (short): every decision with reason and expected number, every result with the measured number. |
| `geist_lessons` | Lessons learned across ALL maps (global): what failed before for an action + building kind + cause (e.g. ground-water pump without groundwater) and what fixed it. Read at start and before placing a kind of building; follow status=rule lessons always. |
| `geist_lesson_write` | Record a failure you hit OUTSIDE the lab (the lab records its own): key = action\|prefabKind\|cause, plus the context numbers (groundwater, slope, shore distance, tile owned, milestone; no coordinates as the lesson) and, once known, the fix that worked. Same key again = count+1 / fix added. |
| `geist_plan` | The master plan: road hierarchy, kept-free corridors, districts with roles, industry downwind, transit backbone, phases. |
| `geist_plan_set` | Replace the master plan (whole MasterPlan object; revision is bumped). Revise at milestones. |
| `geist_goal` | The goal and hard bounds (outrank the goal). |
| `geist_goal_set` | Store the goal from the player's prompt: text (verbatim), population target, reserveFor, speed asap\|steady, bounds {minHappiness 1-5 (default 4), moneyStable, minMoney}. |
| `geist_events` | Planner events since a seq (issue.top, issue.new, bound.violated, experiment.done, city.milestone, city.signature, game.loaded ...); wait = long-poll seconds (max 25). |
| `geist_capabilities` | Game version, active mods with adapter state, DLC content, feature switches. |

## Build with the real tools

| Tool | What it does |
|---|---|
| `build_net` | Draw roads/highways/power lines/pipes/tracks with the real Net Tool. Points are clicked in order and chained; ends snap to existing networks. Validation is checked before every click; on a block it stops and reports what is in the way. |
| `replace_net` | Upgrade/replace existing segments (e.g. Small Road -> Medium Road, or road upgrades) with the Net Tool's replace mode. |
| `zone` | Zone with the real Zone Tool. rect: drag from->to (start on a zone cell beside a road); fill: click a cell to fill its block area; paint: brush along points. zone='None' dezones. overwrite=false keeps existing zoning. Blocks left half-zoned in the area are finished afterwards with the zone they have (leaveEmpty=true keeps them). For new streets prefer zone_road. |
| `zone_road` | Zone a new street: every block along the given road segments, full depth, both sides (or one side), no gaps. Blocks left half-zoned are finished afterwards. depth (1-6) only matters with leaveEmpty=true. |
| `place` | Place a building/service building/signature building/park/prop/transit stop with the real Object Tool. Road-side buildings auto-face the nearest road. A site finder pre-checks free road-facing lots (water, slope, roads, power lines, buildings) before the cursor moves. Upgrades: parent=<building id>. Specialized industry: place an 'Agriculture Area Placeholder - Grain/Livestock/Vegetable/Cotton', 'Forestry Area Placeholder', 'Ore Area Placeholder - Coal/Stone/Ore' or 'Oil Area Placeholder'; the spot with the most resource is chosen and the work field is designed automatically over the resource (or give lotPoints). Landfills also get a larger storage area than the default when it fits; grow it later with expand_lot. |
| `install_upgrade` | Install a fixed-position service upgrade on a building. |
| `move_building` | Relocate a placed building/object with the game's Move tool (keeps upgrades), instead of demolishing and rebuilding. |
| `bulldoze` | Demolish buildings/segments/objects by id or by point, with the real Bulldoze Tool. |
| `draw_district` | Draw a district polygon (corners >= 16 m apart), optionally name it and set district policies. |
| `transit_line` | Create a transit line through existing stops (by id or points), closing the loop. |
| `buy_map_tiles` | Buy map tiles through the map tile view (click tiles, purchase). |

## Plan and read the land

| Tool | What it does |
|---|---|
| `plan_site` | Find free spots for a building or footprint near a point before building (water, slope, roads, power-line corridors, pipes, buildings, pylons checked against the rotated footprint). requireRoad=true gives road-facing lots. |
| `world_water` | Where water is around a point: wet share, deepest spot, shoreline points (with direction to land), nearest first. For pumps, outlets, harbors. |
| `world_wind` | Prevailing wind (where smoke drifts) and pollution at a point; industry belongs downwind of homes. |
| `autopilot` | Background habits, all OFF until turned on here (the mod never acts by itself): autoSpeed (full speed while idle, workSpeed during actions), autoDismissPopups (milestone/unlock popups), autoDistrict (district new built-up land), autoTraffic (fix the worst traffic hotspot every ~30 min), auditFixes (remove dangling pipes, link buildings no road reaches, grow services citizens complain about), autoSaveMinutes (rotating saves 'Claude autosave 1..3'). Ask the player before turning on the ones that build. |

## Traffic and intersections

| Tool | What it does |
|---|---|
| `traffic` | Live traffic around a point: delay index (0 free .. 1 standstill), stopped share, cars waiting at junctions, what they queue behind (Signal/Crossing/Continuing), bottlenecks, accidents, flow index, worst segments. |
| `traffic_measure` | Measure traffic over in-game hours (sim runs at full speed) and save under a label for before/after comparisons. |
| `traffic_control` | Add/remove traffic lights, all-way stops, turn bans ('Forbid Left Turn' etc., give the incoming segment) or crosswalks at a junction with the real tool. |
| `optimize_junction` | Try traffic-control variants on a junction (as is / lights / all-way stop / no lights), measure each in game time and keep the best. |
| `build_roundabout` | Design and build our own roundabout: one-way ring drawn counter-clockwise through the approaches, old crossing removed, lights off; optionally measure traffic before/after (measureHours). |
| `vanilla_roundabout` | Place one of the game's roundabouts on an intersection node: size small (always) / medium / large / xl (RoundaboutsNode), variant 1-10. |
| `place_interchange` | Place a ready-made interchange asset ('Intersection 10 Trumpet', 'Intersection 8 Partial Cloverleaf', 'Intersection 9 Cloverleaf', 'Intersection 7 Single-Point Interchange', 'Intersection 12 Stack Interchange'...; needs IntersectionsNode). Reports loose road ends to connect. |

## Run the city

| Tool | What it does |
|---|---|
| `set_tax` | Set a tax rate (shows the taxation panel briefly). |
| `set_service_budget` | Set a service budget % (50-150). |
| `set_policy` | Enable/disable a policy for the city or a district/building/line. |
| `unlock_dev_node` | Spend development points on a dev-tree node (progression panel shown). |
| `simulation_speed` | Set simulation speed (0 pause, 1, 2, 4, up to 8). |
| `save_game` | Save the game. |

## Camera and screenshots

| Tool | What it does |
|---|---|
| `camera_look` | Glide the game camera to frame an area (UI visible). |
| `camera_shot` | Cinematic shot: orbit \| crane \| dolly (beside a path) \| street (eye-level drive along a path) \| flyover \| static. |
| `camera_showcase` | Automatic cinematic tour of the city or an area (director picks spots and shot types). |
| `camera_release` | Give the camera back to the player. |
| `screenshot` | Look at the game: returns what the screen shows right now as an image (game UI included) and saves a full-size PNG. Frame the view first with camera_look. |

## Jobs and raw API

| Tool | What it does |
|---|---|
| `job_status` | Wait (up to ~40 s) for an action that returned {status:'running', job} and get its result. |
| `cancel_actions` | Cancel the running and queued actions and release the virtual mouse. |
| `api_help` | List every mod endpoint (for things not covered by a dedicated tool). |
| `api` | Call any mod endpoint directly (api_help lists all). Rare things live here, e.g. GET /city/statistics, GET /progression/requirements (why locked), GET\|POST /economy/fees, GET\|POST /economy/loan, GET /plan/effect, POST /build/lot (expand lot), GET /events (old event list), GET /traffic/compare, POST /plan/roundabout, POST /name, POST /select, POST /simulation/run, POST /ui/panel, POST /ui/infoview, GET /camera, POST /camera/follow\|stop\|settings, POST /world/time, POST /world/weather, POST /ui/hide, POST /pacing, POST /project, GET /traffic/fix/history, POST /plan/service, POST /build/service/solve, POST /build/interchange. |
