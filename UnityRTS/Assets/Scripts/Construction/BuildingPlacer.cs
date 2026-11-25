using UnityEngine;
using UnityEngine.InputSystem;
using RTS.Buildings;
using RTS.Core;
using RTS.Data;
using RTS.Economy;
using RTS.Networking;

namespace RTS.Construction
{
    /// <summary>
    /// Ghost-based building placement: start placement -> ghost follows the mouse on the ground
    /// (bottom of the model resting on y=0) -> confirm -> resources are spent and a construction
    /// site is spawned. The BuildingController then runs its own build timer.
    /// Assumes a flat ground at y = 0 for now.
    /// </summary>
    public class BuildingPlacer : MonoBehaviour
    {
        [SerializeField] private PlayerEconomy economy;
        [SerializeField] private Camera mainCamera;
        [Tooltip("Extra space required around the footprint")]
        [SerializeField] private float overlapMargin = 0.25f;

        private static readonly Color ValidColor = new Color(0.3f, 0.85f, 0.3f);
        private static readonly Color InvalidColor = new Color(0.9f, 0.25f, 0.25f);

        private BuildingData currentBuildingData;
        private GameObject ghost;
        private Renderer[] ghostRenderers;
        private float pivotToBottom;
        private Vector3 boundsCenterOffset;
        private Vector3 boundsExtents;
        private bool isPlacing;
        private bool isValidPlacement;
        private bool blockedByFogOfWar;
        private int localPlayerId = 0;

        public bool IsPlacing => isPlacing;
        public BuildingData CurrentBuildingData => currentBuildingData;

        /// <summary>Wire references from code (the placer is created at runtime).</summary>
        public void Configure(PlayerEconomy playerEconomy, Camera cam, int playerId = 0)
        {
            economy = playerEconomy;
            mainCamera = cam;
            localPlayerId = playerId;
        }

        public void SetLocalPlayer(int playerId, PlayerEconomy playerEconomy)
        {
            localPlayerId = playerId;
            if (playerEconomy != null) economy = playerEconomy;
            CancelPlacement();
        }

        private void Awake()
        {
            if (mainCamera == null) mainCamera = Camera.main;
            if (economy == null) economy = FindFirstObjectByType<PlayerEconomy>();
        }

        private void Update()
        {
            if (isPlacing) UpdateGhost();
        }

        /// <summary>Begin placing a building. Replaces any placement already in progress.</summary>
        public bool StartPlacement(BuildingData data, out string reason)
        {
            reason = null;
            if (data == null || data.Prefab == null) { reason = "Building has no prefab"; return false; }
            if (economy == null) { reason = "No PlayerEconomy"; return false; }
            if (economy.TechTier < data.RequiredTier) { reason = $"Requires Town Center tier {data.RequiredTier}"; return false; }
            if (!economy.CanAfford(data.Cost)) { reason = $"Can't afford {data.BuildingName} ({data.Cost})"; return false; }

            CancelPlacement();

            currentBuildingData = data;
            ghost = Instantiate(data.Prefab);
            ghost.name = $"{data.BuildingName}_Ghost";

            // The ghost must be completely inert: no logic (never registers as a building or reveals Fog of War),
            // and NO colliders (otherwise it blocks its own overlap check and its own mouse raycast).
            // Destroy dependent behaviours before NetworkObject to avoid RequireComponent warnings.
            var behaviours = ghost.GetComponentsInChildren<MonoBehaviour>(true);
            for (int i = behaviours.Length - 1; i >= 0; i--)
            {
                if (behaviours[i] == null) continue;
                behaviours[i].enabled = false;
                if (behaviours[i] is not Fusion.NetworkObject) Destroy(behaviours[i]);
            }
            for (int i = behaviours.Length - 1; i >= 0; i--)
            {
                if (behaviours[i] is Fusion.NetworkObject) Destroy(behaviours[i]);
            }
            foreach (var col in ghost.GetComponentsInChildren<Collider>(true)) col.enabled = false;
            if (!ghost.activeSelf) ghost.SetActive(true);

            ghostRenderers = ghost.GetComponentsInChildren<Renderer>();
            Bounds b = CombinedBounds(ghostRenderers);
            Vector3 origin = ghost.transform.position;
            pivotToBottom = origin.y - b.min.y;     // how far the pivot sits above the model's bottom
            boundsCenterOffset = b.center - origin;
            boundsExtents = b.extents;

            isPlacing = true;
            UpdateGhost();
            return true;
        }

        /// <summary>Place the building where the ghost is. Spends resources and starts construction.</summary>
        public bool TryConfirmPlacement(out string message)
        {
            if (!isPlacing || ghost == null) { message = "Not placing anything"; return false; }
            if (!isValidPlacement)
            {
                message = blockedByFogOfWar
                    ? "Can't build in unexplored area (scout it first)"
                    : "Can't build there (blocked)";
                return false;
            }

            var data = currentBuildingData;
            if (economy == null) economy = PlayerEconomy.GetForPlayer(localPlayerId);
            if (economy == null || !economy.CanAfford(data.Cost))
            {
                CancelPlacement();
                message = "Can't afford it anymore";
                return false;
            }

            Vector3 placePos = ghost.transform.position;
            Quaternion placeRot = ghost.transform.rotation;

            bool ok = RtsCommandRouter.RequestPlaceBuilding(localPlayerId, data, placePos, placeRot, out message);
            CancelPlacement();
            return ok;
        }

        public void CancelPlacement()
        {
            if (ghost != null) Destroy(ghost);
            ghost = null;
            ghostRenderers = null;
            currentBuildingData = null;
            isPlacing = false;
        }

        private void UpdateGhost()
        {
            if (ghost == null || mainCamera == null) return;

            var mouse = Mouse.current;
            if (mouse == null) return;

            Ray ray = mainCamera.ScreenPointToRay(mouse.position.ReadValue());
            if (!new Plane(Vector3.up, Vector3.zero).Raycast(ray, out float dist))
            {
                SetValid(false);
                return;
            }

            Vector3 p = ray.GetPoint(dist);
            p.y = pivotToBottom;                         // model bottom rests exactly on y = 0
            ghost.transform.position = p;

            SetValid(IsAreaFree(p + boundsCenterOffset));
        }

        private bool IsAreaFree(Vector3 center)
        {
            blockedByFogOfWar = false;

            // Only discovered (Explored or Visible) areas may be built on when Fog of War is active
            var fog = FogOfWarManager.Instance;
            if (fog != null && fog.IsEnabled)
            {
                float ex = boundsExtents.x;
                float ez = boundsExtents.z;
                if (!fog.IsExplored(center) ||
                    !fog.IsExplored(new Vector3(center.x - ex, center.y, center.z - ez)) ||
                    !fog.IsExplored(new Vector3(center.x + ex, center.y, center.z - ez)) ||
                    !fog.IsExplored(new Vector3(center.x - ex, center.y, center.z + ez)) ||
                    !fog.IsExplored(new Vector3(center.x + ex, center.y, center.z + ez)))
                {
                    blockedByFogOfWar = true;
                    return false;
                }
            }

            // QueryTriggerInteraction.Collide ensures we also detect unbuilt construction sites
            // (whose colliders are triggers until construction completes) so blueprints can't overlap.
            var hits = Physics.OverlapBox(center, boundsExtents + Vector3.one * overlapMargin,
                ghost.transform.rotation, ~0, QueryTriggerInteraction.Collide);

            foreach (var col in hits)
            {
                if (col.GetComponentInParent<BuildingController>() != null) return false;
                if (col.GetComponentInParent<ResourceNode>() != null) return false;
            }
            return true;
        }

        private void SetValid(bool valid)
        {
            isValidPlacement = valid;
            if (ghostRenderers == null) return;

            Color c = valid ? ValidColor : InvalidColor;
            foreach (var r in ghostRenderers)
                if (r != null) r.material.color = c;
        }

        private static Bounds CombinedBounds(Renderer[] renderers)
        {
            if (renderers.Length == 0) return new Bounds(Vector3.zero, Vector3.one);
            Bounds b = renderers[0].bounds;
            for (int i = 1; i < renderers.Length; i++) b.Encapsulate(renderers[i].bounds);
            return b;
        }
    }
}
