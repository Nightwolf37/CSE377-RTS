using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using RTS.Buildings;
using RTS.Combat;
using RTS.Data;
using RTS.Economy;
using RTS.Entities;
using RTS.Units;

namespace RTS.Core
{
    public enum FogState : byte
    {
        Unexplored = 0,
        Explored = 1,
        Visible = 2
    }

    /// <summary>
    /// Classic 3-state RTS Fog of War (Unexplored -> Explored -> Visible):
    /// - Unexplored: opaque dark shroud; terrain, resources, and enemy entities are hidden.
    /// - Explored: translucent dark shroud; discovered terrain, resources, and enemy buildings
    ///   stay dimmed in memory while enemy units remain completely hidden.
    /// - Visible: clear active vision around every friendly unit and building.
    ///
    /// Renders a parallax-free ground overlay texture with bilinear smoothing and dims explored
    /// objects using MaterialPropertyBlocks (zero material asset mutation).
    /// Also exposes strict visibility queries for combat, UI, and AI snapshots.
    /// </summary>
    public class FogOfWarManager : MonoBehaviour
    {
        public static FogOfWarManager Instance { get; private set; }

        [Header("Configuration")]
        [SerializeField] private int localPlayerId = 0;
        [SerializeField] private bool fogEnabled = true;
        [Tooltip("Automatically fits fog bounds to the 'Ground' object's renderer bounds on Start.")]
        [SerializeField] private bool autoFitGround = true;
        [SerializeField] private float mapHalfExtent = 120f;
        [Tooltip("Texture/grid resolution per axis (128 gives smooth circles with fast CPU updates).")]
        [SerializeField] private int gridResolution = 128;
        [Tooltip("Seconds between visibility grid recalculations.")]
        [SerializeField] private float updateInterval = 0.1f;

        [Header("Appearance")]
        [SerializeField] private Color fogColor = new Color(0.03f, 0.04f, 0.06f, 1f);
        [SerializeField, Range(0f, 1f)] private float unexploredAlpha = 0.96f;
        [SerializeField, Range(0f, 1f)] private float exploredAlpha = 0.56f;
        [SerializeField, Range(0.15f, 1f)] private float exploredObjectBrightness = 0.45f;
        [SerializeField] private float alphaFadeSpeed = 10f;
        [Tooltip("Height above y=0 for the ground fog quad (tiny offset avoids Z-fighting with zero parallax).")]
        [SerializeField] private float overlayY = 0.04f;

        [Header("Enemy Building Visibility")]
        [Tooltip("If false (classic AoE style), scouted enemy buildings stay visible as dimmed structures in explored fog. If true, they hide whenever out of active sight.")]
        [SerializeField] private bool hideEnemyBuildingsInExploredFog = false;

        // Public properties
        public bool IsEnabled => fogEnabled;
        public int LocalPlayerId => localPlayerId;
        public float MapHalfExtent => mapHalfExtent;

        private FogState[] states;
        private float[] displayAlphas;
        private Color32[] pixels;
        private Texture2D fogTexture;
        private Material fogMaterial;
        private GameObject overlayObject;

        private float minX, maxX, minZ, maxZ;
        private float invSpanX, invSpanZ;
        private float updateTimer;
        private bool forceFullRefresh = true;
        private bool isRevealedAll = false;

        // Cache of original colors & renderers (avoids per-tick GetComponentsInChildren allocations across 750+ trees)
        private readonly Dictionary<Renderer, Color> cachedBaseColors = new Dictionary<Renderer, Color>(1024);
        private readonly Dictionary<int, Renderer[]> cachedRenderersById = new Dictionary<int, Renderer[]>(1024);
        private readonly Dictionary<int, byte> lastAppliedVisualMode = new Dictionary<int, byte>(1024); // 0=hidden, 1=dim, 2=bright
        private MaterialPropertyBlock dimBlock;
        private static readonly int BaseColorPropId = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorPropId = Shader.PropertyToID("_Color");

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            dimBlock = new MaterialPropertyBlock();
        }

        private void Start()
        {
            if (autoFitGround)
            {
                TryFitBoundsToGround();
            }

            InitializeGridAndOverlay();

            var matchMgr = MatchManager.Instance;
            if (matchMgr != null)
            {
                matchMgr.OnMatchEnded += HandleMatchEnded;
            }

            // Immediate initial reveal around starting Town Center(s)
            RefreshVisibility();
            SnapDisplayAlphas();
            UploadTexture();
            ApplySceneObjectVisibility();
        }

        private void OnDestroy()
        {
            if (MatchManager.Instance != null)
            {
                MatchManager.Instance.OnMatchEnded -= HandleMatchEnded;
            }

            if (fogTexture != null) Destroy(fogTexture);
            if (fogMaterial != null) Destroy(fogMaterial);
            if (overlayObject != null) Destroy(overlayObject);
            if (Instance == this) Instance = null;
        }

        private void Update()
        {
            if (states == null || fogTexture == null) return;

            if (!fogEnabled)
            {
                if (overlayObject != null && overlayObject.activeSelf)
                {
                    overlayObject.SetActive(false);
                    ApplySceneObjectVisibility();
                }
                return;
            }

            if (overlayObject != null && !overlayObject.activeSelf)
            {
                overlayObject.SetActive(true);
            }

            updateTimer += Time.unscaledDeltaTime;
            if (forceFullRefresh || updateTimer >= updateInterval)
            {
                updateTimer = 0f;
                forceFullRefresh = false;
                RefreshVisibility();
                ApplySceneObjectVisibility();
            }

            UpdateSmoothTexture(Time.unscaledDeltaTime);
        }

        #region Public API

        /// <summary>Assigns which player's Fog of War this local client renders and resets shroud memory.</summary>
        public void SetLocalPlayerId(int playerId)
        {
            localPlayerId = playerId;
            lastAppliedVisualMode.Clear();
            ResetFog();
        }

        /// <summary>Forces an immediate visibility and renderer pass (e.g. after networked map/TC spawn).</summary>
        public void ForceRefresh()
        {
            lastAppliedVisualMode.Clear();
            forceFullRefresh = true;
            if (states != null)
            {
                RefreshVisibility();
                ApplySceneObjectVisibility();
            }
        }

        /// <summary>Toggles Fog of War on/off (restores all hidden/dimmed objects when disabled).</summary>
        public void SetFogEnabled(bool enabled)
        {
            fogEnabled = enabled;
            if (overlayObject != null) overlayObject.SetActive(enabled);
            forceFullRefresh = true;
            if (states != null)
            {
                if (enabled) RefreshVisibility();
                ApplySceneObjectVisibility();
            }
        }

        /// <summary>Reveals the entire map permanently (e.g. after match end or via debug toggle).</summary>
        public void RevealAll()
        {
            isRevealedAll = true;
            if (states == null) return;

            for (int i = 0; i < states.Length; i++)
            {
                states[i] = FogState.Visible;
                displayAlphas[i] = 0f;
            }
            UploadTexture();
            ApplySceneObjectVisibility();
        }

        /// <summary>Resets explored/visible memory back to Unexplored and re-evaluates live sight.</summary>
        public void ResetFog()
        {
            isRevealedAll = false;
            if (states == null) return;

            for (int i = 0; i < states.Length; i++)
            {
                states[i] = FogState.Unexplored;
                displayAlphas[i] = unexploredAlpha;
            }
            RefreshVisibility();
            SnapDisplayAlphas();
            UploadTexture();
            ApplySceneObjectVisibility();
        }

        /// <summary>Returns the current FogState at a world XZ position for the local player.</summary>
        public FogState GetFogState(Vector3 worldPos)
        {
            if (!fogEnabled || isRevealedAll || states == null) return FogState.Visible;

            WorldToCell(worldPos.x, worldPos.z, out int cx, out int cz);
            return states[cz * gridResolution + cx];
        }

        /// <summary>True if the world position is currently inside active friendly sight.</summary>
        public bool IsVisible(Vector3 worldPos) => GetFogState(worldPos) == FogState.Visible;

        /// <summary>True if the world position has ever been seen (Explored or currently Visible).</summary>
        public bool IsExplored(Vector3 worldPos) => GetFogState(worldPos) != FogState.Unexplored;

        /// <summary>
        /// Strict entity visibility check for combat, targeting, UI labels, and AI snapshots.
        /// Friendly entities are always visible; enemy entities require active Visible state.
        /// </summary>
        public bool IsEntityVisibleToLocalPlayer(RtsEntity entity)
        {
            return IsEntityVisibleToPlayer(entity, localPlayerId);
        }

        /// <summary>
        /// Strict Fog-of-War check for a given player (used by AI Safe Snapshot filtering).
        /// Enemy entities are only visible when inside active sight.
        /// </summary>
        public bool IsEntityVisibleToPlayer(RtsEntity entity, int playerId)
        {
            if (entity == null || !entity.IsAlive) return false;
            if (!fogEnabled || isRevealedAll) return true;
            if (entity.BelongsTo(playerId)) return true;

            if (playerId == localPlayerId)
            {
                return IsVisible(entity.transform.position);
            }

            // Fallback live sight check for non-local players (e.g. AI opponent)
            return HasLiveVisionForPlayer(entity.transform.position, playerId);
        }

        /// <summary>Returns the sight radius of a unit based on its type.</summary>
        public static float GetUnitVisionRange(UnitController unit)
        {
            if (unit == null) return 0f;

            switch (unit.UnitType)
            {
                case UnitType.Worker:    return 15f;
                case UnitType.Swordsman: return 16f;
                case UnitType.Spearman:  return 16f;
                case UnitType.Archer:    return 20f;
                case UnitType.Cavalry:   return 24f;
                case UnitType.Catapult:  return 20f;
                case UnitType.Trebuchet: return 24f;
                default:                 return 16f;
            }
        }

        /// <summary>Returns the sight radius of a building based on its type, tier, and construction state.</summary>
        public static float GetBuildingVisionRange(BuildingController building)
        {
            if (building == null) return 0f;
            if (!building.IsConstructed) return 10f;

            switch (building.BuildingType)
            {
                case BuildingType.TownCenter: return building.CurrentTier >= 2 ? 36f : 30f;
                case BuildingType.Barracks:   return 20f;
                case BuildingType.Stables:    return 20f;
                case BuildingType.Engineer:   return 20f;
                case BuildingType.House:      return 16f;
                case BuildingType.Farm:       return 14f;
                default:                      return 16f;
            }
        }

        #endregion

        #region Initialization & Overlay Mesh

        private void TryFitBoundsToGround()
        {
            var groundObj = GameObject.Find("Ground");
            if (groundObj == null) return;

            var rend = groundObj.GetComponent<Renderer>();
            if (rend == null) return;

            Bounds b = rend.bounds;
            float maxHalf = Mathf.Max(b.extents.x, b.extents.z);
            if (maxHalf > 5f)
            {
                mapHalfExtent = maxHalf;
            }
        }

        private void InitializeGridAndOverlay()
        {
            gridResolution = Mathf.Clamp(gridResolution, 32, 256);
            minX = -mapHalfExtent;
            maxX = mapHalfExtent;
            minZ = -mapHalfExtent;
            maxZ = mapHalfExtent;
            invSpanX = 1f / Mathf.Max(1f, maxX - minX);
            invSpanZ = 1f / Mathf.Max(1f, maxZ - minZ);

            int total = gridResolution * gridResolution;
            states = new FogState[total];
            displayAlphas = new float[total];
            pixels = new Color32[total];

            byte fr = (byte)Mathf.RoundToInt(fogColor.r * 255f);
            byte fg = (byte)Mathf.RoundToInt(fogColor.g * 255f);
            byte fb = (byte)Mathf.RoundToInt(fogColor.b * 255f);
            byte ua = (byte)Mathf.RoundToInt(unexploredAlpha * 255f);

            for (int i = 0; i < total; i++)
            {
                states[i] = FogState.Unexplored;
                displayAlphas[i] = unexploredAlpha;
                pixels[i] = new Color32(fr, fg, fb, ua);
            }

            fogTexture = new Texture2D(gridResolution, gridResolution, TextureFormat.RGBA32, mipChain: false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                name = "FogOfWarTexture"
            };
            fogTexture.SetPixels32(pixels);
            fogTexture.Apply(updateMipmaps: false);

            CreateOverlayQuad();
        }

        private void CreateOverlayQuad()
        {
            overlayObject = new GameObject("FogOfWarOverlay");
            overlayObject.transform.SetParent(transform, false);
            overlayObject.transform.position = new Vector3(0f, overlayY, 0f);

            var meshFilter = overlayObject.AddComponent<MeshFilter>();
            var meshRenderer = overlayObject.AddComponent<MeshRenderer>();

            // Build a single quad spanning [minX..maxX] x [minZ..maxZ] with UVs matching (0..1, 0..1)
            var mesh = new Mesh { name = "FogOfWarQuad" };
            mesh.vertices = new[]
            {
                new Vector3(minX, 0f, minZ),
                new Vector3(maxX, 0f, minZ),
                new Vector3(minX, 0f, maxZ),
                new Vector3(maxX, 0f, maxZ)
            };
            mesh.uv = new[]
            {
                new Vector2(0f, 0f),
                new Vector2(1f, 0f),
                new Vector2(0f, 1f),
                new Vector2(1f, 1f)
            };
            mesh.triangles = new[] { 0, 2, 1, 2, 3, 1 };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            meshFilter.sharedMesh = mesh;

            fogMaterial = CreateFogMaterial();
            meshRenderer.sharedMaterial = fogMaterial;
            meshRenderer.shadowCastingMode = ShadowCastingMode.Off;
            meshRenderer.receiveShadows = false;
            meshRenderer.lightProbeUsage = LightProbeUsage.Off;
            meshRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;

            overlayObject.SetActive(fogEnabled);
        }

        private Material CreateFogMaterial()
        {
            // Sprites/Default natively alpha-blends RGBA textures in both URP 17 and Built-in pipelines
            Shader shader = Shader.Find("Sprites/Default");
            if (shader != null)
            {
                var mat = new Material(shader)
                {
                    color = Color.white,
                    mainTexture = fogTexture,
                    renderQueue = (int)RenderQueue.Transparent + 50
                };
                return mat;
            }

            // Fallback to URP Unlit configured for alpha transparency
            shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Transparent");
            var fallback = new Material(shader)
            {
                color = Color.white,
                mainTexture = fogTexture,
                renderQueue = (int)RenderQueue.Transparent + 50
            };
            if (fallback.HasProperty("_BaseMap")) fallback.SetTexture("_BaseMap", fogTexture);
            if (fallback.HasProperty("_BaseColor")) fallback.SetColor("_BaseColor", Color.white);
            if (fallback.HasProperty("_Surface")) fallback.SetFloat("_Surface", 1f);
            if (fallback.HasProperty("_Blend")) fallback.SetFloat("_Blend", 0f);
            if (fallback.HasProperty("_SrcBlend")) fallback.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            if (fallback.HasProperty("_DstBlend")) fallback.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            if (fallback.HasProperty("_ZWrite")) fallback.SetInt("_ZWrite", 0);
            fallback.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            return fallback;
        }

        #endregion

        #region Visibility Calculation & Texture Update

        private void RefreshVisibility()
        {
            if (states == null) return;
            if (isRevealedAll) return;

            // Downgrade previously Visible cells to Explored
            for (int i = 0; i < states.Length; i++)
            {
                if (states[i] == FogState.Visible) states[i] = FogState.Explored;
            }

            // Stamp active vision circles from all friendly buildings (via zero-alloc EntityRegistry)
            var buildings = EntityRegistry.AllBuildings;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b == null || !b.enabled || !b.IsAlive || !b.IsReadyForVision || !b.BelongsTo(localPlayerId)) continue;
                StampCircle(b.transform.position, GetBuildingVisionRange(b));
            }

            // Stamp active vision circles from all friendly units (via zero-alloc EntityRegistry)
            var units = EntityRegistry.AllUnits;
            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u == null || !u.enabled || !u.IsAlive || !u.BelongsTo(localPlayerId)) continue;
                StampCircle(u.transform.position, GetUnitVisionRange(u));
            }
        }

        private void StampCircle(Vector3 worldPos, float radius)
        {
            if (radius <= 0f) return;

            float cellWorldWidth = (maxX - minX) / gridResolution;
            float cellWorldHeight = (maxZ - minZ) / gridResolution;
            int rx = Mathf.CeilToInt(radius / cellWorldWidth);
            int rz = Mathf.CeilToInt(radius / cellWorldHeight);

            WorldToCell(worldPos.x, worldPos.z, out int centerX, out int centerZ);

            int startX = Mathf.Max(0, centerX - rx);
            int endX = Mathf.Min(gridResolution - 1, centerX + rx);
            int startZ = Mathf.Max(0, centerZ - rz);
            int endZ = Mathf.Min(gridResolution - 1, centerZ + rz);

            float radiusSq = radius * radius;

            for (int cz = startZ; cz <= endZ; cz++)
            {
                float wz = minZ + (cz + 0.5f) * cellWorldHeight;
                float dz = wz - worldPos.z;
                float dzSq = dz * dz;
                int rowOffset = cz * gridResolution;

                for (int cx = startX; cx <= endX; cx++)
                {
                    float wx = minX + (cx + 0.5f) * cellWorldWidth;
                    float dx = wx - worldPos.x;
                    if (dx * dx + dzSq <= radiusSq)
                    {
                        states[rowOffset + cx] = FogState.Visible;
                    }
                }
            }
        }

        private void UpdateSmoothTexture(float dt)
        {
            float lerpFactor = 1f - Mathf.Exp(-alphaFadeSpeed * dt);
            bool anyChanged = false;

            byte fr = (byte)Mathf.RoundToInt(fogColor.r * 255f);
            byte fg = (byte)Mathf.RoundToInt(fogColor.g * 255f);
            byte fb = (byte)Mathf.RoundToInt(fogColor.b * 255f);

            for (int i = 0; i < states.Length; i++)
            {
                float target = states[i] == FogState.Visible
                    ? 0f
                    : (states[i] == FogState.Explored ? exploredAlpha : unexploredAlpha);

                float current = displayAlphas[i];
                if (Mathf.Abs(current - target) > 0.002f)
                {
                    current = Mathf.Lerp(current, target, lerpFactor);
                    if (Mathf.Abs(current - target) <= 0.003f) current = target;
                    displayAlphas[i] = current;
                    pixels[i] = new Color32(fr, fg, fb, (byte)Mathf.RoundToInt(current * 255f));
                    anyChanged = true;
                }
            }

            if (anyChanged)
            {
                UploadTexture();
            }
        }

        private void SnapDisplayAlphas()
        {
            byte fr = (byte)Mathf.RoundToInt(fogColor.r * 255f);
            byte fg = (byte)Mathf.RoundToInt(fogColor.g * 255f);
            byte fb = (byte)Mathf.RoundToInt(fogColor.b * 255f);

            for (int i = 0; i < states.Length; i++)
            {
                float a = states[i] == FogState.Visible
                    ? 0f
                    : (states[i] == FogState.Explored ? exploredAlpha : unexploredAlpha);
                displayAlphas[i] = a;
                pixels[i] = new Color32(fr, fg, fb, (byte)Mathf.RoundToInt(a * 255f));
            }
        }

        private void UploadTexture()
        {
            if (fogTexture == null) return;
            fogTexture.SetPixels32(pixels);
            fogTexture.Apply(updateMipmaps: false);
        }

        private void WorldToCell(float wx, float wz, out int cx, out int cz)
        {
            float u = Mathf.Clamp01((wx - minX) * invSpanX);
            float v = Mathf.Clamp01((wz - minZ) * invSpanZ);
            cx = Mathf.Clamp(Mathf.FloorToInt(u * gridResolution), 0, gridResolution - 1);
            cz = Mathf.Clamp(Mathf.FloorToInt(v * gridResolution), 0, gridResolution - 1);
        }

        #endregion

        #region Entity & Resource Visual Visibility

        private void ApplySceneObjectVisibility()
        {
            // 1. Enemy Units: strictly visible ONLY when in active sight (zero-alloc EntityRegistry)
            var units = EntityRegistry.AllUnits;
            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u == null) continue;
                if (u.BelongsTo(localPlayerId))
                {
                    ApplyVisualModeCached(u.gameObject, mode: 2);
                }
                else
                {
                    bool vis = !fogEnabled || isRevealedAll || IsVisible(u.transform.position);
                    ApplyVisualModeCached(u.gameObject, vis ? (byte)2 : (byte)0);
                }
            }

            // 2. Combat Test Dummies (enemy training targets): visible ONLY in active sight
            var dummies = EntityRegistry.AllTestDummies;
            for (int i = 0; i < dummies.Count; i++)
            {
                var d = dummies[i];
                if (d == null) continue;
                bool vis = !fogEnabled || isRevealedAll || IsVisible(d.transform.position);
                ApplyVisualModeCached(d.gameObject, vis ? (byte)2 : (byte)0);
            }

            // 3. Enemy Buildings: hidden in Unexplored; dimmed memory in Explored (or hidden if strict toggle on)
            var buildings = EntityRegistry.AllBuildings;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b == null) continue;
                if (b.BelongsTo(localPlayerId) || !fogEnabled || isRevealedAll)
                {
                    ApplyVisualModeCached(b.gameObject, mode: 2);
                    continue;
                }

                FogState st = GetFogState(b.transform.position);
                byte mode = st == FogState.Visible
                    ? (byte)2
                    : (st == FogState.Explored && !hideEnemyBuildingsInExploredFog ? (byte)1 : (byte)0);
                ApplyVisualModeCached(b.gameObject, mode);
            }

            // 4. Resource Nodes (Trees, Iron/Gold Veins): hidden until discovered, dimmed in Explored fog
            //    Dirty-checked via lastAppliedVisualMode so unchanged trees cost O(1) dictionary lookup (zero Renderer calls!)
            var nodes = EntityRegistry.AllResourceNodes;
            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (n == null) continue;

                byte mode;
                if (!fogEnabled || isRevealedAll)
                {
                    mode = 2;
                }
                else
                {
                    FogState st = GetFogState(n.transform.position);
                    mode = st == FogState.Visible ? (byte)2 : (st == FogState.Explored ? (byte)1 : (byte)0);
                }

                ApplyVisualModeCached(n.gameObject, mode);
            }
        }

        /// <summary>mode: 0 = hidden, 1 = explored/dimmed, 2 = visible/full brightness.</summary>
        private void ApplyVisualModeCached(GameObject go, byte mode)
        {
            int id = go.GetInstanceID();
            if (lastAppliedVisualMode.TryGetValue(id, out byte prev) && prev == mode) return;
            lastAppliedVisualMode[id] = mode;

            if (!cachedRenderersById.TryGetValue(id, out Renderer[] renderers) || renderers == null)
            {
                renderers = go.GetComponentsInChildren<Renderer>(true);
                cachedRenderersById[id] = renderers;
            }

            bool visible = mode != 0;
            bool dim = mode == 1;

            for (int i = 0; i < renderers.Length; i++)
            {
                var rend = renderers[i];
                if (rend == null) continue;

                if (rend.enabled != visible) rend.enabled = visible;
                if (!visible) continue;

                if (dim)
                {
                    Color baseCol = GetCachedBaseColor(rend);
                    Color dimmed = new Color(
                        baseCol.r * exploredObjectBrightness,
                        baseCol.g * exploredObjectBrightness,
                        baseCol.b * exploredObjectBrightness,
                        baseCol.a);
                    dimBlock.Clear();
                    dimBlock.SetColor(BaseColorPropId, dimmed);
                    dimBlock.SetColor(ColorPropId, dimmed);
                    rend.SetPropertyBlock(dimBlock);
                }
                else if (rend.HasPropertyBlock())
                {
                    rend.SetPropertyBlock(null);
                }
            }
        }

        private Color GetCachedBaseColor(Renderer rend)
        {
            if (cachedBaseColors.TryGetValue(rend, out Color cached)) return cached;

            Color c = Color.white;
            var mat = rend.sharedMaterial;
            if (mat != null)
            {
                if (mat.HasProperty(BaseColorPropId)) c = mat.GetColor(BaseColorPropId);
                else if (mat.HasProperty(ColorPropId)) c = mat.GetColor(ColorPropId);
            }
            cachedBaseColors[rend] = c;
            return c;
        }

        private bool HasLiveVisionForPlayer(Vector3 worldPos, int playerId)
        {
            var buildings = EntityRegistry.AllBuildings;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b == null || !b.IsAlive || !b.BelongsTo(playerId)) continue;
                float r = GetBuildingVisionRange(b);
                Vector3 d = b.transform.position - worldPos;
                d.y = 0f;
                if (d.sqrMagnitude <= r * r) return true;
            }

            var units = EntityRegistry.AllUnits;
            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u == null || !u.IsAlive || !u.BelongsTo(playerId)) continue;
                float r = GetUnitVisionRange(u);
                Vector3 d = u.transform.position - worldPos;
                d.y = 0f;
                if (d.sqrMagnitude <= r * r) return true;
            }

            return false;
        }

        private void HandleMatchEnded(MatchState state, int winnerPlayerId, string reason)
        {
            // Reveal entire map when match finishes so the player can observe the whole battlefield
            RevealAll();
        }

        #endregion
    }
}
