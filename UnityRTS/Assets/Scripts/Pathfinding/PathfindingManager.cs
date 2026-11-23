using System.Collections.Generic;
using UnityEngine;
using RTS.Buildings;
using RTS.Data;
using RTS.Economy;
using RTS.Units;

namespace RTS.Pathfinding
{
    /// <summary>
    /// Central scene manager for gridless Visibility Graph A* pathfinding around static obstacles
    /// (constructed buildings, active resource nodes/trees, and custom PathObstacles).
    /// Unbuilt construction sites have no collision until finished.
    /// Units pass freely through other units and only pathfind around static world obstacles.
    /// Auto-creates itself on first use via <see cref="GetOrCreate"/> so existing scenes work out of the box.
    /// </summary>
    public class PathfindingManager : MonoBehaviour
    {
        public static PathfindingManager Instance { get; private set; }

        [Header("Obstacle Sync")]
        [Tooltip("Periodic safety sync interval (seconds) to catch moved or newly spawned obstacles.")]
        [SerializeField] private float syncInterval = 0.5f;
        [Tooltip("Default unit radius used for prebuilding the static visibility cache.")]
        [SerializeField] private float defaultAgentRadius = 0.5f;

        [Header("Approach Spreading")]
        [Tooltip("Soft preference for distinct perimeter spots when multiple workers build/gather at the same building.")]
        [SerializeField] private float approachCrowdingPenalty = 3.0f;

        [Header("Debug Visualization")]
        [SerializeField] private bool drawObstacleGizmos = true;
        [SerializeField] private bool drawGraphVertices = false;

        private readonly VisibilityGraphAStar solver = new VisibilityGraphAStar();
        private readonly List<PathObstacle2D> collectedObstacles = new List<PathObstacle2D>();
        private readonly List<Vector2> pathBuffer2D = new List<Vector2>();
        private readonly List<Vector2> scratchPoints2D = new List<Vector2>();
        private readonly List<UnitController> unitCache = new List<UnitController>();

        private bool obstaclesDirty = true;
        private int obstacleVersion = 0;
        private int lastObstacleSignature = 0;
        private float syncTimer = 0f;
        private float unitCacheTime = -1f;

        public int ObstacleVersion => obstacleVersion;

        public static PathfindingManager GetOrCreate()
        {
            if (Instance != null) return Instance;

            Instance = FindFirstObjectByType<PathfindingManager>();
            if (Instance != null) return Instance;

            var go = new GameObject("PathfindingManager");
            Instance = go.AddComponent<PathfindingManager>();
            return Instance;
        }

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            obstaclesDirty = true;
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        private void Update()
        {
            syncTimer += Time.deltaTime;
            if (obstaclesDirty || syncTimer >= syncInterval)
            {
                syncTimer = 0f;
                RefreshObstacles(force: obstaclesDirty);
            }
        }

        /// <summary>Mark the static obstacle set dirty so it refreshes immediately on the next query or frame.</summary>
        public void NotifyObstaclesChanged()
        {
            obstaclesDirty = true;
        }

        /// <summary>
        /// Computes a continuous-space Visibility Graph A* path around constructed buildings, trees, and static obstacles.
        /// Other units and unbuilt construction sites are not treated as solid obstacles.
        /// </summary>
        public bool FindPath(
            Vector3 start,
            Vector3 destination,
            float agentRadius,
            GameObject targetObject,
            float desiredStopRange,
            UnitController requester,
            List<Vector3> outWaypoints)
        {
            outWaypoints.Clear();

            if (obstaclesDirty)
            {
                RefreshObstacles(force: true);
            }

            Vector2 start2D = new Vector2(start.x, start.z);
            Vector2 goal2D = new Vector2(destination.x, destination.z);
            int targetOwnerId = targetObject != null ? targetObject.GetInstanceID() : 0;

            // Softly spread multiple workers visually around a shared building/tree perimeter
            System.Func<Vector2, float> penaltyFunc = null;
            if (targetObject != null && approachCrowdingPenalty > 0f)
            {
                RefreshUnitCacheIfNeeded();
                penaltyFunc = pt => EvaluateApproachCrowding(pt, requester);
            }

            pathBuffer2D.Clear();
            bool reached = solver.FindPath(
                start2D,
                goal2D,
                agentRadius,
                targetOwnerId,
                desiredStopRange,
                pathBuffer2D,
                extraObstacles: null,
                approachPenalty: penaltyFunc);

            float y = start.y;
            for (int i = 0; i < pathBuffer2D.Count; i++)
            {
                outWaypoints.Add(new Vector3(pathBuffer2D[i].x, y, pathBuffer2D[i].y));
            }

            return reached;
        }

        /// <summary>
        /// Verifies whether the remaining waypoints of a unit's path are still unobstructed
        /// (for example after a building finishes construction).
        /// </summary>
        public bool IsPathValid(
            Vector3 currentPos,
            IReadOnlyList<Vector3> waypoints,
            int startIndex,
            float agentRadius,
            GameObject targetObject)
        {
            if (waypoints == null || startIndex >= waypoints.Count) return true;
            if (obstaclesDirty) RefreshObstacles(force: true);

            int targetOwnerId = targetObject != null ? targetObject.GetInstanceID() : 0;
            Vector2 prev = new Vector2(currentPos.x, currentPos.z);

            for (int i = startIndex; i < waypoints.Count; i++)
            {
                Vector2 next = new Vector2(waypoints[i].x, waypoints[i].z);
                bool isLastLeg = (i == waypoints.Count - 1);
                int ignored = isLastLeg ? targetOwnerId : 0;

                if (!solver.HasLineOfSight(prev, next, agentRadius, ignored))
                {
                    return false;
                }
                prev = next;
            }

            return true;
        }

        /// <summary>Checks if there is unobstructed static line of sight between two world positions.</summary>
        public bool HasLineOfSight(Vector3 from, Vector3 to, float agentRadius, GameObject ignoredTarget = null)
        {
            if (obstaclesDirty) RefreshObstacles(force: true);
            int ignoredId = ignoredTarget != null ? ignoredTarget.GetInstanceID() : 0;
            return solver.HasLineOfSight(new Vector2(from.x, from.z), new Vector2(to.x, to.z), agentRadius, ignoredId);
        }

        /// <summary>Returns true if <paramref name="worldPos"/> has full clearance from all solid static obstacles.</summary>
        public bool IsPointFree(Vector3 worldPos, float agentRadius, GameObject ignoredTarget = null)
        {
            if (obstaclesDirty) RefreshObstacles(force: true);
            int ignoredId = ignoredTarget != null ? ignoredTarget.GetInstanceID() : 0;
            return !solver.IsPointBlocked(new Vector2(worldPos.x, worldPos.z), agentRadius, ignoredId);
        }

        /// <summary>
        /// Returns <paramref name="desiredPos"/> if unobstructed, otherwise snaps to the nearest
        /// free space so spawned units never appear inside an adjacent building or tree.
        /// </summary>
        public Vector3 GetSafeSpawnPosition(Vector3 desiredPos, float agentRadius = 0.5f)
        {
            if (obstaclesDirty) RefreshObstacles(force: true);

            Vector2 p2 = new Vector2(desiredPos.x, desiredPos.z);
            if (!solver.IsPointBlocked(p2, agentRadius, ignoredOwnerId: 0))
            {
                return desiredPos;
            }

            if (solver.TryFindNearestFreeSpace(p2, agentRadius, out Vector2 free2D))
            {
                return new Vector3(free2D.x, desiredPos.y, free2D.y);
            }

            return desiredPos;
        }

        #region Post-Construction Unit Eviction

        /// <summary>
        /// Called right after a building completes construction and becomes solid.
        /// Pushes away any units standing inside/overlapping the building. If a unit cannot fit in the
        /// adjacent gap (because another solid object is too close) or was sealed inside an enclosed pocket,
        /// teleports it cleanly to the nearest reachable free space.
        /// </summary>
        public void EvictUnitsFromBuilding(BuildingController completedBuilding)
        {
            if (completedBuilding == null) return;

            if (obstaclesDirty) RefreshObstacles(force: true);

            if (!TryBuildObstacleFromGameObject(
                completedBuilding.gameObject,
                preferCircle: false,
                overrideRadius: 0f,
                includeTriggers: true,
                out PathObstacle2D buildingObs))
            {
                return;
            }

            // Reference open-map anchor (Town Center) so we detect sealed pockets and never teleport into one
            BuildingController anchorBuilding = FindAnchorTownCenter(completedBuilding.OwnerPlayerId, completedBuilding);
            Vector2? anchorPoint = null;
            int anchorOwnerId = 0;
            if (anchorBuilding != null)
            {
                Vector3 ap = anchorBuilding.transform.position;
                anchorPoint = new Vector2(ap.x, ap.z);
                anchorOwnerId = anchorBuilding.gameObject.GetInstanceID();
            }

            var units = FindObjectsByType<UnitController>(FindObjectsSortMode.None);
            for (int i = 0; i < units.Length; i++)
            {
                UnitController unit = units[i];
                if (unit == null || !unit.IsAlive) continue;

                Vector3 unitPos3 = unit.transform.position;
                Vector2 unitPos2 = new Vector2(unitPos3.x, unitPos3.z);
                float radius = unit.AgentRadius;

                bool overlappingBuilding = buildingObs.ContainsPoint(unitPos2, radius + 0.08f);
                if (overlappingBuilding)
                {
                    // 1. Try pushing straight out to the nearest point on the building's boundary
                    Vector2 push2D = buildingObs.ClosestPointOnBoundary(unitPos2, radius + 0.22f);
                    bool pushSpotFits = !solver.IsPointBlocked(push2D, radius, ignoredOwnerId: 0);

                    if (pushSpotFits && anchorPoint.HasValue)
                    {
                        // Also verify the push spot isn't inside a sealed courtyard cut off from the Town Center
                        pathBuffer2D.Clear();
                        pushSpotFits = solver.FindPath(push2D, anchorPoint.Value, radius, anchorOwnerId, 1.0f, pathBuffer2D);
                    }

                    if (pushSpotFits)
                    {
                        unit.PushAwayTo(new Vector3(push2D.x, unitPos3.y, push2D.y));
                    }
                    else if (solver.TryFindNearestFreeSpace(unitPos2, radius, out Vector2 free2D, anchorPoint, anchorOwnerId))
                    {
                        unit.TeleportToFreeSpace(new Vector3(free2D.x, unitPos3.y, free2D.y));
                    }
                    continue;
                }

                // 2. Even if not overlapping the new wall directly, check whether completing this building
                //    sealed a nearby unit inside a closed ring/courtyard (e.g. center of a 3x3 house grid)
                if (anchorPoint.HasValue && (unitPos2 - buildingObs.Center).sqrMagnitude < 64f)
                {
                    pathBuffer2D.Clear();
                    bool canStillReachMap = solver.FindPath(unitPos2, anchorPoint.Value, radius, anchorOwnerId, 1.0f, pathBuffer2D);
                    if (!canStillReachMap &&
                        solver.TryFindNearestFreeSpace(unitPos2, radius, out Vector2 escape2D, anchorPoint, anchorOwnerId))
                    {
                        unit.TeleportToFreeSpace(new Vector3(escape2D.x, unitPos3.y, escape2D.y));
                    }
                }
            }
        }

        private static BuildingController FindAnchorTownCenter(int ownerPlayerId, BuildingController exclude)
        {
            BuildingController fallback = null;
            var buildings = FindObjectsByType<BuildingController>(FindObjectsSortMode.None);
            for (int i = 0; i < buildings.Length; i++)
            {
                var b = buildings[i];
                if (b == null || b == exclude || !b.IsAlive || !b.IsConstructed) continue;
                if (b.BuildingType == BuildingType.TownCenter && b.BelongsTo(ownerPlayerId)) return b;
                if (b.BuildingType == BuildingType.TownCenter && fallback == null) fallback = b;
            }
            return fallback;
        }

        #endregion

        #region Building Reachability

        /// <summary>
        /// Returns true if a worker at <paramref name="workerPos"/> can reach within <paramref name="gatherRange"/>
        /// of <paramref name="node"/> (prevents lumberjacks from picking an interior tree sealed inside a dense forest).
        /// </summary>
        public bool CanWorkerReachResourceNode(Vector3 workerPos, ResourceNode node, float workerRadius, float gatherRange)
        {
            if (node == null || node.IsDepleted) return false;
            if (obstaclesDirty) RefreshObstacles(force: true);

            Vector2 origin = new Vector2(workerPos.x, workerPos.z);
            Vector2 target = new Vector2(node.transform.position.x, node.transform.position.z);
            pathBuffer2D.Clear();
            return solver.FindPath(origin, target, workerRadius, node.gameObject.GetInstanceID(), gatherRange, pathBuffer2D);
        }

        /// <summary>
        /// Returns true if a specific worker at <paramref name="workerPos"/> can actually reach within
        /// <paramref name="buildRange"/> of <paramref name="site"/> without being blocked by solid buildings/obstacles.
        /// Works for both unbuilt (trigger) construction sites and constructed buildings.
        /// </summary>
        public bool CanWorkerReachBuilding(Vector3 workerPos, BuildingController site, float workerRadius, float buildRange)
        {
            if (site == null || !site.IsAlive) return false;
            if (obstaclesDirty) RefreshObstacles(force: true);

            if (!TryBuildObstacleFromGameObject(
                site.gameObject,
                preferCircle: false,
                overrideRadius: 0f,
                includeTriggers: true,
                out PathObstacle2D siteObs))
            {
                return true;
            }

            return CanOriginReachSite(new Vector2(workerPos.x, workerPos.z), site, siteObs, workerRadius, buildRange);
        }

        /// <summary>
        /// Returns true if <paramref name="site"/> is reachable by at least one worker (or from the Town Center
        /// when no workers currently exist). Used to warn the player when a placed building is unreachable or
        /// becomes walled off before construction finishes.
        /// </summary>
        public bool IsBuildingReachableByWorkers(BuildingController site, float defaultBuildRange = 1.0f)
        {
            if (site == null || !site.IsAlive) return false;
            if (obstaclesDirty) RefreshObstacles(force: true);

            if (!TryBuildObstacleFromGameObject(
                site.gameObject,
                preferCircle: false,
                overrideRadius: 0f,
                includeTriggers: true,
                out PathObstacle2D siteObs))
            {
                return true;
            }

            var workers = FindObjectsByType<WorkerController>(FindObjectsSortMode.None);
            bool anyWorkerExists = false;

            for (int i = 0; i < workers.Length; i++)
            {
                var w = workers[i];
                if (w == null || !w.IsAlive) continue;
                anyWorkerExists = true;

                Vector3 wp = w.transform.position;
                if (CanOriginReachSite(new Vector2(wp.x, wp.z), site, siteObs, w.AgentRadius, w.BuildRange))
                {
                    return true;
                }
            }

            if (anyWorkerExists)
            {
                return false;
            }

            // No workers trained yet: check reachability from the Town Center's exterior
            BuildingController tc = FindAnchorTownCenter(site.OwnerPlayerId, site);
            if (tc == null) return true;

            Vector3 tcPos = tc.transform.position;
            if (solver.TryFindNearestFreeSpace(new Vector2(tcPos.x, tcPos.z), defaultAgentRadius, out Vector2 tcExterior))
            {
                return CanOriginReachSite(tcExterior, site, siteObs, defaultAgentRadius, defaultBuildRange);
            }

            return true;
        }

        private bool CanOriginReachSite(
            Vector2 origin,
            BuildingController site,
            PathObstacle2D siteObs,
            float workerRadius,
            float buildRange)
        {
            bool isSolidObstacle = site.IsConstructed && !site.IsWalkable;
            int siteOwnerId = isSolidObstacle ? site.gameObject.GetInstanceID() : 0;

            // Already within buildRange of the site's surface
            if (siteObs.DistanceToSurface(origin) <= buildRange &&
                !solver.IsPointBlocked(origin, workerRadius, siteOwnerId))
            {
                return true;
            }

            // 1. For an unbuilt or walkable site (like a Farm), check if the site's own center is free & reachable
            if (!isSolidObstacle && !solver.IsPointBlocked(siteObs.Center, workerRadius, ignoredOwnerId: 0))
            {
                pathBuffer2D.Clear();
                if (solver.FindPath(origin, siteObs.Center, workerRadius, 0, 0f, pathBuffer2D))
                {
                    return true;
                }
            }

            // 2. Check unobstructed standing points around the site's perimeter within buildRange
            float approachInflate = Mathf.Min(workerRadius + 0.18f, Mathf.Max(workerRadius + 0.06f, buildRange - 0.12f));
            scratchPoints2D.Clear();
            siteObs.AppendApproachPoints(approachInflate, scratchPoints2D);

            for (int i = 0; i < scratchPoints2D.Count; i++)
            {
                Vector2 pt = scratchPoints2D[i];
                if (siteObs.DistanceToSurface(pt) > buildRange) continue;
                if (solver.IsPointBlocked(pt, workerRadius, ignoredOwnerId: siteOwnerId)) continue;

                pathBuffer2D.Clear();
                if (solver.FindPath(origin, pt, workerRadius, siteOwnerId, buildRange, pathBuffer2D))
                {
                    return true;
                }
            }

            return false;
        }

        #endregion

        #region Idle Worker Wandering

        /// <summary>
        /// Picks a random unobstructed, reachable wander point around the player's Town Center or constructed Houses.
        /// </summary>
        public bool TryGetRandomTownWanderPoint(
            Vector3 workerPos,
            int ownerPlayerId,
            float agentRadius,
            out Vector3 wanderPoint)
        {
            wanderPoint = workerPos;
            if (obstaclesDirty) RefreshObstacles(force: true);

            var candidates = new List<BuildingController>();
            var buildings = FindObjectsByType<BuildingController>(FindObjectsSortMode.None);
            for (int i = 0; i < buildings.Length; i++)
            {
                var b = buildings[i];
                if (b == null || !b.IsAlive || !b.IsConstructed) continue;
                if (!b.BelongsTo(ownerPlayerId)) continue;
                if (b.BuildingType != BuildingType.TownCenter && b.BuildingType != BuildingType.House) continue;
                candidates.Add(b);
            }

            if (candidates.Count == 0) return false;

            Vector2 origin2D = new Vector2(workerPos.x, workerPos.z);

            // Try a few random friendly buildings (TC / Houses) and perimeter offsets
            for (int attempt = 0; attempt < 8; attempt++)
            {
                BuildingController target = candidates[Random.Range(0, candidates.Count)];
                if (!TryBuildObstacleFromGameObject(target.gameObject, false, 0f, includeTriggers: false, out PathObstacle2D obs))
                    continue;

                float angle = Random.Range(0f, Mathf.PI * 2f);
                float baseRadius = obs.Shape == ObstacleShape2D.Circle
                    ? obs.Radius
                    : Mathf.Max(obs.HalfSize.x, obs.HalfSize.y);
                float distFromCenter = baseRadius + agentRadius + Random.Range(1.0f, 3.2f);

                Vector2 pt = obs.Center + new Vector2(Mathf.Cos(angle) * distFromCenter, Mathf.Sin(angle) * distFromCenter);

                // Avoid picking a spot right where the worker is already standing
                if ((pt - origin2D).sqrMagnitude < 2.25f) continue;
                if (solver.IsPointBlocked(pt, agentRadius, ignoredOwnerId: 0)) continue;

                pathBuffer2D.Clear();
                if (solver.FindPath(origin2D, pt, agentRadius, 0, 0f, pathBuffer2D))
                {
                    wanderPoint = new Vector3(pt.x, workerPos.y, pt.y);
                    return true;
                }
            }

            return false;
        }

        #endregion

        private float EvaluateApproachCrowding(Vector2 point, UnitController requester)
        {
            float penalty = 0f;
            const float crowdRadius = 1.25f;
            const float crowdRadiusSq = crowdRadius * crowdRadius;

            for (int i = 0; i < unitCache.Count; i++)
            {
                UnitController u = unitCache[i];
                if (u == null || u == requester || !u.IsAlive) continue;

                Vector3 upos = u.transform.position;
                Vector2 u2 = new Vector2(upos.x, upos.z);
                float dSq = (u2 - point).sqrMagnitude;
                if (dSq < crowdRadiusSq)
                {
                    penalty += approachCrowdingPenalty * (1f - Mathf.Sqrt(dSq) / crowdRadius);
                }

                if (u.IsMoving)
                {
                    Vector3 uDest = u.FinalDestination;
                    Vector2 d2 = new Vector2(uDest.x, uDest.z);
                    float destSq = (d2 - point).sqrMagnitude;
                    if (destSq < crowdRadiusSq)
                    {
                        penalty += approachCrowdingPenalty * 0.7f * (1f - Mathf.Sqrt(destSq) / crowdRadius);
                    }
                }
            }
            return penalty;
        }

        private void RefreshUnitCacheIfNeeded()
        {
            if (Mathf.Approximately(unitCacheTime, Time.time)) return;
            unitCacheTime = Time.time;

            unitCache.Clear();
            var units = FindObjectsByType<UnitController>(FindObjectsSortMode.None);
            for (int i = 0; i < units.Length; i++)
            {
                if (units[i] != null && units[i].IsAlive)
                {
                    unitCache.Add(units[i]);
                }
            }
        }

        /// <summary>
        /// Scans constructed Buildings, active ResourceNodes, and PathObstacles and rebuilds the visibility
        /// graph cache if anything was added, removed, or moved. Unbuilt construction sites are skipped so
        /// workers can walk freely through blueprints until construction completes.
        /// </summary>
        public void RefreshObstacles(bool force)
        {
            obstaclesDirty = false;
            collectedObstacles.Clear();
            int signature = 17;

            // 1. Only CONSTRUCTED, non-walkable buildings are solid obstacles (unbuilt sites & Farms are walkable)
            var buildings = FindObjectsByType<BuildingController>(FindObjectsSortMode.None);
            for (int i = 0; i < buildings.Length; i++)
            {
                var b = buildings[i];
                if (b == null || !b.IsAlive || !b.IsConstructed || b.IsWalkable || !b.gameObject.activeInHierarchy) continue;
                if (!b.enabled) continue;

                if (TryBuildObstacleFromGameObject(b.gameObject, preferCircle: false, overrideRadius: 0f, includeTriggers: false, out PathObstacle2D obs))
                {
                    collectedObstacles.Add(obs);
                    signature = CombineSignature(signature, obs);
                }
            }

            // 2. All active non-depleted resource nodes (trees, iron/gold veins, etc.)
            var nodes = FindObjectsByType<ResourceNode>(FindObjectsSortMode.None);
            for (int i = 0; i < nodes.Length; i++)
            {
                var n = nodes[i];
                if (n == null || n.IsDepleted || !n.gameObject.activeInHierarchy) continue;
                if (!n.enabled) continue;

                if (TryBuildObstacleFromGameObject(n.gameObject, preferCircle: true, overrideRadius: 0f, includeTriggers: false, out PathObstacle2D obs))
                {
                    collectedObstacles.Add(obs);
                    signature = CombineSignature(signature, obs);
                }
            }

            // 3. Any custom PathObstacles (rocks, cliffs, walls, props)
            var customs = FindObjectsByType<PathObstacle>(FindObjectsSortMode.None);
            for (int i = 0; i < customs.Length; i++)
            {
                var c = customs[i];
                if (c == null || !c.enabled || !c.gameObject.activeInHierarchy) continue;
                if (c.GetComponent<BuildingController>() != null || c.GetComponent<ResourceNode>() != null) continue;

                if (TryBuildObstacleFromGameObject(
                    c.gameObject,
                    preferCircle: c.UseCircleFootprint,
                    overrideRadius: c.UseCircleFootprint ? c.CircleRadius : 0f,
                    includeTriggers: false,
                    out PathObstacle2D obs))
                {
                    collectedObstacles.Add(obs);
                    signature = CombineSignature(signature, obs);
                }
            }

            if (force || signature != lastObstacleSignature || obstacleVersion == 0)
            {
                lastObstacleSignature = signature;
                obstacleVersion++;
                solver.SetStaticObstacles(collectedObstacles, obstacleVersion, defaultAgentRadius);
            }
        }

        private static bool TryBuildObstacleFromGameObject(
            GameObject go,
            bool preferCircle,
            float overrideRadius,
            bool includeTriggers,
            out PathObstacle2D obstacle)
        {
            int ownerId = go.GetInstanceID();

            if (overrideRadius > 0f)
            {
                Vector3 p = go.transform.position;
                obstacle = PathObstacle2D.CreateCircle(ownerId, new Vector2(p.x, p.z), overrideRadius);
                return true;
            }

            var colliders = go.GetComponentsInChildren<Collider>();
            Collider primary = null;
            int enabledCount = 0;
            for (int i = 0; i < colliders.Length; i++)
            {
                if (colliders[i] != null && colliders[i].enabled && (includeTriggers || !colliders[i].isTrigger))
                {
                    if (primary == null) primary = colliders[i];
                    enabledCount++;
                }
            }

            if (enabledCount == 0)
            {
                obstacle = default;
                return false;
            }

            if (enabledCount == 1 && primary is BoxCollider box && !preferCircle)
            {
                Transform t = box.transform;
                Vector3 worldCenter = t.TransformPoint(box.center);
                Vector3 lossy = t.lossyScale;
                float hx = Mathf.Abs(box.size.x * 0.5f * lossy.x);
                float hz = Mathf.Abs(box.size.z * 0.5f * lossy.z);

                Vector2 axisX = new Vector2(t.right.x, t.right.z);
                Vector2 axisZ = new Vector2(t.forward.x, t.forward.z);

                obstacle = PathObstacle2D.CreateBox(ownerId, new Vector2(worldCenter.x, worldCenter.z), axisX, axisZ, new Vector2(hx, hz));
                return true;
            }

            if (enabledCount == 1 && primary is CapsuleCollider capsule)
            {
                Transform t = capsule.transform;
                Vector3 worldCenter = t.TransformPoint(capsule.center);
                Vector3 lossy = t.lossyScale;
                float radius = capsule.radius * Mathf.Max(Mathf.Abs(lossy.x), Mathf.Abs(lossy.z));
                obstacle = PathObstacle2D.CreateCircle(ownerId, new Vector2(worldCenter.x, worldCenter.z), radius);
                return true;
            }

            if (enabledCount == 1 && primary is SphereCollider sphere)
            {
                Transform t = sphere.transform;
                Vector3 worldCenter = t.TransformPoint(sphere.center);
                Vector3 lossy = t.lossyScale;
                float radius = sphere.radius * Mathf.Max(Mathf.Abs(lossy.x), Mathf.Abs(lossy.z));
                obstacle = PathObstacle2D.CreateCircle(ownerId, new Vector2(worldCenter.x, worldCenter.z), radius);
                return true;
            }

            Bounds combined = default;
            bool hasBounds = false;
            for (int i = 0; i < colliders.Length; i++)
            {
                var c = colliders[i];
                if (c == null || !c.enabled || (!includeTriggers && c.isTrigger)) continue;
                if (!hasBounds)
                {
                    combined = c.bounds;
                    hasBounds = true;
                }
                else
                {
                    combined.Encapsulate(c.bounds);
                }
            }

            if (!hasBounds)
            {
                obstacle = default;
                return false;
            }

            Vector2 center2D = new Vector2(combined.center.x, combined.center.z);
            if (preferCircle)
            {
                float radius = Mathf.Max(combined.extents.x, combined.extents.z);
                obstacle = PathObstacle2D.CreateCircle(ownerId, center2D, radius);
            }
            else
            {
                obstacle = PathObstacle2D.CreateBox(
                    ownerId,
                    center2D,
                    Vector2.right,
                    Vector2.up,
                    new Vector2(combined.extents.x, combined.extents.z));
            }
            return true;
        }

        private static int CombineSignature(int hash, PathObstacle2D o)
        {
            unchecked
            {
                hash = hash * 31 + o.OwnerId;
                hash = hash * 31 + (int)o.Shape;
                hash = hash * 31 + Mathf.RoundToInt(o.Center.x * 100f);
                hash = hash * 31 + Mathf.RoundToInt(o.Center.y * 100f);
                hash = hash * 31 + Mathf.RoundToInt(o.HalfSize.x * 100f);
                hash = hash * 31 + Mathf.RoundToInt(o.HalfSize.y * 100f);
                hash = hash * 31 + Mathf.RoundToInt(o.Radius * 100f);
                hash = hash * 31 + Mathf.RoundToInt(o.AxisX.x * 100f);
                hash = hash * 31 + Mathf.RoundToInt(o.AxisX.y * 100f);
                return hash;
            }
        }

        #region Debug Gizmos

        private void OnDrawGizmosSelected()
        {
            DrawDebugGizmos();
        }

        private void OnDrawGizmos()
        {
            if (drawObstacleGizmos && Application.isPlaying)
            {
                DrawDebugGizmos();
            }
        }

        private void DrawDebugGizmos()
        {
            var obstacles = solver.StaticObstacles;
            if (obstacles == null) return;

            float inflate = defaultAgentRadius + 0.12f;
            const float y = 0.08f;

            Gizmos.color = new Color(1f, 0.55f, 0.1f, 0.85f);
            for (int i = 0; i < obstacles.Count; i++)
            {
                var o = obstacles[i];
                if (o.Shape == ObstacleShape2D.Circle)
                {
                    DrawCircleGizmo(o.Center, o.Radius + inflate, y, 16);
                }
                else
                {
                    Vector2 ex = o.AxisX * (o.HalfSize.x + inflate);
                    Vector2 ez = o.AxisZ * (o.HalfSize.y + inflate);
                    Vector3 c0 = ToWorld(o.Center + ex + ez, y);
                    Vector3 c1 = ToWorld(o.Center - ex + ez, y);
                    Vector3 c2 = ToWorld(o.Center - ex - ez, y);
                    Vector3 c3 = ToWorld(o.Center + ex - ez, y);
                    Gizmos.DrawLine(c0, c1);
                    Gizmos.DrawLine(c1, c2);
                    Gizmos.DrawLine(c2, c3);
                    Gizmos.DrawLine(c3, c0);
                }
            }

            if (drawGraphVertices)
            {
                var verts = solver.StaticVertices;
                Gizmos.color = Color.cyan;
                for (int i = 0; i < verts.Count; i++)
                {
                    Gizmos.DrawSphere(ToWorld(verts[i], y + 0.05f), 0.12f);
                }
            }
        }

        private static void DrawCircleGizmo(Vector2 center, float radius, float y, int segments)
        {
            float step = Mathf.PI * 2f / segments;
            Vector3 prev = ToWorld(center + new Vector2(radius, 0f), y);
            for (int i = 1; i <= segments; i++)
            {
                float a = i * step;
                Vector3 next = ToWorld(center + new Vector2(Mathf.Cos(a) * radius, Mathf.Sin(a) * radius), y);
                Gizmos.DrawLine(prev, next);
                prev = next;
            }
        }

        private static Vector3 ToWorld(Vector2 p, float y) => new Vector3(p.x, y, p.y);

        #endregion
    }
}
