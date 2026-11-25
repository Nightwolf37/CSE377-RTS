using System;
using UnityEngine;
using RTS.Data;

namespace RTS.Networking
{
    /// <summary>
    /// Shared asset registry mapping UnitType / (BuildingType, Tier) enums to their ScriptableObject
    /// definitions and Fusion network prefabs. Enables compact enum-based RPCs and deterministic client
    /// initialization without sending ScriptableObject references over the network.
    /// </summary>
    [CreateAssetMenu(fileName = "RtsNetworkCatalog", menuName = "RTS/Network Catalog", order = 10)]
    public class RtsNetworkCatalog : ScriptableObject
    {
        [Header("Fusion Core Prefabs")]
        public GameObject MatchControllerPrefab;
        public GameObject PlayerStatePrefab;

        [Header("Town Center Team Prefabs (Optional Visual Variants)")]
        public GameObject TownCenterP0Prefab;
        public GameObject TownCenterP1Prefab;

        [Header("Unit & Building Data Assets")]
        public UnitData[] Units;
        public BuildingData[] Buildings;

        public UnitData GetUnitData(UnitType type)
        {
            if (Units == null) return null;
            for (int i = 0; i < Units.Length; i++)
            {
                if (Units[i] != null && Units[i].Type == type)
                {
                    return Units[i];
                }
            }
            return null;
        }

        public BuildingData GetBuildingData(BuildingType type, int tier = 1)
        {
            if (Buildings == null) return null;

            BuildingData fallback = null;
            for (int i = 0; i < Buildings.Length; i++)
            {
                var b = Buildings[i];
                if (b == null || b.Type != type) continue;
                if (b.Tier == tier) return b;
                if (fallback == null) fallback = b;
            }
            return fallback;
        }

        public GameObject GetBuildingPrefab(BuildingData data, int ownerPlayerId)
        {
            if (data == null) return null;
            if (data.Type == BuildingType.TownCenter && data.Tier == 1)
            {
                if (ownerPlayerId == 0 && TownCenterP0Prefab != null) return TownCenterP0Prefab;
                if (ownerPlayerId == 1 && TownCenterP1Prefab != null) return TownCenterP1Prefab;
            }
            return data.Prefab;
        }
    }
}
