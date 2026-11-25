using System.Collections.Generic;
using UnityEngine;
using RTS.Buildings;
using RTS.Combat;
using RTS.Core;
using RTS.Entities;
using RTS.Data;
using RTS.Economy;
using RTS.Networking;
using RTS.Pathfinding;

namespace RTS.Units
{
    /// <summary>
    /// Controller for individual units (workers and combat troops). Inherits from RtsEntity.
    /// Units ignore physics collisions with one another so workers and troops pass freely,
    /// while using continuous-space Visibility Graph A* to pathfind around buildings, trees,
    /// and other static obstacles.
    /// </summary>
    [RequireComponent(typeof(Rigidbody))]
    public class UnitController : RtsEntity
    {
        private const int UnitPhysicsLayer = 7;
        private static bool unitLayerCollisionConfigured = false;
        private static PhysicsMaterial sharedFrictionlessMaterial;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            unitLayerCollisionConfigured = false;
            sharedFrictionlessMaterial = null;
        }

        [Header("Unit Configuration")]
        [SerializeField] private UnitData unitData;

        [Header("Movement & Pathfinding")]
        [SerializeField] protected float moveSpeed = 5.0f;
        [SerializeField] protected float agentRadius = 0.5f;
        [SerializeField] private float waypointReachRadius = 0.35f;
        [SerializeField] private float arrivalRadius = 0.25f;
        [SerializeField] private float stuckCheckInterval = 0.5f;
        [SerializeField] private float stuckMinProgress = 0.18f;

        protected Vector3 moveDestination;
        protected bool isMoving = false;
        private float moveSpeedScale = 1f;
        private bool hasDesiredArrivalFacing = false;
        private Vector3 desiredArrivalFacing = Vector3.forward;

        // Active A* path state
        private readonly List<Vector3> activePath = new List<Vector3>();
        private int currentWaypointIndex = 0;
        private int pathObstacleVersion = -1;
        private GameObject moveTargetObject;
        private Vector3 lastTargetObjectPos;
        private float moveDesiredRange = 0f;
        private float nextShortcutCheckTime = 0f;
        private float lastRepathTime = -10f;

        // Stuck detection state (handles newly placed buildings or static collider snags)
        private Vector3 stuckAnchorPos;
        private float stuckTimer = 0f;

        [Header("Combat")]
        [SerializeField] private int damage = 10;
        [SerializeField] private float attackRange = 2.0f;
        [SerializeField] private float attackCooldown = 1.0f;
        [Tooltip("Proximity radius within which this unit automatically attacks nearby enemies.")]
        [SerializeField] private float aggroRange = 8.0f;
        [SerializeField] private float splashRadius = 0f;
        [SerializeField] private float buildingDamageMultiplier = 1.0f;
        [SerializeField] private bool isRanged = false;
        [SerializeField] private GameObject projectilePrefab;
        [SerializeField] private float projectileSpeed = 18f;
        [SerializeField] private float projectileArcHeight = 1.5f;

        private float lastAttackTime = -10f;
        private float nextAggroScanTime = 0f;
        private float meleeSwingTimer = 0f;
        protected RtsEntity currentCombatTarget;
        private bool isManualCombatOrder = false;
        private bool isManualMoveOrder = false;

        [Header("Worker Specific")]
        [SerializeField] protected bool isWorker = false;
        protected bool isGathering = false;
        protected ResourceType currentGatheringType;

        // Components
        private Rigidbody rb;
        private Collider[] unitColliders;

        // Properties
        public UnitData UnitData => unitData;
        public UnitType UnitType => unitData != null ? unitData.Type : UnitType.Worker;
        public bool IsWorker => isWorker;
        public bool IsGathering => isGathering;
        public bool IsMoving => isMoving;
        public bool HasCombatTarget => currentCombatTarget != null && currentCombatTarget.IsAlive;
        public RtsEntity CurrentCombatTarget => HasCombatTarget ? currentCombatTarget : null;
        public float MoveSpeed => moveSpeed;
        public float AgentRadius => agentRadius;
        public int Damage => damage;
        public float AttackRange => attackRange;
        public float AggroRange => aggroRange;
        public float SplashRadius => splashRadius;
        public bool IsRanged => isRanged;
        public Vector3 FinalDestination => activePath.Count > 0 ? activePath[activePath.Count - 1] : moveDestination;
        public IReadOnlyList<Vector3> ActivePath => activePath;

        /// <summary>True when this unit is allowed to automatically engage enemies within <see cref="aggroRange"/>.</summary>
        protected virtual bool CanAutoAcquireTargets => !isManualMoveOrder;

        #region Initialization

        protected override void Awake()
        {
            base.Awake();
            rb = GetComponent<Rigidbody>();
            rb.constraints = RigidbodyConstraints.FreezeRotation;
            unitColliders = GetComponentsInChildren<Collider>();
            ApplyFrictionlessColliders();
            DetectAgentRadius();
        }

        protected override void OnEnable()
        {
            base.OnEnable();
            ConfigureUnitNoSelfCollisionLayer();
        }

        protected override void OnDisable()
        {
            base.OnDisable();
        }

        protected override void OnDestroy()
        {
            base.OnDestroy();
        }

        /// <summary>
        /// Places all units on a dedicated physics layer whose self-collision is disabled once in O(1),
        /// eliminating O(N^2) pairwise Physics.IgnoreCollision overhead when spawning large armies.
        /// Units still collide normally with ground, buildings, trees, veins, and mouse selection raycasts.
        /// </summary>
        private void ConfigureUnitNoSelfCollisionLayer()
        {
            if (!unitLayerCollisionConfigured)
            {
                Physics.IgnoreLayerCollision(UnitPhysicsLayer, UnitPhysicsLayer, true);
                unitLayerCollisionConfigured = true;
            }

            if (gameObject.layer != UnitPhysicsLayer)
            {
                SetLayerRecursively(transform, UnitPhysicsLayer);
            }
        }

        private static void SetLayerRecursively(Transform root, int layer)
        {
            root.gameObject.layer = layer;
            for (int i = 0; i < root.childCount; i++)
            {
                SetLayerRecursively(root.GetChild(i), layer);
            }
        }

        private void ApplyFrictionlessColliders()
        {
            if (sharedFrictionlessMaterial == null)
            {
                sharedFrictionlessMaterial = new PhysicsMaterial("UnitFrictionless")
                {
                    dynamicFriction = 0f,
                    staticFriction = 0f,
                    bounciness = 0f,
                    frictionCombine = PhysicsMaterialCombine.Minimum,
                    bounceCombine = PhysicsMaterialCombine.Minimum
                };
            }

            if (unitColliders == null) return;
            for (int i = 0; i < unitColliders.Length; i++)
            {
                if (unitColliders[i] != null && !unitColliders[i].isTrigger)
                {
                    unitColliders[i].sharedMaterial = sharedFrictionlessMaterial;
                }
            }
        }

        private void DetectAgentRadius()
        {
            var capsule = GetComponentInChildren<CapsuleCollider>();
            if (capsule != null)
            {
                Vector3 s = capsule.transform.lossyScale;
                agentRadius = Mathf.Max(0.2f, capsule.radius * Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.z)));
                return;
            }

            var sphere = GetComponentInChildren<SphereCollider>();
            if (sphere != null)
            {
                Vector3 s = sphere.transform.lossyScale;
                agentRadius = Mathf.Max(0.2f, sphere.radius * Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.z)));
                return;
            }

            var box = GetComponentInChildren<BoxCollider>();
            if (box != null)
            {
                Vector3 s = box.transform.lossyScale;
                agentRadius = Mathf.Max(0.2f, Mathf.Max(Mathf.Abs(box.size.x * s.x), Mathf.Abs(box.size.z * s.z)) * 0.5f);
            }
        }

        /// <summary>
        /// Initialize the unit from UnitData.
        /// </summary>
        public virtual void Initialize(UnitData data, int playerId)
        {
            unitData = data;
            isWorker = data.Type == UnitType.Worker;

            maxHealth = data.MaxHealth;
            currentHealth = data.MaxHealth;
            damage = data.Damage;
            moveSpeed = data.Speed;
            attackRange = data.AttackRange;
            attackCooldown = data.AttackCooldown;
            aggroRange = data.AggroRange;
            splashRadius = data.SplashRadius;
            buildingDamageMultiplier = data.BuildingDamageMultiplier;
            isRanged = data.IsRanged;
            projectilePrefab = data.ProjectilePrefab;
            projectileSpeed = data.ProjectileSpeed;
            projectileArcHeight = data.ProjectileArcHeight;

            base.Initialize(maxHealth, playerId);

            if (RtsNetworkContext.IsMultiplayerActive)
            {
                ApplyTeamTint(playerId);
            }
        }

        /// <summary>
        /// Initializes this unit on a remote Client as a visual/selection proxy driven by Photon Fusion.
        /// Disables local Rigidbody physics forces so NetworkTransform interpolates cleanly.
        /// </summary>
        public virtual void ConfigureAsNetworkProxy(UnitData data, int playerId)
        {
            if (data != null)
            {
                Initialize(data, playerId);
            }
            else
            {
                base.Initialize(maxHealth, playerId);
                ApplyTeamTint(playerId);
            }

            if (rb != null)
            {
                rb.isKinematic = true;
                rb.useGravity = false;
            }
        }

        private bool teamTintApplied = false;

        public void ApplyTeamTint(int playerId)
        {
            if (teamTintApplied || playerId < 0) return;
            teamTintApplied = true;

            Color accent = RtsNetworkContext.GetTeamAccentColor(playerId);
            var renderers = GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] == null || renderers[i].material == null) continue;
                renderers[i].material.color = Color.Lerp(renderers[i].material.color, accent, 0.45f);
            }
        }

        #endregion

        #region Movement & Pathfinding

        /// <summary>
        /// Command the unit to move to a world position using Visibility Graph A*.
        /// Idempotent if already following a valid path to essentially the same point.
        /// </summary>
        public virtual void MoveTo(Vector3 destination)
        {
            MoveToWithFacing(destination, null);
        }

        /// <summary>
        /// Command the unit to move to a position and smoothly rotate to face
        /// <paramref name="arrivalFacingDirection"/> upon arrival (used by RMB-drag formations).
        /// </summary>
        public virtual void MoveTo(Vector3 destination, Vector3 arrivalFacingDirection)
        {
            MoveToWithFacing(destination, arrivalFacingDirection);
        }

        /// <summary>
        /// Applies a precomputed group Flow Field path directly without running a per-unit A* search.
        /// Used by PathfindingManager.IssueGroupFormationMove for large armies.
        /// </summary>
        public virtual void ApplyPrecomputedMovePath(Vector3 destination, List<Vector3> precomputedWaypoints, Vector3? arrivalFacing = null)
        {
            StopGathering();
            ClearCombatTarget();
            isManualMoveOrder = true;

            if (arrivalFacing.HasValue)
            {
                Vector3 f = arrivalFacing.Value;
                f.y = 0f;
                hasDesiredArrivalFacing = f.sqrMagnitude > 1e-4f;
                if (hasDesiredArrivalFacing) desiredArrivalFacing = f.normalized;
            }
            else
            {
                hasDesiredArrivalFacing = false;
            }

            moveDestination = destination;
            moveTargetObject = null;
            moveDesiredRange = 0f;
            moveSpeedScale = 1f;

            activePath.Clear();
            if (precomputedWaypoints != null)
            {
                for (int i = 0; i < precomputedWaypoints.Count; i++)
                {
                    activePath.Add(precomputedWaypoints[i]);
                }
            }

            currentWaypointIndex = 0;
            pathObstacleVersion = PathfindingManager.Instance != null ? PathfindingManager.Instance.ObstacleVersion : 0;
            lastRepathTime = Time.time;
            stuckAnchorPos = transform.position;
            stuckTimer = 0f;
            isMoving = activePath.Count > 0;
        }

        private void MoveToWithFacing(Vector3 destination, Vector3? arrivalFacing)
        {
            StopGathering();
            ClearCombatTarget();
            isManualMoveOrder = true;

            if (arrivalFacing.HasValue)
            {
                Vector3 f = arrivalFacing.Value;
                f.y = 0f;
                hasDesiredArrivalFacing = f.sqrMagnitude > 1e-4f;
                if (hasDesiredArrivalFacing) desiredArrivalFacing = f.normalized;
            }
            else
            {
                hasDesiredArrivalFacing = false;
            }

            if (isMoving && moveTargetObject == null && activePath.Count > 0)
            {
                Vector3 delta = destination - moveDestination;
                delta.y = 0f;
                if (delta.sqrMagnitude < 0.04f)
                {
                    return;
                }
            }

            moveDestination = destination;
            moveTargetObject = null;
            moveDesiredRange = 0f;
            moveSpeedScale = 1f;
            ComputePath();
        }

        /// <summary>
        /// Internal movement helper with a custom speed multiplier (used for relaxed idle wandering).
        /// Does not block proximity auto-attack scanning.
        /// </summary>
        protected void MoveToWithSpeedScale(Vector3 destination, float speedScale)
        {
            StopGathering();
            isManualMoveOrder = false;
            moveDestination = destination;
            moveTargetObject = null;
            moveDesiredRange = 0f;
            moveSpeedScale = Mathf.Clamp(speedScale, 0.1f, 2f);
            ComputePath();
        }

        /// <summary>
        /// Smoothly pushes this unit out of a newly completed building to an open adjacent position.
        /// </summary>
        public void PushAwayTo(Vector3 safePosition)
        {
            Vector3 pushDir = safePosition - transform.position;
            pushDir.y = 0f;

            if (rb != null)
            {
                rb.position = safePosition;
                Vector3 nudge = pushDir.sqrMagnitude > 1e-4f ? pushDir.normalized * (moveSpeed * 0.5f) : Vector3.zero;
                rb.linearVelocity = new Vector3(nudge.x, rb.linearVelocity.y, nudge.z);
            }
            transform.position = safePosition;

            if (isMoving)
            {
                ComputePath();
            }
        }

        /// <summary>
        /// Teleports this unit to the nearest free reachable space when a newly completed building
        /// leaves no gap wide enough to push the unit aside.
        /// </summary>
        public void TeleportToFreeSpace(Vector3 freePosition)
        {
            if (rb != null)
            {
                rb.position = freePosition;
                rb.linearVelocity = new Vector3(0f, rb.linearVelocity.y, 0f);
            }
            transform.position = freePosition;

            if (isMoving)
            {
                ComputePath();
            }
        }

        /// <summary>
        /// Command the unit to move up to an obstacle/entity (building, resource node, or enemy)
        /// using Visibility Graph A* to pick an unobstructed approach point within <paramref name="desiredRange"/>.
        /// </summary>
        public virtual void MoveToTarget(GameObject target, float desiredRange)
        {
            if (target == null)
            {
                StopMovement();
                return;
            }

            StopGathering();
            ClearCombatTarget();
            hasDesiredArrivalFacing = false;
            isManualMoveOrder = false;
            MoveToTargetInternal(target, desiredRange);
        }

        private void MoveToTargetInternal(GameObject target, float desiredRange)
        {
            if (target == null)
            {
                StopMovement();
                return;
            }

            if (isMoving && moveTargetObject == target && activePath.Count > 0)
            {
                Vector3 delta = target.transform.position - lastTargetObjectPos;
                delta.y = 0f;
                if (delta.sqrMagnitude < 0.16f && Mathf.Abs(desiredRange - moveDesiredRange) < 0.1f)
                {
                    return;
                }
            }

            moveTargetObject = target;
            lastTargetObjectPos = target.transform.position;
            moveDestination = lastTargetObjectPos;
            moveDesiredRange = desiredRange;
            moveSpeedScale = 1f;
            ComputePath();
        }

        /// <summary>
        /// Stop the unit's movement and clear its active path.
        /// </summary>
        public void StopMovement()
        {
            pathRequestNonce++;
            isMoving = false;
            isManualMoveOrder = false;
            activePath.Clear();
            currentWaypointIndex = 0;
            moveTargetObject = null;
            moveSpeedScale = 1f;
            stuckTimer = 0f;

            if (rb != null)
            {
                rb.linearVelocity = new Vector3(0f, rb.linearVelocity.y, 0f);
            }
        }

        private int pathRequestNonce = 0;
        private readonly List<RtsEntity> aggroQueryBuffer = new List<RtsEntity>(32);

        private void ComputePath()
        {
            var mgr = PathfindingManager.GetOrCreate();
            Vector3 goalPos = moveTargetObject != null ? moveTargetObject.transform.position : moveDestination;
            lastTargetObjectPos = goalPos;

            int requestId = ++pathRequestNonce;
            int priority = isManualMoveOrder ? 0 : (moveSpeedScale < 0.9f ? 2 : 1);

            mgr.RequestPath(
                this,
                transform.position,
                goalPos,
                agentRadius,
                moveTargetObject,
                moveDesiredRange,
                (reached, waypoints) =>
                {
                    // Ignore stale async callback if a newer order replaced this one or unit died
                    if (requestId != pathRequestNonce || !IsAlive) return;

                    activePath.Clear();
                    for (int i = 0; i < waypoints.Count; i++) activePath.Add(waypoints[i]);

                    currentWaypointIndex = 0;
                    pathObstacleVersion = mgr.ObstacleVersion;
                    lastRepathTime = Time.time;
                    stuckAnchorPos = transform.position;
                    stuckTimer = 0f;

                    if (activePath.Count == 0)
                    {
                        isMoving = false;
                        if (rb != null)
                        {
                            rb.linearVelocity = new Vector3(0f, rb.linearVelocity.y, 0f);
                        }
                    }
                    else
                    {
                        isMoving = true;
                    }
                },
                priority);
        }

        private void UpdateMovement()
        {
            if (!isMoving)
            {
                if (rb != null && (rb.linearVelocity.x != 0f || rb.linearVelocity.z != 0f))
                {
                    rb.linearVelocity = new Vector3(0f, rb.linearVelocity.y, 0f);
                }
                return;
            }

            if (activePath.Count == 0 || currentWaypointIndex >= activePath.Count)
            {
                StopMovement();
                return;
            }

            var mgr = PathfindingManager.GetOrCreate();

            // 1. Dynamic obstacle check: if a building was placed or a tree despawned, verify remaining path
            if (mgr.ObstacleVersion != pathObstacleVersion)
            {
                pathObstacleVersion = mgr.ObstacleVersion;
                if (!mgr.IsPathValid(transform.position, activePath, currentWaypointIndex, agentRadius, moveTargetObject))
                {
                    ComputePath();
                    if (!isMoving) return;
                }
            }

            // 2. Moving target check (e.g. chasing a moving enemy unit)
            if (moveTargetObject != null && Time.time - lastRepathTime > 0.35f)
            {
                Vector3 targetDelta = moveTargetObject.transform.position - lastTargetObjectPos;
                targetDelta.y = 0f;
                if (targetDelta.sqrMagnitude > 0.36f)
                {
                    ComputePath();
                    if (!isMoving) return;
                }
            }

            // 3. Advance through reached waypoints
            AdvanceWaypoints(mgr);
            if (!isMoving) return;

            // 4. Move straight toward the current A* waypoint
            Vector3 currentTarget = activePath[currentWaypointIndex];
            Vector3 toTarget = currentTarget - transform.position;
            toTarget.y = 0f;
            float distToWaypoint = toTarget.magnitude;

            if (distToWaypoint < 1e-4f)
            {
                if (currentWaypointIndex >= activePath.Count - 1)
                {
                    StopMovement();
                }
                else
                {
                    currentWaypointIndex++;
                }
                return;
            }

            Vector3 direction = toTarget / distToWaypoint;

            float baseSpeed = moveSpeed * moveSpeedScale;
            float effectiveSpeed = baseSpeed;
            if (currentWaypointIndex == activePath.Count - 1 && distToWaypoint < arrivalRadius * 2f)
            {
                effectiveSpeed = Mathf.Lerp(baseSpeed * 0.35f, baseSpeed, distToWaypoint / (arrivalRadius * 2f));
            }

            Vector3 velocity = direction * effectiveSpeed;
            velocity.y = rb.linearVelocity.y;
            rb.linearVelocity = velocity;

            if (direction.sqrMagnitude > 1e-4f)
            {
                Quaternion targetRotation = Quaternion.LookRotation(direction);
                transform.rotation = Quaternion.Slerp(transform.rotation, targetRotation, Time.fixedDeltaTime * 10f);
            }

            // 5. Stuck detection against static obstacles
            UpdateStuckDetection();
        }

        private void AdvanceWaypoints(PathfindingManager mgr)
        {
            while (currentWaypointIndex < activePath.Count - 1)
            {
                Vector3 wp = activePath[currentWaypointIndex];
                Vector3 toWp = wp - transform.position;
                toWp.y = 0f;

                if (toWp.magnitude <= waypointReachRadius)
                {
                    currentWaypointIndex++;
                    continue;
                }

                // Periodic shortcut check: if we now have clean static LOS directly to the next waypoint, skip ahead
                if (Time.time >= nextShortcutCheckTime)
                {
                    nextShortcutCheckTime = Time.time + 0.25f;
                    int nextIdx = currentWaypointIndex + 1;
                    GameObject ignoreObj = (nextIdx == activePath.Count - 1) ? moveTargetObject : null;
                    if (mgr.HasLineOfSight(transform.position, activePath[nextIdx], agentRadius, ignoreObj))
                    {
                        currentWaypointIndex = nextIdx;
                        continue;
                    }
                }

                break;
            }

            if (currentWaypointIndex == activePath.Count - 1)
            {
                Vector3 toFinal = activePath[currentWaypointIndex] - transform.position;
                toFinal.y = 0f;
                float stopRadius = moveTargetObject != null ? Mathf.Min(arrivalRadius, 0.15f) : arrivalRadius;
                if (toFinal.magnitude <= stopRadius)
                {
                    StopMovement();
                }
            }
        }

        private void UpdateStuckDetection()
        {
            stuckTimer += Time.fixedDeltaTime;
            if (stuckTimer < stuckCheckInterval) return;

            stuckTimer = 0f;
            Vector3 moved = transform.position - stuckAnchorPos;
            moved.y = 0f;
            stuckAnchorPos = transform.position;

            if (moved.magnitude < stuckMinProgress)
            {
                ComputePath();
            }
        }

        #endregion

        #region Combat

        /// <summary>
        /// Explicitly command this unit to chase and attack <paramref name="target"/> until it is destroyed
        /// or a new order is issued.
        /// </summary>
        public virtual void AttackTarget(RtsEntity target)
        {
            if (target == null || !target.IsAlive || target == this) return;
            if (!target.IsEnemyOf(ownerPlayerId)) return;

            StopGathering();
            hasDesiredArrivalFacing = false;
            isManualMoveOrder = false;
            currentCombatTarget = target;
            isManualCombatOrder = true;
        }

        /// <summary>Cancel any active combat target.</summary>
        public void ClearCombatTarget()
        {
            currentCombatTarget = null;
            isManualCombatOrder = false;
        }

        private void UpdateCombat()
        {
            // Subtle procedural melee lunge recovery (visual feedback until full animations are added)
            if (meleeSwingTimer > 0f)
            {
                meleeSwingTimer -= Time.deltaTime;
                if (meleeSwingTimer <= 0f)
                {
                    Vector3 euler = transform.eulerAngles;
                    transform.rotation = Quaternion.Euler(0f, euler.y, 0f);
                }
            }

            // 1. Validate active combat target
            if (currentCombatTarget != null)
            {
                var fog = FogOfWarManager.Instance;
                bool lostInFog = fog != null && fog.IsEnabled &&
                                 !(currentCombatTarget is BuildingController) &&
                                 !fog.IsEntityVisibleToPlayer(currentCombatTarget, ownerPlayerId);

                if (!currentCombatTarget.IsAlive || lostInFog)
                {
                    ClearCombatTarget();
                    StopMovement();
                }
                else
                {
                    float gap = HorizontalGapTo(currentCombatTarget.gameObject);

                    // Auto-acquired targets leash if they move well beyond aggroRange
                    if (!isManualCombatOrder && aggroRange > 0f && gap > Mathf.Max(aggroRange * 1.75f, attackRange + 2f))
                    {
                        ClearCombatTarget();
                        StopMovement();
                        return;
                    }

                    if (gap > attackRange)
                    {
                        // Walk into attack range using Visibility Graph A*
                        MoveToTargetInternal(currentCombatTarget.gameObject, attackRange);
                    }
                    else
                    {
                        // In range: hold position, face target, and attack on cooldown
                        if (isMoving) StopMovement();
                        FaceCombatTarget(currentCombatTarget.transform.position);
                        PerformAttack(currentCombatTarget);
                    }
                    return;
                }
            }

            // 2. Proximity auto-attack scan: automatically engage the closest enemy within aggroRange
            if (!CanAutoAcquireTargets || aggroRange <= 0f) return;
            if (Time.time < nextAggroScanTime) return;
            nextAggroScanTime = Time.time + 0.25f;

            RtsEntity nearest = FindNearestEnemyInRange(aggroRange);
            if (nearest != null)
            {
                currentCombatTarget = nearest;
                isManualCombatOrder = false;
            }
        }

        private RtsEntity FindNearestEnemyInRange(float maxRange)
        {
            RtsEntity best = null;
            float bestGap = maxRange;

            var fog = FogOfWarManager.Instance;
            EntityRegistry.QueryEntitiesInRadius(transform.position, maxRange, aggroQueryBuffer);
            for (int i = 0; i < aggroQueryBuffer.Count; i++)
            {
                var entity = aggroQueryBuffer[i];
                if (entity == null || entity == this || !entity.IsAlive) continue;
                if (!entity.IsEnemyOf(ownerPlayerId)) continue;
                if (fog != null && fog.IsEnabled && !fog.IsEntityVisibleToPlayer(entity, ownerPlayerId)) continue;

                float gap = HorizontalGapTo(entity.gameObject);
                if (gap <= bestGap)
                {
                    bestGap = gap;
                    best = entity;
                }
            }

            return best;
        }

        private void PerformAttack(RtsEntity target)
        {
            if (Time.time < lastAttackTime + attackCooldown) return;
            lastAttackTime = Time.time;

            if (isRanged && projectilePrefab != null)
            {
                SpawnProjectile(target);
                return;
            }

            // Melee attack (Worker, Swordsman, Spearman, Cavalry) or fallback if no projectile prefab is assigned
            if (splashRadius > 0.05f)
            {
                ApplyInstantSplashDamage(target);
            }
            else
            {
                int effectiveDamage = ComputeEffectiveDamage(target);
                target.TakeDamage(effectiveDamage, this);
            }

            TriggerMeleeStrikeVisual(target.transform.position);
        }

        private void SpawnProjectile(RtsEntity target)
        {
            Vector3 toTarget = target.transform.position - transform.position;
            toTarget.y = 0f;
            Vector3 fwd = toTarget.sqrMagnitude > 1e-4f ? toTarget.normalized : transform.forward;
            Vector3 spawnPos = transform.position + Vector3.up * 1.25f + fwd * (agentRadius + 0.2f);

            var projGo = Instantiate(projectilePrefab, spawnPos, Quaternion.LookRotation(fwd));
            var proj = projGo.GetComponent<Projectile>();
            if (proj == null) proj = projGo.AddComponent<Projectile>();

            proj.Launch(
                this,
                target,
                spawnPos,
                damage,
                projectileSpeed,
                projectileArcHeight,
                splashRadius,
                buildingDamageMultiplier,
                unitData);

            RtsNetworkContext.NotifyProjectileFired(
                UnitType,
                spawnPos,
                target,
                target.transform.position,
                projectileSpeed,
                projectileArcHeight,
                splashRadius);
        }

        private void ApplyInstantSplashDamage(RtsEntity primaryTarget)
        {
            Vector3 center = primaryTarget.transform.position;
            var entities = FindObjectsByType<RtsEntity>(FindObjectsSortMode.None);
            for (int i = 0; i < entities.Length; i++)
            {
                var entity = entities[i];
                if (entity == null || !entity.IsAlive || !entity.IsEnemyOf(ownerPlayerId)) continue;

                Vector3 d = entity.transform.position - center;
                d.y = 0f;
                if (d.magnitude <= splashRadius)
                {
                    entity.TakeDamage(ComputeEffectiveDamage(entity), this);
                }
            }
        }

        private int ComputeEffectiveDamage(RtsEntity target)
        {
            int effectiveDamage = damage;

            if (unitData != null)
            {
                if (target is UnitController targetUnit)
                {
                    effectiveDamage = unitData.GetEffectiveDamage(targetUnit.UnitType);
                }
                else if (target is CombatTestDummy dummy && dummy.SimulateUnitType)
                {
                    effectiveDamage = unitData.GetEffectiveDamage(dummy.SimulatedUnitType);
                }
            }

            if (target is BuildingController || (target is CombatTestDummy bDummy && bDummy.SimulateBuilding))
            {
                effectiveDamage = Mathf.RoundToInt(effectiveDamage * buildingDamageMultiplier);
            }

            return Mathf.Max(1, effectiveDamage);
        }

        private void FaceCombatTarget(Vector3 worldPos)
        {
            Vector3 dir = worldPos - transform.position;
            dir.y = 0f;
            if (dir.sqrMagnitude < 1e-4f) return;

            Quaternion targetRot = Quaternion.LookRotation(dir);
            if (meleeSwingTimer > 0f)
            {
                targetRot *= Quaternion.Euler(18f, 0f, 0f);
            }
            transform.rotation = Quaternion.Slerp(transform.rotation, targetRot, Time.deltaTime * 12f);
        }

        private void TriggerMeleeStrikeVisual(Vector3 targetPos)
        {
            Vector3 dir = targetPos - transform.position;
            dir.y = 0f;
            if (dir.sqrMagnitude > 1e-4f)
            {
                // Quick forward lean to visually indicate a melee strike until animations are added
                transform.rotation = Quaternion.LookRotation(dir) * Quaternion.Euler(20f, 0f, 0f);
                meleeSwingTimer = 0.16f;
            }
        }

        /// <summary>Horizontal distance from this unit's center to the closest point on target's collider(s).</summary>
        protected float HorizontalGapTo(GameObject target)
        {
            if (target == null) return 0f;

            Vector3 here = transform.position;
            float best = float.MaxValue;
            foreach (var col in target.GetComponentsInChildren<Collider>())
            {
                if (col == null || !col.enabled) continue;
                Vector3 closest = col.ClosestPoint(here);
                Vector3 d = closest - here;
                d.y = 0f;
                best = Mathf.Min(best, d.magnitude);
            }

            if (best == float.MaxValue)
            {
                Vector3 d = target.transform.position - here;
                d.y = 0f;
                best = d.magnitude;
            }
            return best;
        }

        #endregion

        #region Worker Gathering

        /// <summary>
        /// Command the worker to gather from a resource node.
        /// </summary>
        public void GatherResource(ResourceType resourceType)
        {
            if (!isWorker) return;

            isGathering = true;
            currentGatheringType = resourceType;
        }

        /// <summary>
        /// Stop gathering resources.
        /// </summary>
        public void StopGathering()
        {
            isGathering = false;
        }

        #endregion

        #region Unity Lifecycle

        protected virtual void Update()
        {
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative) return;
            if (!IsAlive) return;

            UpdateCombat();

            // Smoothly rotate to requested formation facing once arrived and idle
            if (!isMoving && hasDesiredArrivalFacing && !HasCombatTarget)
            {
                Quaternion targetRot = Quaternion.LookRotation(desiredArrivalFacing);
                transform.rotation = Quaternion.Slerp(transform.rotation, targetRot, Time.deltaTime * 10f);
                if (Quaternion.Angle(transform.rotation, targetRot) < 1.0f)
                {
                    transform.rotation = targetRot;
                    hasDesiredArrivalFacing = false;
                }
            }
        }

        private void FixedUpdate()
        {
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative) return;
            if (!IsAlive) return;

            UpdateMovement();
        }

        #endregion

        #region Death

        protected override void Die()
        {
            base.Die();

            ClearCombatTarget();
            StopMovement();
            StopGathering();

            RtsNetworkContext.DespawnObject(gameObject, 0.5f);
        }

        #endregion

        #region Debug

        private void OnDrawGizmosSelected()
        {
            // Draw attack range (red) and proximity auto-attack aggro range (yellow)
            Gizmos.color = Color.red;
            Gizmos.DrawWireSphere(transform.position, attackRange);

            if (aggroRange > 0f)
            {
                Gizmos.color = new Color(1f, 0.85f, 0.1f, 0.7f);
                Gizmos.DrawWireSphere(transform.position, aggroRange);
            }

            // Draw full A* path
            if (isMoving && activePath.Count > 0)
            {
                Gizmos.color = Color.green;
                Vector3 prev = transform.position;
                for (int i = currentWaypointIndex; i < activePath.Count; i++)
                {
                    Vector3 wp = activePath[i];
                    Gizmos.DrawLine(prev, wp);
                    Gizmos.DrawWireSphere(wp, i == activePath.Count - 1 ? 0.35f : 0.18f);
                    prev = wp;
                }
            }
        }

        #endregion
    }
}
