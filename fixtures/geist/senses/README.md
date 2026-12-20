# Senses fixtures

Real answers recorded in "Grantley Labor" (228,265 residents, game time 2029-01-07 about 01:30, speed 8), for working offline. `SensesFixtureTests` checks that they match the contract types.

| File | Endpoint | What is in it |
| --- | --- | --- |
| `traffic_hotspots.json` | `GET /traffic/hotspots?limit=3` | the worst hotspot: corridor at (423, 36), r 443, worst junction 604857:9 at (191, 35) |
| `routes_node.json` | `GET /geist/senses/routes?node=604857:9&minutes=30` | 120 vehicles, **76 % through traffic**, 94 trucks; biggest flows East Industrial ↔ outside connection west (-7500, -3500) and outside connection → Old Works; 6 service vehicles and buses stuck in the jam |
| `routes_area.json` | `GET /geist/senses/routes?x=423&z=36&radius=443&minutes=20` | 285 vehicles in the whole corridor. Note: recorded with the old default throughRadius = 3 × radius (1329 m), hence only 25 % through traffic; the default is now radius + 300 |
| `services.json` | `GET /geist/senses/services` | backlog: deathcare 1145 open requests (almost all failing), garbage 285, post 303; response times of the last 26 game minutes |
| `pathfail.json` | `GET /geist/senses/pathfail` | about 5600 failed route searches per game hour; peaks: school search, job search, trips to hospital (87 % fail), post vans; places by district |
| `flow.json` | `GET /geist/senses/flow?x=423&z=36&radius=443` | 10 segments with 4 time-of-day buckets and 3 hours of own counting |
| `fields_area.json`, `fields_point.json` | `GET /geist/senses/fields` | land value, noise, air, ground and groundwater pollution for the corridor and the junction |
| `metrics.json` | `GET /geist/senses/metrics` | lab metric keys and values |
| `capabilities.json` | `GET /geist/capabilities` | game 1.6.2f1, mods, Traffic adapter disabled (mod not installed), no DLC |
