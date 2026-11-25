using UnityEngine;
using System;
using RTS.Core;
using RTS.Networking;

namespace RTS.Entities
{
    /// <summary>
    /// Base class for all RTS entities (units and buildings).
    /// Handles health, damage, and destruction.
    /// </summary>
    public abstract class RtsEntity : MonoBehaviour
    {
        [Header("Entity Stats")]
        [SerializeField] protected int maxHealth = 100;
        [SerializeField] protected int currentHealth = 100;

        [Header("Ownership")]
        [SerializeField] protected int ownerPlayerId = -1;

        // Events
        public event Action<int, int> OnHealthChanged; // (current, max)
        public event Action<RtsEntity> OnDestroyed;

        // Properties
        public int MaxHealth => maxHealth;
        public int CurrentHealth => currentHealth;
        public bool IsAlive => currentHealth > 0;
        public int OwnerPlayerId => ownerPlayerId;
        public float HealthPercentage => maxHealth > 0 ? (float)currentHealth / maxHealth : 0f;

        /// <summary>
        /// Initialize the entity with max health and owner.
        /// </summary>
        public virtual void Initialize(int health, int playerId)
        {
            maxHealth = health;
            currentHealth = health;
            ownerPlayerId = playerId;
            OnHealthChanged?.Invoke(currentHealth, maxHealth);
        }

        /// <summary>
        /// Apply damage to this entity (authoritative Host / offline only).
        /// </summary>
        public virtual void TakeDamage(int damage, RtsEntity attacker = null)
        {
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative) return;
            if (!IsAlive) return;
            if (damage <= 0) return;

            currentHealth -= damage;
            currentHealth = Mathf.Max(0, currentHealth);

            OnHealthChanged?.Invoke(currentHealth, maxHealth);

            if (currentHealth <= 0)
            {
                Die();
            }
        }

        /// <summary>
        /// Heal this entity (authoritative Host / offline only).
        /// </summary>
        public virtual void Heal(int amount)
        {
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative) return;
            if (!IsAlive) return;
            if (amount <= 0) return;

            currentHealth += amount;
            currentHealth = Mathf.Min(currentHealth, maxHealth);

            OnHealthChanged?.Invoke(currentHealth, maxHealth);
        }

        /// <summary>
        /// Set health to a specific value (authoritative Host / offline only).
        /// </summary>
        public virtual void SetHealth(int health)
        {
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative) return;
            bool wasAlive = IsAlive;
            currentHealth = Mathf.Clamp(health, 0, maxHealth);
            OnHealthChanged?.Invoke(currentHealth, maxHealth);

            if (currentHealth <= 0 && wasAlive)
            {
                Die();
            }
        }

        /// <summary>
        /// Applies authoritative health and owner values synced over Photon Fusion (client-side mirror).
        /// </summary>
        public virtual void ApplyNetworkEntityState(int netCurrentHealth, int netMaxHealth, int netOwnerPlayerId)
        {
            bool changed = currentHealth != netCurrentHealth || maxHealth != netMaxHealth;
            maxHealth = Mathf.Max(1, netMaxHealth);
            currentHealth = Mathf.Clamp(netCurrentHealth, 0, maxHealth);
            ownerPlayerId = netOwnerPlayerId;

            if (changed)
            {
                OnHealthChanged?.Invoke(currentHealth, maxHealth);
            }
        }

        /// <summary>
        /// Change max health (e.g. on building upgrade), preserving the current health ratio.
        /// </summary>
        protected void SetMaxHealth(int newMax)
        {
            newMax = Mathf.Max(1, newMax);
            float ratio = HealthPercentage;
            maxHealth = newMax;
            currentHealth = Mathf.Clamp(Mathf.RoundToInt(newMax * ratio), 1, newMax);
            OnHealthChanged?.Invoke(currentHealth, maxHealth);
        }

        /// <summary>
        /// Handle entity death.
        /// </summary>
        protected virtual void Die()
        {
            OnDestroyed?.Invoke(this);
            // Subclasses should override to handle cleanup (remove from lists, play effects, etc.)
        }

        /// <summary>
        /// Check if this entity belongs to the specified player.
        /// </summary>
        public bool BelongsTo(int playerId)
        {
            return ownerPlayerId == playerId;
        }

        /// <summary>
        /// Check if this entity is an enemy of the specified player.
        /// </summary>
        public bool IsEnemyOf(int playerId)
        {
            return ownerPlayerId != playerId && ownerPlayerId != -1;
        }

        #region Unity Lifecycle

        protected virtual void Awake()
        {
            currentHealth = maxHealth;
        }

        protected virtual void OnEnable()
        {
            EntityRegistry.RegisterEntity(this);
        }

        protected virtual void OnDisable()
        {
            EntityRegistry.UnregisterEntity(this);
        }

        protected virtual void OnDestroy()
        {
            EntityRegistry.UnregisterEntity(this);
            // Clean up event listeners
            OnHealthChanged = null;
            OnDestroyed = null;
        }

        #endregion

        #region Debug

        protected virtual void OnValidate()
        {
            if (maxHealth < 1) maxHealth = 1;
            if (currentHealth > maxHealth) currentHealth = maxHealth;
            if (currentHealth < 0) currentHealth = 0;
        }

        #endregion
    }
}
