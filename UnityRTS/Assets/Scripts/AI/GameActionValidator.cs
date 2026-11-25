using System;
using System.Collections.Generic;
using UnityEngine;
using RTS.Buildings;
using RTS.Core;
using RTS.Data;
using RTS.Economy;
using RTS.Entities;
using RTS.Networking;
using RTS.Units;

namespace RTS.AI
{
    public enum AiActionType
    {
        TrainUnit,
        PlaceBuilding,
        UpgradeBuilding,
        MoveUnits,
        AttackTarget,
        AssignWorkersToResource,
        AssignWorkersToFarm,
        StopUnits
    }

    [Serializable]
    public class AiAction
    {
        public AiActionType Type;
        public UnitType UnitType;
        public BuildingType BuildingType;
        public ResourceType ResourceType;
        public Vector3 TargetPosition;
        public int TargetEntityInstanceId;
        public List<int> UnitInstanceIds = new List<int>();
    }

    [Serializable]
    public class ActionPlan
    {
        public string PlanId;
        public int PlayerId;
        public string Summary;
        public List<AiAction> Actions = new List<AiAction>();
    }

    /// <summary>
    /// Deterministic validator & executor for AI Strategic Commander ActionPlans (Sections 4.1 & 4.2).
    /// - Re-checks resources, population, tech tier, and entity ownership right before execution.
    /// - Executes approved plans strictly through <see cref="RtsCommandRouter"/> so AI commands pass
    ///   through the exact same Photon Fusion authoritative logic as human player commands.
    /// </summary>
    public static class GameActionValidator
    {
        public static bool ValidatePlan(ActionPlan plan, out string failureReason)
        {
            failureReason = null;
            if (plan == null || plan.Actions == null || plan.Actions.Count == 0)
            {
                failureReason = "ActionPlan is empty";
                return false;
            }

            var economy = PlayerEconomy.GetForPlayer(plan.PlayerId);
            if (economy == null)
            {
                failureReason = $"No PlayerEconomy found for player {plan.PlayerId}";
                return false;
            }

            int projectedWood = economy.GetResource(ResourceType.Wood);
            int projectedIron = economy.GetResource(ResourceType.Iron);
            int projectedFood = economy.GetResource(ResourceType.Food);
            int projectedGold = economy.GetResource(ResourceType.Gold);
            int projectedPop = economy.CurrentPopulation;
            int maxPop = economy.MaxPopulation;
            int techTier = economy.TechTier;

            var catalog = RtsNetworkSession.Instance != null ? RtsNetworkSession.Instance.Catalog : null;

            for (int i = 0; i < plan.Actions.Count; i++)
            {
                var action = plan.Actions[i];
                switch (action.Type)
                {
                    case AiActionType.TrainUnit:
                    {
                        UnitData uData = catalog != null ? catalog.GetUnitData(action.UnitType) : null;
                        if (uData == null) continue;
                        if (techTier < uData.RequiredTier)
                        {
                            failureReason = $"Action {i}: {uData.UnitName} requires Tech Tier {uData.RequiredTier}";
                            return false;
                        }
                        if (!CheckAndDeduct(ref projectedWood, ref projectedIron, ref projectedFood, ref projectedGold, uData.Cost))
                        {
                            failureReason = $"Action {i}: insufficient resources for {uData.UnitName}";
                            return false;
                        }
                        if (action.UnitType == UnitType.Worker && projectedPop + uData.PopulationCost > maxPop)
                        {
                            failureReason = $"Action {i}: population cap reached ({projectedPop}/{maxPop})";
                            return false;
                        }
                        if (action.UnitType == UnitType.Worker) projectedPop += uData.PopulationCost;
                        break;
                    }
                    case AiActionType.PlaceBuilding:
                    {
                        BuildingData bData = catalog != null ? catalog.GetBuildingData(action.BuildingType, 1) : null;
                        if (bData == null) continue;
                        if (techTier < bData.RequiredTier)
                        {
                            failureReason = $"Action {i}: {bData.BuildingName} requires Tech Tier {bData.RequiredTier}";
                            return false;
                        }
                        if (!CheckAndDeduct(ref projectedWood, ref projectedIron, ref projectedFood, ref projectedGold, bData.Cost))
                        {
                            failureReason = $"Action {i}: insufficient resources for {bData.BuildingName}";
                            return false;
                        }
                        break;
                    }
                }
            }

            return true;
        }

        /// <summary>
        /// Validates and executes an approved ActionPlan through the unified authoritative RtsCommandRouter.
        /// </summary>
        public static bool ExecuteApprovedPlan(ActionPlan plan, out List<string> results)
        {
            results = new List<string>();
            if (!ValidatePlan(plan, out string reason))
            {
                results.Add($"Validation failed: {reason}");
                return false;
            }

            var catalog = RtsNetworkSession.Instance != null ? RtsNetworkSession.Instance.Catalog : null;
            bool allOk = true;

            for (int i = 0; i < plan.Actions.Count; i++)
            {
                var action = plan.Actions[i];
                string msg = "";
                bool ok = false;

                switch (action.Type)
                {
                    case AiActionType.TrainUnit:
                    {
                        var building = FindTrainerBuilding(plan.PlayerId, action.UnitType);
                        UnitData uData = catalog != null ? catalog.GetUnitData(action.UnitType) : null;
                        if (building != null && uData != null)
                            ok = RtsCommandRouter.RequestTrainUnit(plan.PlayerId, building, uData, out msg);
                        else
                            msg = $"No operational building can train {action.UnitType}";
                        break;
                    }
                    case AiActionType.PlaceBuilding:
                    {
                        BuildingData bData = catalog != null ? catalog.GetBuildingData(action.BuildingType, 1) : null;
                        if (bData != null)
                            ok = RtsCommandRouter.RequestPlaceBuilding(plan.PlayerId, bData, action.TargetPosition, Quaternion.identity, out msg);
                        else
                            msg = $"BuildingData missing for {action.BuildingType}";
                        break;
                    }
                    case AiActionType.UpgradeBuilding:
                    {
                        var building = FindUpgradeableBuilding(plan.PlayerId, action.BuildingType);
                        if (building != null)
                            ok = RtsCommandRouter.RequestUpgradeBuilding(plan.PlayerId, building, out msg);
                        else
                            msg = $"No upgradeable {action.BuildingType} found";
                        break;
                    }
                    case AiActionType.MoveUnits:
                    {
                        var units = ResolveUnits(plan.PlayerId, action.UnitInstanceIds);
                        ok = RtsCommandRouter.RequestMoveUnits(plan.PlayerId, units, action.TargetPosition, Vector3.forward, 5, false, out msg);
                        break;
                    }
                    case AiActionType.AttackTarget:
                    {
                        var units = ResolveUnits(plan.PlayerId, action.UnitInstanceIds);
                        var target = FindEntityByInstanceId(action.TargetEntityInstanceId);
                        ok = RtsCommandRouter.RequestAttackTarget(plan.PlayerId, units, target, out msg);
                        break;
                    }
                    case AiActionType.AssignWorkersToResource:
                    {
                        var units = ResolveUnits(plan.PlayerId, action.UnitInstanceIds);
                        ok = RtsCommandRouter.RequestAssignToNearestResource(plan.PlayerId, units, action.ResourceType, out msg);
                        break;
                    }
                    case AiActionType.AssignWorkersToFarm:
                    {
                        var units = ResolveUnits(plan.PlayerId, action.UnitInstanceIds);
                        ok = RtsCommandRouter.RequestAssignToNearestFarm(plan.PlayerId, units, out msg);
                        break;
                    }
                    case AiActionType.StopUnits:
                    {
                        var units = ResolveUnits(plan.PlayerId, action.UnitInstanceIds);
                        ok = RtsCommandRouter.RequestStopUnits(plan.PlayerId, units, out msg);
                        break;
                    }
                }

                results.Add(msg);
                if (!ok) allOk = false;
            }

            return allOk;
        }

        private static bool CheckAndDeduct(ref int w, ref int i, ref int f, ref int g, ResourceCost cost)
        {
            if (cost == null) return true;
            if (w < cost.Wood || i < cost.Iron || f < cost.Food || g < cost.Gold) return false;
            w -= cost.Wood;
            i -= cost.Iron;
            f -= cost.Food;
            g -= cost.Gold;
            return true;
        }

        private static BuildingController FindTrainerBuilding(int playerId, UnitType unitType)
        {
            var buildings = EntityRegistry.AllBuildings;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b == null || !b.IsAlive || !b.CanTrainUnits || !b.BelongsTo(playerId)) continue;
                var trainable = b.BuildingData?.TrainableUnits;
                if (trainable == null) continue;
                for (int t = 0; t < trainable.Length; t++)
                {
                    if (trainable[t] != null && trainable[t].Type == unitType) return b;
                }
            }
            return null;
        }

        private static BuildingController FindUpgradeableBuilding(int playerId, BuildingType buildingType)
        {
            var buildings = EntityRegistry.AllBuildings;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b != null && b.IsAlive && b.IsConstructed && !b.IsUpgrading &&
                    b.BelongsTo(playerId) && b.BuildingType == buildingType && b.UpgradeTarget != null)
                {
                    return b;
                }
            }
            return null;
        }

        private static List<UnitController> ResolveUnits(int playerId, List<int> ids)
        {
            var result = new List<UnitController>();
            var all = EntityRegistry.AllUnits;
            if (ids == null || ids.Count == 0)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    if (all[i] != null && all[i].IsAlive && all[i].BelongsTo(playerId)) result.Add(all[i]);
                }
                return result;
            }

            var idSet = new HashSet<int>(ids);
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] != null && all[i].IsAlive && all[i].BelongsTo(playerId) && idSet.Contains(all[i].GetInstanceID()))
                {
                    result.Add(all[i]);
                }
            }
            return result;
        }

        private static RtsEntity FindEntityByInstanceId(int instanceId)
        {
            var all = EntityRegistry.AllEntities;
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] != null && all[i].GetInstanceID() == instanceId) return all[i];
            }
            return null;
        }
    }
}
