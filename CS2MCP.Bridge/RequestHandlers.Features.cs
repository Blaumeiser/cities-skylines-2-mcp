using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Colossal.Entities;
using Colossal.Mathematics;
using Game;
using Game.Areas;
using Game.Buildings;
using Game.Citizens;
using Game.City;
using Game.Common;
using Game.Objects;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Game.Triggers;
using Game.UI;
using Game.UI.InGame;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Chirp = Game.Triggers.Chirp;
using WaterPowered = Game.Buildings.WaterPowered;
using GameManager = Game.SceneFlow.GameManager;

namespace CS2MCP
{
    /// <summary>
    /// Game features the building info panel and the city panels offer, each through the
    /// same call the game UI makes:
    /// building detail (every component and buffer of the entity, i.e. what the info panel
    /// sections read), building actions (Out of Service / Empty policies, as ActionsSection),
    /// service upgrades (ObjectToolSystem upgrade mode), moving (ObjectToolSystem move mode),
    /// service districts (DistrictsSection's ServiceDistrict buffer), milestones
    /// (MilestoneUISystem), climate and wind (ClimateSystem), Chirper (ChirperUISystem),
    /// tourism (TourismInfoviewUISystem), city happiness factors (CitizenHappinessSystem),
    /// achievements (AchievementsUISystem), life paths (LifePathEventSystem), disasters
    /// and shelters, and terraforming (TerrainToolSystem brush definitions).
    /// </summary>
    public sealed partial class RequestHandlers
    {
        private const uint FramesPerDay = 262144;

        // ------------------------------------------------------------------ helpers

        private bool TryResolveEntityParam(BridgeRequest request, string key, out Entity entity, out BridgeResponse error)
        {
            entity = Entity.Null;
            error = null;
            if (request.Query.TryGetValue(key, out string raw) && !string.IsNullOrWhiteSpace(raw))
            {
                if (!TryParseEntityRef(raw, out entity))
                {
                    error = BridgeResponse.Error(400, $"{key} '{raw}' is not 'index:version'");
                    return false;
                }
            }
            else if (request.TryGetInt("index", out int index) && request.TryGetInt("version", out int version))
            {
                entity = new Entity { Index = index, Version = version };
            }
            else
            {
                error = BridgeResponse.Error(400, $"provide ?{key}=index:version (or index=&version=)");
                return false;
            }
            if (!EntityManager.Exists(entity) || EntityManager.HasComponent<Deleted>(entity))
            {
                error = BridgeResponse.Error(404, $"entity {entity.Index}:{entity.Version} does not exist (stale id?)");
                return false;
            }
            return true;
        }

        private bool TryResolveBuilding(BridgeRequest request, out Entity building, out BridgeResponse error)
        {
            if (!TryResolveEntityParam(request, "entity", out building, out error))
            {
                return false;
            }
            if (!EntityManager.HasComponent<Building>(building))
            {
                error = BridgeResponse.Error(400, "entity is not a building");
                return false;
            }
            return true;
        }

        private static object EntityRefOf(Entity e)
        {
            return e == Entity.Null ? null : (object)$"{e.Index}:{e.Version}";
        }

        private string PrefabNameOfEntity(Entity entity)
        {
            if (!EntityManager.TryGetComponent(entity, out PrefabRef prefabRef))
            {
                return null;
            }
            return PrefabNameOf(World.GetOrCreateSystemManaged<PrefabSystem>(), prefabRef.m_Prefab);
        }

        private Entity FindPolicy(string name)
        {
            PrefabSystem prefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            using (EntityQuery query = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<PolicyData>(), ComponentType.ReadOnly<PrefabData>()))
            using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity e in entities)
                {
                    if (prefabSystem.TryGetPrefab(EntityManager.GetComponentData<PrefabData>(e), out PrefabBase prefab)
                        && string.Equals(prefab.name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return e;
                    }
                }
            }
            return Entity.Null;
        }

        /// <summary>Converts a component or buffer element to JSON-friendly fields by reflection.</summary>
        private static object DescribeValue(object value, int depth = 0)
        {
            if (value == null)
            {
                return null;
            }
            switch (value)
            {
                case Entity e:
                    return EntityRefOf(e);
                case float f:
                    return float.IsNaN(f) || float.IsInfinity(f) ? (object)null : Math.Round(f, 3);
                case double d:
                    return Math.Round(d, 3);
                case bool _:
                case int _:
                case uint _:
                case short _:
                case ushort _:
                case byte _:
                case sbyte _:
                case long _:
                case ulong _:
                case string _:
                    return value;
                case float2 v2:
                    return new { x = Math.Round(v2.x, 2), y = Math.Round(v2.y, 2) };
                case float3 v3:
                    return new { x = Math.Round(v3.x, 2), y = Math.Round(v3.y, 2), z = Math.Round(v3.z, 2) };
                case int2 i2:
                    return new { x = i2.x, y = i2.y };
                case quaternion _:
                    return null;
            }
            Type type = value.GetType();
            if (type.IsEnum)
            {
                return value.ToString();
            }
            if (depth >= 1 || !type.IsValueType)
            {
                return value.ToString();
            }
            var fields = new Dictionary<string, object>();
            foreach (FieldInfo field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                string key = field.Name.StartsWith("m_") ? field.Name.Substring(2) : field.Name;
                fields[key] = DescribeValue(field.GetValue(value), depth + 1);
            }
            return fields;
        }

        private static readonly MethodInfo s_GetComponentData = typeof(EntityManager).GetMethods()
            .First(m => m.Name == "GetComponentData" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1
                && m.GetParameters()[0].ParameterType == typeof(Entity));

        private static readonly MethodInfo s_GetBuffer = typeof(EntityManager).GetMethods()
            .First(m => m.Name == "GetBuffer" && m.IsGenericMethodDefinition && m.GetParameters().Length == 2
                && m.GetParameters()[0].ParameterType == typeof(Entity));

        /// <summary>
        /// Every Game.* component and buffer on the entity with its public fields: what the
        /// building info panel's sections are computed from (storage, efficiency factors,
        /// occupants, pollution, upkeep, maintenance...).
        /// </summary>
        private static readonly string[] s_NoisePrefixes =
        {
            "Rendering.", "Effects.", "Net.SubNet", "Net.SubLane", "Objects.SubObject", "Objects.Surface", "Objects.Color",
            "Common.PseudoRandomSeed", "Buildings.SpawnLocationElement", "Areas.SubArea", "Routes.SubRoute",
            "Prefabs.ObjectData", "Prefabs.EventData", "Prefabs.PrefabData", "Prefabs.UIObjectData", "Prefabs.UpdateFrameData",
            "Prefabs.BuildingTerraformData", "Prefabs.ObjectGeometryData", "Prefabs.PrefabRef", "Prefabs.SubObject", "Prefabs.SubNet",
            "Prefabs.SubLane", "Prefabs.SubArea", "Prefabs.SubMesh", "Prefabs.MeshData",
        };

        private static bool IsNoiseComponent(string name)
        {
            foreach (string p in s_NoisePrefixes)
            {
                if (name.StartsWith(p, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private Dictionary<string, object> DescribeEntityComponents(Entity entity, int bufferLimit, bool verbose = false)
        {
            var result = new Dictionary<string, object>();
            using (NativeArray<ComponentType> types = EntityManager.GetComponentTypes(entity, Allocator.Temp))
            {
                foreach (ComponentType ct in types)
                {
                    Type managed = ct.GetManagedType();
                    if (managed == null || managed.Namespace == null || !managed.Namespace.StartsWith("Game"))
                    {
                        continue;
                    }
                    string name = managed.Namespace.Replace("Game.", "") + "." + managed.Name;
                    if (!verbose && IsNoiseComponent(name))
                    {
                        continue;
                    }
                    try
                    {
                        if (ct.IsSharedComponent || ct.IsManagedComponent)
                        {
                            continue;
                        }
                        bool zeroSized = TypeManager.GetTypeInfo(ct.TypeIndex).IsZeroSized;
                        object enabled = ct.IsEnableable ? (object)EntityManager.IsComponentEnabled(entity, ct) : null;
                        if (ct.IsBuffer)
                        {
                            object buffer = s_GetBuffer.MakeGenericMethod(managed).Invoke(EntityManager, new object[] { entity, true });
                            Type bt = buffer.GetType();
                            int length = (int)bt.GetProperty("Length").GetValue(buffer);
                            MethodInfo getItem = bt.GetMethod("get_Item");
                            var items = new List<object>();
                            for (int i = 0; i < length && i < bufferLimit; i++)
                            {
                                items.Add(DescribeValue(getItem.Invoke(buffer, new object[] { i })));
                            }
                            result[name] = new { count = length, items };
                        }
                        else if (zeroSized)
                        {
                            result[name] = enabled ?? true;
                        }
                        else
                        {
                            object value = s_GetComponentData.MakeGenericMethod(managed).Invoke(EntityManager, new object[] { entity });
                            object described = DescribeValue(value);
                            result[name] = enabled == null ? described : new { enabled, value = described };
                        }
                    }
                    catch (Exception)
                    {
                        // Types that need a different accessor (e.g. internal or cleanup) are skipped.
                    }
                }
            }
            return result;
        }

        // ------------------------------------------------------------------ building detail

        private BridgeResponse GetBuildingDetail(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            if (!TryResolveEntityParam(request, "entity", out Entity entity, out error))
            {
                return error;
            }
            int bufferLimit = request.TryGetInt("bufferLimit", out int bl) ? math.clamp(bl, 0, 200) : 12;
            bool verbose = request.TryGetBool("verbose", out bool vb) && vb;
            Entity prefab = EntityManager.TryGetComponent(entity, out PrefabRef pr) ? pr.m_Prefab : Entity.Null;
            var actions = BuildingActionState(entity, prefab);
            var upgrades = new List<object>();
            if (EntityManager.TryGetBuffer(entity, true, out DynamicBuffer<InstalledUpgrade> installed))
            {
                for (int i = 0; i < installed.Length; i++)
                {
                    Entity up = installed[i].m_Upgrade;
                    upgrades.Add(new { entity = EntityRefOf(up), prefab = PrefabNameOfEntity(up) });
                }
            }
            var prefabData = new Dictionary<string, object>();
            if (prefab != Entity.Null)
            {
                foreach (var kv in DescribeEntityComponents(prefab, 6, verbose))
                {
                    if (kv.Key.StartsWith("Prefabs.") && (kv.Key.Contains("Data") || kv.Key.Contains("Pollution")))
                    {
                        prefabData[kv.Key.Substring(8)] = kv.Value;
                    }
                }
            }
            return BridgeResponse.Json(new
            {
                entity = EntityRefOf(entity),
                prefab = PrefabNameOfEntity(entity),
                name = LabelOf(World.GetOrCreateSystemManaged<NameSystem>(), entity),
                actions,
                installedUpgrades = upgrades,
                serviceDistricts = ServiceDistrictsOf(entity),
                components = DescribeEntityComponents(entity, bufferLimit, verbose),
                prefabData,
                note = "components = live state (e.g. Buildings.GarbageFacility, Economy.Resources storage, " +
                       "Buildings.Efficiency factors, Buildings.Patient/Student/Occupant counts, Buildings.Park maintenance); " +
                       "prefabData = capacities and pollution of the building type",
            });
        }

        private sealed class ActionState
        {
            public bool disableable;
            public bool disabled;
            public bool emptiable;
            public bool emptying;
            public bool moveable;
            public bool hasServiceDistricts;
        }

        private ActionState BuildingActionState(Entity entity, Entity prefab)
        {
            bool hasPolicy = EntityManager.HasBuffer<Game.Policies.Policy>(entity);
            bool disableable = EntityManager.HasComponent<Game.Buildings.ServiceUpgrade>(entity)
                || (hasPolicy && EntityManager.HasComponent<CityServiceUpkeep>(entity) && EntityManager.HasBuffer<Efficiency>(entity));
            bool disabled = EntityManager.TryGetComponent(entity, out Building building) && BuildingUtils.CheckOption(building, BuildingOption.Inactive);
            bool emptiable = hasPolicy && prefab != Entity.Null
                && EntityManager.TryGetComponent(prefab, out GarbageFacilityData garbage) && garbage.m_LongTermStorage;
            bool emptying = EntityManager.TryGetComponent(entity, out Building b2) && BuildingUtils.CheckOption(b2, BuildingOption.Empty);
            bool moveable = EntityManager.HasComponent<Static>(entity) && !EntityManager.HasComponent<Native>(entity)
                && !EntityManager.HasComponent<WaterPowered>(entity)
                && (!EntityManager.HasComponent<Owner>(entity) || EntityManager.HasComponent<Game.Buildings.ServiceUpgrade>(entity))
                && (prefab == Entity.Null || !EntityManager.HasComponent<SpawnableBuildingData>(prefab) || EntityManager.HasComponent<PlaceableZonedBuildingData>(prefab));
            bool hasServiceDistricts = EntityManager.HasBuffer<ServiceDistrict>(entity);
            return new ActionState { disableable = disableable, disabled = disabled, emptiable = emptiable, emptying = emptying, moveable = moveable, hasServiceDistricts = hasServiceDistricts };
        }

        // ------------------------------------------------------------------ building actions

        private BridgeResponse HandleBuildingAction(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            if (!TryResolveBuilding(request, out Entity building, out error))
            {
                return error;
            }
            request.Query.TryGetValue("action", out string action);
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(building).m_Prefab;
            ActionState state = BuildingActionState(building, prefab);
            string policyName;
            bool active;
            switch ((action ?? "").ToLowerInvariant())
            {
                case "disable":
                case "enable":
                    if (!state.disableable)
                    {
                        return BridgeResponse.Error(409, "this building cannot be switched off (not a city service building)");
                    }
                    policyName = "Out of Service";
                    active = action.Equals("disable", StringComparison.OrdinalIgnoreCase);
                    break;
                case "empty":
                case "stopempty":
                    if (!state.emptiable)
                    {
                        return BridgeResponse.Error(409, "only long-term garbage storage (landfills) can be emptied");
                    }
                    policyName = "Empty";
                    active = action.Equals("empty", StringComparison.OrdinalIgnoreCase);
                    break;
                default:
                    return BridgeResponse.Error(400, "provide ?action=disable|enable|empty|stopEmpty");
            }
            Entity policy = FindPolicy(policyName);
            if (policy == Entity.Null)
            {
                return BridgeResponse.Error(500, $"policy prefab '{policyName}' not found");
            }
            World.GetOrCreateSystemManaged<PoliciesUISystem>().SetPolicy(building, policy, active, 0f);
            return BridgeResponse.Json(new
            {
                building = EntityRefOf(building),
                prefab = PrefabNameOfEntity(building),
                action,
                policy = policyName,
                active,
                note = "applied through PoliciesUISystem.SetPolicy like the building panel; the flag updates on the next simulation tick",
            });
        }

        // ------------------------------------------------------------------ upgrades

        private BridgeResponse GetBuildingUpgrades(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            if (!TryResolveBuilding(request, out Entity building, out error))
            {
                return error;
            }
            Entity ownerPrefab = EntityManager.GetComponentData<PrefabRef>(building).m_Prefab;
            PrefabSystem prefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            var installedPrefabs = new Dictionary<Entity, Entity>();
            if (EntityManager.TryGetBuffer(building, true, out DynamicBuffer<InstalledUpgrade> installed))
            {
                for (int i = 0; i < installed.Length; i++)
                {
                    Entity up = installed[i].m_Upgrade;
                    if (EntityManager.TryGetComponent(up, out PrefabRef upRef))
                    {
                        installedPrefabs[upRef.m_Prefab] = up;
                    }
                }
            }
            var list = new List<object>();
            foreach (Entity upgradePrefab in UpgradePrefabsFor(ownerPrefab))
            {
                ServiceUpgradeData data = EntityManager.GetComponentData<ServiceUpgradeData>(upgradePrefab);
                bool isExtension = EntityManager.TryGetComponent(upgradePrefab, out BuildingExtensionData ext);
                bool isInstalled = installedPrefabs.TryGetValue(upgradePrefab, out Entity installedEntity);
                list.Add(new
                {
                    name = PrefabNameOf(prefabSystem, upgradePrefab),
                    cost = data.m_UpgradeCost,
                    locked = IsLocked(upgradePrefab),
                    installed = isInstalled,
                    installedEntity = isInstalled ? EntityRefOf(installedEntity) : null,
                    placement = isExtension && !ext.m_External ? "fixed (inside the lot)" : "beside the lot (choose side 0-3)",
                    forbidMultiple = data.m_ForbidMultiple,
                });
            }
            return BridgeResponse.Json(new
            {
                building = EntityRefOf(building),
                prefab = PrefabNameOf(prefabSystem, ownerPrefab),
                upgrades = list,
                note = "install with /building/upgrades/install?entity=&name=; remove an installed upgrade with /build/demolish on installedEntity",
            });
        }

        private List<Entity> UpgradePrefabsFor(Entity ownerPrefab)
        {
            var result = new List<Entity>();
            using (EntityQuery query = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<ServiceUpgradeData>(), ComponentType.ReadOnly<ServiceUpgradeBuilding>()))
            using (NativeArray<Entity> prefabs = query.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity p in prefabs)
                {
                    DynamicBuffer<ServiceUpgradeBuilding> owners = EntityManager.GetBuffer<ServiceUpgradeBuilding>(p, true);
                    for (int i = 0; i < owners.Length; i++)
                    {
                        if (owners[i].m_Building == ownerPrefab)
                        {
                            result.Add(p);
                            break;
                        }
                    }
                }
            }
            return result;
        }

        private BridgeResponse HandleInstallUpgrade(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            if (!TryResolveBuilding(request, out Entity building, out error))
            {
                return error;
            }
            if (!request.Query.TryGetValue("name", out string name) || string.IsNullOrWhiteSpace(name))
            {
                return BridgeResponse.Error(400, "provide ?name=<upgrade prefab from /building/upgrades>");
            }
            Entity ownerPrefab = EntityManager.GetComponentData<PrefabRef>(building).m_Prefab;
            PrefabSystem prefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            Entity upgradePrefab = UpgradePrefabsFor(ownerPrefab)
                .FirstOrDefault(p => string.Equals(PrefabNameOf(prefabSystem, p), name, StringComparison.OrdinalIgnoreCase));
            if (upgradePrefab == Entity.Null)
            {
                return BridgeResponse.Error(404, $"'{name}' is not an upgrade of {PrefabNameOf(prefabSystem, ownerPrefab)}; list them with /building/upgrades");
            }
            if (IsLocked(upgradePrefab) && !IsForced(request))
            {
                return BridgeResponse.Error(409, $"upgrade '{name}' is locked (milestone or development tree)");
            }
            ServiceUpgradeData upgradeData = EntityManager.GetComponentData<ServiceUpgradeData>(upgradePrefab);
            if (upgradeData.m_ForbidMultiple && EntityManager.TryGetBuffer(building, true, out DynamicBuffer<InstalledUpgrade> installed))
            {
                for (int i = 0; i < installed.Length; i++)
                {
                    if (EntityManager.TryGetComponent(installed[i].m_Upgrade, out PrefabRef r) && r.m_Prefab == upgradePrefab)
                    {
                        return BridgeResponse.Error(409, $"'{name}' is already installed");
                    }
                }
            }

            Game.Objects.Transform owner = EntityManager.GetComponentData<Game.Objects.Transform>(building);
            float3 position;
            quaternion rotation;
            int side = -1;
            if (EntityManager.TryGetComponent(upgradePrefab, out BuildingExtensionData ext) && !ext.m_External)
            {
                // Fixed-position extension: same as CreateDefinitions' upgrade path.
                position = ObjectUtils.LocalToWorld(owner, ext.m_Position);
                rotation = owner.m_Rotation;
            }
            else
            {
                // Mirrors ObjectToolSystem.SnapJob's OwnerSide snapping (CheckSnapLine).
                if (!request.TryGetInt("side", out side) || side < 0 || side > 3)
                {
                    return BridgeResponse.Error(400, "this upgrade sits beside the lot: provide ?side=0..3 (optional &offset= meters along that side)");
                }
                BuildingData ownerLot = EntityManager.GetComponentData<BuildingData>(ownerPrefab);
                BuildingData upgradeLot = EntityManager.GetComponentData<BuildingData>(upgradePrefab);
                int2 lotSize = ownerLot.m_LotSize + upgradeLot.m_LotSize.y;
                Quad2 quad = BuildingUtils.CalculateCorners(owner, lotSize).xz;
                Line2 line;
                switch (side)
                {
                    case 0: line = new Line2(quad.a, quad.b); break;
                    case 1: line = new Line2(quad.b, quad.c); break;
                    case 2: line = new Line2(quad.c, quad.d); break;
                    default: line = new Line2(quad.d, quad.a); break;
                }
                float length = math.distance(line.a, line.b);
                request.TryGetFloat("offset", out float offset);
                float parity = ((upgradeLot.m_LotSize.x - upgradeLot.m_LotSize.y) & 1) != 0 ? 4f : 0f;
                float t = MathUtils.Snap(length * 0.5f + offset + parity, 8f) - parity;
                t = math.clamp(t, 0f, length);
                position = new float3(0f, owner.m_Position.y, 0f);
                position.xz = MathUtils.Position(line, t / math.max(length, 0.001f));
                float2 direction = math.mul(math.mul(owner.m_Rotation, quaternion.RotateY(side * math.PI / 2f)), new float3(0f, 0f, 1f)).xz;
                rotation = ToolUtils.CalculateRotation(direction);
            }

            BridgeToolSystem tool = World.GetOrCreateSystemManaged<BridgeToolSystem>();
            if (!tool.TryQueueServiceUpgrade(upgradePrefab, prefabSystem.GetPrefab<PrefabBase>(upgradePrefab), building, position, rotation, request))
            {
                return BridgeResponse.Error(409, "another build operation is in progress, retry shortly");
            }
            return null;
        }

        // ------------------------------------------------------------------ move

        private BridgeResponse HandleMoveBuilding(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            if (!TryResolveBuilding(request, out Entity building, out error))
            {
                return error;
            }
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(building).m_Prefab;
            ActionState state = BuildingActionState(building, prefab);
            if (!state.moveable)
            {
                return BridgeResponse.Error(409, "this building cannot be moved (zoned/growable, water-powered or part of another building)");
            }
            if (!request.TryGetFloat("x", out float x) || !request.TryGetFloat("z", out float z))
            {
                return BridgeResponse.Error(400, "provide ?x=&z= (and optional rotation= degrees)");
            }
            Game.Objects.Transform current = EntityManager.GetComponentData<Game.Objects.Transform>(building);
            quaternion rotation = request.TryGetFloat("rotation", out float deg) ? quaternion.RotateY(math.radians(deg)) : current.m_Rotation;
            TerrainHeightData heights = World.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData();
            float3 position = new float3(x, 0f, z);
            position.y = TerrainUtils.SampleHeight(ref heights, position);
            BridgeToolSystem tool = World.GetOrCreateSystemManaged<BridgeToolSystem>();
            PrefabSystem prefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            if (!tool.TryQueueMove(building, prefab, prefabSystem.GetPrefab<PrefabBase>(prefab), position, rotation, request))
            {
                return BridgeResponse.Error(409, "another build operation is in progress, retry shortly");
            }
            return null;
        }

        // ------------------------------------------------------------------ service districts

        private List<object> ServiceDistrictsOf(Entity building)
        {
            if (!EntityManager.TryGetBuffer(building, true, out DynamicBuffer<ServiceDistrict> buffer))
            {
                return null;
            }
            NameSystem names = World.GetOrCreateSystemManaged<NameSystem>();
            var list = new List<object>();
            for (int i = 0; i < buffer.Length; i++)
            {
                Entity d = buffer[i].m_District;
                list.Add(new { district = EntityRefOf(d), name = EntityManager.Exists(d) ? LabelOf(names, d) : null });
            }
            return list;
        }

        private BridgeResponse HandleServiceDistricts(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            if (!TryResolveBuilding(request, out Entity building, out error))
            {
                return error;
            }
            if (!EntityManager.HasBuffer<ServiceDistrict>(building))
            {
                return BridgeResponse.Error(409, "this building has no service district setting (only city service buildings do)");
            }
            if (request.Path.EndsWith("/set", StringComparison.Ordinal) && request.Query.TryGetValue("district", out string raw) && !string.IsNullOrWhiteSpace(raw))
            {
                if (!TryParseEntityRef(raw, out Entity district) || !EntityManager.Exists(district) || !EntityManager.HasComponent<District>(district))
                {
                    return BridgeResponse.Error(404, $"'{raw}' is not a district (see /districts)");
                }
                bool remove = request.TryGetBool("remove", out bool r) && r;
                DynamicBuffer<ServiceDistrict> buffer = EntityManager.GetBuffer<ServiceDistrict>(building);
                int existing = -1;
                for (int i = 0; i < buffer.Length; i++)
                {
                    if (buffer[i].m_District == district)
                    {
                        existing = i;
                    }
                }
                if (remove && existing >= 0)
                {
                    buffer.RemoveAt(existing);
                }
                else if (!remove && existing < 0)
                {
                    buffer.Add(new ServiceDistrict { m_District = district });
                }
                World.GetOrCreateSystemManaged<SelectedInfoUISystem>().RequestUpdate();
            }
            return BridgeResponse.Json(new
            {
                building = EntityRefOf(building),
                prefab = PrefabNameOfEntity(building),
                serviceDistricts = ServiceDistrictsOf(building),
                note = "empty list = the building serves the whole city; with districts it serves only those",
            });
        }

        // ------------------------------------------------------------------ milestones

        private BridgeResponse GetMilestones(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            PrefabSystem prefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            CitySystem citySystem = World.GetOrCreateSystemManaged<CitySystem>();
            MilestoneSystem milestoneSystem = World.GetOrCreateSystemManaged<MilestoneSystem>();
            var unlocks = new Dictionary<Entity, List<string>>();
            using (NativeArray<Entity> prefabs = UnlockRequirementQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity p in prefabs)
                {
                    DynamicBuffer<UnlockRequirement> reqs = EntityManager.GetBuffer<UnlockRequirement>(p, true);
                    for (int i = 0; i < reqs.Length; i++)
                    {
                        Entity target = reqs[i].m_Prefab;
                        if (target == Entity.Null || !EntityManager.HasComponent<MilestoneData>(target))
                        {
                            continue;
                        }
                        if (!unlocks.TryGetValue(target, out List<string> list))
                        {
                            unlocks[target] = list = new List<string>();
                        }
                        string n = PrefabNameOf(prefabSystem, p);
                        if (!list.Contains(n))
                        {
                            list.Add(n);
                        }
                    }
                }
            }
            var milestones = new List<(int index, object item)>();
            using (EntityQuery query = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<MilestoneData>()))
            using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity m in entities)
                {
                    MilestoneData d = EntityManager.GetComponentData<MilestoneData>(m);
                    unlocks.TryGetValue(m, out List<string> u);
                    milestones.Add((d.m_Index, new
                    {
                        index = d.m_Index,
                        name = PrefabNameOf(prefabSystem, m),
                        reached = !IsLocked(m),
                        xpRequired = d.m_XpRequried,
                        reward = d.m_Reward,
                        devTreePoints = d.m_DevTreePoints,
                        mapTiles = d.m_MapTiles,
                        loanLimit = d.m_LoanLimit,
                        unlocks = u == null ? null : u.Take(40).ToList(),
                        unlockCount = u?.Count ?? 0,
                    }));
                }
            }
            return BridgeResponse.Json(new
            {
                totalXP = citySystem.XP,
                lastMilestoneXP = milestoneSystem.lastRequiredXP,
                nextMilestoneXP = milestoneSystem.nextRequiredXP,
                xpToNext = math.max(0, milestoneSystem.nextRequiredXP - citySystem.XP),
                milestones = milestones.OrderBy(m => m.index).Select(m => m.item).ToList(),
                note = "XP comes from population growth, happiness and building services; each milestone pays reward money and grants development points and map tiles",
            });
        }

        // ------------------------------------------------------------------ climate

        private BridgeResponse GetClimate(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            ClimateSystem climate = World.GetOrCreateSystemManaged<ClimateSystem>();
            float2 wind = climate.wind;
            float bearing = (math.degrees(math.atan2(wind.x, wind.y)) + 360f) % 360f;
            string[] compass = { "north", "north-east", "east", "south-east", "south", "south-west", "west", "north-west" };
            return BridgeResponse.Json(new
            {
                season = climate.currentSeasonName,
                yearProgress = Math.Round((float)climate.currentDate, 3),
                temperature = Math.Round((float)climate.temperature, 1),
                averageTemperature = Math.Round(climate.averageTemperature, 1),
                freezingTemperature = Math.Round(climate.freezingTemperature, 1),
                seasonTemperature = Math.Round(climate.seasonTemperature, 1),
                precipitation = Math.Round((float)climate.precipitation, 2),
                cloudiness = Math.Round((float)climate.cloudiness, 2),
                raining = climate.isRaining,
                snowing = climate.isSnowing,
                wind = new
                {
                    x = Math.Round(wind.x, 4),
                    z = Math.Round(wind.y, 4),
                    blowsTowards = compass[(int)math.round(bearing / 45f) % 8],
                    bearingDegrees = Math.Round(bearing),
                },
                note = "wind carries air pollution 'blowsTowards' (+x east, +z north): keep homes upwind of industry. " +
                       "Cold seasons raise power/heating demand; wind turbine output follows wind strength.",
            });
        }

        // ------------------------------------------------------------------ chirper

        private BridgeResponse GetChirps(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            int limit = request.TryGetInt("limit", out int l) ? math.clamp(l, 1, 200) : 30;
            ChirperUISystem chirper = World.GetOrCreateSystemManaged<ChirperUISystem>();
            NameSystem names = World.GetOrCreateSystemManaged<NameSystem>();
            uint now = World.GetOrCreateSystemManaged<SimulationSystem>().frameIndex;
            var dictionary = GameManager.instance?.localizationManager?.activeDictionary;
            var chirps = new List<(uint frame, Entity entity)>();
            using (EntityQuery query = EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Chirp>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            }))
            using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity c in entities)
                {
                    Chirp chirp = EntityManager.GetComponentData<Chirp>(c);
                    chirps.Add((chirp.m_CreationFrame, c));
                }
            }
            var result = new List<object>();
            var topics = new Dictionary<string, int>();
            foreach (var (frame, c) in chirps.OrderByDescending(x => x.frame))
            {
                Chirp chirp = EntityManager.GetComponentData<Chirp>(c);
                string topic = PrefabNameOfEntity(c);
                if (topic != null)
                {
                    topics[topic] = topics.TryGetValue(topic, out int n) ? n + 1 : 1;
                }
                if (result.Count >= limit)
                {
                    continue;
                }
                string messageId = chirper.GetMessageID(c);
                string text = null;
                if (dictionary != null && !string.IsNullOrEmpty(messageId) && dictionary.TryGetValue(messageId, out string raw))
                {
                    var links = new List<string>();
                    if (EntityManager.TryGetBuffer(c, true, out DynamicBuffer<ChirpEntity> buffer))
                    {
                        for (int i = 0; i < buffer.Length; i++)
                        {
                            Entity target = buffer[i].m_Entity;
                            links.Add(EntityManager.Exists(target) ? LabelOf(names, target) : "?");
                        }
                    }
                    int next = 0;
                    text = Regex.Replace(raw, @"\{[A-Za-z_0-9]+\}", m => next < links.Count ? links[next++] : m.Value);
                }
                result.Add(new
                {
                    topic,
                    text,
                    messageId,
                    sender = EntityManager.Exists(chirp.m_Sender) ? LabelOf(names, chirp.m_Sender) : null,
                    likes = chirp.m_Likes,
                    hoursAgo = Math.Round((now - frame) * 24.0 / FramesPerDay, 1),
                });
            }
            return BridgeResponse.Json(new
            {
                total = chirps.Count,
                topics = topics.OrderByDescending(kv => kv.Value).Select(kv => new { topic = kv.Key, count = kv.Value }).ToList(),
                chirps = result,
                note = "topics counts all stored chirps by type (e.g. NoFreeHomes, NoInternet, HighCrime): the most frequent are what residents miss",
            });
        }

        // ------------------------------------------------------------------ tourism

        private BridgeResponse GetTourism(BridgeRequest request)
        {
            if (!TryGetCity(out Entity city, out BridgeResponse error))
            {
                return error;
            }
            CityStatisticsSystem stats = World.GetOrCreateSystemManaged<CityStatisticsSystem>();
            object tourism = EntityManager.TryGetComponent(city, out Tourism t) ? DescribeValue(t) : null;
            int hotels = 0;
            int freeRooms = 0;
            using (EntityQuery query = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Game.Companies.LodgingProvider>()))
            using (NativeArray<Game.Companies.LodgingProvider> lodging = query.ToComponentDataArray<Game.Companies.LodgingProvider>(Allocator.Temp))
            {
                foreach (var lp in lodging)
                {
                    hotels++;
                    freeRooms += lp.m_FreeRooms;
                }
            }
            return BridgeResponse.Json(new
            {
                tourism,
                tourists = stats.GetStatisticValue(StatisticType.TouristCount),
                hotels,
                freeRooms,
                note = "attractiveness rises with parks, landmarks and signature buildings; tourists need hotels (commercial lodging) and transit from outside connections",
            });
        }

        // ------------------------------------------------------------------ happiness

        private BridgeResponse GetHappinessFactors(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            CitizenHappinessSystem happiness = World.GetOrCreateSystemManaged<CitizenHappinessSystem>();
            Entity parametersEntity;
            using (EntityQuery q = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<HappinessFactorParameterData>()))
            {
                if (q.IsEmptyIgnoreFilter)
                {
                    return BridgeResponse.Error(503, "happiness parameters not loaded yet");
                }
                parametersEntity = q.GetSingletonEntity();
            }
            DynamicBuffer<HappinessFactorParameterData> parameters = EntityManager.GetBuffer<HappinessFactorParameterData>(parametersEntity, true);
            FieldInfo depsField = typeof(CitizenHappinessSystem).GetField("m_LastDeps", BindingFlags.NonPublic | BindingFlags.Instance);
            FieldInfo factorsField = typeof(CitizenHappinessSystem).GetField("m_HappinessFactors", BindingFlags.NonPublic | BindingFlags.Instance);
            if (factorsField == null)
            {
                return BridgeResponse.Error(500, "CitizenHappinessSystem layout changed (m_HappinessFactors not found)");
            }
            if (depsField != null)
            {
                ((Unity.Jobs.JobHandle)depsField.GetValue(happiness)).Complete();
            }
            NativeArray<int4> factors = (NativeArray<int4>)factorsField.GetValue(happiness);
            int count = (int)CitizenHappinessSystem.HappinessFactor.Count;
            var list = new List<(float value, object item)>();
            for (int f = 0; f < count && f < parameters.Length; f++)
            {
                int4 sum = 0;
                for (int frame = 0; frame < 16; frame++)
                {
                    int idx = f + 27 * frame;
                    if (idx < factors.Length)
                    {
                        sum += factors[idx];
                    }
                }
                Entity lockedEntity = parameters[f].m_LockedEntity;
                bool locked = lockedEntity != Entity.Null && IsLocked(lockedEntity);
                float value = locked || sum.y <= 0 ? 0f : sum.x / (2f * sum.y) - parameters[f].m_BaseLevel;
                list.Add((value, new
                {
                    factor = ((CitizenHappinessSystem.HappinessFactor)f).ToString(),
                    value = Math.Round(value, 1),
                    locked,
                }));
            }
            return BridgeResponse.Json(new
            {
                factors = list.OrderBy(x => x.value).Select(x => x.item).ToList(),
                note = "same numbers as the game's happiness info panel: negative factors pull citizen happiness down, sorted worst first",
            });
        }

        // ------------------------------------------------------------------ achievements

        private BridgeResponse GetAchievements(BridgeRequest request)
        {
            Type platformType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("Colossal.PSI.Common.PlatformManager", false))
                .FirstOrDefault(t => t != null);
            object platform = platformType?.GetProperty("instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (platform == null)
            {
                return BridgeResponse.Error(503, "platform manager not available");
            }
            var list = new List<object>();
            if (platformType.GetMethod("EnumerateAchievements", Type.EmptyTypes)?.Invoke(platform, null) is System.Collections.IEnumerable items)
            {
                foreach (object a in items)
                {
                    Type at = a.GetType();
                    object Prop(string n) => at.GetProperty(n)?.GetValue(a);
                    list.Add(new
                    {
                        name = Prop("internalName"),
                        achieved = Prop("achieved"),
                        incremental = Prop("isIncremental"),
                        progress = Prop("progress"),
                        maxProgress = Prop("maxProgress"),
                    });
                }
            }
            bool enabled = platformType.GetProperty("achievementsEnabled")?.GetValue(platform) as bool? ?? false;
            int mods = World.GetOrCreateSystemManaged<CityConfigurationSystem>().usedMods.Count;
            return BridgeResponse.Json(new
            {
                achievementsEnabled = enabled && mods == 0,
                modsInUse = mods,
                achievements = list,
                note = mods > 0 ? "the game disables achievement unlocking while mods are used; progress is shown for reference" : null,
            });
        }

        // ------------------------------------------------------------------ life paths

        private BridgeResponse HandleLifePath(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            LifePathEventSystem lifePath = World.GetOrCreateSystemManaged<LifePathEventSystem>();
            if (request.Path.EndsWith("/set", StringComparison.Ordinal) && (request.Query.TryGetValue("follow", out string followRaw) || request.Query.TryGetValue("unfollow", out followRaw)))
            {
                bool follow = request.Query.ContainsKey("follow");
                if (!TryParseEntityRef(followRaw, out Entity citizen) || !EntityManager.Exists(citizen) || !EntityManager.HasComponent<Citizen>(citizen))
                {
                    return BridgeResponse.Error(404, $"'{followRaw}' is not a citizen (citizen ids: /building/detail on a home, then on its household)");
                }
                if (follow)
                {
                    lifePath.FollowCitizen(citizen);
                }
                else
                {
                    lifePath.UnfollowCitizen(citizen);
                }
            }
            NameSystem names = World.GetOrCreateSystemManaged<NameSystem>();
            ChirperUISystem chirper = World.GetOrCreateSystemManaged<ChirperUISystem>();
            var dictionary = GameManager.instance?.localizationManager?.activeDictionary;
            var followed = new List<object>();
            using (EntityQuery query = EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Citizen>(), ComponentType.ReadOnly<Followed>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            }))
            using (NativeArray<Entity> citizens = query.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity c in citizens)
                {
                    var events = new List<object>();
                    if (EntityManager.TryGetBuffer(c, true, out DynamicBuffer<LifePathEntry> entries))
                    {
                        for (int i = entries.Length - 1; i >= 0 && events.Count < 10; i--)
                        {
                            Entity e = entries[i].m_Entity;
                            if (!EntityManager.Exists(e) || EntityManager.HasComponent<Deleted>(e))
                            {
                                continue;
                            }
                            string text = null;
                            if (EntityManager.HasComponent<Chirp>(e))
                            {
                                string id = chirper.GetMessageID(e);
                                if (dictionary != null && !string.IsNullOrEmpty(id))
                                {
                                    dictionary.TryGetValue(id, out text);
                                }
                            }
                            events.Add(new { type = PrefabNameOfEntity(e), text });
                        }
                    }
                    Citizen data = EntityManager.GetComponentData<Citizen>(c);
                    followed.Add(new
                    {
                        citizen = EntityRefOf(c),
                        name = LabelOf(names, c),
                        happiness = data.Happiness,
                        health = data.m_Health,
                        education = data.GetEducationLevel(),
                        events,
                    });
                }
            }
            return BridgeResponse.Json(new
            {
                followed,
                note = "follow a citizen with ?follow=index:version (home -> Buildings.Renter household -> Citizens.HouseholdCitizen via /building/detail); max followed is set by the game",
            });
        }

        // ------------------------------------------------------------------ disasters & shelters

        private BridgeResponse GetDisasters(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            var events = new List<object>();
            using (EntityQuery query = EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Events.Event>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            }))
            using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity e in entities)
                {
                    if (EntityManager.HasComponent<Game.Citizens.CoordinatedMeeting>(e))
                    {
                        continue; // citizens' group outings (visit attractions, travel), not incidents
                    }
                    object position = null;
                    int targets = 0;
                    if (EntityManager.TryGetBuffer(e, true, out DynamicBuffer<Game.Events.TargetElement> te))
                    {
                        targets = te.Length;
                        for (int i = 0; i < te.Length && position == null; i++)
                        {
                            if (EntityManager.TryGetComponent(te[i].m_Entity, out Game.Objects.Transform tt))
                            {
                                position = new { x = Math.Round(tt.m_Position.x), z = Math.Round(tt.m_Position.z) };
                            }
                        }
                    }
                    if (EntityManager.TryGetComponent(e, out Game.Events.WeatherPhenomenon wp))
                    {
                        position = new { x = Math.Round(wp.m_PhenomenonPosition.x), z = Math.Round(wp.m_PhenomenonPosition.z), radius = Math.Round(wp.m_PhenomenonRadius) };
                    }
                    events.Add(new { entity = EntityRefOf(e), type = PrefabNameOfEntity(e), position, targets });
                }
            }
            int inDanger;
            using (EntityQuery q = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Game.Events.InDanger>(), ComponentType.ReadOnly<Building>()))
            {
                inDanger = q.CalculateEntityCount();
            }
            var shelters = new List<object>();
            using (EntityQuery q = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Game.Buildings.EmergencyShelter>(), ComponentType.ReadOnly<Game.Objects.Transform>()))
            using (NativeArray<Entity> entities = q.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity s in entities)
                {
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(s).m_Prefab;
                    int capacity = EntityManager.TryGetComponent(prefab, out EmergencyShelterData sd) ? sd.m_ShelterCapacity : 0;
                    int sheltered = EntityManager.TryGetBuffer(s, true, out DynamicBuffer<Occupant> occ) ? occ.Length : 0;
                    float3 p = EntityManager.GetComponentData<Game.Objects.Transform>(s).m_Position;
                    shelters.Add(new { entity = EntityRefOf(s), prefab = PrefabNameOfEntity(s), x = Math.Round(p.x), z = Math.Round(p.z), sheltered, capacity });
                }
            }
            return BridgeResponse.Json(new
            {
                events,
                buildingsInDanger = inDanger,
                shelters,
                note = "events lists active city events (weather phenomena like tornados with position/radius, fires, accidents). " +
                       "Citizens evacuate to emergency shelters automatically; the early disaster warning system gives them time.",
            });
        }

        // ------------------------------------------------------------------ terraforming

        private BridgeResponse HandleTerraform(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            request.Query.TryGetValue("mode", out string mode);
            mode = (mode ?? "level").ToLowerInvariant();
            TerraformingType type;
            switch (mode)
            {
                case "raise":
                case "lower":
                    type = TerraformingType.Shift;
                    break;
                case "level":
                    type = TerraformingType.Level;
                    break;
                case "soften":
                    type = TerraformingType.Soften;
                    break;
                default:
                    return BridgeResponse.Error(400, "provide ?mode=level|raise|lower|soften");
            }
            if (!request.TryGetFloat("x1", out float x1) || !request.TryGetFloat("z1", out float z1))
            {
                return BridgeResponse.Error(400, "provide ?x1=&z1= (optional x2/z2 for a stroke line, size, strength, height, frames)");
            }
            float x2 = request.TryGetFloat("x2", out float vx2) ? vx2 : x1;
            float z2 = request.TryGetFloat("z2", out float vz2) ? vz2 : z1;
            float size = request.TryGetFloat("size", out float s) ? math.clamp(s, 10f, 1000f) : 60f;
            float strength = request.TryGetFloat("strength", out float st) ? math.clamp(st, 0.01f, 1f) : 0.5f;
            int frames = request.TryGetInt("frames", out int fr) ? math.clamp(fr, 1, 600) : 60;
            if (mode == "lower")
            {
                strength = -strength;
            }

            PrefabSystem prefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            Entity toolPrefab = Entity.Null;
            PrefabBase toolPrefabBase = null;
            using (EntityQuery query = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<TerraformingData>(), ComponentType.ReadOnly<PrefabData>()))
            using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity e in entities)
                {
                    if (prefabSystem.TryGetPrefab(EntityManager.GetComponentData<PrefabData>(e), out PrefabBase p)
                        && p is TerraformingPrefab tp && tp.m_Type == type && tp.m_Target == TerraformingTarget.Height)
                    {
                        toolPrefab = e;
                        toolPrefabBase = p;
                        break;
                    }
                }
            }
            if (toolPrefab == Entity.Null)
            {
                return BridgeResponse.Error(404, $"no height terraforming tool of type {type}");
            }
            if (IsLocked(toolPrefab) && !IsForced(request))
            {
                return BridgeResponse.Error(409, $"terraforming tool '{toolPrefabBase.name}' is locked");
            }

            TerrainHeightData heights = World.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData();
            float3 start = new float3(x1, 0f, z1);
            start.y = TerrainUtils.SampleHeight(ref heights, start);
            float3 end = new float3(x2, 0f, z2);
            end.y = TerrainUtils.SampleHeight(ref heights, end);
            float3 target = start;
            if (request.TryGetFloat("height", out float h))
            {
                target.y = h;
            }

            BridgeTerraformToolSystem tool = World.GetOrCreateSystemManaged<BridgeTerraformToolSystem>();
            Entity brush = tool.DefaultBrush();
            if (brush == Entity.Null)
            {
                return BridgeResponse.Error(500, "no terraforming brush prefab found");
            }
            if (!tool.TryQueue(toolPrefab, toolPrefabBase, brush, start, end, size, strength, target, frames, request))
            {
                return BridgeResponse.Error(409, "a terraforming stroke is already running, retry shortly");
            }
            return null;
        }
    }
}
