using System;
using System.Collections.Generic;
using UnityEngine;
using RTS.Buildings;
using RTS.Data;
using RTS.Economy;
using RTS.Entities;
using RTS.Units;

namespace RTS.Networking
{
    /// <summary>
    /// Lightweight static bridge decoupling core RTS gameplay scripts from Photon Fusion specifics
    /// while enforcing strict Host/Server Authority (Section 4.1).
    /// - Offline / Singleplayer: IsMultiplayerActive = false, IsAuthoritative = true, LocalPlayerId = 0.
    /// - Multiplayer Host:       IsMultiplayerActive = true,  IsAuthoritative = true, LocalPlayerId = 0.
    /// - Multiplayer Client:     IsMultiplayerActive = true,  IsAuthoritative = false, LocalPlayerId = 1.
    /// </summary>
    public static class RtsNetworkContext
    {
        public static bool IsMultiplayerActive { get; private set; }
        public static bool IsAuthoritative { get; private set; } = true;
        public static int LocalPlayerId { get; private set; } = 0;
        public static bool IsGameplayControlEnabled { get; private set; } = true;

        public static event Action<int> OnLocalPlayerAssigned;
        public static event Action<bool> OnGameplayControlChanged;
        public static event Action OnMultiplayerSessionStarted;
        public static event Action OnMultiplayerSessionStopped;

        // Delegate hooks registered by RtsNetworkSession / NetworkMatchController
        public static Func<UnitData, Vector3, Quaternion, int, PlayerEconomy, UnitController> UnitSpawner;
        public static Func<BuildingData, Vector3, Quaternion, int, PlayerEconomy, bool, BuildingController> BuildingSpawner;
        public static Action<GameObject, float> ObjectDespawner;
        public static Action<int, int, int, bool> ResourceNodeChangedNotifier;
        public static Action<UnitType, Vector3, RtsEntity, Vector3, float, float, float> ProjectileFiredNotifier;
        public static Action<int, string> MatchEndedNotifier;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            IsMultiplayerActive = false;
            IsAuthoritative = true;
            LocalPlayerId = 0;
            IsGameplayControlEnabled = true;
            OnLocalPlayerAssigned = null;
            OnGameplayControlChanged = null;
            OnMultiplayerSessionStarted = null;
            OnMultiplayerSessionStopped = null;
            UnitSpawner = null;
            BuildingSpawner = null;
            ObjectDespawner = null;
            ResourceNodeChangedNotifier = null;
            ProjectileFiredNotifier = null;
            MatchEndedNotifier = null;
        }

        public static void SetGameplayControlEnabled(bool enabled)
        {
            if (IsGameplayControlEnabled == enabled) return;
            IsGameplayControlEnabled = enabled;
            OnGameplayControlChanged?.Invoke(enabled);
        }

        public static void SetMultiplayerState(bool active, bool isAuthoritative, int localPlayerId)
        {
            bool wasActive = IsMultiplayerActive;
            int prevLocalId = LocalPlayerId;

            IsMultiplayerActive = active;
            IsAuthoritative = !active || isAuthoritative;
            LocalPlayerId = active ? localPlayerId : 0;

            if (active && !wasActive)
            {
                OnMultiplayerSessionStarted?.Invoke();
            }
            else if (!active && wasActive)
            {
                OnMultiplayerSessionStopped?.Invoke();
            }

            if (active || prevLocalId != LocalPlayerId)
            {
                OnLocalPlayerAssigned?.Invoke(LocalPlayerId);
            }
        }

        /// <summary>
        /// Spawns a unit via Photon Fusion Runner.Spawn when authoritative in multiplayer,
        /// or via Unity Object.Instantiate when offline.
        /// </summary>
        public static UnitController SpawnUnit(UnitData data, Vector3 position, Quaternion rotation, int ownerPlayerId, PlayerEconomy ownerEconomy)
        {
            if (IsMultiplayerActive && UnitSpawner != null)
            {
                return UnitSpawner(data, position, rotation, ownerPlayerId, ownerEconomy);
            }

            if (data == null || data.Prefab == null) return null;
            var go = UnityEngine.Object.Instantiate(data.Prefab, position, rotation);
            go.name = $"{data.UnitName}_{go.GetInstanceID()}";
            var unit = go.GetComponent<UnitController>();
            if (unit != null)
            {
                unit.Initialize(data, ownerPlayerId);
            }
            return unit;
        }

        /// <summary>
        /// Spawns a building via Photon Fusion Runner.Spawn when authoritative in multiplayer,
        /// or via Unity Object.Instantiate when offline.
        /// </summary>
        public static BuildingController SpawnBuilding(
            BuildingData data,
            Vector3 position,
            Quaternion rotation,
            int ownerPlayerId,
            PlayerEconomy ownerEconomy,
            bool startConstructed)
        {
            if (IsMultiplayerActive && BuildingSpawner != null)
            {
                return BuildingSpawner(data, position, rotation, ownerPlayerId, ownerEconomy, startConstructed);
            }

            if (data == null || data.Prefab == null) return null;
            var go = UnityEngine.Object.Instantiate(data.Prefab, position, rotation);
            if (!go.activeSelf) go.SetActive(true);
            go.name = data.BuildingName;
            var building = go.GetComponent<BuildingController>();
            if (building != null)
            {
                building.Initialize(data, ownerPlayerId, ownerEconomy, startConstructed);
            }
            return building;
        }

        /// <summary>
        /// Despawns a networked entity via Runner.Despawn (optionally after a short delay)
        /// when in multiplayer, or destroys it normally when offline.
        /// </summary>
        public static void DespawnObject(GameObject go, float delay = 0f)
        {
            if (go == null) return;

            if (IsMultiplayerActive && ObjectDespawner != null)
            {
                ObjectDespawner(go, delay);
                return;
            }

            if (delay > 0f) UnityEngine.Object.Destroy(go, delay);
            else UnityEngine.Object.Destroy(go);
        }

        public static void NotifyResourceNodeChanged(int networkNodeId, int remainingResources, int workerCount, bool depleted)
        {
            if (!IsMultiplayerActive || !IsAuthoritative || networkNodeId < 0) return;
            ResourceNodeChangedNotifier?.Invoke(networkNodeId, remainingResources, workerCount, depleted);
        }

        public static void NotifyProjectileFired(
            UnitType unitType,
            Vector3 origin,
            RtsEntity target,
            Vector3 fallbackTargetPos,
            float speed,
            float arcHeight,
            float splashRadius)
        {
            if (!IsMultiplayerActive || !IsAuthoritative) return;
            ProjectileFiredNotifier?.Invoke(unitType, origin, target, fallbackTargetPos, speed, arcHeight, splashRadius);
        }

        public static void NotifyMatchEnded(int winnerPlayerId, string reason)
        {
            if (!IsMultiplayerActive || !IsAuthoritative) return;
            MatchEndedNotifier?.Invoke(winnerPlayerId, reason);
        }

        /// <summary>
        /// Applies a distinct team tint to an entity's renderers so Player 0 (Blue) and Player 1 (Red)
        /// are clearly distinguishable on both Host and Client.
        /// </summary>
        public static Color GetTeamAccentColor(int playerId)
        {
            return playerId switch
            {
                0 => new Color(0.22f, 0.55f, 0.95f), // Blue (Host / P0)
                1 => new Color(0.90f, 0.24f, 0.22f), // Red  (Client / P1)
                _ => Color.gray
            };
        }
    }
}
