using System;
using System.Collections.Generic;
using UnityEngine;

namespace RTS.Pathfinding
{
    /// <summary>
    /// Continuous-space (gridless) Visibility Graph A* pathfinder in the 2D XZ plane.
    ///
    /// How it works without a grid:
    /// 1. Each obstacle (building OBB or round tree/node circle) is inflated by the unit's radius + clearance.
    /// 2. The outer corners of every obstacle that are not inside another obstacle form the nodes of a graph.
    /// 3. A* searches this graph using Euclidean distance as an admissible heuristic, evaluating visibility
    ///    edges lazily (on demand) and caching static vertex-to-vertex visibility until obstacles change.
    /// 4. When targeting an obstacle itself (e.g., chopping a tree, building a house, depositing at Town Center),
    ///    all unobstructed perimeter approach points of that target act as goal candidates so A* automatically
    ///    routes to the shortest reachable side.
    /// </summary>
    public class VisibilityGraphAStar
    {
        // Small gap between the blocking footprint and the corner vertex placement so tangent edges
        // never falsely trigger self-intersection from floating-point rounding.
        private const float VertexMargin = 0.06f;
        private const float EscapeMargin = 0.08f;
        private const float DefaultClearance = 0.12f;

        private struct Aabb2D
        {
            public float MinX, MaxX, MinZ, MaxZ;
        }

        private readonly List<PathObstacle2D> staticObstacles = new List<PathObstacle2D>();
        private readonly List<Aabb2D> staticAabbs = new List<Aabb2D>();
        private readonly List<Vector2> staticVertices = new List<Vector2>();
        private readonly List<int> staticVertexOwnerIds = new List<int>();

        // Lazy symmetric visibility cache for static vertices: 0 = unknown, 1 = visible, -1 = blocked
        private sbyte[] visibilityCache = Array.Empty<sbyte>();
        private int cachedVertexCount = 0;
        private float cachedBlockInflate = -1f;
        private int cachedVersion = -1;

        // Reusable scratch buffers to keep GC allocations minimal during queries
        private readonly List<PathObstacle2D> queryObstacles = new List<PathObstacle2D>();
        private readonly List<Aabb2D> queryAabbs = new List<Aabb2D>();
        private readonly List<Vector2> queryNodes = new List<Vector2>();
        private readonly List<Vector2> candidateApproachPoints = new List<Vector2>();
        private readonly List<Vector2> rawPath = new List<Vector2>();
        private readonly MinHeap openSet = new MinHeap();

        private float[] gScore = Array.Empty<float>();
        private int[] parent = Array.Empty<int>();
        private byte[] closed = Array.Empty<byte>();
        private byte[] isGoalNode = Array.Empty<byte>();
        private float[] goalPenalty = Array.Empty<float>();

        public IReadOnlyList<PathObstacle2D> StaticObstacles => staticObstacles;
        public IReadOnlyList<Vector2> StaticVertices => staticVertices;
        public int ObstacleVersion => cachedVersion;

        /// <summary>
        /// Replace the static obstacle set (buildings, trees, resource nodes, custom obstacles).
        /// Invalidates the lazy visibility graph cache.
        /// </summary>
        public void SetStaticObstacles(IReadOnlyList<PathObstacle2D> obstacles, int version, float defaultAgentRadius = 0.5f)
        {
            staticObstacles.Clear();
            if (obstacles != null)
            {
                for (int i = 0; i < obstacles.Count; i++)
                {
                    staticObstacles.Add(obstacles[i]);
                }
            }

            cachedVersion = version;
            RebuildStaticCache(defaultAgentRadius + DefaultClearance);
        }

        private void RebuildStaticCache(float blockInflate)
        {
            cachedBlockInflate = blockInflate;
            float vertexInflate = blockInflate + VertexMargin;

            staticAabbs.Clear();
            for (int i = 0; i < staticObstacles.Count; i++)
            {
                staticObstacles[i].GetInflatedAabb(blockInflate, out float minX, out float maxX, out float minZ, out float maxZ);
                staticAabbs.Add(new Aabb2D { MinX = minX, MaxX = maxX, MinZ = minZ, MaxZ = maxZ });
            }

            staticVertices.Clear();
            staticVertexOwnerIds.Clear();
            var tempVerts = new List<Vector2>(8);

            for (int i = 0; i < staticObstacles.Count; i++)
            {
                tempVerts.Clear();
                staticObstacles[i].AppendGraphVertices(vertexInflate, tempVerts);
                int ownerId = staticObstacles[i].OwnerId;

                for (int v = 0; v < tempVerts.Count; v++)
                {
                    Vector2 candidate = tempVerts[v];
                    if (!IsPointBlocked(candidate, staticObstacles, staticAabbs, blockInflate, ignoredOwnerId: ownerId))
                    {
                        staticVertices.Add(candidate);
                        staticVertexOwnerIds.Add(ownerId);
                    }
                }
            }

            cachedVertexCount = staticVertices.Count;
            int cacheSize = cachedVertexCount * cachedVertexCount;
            if (visibilityCache.Length < cacheSize)
            {
                visibilityCache = new sbyte[cacheSize];
            }
            else if (cacheSize > 0)
            {
                Array.Clear(visibilityCache, 0, cacheSize);
            }
        }

        /// <summary>
        /// Checks if the straight segment [a, b] is clear of all static obstacles for the given agent radius.
        /// </summary>
        public bool HasLineOfSight(Vector2 a, Vector2 b, float agentRadius, int ignoredOwnerId = 0)
        {
            float blockInflate = agentRadius + DefaultClearance;
            if (Mathf.Abs(blockInflate - cachedBlockInflate) > 0.005f)
            {
                RebuildStaticCache(blockInflate);
            }

            return HasLineOfSightInternal(a, b, staticObstacles, staticAabbs, blockInflate, ignoredOwnerId);
        }

        /// <summary>
        /// Returns true if <paramref name="point"/> lies inside any static obstacle inflated for <paramref name="agentRadius"/>.
        /// </summary>
        public bool IsPointBlocked(Vector2 point, float agentRadius, int ignoredOwnerId = 0)
        {
            float blockInflate = agentRadius + DefaultClearance;
            if (Mathf.Abs(blockInflate - cachedBlockInflate) > 0.005f)
            {
                RebuildStaticCache(blockInflate);
            }

            return IsPointBlocked(point, staticObstacles, staticAabbs, blockInflate, ignoredOwnerId);
        }

        /// <summary>
        /// Finds the nearest free point around <paramref name="origin"/> where a unit of <paramref name="agentRadius"/>
        /// fits cleanly outside all solid obstacles. When <paramref name="mustReachPoint"/> is provided, prefers a free
        /// point that can actually pathfind to that reference point (preventing teleports into another enclosed pocket).
        /// </summary>
        public bool TryFindNearestFreeSpace(
            Vector2 origin,
            float agentRadius,
            out Vector2 result,
            Vector2? mustReachPoint = null,
            int mustReachTargetOwnerId = 0)
        {
            float blockInflate = agentRadius + DefaultClearance;
            if (Mathf.Abs(blockInflate - cachedBlockInflate) > 0.005f)
            {
                RebuildStaticCache(blockInflate);
            }

            var probePath = new List<Vector2>(8);
            bool hasBestReachable = false;
            Vector2 bestReachable = origin;
            float bestReachableDistSq = float.PositiveInfinity;

            bool hasBestAny = false;
            Vector2 bestAny = origin;
            float bestAnyDistSq = float.PositiveInfinity;

            // 1. Check expanding concentric rings around origin
            float[] radii = { 0.6f, 1.2f, 1.9f, 2.7f, 3.6f, 4.8f, 6.2f, 8.0f, 10.5f, 13.5f, 18.0f };
            const int angleSteps = 24;

            for (int rIdx = 0; rIdx < radii.Length; rIdx++)
            {
                float r = radii[rIdx];
                if (hasBestReachable && r * r >= bestReachableDistSq) break;

                for (int s = 0; s < angleSteps; s++)
                {
                    float angle = s * (Mathf.PI * 2f / angleSteps);
                    Vector2 cand = origin + new Vector2(Mathf.Cos(angle) * r, Mathf.Sin(angle) * r);
                    if (IsPointBlocked(cand, staticObstacles, staticAabbs, blockInflate, ignoredOwnerId: 0))
                        continue;

                    float dSq = (cand - origin).sqrMagnitude;
                    if (dSq < bestAnyDistSq)
                    {
                        hasBestAny = true;
                        bestAny = cand;
                        bestAnyDistSq = dSq;
                    }

                    if (mustReachPoint.HasValue)
                    {
                        if (dSq < bestReachableDistSq &&
                            FindPath(cand, mustReachPoint.Value, agentRadius, mustReachTargetOwnerId, 1.0f, probePath))
                        {
                            hasBestReachable = true;
                            bestReachable = cand;
                            bestReachableDistSq = dSq;
                        }
                    }
                    else
                    {
                        hasBestReachable = true;
                        bestReachable = cand;
                        bestReachableDistSq = dSq;
                    }
                }
            }

            // 2. Also inspect static visibility vertices in case the nearest exit lies right on a corner
            for (int i = 0; i < staticVertices.Count; i++)
            {
                Vector2 cand = staticVertices[i];
                float dSq = (cand - origin).sqrMagnitude;
                if (hasBestReachable && dSq >= bestReachableDistSq) continue;
                if (IsPointBlocked(cand, staticObstacles, staticAabbs, blockInflate, ignoredOwnerId: 0))
                    continue;

                if (dSq < bestAnyDistSq)
                {
                    hasBestAny = true;
                    bestAny = cand;
                    bestAnyDistSq = dSq;
                }

                if (!mustReachPoint.HasValue ||
                    FindPath(cand, mustReachPoint.Value, agentRadius, mustReachTargetOwnerId, 1.0f, probePath))
                {
                    hasBestReachable = true;
                    bestReachable = cand;
                    bestReachableDistSq = dSq;
                }
            }

            if (hasBestReachable)
            {
                result = bestReachable;
                return true;
            }

            if (hasBestAny)
            {
                result = bestAny;
                return true;
            }

            result = origin;
            return false;
        }

        /// <summary>
        /// Finds a continuous-space shortest path from <paramref name="start"/> to <paramref name="goal"/>
        /// using Visibility Graph A*.
        /// </summary>
        /// <param name="start">Starting XZ position.</param>
        /// <param name="goal">Goal XZ position (can be inside an obstacle if approaching a building/tree).</param>
        /// <param name="agentRadius">Radius of the moving unit (e.g. 0.5f for workers).</param>
        /// <param name="targetObstacleOwnerId">
        /// Optional instance ID of a target building/resource node the unit wants to approach.
        /// When non-zero (or when goal falls inside an obstacle), A* routes to the best unobstructed
        /// perimeter approach point around that obstacle.
        /// </param>
        /// <param name="desiredStopRange">
        /// Optional interaction range from target surface (e.g. gatherRange/buildRange/dropoffRange).
        /// Used to ensure approach points sit comfortably within interaction range.
        /// </param>
        /// <param name="outWaypoints">Filled with world XZ waypoints (excluding start).</param>
        /// <param name="extraObstacles">Optional temporary obstacles (e.g. stationary blocking units during stuck recovery).</param>
        /// <param name="approachPenalty">Optional penalty function for perimeter approach points to spread crowds.</param>
        /// <returns>True if a path to the goal (or target perimeter) was found; false if only a closest-reachable fallback was produced.</returns>
        public bool FindPath(
            Vector2 start,
            Vector2 goal,
            float agentRadius,
            int targetObstacleOwnerId,
            float desiredStopRange,
            List<Vector2> outWaypoints,
            IReadOnlyList<PathObstacle2D> extraObstacles = null,
            Func<Vector2, float> approachPenalty = null)
        {
            outWaypoints.Clear();

            float blockInflate = agentRadius + DefaultClearance;
            float vertexInflate = blockInflate + VertexMargin;
            bool hasExtra = extraObstacles != null && extraObstacles.Count > 0;

            if (!hasExtra && Mathf.Abs(blockInflate - cachedBlockInflate) > 0.005f)
            {
                RebuildStaticCache(blockInflate);
            }

            // Assemble active obstacle list for this query
            IReadOnlyList<PathObstacle2D> obstacles;
            IReadOnlyList<Aabb2D> aabbs;
            bool useStaticCache = !hasExtra && Mathf.Abs(blockInflate - cachedBlockInflate) <= 0.005f;

            if (useStaticCache)
            {
                obstacles = staticObstacles;
                aabbs = staticAabbs;
            }
            else
            {
                queryObstacles.Clear();
                queryAabbs.Clear();
                for (int i = 0; i < staticObstacles.Count; i++)
                {
                    var o = staticObstacles[i];
                    queryObstacles.Add(o);
                    o.GetInflatedAabb(blockInflate, out float minX, out float maxX, out float minZ, out float maxZ);
                    queryAabbs.Add(new Aabb2D { MinX = minX, MaxX = maxX, MinZ = minZ, MaxZ = maxZ });
                }
                if (hasExtra)
                {
                    for (int i = 0; i < extraObstacles.Count; i++)
                    {
                        var o = extraObstacles[i];
                        queryObstacles.Add(o);
                        o.GetInflatedAabb(blockInflate, out float minX, out float maxX, out float minZ, out float maxZ);
                        queryAabbs.Add(new Aabb2D { MinX = minX, MaxX = maxX, MinZ = minZ, MaxZ = maxZ });
                    }
                }
                obstacles = queryObstacles;
                aabbs = queryAabbs;
            }

            // 1. Determine whether we are approaching a specific obstacle (explicit target or goal inside an obstacle)
            int targetIdx = -1;
            if (targetObstacleOwnerId != 0)
            {
                for (int i = 0; i < obstacles.Count; i++)
                {
                    if (obstacles[i].OwnerId == targetObstacleOwnerId)
                    {
                        targetIdx = i;
                        break;
                    }
                }
            }
            if (targetIdx < 0)
            {
                // If player right-clicked directly on an obstacle, treat it as the approached obstacle
                for (int i = 0; i < obstacles.Count; i++)
                {
                    if (obstacles[i].ContainsPoint(goal, blockInflate))
                    {
                        targetIdx = i;
                        break;
                    }
                }
            }

            int targetOwnerId = targetIdx >= 0 ? obstacles[targetIdx].OwnerId : 0;

            // 2. Escape start if the unit currently sits inside an obstacle's inflated clearance margin
            Vector2 effectiveStart = start;
            bool escapedStart = false;
            if (IsPointBlocked(start, obstacles, aabbs, blockInflate, ignoredOwnerId: 0))
            {
                effectiveStart = FindNearestFreePoint(start, obstacles, aabbs, blockInflate, vertexInflate + EscapeMargin);
                escapedStart = (effectiveStart - start).sqrMagnitude > 0.0025f;
            }

            // 3. Build goal candidate list
            candidateApproachPoints.Clear();
            float targetBlockInflate = blockInflate;
            if (targetIdx >= 0)
            {
                PathObstacle2D targetObs = obstacles[targetIdx];

                // Compute safe approach offset that stays outside the collider AND within desiredStopRange
                float approachInflate = vertexInflate;
                if (desiredStopRange > 0f)
                {
                    // Stay strictly outside the solid collider (agentRadius + 0.06) while fitting inside desiredStopRange
                    float maxInsideRange = Mathf.Max(agentRadius + 0.06f, desiredStopRange - 0.12f);
                    approachInflate = Mathf.Min(approachInflate, maxInsideRange);
                }

                // Target obstacle's own blocking radius stays strictly below approachInflate so valid
                // approach segments never self-intersect, while paths still cannot cut THROUGH the target!
                targetBlockInflate = Mathf.Min(blockInflate, Mathf.Max(agentRadius + 0.02f, approachInflate - 0.02f));

                // Include direct closest face-approach point from effectiveStart first
                // (never places a diagonal box corner at sqrt(2) * approachInflate away!)
                Vector2 closestBoundary = targetObs.ClosestApproachPoint(effectiveStart, approachInflate);
                if (!IsPointBlocked(closestBoundary, obstacles, aabbs, blockInflate, ignoredOwnerId: targetOwnerId))
                {
                    candidateApproachPoints.Add(closestBoundary);
                }

                // Also add perimeter approach points so A* can route around to ANY unobstructed side
                var perimeter = new List<Vector2>(16);
                targetObs.AppendApproachPoints(approachInflate, perimeter);
                for (int i = 0; i < perimeter.Count; i++)
                {
                    Vector2 p = perimeter[i];
                    if (!IsPointBlocked(p, obstacles, aabbs, blockInflate, ignoredOwnerId: targetOwnerId))
                    {
                        candidateApproachPoints.Add(p);
                    }
                }

                // If every point at tight approachInflate was blocked (e.g. obstacle tightly surrounded),
                // try slightly wider ring so we still get as close as physically possible
                if (candidateApproachPoints.Count == 0)
                {
                    perimeter.Clear();
                    targetObs.AppendApproachPoints(vertexInflate + 0.35f, perimeter);
                    for (int i = 0; i < perimeter.Count; i++)
                    {
                        if (!IsPointBlocked(perimeter[i], obstacles, aabbs, blockInflate, ignoredOwnerId: targetOwnerId))
                        {
                            candidateApproachPoints.Add(perimeter[i]);
                        }
                    }
                }

                // Fast path: if direct closest boundary point has clear LOS and no crowding penalty overrides it
                if (candidateApproachPoints.Count > 0 && approachPenalty == null)
                {
                    Vector2 direct = candidateApproachPoints[0];
                    if (HasApproachLineOfSight(effectiveStart, direct, obstacles, aabbs, blockInflate, targetIdx, targetBlockInflate))
                    {
                        if (escapedStart && !HasApproachLineOfSight(start, direct, obstacles, aabbs, agentRadius + 0.02f, targetIdx, agentRadius + 0.01f))
                        {
                            outWaypoints.Add(effectiveStart);
                        }
                        outWaypoints.Add(direct);
                        return true;
                    }
                }
            }
            else
            {
                // Free-space goal: check direct LOS fast path!
                if (HasLineOfSightInternal(effectiveStart, goal, obstacles, aabbs, blockInflate, ignoredOwnerId: 0))
                {
                    if (escapedStart && !HasLineOfSightInternal(start, goal, obstacles, aabbs, agentRadius + 0.02f, 0))
                    {
                        outWaypoints.Add(effectiveStart);
                    }
                    outWaypoints.Add(goal);
                    return true;
                }

                candidateApproachPoints.Add(goal);
            }

            if (candidateApproachPoints.Count == 0)
            {
                // Target is completely surrounded; still run A* toward target center for closest-reachable fallback
                candidateApproachPoints.Add(goal);
            }

            // 4. Assemble visibility graph node list:
            //    [0 .. staticCount - 1]         : obstacle vertices
            //    [staticCount .. startIdx - 1]  : extra obstacle vertices (if any)
            //    [startIdx]                     : effectiveStart
            //    [goalStartIdx .. totalNodes-1] : goal / approach candidates
            queryNodes.Clear();
            int staticNodeCount;

            if (useStaticCache)
            {
                staticNodeCount = staticVertices.Count;
                for (int i = 0; i < staticNodeCount; i++)
                {
                    queryNodes.Add(staticVertices[i]);
                }
            }
            else
            {
                var tempVerts = new List<Vector2>(8);
                for (int i = 0; i < obstacles.Count; i++)
                {
                    tempVerts.Clear();
                    obstacles[i].AppendGraphVertices(vertexInflate, tempVerts);
                    int ownerId = obstacles[i].OwnerId;
                    for (int v = 0; v < tempVerts.Count; v++)
                    {
                        if (!IsPointBlocked(tempVerts[v], obstacles, aabbs, blockInflate, ignoredOwnerId: ownerId))
                        {
                            queryNodes.Add(tempVerts[v]);
                        }
                    }
                }
                staticNodeCount = 0; // Cannot index static visibility cache when extra obstacles are present
            }

            int startIdx = queryNodes.Count;
            queryNodes.Add(effectiveStart);

            int goalStartIdx = queryNodes.Count;
            for (int i = 0; i < candidateApproachPoints.Count; i++)
            {
                queryNodes.Add(candidateApproachPoints[i]);
            }

            int totalNodes = queryNodes.Count;
            EnsureSearchArrays(totalNodes);

            for (int i = 0; i < totalNodes; i++)
            {
                gScore[i] = float.PositiveInfinity;
                parent[i] = -1;
                closed[i] = 0;
                isGoalNode[i] = 0;
                goalPenalty[i] = 0f;
            }

            // Compute heuristic reference center (for single goal it's exact; for target obstacle,
            // heuristic is distance to target center minus outer radius so h remains admissible!)
            Vector2 heuristicCenter = goal;
            float heuristicRadiusDiscount = 0f;
            if (targetIdx >= 0)
            {
                heuristicCenter = obstacles[targetIdx].Center;
                float maxDist = 0f;
                for (int i = goalStartIdx; i < totalNodes; i++)
                {
                    float d = Vector2.Distance(queryNodes[i], heuristicCenter);
                    if (d > maxDist) maxDist = d;
                }
                heuristicRadiusDiscount = maxDist;
            }

            for (int i = goalStartIdx; i < totalNodes; i++)
            {
                isGoalNode[i] = 1;
                if (approachPenalty != null)
                {
                    goalPenalty[i] = Mathf.Max(0f, approachPenalty(queryNodes[i]));
                }
            }

            // 5. Run A* search with lazy visibility evaluation
            openSet.Clear();
            gScore[startIdx] = 0f;
            openSet.Push(startIdx, Heuristic(effectiveStart, heuristicCenter, heuristicRadiusDiscount));

            int reachedGoalIdx = -1;
            float bestGoalCost = float.PositiveInfinity;

            int closestFallbackIdx = startIdx;
            float closestFallbackDistSq = (effectiveStart - heuristicCenter).sqrMagnitude;

            while (openSet.Count > 0)
            {
                int u = openSet.Pop(out float uF);

                if (closed[u] != 0) continue;
                if (uF >= bestGoalCost) break; // Optimal solution already guaranteed!
                closed[u] = 1;

                Vector2 uPos = queryNodes[u];

                if (isGoalNode[u] != 0)
                {
                    float totalCost = gScore[u] + goalPenalty[u];
                    if (totalCost < bestGoalCost)
                    {
                        bestGoalCost = totalCost;
                        reachedGoalIdx = u;
                    }
                    continue;
                }

                // Track closest reachable vertex in case destination is completely walled off
                float distSqToGoal = (uPos - heuristicCenter).sqrMagnitude;
                if (distSqToGoal < closestFallbackDistSq)
                {
                    closestFallbackDistSq = distSqToGoal;
                    closestFallbackIdx = u;
                }

                float gU = gScore[u];

                // Expand goal candidates first so bestGoalCost tightens early
                for (int v = goalStartIdx; v < totalNodes; v++)
                {
                    if (closed[v] != 0) continue;

                    Vector2 vPos = queryNodes[v];
                    float edgeDist = Vector2.Distance(uPos, vPos);
                    float tentativeG = gU + edgeDist;
                    float totalWithPenalty = tentativeG + goalPenalty[v];

                    if (tentativeG >= gScore[v] || totalWithPenalty >= bestGoalCost) continue;

                    // Check all obstacles at blockInflate and the target itself at targetBlockInflate
                    // so we can touch the target's perimeter without cutting through its interior!
                    if (!HasApproachLineOfSight(uPos, vPos, obstacles, aabbs, blockInflate, targetIdx, targetBlockInflate))
                        continue;

                    gScore[v] = tentativeG;
                    parent[v] = u;
                    openSet.Push(v, totalWithPenalty);
                }

                // Expand obstacle vertices
                for (int v = 0; v < startIdx; v++)
                {
                    if (closed[v] != 0 || v == u) continue;

                    Vector2 vPos = queryNodes[v];
                    float edgeDist = Vector2.Distance(uPos, vPos);
                    float tentativeG = gU + edgeDist;
                    if (tentativeG >= gScore[v]) continue;

                    float fV = tentativeG + Heuristic(vPos, heuristicCenter, heuristicRadiusDiscount);
                    if (fV >= bestGoalCost) continue;

                    bool visible;
                    if (useStaticCache && u < staticNodeCount && v < staticNodeCount)
                    {
                        visible = CheckCachedStaticVisibility(u, v, blockInflate);
                    }
                    else
                    {
                        visible = HasLineOfSightInternal(uPos, vPos, obstacles, aabbs, blockInflate, ignoredOwnerId: 0);
                    }

                    if (!visible) continue;

                    gScore[v] = tentativeG;
                    parent[v] = u;
                    openSet.Push(v, fV);
                }
            }

            // 6. Reconstruct path
            bool foundGoal = reachedGoalIdx >= 0;
            int endIdx = foundGoal ? reachedGoalIdx : closestFallbackIdx;

            if (endIdx == startIdx)
            {
                // Already at the closest reachable spot
                if (escapedStart) outWaypoints.Add(effectiveStart);
                return foundGoal;
            }

            rawPath.Clear();
            int cur = endIdx;
            int safety = totalNodes + 2;
            while (cur >= 0 && cur != startIdx && safety-- > 0)
            {
                rawPath.Add(queryNodes[cur]);
                cur = parent[cur];
            }
            rawPath.Reverse();

            // Prepend escape point only if start cannot see rawPath[0] cleanly
            if (escapedStart && rawPath.Count > 0)
            {
                bool directFromStartClear = (rawPath.Count == 1 && targetIdx >= 0)
                    ? HasApproachLineOfSight(start, rawPath[0], obstacles, aabbs, agentRadius + 0.02f, targetIdx, agentRadius + 0.01f)
                    : HasLineOfSightInternal(start, rawPath[0], obstacles, aabbs, agentRadius + 0.02f, ignoredOwnerId: 0);

                if (!directFromStartClear)
                {
                    outWaypoints.Add(effectiveStart);
                }
            }

            // Copy waypoints while skipping any near-duplicate points
            Vector2 lastAdded = outWaypoints.Count > 0 ? outWaypoints[outWaypoints.Count - 1] : start;
            for (int i = 0; i < rawPath.Count; i++)
            {
                if ((rawPath[i] - lastAdded).sqrMagnitude > 0.0025f)
                {
                    outWaypoints.Add(rawPath[i]);
                    lastAdded = rawPath[i];
                }
            }

            return foundGoal;
        }

        private bool CheckCachedStaticVisibility(int u, int v, float blockInflate)
        {
            int idx = u * cachedVertexCount + v;
            sbyte cached = visibilityCache[idx];
            if (cached != 0) return cached > 0;

            bool vis = HasLineOfSightInternal(
                staticVertices[u], staticVertices[v],
                staticObstacles, staticAabbs, blockInflate, ignoredOwnerId: 0);

            sbyte val = (sbyte)(vis ? 1 : -1);
            visibilityCache[idx] = val;
            visibilityCache[v * cachedVertexCount + u] = val;
            return vis;
        }

        private static float Heuristic(Vector2 pos, Vector2 goalCenter, float radiusDiscount)
        {
            float d = Vector2.Distance(pos, goalCenter) - radiusDiscount;
            return d > 0f ? d : 0f;
        }

        private static bool IsPointBlocked(
            Vector2 point,
            IReadOnlyList<PathObstacle2D> obstacles,
            IReadOnlyList<Aabb2D> aabbs,
            float blockInflate,
            int ignoredOwnerId)
        {
            for (int i = 0; i < obstacles.Count; i++)
            {
                if (ignoredOwnerId != 0 && obstacles[i].OwnerId == ignoredOwnerId) continue;

                Aabb2D box = aabbs[i];
                if (point.x <= box.MinX || point.x >= box.MaxX || point.y <= box.MinZ || point.y >= box.MaxZ)
                    continue;

                if (obstacles[i].ContainsPoint(point, blockInflate))
                    return true;
            }
            return false;
        }

        private static bool HasApproachLineOfSight(
            Vector2 a,
            Vector2 b,
            IReadOnlyList<PathObstacle2D> obstacles,
            IReadOnlyList<Aabb2D> aabbs,
            float blockInflate,
            int targetIdx,
            float targetBlockInflate)
        {
            if (targetIdx < 0)
            {
                return HasLineOfSightInternal(a, b, obstacles, aabbs, blockInflate, ignoredOwnerId: 0);
            }

            if (obstacles[targetIdx].SegmentIntersects(a, b, targetBlockInflate))
            {
                return false;
            }

            return HasLineOfSightInternal(a, b, obstacles, aabbs, blockInflate, ignoredOwnerId: obstacles[targetIdx].OwnerId);
        }

        private static bool HasLineOfSightInternal(
            Vector2 a,
            Vector2 b,
            IReadOnlyList<PathObstacle2D> obstacles,
            IReadOnlyList<Aabb2D> aabbs,
            float blockInflate,
            int ignoredOwnerId)
        {
            float segMinX = a.x < b.x ? a.x : b.x;
            float segMaxX = a.x > b.x ? a.x : b.x;
            float segMinZ = a.y < b.y ? a.y : b.y;
            float segMaxZ = a.y > b.y ? a.y : b.y;

            for (int i = 0; i < obstacles.Count; i++)
            {
                if (ignoredOwnerId != 0 && obstacles[i].OwnerId == ignoredOwnerId) continue;

                Aabb2D box = aabbs[i];
                if (segMaxX <= box.MinX || segMinX >= box.MaxX || segMaxZ <= box.MinZ || segMinZ >= box.MaxZ)
                    continue;

                if (obstacles[i].SegmentIntersects(a, b, blockInflate))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// When a unit starts inside one or more inflated obstacles (e.g. standing flush against a wall/tree),
        /// finds the nearest free point outside all blocking footprints.
        /// </summary>
        private static Vector2 FindNearestFreePoint(
            Vector2 start,
            IReadOnlyList<PathObstacle2D> obstacles,
            IReadOnlyList<Aabb2D> aabbs,
            float blockInflate,
            float escapeInflate)
        {
            Vector2 best = start;
            float bestDistSq = float.PositiveInfinity;

            // First try direct boundary projection from each containing obstacle
            for (int i = 0; i < obstacles.Count; i++)
            {
                if (!obstacles[i].ContainsPoint(start, blockInflate)) continue;

                Vector2 candidate = obstacles[i].ClosestPointOnBoundary(start, escapeInflate);
                if (!IsPointBlocked(candidate, obstacles, aabbs, blockInflate, ignoredOwnerId: 0))
                {
                    float dSq = (candidate - start).sqrMagnitude;
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        best = candidate;
                    }
                }
            }

            if (bestDistSq < float.PositiveInfinity) return best;

            // If wedged between multiple overlapping obstacles, probe expanding rings radially
            // and pick the free point closest to the start (breaking ties smoothly).
            const int ringSteps = 16;
            float[] radii = { 0.35f, 0.7f, 1.15f, 1.7f, 2.5f, 3.5f };
            for (int rIdx = 0; rIdx < radii.Length; rIdx++)
            {
                float r = radii[rIdx];
                bool foundInRing = false;
                Vector2 ringBest = start;
                float ringBestClearance = -1f;

                for (int s = 0; s < ringSteps; s++)
                {
                    float angle = s * (Mathf.PI * 2f / ringSteps);
                    Vector2 candidate = start + new Vector2(Mathf.Cos(angle) * r, Mathf.Sin(angle) * r);
                    if (IsPointBlocked(candidate, obstacles, aabbs, blockInflate, ignoredOwnerId: 0))
                        continue;

                    // Prefer the candidate with the most breathing room from nearby obstacles
                    float minDist = float.PositiveInfinity;
                    for (int i = 0; i < obstacles.Count; i++)
                    {
                        float d = obstacles[i].DistanceToSurface(candidate);
                        if (d < minDist) minDist = d;
                    }
                    if (!foundInRing || minDist > ringBestClearance)
                    {
                        foundInRing = true;
                        ringBestClearance = minDist;
                        ringBest = candidate;
                    }
                }

                if (foundInRing) return ringBest;
            }

            return start;
        }

        private void EnsureSearchArrays(int size)
        {
            if (gScore.Length >= size) return;
            int nextSize = Mathf.Max(size, gScore.Length * 2, 64);
            gScore = new float[nextSize];
            parent = new int[nextSize];
            closed = new byte[nextSize];
            isGoalNode = new byte[nextSize];
            goalPenalty = new float[nextSize];
        }

        /// <summary>Compact binary min-heap for A* open set (netstandard2.1 compatible).</summary>
        private sealed class MinHeap
        {
            private int[] nodes = new int[64];
            private float[] priorities = new float[64];
            private int count = 0;

            public int Count => count;

            public void Clear() => count = 0;

            public void Push(int node, float priority)
            {
                if (count == nodes.Length)
                {
                    int newLen = nodes.Length * 2;
                    Array.Resize(ref nodes, newLen);
                    Array.Resize(ref priorities, newLen);
                }

                int i = count++;
                while (i > 0)
                {
                    int p = (i - 1) >> 1;
                    if (priorities[p] <= priority) break;
                    nodes[i] = nodes[p];
                    priorities[i] = priorities[p];
                    i = p;
                }
                nodes[i] = node;
                priorities[i] = priority;
            }

            public int Pop(out float priority)
            {
                int topNode = nodes[0];
                priority = priorities[0];
                count--;

                if (count > 0)
                {
                    int lastNode = nodes[count];
                    float lastPrio = priorities[count];
                    int i = 0;
                    int half = count >> 1;

                    while (i < half)
                    {
                        int left = (i << 1) + 1;
                        int right = left + 1;
                        int smallest = (right < count && priorities[right] < priorities[left]) ? right : left;

                        if (lastPrio <= priorities[smallest]) break;
                        nodes[i] = nodes[smallest];
                        priorities[i] = priorities[smallest];
                        i = smallest;
                    }

                    nodes[i] = lastNode;
                    priorities[i] = lastPrio;
                }

                return topNode;
            }
        }
    }
}
