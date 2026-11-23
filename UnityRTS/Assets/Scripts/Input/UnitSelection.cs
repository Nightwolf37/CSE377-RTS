using UnityEngine;
using UnityEngine.InputSystem;
using RTS.Units;

namespace RTS.Input
{
    /// <summary>
    /// Click-to-select for units. Polls the mouse directly (new Input System), so nothing
    /// needs wiring in an Input Actions asset yet.
    /// </summary>
    public class UnitSelection : MonoBehaviour
    {
        [SerializeField] private LayerMask selectionLayer = ~0;
        [SerializeField] private Camera mainCamera;

        /// <summary>Screen region (IMGUI coordinates, origin top-left) that swallows clicks, e.g. the debug panel.</summary>
        public Rect BlockedRect { get; set; }

        /// <summary>If true, left-clicks are not processed for unit selection (e.g. during building placement).</summary>
        public bool IsPlacingBuilding { get; set; } = false;

        private UnitController selected;
        private Renderer selectedRenderer;
        private Color originalColor;

        public UnitController Selected => selected != null && selected.IsAlive ? selected : null;
        public Transform SelectedUnit => Selected != null ? Selected.transform : null;

        private void Awake()
        {
            if (mainCamera == null) mainCamera = Camera.main;
        }

        private void Update()
        {
            var mouse = Mouse.current;
            if (mouse == null || !mouse.leftButton.wasPressedThisFrame) return;

            // Skip unit selection during building placement
            if (IsPlacingBuilding) return;

            if (IsPointerBlocked(mouse.position.ReadValue())) return;

            Ray ray = mainCamera.ScreenPointToRay(mouse.position.ReadValue());
            UnitController clicked = null;
            if (Physics.Raycast(ray, out RaycastHit hit, 500f, selectionLayer))
                clicked = hit.collider.GetComponentInParent<UnitController>();

            Select(clicked); // null (ground, tree, nothing) deselects
        }

        public bool IsPointerBlocked(Vector2 screenPos)
        {
            return BlockedRect.Contains(new Vector2(screenPos.x, Screen.height - screenPos.y));
        }

        public void Select(UnitController unit)
        {
            if (selected == unit) return;

            if (selectedRenderer != null) selectedRenderer.material.color = originalColor;

            selected = unit;
            selectedRenderer = unit != null ? unit.GetComponentInChildren<Renderer>() : null;
            if (selectedRenderer != null)
            {
                originalColor = selectedRenderer.material.color;
                selectedRenderer.material.color = Color.yellow;
            }
        }

        private void OnDrawGizmos()
        {
            if (Selected == null) return;
            Gizmos.color = Color.yellow;
            Gizmos.DrawWireSphere(Selected.transform.position, 1.2f);
        }
    }
}
