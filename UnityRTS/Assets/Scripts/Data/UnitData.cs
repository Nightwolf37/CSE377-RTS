using UnityEngine;
using RTS.Economy;

namespace RTS.Data
{
    /// <summary>
    /// ScriptableObject defining unit stats and properties.
    /// Create instances via Create > RTS > Unit Data in the Unity Editor.
    /// </summary>
    [CreateAssetMenu(fileName = "New Unit", menuName = "RTS/Unit Data", order = 1)]
    public class UnitData : ScriptableObject
    {
        [Header("Basic Info")]
        [Tooltip("Display name of the unit")]
        public string UnitName = "New Unit";

        [Tooltip("Unit type identifier")]
        public UnitType Type = UnitType.Worker;

        [Header("Stats")]
        [Tooltip("Maximum health points")]
        public int MaxHealth = 50;

        [Tooltip("Damage dealt per attack")]
        public int Damage = 3;

        [Tooltip("Movement speed")]
        public float Speed = 4.0f;

        [Header("Cost & Requirements")]
        [Tooltip("Resource cost to train this unit")]
        public ResourceCost Cost;

        [Tooltip("Seconds to train this unit")]
        public float TrainTime = 10f;

        [Tooltip("Population space consumed by this unit")]
        public int PopulationCost = 1;

        [Tooltip("Number of existing workers despawned when training this unit at a military building (e.g. 1 Cavalry, 2 Catapult, 4 Trebuchet)")]
        public int WorkerCost = 1;

        [Tooltip("Required tech tier (1 = T1, 2 = T2)")]
        public int RequiredTier = 1;

        [Header("Combat")]
        [Tooltip("Maximum attack reach from unit center to target surface")]
        public float AttackRange = 1.8f;

        [Tooltip("Seconds between attacks")]
        public float AttackCooldown = 1.0f;

        [Tooltip("Proximity radius within which this unit automatically engages nearby enemies")]
        public float AggroRange = 8.0f;

        [Tooltip("Area-of-effect splash radius on impact (0 = single target, e.g. 3.2 for Catapult)")]
        public float SplashRadius = 0f;

        [Tooltip("Damage multiplier against buildings (e.g. 2.0 for Trebuchet)")]
        public float BuildingDamageMultiplier = 1.0f;

        [Tooltip("True for ranged units (Archer, Catapult, Trebuchet) that fire projectiles")]
        public bool IsRanged = false;

        [Tooltip("Projectile prefab spawned on attack for ranged units")]
        public GameObject ProjectilePrefab;

        [Tooltip("Flight speed of fired projectiles")]
        public float ProjectileSpeed = 18f;

        [Tooltip("Parabolic arc peak height of fired projectiles (higher for Catapult/Trebuchet)")]
        public float ProjectileArcHeight = 1.5f;

        [Header("Combat Modifiers")]
        [Tooltip("Special damage multiplier against specific unit types (e.g., Spearman vs Cavalry)")]
        public UnitCounterModifier[] CounterModifiers;

        [Header("Visuals & Audio")]
        [Tooltip("Prefab to instantiate for this unit")]
        public GameObject Prefab;

        [Tooltip("Icon for UI display")]
        public Sprite Icon;

        /// <summary>
        /// Calculate effective damage against a target unit type.
        /// </summary>
        public int GetEffectiveDamage(UnitType targetType)
        {
            if (CounterModifiers == null) return Damage;

            foreach (var modifier in CounterModifiers)
            {
                if (modifier.TargetType == targetType)
                {
                    return Mathf.RoundToInt(Damage * modifier.DamageMultiplier);
                }
            }

            return Damage;
        }

        /// <summary>
        /// Validate the data for completeness.
        /// </summary>
        private void OnValidate()
        {
            if (MaxHealth < 1) MaxHealth = 1;
            if (Damage < 0) Damage = 0;
            if (Speed < 0) Speed = 0;
            if (PopulationCost < 1) PopulationCost = 1;
            if (WorkerCost < 0) WorkerCost = 0;
            if (RequiredTier < 1) RequiredTier = 1;
            if (AttackRange < 0.5f) AttackRange = 0.5f;
            if (AttackCooldown < 0.1f) AttackCooldown = 0.1f;
            if (AggroRange < 0f) AggroRange = 0f;
            if (SplashRadius < 0f) SplashRadius = 0f;
            if (BuildingDamageMultiplier < 0.1f) BuildingDamageMultiplier = 0.1f;
            if (ProjectileSpeed < 1f) ProjectileSpeed = 1f;
            if (ProjectileArcHeight < 0f) ProjectileArcHeight = 0f;
        }
    }

    /// <summary>
    /// Unit type classifications for the game.
    /// </summary>
    public enum UnitType
    {
        Worker,
        Swordsman,
        Archer,
        Spearman,
        Cavalry,
        Catapult,
        Trebuchet
    }

    /// <summary>
    /// Defines damage multipliers for counter units.
    /// </summary>
    [System.Serializable]
    public class UnitCounterModifier
    {
        [Tooltip("The unit type this modifier applies to")]
        public UnitType TargetType;

        [Tooltip("Damage multiplier (e.g., 3.0 for 3x damage)")]
        public float DamageMultiplier = 1.0f;
    }
}
