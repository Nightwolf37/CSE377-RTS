using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using RTS.Buildings;
using RTS.Construction;
using RTS.Core;
using RTS.Economy;
using RTS.Entities;
using RTS.Networking;
using RTS.Units;

namespace RTS.AI
{
    /// <summary>
    /// Plain {x, y, z} DTO so Newtonsoft.Json serializes positions cleanly without
    /// hitting UnityEngine.Vector3.normalized self-referencing property loops.
    /// </summary>
    [Serializable]
    public struct SnapshotVector3
    {
        public float x;
        public float y;
        public float z;

        public SnapshotVector3(float x, float y, float z)
        {
            this.x = x;
            this.y = y;
            this.z = z;
        }

        public static implicit operator SnapshotVector3(Vector3 v) => new SnapshotVector3(v.x, v.y, v.z);
        public static implicit operator Vector3(SnapshotVector3 v) => new Vector3(v.x, v.y, v.z);

        public override string ToString() => $"({x:F2}, {y:F2}, {z:F2})";
    }

    /// <summary>
    /// Fog-of-War-strict game state snapshot for the AI Strategic Commander (MCP gateway).
    /// Enforces fail-closed Fog of War: when <see cref="FogOfWarManager.Instance"/> is null,
    /// zero enemy entities and zero remote/unverified resource nodes are exposed.
    /// Resource discovery is strictly filtered per requested <c>playerId</c>.
    /// </summary>
    [Serializable]
    public class AiSafeSnapshot
    {
        private static long _sequenceCounter = 0;
        private static string _cachedMatchId;
        private static int _cachedMatchManagerId;
        private static int _cachedMapSeed;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            Interlocked.Exchange(ref _sequenceCounter, 0);
            _cachedMatchId = null;
            _cachedMatchManagerId = 0;
            _cachedMapSeed = 0;
        }

        public string MatchId;
        public long SnapshotSequence;
        public int PlayerId;
        public float MatchTime;
        public int Wood;
        public int Iron;
        public int Food;
        public int Gold;
        public int CurrentPopulation;
        public int MaxPopulation;
        public int TechTier;
        public int IdleWorkerCount;
        public int BusyWorkerCount;

        public List<UnitSnapshot> FriendlyUnits = new List<UnitSnapshot>();
        public List<BuildingSnapshot> FriendlyBuildings = new List<BuildingSnapshot>();
        public List<UnitSnapshot> VisibleEnemyUnits = new List<UnitSnapshot>();
        public List<BuildingSnapshot> VisibleEnemyBuildings = new List<BuildingSnapshot>();
        public List<ResourceSnapshot> DiscoveredResources = new List<ResourceSnapshot>();

        [Serializable]
        public struct UnitSnapshot
        {
            public int InstanceId;
            public string Type;
            public int OwnerPlayerId;
            public int Health;
            public int MaxHealth;
            public string State;
            public SnapshotVector3 Position;
        }

        [Serializable]
        public struct BuildingSnapshot
        {
            public int InstanceId;
            public string Type;
            public int Tier;
            public int OwnerPlayerId;
            public bool IsConstructed;
            public int Health;
            public int MaxHealth;
            public int ProductionQueueCount;
            public bool IsUpgrading;
            public string CurrentlyTrainingUnit;
            public int OccupiedWorkerSlots;
            public int MaxWorkerSlots;
            public float ConstructionProgress;
            public float UpgradeProgress;
            public SnapshotVector3 Position;
        }

        [Serializable]
        public struct ResourceSnapshot
        {
            public int InstanceId;
            public string ResourceType;
            public int Remaining;
            public SnapshotVector3 Position;
        }

        /// <summary>
        /// Builds a fail-closed Fog-of-War-filtered snapshot for <paramref name="playerId"/>.
        /// Any enemy entity not currently visible through <see cref="FogOfWarManager"/> is excluded.
        /// When <see cref="FogOfWarManager.Instance"/> is null, zero enemies and zero resource nodes are exposed.
        /// </summary>
        public static AiSafeSnapshot CaptureForPlayer(int playerId, PlayerEconomy economy = null)
        {
            var snap = new AiSafeSnapshot
            {
                MatchId = ResolveMatchId(),
                SnapshotSequence = Interlocked.Increment(ref _sequenceCounter),
                PlayerId = playerId,
                MatchTime = MatchManager.Instance != null ? MatchManager.Instance.ElapsedMatchTime : Time.time
            };

            if (economy == null)
            {
                economy = PlayerEconomy.GetForPlayer(playerId);
            }
            if (economy != null && economy.OwnerPlayerId != playerId)
            {
                economy = null;
            }

            if (economy != null)
            {
                snap.Wood = economy.GetResource(ResourceType.Wood);
                snap.Iron = economy.GetResource(ResourceType.Iron);
                snap.Food = economy.GetResource(ResourceType.Food);
                snap.Gold = economy.GetResource(ResourceType.Gold);
                snap.CurrentPopulation = economy.CurrentPopulation;
                snap.MaxPopulation = economy.MaxPopulation;
                snap.TechTier = economy.TechTier;
            }

            var fog = FogOfWarManager.Instance;
            bool isClientProxy = RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative;

            // Units: friendly always included; enemy strictly filtered via fail-closed VisibilityService
            var units = EntityRegistry.AllUnits;
            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u == null || !u.IsAlive) continue;

                bool isFriendly = u.BelongsTo(playerId);
                if (!isFriendly && !VisibilityService.CanSeeEntity(u, playerId, fog))
                    continue;

                if (isFriendly && u is WorkerController w && !w.IsConscripted)
                {
                    bool isIdle = isClientProxy
                        ? (!w.IsGathering && w.CarryingAmount == 0)
                        : w.IsFree;

                    if (isIdle) snap.IdleWorkerCount++;
                    else snap.BusyWorkerCount++;
                }

                var entry = new UnitSnapshot
                {
                    InstanceId = u.GetInstanceID(),
                    Type = u.UnitType.ToString(),
                    OwnerPlayerId = u.OwnerPlayerId,
                    Health = u.CurrentHealth,
                    MaxHealth = u.MaxHealth,
                    State = ResolveUnitState(u, isClientProxy),
                    Position = u.transform.position
                };

                if (isFriendly) snap.FriendlyUnits.Add(entry);
                else snap.VisibleEnemyUnits.Add(entry);
            }

            // Buildings: friendly always included (when synced); enemy strictly filtered via fail-closed VisibilityService
            var buildings = EntityRegistry.AllBuildings;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b == null || !b.IsAlive || !b.IsReadyForVision) continue;

                bool isFriendly = b.BelongsTo(playerId);
                if (!isFriendly && !VisibilityService.CanSeeEntity(b, playerId, fog))
                    continue;

                var entry = new BuildingSnapshot
                {
                    InstanceId = b.GetInstanceID(),
                    Type = b.BuildingType.ToString(),
                    Tier = b.CurrentTier,
                    OwnerPlayerId = b.OwnerPlayerId,
                    IsConstructed = b.IsConstructed,
                    Health = b.CurrentHealth,
                    MaxHealth = b.MaxHealth,
                    ProductionQueueCount = b.ProductionQueueCount,
                    IsUpgrading = b.IsUpgrading,
                    CurrentlyTrainingUnit = b.CurrentlyTrainingUnit != null ? b.CurrentlyTrainingUnit.Type.ToString() : null,
                    OccupiedWorkerSlots = ResolveOccupiedWorkerSlots(b, isClientProxy),
                    MaxWorkerSlots = b.BuildingData != null ? b.BuildingData.MaxWorkerSlots : 0,
                    ConstructionProgress = b.ConstructionProgress,
                    UpgradeProgress = b.UpgradeProgress,
                    Position = b.transform.position
                };

                if (isFriendly) snap.FriendlyBuildings.Add(entry);
                else snap.VisibleEnemyBuildings.Add(entry);
            }

            // Resources: strictly filtered via fail-closed VisibilityService per playerId
            var nodes = EntityRegistry.AllResourceNodes;
            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (!VisibilityService.CanSeeResourceNode(n, playerId, fog))
                    continue;

                snap.DiscoveredResources.Add(new ResourceSnapshot
                {
                    InstanceId = n.GetInstanceID(),
                    ResourceType = n.ResourceType.ToString(),
                    Remaining = n.CurrentResources,
                    Position = n.transform.position
                });
            }

            return snap;
        }

        private static string ResolveUnitState(UnitController u, bool isClientProxy)
        {
            if (u is WorkerController w)
            {
                if (isClientProxy)
                {
                    return (w.IsGathering || w.CarryingAmount > 0) ? "Gathering" : "Idle";
                }

                if (u.HasCombatTarget) return "Attacking";
                if (w.AssignedBuilding != null) return "Building";
                if (w.IsGathering || w.HasAssignedNode || w.HasAssignedFarm || w.CarryingAmount > 0) return "Gathering";
                if (w.IsFree) return "Idle";
                if (u.IsMoving) return "Moving";
                return "Idle";
            }

            if (u.HasCombatTarget) return "Attacking";
            if (u.IsMoving) return "Moving";
            return "Idle";
        }

        private static int ResolveOccupiedWorkerSlots(BuildingController b, bool isClientProxy)
        {
            if (b.TryGetComponent<FarmController>(out var farm))
            {
                return farm.AssignedCount;
            }

            if (b.NeedsBuilderWork)
            {
                if (isClientProxy) return b.NetworkAssignedBuilders;
                return BuildingQueueManager.Instance != null ? BuildingQueueManager.Instance.GetAssignedCount(b) : 0;
            }

            return 0;
        }

        private static string ResolveMatchId()
        {
            if (RtsNetworkContext.IsMultiplayerActive && NetworkMatchController.Instance != null)
            {
                int mapSeed = NetworkMatchController.Instance.MapSeed;
                if (mapSeed != 0)
                {
                    if (_cachedMapSeed != mapSeed || string.IsNullOrEmpty(_cachedMatchId))
                    {
                        _cachedMapSeed = mapSeed;
                        _cachedMatchId = $"match-mp-{mapSeed}";
                    }
                    return _cachedMatchId;
                }
            }

            int managerId = MatchManager.Instance != null ? MatchManager.Instance.GetInstanceID() : 0;
            if (string.IsNullOrEmpty(_cachedMatchId) || _cachedMatchManagerId != managerId)
            {
                _cachedMatchManagerId = managerId;
                _cachedMapSeed = 0;
                _cachedMatchId = $"match-sp-{Guid.NewGuid().ToString("N").Substring(0, 12)}";
            }

            return _cachedMatchId;
        }
    }
}
