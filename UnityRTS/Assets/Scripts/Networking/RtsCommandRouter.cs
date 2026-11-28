using System.Collections.Generic;
using Fusion;
using UnityEngine;
using RTS.Buildings;
using RTS.Construction;
using RTS.Core;
using RTS.Data;
using RTS.Economy;
using RTS.Entities;
using RTS.Pathfinding;
using RTS.Units;

namespace RTS.Networking
{
    /// <summary>
    /// Single unified authoritative command gateway for BOTH human players AND the AI Strategic Commander.
    /// Satisfies Section 4.1 Multiplayer Authority:
    /// - Offline / Host: validates and executes directly on authoritative game logic.
    /// - Client: sends lightweight Photon Fusion RPCs to the Host, which validates sender ownership and executes.
    /// - AI commands (via GameActionValidator) call the exact same Request* methods as player input.
    /// </summary>
    public static class RtsCommandRouter
    {
        private const int MaxUnitsPerRpcChunk = 40;

        private static readonly UnitType[] FormationTypeOrder =
        {
            UnitType.Swordsman,
            UnitType.Spearman,
            UnitType.Cavalry,
            UnitType.Archer,
            UnitType.Catapult,
            UnitType.Trebuchet,
            UnitType.Worker
        };

        private static bool ShouldSendToHost =>
            RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative;

        private static bool CheckControlsEnabled(out string message)
        {
            if (!RtsNetworkContext.IsGameplayControlEnabled)
            {
                message = "Waiting for match to start...";
                return false;
            }
            message = null;
            return true;
        }

        #region Unified Public Request API (Used by Human Input AND AI Commander)

        public static bool RequestTrainUnit(int playerId, BuildingController building, UnitData unitData, out string message)
        {
            if (!CheckControlsEnabled(out message)) return false;
            if (building == null || unitData == null) { message = "Invalid training request"; return false; }

            if (ShouldSendToHost)
            {
                if (!TryGetNetworkId(building.gameObject, out NetworkId bId) || NetworkMatchController.Instance == null)
                {
                    message = "Not connected to match host";
                    return false;
                }
                NetworkMatchController.Instance.RPC_RequestTrainUnit(bId, (byte)unitData.Type);
                message = $"Requested {unitData.UnitName}...";
                return true;
            }

            return ExecuteAuthoritativeTrainUnit(playerId, building, unitData.Type, out message, unitData);
        }

        public static bool RequestCancelLastQueued(int playerId, BuildingController building, out string message)
        {
            if (building == null) { message = "No building"; return false; }

            if (ShouldSendToHost)
            {
                if (!TryGetNetworkId(building.gameObject, out NetworkId bId) || NetworkMatchController.Instance == null)
                {
                    message = "Not connected to match host";
                    return false;
                }
                NetworkMatchController.Instance.RPC_RequestCancelLastQueued(bId);
                message = "Cancelling queued unit...";
                return true;
            }

            return ExecuteAuthoritativeCancelLastQueued(playerId, building, out message);
        }

        public static bool RequestUpgradeBuilding(int playerId, BuildingController building, out string message)
        {
            if (building == null) { message = "No building"; return false; }

            if (ShouldSendToHost)
            {
                if (!TryGetNetworkId(building.gameObject, out NetworkId bId) || NetworkMatchController.Instance == null)
                {
                    message = "Not connected to match host";
                    return false;
                }
                NetworkMatchController.Instance.RPC_RequestUpgradeBuilding(bId);
                message = "Requested upgrade...";
                return true;
            }

            return ExecuteAuthoritativeUpgradeBuilding(playerId, building, out message);
        }

        public static bool RequestCancelUpgrade(int playerId, BuildingController building, out string message)
        {
            if (building == null) { message = "No building"; return false; }

            if (ShouldSendToHost)
            {
                if (!TryGetNetworkId(building.gameObject, out NetworkId bId) || NetworkMatchController.Instance == null)
                {
                    message = "Not connected to match host";
                    return false;
                }
                NetworkMatchController.Instance.RPC_RequestCancelUpgrade(bId);
                message = "Cancelling upgrade...";
                return true;
            }

            return ExecuteAuthoritativeCancelUpgrade(playerId, building, out message);
        }

        public static bool RequestPlaceBuilding(int playerId, BuildingData data, Vector3 position, Quaternion rotation, out string message)
        {
            if (!CheckControlsEnabled(out message)) return false;
            if (data == null) { message = "Invalid building data"; return false; }

            if (ShouldSendToHost)
            {
                if (NetworkMatchController.Instance == null)
                {
                    message = "Not connected to match host";
                    return false;
                }
                NetworkMatchController.Instance.RPC_RequestPlaceBuilding((byte)data.Type, position, rotation);
                message = $"Placing {data.BuildingName}...";
                return true;
            }

            return ExecuteAuthoritativePlaceBuilding(playerId, data.Type, position, rotation, out message, data);
        }

        public static bool RequestMoveUnits(
            int playerId,
            IReadOnlyList<UnitController> units,
            Vector3 center,
            Vector3 facingDir,
            int lineWidth,
            bool useExplicitFacing,
            out string message)
        {
            if (!CheckControlsEnabled(out message)) return false;
            if (units == null || units.Count == 0) { message = "No units selected"; return false; }

            if (ShouldSendToHost)
            {
                if (NetworkMatchController.Instance == null) { message = "Not connected"; return false; }
                var chunks = PackNetworkIds(units);
                for (int c = 0; c < chunks.Count; c++)
                {
                    NetworkMatchController.Instance.RPC_RequestMoveUnits(chunks[c], center, facingDir, lineWidth, useExplicitFacing);
                }
                message = units.Count == 1 ? "Moving" : $"Moving {units.Count} units";
                return true;
            }

            return ExecuteAuthoritativeMoveUnits(playerId, units, center, facingDir, lineWidth, useExplicitFacing, out message);
        }

        public static bool RequestAttackTarget(int playerId, IReadOnlyList<UnitController> units, RtsEntity target, out string message)
        {
            if (units == null || units.Count == 0 || target == null) { message = "Invalid attack command"; return false; }

            if (ShouldSendToHost)
            {
                if (NetworkMatchController.Instance == null || !TryGetNetworkId(target.gameObject, out NetworkId tId))
                {
                    message = "Target is not networked";
                    return false;
                }
                var chunks = PackNetworkIds(units);
                for (int c = 0; c < chunks.Count; c++)
                {
                    NetworkMatchController.Instance.RPC_RequestAttackTarget(chunks[c], tId);
                }
                message = units.Count == 1 ? $"Attacking {target.name}" : $"{units.Count} units attacking {target.name}";
                return true;
            }

            return ExecuteAuthoritativeAttackTarget(playerId, units, target, out message);
        }

        public static bool RequestGatherResource(int playerId, IReadOnlyList<UnitController> units, ResourceNode node, out string message)
        {
            if (units == null || units.Count == 0 || node == null) { message = "Invalid gather command"; return false; }

            if (ShouldSendToHost)
            {
                if (NetworkMatchController.Instance == null || node.NetworkNodeId < 0)
                {
                    message = "Resource node is not synced";
                    return false;
                }
                var chunks = PackNetworkIds(units);
                for (int c = 0; c < chunks.Count; c++)
                {
                    NetworkMatchController.Instance.RPC_RequestGatherResource(chunks[c], node.NetworkNodeId);
                }
                message = $"Sending workers to {node.ResourceType}";
                return true;
            }

            return ExecuteAuthoritativeGatherResource(playerId, units, node, out message);
        }

        public static bool RequestAssignToBuild(int playerId, IReadOnlyList<UnitController> units, BuildingController site, out string message)
        {
            if (units == null || units.Count == 0 || site == null) { message = "Invalid build command"; return false; }

            if (ShouldSendToHost)
            {
                if (NetworkMatchController.Instance == null || !TryGetNetworkId(site.gameObject, out NetworkId bId))
                {
                    message = "Building is not networked";
                    return false;
                }
                var chunks = PackNetworkIds(units);
                for (int c = 0; c < chunks.Count; c++)
                {
                    NetworkMatchController.Instance.RPC_RequestAssignToBuild(chunks[c], bId);
                }
                message = "Sending workers to build";
                return true;
            }

            return ExecuteAuthoritativeAssignToBuild(playerId, units, site, out message);
        }

        public static bool RequestAssignToFarm(int playerId, IReadOnlyList<UnitController> units, FarmController farm, out string message)
        {
            if (units == null || units.Count == 0 || farm == null) { message = "Invalid farm command"; return false; }

            if (ShouldSendToHost)
            {
                if (NetworkMatchController.Instance == null || !TryGetNetworkId(farm.gameObject, out NetworkId fId))
                {
                    message = "Farm is not networked";
                    return false;
                }
                var chunks = PackNetworkIds(units);
                for (int c = 0; c < chunks.Count; c++)
                {
                    NetworkMatchController.Instance.RPC_RequestAssignToFarm(chunks[c], fId);
                }
                message = "Assigning workers to farm";
                return true;
            }

            return ExecuteAuthoritativeAssignToFarm(playerId, units, farm, out message);
        }

        public static bool RequestStopUnits(int playerId, IReadOnlyList<UnitController> units, out string message)
        {
            if (units == null || units.Count == 0) { message = ""; return false; }

            if (ShouldSendToHost)
            {
                if (NetworkMatchController.Instance == null) { message = "Not connected"; return false; }
                var chunks = PackNetworkIds(units);
                for (int c = 0; c < chunks.Count; c++)
                {
                    NetworkMatchController.Instance.RPC_RequestStopUnits(chunks[c]);
                }
                message = $"Stopped / unassigned {units.Count} unit(s)";
                return true;
            }

            return ExecuteAuthoritativeStopUnits(playerId, units, out message);
        }

        public static bool RequestAssignToNearestResource(int playerId, IReadOnlyList<UnitController> units, ResourceType resourceType, out string message)
        {
            if (units == null || units.Count == 0) { message = "No units selected"; return false; }

            if (ShouldSendToHost)
            {
                if (NetworkMatchController.Instance == null) { message = "Not connected"; return false; }
                var chunks = PackNetworkIds(units);
                for (int c = 0; c < chunks.Count; c++)
                {
                    NetworkMatchController.Instance.RPC_RequestAssignToNearestResource(chunks[c], (byte)resourceType);
                }
                message = $"Assigning workers to {resourceType}...";
                return true;
            }

            return ExecuteAuthoritativeAssignToNearestResource(playerId, units, resourceType, out message);
        }

        public static bool RequestAssignToNearestFarm(int playerId, IReadOnlyList<UnitController> units, out string message)
        {
            if (units == null || units.Count == 0) { message = "No units selected"; return false; }

            if (ShouldSendToHost)
            {
                if (NetworkMatchController.Instance == null) { message = "Not connected"; return false; }
                var chunks = PackNetworkIds(units);
                for (int c = 0; c < chunks.Count; c++)
                {
                    NetworkMatchController.Instance.RPC_RequestAssignToNearestFarm(chunks[c]);
                }
                message = "Assigning workers to farm...";
                return true;
            }

            return ExecuteAuthoritativeAssignToNearestFarm(playerId, units, out message);
        }

        #endregion

        #region Authoritative Host / Offline Execution

        public static bool ExecuteAuthoritativeTrainUnit(
            int playerId,
            BuildingController building,
            UnitType unitType,
            out string message,
            UnitData explicitData = null)
        {
            if (building == null || !building.IsAlive || !building.BelongsTo(playerId))
            {
                message = "Building not owned by player";
                return false;
            }

            UnitData data = explicitData ?? ResolveUnitData(building, unitType);
            if (data == null)
            {
                message = $"Unknown unit type {unitType}";
                return false;
            }

            if (building.TryQueueUnit(data, out string reason))
            {
                int wCost = building.RequiresWorkerToTrain ? Mathf.Max(1, data.WorkerCost) : 0;
                string workerNote = wCost > 0 ? $" - {wCost} worker(s) conscripted" : "";
                message = $"{data.UnitName} queued ({building.ProductionQueueCount}/{building.MaxProductionQueue}){workerNote}";
                return true;
            }

            message = $"Train failed: {reason}";
            return false;
        }

        public static bool ExecuteAuthoritativeCancelLastQueued(int playerId, BuildingController building, out string message)
        {
            if (building == null || !building.IsAlive || !building.BelongsTo(playerId))
            {
                message = "Building not owned by player";
                return false;
            }

            var cancelled = building.CancelLastQueued();
            if (cancelled != null)
            {
                message = $"Cancelled {cancelled.UnitName} (refunded)";
                return true;
            }

            message = "Training queue is empty";
            return false;
        }

        public static bool ExecuteAuthoritativeUpgradeBuilding(int playerId, BuildingController building, out string message)
        {
            if (building == null || !building.IsAlive || !building.BelongsTo(playerId))
            {
                message = "Building not owned by player";
                return false;
            }

            if (building.TryStartUpgrade(out string reason))
            {
                message = $"{building.BuildingData?.BuildingName ?? "Building"} upgrade started";
                return true;
            }

            message = $"Upgrade failed: {reason}";
            return false;
        }

        public static bool ExecuteAuthoritativeCancelUpgrade(int playerId, BuildingController building, out string message)
        {
            if (building == null || !building.IsAlive || !building.BelongsTo(playerId))
            {
                message = "Building not owned by player";
                return false;
            }

            if (building.CancelUpgrade())
            {
                message = "Upgrade cancelled (refunded)";
                return true;
            }

            message = "Not upgrading";
            return false;
        }

        public static bool ExecuteAuthoritativePlaceBuilding(
            int playerId,
            BuildingType buildingType,
            Vector3 position,
            Quaternion rotation,
            out string message,
            BuildingData explicitData = null)
        {
            var economy = PlayerEconomy.GetForPlayer(playerId);
            if (economy == null)
            {
                message = $"No economy for Player {playerId}";
                return false;
            }

            BuildingData data = explicitData ?? RtsNetworkSession.Instance?.Catalog?.GetBuildingData(buildingType, tier: 1);
            if (data == null || data.Prefab == null)
            {
                message = $"Building prefab missing for {buildingType}";
                return false;
            }

            if (economy.TechTier < data.RequiredTier)
            {
                message = $"Requires Town Center tier {data.RequiredTier}";
                return false;
            }

            if (!economy.CanAfford(data.Cost))
            {
                message = $"Can't afford {data.BuildingName} ({data.Cost})";
                return false;
            }

            // Server-side ground snap & overlap validation (prevents buildings from spawning sunk at y = 0)
            Vector3 checkExtents = EstimatePrefabExtents(data.Prefab);
            if (position.y < checkExtents.y - 0.01f)
            {
                position.y = checkExtents.y;
            }
            Vector3 checkCenter = new Vector3(position.x, checkExtents.y, position.z);
            var hits = Physics.OverlapBox(checkCenter, checkExtents + Vector3.one * 0.2f, rotation, ~0, QueryTriggerInteraction.Collide);
            for (int i = 0; i < hits.Length; i++)
            {
                if (hits[i].GetComponentInParent<BuildingController>() != null ||
                    hits[i].GetComponentInParent<ResourceNode>() != null)
                {
                    message = "Can't build there (blocked)";
                    return false;
                }
            }

            economy.SpendResources(data.Cost);
            var building = RtsNetworkContext.SpawnBuilding(data, position, rotation, playerId, economy, startConstructed: false);
            if (building == null)
            {
                economy.AddResources(data.Cost);
                message = $"Failed to spawn {data.BuildingName}";
                return false;
            }

            message = $"{data.BuildingName} placed - building for {data.BuildTime:0}s";
            return true;
        }

        public static bool ExecuteAuthoritativeMoveUnits(
            int playerId,
            IReadOnlyList<UnitController> units,
            Vector3 center,
            Vector3 facingDir,
            int lineWidth,
            bool useExplicitFacing,
            out string message)
        {
            var owned = FilterOwnedLivingUnits(units, playerId);
            if (owned.Count == 0) { message = ""; return false; }

            if (owned.Count == 1)
            {
                if (useExplicitFacing && facingDir.sqrMagnitude > 1e-4f)
                    owned[0].MoveTo(center, facingDir);
                else
                    owned[0].MoveTo(center);
                message = "Moving";
                return true;
            }

            Vector3 forward = facingDir;
            forward.y = 0f;
            if (!useExplicitFacing || forward.sqrMagnitude <= 1e-4f)
            {
                Vector3 centroid = Vector3.zero;
                for (int i = 0; i < owned.Count; i++) centroid += owned[i].transform.position;
                centroid /= owned.Count;
                forward = center - centroid;
                forward.y = 0f;
                forward = forward.sqrMagnitude > 0.01f ? forward.normalized : Vector3.forward;
            }
            else
            {
                forward.Normalize();
            }

            int maxGroup = GetMaxUnitTypeGroupSize(owned);
            int effectiveWidth = Mathf.Clamp(lineWidth, 1, Mathf.Max(1, maxGroup));
            var ordered = new List<UnitController>(owned.Count);
            var slots = new List<Vector3>(owned.Count);
            ComputeFormationSlots(owned, center, forward, effectiveWidth, ordered, slots);

            PathfindingManager.GetOrCreate().IssueGroupFormationMove(ordered, slots, center, forward);
            message = $"Moving {ordered.Count} units in formation";
            return true;
        }

        public static bool ExecuteAuthoritativeAttackTarget(
            int playerId,
            IReadOnlyList<UnitController> units,
            RtsEntity target,
            out string message)
        {
            var owned = FilterOwnedLivingUnits(units, playerId);
            if (owned.Count == 0 || target == null || !target.IsAlive || !target.IsEnemyOf(playerId))
            {
                message = "Invalid attack target";
                return false;
            }

            for (int i = 0; i < owned.Count; i++)
            {
                owned[i].AttackTarget(target);
            }

            message = owned.Count == 1
                ? $"{owned[0].name} attacking {target.name}"
                : $"{owned.Count} units attacking {target.name}";
            return true;
        }

        public static bool ExecuteAuthoritativeGatherResource(
            int playerId,
            IReadOnlyList<UnitController> units,
            ResourceNode node,
            out string message)
        {
            var owned = FilterOwnedLivingUnits(units, playerId);
            if (owned.Count == 0 || node == null) { message = "Invalid gather command"; return false; }

            int sent = 0;
            for (int i = 0; i < owned.Count; i++)
            {
                if (owned[i] is not WorkerController w) continue;

                if (w.AssignToNode(node))
                {
                    sent++;
                }
                else if (node.ResourceType == ResourceType.Wood)
                {
                    var nearbyTree = FindBestNodeNear(node.transform.position, ResourceType.Wood, playerId);
                    if (nearbyTree != null && w.AssignToNode(nearbyTree)) sent++;
                }
            }

            message = sent > 0
                ? $"{sent} worker(s) gathering {node.ResourceType}"
                : $"{node.name} has no free slot (or is depleted)";
            return sent > 0;
        }

        public static bool ExecuteAuthoritativeAssignToBuild(
            int playerId,
            IReadOnlyList<UnitController> units,
            BuildingController site,
            out string message)
        {
            var owned = FilterOwnedLivingUnits(units, playerId);
            if (owned.Count == 0 || site == null || !site.BelongsTo(playerId) || !site.NeedsBuilderWork)
            {
                message = "Building does not need builders";
                return false;
            }

            int sent = 0;
            for (int i = 0; i < owned.Count; i++)
            {
                if (owned[i] is WorkerController w && w.AssignToBuild(site)) sent++;
            }

            if (sent > 0)
            {
                message = site.IsUpgrading
                    ? $"{sent} worker(s) sent to upgrade building"
                    : $"{sent} worker(s) sent to build";
                return true;
            }

            var q = BuildingQueueManager.Instance;
            bool unreachable = q != null && q.IsBuildingUnreachable(site);
            message = unreachable
                ? "Cannot build: site is unreachable!"
                : "That building already has 4 workers (or is unreachable)";
            return false;
        }

        public static bool ExecuteAuthoritativeAssignToFarm(
            int playerId,
            IReadOnlyList<UnitController> units,
            FarmController farm,
            out string message)
        {
            var owned = FilterOwnedLivingUnits(units, playerId);
            if (owned.Count == 0 || farm == null || farm.Building == null || !farm.Building.BelongsTo(playerId))
            {
                message = "Invalid farm";
                return false;
            }

            int sent = 0;
            for (int i = 0; i < owned.Count; i++)
            {
                if (owned[i] is WorkerController w && w.AssignToFarm(farm)) sent++;
            }

            message = sent > 0
                ? $"{sent} worker(s) assigned to {farm.name} ({farm.AssignedCount}/{farm.MaxWorkers})"
                : (!farm.HasAvailableSlots
                    ? $"{farm.name} already has {farm.MaxWorkers} workers"
                    : $"Cannot farm: {farm.name} is unreachable!");
            return sent > 0;
        }

        public static bool ExecuteAuthoritativeStopUnits(int playerId, IReadOnlyList<UnitController> units, out string message)
        {
            var owned = FilterOwnedLivingUnits(units, playerId);
            for (int i = 0; i < owned.Count; i++)
            {
                var u = owned[i];
                if (u is WorkerController wc) wc.UnassignFromNode();
                else { u.ClearCombatTarget(); u.StopMovement(); }
            }

            message = owned.Count > 0 ? $"Stopped / unassigned {owned.Count} unit(s)" : "";
            return owned.Count > 0;
        }

        public static bool ExecuteAuthoritativeAssignToNearestResource(
            int playerId,
            IReadOnlyList<UnitController> units,
            ResourceType resourceType,
            out string message)
        {
            var owned = FilterOwnedLivingUnits(units, playerId);
            int assigned = 0;
            for (int i = 0; i < owned.Count; i++)
            {
                if (owned[i] is not WorkerController worker) continue;
                var bestNode = FindBestNodeNear(worker.transform.position, resourceType, playerId);
                if (bestNode != null && worker.AssignToNode(bestNode)) assigned++;
            }

            message = assigned > 0
                ? $"Assigned {assigned} worker(s) to {resourceType}"
                : $"No {resourceType} node with a free slot";
            return assigned > 0;
        }

        public static bool ExecuteAuthoritativeAssignToNearestFarm(int playerId, IReadOnlyList<UnitController> units, out string message)
        {
            var owned = FilterOwnedLivingUnits(units, playerId);
            int assigned = 0;
            var allBuildings = EntityRegistry.AllBuildings;

            for (int i = 0; i < owned.Count; i++)
            {
                if (owned[i] is not WorkerController worker) continue;
                FarmController bestFarm = null;
                float bestDist = float.MaxValue;

                for (int bi = 0; bi < allBuildings.Count; bi++)
                {
                    var b = allBuildings[bi];
                    if (b == null || !b.IsAlive || !b.BelongsTo(playerId)) continue;
                    var farm = b.GetComponent<FarmController>();
                    if (farm == null || !farm.IsOperational || !farm.HasAvailableSlots) continue;
                    float dist = (farm.transform.position - worker.transform.position).sqrMagnitude;
                    if (dist < bestDist) { bestDist = dist; bestFarm = farm; }
                }

                if (bestFarm != null && worker.AssignToFarm(bestFarm)) assigned++;
            }

            message = assigned > 0
                ? $"Assigned {assigned} worker(s) to farms"
                : "No constructed farm with a free slot";
            return assigned > 0;
        }

        #endregion

        #region Shared Helpers & Formation Math

        private static List<UnitController> FilterOwnedLivingUnits(IReadOnlyList<UnitController> units, int playerId)
        {
            var result = new List<UnitController>(units != null ? units.Count : 0);
            if (units == null) return result;
            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u != null && u.IsAlive && u.BelongsTo(playerId)) result.Add(u);
            }
            return result;
        }

        private static UnitData ResolveUnitData(BuildingController building, UnitType unitType)
        {
            var trainable = building.BuildingData != null ? building.BuildingData.TrainableUnits : null;
            if (trainable != null)
            {
                for (int i = 0; i < trainable.Length; i++)
                {
                    if (trainable[i] != null && trainable[i].Type == unitType)
                        return trainable[i];
                }
            }
            return RtsNetworkSession.Instance?.Catalog?.GetUnitData(unitType);
        }

        private static ResourceNode FindBestNodeNear(Vector3 anchorPos, ResourceType resourceType, int playerId)
        {
            ResourceNode bestNode = null;
            float bestDist = float.MaxValue;
            var fog = FogOfWarManager.Instance;
            bool checkLocalFog = fog != null && fog.IsEnabled && playerId == fog.LocalPlayerId;

            var allNodes = EntityRegistry.AllResourceNodes;
            for (int i = 0; i < allNodes.Count; i++)
            {
                var node = allNodes[i];
                if (node == null || node.IsDepleted || !node.HasAvailableSlots) continue;
                if (node.ResourceType != resourceType) continue;
                if (checkLocalFog && !fog.IsExplored(node.transform.position)) continue;
                float dist = (node.transform.position - anchorPos).sqrMagnitude;
                if (dist < bestDist) { bestDist = dist; bestNode = node; }
            }
            return bestNode;
        }

        private static Vector3 EstimatePrefabExtents(GameObject prefab)
        {
            var box = prefab.GetComponentInChildren<BoxCollider>();
            if (box != null)
            {
                Vector3 s = box.transform.localScale;
                return new Vector3(
                    Mathf.Abs(box.size.x * s.x) * 0.5f,
                    Mathf.Abs(box.size.y * s.y) * 0.5f,
                    Mathf.Abs(box.size.z * s.z) * 0.5f);
            }
            Vector3 ls = prefab.transform.localScale;
            return new Vector3(Mathf.Abs(ls.x) * 0.5f, Mathf.Abs(ls.y) * 0.5f, Mathf.Abs(ls.z) * 0.5f);
        }

        private static bool TryGetNetworkId(GameObject go, out NetworkId id)
        {
            if (go != null && go.TryGetComponent<NetworkObject>(out var netObj) && netObj.IsValid)
            {
                id = netObj.Id;
                return true;
            }
            id = default;
            return false;
        }

        private static List<NetworkId[]> PackNetworkIds(IReadOnlyList<UnitController> units)
        {
            var valid = new List<NetworkId>(units.Count);
            for (int i = 0; i < units.Count; i++)
            {
                if (units[i] != null && TryGetNetworkId(units[i].gameObject, out NetworkId id))
                {
                    valid.Add(id);
                }
            }

            var chunks = new List<NetworkId[]>();
            for (int i = 0; i < valid.Count; i += MaxUnitsPerRpcChunk)
            {
                int len = Mathf.Min(MaxUnitsPerRpcChunk, valid.Count - i);
                var arr = new NetworkId[len];
                for (int j = 0; j < len; j++) arr[j] = valid[i + j];
                chunks.Add(arr);
            }
            return chunks;
        }

        public static int GetMaxUnitTypeGroupSize(IReadOnlyList<UnitController> units)
        {
            var counts = new Dictionary<UnitType, int>();
            int max = 1;
            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u == null || !u.IsAlive) continue;
                int c = counts.TryGetValue(u.UnitType, out int existing) ? existing + 1 : 1;
                counts[u.UnitType] = c;
                if (c > max) max = c;
            }
            return max;
        }

        public static void ComputeFormationSlots(
            IReadOnlyList<UnitController> units,
            Vector3 center,
            Vector3 facingDir,
            int maxUnitsPerLine,
            List<UnitController> outOrderedUnits,
            List<Vector3> outSlots)
        {
            outOrderedUnits.Clear();
            outSlots.Clear();

            if (units == null || units.Count == 0) return;

            var groups = new Dictionary<UnitType, List<UnitController>>();
            int aliveCount = 0;
            UnitController singleAlive = null;
            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u == null || !u.IsAlive) continue;
                aliveCount++;
                singleAlive = u;

                if (!groups.TryGetValue(u.UnitType, out var list))
                {
                    list = new List<UnitController>();
                    groups[u.UnitType] = list;
                }
                list.Add(u);
            }

            if (aliveCount == 0) return;

            var pf = PathfindingManager.GetOrCreate();
            if (aliveCount == 1)
            {
                outOrderedUnits.Add(singleAlive);
                outSlots.Add(pf.GetSafeSpawnPosition(center, singleAlive.AgentRadius));
                return;
            }

            Vector3 forward = facingDir;
            forward.y = 0f;
            forward = forward.sqrMagnitude > 1e-4f ? forward.normalized : Vector3.forward;
            Vector3 right = new Vector3(forward.z, 0f, -forward.x);

            int lineWidth = Mathf.Max(1, maxUnitsPerLine);
            var rowUnitsList = new List<List<UnitController>>();
            var rowDepthSpacings = new List<float>();

            for (int tIdx = 0; tIdx < FormationTypeOrder.Length; tIdx++)
            {
                UnitType type = FormationTypeOrder[tIdx];
                if (!groups.TryGetValue(type, out var typeUnits) || typeUnits.Count == 0) continue;

                float depthSpacing = (type == UnitType.Catapult || type == UnitType.Trebuchet) ? 2.0f : 1.55f;
                int rowsForType = Mathf.CeilToInt((float)typeUnits.Count / lineWidth);

                for (int r = 0; r < rowsForType; r++)
                {
                    int start = r * lineWidth;
                    int rowCount = Mathf.Min(lineWidth, typeUnits.Count - start);
                    var row = new List<UnitController>(rowCount);
                    for (int c = 0; c < rowCount; c++) row.Add(typeUnits[start + c]);
                    rowUnitsList.Add(row);
                    rowDepthSpacings.Add(depthSpacing);
                }
            }

            int totalRows = rowUnitsList.Count;
            var rowZOffsets = new float[totalRows];
            float totalDepth = 0f;
            for (int r = 1; r < totalRows; r++)
            {
                float gap = Mathf.Max(rowDepthSpacings[r - 1], rowDepthSpacings[r]);
                totalDepth += gap;
                rowZOffsets[r] = -totalDepth;
            }
            float depthCenterShift = totalDepth * 0.5f;

            for (int r = 0; r < totalRows; r++)
            {
                var row = rowUnitsList[r];
                int rowCount = row.Count;
                UnitType rowType = row[0].UnitType;
                float colSpacing = (rowType == UnitType.Catapult || rowType == UnitType.Trebuchet) ? 2.05f : 1.45f;
                float zOff = rowZOffsets[r] + depthCenterShift;

                for (int c = 0; c < rowCount; c++)
                {
                    float xOff = (c - (rowCount - 1) * 0.5f) * colSpacing;
                    Vector3 rawSlot = center + right * xOff + forward * zOff;
                    outOrderedUnits.Add(row[c]);
                    outSlots.Add(pf.GetSafeSpawnPosition(rawSlot, row[c].AgentRadius));
                }
            }
        }

        #endregion
    }
}
