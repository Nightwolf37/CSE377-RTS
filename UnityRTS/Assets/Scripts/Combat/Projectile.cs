using UnityEngine;
using RTS.Buildings;
using RTS.Data;
using RTS.Entities;
using RTS.Units;

namespace RTS.Combat
{
    /// <summary>
    /// Parabolic projectile fired by ranged units (Archer Arrow, Catapult Rock, Trebuchet Stone).
    /// Supports both direct single-target hits and area-of-effect splash damage on impact.
    /// Does not rely on physics colliders so it never blocks unit movement or building placement.
    /// </summary>
    public class Projectile : MonoBehaviour
    {
        [Header("Flight Settings")]
        [SerializeField] private float speed = 18f;
        [SerializeField] private float arcHeight = 1.5f;
        [SerializeField] private bool spinInFlight = false;
        [SerializeField] private bool homeOntoMovingTarget = true;

        [Header("Impact Visual")]
        [SerializeField] private Color impactColor = new Color(1f, 0.55f, 0.15f, 0.85f);

        private RtsEntity attacker;
        private int attackerPlayerId;
        private RtsEntity primaryTarget;
        private int baseDamage;
        private float splashRadius;
        private float buildingDamageMultiplier;
        private UnitData attackerUnitData;

        private Vector3 startPos;
        private Vector3 targetPos;
        private float flightDuration;
        private float elapsed;
        private bool launched;
        private bool visualOnly;

        /// <summary>Launch this projectile from <paramref name="origin"/> toward <paramref name="target"/>.</summary>
        public void Launch(
            RtsEntity sourceAttacker,
            RtsEntity target,
            Vector3 origin,
            int damageAmount,
            float overrideSpeed,
            float overrideArcHeight,
            float splash,
            float buildingMult,
            UnitData sourceUnitData,
            bool isVisualOnly = false,
            Vector3? explicitFallbackTargetPos = null)
        {
            attacker = sourceAttacker;
            attackerPlayerId = sourceAttacker != null ? sourceAttacker.OwnerPlayerId : -1;
            primaryTarget = target;
            baseDamage = damageAmount;
            splashRadius = Mathf.Max(0f, splash);
            buildingDamageMultiplier = Mathf.Max(0.1f, buildingMult);
            attackerUnitData = sourceUnitData;
            visualOnly = isVisualOnly;

            if (overrideSpeed > 0f) speed = overrideSpeed;
            if (overrideArcHeight >= 0f) arcHeight = overrideArcHeight;

            startPos = origin;
            targetPos = target != null ? GetAimPoint(target, origin) : (explicitFallbackTargetPos ?? origin);
            transform.position = startPos;

            float dist = Vector3.Distance(startPos, targetPos);
            flightDuration = Mathf.Max(0.08f, dist / Mathf.Max(1f, speed));
            elapsed = 0f;
            launched = true;
        }

        private void Update()
        {
            if (!launched) return;

            // Track moving targets for arrows / light projectiles; siege stones aim at ground impact spot
            if (homeOntoMovingTarget && primaryTarget != null && primaryTarget.IsAlive)
            {
                targetPos = GetAimPoint(primaryTarget, targetPos);
            }

            elapsed += Time.deltaTime;
            float t = Mathf.Clamp01(elapsed / flightDuration);

            Vector3 prevPos = transform.position;
            Vector3 flatPos = Vector3.Lerp(startPos, targetPos, t);
            float parabola = 4f * arcHeight * t * (1f - t);
            Vector3 nextPos = flatPos + Vector3.up * parabola;
            transform.position = nextPos;

            if (spinInFlight)
            {
                transform.Rotate(360f * Time.deltaTime, 220f * Time.deltaTime, 0f, Space.Self);
            }
            else
            {
                Vector3 vel = nextPos - prevPos;
                if (vel.sqrMagnitude > 1e-6f)
                {
                    transform.rotation = Quaternion.LookRotation(vel.normalized);
                }
            }

            if (t >= 1f)
            {
                OnImpact();
            }
        }

        private void OnImpact()
        {
            launched = false;

            if (visualOnly)
            {
                if (splashRadius > 0.05f) SpawnImpactRing(targetPos, splashRadius);
                Destroy(gameObject);
                return;
            }

            if (splashRadius > 0.05f)
            {
                ApplySplashDamage(targetPos);
                SpawnImpactRing(targetPos, splashRadius);
            }
            else if (primaryTarget != null && primaryTarget.IsAlive)
            {
                int dmg = ComputeDamageAgainst(primaryTarget);
                primaryTarget.TakeDamage(dmg, attacker);
            }

            Destroy(gameObject);
        }

        private void ApplySplashDamage(Vector3 center)
        {
            float radiusSq = splashRadius * splashRadius;
            var entities = FindObjectsByType<RtsEntity>(FindObjectsSortMode.None);

            for (int i = 0; i < entities.Length; i++)
            {
                var entity = entities[i];
                if (entity == null || !entity.IsAlive) continue;
                if (attackerPlayerId >= 0 && !entity.IsEnemyOf(attackerPlayerId)) continue;

                // Measure horizontal distance to the entity's closest collider surface
                float dist = HorizontalDistanceToSurface(center, entity.gameObject);
                if (dist * dist > radiusSq) continue;

                // Slight edge falloff (100% at center/primary target, down to 60% at outer splash rim)
                float falloff = entity == primaryTarget
                    ? 1f
                    : Mathf.Lerp(1f, 0.6f, Mathf.Clamp01(dist / splashRadius));

                int dmg = Mathf.Max(1, Mathf.RoundToInt(ComputeDamageAgainst(entity) * falloff));
                entity.TakeDamage(dmg, attacker);
            }
        }

        private int ComputeDamageAgainst(RtsEntity target)
        {
            int dmg = baseDamage;

            if (attackerUnitData != null)
            {
                if (target is UnitController targetUnit)
                {
                    dmg = attackerUnitData.GetEffectiveDamage(targetUnit.UnitType);
                }
                else if (target is CombatTestDummy dummy && dummy.SimulateUnitType)
                {
                    dmg = attackerUnitData.GetEffectiveDamage(dummy.SimulatedUnitType);
                }
            }

            if (target is BuildingController || (target is CombatTestDummy bDummy && bDummy.SimulateBuilding))
            {
                dmg = Mathf.RoundToInt(dmg * buildingDamageMultiplier);
            }

            return Mathf.Max(1, dmg);
        }

        private void SpawnImpactRing(Vector3 center, float radius)
        {
            var fx = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            fx.name = "SplashImpactFX";
            Destroy(fx.GetComponent<Collider>());
            fx.transform.position = new Vector3(center.x, 0.06f, center.z);
            fx.transform.localScale = new Vector3(radius * 2f, 0.02f, radius * 2f);

            var rend = fx.GetComponent<Renderer>();
            if (rend != null)
            {
                rend.material.color = impactColor;
            }

            Destroy(fx, 0.28f);
        }

        private static Vector3 GetAimPoint(RtsEntity target, Vector3 fallback)
        {
            if (target == null) return fallback;
            var col = target.GetComponentInChildren<Collider>();
            return col != null ? col.bounds.center : target.transform.position + Vector3.up * 0.9f;
        }

        private static float HorizontalDistanceToSurface(Vector3 point, GameObject target)
        {
            float best = float.MaxValue;
            foreach (var col in target.GetComponentsInChildren<Collider>())
            {
                if (col == null || !col.enabled) continue;
                Vector3 closest = col.ClosestPoint(point);
                float dx = closest.x - point.x;
                float dz = closest.z - point.z;
                best = Mathf.Min(best, Mathf.Sqrt(dx * dx + dz * dz));
            }
            if (best == float.MaxValue)
            {
                float dx = target.transform.position.x - point.x;
                float dz = target.transform.position.z - point.z;
                best = Mathf.Sqrt(dx * dx + dz * dz);
            }
            return best;
        }
    }
}
