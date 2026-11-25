using UnityEngine;
using System.Collections;
using RTS.Construction;
using RTS.Data;
using RTS.Economy;
using RTS.Entities;
using RTS.Buildings;
using RTS.Networking;
using RTS.Pathfinding;

namespace RTS.Units
{
    /// <summary>
    /// Worker flow: idle -> player assigns tree -> walk until within gatherRange of the tree
    /// (any angle) -> cut until empty -> tree despawns -> carry everything to the Town Center
    /// -> deposit -> auto-assign nearest tree.
    /// Range checks use the distance to the nearest point on the tree's collider, so it works for any tree size.
    /// </summary>
    public class WorkerController : UnitController
    {
        [Header("Worker Settings")]
        [Tooltip("Max gap between the worker and the resource node's surface to gather")]
        [SerializeField] private float gatherRange = 1.0f;
        [Tooltip("Max gap between the worker and the Town Center's surface to deposit")]
        [SerializeField] private float dropoffRange = 1.0f;
        [Tooltip("Max resources a worker can carry before returning to the Town Center (applies to Wood, Iron, Gold)")]
        [SerializeField] private int carryCapacity = 10;
        [SerializeField] private float rotationSpeed = 10f;

        [Header("Current State")]
        [SerializeField] private ResourceNode assignedNode;
        [SerializeField] private int carryingAmount = 0;
        [SerializeField] private ResourceType carryingType;

        private PlayerEconomy economy;
        private BuildingController townCenter;
        private Coroutine currentRoutine;
        private BuildingController assignedBuilding;
        private FarmController assignedFarm;

        [Tooltip("Max gap between the worker and a construction site's surface to build")]
        [SerializeField] private float buildRange = 1.0f;

        [Header("Idle Wandering")]
        [Tooltip("When enabled, free idle workers casually stroll around the Town Center and Houses.")]
        [SerializeField] private bool wanderWhenIdle = true;
        [SerializeField] private float idleWanderSpeedScale = 0.55f;
        [SerializeField] private float minIdlePause = 6.0f;
        [SerializeField] private float maxIdlePause = 14.0f;

        private static PlayerEconomy cachedLocalEconomy;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetWorkerStatics()
        {
            cachedLocalEconomy = null;
        }

        private float nextWanderTime = 0f;
        private bool wasMovingLastFrame = false;
        private bool isConscripted = false;

        /// <summary>True when the worker has no task or combat target, i.e. it can be drafted to build or wander.</summary>
        public bool IsFree =>
            !isConscripted &&
            currentRoutine == null &&
            assignedNode == null &&
            assignedBuilding == null &&
            assignedFarm == null &&
            !HasCombatTarget;
        public bool IsConscripted => isConscripted;

        // Workers only auto-engage enemies in proximity when idle (so active gatherers/builders don't abandon work)
        protected override bool CanAutoAcquireTargets => base.CanAutoAcquireTargets && IsFree;
        public float BuildRange => buildRange;
        public BuildingController AssignedBuilding => assignedBuilding;
        public FarmController AssignedFarm => assignedFarm;
        public bool HasAssignedFarm => assignedFarm != null;

        public ResourceNode AssignedNode => assignedNode;
        public bool HasAssignedNode => assignedNode != null;
        public int CarryingAmount => carryingAmount;
        public int CarryCapacity => carryCapacity;
        public ResourceType CarryingType => carryingType;

        public event System.Action<ResourceNode> OnAssignedNode;
        public event System.Action<ResourceNode> OnUnassignedNode;
        public event System.Action OnResourcesDeposited;

        protected override void Awake()
        {
            base.Awake();
            if (ownerPlayerId >= 0) economy = PlayerEconomy.GetForPlayer(ownerPlayerId);
            if (economy == null && !RtsNetworkContext.IsMultiplayerActive)
            {
                if (cachedLocalEconomy == null) cachedLocalEconomy = FindFirstObjectByType<PlayerEconomy>();
                economy = cachedLocalEconomy;
            }
            nextWanderTime = Time.time + Random.Range(minIdlePause, maxIdlePause);
        }

        public override void Initialize(UnitData data, int playerId)
        {
            base.Initialize(data, playerId);
            economy = PlayerEconomy.GetForPlayer(playerId);
            townCenter = FindTownCenter();
        }

        public void ApplyNetworkWorkerState(int netCarryingAmount, ResourceType netCarryingType, bool netIsGathering)
        {
            carryingAmount = netCarryingAmount;
            carryingType = netCarryingType;
            isGathering = netIsGathering;
        }

        protected override void Update()
        {
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative) return;
            base.Update();
            if (!IsAlive) return;
            UpdateIdleWandering();
        }

        private void UpdateIdleWandering()
        {
            if (!wanderWhenIdle || !isWorker) return;

            if (!IsFree)
            {
                wasMovingLastFrame = isMoving;
                return;
            }

            // Whenever the worker just finished walking (wander or manual move), pause briefly before strolling again
            if (wasMovingLastFrame && !isMoving)
            {
                nextWanderTime = Time.time + Random.Range(minIdlePause, maxIdlePause);
            }
            wasMovingLastFrame = isMoving;

            if (isMoving || Time.time < nextWanderTime) return;

            var pf = PathfindingManager.GetOrCreate();
            if (pf.TryGetRandomTownWanderPoint(transform.position, ownerPlayerId, agentRadius, out Vector3 wanderDest))
            {
                MoveToWithSpeedScale(wanderDest, idleWanderSpeedScale);
                wasMovingLastFrame = isMoving;
            }
            else
            {
                nextWanderTime = Time.time + 2.0f;
            }
        }

        private BuildingController FindTownCenter()
        {
            int targetOwner = ownerPlayerId >= 0 ? ownerPlayerId : 0;
            BuildingController bestTc = null;
            float bestDistSq = float.MaxValue;
            Vector3 here = transform.position;

            var buildings = RTS.Core.EntityRegistry.AllBuildings;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b == null || !b.IsAlive || !b.IsConstructed) continue;
                if (!b.BelongsTo(targetOwner)) continue;
                if (b.BuildingType != BuildingType.TownCenter) continue;

                float dSq = (b.transform.position - here).sqrMagnitude;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestTc = b;
                }
            }
            return bestTc;
        }

        #region Commands

        /// <summary>Player (or auto-assign) sends this worker to gather from a resource node (tree, iron, or gold).</summary>
        public bool AssignToNode(ResourceNode node)
        {
            if (!isWorker || node == null || node.IsDepleted) return false;
            if (node == assignedNode) return true;
            if (!node.AssignWorker(GetInstanceID())) return false;

            // Keep carried resources only if continuing to gather the same resource type
            bool switchingResourceType = carryingAmount > 0 && carryingType != node.ResourceType;
            CancelCurrentTask(dropCarried: switchingResourceType);

            assignedNode = node;
            carryingType = node.ResourceType;
            OnAssignedNode?.Invoke(node);

            currentRoutine = StartCoroutine(GatherCycle(node));
            return true;
        }

        public void UnassignFromNode()
        {
            CancelCurrentTask(dropCarried: true);
            StopMovement();
        }

        /// <summary>A manual move order cancels whatever the worker was doing.</summary>
        public override void MoveTo(Vector3 destination)
        {
            CancelCurrentTask(dropCarried: true);
            nextWanderTime = Time.time + maxIdlePause;
            base.MoveTo(destination);
        }

        /// <summary>A manual formation move order cancels whatever the worker was doing.</summary>
        public override void MoveTo(Vector3 destination, Vector3 arrivalFacingDirection)
        {
            CancelCurrentTask(dropCarried: true);
            nextWanderTime = Time.time + maxIdlePause;
            base.MoveTo(destination, arrivalFacingDirection);
        }

        /// <summary>A precomputed Flow Field formation order cancels whatever the worker was doing.</summary>
        public override void ApplyPrecomputedMovePath(Vector3 destination, System.Collections.Generic.List<Vector3> precomputedWaypoints, Vector3? arrivalFacing = null)
        {
            CancelCurrentTask(dropCarried: true);
            nextWanderTime = Time.time + maxIdlePause;
            base.ApplyPrecomputedMovePath(destination, precomputedWaypoints, arrivalFacing);
        }

        /// <summary>A manual target-move order cancels whatever the worker was doing.</summary>
        public override void MoveToTarget(GameObject target, float desiredRange)
        {
            CancelCurrentTask(dropCarried: true);
            nextWanderTime = Time.time + maxIdlePause;
            base.MoveToTarget(target, desiredRange);
        }

        /// <summary>A manual attack order cancels whatever work the worker was doing and sends it to fight.</summary>
        public override void AttackTarget(RtsEntity target)
        {
            if (target == null || !target.IsAlive || !target.IsEnemyOf(ownerPlayerId)) return;
            CancelCurrentTask(dropCarried: true);
            base.AttackTarget(target);
        }

        /// <summary>
        /// Called by BuildingQueueManager when the construction site this worker was assigned to
        /// becomes unreachable (e.g. walled off by other completed buildings).
        /// </summary>
        public void AbandonUnreachableBuilding(BuildingController site)
        {
            if (assignedBuilding != site) return;

            CancelCurrentTask(dropCarried: false);
            StopMovement();
            nextWanderTime = Time.time + Random.Range(minIdlePause, maxIdlePause);
        }

        private void CancelCurrentTask(bool dropCarried)
        {
            if (currentRoutine != null)
            {
                StopCoroutine(currentRoutine);
                currentRoutine = null;
            }

            ReleaseNode();
            LeaveBuilding();
            LeaveFarm();
            ClearCombatTarget();
            if (dropCarried) carryingAmount = 0;
        }

        private void LeaveBuilding()
        {
            if (assignedBuilding == null) return;

            BuildingQueueManager.Instance?.Leave(assignedBuilding, this);
            assignedBuilding = null;
        }

        private void LeaveFarm()
        {
            if (assignedFarm == null) return;

            assignedFarm.Leave(this);
            assignedFarm = null;
            StopGathering();
        }

        /// <summary>Called by FarmController if the farm this worker is assigned to gets destroyed.</summary>
        public void OnFarmDestroyed(FarmController farm)
        {
            if (assignedFarm != farm) return;

            if (currentRoutine != null)
            {
                StopCoroutine(currentRoutine);
                currentRoutine = null;
            }
            assignedFarm = null;
            StopGathering();
            StopMovement();
            nextWanderTime = Time.time + Random.Range(minIdlePause, maxIdlePause);
        }

        /// <summary>
        /// Manually assign this worker to a constructed Farm. The worker stays at the farm
        /// indefinitely (contributing to passive food production) until explicitly unassigned
        /// or redirected by the player.
        /// </summary>
        public bool AssignToFarm(FarmController farm)
        {
            if (!isWorker || farm == null || !farm.IsOperational) return false;
            if (farm == assignedFarm) return true;

            var pf = PathfindingManager.GetOrCreate();
            if (!pf.CanWorkerReachBuilding(transform.position, farm.Building, agentRadius, gatherRange))
                return false;

            if (!farm.Join(this)) return false;

            CancelCurrentTask(dropCarried: true);
            assignedFarm = farm;
            currentRoutine = StartCoroutine(FarmCycle(farm));
            return true;
        }

        /// <summary>
        /// Send this worker to help build a construction site or building upgrade.
        /// Fails if the site already has 4 workers, needs no work, or is unreachable.
        /// </summary>
        public bool AssignToBuild(BuildingController site)
        {
            if (!isWorker || site == null || !site.NeedsBuilderWork) return false;
            if (site == assignedBuilding) return true;

            var pf = PathfindingManager.GetOrCreate();
            if (!pf.CanWorkerReachBuilding(transform.position, site, agentRadius, buildRange))
                return false;

            var queue = BuildingQueueManager.Instance;
            if (queue == null || !queue.Join(site, this)) return false;

            CancelCurrentTask(dropCarried: true); // also leaves any previous building
            assignedBuilding = site;
            currentRoutine = StartCoroutine(BuildCycle(site));
            return true;
        }

        private void ReleaseNode()
        {
            if (assignedNode == null) return;

            var node = assignedNode;
            assignedNode = null;
            node.RemoveWorker(GetInstanceID());
            StopGathering();
            OnUnassignedNode?.Invoke(node);
        }

        #endregion

        #region Task coroutines

        private IEnumerator GatherCycle(ResourceNode node)
        {
            ResourceType targetResourceType = node.ResourceType;
            int capacity = Mathf.Max(1, carryCapacity);

            // Repeat gather -> deliver trips while this resource node still has resources
            while (node != null && !node.IsDepleted)
            {
                // 1. If not already full, walk to the node and gather until full or depleted
                if (carryingAmount < capacity)
                {
                    float retryAt = 0f;
                    if (GapTo(node.gameObject) > gatherRange)
                    {
                        base.MoveToTarget(node.gameObject, gatherRange);
                    }
                    while (node != null && !node.IsDepleted && GapTo(node.gameObject) > gatherRange)
                    {
                        if (!isMoving && Time.time >= retryAt)
                        {
                            base.MoveToTarget(node.gameObject, gatherRange);
                            retryAt = Time.time + 0.35f;
                        }
                        yield return null;
                    }
                    StopMovement();
                    if (node == null || node.IsDepleted) break;

                    GatherResource(targetResourceType);

                    // Gather until carryCapacity is reached or the node runs dry
                    retryAt = 0f;
                    while (node != null && !node.IsDepleted && carryingAmount < capacity)
                    {
                        if (GapTo(node.gameObject) > gatherRange)
                        {
                            if (!isMoving && Time.time >= retryAt)
                            {
                                base.MoveToTarget(node.gameObject, gatherRange);
                                retryAt = Time.time + 0.35f;
                            }
                            yield return null;
                            continue;
                        }

                        StopMovement();
                        FaceTowards(node.transform.position);

                        int remainingRoom = capacity - carryingAmount;
                        int gathered = node.TickWorker(GetInstanceID(), Time.deltaTime, remainingRoom);
                        if (gathered > 0)
                        {
                            carryingAmount += gathered;
                            carryingType = targetResourceType;
                        }
                        yield return null;
                    }
                    StopGathering();
                }

                // 2. If full (while node is still alive), deliver load to Town Center then return to the SAME node
                if (carryingAmount >= capacity)
                {
                    yield return DeliverCarriedToTownCenter();
                }
            }

            // 3. Node is depleted: release the slot and ensure it despawns
            ReleaseNode();
            if (node != null) node.Despawn();

            // 4. Deliver any remaining partial load to the Town Center
            if (carryingAmount > 0)
            {
                yield return DeliverCarriedToTownCenter();
            }

            // 5. Only lumberjacks auto-move to the next nearest tree; iron & gold miners return to idle
            currentRoutine = null;
            if (targetResourceType == ResourceType.Wood)
            {
                var next = FindNearestNode(ResourceType.Wood);
                if (next != null) AssignToNode(next);
            }
        }

        private IEnumerator DeliverCarriedToTownCenter()
        {
            if (townCenter == null || !townCenter.IsAlive || !townCenter.BelongsTo(ownerPlayerId))
                townCenter = FindTownCenter();
            if (carryingAmount <= 0 || townCenter == null) yield break;

            float retryAt = 0f;
            if (GapTo(townCenter.gameObject) > dropoffRange)
            {
                base.MoveToTarget(townCenter.gameObject, dropoffRange);
            }
            while (townCenter != null && townCenter.IsAlive && GapTo(townCenter.gameObject) > dropoffRange)
            {
                if (!isMoving && Time.time >= retryAt)
                {
                    base.MoveToTarget(townCenter.gameObject, dropoffRange);
                    retryAt = Time.time + 0.35f;
                }
                yield return null;
            }
            StopMovement();

            if (townCenter != null && townCenter.IsAlive && carryingAmount > 0)
            {
                if (economy == null || economy.OwnerPlayerId != ownerPlayerId)
                {
                    economy = PlayerEconomy.GetForPlayer(ownerPlayerId);
                }
                economy?.AddResource(carryingType, carryingAmount);
                carryingAmount = 0;
                OnResourcesDeposited?.Invoke();
            }
        }

        /// <summary>Walk to the construction/upgrade site, then build until it is finished (or we get another order).</summary>
        private IEnumerator BuildCycle(BuildingController site)
        {
            var queue = BuildingQueueManager.Instance;

            // 1. Walk via A* until within range of the building's surface
            float retryAt = 0f;
            if (site != null && site.NeedsBuilderWork && GapTo(site.gameObject) > buildRange)
            {
                base.MoveToTarget(site.gameObject, buildRange);
            }
            while (site != null && site.NeedsBuilderWork && GapTo(site.gameObject) > buildRange)
            {
                if (!isMoving && Time.time >= retryAt)
                {
                    base.MoveToTarget(site.gameObject, buildRange);
                    retryAt = Time.time + 0.35f;
                }
                yield return null;
            }
            StopMovement();

            // 2. Build/upgrade. The queue only counts us as "working" while we are in range.
            retryAt = 0f;
            while (site != null && site.NeedsBuilderWork)
            {
                if (GapTo(site.gameObject) > buildRange)
                {
                    queue.SetWorking(site, this, false);
                    if (!isMoving && Time.time >= retryAt)
                    {
                        base.MoveToTarget(site.gameObject, buildRange);
                        retryAt = Time.time + 0.35f;
                    }
                    yield return null;
                    continue;
                }

                StopMovement();
                FaceTowards(site.transform.position);
                queue.SetWorking(site, this, true);
                yield return null;
            }

            // 3. Done: become free again (the queue may immediately send us to another site)
            LeaveBuilding();
            StopMovement();
            currentRoutine = null;
        }

        /// <summary>
        /// Walk onto the assigned Farm's work spot, then stay on top of the farm indefinitely
        /// contributing to passive food production until unassigned/redirected or the farm is destroyed.
        /// </summary>
        private IEnumerator FarmCycle(FarmController farm)
        {
            const float spotArriveDist = 0.35f;
            const float spotDriftDist = 0.55f;

            // 1. Walk via A* directly onto our assigned spot on top of the farm
            float retryAt = 0f;
            Vector3 spot = farm != null ? farm.GetWorkerSpot(this) : transform.position;
            if (farm != null && farm.IsOperational && HorizontalDistance(transform.position, spot) > spotArriveDist)
            {
                base.MoveTo(spot);
            }
            while (farm != null && farm.IsOperational)
            {
                spot = farm.GetWorkerSpot(this);
                if (HorizontalDistance(transform.position, spot) <= spotArriveDist) break;

                if (!isMoving && Time.time >= retryAt)
                {
                    base.MoveTo(spot);
                    retryAt = Time.time + 0.35f;
                }
                yield return null;
            }
            StopMovement();
            GatherResource(ResourceType.Food);

            // 2. Stay on top of the farm indefinitely (passive food is added directly by FarmController)
            retryAt = 0f;
            while (farm != null && farm.IsOperational)
            {
                spot = farm.GetWorkerSpot(this);
                if (HorizontalDistance(transform.position, spot) > spotDriftDist)
                {
                    farm.SetWorking(this, false);
                    if (!isMoving && Time.time >= retryAt)
                    {
                        base.MoveTo(spot);
                        retryAt = Time.time + 0.35f;
                    }
                    yield return null;
                    continue;
                }

                StopMovement();
                FaceTowards(farm.transform.position);
                farm.SetWorking(this, true);
                yield return null;
            }

            // 3. Farm destroyed: clean up and become idle
            LeaveFarm();
            StopMovement();
            currentRoutine = null;
        }

        private static float HorizontalDistance(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x;
            float dz = a.z - b.z;
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        #endregion

        #region Helpers

        /// <summary>Horizontal distance from this worker to the nearest point of the target's collider(s).</summary>
        private float GapTo(GameObject target)
        {
            if (target == null) return 0f;

            Vector3 here = transform.position;
            float best = float.MaxValue;
            foreach (var col in target.GetComponentsInChildren<Collider>())
            {
                Vector3 closest = col.ClosestPoint(here);
                Vector3 d = closest - here;
                d.y = 0f;
                best = Mathf.Min(best, d.magnitude);
            }

            if (best == float.MaxValue) // no collider: fall back to center distance
            {
                Vector3 d = target.transform.position - here;
                d.y = 0f;
                best = d.magnitude;
            }
            return best;
        }

        private void FaceTowards(Vector3 worldPos)
        {
            Vector3 dir = worldPos - transform.position;
            dir.y = 0f;
            if (dir.sqrMagnitude < 0.0001f) return;

            transform.rotation = Quaternion.Slerp(
                transform.rotation, Quaternion.LookRotation(dir), Time.deltaTime * rotationSpeed);
        }

        private ResourceNode FindNearestNode(ResourceType type)
        {
            var candidates = new System.Collections.Generic.List<ResourceNode>();
            var allNodes = RTS.Core.EntityRegistry.AllResourceNodes;
            for (int i = 0; i < allNodes.Count; i++)
            {
                var n = allNodes[i];
                if (n == null || n.IsDepleted || !n.HasAvailableSlots) continue;
                if (n.ResourceType != type) continue;
                candidates.Add(n);
            }

            if (candidates.Count == 0) return null;

            Vector3 here = transform.position;
            candidates.Sort((a, b) =>
                (a.transform.position - here).sqrMagnitude.CompareTo((b.transform.position - here).sqrMagnitude));

            // Pick the closest tree/node that is actually reachable (cap probes to closest 12 so dense forests stay O(1))
            var pf = PathfindingManager.GetOrCreate();
            int probeLimit = Mathf.Min(candidates.Count, 12);
            for (int i = 0; i < probeLimit; i++)
            {
                if (pf.CanWorkerReachResourceNode(here, candidates[i], agentRadius, gatherRange))
                {
                    return candidates[i];
                }
            }

            return null;
        }

        /// <summary>
        /// Despawns this worker when conscripted into a troop at a Barracks.
        /// Releases all work slots cleanly WITHOUT firing OnDestroyed so total population
        /// remains unchanged (the worker's population slot transfers directly to the troop).
        /// </summary>
        public void DespawnForConscription()
        {
            if (isConscripted) return;
            isConscripted = true;

            CancelCurrentTask(dropCarried: true);
            StopMovement();

            // Deactivate immediately so multiple queues in the same frame never pick this worker twice
            gameObject.SetActive(false);
            RtsNetworkContext.DespawnObject(gameObject, 0f);
        }

        protected override void Die()
        {
            CancelCurrentTask(dropCarried: true);
            base.Die();
        }

        #endregion
    }
}
