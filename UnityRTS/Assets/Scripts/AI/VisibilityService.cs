using UnityEngine;
using RTS.Core;
using RTS.Economy;
using RTS.Entities;

namespace RTS.AI
{
    /// <summary>
    /// Fail-closed Fog-of-War visibility queries for AI snapshots and validation.
    /// - When <see cref="FogOfWarManager"/> is absent (<c>null</c>), enemy entities and
    ///   resource nodes are treated as NOT visible (fail-closed).
    /// - Resource node discovery is strictly filtered per <paramref name="playerId"/>
    ///   without bypassing non-local players.
    /// </summary>
    public static class VisibilityService
    {
        public static bool CanSeeEntity(RtsEntity entity, int playerId, FogOfWarManager fog)
        {
            if (entity == null || !entity.IsAlive) return false;
            if (entity.BelongsTo(playerId)) return true;
            if (fog == null) return false;

            return fog.IsEntityVisibleToPlayer(entity, playerId);
        }

        public static bool CanSeeResourceNode(ResourceNode node, int playerId, FogOfWarManager fog)
        {
            if (node == null || node.IsDepleted) return false;
            if (fog == null) return false;
            if (!fog.IsEnabled) return true;

            if (playerId == fog.LocalPlayerId)
            {
                return fog.IsExplored(node.transform.position);
            }

            return HasLiveVisionForPlayer(node.transform.position, playerId);
        }

        public static bool HasLiveVisionForPlayer(Vector3 worldPos, int playerId)
        {
            var buildings = EntityRegistry.AllBuildings;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b == null || !b.IsAlive || !b.IsReadyForVision || !b.BelongsTo(playerId))
                    continue;

                float range = FogOfWarManager.GetBuildingVisionRange(b);
                if (IsWithinRangeXZ(b.transform.position, worldPos, range))
                    return true;
            }

            var units = EntityRegistry.AllUnits;
            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u == null || !u.IsAlive || !u.BelongsTo(playerId))
                    continue;

                float range = FogOfWarManager.GetUnitVisionRange(u);
                if (IsWithinRangeXZ(u.transform.position, worldPos, range))
                    return true;
            }

            return false;
        }

        private static bool IsWithinRangeXZ(Vector3 origin, Vector3 target, float range)
        {
            float dx = origin.x - target.x;
            float dz = origin.z - target.z;
            return (dx * dx + dz * dz) <= (range * range);
        }
    }
}
