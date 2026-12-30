/**
 * Tools for game features of the building info panel and city panels:
 * building detail/actions/upgrades/move/service districts, milestones, climate & wind,
 * Chirper, tourism, happiness factors, achievements, life paths, disasters, terraforming.
 */
import type { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { z } from "zod";

type Json = (path: string, timeoutMs?: number) => Promise<unknown>;
type Result = { content: { type: "text"; text: string }[]; isError?: boolean };

const entityRef = z
  .string()
  .regex(/^\d+:\d+$/)
  .describe("Entity as 'index:version' (from cs2_list_buildings, cs2_buildings_near or cs2_inspect)");

export function registerFeatureTools(
  server: McpServer,
  bridgeJson: Json,
  qs: (p: URLSearchParams) => string,
  ok: (payload: unknown) => Result,
  fail: (err: unknown) => Result,
) {
  const call = async (path: string, params: Record<string, unknown> = {}, timeoutMs?: number) => {
    const p = new URLSearchParams();
    for (const [k, v] of Object.entries(params)) if (v !== undefined && v !== null) p.set(k, String(v));
    const query = qs(p);
    try {
      return ok(await bridgeJson(query ? `${path}?${query}` : path, timeoutMs));
    } catch (err) {
      return fail(err);
    }
  };

  server.registerTool(
    "cs2_building_detail",
    {
      title: "Building detail (info panel data)",
      description:
        "Everything the building info panel shows, read from the live entity: every component and buffer " +
        "(landfill/storage contents, efficiency factors, patients, students, sheltered people, park maintenance, " +
        "upkeep, workers...), the building type's capacities and pollution, installed upgrades, service " +
        "districts and which actions apply (disable, empty, move). Use it to see why a service underperforms.",
      inputSchema: {
        entity: entityRef,
        bufferLimit: z.number().int().min(0).max(200).optional().describe("Max buffer items per buffer (default 12)"),
        verbose: z.boolean().optional().describe("Include rendering, mesh and sub-object data (default false)"),
      },
    },
    async ({ entity, bufferLimit, verbose }) => call("/building/detail", { entity, bufferLimit, verbose }),
  );

  server.registerTool(
    "cs2_building_action",
    {
      title: "Switch a building off/on or empty it",
      description:
        "The building panel's action buttons: 'disable' puts a city service building out of service (saves " +
        "upkeep, e.g. a spare power plant), 'enable' brings it back; 'empty' makes a landfill send its stored " +
        "garbage away to other facilities (incinerator/recycling) instead of accepting more, 'stopEmpty' ends it.",
      inputSchema: { entity: entityRef, action: z.enum(["disable", "enable", "empty", "stopEmpty"]) },
    },
    async ({ entity, action }) => call("/building/action/set", { entity, action }),
  );

  server.registerTool(
    "cs2_water_power",
    {
      title: "Recalculate a hydro dam plant's capacity",
      description:
        "A hydro plant (HydroelectricPowerPlant01) gets its capacity from its dam: the game measures the dam's " +
        "length and mean height only when the plant is created, so a dam drawn later with cs2_connect_road " +
        "owner=<plant> (prefab 'Hydroelectric_Power_Plant_01 Dam') leaves length/height 0 and the plant makes " +
        "nothing. This recalculates them from the plant's dam segments exactly as the game does and stores them " +
        "(dryRun=true only reports). Production then follows the water flowing over the dam and the level " +
        "difference, rising as the reservoir fills.",
      inputSchema: {
        entity: entityRef,
        dryRun: z.boolean().optional().describe("Only report the recalculated values"),
      },
    },
    async ({ entity, dryRun }) => call("/building/waterpowered", { entity, dryRun }),
  );

  server.registerTool(
    "cs2_building_upgrades",
    {
      title: "List building upgrades",
      description:
        "Upgrades (extension wing, garage, hazardous waste point, settling tank, ...) available for a service " +
        "building with cost, locked state and whether each is installed.",
      inputSchema: { entity: entityRef },
    },
    async ({ entity }) => call("/building/upgrades", { entity }),
  );

  server.registerTool(
    "cs2_install_upgrade",
    {
      title: "Install a building upgrade",
      description:
        "Install a service upgrade (name from cs2_building_upgrades) through the game's upgrade placement, " +
        "paying its cost. Fixed extensions go to their slot automatically. Upgrades that sit beside the lot " +
        "need a side (0-3 around the lot); side 'auto' (default) tries all four until the game accepts one. " +
        "Remove an upgrade with cs2_demolish on its installedEntity.",
      inputSchema: {
        entity: entityRef,
        name: z.string().describe("Upgrade prefab name from cs2_building_upgrades"),
        side: z.union([z.number().int().min(0).max(3), z.literal("auto")]).optional().describe("Side of the lot for side-placed upgrades (default auto)"),
        offset: z.number().optional().describe("Shift along that side in meters (default 0 = centered)"),
      },
    },
    async ({ entity, name, side, offset }) => {
      const sides = side === undefined || side === "auto" ? [0, 1, 2, 3] : [side];
      const errors: string[] = [];
      for (const s of sides) {
        // The build tool needs a moment to reset after a rejected side: retry "in progress" a few times.
        let res = await call("/building/upgrades/install", { entity, name, side: s, offset }, 20_000);
        for (let attempt = 0; attempt < 5 && res.isError && /in progress/.test(res.content[0]?.text ?? ""); attempt++) {
          await new Promise((r) => setTimeout(r, 1500));
          res = await call("/building/upgrades/install", { entity, name, side: s, offset }, 20_000);
        }
        if (!res.isError) return res;
        const text = res.content[0]?.text ?? "";
        // Fixed extensions do not take a side: a non-placement error ends the loop.
        if (!/blocked by game validation/.test(text)) return res;
        errors.push(`side ${s}: ${text}`);
      }
      return fail(new Error(`no side fits: ${errors.join(" | ")}`));
    },
  );

  server.registerTool(
    "cs2_move_building",
    {
      title: "Move a building",
      description:
        "Relocate a city service building (or other movable object) like the panel's Move button: the same " +
        "entity moves with its upgrades, workers and settings instead of being demolished and rebuilt. " +
        "Zoned (growable) buildings cannot be moved. Validated by the game (overlap, terrain, road access).",
      inputSchema: {
        entity: entityRef,
        x: z.number(),
        z: z.number(),
        rotation: z.number().optional().describe("New rotation in degrees (default keeps the current one)"),
      },
    },
    async ({ entity, x, z: zz, rotation }) => call("/building/move", { entity, x, z: zz, rotation }, 20_000),
  );

  server.registerTool(
    "cs2_service_districts",
    {
      title: "Building service districts",
      description:
        "Restrict a city service building (police, clinic, school, garbage...) to serve only chosen districts, " +
        "like the panel's district selector. Without district: list the current ones (empty = whole city). " +
        "With district: add it, or remove it with remove=true. Districts come from cs2_list_districts.",
      inputSchema: {
        entity: entityRef,
        district: z.string().regex(/^\d+:\d+$/).optional().describe("District as 'index:version'"),
        remove: z.boolean().optional(),
      },
    },
    async ({ entity, district, remove }) =>
      call(district ? "/building/service-districts/set" : "/building/service-districts", { entity, district, remove }),
  );

  server.registerTool(
    "cs2_milestones",
    {
      title: "Milestones and XP",
      description:
        "Total XP, XP needed for the next milestone, and every milestone with its rewards (money, development " +
        "points, map tiles, loan limit), whether it is reached and what it unlocks.",
      inputSchema: {},
    },
    async () => call("/city/milestones"),
  );

  server.registerTool(
    "cs2_climate",
    {
      title: "Weather, season and wind",
      description:
        "Current season, temperature, rain/snow, cloudiness and the wind direction (where it blows air " +
        "pollution). Use before placing industry, wind turbines, or to anticipate winter power demand.",
      inputSchema: {},
    },
    async () => call("/city/climate"),
  );

  server.registerTool(
    "cs2_chirper",
    {
      title: "Chirper posts",
      description:
        "Recent Chirper posts of residents and services with their text, plus a count of all posts by topic. " +
        "The most frequent topics (no free homes, no internet, crime, traffic...) say what the city lacks.",
      inputSchema: { limit: z.number().int().min(1).max(200).optional().describe("Number of recent posts (default 30)") },
    },
    async ({ limit }) => call("/city/chirps", { limit }),
  );

  server.registerTool(
    "cs2_tourism",
    {
      title: "Tourism",
      description: "City attractiveness, tourist numbers, hotels and free hotel rooms.",
      inputSchema: {},
    },
    async () => call("/city/tourism"),
  );

  server.registerTool(
    "cs2_happiness",
    {
      title: "Happiness factors",
      description:
        "The city-wide happiness breakdown of the game's happiness panel (taxes, pollution, services, " +
        "telecom, crime, homelessness, unemployment...), worst factor first. Explains a low average happiness.",
      inputSchema: {},
    },
    async () => call("/city/happiness"),
  );

  server.registerTool(
    "cs2_achievements",
    {
      title: "Achievements",
      description: "Achievement list with progress. Note: the game does not unlock achievements while mods are active.",
      inputSchema: {},
    },
    async () => call("/city/achievements"),
  );

  server.registerTool(
    "cs2_life_path",
    {
      title: "Life paths (followed citizens)",
      description:
        "Citizens you follow with their happiness, health and latest life events, like the Life Path panel. " +
        "Pass follow or unfollow with a citizen id (cs2_building_detail on a home: Buildings.Renter gives the household; cs2_building_detail on the household: Citizens.HouseholdCitizen gives the citizens) to change who is followed.",
      inputSchema: {
        follow: z.string().regex(/^\d+:\d+$/).optional(),
        unfollow: z.string().regex(/^\d+:\d+$/).optional(),
      },
    },
    async ({ follow, unfollow }) =>
      call(follow || unfollow ? "/city/lifepath/set" : "/city/lifepath", { follow, unfollow }),
  );

  server.registerTool(
    "cs2_disasters",
    {
      title: "Disasters and shelters",
      description:
        "Active city events (tornados and other weather phenomena with position and radius, fires...), how " +
        "many buildings are in danger, and every emergency shelter with sheltered people and capacity.",
      inputSchema: {},
    },
    async () => call("/city/disasters"),
  );

  server.registerTool(
    "cs2_terraform",
    {
      title: "Terraform terrain",
      description:
        "Shape the terrain with the game's terrain brush: 'level' flattens toward a height (default: the height " +
        "at x1/z1; pass height to choose), 'raise'/'lower' shift it, 'soften' smooths it. A stroke runs from " +
        "x1/z1 to x2/z2 (or one spot) for `frames` brush frames; more frames or strength = stronger effect. " +
        "Use it to fix SteepSlope placement failures. Save first: terraforming cannot be undone through the mod.",
      inputSchema: {
        mode: z.enum(["level", "raise", "lower", "soften"]),
        x1: z.number(),
        z1: z.number(),
        x2: z.number().optional(),
        z2: z.number().optional(),
        size: z.number().min(10).max(1000).optional().describe("Brush diameter in meters (default 60)"),
        strength: z.number().min(0.01).max(1).optional().describe("Brush strength 0-1 (default 0.5)"),
        height: z.number().optional().describe("Target height for level (meters)"),
        frames: z.number().int().min(1).max(600).optional().describe("Brush frames to apply (default 60)"),
      },
    },
    async (args) => call("/build/terraform", args, 60_000),
  );
  // ------------------------------------------------------------------ insight and environment

  server.registerTool(
    "cs2_companies",
    {
      title: "Companies: profit, workers, inputs and outputs",
      description:
        "Every company with the numbers of the game's company panel: income, profit, worth, wages, rent, " +
        "utilities, tax, resource purchases, customers, plus workers vs. workplaces, building efficiency, " +
        "inputs and output, and a summary per kind and output resource (how many lose money). Default order: " +
        "biggest losses first. Use it to find struggling industry (missing inputs, too few workers, poor " +
        "services) before it moves out, and to see which products the city makes.",
      inputSchema: {
        kind: z.enum(["commercial", "industrial", "office", "extractor", "storage"]).optional(),
        resource: z.string().optional().describe("Only companies using or making this resource, e.g. Food, Grain, Software"),
        losing: z.boolean().optional().describe("Only companies with negative profit"),
        x: z.number().optional(),
        z: z.number().optional(),
        radius: z.number().optional().describe("With x/z: search radius in metres (default 500)"),
        sort: z.enum(["profit", "-profit", "workers", "worth"]).optional(),
        limit: z.number().int().min(1).max(300).optional().describe("Companies to return (default 30)"),
      },
    },
    async (args) => call("/city/companies", args, 30_000),
  );

  server.registerTool(
    "cs2_trade",
    {
      title: "Imports, exports and outside connection traffic",
      description:
        "Top imported and exported resources (the formula of the game's outside connections info view) and, " +
        "per outside connection (road, rail, harbor, airport), the delivery and cargo vehicles now heading out " +
        "to it or coming in from it, with resources and amounts. Use it to see what the city lacks (build that " +
        "industry), what it sells, and which border crossing carries the freight.",
      inputSchema: {},
    },
    async () => call("/city/trade", {}, 30_000),
  );

  server.registerTool(
    "cs2_road_usage",
    {
      title: "Who uses this road (origins and destinations)",
      description:
        "For one road segment: the vehicles on it now and those with it on their remaining route, grouped by " +
        "direction, vehicle kind, origin and destination (district, kind, top buildings and map cells). Origin " +
        "is the vehicle's owner: home for personal cars, company or service building for trucks, outside " +
        "connection for visitors and imports. Use it on a jammed segment (from cs2_traffic or cs2_road_graph) " +
        "to see where the traffic wants to go before deciding on a bypass, new link or transit line.",
      inputSchema: {
        road: entityRef.describe("Road segment as 'index:version' (from cs2_road_graph, cs2_list_roads or cs2_traffic)"),
        limit: z.number().int().min(1).max(50).optional().describe("Entries per top list (default 10)"),
        cell: z.number().min(50).optional().describe("Map cell size in metres for grouping places (default 250)"),
      },
    },
    async (args) => call("/road/usage", args, 30_000),
  );

  server.registerTool(
    "cs2_journal",
    {
      title: "Event journal",
      description:
        "The game's event journal, newest first: city events with their data and their effect on city values " +
        "(value at the event's start vs. now).",
      inputSchema: { limit: z.number().int().min(1).max(200).optional().describe("Entries (default 20)") },
    },
    async (args) => call("/city/journal", args),
  );

  server.registerTool(
    "cs2_advance_time",
    {
      title: "Move the clock forward",
      description:
        "Jumps the in-game clock forward (the game's own debug time advance), e.g. to skip the night and " +
        "measure the morning rush hour. The new time shows after the next simulation tick. Only the clock moves: no simulation runs during the jump (no income, " +
        "growth or construction), and citizens take about an in-game hour to follow the new time.",
      inputSchema: { minutes: z.number().int().min(1).max(10080).describe("Minutes to advance (max a week)") },
    },
    async ({ minutes }) => call("/sim/time", { advanceMinutes: minutes }),
  );

  server.registerTool(
    "cs2_weather",
    {
      title: "Read or override the weather",
      description:
        "Without arguments: current temperature, precipitation, cloudiness, fog, aurora and whether each is " +
        "overridden. With values: overrides them (0..1, temperature in C) until clear=true. Snow needs " +
        "temperature below freezing and precipitation > 0; snow and rain change traffic and need road maintenance.",
      inputSchema: {
        precipitation: z.number().min(0).max(1).optional(),
        cloudiness: z.number().min(0).max(1).optional(),
        fog: z.number().min(0).max(1).optional(),
        aurora: z.number().min(0).max(1).optional(),
        temperature: z.number().min(-50).max(60).optional(),
        clear: z.boolean().optional().describe("Remove all weather overrides"),
      },
    },
    async (args) => {
      const setting = Object.values(args).some((v) => v !== undefined);
      return setting ? call("/city/weather/set", args) : call("/city/weather");
    },
  );

  server.registerTool(
    "cs2_water_sources",
    {
      title: "List, add, change or remove water sources",
      description:
        "Water sources like the editor's water tool. action list (default) shows them; add creates one at x/z; " +
        "edit changes one; remove deletes one. kind: rate = a spring adding `height` water per tick (keeps " +
        "filling, give it an outflow); level = keeps the water at an absolute surface height (lake, pond); " +
        "river and sea = border sources. Height for level/river/sea is absolute metres (default terrain + 5). " +
        "Save first and watch with cs2_screenshot: water floods lower ground and homes.",
      inputSchema: {
        action: z.enum(["list", "add", "edit", "remove"]).optional(),
        source: entityRef.optional().describe("For edit/remove: the source 'index:version' from action list"),
        x: z.number().optional(),
        z: z.number().optional(),
        kind: z.enum(["rate", "level", "river", "sea"]).optional(),
        radius: z.number().min(1).max(20000).optional().describe("Source radius in metres (default 30)"),
        height: z.number().optional(),
        polluted: z.number().min(0).max(1).optional(),
        searchRadius: z.number().optional().describe("For list with x/z: radius (default 1000)"),
      },
    },
    async ({ action, source, searchRadius, ...rest }) => {
      switch (action ?? "list") {
        case "add":
          return call("/build/water-source", rest);
        case "edit":
          return call("/build/water-source/edit", { source, ...rest });
        case "remove":
          return call("/build/water-source/remove", { source });
        default:
          return call("/water/sources", { x: rest.x, z: rest.z, radius: searchRadius });
      }
    },
  );

  server.registerTool(
    "cs2_paint_surface",
    {
      title: "Paint a surface area",
      description:
        "Paints a surface area (paving, concrete, grass, gravel, sand...) over a polygon through the game's " +
        "area tool, for plazas around landmarks, parking yards and park lawns. Call without prefab (or with a " +
        "wrong one) to get the list of surface prefabs.",
      inputSchema: {
        prefab: z.string().optional(),
        nodes: z.array(z.tuple([z.number(), z.number()])).min(3).max(32).optional()
          .describe("Polygon corners [[x,z], ...], counter-clockwise"),
      },
    },
    async ({ prefab, nodes }) =>
      call("/build/surface", { prefab: prefab ?? "", nodes: nodes ? nodes.map(([x, z]) => `${x},${z}`).join(";") : undefined }),
  );

  server.registerTool(
    "cs2_plant_trees",
    {
      title: "Plant trees with a brush",
      description:
        "Plants trees over a circle or polygon on a jittered grid, one placement at a time (spots the game " +
        "rejects, e.g. on roads or buildings, are skipped). Use it for noise and pollution buffers between " +
        "industry and homes, forest around landmarks (attractiveness grows with forest nearby) and park edges. " +
        "Give several prefabs to mix species. Costs a little money per tree.",
      inputSchema: {
        prefabs: z.array(z.string()).min(1).describe("Tree prefab names, mixed at random (cs2_find_prefabs category 'tree': e.g. OakTree01, BirchTree01, EuropeanSpruce01, NA_LindenTree01, EU_PoplarTree01; bushes too)"),
        x: z.number().optional().describe("Circle centre X"),
        z: z.number().optional().describe("Circle centre Z"),
        radius: z.number().min(5).max(500).optional().describe("Circle radius in metres"),
        polygon: z.array(z.tuple([z.number(), z.number()])).min(3).optional().describe("Instead of a circle: [[x,z], ...]"),
        spacing: z.number().min(3).max(100).optional().describe("Grid spacing in metres (default 10)"),
        maxTrees: z.number().int().min(1).max(600).optional().describe("Upper limit (default 200)"),
      },
    },
    async ({ prefabs, x, z: cz, radius, polygon, spacing, maxTrees }) => {
      const step = spacing ?? 10;
      const max = maxTrees ?? 200;
      let poly: [number, number][];
      if (polygon) poly = polygon;
      else if (x !== undefined && cz !== undefined && radius !== undefined) {
        poly = Array.from({ length: 24 }, (_, i) => {
          const a = (i / 24) * Math.PI * 2;
          return [x + Math.cos(a) * radius, cz + Math.sin(a) * radius] as [number, number];
        });
      } else return fail(new Error("give x, z and radius, or polygon"));
      const inside = (px: number, pz: number) => {
        let c = false;
        for (let i = 0, j = poly.length - 1; i < poly.length; j = i++) {
          const [xi, zi] = poly[i], [xj, zj] = poly[j];
          if (zi > pz !== zj > pz && px < ((xj - xi) * (pz - zi)) / (zj - zi) + xi) c = !c;
        }
        return c;
      };
      const xs = poly.map((p) => p[0]), zs = poly.map((p) => p[1]);
      const points: [number, number][] = [];
      for (let gx = Math.min(...xs); gx <= Math.max(...xs); gx += step)
        for (let gz = Math.min(...zs); gz <= Math.max(...zs); gz += step) {
          const px = gx + (Math.random() - 0.5) * step * 0.7, pz = gz + (Math.random() - 0.5) * step * 0.7;
          if (inside(px, pz)) points.push([px, pz]);
        }
      points.sort(() => Math.random() - 0.5);
      let planted = 0, rejected = 0;
      const reasons: Record<string, number> = {};
      for (const [px, pz] of points.slice(0, max)) {
        const p = new URLSearchParams({
          prefab: prefabs[Math.floor(Math.random() * prefabs.length)],
          x: px.toFixed(1),
          z: pz.toFixed(1),
          rotation: String(Math.floor(Math.random() * 360)),
        });
        let lastErr: unknown;
        for (let attempt = 0; attempt < 5; attempt++) {
          try {
            await bridgeJson(`/build/place?${qs(p)}`, 15_000);
            planted++;
            lastErr = undefined;
            break;
          } catch (err) {
            lastErr = err;
            if (!String((err as Error).message).includes("in progress")) break;
            await new Promise((r) => setTimeout(r, 150));
          }
        }
        if (lastErr) {
          rejected++;
          const key = String((lastErr as Error).message).slice(0, 80);
          reasons[key] = (reasons[key] ?? 0) + 1;
        }
      }
      return ok({ candidateSpots: points.length, tried: Math.min(points.length, max), planted, rejected, rejectReasons: reasons });
    },
  );
}
