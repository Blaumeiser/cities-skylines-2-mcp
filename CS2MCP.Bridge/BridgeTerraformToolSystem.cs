using System;
using Colossal.Mathematics;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine.Scripting;

namespace CS2MCP
{
    /// <summary>
    /// Headless terraforming. Mirrors TerrainToolSystem: every frame it emits one
    /// CreationDefinition + BrushDefinition (the terraforming prefab as m_Tool, a brush
    /// prefab as the definition prefab) with ApplyMode.Apply, so GenerateBrushesSystem and
    /// ApplyBrushesSystem change the height map exactly as a player's brush stroke would.
    /// A stroke runs for a fixed number of frames, then the tool hands control back.
    /// </summary>
    public sealed partial class BridgeTerraformToolSystem : ObjectToolBaseSystem
    {
        private enum Stage
        {
            Idle,
            Painting,
            Finish,
        }

        private Stage m_Stage = Stage.Idle;
        private Entity m_ToolPrefab;
        private Entity m_BrushPrefab;
        private PrefabBase m_ToolPrefabBase;
        private Line3.Segment m_Line;
        private float m_Size;
        private float m_Strength;
        private float3 m_Target;
        private int m_FramesLeft;
        private int m_FramesTotal;
        private BridgeRequest m_PendingRequest;
        private ToolBaseSystem m_PreviousTool;
        private EntityQuery m_DefinitionQuery;
        private EntityQuery m_BrushQuery;

        public override string toolID => "CS2MCP.Terraform";

        public bool IsBusy => m_Stage != Stage.Idle;

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            m_DefinitionQuery = GetDefinitionQuery();
            m_BrushQuery = GetBrushQuery();
        }

        public override PrefabBase GetPrefab()
        {
            return m_ToolPrefabBase;
        }

        public override bool TrySetPrefab(PrefabBase prefab)
        {
            return false;
        }

        /// <summary>The default brush prefab (same lookup the game's terrain tool uses).</summary>
        public Entity DefaultBrush()
        {
            BrushPrefab brush = FindDefaultBrush(m_BrushQuery);
            return brush != null ? m_PrefabSystem.GetEntity(brush) : Entity.Null;
        }

        /// <summary>Must be called on the simulation thread.</summary>
        public bool TryQueue(Entity toolPrefab, PrefabBase toolPrefabBase, Entity brushPrefab, float3 start, float3 end,
            float size, float strength, float3 target, int frames, BridgeRequest request)
        {
            if (m_Stage != Stage.Idle)
            {
                return false;
            }
            m_ToolPrefab = toolPrefab;
            m_ToolPrefabBase = toolPrefabBase;
            m_BrushPrefab = brushPrefab;
            m_Line = new Line3.Segment(start, end);
            m_Size = size;
            m_Strength = strength;
            m_Target = target;
            m_FramesLeft = frames;
            m_FramesTotal = frames;
            m_PendingRequest = request;
            m_Stage = Stage.Painting;
            m_PreviousTool = m_ToolSystem.activeTool;
            m_ToolSystem.activeTool = this;
            return true;
        }

        [Preserve]
        protected override JobHandle OnUpdate(JobHandle inputDeps)
        {
            try
            {
                switch (m_Stage)
                {
                    case Stage.Painting:
                    {
                        JobHandle handle = DestroyDefinitions(m_DefinitionQuery, m_ToolOutputBarrier, inputDeps);
                        EntityCommandBuffer buffer = m_ToolOutputBarrier.CreateCommandBuffer();
                        Entity e = buffer.CreateEntity();
                        buffer.AddComponent(e, new CreationDefinition { m_Prefab = m_BrushPrefab });
                        buffer.AddComponent(e, new BrushDefinition
                        {
                            m_Tool = m_ToolPrefab,
                            m_Line = m_Line,
                            m_Size = m_Size,
                            m_Angle = 0f,
                            m_Strength = m_Strength,
                            m_Time = 1f / 30f,
                            m_Target = m_Target,
                            m_Start = m_Line.a,
                        });
                        buffer.AddComponent<Updated>(e, default);
                        applyMode = ApplyMode.Apply;
                        m_FramesLeft--;
                        if (m_FramesLeft <= 0)
                        {
                            m_Stage = Stage.Finish;
                        }
                        return handle;
                    }
                    case Stage.Finish:
                    {
                        applyMode = ApplyMode.Clear;
                        JobHandle handle = DestroyDefinitions(m_DefinitionQuery, m_ToolOutputBarrier, inputDeps);
                        TerrainHeightData heights = m_TerrainSystem.GetHeightData(true);
                        float3 mid = (m_Line.a + m_Line.b) * 0.5f;
                        float after = TerrainUtils.SampleHeight(ref heights, mid);
                        Complete(BridgeResponse.Json(new
                        {
                            terraformed = true,
                            tool = m_ToolPrefabBase != null ? m_ToolPrefabBase.name : null,
                            frames = m_FramesTotal,
                            heightAtCenterAfter = math.round(after * 10f) / 10f,
                            note = "applied as player brush strokes; terrain height updates over the next frames. " +
                                   "Check with cs2_terrain or by placing again.",
                        }));
                        Deactivate();
                        return handle;
                    }
                }
            }
            catch (Exception e)
            {
                Mod.Log.Warn($"BridgeTerraformToolSystem error: {e}");
                Complete(BridgeResponse.Error(500, $"terraform failed: {e.GetType().Name}: {e.Message}"));
                applyMode = ApplyMode.Clear;
                Deactivate();
            }
            return inputDeps;
        }

        [Preserve]
        protected override void OnStopRunning()
        {
            if (m_Stage != Stage.Idle && m_ToolSystem.activeTool != this)
            {
                Complete(BridgeResponse.Error(409,
                    $"terraforming interrupted after {m_FramesTotal - m_FramesLeft} of {m_FramesTotal} frames because another tool became active"));
                m_Stage = Stage.Idle;
                m_PreviousTool = null;
            }
            base.OnStopRunning();
        }

        private void Complete(BridgeResponse response)
        {
            m_PendingRequest?.Complete(response);
            m_PendingRequest = null;
        }

        private void Deactivate()
        {
            m_Stage = Stage.Idle;
            if (m_ToolSystem.activeTool == this)
            {
                m_ToolSystem.activeTool = m_PreviousTool != null ? m_PreviousTool : m_DefaultToolSystem;
            }
            m_PreviousTool = null;
        }
    }
}
