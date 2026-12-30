using Colossal.Mathematics;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace CS2MCP
{
    /// <summary>
    /// /building/waterpowered: recalculates a hydro plant's dam length, height and
    /// estimate from its dam sub-nets, the same way the game's WaterPoweredInitializeSystem
    /// does. The game only does this for a temporary or newly created plant, so a dam
    /// drawn later for an existing plant (cs2_connect_road owner=) leaves capacity 0.
    /// </summary>
    public sealed partial class RequestHandlers
    {
        private BridgeResponse HandleWaterPowered(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            if (!TryResolveBuilding(request, out Entity building, out error))
            {
                return error;
            }
            if (!EntityManager.HasComponent<Game.Buildings.WaterPowered>(building) || !EntityManager.HasBuffer<Game.Net.SubNet>(building))
            {
                return BridgeResponse.Error(400, "not a water-powered (hydro) building");
            }
            Game.Buildings.WaterPowered before = EntityManager.GetComponentData<Game.Buildings.WaterPowered>(building);
            Game.Buildings.WaterPowered result = RecalculateWaterPowered(building, out int damSegments);
            bool apply = !(request.TryGetBool("dryRun", out bool dryRun) && dryRun);
            if (apply)
            {
                EntityManager.SetComponentData(building, result);
            }
            return BridgeResponse.Json(new
            {
                building = $"{building.Index}:{building.Version}",
                damSegments,
                applied = apply,
                before = new { length = before.m_Length, height = before.m_Height, estimate = before.m_Estimate },
                after = new { length = result.m_Length, height = result.m_Height, estimate = result.m_Estimate },
                note = "length = dam length (m), height = mean dam height above the terrain (m); they set the plant's capacity. Production follows the water flowing over the dam and the level difference, so it rises as the reservoir fills.",
            });
        }

        internal Game.Buildings.WaterPowered RecalculateWaterPowered(Entity building, out int damSegments)
        {
            damSegments = 0;
            var result = new Game.Buildings.WaterPowered();
            TerrainHeightData heightData = World.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData();
            WaterSurfaceData<SurfaceWater> water = World.GetOrCreateSystemManaged<WaterSystem>().GetVelocitiesSurfaceData(out Unity.Jobs.JobHandle deps);
            deps.Complete();
            DynamicBuffer<Game.Net.SubNet> subNets = EntityManager.GetBuffer<Game.Net.SubNet>(building, true);
            for (int i = 0; i < subNets.Length; i++)
            {
                Entity subNet = subNets[i].m_SubNet;
                if (!EntityManager.HasComponent<Curve>(subNet) || !EntityManager.HasComponent<Composition>(subNet) || !EntityManager.HasComponent<PrefabRef>(subNet))
                {
                    continue;
                }
                Entity prefab = EntityManager.GetComponentData<PrefabRef>(subNet).m_Prefab;
                Entity edgeComposition = EntityManager.GetComponentData<Composition>(subNet).m_Edge;
                if (!EntityManager.HasComponent<PlaceableNetData>(prefab) || !EntityManager.HasComponent<NetCompositionData>(edgeComposition)
                    || !EntityManager.HasComponent<TerrainComposition>(edgeComposition))
                {
                    continue;
                }
                PlaceableNetData placeable = EntityManager.GetComponentData<PlaceableNetData>(prefab);
                if ((placeable.m_PlacementFlags & (Game.Net.PlacementFlags.FlowLeft | Game.Net.PlacementFlags.FlowRight)) == 0)
                {
                    continue;
                }
                damSegments++;
                Curve curve = EntityManager.GetComponentData<Curve>(subNet);
                NetCompositionData composition = EntityManager.GetComponentData<NetCompositionData>(edgeComposition);
                TerrainComposition terrain = EntityManager.GetComponentData<TerrainComposition>(edgeComposition);
                int samples = math.max(1, Mathf.RoundToInt(curve.m_Length * water.scale.x));
                bool flowLeft = (placeable.m_PlacementFlags & Game.Net.PlacementFlags.FlowLeft) != 0;
                float height = 0f;
                float estimate = 0f;
                for (int s = 0; s < samples; s++)
                {
                    float t = (s + 0.5f) / samples;
                    float3 position = MathUtils.Position(curve.m_Bezier, t);
                    float3 tangent = MathUtils.Tangent(curve.m_Bezier, t);
                    float2 side = math.normalizesafe(math.select(MathUtils.Right(tangent.xz), MathUtils.Left(tangent.xz), flowLeft));
                    position.y += composition.m_SurfaceHeight.min + terrain.m_MaxHeightOffset.y;
                    WaterUtils.SampleHeight(ref water, ref heightData, position, out float terrainHeight, out float waterHeight, out float waterDepth);
                    float2 velocity = WaterUtils.SampleVelocity(ref water, position);
                    height += math.max(0f, position.y - terrainHeight);
                    estimate += math.dot(velocity, side) * waterDepth * math.max(0f, position.y - waterHeight);
                }
                result.m_Length += curve.m_Length;
                result.m_Height += height * curve.m_Length / samples;
                result.m_Estimate += estimate * curve.m_Length / samples;
            }
            result.m_Height /= math.max(1f, result.m_Length);
            return result;
        }
    }
}
