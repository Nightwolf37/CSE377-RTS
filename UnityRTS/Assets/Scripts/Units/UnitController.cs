using System.Collections.Generic;
using UnityEngine;
using RTS.Entities;
using RTS.Data;
using RTS.Economy;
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
        private static readonly List<UnitController> ActiveUnits = new List<UnitController>();
        private static PhysicsMaterial sharedFrictionlessMaterial;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            ActiveUnits.Clear();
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
        private float lastAttackTime = 0f;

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
        public float MoveSpeed => moveSpeed;
        public float AgentRadius => agentRadius;
        public int Damage => damage;
        public Vector3 FinalDestination => activePath.Count > 0 ? activePath[activePath.Count - 1] : moveDestination;
        public IReadOnlyList<Vector3> ActivePath => activePath;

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

        private void OnEnable()
        {
            RegisterAndIgnoreUnitCollisions();
        }

        private void OnDisable()
        {
            ActiveUnits.Remove(this);
        }

        protected override void OnDestroy()
        {
            ActiveUnits.Remove(this);
            base.OnDestroy();
        }

        /// <summary>
        /// Disables physics collisions between this unit and all other active units (workers & troops),
        /// while preserving collisions with ground, buildings, trees, and mouse raycasts for selection.
        /// </summary>
        private void RegisterAndIgnoreUnitCollisions()
        {
            if (unitColliders == null || unitColliders.Length == 0)
            {
                unitColliders = GetComponentsInChildren<Collider>();
            }

            for (int i = ActiveUnits.Count - 1; i >= 0; i--)
            {
                var other = ActiveUnits[i];
                if (other == null)
                {
                    ActiveUnits.RemoveAt(i);
                    continue;
                }
                if (other == this) continue;

                IgnoreCollidersBetween(unitColliders, other.unitColliders);
            }

            if (!ActiveUnits.Contains(this))
            {
                ActiveUnits.Add(this);
            }
        }

        private static void IgnoreCollidersBetween(Collider[] a, Collider[] b)
        {
            if (a == null || b == null) return;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] == null) continue;
                for (int j = 0; j < b.Length; j++)
                {
                    if (b[j] == null) continue;
                    Physics.IgnoreCollision(a[i], b[j], true);
                }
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

            base.Initialize(maxHealth, playerId);
        }

        #endregion

        #region Movement & Pathfinding

        /// <summary>
        /// Command the unit to move to a world position using Visibility Graph A*.
        /// Idempotent if already following a valid path to essentially the same point.
        /// </summary>
        public virtual void MoveTo(Vector3 destination)
        {
            StopGathering();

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
        /// </summary>
        protected void MoveToWithSpeedScale(Vector3 destination, float speedScale)
        {
            StopGathering();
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
            isMoving = false;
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

        private void ComputePath()
        {
            var mgr = PathfindingManager.GetOrCreate();
            Vector3 goalPos = moveTargetObject != null ? moveTargetObject.transform.position : moveDestination;
            lastTargetObjectPos = goalPos;

            activePath.Clear();
            mgr.FindPath(
                transform.position,
                goalPos,
                agentRadius,
                moveTargetObject,
                moveDesiredRange,
                this,
                activePath);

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
        /// Command the unit to attack a target.
        /// </summary>
        public void AttackTarget(RtsEntity target)
        {
            if (target == null || !target.IsAlive) return;

            float distanceToTarget = Vector3.Distance(transform.position, target.transform.position);

            if (distanceToTarget > attackRange)
            {
                MoveToTarget(target.gameObject, attackRange);
            }
            else
            {
                StopMovement();
                PerformAttack(target);
            }
        }

        private void PerformAttack(RtsEntity target)
        {
            if (Time.time < lastAttackTime + attackCooldown) return;

            int effectiveDamage = damage;

            if (unitData != null && target is UnitController targetUnit)
            {
                effectiveDamage = unitData.GetEffectiveDamage(targetUnit.UnitType);
            }

            target.TakeDamage(effectiveDamage, this);
            lastAttackTime = Time.time;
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

        private void FixedUpdate()
        {
            if (!IsAlive) return;

            UpdateMovement();
        }

        #endregion

        #region Death

        protected override void Die()
        {
            base.Die();

            StopMovement();
            StopGathering();

            Destroy(gameObject, 0.5f);
        }

        #endregion

        #region Debug

        private void OnDrawGizmosSelected()
        {
            // Draw attack range
            Gizmos.color = Color.red;
            Gizmos.DrawWireSphere(transform.position, attackRange);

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
