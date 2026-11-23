using System.Collections.Generic;
using UnityEngine;
using RTS.Buildings;
using RTS.Pathfinding;

namespace RTS.Economy
{
    /// <summary>
    /// Spawns map-wide resource nodes at the beginning of the game:
    /// - Iron and Gold veins spread evenly across angular sectors of the map.
    /// - Dense tree clusters (forests) plus scattered lone trees across the map.
    /// Avoids overlapping the Town Center, existing buildings, and other resource nodes.
    /// </summary>
    public class ResourceVeinSpawner : MonoBehaviour
    {
        [Header("Prefabs")]
        [SerializeField] private GameObject ironVeinPrefab;
        [SerializeField] private GameObject goldVeinPrefab;
        [SerializeField] private GameObject treePrefab;
        [SerializeField] private Transform veinParent;

        [Header("Iron & Gold Veins")]
        [SerializeField] private int ironVeinCount = 4;
        [SerializeField] private int goldVeinCount = 4;
        [Tooltip("Half-width/length of the spawnable map area (Ground is 100x100 -> +/-50).")]
        [SerializeField] private float mapHalfExtent = 42f;
        [Tooltip("Minimum distance from the Town Center for map-spread veins.")]
        [SerializeField] private float minDistanceFromTownCenter = 18f;
        [Tooltip("Minimum distance between any two veins / major nodes.")]
        [SerializeField] private float minSpacingBetweenNodes = 10f;
        [Tooltip("Y height at which boulder veins sit so they look half-embedded in the ground.")]
        [SerializeField] private float veinSpawnY = 0.5f;

        [Header("Forests & Trees")]
        [Tooltip("Number of dense tree clusters (forests) spread across the map.")]
        [SerializeField] private int forestCount = 6;
        [SerializeField] private int treesPerForestMin = 6;
        [SerializeField] private int treesPerForestMax = 9;
        [Tooltip("Extra individual trees scattered across the map.")]
        [SerializeField] private int scatteredTreeCount = 12;
        [Tooltip("Minimum distance from Town Center for forest centers.")]
        [SerializeField] private float minForestDistanceFromTC = 19f;
        [Tooltip("Spacing between adjacent trees inside a forest cluster.")]
        [SerializeField] private float forestTreeMinSpacing = 1.65f;
        [SerializeField] private float forestClusterRadius = 5.5f;
        [SerializeField] private float treeSpawnY = 2f;

        private readonly List<Vector2> majorNodeCenters = new List<Vector2>();
        private readonly List<Vector2> allTreeCenters = new List<Vector2>();

        private void Start()
        {
            SpawnMapResources();
        }

        public void SpawnMapResources()
        {
            majorNodeCenters.Clear();
            allTreeCenters.Clear();

            Vector2 tcCenter = Vector2.zero;
            foreach (var b in FindObjectsByType<BuildingController>(FindObjectsSortMode.None))
            {
                if (b == null) continue;
                Vector2 p = new Vector2(b.transform.position.x, b.transform.position.z);
                majorNodeCenters.Add(p);
                if (b.BuildingType == Data.BuildingType.TownCenter) tcCenter = p;
            }
            foreach (var n in FindObjectsByType<ResourceNode>(FindObjectsSortMode.None))
            {
                if (n == null) continue;
                Vector2 p = new Vector2(n.transform.position.x, n.transform.position.z);
                if (n.ResourceType == ResourceType.Wood)
                    allTreeCenters.Add(p);
                else
                    majorNodeCenters.Add(p);
            }

            if (veinParent == null)
            {
                var existing = GameObject.Find("ResourceNodes");
                veinParent = existing != null ? existing.transform : new GameObject("ResourceNodes").transform;
            }

            // 1. Spawn Iron & Gold veins first so they get prime spread-out spots
            SpawnVeinsOfType(ResourceType.Iron, ironVeinPrefab, ironVeinCount, tcCenter);
            SpawnVeinsOfType(ResourceType.Gold, goldVeinPrefab, goldVeinCount, tcCenter);

            // 2. Spawn dense forest clusters + scattered trees across the map
            SpawnForests(tcCenter);
            SpawnScatteredTrees(tcCenter);

            PathfindingManager.Instance?.NotifyObstaclesChanged();
        }

        private void SpawnVeinsOfType(ResourceType type, GameObject prefab, int count, Vector2 tcCenter)
        {
            if (count <= 0) return;

            float sectorAngle = (Mathf.PI * 2f) / count;
            float baseOffset = type == ResourceType.Iron ? 0f : sectorAngle * 0.5f;

            for (int i = 0; i < count; i++)
            {
                bool placed = false;
                for (int attempt = 0; attempt < 30; attempt++)
                {
                    float angle = attempt < 15
                        ? baseOffset + i * sectorAngle + Random.Range(-sectorAngle * 0.35f, sectorAngle * 0.35f)
                        : Random.Range(0f, Mathf.PI * 2f);

                    float radius = Random.Range(minDistanceFromTownCenter, mapHalfExtent);
                    Vector2 pos2D = new Vector2(
                        Mathf.Clamp(Mathf.Cos(angle) * radius, -mapHalfExtent, mapHalfExtent),
                        Mathf.Clamp(Mathf.Sin(angle) * radius, -mapHalfExtent, mapHalfExtent));

                    if ((pos2D - tcCenter).sqrMagnitude < minDistanceFromTownCenter * minDistanceFromTownCenter)
                        continue;

                    if (!IsMajorPositionClear(pos2D)) continue;

                    SpawnSingleVein(type, prefab, new Vector3(pos2D.x, veinSpawnY, pos2D.y), $"{type}Vein_{i}");
                    majorNodeCenters.Add(pos2D);
                    placed = true;
                    break;
                }

                if (!placed)
                {
                    Debug.LogWarning($"[ResourceVeinSpawner] Could not find free spot for {type}Vein_{i}.");
                }
            }
        }

        private void SpawnForests(Vector2 tcCenter)
        {
            if (treePrefab == null || forestCount <= 0) return;

            float sectorAngle = (Mathf.PI * 2f) / forestCount;
            float forestExtent = mapHalfExtent - 3f;

            for (int f = 0; f < forestCount; f++)
            {
                // Pick an open center for this forest cluster
                bool foundCenter = false;
                Vector2 center = Vector2.zero;
                for (int attempt = 0; attempt < 25; attempt++)
                {
                    float angle = attempt < 12
                        ? f * sectorAngle + Random.Range(-sectorAngle * 0.35f, sectorAngle * 0.35f)
                        : Random.Range(0f, Mathf.PI * 2f);
                    float dist = Random.Range(minForestDistanceFromTC, forestExtent);
                    Vector2 cand = new Vector2(
                        Mathf.Clamp(Mathf.Cos(angle) * dist, -forestExtent, forestExtent),
                        Mathf.Clamp(Mathf.Sin(angle) * dist, -forestExtent, forestExtent));

                    if ((cand - tcCenter).sqrMagnitude < minForestDistanceFromTC * minForestDistanceFromTC)
                        continue;
                    if (!IsFarFromMajorNodes(cand, 6.5f)) continue;

                    center = cand;
                    foundCenter = true;
                    break;
                }

                if (!foundCenter) continue;

                int count = Random.Range(treesPerForestMin, treesPerForestMax + 1);
                int spawned = 0;
                for (int t = 0; t < count; t++)
                {
                    for (int attempt = 0; attempt < 25; attempt++)
                    {
                        // Cluster closely around forest center (organic grove)
                        Vector2 offset = Random.insideUnitCircle * forestClusterRadius;
                        Vector2 pos2D = center + offset;

                        if (Mathf.Abs(pos2D.x) > mapHalfExtent || Mathf.Abs(pos2D.y) > mapHalfExtent) continue;
                        if ((pos2D - tcCenter).sqrMagnitude < 13f * 13f) continue;
                        if (!IsTreePositionClear(pos2D, forestTreeMinSpacing, minMajorClearance: 4.0f)) continue;

                        SpawnSingleTree(new Vector3(pos2D.x, treeSpawnY, pos2D.y), $"Forest{f}_Tree_{spawned}");
                        allTreeCenters.Add(pos2D);
                        spawned++;
                        break;
                    }
                }
            }
        }

        private void SpawnScatteredTrees(Vector2 tcCenter)
        {
            if (treePrefab == null || scatteredTreeCount <= 0) return;

            for (int i = 0; i < scatteredTreeCount; i++)
            {
                for (int attempt = 0; attempt < 25; attempt++)
                {
                    Vector2 pos2D = new Vector2(
                        Random.Range(-mapHalfExtent, mapHalfExtent),
                        Random.Range(-mapHalfExtent, mapHalfExtent));

                    if ((pos2D - tcCenter).sqrMagnitude < 14f * 14f) continue;
                    if (!IsTreePositionClear(pos2D, minTreeSpacing: 3.5f, minMajorClearance: 4.5f)) continue;

                    SpawnSingleTree(new Vector3(pos2D.x, treeSpawnY, pos2D.y), $"ScatteredTree_{i}");
                    allTreeCenters.Add(pos2D);
                    break;
                }
            }
        }

        private bool IsMajorPositionClear(Vector2 pos2D)
        {
            float minSq = minSpacingBetweenNodes * minSpacingBetweenNodes;
            for (int i = 0; i < majorNodeCenters.Count; i++)
            {
                if ((pos2D - majorNodeCenters[i]).sqrMagnitude < minSq) return false;
            }
            for (int i = 0; i < allTreeCenters.Count; i++)
            {
                if ((pos2D - allTreeCenters[i]).sqrMagnitude < 25f) return false;
            }

            var hits = Physics.OverlapSphere(new Vector3(pos2D.x, 1f, pos2D.y), 2.2f, ~0, QueryTriggerInteraction.Collide);
            for (int i = 0; i < hits.Length; i++)
            {
                if (hits[i].GetComponentInParent<BuildingController>() != null) return false;
                if (hits[i].GetComponentInParent<ResourceNode>() != null) return false;
            }

            return true;
        }

        private bool IsFarFromMajorNodes(Vector2 pos2D, float minDist)
        {
            float minSq = minDist * minDist;
            for (int i = 0; i < majorNodeCenters.Count; i++)
            {
                if ((pos2D - majorNodeCenters[i]).sqrMagnitude < minSq) return false;
            }
            return true;
        }

        private bool IsTreePositionClear(Vector2 pos2D, float minTreeSpacing, float minMajorClearance)
        {
            if (!IsFarFromMajorNodes(pos2D, minMajorClearance)) return false;

            float treeMinSq = minTreeSpacing * minTreeSpacing;
            for (int i = 0; i < allTreeCenters.Count; i++)
            {
                if ((pos2D - allTreeCenters[i]).sqrMagnitude < treeMinSq) return false;
            }

            var hits = Physics.OverlapSphere(new Vector3(pos2D.x, 1f, pos2D.y), 0.9f, ~0, QueryTriggerInteraction.Collide);
            for (int i = 0; i < hits.Length; i++)
            {
                if (hits[i].GetComponentInParent<BuildingController>() != null) return false;
                if (hits[i].GetComponentInParent<ResourceNode>() != null) return false;
            }

            return true;
        }

        private void SpawnSingleVein(ResourceType type, GameObject prefab, Vector3 position, string veinName)
        {
            GameObject go;
            if (prefab != null)
            {
                go = Instantiate(prefab, position, Quaternion.identity, veinParent);
            }
            else
            {
                go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                go.transform.SetParent(veinParent, false);
                go.transform.position = position;
                go.transform.localScale = new Vector3(2f, 2f, 2f);
                var rend = go.GetComponent<Renderer>();
                if (rend != null)
                {
                    rend.material.color = type == ResourceType.Gold
                        ? new Color(0.92f, 0.75f, 0.18f)
                        : new Color(0.45f, 0.50f, 0.56f);
                }
                var node = go.AddComponent<ResourceNode>();
                node.Configure(type, maxSlots: 4, capacity: 300, gatherRate: 1.5f);
            }

            go.name = veinName;
        }

        private void SpawnSingleTree(Vector3 position, string treeName)
        {
            var go = Instantiate(treePrefab, position, Quaternion.identity, veinParent);
            go.name = treeName;
        }
    }
}
