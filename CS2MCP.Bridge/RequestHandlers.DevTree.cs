using System;
using System.Collections.Generic;
using Game.City;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;

namespace CS2MCP
{
    /// <summary>
    /// Development tree (the "progression" skill tree paid with development
    /// points from milestones). Listing mirrors DevTreeUISystem's bindings;
    /// purchasing goes through DevTreeSystem.Purchase - the same call the
    /// game UI's "purchaseNode" trigger makes - so cost, service lock and
    /// requirement checks and the Unlock event are the game's own.
    /// </summary>
    public sealed partial class RequestHandlers
    {
        private EntityQuery m_DevTreeNodeQuery;
        private bool m_DevTreeNodeQueryCreated;
        private EntityQuery m_UnlockRequirementQuery;
        private bool m_UnlockRequirementQueryCreated;

        private EntityQuery DevTreeNodeQuery
        {
            get
            {
                if (!m_DevTreeNodeQueryCreated)
                {
                    m_DevTreeNodeQuery = EntityManager.CreateEntityQuery(
                        ComponentType.ReadOnly<DevTreeNodeData>(),
                        ComponentType.ReadOnly<PrefabData>());
                    m_DevTreeNodeQueryCreated = true;
                }
                return m_DevTreeNodeQuery;
            }
        }

        private EntityQuery UnlockRequirementQuery
        {
            get
            {
                if (!m_UnlockRequirementQueryCreated)
                {
                    m_UnlockRequirementQuery = EntityManager.CreateEntityQuery(
                        ComponentType.ReadOnly<UnlockRequirement>(),
                        ComponentType.ReadOnly<PrefabData>());
                    m_UnlockRequirementQueryCreated = true;
                }
                return m_UnlockRequirementQuery;
            }
        }

        /// <summary>node entity -> names of prefabs whose unlock requires that node.</summary>
        private Dictionary<Entity, List<string>> BuildDevTreeUnlockMap(PrefabSystem prefabSystem)
        {
            var map = new Dictionary<Entity, List<string>>();
            using (NativeArray<Entity> prefabs = UnlockRequirementQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity prefabEntity in prefabs)
                {
                    DynamicBuffer<UnlockRequirement> reqs = EntityManager.GetBuffer<UnlockRequirement>(prefabEntity, isReadOnly: true);
                    for (int i = 0; i < reqs.Length; i++)
                    {
                        Entity target = reqs[i].m_Prefab;
                        if (target == Entity.Null || !EntityManager.HasComponent<DevTreeNodeData>(target))
                        {
                            continue;
                        }
                        if (!map.TryGetValue(target, out List<string> list))
                        {
                            list = new List<string>();
                            map[target] = list;
                        }
                        string name = prefabSystem.TryGetPrefab(EntityManager.GetComponentData<PrefabData>(prefabEntity), out PrefabBase prefab)
                            ? prefab.name
                            : prefabEntity.ToString();
                        if (!list.Contains(name))
                        {
                            list.Add(name);
                        }
                    }
                }
            }
            return map;
        }

        private string PrefabNameOf(PrefabSystem prefabSystem, Entity prefabEntity)
        {
            if (prefabEntity == Entity.Null || !EntityManager.HasComponent<PrefabData>(prefabEntity))
            {
                return null;
            }
            return prefabSystem.TryGetPrefab(EntityManager.GetComponentData<PrefabData>(prefabEntity), out PrefabBase prefab)
                ? prefab.name
                : null;
        }

        /// <summary>
        /// Why DevTreeSystem.Purchase would refuse this node right now, or null
        /// if it would succeed. Mirrors the checks in DevTreeSystem.Purchase.
        /// </summary>
        private string DevTreePurchaseBlocker(PrefabSystem prefabSystem, Entity node, int points)
        {
            DevTreeNodeData data = EntityManager.GetComponentData<DevTreeNodeData>(node);
            if (!IsLocked(node))
            {
                return "already unlocked";
            }
            if (data.m_Service != Entity.Null && IsLocked(data.m_Service))
            {
                return $"service '{PrefabNameOf(prefabSystem, data.m_Service)}' is still locked (needs a milestone)";
            }
            if (EntityManager.HasBuffer<DevTreeNodeRequirement>(node))
            {
                DynamicBuffer<DevTreeNodeRequirement> reqs = EntityManager.GetBuffer<DevTreeNodeRequirement>(node, isReadOnly: true);
                bool any = false;
                bool met = false;
                var missing = new List<string>();
                for (int i = 0; i < reqs.Length; i++)
                {
                    if (reqs[i].m_Node == Entity.Null)
                    {
                        continue;
                    }
                    any = true;
                    if (!IsLocked(reqs[i].m_Node))
                    {
                        met = true;
                        break;
                    }
                    missing.Add(PrefabNameOf(prefabSystem, reqs[i].m_Node));
                }
                if (any && !met)
                {
                    return "requires one of these nodes first: " + string.Join(", ", missing);
                }
            }
            if (data.m_Cost > points)
            {
                return $"costs {data.m_Cost} development points, only {points} available";
            }
            return null;
        }

        private BridgeResponse GetDevTree(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }

            request.Query.TryGetValue("service", out string serviceFilter);
            bool lockedOnly = request.TryGetBool("lockedOnly", out bool lo) && lo;

            PrefabSystem prefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            DevTreeSystem devTree = World.GetOrCreateSystemManaged<DevTreeSystem>();
            int points = devTree.points;
            Dictionary<Entity, List<string>> unlockMap = BuildDevTreeUnlockMap(prefabSystem);

            var services = new Dictionary<string, object>();
            var nodes = new List<object>();
            int purchasableCount = 0;

            using (NativeArray<Entity> entities = DevTreeNodeQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity node in entities)
                {
                    if (!prefabSystem.TryGetPrefab(EntityManager.GetComponentData<PrefabData>(node), out DevTreeNodePrefab prefab))
                    {
                        continue;
                    }
                    DevTreeNodeData data = EntityManager.GetComponentData<DevTreeNodeData>(node);
                    string serviceName = PrefabNameOf(prefabSystem, data.m_Service) ?? "(none)";
                    if (!string.IsNullOrEmpty(serviceFilter)
                        && serviceName.IndexOf(serviceFilter, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    bool locked = IsLocked(node);
                    if (lockedOnly && !locked)
                    {
                        continue;
                    }

                    if (!services.ContainsKey(serviceName))
                    {
                        services[serviceName] = new
                        {
                            name = serviceName,
                            locked = data.m_Service != Entity.Null && IsLocked(data.m_Service),
                        };
                    }

                    var requires = new List<string>();
                    if (EntityManager.HasBuffer<DevTreeNodeRequirement>(node))
                    {
                        DynamicBuffer<DevTreeNodeRequirement> reqs = EntityManager.GetBuffer<DevTreeNodeRequirement>(node, isReadOnly: true);
                        for (int i = 0; i < reqs.Length; i++)
                        {
                            string reqName = PrefabNameOf(prefabSystem, reqs[i].m_Node);
                            if (reqName != null)
                            {
                                requires.Add(reqName);
                            }
                        }
                    }

                    string blocker = locked ? DevTreePurchaseBlocker(prefabSystem, node, points) : null;
                    bool purchasable = locked && blocker == null;
                    if (purchasable)
                    {
                        purchasableCount++;
                    }

                    unlockMap.TryGetValue(node, out List<string> unlocks);
                    nodes.Add(new
                    {
                        name = prefab.name,
                        service = serviceName,
                        cost = data.m_Cost,
                        unlocked = !locked,
                        purchasable,
                        blockedBecause = blocker,
                        requiresAnyOf = requires,
                        unlocks = unlocks ?? new List<string>(),
                        column = prefab.m_HorizontalPosition,
                        row = prefab.m_VerticalPosition,
                    });
                }
            }

            return BridgeResponse.Json(new
            {
                points,
                purchasableNow = purchasableCount,
                note = "buy with /city/devtree/purchase?name=<node name>; a node needs its service unlocked (milestone), " +
                       "at least one of requiresAnyOf already unlocked, and cost <= points. 'unlocks' lists the prefabs " +
                       "(buildings, roads, policies...) that wait for the node.",
                stalenessWarning = LockStalenessWarning,
                services = services.Values,
                nodes,
            });
        }

        private BridgeResponse HandleDevTreePurchase(BridgeRequest request)
        {
            if (!TryGetCity(out _, out BridgeResponse error))
            {
                return error;
            }
            if (!request.Query.TryGetValue("name", out string nodeName) || string.IsNullOrEmpty(nodeName))
            {
                return BridgeResponse.Error(400, "provide ?name=<node name from /city/devtree>");
            }

            PrefabSystem prefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            DevTreeSystem devTree = World.GetOrCreateSystemManaged<DevTreeSystem>();

            using (NativeArray<Entity> entities = DevTreeNodeQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity node in entities)
                {
                    if (!prefabSystem.TryGetPrefab(EntityManager.GetComponentData<PrefabData>(node), out DevTreeNodePrefab prefab)
                        || !string.Equals(prefab.name, nodeName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    int before = devTree.points;
                    string blocker = DevTreePurchaseBlocker(prefabSystem, node, before);
                    if (blocker != null)
                    {
                        return BridgeResponse.Error(409, $"cannot buy '{prefab.name}': {blocker}");
                    }

                    devTree.Purchase(node);
                    int after = devTree.points;
                    if (after == before)
                    {
                        return BridgeResponse.Error(409,
                            $"the game refused to buy '{prefab.name}' (points unchanged at {before})");
                    }

                    return BridgeResponse.Json(new
                    {
                        purchased = prefab.name,
                        cost = before - after,
                        pointsBefore = before,
                        pointsAfter = after,
                        note = "the unlock is applied at the end of this frame; its buildings show locked=false " +
                               "in cs2_find_prefabs once the simulation has ticked",
                    });
                }
            }

            return BridgeResponse.Error(404, $"unknown development tree node '{nodeName}'; list names via /city/devtree");
        }
    }
}
