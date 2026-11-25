using System.Collections.Generic;
using UnityEngine;
using RTS.Buildings;
using RTS.Combat;
using RTS.Economy;
using RTS.Entities;
using RTS.Units;

namespace RTS.Core
{
    /// <summary>
    /// Zero-allocation central registry for active RTS scene objects plus a fast 2D spatial hash
    /// for combat aggro and crowd queries. Replaces expensive per-frame FindObjectsByType scans.
    /// </summary>
    public static class EntityRegistry
    {
        public static readonly List<RtsEntity> AllEntities = new List<RtsEntity>(128);
        public static readonly List<UnitController> AllUnits = new List<UnitController>(128);
        public static readonly List<WorkerController> AllWorkers = new List<WorkerController>(64);
        public static readonly List<BuildingController> AllBuildings = new List<BuildingController>(64);
        public static readonly List<ResourceNode> AllResourceNodes = new List<ResourceNode>(1024);
        public static readonly List<ResourceNode> AllMineralVeins = new List<ResourceNode>(64);
        public static readonly List<CombatTestDummy> AllTestDummies = new List<CombatTestDummy>(16);
        private static readonly Dictionary<int, ResourceNode> ResourceNodesByNetworkId = new Dictionary<int, ResourceNode>(1024);

        // 2D spatial hash for fast O(1) nearby-entity queries (rebuilt at most once per frame when queried)
        private const float SpatialCellSize = 10f;
        private const float InvSpatialCellSize = 1f / SpatialCellSize;
        private static readonly Dictionary<long, List<RtsEntity>> EntitySpatialBuckets = new Dictionary<long, List<RtsEntity>>(256);
        private static readonly Stack<List<RtsEntity>> BucketPool = new Stack<List<RtsEntity>>(256);
        private static readonly List<long> ActiveBucketKeys = new List<long>(256);
        private static int spatialHashFrame = -1;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            AllEntities.Clear();
            AllUnits.Clear();
            AllWorkers.Clear();
            AllBuildings.Clear();
            AllResourceNodes.Clear();
            AllMineralVeins.Clear();
            AllTestDummies.Clear();
            ResourceNodesByNetworkId.Clear();
            EntitySpatialBuckets.Clear();
            BucketPool.Clear();
            ActiveBucketKeys.Clear();
            spatialHashFrame = -1;
        }

        public static void RegisterEntity(RtsEntity entity)
        {
            if (entity == null) return;
            if (!AllEntities.Contains(entity)) AllEntities.Add(entity);

            if (entity is UnitController u)
            {
                if (!AllUnits.Contains(u)) AllUnits.Add(u);
                if (u is WorkerController w && !AllWorkers.Contains(w)) AllWorkers.Add(w);
            }
            else if (entity is BuildingController b)
            {
                if (!AllBuildings.Contains(b)) AllBuildings.Add(b);
            }
            else if (entity is CombatTestDummy d)
            {
                if (!AllTestDummies.Contains(d)) AllTestDummies.Add(d);
            }

            spatialHashFrame = -1;
        }

        public static void UnregisterEntity(RtsEntity entity)
        {
            if (entity == null) return;
            SwapRemove(AllEntities, entity);

            if (entity is UnitController u)
            {
                SwapRemove(AllUnits, u);
                if (u is WorkerController w) SwapRemove(AllWorkers, w);
            }
            else if (entity is BuildingController b)
            {
                SwapRemove(AllBuildings, b);
            }
            else if (entity is CombatTestDummy d)
            {
                SwapRemove(AllTestDummies, d);
            }

            spatialHashFrame = -1;
        }

        public static void RegisterResourceNode(ResourceNode node)
        {
            if (node == null) return;
            if (!AllResourceNodes.Contains(node)) AllResourceNodes.Add(node);
            if ((node.ResourceType == ResourceType.Iron || node.ResourceType == ResourceType.Gold) &&
                !AllMineralVeins.Contains(node))
            {
                AllMineralVeins.Add(node);
            }
            if (node.NetworkNodeId >= 0)
            {
                ResourceNodesByNetworkId[node.NetworkNodeId] = node;
            }
        }

        public static void RegisterResourceNodeNetworkId(ResourceNode node, int networkNodeId)
        {
            if (node == null || networkNodeId < 0) return;
            ResourceNodesByNetworkId[networkNodeId] = node;
        }

        public static ResourceNode GetResourceNodeByNetworkId(int networkNodeId)
        {
            if (networkNodeId < 0) return null;
            return ResourceNodesByNetworkId.TryGetValue(networkNodeId, out var node) ? node : null;
        }

        public static void UnregisterResourceNode(ResourceNode node)
        {
            if (node == null) return;
            SwapRemove(AllResourceNodes, node);
            SwapRemove(AllMineralVeins, node);
            if (node.NetworkNodeId >= 0 &&
                ResourceNodesByNetworkId.TryGetValue(node.NetworkNodeId, out var existing) &&
                existing == node)
            {
                ResourceNodesByNetworkId.Remove(node.NetworkNodeId);
            }
        }

        /// <summary>
        /// Appends all living RtsEntities whose position lies within cells overlapping
        /// [center - radius, center + radius]. Rebuilds the spatial hash at most once per Unity frame.
        /// </summary>
        public static void QueryEntitiesInRadius(Vector3 center, float radius, List<RtsEntity> outResults)
        {
            outResults.Clear();
            EnsureSpatialHashCurrent();

            // Pad slightly so large building colliders whose center sits just outside radius are still found
            float padded = radius + 4f;
            int minCx = Mathf.FloorToInt((center.x - padded) * InvSpatialCellSize);
            int maxCx = Mathf.FloorToInt((center.x + padded) * InvSpatialCellSize);
            int minCz = Mathf.FloorToInt((center.z - padded) * InvSpatialCellSize);
            int maxCz = Mathf.FloorToInt((center.z + padded) * InvSpatialCellSize);

            for (int cz = minCz; cz <= maxCz; cz++)
            {
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    if (EntitySpatialBuckets.TryGetValue(PackKey(cx, cz), out var bucket))
                    {
                        for (int i = 0; i < bucket.Count; i++)
                        {
                            var e = bucket[i];
                            if (e != null && e.IsAlive) outResults.Add(e);
                        }
                    }
                }
            }
        }

        private static void EnsureSpatialHashCurrent()
        {
            int frame = Time.frameCount;
            if (spatialHashFrame == frame) return;
            spatialHashFrame = frame;

            for (int i = 0; i < ActiveBucketKeys.Count; i++)
            {
                long k = ActiveBucketKeys[i];
                if (EntitySpatialBuckets.TryGetValue(k, out var list))
                {
                    list.Clear();
                    BucketPool.Push(list);
                }
            }
            EntitySpatialBuckets.Clear();
            ActiveBucketKeys.Clear();

            for (int i = AllEntities.Count - 1; i >= 0; i--)
            {
                var e = AllEntities[i];
                if (e == null)
                {
                    SwapRemoveAt(AllEntities, i);
                    continue;
                }
                if (!e.IsAlive) continue;

                Vector3 p = e.transform.position;
                int cx = Mathf.FloorToInt(p.x * InvSpatialCellSize);
                int cz = Mathf.FloorToInt(p.z * InvSpatialCellSize);
                long key = PackKey(cx, cz);

                if (!EntitySpatialBuckets.TryGetValue(key, out var bucket))
                {
                    bucket = BucketPool.Count > 0 ? BucketPool.Pop() : new List<RtsEntity>(8);
                    EntitySpatialBuckets[key] = bucket;
                    ActiveBucketKeys.Add(key);
                }
                bucket.Add(e);
            }
        }

        private static long PackKey(int cx, int cz)
        {
            return ((long)cx << 32) ^ (uint)cz;
        }

        private static void SwapRemove<T>(List<T> list, T item) where T : class
        {
            int idx = list.IndexOf(item);
            if (idx >= 0) SwapRemoveAt(list, idx);
        }

        private static void SwapRemoveAt<T>(List<T> list, int idx)
        {
            int last = list.Count - 1;
            if (idx != last) list[idx] = list[last];
            list.RemoveAt(last);
        }
    }
}
