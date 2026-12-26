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
}
