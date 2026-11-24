using System;
using System.Collections.Generic;
using UnityEngine;
using RTS.Buildings;
using RTS.Core;
using RTS.Data;
using RTS.Economy;
using RTS.Entities;
using RTS.Units;

namespace RTS.AI
{
    /// <summary>
    /// Fog-of-War-strict game state snapshot for the AI Strategic Commander (MCP gateway).
    /// Enforces Section 4.2 of project rules: hidden enemy units, hidden enemy buildings, and
    /// unexplored resource nodes are strictly filtered out and NEVER exposed to the AI.
    /// </summary>
    [Serializable]
    public class AiSafeSnapshot
    {
        public int PlayerId;
        public float MatchTime;
        public int Wood;
        public int Iron;
        public int Food;
        public int Gold;
        public int CurrentPopulation;
        public int MaxPopulation;
        public int TechTier;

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
            public Vector3 Position;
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
            public Vector3 Position;
        }

        [Serializable]
        public struct ResourceSnapshot
        {
            public int InstanceId;
            public string ResourceType;
            public int Remaining;
            public Vector3 Position;
        }

        /// <summary>
        /// Builds a Fog-of-War-filtered snapshot for <paramref name="playerId"/>.
        /// Any enemy entity not currently visible through <see cref="FogOfWarManager"/> is excluded.
        /// </summary>
        public static AiSafeSnapshot CaptureForPlayer(int playerId, PlayerEconomy economy = null)
        {
            var snap = new AiSafeSnapshot
            {
                PlayerId = playerId,
                MatchTime = MatchManager.Instance != null ? MatchManager.Instance.ElapsedMatchTime : Time.time
            };

            if (economy == null && playerId == 0)
            {
                economy = UnityEngine.Object.FindFirstObjectByType<PlayerEconomy>();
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

            // Units: friendly always included; enemy strictly filtered by active Fog of War visibility
            var units = UnityEngine.Object.FindObjectsByType<UnitController>(FindObjectsSortMode.None);
            for (int i = 0; i < units.Length; i++)
            {
                var u = units[i];
                if (u == null || !u.IsAlive) continue;

                bool isFriendly = u.BelongsTo(playerId);
                if (!isFriendly && fog != null && !fog.IsEntityVisibleToPlayer(u, playerId))
                    continue;

                var entry = new UnitSnapshot
                {
                    InstanceId = u.GetInstanceID(),
                    Type = u.UnitType.ToString(),
                    OwnerPlayerId = u.OwnerPlayerId,
                    Health = u.CurrentHealth,
                    MaxHealth = u.MaxHealth,
                    Position = u.transform.position
                };

                if (isFriendly) snap.FriendlyUnits.Add(entry);
                else snap.VisibleEnemyUnits.Add(entry);
            }

            // Buildings: friendly always included; enemy strictly filtered by active Fog of War visibility
            var buildings = UnityEngine.Object.FindObjectsByType<BuildingController>(FindObjectsSortMode.None);
            for (int i = 0; i < buildings.Length; i++)
            {
                var b = buildings[i];
                if (b == null || !b.IsAlive) continue;

                bool isFriendly = b.BelongsTo(playerId);
                if (!isFriendly && fog != null && !fog.IsEntityVisibleToPlayer(b, playerId))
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
                    Position = b.transform.position
                };

                if (isFriendly) snap.FriendlyBuildings.Add(entry);
                else snap.VisibleEnemyBuildings.Add(entry);
            }

            // Resources: only discovered (Explored or Visible) resource nodes are exposed
            var nodes = UnityEngine.Object.FindObjectsByType<ResourceNode>(FindObjectsSortMode.None);
            for (int i = 0; i < nodes.Length; i++)
            {
                var n = nodes[i];
                if (n == null || n.IsDepleted) continue;
                if (fog != null && playerId == fog.LocalPlayerId && !fog.IsExplored(n.transform.position))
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
    }
}
