using System.Collections.Generic;
using UnityEngine;
using RTS.Buildings;
using RTS.Data;
using RTS.Economy;
using RTS.Pathfinding;

#if UNITY_EDITOR
using UnityEditor;
#endif

namespace RTS.Core
{
    /// <summary>
    /// Procedural RTS map generator for a full 1v1 game scene:
    /// - Places starter trees near each Town Center (10 wood, 1 worker slot — matching existing tree rules).
    /// - Places Iron veins at home, natural-expansion, and midfield distances.
    /// - Places fewer Gold veins strictly far away from BOTH Town Centers along the contested central
    ///   neutral band so players must expand and fight over Gold.
    /// - Populates dense forest groves and scattered lone trees across the map while avoiding overlap
    ///   with Town Centers, veins, and other trees.
    /// Supports deterministic seeds, optional 180-degree fairness mirroring, Editor generation, and
    /// optional runtime regeneration on Play.
    /// </summary>
    public class ProceduralMapGenerator : MonoBehaviour
    {
        [Header("Seed & Mode")]
        [Tooltip("0 picks a fresh random seed on each generation; any non-zero value is reproducible.")]
        [SerializeField] private int seed = 0;
        [SerializeField] private int lastUsedSeed = 0;
        [Tooltip("If true, clears and regenerates a fresh procedural map every time Play starts.")]
        [SerializeField] private bool regenerateOnPlay = false;
        [Tooltip("Mirrors resource zones 180 degrees around the map center for balanced 1v1 matches.")]
        [SerializeField] private bool mirrorForFairness = true;

        [Header("Prefabs & Hierarchy")]
        [SerializeField] private GameObject treePrefab;
        [SerializeField] private GameObject ironVeinPrefab;
        [SerializeField] private GameObject goldVeinPrefab;
        [SerializeField] private Transform resourceParent;

        [Header("Map Dimensions")]
        [Tooltip("Half-width/length of the ground plane (e.g. 120 for a 240x240 plane).")]
        [SerializeField] private float mapHalfExtent = 120f;
        [SerializeField] private float edgeMargin = 8f;
        [SerializeField] private float veinSpawnY = 0.5f;
        [SerializeField] private float treeSpawnY = 2f;

        [Header("Iron Veins (Plentiful, Near-to-Mid Map & Outer Corners)")]
        [Tooltip("Safe home iron veins per player (placed near each Town Center).")]
        [SerializeField] private int homeIronPerPlayer = 4;
        [SerializeField] private float homeIronMinDist = 19f;
        [SerializeField] private float homeIronMaxDist = 34f;
        [Tooltip("Natural expansion iron veins per player (mid-distance).")]
        [SerializeField] private int expansionIronPerPlayer = 4;
        [SerializeField] private float expansionIronMinDist = 45f;
        [SerializeField] private float expansionIronMaxDist = 82f;
        [Tooltip("Midfield iron pairs (total = pairs * 2).")]
        [SerializeField] private int midfieldIronPairs = 2;
        [Tooltip("Neutral-corner iron pairs placed in the NW & SE corners (total = pairs * 2).")]
        [SerializeField] private int cornerIronPairs = 2;
        [SerializeField] private float minIronSpacing = 12f;

        [Header("Gold Veins (Scarce & Contested — Far From Both TCs)")]
        [Tooltip("Central contested gold pairs along the equidistant neutral corridor (total = pairs * 2).")]
        [SerializeField] private int centralGoldPairs = 2;
        [Tooltip("Flank & corner contested gold pairs stretching into the NW & SE corners (total = pairs * 2).")]
        [SerializeField] private int flankGoldPairs = 3;
        [Tooltip("Minimum distance from BOTH Town Centers so Gold cannot spawn near either base.")]
        [SerializeField] private float minGoldDistanceFromAnyTC = 88f;
        [Tooltip("Maximum distance offset along the TC-to-TC axis so Gold stays in the contested middle zone.")]
        [SerializeField] private float goldNeutralBandHalfWidth = 20f;
        [SerializeField] private float minGoldSpacing = 16f;

        [Header("Trees & Forests (10 Wood, 1 Worker Slot — Full Map Coverage)")]
        [Tooltip("Starter trees placed in a reachable crescent near each Town Center.")]
        [SerializeField] private int starterTreesPerTC = 14;
        [SerializeField] private float starterTreeMinDist = 14f;
        [SerializeField] private float starterTreeMaxDist = 23f;
        [Tooltip("Grid divisions per axis for full-map stratified forests (e.g. 7 -> 7x7 = 49 cells covering all 4 corners).")]
        [SerializeField] private int forestGridSize = 7;
        [SerializeField] private int treesPerForestMin = 11;
        [SerializeField] private int treesPerForestMax = 16;
        [SerializeField] private float forestClusterRadius = 9.5f;
        [SerializeField] private float forestTreeMinSpacing = 1.65f;
        [SerializeField] private float minForestDistanceFromTC = 24f;
        [Tooltip("Scattered lone tree pairs across the full square map (total = scatteredTreePairs * 2).")]
        [SerializeField] private int scatteredTreePairs = 60;

        public int LastUsedSeed => lastUsedSeed;

        private readonly List<Vector2> townCenters = new List<Vector2>();
        private readonly List<Vector2> majorNodes = new List<Vector2>();
        private readonly List<Vector2> allTrees = new List<Vector2>();
        private System.Random rng;

        private int spawnedIronCount;
        private int spawnedGoldCount;
        private int spawnedTreeCount;
        private int nextNetworkNodeId;

        private void Start()
        {
            if (regenerateOnPlay)
            {
                GenerateMap();
            }
        }

        [ContextMenu("Regenerate Procedural Map")]
        public void RegenerateFromContextMenu()
        {
            GenerateMap();
        }

        /// <summary>
        /// Clears any previously generated resources under <see cref="resourceParent"/> and
        /// procedurally generates starter trees, Iron veins, contested Gold veins, forests, and scattered trees.
        /// Works both in Edit Mode (instantiating prefab instances) and Play Mode.
        /// </summary>
        public void GenerateMap(int? overrideSeed = null, Vector2? explicitTc0 = null, Vector2? explicitTc1 = null)
        {
            int chosenSeed = overrideSeed ?? seed;
            if (chosenSeed == 0)
            {
                chosenSeed = System.Environment.TickCount ^ System.Guid.NewGuid().GetHashCode();
                if (chosenSeed == 0) chosenSeed = 1337;
            }

            lastUsedSeed = chosenSeed;
            rng = new System.Random(chosenSeed);

            EnsureResourceParent();
            ClearGeneratedResources();

            townCenters.Clear();
            majorNodes.Clear();
            allTrees.Clear();
            spawnedIronCount = 0;
            spawnedGoldCount = 0;
            spawnedTreeCount = 0;
            nextNetworkNodeId = 0;

            if (explicitTc0.HasValue && explicitTc1.HasValue)
            {
                // Deterministic multiplayer path: ignore any scene/runtime buildings so Host & Client
                // produce 100% identical resource positions and NetworkNodeIds regardless of join order.
                townCenters.Add(explicitTc0.Value);
                townCenters.Add(explicitTc1.Value);
                majorNodes.Add(explicitTc0.Value);
                majorNodes.Add(explicitTc1.Value);
            }
            else
            {
                CollectExistingBuildings();
            }

            // Determine TC pair for symmetric / contested calculations
            Vector2 tc0 = townCenters.Count > 0 ? townCenters[0] : new Vector2(-84f, -84f);
            Vector2 tc1 = townCenters.Count > 1 ? townCenters[1] : -tc0;

            // 1. Contested Gold veins FIRST so they claim prime neutral-zone real estate
            SpawnContestedGoldVeins(tc0, tc1);

            // 2. Iron veins (home, natural expansion, midfield)
            SpawnIronVeins(tc0, tc1);

            // 3. Starter woodlines near both Town Centers (keeps SpawnPoints clear)
            SpawnStarterTrees(tc0, tc1);

            // 4. Dense procedural forests & scattered trees across the rest of the map
            SpawnForests(tc0, tc1);
            SpawnScatteredTrees(tc0, tc1);

            if (Application.isPlaying)
            {
                PathfindingManager.Instance?.NotifyObstaclesChanged();
            }

            Debug.Log(
                $"[ProceduralMapGenerator] Seed {lastUsedSeed}: spawned {spawnedGoldCount} Gold veins (contested), " +
                $"{spawnedIronCount} Iron veins, {spawnedTreeCount} Trees across {mapHalfExtent * 2f:0}x{mapHalfExtent * 2f:0} map.");
        }

        public void ClearGeneratedResources()
        {
            if (resourceParent == null) return;

            for (int i = resourceParent.childCount - 1; i >= 0; i--)
            {
                var child = resourceParent.GetChild(i).gameObject;
                if (Application.isPlaying)
                {
                    // Deactivate immediately so old nodes unregister from EntityRegistry before new ones spawn
                    child.SetActive(false);
                    Destroy(child);
                }
                else
                {
                    DestroyImmediate(child);
                }
            }
        }

        private void EnsureResourceParent()
        {
            if (resourceParent != null) return;

            var existing = GameObject.Find("ResourceNodes");
            if (existing != null)
            {
                resourceParent = existing.transform;
                return;
            }

            var container = new GameObject("ResourceNodes");
            resourceParent = container.transform;
        }

        private void CollectExistingBuildings()
        {
            BuildingController player0Tc = null;
            BuildingController enemyTc = null;

            foreach (var b in FindObjectsByType<BuildingController>(FindObjectsSortMode.None))
            {
                if (b == null) continue;
                Vector2 p = new Vector2(b.transform.position.x, b.transform.position.z);
                majorNodes.Add(p);

                if (b.BuildingType == BuildingType.TownCenter)
                {
                    if (b.BelongsTo(0)) player0Tc = b;
                    else if (enemyTc == null) enemyTc = b;
                }
            }

            if (player0Tc != null) townCenters.Add(new Vector2(player0Tc.transform.position.x, player0Tc.transform.position.z));
            if (enemyTc != null) townCenters.Add(new Vector2(enemyTc.transform.position.x, enemyTc.transform.position.z));
        }

        #region Gold Veins (Scarce & Contested)

        private void SpawnContestedGoldVeins(Vector2 tc0, Vector2 tc1)
        {
            Vector2 mid = (tc0 + tc1) * 0.5f;
            Vector2 tcAxis = tc1 - tc0;
            if (tcAxis.sqrMagnitude < 1f) tcAxis = new Vector2(1f, 1f);
            Vector2 along = tcAxis.normalized;                        // SW -> NE (between bases)
            Vector2 neutralAxis = new Vector2(-along.y, along.x);     // NW <-> SE (equidistant neutral line)

            float playableExtent = mapHalfExtent - edgeMargin - 4f;

            // Central contested Gold (right in the middle battleground)
            for (int i = 0; i < centralGoldPairs; i++)
            {
                PlaceContestedGoldPair(mid, along, neutralAxis, minNeutralOffset: 12f, maxNeutralOffset: 46f, playableExtent, $"GoldVein_Center_{i}");
            }

            // Flank & deep NW/SE corner contested Gold (spread progressively from mid-flanks all the way into the NW & SE corners)
            float maxDiagonalExtent = playableExtent * 1.32f; // reaches deep into (-95,+95) and (+95,-95)
            float flankStart = 50f;
            float bandWidth = flankGoldPairs > 0 ? (maxDiagonalExtent - flankStart) / flankGoldPairs : 30f;
            for (int i = 0; i < flankGoldPairs; i++)
            {
                float bandMin = flankStart + i * bandWidth;
                float bandMax = Mathf.Min(maxDiagonalExtent, bandMin + bandWidth + 8f);
                PlaceContestedGoldPair(mid, along, neutralAxis, minNeutralOffset: bandMin, maxNeutralOffset: bandMax, playableExtent, $"GoldVein_Flank_{i}");
            }
        }

        private void PlaceContestedGoldPair(
            Vector2 mid,
            Vector2 along,
            Vector2 neutralAxis,
            float minNeutralOffset,
            float maxNeutralOffset,
            float playableExtent,
            string baseName)
        {
            for (int attempt = 0; attempt < 50; attempt++)
            {
                float neutralDist = RangeFloat(minNeutralOffset, maxNeutralOffset);
                float lateralJitter = RangeFloat(-goldNeutralBandHalfWidth, goldNeutralBandHalfWidth);

                Vector2 posA = mid + neutralAxis * neutralDist + along * lateralJitter;
                Vector2 posB = mirrorForFairness
                    ? mid - neutralAxis * neutralDist - along * lateralJitter
                    : mid - neutralAxis * RangeFloat(minNeutralOffset, maxNeutralOffset) + along * RangeFloat(-goldNeutralBandHalfWidth, goldNeutralBandHalfWidth);

                if (!IsInsidePlayable(posA, playableExtent) || !IsInsidePlayable(posB, playableExtent)) continue;
                if (!IsFarFromAllTownCenters(posA, minGoldDistanceFromAnyTC)) continue;
                if (!IsFarFromAllTownCenters(posB, minGoldDistanceFromAnyTC)) continue;
                if ((posA - posB).sqrMagnitude < minGoldSpacing * minGoldSpacing) continue;
                if (!IsMajorPositionClear(posA, minGoldSpacing) || !IsMajorPositionClear(posB, minGoldSpacing)) continue;

                SpawnVein(ResourceType.Gold, goldVeinPrefab, posA, $"{baseName}_A");
                majorNodes.Add(posA);
                SpawnVein(ResourceType.Gold, goldVeinPrefab, posB, $"{baseName}_B");
                majorNodes.Add(posB);
                return;
            }

            Debug.LogWarning($"[ProceduralMapGenerator] Could not place contested Gold pair {baseName}.");
        }

        #endregion

        #region Iron Veins (Home, Expansion, Midfield)

        private void SpawnIronVeins(Vector2 tc0, Vector2 tc1)
        {
            float playableExtent = mapHalfExtent - edgeMargin - 2f;
            Vector2 mid = (tc0 + tc1) * 0.5f;
            Vector2 inward0 = (mid - tc0).sqrMagnitude > 1f ? (mid - tc0).normalized : new Vector2(0.707f, 0.707f);
            float baseInwardAngle = Mathf.Atan2(inward0.y, inward0.x);

            // 1. Safe home Iron veins near each TC (spread evenly around the base)
            for (int i = 0; i < homeIronPerPlayer; i++)
            {
                float frac = homeIronPerPlayer > 1 ? (float)i / (homeIronPerPlayer - 1) : 0.5f;
                float sectorOffset = Mathf.Lerp(-1.85f, 1.85f, frac);
                PlaceMirroredIronPair(
                    tc0, tc1, mid,
                    minDistFromTc0: homeIronMinDist,
                    maxDistFromTc0: homeIronMaxDist,
                    preferredAngle: baseInwardAngle + sectorOffset,
                    angleSpread: 0.45f,
                    playableExtent: playableExtent,
                    label: $"IronVein_Home_{i}");
            }

            // 2. Natural expansion Iron veins at medium distance from each TC
            for (int i = 0; i < expansionIronPerPlayer; i++)
            {
                float frac = expansionIronPerPlayer > 1 ? (float)i / (expansionIronPerPlayer - 1) : 0.5f;
                float sectorOffset = Mathf.Lerp(-1.15f, 1.15f, frac);
                PlaceMirroredIronPair(
                    tc0, tc1, mid,
                    minDistFromTc0: expansionIronMinDist,
                    maxDistFromTc0: expansionIronMaxDist,
                    preferredAngle: baseInwardAngle + sectorOffset,
                    angleSpread: 0.40f,
                    playableExtent: playableExtent,
                    label: $"IronVein_Exp_{i}");
            }

            // 3. Midfield Iron veins (secondary iron deposits across the middle)
            for (int i = 0; i < midfieldIronPairs; i++)
            {
                PlaceMidfieldIronPair(mid, playableExtent, $"IronVein_Mid_{i}");
            }

            // 4. Neutral-corner Iron veins in the NW & SE corners so those outer regions are rewarding to expand into
            Vector2 tcAxis = tc1 - tc0;
            if (tcAxis.sqrMagnitude < 1f) tcAxis = new Vector2(1f, 1f);
            Vector2 along = tcAxis.normalized;
            Vector2 neutralAxis = new Vector2(-along.y, along.x);
            for (int i = 0; i < cornerIronPairs; i++)
            {
                PlaceCornerIronPair(mid, along, neutralAxis, playableExtent, $"IronVein_Corner_{i}");
            }
        }

        private void PlaceMirroredIronPair(
            Vector2 tc0,
            Vector2 tc1,
            Vector2 mid,
            float minDistFromTc0,
            float maxDistFromTc0,
            float preferredAngle,
            float angleSpread,
            float playableExtent,
            string label)
        {
            for (int attempt = 0; attempt < 50; attempt++)
            {
                float angle = attempt < 30
                    ? preferredAngle + RangeFloat(-angleSpread, angleSpread)
                    : RangeFloat(0f, Mathf.PI * 2f);
                float dist = RangeFloat(minDistFromTc0, maxDistFromTc0);

                Vector2 posA = tc0 + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * dist;
                Vector2 posB = mirrorForFairness
                    ? mid * 2f - posA
                    : tc1 + new Vector2(Mathf.Cos(angle + Mathf.PI), Mathf.Sin(angle + Mathf.PI)) * RangeFloat(minDistFromTc0, maxDistFromTc0);

                if (!IsInsidePlayable(posA, playableExtent) || !IsInsidePlayable(posB, playableExtent)) continue;
                if (!IsFarFromAllTownCenters(posA, homeIronMinDist - 2f)) continue;
                if (!IsFarFromAllTownCenters(posB, homeIronMinDist - 2f)) continue;
                if ((posA - posB).sqrMagnitude < minIronSpacing * minIronSpacing) continue;
                if (!IsMajorPositionClear(posA, minIronSpacing) || !IsMajorPositionClear(posB, minIronSpacing)) continue;

                SpawnVein(ResourceType.Iron, ironVeinPrefab, posA, $"{label}_P0");
                majorNodes.Add(posA);
                SpawnVein(ResourceType.Iron, ironVeinPrefab, posB, $"{label}_P1");
                majorNodes.Add(posB);
                return;
            }

            Debug.LogWarning($"[ProceduralMapGenerator] Could not place Iron pair {label}.");
        }

        private void PlaceMidfieldIronPair(Vector2 mid, float playableExtent, string label)
        {
            for (int attempt = 0; attempt < 60; attempt++)
            {
                float angle = RangeFloat(0f, Mathf.PI * 2f);
                float dist = RangeFloat(22f, 68f);
                Vector2 posA = mid + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * dist;
                Vector2 posB = mirrorForFairness
                    ? mid * 2f - posA
                    : mid + new Vector2(Mathf.Cos(angle + Mathf.PI), Mathf.Sin(angle + Mathf.PI)) * RangeFloat(22f, 68f);

                if (!IsInsidePlayable(posA, playableExtent) || !IsInsidePlayable(posB, playableExtent)) continue;
                if (!IsFarFromAllTownCenters(posA, 50f) || !IsFarFromAllTownCenters(posB, 50f)) continue;
                if ((posA - posB).sqrMagnitude < minIronSpacing * minIronSpacing) continue;
                if (!IsMajorPositionClear(posA, minIronSpacing) || !IsMajorPositionClear(posB, minIronSpacing)) continue;

                SpawnVein(ResourceType.Iron, ironVeinPrefab, posA, $"{label}_A");
                majorNodes.Add(posA);
                SpawnVein(ResourceType.Iron, ironVeinPrefab, posB, $"{label}_B");
                majorNodes.Add(posB);
                return;
            }
        }

        private void PlaceCornerIronPair(Vector2 mid, Vector2 along, Vector2 neutralAxis, float playableExtent, string label)
        {
            float minDiag = playableExtent * 0.58f;
            float maxDiag = playableExtent * 1.28f;

            for (int attempt = 0; attempt < 60; attempt++)
            {
                float neutralDist = RangeFloat(minDiag, maxDiag);
                float lateralOffset = RangeFloat(-38f, 38f);
                Vector2 posA = mid + neutralAxis * neutralDist + along * lateralOffset;
                Vector2 posB = mirrorForFairness
                    ? mid * 2f - posA
                    : mid - neutralAxis * RangeFloat(minDiag, maxDiag) + along * RangeFloat(-38f, 38f);

                if (!IsInsidePlayable(posA, playableExtent) || !IsInsidePlayable(posB, playableExtent)) continue;
                if (!IsFarFromAllTownCenters(posA, 58f) || !IsFarFromAllTownCenters(posB, 58f)) continue;
                if ((posA - posB).sqrMagnitude < minIronSpacing * minIronSpacing) continue;
                if (!IsMajorPositionClear(posA, minIronSpacing) || !IsMajorPositionClear(posB, minIronSpacing)) continue;

                SpawnVein(ResourceType.Iron, ironVeinPrefab, posA, $"{label}_NW");
                majorNodes.Add(posA);
                SpawnVein(ResourceType.Iron, ironVeinPrefab, posB, $"{label}_SE");
                majorNodes.Add(posB);
                return;
            }
        }

        #endregion

        #region Trees & Forests (Current Rule: 10 Wood, 1 Worker Slot)

        private void SpawnStarterTrees(Vector2 tc0, Vector2 tc1)
        {
            float playableExtent = mapHalfExtent - edgeMargin;
            Vector2 mid = (tc0 + tc1) * 0.5f;

            // Place a reachable crescent of starter trees near each TC
            SpawnStarterTreeArc(tc0, (mid - tc0).normalized, playableExtent, "P0");
            SpawnStarterTreeArc(tc1, (mid - tc1).normalized, playableExtent, "P1");
        }

        private void SpawnStarterTreeArc(Vector2 tcPos, Vector2 towardCenter, float playableExtent, string teamTag)
        {
            if (starterTreesPerTC <= 0) return;

            float inwardAngle = Mathf.Atan2(towardCenter.y, towardCenter.x);
            // Place starter woodline behind/beside the TC (away from the direct center attack lane)
            float arcCenterAngle = inwardAngle + Mathf.PI * 0.85f;
            float arcSpan = Mathf.PI * 1.15f;

            int spawned = 0;
            for (int i = 0; i < starterTreesPerTC; i++)
            {
                float frac = starterTreesPerTC > 1 ? (float)i / (starterTreesPerTC - 1) : 0.5f;
                float baseAngle = arcCenterAngle - arcSpan * 0.5f + frac * arcSpan;

                for (int attempt = 0; attempt < 25; attempt++)
                {
                    float angle = baseAngle + RangeFloat(-0.22f, 0.22f);
                    float dist = RangeFloat(starterTreeMinDist, starterTreeMaxDist);
                    Vector2 pos = tcPos + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * dist;

                    if (!IsInsidePlayable(pos, playableExtent)) continue;
                    if (!IsTreeClear(pos, minTreeSpacing: 2.2f, minMajorClearance: 5.0f)) continue;

                    SpawnTree(pos, $"StarterTree_{teamTag}_{spawned}");
                    allTrees.Add(pos);
                    spawned++;
                    break;
                }
            }
        }

        private void SpawnForests(Vector2 tc0, Vector2 tc1)
        {
            int grid = Mathf.Max(2, forestGridSize);
            float playableExtent = mapHalfExtent - edgeMargin;
            float fullSpan = playableExtent * 2f;
            float cellSize = fullSpan / grid;
            float cellMargin = Mathf.Min(forestClusterRadius * 0.55f, cellSize * 0.22f);
            Vector2 mid = (tc0 + tc1) * 0.5f;

            // Grid-stratified full-square coverage so ALL 4 quadrants & corners (including NW & SE) get dense forests
            int pairIndex = 0;
            for (int gx = 0; gx < grid; gx++)
            {
                for (int gz = 0; gz < grid; gz++)
                {
                    int mx = grid - 1 - gx;
                    int mz = grid - 1 - gz;

                    // Process each 180-degree symmetric cell pair exactly once
                    if (mirrorForFairness && (gx > mx || (gx == mx && gz > mz))) continue;

                    float minX = -playableExtent + gx * cellSize + cellMargin;
                    float maxX = -playableExtent + (gx + 1) * cellSize - cellMargin;
                    float minZ = -playableExtent + gz * cellSize + cellMargin;
                    float maxZ = -playableExtent + (gz + 1) * cellSize - cellMargin;

                    bool isCenterSelfCell = mirrorForFairness && gx == mx && gz == mz;

                    Vector2 centerA = Vector2.zero;
                    Vector2 centerB = Vector2.zero;
                    bool found = false;

                    for (int attempt = 0; attempt < 30; attempt++)
                    {
                        Vector2 candA = new Vector2(RangeFloat(minX, maxX), RangeFloat(minZ, maxZ));
                        if (!IsFarFromAllTownCenters(candA, minForestDistanceFromTC)) continue;
                        if (!IsMajorPositionClear(candA, 7.0f)) continue;

                        if (!mirrorForFairness || isCenterSelfCell)
                        {
                            centerA = candA;
                            found = true;
                            break;
                        }

                        Vector2 candB = mid * 2f - candA;
                        if (!IsFarFromAllTownCenters(candB, minForestDistanceFromTC)) continue;
                        if (!IsMajorPositionClear(candB, 7.0f)) continue;
                        if ((candA - candB).sqrMagnitude < (forestClusterRadius * 1.6f) * (forestClusterRadius * 1.6f)) continue;

                        centerA = candA;
                        centerB = candB;
                        found = true;
                        break;
                    }

                    if (!found) continue;

                    int treeCount = rng.Next(treesPerForestMin, treesPerForestMax + 1);
                    PopulateForestCluster(centerA, treeCount, playableExtent, $"Forest_{pairIndex}A");
                    if (mirrorForFairness && !isCenterSelfCell)
                    {
                        PopulateForestCluster(centerB, treeCount, playableExtent, $"Forest_{pairIndex}B");
                    }
                    pairIndex++;
                }
            }
        }

        private void PopulateForestCluster(Vector2 center, int count, float playableExtent, string label)
        {
            int spawned = 0;
            for (int t = 0; t < count; t++)
            {
                for (int attempt = 0; attempt < 25; attempt++)
                {
                    // Random point inside circle (sqrt(u) for uniform area distribution)
                    float r = Mathf.Sqrt((float)rng.NextDouble()) * forestClusterRadius;
                    float theta = RangeFloat(0f, Mathf.PI * 2f);
                    Vector2 pos = center + new Vector2(Mathf.Cos(theta) * r, Mathf.Sin(theta) * r);

                    if (!IsInsidePlayable(pos, playableExtent)) continue;
                    if (!IsFarFromAllTownCenters(pos, 18f)) continue;
                    if (!IsTreeClear(pos, forestTreeMinSpacing, minMajorClearance: 5.5f)) continue;

                    SpawnTree(pos, $"{label}_Tree_{spawned}");
                    allTrees.Add(pos);
                    spawned++;
                    break;
                }
            }
        }

        private void SpawnScatteredTrees(Vector2 tc0, Vector2 tc1)
        {
            if (scatteredTreePairs <= 0) return;

            float playableExtent = mapHalfExtent - edgeMargin;
            Vector2 mid = (tc0 + tc1) * 0.5f;

            for (int i = 0; i < scatteredTreePairs; i++)
            {
                for (int attempt = 0; attempt < 30; attempt++)
                {
                    Vector2 posA = new Vector2(
                        RangeFloat(-playableExtent, playableExtent),
                        RangeFloat(-playableExtent, playableExtent));
                    Vector2 posB = mirrorForFairness
                        ? mid * 2f - posA + new Vector2(RangeFloat(-2f, 2f), RangeFloat(-2f, 2f))
                        : new Vector2(RangeFloat(-playableExtent, playableExtent), RangeFloat(-playableExtent, playableExtent));

                    if (!IsInsidePlayable(posA, playableExtent) || !IsInsidePlayable(posB, playableExtent)) continue;
                    if (!IsFarFromAllTownCenters(posA, 18f) || !IsFarFromAllTownCenters(posB, 18f)) continue;
                    if (!IsTreeClear(posA, minTreeSpacing: 4.5f, minMajorClearance: 6.0f)) continue;
                    if (!IsTreeClear(posB, minTreeSpacing: 4.5f, minMajorClearance: 6.0f)) continue;
                    if ((posA - posB).sqrMagnitude < 25f) continue;

                    SpawnTree(posA, $"ScatteredTree_{i}A");
                    allTrees.Add(posA);
                    SpawnTree(posB, $"ScatteredTree_{i}B");
                    allTrees.Add(posB);
                    break;
                }
            }
        }

        #endregion

        #region Placement Checks & Instantiation

        private bool IsInsidePlayable(Vector2 p, float extent)
        {
            return Mathf.Abs(p.x) <= extent && Mathf.Abs(p.y) <= extent;
        }

        private bool IsFarFromAllTownCenters(Vector2 p, float minDist)
        {
            float minSq = minDist * minDist;
            for (int i = 0; i < townCenters.Count; i++)
            {
                if ((p - townCenters[i]).sqrMagnitude < minSq) return false;
            }
            return true;
        }

        private bool IsMajorPositionClear(Vector2 p, float minSpacing)
        {
            float minSq = minSpacing * minSpacing;
            for (int i = 0; i < majorNodes.Count; i++)
            {
                if ((p - majorNodes[i]).sqrMagnitude < minSq) return false;
            }
            for (int i = 0; i < allTrees.Count; i++)
            {
                if ((p - allTrees[i]).sqrMagnitude < 30.25f) return false; // >= 5.5f clearance from trees
            }
            return true;
        }

        private bool IsTreeClear(Vector2 p, float minTreeSpacing, float minMajorClearance)
        {
            float majorSq = minMajorClearance * minMajorClearance;
            for (int i = 0; i < majorNodes.Count; i++)
            {
                if ((p - majorNodes[i]).sqrMagnitude < majorSq) return false;
            }

            float treeSq = minTreeSpacing * minTreeSpacing;
            for (int i = 0; i < allTrees.Count; i++)
            {
                if ((p - allTrees[i]).sqrMagnitude < treeSq) return false;
            }

            return true;
        }

        private void SpawnVein(ResourceType type, GameObject prefab, Vector2 pos2D, string veinName)
        {
            Vector3 pos = new Vector3(pos2D.x, veinSpawnY, pos2D.y);
            GameObject go = InstantiateNode(prefab, pos);

            if (go == null)
            {
                go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                go.transform.SetParent(resourceParent, false);
                go.transform.position = pos;
                go.transform.localScale = new Vector3(2f, 2f, 2f);
                var rend = go.GetComponent<Renderer>();
                if (rend != null)
                {
                    rend.sharedMaterial = new Material(rend.sharedMaterial)
                    {
                        color = type == ResourceType.Gold
                            ? new Color(0.92f, 0.75f, 0.18f)
                            : new Color(0.45f, 0.50f, 0.56f)
                    };
                }
                var node = go.AddComponent<ResourceNode>();
                node.Configure(type, maxSlots: 4, capacity: 300, gatherRate: 1.5f);
            }

            go.name = veinName;
            var veinNode = go.GetComponent<ResourceNode>();
            if (veinNode != null) veinNode.SetNetworkNodeId(nextNetworkNodeId++);
            if (type == ResourceType.Gold) spawnedGoldCount++;
            else if (type == ResourceType.Iron) spawnedIronCount++;
        }

        private void SpawnTree(Vector2 pos2D, string treeName)
        {
            Vector3 pos = new Vector3(pos2D.x, treeSpawnY, pos2D.y);
            GameObject go = InstantiateNode(treePrefab, pos);

            if (go == null)
            {
                go = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                go.transform.SetParent(resourceParent, false);
                go.transform.position = pos;
                go.transform.localScale = new Vector3(1f, 2f, 1f);
                var node = go.AddComponent<ResourceNode>();
                node.Configure(ResourceType.Wood, maxSlots: 1, capacity: 10, gatherRate: 1f);
            }

            go.name = treeName;
            var treeNode = go.GetComponent<ResourceNode>();
            if (treeNode != null) treeNode.SetNetworkNodeId(nextNetworkNodeId++);
            spawnedTreeCount++;
        }

        private GameObject InstantiateNode(GameObject prefab, Vector3 position)
        {
            if (prefab == null) return null;

#if UNITY_EDITOR
            if (!Application.isPlaying)
            {
                var inst = (GameObject)PrefabUtility.InstantiatePrefab(prefab, resourceParent);
                if (inst != null)
                {
                    inst.transform.position = position;
                    inst.transform.rotation = Quaternion.identity;
                    return inst;
                }
            }
#endif
            return Instantiate(prefab, position, Quaternion.identity, resourceParent);
        }

        private float RangeFloat(float min, float max)
        {
            return min + (float)rng.NextDouble() * (max - min);
        }

        #endregion
    }
}
