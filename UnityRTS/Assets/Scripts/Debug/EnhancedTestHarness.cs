using UnityEngine;
using UnityEngine.InputSystem;
using RTS.Buildings;
using RTS.Construction;
using RTS.Data;
using RTS.Economy;
using RTS.Input;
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
        [SerializeField] private UnitData workerData;
        [SerializeField] private BuildingData houseData;
        [SerializeField] private BuildingData farmData;
        [SerializeField] private BuildingData barracksData;
        [SerializeField] private BuildingData stablesData;
        [SerializeField] private BuildingData engineerData;
        [SerializeField] private UnitSelection unitSelection;
        [SerializeField] private Camera mainCamera;

        private BuildingPlacer buildingPlacer;
        private BuildingController selectedMilitaryBuilding;
        private Vector2 panelScrollPos;
        private static readonly Rect PanelRect = new Rect(10, 10, 440, 740);
        private string lastMessage = "";
        private GameObject runtimeFarmTemplate;

        private void Start()
        {
            if (unitSelection == null) unitSelection = FindFirstObjectByType<UnitSelection>();
            if (mainCamera == null) mainCamera = Camera.main;
            if (unitSelection != null) unitSelection.BlockedRect = PanelRect;

            EnsureFarmData();

            // Find or create the building placer
            buildingPlacer = FindFirstObjectByType<BuildingPlacer>();
            if (buildingPlacer == null)
                buildingPlacer = new GameObject("BuildingPlacer").AddComponent<BuildingPlacer>();
            buildingPlacer.Configure(economy, mainCamera);

            BuildingQueueManager.GetOrCreate();
            PathfindingManager.GetOrCreate();
        }

        private void OnDestroy()
        {
            if (runtimeFarmTemplate != null) Destroy(runtimeFarmTemplate);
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
            var kb = Keyboard.current;
            var mouse = Mouse.current;

            if (kb != null)
            {
                if (kb.wKey.wasPressedThisFrame) TrainWorker();
                if (kb.bKey.wasPressedThisFrame) StartBuildHouse();
                if (kb.fKey.wasPressedThisFrame) StartBuildFarm();
                if (kb.kKey.wasPressedThisFrame) StartBuildBarracks();
                if (kb.lKey.wasPressedThisFrame) StartBuildStables();
                if (kb.eKey.wasPressedThisFrame) StartBuildEngineer();
                if (kb.uKey.wasPressedThisFrame) Upgrade();
                if (kb.vKey.wasPressedThisFrame) UpgradeSelectedMilitary();
                if (kb.cKey.wasPressedThisFrame) CancelLast();
                if (kb.xKey.wasPressedThisFrame) CancelLastMilitary();
                if (kb.digit1Key.wasPressedThisFrame) TrainMilitaryUnitAtIndex(0);
                if (kb.digit2Key.wasPressedThisFrame) TrainMilitaryUnitAtIndex(1);
                if (kb.digit3Key.wasPressedThisFrame) TrainMilitaryUnitAtIndex(2);
                if (kb.rKey.wasPressedThisFrame) AddResources();
                if (kb.hKey.wasPressedThisFrame) AssignToNearestNode(ResourceType.Wood);
                if (kb.iKey.wasPressedThisFrame) AssignToNearestNode(ResourceType.Iron);
                if (kb.oKey.wasPressedThisFrame) AssignToNearestNode(ResourceType.Gold);
                if (kb.gKey.wasPressedThisFrame) AssignToNearestFarm();
                if (kb.jKey.wasPressedThisFrame) Unassign();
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

                if (mouse != null && mouse.rightButton.wasPressedThisFrame)
                {
                    if (unitSelection != null && !unitSelection.IsPointerBlocked(mouse.position.ReadValue()))
                    {
                        RightClickCommand(mouse.position.ReadValue());
                    }
                }
            }
        }

        private void TrainWorker()
        {
            if (workerData == null || townCenter == null) return;
            lastMessage = townCenter.TryQueueUnit(workerData, out string reason) ? "Worker queued" : "Train failed: " + reason;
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
            if (b != null && b.IsAlive && b.IsConstructed && IsMilitaryBuilding(b))
            {
                selectedMilitaryBuilding = b;
                lastMessage = $"Selected {b.BuildingData?.BuildingName ?? b.name}";
            }
        }

        private BuildingController GetActiveMilitaryBuilding()
        {
            if (selectedMilitaryBuilding != null && selectedMilitaryBuilding.IsAlive && selectedMilitaryBuilding.IsConstructed)
                return selectedMilitaryBuilding;

            foreach (var b in FindObjectsByType<BuildingController>(FindObjectsSortMode.None))
            {
                if (b != null && b.IsAlive && b.IsConstructed && IsMilitaryBuilding(b))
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
            int wCost = building.RequiresWorkerToTrain ? Mathf.Max(1, unit.WorkerCost) : 0;
            string workerNote = wCost > 0 ? $" - {wCost} worker(s) conscripted" : "";
            lastMessage = building.TryQueueUnit(unit, out string reason)
                ? $"{unit.UnitName} queued ({building.ProductionQueueCount}/{building.MaxProductionQueue}){workerNote}"
                : $"Train failed: {reason}";
        }

        private void UpgradeSelectedMilitary()
        {
            var building = GetActiveMilitaryBuilding();
            if (building == null) { lastMessage = "No constructed military building to upgrade"; return; }
            lastMessage = building.TryStartUpgrade(out string reason)
                ? $"{building.BuildingData?.BuildingName} upgrade started (workers dispatched)"
                : "Upgrade failed: " + reason;
        }

        private void CancelLastMilitary()
        {
            var building = GetActiveMilitaryBuilding();
            if (building == null) { lastMessage = "No constructed military building"; return; }
            var cancelled = building.CancelLastQueued();
            lastMessage = cancelled != null
                ? $"Cancelled {cancelled.UnitName} (refunded + worker(s) returned)"
                : "Training queue is empty";
        }

        private void Upgrade()
        {
            if (townCenter == null) return;
            lastMessage = townCenter.TryStartUpgrade(out string reason) ? "Upgrade started" : "Upgrade failed: " + reason;
        }

        private void CancelLast()
        {
            if (townCenter == null) return;
            lastMessage = townCenter.CancelLastQueued() != null ? "Cancelled last queued unit (refunded)" : "Nothing queued";
        }

        private void AddResources()
        {
            if (economy == null) return;
            economy.AddResources(new ResourceCost(wood: 500, iron: 500, food: 500, gold: 500));
            lastMessage = "Added 500 of each resource";
        }

        private void ToggleSpeed()
        {
            Time.timeScale = Time.timeScale > 1f ? 1f : 5f;
            lastMessage = $"Time scale {Time.timeScale}x";
        }

        private WorkerController GetSelectedWorker(out string error)
        {
            error = null;
            var selected = unitSelection != null ? unitSelection.Selected : null;
            if (selected == null) { error = "No unit selected"; return null; }
            if (selected is not WorkerController worker) { error = "Selected unit is not a worker"; return null; }
            return worker;
        }

        private void AssignToNearestNode(ResourceType resourceType)
        {
            var worker = GetSelectedWorker(out string error);
            if (worker == null) { lastMessage = error; return; }

            ResourceNode bestNode = null;
            float bestDist = float.MaxValue;

            foreach (var node in FindObjectsByType<ResourceNode>(FindObjectsSortMode.None))
            {
                if (node.IsDepleted || !node.HasAvailableSlots) continue;
                if (node.ResourceType != resourceType) continue;
                float dist = (node.transform.position - worker.transform.position).sqrMagnitude;
                if (dist < bestDist) { bestDist = dist; bestNode = node; }
            }

            if (bestNode == null) { lastMessage = $"No {resourceType} node with a free slot"; return; }

            worker.AssignToNode(bestNode);
            lastMessage = $"Worker assigned to {bestNode.name}";
        }

        private void AssignToNearestFarm()
        {
            var worker = GetSelectedWorker(out string error);
            if (worker == null) { lastMessage = error; return; }

            FarmController bestFarm = null;
            float bestDist = float.MaxValue;

            foreach (var farm in FindObjectsByType<FarmController>(FindObjectsSortMode.None))
            {
                if (!farm.IsOperational || !farm.HasAvailableSlots) continue;
                float dist = (farm.transform.position - worker.transform.position).sqrMagnitude;
                if (dist < bestDist) { bestDist = dist; bestFarm = farm; }
            }

            if (bestFarm == null) { lastMessage = "No constructed farm with a free slot"; return; }

            lastMessage = worker.AssignToFarm(bestFarm)
                ? $"Worker assigned to {bestFarm.name}"
                : $"{bestFarm.name} is unreachable or full";
        }

        private void Unassign()
        {
            var worker = unitSelection?.Selected;
            if (worker == null) return;
            if (worker is WorkerController wc) wc.UnassignFromNode();
            lastMessage = "Worker unassigned";
        }

        private void RightClickCommand(Vector2 screenPos)
        {
            var unit = unitSelection != null ? unitSelection.Selected : null;
            if (unit == null) return;

            if (mainCamera == null) return;
            if (!Physics.Raycast(mainCamera.ScreenPointToRay(screenPos), out RaycastHit hit, 500f)) return;

            // Right-click a building: build/upgrade it if it needs workers, or farm it if it's a constructed Farm
            var site = hit.collider.GetComponentInParent<BuildingController>();
            if (site != null && unit is WorkerController builder)
            {
                if (site.NeedsBuilderWork)
                {
                    if (builder.AssignToBuild(site))
                    {
                        lastMessage = site.IsUpgrading ? "Worker sent to upgrade building" : "Worker sent to build";
                    }
                    else
                    {
                        var q = BuildingQueueManager.Instance;
                        bool unreachable = q != null && q.IsBuildingUnreachable(site);
                        lastMessage = unreachable
                            ? "Cannot build: site is unreachable!"
                            : "That building already has 4 workers (or is unreachable)";
                    }
                    return;
                }

                var farm = site.GetComponent<FarmController>();
                if (farm != null)
                {
                    if (builder.AssignToFarm(farm))
                    {
                        lastMessage = $"Worker assigned to {farm.name} ({farm.AssignedCount}/{farm.MaxWorkers})";
                    }
                    else
                    {
                        lastMessage = !farm.HasAvailableSlots
                            ? $"{farm.name} already has {farm.MaxWorkers} workers"
                            : $"Cannot farm: {farm.name} is unreachable!";
                    }
                    return;
                }
            }

            var node = hit.collider.GetComponentInParent<ResourceNode>();
            if (node != null && unit is WorkerController worker)
            {
                lastMessage = worker.AssignToNode(node)
                    ? $"Worker gathering {node.ResourceType} at {node.name}"
                    : $"{node.name} has no free slot (or is depleted)";
            }
            else
            {
                unit.MoveTo(hit.point);
                lastMessage = "Moving";
            }
        }

        private void OnGUI()
        {
            if (economy == null || townCenter == null) return;

            GUILayout.BeginArea(PanelRect, GUI.skin.box);
            panelScrollPos = GUILayout.BeginScrollView(panelScrollPos);

            GUILayout.Label("<b>Economy</b>", Rich());
            GUILayout.Label($"Wood {economy.GetResource(ResourceType.Wood)}   Iron {economy.GetResource(ResourceType.Iron)}");
            GUILayout.Label($"Food {economy.GetResource(ResourceType.Food)}   Gold {economy.GetResource(ResourceType.Gold)}");
            GUILayout.Label($"Population {economy.CurrentPopulation} / {economy.MaxPopulation}    Tech tier {economy.TechTier}");

            GUILayout.Space(8);
            GUILayout.Label("<b>Town Center</b>", Rich());
            GUILayout.Label($"Tier {townCenter.CurrentTier}   HP {townCenter.CurrentHealth} / {townCenter.MaxHealth}");
            GUILayout.Label(townCenter.IsUpgrading
                ? $"Upgrading... {townCenter.UpgradeProgress:P0}"
                : $"Queue: {townCenter.ProductionQueueCount}   Progress: {townCenter.ProductionProgress:P0}");

            GUILayout.Space(8);
            if (GUILayout.Button("Train Worker (W) - 50 Food")) TrainWorker();

            var target = townCenter.UpgradeTarget;
            GUI.enabled = target != null;
            if (GUILayout.Button(target != null ? $"Upgrade to T{target.Tier} (U): {target.Cost}" : "Fully upgraded")) Upgrade();
            GUI.enabled = true;

            if (GUILayout.Button("Cancel last queued (C)")) CancelLast();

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
                ? "Build Engineer (E) - 300 Wood, 200 Iron, 100 Gold"
                : "Build Engineer (E) - Requires TC T2")) StartBuildEngineer();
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
            GUILayout.Label("<b>Worker Control</b>", Rich());
            var sel = unitSelection != null ? unitSelection.Selected : null;
            if (sel == null)
            {
                GUILayout.Label("None (left-click to select worker)");
            }
            else
            {
                GUILayout.Label($"Selected: {sel.name}   HP {sel.CurrentHealth}/{sel.MaxHealth}");
                if (sel is WorkerController w)
                {
                    GUILayout.Label($"Carrying {w.CarryingAmount} / {w.CarryCapacity} {w.CarryingType}");
                    if (w.HasAssignedFarm)
                        GUILayout.Label($"Farm: {w.AssignedFarm.name} ({w.AssignedFarm.WorkingCount}/{w.AssignedFarm.MaxWorkers}, +{w.AssignedFarm.CurrentFoodPerSecond:0.0} Food/s)");
                    else if (w.HasAssignedNode)
                        GUILayout.Label($"{w.AssignedNode.ResourceType}: {w.AssignedNode.name} (Left: {w.AssignedNode.CurrentResources}, workers {w.AssignedNode.CurrentWorkerCount}/{w.AssignedNode.MaxWorkerSlots})");
                    else if (w.AssignedBuilding != null)
                        GUILayout.Label($"Building: {w.AssignedBuilding.name}");
                    else
                        GUILayout.Label(w.IsFree ? "Idle (wandering; free to build)" : "Busy");
                }
            }

            GUILayout.Space(8);
            if (GUILayout.Button("Assign to nearest tree (H)")) AssignToNearestNode(ResourceType.Wood);
            if (GUILayout.Button("Assign to nearest iron vein (I)")) AssignToNearestNode(ResourceType.Iron);
            if (GUILayout.Button("Assign to nearest gold vein (O)")) AssignToNearestNode(ResourceType.Gold);
            if (GUILayout.Button("Assign to nearest farm (G)")) AssignToNearestFarm();
            if (GUILayout.Button("Unassign (J)")) Unassign();

            GUILayout.Space(4);
            GUILayout.Label("Right-click ground: move.  Right-click tree/vein/farm: gather.");
            GUILayout.Label("T: toggle 5x speed   B: House   F: Farm");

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

            foreach (var b in FindObjectsByType<BuildingController>(FindObjectsSortMode.None))
            {
                if (b.NeedsBuilderWork)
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

                var farm = b.GetComponent<FarmController>();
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
                else if (IsMilitaryBuilding(b))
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

            // Floating labels above Iron & Gold veins showing remaining ore and worker slots
            foreach (var n in FindObjectsByType<ResourceNode>(FindObjectsSortMode.None))
            {
                if (n.IsDepleted) continue;
                if (n.ResourceType != ResourceType.Iron && n.ResourceType != ResourceType.Gold) continue;

                Vector3 nsp = mainCamera.WorldToScreenPoint(n.transform.position + Vector3.up * 1.6f);
                if (nsp.z < 0f) continue;

                GUI.Label(new Rect(nsp.x - 85f, Screen.height - nsp.y - 20f, 170f, 40f),
                    $"{n.ResourceType} Vein ({n.CurrentResources})\nworkers {n.CurrentWorkerCount}/{n.MaxWorkerSlots}");
            }
        }

        private static GUIStyle Rich() => new GUIStyle(GUI.skin.label) { richText = true };

        private bool IsPointerOverUI(Vector2 screenPos)
        {
            // Check if mouse is over the GUI panel area (inverted Y for screen coords)
            Vector2 inverted = new Vector2(screenPos.x, Screen.height - screenPos.y);
            return PanelRect.Contains(inverted);
        }
    }
}