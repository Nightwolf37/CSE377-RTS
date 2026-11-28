using System;
using System.Collections.Generic;
using UnityEngine;
using RTS.Construction;
using RTS.Core;
using RTS.Data;
using RTS.Economy;
using RTS.Entities;
using RTS.Networking;
using RTS.Pathfinding;
using RTS.Units;

namespace RTS.Buildings
{
    /// <summary>
    /// Controller for buildings. Handles construction, unit training and tier upgrades.
    /// Local state only; costs are charged through the owner's PlayerEconomy so the same
    /// code path can later be driven by player commands, approved AI plans, or Photon RPCs.
    /// </summary>
    public class BuildingController : RtsEntity
    {
        [Header("Configuration")]
        [SerializeField] private BuildingData buildingData;
        [SerializeField] private PlayerEconomy economy;
        [Tooltip("Where trained units appear. Falls back to a point behind the building.")]
        [SerializeField] private Transform spawnPoint;
        [Tooltip("Used when a UnitData has no Prefab assigned")]
        [SerializeField] private GameObject fallbackUnitPrefab;
        [Tooltip("Worker data used to respawn a conscripted worker if a queued Barracks troop is cancelled")]
        [SerializeField] private UnitData workerRefundData;

        public const float InitialConstructionHealthFraction = 0.10f;

        [Header("Construction")]
        [SerializeField] private bool isConstructed = false;
        [SerializeField, Range(0f, 1f)] private float constructionProgress = 0f;
        private float constructionHpRemainder = 0f;
        private int constructionStartHealth = 1;

        private struct QueuedUnitEntry
        {
            public UnitData Unit;
            public int ConsumedWorkerCount;
            public int AbsorbedWorkerPop;
            public UnitData ConscriptedWorkerData;
        }

        // Production (queued units have already been paid for and have population reserved or inherited from a conscripted worker)
        private readonly Queue<QueuedUnitEntry> productionQueue = new Queue<QueuedUnitEntry>();
        private float productionTimer = 0f;

        // Upgrade
        private bool isUpgrading = false;
        private float upgradeTimer = 0f;

        // Client-side mirrored network state (populated by NetworkBuildingSync on non-authoritative clients)
        private float networkUpgradeProgress = 0f;
        private int networkProductionQueueCount = 0;
        private float networkProductionProgress = 0f;
        private UnitData networkTrainingUnit = null;
        public int NetworkWorkingBuilders { get; private set; } = 0;
        public int NetworkAssignedBuilders { get; private set; } = 0;
        public bool NetworkIsUnreachable { get; private set; } = false;
        private bool networkProxyInitialized = false;
        private bool networkAppliedTintState = false;
        private bool networkTeamTintApplied = false;

        // Properties
        private bool IsNetworkClientProxy => RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative;
        /// <summary>False on remote clients until Fusion has synced this building's real position & owner.</summary>
        public bool IsReadyForVision => !IsNetworkClientProxy || networkProxyInitialized;
        public BuildingData BuildingData => buildingData;
        public BuildingType BuildingType => buildingData != null ? buildingData.Type : BuildingType.House;
        public bool IsConstructed => isConstructed;
        public bool IsWalkable => buildingData != null && buildingData.Type == BuildingType.Farm;
        /// <summary>True while this building needs workers (either initial construction or an upgrade).</summary>
        public bool NeedsBuilderWork => !isConstructed || isUpgrading;
        public float ConstructionProgress => constructionProgress;
        public int CurrentTier => buildingData != null ? buildingData.Tier : 1;
        public bool IsUpgrading => isUpgrading;
        public float UpgradeProgress => IsNetworkClientProxy
            ? networkUpgradeProgress
            : (isUpgrading && UpgradeDuration > 0f ? upgradeTimer / UpgradeDuration : 0f);
        public int ProductionQueueCount => IsNetworkClientProxy ? networkProductionQueueCount : productionQueue.Count;
        public int MaxProductionQueue => buildingData != null ? buildingData.MaxProductionQueue : 10;
        public bool RequiresWorkerToTrain => buildingData != null && buildingData.RequiresWorkerToTrain;
        public float ProductionProgress => IsNetworkClientProxy
            ? networkProductionProgress
            : (productionQueue.Count > 0 && productionQueue.Peek().Unit.TrainTime > 0f
                ? productionTimer / productionQueue.Peek().Unit.TrainTime
                : 0f);
        public UnitData CurrentlyTrainingUnit => IsNetworkClientProxy
            ? networkTrainingUnit
            : (productionQueue.Count > 0 ? productionQueue.Peek().Unit : null);
        public bool CanTrainUnits => isConstructed && buildingData != null && buildingData.CanTrainUnits;
        public BuildingData UpgradeTarget => buildingData != null ? buildingData.UpgradeTarget : null;
        private float UpgradeDuration => UpgradeTarget != null ? UpgradeTarget.BuildTime : 0f;

        // Events
        public event Action OnConstructionComplete;
        public event Action<UnitController> OnUnitProduced;
        public event Action<BuildingData> OnUpgradeComplete;

        #region Initialization

        /// <summary>Configure the building from data. Call before the first Update.</summary>
        public void Initialize(BuildingData data, int playerId, PlayerEconomy ownerEconomy, bool startConstructed = false)
        {
            buildingData = data;
            economy = ownerEconomy;
            EnsureFarmControllerIfNeeded();

            base.Initialize(data.MaxHealth, playerId);

            if (startConstructed)
            {
                constructionProgress = 1f;
                CompleteConstruction();
            }
            else
            {
                isConstructed = false;
                constructionProgress = 0f;
                constructionHpRemainder = 0f;
                constructionStartHealth = Mathf.Max(1, Mathf.RoundToInt(data.MaxHealth * InitialConstructionHealthFraction));
                SetHealth(constructionStartHealth);
                SetCollidersSolid(false);
                ApplyConstructionTint(true);

                // Register with the construction queue; free workers get dispatched automatically
                BuildingQueueManager.GetOrCreate().AddJob(this);
            }

            PathfindingManager.Instance?.NotifyObstaclesChanged();
            if (RtsNetworkContext.IsMultiplayerActive)
            {
                ApplyBuildingTeamTint(playerId);
            }
            if (Application.isPlaying && BuildingType == BuildingType.TownCenter)
            {
                MatchManager.GetOrCreate().RegisterTownCenter(this);
            }
        }

        private void ApplyBuildingTeamTint(int playerId)
        {
            if (networkTeamTintApplied || playerId < 0) return;
            networkTeamTintApplied = true;
            if (BuildingType == BuildingType.TownCenter && CurrentTier == 1) return; // TCs already have distinct team prefabs

            Color accent = RtsNetworkContext.GetTeamAccentColor(playerId);
            var renderers = GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] == null || renderers[i].material == null) continue;
                renderers[i].material.color = Color.Lerp(renderers[i].material.color, accent, 0.3f);
            }
        }

        /// <summary>
        /// Applies authoritative building state received from Photon Fusion on remote Clients.
        /// Mirrors visuals, collider solidity, pathfinding obstacles, upgrades, and HUD progress without local mutation.
        /// </summary>
        public void ApplyNetworkBuildingState(
            BuildingData syncedData,
            int netOwnerId,
            int netHealth,
            int netMaxHealth,
            bool netIsConstructed,
            float netConstructionProgress,
            bool netIsUpgrading,
            float netUpgradeProgress,
            int netQueueCount,
            float netProductionProgress,
            UnitData netTrainingUnit,
            int netWorkingBuilders,
            int netAssignedBuilders,
            bool netIsUnreachable)
        {
            bool firstInit = !networkProxyInitialized;
            bool wasConstructed = isConstructed;
            BuildingData prevData = buildingData;

            if (syncedData != null)
            {
                buildingData = syncedData;
            }
            EnsureFarmControllerIfNeeded();

            base.ApplyNetworkEntityState(netHealth, netMaxHealth, netOwnerId);
            economy = PlayerEconomy.GetForPlayer(netOwnerId);

            isConstructed = netIsConstructed;
            constructionProgress = netConstructionProgress;
            isUpgrading = netIsUpgrading;
            networkUpgradeProgress = netUpgradeProgress;
            networkProductionQueueCount = netQueueCount;
            networkProductionProgress = netProductionProgress;
            networkTrainingUnit = netTrainingUnit;
            NetworkWorkingBuilders = netWorkingBuilders;
            NetworkAssignedBuilders = netAssignedBuilders;
            NetworkIsUnreachable = netIsUnreachable;

            if (firstInit)
            {
                networkProxyInitialized = true;
                ApplyBuildingTeamTint(netOwnerId);
                SetCollidersSolid(isConstructed && !IsWalkable);
                if (isConstructed && !IsWalkable)
                {
                    PathfindingManager.GetOrCreate().NotifyObstacleAdded(gameObject, preferCircle: false);
                }
                if (BuildingType == BuildingType.TownCenter)
                {
                    MatchManager.GetOrCreate().RegisterTownCenter(this);
                }
            }

            // Handle construction completion transition on Client
            if (!firstInit && !wasConstructed && isConstructed)
            {
                SetCollidersSolid(!IsWalkable);
                if (!IsWalkable)
                {
                    PathfindingManager.GetOrCreate().NotifyObstacleAdded(gameObject, preferCircle: false);
                }
            }

            // Handle tier upgrade visual swap on Client (e.g. TownCenter T1 -> T2, Barracks T1 -> T2)
            if (!firstInit && prevData != null && syncedData != null && syncedData.Tier > prevData.Tier)
            {
                if (networkAppliedTintState)
                {
                    ApplyConstructionTint(false);
                    networkAppliedTintState = false;
                }
                if (syncedData.Prefab != null && syncedData.Prefab != prevData.Prefab)
                {
                    ApplyUpgradedPrefabVisuals(syncedData.Prefab);
                }
                SetCollidersSolid(!IsWalkable);
                PathfindingManager.GetOrCreate().RefreshObstacles(force: true);
            }

            bool shouldTint = !isConstructed || isUpgrading;
            if (shouldTint != networkAppliedTintState)
            {
                ApplyConstructionTint(shouldTint);
                networkAppliedTintState = shouldTint;
            }
        }

        protected override void Awake()
        {
            base.Awake();
            if (economy == null && ownerPlayerId >= 0) economy = PlayerEconomy.GetForPlayer(ownerPlayerId);
        }

        private void Start()
        {
            // Scene-placed buildings configured in the inspector rather than via Initialize()
            if (buildingData != null && maxHealth != buildingData.MaxHealth && currentHealth == maxHealth)
            {
                SetMaxHealth(buildingData.MaxHealth);
            }
            EnsureFarmControllerIfNeeded();

            if (isConstructed && !constructedEffectsApplied)
            {
                constructionProgress = 1f;
                SetCollidersSolid(!IsWalkable);
                ApplyConstructedEffects(buildingData);
            }
            else if (!isConstructed || IsWalkable)
            {
                SetCollidersSolid(false);
            }

            PathfindingManager.Instance?.NotifyObstaclesChanged();
            if (Application.isPlaying && BuildingType == BuildingType.TownCenter)
            {
                MatchManager.GetOrCreate().RegisterTownCenter(this);
            }
        }

        #endregion

        #region Construction

        private bool constructedEffectsApplied = false;

        /// <summary>Advance initial construction or an active upgrade (called by BuildingQueueManager).</summary>
        public void AddWorkProgress(float seconds)
        {
            if (isUpgrading) AddUpgradeProgress(seconds);
            else if (!isConstructed) AddConstructionProgress(seconds);
        }

        /// <summary>Advance construction (called by builders). Pass elapsed seconds of work.</summary>
        public void AddConstructionProgress(float seconds)
        {
            if (isConstructed || buildingData == null) return;

            float duration = Mathf.Max(0.01f, buildingData.BuildTime);
            float prevProgress = constructionProgress;
            constructionProgress = Mathf.Clamp01(constructionProgress + seconds / duration);
            float deltaProgress = constructionProgress - prevProgress;

            // Scale building HP up from initial ghost HP (10%) toward MaxHealth as workers construct it
            if (deltaProgress > 0f && IsAlive)
            {
                int hpGainTotal = Mathf.Max(0, maxHealth - constructionStartHealth);
                constructionHpRemainder += deltaProgress * hpGainTotal;
                int wholeGain = Mathf.FloorToInt(constructionHpRemainder);
                if (wholeGain > 0)
                {
                    constructionHpRemainder -= wholeGain;
                    Heal(wholeGain);
                }
            }

            if (constructionProgress >= 1f)
            {
                if (constructionHpRemainder >= 0.5f && IsAlive)
                {
                    Heal(Mathf.RoundToInt(constructionHpRemainder));
                    constructionHpRemainder = 0f;
                }
                CompleteConstruction();
            }
        }

        private void CompleteConstruction()
        {
            if (isConstructed && constructedEffectsApplied) return;

            isConstructed = true;
            SetCollidersSolid(!IsWalkable);
            ApplyConstructionTint(false);
            ApplyConstructedEffects(buildingData); // e.g. +population for houses

            // Update pathfinding obstacles incrementally (O(1) local clearance stamp) and push/teleport any units
            // standing inside newly solidified buildings (walkable buildings like Farms don't block or evict units).
            if (Application.isPlaying)
            {
                var pf = PathfindingManager.GetOrCreate();
                if (!IsWalkable)
                {
                    pf.NotifyObstacleAdded(gameObject, preferCircle: false);
                    pf.EvictUnitsFromBuilding(this);
                }
            }

            OnConstructionComplete?.Invoke();
        }

        /// <summary>
        /// Toggles physical collision on this building's colliders.
        /// While under construction, colliders are triggers (no physical blocking, still clickable
        /// via raycast, still measurable via ClosestPoint, and still detected by BuildingPlacer).
        /// </summary>
        private void SetCollidersSolid(bool solid)
        {
            foreach (var col in GetComponentsInChildren<Collider>())
            {
                if (col != null)
                {
                    col.isTrigger = !solid;
                }
            }
        }

        /// <summary>Seconds until construction finishes (0 once built).</summary>
        public float ConstructionTimeLeft =>
            isConstructed || buildingData == null ? 0f : buildingData.BuildTime * (1f - constructionProgress);

        // Construction-site look: tint the model until it is finished.
        private Renderer[] tintedRenderers;
        private Color[] originalColors;

        private void ApplyConstructionTint(bool underConstruction)
        {
            if (underConstruction)
            {
                tintedRenderers = GetComponentsInChildren<Renderer>();
                originalColors = new Color[tintedRenderers.Length];
                for (int i = 0; i < tintedRenderers.Length; i++)
                {
                    originalColors[i] = tintedRenderers[i].material.color;
                    tintedRenderers[i].material.color =
                        Color.Lerp(originalColors[i], new Color(1f, 0.85f, 0.3f), 0.6f);
                }
            }
            else if (tintedRenderers != null)
            {
                for (int i = 0; i < tintedRenderers.Length; i++)
                    if (tintedRenderers[i] != null) tintedRenderers[i].material.color = originalColors[i];
                tintedRenderers = null;
            }
        }

        private void EnsureFarmControllerIfNeeded()
        {
            if (buildingData != null && buildingData.Type == BuildingType.Farm && GetComponent<FarmController>() == null)
            {
                gameObject.AddComponent<FarmController>();
            }
        }

        private void ApplyConstructedEffects(BuildingData data)
        {
            if (constructedEffectsApplied || data == null) return;
            constructedEffectsApplied = true;

            if (economy == null) return;
            if (data.PopulationBonus > 0) economy.IncreaseMaxPopulation(data.PopulationBonus);
            if (data.Type == BuildingType.TownCenter) economy.SetTechTier(data.Tier);
        }

        #endregion

        #region Unit Production

        /// <summary>
        /// Queue a unit. Charges its cost immediately.
        /// For normal buildings (e.g. Town Center), reserves population.
        /// For conscription buildings (e.g. Barracks), despawns an existing worker so total population
        /// stays unchanged (never exceeding max population) while the troop trains.
        /// </summary>
        public bool TryQueueUnit(UnitData unit, out string reason)
        {
            reason = null;

            if (unit == null) { reason = "No unit specified"; return false; }
            if (!isConstructed) { reason = "Building is under construction"; return false; }
            if (isUpgrading) { reason = "Building is upgrading"; return false; }
            if (economy == null) { reason = "No PlayerEconomy"; return false; }
            if (MaxProductionQueue > 0 && productionQueue.Count >= MaxProductionQueue)
            {
                reason = $"Training queue full ({MaxProductionQueue}/{MaxProductionQueue})";
                return false;
            }
            if (!Array.Exists(buildingData.TrainableUnits ?? Array.Empty<UnitData>(), u => u == unit))
            {
                reason = $"{unit.UnitName} can't be trained here (tier {CurrentTier})";
                return false;
            }
            if (economy.TechTier < unit.RequiredTier) { reason = $"Requires tier {unit.RequiredTier}"; return false; }
            if (!economy.CanAfford(unit.Cost)) { reason = $"Can't afford ({unit.Cost})"; return false; }

            if (RequiresWorkerToTrain)
            {
                // Conscription: despawn unit.WorkerCost workers (e.g. 1 Cavalry, 2 Catapult, 4 Trebuchet);
                // their population transfers directly to the troop so total population never drops or exceeds cap.
                int workersNeeded = Mathf.Max(1, unit.WorkerCost);
                var recruits = FindWorkersToConscript(workersNeeded);
                if (recruits.Count < workersNeeded)
                {
                    reason = $"Requires {workersNeeded} worker(s) (only {recruits.Count} available)";
                    return false;
                }

                int absorbedPop = 0;
                UnitData recruitData = workerRefundData;
                for (int i = 0; i < recruits.Count; i++)
                {
                    var r = recruits[i];
                    absorbedPop += r.UnitData != null ? r.UnitData.PopulationCost : 1;
                    if (recruitData == null && r.UnitData != null) recruitData = r.UnitData;
                }
                if (workerRefundData == null && recruitData != null) workerRefundData = recruitData;

                int extraPop = Mathf.Max(0, unit.PopulationCost - absorbedPop);
                if (extraPop > 0 && !economy.CanAddPopulation(extraPop))
                {
                    reason = "Population cap reached (build houses)";
                    return false;
                }

                for (int i = 0; i < recruits.Count; i++)
                {
                    recruits[i].DespawnForConscription();
                }

                economy.SpendResources(unit.Cost);
                if (extraPop > 0) economy.AddPopulation(extraPop);

                productionQueue.Enqueue(new QueuedUnitEntry
                {
                    Unit = unit,
                    ConsumedWorkerCount = workersNeeded,
                    AbsorbedWorkerPop = absorbedPop,
                    ConscriptedWorkerData = recruitData
                });
                return true;
            }

            if (!economy.CanAddPopulation(unit.PopulationCost)) { reason = "Population cap reached (build houses)"; return false; }

            economy.SpendResources(unit.Cost);
            economy.AddPopulation(unit.PopulationCost);
            productionQueue.Enqueue(new QueuedUnitEntry
            {
                Unit = unit,
                ConsumedWorkerCount = 0,
                AbsorbedWorkerPop = 0,
                ConscriptedWorkerData = null
            });
            return true;
        }

        /// <summary>Cancel the most recently queued unit and refund it. Returns the unit or null.</summary>
        public UnitData CancelLastQueued()
        {
            if (productionQueue.Count == 0) return null;

            var all = new List<QueuedUnitEntry>(productionQueue);
            QueuedUnitEntry canceled = all[all.Count - 1];
            all.RemoveAt(all.Count - 1);

            productionQueue.Clear();
            foreach (var u in all) productionQueue.Enqueue(u);
            if (productionQueue.Count == 0) productionTimer = 0f;

            Refund(canceled);
            return canceled.Unit;
        }

        private void Refund(QueuedUnitEntry entry)
        {
            if (economy != null)
            {
                economy.AddResources(entry.Unit.Cost);
            }

            if (entry.ConsumedWorkerCount > 0)
            {
                // Return all conscripted workers to the field so population stays balanced
                UnitData wData = entry.ConscriptedWorkerData != null ? entry.ConscriptedWorkerData : workerRefundData;
                int extraPop = Mathf.Max(0, entry.Unit.PopulationCost - entry.AbsorbedWorkerPop);
                if (extraPop > 0) economy?.RemovePopulation(extraPop);

                if (wData != null && (wData.Prefab != null || fallbackUnitPrefab != null))
                {
                    for (int i = 0; i < entry.ConsumedWorkerCount; i++)
                    {
                        SpawnUnit(new QueuedUnitEntry { Unit = wData }, isRefundRespawn: true);
                    }
                }
                else
                {
                    economy?.RemovePopulation(entry.AbsorbedWorkerPop);
                }
            }
            else
            {
                economy?.RemovePopulation(entry.Unit.PopulationCost);
            }
        }

        private List<WorkerController> FindWorkersToConscript(int count)
        {
            var freeWorkers = new List<WorkerController>();
            var busyWorkers = new List<WorkerController>();

            Vector3 here = transform.position;
            var allWorkers = EntityRegistry.AllWorkers;
            for (int i = 0; i < allWorkers.Count; i++)
            {
                var w = allWorkers[i];
                if (w == null || !w.IsAlive || w.IsConscripted || !w.gameObject.activeInHierarchy) continue;
                if (!w.BelongsTo(ownerPlayerId)) continue;

                if (w.IsFree) freeWorkers.Add(w);
                else busyWorkers.Add(w);
            }

            freeWorkers.Sort((a, b) =>
                (a.transform.position - here).sqrMagnitude.CompareTo((b.transform.position - here).sqrMagnitude));
            busyWorkers.Sort((a, b) =>
                (a.transform.position - here).sqrMagnitude.CompareTo((b.transform.position - here).sqrMagnitude));

            // Prefer idle free workers first, then fill any remaining slots with closest active workers
            var result = new List<WorkerController>(count);
            for (int i = 0; i < freeWorkers.Count && result.Count < count; i++) result.Add(freeWorkers[i]);
            for (int i = 0; i < busyWorkers.Count && result.Count < count; i++) result.Add(busyWorkers[i]);
            return result;
        }

        private void UpdateProduction(float dt)
        {
            if (!isConstructed || isUpgrading || productionQueue.Count == 0) return;

            productionTimer += dt;
            if (productionTimer >= productionQueue.Peek().Unit.TrainTime)
            {
                productionTimer = 0f;
                SpawnUnit(productionQueue.Dequeue(), isRefundRespawn: false);
            }
        }

        private void SpawnUnit(QueuedUnitEntry entry, bool isRefundRespawn)
        {
            UnitData data = entry.Unit;
            GameObject prefab = data.Prefab != null ? data.Prefab : fallbackUnitPrefab;
            if (prefab == null)
            {
                Debug.LogError($"[{name}] No prefab for {data.UnitName}: assign UnitData.Prefab or the fallback prefab.", this);
                if (!isRefundRespawn) Refund(entry);
                return;
            }

            Vector3 pos = spawnPoint != null ? spawnPoint.position : transform.position - transform.forward * 4f;
            if (pos.y < 0.5f) pos.y = 1.0f;
            Vector2 jitter = UnityEngine.Random.insideUnitCircle * 1.2f; // keep units from stacking visually
            pos += new Vector3(jitter.x, 0f, jitter.y);
            if (Application.isPlaying)
            {
                pos = PathfindingManager.GetOrCreate().GetSafeSpawnPosition(pos, 0.5f);
            }

            UnitController unit;
            if (RtsNetworkContext.IsMultiplayerActive)
            {
                unit = RtsNetworkContext.SpawnUnit(data, pos, Quaternion.identity, ownerPlayerId, economy);
                if (unit == null)
                {
                    Debug.LogError($"[{name}] Failed to network-spawn unit {data.UnitName}.", this);
                    if (!isRefundRespawn) Refund(entry);
                    return;
                }
            }
            else
            {
                var go = Instantiate(prefab, pos, Quaternion.identity);
                go.name = $"{data.UnitName}_{go.GetInstanceID()}";

                unit = go.GetComponent<UnitController>();
                if (unit == null)
                {
                    Debug.LogError($"[{name}] Prefab for {data.UnitName} has no UnitController.", go);
                    Destroy(go);
                    if (!isRefundRespawn) Refund(entry);
                    return;
                }

                unit.Initialize(data, ownerPlayerId);
            }

            // Free population when the unit actually dies in combat (not when conscripted)
            int popCost = data.PopulationCost;
            var owner = economy;
            unit.OnDestroyed += _ => { if (owner != null) owner.RemovePopulation(popCost); };

            if (!isRefundRespawn)
            {
                OnUnitProduced?.Invoke(unit);
            }
        }

        #endregion

        #region Upgrades

        /// <summary>
        /// Start upgrading to <see cref="BuildingData.UpgradeTarget"/>. Charges the target's cost
        /// and registers an upgrade construction job so workers must build the upgrade.
        /// Collision remains solid throughout the upgrade.
        /// </summary>
        public bool TryStartUpgrade(out string reason)
        {
            reason = null;
            var target = UpgradeTarget;

            if (target == null) { reason = "No further upgrade available"; return false; }
            if (!isConstructed) { reason = "Building is under construction"; return false; }
            if (isUpgrading) { reason = "Already upgrading"; return false; }
            if (economy == null) { reason = "No PlayerEconomy"; return false; }
            if (economy.TechTier < target.RequiredTier) { reason = $"Requires Town Center tier {target.RequiredTier}"; return false; }
            if (!economy.CanAfford(target.Cost)) { reason = $"Can't afford ({target.Cost})"; return false; }

            economy.SpendResources(target.Cost);
            isUpgrading = true;
            upgradeTimer = 0f;
            SetCollidersSolid(!IsWalkable); // Keep collision solid during upgrades
            ApplyConstructionTint(true);

            // Queue upgrade so free workers are dispatched (and manual builders can help)
            BuildingQueueManager.GetOrCreate().AddJob(this);
            return true;
        }

        /// <summary>Advance an active upgrade (called by BuildingQueueManager as workers build it).</summary>
        public void AddUpgradeProgress(float seconds)
        {
            if (!isUpgrading || UpgradeTarget == null) return;

            float duration = Mathf.Max(0.01f, UpgradeDuration);
            upgradeTimer = Mathf.Min(duration, upgradeTimer + seconds);
            if (upgradeTimer >= duration) CompleteUpgrade();
        }

        /// <summary>Cancel an in-progress upgrade and refund its cost.</summary>
        public bool CancelUpgrade()
        {
            if (!isUpgrading) return false;

            economy?.AddResources(UpgradeTarget.Cost);
            isUpgrading = false;
            upgradeTimer = 0f;
            ApplyConstructionTint(false);
            return true;
        }

        private void CompleteUpgrade()
        {
            BuildingData old = buildingData;
            BuildingData next = old.UpgradeTarget;

            isUpgrading = false;
            upgradeTimer = 0f;
            ApplyConstructionTint(false);
            buildingData = next;

            SetMaxHealth(next.MaxHealth);

            // Swap visual geometry/materials if the upgraded tier defines a distinct prefab (e.g. TownCenter_T2)
            if (next.Prefab != null && next.Prefab != old.Prefab)
            {
                ApplyUpgradedPrefabVisuals(next.Prefab);
            }

            SetCollidersSolid(!IsWalkable);

            if (economy != null)
            {
                int popDelta = next.PopulationBonus - old.PopulationBonus;
                if (popDelta > 0) economy.IncreaseMaxPopulation(popDelta);
                if (next.Type == BuildingType.TownCenter) economy.SetTechTier(next.Tier);
            }

            if (Application.isPlaying)
            {
                var pf = PathfindingManager.GetOrCreate();
                pf.RefreshObstacles(force: true);
                if (!IsWalkable) pf.EvictUnitsFromBuilding(this);
            }

            OnUpgradeComplete?.Invoke(next);
        }

        /// <summary>
        /// Updates this building's mesh, scale, materials, collider size, and decorative child meshes
        /// from <paramref name="targetPrefab"/> in place so all existing references (workers, UI, queues) remain valid.
        /// </summary>
        private void ApplyUpgradedPrefabVisuals(GameObject targetPrefab)
        {
            // Preserve current bottom ground Y (e.g. y = 0)
            float bottomY = 0f;
            var currentRend = GetComponent<Renderer>();
            if (currentRend != null) bottomY = currentRend.bounds.min.y;

            // Remove old decorative child visuals (keep SpawnPoint intact)
            for (int i = transform.childCount - 1; i >= 0; i--)
            {
                Transform child = transform.GetChild(i);
                if (child == spawnPoint || child.name == "SpawnPoint") continue;
                Destroy(child.gameObject);
            }

            // Update root scale & mesh/materials
            Vector3 oldScale = transform.localScale;
            transform.localScale = targetPrefab.transform.localScale;

            var srcFilter = targetPrefab.GetComponent<MeshFilter>();
            var dstFilter = GetComponent<MeshFilter>();
            if (srcFilter != null && dstFilter != null)
            {
                dstFilter.sharedMesh = srcFilter.sharedMesh;
            }

            var srcRend = targetPrefab.GetComponent<Renderer>();
            var dstRend = GetComponent<Renderer>();
            if (srcRend != null && dstRend != null)
            {
                dstRend.sharedMaterials = srcRend.sharedMaterials;
                dstRend.enabled = srcRend.enabled;
            }

            var srcBox = targetPrefab.GetComponent<BoxCollider>();
            var dstBox = GetComponent<BoxCollider>();
            if (srcBox != null && dstBox != null)
            {
                dstBox.center = srcBox.center;
                dstBox.size = srcBox.size;
            }

            // Re-seat bottom on ground if height changed
            if (dstRend != null)
            {
                float newBottomY = dstRend.bounds.min.y;
                transform.position += new Vector3(0f, bottomY - newBottomY, 0f);
            }
            else if (Mathf.Abs(transform.localScale.y - oldScale.y) > 0.001f)
            {
                transform.position += new Vector3(0f, (transform.localScale.y - oldScale.y) * 0.5f, 0f);
            }

            // Instantiate decorative visual children from the upgraded prefab (skip SpawnPoint; keep ours)
            for (int i = 0; i < targetPrefab.transform.childCount; i++)
            {
                Transform srcChild = targetPrefab.transform.GetChild(i);
                if (srcChild.name == "SpawnPoint")
                {
                    if (spawnPoint != null) spawnPoint.localPosition = srcChild.localPosition;
                    continue;
                }

                var clone = Instantiate(srcChild.gameObject, transform);
                clone.name = srcChild.name;
                clone.transform.localPosition = srcChild.localPosition;
                clone.transform.localRotation = srcChild.localRotation;
                clone.transform.localScale = srcChild.localScale;
            }
        }

        #endregion

        #region Unity Lifecycle

        private void Update()
        {
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative) return;
            if (!IsAlive) return;

            // Construction and upgrade progress are handled by BuildingQueueManager
            // (speed depends on assigned workers)

            UpdateProduction(Time.deltaTime);
        }

        protected override void Die()
        {
            // Refund nothing on destruction, but release reserved population and the supply bonus
            if (economy != null)
            {
                foreach (var entry in productionQueue) economy.RemovePopulation(entry.Unit.PopulationCost);
                if (constructedEffectsApplied && buildingData != null && buildingData.PopulationBonus > 0)
                    economy.DecreaseMaxPopulation(buildingData.PopulationBonus);
            }
            productionQueue.Clear();

            base.Die();
            PathfindingManager.Instance?.NotifyObstacleRemoved(gameObject);
            RtsNetworkContext.DespawnObject(gameObject, 0.5f);
        }

        protected override void OnDestroy()
        {
            base.OnDestroy();
            if (Application.isPlaying)
            {
                PathfindingManager.Instance?.NotifyObstacleRemoved(gameObject);
            }
        }

        #endregion
    }
}
