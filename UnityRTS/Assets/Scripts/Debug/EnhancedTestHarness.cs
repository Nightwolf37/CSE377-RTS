using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using RTS.Buildings;
using RTS.Combat;
using RTS.Construction;
using RTS.Core;
using RTS.Data;
using RTS.Economy;
using RTS.Entities;
using RTS.Input;
using RTS.Networking;
using RTS.Pathfinding;
using RTS.Units;

namespace RTS.DebugTools
{
    /// <summary>
    /// Enhanced test harness with full worker cycle, house building, and queue-based construction.
    /// 1. W: Train worker
    /// 2. Select worker (left-click)
    /// 3. Assign to tree (H or right-click tree)
    /// 4. Worker cuts entire tree → tree despawns → auto-assigns to nearest building queue
    /// 5. Worker carries ALL wood to Town Center → deposits
    /// 6. Auto-reassigns to nearest tree (or building needing workers)
    /// 7. B: Build house → ghost follows mouse → left-click confirms → starts in queue
    /// 8. Workers auto-assign to buildings needing workers
    /// 9. Construction speed: 4 workers = 100%, 3 = 75%, 2 = 50%, 1 = 25%, 0 = never builds
    /// 10. U: Upgrade Town Center
    /// 11. R: Add resources
    /// 12. T: Toggle 5x speed
    /// 13. ESC: Cancel building placement
    /// </summary>
    public class EnhancedTestHarness : MonoBehaviour
    {
        [SerializeField] private PlayerEconomy economy;
        [SerializeField] private BuildingController townCenter;
        [SerializeField] private BuildingController enemyTownCenter;
        [SerializeField] private BuildingData townCenterData;
        [SerializeField] private UnitData workerData;
        [SerializeField] private UnitData enemyRaiderData;
        [SerializeField] private BuildingData houseData;
        [SerializeField] private BuildingData farmData;
        [SerializeField] private BuildingData barracksData;
        [SerializeField] private BuildingData stablesData;
        [SerializeField] private BuildingData engineerData;
        [SerializeField] private GameObject testDummyPrefab;
        [SerializeField] private UnitSelection unitSelection;
        [SerializeField] private Camera mainCamera;

#if UNITY_EDITOR
        private void Reset()
        {
            AutoAssignReferencesInEditor();
        }

        [ContextMenu("Auto-Assign Data Files & Scene References")]
        private void AutoAssignReferencesInEditor()
        {
            if (economy == null) economy = FindFirstObjectByType<PlayerEconomy>();
            if (unitSelection == null) unitSelection = FindFirstObjectByType<UnitSelection>();
            if (mainCamera == null) mainCamera = Camera.main;

            if (townCenterData == null) townCenterData = UnityEditor.AssetDatabase.LoadAssetAtPath<BuildingData>("Assets/Data/TownCenter_T1.asset");
            if (workerData == null) workerData = UnityEditor.AssetDatabase.LoadAssetAtPath<UnitData>("Assets/Data/Worker.asset");
            if (enemyRaiderData == null) enemyRaiderData = UnityEditor.AssetDatabase.LoadAssetAtPath<UnitData>("Assets/Data/Swordsman.asset");
            if (houseData == null) houseData = UnityEditor.AssetDatabase.LoadAssetAtPath<BuildingData>("Assets/Data/House.asset");
            if (farmData == null) farmData = UnityEditor.AssetDatabase.LoadAssetAtPath<BuildingData>("Assets/Data/Farm.asset");
            if (barracksData == null) barracksData = UnityEditor.AssetDatabase.LoadAssetAtPath<BuildingData>("Assets/Data/Barracks.asset");
            if (stablesData == null) stablesData = UnityEditor.AssetDatabase.LoadAssetAtPath<BuildingData>("Assets/Data/Stables.asset");
            if (engineerData == null) engineerData = UnityEditor.AssetDatabase.LoadAssetAtPath<BuildingData>("Assets/Data/Engineer.asset");
            if (testDummyPrefab == null) testDummyPrefab = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Prefabs/TestDummy.prefab");

            foreach (var b in FindObjectsByType<BuildingController>(FindObjectsSortMode.None))
            {
                if (b == null) continue;
                if (townCenter == null && (b.name == "TownCenter" || (b.BuildingType == BuildingType.TownCenter && b.BelongsTo(0))))
                    townCenter = b;
                else if (enemyTownCenter == null && (b.name == "EnemyTownCenter" || (b.BuildingType == BuildingType.TownCenter && b.IsEnemyOf(0))))
                    enemyTownCenter = b;
            }

            UnityEditor.EditorUtility.SetDirty(this);
        }
#endif

        private BuildingPlacer buildingPlacer;
        private FormationPreview formationPreview;
        private RtsCameraController cameraController;
        private BuildingController selectedMilitaryBuilding;
        private Vector2 panelScrollPos;
        private static readonly Rect PanelRect = new Rect(10, 10, 440, 740);
        private string lastMessage = "";
        private GameObject runtimeFarmTemplate;
        private bool hideMatchEndOverlay = false;
        private Texture2D darkOverlayTexture;

        // RMB-drag formation state (front-to-back per-type ranks + mouse-wheel line width)
        private const float RmbDragThresholdPx = 12f;
        private static readonly UnitType[] FormationTypeOrder =
        {
            UnitType.Swordsman,
            UnitType.Spearman,
            UnitType.Cavalry,
            UnitType.Archer,
            UnitType.Catapult,
            UnitType.Trebuchet,
            UnitType.Worker
        };

        private bool isRmbDown = false;
        private bool isRmbDraggingFormation = false;
        private Vector2 rmbStartScreen;
        private Vector2 rmbCurrentScreen;
        private Vector3 rmbAnchorWorld;
        private Vector3 rmbFacingDir = Vector3.forward;
        private int formationLineWidth = 5;
        private int currentFormationMaxWidth = 1;
        private readonly List<UnitController> formationOrderedUnits = new List<UnitController>();
        private readonly List<Vector3> formationPreviewSlots = new List<Vector3>();

        private int LocalPlayerId => RtsNetworkContext.LocalPlayerId;

        private void OnEnable()
        {
            RtsNetworkContext.OnLocalPlayerAssigned += HandleLocalPlayerAssigned;
            NetworkMatchController.OnLocalCommandFeedback += HandleCommandFeedback;
        }

        private void OnDisable()
        {
            RtsNetworkContext.OnLocalPlayerAssigned -= HandleLocalPlayerAssigned;
            NetworkMatchController.OnLocalCommandFeedback -= HandleCommandFeedback;
        }

        private void HandleLocalPlayerAssigned(int localPlayerId)
        {
            selectedMilitaryBuilding = null;
            hideMatchEndOverlay = false;
            RebindLocalPlayerReferences();
        }

        private void HandleCommandFeedback(string message)
        {
            if (!string.IsNullOrEmpty(message))
            {
                lastMessage = message;
            }
        }

        private void RebindLocalPlayerReferences()
        {
            int localId = LocalPlayerId;
            var resolvedEconomy = PlayerEconomy.GetForPlayer(localId);
            if (resolvedEconomy != null)
            {
                economy = resolvedEconomy;
                buildingPlacer?.SetLocalPlayer(localId, economy);
            }

            BuildingController foundFriendlyTc = null;
            BuildingController foundEnemyTc = null;
            var allBuildings = EntityRegistry.AllBuildings;
            for (int i = 0; i < allBuildings.Count; i++)
            {
                var b = allBuildings[i];
                if (b == null || !b.IsAlive || b.BuildingType != BuildingType.TownCenter) continue;
                if (b.BelongsTo(localId)) foundFriendlyTc = b;
                else if (b.IsEnemyOf(localId)) foundEnemyTc = b;
            }

            if (foundFriendlyTc != null) townCenter = foundFriendlyTc;
            if (foundEnemyTc != null) enemyTownCenter = foundEnemyTc;
        }

        private void Start()
        {
            if (unitSelection == null) unitSelection = FindFirstObjectByType<UnitSelection>();
            if (mainCamera == null) mainCamera = Camera.main;
            if (unitSelection != null) unitSelection.BlockedRect = PanelRect;

            // Ensure RTS camera controller is attached and ignores scroll/drag over the debug panel
            if (mainCamera != null)
            {
                cameraController = mainCamera.GetComponent<RtsCameraController>();
                if (cameraController == null) cameraController = mainCamera.gameObject.AddComponent<RtsCameraController>();
                cameraController.BlockedRect = PanelRect;
            }

            EnsureFarmData();

            // Find or create the building placer
            buildingPlacer = FindFirstObjectByType<BuildingPlacer>();
            if (buildingPlacer == null)
                buildingPlacer = new GameObject("BuildingPlacer").AddComponent<BuildingPlacer>();
            buildingPlacer.Configure(economy, mainCamera);

            BuildingQueueManager.GetOrCreate();
            PathfindingManager.GetOrCreate();
            MatchManager.GetOrCreate();
            RtsNetworkSession.GetOrCreate();

            darkOverlayTexture = new Texture2D(1, 1);
            darkOverlayTexture.SetPixel(0, 0, new Color(0f, 0f, 0f, 0.62f));
            darkOverlayTexture.Apply();

            if (economy == null) economy = FindFirstObjectByType<PlayerEconomy>();

            if (townCenter == null || enemyTownCenter == null)
            {
                foreach (var b in FindObjectsByType<BuildingController>(FindObjectsSortMode.None))
                {
                    if (b == null) continue;
                    if (townCenter == null && (b.name == "TownCenter" || (b.BuildingType == BuildingType.TownCenter && b.BelongsTo(0))))
                        townCenter = b;
                    else if (enemyTownCenter == null && (b.name == "EnemyTownCenter" || (b.BuildingType == BuildingType.TownCenter && b.IsEnemyOf(0))))
                        enemyTownCenter = b;
                }
            }

            var resolvedTcData = townCenterData
                ?? (townCenter != null ? townCenter.BuildingData : null)
                ?? (enemyTownCenter != null ? enemyTownCenter.BuildingData : null);

            // Ensure both starting Town Centers are fully constructed on their proper teams
            if (townCenter != null && resolvedTcData != null &&
                (!townCenter.IsConstructed || townCenter.BuildingData == null || !townCenter.BelongsTo(0)))
            {
                townCenter.Initialize(resolvedTcData, playerId: 0, ownerEconomy: economy, startConstructed: true);
            }

            if (enemyTownCenter != null && resolvedTcData != null &&
                (!enemyTownCenter.IsConstructed || enemyTownCenter.BuildingData == null || !enemyTownCenter.IsEnemyOf(0)))
            {
                enemyTownCenter.Initialize(resolvedTcData, playerId: 1, ownerEconomy: null, startConstructed: true);
            }

            formationPreview = FindFirstObjectByType<FormationPreview>();
            if (formationPreview == null)
                formationPreview = new GameObject("FormationPreview").AddComponent<FormationPreview>();
        }

        private void OnDestroy()
        {
            if (runtimeFarmTemplate != null) Destroy(runtimeFarmTemplate);
            if (darkOverlayTexture != null) Destroy(darkOverlayTexture);
        }

        /// <summary>
        /// Ensures Farm placement works immediately even if playing an older scene saved before
        /// farmData was wired via EnhancedTestSceneBuilder.
        /// </summary>
        private void EnsureFarmData()
        {
            if (farmData != null && farmData.Prefab != null) return;

            var data = farmData != null ? farmData : ScriptableObject.CreateInstance<BuildingData>();
            data.BuildingName = "Farm";
            data.Type = BuildingType.Farm;
            data.Tier = 1;
            data.MaxHealth = 500;
            data.Cost = new ResourceCost(wood: 100, iron: 50);
            data.RequiredTier = 1;
            data.BuildTime = 8f;
            data.PopulationBonus = 0;
            data.MaxWorkerSlots = 4;

            if (data.Prefab == null)
            {
                runtimeFarmTemplate = GameObject.CreatePrimitive(PrimitiveType.Cube);
                runtimeFarmTemplate.name = "Farm";
                runtimeFarmTemplate.transform.localScale = new Vector3(3f, 0.08f, 3f);
                var rend = runtimeFarmTemplate.GetComponent<Renderer>();
                if (rend != null) rend.material.color = new Color(0.32f, 0.62f, 0.24f);
                runtimeFarmTemplate.AddComponent<BuildingController>();
                runtimeFarmTemplate.AddComponent<FarmController>();
                runtimeFarmTemplate.SetActive(false);
                data.Prefab = runtimeFarmTemplate;
            }

            farmData = data;
        }

        private void Update()
        {
            // Keep gameplay input & hotkeys locked until both players join and the map is ready
            if (!RtsNetworkContext.IsGameplayControlEnabled)
            {
                if (buildingPlacer != null && buildingPlacer.IsPlacing) buildingPlacer.CancelPlacement();
                CancelFormationDrag();
                return;
            }

            // Dynamically bind economy & Town Centers once Fusion spawns them in multiplayer
            if (RtsNetworkContext.IsMultiplayerActive &&
                (economy == null || economy.OwnerPlayerId != LocalPlayerId ||
                 townCenter == null || !townCenter.BelongsTo(LocalPlayerId) ||
                 enemyTownCenter == null || !enemyTownCenter.IsEnemyOf(LocalPlayerId)))
            {
                RebindLocalPlayerReferences();
            }

            var kb = Keyboard.current;
            var mouse = Mouse.current;

            if (kb != null && !RTS.AI.AiCommanderPanel.IsChatInputFocused)
            {
                // Camera uses W/A/S/D (pan) and Q/E (rotate); colliding debug hotkeys reassigned to Z/N/Y
                if (kb.zKey.wasPressedThisFrame) TrainWorker();
                if (kb.bKey.wasPressedThisFrame) StartBuildHouse();
                if (kb.fKey.wasPressedThisFrame) StartBuildFarm();
                if (kb.kKey.wasPressedThisFrame) StartBuildBarracks();
                if (kb.lKey.wasPressedThisFrame) StartBuildStables();
                if (kb.nKey.wasPressedThisFrame) StartBuildEngineer();
                if (kb.uKey.wasPressedThisFrame) Upgrade();
                if (kb.vKey.wasPressedThisFrame) UpgradeSelectedMilitary();
                if (kb.cKey.wasPressedThisFrame) CancelLast();
                if (kb.xKey.wasPressedThisFrame) CancelLastMilitary();
                if (kb.mKey.wasPressedThisFrame) ToggleFogOfWar();
                if (kb.digit1Key.wasPressedThisFrame) TrainMilitaryUnitAtIndex(0);
                if (kb.digit2Key.wasPressedThisFrame) TrainMilitaryUnitAtIndex(1);
                if (kb.digit3Key.wasPressedThisFrame) TrainMilitaryUnitAtIndex(2);
                if (kb.rKey.wasPressedThisFrame) AddResources();
                if (kb.hKey.wasPressedThisFrame) AssignToNearestNode(ResourceType.Wood);
                if (kb.iKey.wasPressedThisFrame) AssignToNearestNode(ResourceType.Iron);
                if (kb.oKey.wasPressedThisFrame) AssignToNearestNode(ResourceType.Gold);
                if (kb.gKey.wasPressedThisFrame) AssignToNearestFarm();
                if (kb.jKey.wasPressedThisFrame) Unassign();
                if (kb.yKey.wasPressedThisFrame) SpawnTestDummy(asCavalry: false);
                if (kb.tKey.wasPressedThisFrame) ToggleSpeed();

                // Cancel building placement with ESC
                if (kb.escapeKey.wasPressedThisFrame && buildingPlacer != null && buildingPlacer.IsPlacing)
                {
                    buildingPlacer.CancelPlacement();
                    lastMessage = "Placement cancelled";
                }
            }

            // Handle placement confirmation
            if (mouse != null && buildingPlacer != null && buildingPlacer.IsPlacing)
            {
                CancelFormationDrag();

                // Stop the unit-selection system from reacting to the confirming click
                if (unitSelection != null) unitSelection.IsPlacingBuilding = true;

                // Confirm only on the click itself, and ignore clicks on the debug panel
                if (mouse.leftButton.wasPressedThisFrame && !IsPointerOverUI(mouse.position.ReadValue()))
                {
                    buildingPlacer.TryConfirmPlacement(out string placeMessage);
                    lastMessage = placeMessage;
                }
            }
            else
            {
                // Not placing - disable placement mode in selection system
                if (unitSelection != null) unitSelection.IsPlacingBuilding = false;

                // Left-clicking a constructed military building (Barracks / Stables / Engineer) selects it
                if (mouse != null && mouse.leftButton.wasPressedThisFrame && !IsPointerOverUI(mouse.position.ReadValue()))
                {
                    TrySelectMilitaryBuilding(mouse.position.ReadValue());
                }

                if (mouse != null)
                {
                    HandleRightMouseCommands(mouse);
                }
            }
        }

        private void TrainWorker()
        {
            if (workerData == null || townCenter == null) return;
            RtsCommandRouter.RequestTrainUnit(LocalPlayerId, townCenter, workerData, out lastMessage);
        }

        private void StartBuildHouse()
        {
            if (houseData == null) { lastMessage = "ERROR: houseData not assigned on TestHarness (re-run the scene builder)"; return; }
            if (buildingPlacer == null) { lastMessage = "ERROR: no BuildingPlacer"; return; }

            lastMessage = buildingPlacer.StartPlacement(houseData, out string reason)
                ? "Place house: left-click to confirm, ESC to cancel"
                : reason;
        }

        private void StartBuildFarm()
        {
            EnsureFarmData();
            if (buildingPlacer == null) { lastMessage = "ERROR: no BuildingPlacer"; return; }

            lastMessage = buildingPlacer.StartPlacement(farmData, out string reason)
                ? "Place farm: left-click to confirm, ESC to cancel"
                : reason;
        }

        private void StartBuildBarracks() => StartBuildMilitary(barracksData, "barracks");
        private void StartBuildStables() => StartBuildMilitary(stablesData, "stables");
        private void StartBuildEngineer() => StartBuildMilitary(engineerData, "engineer");

        private void StartBuildMilitary(BuildingData data, string label)
        {
            if (data == null) { lastMessage = $"ERROR: {label} data not assigned (run RTS > Build Enhanced Town Center Test Scene)"; return; }
            if (buildingPlacer == null) { lastMessage = "ERROR: no BuildingPlacer"; return; }

            lastMessage = buildingPlacer.StartPlacement(data, out string reason)
                ? $"Place {label}: left-click to confirm, ESC to cancel"
                : reason;
        }

        private static bool IsMilitaryBuilding(BuildingController b)
        {
            if (b == null) return false;
            return b.BuildingType == BuildingType.Barracks ||
                   b.BuildingType == BuildingType.Stables ||
                   b.BuildingType == BuildingType.Engineer;
        }

        private void TrySelectMilitaryBuilding(Vector2 screenPos)
        {
            if (mainCamera == null) return;
            if (!Physics.Raycast(mainCamera.ScreenPointToRay(screenPos), out RaycastHit hit, 500f)) return;

            var b = hit.collider.GetComponentInParent<BuildingController>();
            if (b != null && b.IsAlive && b.IsConstructed && b.BelongsTo(LocalPlayerId) && IsMilitaryBuilding(b))
            {
                selectedMilitaryBuilding = b;
                lastMessage = $"Selected {b.BuildingData?.BuildingName ?? b.name}";
            }
        }

        private BuildingController GetActiveMilitaryBuilding()
        {
            int localId = LocalPlayerId;
            if (selectedMilitaryBuilding != null && selectedMilitaryBuilding.IsAlive && selectedMilitaryBuilding.IsConstructed && selectedMilitaryBuilding.BelongsTo(localId))
                return selectedMilitaryBuilding;

            var allBuildings = EntityRegistry.AllBuildings;
            for (int bi = 0; bi < allBuildings.Count; bi++)
            {
                var b = allBuildings[bi];
                if (b == null) continue;
                if (b != null && b.IsAlive && b.IsConstructed && b.BelongsTo(localId) && IsMilitaryBuilding(b))
                {
                    selectedMilitaryBuilding = b;
                    return b;
                }
            }
            return null;
        }

        private void TrainMilitaryUnitAtIndex(int index)
        {
            var building = GetActiveMilitaryBuilding();
            if (building == null || building.BuildingData == null) { lastMessage = "Build a Barracks, Stables, or Engineer first"; return; }

            var trainable = building.BuildingData.TrainableUnits;
            if (trainable == null || index < 0 || index >= trainable.Length)
            {
                lastMessage = $"Unit slot {index + 1} not available in {building.BuildingData.BuildingName}";
                return;
            }

            TrainMilitaryUnit(building, trainable[index]);
        }

        private void TrainMilitaryUnit(BuildingController building, UnitData unit)
        {
            if (building == null || unit == null) return;
            RtsCommandRouter.RequestTrainUnit(LocalPlayerId, building, unit, out lastMessage);
        }

        private void UpgradeSelectedMilitary()
        {
            var building = GetActiveMilitaryBuilding();
            if (building == null) { lastMessage = "No constructed military building to upgrade"; return; }
            RtsCommandRouter.RequestUpgradeBuilding(LocalPlayerId, building, out lastMessage);
        }

        private void CancelLastMilitary()
        {
            var building = GetActiveMilitaryBuilding();
            if (building == null) { lastMessage = "No constructed military building"; return; }
            RtsCommandRouter.RequestCancelLastQueued(LocalPlayerId, building, out lastMessage);
        }

        private void Upgrade()
        {
            if (townCenter == null) return;
            RtsCommandRouter.RequestUpgradeBuilding(LocalPlayerId, townCenter, out lastMessage);
        }

        private void CancelLast()
        {
            if (townCenter == null) return;
            RtsCommandRouter.RequestCancelLastQueued(LocalPlayerId, townCenter, out lastMessage);
        }

        private void AddResources()
        {
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative)
            {
                lastMessage = "Cheat disabled on remote client (Host authoritative)";
                return;
            }
            if (economy == null) return;
            economy.AddResources(new ResourceCost(wood: 500, iron: 500, food: 500, gold: 500));
            lastMessage = "Added 500 of each resource";
        }

        private void ToggleFogOfWar()
        {
            var fog = FogOfWarManager.Instance;
            if (fog == null) { lastMessage = "No FogOfWarManager in scene"; return; }
            fog.SetFogEnabled(!fog.IsEnabled);
            lastMessage = fog.IsEnabled ? "Fog of War enabled" : "Fog of War disabled";
        }

        private void ToggleSpeed()
        {
            if (RtsNetworkContext.IsMultiplayerActive)
            {
                lastMessage = "Time scale locked to 1x in multiplayer";
                return;
            }
            Time.timeScale = Time.timeScale > 1f ? 1f : 5f;
            lastMessage = $"Time scale {Time.timeScale}x";
        }

        private List<WorkerController> GetSelectedWorkers(out string error)
        {
            error = null;
            var workers = new List<WorkerController>();
            var selected = unitSelection != null ? unitSelection.SelectedUnits : null;
            if (selected == null || selected.Count == 0) { error = "No unit selected"; return workers; }

            for (int i = 0; i < selected.Count; i++)
            {
                if (selected[i] is WorkerController w) workers.Add(w);
            }

            if (workers.Count == 0) error = "No workers in selection";
            return workers;
        }

        private void AssignToNearestNode(ResourceType resourceType)
        {
            var workers = GetSelectedWorkers(out string error);
            if (workers.Count == 0) { lastMessage = error; return; }

            var selected = unitSelection != null ? unitSelection.SelectedUnits : null;
            RtsCommandRouter.RequestAssignToNearestResource(LocalPlayerId, selected, resourceType, out lastMessage);
        }

        private static ResourceNode FindBestNodeNear(Vector3 anchorPos, ResourceType resourceType)
        {
            ResourceNode bestNode = null;
            float bestDist = float.MaxValue;
            var fog = FogOfWarManager.Instance;

            foreach (var node in FindObjectsByType<ResourceNode>(FindObjectsSortMode.None))
            {
                if (node.IsDepleted || !node.HasAvailableSlots) continue;
                if (node.ResourceType != resourceType) continue;
                if (fog != null && fog.IsEnabled && !fog.IsExplored(node.transform.position)) continue;
                float dist = (node.transform.position - anchorPos).sqrMagnitude;
                if (dist < bestDist) { bestDist = dist; bestNode = node; }
            }
            return bestNode;
        }

        private void AssignToNearestFarm()
        {
            var workers = GetSelectedWorkers(out string error);
            if (workers.Count == 0) { lastMessage = error; return; }

            var selected = unitSelection != null ? unitSelection.SelectedUnits : null;
            RtsCommandRouter.RequestAssignToNearestFarm(LocalPlayerId, selected, out lastMessage);
        }

        private void Unassign()
        {
            var selected = unitSelection != null ? unitSelection.SelectedUnits : null;
            if (selected == null || selected.Count == 0) return;

            RtsCommandRouter.RequestStopUnits(LocalPlayerId, selected, out lastMessage);
        }

        private void SpawnTestDummy(bool asCavalry)
        {
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative)
            {
                lastMessage = "Test Dummy spawn is Host / Offline only";
                return;
            }
            Vector3 anchor = townCenter != null ? townCenter.transform.position : Vector3.zero;
            Vector3 desired = new Vector3(anchor.x + Random.Range(-6f, 6f), 1f, anchor.z + Random.Range(9f, 13f));
            Vector3 spawnPos = PathfindingManager.GetOrCreate().GetSafeSpawnPosition(desired, 0.6f);

            GameObject go;
            if (testDummyPrefab != null)
            {
                go = Instantiate(testDummyPrefab, spawnPos, Quaternion.identity);
            }
            else
            {
                go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                go.transform.position = spawnPos;
                var rend = go.GetComponent<Renderer>();
                if (rend != null) rend.material.color = new Color(0.85f, 0.2f, 0.2f);
                go.AddComponent<CombatTestDummy>();
            }

            var dummy = go.GetComponent<CombatTestDummy>();
            if (dummy != null)
            {
                string label = asCavalry ? "Dummy (Cavalry)" : "Test Dummy";
                dummy.Configure(label, 500, teamPlayerId: 1, actAsUnit: asCavalry, unitType: UnitType.Cavalry);
                go.name = asCavalry ? $"TestDummy_Cavalry_{go.GetInstanceID()}" : $"TestDummy_{go.GetInstanceID()}";
            }

            lastMessage = asCavalry ? "Spawned Cavalry Test Dummy (3x Spearman DMG)" : "Spawned Test Dummy";
        }

        private void SpawnEnemyRaiders(int count)
        {
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative)
            {
                lastMessage = "Raider test spawn is Host / Offline only";
                return;
            }
            if (townCenter == null || !townCenter.IsAlive) { lastMessage = "No player Town Center to raid"; return; }

            var pf = PathfindingManager.GetOrCreate();
            int spawned = 0;

            for (int i = 0; i < count; i++)
            {
                Vector3 desired = townCenter.transform.position + new Vector3(-3f + i * 3f, 0f, 10f);
                desired.y = 1f;
                Vector3 spawnPos = pf.GetSafeSpawnPosition(desired, 0.55f);

                GameObject go;
                if (enemyRaiderData != null && enemyRaiderData.Prefab != null)
                {
                    go = Instantiate(enemyRaiderData.Prefab, spawnPos, Quaternion.identity);
                }
                else
                {
                    go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                    go.transform.position = spawnPos;
                    go.AddComponent<UnitController>();
                }

                go.name = $"EnemyRaider_{go.GetInstanceID()}";
                var rend = go.GetComponentInChildren<Renderer>();
                if (rend != null) rend.material.color = new Color(0.85f, 0.12f, 0.12f);

                var unit = go.GetComponent<UnitController>();
                if (unit != null)
                {
                    if (enemyRaiderData != null)
                    {
                        unit.Initialize(enemyRaiderData, playerId: 1);
                    }
                    else
                    {
                        unit.Initialize(120, playerId: 1);
                    }
                    unit.AttackTarget(townCenter);
                    spawned++;
                }
            }

            lastMessage = $"Spawned {spawned} enemy raiders attacking your Town Center!";
        }

        private void DamageTownCenterForTest(BuildingController targetTc, int amount, string label)
        {
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative)
            {
                lastMessage = "Debug TC damage is Host / Offline only";
                return;
            }
            if (targetTc == null || !targetTc.IsAlive)
            {
                lastMessage = $"{label} is already destroyed";
                return;
            }
            targetTc.TakeDamage(amount);
            lastMessage = $"Dealt {amount} damage to {label} (HP {targetTc.CurrentHealth}/{targetTc.MaxHealth})";
        }

        private void RightClickCommand(Vector2 screenPos)
        {
            var selected = unitSelection != null ? unitSelection.SelectedUnits : null;
            if (selected == null || selected.Count == 0) return;

            if (mainCamera == null) return;
            if (!Physics.Raycast(mainCamera.ScreenPointToRay(screenPos), out RaycastHit hit, 500f)) return;

            var fog = FogOfWarManager.Instance;

            // 1. Right-click any visible enemy entity (or scouted enemy building): ALL selected units attack it!
            var enemyEntity = hit.collider.GetComponentInParent<RtsEntity>();
            bool enemyTargetable = enemyEntity != null && enemyEntity.IsAlive && enemyEntity.IsEnemyOf(LocalPlayerId) &&
                                   (fog == null || !fog.IsEnabled ||
                                    fog.IsEntityVisibleToLocalPlayer(enemyEntity) ||
                                    (enemyEntity is BuildingController && fog.IsExplored(enemyEntity.transform.position)));
            if (enemyTargetable)
            {
                RtsCommandRouter.RequestAttackTarget(LocalPlayerId, selected, enemyEntity, out lastMessage);
                return;
            }

            // 2. Right-click a friendly building: workers build/upgrade it, or farm it if it's a constructed Farm
            var site = hit.collider.GetComponentInParent<BuildingController>();
            if (site != null && site.BelongsTo(LocalPlayerId))
            {
                if (site.NeedsBuilderWork && HasAnyWorker(selected))
                {
                    RtsCommandRouter.RequestAssignToBuild(LocalPlayerId, selected, site, out lastMessage);
                    return;
                }

                var farm = site.GetComponent<FarmController>();
                if (farm != null && farm.IsOperational && HasAnyWorker(selected))
                {
                    RtsCommandRouter.RequestAssignToFarm(LocalPlayerId, selected, farm, out lastMessage);
                    return;
                }
            }

            // 3. Right-click a discovered resource node (Tree / Iron Vein / Gold Vein)
            var node = hit.collider.GetComponentInParent<ResourceNode>();
            if (node != null && HasAnyWorker(selected) &&
                (fog == null || !fog.IsEnabled || fog.IsExplored(node.transform.position)))
            {
                RtsCommandRouter.RequestGatherResource(LocalPlayerId, selected, node, out lastMessage);
                return;
            }

            // 4. Right-click ground: move single unit directly, or arrange group in a neat formation!
            RtsCommandRouter.RequestMoveUnits(LocalPlayerId, selected, hit.point, Vector3.zero, formationLineWidth, useExplicitFacing: false, out lastMessage);
        }

        private static bool HasAnyWorker(IReadOnlyList<UnitController> units)
        {
            for (int i = 0; i < units.Count; i++)
                if (units[i] is WorkerController) return true;
            return false;
        }

        private void HandleRightMouseCommands(Mouse mouse)
        {
            Vector2 screenPos = mouse.position.ReadValue();

            if (mouse.rightButton.wasPressedThisFrame)
            {
                if (unitSelection == null || unitSelection.SelectedCount == 0 || unitSelection.IsPointerBlocked(screenPos))
                {
                    CancelFormationDrag();
                    return;
                }

                if (TryRaycastGroundPlane(screenPos, out Vector3 anchor))
                {
                    isRmbDown = true;
                    isRmbDraggingFormation = false;
                    rmbStartScreen = screenPos;
                    rmbAnchorWorld = anchor;
                }
            }

            if (isRmbDown && mouse.rightButton.isPressed)
            {
                var selected = unitSelection != null ? unitSelection.SelectedUnits : null;
                if (selected == null || selected.Count == 0)
                {
                    CancelFormationDrag();
                    return;
                }

                rmbCurrentScreen = screenPos;

                if (!isRmbDraggingFormation && (screenPos - rmbStartScreen).sqrMagnitude >= RmbDragThresholdPx * RmbDragThresholdPx)
                {
                    isRmbDraggingFormation = true;
                    if (cameraController != null) cameraController.BlockZoom = true;
                }

                if (isRmbDraggingFormation)
                {
                    // Mouse wheel resizes the line width (units per row) while holding RMB
                    currentFormationMaxWidth = GetMaxUnitTypeGroupSize(selected);
                    int effectiveWidth = Mathf.Clamp(formationLineWidth, 1, currentFormationMaxWidth);

                    float scrollY = mouse.scroll.ReadValue().y;
                    if (Mathf.Abs(scrollY) > 0.01f)
                    {
                        int step = scrollY > 0f ? 1 : -1;
                        formationLineWidth = Mathf.Clamp(effectiveWidth + step, 1, currentFormationMaxWidth);
                        effectiveWidth = formationLineWidth;
                    }

                    if (TryRaycastGroundPlane(screenPos, out Vector3 currentWorld))
                    {
                        Vector3 dragVec = currentWorld - rmbAnchorWorld;
                        dragVec.y = 0f;
                        float dragLen = dragVec.magnitude;
                        rmbFacingDir = dragLen > 0.05f ? dragVec / dragLen : Vector3.forward;

                        ComputeFormationSlots(selected, rmbAnchorWorld, rmbFacingDir, effectiveWidth, formationOrderedUnits, formationPreviewSlots);
                        formationPreview?.Show(formationPreviewSlots, rmbAnchorWorld, rmbFacingDir, Mathf.Max(1.8f, dragLen));
                    }
                }
            }

            if (isRmbDown && mouse.rightButton.wasReleasedThisFrame)
            {
                if (isRmbDraggingFormation)
                {
                    // Commit the exact previewed per-type formation & facing direction via authoritative Command Router
                    var selected = unitSelection != null ? unitSelection.SelectedUnits : null;
                    if (selected != null && selected.Count > 0)
                    {
                        int effectiveWidth = Mathf.Clamp(formationLineWidth, 1, GetMaxUnitTypeGroupSize(selected));
                        RtsCommandRouter.RequestMoveUnits(
                            LocalPlayerId,
                            selected,
                            rmbAnchorWorld,
                            rmbFacingDir,
                            effectiveWidth,
                            useExplicitFacing: true,
                            out lastMessage);
                    }
                    CancelFormationDrag();
                }
                else
                {
                    // Short right-click without drag -> normal context command (attack / gather / build / move)
                    CancelFormationDrag();
                    if (unitSelection != null && !unitSelection.IsPointerBlocked(screenPos))
                    {
                        RightClickCommand(screenPos);
                    }
                }
            }
        }

        private void CancelFormationDrag()
        {
            isRmbDown = false;
            isRmbDraggingFormation = false;
            if (cameraController != null) cameraController.BlockZoom = false;
            formationPreview?.Hide();
        }

        private bool TryRaycastGroundPlane(Vector2 screenPos, out Vector3 groundPoint)
        {
            groundPoint = Vector3.zero;
            if (mainCamera == null) return false;
            Ray ray = mainCamera.ScreenPointToRay(screenPos);
            if (new Plane(Vector3.up, Vector3.zero).Raycast(ray, out float dist))
            {
                groundPoint = ray.GetPoint(dist);
                return true;
            }
            return false;
        }

        private void MoveUnitsInFormation(IReadOnlyList<UnitController> units, Vector3 center)
        {
            int count = units.Count;
            if (count == 1)
            {
                units[0].MoveTo(center);
                return;
            }

            Vector3 centroid = Vector3.zero;
            for (int i = 0; i < count; i++) centroid += units[i].transform.position;
            centroid /= count;

            Vector3 forward = center - centroid;
            forward.y = 0f;
            forward = forward.sqrMagnitude > 0.01f ? forward.normalized : Vector3.forward;

            int effectiveWidth = Mathf.Clamp(formationLineWidth, 1, GetMaxUnitTypeGroupSize(units));
            var ordered = new List<UnitController>(count);
            var slots = new List<Vector3>(count);
            ComputeFormationSlots(units, center, forward, effectiveWidth, ordered, slots);

            PathfindingManager.GetOrCreate().IssueGroupFormationMove(ordered, slots, center, forward);
        }

        private static int GetMaxUnitTypeGroupSize(IReadOnlyList<UnitController> units)
        {
            var counts = new Dictionary<UnitType, int>();
            int max = 1;
            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u == null || !u.IsAlive) continue;
                int c = counts.TryGetValue(u.UnitType, out int existing) ? existing + 1 : 1;
                counts[u.UnitType] = c;
                if (c > max) max = c;
            }
            return max;
        }

        /// <summary>
        /// Places each unit type in its own dedicated rank(s) ordered front-to-back:
        /// Swordsman -> Spearman -> Cavalry -> Archer -> Catapult -> Trebuchet (-> Worker).
        /// Each type wraps into rows of at most <paramref name="maxUnitsPerLine"/> units.
        /// </summary>
        private static void ComputeFormationSlots(
            IReadOnlyList<UnitController> units,
            Vector3 center,
            Vector3 facingDir,
            int maxUnitsPerLine,
            List<UnitController> outOrderedUnits,
            List<Vector3> outSlots)
        {
            outOrderedUnits.Clear();
            outSlots.Clear();

            if (units == null || units.Count == 0) return;

            // Group living selected units by UnitType
            var groups = new Dictionary<UnitType, List<UnitController>>();
            int aliveCount = 0;
            UnitController singleAlive = null;
            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u == null || !u.IsAlive) continue;
                aliveCount++;
                singleAlive = u;

                if (!groups.TryGetValue(u.UnitType, out var list))
                {
                    list = new List<UnitController>();
                    groups[u.UnitType] = list;
                }
                list.Add(u);
            }

            if (aliveCount == 0) return;

            var pf = PathfindingManager.GetOrCreate();
            if (aliveCount == 1)
            {
                outOrderedUnits.Add(singleAlive);
                outSlots.Add(pf.GetSafeSpawnPosition(center, singleAlive.AgentRadius));
                return;
            }

            Vector3 forward = facingDir;
            forward.y = 0f;
            forward = forward.sqrMagnitude > 1e-4f ? forward.normalized : Vector3.forward;
            Vector3 right = new Vector3(forward.z, 0f, -forward.x);

            int lineWidth = Mathf.Max(1, maxUnitsPerLine);

            // Build rows in exact front-to-back unit-type order; each unit type starts its own row(s)
            var rowUnitsList = new List<List<UnitController>>();
            var rowDepthSpacings = new List<float>();

            for (int tIdx = 0; tIdx < FormationTypeOrder.Length; tIdx++)
            {
                UnitType type = FormationTypeOrder[tIdx];
                if (!groups.TryGetValue(type, out var typeUnits) || typeUnits.Count == 0) continue;

                float depthSpacing = (type == UnitType.Catapult || type == UnitType.Trebuchet) ? 2.0f : 1.55f;
                int rowsForType = Mathf.CeilToInt((float)typeUnits.Count / lineWidth);

                for (int r = 0; r < rowsForType; r++)
                {
                    int start = r * lineWidth;
                    int rowCount = Mathf.Min(lineWidth, typeUnits.Count - start);
                    var row = new List<UnitController>(rowCount);
                    for (int c = 0; c < rowCount; c++)
                    {
                        row.Add(typeUnits[start + c]);
                    }
                    rowUnitsList.Add(row);
                    rowDepthSpacings.Add(depthSpacing);
                }
            }

            // Compute cumulative front-to-back Z positions for every row and center the formation on `center`
            int totalRows = rowUnitsList.Count;
            var rowZOffsets = new float[totalRows];
            float totalDepth = 0f;
            for (int r = 1; r < totalRows; r++)
            {
                float gap = Mathf.Max(rowDepthSpacings[r - 1], rowDepthSpacings[r]);
                totalDepth += gap;
                rowZOffsets[r] = -totalDepth;
            }
            float depthCenterShift = totalDepth * 0.5f;

            for (int r = 0; r < totalRows; r++)
            {
                var row = rowUnitsList[r];
                int rowCount = row.Count;
                UnitType rowType = row[0].UnitType;
                float colSpacing = (rowType == UnitType.Catapult || rowType == UnitType.Trebuchet) ? 2.05f : 1.45f;
                float zOff = rowZOffsets[r] + depthCenterShift;

                for (int c = 0; c < rowCount; c++)
                {
                    float xOff = (c - (rowCount - 1) * 0.5f) * colSpacing;
                    Vector3 rawSlot = center + right * xOff + forward * zOff;
                    outOrderedUnits.Add(row[c]);
                    outSlots.Add(pf.GetSafeSpawnPosition(rawSlot, row[c].AgentRadius));
                }
            }
        }

        private void OnGUI()
        {
            if (!RtsNetworkContext.IsGameplayControlEnabled) return;

            if (economy == null)
            {
                DrawMatchEndOverlay();
                return;
            }

            GUILayout.BeginArea(PanelRect, GUI.skin.box);
            panelScrollPos = GUILayout.BeginScrollView(panelScrollPos);

            GUILayout.Label("<b>Economy</b>", Rich());
            GUILayout.Label($"Wood {economy.GetResource(ResourceType.Wood)}   Iron {economy.GetResource(ResourceType.Iron)}");
            GUILayout.Label($"Food {economy.GetResource(ResourceType.Food)}   Gold {economy.GetResource(ResourceType.Gold)}");
            GUILayout.Label($"Population {economy.CurrentPopulation} / {economy.MaxPopulation}    Tech tier {economy.TechTier}");

            GUILayout.Space(8);
            GUILayout.Label("<b>Town Center</b>", Rich());
            if (townCenter == null || !townCenter.IsAlive)
            {
                GUILayout.Label("<color=#FF4444>DESTROYED</color>", Rich());
            }
            else
            {
                GUILayout.Label($"Tier {townCenter.CurrentTier}   HP {townCenter.CurrentHealth} / {townCenter.MaxHealth}");
                GUILayout.Label(townCenter.IsUpgrading
                    ? $"Upgrading... {townCenter.UpgradeProgress:P0}"
                    : $"Queue: {townCenter.ProductionQueueCount}   Progress: {townCenter.ProductionProgress:P0}");

                GUILayout.Space(8);
                if (GUILayout.Button("Train Worker (Z) - 50 Food")) TrainWorker();

                var target = townCenter.UpgradeTarget;
                GUI.enabled = target != null;
                if (GUILayout.Button(target != null ? $"Upgrade to T{target.Tier} (U): {target.Cost}" : "Fully upgraded")) Upgrade();
                GUI.enabled = true;

                if (GUILayout.Button("Cancel last queued (C)")) CancelLast();
            }

            GUILayout.Space(8);
            GUILayout.Label("<b>Building</b>", Rich());
            if (GUILayout.Button("Build House (B) - 50 Wood, 20 Iron")) StartBuildHouse();
            if (GUILayout.Button("Build Farm (F) - 100 Wood, 50 Iron")) StartBuildFarm();
            if (GUILayout.Button("Build Barracks (K) - 200 Wood, 100 Iron")) StartBuildBarracks();

            bool hasT2 = economy.TechTier >= 2;
            GUI.enabled = hasT2;
            if (GUILayout.Button(hasT2
                ? "Build Stables (L) - 250 Wood, 150 Iron, 50 Gold"
                : "Build Stables (L) - Requires TC T2")) StartBuildStables();
            if (GUILayout.Button(hasT2
                ? "Build Engineer (N) - 300 Wood, 200 Iron, 100 Gold"
                : "Build Engineer (N) - Requires TC T2")) StartBuildEngineer();
            GUI.enabled = true;

            var activeMilitary = GetActiveMilitaryBuilding();
            if (activeMilitary != null)
            {
                string bName = activeMilitary.BuildingData != null ? activeMilitary.BuildingData.BuildingName : activeMilitary.name;
                GUILayout.Space(8);
                GUILayout.Label($"<b>{bName}</b>  (click another building to switch)", Rich());
                GUILayout.Label($"HP {activeMilitary.CurrentHealth}/{activeMilitary.MaxHealth}   " +
                    (activeMilitary.IsUpgrading
                        ? $"Upgrading... {activeMilitary.UpgradeProgress:P0}"
                        : $"Queue: {activeMilitary.ProductionQueueCount}/{activeMilitary.MaxProductionQueue}   Progress: {activeMilitary.ProductionProgress:P0}"));

                var trainable = activeMilitary.BuildingData != null ? activeMilitary.BuildingData.TrainableUnits : null;
                if (trainable != null)
                {
                    for (int i = 0; i < trainable.Length; i++)
                    {
                        var u = trainable[i];
                        if (u == null) continue;
                        int wCost = activeMilitary.RequiresWorkerToTrain ? Mathf.Max(1, u.WorkerCost) : 0;
                        string wLabel = wCost == 1 ? "+1 Worker" : (wCost > 1 ? $"+{wCost} Workers" : "");
                        if (GUILayout.Button($"Train {u.UnitName} ({i + 1}) - {u.Cost} ({wLabel})"))
                        {
                            TrainMilitaryUnit(activeMilitary, u);
                        }
                    }
                }

                var bTarget = activeMilitary.UpgradeTarget;
                if (bTarget != null)
                {
                    if (GUILayout.Button($"Upgrade to T{bTarget.Tier} (V): {bTarget.Cost} (Req TC T{bTarget.RequiredTier})"))
                    {
                        UpgradeSelectedMilitary();
                    }
                }

                if (GUILayout.Button("Cancel last queued troop (X)")) CancelLastMilitary();
            }

            GUILayout.Space(8);
            GUILayout.Label("<b>Unit Control</b>", Rich());
            var selectedList = unitSelection != null ? unitSelection.SelectedUnits : null;
            if (selectedList == null || selectedList.Count == 0)
            {
                GUILayout.Label("None (click, drag-box, Shift+click, or double-click)");
            }
            else if (selectedList.Count == 1)
            {
                var sel = selectedList[0];
                string mode = sel.IsRanged ? "Ranged" : "Melee";
                string splash = sel.SplashRadius > 0.05f ? $"  Splash {sel.SplashRadius:0.0}" : "";
                GUILayout.Label($"Selected: {sel.name}   HP {sel.CurrentHealth}/{sel.MaxHealth}");
                GUILayout.Label($"{mode}  DMG {sel.Damage}  Range {sel.AttackRange:0.0}  Aggro {sel.AggroRange:0.0}{splash}");
                if (sel.HasCombatTarget)
                {
                    GUILayout.Label($"<color=#FF8866>Attacking: {sel.CurrentCombatTarget.name}</color>", Rich());
                }
                if (sel is WorkerController w)
                {
                    GUILayout.Label($"Carrying {w.CarryingAmount} / {w.CarryCapacity} {w.CarryingType}");
                    if (w.HasAssignedFarm)
                        GUILayout.Label($"Farm: {w.AssignedFarm.name} ({w.AssignedFarm.WorkingCount}/{w.AssignedFarm.MaxWorkers}, +{w.AssignedFarm.CurrentFoodPerSecond:0.0} Food/s)");
                    else if (w.HasAssignedNode)
                        GUILayout.Label($"{w.AssignedNode.ResourceType}: {w.AssignedNode.name} (Left: {w.AssignedNode.CurrentResources}, workers {w.AssignedNode.CurrentWorkerCount}/{w.AssignedNode.MaxWorkerSlots})");
                    else if (w.AssignedBuilding != null)
                        GUILayout.Label($"Building: {w.AssignedBuilding.name}");
                    else if (!w.HasCombatTarget)
                        GUILayout.Label(w.IsFree ? "Idle (wandering; free to build)" : "Busy");
                }
            }
            else
            {
                GUILayout.Label($"<b>Selected: {selectedList.Count} units</b>", Rich());
                GUILayout.Label(FormatSelectionSummary(selectedList));
            }

            GUILayout.Space(8);
            if (GUILayout.Button("Assign to nearest tree (H)")) AssignToNearestNode(ResourceType.Wood);
            if (GUILayout.Button("Assign to nearest iron vein (I)")) AssignToNearestNode(ResourceType.Iron);
            if (GUILayout.Button("Assign to nearest gold vein (O)")) AssignToNearestNode(ResourceType.Gold);
            if (GUILayout.Button("Assign to nearest farm (G)")) AssignToNearestFarm();
            if (GUILayout.Button("Unassign / Stop (J)")) Unassign();

            GUILayout.Space(8);
            GUILayout.Label("<b>Combat Test Dummies</b>", Rich());
            if (GUILayout.Button("Spawn Test Dummy (Y)")) SpawnTestDummy(asCavalry: false);
            if (GUILayout.Button("Spawn Cavalry Dummy (test Spearman 3x)")) SpawnTestDummy(asCavalry: true);

            GUILayout.Space(8);
            var matchMgr = MatchManager.Instance;
            var fogMgr = FogOfWarManager.Instance;
            string matchStateStr = matchMgr != null ? matchMgr.State.ToString() : "Playing";
            bool enemyTcVisible = fogMgr == null || !fogMgr.IsEnabled ||
                                  (enemyTownCenter != null && fogMgr.IsEntityVisibleToLocalPlayer(enemyTownCenter));
            string enemyTcHp;
            if (enemyTownCenter == null || !enemyTownCenter.IsAlive)
                enemyTcHp = "DESTROYED";
            else if (!enemyTcVisible)
                enemyTcHp = "??? (Hidden in Fog)";
            else
                enemyTcHp = $"{enemyTownCenter.CurrentHealth}/{enemyTownCenter.MaxHealth}";

            string enemyTcPos = (enemyTownCenter != null && enemyTownCenter.IsAlive &&
                                 (fogMgr == null || !fogMgr.IsEnabled || fogMgr.IsExplored(enemyTownCenter.transform.position)))
                ? $"  ({enemyTownCenter.transform.position.x:0}, {enemyTownCenter.transform.position.z:0})"
                : "";
            GUILayout.Label($"<b>Win / Lose Testing</b>  ({matchStateStr})", Rich());
            GUILayout.Label($"Enemy TC HP: {enemyTcHp}{enemyTcPos}");
            if (GUILayout.Button("Spawn 3 Enemy Raiders (attack your TC)")) SpawnEnemyRaiders(3);
            if (GUILayout.Button("Damage Enemy TC (-500 HP)")) DamageTownCenterForTest(enemyTownCenter, 500, "Enemy Town Center");
            if (GUILayout.Button("Damage My TC (-500 HP)")) DamageTownCenterForTest(townCenter, 500, "Your Town Center");

            if (fogMgr != null)
            {
                GUILayout.Space(8);
                GUILayout.Label($"<b>Fog of War</b>  ({(fogMgr.IsEnabled ? "ON" : "OFF")})", Rich());
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(fogMgr.IsEnabled ? "Disable Fog (M)" : "Enable Fog (M)")) ToggleFogOfWar();
                if (GUILayout.Button("Reveal Map")) { fogMgr.RevealAll(); lastMessage = "Map revealed"; }
                if (GUILayout.Button("Reset Fog")) { fogMgr.ResetFog(); lastMessage = "Fog of War reset"; }
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(4);
            GUILayout.Label("Camera: WASD pan, Q/E or Middle-Mouse drag rotate, Wheel zoom.");
            GUILayout.Label("RMB-drag: rotate formation, Wheel while holding RMB: line width.");
            GUILayout.Label("Right-click: move/attack/gather.  T: 5x speed");

            if (buildingPlacer != null && buildingPlacer.IsPlacing)
            {
                GUILayout.Space(8);
                GUILayout.Label("<color=yellow><b>PLACING BUILDING</b></color>", Rich());
                GUILayout.Label("Left-click: Confirm placement");
                GUILayout.Label("ESC: Cancel placement");
            }

            GUILayout.Space(8);
            GUILayout.Label(lastMessage);

            GUILayout.EndScrollView();
            GUILayout.EndArea();

            DrawConstructionLabels();

            if (isRmbDraggingFormation && Event.current.type == EventType.Repaint)
            {
                int shownWidth = Mathf.Clamp(formationLineWidth, 1, Mathf.Max(1, currentFormationMaxWidth));
                float gx = rmbCurrentScreen.x + 16f;
                float gy = Screen.height - rmbCurrentScreen.y - 26f;
                GUI.Box(new Rect(gx, gy, 215f, 24f), $"Line width: {shownWidth}  (Scroll wheel)");
            }

            DrawMatchEndOverlay();
        }

        private void DrawMatchEndOverlay()
        {
            var mgr = MatchManager.Instance;
            if (mgr == null || !mgr.IsMatchOver || hideMatchEndOverlay) return;

            if (darkOverlayTexture != null)
            {
                GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), darkOverlayTexture);
            }

            const float w = 420f;
            const float h = 230f;
            Rect box = new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);

            GUILayout.BeginArea(box, GUI.skin.window);
            GUILayout.FlexibleSpace();

            var titleStyle = new GUIStyle(GUI.skin.label)
            {
                richText = true,
                alignment = TextAnchor.MiddleCenter,
                fontSize = 32,
                fontStyle = FontStyle.Bold
            };
            var bodyStyle = new GUIStyle(GUI.skin.label)
            {
                richText = true,
                alignment = TextAnchor.MiddleCenter,
                fontSize = 15
            };

            bool isVictory = mgr.State == MatchState.Victory;
            string titleColor = isVictory ? "#FFD700" : "#FF4444";
            string titleText = isVictory ? "VICTORY!" : "DEFEAT!";

            GUILayout.Label($"<color={titleColor}>{titleText}</color>", titleStyle);
            GUILayout.Space(8);
            GUILayout.Label(mgr.ResultReason, bodyStyle);

            int totalSec = Mathf.FloorToInt(mgr.ElapsedMatchTime);
            GUILayout.Label($"Match Time: {totalSec / 60:00}:{totalSec % 60:00}", bodyStyle);

            GUILayout.Space(16);
            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            if (RtsNetworkContext.IsMultiplayerActive)
            {
                if (GUILayout.Button("Return to Main Menu", GUILayout.Width(170f), GUILayout.Height(34f)))
                {
                    hideMatchEndOverlay = false;
                    RtsNetworkSession.Instance?.Disconnect();
                }
            }
            else if (GUILayout.Button("Restart Match", GUILayout.Width(150f), GUILayout.Height(34f)))
            {
                mgr.RestartMatch();
            }
            GUILayout.Space(12);
            if (GUILayout.Button("Continue Observing", GUILayout.Width(150f), GUILayout.Height(34f)))
            {
                hideMatchEndOverlay = true;
                mgr.ResumeObserving();
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            GUILayout.FlexibleSpace();
            GUILayout.EndArea();
        }

        // Progress + worker count (or prominent unreachable warning) above every building under construction
        private void DrawConstructionLabels()
        {
            if (Event.current.type != EventType.Repaint || mainCamera == null) return;

            var mgr = BuildingQueueManager.Instance;
            var warningStyle = new GUIStyle(GUI.skin.box)
            {
                richText = true,
                alignment = TextAnchor.MiddleCenter,
                fontSize = 12
            };

            var allBuildings = EntityRegistry.AllBuildings;
            for (int bi = 0; bi < allBuildings.Count; bi++)
            {
                var b = allBuildings[bi];
                if (b == null) continue;

                // Never reveal enemy construction progress, farm staffing, or production queues across Fog of War.
                bool isFriendly = b.BelongsTo(LocalPlayerId);

                if (isFriendly && b.NeedsBuilderWork)
                {
                    float labelHeight = b.BuildingType == BuildingType.Farm ? 1.4f : 2.8f;
                    Vector3 sp = mainCamera.WorldToScreenPoint(b.transform.position + Vector3.up * labelHeight);
                    if (sp.z < 0f) continue;

                    bool unreachable = mgr != null && mgr.IsBuildingUnreachable(b);
                    if (unreachable)
                    {
                        GUI.Box(
                            new Rect(sp.x - 115f, Screen.height - sp.y - 28f, 230f, 44f),
                            "<b><color=#FF4444>WARNING: UNREACHABLE!</color></b>\n<color=#FFE066>Workers cannot reach this site</color>",
                            warningStyle);
                        continue;
                    }

                    int working = mgr != null ? mgr.GetWorkingCount(b) : 0;
                    int assigned = mgr != null ? mgr.GetAssignedCount(b) : 0;
                    string status = working == 0 ? "waiting for workers" : $"speed {working * 25}%";
                    string header = b.IsUpgrading
                        ? $"Upgrading -> T{b.UpgradeTarget?.Tier} {b.UpgradeProgress:P0}"
                        : $"Building {b.ConstructionProgress:P0}";
                    GUI.Label(new Rect(sp.x - 105f, Screen.height - sp.y - 20f, 210f, 40f),
                        $"{header}\nworkers {working}/{assigned} ({status})");
                    continue;
                }

                var farm = isFriendly ? b.GetComponent<FarmController>() : null;
                if (farm != null)
                {
                    Vector3 fsp = mainCamera.WorldToScreenPoint(b.transform.position + Vector3.up * 1.4f);
                    if (fsp.z >= 0f)
                    {
                        string farmStatus = farm.WorkingCount == 0
                            ? "idle (assign workers)"
                            : $"{farm.SpeedFraction:P0}  +{farm.CurrentFoodPerSecond:0.0} Food/s";
                        GUI.Label(new Rect(fsp.x - 105f, Screen.height - fsp.y - 20f, 210f, 40f),
                            $"Farm  workers {farm.WorkingCount}/{farm.MaxWorkers}\n{farmStatus}");
                    }
                }
                else if (b.BuildingType == BuildingType.TownCenter && b.IsEnemyOf(LocalPlayerId))
                {
                    var fog = FogOfWarManager.Instance;
                    if (fog == null || !fog.IsEnabled || fog.IsEntityVisibleToLocalPlayer(b))
                    {
                        Vector3 esp = mainCamera.WorldToScreenPoint(b.transform.position + Vector3.up * 2.8f);
                        if (esp.z >= 0f)
                        {
                            GUI.Box(
                                new Rect(esp.x - 105f, Screen.height - esp.y - 24f, 210f, 38f),
                                $"<b><color=#FF5555>Enemy Town Center</color></b>\nHP {b.CurrentHealth}/{b.MaxHealth}",
                                warningStyle);
                        }
                    }
                }
                else if (isFriendly && IsMilitaryBuilding(b))
                {
                    Vector3 bsp = mainCamera.WorldToScreenPoint(b.transform.position + Vector3.up * 2.5f);
                    if (bsp.z >= 0f)
                    {
                        string title = b.BuildingData != null ? b.BuildingData.BuildingName : b.name;
                        string bStatus = b.ProductionQueueCount > 0
                            ? $"Training {b.CurrentlyTrainingUnit?.UnitName} {b.ProductionProgress:P0} ({b.ProductionQueueCount}/{b.MaxProductionQueue})"
                            : $"Queue 0/{b.MaxProductionQueue}";
                        GUI.Label(new Rect(bsp.x - 115f, Screen.height - bsp.y - 20f, 230f, 40f),
                            $"{title}\n{bStatus}");
                    }
                }
            }

            var fogLabels = FogOfWarManager.Instance;

            // Floating labels above discovered Iron & Gold veins (iterates only 34 veins via EntityRegistry, NOT 750 trees!)
            var veins = EntityRegistry.AllMineralVeins;
            for (int vi = 0; vi < veins.Count; vi++)
            {
                var n = veins[vi];
                if (n == null || n.IsDepleted) continue;
                if (fogLabels != null && fogLabels.IsEnabled && !fogLabels.IsExplored(n.transform.position)) continue;

                Vector3 nsp = mainCamera.WorldToScreenPoint(n.transform.position + Vector3.up * 1.6f);
                if (nsp.z < 0f) continue;

                GUI.Label(new Rect(nsp.x - 85f, Screen.height - nsp.y - 20f, 170f, 40f),
                    $"{n.ResourceType} Vein ({n.CurrentResources})\nworkers {n.CurrentWorkerCount}/{n.MaxWorkerSlots}");
            }

            // Floating HP & last-hit labels above visible Combat Test Dummies
            var dummyStyle = new GUIStyle(GUI.skin.box)
            {
                richText = true,
                alignment = TextAnchor.MiddleCenter,
                fontSize = 11
            };
            var dummies = EntityRegistry.AllTestDummies;
            for (int di = 0; di < dummies.Count; di++)
            {
                var d = dummies[di];
                if (d == null || !d.IsAlive) continue;
                if (fogLabels != null && fogLabels.IsEnabled && !fogLabels.IsEntityVisibleToLocalPlayer(d)) continue;

                float height = d.SimulateBuilding ? 2.4f : 2.1f;
                Vector3 dsp = mainCamera.WorldToScreenPoint(d.transform.position + Vector3.up * height);
                if (dsp.z < 0f) continue;

                string hitNote = d.TimeSinceLastHit < 2.0f && d.LastDamageTaken > 0
                    ? $" <color=#FF5555>(-{d.LastDamageTaken})</color>"
                    : "";
                GUI.Box(
                    new Rect(dsp.x - 95f, Screen.height - dsp.y - 24f, 190f, 38f),
                    $"<b>{d.DummyLabel}</b>\nHP {d.CurrentHealth}/{d.MaxHealth}{hitNote}",
                    dummyStyle);
            }
        }

        private static string FormatSelectionSummary(IReadOnlyList<UnitController> units)
        {
            var counts = new Dictionary<UnitType, int>();
            for (int i = 0; i < units.Count; i++)
            {
                UnitType t = units[i].UnitType;
                counts[t] = counts.TryGetValue(t, out int c) ? c + 1 : 1;
            }

            var parts = new List<string>(counts.Count);
            foreach (var kv in counts)
            {
                parts.Add($"{kv.Value}x {kv.Key}");
            }
            return string.Join(", ", parts);
        }

        private static GUIStyle Rich() => new GUIStyle(GUI.skin.label) { richText = true };

        private bool IsPointerOverUI(Vector2 screenPos)
        {
            // Check if mouse is over the GUI panel area or multiplayer lobby overlay (inverted Y for screen coords)
            Vector2 inverted = new Vector2(screenPos.x, Screen.height - screenPos.y);
            if (PanelRect.Contains(inverted)) return true;
            var netSession = RtsNetworkSession.Instance;
            if (netSession != null && netSession.GetOverlayRect().Contains(inverted)) return true;
            if (RTS.AI.AiCommanderPanel.IsScreenPointOverPanel(screenPos)) return true;
            return false;
        }
    }
}