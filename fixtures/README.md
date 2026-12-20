# Fixtures: frozen city states

Answers of the mod's read-only endpoints, so diagnosis, workbench and lab can be tested without a running game. Load them in the test project with `Fixture.Load("<state>", "<file>")` (`mod/tests/Geist.Tests/FixtureTests.cs`); `Fixture.States` lists all states.

Record a new state (read-only GETs, changes nothing in the city): `python fixtures/capture.py <name>` while the game runs.

## States

| Folder | City | Game time | Residents | What it shows |
| --- | --- | --- | --- | --- |
| `grantley-labor-a/` | Grantley Labor (a lab copy of a big test city) | 2028-01-11 04:16 (night) | 199,798 | A big city with real problems: a jam at the city entrance (1.4 km queue) and on highway sections, 300+ hearse icons, 59 garbage, 49 "No Inputs", 27 % unemployment, happiness 70. |
| `grantley-labor-b/` | Grantley Labor | 2028-01-11 08:19 (rush hour) | 200,600 | The same city four game hours later: the same highway hotspot scores 281 instead of 65 at night. Shows how much measurements depend on the time of day. |
| `geist/samples/` | – | – | – | Not a city state: sample answers of the `/geist/*` contracts, generated from `Contracts/Samples.cs` (`dotnet run -- --samples`). |

## Files per state

| File | Endpoint | Content |
| --- | --- | --- |
| `meta.json` | – | capture time, city, game time, residents, which file came from which arguments |
| `city.json` | `GET /city` | overview: residents, happiness, money, balance, unemployment, date |
| `audit.json` | `GET /audit` | problem icons by type with places, empty zones without demand, areas without a district, stops without a line, Chirper complaints, outgrown services |
| `traffic_hotspots.json` | `GET /traffic/hotspots` | jammed corridors and junctions by severity, with segments, cause hints, the traffic doctor's suggestion and `alreadyTried` |
| `traffic_1..5.json` | `GET /traffic` | live traffic around the five worst hotspots: vehicles, delay, stopped shares, queues, bottlenecks |
| `plan_service_review.json` | `GET /plan/service/review` | every service building: outgrown / oversized with capacity, demand and a suggestion |
| `city_notifications.json` | `GET /city/notifications?limit=200` | game icons: count per type and the 200 most important with place and target entity |
| `city_happiness.json` | `GET /city/happiness` | happiness factors as in the game's panel |
| `city_budget.json` | `GET /city/budget` | income and expenses by source, balance, loan |
| `city_demand.json` | `GET /city/demand` | demand per zone type with factors |
| `city_labor.json` | `GET /city/labor` | workforce, jobs by education, open positions, homeless, age structure |
| `world_scan_1..8.json` | `GET /world/scan?radius=400` | everything around the problem areas: first the five hotspots, then the three biggest icon clusters from the audit (place and reason in `meta.json`) |
