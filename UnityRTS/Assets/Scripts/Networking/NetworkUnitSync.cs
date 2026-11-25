using Fusion;
using UnityEngine;
using RTS.Data;
using RTS.Economy;
using RTS.Units;

namespace RTS.Networking
{
    /// <summary>
    /// Attached to every Unit prefab alongside NetworkObject and NetworkTransform.
    /// Synchronizes authoritative unit owner, type, health, and worker carry state from Host to Clients.
    /// Position and rotation are synchronized continuously by Fusion's NetworkTransform.
    /// </summary>
    [RequireComponent(typeof(NetworkObject))]
    public class NetworkUnitSync : NetworkBehaviour
    {
        [Networked] public int OwnerPlayerId { get; set; }
        [Networked] public byte UnitTypeByte { get; set; }
        [Networked] public int Health { get; set; }
        [Networked] public int MaxHealth { get; set; }
        [Networked] public int CarryingAmount { get; set; }
        [Networked] public byte CarryingTypeByte { get; set; }
        [Networked] public NetworkBool IsGatheringFlag { get; set; }

        private UnitController unit;
        private WorkerController worker;
        private bool clientInitialized;

        public void PrepareBeforeSpawn(UnitData data, int ownerPlayerId)
        {
            unit = GetComponent<UnitController>();
            worker = GetComponent<WorkerController>();

            OwnerPlayerId = ownerPlayerId;
            UnitTypeByte = data != null ? (byte)data.Type : (byte)UnitType.Worker;
            MaxHealth = data != null ? data.MaxHealth : (unit != null ? unit.MaxHealth : 50);
            Health = MaxHealth;
            CarryingAmount = 0;
            CarryingTypeByte = (byte)ResourceType.Wood;
            IsGatheringFlag = false;
        }

        public override void Spawned()
        {
            unit = GetComponent<UnitController>();
            worker = GetComponent<WorkerController>();

            if (HasStateAuthority)
            {
                PushStateFromUnit();
            }
            else
            {
                InitializeClientProxy();
                PullStateToUnit();
            }
        }

        public override void FixedUpdateNetwork()
        {
            if (!HasStateAuthority) return;
            PushStateFromUnit();
        }

        public override void Render()
        {
            if (HasStateAuthority) return;
            if (!clientInitialized) InitializeClientProxy();
            PullStateToUnit();
        }

        private void InitializeClientProxy()
        {
            if (clientInitialized || unit == null) return;
            clientInitialized = true;

            UnitType type = (UnitType)UnitTypeByte;
            UnitData data = RtsNetworkSession.Instance != null
                ? RtsNetworkSession.Instance.Catalog?.GetUnitData(type)
                : null;

            unit.ConfigureAsNetworkProxy(data, OwnerPlayerId);
            gameObject.name = $"{type}_P{OwnerPlayerId}_{Object.Id.Raw}";
        }

        private void PushStateFromUnit()
        {
            if (unit == null) return;
            OwnerPlayerId = unit.OwnerPlayerId;
            UnitTypeByte = (byte)unit.UnitType;
            Health = unit.CurrentHealth;
            MaxHealth = unit.MaxHealth;

            if (worker != null)
            {
                CarryingAmount = worker.CarryingAmount;
                CarryingTypeByte = (byte)worker.CarryingType;
                IsGatheringFlag = worker.IsGathering;
            }
        }

        private void PullStateToUnit()
        {
            if (unit == null) return;
            unit.ApplyNetworkEntityState(Health, MaxHealth, OwnerPlayerId);

            if (worker != null)
            {
                worker.ApplyNetworkWorkerState(CarryingAmount, (ResourceType)CarryingTypeByte, IsGatheringFlag);
            }
        }
    }
}
