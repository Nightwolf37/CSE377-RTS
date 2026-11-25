using UnityEngine;
using System.Collections.Generic;
using System.Linq;
using RTS.Core;
using RTS.Networking;
using RTS.Pathfinding;

namespace RTS.Economy
{
    /// <summary>
    /// Represents a resource node (tree, iron vein, gold vein, or farm).
    /// Manages worker slots and resource gathering.
    /// </summary>
    public class ResourceNode : MonoBehaviour
    {
        [Header("Resource Configuration")]
        [SerializeField] private ResourceType resourceType = ResourceType.Wood;
        [SerializeField] private int maxWorkerSlots = 4;
        [SerializeField] private float gatherRatePerWorker = 5f; // resources per second per worker

        [Header("Node Capacity")]
        [Tooltip("Total resources available. -1 = infinite (for farms)")]
        [SerializeField] private int totalResources = 500;
        [SerializeField] private int currentResources = 500;

        [Header("Visual")]
        [SerializeField] private Transform[] workerSlotPositions; // Physical positions for workers

        // Worker tracking
        private List<int> assignedWorkerIds = new List<int>();
        private Dictionary<int, float> workerGatherTimers = new Dictionary<int, float>();
        private bool isDespawning = false;
        private int networkNodeId = -1;
        private int networkedWorkerCount = 0;

        // Properties
        public ResourceType ResourceType => resourceType;
        public int MaxWorkerSlots => maxWorkerSlots;
        public int CurrentWorkerCount => (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative)
            ? networkedWorkerCount
            : assignedWorkerIds.Count;
        public bool HasAvailableSlots => CurrentWorkerCount < maxWorkerSlots;
        public bool IsInfinite => totalResources == -1;
        public bool IsDepleted => !IsInfinite && currentResources <= 0;
        public int CurrentResources => currentResources;
        public int NetworkNodeId => networkNodeId;

        public void SetNetworkNodeId(int id)
        {
            networkNodeId = id;
            EntityRegistry.RegisterResourceNodeNetworkId(this, id);
        }

        /// <summary>Applies authoritative resource delta synced from the Host on remote Clients.</summary>
        public void ApplyNetworkState(int remainingResources, int workerCount, bool depleted)
        {
            currentResources = Mathf.Max(0, remainingResources);
            networkedWorkerCount = Mathf.Max(0, workerCount);
            if (depleted)
            {
                currentResources = 0;
                OnDepleted?.Invoke(this);
                Despawn();
            }
        }

        // Events
        public System.Action<ResourceNode> OnDepleted;
        public System.Action<int, bool> OnWorkerSlotChanged; // workerId, isAdded

        #region Initialization

        private void Awake()
        {
            currentResources = totalResources;

            // Validate worker slot positions
            if (workerSlotPositions == null || workerSlotPositions.Length == 0)
            {
                GenerateDefaultSlotPositions();
            }
        }

        /// <summary>Configure resource node parameters from code (used for runtime-spawned veins).</summary>
        public void Configure(ResourceType type, int maxSlots, int capacity, float gatherRate)
        {
            resourceType = type;
            maxWorkerSlots = Mathf.Max(1, maxSlots);
            totalResources = capacity;
            currentResources = capacity;
            gatherRatePerWorker = Mathf.Max(0.1f, gatherRate);
        }

        private void OnEnable()
        {
            EntityRegistry.RegisterResourceNode(this);
        }

        private void OnDisable()
        {
            EntityRegistry.UnregisterResourceNode(this);
            if (Application.isPlaying)
            {
                PathfindingManager.Instance?.NotifyObstacleRemoved(gameObject);
            }
        }

        private void Start()
        {
            if (Application.isPlaying)
            {
                PathfindingManager.Instance?.NotifyObstacleAdded(gameObject, preferCircle: true);
            }
        }

        private void OnDestroy()
        {
            EntityRegistry.UnregisterResourceNode(this);
            if (Application.isPlaying)
            {
                PathfindingManager.Instance?.NotifyObstacleRemoved(gameObject);
            }
        }

        private void GenerateDefaultSlotPositions()
        {
            // Generate positions in a circle around the node
            workerSlotPositions = new Transform[maxWorkerSlots];
            float angleStep = 360f / maxWorkerSlots;

            for (int i = 0; i < maxWorkerSlots; i++)
            {
                GameObject slotObj = new GameObject($"WorkerSlot_{i}");
                slotObj.transform.parent = transform;

                float angle = i * angleStep * Mathf.Deg2Rad;
                Vector3 position = new Vector3(
                    Mathf.Cos(angle) * 2f,
                    0f,
                    Mathf.Sin(angle) * 2f
                );

                slotObj.transform.localPosition = position;
                workerSlotPositions[i] = slotObj.transform;
            }
        }

        #endregion

        #region Worker Management

        /// <summary>
        /// Assign a worker to this resource node.
        /// </summary>
        public bool AssignWorker(int workerId)
        {
            if (!HasAvailableSlots) return false;
            if (IsDepleted) return false;
            if (assignedWorkerIds.Contains(workerId)) return false;

            assignedWorkerIds.Add(workerId);
            workerGatherTimers[workerId] = 0f;

            OnWorkerSlotChanged?.Invoke(workerId, true);
            RtsNetworkContext.NotifyResourceNodeChanged(networkNodeId, currentResources, assignedWorkerIds.Count, IsDepleted);
            return true;
        }

        /// <summary>
        /// Remove a worker from this resource node.
        /// </summary>
        public bool RemoveWorker(int workerId)
        {
            if (!assignedWorkerIds.Contains(workerId)) return false;

            assignedWorkerIds.Remove(workerId);
            workerGatherTimers.Remove(workerId);

            OnWorkerSlotChanged?.Invoke(workerId, false);
            RtsNetworkContext.NotifyResourceNodeChanged(networkNodeId, currentResources, assignedWorkerIds.Count, IsDepleted);
            return true;
        }

        /// <summary>
        /// Get the world position for a specific worker slot.
        /// </summary>
        public Vector3 GetWorkerSlotPosition(int workerId)
        {
            int slotIndex = assignedWorkerIds.IndexOf(workerId);
            if (slotIndex < 0 || slotIndex >= workerSlotPositions.Length)
            {
                return transform.position;
            }

            return workerSlotPositions[slotIndex].position;
        }

        /// <summary>
        /// Check if a worker is assigned to this node.
        /// </summary>
        public bool IsWorkerAssigned(int workerId)
        {
            return assignedWorkerIds.Contains(workerId);
        }

        #endregion

        #region Resource Gathering

        /// <summary>
        /// Process gathering for all assigned workers.
        /// Returns total resources gathered this frame.
        /// </summary>
        public Dictionary<int, int> ProcessGathering(float deltaTime)
        {
            if (IsDepleted) return new Dictionary<int, int>();

            Dictionary<int, int> gatheredResources = new Dictionary<int, int>();

            // Process each worker
            foreach (int workerId in assignedWorkerIds.ToList())
            {
                workerGatherTimers[workerId] += deltaTime;

                // Check if enough time has passed to gather a resource unit
                float gatherInterval = 1f / gatherRatePerWorker;
                if (workerGatherTimers[workerId] >= gatherInterval)
                {
                    int gathered = GatherResource(1);
                    gatheredResources[workerId] = gathered;
                    workerGatherTimers[workerId] = 0f;

                    if (IsDepleted)
                    {
                        OnDepleted?.Invoke(this);
                        break;
                    }
                }
            }

            return gatheredResources;
        }

        /// <summary>
        /// Advance one assigned worker's gather timer and return how many resource units it produced,
        /// capped to <paramref name="maxAmount"/> so the worker never exceeds its carry capacity.
        /// </summary>
        public int TickWorker(int workerId, float deltaTime, int maxAmount = int.MaxValue)
        {
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative) return 0;
            if (IsDepleted || maxAmount <= 0 || !workerGatherTimers.TryGetValue(workerId, out float timer)) return 0;

            float interval = 1f / gatherRatePerWorker;
            timer += deltaTime;

            int gathered = 0;
            while (timer >= interval && !IsDepleted && gathered < maxAmount)
            {
                timer -= interval;
                gathered += GatherResource(1);
            }

            // Don't bank excess timer past one interval if capped by carryCapacity
            if (gathered >= maxAmount) timer = Mathf.Min(timer, interval);

            workerGatherTimers[workerId] = timer;
            if (gathered > 0 || IsDepleted)
            {
                RtsNetworkContext.NotifyResourceNodeChanged(networkNodeId, currentResources, assignedWorkerIds.Count, IsDepleted);
            }
            if (IsDepleted)
            {
                OnDepleted?.Invoke(this);
                Despawn();
            }
            return gathered;
        }

        /// <summary>
        /// Called when a worker notices the node is depleted.
        /// Disables colliders immediately and destroys the GameObject cleanly (idempotent for multi-worker veins).
        /// </summary>
        public void Despawn()
        {
            if (isDespawning) return;
            isDespawning = true;

            // Disable colliders immediately so workers aren't physically blocked during the 0.1s destroy delay
            foreach (var col in GetComponentsInChildren<Collider>())
            {
                if (col != null) col.enabled = false;
            }
            PathfindingManager.Instance?.NotifyObstaclesChanged();

            if (assignedWorkerIds.Count > 0)
            {
                Destroy(gameObject, 0.1f);
            }
            else
            {
                Destroy(gameObject);
            }
        }

        /// <summary>Gather resources from the node. Returns amount gathered.</summary>
        private int GatherResource(int amount)
        {
            if (IsDepleted) return 0;
            if (IsInfinite) { totalResources += amount; return amount; }

            int actualGathered = Mathf.Min(amount, currentResources);
            currentResources -= actualGathered;
            return actualGathered;
        }

        #endregion

        #region Unity Lifecycle

        private void Update()
        {
            // Auto-processing can be disabled if you prefer manual updates
            // For now, we'll let the ResourceManager call ProcessGathering
        }

        #endregion

        #region Debug

        private void OnDrawGizmosSelected()
        {
            // Draw resource node indicator
            Gizmos.color = GetResourceColor();
            Gizmos.DrawWireSphere(transform.position, 1f);

            // Draw worker slots
            if (workerSlotPositions != null)
            {
                foreach (Transform slot in workerSlotPositions)
                {
                    if (slot != null)
                    {
                        Gizmos.color = Color.yellow;
                        Gizmos.DrawWireSphere(slot.position, 0.3f);
                    }
                }
            }
        }

        private Color GetResourceColor()
        {
            return resourceType switch
            {
                ResourceType.Wood => new Color(0.6f, 0.4f, 0.2f),
                ResourceType.Iron => Color.gray,
                ResourceType.Gold => Color.yellow,
                ResourceType.Food => Color.green,
                _ => Color.white
            };
        }

        private void OnValidate()
        {
            if (maxWorkerSlots < 1) maxWorkerSlots = 1;
            if (gatherRatePerWorker < 0.1f) gatherRatePerWorker = 0.1f;
        }

        #endregion
    }
}
