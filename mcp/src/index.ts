#!/usr/bin/env node
// ClaudeCity MCP server: lets Claude play Cities: Skylines II through the ClaudeCity mod,
// using the game's real tools (visible virtual mouse), and a camera director.
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { StdioServerTransport } from "@modelcontextprotocol/sdk/server/stdio.js";
import { z } from "zod";
import { readFile } from "node:fs/promises";
import { call, callAction, jobStatus, GameError, GAME_URL } from "./game.js";

const server = new McpServer({ name: "claude-city", version: "1.0.0" }, {
  instructions: `Play Cities: Skylines II through the ClaudeCity mod (${GAME_URL}).
- Stadtgeist: start from geist_issues (city-wide problems with causes), read geist_journal and geist_plan for the place, pick from geist_candidates (cheapest rung that fixes the cause), run changes through geist_experiment_start, and write every decision and result with geist_journal_write.
- Coordinates are world meters: x = east/west, z = north/south. Use scan_area / what_is_at before building to see existing roads, power lines, pipes, buildings and zones, and plan around them.
- Build actions drive the game's real tools with a visible virtual mouse and check the game's own validation before every click; if something blocks it the tool reports what (and which entity) so you can adjust instead of retrying blindly.
- The camera director frames each action automatically; use camera_shot / camera_showcase for cinematic footage.
- Good habits the tools support: build the road grid FIRST, then zone (growables appear within seconds at high speed and block later roads); check wind (world_wind) so industry sits downwind of homes; use plan_site before big buildings; watch geist_events (milestones, signature unlocks to place); measure traffic (traffic / traffic_measure) before and after road changes.
- Actions never demolish existing buildings unless allowDemolish=true is passed.
- The player decides in the game (Options → ClaudeCity) what you may do: camera shots, demolishing, building at all, economy, game speed and weather, saving. A 403 that says the player turned something off is final: tell the player, don't retry or work around it. status shows the switches.`,
});

const pt = z.object({ x: z.number(), z: z.number() });
const pts = z.array(pt);

function text(o: unknown) { return { content: [{ type: "text" as const, text: typeof o === "string" ? o : JSON.stringify(o, null, 1) }] }; }
function fail(e: unknown) {
  if (e instanceof GameError) return { isError: true, content: [{ type: "text" as const, text: JSON.stringify({ error: e.message, status: e.status, details: e.details }, null, 1) }] };
  return { isError: true, content: [{ type: "text" as const, text: String((e as Error)?.message ?? e) }] };
}
function tool<S extends z.ZodRawShape>(name: string, description: string, shape: S, method: "GET" | "POST", path: string, opts: { timeoutMs?: number; map?: (a: any) => any } = {}) {
  (server as any).tool(name, description, shape, async (args: any) => {
    const a = opts.map ? opts.map(args) : args;
    try {
      // long-running actions go async so no single call outlives the 60 s remote-bridge limit
      if (method === "POST" && (opts.timeoutMs ?? 0) >= 120_000) return text(await callAction(path, a, opts.timeoutMs));
      return text(await call(method, path, a, opts.timeoutMs));
    } catch (e) { return fail(e); }
  });
}

// ---------------------------------------------------------------- state & knowledge
tool("status", "Is the game running with a city loaded? Mod version, running action, pacing, and what the player allows (Options → ClaudeCity).", {}, "GET", "/ping");
tool("city_overview", "Population, happiness, health, money, monthly balance, unemployment, XP/milestone, date, sim speed.", {}, "GET", "/city");
tool("budget", "Monthly income/expenses by source, balance, loan.", {}, "GET", "/city/budget");
tool("demand", "Zone demand bars (residential low/medium/high, commercial, industrial, office) with the factors explaining them.", {}, "GET", "/city/demand");
tool("happiness", "City happiness factors like the game's panel; negative ones are problems to fix.", {}, "GET", "/city/happiness");
tool("labor", "Jobs vs workers by education, unemployment, homelessness, age structure.", {}, "GET", "/city/labor");
tool("utilities", "Electricity, water and sewage production vs consumption.", {}, "GET", "/city/services");
tool("notifications", "Problem icons over the city (no power/water, garbage, traffic bottlenecks, abandoned, fires...) with counts and locations.", { limit: z.number().optional(), type: z.string().optional() }, "GET", "/city/notifications");
tool("scan_area", "What is in an area: buildings (kind, size, facing), every network (roads, power lines, pipes, tracks) with geometry, zoning summary, districts, map tiles, trees, terrain slope. ALWAYS scan before planning construction.",
  { x: z.number(), z: z.number(), radius: z.number().optional().describe("default 150, max 800"), include: z.string().optional().describe("comma list: buildings,nets,zones,areas,trees,terrain"), limit: z.number().optional() }, "GET", "/world/scan");
tool("what_is_at", "Buildings and network pieces right at a point (default radius 25 m).", { x: z.number(), z: z.number(), radius: z.number().optional() }, "GET", "/world/at");
tool("find_prefabs", "Search buildable things (roads, power lines, pipes, zones, service buildings, upgrades, signature buildings, transit stops/lines, parks, policies, dev-tree nodes) with lock state, cost, upkeep, size.",
  { query: z.string().optional(), kind: z.string().optional(), unlocked: z.boolean().optional(), limit: z.number().optional() }, "GET", "/prefabs");
tool("prefab_info", "Full details of a prefab: footprint and 3D model size, placement rules, cost/upkeep, unlock requirements, upgrades.", { name: z.string() }, "GET", "/prefab");
tool("inspect", "Inspect an entity by id (building/segment/area/line).", { id: z.string() }, "GET", "/entity");
tool("progression", "Milestone, XP progress, development points, map tile permits.", {}, "GET", "/progression");
tool("dev_tree", "Development tree nodes with cost / unlocked / buyable now.", { service: z.string().optional() }, "GET", "/progression/devtree");
tool("map_tiles", "Map tiles near a point with owned flag, features (buildable, fertile, forest, oil, ore, water) and bounds; permits left.",
  { x: z.number().optional(), z: z.number().optional(), radius: z.number().optional(), owned: z.enum(["all", "owned", "unowned"]).optional(), limit: z.number().optional() }, "GET", "/map/tiles");
tool("taxes", "Current tax rates and ranges.", {}, "GET", "/economy/taxes");
tool("service_budgets", "City services with budget %, efficiency.", {}, "GET", "/economy/services");
tool("policies", "Policies for the city or a district/building/line (target id).", { target: z.string().optional() }, "GET", "/policies");

// ---------------------------------------------------------------- Stadtgeist (planner brain, /geist/*; contracts in mod/src/Logic/Geist/Contracts)
const area = z.object({ center: pt.optional(), radius: z.number().optional(), polygon: pts.optional(), district: z.string().optional(), entities: z.array(z.string()).optional() });
tool("geist_issues", "START HERE. The city-wide problem board, most important first: domain, place, severity, reach, trend, solvability, confidence, bound violations, causedBy (the cause behind a symptom) and evidence. Follow causedBy before fixing a symptom.",
  { domain: z.string().optional(), limit: z.number().optional(), includeResolved: z.boolean().optional() }, "GET", "/geist/issues");
tool("geist_candidates", "Solution candidates for one issue along the escalation ladder (1 settings, 2 small builds, 3 extend network, 4 rebuild, 5 removal/Braess), each with cost, expected effect, affected buildings, reversibility, prerequisites, plan conflicts and steps; rungNow = the rung to try now.",
  { id: z.string().describe("issue id") }, "GET", "/geist/issue/candidates");
tool("geist_experiment_start", "Run a change as a measured experiment: baseline, safety save, apply, settle, measure, keep or roll back by itself; you get an experiment.done event. Give candidateId, or your own idea as candidate (generator 'claude'). One experiment per area. dryRun validates only; quiet = no camera (silent re-tests).",
  { issueId: z.string(), candidateId: z.string().optional(), candidate: z.record(z.any()).optional(), metrics: z.array(z.string()).optional(), measureArea: area.optional(),
    settleMinutes: z.number().optional(), measureMinutes: z.number().optional(), dryRun: z.boolean().optional(), quiet: z.boolean().optional() }, "POST", "/geist/experiment", { timeoutMs: 60_000 });
tool("geist_experiment", "One experiment's status, measurements and verdict (kept / rolled-back with effect and side effects).", { id: z.string() }, "GET", "/geist/experiment");
tool("geist_experiments", "Experiments of this session, newest first; status='running' = not finished.", { status: z.string().optional() }, "GET", "/geist/experiments");
tool("geist_journal", "Planner journal (memory across sessions), newest first. Read it for a place before deciding there: never repeat what was tried unless the situation changed.",
  { x: z.number().optional(), z: z.number().optional(), radius: z.number().optional(), issueType: z.string().optional(), kind: z.string().optional(), since: z.string().optional(), until: z.string().optional(), text: z.string().optional(), limit: z.number().optional() }, "GET", "/geist/journal");
tool("geist_tried", "Before acting at a place: what was already tried there, per measure (count, last outcome with numbers, whether the situation changed since) and advice: don't repeat / may retry / kept.",
  { x: z.number().optional(), z: z.number().optional(), radius: z.number().optional(), entity: z.string().optional(), action: z.string().optional(), metric: z.number().optional() }, "GET", "/geist/journal/tried");
tool("geist_journal_write", "Write a journal entry (short): every decision with reason and expected number, every result with the measured number.",
  { kind: z.enum(["goal", "decision", "experiment", "observation", "plan", "note"]), title: z.string(), reason: z.string().optional(), domain: z.string().optional(), issueType: z.string().optional(),
    at: pt.optional(), radius: z.number().optional(), entities: z.array(z.string()).optional(),
    action: z.object({ path: z.string().optional(), summary: z.string().optional(), level: z.number().optional(), generator: z.string().optional() }).optional(),
    result: z.object({ outcome: z.string().optional(), metric: z.string().optional(), before: z.number().optional(), after: z.number().optional(), delta: z.number().optional(), confidence: z.number().optional() }).optional(),
    refs: z.object({ issue: z.string().optional(), candidate: z.string().optional(), experiment: z.string().optional(), planRevision: z.number().optional() }).optional(), tags: z.array(z.string()).optional() },
  "POST", "/geist/journal");
tool("geist_lessons", "Lessons learned across ALL maps (global): what failed before for an action + building kind + cause (e.g. ground-water pump without groundwater) and what fixed it. Read at start and before placing a kind of building; follow status=rule lessons always.",
  { status: z.string().optional(), prefabKind: z.string().optional(), action: z.string().optional() }, "GET", "/geist/lessons");
tool("geist_lesson_write", "Record a failure you hit OUTSIDE the lab (the lab records its own): key = action|prefabKind|cause, plus the context numbers (groundwater, slope, shore distance, tile owned, milestone; no coordinates as the lesson) and, once known, the fix that worked. Same key again = count+1 / fix added.",
  { key: z.string(), action: z.string(), prefab: z.string().optional(), prefabKind: z.string(), cause: z.string(), message: z.string().optional(),
    context: z.record(z.any()).optional(), fix: z.string().optional() }, "POST", "/geist/lessons");
tool("geist_plan","The master plan: road hierarchy, kept-free corridors, districts with roles, industry downwind, transit backbone, phases.", {}, "GET", "/geist/plan");
tool("geist_plan_set", "Replace the master plan (whole MasterPlan object; revision is bumped). Revise at milestones.", { plan: z.record(z.any()) }, "POST", "/geist/plan", { map: a => a.plan });
tool("geist_goal", "The goal and hard bounds (outrank the goal).", {}, "GET", "/geist/goal");
tool("geist_goal_set", "Store the goal from the player's prompt: text (verbatim), population target, reserveFor, speed asap|steady, bounds {minHappiness 1-5 (default 4), moneyStable, minMoney}.",
  { text: z.string(), population: z.number().optional(), reserveFor: z.number().optional(), speed: z.enum(["asap", "steady"]).optional(),
    bounds: z.object({ minHappiness: z.number().optional(), moneyStable: z.boolean().optional(), minMoney: z.number().optional() }).optional() }, "POST", "/geist/goal");
tool("geist_events", "Planner events since a seq (issue.top, issue.new, bound.violated, experiment.done, city.milestone, city.signature, game.loaded ...); wait = long-poll seconds (max 25).",
  { since: z.number().optional(), wait: z.number().optional() }, "GET", "/geist/events", { timeoutMs: 35_000 });
tool("geist_capabilities", "Game version, active mods with adapter state, DLC content, feature switches.", {}, "GET", "/geist/capabilities");

// ---------------------------------------------------------------- building (real tools, visible)
const film = z.boolean().optional().describe("play a cinematic shot of the result afterwards");
tool("build_net", "Draw roads/highways/power lines/pipes/tracks with the real Net Tool. Points are clicked in order and chained; ends snap to existing networks. Validation is checked before every click; on a block it stops and reports what is in the way.",
  { prefab: z.string().describe("e.g. 'Small Road','Medium Road','Large Road','Highway Oneway - 2 lanes','Power Line','Water Pipe'"), points: pts.min(2),
    mode: z.enum(["straight", "curve", "continuous"]).optional().describe("curve: 3 points per curve (start, control, end)"), elevation: z.number().optional().describe("m above ground for the next points: >= 8 bridge, <= -12 tunnel"), snap: z.enum(["player", "exact"]).optional(),
    straighten: z.boolean().optional().describe("straight chains are put exactly on one line, parallel to the street grid (default true)"), alignToGrid: z.boolean().optional(),
    connectTo: z.string().optional().describe("building id: snap the last point onto its connection point (automatic when the point is inside a building)"), connectFrom: z.string().optional(), allowDemolish: z.boolean().optional(), film },
  "POST", "/build/net", { timeoutMs: 600_000 });
tool("replace_net", "Upgrade/replace existing segments (e.g. Small Road -> Medium Road, or road upgrades) with the Net Tool's replace mode.",
  { prefab: z.string(), segments: z.array(z.string()).optional(), points: pts.optional() }, "POST", "/build/net/replace", { timeoutMs: 600_000 });
tool("zone", "Zone with the real Zone Tool. rect: drag from->to (start on a zone cell beside a road); fill: click a cell to fill its block area; paint: brush along points. zone='None' dezones. overwrite=false keeps existing zoning. Blocks left half-zoned in the area are finished afterwards with the zone they have (leaveEmpty=true keeps them). For new streets prefer zone_road.",
  { zone: z.string(), mode: z.enum(["rect", "fill", "paint"]).optional(), from: pt.optional(), to: pt.optional(), at: pt.optional(), points: pts.optional(), overwrite: z.boolean().optional(), leaveEmpty: z.boolean().optional(), film },
  "POST", "/build/zone", { timeoutMs: 600_000 });
tool("zone_road", "Zone a new street: every block along the given road segments, full depth, both sides (or one side), no gaps. Blocks left half-zoned are finished afterwards. depth (1-6) only matters with leaveEmpty=true.",
  { zone: z.string(), segments: z.array(z.string()).optional(), points: pts.optional().describe("points near the roads"), side: z.enum(["both", "left", "right"]).optional(), depth: z.number().optional(), leaveEmpty: z.boolean().optional().describe("keep the rest of each block free (only for a deliberate mix, then zone the rest yourself)"), overwrite: z.boolean().optional(), ignoreWind: z.boolean().optional().describe("industry upwind of homes is refused unless true"), film },
  "POST", "/build/zone/road", { timeoutMs: 600_000 });
tool("place", "Place a building/service building/signature building/park/prop/transit stop with the real Object Tool. Road-side buildings auto-face the nearest road. A site finder pre-checks free road-facing lots (water, slope, roads, power lines, buildings) before the cursor moves. Upgrades: parent=<building id>. Specialized industry: place an 'Agriculture Area Placeholder - Grain/Livestock/Vegetable/Cotton', 'Forestry Area Placeholder', 'Ore Area Placeholder - Coal/Stone/Ore' or 'Oil Area Placeholder'; the spot with the most resource is chosen and the work field is designed automatically over the resource (or give lotPoints). Landfills also get a larger storage area than the default when it fits; grow it later with expand_lot.",
  { prefab: z.string(), x: z.number(), z: z.number(), rotation: z.number().optional(), parent: z.string().optional(), search: z.boolean().optional(), searchRadius: z.number().optional(), requireRoad: z.boolean().optional(), lotPoints: pts.optional(), allowDemolish: z.boolean().optional(), film },
  "POST", "/build/place", { timeoutMs: 600_000 });
tool("install_upgrade", "Install a fixed-position service upgrade on a building.", { building: z.string(), prefab: z.string() }, "POST", "/build/upgrade", { timeoutMs: 300_000 });
tool("move_building", "Relocate a placed building/object with the game's Move tool (keeps upgrades), instead of demolishing and rebuilding.",
  { id: z.string(), to: pt }, "POST", "/build/move", { timeoutMs: 300_000 });
tool("bulldoze", "Demolish buildings/segments/objects by id or by point, with the real Bulldoze Tool.", { targets: z.array(z.string()).optional(), points: pts.optional() }, "POST", "/build/bulldoze", { timeoutMs: 600_000 });
tool("draw_district", "Draw a district polygon (corners >= 16 m apart), optionally name it and set district policies.",
  { points: pts.min(3), name: z.string().optional(), policies: z.array(z.string()).optional(), film }, "POST", "/build/district", { timeoutMs: 600_000 });
tool("transit_line", "Create a transit line through existing stops (by id or points), closing the loop.",
  { prefab: z.string().optional().describe("'Bus Line' default"), stops: z.array(z.string()).optional(), points: pts.optional(), name: z.string().optional(), color: z.string().optional() }, "POST", "/transit/line", { timeoutMs: 600_000 });
tool("buy_map_tiles", "Buy map tiles through the map tile view (click tiles, purchase).", { points: pts.optional(), tiles: z.array(z.string()).optional() }, "POST", "/map/tiles/buy", { timeoutMs: 300_000 });

// ---------------------------------------------------------------- planning & environment
tool("plan_site", "Find free spots for a building or footprint near a point before building (water, slope, roads, power-line corridors, pipes, buildings, pylons checked against the rotated footprint). requireRoad=true gives road-facing lots.",
  { x: z.number(), z: z.number(), prefab: z.string().optional(), w: z.number().optional(), d: z.number().optional(), radius: z.number().optional(), requireRoad: z.boolean().optional(), limit: z.number().optional() }, "GET", "/plan/site");
tool("world_water", "Where water is around a point: wet share, deepest spot, shoreline points (with direction to land), nearest first. For pumps, outlets, harbors.", { x: z.number(), z: z.number(), radius: z.number().optional(), step: z.number().optional(), limit: z.number().optional() }, "GET", "/world/water");
tool("world_wind", "Prevailing wind (where smoke drifts) and pollution at a point; industry belongs downwind of homes.", { x: z.number(), z: z.number(), radius: z.number().optional() }, "GET", "/world/wind");
tool("autopilot", "Background habits, all OFF until turned on here (the mod never acts by itself): autoSpeed (full speed while idle, workSpeed during actions), autoDismissPopups (milestone/unlock popups), autoDistrict (district new built-up land), autoTraffic (fix the worst traffic hotspot every ~30 min), auditFixes (remove dangling pipes, link buildings no road reaches, grow services citizens complain about), autoSaveMinutes (rotating saves 'Claude autosave 1..3'). Ask the player before turning on the ones that build.",
  { autoSpeed: z.boolean().optional(), idleSpeed: z.number().optional(), workSpeed: z.number().optional(), autoDismissPopups: z.boolean().optional(), popupHoldSeconds: z.number().optional(),
    autoDistrict: z.boolean().optional(), autoTraffic: z.boolean().optional(), auditFixes: z.boolean().optional(), autoSaveMinutes: z.number().optional() }, "POST", "/autopilot");

// ---------------------------------------------------------------- traffic & intersections
tool("traffic", "Live traffic around a point: delay index (0 free .. 1 standstill), stopped share, cars waiting at junctions, what they queue behind (Signal/Crossing/Continuing), bottlenecks, accidents, flow index, worst segments.", { x: z.number(), z: z.number(), radius: z.number().optional(), limit: z.number().optional() }, "GET", "/traffic");
tool("traffic_measure", "Measure traffic over in-game hours (sim runs at full speed) and save under a label for before/after comparisons.", { x: z.number(), z: z.number(), radius: z.number().optional(), hours: z.number().optional(), label: z.string().optional() }, "POST", "/traffic/measure", { timeoutMs: 900_000 });
tool("traffic_control", "Add/remove traffic lights, all-way stops, turn bans ('Forbid Left Turn' etc., give the incoming segment) or crosswalks at a junction with the real tool.",
  { control: z.string(), node: z.string().optional(), x: z.number().optional(), z: z.number().optional(), segment: z.string().optional(), remove: z.boolean().optional() }, "POST", "/build/traffic-control", { timeoutMs: 300_000 });
tool("optimize_junction", "Try traffic-control variants on a junction (as is / lights / all-way stop / no lights), measure each in game time and keep the best.",
  { node: z.string().optional(), x: z.number().optional(), z: z.number().optional(), hoursEach: z.number().optional(), radius: z.number().optional(), variants: z.array(z.string()).optional() }, "POST", "/traffic/optimize-junction", { timeoutMs: 3_000_000 });
tool("build_roundabout", "Design and build our own roundabout: one-way ring drawn counter-clockwise through the approaches, old crossing removed, lights off; optionally measure traffic before/after (measureHours).",
  { node: z.string().optional(), x: z.number().optional(), z: z.number().optional(), radius: z.number().optional(), ringPrefab: z.string().optional(), measureHours: z.number().optional(), allowDemolish: z.boolean().optional(), film },
  "POST", "/build/roundabout", { timeoutMs: 3_000_000 });
tool("vanilla_roundabout", "Place one of the game's roundabouts on an intersection node: size small (always) / medium / large / xl (RoundaboutsNode), variant 1-10.",
  { node: z.string().optional(), x: z.number().optional(), z: z.number().optional(), size: z.enum(["small", "medium", "large", "xl"]).optional(), variant: z.number().optional() }, "POST", "/build/roundabout/vanilla", { timeoutMs: 300_000 });
tool("place_interchange", "Place a ready-made interchange asset ('Intersection 10 Trumpet', 'Intersection 8 Partial Cloverleaf', 'Intersection 9 Cloverleaf', 'Intersection 7 Single-Point Interchange', 'Intersection 12 Stack Interchange'...; needs IntersectionsNode). Reports loose road ends to connect.",
  { prefab: z.string(), x: z.number(), z: z.number(), rotation: z.number().optional() }, "POST", "/build/stamp", { timeoutMs: 300_000 });

// ---------------------------------------------------------------- management
tool("set_tax", "Set a tax rate (shows the taxation panel briefly).", { area: z.enum(["Residential", "Commercial", "Industrial", "Office"]), rate: z.number(), showPanel: z.boolean().optional() }, "POST", "/economy/taxes");
tool("set_service_budget", "Set a service budget % (50-150).", { service: z.string(), budget: z.number() }, "POST", "/economy/services");
tool("set_policy", "Enable/disable a policy for the city or a district/building/line.", { policy: z.string(), active: z.boolean().optional(), value: z.number().optional(), target: z.string().optional() }, "POST", "/policies");
tool("unlock_dev_node", "Spend development points on a dev-tree node (progression panel shown).", { node: z.string(), showPanel: z.boolean().optional() }, "POST", "/progression/devtree/unlock");
tool("simulation_speed", "Set simulation speed (0 pause, 1, 2, 4, up to 8).", { speed: z.number() }, "POST", "/simulation");
tool("save_game", "Save the game.", { name: z.string().optional() }, "POST", "/game/save");

// ---------------------------------------------------------------- camera
tool("camera_look", "Glide the game camera to frame an area (UI visible).", { x: z.number(), z: z.number(), radius: z.number().optional(), yaw: z.number().optional(), pitch: z.number().optional(), drift: z.number().optional() }, "POST", "/camera/look");
tool("camera_shot", "Cinematic shot: orbit | crane | dolly (beside a path) | street (eye-level drive along a path) | flyover | static.",
  { type: z.enum(["orbit", "crane", "dolly", "street", "flyover", "static"]), x: z.number().optional(), z: z.number().optional(), points: pts.optional(), radius: z.number().optional(), height: z.number().optional(), duration: z.number().optional(), degrees: z.number().optional(), side: z.number().optional(), hideUI: z.boolean().optional(), wait: z.boolean().optional(), fov: z.number().optional() },
  "POST", "/camera/shot", { timeoutMs: 120_000 });
tool("camera_showcase", "Automatic cinematic tour of the city or an area (director picks spots and shot types).", { duration: z.number().optional(), x: z.number().optional(), z: z.number().optional(), radius: z.number().optional(), hideUI: z.boolean().optional(), wait: z.boolean().optional() }, "POST", "/camera/showcase", { timeoutMs: 300_000 });
tool("camera_release", "Give the camera back to the player.", {}, "POST", "/camera/release");
server.tool("screenshot", "Look at the game: returns what the screen shows right now as an image (game UI included) and saves a full-size PNG. Frame the view first with camera_look.",
  { name: z.string().optional(), previewWidth: z.number().optional().describe("px, default 1280") },
  async (args) => {
    try {
      const r: any = await call("POST", "/camera/screenshot", args, 60_000);
      const data = (await readFile(r.jpg)).toString("base64");
      return { content: [{ type: "image" as const, data, mimeType: "image/jpeg" }, { type: "text" as const, text: JSON.stringify({ png: r.png, width: r.width, height: r.height }) }] };
    } catch (e) { return fail(e); }
  });

// ---------------------------------------------------------------- meta
server.tool("job_status", "Wait (up to ~40 s) for an action that returned {status:'running', job} and get its result.", { job: z.string() },
  async ({ job }) => { try { return text(await jobStatus(job)); } catch (e) { return fail(e); } });
tool("cancel_actions", "Cancel the running and queued actions and release the virtual mouse.", {}, "POST", "/actions/cancel");
tool("api_help", "List every mod endpoint (for things not covered by a dedicated tool).", { filter: z.string().optional() }, "GET", "/help");
server.tool("api", `Call any mod endpoint directly (api_help lists all). Rare things live here, e.g. GET /city/statistics, GET /progression/requirements (why locked), GET|POST /economy/fees, GET|POST /economy/loan, GET /plan/effect, POST /build/lot (expand lot), GET /events (old event list), GET /traffic/compare, POST /plan/roundabout, POST /name, POST /select, POST /simulation/run, POST /ui/panel, POST /ui/infoview, GET /camera, POST /camera/follow|stop|settings, POST /world/time, POST /world/weather, POST /ui/hide, POST /pacing, POST /project, GET /traffic/fix/history, POST /plan/service, POST /build/service/solve, POST /build/interchange.`, { method: z.enum(["GET", "POST"]), path: z.string(), args: z.record(z.any()).optional(), timeoutMs: z.number().optional() },
  async ({ method, path, args, timeoutMs }) => { try { return text(await call(method, path, args ?? {}, timeoutMs ?? 300_000)); } catch (e) { return fail(e); } });

const transport = new StdioServerTransport();
await server.connect(transport);
console.error(`claude-city MCP ready (game ${GAME_URL})`);
