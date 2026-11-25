using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using RTS.Buildings;
using RTS.Core;
using RTS.Data;
using RTS.Economy;
using RTS.Entities;
using RTS.Units;

namespace RTS.Pathfinding
{
    /// <summary>
    /// High-performance RTS pathfinding manager backed by <see cref="HybridGridPathfinder"/>:
    /// - Spatial-hashed multi-radius clearance grid (0.5m cells, 2cm clearance resolution) with O(1)
    ///   incremental obstacle add/remove when trees are chopped or buildings finish construction.
    /// - Jump Point Search (JPS) + reverse-bounded pocket detection + spatial-hash DDA string-pulling.
    /// - Localized Flow Field group routing for large armies (>= 6 units) sharing a formation or destination.
    /// - Quantized path caching for workers shuttling repeated routes.
    /// - Time-sliced path request queue (2 ms/frame budget) preventing CPU frame spikes on mass orders.
    /// </summary>
    public class PathfindingManager : MonoBehaviour
    {
        public static PathfindingManager Instance { get; private set; }

        [Header("Performance & Budgeting")]
        [Tooltip("Maximum milliseconds spent resolving queued path requests per frame.")]
        [SerializeField] private float maxPathBudgetMsPerFrame = 2.0f;
        [Tooltip("Minimum selected units in a group command before switching to shared Flow Field routing.")]
        [SerializeField] private int flowFieldGroupThreshold = 6;
        [Tooltip("Default unit radius used for fallback reachability probes.")]
        [SerializeField] private float defaultAgentRadius = 0.5f;

        [Header("Approach Spreading")]
        [Tooltip("Soft preference for distinct perimeter spots when multiple workers build/gather at the same building.")]
        [SerializeField] private float approachCrowdingPenalty = 3.0f;

        [Header("Debug Visualization")]
        [SerializeField] private bool drawObstacleGizmos = false;

        private struct PendingPathRequest
        {
            public UnitController Requester;
            public Vector3 Start;
            public Vector3 Destination;
            public float AgentRadius;
            public GameObject TargetObject;
            public float DesiredStopRange;
            public int Priority; // 0 = player command, 1 = active task, 2 = idle wander
            public Action<bool, List<Vector3>> Callback;
        }

        private readonly HybridGridPathfinder solver = new HybridGridPathfinder(128f);
        private readonly List<PathObstacle2D> collectedObstacles = new List<PathObstacle2D>(1024);
        private readonly List<Vector2> pathBuffer2D = new List<Vector2>(64);
        private readonly List<Vector3> pathBuffer3D = new List<Vector3>(64);
        private readonly List<Vector2> scratchPoints2D = new List<Vector2>(24);
        private readonly List<RtsEntity> nearbyEntitiesScratch = new List<RtsEntity>(32);

        // Flow-field group buffers
        private readonly List<Vector2> groupStarts2D = new List<Vector2>(64);
        private readonly List<Vector2> groupSlots2D = new List<Vector2>(64);
        private readonly List<List<Vector2>> groupPaths2D = new List<List<Vector2>>(64);

        // Time-sliced request queue
        private readonly List<PendingPathRequest> pendingQueue = new List<PendingPathRequest>(64);
        private readonly Stopwatch frameBudgetWatch = new Stopwatch();
        private int budgetFrameNumber = -1;
        private double frameMsSpent = 0.0;

        private bool obstaclesDirty = true;
        private bool initialSyncDone = false;

        public int ObstacleVersion => solver.ObstacleVersion;
        public int PendingRequestCount => pendingQueue.Count;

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
            FitBoundsToGroundIfPresent();
            obstaclesDirty = true;
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        private void Update()
        {
            if (!initialSyncDone || obstaclesDirty)
            {
                RefreshObstacles(force: true);
            }

            ProcessPendingPathQueue();
        }

        private void FitBoundsToGroundIfPresent()
        {
            var ground = GameObject.Find("Ground");
            if (ground == null) return;

            var rend = ground.GetComponent<Renderer>();
            if (rend == null) return;

            Bounds b = rend.bounds;
            float half = Mathf.Max(b.extents.x, b.extents.z);
            if (half > 10f)
            {
                float pad = half + 8f;
                solver.ConfigureBounds(-pad, pad, -pad, pad);
            }
        }

        #region Obstacle Sync (Event-Driven + O(1) Incremental Updates)

        /// <summary>Mark the static obstacle set dirty for a full refresh on the next query/frame.</summary>
        public void NotifyObstaclesChanged()
        {
            obstaclesDirty = true;
        }

        /// <summary>
        /// O(1) incremental obstacle addition (e.g., when a building finishes construction).
        /// Avoids scanning the scene or rebuilding unaffected areas of the map.
        /// </summary>
        public void NotifyObstacleAdded(GameObject go, bool preferCircle = false)
        {
            if (go == null) return;
            if (!initialSyncDone)
            {
                obstaclesDirty = true;
                return;
            }

            if (TryBuildObstacleFromGameObject(go, preferCircle, 0f, includeTriggers: false, out PathObstacle2D obs))
            {
                solver.AddObstacleIncremental(obs);
            }
        }

        /// <summary>
        /// O(1) incremental obstacle removal (e.g., when a tree is chopped or a building is destroyed).
        /// Recomputes clearance ONLY in the removed object's local neighborhood.
        /// </summary>
        public void NotifyObstacleRemoved(GameObject go)
        {
            if (go == null) return;
            if (!initialSyncDone)
            {
                obstaclesDirty = true;
                return;
            }

            solver.RemoveObstacleIncremental(go.GetInstanceID());
        }

        /// <summary>
        /// Rebuilds the spatial hash and clearance grid from <see cref="EntityRegistry"/>.
        /// Runs once at startup and only when explicitly dirtied (never polls every frame).
        /// </summary>
        public void RefreshObstacles(bool force)
        {
            if (!force && !obstaclesDirty && initialSyncDone) return;

            obstaclesDirty = false;
            initialSyncDone = true;
            collectedObstacles.Clear();

            // 1. Constructed non-walkable buildings
            var buildings = EntityRegistry.AllBuildings;
            if (buildings.Count > 0)
            {
                for (int i = 0; i < buildings.Count; i++)
                {
                    var b = buildings[i];
                    if (b == null || !b.IsAlive || !b.IsConstructed || b.IsWalkable || !b.gameObject.activeInHierarchy || !b.enabled)
                        continue;

                    if (TryBuildObstacleFromGameObject(b.gameObject, preferCircle: false, overrideRadius: 0f, includeTriggers: false, out PathObstacle2D obs))
                    {
                        collectedObstacles.Add(obs);
                    }
                }
            }
            else
            {
                var foundBuildings = FindObjectsByType<BuildingController>(FindObjectsSortMode.None);
                for (int i = 0; i < foundBuildings.Length; i++)
                {
                    var b = foundBuildings[i];
                    if (b == null || !b.IsAlive || !b.IsConstructed || b.IsWalkable || !b.gameObject.activeInHierarchy || !b.enabled)
                        continue;
                    if (TryBuildObstacleFromGameObject(b.gameObject, preferCircle: false, overrideRadius: 0f, includeTriggers: false, out PathObstacle2D obs))
                    {
                        collectedObstacles.Add(obs);
                    }
                }
            }

            // 2. Active non-depleted resource nodes (trees, iron/gold veins)
            var nodes = EntityRegistry.AllResourceNodes;
            if (nodes.Count > 0)
            {
                for (int i = 0; i < nodes.Count; i++)
                {
                    var n = nodes[i];
                    if (n == null || n.IsDepleted || !n.gameObject.activeInHierarchy || !n.enabled) continue;

                    if (TryBuildObstacleFromGameObject(n.gameObject, preferCircle: true, overrideRadius: 0f, includeTriggers: false, out PathObstacle2D obs))
                    {
                        collectedObstacles.Add(obs);
                    }
                }
            }
            else
            {
                var foundNodes = FindObjectsByType<ResourceNode>(FindObjectsSortMode.None);
                for (int i = 0; i < foundNodes.Length; i++)
                {
                    var n = foundNodes[i];
                    if (n == null || n.IsDepleted || !n.gameObject.activeInHierarchy || !n.enabled) continue;
                    if (TryBuildObstacleFromGameObject(n.gameObject, preferCircle: true, overrideRadius: 0f, includeTriggers: false, out PathObstacle2D obs))
                    {
                        collectedObstacles.Add(obs);
                    }
                }
            }

            // 3. Any custom PathObstacles (cliffs, rocks, walls)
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
                }
            }

            solver.SetStaticObstacles(collectedObstacles, solver.ObstacleVersion + 1);
        }

        #endregion

        #region Single-Agent & Time-Sliced Pathfinding

        /// <summary>
        /// Computes a smooth path synchronously using HybridGridPathfinder (O(1) LOS -> Path Cache -> JPS + String-Pulling).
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

            if (!initialSyncDone || obstaclesDirty)
            {
                RefreshObstacles(force: true);
            }

            Vector2 start2D = new Vector2(start.x, start.z);
            Vector2 goal2D = new Vector2(destination.x, destination.z);
            int targetOwnerId = targetObject != null ? targetObject.GetInstanceID() : 0;

            Func<Vector2, float> penaltyFunc = null;
            if (targetObject != null && approachCrowdingPenalty > 0f)
            {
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
                approachPenalty: penaltyFunc);

            float y = start.y;
            for (int i = 0; i < pathBuffer2D.Count; i++)
            {
                outWaypoints.Add(new Vector3(pathBuffer2D[i].x, y, pathBuffer2D[i].y));
            }

            return reached;
        }

        /// <summary>
        /// Time-sliced path request API:
        /// - Direct LOS paths and requests within the per-frame 2 ms budget resolve immediately on the same frame.
        /// - Overflow requests queue cleanly (ordered by priority) and resolve across subsequent frames so FPS stays flat.
        /// </summary>
        public void RequestPath(
            UnitController requester,
            Vector3 start,
            Vector3 destination,
            float agentRadius,
            GameObject targetObject,
            float desiredStopRange,
            Action<bool, List<Vector3>> callback,
            int priority = 1)
        {
            if (callback == null) return;

            if (!initialSyncDone || obstaclesDirty)
            {
                RefreshObstacles(force: true);
            }

            ResetFrameBudgetIfNewFrame();

            // Replace any older pending request for this same requester
            if (requester != null)
            {
                for (int i = pendingQueue.Count - 1; i >= 0; i--)
                {
                    if (pendingQueue[i].Requester == requester)
                    {
                        pendingQueue.RemoveAt(i);
                    }
                }
            }

            // O(1) direct LOS fast path bypasses budget & queue completely!
            if (targetObject == null &&
                solver.HasLineOfSight(new Vector2(start.x, start.z), new Vector2(destination.x, destination.z), agentRadius, 0))
            {
                pathBuffer3D.Clear();
                pathBuffer3D.Add(new Vector3(destination.x, start.y, destination.z));
                callback(true, pathBuffer3D);
                return;
            }

            // If we still have time budget this frame (and queue isn't backed up), resolve immediately
            if (pendingQueue.Count == 0 && frameMsSpent < maxPathBudgetMsPerFrame)
            {
                frameBudgetWatch.Restart();
                pathBuffer3D.Clear();
                bool ok = FindPath(start, destination, agentRadius, targetObject, desiredStopRange, requester, pathBuffer3D);
                frameBudgetWatch.Stop();
                frameMsSpent += frameBudgetWatch.Elapsed.TotalMilliseconds;
                callback(ok, pathBuffer3D);
                return;
            }

            pendingQueue.Add(new PendingPathRequest
            {
                Requester = requester,
                Start = start,
                Destination = destination,
                AgentRadius = agentRadius,
                TargetObject = targetObject,
                DesiredStopRange = desiredStopRange,
                Priority = priority,
                Callback = callback
            });
        }

        private void ProcessPendingPathQueue()
        {
            if (pendingQueue.Count == 0) return;

            ResetFrameBudgetIfNewFrame();

            // Always drain at least 1 request per frame, then respect strict millisecond budget
            int processed = 0;
            while (pendingQueue.Count > 0 && (processed == 0 || frameMsSpent < maxPathBudgetMsPerFrame))
            {
                // Pick highest priority (lowest Priority integer), FIFO within same priority
                int bestIdx = 0;
                int bestPrio = pendingQueue[0].Priority;
                for (int i = 1; i < pendingQueue.Count; i++)
                {
                    if (pendingQueue[i].Priority < bestPrio)
                    {
                        bestPrio = pendingQueue[i].Priority;
                        bestIdx = i;
                        if (bestPrio == 0) break;
                    }
                }

                var req = pendingQueue[bestIdx];
                pendingQueue.RemoveAt(bestIdx);

                if (req.Requester != null && !req.Requester.IsAlive) continue;

                Vector3 liveStart = req.Requester != null ? req.Requester.transform.position : req.Start;

                frameBudgetWatch.Restart();
                pathBuffer3D.Clear();
                bool ok = FindPath(liveStart, req.Destination, req.AgentRadius, req.TargetObject, req.DesiredStopRange, req.Requester, pathBuffer3D);
                frameBudgetWatch.Stop();
                frameMsSpent += frameBudgetWatch.Elapsed.TotalMilliseconds;

                req.Callback?.Invoke(ok, pathBuffer3D);
                processed++;
            }
        }

        private void ResetFrameBudgetIfNewFrame()
        {
            int f = Time.frameCount;
            if (budgetFrameNumber != f)
            {
                budgetFrameNumber = f;
                frameMsSpent = 0.0;
            }
        }

        #endregion

        #region Shared Group Flow Field Routing

        /// <summary>
        /// Routes a group of units to their formation slots.
        /// - For >= <see cref="flowFieldGroupThreshold"/> units: builds 1 single localized Flow Field
        ///   instead of N separate A* searches, then traces smooth string-pulled paths to each unit's slot!
        /// - For smaller squads: issues standard individual MoveTo calls (which use fast LOS / JPS / path cache).
        /// </summary>
        public void IssueGroupFormationMove(
            IReadOnlyList<UnitController> units,
            IReadOnlyList<Vector3> slots,
            Vector3 formationCenter,
            Vector3 arrivalFacingDir)
        {
            int count = Mathf.Min(units.Count, slots.Count);
            if (count == 0) return;

            if (count < flowFieldGroupThreshold)
            {
                for (int i = 0; i < count; i++)
                {
                    var u = units[i];
                    if (u != null && u.IsAlive) u.MoveTo(slots[i], arrivalFacingDir);
                }
                return;
            }

            if (!initialSyncDone || obstaclesDirty) RefreshObstacles(force: true);

            groupStarts2D.Clear();
            groupSlots2D.Clear();
            float maxRadius = defaultAgentRadius;

            var livingUnits = new List<UnitController>(count);
            for (int i = 0; i < count; i++)
            {
                var u = units[i];
                if (u == null || !u.IsAlive) continue;
                livingUnits.Add(u);
                Vector3 p = u.transform.position;
                groupStarts2D.Add(new Vector2(p.x, p.z));
                groupSlots2D.Add(new Vector2(slots[i].x, slots[i].z));
                if (u.AgentRadius > maxRadius) maxRadius = u.AgentRadius;
            }

            int aliveCount = livingUnits.Count;
            if (aliveCount == 0) return;

            while (groupPaths2D.Count < aliveCount)
            {
                groupPaths2D.Add(new List<Vector2>(16));
            }

            solver.FindGroupPathsViaFlowField(
                groupStarts2D,
                groupSlots2D,
                new Vector2(formationCenter.x, formationCenter.z),
                maxRadius,
                targetObstacleOwnerId: 0,
                groupPaths2D);

            for (int i = 0; i < aliveCount; i++)
            {
                var u = livingUnits[i];
                var path2D = groupPaths2D[i];
                float y = u.transform.position.y;

                pathBuffer3D.Clear();
                for (int w = 0; w < path2D.Count; w++)
                {
                    pathBuffer3D.Add(new Vector3(path2D[w].x, y, path2D[w].y));
                }

                Vector3 slot3D = new Vector3(groupSlots2D[i].x, y, groupSlots2D[i].y);
                u.ApplyPrecomputedMovePath(slot3D, pathBuffer3D, arrivalFacingDir);
            }
        }

        #endregion

        #region Validation, LOS & Spawn Safety

        public bool IsPathValid(
            Vector3 currentPos,
            IReadOnlyList<Vector3> waypoints,
            int startIndex,
            float agentRadius,
            GameObject targetObject)
        {
            if (waypoints == null || startIndex >= waypoints.Count) return true;
            if (!initialSyncDone || obstaclesDirty) RefreshObstacles(force: true);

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

        public bool HasLineOfSight(Vector3 from, Vector3 to, float agentRadius, GameObject ignoredTarget = null)
        {
            if (!initialSyncDone || obstaclesDirty) RefreshObstacles(force: true);
            int ignoredId = ignoredTarget != null ? ignoredTarget.GetInstanceID() : 0;
            return solver.HasLineOfSight(new Vector2(from.x, from.z), new Vector2(to.x, to.z), agentRadius, ignoredId);
        }

        public bool IsPointFree(Vector3 worldPos, float agentRadius, GameObject ignoredTarget = null)
        {
            if (!initialSyncDone || obstaclesDirty) RefreshObstacles(force: true);
            int ignoredId = ignoredTarget != null ? ignoredTarget.GetInstanceID() : 0;
            return !solver.IsPointBlocked(new Vector2(worldPos.x, worldPos.z), agentRadius, ignoredId);
        }

        public Vector3 GetSafeSpawnPosition(Vector3 desiredPos, float agentRadius = 0.5f)
        {
            if (!initialSyncDone || obstaclesDirty) RefreshObstacles(force: true);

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

        #endregion

        #region Post-Construction Unit Eviction

        public void EvictUnitsFromBuilding(BuildingController completedBuilding)
        {
            if (completedBuilding == null) return;
            if (!initialSyncDone || obstaclesDirty) RefreshObstacles(force: true);

            if (!TryBuildObstacleFromGameObject(
                completedBuilding.gameObject,
                preferCircle: false,
                overrideRadius: 0f,
                includeTriggers: true,
                out PathObstacle2D buildingObs))
            {
                return;
            }

            BuildingController anchorBuilding = FindAnchorTownCenter(completedBuilding.OwnerPlayerId, completedBuilding);
            Vector2? anchorPoint = null;
            int anchorOwnerId = 0;
            if (anchorBuilding != null)
            {
                Vector3 ap = anchorBuilding.transform.position;
                anchorPoint = new Vector2(ap.x, ap.z);
                anchorOwnerId = anchorBuilding.gameObject.GetInstanceID();
            }

            var units = EntityRegistry.AllUnits;
            for (int i = 0; i < units.Count; i++)
            {
                UnitController unit = units[i];
                if (unit == null || !unit.IsAlive) continue;

                Vector3 unitPos3 = unit.transform.position;
                Vector2 unitPos2 = new Vector2(unitPos3.x, unitPos3.z);
                float radius = unit.AgentRadius;

                bool overlappingBuilding = buildingObs.ContainsPoint(unitPos2, radius + 0.08f);
                if (overlappingBuilding)
                {
                    Vector2 push2D = buildingObs.ClosestPointOnBoundary(unitPos2, radius + 0.22f);
                    bool pushSpotFits = !solver.IsPointBlocked(push2D, radius, ignoredOwnerId: 0);

                    if (pushSpotFits && anchorPoint.HasValue)
                    {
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
            var buildings = EntityRegistry.AllBuildings;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b == null || b == exclude || !b.IsAlive || !b.IsConstructed) continue;
                if (b.BuildingType == BuildingType.TownCenter && b.BelongsTo(ownerPlayerId)) return b;
                if (b.BuildingType == BuildingType.TownCenter && fallback == null) fallback = b;
            }
            return fallback;
        }

        #endregion

        #region Building & Resource Reachability

        public bool CanWorkerReachResourceNode(Vector3 workerPos, ResourceNode node, float workerRadius, float gatherRange)
        {
            if (node == null || node.IsDepleted) return false;
            if (!initialSyncDone || obstaclesDirty) RefreshObstacles(force: true);

            Vector2 origin = new Vector2(workerPos.x, workerPos.z);
            Vector2 target = new Vector2(node.transform.position.x, node.transform.position.z);
            pathBuffer2D.Clear();
            return solver.FindPath(origin, target, workerRadius, node.gameObject.GetInstanceID(), gatherRange, pathBuffer2D);
        }

        public bool CanWorkerReachBuilding(Vector3 workerPos, BuildingController site, float workerRadius, float buildRange)
        {
            if (site == null || !site.IsAlive) return false;
            if (!initialSyncDone || obstaclesDirty) RefreshObstacles(force: true);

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

        public bool IsBuildingReachableByWorkers(BuildingController site, float defaultBuildRange = 1.0f)
        {
            if (site == null || !site.IsAlive) return false;
            if (!initialSyncDone || obstaclesDirty) RefreshObstacles(force: true);

            if (!TryBuildObstacleFromGameObject(
                site.gameObject,
                preferCircle: false,
                overrideRadius: 0f,
                includeTriggers: true,
                out PathObstacle2D siteObs))
            {
                return true;
            }

            var workers = EntityRegistry.AllWorkers;
            bool anyWorkerExists = false;

            for (int i = 0; i < workers.Count; i++)
            {
                var w = workers[i];
                if (w == null || !w.IsAlive || !w.BelongsTo(site.OwnerPlayerId)) continue;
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

            if (siteObs.DistanceToSurface(origin) <= buildRange &&
                !solver.IsPointBlocked(origin, workerRadius, siteOwnerId))
            {
                return true;
            }

            if (!isSolidObstacle && !solver.IsPointBlocked(siteObs.Center, workerRadius, ignoredOwnerId: 0))
            {
                pathBuffer2D.Clear();
                if (solver.FindPath(origin, siteObs.Center, workerRadius, 0, 0f, pathBuffer2D))
                {
                    return true;
                }
            }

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

        private float nextGlobalWanderPickTime = 0f;

        public bool TryGetRandomTownWanderPoint(
            Vector3 workerPos,
            int ownerPlayerId,
            float agentRadius,
            out Vector3 wanderPoint)
        {
            wanderPoint = workerPos;

            // Global throttle: at most 1 idle wander calculation per 0.15s across all workers
            if (Time.time < nextGlobalWanderPickTime) return false;
            nextGlobalWanderPickTime = Time.time + 0.15f;

            if (!initialSyncDone || obstaclesDirty) RefreshObstacles(force: true);

            var buildings = EntityRegistry.AllBuildings;
            int townCount = 0;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b != null && b.IsAlive && b.IsConstructed && b.BelongsTo(ownerPlayerId) &&
                    (b.BuildingType == BuildingType.TownCenter || b.BuildingType == BuildingType.House))
                {
                    townCount++;
                }
            }

            if (townCount == 0) return false;

            Vector2 origin2D = new Vector2(workerPos.x, workerPos.z);

            // Fast O(1) direct-LOS wander spots only (never triggers full A* searches for casual strolling!)
            for (int attempt = 0; attempt < 4; attempt++)
            {
                int pick = UnityEngine.Random.Range(0, townCount);
                BuildingController target = null;
                for (int i = 0; i < buildings.Count; i++)
                {
                    var b = buildings[i];
                    if (b == null || !b.IsAlive || !b.IsConstructed || !b.BelongsTo(ownerPlayerId)) continue;
                    if (b.BuildingType != BuildingType.TownCenter && b.BuildingType != BuildingType.House) continue;
                    if (pick-- == 0) { target = b; break; }
                }
                if (target == null) continue;

                Vector3 tp = target.transform.position;
                Vector2 center2D = new Vector2(tp.x, tp.z);
                float angle = UnityEngine.Random.Range(0f, Mathf.PI * 2f);
                float baseRadius = target.BuildingType == BuildingType.TownCenter ? 2.2f : 1.5f;
                float distFromCenter = baseRadius + agentRadius + UnityEngine.Random.Range(1.2f, 3.8f);

                Vector2 pt = center2D + new Vector2(Mathf.Cos(angle) * distFromCenter, Mathf.Sin(angle) * distFromCenter);

                if ((pt - origin2D).sqrMagnitude < 2.25f) continue;
                if (solver.IsPointBlocked(pt, agentRadius, ignoredOwnerId: 0)) continue;

                if (solver.HasLineOfSight(origin2D, pt, agentRadius, 0))
                {
                    wanderPoint = new Vector3(pt.x, workerPos.y, pt.y);
                    return true;
                }
            }

            return false;
        }

        #endregion

        #region Crowding & Obstacle Extraction Helpers

        private float EvaluateApproachCrowding(Vector2 point, UnitController requester)
        {
            float penalty = 0f;
            const float crowdRadius = 1.25f;
            const float crowdRadiusSq = crowdRadius * crowdRadius;

            EntityRegistry.QueryEntitiesInRadius(new Vector3(point.x, 0f, point.y), crowdRadius + 1.5f, nearbyEntitiesScratch);
            for (int i = 0; i < nearbyEntitiesScratch.Count; i++)
            {
                if (!(nearbyEntitiesScratch[i] is UnitController u)) continue;
                if (u == requester || !u.IsAlive) continue;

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

        #endregion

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
            var obsList = solver.StaticObstacles;
            if (obsList == null) return;

            float inflate = defaultAgentRadius + 0.12f;
            const float y = 0.08f;

            Gizmos.color = new Color(1f, 0.55f, 0.1f, 0.85f);
            for (int i = 0; i < obsList.Count; i++)
            {
                var o = obsList[i];
                if (o.Shape == ObstacleShape2D.Circle)
                {
                    DrawCircleGizmo(o.Center, o.Radius + inflate, y, 12);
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
