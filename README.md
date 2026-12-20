<div align="center">

<img src="docs/images/banner.jpg" width="100%" alt="Stadtgeist: an MCP server and mod that lets Claude plan, build and fix a city in Cities: Skylines II with the game's own tools">

<h3>Tell Claude what kind of city you want. Watch it plan, build and fix it, with the game's own tools.</h3>

<a href="#install"><b>Install</b></a> ·
<a href="docs/tools.md"><b>All 72 tools</b></a> ·
<a href="#before-you-install"><b>Before you install</b></a> ·
<a href="#under-the-hood"><b>Under the hood</b></a>

<br><br>

[![Release](https://img.shields.io/github/v/release/MKI002/CS2-MCP-Stadtgeist?color=f0b35a&label=release&style=flat-square)](https://github.com/MKI002/CS2-MCP-Stadtgeist/releases/latest)
![Cities: Skylines II](https://img.shields.io/badge/Cities%3A%20Skylines%20II-PC-1f6feb?style=flat-square)
![MCP](https://img.shields.io/badge/MCP-72%20tools-6e56cf?style=flat-square)
![Windows](https://img.shields.io/badge/Windows-10%20%7C%2011-0b1220?style=flat-square)
[![License: MIT](https://img.shields.io/badge/license-MIT-3da639?style=flat-square)](LICENSE)

<br>

<img src="docs/images/build-demo.webp" width="100%" alt="Claude draws a block of roads with the game's own road tool, one straight segment at a time">

<sub>Recorded in game, real time. The coral cursor is Claude's, not your mouse.</sub>

</div>

**Stadtgeist** (German for "the spirit of the city") is a Cities: Skylines II mod and an [MCP](https://modelcontextprotocol.io) server. Connect it to Claude Desktop, Claude Code or any other MCP client and say *"build a small town by the river"*, *"why is the garbage piling up in the south?"* or *"get our city to 10,000 residents without going broke"*. Claude reads the live city, decides what matters, and builds through the same road, zone and building tools you use.

<br>

## It builds like a player, not like a cheat.

Roads, zones, buildings, districts, transit lines and the bulldozer all go through the real tools, driven by a visible virtual mouse. Before every click the mod asks the game whether that click would be accepted, and when something is in the way it says what: a building, steep terrain, not enough money, a locked feature.

<p align="center"><img src="docs/images/virtual-mouse.jpg" width="100%" alt="The virtual mouse in the middle of a road: the game's road tool is open, the new segment shows its length and the snapping circles"></p>

<br>

## It looks for the cause, not the loudest symptom.

Unhappy residents, garbage piling up and a jammed road are three entries on the problem board, and one problem. Stadtgeist follows the cars back to where they come from, finds the trip that should not be on that road, and proposes fixes from the cheapest rung up: a setting, a small build, a new link, a rebuild, or taking a road away.

<p align="center"><img src="docs/images/cause-chain.svg" width="100%" alt="Problem board: Harbor Flats unhappy, caused by garbage piling up, caused by trucks stuck on Harbor Road, caused by through traffic from the north-east suburbs. Two candidate fixes: a collector road to the highway, or cutting a shortcut"></p>

<br>

## Every change is an experiment it can take back.

Measure at the same time of day, save, build, let traffic settle, measure again. A change only counts when it beats the noise of that spot, and if it doesn't, the safety save comes back. The journal keeps the reason and the numbers, so nothing is tried twice in the same place.

<p align="center"><img src="docs/images/experiment.svg" width="100%" alt="An experiment: baseline, safety save, apply, settle, measure, keep. Vehicles stopped on Harbor Road went from 62 to 31 percent, the verdict is keep"></p>

<sub>The two diagrams show the planner's sample data, the same example its offline tests run on.</sub>

<br>

## A plan for the whole city, not just the next road.

Give it a goal and it draws a master plan first: districts with a role, corridors to keep free, industry downwind of the homes, interchanges for later. Every build is checked against the plan, and the plan is redrawn at milestones.

<table>
  <tr>
    <td width="46%"><img src="docs/images/master-plan.png" alt="A master plan: districts by role, corridors, planned interchanges and the city's growth ring"></td>
    <td><img src="docs/images/city-morning.jpg" alt="The city the plan belongs to, seen from the air in the morning"><br><br><img src="docs/images/golden-hour.jpg" alt="The same city at golden hour"></td>
  </tr>
</table>

<br>

## It can see the city, and film it.

`screenshot` hands Claude the picture on your screen. The camera director frames every build as it happens and shoots orbits, crane moves, flyovers and street-level drives, or a whole tour of the city on its own.

<p align="center"><img src="docs/images/street-level.jpg" width="100%" alt="An eye-level drive down a street, filmed by the camera director"></p>

<br>

## Why it feels different

**Calm.** Nothing happens by itself. Every background habit (game speed, pop-ups, districts, traffic fixes, autosaves) is off until you ask for it, and no build ever removes a building unless it was told it may.

**Local.** The mod only listens on `127.0.0.1`, and it turns away anything that comes from a web page, so a website in your browser cannot reach your game.

**Honest.** It uses the game's own tools and the game's own checks. When it can't do something, it tells you why instead of forcing it.

**Yours.** In the game, **Options → ClaudeCity** decides what Claude may do. What you switch off stays off: Claude gets a clear answer that you turned it off and cannot switch it back on.

| Option | Default | What it does |
| --- | --- | --- |
| Camera follows Claude's work | on | The camera moves to whatever is being built. Off: it stays where you put it. |
| Cinematic shots | on | Orbits, flyovers, street-level drives and city tours. |
| Hide the game UI during shots | on | A clean picture while a shot plays. |
| Build animation | 100 % | How long each move of the virtual mouse takes. 0 % is instant. |
| Show Claude's cursor | on | The coral cursor and the guide lines. |
| Allow demolishing | on | Bulldozing and removing roads, tracks, districts and lines. |
| Allow building and changing the city | on | Off is a look-only mode: Claude reads, plans, takes screenshots and films, but changes nothing. |
| Allow taxes, budgets, loans and policies | on | Also buying map tiles and unlocking the development tree. |
| Allow game speed, time of day and weather | on | Off: those stay with you. |
| Allow saving and loading | on | Safety saves, and loading one to undo an experiment. Off: experiments keep their result instead of rewinding. |
| Stop Claude now | button | Cancels what Claude is doing and everything queued, and gives you the mouse back. |

<br>

## Install

**You need** Windows 10 or 11, Cities: Skylines II for PC, and an MCP client such as [Claude Desktop](https://claude.ai/download) or [Claude Code](https://docs.claude.com/en/docs/claude-code/overview). Clients other than Claude Desktop also need [Node.js](https://nodejs.org) 18 or newer.

**1. The mod.** Download `ClaudeCity-1.0.0-win.zip` from the [latest release](https://github.com/MKI002/CS2-MCP-Stadtgeist/releases/latest), unpack it, close the game and double-click **`install.cmd`**. It copies the mod to `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods\ClaudeCity`, where the game loads local mods by itself, and the MCP server to `%LOCALAPPDATA%\ClaudeCity`. If Claude Code is installed, it offers to connect it too.

<sub>If Windows says it protected your PC, choose <i>More info</i>, then <i>Run anyway</i>, or right-click <code>install.ps1</code> and pick <i>Run with PowerShell</i>.</sub>

**2. Your AI client.**

<details open>
<summary><b>Claude Desktop</b></summary>

Download `claude-city.mcpb` from the same release and double-click it. Claude Desktop asks once whether to install it.

</details>

<details>
<summary><b>Claude Code</b></summary>

The installer offers this. By hand:

```powershell
claude mcp add claude-city --scope user -- node "$env:LOCALAPPDATA\ClaudeCity\claude-city-mcp.mjs"
```

</details>

<details>
<summary><b>Any other MCP client</b> (Cursor, VS Code, Windsurf and others)</summary>

Add a stdio server, with your Windows user name in the path:

```json
{
  "mcpServers": {
    "claude-city": {
      "command": "node",
      "args": ["C:\\Users\\<you>\\AppData\\Local\\ClaudeCity\\claude-city-mcp.mjs"]
    }
  }
}
```

</details>

**3. Play.** Start the game, load a city or start a new one, and ask:

> *Take a screenshot and tell me the three biggest problems in my city.*

To update, run the new release's `install.cmd`. To remove it, run `install.ps1 -Uninstall`; the planner's journal and plans stay in the mod folder.

<details>
<summary><b>Things to try</b></summary>

- *Start a new town: a road grid near the highway exit, homes upwind, industry downwind, water and power connected.*
- *Our goal is 10,000 residents, money stable, happiness at least 4 of 5. Work on the biggest problem and keep a journal.*
- *The junction by the stadium is always red. Find out where those cars come from and try the cheapest fix as an experiment.*
- *Garbage is piling up in the south. Is it really the number of trucks?*
- *Draw districts for the neighbourhoods and give them names.*
- *Give me a one-minute cinematic tour of the city.*

</details>

<details>
<summary><b>When something doesn't work</b></summary>

| What you see | What to do |
| --- | --- |
| Claude says the game is not reachable | Start the game and load a city. The mod only answers while a city is open. |
| The tools don't show up | Restart your client after installing. In Claude Code, `claude mcp list` should show `claude-city`. |
| Is the mod loaded? | `Logs\Modding.log` next to the `Mods` folder lists `ClaudeCity`, and `Logs\ClaudeCity.log` is the mod's own log. |
| Claude says you turned something off | That is a switch in **Options → ClaudeCity**. Turn it back on there if you want Claude to do it. |
| A build is refused | That is the game's check. The answer names what is in the way, so Claude can move the road or pick another spot. |

</details>

<br>

## Before you install

- **Windows and the PC version only**, built and tested with the Steam version of the game (1.7). A game update can break parts of it until the mod is updated.
- **It is a code mod.** Like every code mod, it turns achievements off for the cities you play with it. Keep a city you care about for achievements away from it.
- **A rollback is a load.** When an experiment fails, the city jumps back to the safety save made right before it. The lab saves under its own names (`Stadtgeist …`, `Claude autosave …`) and never over yours; `save_game` without a name uses `ClaudeCity <date time>`.
- **It costs tokens.** A long planning session makes many tool calls and screenshots. On a Claude plan that counts against your usage like any other chat.
- **It is a fan project**, not on Paradox Mods. You install it as a local mod with the script above.

<br>

## Under the hood

<p align="center"><img src="docs/images/architecture.svg" width="100%" alt="Claude talks to the claude-city MCP server over stdio; the server talks to the ClaudeCity mod inside the game over HTTP on 127.0.0.1:8650"></p>

The mod has two parts. **Core** (`ClaudeCity.dll`) is small and stays loaded: the local HTTP server, the job queue, the virtual mouse and the camera. **Logic** (`ClaudeCity.Logic.bin`) holds everything else and reloads the moment the file changes, even mid-game. The MCP server is one bundled Node.js file that turns the mod's endpoints into tools and returns screenshots as images. The mod patches the game in memory with [Harmony](https://github.com/pardeike/Harmony) while it runs; no game file is changed.

<p align="center"><img src="docs/images/loop.svg" width="100%" alt="The Stadtgeist loop: senses, problem board, workbench, lab, then journal, lessons and master plan"></p>

| Area | Tools | What Claude can do |
| --- | --- | --- |
| See the city | 19 | population, happiness, budget, demand, workers, utilities, notifications, what is at a point, scan an area |
| Stadtgeist planner | 16 | problem board with causes, candidate fixes, experiments with rollback, journal, lessons, master plan, goal |
| Build with the real tools | 11 | roads and rails, road upgrades, zoning, placing and moving buildings, service upgrades, districts, transit lines, map tiles, bulldozer |
| Plan and read the land | 4 | site planning for big buildings, water, wind, background habits |
| Traffic | 7 | measure flows, origin and destination of a jam, lights, stops and turn bans, junction experiments, roundabouts, interchanges |
| Run the city | 6 | taxes, service budgets, policies, development tree, speed, save |
| Camera and screenshots | 5 | frame an area, cinematic shots, tours, screenshots |
| Jobs and raw API | 4 | long actions as jobs, cancel, and `api` for the other 180+ endpoints |

Every tool with its description: [`docs/tools.md`](docs/tools.md). Notes on the game's internals for contributors: [`docs/notes`](docs/notes).

<details>
<summary><b>Build from source</b></summary>

You need the [.NET SDK](https://dotnet.microsoft.com/download) 6 or newer, Node.js 18 or newer, and the game installed. The build references the game's own DLLs; none of them are in this repository.

```powershell
git clone https://github.com/MKI002/CS2-MCP-Stadtgeist
cd CS2-MCP-Stadtgeist
.\scripts\build.ps1        # finds the game through Steam, or add -GameDir "D:\Games\Cities Skylines II"
```

It downloads Harmony 2.2.2 from NuGet and checks its hash, builds the mod and the MCP server, and writes `dist/ClaudeCity-<version>-win.zip` and `dist/claude-city.mcpb`.

The planner's offline tests need the game installed but not running:

```powershell
dotnet run -c Release --project mod/tests/Geist.Tests -p:GameDir="<game folder>"
```

| Path | What |
| --- | --- |
| `mod/src/Core` | HTTP server, jobs, virtual mouse, camera, hot loader |
| `mod/src/Logic` | endpoints, build actions, traffic, camera director, Stadtgeist (`Logic/Geist`) |
| `mod/tests/Geist.Tests` | offline tests on recorded city states in `fixtures` |
| `mcp/src` | the MCP server |
| `mcpb` | the Claude Desktop bundle |
| `scripts` | build and install |

</details>

<br>

## License

Copyright © 2026 MKI002. Licensed under the [MIT License](LICENSE). Open-source parts that ship with it are listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

Stadtgeist is a fan project and is not affiliated with or endorsed by Paradox Interactive, Colossal Order or Anthropic. Cities: Skylines is a trademark of Paradox Interactive. Claude is a trademark of Anthropic.
