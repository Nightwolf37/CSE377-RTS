using Fusion;
using UnityEngine;
using RTS.Buildings;
using RTS.Construction;
using RTS.Data;

namespace RTS.Networking
{
    /// <summary>
    /// Attached to every Building prefab alongside NetworkObject.
    /// Synchronizes authoritative building owner, type, tier, HP, construction/upgrade progress,
    /// production queue status, builder counts, and farm worker counts from Host to Clients.
    /// </summary>
    [RequireComponent(typeof(NetworkObject))]
    public class NetworkBuildingSync : NetworkBehaviour
    {
        private const byte NoUnitByte = 255;

        [Networked] public int OwnerPlayerId { get; set; }
        [Networked] public byte BuildingTypeByte { get; set; }
        [Networked] public byte Tier { get; set; }
        [Networked] public Vector3 SyncPosition { get; set; }
        [Networked] public Quaternion SyncRotation { get; set; }
        [Networked] public int Health { get; set; }
        [Networked] public int MaxHealth { get; set; }
        [Networked] public NetworkBool IsConstructed { get; set; }
        [Networked] public float ConstructionProgress { get; set; }
        [Networked] public NetworkBool IsUpgrading { get; set; }
        [Networked] public float UpgradeProgress { get; set; }
        [Networked] public byte ProductionQueueCount { get; set; }
        [Networked] public float ProductionProgress { get; set; }
        [Networked] public byte TrainingUnitTypeByte { get; set; }
        [Networked] public byte WorkingBuilders { get; set; }
        [Networked] public byte AssignedBuilders { get; set; }
        [Networked] public NetworkBool IsUnreachable { get; set; }
        [Networked] public byte FarmWorkingCount { get; set; }

        private BuildingController building;
        private FarmController farm;

        public void PrepareBeforeSpawn(BuildingData data, int ownerPlayerId, bool startConstructed, Vector3 position, Quaternion rotation)
        {
            building = GetComponent<BuildingController>();
            farm = GetComponent<FarmController>();

            OwnerPlayerId = ownerPlayerId;
            BuildingTypeByte = data != null ? (byte)data.Type : (byte)BuildingType.House;
            Tier = data != null ? (byte)Mathf.Clamp(data.Tier, 1, 10) : (byte)1;
            SyncPosition = position;
            SyncRotation = rotation;
            MaxHealth = data != null ? data.MaxHealth : (building != null ? building.MaxHealth : 500);
            Health = startConstructed
                ? MaxHealth
                : Mathf.Max(1, Mathf.RoundToInt(MaxHealth * BuildingController.InitialConstructionHealthFraction));
            IsConstructed = startConstructed;
            ConstructionProgress = startConstructed ? 1f : 0f;
            IsUpgrading = false;
            UpgradeProgress = 0f;
            ProductionQueueCount = 0;
            ProductionProgress = 0f;
            TrainingUnitTypeByte = NoUnitByte;
            WorkingBuilders = 0;
            AssignedBuilders = 0;
            IsUnreachable = false;
            FarmWorkingCount = 0;
        }

        public override void Spawned()
        {
            building = GetComponent<BuildingController>();
            farm = GetComponent<FarmController>();

            if (HasStateAuthority)
            {
                SyncPosition = transform.position;
                SyncRotation = transform.rotation;
                PushStateFromBuilding();
            }
            else
            {
                ApplySyncedTransform();
                PullStateToBuilding();
                RTS.Core.FogOfWarManager.Instance?.ForceRefresh();
            }
        }

        public override void FixedUpdateNetwork()
        {
            if (!HasStateAuthority) return;
            PushStateFromBuilding();
        }

        public override void Render()
        {
            if (HasStateAuthority) return;
            ApplySyncedTransform();
            PullStateToBuilding();
        }

        private void ApplySyncedTransform()
        {
            // Fusion spawns objects without NetworkTransform at the prefab's default origin (0, y, 0);
            // apply the authoritative SyncPosition/SyncRotation immediately so obstacles, Fog of War, and visuals align.
            if ((transform.position - SyncPosition).sqrMagnitude > 1e-6f ||
                Quaternion.Angle(transform.rotation, SyncRotation) > 0.1f)
            {
                transform.SetPositionAndRotation(SyncPosition, SyncRotation);
            }
        }

        private void PushStateFromBuilding()
        {
            if (building == null) return;

            SyncPosition = transform.position;
            SyncRotation = transform.rotation;
            OwnerPlayerId = building.OwnerPlayerId;
            BuildingTypeByte = (byte)building.BuildingType;
            Tier = (byte)Mathf.Clamp(building.CurrentTier, 1, 10);
            Health = building.CurrentHealth;
            MaxHealth = building.MaxHealth;
            IsConstructed = building.IsConstructed;
            ConstructionProgress = building.ConstructionProgress;
            IsUpgrading = building.IsUpgrading;
            UpgradeProgress = building.UpgradeProgress;
            ProductionQueueCount = (byte)Mathf.Clamp(building.ProductionQueueCount, 0, 255);
            ProductionProgress = building.ProductionProgress;
            TrainingUnitTypeByte = building.CurrentlyTrainingUnit != null
                ? (byte)building.CurrentlyTrainingUnit.Type
                : NoUnitByte;

            var q = BuildingQueueManager.Instance;
            if (q != null && building.NeedsBuilderWork)
            {
                WorkingBuilders = (byte)Mathf.Clamp(q.GetWorkingCount(building), 0, 255);
                AssignedBuilders = (byte)Mathf.Clamp(q.GetAssignedCount(building), 0, 255);
                IsUnreachable = q.IsBuildingUnreachable(building);
            }
            else
            {
                WorkingBuilders = 0;
                AssignedBuilders = 0;
                IsUnreachable = false;
            }

            if (farm == null) farm = GetComponent<FarmController>();
            FarmWorkingCount = farm != null ? (byte)Mathf.Clamp(farm.WorkingCount, 0, 255) : (byte)0;
        }

        private void PullStateToBuilding()
        {
            if (building == null) return;

            var catalog = RtsNetworkSession.Instance != null ? RtsNetworkSession.Instance.Catalog : null;
            BuildingData data = catalog != null
                ? catalog.GetBuildingData((BuildingType)BuildingTypeByte, Tier)
                : building.BuildingData;
            UnitData trainingUnit = (catalog != null && TrainingUnitTypeByte != NoUnitByte)
                ? catalog.GetUnitData((UnitType)TrainingUnitTypeByte)
                : null;

            building.ApplyNetworkBuildingState(
                data,
                OwnerPlayerId,
                Health,
                MaxHealth,
                IsConstructed,
                ConstructionProgress,
                IsUpgrading,
                UpgradeProgress,
                ProductionQueueCount,
                ProductionProgress,
                trainingUnit,
                WorkingBuilders,
                AssignedBuilders,
                IsUnreachable);

            if (farm == null) farm = GetComponent<FarmController>();
            if (farm != null)
            {
                farm.ApplyNetworkFarmState(FarmWorkingCount);
            }
        }
    }
}
