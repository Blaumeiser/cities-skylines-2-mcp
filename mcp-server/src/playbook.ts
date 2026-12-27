/**
 * Lessons learned from playing Cities: Skylines II through this MCP server.
 * SERVER_INSTRUCTIONS is sent to every client at connect time (short);
 * PLAYBOOK holds the full guide, served by the cs2_playbook tool by topic.
 */

export const SERVER_INSTRUCTIONS = [
  "Cities: Skylines II through the CS2MCP bridge mod. Before building or mayoring, call cs2_playbook (topic 'all' once per session) for the lessons learned: most mistakes are expensive or hard to undo.",
  "Core rules:",
  "- Traffic is king: plan the road hierarchy (highway, interchanges, arterials, local streets) and RESERVE land for it before zoning; fixing traffic later means demolishing what grew in the way. Read cs2_playbook topic 'planning' before laying out a city or a new district.",
  "- Moving citizens is the job, not moving cars: use every transport mode the city has (bus, tram, train, metro, taxi, ferry, plane, walking and bike paths) and plan stations and track corridors together with the roads. Give buses their own lanes on busy streets, and build bike lanes, bike paths and pedestrian streets (the user asked for it). Read cs2_playbook topic 'transport'.",
  "- Make the map interesting, not a uniform grid: use the content packs and themes (CCP_, RS_, EU_/NA_ prefabs), curved roads (cx/cz), rotated buildings and terraforming (level slopes for big lots, shape hills and waterfronts). Read cs2_playbook topic 'design'.",
  "- Save before big changes (cs2_save_game) and between in-game days.",
  "- Send build/demolish/zone calls ONE AT A TIME: parallel calls get 'another build operation is in progress', or worse, all succeed (duplicate buildings).",
  "- Dry-run first: cs2_build_grid dryRun, cs2_connect_road dryRun, cs2_place_roadside dryRun. Check cs2_road_graph allNets for railways and highways before drawing roads; power lines do not show there, so look with cs2_screenshot.",
  "- cs2_build_grid's own zoning fails; always zone afterwards with cs2_zone_area (overwrite=false to keep existing zones).",
  "- Read cs2_demand factors and cs2_zoning (empty vs occupied cells) before zoning: build what is actually short.",
  "- Connect every power plant to the high-voltage network ('High-voltage Line' with cs2_connect_road from its 'Powerline Not Connected' notification to the nearest HV line): the user asked for it, and it enables export and import. See cs2_playbook topic 'utilities'.",
  "- Keep industry >=800 m from homes and downwind; keep electricity and water budgets at 100% and ~20% spare capacity.",
  "- Many buildings (incinerator, hospital, telecom, large roads, trains) unlock through the development tree (cs2_devtree), not milestones alone.",
  "- Review building upgrades regularly (after milestones and devtree purchases, and when a service runs short): scan all service buildings with cs2_building_upgrades and install the cheap capacity (extra pumps, school wings, clinic extensions, depot garages, recycling units) before placing new buildings. See cs2_playbook topic 'services'.",
  "- Large map dumps (cs2_gridmap, cs2_terrain, cs2_list_buildings) exceed the reply size: save to a file and parse with a script.",
  "Game mechanics (from the game's simulation code; details in cs2_playbook topic 'mechanics'):",
  "- Every tax is measured against 10%: above it demand and happiness fall, below it they rise.",
  "- Housing demand grows with free jobs and school places and falls with empty homes; offices need educated workers.",
  "- Crime per building is multiplied by 5/(5+police coverage): spread small police stations over every district. Unhappy citizens commit crimes, so happiness lowers crime too.",
  "- Service coverage spreads along roads, not in a straight line; place service buildings centrally on well-connected roads.",
  "- When output drops, check efficiency with cs2_building_detail before building more: uncollected garbage halves a building's output (full landfills caused a city-wide blackout).",
  "- XP comes from new population records, daily happiness and once per placed building.",
].join("\n");

export const PLAYBOOK: Record<string, string> = {
  workflow: `WORKFLOW
- Diagnose with the game's own signals: cs2_happiness (worst happiness factors), cs2_chirper (what residents complain about, by topic), cs2_milestones (XP to the next milestone), cs2_disasters (tornados, shelters).
- Loop: inspect (cs2_city_overview, cs2_demand, cs2_notifications, cs2_city_services, cs2_budget) -> act -> run time (cs2_run_simulation hours=24 speed=8, then cs2_wait_simulation repeatedly, max 55 s each) -> inspect again.
- One in-game day at speed 8 takes ~20-25 real minutes; effective speed is ~2-2.5x. Do read-only checks while waiting.
- A user interrupt can drop the game to speed 1; restart the run. If the user picked a speed themselves, keep it.
- Save (cs2_save_game) before risky work and at the end of each day; never save while a cs2_build_grid job runs.
- Milestone popups pause the game; cs2_run_simulation dismisses them by default. Milestones grant money, map-tile permits and development points.
- Issue build, demolish, zone and junction calls strictly one after another.`,

  demand: `DEMAND AND ZONING
- cs2_demand: buildingDemand 0-100 per zone type; the factors say WHY. "Taxes" strongly negative (e.g. -80) => lower that tax by 1-2 points. "EmptyBuildings" positive => no vacant buildings left, zone more. "UneducatedWorkforce" negative for industry => more housing (low/medium density).
- High office companyDemand with buildingDemand 0 means offices are limited by something else; check cs2_zoning first: often thousands of office cells sit empty already.
- cs2_zoning (whole city or radius) shows zoned vs occupied vs empty cells per zone type, and zonableCells vs zonedCells shows unzoned roadside land you already own. Zoning is free: use cs2_zone_area overwrite=false on unzoned roadside cells before buying tiles or building roads.
- High density fills very fast once unlocked (thousands of residents in a day) and then shows many empty flats; low density demand stays high much longer.
- Dezone (zone='None') before placing a service building in a built-up area, otherwise houses regrow on the lot within seconds.
- Do not zone homes next to landfills, coal plants or industry; dezone a square around them if a big zone_area rectangle covered them.`,

  planning: `TRAFFIC PLANNING (do this first: traffic decides how big the city can grow)
- Lay out the hierarchy before zoning anything: highway -> interchange -> arterial (Large/Medium Road) -> collector -> local Small Roads. Houses and shops only on collectors and local streets, never on the highway feeder.
- Never let the whole city enter through one road. Bergfelden fed every inbound car into one 4-lane highway spine with three at-grade exits and a roundabout at its end: at 30k residents the motorway backed up 2.5 km at 4-6% flow, and removing traffic lights changed nothing.
- Targets: 2 highway entrances by ~10k residents, 3+ by ~30k, and every district connected by at least two roads (a district hanging on one bridge or one junction jams as it fills).
- RESERVE corridors early and keep them unzoned: 60-80 m strips along future arterials (so they can be widened to Large Road later; widening next to grown buildings fails with OverlapExisting) and free land at every future highway junction. Interchange stamps are big: Trumpet 520x480 m, Teardrop 240x640 m, Single-Point 480x800 m, Cloverleaf 880x880 m, Stack 1600x1600 m.
- Build trunk roads at their final size from the start (Large Road for arterials) instead of upgrading later.
- No at-grade junctions on highways: use interchanges (development tree: Highways 2 + Intersections 4 points, worth buying as soon as a highway runs through the city).
- Plan river crossings and bridges with the road plan: in Bergfelden a river 140-200 m from the motorway left no room for any interchange towards the districts across it.
- Give industry its own highway access (bypass) so trucks stay out of residential streets.
- Measure before and after every change: cs2_traffic (flow per road, bottlenecks) and cs2_vehicles (queueHeads = where the queue actually starts, destinations = where the cars want to go).
INTERCHANGE STAMPS
- cs2_find_prefabs category=stamp lists them (size, cost, upkeep); cs2_place_building places one. The game builds its pieces as ordinary roads; join their open ends to the network with cs2_connect_road (find the ends with cs2_road_graph: nodes used by only one segment).
- Test-place a stamp once on empty land to learn its layout, then plan. Trumpet ("Intersection 10 Trumpet") at rotation 90, centre C: through-highway along x with westbound lanes at z=C-12 and eastbound at z=C-36, open ends at x=C+-208; the branch leaves towards -z with its ends 244 m from the centre. Rotating by 180 puts the branch on the other side. Rotation 270 (verified): eastbound through lanes at z=C+12, westbound at z=C+36 (matches a motorway whose eastbound carriageway is the southern one), branch ends at (C+6, C+244) outbound and (C-14, C+244) inbound, but the loop reaches 79 m to the OTHER side (z=C-79): keep that inside the city limits too (ExceedsCityLimits). Bergfelden 2028: demolished 4 motorway segments per direction (x -1330..-701), placed the stamp at (-1000,-1473), rejoined each direction with one 'Highway Oneway - 2 lanes' link per end (draw them in the direction of travel), then joined the branch: Large Road stub to a free end 50 m north of the branch ends, outbound ramp straight into it, inbound ramp curved out to the side (cx/cz ~25 m sideways) because two ramps leaving one node only ~23 degrees apart fail with InvalidShape. Some rotations fail with TightCurve on the same spot: try another rotation.
- Placing an interchange onto an existing highway means demolishing that highway section first (else OverlapExisting), then reconnecting both ends: save before.`,

  transport: `PUBLIC TRANSPORT (moving citizens, not cars)
- Every trip on a bus, tram, train or metro is a car less on the road. Plan a network of several modes from the start instead of adding bus lines once the roads jam: in Bergfelden four bus lines (usage 0.4-14%) were all the city had at 33k residents, and the motorway into town stood at 4-5% flow.
- Modes and where they fit: bus = cheap feeder through every district; tram = high capacity along the main streets, laid onto existing Medium/Large Roads; metro = fast trunk under the dense core, no road space; train = links to the rail outside connections and between distant districts; taxi = gaps; ferry/plane = outside connections (tourists and commuters); walking and bike paths = short trips (citizens complain in Chirper when bike paths are missing).
- Unlock order in the development tree (Transportation): Trains (1) -> Trams (2) -> Metro (4); Harbor (2) and Airport (4) separately. Buy Trains and Trams early: they are cheap and unlock the high-capacity modes.
- Check what the map offers before planning rail: cs2_list_transit_stops type=train (or airplane) lists the outside connections. A map can have rail connections at its edges with no track at all in between (Bergfelden: north and east edge, 6-7 km from the city), so a train line means building the track and buying the land tiles along it. Reserve that corridor before the city grows into it.
- Run lines where people actually go: from dense housing to jobs, shops and the city centre, with stops every 300-500 m and transfer points between modes. Check usage with cs2_list_transit_lines (includeStops=true shows waiting passengers); a line with a few percent usage is badly routed, not short of vehicles.
- Each mode needs a depot of its type (bus depot, tram depot, train/metro yard) or the line gets no vehicles.
- Trams: cs2_upgrade_road upgrades='tram' adds a track to an existing Medium Road segment ('Track Not Connected' shows at the open ends until the next segments get tracks); tram stops go on with cs2_place_transit_stop type=tram. Or draw 'Double Tram Track' with cs2_build_road for a separate track. Small Roads take a track too. The track turns at ordinary junctions, so a loop of Medium Roads with the upgrade on every segment works as a tram ring. Run a loop line clockwise with the stops on the inside (the right-hand side in the direction of travel); cs2_create_transit_line reports a missing path between two stops instead of creating a broken line. Trams cannot turn back at the end of a track (PathfindFailed between the last stop out and the first stop back): end every branch in a turning loop, e.g. tracks on the three other sides of the last block, and serve the terminus with one stop before the loop. A branch line can also return by running once round an existing ring.
- Depots are big (tram depot 152x136 m) and the hardest part of a new mode: plan their lot with the line. Where cs2_place_roadside fails with OverlapExisting, the usual causes are: the road segment is shorter than the building's front (cs2_connect_road splits long roads into ~110-200 m pieces; build a single straight segment longer than the lot); the lot is on a slope (the lot is leveled to road height and its internal tracks collide; level it first with cs2_terraform mode=level at road height); or a high-voltage power line crosses the lot (power lines do not show in cs2_road_graph: look with cs2_set_camera + cs2_screenshot). A building placed freely with cs2_place_building away from a road gets 'No Road Access' and cannot be moved onto the road afterwards.
- Metro: after buying the Metro node only the yard unlocks. Stations stay locked until a metro yard AND a piece of 'Double Subway Track' exist ('Twoway Subway Track' does not count); cs2_prefab_info lists such requirements with their progress whenever a prefab stays locked after its dev-tree node. Order that works: yard (SubwayYard02 32x184 m, roadside), a short Double Subway Track from one of its track ends (find them with cs2_road_graph allNets query 'Subway'), then stations. Yard tracks run straight out of the back of the lot (away from the road): continue them in that direction and turn in a wide curve (the turn needs room, so own the land behind the yard); a track that leaves a yard track end at a right angle gives 'No Train Access' and trains never leave. Create the line only after the yard is joined to it: a line created while the yard was cut off kept 'No Vehicles' even after the fix, and deleting and recreating it brought the trains within an in-game hour.
- Metro stations: RS_SubwayStation01 has only a 16 m front and costs 50k, so it fits on any road. Its own platform track is a 200 m straight 20 m below the road, parallel to the road at about 16-20 m from it, ending 100 m either side of the station: place the station first, read the platform ends with cs2_road_graph, then draw the tunnel to them. Each station has one platform per direction; cs2_create_transit_line takes the station building ids and picks the platforms. Metro trains turn back at the last station, so a line can end there (unlike trams).
- Metro tunnels: cs2_connect_road prefab 'Double Subway Track' with snapped ends at platform nodes and e1/e2 (meters below the ground; -50..+50) for free points. A track may climb 20%. Plan the route so it enters each platform along its direction: put the curve's control point cx/cz on the extension of the platform line. 'InWater' means the tunnel passes through a river or stream: read cs2_terrain (heights and waterDepths) and add a free node under the water with e relative to the riverbed (about -18 m gave 550 m under a 567 m bed), keeping the grade under 20%.
- Transit stops and stations raise land value (topic 'mechanics'), so transit also pays back through higher rents and building levels.
- BUS LANES, BIKE LANES, BIKE PATHS AND PEDESTRIAN STREETS (the user asked for all of them; use them in every city):
  - Bus lanes: cs2_upgrade_road upgrades='Double Public Transport Lane' (or 'Oneway Public Transport Lane' on one-way roads) on the Medium/Large Roads a bus line runs along. Buses and taxis then pass the car queues, which makes a bus line attractive exactly where the traffic is worst. Put them on the jammed arterials first (cs2_traffic), and route the bus lines over them. Better than adding lanes under a line nobody rides: build a new line where commuters actually go, with the lanes from day one (Bergfelden: Linie 5 from the Tram 2 terminus up the x=-1851 artery to the new western industry, bus lanes on all its Medium Road segments; the red lanes show in the game). Bus stops go on the right-hand side of the direction of travel (northbound = east side, x+7; westbound = north side, z+7); 'BlocksConnection' means a driveway or junction is in the way, so move the stop 50-100 m along the road. The lane upgrade re-adds traffic lights at the segment ends, so clear them afterwards.
  - Bike lanes: cs2_upgrade_road upgrades='Bikelane - BothSides' (or 'Bikelane' with side=left/right) on streets between housing and shops, schools and stations. They need the AdvancedRoadServices dev-tree node. Citizens complain in Chirper when bike infrastructure is missing.
  - Existing upgrades on a segment (tram tracks, trees) are kept when another one is added; replace_road and track upgrades re-add traffic lights, so check the junctions afterwards.
  - Bike paths: 'TwoWayBikePath', 'PedestrianPathWithBikeLanes' (both pathways, 3 and 8 m wide) with cs2_connect_road: shortcuts the cars do not have, e.g. across a park, along a river, over a bridge between two districts, or as a direct line from a housing area to a metro/tram station. A path must meet a road at close to a right angle (put cx/cz straight out from the road), or the game rejects it with InvalidShape; build long curved paths in pieces of ~250 m through a free middle point (Bergfelden: a 560 m riverside path between the old city and the east district, ~85k).
  - Pedestrian streets: 'Pedestrian Street' (16 m) and 'Pedestrian Street Small' (8 m) are roads that take zoning; only service and delivery vehicles drive on them. Use them for a car-free centre around shops and a tram or metro stop: cs2_replace_road on a few short local streets of a shopping block (never on a through road, and keep a normal road on at least one side of every block so deliveries reach it). Pedestrian plazas next to transit stops turn walkers into passengers.
  - Plan them with the district: an arterial with bus lanes, local streets with bike lanes, a pedestrian core around the station, bike paths through the parks.`,

  design: `MAKING THE MAP INTERESTING (the user wants variety, not a grid of identical blocks)
- Use the content packs and themes the game offers. Building prefab names carry their origin: EU_ and NA_ = the European and North American themes, CCP<n>_ = creator content packs, RS_ = region-pack variants of service buildings (RS_Hospital01, RS_College01, RS_CityHall01, ...). Search with cs2_find_prefabs (query 'CCP', 'RS_', 'EU_', 'NA_') and prefer a pack variant where one exists, mixing packs between districts so each part of the city has its own look.
- Curves: roads do not have to be straight. cs2_build_road and cs2_connect_road take a control point cx/cz for a curved segment: use curves for collector roads, along rivers and slopes and around hills, and keep the grid for dense cores. Curves following the terrain also need less terraforming.
- Rotation: cs2_place_building takes rotation in degrees. Turn parks, plazas, landmarks and service buildings to face a square, a river or a view instead of always 0/90/180; cs2_place_roadside derives rotation from the road, so a curved road gives rotated buildings for free. cs2_move_building can turn a building afterwards (rotation=...).
- Terraforming (cs2_terraform: level, raise, lower, soften): level a lot before placing large buildings on slopes (stations, depots, landfills, industry) instead of giving up on the site; soften cliffs at road edges; raise embankments for highways and bridges; shape hills, terraces and lakesides for parks and landmarks. Brush size up to 1000 m, more frames = stronger. Save first: terraforming cannot be undone through the mod. Send strokes one at a time; a call can time out while its stroke still runs.
- Give districts their own character: a dense grid centre, curved suburbs, waterfront parks, an industrial belt, landmarks on hills. Check the result with cs2_set_camera + cs2_screenshot.`,

  roads: `ROADS AND TRAFFIC
- See topic 'planning' first. Plan two or more entrances from the highway early: a single entrance into a small roundabout jams at ~10k population. A Medium Road can join an existing highway node even while highway prefabs are locked.
- Junctions on trunk roads get traffic lights that kill throughput: cs2_set_junction_control mode=nolights. cs2_replace_road (e.g. Small -> Medium) RE-ADDS lights at its junctions: remove them again afterwards.
- One-way side streets leading away from an arterial (Medium Road Oneway, drawn start->end away from it) turn a blocked crossing into an exit.
- cs2_build_road and cs2_connect_road cross highways and RAILWAYS at grade, creating junctions/level crossings; a level-crossing stub then cannot be demolished through the mod. Check cs2_road_graph allNets=true (query=Track / Highway) along the path first, and dry-run connect_road to see where it splits.
- cs2_build_grid: dry-run first; it skips water crossings (water=bridge to bridge them), skipExisting avoids duplicates. Include the coordinate of the road you want to join in xs/zs, otherwise the new grid is not connected. SteepSlope/InvalidShape failures of single pieces are harmless.
- SteepSlope failures: flatten the spot first with cs2_terraform mode=level (save before; it cannot be undone through the mod).
- Bridges by hand: chain cs2_connect_road pieces with free-end elevation (ramp e2=8-10, span e2=8, ramp down e2=0).
- cs2_replace_road fails at the city edge (ExceedsCityLimits / OverlapExisting).
- Large Road unlocks through the development tree (Roads), not by population.`,

  utilities: `POWER, WATER, SEWAGE
- Roads carry water, sewage and low-voltage power: never lay pipes along roads (dangling pipes warn "Pipeline Not Connected").
- Keep the electricity and water service budgets at 100%: below ~90% causes blackouts and dry taps once demand grows. Keep ~20% spare capacity; winter raises power use and lowers wind and groundwater output.
- Free-placed buildings (cs2_place_building) may NOT connect to the grid: two wind turbines placed off-road showed "Powerline Not Connected" and produced nothing. Prefer cs2_place_roadside, then confirm production rose in cs2_city_services.
- WindTurbine01 (~25k, ~16k power) needs ~120 m spacing for the blades; slopes and water block it.
- SmallCoalPowerPlant01 (~100k) feeds the road grid directly, but CONNECT EVERY POWER PLANT TO THE HIGH-VOLTAGE NETWORK (the user asked for it): its "Powerline Not Connected" notification marks the plant's HV connector. Draw a 'High-voltage Line' with cs2_connect_road from the notification position (snap ~15; it snaps to the building's connector node) to the nearest HV line or pylon (cs2_road_graph allNets query 'High-voltage' lists them); build long lines in pieces of ~150-200 m like the map's own. Linked to the map's outside HV line, surplus power is exported for money and the city can import in a shortage. Do it right after placing a plant, and check cs2_notifications for leftover 'Powerline Not Connected' warnings. Routing rules learned in Bergfelden (7 plants connected, export 193k -> 540k): HV lines may span roads but NOT buildings (OverlapExisting), and every pylon needs free ground (no road within ~10 m, outside building lots); cs2_connect_road adds a pylon in the middle of spans longer than ~150 m, so draw spans of <=130 m between pylon spots you checked. Pylons must be on owned land (ExceedsCityLimits: the map's HV line often runs just outside the city, so buy that tile). In a built-up industrial area plan the route with a script: candidate pylon spots on a 20-30 m grid (cs2_road_graph + cs2_buildings_near lots), spans that pass no lot, shortest path to any HV node (cs2_road_graph allNets query 'High-voltage', which also lists your own new lines). A plant can also join another plant's connected line.
- River WaterPumpingStation01 sits at water level below bank roads and often gets no road access. Use GroundwaterPumpingStation01 (~40k) on a groundwater pocket: find one with cs2_gridmap layer=groundWater (save to file, look for cells near 10000).
- Sewage outlets dump into rivers; plan a wastewater treatment plant (development tree) before sewage use nears capacity.`,

  pollution: `POLLUTION AND PLACEMENT
- Check cs2_climate for the wind direction before zoning industry: air pollution drifts the way the wind blows.
- Wind carries air pollution far: a manufacturing zone 300 m from homes cut happiness from ~60% to ~35% and population from ~10k to ~8.7k. Keep industry, coal plants and landfills >=800 m from homes and never upwind; check cs2_gridmap airPollution to learn the wind direction (homes complain above ~10k).
- Fixing it means rezoning industry (e.g. to offices); factories take several in-game days to close and the air to clear.
- Offices do not pollute: good buffer between industry and homes.`,

  services: `SERVICES AND GARBAGE
- Garbage: Landfill01 (~70k, 136x120 m lot) has no capacity upgrade and a ~9k city fills one in about 2 in-game days. Build several early; the incineration plant (~1M) and recycling come from the development tree.
- Building upgrades (garage, clinic wing, settling tank, hazardous waste point...): cs2_building_upgrades lists them with cost, cs2_install_upgrade installs one.
- REVIEW UPGRADES REGULARLY (the user asked for it): after every milestone or development-tree purchase, and whenever a service runs short, scan every service building for upgrades that are unlocked and not installed (a script over cs2_list_buildings + cs2_building_upgrades; in Bergfelden 36 of 188 buildings had some). An upgrade adds capacity for a fraction of a new building and needs no new lot: Extra Pump (20k) on each groundwater pump, school Extension Wing (~23k), clinic extension (~25k), fire/police Garage Extension (10-18k), depot garages (more trams/buses per depot), metro yard Extra Rails (more trains), Waste Recycling Unit on landfills (slows filling), Chemical Purification on sewage outlets (12k, cleaner river). A full depot shows as a line stuck at a few vehicles while the depot's TransportDepot.AvailableVehicles is 0 (cs2_building_detail): add the garage or a second depot. Upgrades that sit beside the lot (playgrounds, extra garages, yard rails) need a side: cs2_install_upgrade side=auto tries all four.
- A full landfill can be emptied (cs2_building_action action=empty) once an incinerator or recycling center can take the garbage; that beats building more landfills.
- Spare service buildings (e.g. an extra coal plant while power is in surplus) can be switched off with cs2_building_action action=disable to save upkeep; switch them back on before demand rises.
- cs2_building_detail shows why a service underperforms: storage fill, efficiency factors (budget, staff, power, water), patients/students vs capacity.
- cs2_service_districts limits a police station, clinic or school to its districts, so each part of town gets its own.
- When landfills are nearly full, trucks stop collecting and every building's garbage piles up; that drops service buildings to 50% efficiency (a blackout with plenty of plants on paper). The incinerator fixed it in one in-game hour and adds ~80k power.
- Police: PoliceStation02 (40x40 m, ~100k) fits between houses where PoliceStation01 (96x56 m) does not. Find free roadside lots by comparing cs2_road_graph segments with cs2_buildings_near lots in a script; the game rejects lots that overlap houses.
- Expensive services: TelecomTower01 ~125k, Hospital01 ~1.88M, IncinerationPlant01 ~1M, PostOffice02 ~75k (small, fits between houses), FireHouse01 ~120k.
- Disasters (tornado/storm) leave "Abandoned Collapsed" and "Weather Destroyed" buildings; demolish them (cs2_notifications gives the targets) so the lots regrow.
- Parks short on maintenance stay that way until a park maintenance depot exists (development tree), not by raising the budget.`,

  money: `MONEY, TAXES, LAND
- cs2_budget gives monthly rates; the treasury moves by roughly the monthly balance per in-game day. A milestone can add a large lump sum.
- Taxes 10-12% are a safe range; drop the one whose demand factor "Taxes" is strongly negative.
- Loans (cs2_set_loan) are a fine buffer for a big purchase; interest rises with the amount. Repay with cs2_set_loan amount=0 once cash allows (applied when the simulation ticks).
- Map tiles: cs2_list_map_tiles shows BuildableLand/Water/Forest; tiles that are mostly forest or water give little room. Price rises with tiles owned. Use land you already own first (cs2_zoning unzoned cells, gaps between grids).`,

  devtree: `DEVELOPMENT TREE
- Milestones give development points; nodes in cs2_devtree unlock key buildings (incinerator, hospital, telecom, large roads, trains, gas/solar power, water treatment, roundabouts, park maintenance).
- cs2_devtree shows cost, purchasable state, blockedBecause and what each node unlocks; cs2_devtree_purchase buys one (irreversible). Ask the user before spending points unless they delegated it.
- If find_prefabs says a building is locked long after the milestone it needs, check the development tree.
- Good early nodes: roundabouts (1), park maintenance (1), water treatment (2), trains (1), gas power (2). As soon as a highway runs through the city: Highways (2) and Intersections (4) for real interchanges. For public transport: Trains (1) then Trams (2), later Metro (4); see topic 'transport'.`,

  mechanics: `GAME MECHANICS (read from the decompiled simulation systems)
Demand
- Residential demand (ResidentialDemandSystem) rises with: residential tax below 10% (10% is neutral, each point counts), average happiness above neutral, free workplaces (uneducated jobs count up to twice as much as educated ones), students in schools (medium/high density only), unemployment below its neutral level, homeless households (high density only). It falls when many homes stand empty. So jobs and schools create housing demand, and empty homes kill it.
- Commercial demand (CommercialDemandSystem) comes from shops running low on goods relative to what residents buy, scaled by commercial tax (neutral 10%). Lodging demand comes only from tourists lacking hotel rooms. Buildings are only demanded when there are no empty commercial lots left.
- Industrial and office demand (IndustrialDemandSystem) come from goods that the city and its companies consume but do not produce, scaled by tax (neutral 10%) and by free workforce: offices need educated workers (education levels 2-4), industry also uneducated ones (0-1). Educate the population before zoning lots of offices.
- Every tax effect is measured against 10%: rates above 10% cut demand and happiness, rates below raise both.
Happiness and crime
- Happiness factors per citizen (CitizenHappinessSystem): power and water supply and fees, water pollution, sewage, healthcare, education, entertainment, ground/air/noise pollution, uncollected garbage in the home, accumulated crime at the home, mail, telecom, unemployment, taxes, welfare, sickness, homelessness, deaths, apartment size (more space per resident and higher building level are happier), consumption and leisure.
- Crime builds up on every building at a rate set by its zone, multiplied by 5 / (5 + police coverage) at its road: coverage cuts crime steeply at first, then with diminishing returns. Spread small police stations over all districts instead of one big one.
- Crimes are committed by teens and adults with low wellbeing: the chance peaks around wellbeing 25 and falls away as wellbeing rises. Welfare coverage stops repeat offenders. Raising happiness lowers crime.
Land value, rent, leveling
- Land value per road (LandValueSystem) = health + education + police coverage + nearby shops + bus stops + tram/subway, plus terrain attractiveness and telecom; minus ground, air and noise pollution. Services and transit raise land value; pollution lowers it.
- Rent grows with land value, building level and lot size (RentAdjustSystem). "High rent" appears when over 70% of a building's renters cannot pay; companies that cannot pay move out. Higher wages (education, jobs) and higher density (rent shared by more households) fix it.
- Buildings level up (BuildingUpkeepSystem) only while their renters can pay the building's upkeep: condition then rises until the leveling cost is reached, and the level-up needs construction materials delivered by truck. If renters cannot pay, condition falls until the building is abandoned. Empty buildings never level up.
Coverage, efficiency, pollution
- Service coverage spreads along the road network, not in a straight line: coverage = (1 - travel cost squared) x magnitude, and dense areas use up a building's capacity faster. Put service buildings centrally on well-connected roads.
- Building efficiency multiplies all output: uncollected garbage cuts a service building to 50% (seen on coal plants: half power), missing mail to 90%, missing staff, sick staff and low budget lower it too. When output drops, check efficiency factors with cs2_building_detail before building more.
- Air pollution drifts with the wind and spreads to neighbouring cells; ground pollution does not move and fades slowly; noise stays local. Pollution of factories and plants scales with their staff and efficiency.
XP and milestones
- XP (XPAccumulationSystem) comes from population growth above the previous record, from average happiness every day, and once from each placed building's XP reward (service buildings ~150-300). Happiness is a steady XP source; shrinking population earns nothing until the old peak is passed.`,

  tools: `TOOL QUIRKS
- Entity ids (index:version) change every time a save is loaded: look buildings up again with cs2_list_buildings or cs2_buildings_near after a reload.
- cs2_building_detail works on any entity (households, citizens, events), not only buildings: follow the ids it returns.
- cs2_place_roadside: side right = right of the segment's start->end direction. Failures are usually overlap with buildings, slopes, water or the city limit.
- cs2_demolish refuses some road stubs (e.g. on level crossings) and returns "another build operation is in progress" if a previous call is still applying: wait a few seconds and retry once.
- Big outputs (cs2_gridmap 256x256, cs2_terrain, cs2_list_buildings limit 500) overflow the reply: they are saved to a file; parse with a script (e.g. node) instead of reading it whole.
- cs2_list_buildings caps at 500 entries; use query or cs2_buildings_near for a subset.
- Values in cs2_demand only refresh while the simulation runs.`,
};

export const PLAYBOOK_TOPICS = Object.keys(PLAYBOOK);
