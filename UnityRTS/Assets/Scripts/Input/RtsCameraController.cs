using UnityEngine;
using UnityEngine.InputSystem;

namespace RTS.Input
{
    /// <summary>
    /// Smooth 3D RTS camera controller (New Input System):
    /// - WASD: pan across the ground plane relative to camera facing.
    /// - Q / E: rotate yaw around the ground focus point.
    /// - Middle Mouse Button (click & drag mouse wheel): orbit rotate yaw (and subtle pitch).
    /// - Mouse Wheel scroll: zoom in and out smoothly (ignored while cursor is over UI panels).
    /// Uses unscaled delta time so camera feel stays consistent at 1x and 5x game speed.
    /// </summary>
    public class RtsCameraController : MonoBehaviour
    {
        [Header("Movement (WASD)")]
        [SerializeField] private float panSpeed = 24f;
        [Tooltip("Pan speed scales gently with zoom distance so zoomed-out movement feels fast and zoomed-in feels precise.")]
        [SerializeField] private float referenceZoomDistance = 28f;
        [SerializeField] private Vector2 mapBoundsMin = new Vector2(-52f, -52f);
        [SerializeField] private Vector2 mapBoundsMax = new Vector2(52f, 52f);

        [Header("Rotation (Q/E & Middle Mouse Drag)")]
        [SerializeField] private float keyRotateSpeed = 95f;
        [SerializeField] private float mouseYawSensitivity = 0.28f;
        [SerializeField] private float mousePitchSensitivity = 0.18f;
        [SerializeField] private float minPitch = 28f;
        [SerializeField] private float maxPitch = 75f;

        [Header("Zoom (Mouse Wheel)")]
        [SerializeField] private float zoomStep = 3.5f;
        [SerializeField] private float minZoomDistance = 8f;
        [SerializeField] private float maxZoomDistance = 60f;

        [Header("Smoothing")]
        [SerializeField] private float smoothing = 14f;

        /// <summary>Screen region (IMGUI coordinates, origin top-left) where scroll/drag should not control the camera.</summary>
        public Rect BlockedRect { get; set; }

        /// <summary>Temporarily suppresses mouse-wheel camera zoom (e.g. while resizing a formation with RMB+scroll).</summary>
        public bool BlockZoom { get; set; }

        private Vector3 targetFocus;
        private Vector3 currentFocus;
        private float targetYaw;
        private float currentYaw;
        private float targetPitch;
        private float currentPitch;
        private float targetDistance;
        private float currentDistance;
        private bool isMiddleDragging;

        private void Awake()
        {
            SyncFromCurrentTransform();
        }

        /// <summary>Updates camera pan bounds and optional zoom ceiling (e.g. for larger procedural maps).</summary>
        public void SetMapBounds(Vector2 minBounds, Vector2 maxBounds, float? maxZoom = null)
        {
            mapBoundsMin = minBounds;
            mapBoundsMax = maxBounds;
            if (maxZoom.HasValue) maxZoomDistance = Mathf.Max(minZoomDistance + 2f, maxZoom.Value);

            targetFocus.x = Mathf.Clamp(targetFocus.x, mapBoundsMin.x, mapBoundsMax.x);
            targetFocus.z = Mathf.Clamp(targetFocus.z, mapBoundsMin.y, mapBoundsMax.y);
            currentFocus.x = Mathf.Clamp(currentFocus.x, mapBoundsMin.x, mapBoundsMax.x);
            currentFocus.z = Mathf.Clamp(currentFocus.z, mapBoundsMin.y, mapBoundsMax.y);
            targetDistance = Mathf.Clamp(targetDistance, minZoomDistance, maxZoomDistance);
            currentDistance = Mathf.Clamp(currentDistance, minZoomDistance, maxZoomDistance);
            ApplyTransform();
        }

        /// <summary>Immediately focuses the camera on a ground world position (e.g. local player's Town Center).</summary>
        public void FocusOnWorldPosition(Vector3 worldPos)
        {
            targetFocus = new Vector3(
                Mathf.Clamp(worldPos.x, mapBoundsMin.x, mapBoundsMax.x),
                0f,
                Mathf.Clamp(worldPos.z, mapBoundsMin.y, mapBoundsMax.y));
            currentFocus = targetFocus;
            ApplyTransform();
        }

        /// <summary>Derives focus point, yaw, pitch, and zoom distance from the camera's starting transform.</summary>
        public void SyncFromCurrentTransform()
        {
            Vector3 euler = transform.eulerAngles;
            targetYaw = currentYaw = euler.y;
            targetPitch = currentPitch = Mathf.Clamp(euler.x, minPitch, maxPitch);

            // Raycast forward onto y = 0 ground plane to find the exact initial orbit focus point
            Ray forwardRay = new Ray(transform.position, transform.forward);
            Plane ground = new Plane(Vector3.up, Vector3.zero);
            if (ground.Raycast(forwardRay, out float hitDist) && hitDist > 1f)
            {
                targetFocus = currentFocus = forwardRay.GetPoint(hitDist);
                targetDistance = currentDistance = Mathf.Clamp(hitDist, minZoomDistance, maxZoomDistance);
            }
            else
            {
                targetFocus = currentFocus = new Vector3(transform.position.x, 0f, transform.position.z);
                targetDistance = currentDistance = Mathf.Clamp(28f, minZoomDistance, maxZoomDistance);
            }

            ApplyTransform();
        }

        private void LateUpdate()
        {
            float dt = Time.unscaledDeltaTime;
            if (dt <= 0f) return;

            if (RTS.Networking.RtsNetworkContext.IsGameplayControlEnabled)
            {
                HandleKeyboardMovement(dt);
                HandleRotation(dt);
                HandleZoom();
            }
            else
            {
                isMiddleDragging = false;
            }

            // Exponential damping for frame-rate independent smooth motion
            float t = 1f - Mathf.Exp(-smoothing * dt);
            currentFocus = Vector3.Lerp(currentFocus, targetFocus, t);
            currentYaw = Mathf.LerpAngle(currentYaw, targetYaw, t);
            currentPitch = Mathf.Lerp(currentPitch, targetPitch, t);
            currentDistance = Mathf.Lerp(currentDistance, targetDistance, t);

            ApplyTransform();
        }

        private void HandleKeyboardMovement(float dt)
        {
            if (RTS.AI.AiCommanderPanel.IsChatInputFocused) return;

            var kb = Keyboard.current;
            if (kb == null) return;

            float moveX = 0f;
            float moveZ = 0f;
            if (kb.wKey.isPressed) moveZ += 1f;
            if (kb.sKey.isPressed) moveZ -= 1f;
            if (kb.dKey.isPressed) moveX += 1f;
            if (kb.aKey.isPressed) moveX -= 1f;

            if (moveX == 0f && moveZ == 0f) return;

            Quaternion yawRot = Quaternion.Euler(0f, targetYaw, 0f);
            Vector3 forward = yawRot * Vector3.forward;
            Vector3 right = yawRot * Vector3.right;

            Vector3 dir = (forward * moveZ + right * moveX).normalized;
            float zoomFactor = Mathf.Clamp(targetDistance / Mathf.Max(1f, referenceZoomDistance), 0.55f, 2.2f);
            targetFocus += dir * (panSpeed * zoomFactor * dt);

            targetFocus.x = Mathf.Clamp(targetFocus.x, mapBoundsMin.x, mapBoundsMax.x);
            targetFocus.z = Mathf.Clamp(targetFocus.z, mapBoundsMin.y, mapBoundsMax.y);
            targetFocus.y = 0f;
        }

        private void HandleRotation(float dt)
        {
            var kb = Keyboard.current;
            if (kb != null && !RTS.AI.AiCommanderPanel.IsChatInputFocused)
            {
                if (kb.qKey.isPressed) targetYaw -= keyRotateSpeed * dt;
                if (kb.eKey.isPressed) targetYaw += keyRotateSpeed * dt;
            }

            var mouse = Mouse.current;
            if (mouse == null) return;

            if (mouse.middleButton.wasPressedThisFrame)
            {
                isMiddleDragging = !IsPointerBlocked(mouse.position.ReadValue());
            }
            else if (mouse.middleButton.wasReleasedThisFrame)
            {
                isMiddleDragging = false;
            }

            if (isMiddleDragging && mouse.middleButton.isPressed)
            {
                Vector2 delta = mouse.delta.ReadValue();
                targetYaw += delta.x * mouseYawSensitivity;
                targetPitch = Mathf.Clamp(targetPitch - delta.y * mousePitchSensitivity, minPitch, maxPitch);
            }
        }

        private void HandleZoom()
        {
            if (BlockZoom) return;

            var mouse = Mouse.current;
            if (mouse == null) return;

            if (IsPointerBlocked(mouse.position.ReadValue())) return;

            float scrollY = mouse.scroll.ReadValue().y;
            if (Mathf.Abs(scrollY) < 0.01f) return;

            // Normalize Windows +/-120 per wheel notch while supporting smooth trackpad deltas
            float notches = Mathf.Abs(scrollY) >= 10f ? scrollY / 120f : scrollY;
            targetDistance = Mathf.Clamp(targetDistance - notches * zoomStep, minZoomDistance, maxZoomDistance);
        }

        private void ApplyTransform()
        {
            Quaternion rot = Quaternion.Euler(currentPitch, currentYaw, 0f);
            Vector3 offset = rot * (Vector3.back * currentDistance);
            transform.position = currentFocus + offset;
            transform.rotation = rot;
        }

        private bool IsPointerBlocked(Vector2 screenPos)
        {
            if (RTS.AI.AiCommanderPanel.IsScreenPointOverPanel(screenPos)) return true;
            if (BlockedRect.width <= 0f || BlockedRect.height <= 0f) return false;
            return BlockedRect.Contains(new Vector2(screenPos.x, Screen.height - screenPos.y));
        }
    }
}
