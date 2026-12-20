# Player feature coverage (CS2 vs ClaudeCity mod)

Source: decompiled Game.dll (Game.UI.InGame bindings, Game.Tools), in-game menus.
Legend: [x] covered, [~] partly / only via generic endpoint, [ ] missing, [-] skipped on purpose (why).

## Build tools (toolbar)
- [x] Roads/highways/paths/tracks/pipes/power lines: /build/net (straight, curve, continuous, elevation bridge/tunnel, snap)
- [x] Net tool Grid mode: POST /build/net/grid (built; untested, owned land is full)
- [-] Net tool Parallel mode: two /build/net calls with offset points do the same
- [-] Underground mode: only a view toggle; tunnels via elevation<0, pipes are underground anyway
- [x] Replace / road upgrades (trees, grass, sound barriers, lanes): /build/net/replace
- [x] Zoning rect/fill/paint/dezone: /build/zone, /build/zone/road
- [x] Service buildings, signature buildings, props, stops: /build/place
- [x] Placeable upgrades/extensions (parent=): /build/place; fixed upgrades: /build/upgrade
- [x] Move building: /build/move
- [x] Work areas / landfill / farm lot editing: /build/lot, place lotPoints
- [x] Districts: /build/district (+name, policies)
- [x] List / delete districts: GET /districts, POST /district/delete (tested list; city has 'Mill Island'). [-] reshape: delete + redraw with /build/district (same result, re-set policies)
- [x] Surfaces: POST /build/surface (tested: grass patch)
- [x] Trees/props line/curve/brush/points: POST /build/trees (tested line + brush; a blocked row falls back to one-by-one and skips blocked spots)
- [x] Terrain prep for roads / lots: POST /build/terrain/prep (tested: graded 1446..1520,-2282 then the Small Road that failed SteepSlope built)
- [x] Terrain raise/lower/level/soften: POST /build/terrain (tested raise + level back; forces tool focus)
- [x] Bulldoze: /build/bulldoze
- [x] Intersections/roundabouts/stamps: /build/roundabout(/vanilla), /build/stamp
- [x] Traffic controls, turn bans, crosswalks: /build/traffic-control
- [x] Map tiles view/buy: /map/tiles, /map/tiles/buy
- [x] Transit lines create: /transit/line (fixed 10-18: Route Tool only takes a stop when the ray hits its boarding spot beside the sign; waits for pathfinding; fails loudly)
- [x] Stop/station variants with density pick: GET /transit/stops (tested)
- [x] Edit an existing line's route: POST /transit/line/edit addStop/after, removeStop (tested)

## Selected-entity info panel actions
- [x] Focus / select: /select; follow vehicle/citizen: /camera/follow
- [x] Rename: /name
- [x] Building active/inactive: POST /building/service active (tested on a park)
- [x] Emptying: POST /building/service emptying (tested on a cemetery)
- [x] Service districts: POST /building/service serve/addServe/removeServe (built; untested)
- [x] Historical: POST /building/service historical (built; untested)
- [-] Visual customize (mesh colors), vehicle model selection: cosmetic
- [-] Traffic routes visualizer toggle: UI-only
- [x] Building / company / citizen / vehicle details: /entity, /building/needs, /building/connections
- [x] City-wide building list by kind/prefab: GET /buildings (tested)

## Public transport management (line panel + Transportation overview)
- [x] List lines: GET /transit/lines (tested)
- [x] Ticket price, vehicles, schedule, active, visible, color, name: POST /transit/line/set (tested: vehicles, ticket, schedule, color)
- [x] Line color / name: POST /transit/line/set
- [x] Delete line: POST /transit/line/delete (tested)
- [x] Show / hide line: POST /transit/line/set visible

## Economy & management panels
- [x] Budget, loan, taxes per area, service budgets, fees: /city/budget, /economy/*
- [x] Per-education / per-product taxes: GET/POST /economy/taxes/detail (tested set + revert)
- [x] Production / resources: /economy/resources
- [x] Policies city/district/building/line: /policies
- [x] Progression, milestones, dev tree, requirements: /progression*
- [x] City info: demand, happiness, labor, services, notifications: /city/*
- [x] Statistics history: GET /city/statistics/history (tested)
- [x] Chirper: GET /city/chirper (tested, localized text)
- [x] Event journal: GET /city/journal (tested)
- [x] Info views: /ui/infoview; panels: /ui/panel
- [-] Achievements, radio, tutorials, life path: no effect on the city

## Time, camera, saving
- [x] Pause/speed/run: /simulation, /simulation/run, autopilot
- [x] Camera, cinematic shots, hide UI, time of day, weather: /camera/*, /ui/hide, /world/time, /world/weather
- [x] Save: /game/save
- [-] Load game / options menu: out of scope (risky for the running city)
- [-] Photo mode screenshot: OBS records the screen

## Status (2026-10-18)
Gap groups 1-8 done (see items above). Left: test grid once the city has a line / free block.

## Service sizing planner (done 10-18)
- [x] GET /plan/service: people by age around a point vs every variant's capacity (+upgrades, real use), recommendation (tested)
- [x] GET /plan/service/review: outgrown / oversized service buildings with a proposal (tested)
- [x] ServicePlanner.PickVariant / AuditFindings for the place + audit hooks
- ponytail: demand ratios per service are rules of thumb in ServicePlanner.s_Kinds; real use (students, patients) overrides them

## Transit modes (10-18)
- [x] GET /plan/transit: per mode recommended?, locked + unlock, depots/lines/riders, congested corridors, next steps (tested: pop 64k -> tram, subway, train, cargo train, ship)
- [x] Tram on existing roads: POST /build/net/replace {prefab:'Double Tram Track', segments} adds tracks (check GET /net/lanes); POST /net/remove-tracks takes them off again (both tested on x=512). TramDepot01 needs a 152x136 m lot: none free within 1.5 km of the centre
- [x] Metro recipe: any built 'Double Subway Track' unlocks the stations (Twoway alone didn't). Yard 93511:13 now has a track north to (228,-760) at -12 m. Next: SubwayStation03 (152x32 m, road-side, its platforms snap onto the track), a second station, then /transit/line 'Subway Line'
- [ ] Train / ship / airplane lines: tools are the same (/build/net tracks, /build/place stations, /transit/line); not tested in game yet

## Metro 1 handover (10-18 ~17:55)
- Line 102590:41 'Metro 1' exists: stations A 159229:9 (362,11), B 900933:11 (3,-1248), C 319343:45 (548,-1658), tunnels connected, yard link via /build/tunnel to (94.6,-530.5).
- Open: 0 vehicles yet ("No Vehicles"). Yard is now 457480:1 (ids change on reload); its x=217.7 track end still shows No Train Access, and a short dangling Twoway Subway Track piece at (217.7,-999)->(219,-975) from a failed link attempt should be removed or finished. Check that the yard->main-line junction at (94.6,-530.5) lets trains turn, and that the line has a vehicle-count policy.
- Air line 'Grantley Air' 111852:45 runs (1 plane, passengers).
