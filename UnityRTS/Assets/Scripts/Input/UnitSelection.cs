using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using RTS.Core;
using RTS.Data;
using RTS.Units;

namespace RTS.Input
{
    /// <summary>
    /// RTS unit selection supporting single-click, drag-box (marquee), Shift-click/Shift-drag
    /// additive/toggle selection, and double-click to select all on-screen units of the same type.
    /// </summary>
    public class UnitSelection : MonoBehaviour
    {
        private const float DragThresholdPx = 10f;
        private const float DoubleClickWindow = 0.32f;

        [SerializeField] private LayerMask selectionLayer = ~0;
        [SerializeField] private Camera mainCamera;
        [Tooltip("Player ID whose units can be selected (0 = local player).")]
        [SerializeField] private int controlledPlayerId = 0;

        [Header("Selection Box Visual")]
        [SerializeField] private Color boxFillColor = new Color(0.25f, 0.85f, 0.35f, 0.18f);
        [SerializeField] private Color boxBorderColor = new Color(0.35f, 1f, 0.45f, 0.9f);
        [SerializeField] private Color selectedHighlightColor = Color.yellow;

        /// <summary>Screen region (IMGUI coordinates, origin top-left) that swallows clicks, e.g. the debug panel.</summary>
        public Rect BlockedRect { get; set; }

        /// <summary>If true, left-clicks are not processed for unit selection (e.g. during building placement).</summary>
        public bool IsPlacingBuilding { get; set; } = false;

        public int ControlledPlayerId => controlledPlayerId;

        /// <summary>Updates which player's units this client can select (0 = Host, 1 = Client).</summary>
        public void SetControlledPlayerId(int playerId)
        {
            if (controlledPlayerId == playerId) return;
            controlledPlayerId = playerId;
            ClearSelection();
        }

        private readonly List<UnitController> selectedUnits = new List<UnitController>();
        private readonly Dictionary<UnitController, Color> originalColors = new Dictionary<UnitController, Color>();
        private readonly Dictionary<UnitController, Renderer> cachedRenderers = new Dictionary<UnitController, Renderer>();

        private bool isPointerDown = false;
        private bool isDragging = false;
        private Vector2 dragStartScreen;
        private Vector2 dragCurrentScreen;

        private UnitController lastClickedUnit;
        private float lastClickTime = -10f;

        private Texture2D whiteTexture;

        public event Action OnSelectionChanged;

        public bool IsBoxSelecting => isDragging;

        /// <summary>All currently selected living units.</summary>
        public IReadOnlyList<UnitController> SelectedUnits
        {
            get
            {
                PruneInvalidUnits();
                return selectedUnits;
            }
        }

        public int SelectedCount
        {
            get
            {
                PruneInvalidUnits();
                return selectedUnits.Count;
            }
        }

        /// <summary>Primary (first) selected unit, or null if none are selected.</summary>
        public UnitController Selected
        {
            get
            {
                PruneInvalidUnits();
                return selectedUnits.Count > 0 ? selectedUnits[0] : null;
            }
        }

        public Transform SelectedUnit => Selected != null ? Selected.transform : null;

        private void Awake()
        {
            if (mainCamera == null) mainCamera = Camera.main;
            whiteTexture = new Texture2D(1, 1);
            whiteTexture.SetPixel(0, 0, Color.white);
            whiteTexture.Apply();
        }

        private void OnDestroy()
        {
            ClearSelection();
            if (whiteTexture != null) Destroy(whiteTexture);
        }

        private void Update()
        {
            PruneInvalidUnits();

            if (!RTS.Networking.RtsNetworkContext.IsGameplayControlEnabled)
            {
                isPointerDown = false;
                isDragging = false;
                return;
            }

            var mouse = Mouse.current;
            if (mouse == null) return;

            if (IsPlacingBuilding)
            {
                isPointerDown = false;
                isDragging = false;
                return;
            }

            Vector2 mousePos = mouse.position.ReadValue();

            if (mouse.leftButton.wasPressedThisFrame)
            {
                if (IsPointerBlocked(mousePos))
                {
                    isPointerDown = false;
                    isDragging = false;
                    return;
                }

                isPointerDown = true;
                isDragging = false;
                dragStartScreen = mousePos;
                dragCurrentScreen = mousePos;
            }

            if (isPointerDown && mouse.leftButton.isPressed)
            {
                dragCurrentScreen = mousePos;
                if (!isDragging && (dragCurrentScreen - dragStartScreen).sqrMagnitude >= DragThresholdPx * DragThresholdPx)
                {
                    isDragging = true;
                }
            }

            if (isPointerDown && mouse.leftButton.wasReleasedThisFrame)
            {
                bool shiftHeld = IsShiftHeld();

                if (isDragging)
                {
                    SelectUnitsInScreenRect(dragStartScreen, dragCurrentScreen, additive: shiftHeld);
                }
                else
                {
                    HandleSingleClick(mousePos, toggleWithShift: shiftHeld);
                }

                isPointerDown = false;
                isDragging = false;
            }
        }

        private void HandleSingleClick(Vector2 screenPos, bool toggleWithShift)
        {
            if (mainCamera == null) return;

            Ray ray = mainCamera.ScreenPointToRay(screenPos);
            UnitController clicked = null;
            if (Physics.Raycast(ray, out RaycastHit hit, 500f, selectionLayer))
            {
                var candidate = hit.collider.GetComponentInParent<UnitController>();
                if (candidate != null && candidate.IsAlive && candidate.BelongsTo(controlledPlayerId))
                {
                    clicked = candidate;
                }
            }

            if (clicked == null)
            {
                if (!toggleWithShift) ClearSelection();
                lastClickedUnit = null;
                return;
            }

            // Double-click selects all visible on-screen friendly units of the same UnitType
            bool isDoubleClick = clicked == lastClickedUnit && (Time.unscaledTime - lastClickTime) <= DoubleClickWindow;
            lastClickedUnit = clicked;
            lastClickTime = Time.unscaledTime;

            if (isDoubleClick)
            {
                SelectAllVisibleOfType(clicked.UnitType, additive: toggleWithShift);
                return;
            }

            if (toggleWithShift)
            {
                if (selectedUnits.Contains(clicked)) RemoveFromSelection(clicked);
                else AddToSelection(clicked);
            }
            else
            {
                Select(clicked);
            }
        }

        private void SelectUnitsInScreenRect(Vector2 startScreen, Vector2 endScreen, bool additive)
        {
            if (mainCamera == null) return;

            if (!additive) ClearSelection();

            float minX = Mathf.Min(startScreen.x, endScreen.x);
            float maxX = Mathf.Max(startScreen.x, endScreen.x);
            float minY = Mathf.Min(startScreen.y, endScreen.y);
            float maxY = Mathf.Max(startScreen.y, endScreen.y);

            var allUnits = EntityRegistry.AllUnits;
            bool changed = false;

            for (int i = 0; i < allUnits.Count; i++)
            {
                var u = allUnits[i];
                if (u == null || !u.IsAlive || !u.BelongsTo(controlledPlayerId)) continue;

                Vector3 sp = mainCamera.WorldToScreenPoint(u.transform.position);
                if (sp.z < 0f) continue;

                if (sp.x >= minX && sp.x <= maxX && sp.y >= minY && sp.y <= maxY)
                {
                    if (AddToSelectionInternal(u)) changed = true;
                }
            }

            if (changed) OnSelectionChanged?.Invoke();
        }

        private void SelectAllVisibleOfType(UnitType type, bool additive)
        {
            if (mainCamera == null) return;

            if (!additive) ClearSelection();

            var allUnits = EntityRegistry.AllUnits;
            bool changed = false;

            for (int i = 0; i < allUnits.Count; i++)
            {
                var u = allUnits[i];
                if (u == null || !u.IsAlive || !u.BelongsTo(controlledPlayerId)) continue;
                if (u.UnitType != type) continue;

                Vector3 sp = mainCamera.WorldToScreenPoint(u.transform.position);
                if (sp.z < 0f) continue;
                if (sp.x < 0f || sp.x > Screen.width || sp.y < 0f || sp.y > Screen.height) continue;

                if (AddToSelectionInternal(u)) changed = true;
            }

            if (changed) OnSelectionChanged?.Invoke();
        }

        public bool IsPointerBlocked(Vector2 screenPos)
        {
            Vector2 inverted = new Vector2(screenPos.x, Screen.height - screenPos.y);
            if (BlockedRect.Contains(inverted)) return true;
            var netSession = RTS.Networking.RtsNetworkSession.Instance;
            if (netSession != null && netSession.GetOverlayRect().Contains(inverted)) return true;
            if (RTS.AI.AiCommanderPanel.IsScreenPointOverPanel(screenPos)) return true;
            return false;
        }

        public void Select(UnitController unit)
        {
            if (selectedUnits.Count == 1 && selectedUnits[0] == unit) return;

            ClearSelectionSilent();
            if (unit != null && unit.IsAlive)
            {
                AddToSelectionInternal(unit);
            }
            OnSelectionChanged?.Invoke();
        }

        public void AddToSelection(UnitController unit)
        {
            if (AddToSelectionInternal(unit))
            {
                OnSelectionChanged?.Invoke();
            }
        }

        public void RemoveFromSelection(UnitController unit)
        {
            if (unit == null || !selectedUnits.Remove(unit)) return;
            RestoreHighlight(unit);
            OnSelectionChanged?.Invoke();
        }

        public void ClearSelection()
        {
            if (selectedUnits.Count == 0) return;
            ClearSelectionSilent();
            OnSelectionChanged?.Invoke();
        }

        private void ClearSelectionSilent()
        {
            for (int i = 0; i < selectedUnits.Count; i++)
            {
                RestoreHighlight(selectedUnits[i]);
            }
            selectedUnits.Clear();
            originalColors.Clear();
            cachedRenderers.Clear();
        }

        private bool AddToSelectionInternal(UnitController unit)
        {
            if (unit == null || !unit.IsAlive || selectedUnits.Contains(unit)) return false;

            selectedUnits.Add(unit);
            var rend = unit.GetComponentInChildren<Renderer>();
            if (rend != null)
            {
                cachedRenderers[unit] = rend;
                originalColors[unit] = rend.material.color;
                rend.material.color = selectedHighlightColor;
            }
            return true;
        }

        private void RestoreHighlight(UnitController unit)
        {
            if (unit == null) return;
            if (cachedRenderers.TryGetValue(unit, out var rend) && rend != null &&
                originalColors.TryGetValue(unit, out var col))
            {
                rend.material.color = col;
            }
            cachedRenderers.Remove(unit);
            originalColors.Remove(unit);
        }

        private void PruneInvalidUnits()
        {
            bool removedAny = false;
            for (int i = selectedUnits.Count - 1; i >= 0; i--)
            {
                var u = selectedUnits[i];
                if (u == null || !u.IsAlive || !u.gameObject.activeInHierarchy)
                {
                    if (u != null) RestoreHighlight(u);
                    selectedUnits.RemoveAt(i);
                    removedAny = true;
                }
            }
            if (removedAny) OnSelectionChanged?.Invoke();
        }

        private static bool IsShiftHeld()
        {
            var kb = Keyboard.current;
            return kb != null && (kb.leftShiftKey.isPressed || kb.rightShiftKey.isPressed);
        }

        #region Marquee Box & Gizmos

        private void OnGUI()
        {
            if (!isDragging || whiteTexture == null) return;

            // Convert screen coords (origin bottom-left) to IMGUI coords (origin top-left)
            Vector2 p1 = new Vector2(dragStartScreen.x, Screen.height - dragStartScreen.y);
            Vector2 p2 = new Vector2(dragCurrentScreen.x, Screen.height - dragCurrentScreen.y);

            Rect rect = new Rect(
                Mathf.Min(p1.x, p2.x),
                Mathf.Min(p1.y, p2.y),
                Mathf.Abs(p2.x - p1.x),
                Mathf.Abs(p2.y - p1.y));

            Color prev = GUI.color;

            // Fill
            GUI.color = boxFillColor;
            GUI.DrawTexture(rect, whiteTexture);

            // 2px Border
            const float border = 2f;
            GUI.color = boxBorderColor;
            GUI.DrawTexture(new Rect(rect.xMin, rect.yMin, rect.width, border), whiteTexture);
            GUI.DrawTexture(new Rect(rect.xMin, rect.yMax - border, rect.width, border), whiteTexture);
            GUI.DrawTexture(new Rect(rect.xMin, rect.yMin, border, rect.height), whiteTexture);
            GUI.DrawTexture(new Rect(rect.xMax - border, rect.yMin, border, rect.height), whiteTexture);

            GUI.color = prev;
        }

        private void OnDrawGizmos()
        {
            if (selectedUnits.Count == 0) return;

            Gizmos.color = Color.yellow;
            for (int i = 0; i < selectedUnits.Count; i++)
            {
                var u = selectedUnits[i];
                if (u != null && u.IsAlive)
                {
                    Gizmos.DrawWireSphere(u.transform.position, u.AgentRadius + 0.45f);
                }
            }
        }

        #endregion
    }
}
