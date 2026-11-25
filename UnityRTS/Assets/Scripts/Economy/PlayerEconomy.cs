using UnityEngine;
using System;
using System.Collections.Generic;

namespace RTS.Economy
{
    /// <summary>
    /// Manages a player's economy: resources, population, and tech tier.
    /// Supports one authoritative PlayerEconomy per player slot (Player 0 = Host, Player 1 = Client),
    /// synchronized via Photon Fusion NetworkPlayerState.
    /// </summary>
    public class PlayerEconomy : MonoBehaviour
    {
        private static readonly Dictionary<int, PlayerEconomy> EconomiesByPlayer = new Dictionary<int, PlayerEconomy>();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticRegistry()
        {
            EconomiesByPlayer.Clear();
        }

        public static PlayerEconomy GetForPlayer(int playerId)
        {
            if (EconomiesByPlayer.TryGetValue(playerId, out var econ) && econ != null)
                return econ;

            // Fallback scan in case a scene-placed PlayerEconomy hasn't registered yet
            var all = FindObjectsByType<PlayerEconomy>(FindObjectsSortMode.None);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != null && all[i].ownerPlayerId == playerId)
                {
                    EconomiesByPlayer[playerId] = all[i];
                    return all[i];
                }
            }

            if (playerId == 0 && all.Length > 0)
            {
                return all[0];
            }

            return null;
        }

        [Header("Ownership")]
        [SerializeField] private int ownerPlayerId = 0;

        [Header("Resources")]
        [SerializeField] private int wood = 200;
        [SerializeField] private int iron = 100;
        [SerializeField] private int food = 150;
        [SerializeField] private int gold = 0;

        [Header("Population")]
        [SerializeField] private int currentPopulation = 0;
        [SerializeField] private int maxPopulation = 5;

        [Header("Tech")]
        [SerializeField] private int techTier = 1;

        public int OwnerPlayerId => ownerPlayerId;

        /// <summary>Highest Town Center tier this player has reached.</summary>
        public int TechTier => techTier;
        public void SetTechTier(int tier) { techTier = Mathf.Max(techTier, tier); }

        public void SetOwnerPlayerId(int playerId)
        {
            if (EconomiesByPlayer.TryGetValue(ownerPlayerId, out var existing) && existing == this)
            {
                EconomiesByPlayer.Remove(ownerPlayerId);
            }
            ownerPlayerId = playerId;
            EconomiesByPlayer[ownerPlayerId] = this;
        }

        private void OnEnable()
        {
            EconomiesByPlayer[ownerPlayerId] = this;
        }

        private void OnDisable()
        {
            if (EconomiesByPlayer.TryGetValue(ownerPlayerId, out var existing) && existing == this)
            {
                EconomiesByPlayer.Remove(ownerPlayerId);
            }
        }

        private void OnDestroy()
        {
            if (EconomiesByPlayer.TryGetValue(ownerPlayerId, out var existing) && existing == this)
            {
                EconomiesByPlayer.Remove(ownerPlayerId);
            }
        }

        /// <summary>
        /// Resets economy to clean match-start defaults (used when Host starts a multiplayer match).
        /// </summary>
        public void ResetToMatchDefaults(int startWood = 200, int startIron = 100, int startFood = 150, int startGold = 0, int startMaxPop = 5)
        {
            wood = startWood;
            iron = startIron;
            food = startFood;
            gold = startGold;
            currentPopulation = 0;
            maxPopulation = startMaxPop;
            techTier = 1;

            OnResourceChanged?.Invoke(ResourceType.Wood, wood);
            OnResourceChanged?.Invoke(ResourceType.Iron, iron);
            OnResourceChanged?.Invoke(ResourceType.Food, food);
            OnResourceChanged?.Invoke(ResourceType.Gold, gold);
            OnPopulationChanged?.Invoke(currentPopulation, maxPopulation);
        }

        /// <summary>
        /// Applies an authoritative snapshot received over Photon Fusion (client-side mirror only).
        /// </summary>
        public void ApplyNetworkSnapshot(int netWood, int netIron, int netFood, int netGold, int netCurPop, int netMaxPop, int netTechTier)
        {
            bool woodChanged = wood != netWood;
            bool ironChanged = iron != netIron;
            bool foodChanged = food != netFood;
            bool goldChanged = gold != netGold;
            bool popChanged = currentPopulation != netCurPop || maxPopulation != netMaxPop;

            wood = netWood;
            iron = netIron;
            food = netFood;
            gold = netGold;
            currentPopulation = netCurPop;
            maxPopulation = netMaxPop;
            techTier = netTechTier;

            if (woodChanged) OnResourceChanged?.Invoke(ResourceType.Wood, wood);
            if (ironChanged) OnResourceChanged?.Invoke(ResourceType.Iron, iron);
            if (foodChanged) OnResourceChanged?.Invoke(ResourceType.Food, food);
            if (goldChanged) OnResourceChanged?.Invoke(ResourceType.Gold, gold);
            if (popChanged) OnPopulationChanged?.Invoke(currentPopulation, maxPopulation);
        }

        // Events for UI updates
        public event Action<ResourceType, int> OnResourceChanged;
        public event Action<int, int> OnPopulationChanged;

        #region Resource Management

        public int GetResource(ResourceType type)
        {
            return type switch
            {
                ResourceType.Wood => wood,
                ResourceType.Iron => iron,
                ResourceType.Food => food,
                ResourceType.Gold => gold,
                _ => 0
            };
        }

        public void AddResource(ResourceType type, int amount)
        {
            if (amount <= 0) return;

            switch (type)
            {
                case ResourceType.Wood:
                    wood += amount;
                    break;
                case ResourceType.Iron:
                    iron += amount;
                    break;
                case ResourceType.Food:
                    food += amount;
                    break;
                case ResourceType.Gold:
                    gold += amount;
                    break;
            }

            OnResourceChanged?.Invoke(type, GetResource(type));
        }

        public bool SpendResource(ResourceType type, int amount)
        {
            if (amount <= 0) return true;
            if (GetResource(type) < amount) return false;

            switch (type)
            {
                case ResourceType.Wood:
                    wood -= amount;
                    break;
                case ResourceType.Iron:
                    iron -= amount;
                    break;
                case ResourceType.Food:
                    food -= amount;
                    break;
                case ResourceType.Gold:
                    gold -= amount;
                    break;
            }

            OnResourceChanged?.Invoke(type, GetResource(type));
            return true;
        }

        public bool CanAfford(ResourceCost cost)
        {
            if (cost == null) return true;

            return wood >= cost.Wood &&
                   iron >= cost.Iron &&
                   food >= cost.Food &&
                   gold >= cost.Gold;
        }

        public void AddResources(ResourceCost cost)
        {
            if (cost == null) return;
            AddResource(ResourceType.Wood, cost.Wood);
            AddResource(ResourceType.Iron, cost.Iron);
            AddResource(ResourceType.Food, cost.Food);
            AddResource(ResourceType.Gold, cost.Gold);
        }

        public bool SpendResources(ResourceCost cost)
        {
            if (!CanAfford(cost)) return false;

            if (cost.Wood > 0) SpendResource(ResourceType.Wood, cost.Wood);
            if (cost.Iron > 0) SpendResource(ResourceType.Iron, cost.Iron);
            if (cost.Food > 0) SpendResource(ResourceType.Food, cost.Food);
            if (cost.Gold > 0) SpendResource(ResourceType.Gold, cost.Gold);

            return true;
        }

        #endregion

        #region Population Management

        public int CurrentPopulation => currentPopulation;
        public int MaxPopulation => maxPopulation;
        public bool HasPopulationSpace => currentPopulation < maxPopulation;

        public bool CanAddPopulation(int amount)
        {
            return currentPopulation + amount <= maxPopulation;
        }

        public bool AddPopulation(int amount)
        {
            if (!CanAddPopulation(amount)) return false;

            currentPopulation += amount;
            OnPopulationChanged?.Invoke(currentPopulation, maxPopulation);
            return true;
        }

        public void RemovePopulation(int amount)
        {
            currentPopulation = Mathf.Max(0, currentPopulation - amount);
            OnPopulationChanged?.Invoke(currentPopulation, maxPopulation);
        }

        public void IncreaseMaxPopulation(int amount)
        {
            maxPopulation += amount;
            OnPopulationChanged?.Invoke(currentPopulation, maxPopulation);
        }

        public void DecreaseMaxPopulation(int amount)
        {
            maxPopulation = Mathf.Max(0, maxPopulation - amount);
            OnPopulationChanged?.Invoke(currentPopulation, maxPopulation);
        }

        #endregion

        #region Debug & Utility

        public void SetResource(ResourceType type, int amount)
        {
            switch (type)
            {
                case ResourceType.Wood:
                    wood = amount;
                    break;
                case ResourceType.Iron:
                    iron = amount;
                    break;
                case ResourceType.Food:
                    food = amount;
                    break;
                case ResourceType.Gold:
                    gold = amount;
                    break;
            }

            OnResourceChanged?.Invoke(type, amount);
        }

        #endregion
    }

    /// <summary>
    /// Represents resource types in the game.
    /// </summary>
    public enum ResourceType
    {
        Wood,
        Iron,
        Food,
        Gold
    }

    /// <summary>
    /// Serializable resource cost structure.
    /// </summary>
    [System.Serializable]
    public class ResourceCost
    {
        public int Wood;
        public int Iron;
        public int Food;
        public int Gold;

        public ResourceCost(int wood = 0, int iron = 0, int food = 0, int gold = 0)
        {
            Wood = wood;
            Iron = iron;
            Food = food;
            Gold = gold;
        }

        public bool IsEmpty()
        {
            return Wood == 0 && Iron == 0 && Food == 0 && Gold == 0;
        }

        public override string ToString()
        {
            return $"Wood: {Wood}, Iron: {Iron}, Food: {Food}, Gold: {Gold}";
        }
    }
}
