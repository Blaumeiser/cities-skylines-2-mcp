# CS2MCP — An MCP Server for Cities: Skylines II

**English** | [简体中文](README.CHS.md)

**Let an AI play Cities: Skylines II like a real mayor.** CS2MCP connects Claude (or any MCP client) to a running game with **110 tools** covering almost everything the game's own panels and tools can do, and everything goes through the game's native pipelines, so the game validates and charges for every action exactly as it does for a player.

**What it can do**

- **Build anything**: roads, bridges and ramps, whole street grids in one call, buildings, transit stops and lines, cargo routes, districts and specialized industry areas, all validated by the game.
- **Manage every service building**: read the full info panel (landfill contents, efficiency factors, patients, students, shelter occupancy), switch buildings off and on, empty landfills, **install building upgrades**, **move buildings**, and limit them to **service districts**.
- **Shape the land**: level, raise, lower and smooth terrain with the game's own terrain brush.
- **Progress**: read milestones and XP, and spend development points in the **development tree**.
- **Understand the city**: demand factors, budget, traffic flow and gridlocks, pollution and land-value maps, the **city-wide happiness breakdown**, **Chirper posts** grouped by topic, **weather, season and wind direction**, tourism, disasters and shelters, followed citizens' life paths, achievements.
- **Run the city**: taxes, per-resource taxes, fees, loans, service budgets, city, district and line policies, map tiles, simulation speed and timed runs.
- **See the city**: camera control and screenshots, so the AI can check its own work.
- **Play well from the start**: the server sends a built-in **playbook** of lessons learned from real play sessions and from the game's own simulation code to every client, and `cs2_playbook` returns the full guide.

## Architecture

```
Claude Code / Claude Desktop (any MCP client)
      │  MCP (stdio)
      ▼
cs2-mcp  (mcp-server/, Node.js process)
      │  HTTP, localhost-only 127.0.0.1:8642
      ▼
CS2MCP bridge mod  (CS2MCP.Bridge/, inside the game process)
      │  all ECS reads/writes run on the simulation main thread
      ▼
Cities: Skylines II
```

- **In-game mod** (C#): runs a minimal HTTP server on a `TcpListener` bound to 127.0.0.1 inside the game process. Requests are queued by listener threads and executed on the simulation main thread by an ECS system registered at `SystemUpdatePhase.UIUpdate` (works while paused). Construction goes through a custom `ToolBaseSystem` using the game's native definition/validation/apply pipeline; demolition goes through the bulldozer pipeline — no entity mutations that bypass game validation.
- **MCP server** (TypeScript): translates MCP tool calls into HTTP requests against the bridge mod, over stdio transport.

## Tech stack

- **MCP server**: TypeScript 7 (native compiler), MCP TypeScript SDK 1.32 (protocol 2025-11-25), Zod 4 for tool input schemas, ES2024 target with NodeNext modules, dotenv 18 (quiet by default, so nothing leaks onto the stdio channel).
- **Bridge mod**: C# latest language version on .NET Framework 4.7.2, the runtime the game loads mods with; built with the .NET SDK and deployed to the game's Mods folder automatically.

## Requirements

- Windows + Cities: Skylines II (Steam)
- .NET SDK 8.0+ (to build the mod; tested with .NET SDK 11)
- Node.js 22+ (to run the MCP server; tested with Node.js 24)

## Build & Install

```powershell
# 1. Build the in-game mod (auto-deploys to the game's local Mods folder)
dotnet build CS2MCP.Bridge\CS2MCP.Bridge.csproj

# 2. Build the MCP server
cd mcp-server
npm install
npm run build
```

The mod deploys to `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods\CS2MCP\` and loads automatically on game start — no Paradox Mods publishing required. To disable it temporarily, rename the folder to `.CS2MCP`.

### Game path configuration

Building the mod references assemblies from the game folder. Resolution order (first match wins):

1. Command line: `dotnet build -p:GamePath="X:\...\Cities Skylines II"`
2. **`CS2_PATH`** environment variable
3. `CSII_INSTALLATIONPATH` environment variable (set by the official modding toolchain)
4. Auto-probing of common Steam library locations (`C:\Program Files (x86)\Steam`, `Steam` / `SteamLibrary` on common drive letters)

If the game cannot be found the build fails with a clear error. Example:

```powershell
setx CS2_PATH "D:\Steam\steamapps\common\Cities Skylines II"
```

### Runtime environment variables (.env supported)

The MCP server loads `mcp-server/.env` via [dotenv](https://github.com/motdotla/dotenv) (see `.env.example`):

| Variable | Scope | Default | Description |
|---|---|---|---|
| `CS2_BRIDGE_URL` | MCP server | `http://127.0.0.1:8642` | Address of the bridge mod |
| `CS2MCP_PORT` | game process | `8642` | Bridge listen port (change both together) |
| `CS2MCP_TOKEN` | game process **and** MCP server | *(unset)* | Optional shared secret sent as `X-CS2MCP-Token`; when set for the game, every route except `/ping` requires it. Independently, requests with an `Origin` header or a non-loopback `Host` are always rejected, and state-changing routes require POST |
| `CS2_PATH` | build time | auto-probed | Game install folder |

## Using with Claude

**Claude Code**: [.mcp.json](.mcp.json) in the repository root registers the `cs2` server — just open Claude Code in the project directory (it asks for trust on first use). To register from another directory:

```powershell
claude mcp add cs2 -- node <repo-path>\mcp-server\dist\index.js
```

**Claude Desktop** (`claude_desktop_config.json`):

```json
{
  "mcpServers": {
    "cs2": {
      "command": "node",
      "args": ["<repo-path>\\mcp-server\\dist\\index.js"]
    }
  }
}
```

Start the game, load a save, then ask Claude: "How are my city's finances?", "Zone a residential area by the river", "Build a road connecting the industrial area to the highway".

### Playbook (lessons learned)

The server sends short instructions to every client at connect time, and the `cs2_playbook` tool returns the full guide by topic (workflow, planning, transport, design, demand, roads, utilities, pollution, services, money, mechanics, devtree, tools). The `planning` and `transport` topics come first for a reason: traffic decides how big a city can grow, so sessions reserve highway, interchange and rail corridors before zoning and plan buses, trams, trains and metro together with the roads. The `design` topic keeps the map interesting: content packs and themes, curved roads, rotated buildings and terraforming. It collects what went wrong in real play sessions: industry placed upwind of homes, a single highway entrance jamming at ~10k residents, roads crossing railways at grade, traffic lights coming back after widening a road, and more. The `mechanics` topic explains how the game actually computes demand, crime, land value, rent, building leveling, service coverage, efficiency, pollution and XP, read from the decompiled simulation systems, so sessions plan with the real rules instead of guesses. Edit [mcp-server/src/playbook.ts](mcp-server/src/playbook.ts) to add your own.

## Tool Reference (110 tools)

**State & view**

| Tool | Description |
|---|---|
| `cs2_ping` | Bridge liveness, mod version, game mode (responds even while loading) |
| `cs2_game_state` | Mode, city name, pause/speed, in-game date & time |
| `cs2_city_overview` | Population, happiness, health, money, XP, date |
| `cs2_screenshot` | Current view as PNG (end-of-frame capture, default 1280px wide) |
| `cs2_get_camera` / `cs2_set_camera` | Camera read/write (pivot/angles/zoom) — combined with screenshots, the AI's own eyes |

**City data**

| Tool | Description |
|---|---|
| `cs2_demand` | RCI demand + demand factors (internal 0-255 scale; refreshes only while simulating) |
| `cs2_budget` | Budget breakdown: 14 income / 15 expense sources |
| `cs2_city_services` | Electricity, water & sewage, garbage status |
| `cs2_labor` | Employment, unemployment, jobs by education level, age structure |
| `cs2_statistics` | Time series for 60+ statistics (32 samples per in-game day) |
| `cs2_terrain` | Whole-map heightmap + water depth grid |
| `cs2_gridmap` | Native cell-map layers: land value, ground/air/noise pollution, ground water |
| `cs2_zoning` | Zoning summary (occupied/empty per zone type) |
| `cs2_notifications` | All in-world warning icons (no power/water, abandoned...) with target entities |
| `cs2_traffic` | City-wide traffic flow, worst roads (flow %, volume, four daily periods) and traffic bottlenecks, with the game's own numbers |
| `cs2_vehicles` | Census of driving vehicles by type and destination, what stopped vehicles wait for, the queue heads holding traffic up and any gridlock loops |
| `cs2_road_graph` | Road segments of an area with their junctions, direction, flow and traffic lights (optionally every network, incl. station tracks) |
| `cs2_production` | Economy > Production tab per resource: production, consumption (company inputs, households, commerce/industry/offices, upkeep), surplus or deficit, import/export, storage and capacity |
| `cs2_resources` | Natural resource grid (fertility, ore, oil, fish from the game's cell map; forest from tree wood) with totals and the richest clusters |
| `cs2_inspect` | Single-entity detail (residents/employees/status flags) |

**Construction**

| Tool | Description |
|---|---|
| `cs2_find_prefabs` | Search building/road/network/tree prefabs by name |
| `cs2_place_building` | Place buildings/trees (terrain-sampled height, rotation, native validation) |
| `cs2_build_road` | Any network segment: straight / curved via `cx,cz` / elevated via `e1,e2` (bridges, ramps) |
| `cs2_upgrade_road` | Road upgrades: grass/trees/wide sidewalk/sound barrier/parking/lighting/median |
| `cs2_set_junction_control` | Set a junction to traffic lights, no lights, an all-way stop or the game default (the intersection tools' node upgrades) |
| `cs2_replace_road` | Change the road type of existing segments in place (the road tool's Replace mode): widen a highway, make a street one-way |
| `cs2_replace_net` | Upgrade road or track segments in place to another prefab of the same family (e.g. Twoway Train Track to Double Train Track, subway tracks); per-segment validation, dryRun, max 30 |
| `cs2_connect_road` | Build a road or track whose ends snap to existing junctions or split existing segments (like the road tool's snapping), optionally raised or lowered |
| `cs2_build_grid` / `cs2_grid_status` / `cs2_cancel_grid` | Build a whole street grid (major/medium/minor lines, exclusion circles, skip existing roads, water bridging, optional zoning that spares occupied cells) as one background job; poll its progress, cancel it. `dryRun` previews the plan |
| `cs2_tool_status` | Active build tool, pending stages and watchdog recovery counts |
| `cs2_prefab_info` | Footprint, size, placement rules and cost of a building, or width and layers of a network |
| `cs2_place_shoreline` | Place a harbor, pump or other shoreline building on the water's edge, snapped like the game's placement tool |
| `cs2_place_roadside` | Place a station, depot or service building flush against a road segment, facing it |
| `cs2_specialized_area` | List specialized-industry placeholders and existing extractor areas, or place an agriculture/forestry/ore/oil/fish placeholder building against a road (with the extractor building the game picks for it, plus its extractor area), and draw or redraw its extractor area as a polygon like the game's area tool (shape, overlap and distance from the building checked by the game) |
| `cs2_buildings_near` | Buildings around a point with kind, footprint and facing, to find free spots or what to clear |
| `cs2_zone_area` / `cs2_list_zones` | Paint rectangular zoning (`None` to clear) and list zone types |
| `cs2_demolish` | Demolish buildings/segments/trees/districts (bulldozer pipeline) |
| `cs2_list_buildings` / `cs2_list_roads` / `cs2_list_objects` | Entity listings (ids, coordinates) |

`cs2_zone_area` accepts either all four rectangle coordinates (`x1`, `z1`, `x2`, `z2`),
or a center (`x`, `z`) and `radius` (square half-size, default 32 m). The center mode
selects a square, not a circle. Existing zoning is replaced by default; use
`overwrite=false` to paint only unzoned cells. `zone="None"` always clears existing zoning.

Grid zoning uses the game's temporary-block/apply flow and preserves occupied and
excluded cells. Status reports `cellsSubmitted` as the number of requested cell edits,
not a confirmed growth count. Grid jobs fail when a different city is loaded. A road
operation whose result is unknown is not retried automatically; inspect it before retrying.
`cs2_connect_road dryRun=true` previews snapping without building.

Regression checks: `cd mcp-server && npm test`; from the repository root,
`pwsh -File tests/bridge-regressions.ps1` checks grid planning without starting the game.

**Finance & policy**

| Tool | Description |
|---|---|
| `cs2_get_taxes` / `cs2_set_tax` | Tax rates for the four zone classes (clamped to game limits) |
| `cs2_resource_tax` | Read or set the industrial tax rate of one produced resource (e.g. Minerals), or list them all |
| `cs2_policies` / `cs2_set_policy` | City policies (with localized names) |
| `cs2_service_budgets` / `cs2_set_service_budget` | Per-service budget sliders 50-150% |
| `cs2_get_fees` / `cs2_set_fee` | Service fees (electricity/water/healthcare/education...) |
| `cs2_get_loan` / `cs2_set_loan` | Borrow / repay loans |
| `cs2_list_districts` / `cs2_create_district` | List districts / draw a district polygon |
| `cs2_district_detail` / `cs2_reshape_district` | A district's polygon nodes, area, name and policies / redraw its polygon through the game's area tool (validated) |
| `cs2_rename_district` / `cs2_delete_district` | Rename a district / delete it through the bulldoze pipeline |
| `cs2_district_policies` / `cs2_set_district_policy` | District policies |
| `cs2_tiles_info` | Owned map tiles / upkeep info |
| `cs2_list_map_tiles` / `cs2_buy_map_tiles` | List tiles (ownership, natural features, permits left) / buy tiles through the game's own purchase logic (price, permits and funds checked by the game) |

**Public transport**

| Tool | Description |
|---|---|
| `cs2_list_transit_stops` | Stops with type, name, position, owning station, attached road and the lines serving them; `airplane` lists airport gates (passenger or cargo) and the map's air outside connections |
| `cs2_place_transit_stop` | Place a roadside bus/tram stop via the object tool pipeline (attached, snapped and validated by the game) |
| `cs2_create_transit_line` | Line through ordered stops (ids, station buildings or points snapped to stops) via the route tool pipeline; waits for the game's pathfinding and refuses unreachable segments |
| `cs2_create_route` | Passenger airplane line, or cargo route for airplanes, trains or ships, through airport gates or cargo stands, cargo terminals, harbours and outside connections, like the game's air line and cargo route tools |
| `cs2_list_transit_lines` | Lines with the transportation panel's numbers (stops, vehicles, passengers on board, usage, length, schedule) and optional per-stop waiting passengers |
| `cs2_delete_transit_line` | Delete a line exactly like the game's own delete button |
| `cs2_line_policies` / `cs2_set_line_policy` | A line's policies (ticket price, vehicle count...) and setting them like the line panel does |
| `cs2_line_vehicles` / `cs2_set_line_vehicles` | Vehicle models a line can use, with capacity, and choosing the model new vehicles use, like the line panel's vehicle selection |

**Buildings & services**

| Tool | Description |
|---|---|
| `cs2_building_detail` | Everything the building info panel shows: every live component and buffer (storage, efficiency factors, patients, students, sheltered people, park maintenance, upkeep, workers), capacities and pollution of the building type, installed upgrades, service districts and available actions |
| `cs2_building_action` | Put a service building out of service and back (saves upkeep), or empty a landfill so its garbage goes to other facilities, like the panel's buttons |
| `cs2_building_upgrades` / `cs2_install_upgrade` | List a building's upgrades (cost, locked, installed) / install one through the game's upgrade placement; side-placed upgrades try every side of the lot until one fits |
| `cs2_move_building` | Relocate a service building with its upgrades and staff, like the Move button |
| `cs2_service_districts` | Restrict a police station, clinic, school or depot to chosen districts |

**Progression & insight**

| Tool | Description |
|---|---|
| `cs2_milestones` | XP, XP to the next milestone, every milestone's rewards (money, development points, map tiles, loan limit) and unlocks |
| `cs2_devtree` / `cs2_devtree_purchase` | Development tree with points, costs, requirements and what each node unlocks / buy a node through the game's purchase logic |
| `cs2_happiness` | City-wide happiness factors from the game's happiness panel, worst first |
| `cs2_chirper` | Recent Chirper posts with text, and all posts counted by topic: what residents complain about |
| `cs2_climate` | Season, temperature, rain and snow, and the wind direction that carries air pollution |
| `cs2_tourism` | Attractiveness, tourists, hotels and free rooms |
| `cs2_disasters` | Active events (tornados with position and radius, fires...), buildings in danger, shelters with occupancy |
| `cs2_life_path` | Followed citizens with their latest life events; follow and unfollow citizens |
| `cs2_achievements` | Achievement progress (the game does not unlock achievements while mods are active) |
| `cs2_playbook` | Lessons learned for playing well through these tools, by topic |

**Terrain**

| Tool | Description |
|---|---|
| `cs2_terraform` | Level, raise, lower or soften terrain along a stroke with the game's terrain brush (size, strength, target height, duration) |
| `cs2_companies` | Every company with the company panel numbers (income, profit, worth, costs, customers), workers vs. workplaces, inputs/output and a loss summary per product |
| `cs2_trade` | Top imports and exports per resource, and the freight moving through each outside connection (road, rail, harbor, airport) |
| `cs2_road_usage` | Who drives over a road segment: vehicles on it now or with it ahead, by direction, kind, origin and destination (districts, buildings, map cells) |
| `cs2_journal` | The event journal with each event's data and its effect on city values |
| `cs2_advance_time` | Jump the clock forward (e.g. skip the night to measure the rush hour) |
| `cs2_weather` | Read or override temperature, precipitation, cloudiness, fog and aurora |
| `cs2_water_sources` | List, add, change or remove water sources (spring, lake level, river, sea) like the editor water tool |
| `cs2_paint_surface` | Paint surface areas (paving, grass, gravel...) over a polygon |
| `cs2_plant_trees` | Plant a mix of trees over a circle or polygon (noise buffers, forests, park edges) |

**Time & meta**

| Tool | Description |
|---|---|
| `cs2_set_simulation` | Pause / set speed (0-8) |
| `cs2_run_simulation` | Timed run: simulate N in-game hours, then auto-pause (closes blocking milestone popups by default) |
| `cs2_wait_simulation` | Wait for a running timed run to finish, reporting progress |
| `cs2_popups` | Blocking popup status: pending milestone/signature dialogs, forced-pause reason |
| `cs2_dismiss_popups` | Close open milestone/signature popups (releases the forced pause) |
| `cs2_set_popups` | Turn the game's blocking popups off, or let the mod auto-close them |
| `cs2_save_game` | Trigger a save (recommended before large AI operations) |

## Troubleshooting

- **`cs2_ping` unreachable**: the mod is not loaded. Check `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Logs\CS2MCP.log` (should contain `bridge listening on ...`); if the file is missing, check `Player.log` in the same folder.
- **409 no city loaded**: still in the main menu — load a save first.
- **Simulation stays paused / `cs2_run_simulation` does nothing**: a milestone or signature-building popup is open; while it is, the game forces speed 0 every frame. `cs2_game_state` reports `forcedPause: "popup"`; close it with `cs2_dismiss_popups`, or disable it with `cs2_set_popups blocking=false`.
- **Lock states look wrong**: unpause briefly once after loading (lock-related endpoints return a `stalenessWarning` until the simulation has ticked).
- **Port conflict**: set `CS2MCP_PORT` for the game process and update `CS2_BRIDGE_URL` in `.env` to match.

## Known Limitations / Roadmap

- Terraforming uses the height brushes (level, raise, lower, soften); the slope and resource brushes are not exposed
- Depot vehicle counts are not a game setting; per-line vehicle counts are (`cs2_set_line_policy`)
- Achievements do not unlock while mods are active (game rule)
- Transit: stops can be placed for bus/tram (roadside); train/metro stops are station buildings (place with `cs2_place_building`) that must be connected by tracks. Lines only get vehicles when a depot of the same type exists and the simulation runs
- Ramps can only connect at segment endpoints (nodes); mid-segment smooth merges are not supported yet
- Screenshots capture the game's current rendering: with a road-tool panel open the game renders roads in white outline mode

## Disclaimer & Credits

- This is an unofficial community mod, not affiliated with Colossal Order or Paradox Interactive.
- `CS2MCP.Bridge/CreateDefinitions.cs` is ported from [LineTool-CS2](https://github.com/algernon-A/LineTool-CS2) (Apache-2.0, © algernon) and contains portions derived from decompiled game code, subject to the Paradox Interactive User Agreement.
- Thanks to the CS2 modding community — the public code of LineTool, InfoLoom, Traffic, unity-mcp and others made this project possible.

## License

[Apache-2.0](LICENSE)
