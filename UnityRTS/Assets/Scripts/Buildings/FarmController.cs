using System;
using System.Collections.Generic;
using UnityEngine;
using RTS.Economy;
using RTS.Networking;
using RTS.Units;

namespace RTS.Buildings
{
    /// <summary>
    /// Passive food producer attached to Farm buildings.
    /// - Walkable crop field: farmers walk onto the farm and stand on dedicated work spots on top of it.
    /// - Infinite food source supporting up to <see cref="MaxWorkers"/> (default 4) manually assigned workers.
    /// - Only workers who have arrived at their spot on the farm count as "working".
    /// - Production scales linearly with working farmers (25% / 50% / 75% / 100%, 0% when empty).
    /// - Deposits food directly into <see cref="PlayerEconomy"/> passively; farmers stay on the farm
    ///   until the player explicitly unassigns or redirects them.
    /// </summary>
    [RequireComponent(typeof(BuildingController))]
    public class FarmController : MonoBehaviour
    {
        public const int DefaultMaxWorkers = 4;

        [Header("Farm Production")]
        [Tooltip("Food produced per second when all worker slots are actively working (100% speed).")]
        [SerializeField] private float foodPerSecondAtFullStaff = 4f;

        [Header("Work Spots (On Top of Farm)")]
        [Tooltip("Optional custom standing spots on the farm for future assets. Auto-generated in 4 quadrants if empty.")]
        [SerializeField] private Transform[] customWorkSpots;

        private BuildingController building;
        private PlayerEconomy economy;

        private WorkerController[] slots;
        private readonly HashSet<WorkerController> working = new HashSet<WorkerController>();
        private float foodAccumulator = 0f;
        private int networkedWorkingCount = 0;

        public BuildingController Building => building;
        public int MaxWorkers =>
            building != null && building.BuildingData != null && building.BuildingData.MaxWorkerSlots > 0
                ? building.BuildingData.MaxWorkerSlots
                : DefaultMaxWorkers;

        public int AssignedCount
        {
            get
            {
                if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative)
                    return networkedWorkingCount;
                EnsureSlots();
                int count = 0;
                for (int i = 0; i < slots.Length; i++)
                    if (slots[i] != null && slots[i].IsAlive) count++;
                return count;
            }
        }

        public int WorkingCount => (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative)
            ? networkedWorkingCount
            : working.Count;
        public bool IsConstructed => building != null && building.IsConstructed;
        public bool IsOperational => building != null && building.IsAlive && building.IsConstructed;
        public bool HasAvailableSlots => AssignedCount < MaxWorkers;
        public float SpeedFraction => MaxWorkers > 0 ? (float)WorkingCount / MaxWorkers : 0f;
        public float CurrentFoodPerSecond => IsOperational ? foodPerSecondAtFullStaff * SpeedFraction : 0f;

        public event Action<int> OnFoodProduced;

        public void ApplyNetworkFarmState(int netWorkingCount)
        {
            networkedWorkingCount = Mathf.Clamp(netWorkingCount, 0, MaxWorkers);
        }

        private void Awake()
        {
            building = GetComponent<BuildingController>();
            ResolveEconomy();
            EnsureSlots();
        }

        private void ResolveEconomy()
        {
            int owner = building != null ? building.OwnerPlayerId : 0;
            economy = PlayerEconomy.GetForPlayer(owner);
        }

        private void EnsureSlots()
        {
            int max = Mathf.Max(1, MaxWorkers);
            if (slots == null || slots.Length != max)
            {
                var next = new WorkerController[max];
                if (slots != null)
                {
                    int copy = Mathf.Min(slots.Length, next.Length);
                    Array.Copy(slots, next, copy);
                }
                slots = next;
            }
        }

        /// <summary>Assign a worker to a standing slot on top of this farm. Fails if unbuilt, destroyed, or full.</summary>
        public bool Join(WorkerController worker)
        {
            if (worker == null || !IsOperational) return false;
            EnsureSlots();

            int freeIdx = -1;
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i] == worker) return true;
                if ((slots[i] == null || !slots[i].IsAlive) && freeIdx < 0) freeIdx = i;
            }

            if (freeIdx < 0) return false;
            slots[freeIdx] = worker;
            return true;
        }

        /// <summary>Update whether an assigned worker is standing on its spot and actively farming.</summary>
        public void SetWorking(WorkerController worker, bool isWorking)
        {
            if (worker == null || !IsWorkerAssigned(worker)) return;

            if (isWorking) working.Add(worker);
            else working.Remove(worker);
        }

        /// <summary>Remove a worker from this farm.</summary>
        public void Leave(WorkerController worker)
        {
            if (worker == null) return;
            EnsureSlots();
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i] == worker) slots[i] = null;
            }
            working.Remove(worker);
        }

        public bool IsWorkerAssigned(WorkerController worker)
        {
            if (worker == null) return false;
            EnsureSlots();
            for (int i = 0; i < slots.Length; i++)
                if (slots[i] == worker) return true;
            return false;
        }

        /// <summary>
        /// Returns the world position ON TOP of the farm plot assigned to <paramref name="worker"/>.
        /// Uses <see cref="customWorkSpots"/> if configured, otherwise spreads workers across the
        /// farm's interior quadrants so all 4 farmers stand neatly on the field.
        /// </summary>
        public Vector3 GetWorkerSpot(WorkerController worker)
        {
            EnsureSlots();
            int slotIndex = 0;
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i] == worker)
                {
                    slotIndex = i;
                    break;
                }
            }

            if (customWorkSpots != null && slotIndex < customWorkSpots.Length && customWorkSpots[slotIndex] != null)
            {
                return customWorkSpots[slotIndex].position;
            }

            // Derive horizontal footprint from collider/renderer bounds so spots always stay inside the plot
            Vector3 center = transform.position;
            float halfX = 1.5f;
            float halfZ = 1.5f;
            var col = GetComponentInChildren<Collider>();
            if (col != null)
            {
                center = col.bounds.center;
                halfX = Mathf.Max(0.4f, col.bounds.extents.x);
                halfZ = Mathf.Max(0.4f, col.bounds.extents.z);
            }

            float ox = halfX * 0.45f;
            float oz = halfZ * 0.45f;

            Vector3 localOffset;
            if (slots.Length == 1)
            {
                localOffset = Vector3.zero;
            }
            else if (slots.Length <= 4)
            {
                switch (slotIndex % 4)
                {
                    case 0: localOffset = new Vector3(-ox, 0f, -oz); break;
                    case 1: localOffset = new Vector3(ox, 0f, -oz); break;
                    case 2: localOffset = new Vector3(ox, 0f, oz); break;
                    default: localOffset = new Vector3(-ox, 0f, oz); break;
                }
            }
            else
            {
                float angle = slotIndex * (Mathf.PI * 2f / slots.Length);
                localOffset = new Vector3(Mathf.Cos(angle) * ox, 0f, Mathf.Sin(angle) * oz);
            }

            return new Vector3(center.x + localOffset.x, transform.position.y, center.z + localOffset.z);
        }

        private void Update()
        {
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative) return;
            if (!IsOperational) return;

            EnsureSlots();
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i] != null && !slots[i].IsAlive) slots[i] = null;
            }
            working.RemoveWhere(w => w == null || !w.IsAlive);

            if (working.Count == 0) return;

            if (economy == null || (building != null && economy.OwnerPlayerId != building.OwnerPlayerId))
            {
                ResolveEconomy();
            }
            if (economy == null) return;

            foodAccumulator += CurrentFoodPerSecond * Time.deltaTime;
            if (foodAccumulator >= 1f)
            {
                int produced = Mathf.FloorToInt(foodAccumulator);
                foodAccumulator -= produced;
                economy.AddResource(ResourceType.Food, produced);
                OnFoodProduced?.Invoke(produced);
            }
        }

        private void OnDestroy()
        {
            if (slots == null) return;
            var snapshot = new List<WorkerController>();
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i] != null) snapshot.Add(slots[i]);
                slots[i] = null;
            }
            working.Clear();

            for (int i = 0; i < snapshot.Count; i++)
            {
                if (snapshot[i] != null)
                {
                    snapshot[i].OnFarmDestroyed(this);
                }
            }
        }
    }
}
