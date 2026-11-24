using System.Collections.Generic;
using UnityEngine;

namespace RTS.Input
{
    /// <summary>
    /// Renders a live 3D ground formation preview in both Game and Scene views while the player
    /// holds and drags the Right Mouse Button:
    /// - One glowing disc at each unit's exact target slot.
    /// - A directional arrow indicating which way the formation will face upon arrival.
    /// Zero colliders, pooled GameObjects (no per-frame allocations).
    /// </summary>
    public class FormationPreview : MonoBehaviour
    {
        private static readonly Color SlotColor = new Color(0.25f, 0.95f, 0.55f, 0.9f);
        private static readonly Color ArrowColor = new Color(0.95f, 0.95f, 0.30f, 0.95f);

        private readonly List<Transform> slotMarkers = new List<Transform>();
        private Material slotMaterial;
        private Material arrowMaterial;

        private Transform arrowRoot;
        private Transform arrowShaft;
        private Transform arrowHeadLeft;
        private Transform arrowHeadRight;

        private bool isVisible = false;

        private void Awake()
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Unlit")
                            ?? Shader.Find("Universal Render Pipeline/Lit")
                            ?? Shader.Find("Standard");

            slotMaterial = new Material(shader) { color = SlotColor };
            arrowMaterial = new Material(shader) { color = ArrowColor };

            BuildArrowVisual();
            Hide();
        }

        private void OnDestroy()
        {
            if (slotMaterial != null) Destroy(slotMaterial);
            if (arrowMaterial != null) Destroy(arrowMaterial);
        }

        /// <summary>Updates and displays slot markers and the facing direction arrow.</summary>
        public void Show(IReadOnlyList<Vector3> slots, Vector3 anchorCenter, Vector3 facingDirection, float arrowLength)
        {
            if (slots == null || slots.Count == 0)
            {
                Hide();
                return;
            }

            isVisible = true;
            EnsureSlotPool(slots.Count);

            for (int i = 0; i < slotMarkers.Count; i++)
            {
                bool active = i < slots.Count;
                slotMarkers[i].gameObject.SetActive(active);
                if (active)
                {
                    Vector3 s = slots[i];
                    slotMarkers[i].position = new Vector3(s.x, 0.06f, s.z);
                }
            }

            Vector3 fwd = facingDirection;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
            fwd.Normalize();

            float len = Mathf.Clamp(arrowLength, 1.4f, 6.0f);
            arrowRoot.gameObject.SetActive(true);
            arrowRoot.position = new Vector3(anchorCenter.x, 0.09f, anchorCenter.z);
            arrowRoot.rotation = Quaternion.LookRotation(fwd);

            arrowShaft.localPosition = new Vector3(0f, 0f, len * 0.5f);
            arrowShaft.localScale = new Vector3(0.22f, 0.04f, len);

            const float headLen = 0.85f;
            arrowHeadLeft.localPosition = new Vector3(-0.28f, 0f, len - 0.25f);
            arrowHeadLeft.localRotation = Quaternion.Euler(0f, 38f, 0f);
            arrowHeadLeft.localScale = new Vector3(0.20f, 0.045f, headLen);

            arrowHeadRight.localPosition = new Vector3(0.28f, 0f, len - 0.25f);
            arrowHeadRight.localRotation = Quaternion.Euler(0f, -38f, 0f);
            arrowHeadRight.localScale = new Vector3(0.20f, 0.045f, headLen);
        }

        /// <summary>Hides all formation preview markers.</summary>
        public void Hide()
        {
            if (!isVisible && arrowRoot != null && !arrowRoot.gameObject.activeSelf) return;
            isVisible = false;

            for (int i = 0; i < slotMarkers.Count; i++)
            {
                if (slotMarkers[i] != null) slotMarkers[i].gameObject.SetActive(false);
            }

            if (arrowRoot != null) arrowRoot.gameObject.SetActive(false);
        }

        private void EnsureSlotPool(int needed)
        {
            while (slotMarkers.Count < needed)
            {
                var disc = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                disc.name = $"FormationSlot_{slotMarkers.Count}";
                Destroy(disc.GetComponent<Collider>());
                disc.transform.SetParent(transform, false);
                disc.transform.localScale = new Vector3(0.85f, 0.025f, 0.85f);

                var rend = disc.GetComponent<Renderer>();
                if (rend != null)
                {
                    rend.sharedMaterial = slotMaterial;
                    rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    rend.receiveShadows = false;
                }

                disc.SetActive(false);
                slotMarkers.Add(disc.transform);
            }
        }

        private void BuildArrowVisual()
        {
            arrowRoot = new GameObject("FacingArrow").transform;
            arrowRoot.SetParent(transform, false);

            arrowShaft = CreateArrowPart("Shaft");
            arrowHeadLeft = CreateArrowPart("HeadLeft");
            arrowHeadRight = CreateArrowPart("HeadRight");
        }

        private Transform CreateArrowPart(string partName)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = partName;
            Destroy(go.GetComponent<Collider>());
            go.transform.SetParent(arrowRoot, false);

            var rend = go.GetComponent<Renderer>();
            if (rend != null)
            {
                rend.sharedMaterial = arrowMaterial;
                rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                rend.receiveShadows = false;
            }
            return go.transform;
        }
    }
}
