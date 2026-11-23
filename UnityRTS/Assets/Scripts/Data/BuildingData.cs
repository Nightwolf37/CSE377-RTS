using UnityEngine;
using RTS.Economy;

namespace RTS.Data
{
    /// <summary>
    /// ScriptableObject defining building stats and properties.
    /// Each tier of a building is its own asset (e.g. TownCenter_T1, TownCenter_T2);
    /// T1 points at T2 through <see cref="UpgradeTarget"/>.
    /// </summary>
    [CreateAssetMenu(fileName = "New Building", menuName = "RTS/Building Data", order = 2)]
    public class BuildingData : ScriptableObject
    {
        [Header("Basic Info")]
        public string BuildingName = "New Building";
        public BuildingType Type = BuildingType.House;

        [Tooltip("This building's own tier (Town Center T1 = 1, T2 = 2)")]
        public int Tier = 1;

        [Header("Stats")]
        public int MaxHealth = 500;

        [Header("Cost & Requirements")]
        [Tooltip("Cost to construct. For a T2 asset this is also the cost of upgrading T1 -> T2.")]
        public ResourceCost Cost = new ResourceCost();

        [Tooltip("Player tech tier required to build this")]
        public int RequiredTier = 1;

        [Tooltip("Seconds to construct, or to upgrade INTO this asset")]
        public float BuildTime = 15f;

        [Header("Upgrade")]
        [Tooltip("Next-tier asset this building upgrades into (leave empty if none)")]
        public BuildingData UpgradeTarget;

        [Header("Functionality")]
        [Tooltip("Population bonus provided (e.g., House = +5)")]
        public int PopulationBonus = 0;

        [Tooltip("Max worker slots (e.g., Farm = 4)")]
        public int MaxWorkerSlots = 0;

        [Tooltip("Units this building can train at this tier")]
        public UnitData[] TrainableUnits;

        [Tooltip("Maximum number of units allowed in this building's training queue (0 = unlimited)")]
        public int MaxProductionQueue = 10;

        [Tooltip("If true, training a unit despawns an existing worker (preserving total population)")]
        public bool RequiresWorkerToTrain = false;

        [Header("Visuals")]
        public GameObject Prefab;
        public Sprite Icon;

        public bool CanTrainUnits => TrainableUnits != null && TrainableUnits.Length > 0;
        public bool ProvidesPopulation => PopulationBonus > 0;
        public bool IsResourceProducer => MaxWorkerSlots > 0;
        public bool CanUpgrade => UpgradeTarget != null;

        private void OnValidate()
        {
            if (MaxHealth < 1) MaxHealth = 1;
            if (PopulationBonus < 0) PopulationBonus = 0;
            if (MaxWorkerSlots < 0) MaxWorkerSlots = 0;
            if (RequiredTier < 1) RequiredTier = 1;
            if (Tier < 1) Tier = 1;
            if (BuildTime < 0f) BuildTime = 0f;
        }
    }

    public enum BuildingType
    {
        TownCenter,
        House,
        Farm,
        Barracks,
        Stables,
        Engineer
    }
}
