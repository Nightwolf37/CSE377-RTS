using System;
using System.Collections.Generic;
using Fusion;
using UnityEngine;
using RTS.Buildings;
using RTS.Combat;
using RTS.Core;
using RTS.Data;
using RTS.Economy;
using RTS.Entities;
using RTS.Units;

namespace RTS.Networking
{
    public enum NetworkMatchPhase : byte
    {
        WaitingForPlayers = 0,
        GeneratingMap = 1,
        Playing = 2,
        Ended = 3
    }

    /// <summary>
    /// Authoritative Photon Fusion match controller (singleton spawned by Host).
    /// - Coordinates the 2-player synchronized start handshake:
    ///   WaitingForPlayers (1/2) -> GeneratingMap (both joined, random MapSeed synced) -> Playing (both ready!).
    /// - Synchronizes deterministic MapSeed, MatchElapsedTime, and Match Victory/Defeat result.
    /// - Receives ALL client command RPCs (human player AND AI Strategic Commander via RtsCommandRouter),
    ///   verifies sender PlayerRef -> PlayerSlot ownership, and executes through authoritative Host logic.
    /// - Broadcasts event-driven resource node updates and visual-only ranged projectiles to Clients.
    /// </summary>
    [RequireComponent(typeof(NetworkObject))]
    public class NetworkMatchController : NetworkBehaviour
    {
        public static NetworkMatchController Instance { get; private set; }

        [Networked] public byte PhaseByte { get; set; }
        [Networked] public int ConnectedPlayerCount { get; set; }
        [Networked] public int MapSeed { get; set; }
        [Networked] public Vector3 Tc0Position { get; set; }
        [Networked] public Vector3 Tc1Position { get; set; }
        [Networked] public NetworkBool HostMapReady { get; set; }
        [Networked] public NetworkBool ClientMapReady { get; set; }
        [Networked] public NetworkBool MatchStarted { get; set; }
        [Networked] public NetworkBool MatchEnded { get; set; }
        [Networked] public int WinnerPlayerId { get; set; }
        [Networked] public float ElapsedMatchTime { get; set; }
        [Networked] public NetworkString<_64> ResultReason { get; set; }

        public NetworkMatchPhase Phase => (NetworkMatchPhase)PhaseByte;

        public static event Action<string> OnLocalCommandFeedback;

        private int appliedClientMapSeed = 0;
        private bool clientSentMapReady = false;
        private bool localGameplayActivated = false;
        private bool appliedClientMatchEnd = false;

        public override void Spawned()
        {
            Instance = this;
            appliedClientMapSeed = 0;
            clientSentMapReady = false;
            localGameplayActivated = false;
            appliedClientMatchEnd = false;

            if (HasStateAuthority)
            {
                RtsNetworkContext.ResourceNodeChangedNotifier = HandleHostResourceNodeChanged;
                RtsNetworkContext.ProjectileFiredNotifier = HandleHostProjectileFired;
                RtsNetworkContext.MatchEndedNotifier = HandleHostMatchEnded;
                WinnerPlayerId = -1;
            }
            else
            {
                TryApplySyncedMapSeed();
            }
        }

        public override void Despawned(NetworkRunner runner, bool hasState)
        {
            if (Instance == this) Instance = null;
            if (RtsNetworkContext.ResourceNodeChangedNotifier == HandleHostResourceNodeChanged)
                RtsNetworkContext.ResourceNodeChangedNotifier = null;
            if (RtsNetworkContext.ProjectileFiredNotifier == HandleHostProjectileFired)
                RtsNetworkContext.ProjectileFiredNotifier = null;
            if (RtsNetworkContext.MatchEndedNotifier == HandleHostMatchEnded)
                RtsNetworkContext.MatchEndedNotifier = null;
        }

        public override void FixedUpdateNetwork()
        {
            if (!HasStateAuthority) return;

            // Transition to Playing only when BOTH Host and Client have generated the map and confirmed ready!
            if (Phase == NetworkMatchPhase.GeneratingMap && HostMapReady && ClientMapReady)
            {
                PhaseByte = (byte)NetworkMatchPhase.Playing;
                MatchStarted = true;
                Debug.Log("[NetworkMatchController] Both players ready! Starting match simultaneously.");
            }

            if (Phase == NetworkMatchPhase.Playing && !MatchEnded)
            {
                ElapsedMatchTime += Runner.DeltaTime;
                MatchManager.Instance?.SetNetworkElapsedTime(ElapsedMatchTime);
            }
        }

        public override void Render()
        {
            if (!HasStateAuthority)
            {
                TryApplySyncedMapSeed();
                TrySendClientReadyHandshake();
                MatchManager.Instance?.SetNetworkElapsedTime(ElapsedMatchTime);
            }

            // Activate gameplay controls & fresh Fog of War simultaneously on both Host and Client when Playing starts
            if (Phase == NetworkMatchPhase.Playing && !localGameplayActivated)
            {
                localGameplayActivated = true;
                RtsNetworkSession.Instance?.ActivateMatchGameplay();
            }

            if (!HasStateAuthority && MatchEnded && !appliedClientMatchEnd)
            {
                appliedClientMatchEnd = true;
                MatchManager.GetOrCreate().ApplyNetworkMatchEnd(WinnerPlayerId, ResultReason.ToString());
            }
        }

        private void TryApplySyncedMapSeed()
        {
            if (MapSeed == 0 || appliedClientMapSeed == MapSeed) return;
            appliedClientMapSeed = MapSeed;

            var gen = FindFirstObjectByType<ProceduralMapGenerator>();
            if (gen != null)
            {
                Vector2 tc0 = new Vector2(Tc0Position.x, Tc0Position.z);
                Vector2 tc1 = new Vector2(Tc1Position.x, Tc1Position.z);
                gen.GenerateMap(overrideSeed: MapSeed, explicitTc0: tc0, explicitTc1: tc1);
                Debug.Log($"[NetworkMatchController] Client generated deterministic map with seed {MapSeed} (TC0={tc0}, TC1={tc1}).");
            }
        }

        private void TrySendClientReadyHandshake()
        {
            if (clientSentMapReady || HasStateAuthority) return;
            if (Phase != NetworkMatchPhase.GeneratingMap && Phase != NetworkMatchPhase.Playing) return;
            if (appliedClientMapSeed == 0 || appliedClientMapSeed != MapSeed) return;

            // Wait until both starting Town Centers have spawned & synced their corner positions on the Client
            int readyTownCenters = 0;
            var buildings = EntityRegistry.AllBuildings;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b != null && b.IsAlive && b.IsReadyForVision && b.BuildingType == BuildingType.TownCenter)
                {
                    readyTownCenters++;
                }
            }
            if (readyTownCenters < 2) return;

            // Also ensure local player's economy has arrived
            if (PlayerEconomy.GetForPlayer(RtsNetworkContext.LocalPlayerId) == null) return;

            clientSentMapReady = true;
            RPC_ClientReportMapReady();
            Debug.Log("[NetworkMatchController] Client map & Town Centers ready — notified Host.");
        }

        [Rpc(RpcSources.All, RpcTargets.StateAuthority)]
        public void RPC_ClientReportMapReady(RpcInfo info = default)
        {
            ClientMapReady = true;
            Debug.Log($"[NetworkMatchController] Host received MapReady from {info.Source}.");
        }

        #region Host -> All Broadcasts

        private void HandleHostResourceNodeChanged(int nodeId, int remainingResources, int workerCount, bool depleted)
        {
            if (!HasStateAuthority || Object == null || !Object.IsValid) return;
            RPC_SyncResourceNode(nodeId, remainingResources, workerCount, depleted);
        }

        private void HandleHostProjectileFired(
            UnitType unitType,
            Vector3 origin,
            RtsEntity target,
            Vector3 fallbackTargetPos,
            float speed,
            float arcHeight,
            float splashRadius)
        {
            if (!HasStateAuthority || Object == null || !Object.IsValid) return;
            NetworkId targetNetId = default;
            if (target != null && target.TryGetComponent<NetworkObject>(out var netObj))
            {
                targetNetId = netObj.Id;
            }
            RPC_SpawnVisualProjectile((byte)unitType, origin, targetNetId, fallbackTargetPos, speed, arcHeight, splashRadius);
        }

        private void HandleHostMatchEnded(int winnerPlayerId, string reason)
        {
            if (!HasStateAuthority) return;
            PhaseByte = (byte)NetworkMatchPhase.Ended;
            MatchEnded = true;
            WinnerPlayerId = winnerPlayerId;
            ResultReason = string.IsNullOrEmpty(reason) ? "" : reason;
        }

        [Rpc(RpcSources.StateAuthority, RpcTargets.All)]
        private void RPC_SyncResourceNode(int nodeId, int remainingResources, int workerCount, NetworkBool depleted)
        {
            if (HasStateAuthority) return; // Host already mutated the authoritative node
            var node = EntityRegistry.GetResourceNodeByNetworkId(nodeId);
            if (node != null)
            {
                node.ApplyNetworkState(remainingResources, workerCount, depleted);
            }
        }

        [Rpc(RpcSources.StateAuthority, RpcTargets.All)]
        private void RPC_SpawnVisualProjectile(
            byte unitTypeByte,
            Vector3 origin,
            NetworkId targetNetId,
            Vector3 fallbackTargetPos,
            float speed,
            float arcHeight,
            float splashRadius)
        {
            if (HasStateAuthority) return; // Host already spawned the authoritative projectile

            var catalog = RtsNetworkSession.Instance != null ? RtsNetworkSession.Instance.Catalog : null;
            UnitData data = catalog != null ? catalog.GetUnitData((UnitType)unitTypeByte) : null;
            if (data == null || data.ProjectilePrefab == null) return;

            RtsEntity targetEntity = null;
            if (targetNetId.IsValid && Runner != null && Runner.TryFindObject(targetNetId, out var targetObj))
            {
                targetEntity = targetObj.GetComponent<RtsEntity>();
            }

            Vector3 dir = (targetEntity != null ? targetEntity.transform.position : fallbackTargetPos) - origin;
            dir.y = 0f;
            Quaternion rot = dir.sqrMagnitude > 1e-4f ? Quaternion.LookRotation(dir.normalized) : Quaternion.identity;

            var go = Instantiate(data.ProjectilePrefab, origin, rot);
            var proj = go.GetComponent<Projectile>();
            if (proj == null) proj = go.AddComponent<Projectile>();

            proj.Launch(
                sourceAttacker: null,
                target: targetEntity,
                origin: origin,
                damageAmount: 0,
                overrideSpeed: speed,
                overrideArcHeight: arcHeight,
                splash: splashRadius,
                buildingMult: 1f,
                sourceUnitData: data,
                isVisualOnly: true,
                explicitFallbackTargetPos: fallbackTargetPos);
        }

        [Rpc(RpcSources.StateAuthority, RpcTargets.All)]
        private void RPC_SendCommandFeedback(PlayerRef recipient, NetworkString<_64> message)
        {
            if (Runner != null && Runner.LocalPlayer == recipient)
            {
                OnLocalCommandFeedback?.Invoke(message.ToString());
            }
        }

        private void SendFeedback(PlayerRef recipient, string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            if (Runner != null && Runner.LocalPlayer == recipient)
            {
                OnLocalCommandFeedback?.Invoke(message);
                return;
            }
            if (recipient != PlayerRef.None)
            {
                RPC_SendCommandFeedback(recipient, message);
            }
        }

        #endregion

        #region Client -> Host Authoritative Command RPCs

        private int ResolveSenderPlayerId(RpcInfo info)
        {
            PlayerRef source = info.Source;
            if (source == PlayerRef.None && Runner != null)
            {
                source = Runner.LocalPlayer;
            }
            return RtsNetworkSession.Instance != null
                ? RtsNetworkSession.Instance.GetPlayerSlot(source)
                : 0;
        }

        private List<UnitController> ResolveOwnedUnits(NetworkId[] unitIds, int ownerPlayerId)
        {
            var result = new List<UnitController>(unitIds != null ? unitIds.Length : 0);
            if (unitIds == null || Runner == null) return result;

            for (int i = 0; i < unitIds.Length; i++)
            {
                if (!unitIds[i].IsValid) continue;
                if (Runner.TryFindObject(unitIds[i], out var netObj))
                {
                    var u = netObj.GetComponent<UnitController>();
                    if (u != null && u.IsAlive && u.BelongsTo(ownerPlayerId))
                    {
                        result.Add(u);
                    }
                }
            }
            return result;
        }

        private BuildingController ResolveOwnedBuilding(NetworkId buildingId, int ownerPlayerId)
        {
            if (!buildingId.IsValid || Runner == null) return null;
            if (!Runner.TryFindObject(buildingId, out var netObj)) return null;
            var b = netObj.GetComponent<BuildingController>();
            return (b != null && b.IsAlive && b.BelongsTo(ownerPlayerId)) ? b : null;
        }

        [Rpc(RpcSources.All, RpcTargets.StateAuthority)]
        public void RPC_RequestTrainUnit(NetworkId buildingId, byte unitTypeByte, RpcInfo info = default)
        {
            int playerId = ResolveSenderPlayerId(info);
            var building = ResolveOwnedBuilding(buildingId, playerId);
            if (building == null) { SendFeedback(info.Source, "Invalid building"); return; }

            RtsCommandRouter.ExecuteAuthoritativeTrainUnit(playerId, building, (UnitType)unitTypeByte, out string msg);
            SendFeedback(info.Source, msg);
        }

        [Rpc(RpcSources.All, RpcTargets.StateAuthority)]
        public void RPC_RequestCancelLastQueued(NetworkId buildingId, RpcInfo info = default)
        {
            int playerId = ResolveSenderPlayerId(info);
            var building = ResolveOwnedBuilding(buildingId, playerId);
            if (building == null) return;

            RtsCommandRouter.ExecuteAuthoritativeCancelLastQueued(playerId, building, out string msg);
            SendFeedback(info.Source, msg);
        }

        [Rpc(RpcSources.All, RpcTargets.StateAuthority)]
        public void RPC_RequestUpgradeBuilding(NetworkId buildingId, RpcInfo info = default)
        {
            int playerId = ResolveSenderPlayerId(info);
            var building = ResolveOwnedBuilding(buildingId, playerId);
            if (building == null) { SendFeedback(info.Source, "Invalid building"); return; }

            RtsCommandRouter.ExecuteAuthoritativeUpgradeBuilding(playerId, building, out string msg);
            SendFeedback(info.Source, msg);
        }

        [Rpc(RpcSources.All, RpcTargets.StateAuthority)]
        public void RPC_RequestCancelUpgrade(NetworkId buildingId, RpcInfo info = default)
        {
            int playerId = ResolveSenderPlayerId(info);
            var building = ResolveOwnedBuilding(buildingId, playerId);
            if (building == null) return;

            RtsCommandRouter.ExecuteAuthoritativeCancelUpgrade(playerId, building, out string msg);
            SendFeedback(info.Source, msg);
        }

        [Rpc(RpcSources.All, RpcTargets.StateAuthority)]
        public void RPC_RequestPlaceBuilding(byte buildingTypeByte, Vector3 position, Quaternion rotation, RpcInfo info = default)
        {
            int playerId = ResolveSenderPlayerId(info);
            RtsCommandRouter.ExecuteAuthoritativePlaceBuilding(playerId, (BuildingType)buildingTypeByte, position, rotation, out string msg);
            SendFeedback(info.Source, msg);
        }

        [Rpc(RpcSources.All, RpcTargets.StateAuthority)]
        public void RPC_RequestMoveUnits(NetworkId[] unitIds, Vector3 center, Vector3 facingDir, int lineWidth, NetworkBool useExplicitFacing, RpcInfo info = default)
        {
            int playerId = ResolveSenderPlayerId(info);
            var units = ResolveOwnedUnits(unitIds, playerId);
            if (units.Count == 0) return;

            RtsCommandRouter.ExecuteAuthoritativeMoveUnits(playerId, units, center, facingDir, lineWidth, useExplicitFacing, out string msg);
            SendFeedback(info.Source, msg);
        }

        [Rpc(RpcSources.All, RpcTargets.StateAuthority)]
        public void RPC_RequestAttackTarget(NetworkId[] unitIds, NetworkId targetId, RpcInfo info = default)
        {
            int playerId = ResolveSenderPlayerId(info);
            var units = ResolveOwnedUnits(unitIds, playerId);
            if (units.Count == 0 || !targetId.IsValid || Runner == null) return;
            if (!Runner.TryFindObject(targetId, out var targetObj)) return;
            var target = targetObj.GetComponent<RtsEntity>();
            if (target == null || !target.IsAlive) return;

            RtsCommandRouter.ExecuteAuthoritativeAttackTarget(playerId, units, target, out string msg);
            SendFeedback(info.Source, msg);
        }

        [Rpc(RpcSources.All, RpcTargets.StateAuthority)]
        public void RPC_RequestGatherResource(NetworkId[] unitIds, int resourceNodeId, RpcInfo info = default)
        {
            int playerId = ResolveSenderPlayerId(info);
            var units = ResolveOwnedUnits(unitIds, playerId);
            var node = EntityRegistry.GetResourceNodeByNetworkId(resourceNodeId);
            if (units.Count == 0 || node == null) return;

            RtsCommandRouter.ExecuteAuthoritativeGatherResource(playerId, units, node, out string msg);
            SendFeedback(info.Source, msg);
        }

        [Rpc(RpcSources.All, RpcTargets.StateAuthority)]
        public void RPC_RequestAssignToBuild(NetworkId[] unitIds, NetworkId buildingId, RpcInfo info = default)
        {
            int playerId = ResolveSenderPlayerId(info);
            var units = ResolveOwnedUnits(unitIds, playerId);
            var site = ResolveOwnedBuilding(buildingId, playerId);
            if (units.Count == 0 || site == null) return;

            RtsCommandRouter.ExecuteAuthoritativeAssignToBuild(playerId, units, site, out string msg);
            SendFeedback(info.Source, msg);
        }

        [Rpc(RpcSources.All, RpcTargets.StateAuthority)]
        public void RPC_RequestAssignToFarm(NetworkId[] unitIds, NetworkId farmBuildingId, RpcInfo info = default)
        {
            int playerId = ResolveSenderPlayerId(info);
            var units = ResolveOwnedUnits(unitIds, playerId);
            var b = ResolveOwnedBuilding(farmBuildingId, playerId);
            var farm = b != null ? b.GetComponent<FarmController>() : null;
            if (units.Count == 0 || farm == null) return;

            RtsCommandRouter.ExecuteAuthoritativeAssignToFarm(playerId, units, farm, out string msg);
            SendFeedback(info.Source, msg);
        }

        [Rpc(RpcSources.All, RpcTargets.StateAuthority)]
        public void RPC_RequestStopUnits(NetworkId[] unitIds, RpcInfo info = default)
        {
            int playerId = ResolveSenderPlayerId(info);
            var units = ResolveOwnedUnits(unitIds, playerId);
            if (units.Count == 0) return;

            RtsCommandRouter.ExecuteAuthoritativeStopUnits(playerId, units, out string msg);
            SendFeedback(info.Source, msg);
        }

        [Rpc(RpcSources.All, RpcTargets.StateAuthority)]
        public void RPC_RequestAssignToNearestResource(NetworkId[] unitIds, byte resourceTypeByte, RpcInfo info = default)
        {
            int playerId = ResolveSenderPlayerId(info);
            var units = ResolveOwnedUnits(unitIds, playerId);
            if (units.Count == 0) return;

            RtsCommandRouter.ExecuteAuthoritativeAssignToNearestResource(playerId, units, (ResourceType)resourceTypeByte, out string msg);
            SendFeedback(info.Source, msg);
        }

        [Rpc(RpcSources.All, RpcTargets.StateAuthority)]
        public void RPC_RequestAssignToNearestFarm(NetworkId[] unitIds, RpcInfo info = default)
        {
            int playerId = ResolveSenderPlayerId(info);
            var units = ResolveOwnedUnits(unitIds, playerId);
            if (units.Count == 0) return;

            RtsCommandRouter.ExecuteAuthoritativeAssignToNearestFarm(playerId, units, out string msg);
            SendFeedback(info.Source, msg);
        }

        #endregion
    }
}
