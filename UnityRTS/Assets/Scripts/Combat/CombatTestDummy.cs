using UnityEngine;
using RTS.Data;
using RTS.Entities;

namespace RTS.Combat
{
    /// <summary>
    /// Enemy training target for testing melee, ranged, counter-multiplier (e.g. Spearman vs Cavalry),
    /// splash damage (Catapult), and building-bonus siege attacks (Trebuchet).
    /// Flashes white/red on hit and tracks the last damage taken for UI feedback.
    /// </summary>
    public class CombatTestDummy : RtsEntity
    {
        [Header("Dummy Configuration")]
        [SerializeField] private string dummyLabel = "Test Dummy";
        [Tooltip("If true, counter modifiers (e.g. Spearman 3x vs Cavalry) treat this dummy as SimulatedUnitType.")]
        [SerializeField] private bool simulateUnitType = false;
        [SerializeField] private UnitType simulatedUnitType = UnitType.Swordsman;
        [Tooltip("If true, building damage multipliers (e.g. Trebuchet) apply to this dummy.")]
        [SerializeField] private bool simulateBuilding = false;
        [Tooltip("Optional: automatically restore to full HP if undamaged for this many seconds (0 = never).")]
        [SerializeField] private float autoResetDelay = 0f;

        private Renderer[] renderers;
        private Color[] baseColors;
        private float flashTimer = 0f;
        private float lastHitTime = -100f;
        private int lastDamageTaken = 0;
        private string lastAttackerName = "";

        public string DummyLabel => dummyLabel;
        public bool SimulateUnitType => simulateUnitType;
        public UnitType SimulatedUnitType => simulatedUnitType;
        public bool SimulateBuilding => simulateBuilding;
        public int LastDamageTaken => lastDamageTaken;
        public string LastAttackerName => lastAttackerName;
        public float TimeSinceLastHit => Time.time - lastHitTime;

        protected override void Awake()
        {
            // Default to enemy team (playerId = 1) so player 0 units treat it as an enemy
            if (ownerPlayerId < 0) ownerPlayerId = 1;
            base.Awake();
            CacheRenderers();
        }

        public void Configure(
            string label,
            int health,
            int teamPlayerId = 1,
            bool actAsUnit = false,
            UnitType unitType = UnitType.Swordsman,
            bool actAsBuilding = false)
        {
            dummyLabel = label;
            simulateUnitType = actAsUnit;
            simulatedUnitType = unitType;
            simulateBuilding = actAsBuilding;
            Initialize(health, teamPlayerId);
        }

        public override void TakeDamage(int damage, RtsEntity attacker = null)
        {
            if (!IsAlive || damage <= 0) return;

            lastDamageTaken = damage;
            lastHitTime = Time.time;
            lastAttackerName = attacker != null ? attacker.name : "Unknown";
            TriggerHitFlash();

            base.TakeDamage(damage, attacker);
        }

        private void Update()
        {
            if (flashTimer > 0f)
            {
                flashTimer -= Time.deltaTime;
                if (flashTimer <= 0f) RestoreColors();
            }

            if (autoResetDelay > 0f && IsAlive && currentHealth < maxHealth && Time.time - lastHitTime >= autoResetDelay)
            {
                SetHealth(maxHealth);
            }
        }

        protected override void Die()
        {
            base.Die();
            Destroy(gameObject, 0.25f);
        }

        private void CacheRenderers()
        {
            renderers = GetComponentsInChildren<Renderer>();
            baseColors = new Color[renderers.Length];
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] != null) baseColors[i] = renderers[i].material.color;
            }
        }

        private void TriggerHitFlash()
        {
            if (renderers == null || renderers.Length == 0) CacheRenderers();
            flashTimer = 0.14f;
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] != null) renderers[i].material.color = Color.white;
            }
        }

        private void RestoreColors()
        {
            if (renderers == null) return;
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] != null) renderers[i].material.color = baseColors[i];
            }
        }
    }
}
