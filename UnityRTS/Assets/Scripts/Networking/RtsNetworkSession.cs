using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using Fusion;
using Fusion.Sockets;
using UnityEngine;
using RTS.Buildings;
using RTS.Construction;
using RTS.Core;
using RTS.Data;
using RTS.Economy;
using RTS.Input;
using RTS.Pathfinding;
using RTS.Units;

namespace RTS.Networking
{
    /// <summary>
    /// Photon Fusion 2 session manager & full-screen Main Menu / Synchronized 1v1 Lobby:
    /// - Launches into a clean Main Menu with 2 options: Host Game, Join Game.
    /// - Waits until BOTH players have joined the room and established connection (2/2).
    /// - Generates a fresh random procedural map seed for every new match.
    /// - Runs a 2-way ready handshake so BOTH players gain control simultaneously once
    ///   both maps, economies, Town Centers, and Fog of War are cleanly initialized.
    /// </summary>
    public class RtsNetworkSession : MonoBehaviour, INetworkRunnerCallbacks
    {
        public static RtsNetworkSession Instance { get; private set; }

        [Header("Catalog & Match Setup")]
        [SerializeField] private RtsNetworkCatalog catalog;
        [SerializeField] private string defaultRoomName = "RTS-1v1";
        [SerializeField] private int maxPlayers = 2;
        [SerializeField] private Vector3 player0TownCenterPos = new Vector3(-84f, 1.5f, -84f);
        [SerializeField] private Vector3 player1TownCenterPos = new Vector3(84f, 1.5f, 84f);
        [Tooltip("Shows the Main Menu / Lobby / In-Game Status UI.")]
        [SerializeField] private bool showLobbyOverlay = true;

        public RtsNetworkCatalog Catalog => catalog;
        public NetworkRunner Runner => runner;
        public bool IsConnected => runner != null && runner.IsRunning;
        public bool IsConnecting { get; private set; }
        public string StatusMessage { get; private set; } = "Enter a room name and choose Host Game or Join Game.";

        private NetworkRunner runner;
        private string roomNameInput;
        private string activeRoomName = "";
        private Texture2D menuBackdropTexture;

        // Host-side player slot mapping: PlayerRef -> 0 (Host) or 1 (Client)
        private readonly Dictionary<PlayerRef, int> playerSlots = new Dictionary<PlayerRef, int>();
        private readonly Dictionary<int, NetworkPlayerState> playerStates = new Dictionary<int, NetworkPlayerState>();
        private NetworkMatchController hostMatchController;
        private bool matchGenerationStarted;

        public static RtsNetworkSession GetOrCreate()
        {
            if (Instance != null) return Instance;
            Instance = FindFirstObjectByType<RtsNetworkSession>();
            if (Instance != null) return Instance;
            var go = new GameObject("RtsNetworkSession");
            Instance = go.AddComponent<RtsNetworkSession>();
            return Instance;
        }

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            if (catalog == null)
            {
                catalog = Resources.Load<RtsNetworkCatalog>("RtsNetworkCatalog");
            }
            roomNameInput = string.IsNullOrWhiteSpace(defaultRoomName) ? "RTS-1v1" : defaultRoomName;

            menuBackdropTexture = new Texture2D(1, 1);
            menuBackdropTexture.SetPixel(0, 0, new Color(0.06f, 0.08f, 0.11f, 0.94f));
            menuBackdropTexture.Apply();

            // Lock gameplay controls until both players join & synchronized map generation completes
            if (showLobbyOverlay)
            {
                RtsNetworkContext.SetGameplayControlEnabled(false);
            }
        }

        private void OnDestroy()
        {
            if (menuBackdropTexture != null) Destroy(menuBackdropTexture);

            if (Instance == this)
            {
                RtsNetworkContext.SetGameplayControlEnabled(true);
                RtsNetworkContext.SetMultiplayerState(false, isAuthoritative: true, localPlayerId: 0);
                RtsNetworkContext.UnitSpawner = null;
                RtsNetworkContext.BuildingSpawner = null;
                RtsNetworkContext.ObjectDespawner = null;
                Instance = null;
            }
        }

        public int GetPlayerSlot(PlayerRef playerRef)
        {
            if (playerSlots.TryGetValue(playerRef, out int slot)) return slot;
            if (runner != null && runner.IsServer && playerRef == runner.LocalPlayer) return 0;
            return 1;
        }

        public void RegisterPlayerState(NetworkPlayerState state)
        {
            if (state == null) return;
            playerStates[state.PlayerSlot] = state;
            if (state.OwnerRef != PlayerRef.None)
            {
                playerSlots[state.OwnerRef] = state.PlayerSlot;
            }
        }

        /// <summary>Screen rect occupied by the top-right in-game status badge (IMGUI top-left coords).</summary>
        public Rect GetOverlayRect()
        {
            if (!showLobbyOverlay) return Rect.zero;
            if (!RtsNetworkContext.IsGameplayControlEnabled)
            {
                // Full screen blocked while Main Menu / Waiting Room / Loading screen is active
                return new Rect(0, 0, Screen.width, Screen.height);
            }
            const float w = 310f;
            return new Rect(Screen.width - w - 12f, 10f, w, 92f);
        }

        public async void StartHost(string roomName = null)
        {
            await StartSessionAsync(GameMode.Host, roomName);
        }

        public async void StartClient(string roomName = null)
        {
            await StartSessionAsync(GameMode.Client, roomName);
        }

        public async void Disconnect()
        {
            RtsNetworkContext.SetGameplayControlEnabled(false);

            if (runner != null)
            {
                StatusMessage = "Disconnecting...";
                await runner.Shutdown();
                if (runner != null) Destroy(runner.gameObject);
                runner = null;
            }

            playerSlots.Clear();
            playerStates.Clear();
            hostMatchController = null;
            matchGenerationStarted = false;
            IsConnecting = false;
            activeRoomName = "";

            CleanupSceneForFreshMatch();

            RtsNetworkContext.UnitSpawner = null;
            RtsNetworkContext.BuildingSpawner = null;
            RtsNetworkContext.ObjectDespawner = null;
            RtsNetworkContext.SetMultiplayerState(false, isAuthoritative: true, localPlayerId: 0);
            StatusMessage = "Returned to Main Menu.";
        }

        private async Task StartSessionAsync(GameMode mode, string customRoomName)
        {
            if (IsConnecting || IsConnected) return;

            if (catalog == null)
            {
                StatusMessage = "ERROR: RtsNetworkCatalog missing! Run RTS > Setup Photon Fusion Multiplayer.";
                Debug.LogError($"[RtsNetworkSession] {StatusMessage}");
                return;
            }

            string sessionName = string.IsNullOrWhiteSpace(customRoomName) ? roomNameInput : customRoomName;
            if (string.IsNullOrWhiteSpace(sessionName)) sessionName = "RTS-1v1";

            IsConnecting = true;
            activeRoomName = sessionName;
            RtsNetworkContext.SetGameplayControlEnabled(false);
            StatusMessage = mode == GameMode.Host
                ? $"Creating room '{sessionName}'..."
                : $"Joining room '{sessionName}'...";

            CleanupSceneForFreshMatch();

            var runnerGo = new GameObject("FusionNetworkRunner");
            runner = runnerGo.AddComponent<NetworkRunner>();
            runner.ProvideInput = false; // RTS uses event-driven authoritative command RPCs
            runner.AddCallbacks(this);

            var sceneManager = runnerGo.AddComponent<NetworkSceneManagerDefault>();
            var objectProvider = runnerGo.AddComponent<NetworkObjectProviderDefault>();

            Time.timeScale = 1f;

            var startArgs = new StartGameArgs
            {
                GameMode = mode,
                SessionName = sessionName,
                PlayerCount = maxPlayers,
                SceneManager = sceneManager,
                ObjectProvider = objectProvider
            };

            StartGameResult result = await runner.StartGame(startArgs);
            IsConnecting = false;

            if (!result.Ok)
            {
                StatusMessage = $"Connection failed: {result.ShutdownReason}";
                Debug.LogError($"[RtsNetworkSession] StartGame failed: {result.ShutdownReason} ({result.ErrorMessage})");
                if (runner != null) Destroy(runner.gameObject);
                runner = null;
                RtsNetworkContext.SetMultiplayerState(false, isAuthoritative: true, localPlayerId: 0);
                return;
            }

            bool isHost = runner.IsServer;
            int localSlot = isHost ? 0 : 1;

            RtsNetworkContext.UnitSpawner = SpawnUnitNetworked;
            RtsNetworkContext.BuildingSpawner = SpawnBuildingNetworked;
            RtsNetworkContext.ObjectDespawner = DespawnObjectNetworked;
            RtsNetworkContext.SetMultiplayerState(active: true, isAuthoritative: isHost, localPlayerId: localSlot);

            if (isHost)
            {
                InitializeHostWaitingRoom();
                StatusMessage = $"Room '{sessionName}' open — waiting for Player 2...";
            }
            else
            {
                StatusMessage = $"Connected to '{sessionName}' — waiting for match start...";
            }
        }

        /// <summary>
        /// Stage 1 (Host only): Spawns NetworkMatchController in WaitingForPlayers phase.
        /// No map or Town Centers are created until Player 2 joins and establishes connection.
        /// </summary>
        private void InitializeHostWaitingRoom()
        {
            if (runner == null || !runner.IsServer) return;

            matchGenerationStarted = false;
            playerSlots.Clear();
            playerSlots[runner.LocalPlayer] = 0;

            if (catalog.MatchControllerPrefab != null)
            {
                var obj = runner.Spawn(
                    catalog.MatchControllerPrefab,
                    Vector3.zero,
                    Quaternion.identity,
                    runner.LocalPlayer,
                    (r, netObj) =>
                    {
                        var mc = netObj.GetComponent<NetworkMatchController>();
                        if (mc != null)
                        {
                            mc.PhaseByte = (byte)NetworkMatchPhase.WaitingForPlayers;
                            mc.ConnectedPlayerCount = 1;
                            mc.MapSeed = 0;
                            mc.Tc0Position = player0TownCenterPos;
                            mc.Tc1Position = player1TownCenterPos;
                            mc.HostMapReady = false;
                            mc.ClientMapReady = false;
                            mc.MatchStarted = false;
                            mc.MatchEnded = false;
                            mc.WinnerPlayerId = -1;
                        }
                    });
                hostMatchController = obj != null ? obj.GetComponent<NetworkMatchController>() : null;
            }
        }

        /// <summary>
        /// Stage 2 (Host only, triggered once BOTH players are connected):
        /// Generates a fresh random MapSeed, spawns both PlayerStates and Town Centers,
        /// generates the deterministic map on Host, and signals Client to generate & confirm ready.
        /// </summary>
        private void BeginSynchronizedMatchSetup(PlayerRef clientPlayerRef)
        {
            if (matchGenerationStarted || runner == null || !runner.IsServer) return;
            matchGenerationStarted = true;

            int chosenSeed = Environment.TickCount ^ Guid.NewGuid().GetHashCode();
            if (chosenSeed == 0) chosenSeed = 1337;

            if (hostMatchController == null) hostMatchController = NetworkMatchController.Instance;
            if (hostMatchController != null)
            {
                hostMatchController.ConnectedPlayerCount = 2;
                hostMatchController.MapSeed = chosenSeed;
                hostMatchController.Tc0Position = player0TownCenterPos;
                hostMatchController.Tc1Position = player1TownCenterPos;
                hostMatchController.HostMapReady = false;
                hostMatchController.ClientMapReady = false;
                hostMatchController.PhaseByte = (byte)NetworkMatchPhase.GeneratingMap;
            }

            // 1. Generate brand-new random map deterministically on Host
            var gen = FindFirstObjectByType<ProceduralMapGenerator>();
            if (gen != null)
            {
                gen.GenerateMap(
                    overrideSeed: chosenSeed,
                    explicitTc0: new Vector2(player0TownCenterPos.x, player0TownCenterPos.z),
                    explicitTc1: new Vector2(player1TownCenterPos.x, player1TownCenterPos.z));
            }

            // 2. Create authoritative economies & NetworkPlayerStates for Player 0 (Host) & Player 1 (Client)
            var econ0 = EnsureAuthoritativeEconomy(0);
            var econ1 = EnsureAuthoritativeEconomy(1);
            SpawnPlayerStateForSlot(0, runner.LocalPlayer, econ0);
            SpawnPlayerStateForSlot(1, clientPlayerRef, econ1);

            // 3. Spawn both Town Centers in opposite corners (SW for P0, NE for P1)
            BuildingData tcData = catalog.GetBuildingData(BuildingType.TownCenter, tier: 1);
            if (tcData != null)
            {
                SpawnBuildingNetworked(tcData, player0TownCenterPos, Quaternion.Euler(0f, 180f, 0f), 0, econ0, startConstructed: true);
                SpawnBuildingNetworked(tcData, player1TownCenterPos, Quaternion.identity, 1, econ1, startConstructed: true);
            }
            else
            {
                Debug.LogError("[RtsNetworkSession] TownCenter T1 BuildingData missing from RtsNetworkCatalog!");
            }

            PathfindingManager.GetOrCreate().RefreshObstacles(force: true);

            if (hostMatchController != null)
            {
                hostMatchController.HostMapReady = true;
            }

            StatusMessage = "Map generated — synchronizing with Player 2...";
            Debug.Log($"[RtsNetworkSession] Host generated random map (seed {chosenSeed}) and spawned match entities; waiting for Client ready.");
        }

        /// <summary>
        /// Stage 3 (Host AND Client simultaneously when NetworkMatchController.Phase becomes Playing):
        /// Configures team selection, snaps camera to local Town Center, resets Fog of War cleanly
        /// (preventing any center-map reveal), and unlocks player controls at the exact same moment.
        /// </summary>
        public void ActivateMatchGameplay()
        {
            int localSlot = RtsNetworkContext.LocalPlayerId;
            bool isHost = runner != null && runner.IsServer;

            var selection = FindFirstObjectByType<UnitSelection>();
            if (selection != null) selection.SetControlledPlayerId(localSlot);

            var placer = FindFirstObjectByType<BuildingPlacer>();
            if (placer != null) placer.SetLocalPlayer(localSlot, PlayerEconomy.GetForPlayer(localSlot));

            MatchManager.GetOrCreate().ResetForMultiplayerMatch(localSlot);

            // Frame camera over this player's own Town Center (SW for P0, NE for P1)
            Vector3 tcPos = localSlot == 0 ? player0TownCenterPos : player1TownCenterPos;
            var cam = Camera.main;
            if (cam != null)
            {
                var camCtrl = cam.GetComponent<RtsCameraController>();
                if (camCtrl != null) camCtrl.FocusOnWorldPosition(tcPos);
                else cam.transform.position = new Vector3(tcPos.x, 24f, tcPos.z - 22f);
            }

            // Reset Fog of War cleanly AFTER both Town Centers are placed in their true corners
            var fog = FogOfWarManager.Instance;
            if (fog != null)
            {
                fog.SetLocalPlayerId(localSlot);
            }

            // Refresh HUD bindings and unlock gameplay controls for both players simultaneously
            RtsNetworkContext.SetMultiplayerState(active: true, isAuthoritative: isHost, localPlayerId: localSlot);
            RtsNetworkContext.SetGameplayControlEnabled(true);

            StatusMessage = isHost
                ? $"HOST (Player 1 / Blue) — Room '{activeRoomName}'"
                : $"CLIENT (Player 2 / Red) — Room '{activeRoomName}'";

            Debug.Log($"[RtsNetworkSession] Match started! Gameplay control unlocked for Player {localSlot + 1}.");
        }

        private PlayerEconomy EnsureAuthoritativeEconomy(int slot)
        {
            PlayerEconomy econ = PlayerEconomy.GetForPlayer(slot);
            if (econ == null || econ.OwnerPlayerId != slot)
            {
                var go = new GameObject($"PlayerEconomy_P{slot}");
                econ = go.AddComponent<PlayerEconomy>();
                econ.SetOwnerPlayerId(slot);
            }
            econ.ResetToMatchDefaults();
            return econ;
        }

        private void SpawnPlayerStateForSlot(int slot, PlayerRef ownerRef, PlayerEconomy economy)
        {
            if (catalog.PlayerStatePrefab == null || runner == null) return;

            runner.Spawn(
                catalog.PlayerStatePrefab,
                Vector3.zero,
                Quaternion.identity,
                ownerRef == PlayerRef.None ? runner.LocalPlayer : ownerRef,
                (r, obj) =>
                {
                    var ps = obj.GetComponent<NetworkPlayerState>();
                    if (ps != null) ps.ConfigureOnHost(slot, ownerRef, economy);
                });
        }

        private void CleanupSceneForFreshMatch()
        {
            var buildings = FindObjectsByType<BuildingController>(FindObjectsSortMode.None);
            for (int i = 0; i < buildings.Length; i++)
            {
                if (buildings[i] == null) continue;
                var netObj = buildings[i].GetComponent<NetworkObject>();
                if (netObj == null || !netObj.IsValid)
                {
                    buildings[i].gameObject.SetActive(false);
                    Destroy(buildings[i].gameObject);
                }
            }

            var units = FindObjectsByType<UnitController>(FindObjectsSortMode.None);
            for (int i = 0; i < units.Length; i++)
            {
                if (units[i] == null) continue;
                var netObj = units[i].GetComponent<NetworkObject>();
                if (netObj == null || !netObj.IsValid)
                {
                    units[i].gameObject.SetActive(false);
                    Destroy(units[i].gameObject);
                }
            }

            var gen = FindFirstObjectByType<ProceduralMapGenerator>();
            if (gen != null)
            {
                gen.ClearGeneratedResources();
            }
        }

        #region Fusion Spawn / Despawn Hooks

        private UnitController SpawnUnitNetworked(UnitData data, Vector3 position, Quaternion rotation, int ownerPlayerId, PlayerEconomy ownerEconomy)
        {
            if (runner == null || !runner.IsServer || data == null || data.Prefab == null) return null;

            UnitController spawnedUnit = null;
            NetworkObject netObj = runner.Spawn(
                data.Prefab,
                position,
                rotation,
                FindPlayerRefForSlot(ownerPlayerId),
                (r, obj) =>
                {
                    var sync = obj.GetComponent<NetworkUnitSync>();
                    if (sync != null) sync.PrepareBeforeSpawn(data, ownerPlayerId);
                });

            if (netObj != null)
            {
                netObj.name = $"{data.UnitName}_P{ownerPlayerId}_{netObj.Id.Raw}";
                spawnedUnit = netObj.GetComponent<UnitController>();
                if (spawnedUnit != null)
                {
                    spawnedUnit.Initialize(data, ownerPlayerId);
                }
            }

            return spawnedUnit;
        }

        private BuildingController SpawnBuildingNetworked(
            BuildingData data,
            Vector3 position,
            Quaternion rotation,
            int ownerPlayerId,
            PlayerEconomy ownerEconomy,
            bool startConstructed)
        {
            if (runner == null || !runner.IsServer || data == null) return null;

            GameObject prefab = catalog != null ? catalog.GetBuildingPrefab(data, ownerPlayerId) : data.Prefab;
            if (prefab == null) return null;

            BuildingController spawnedBuilding = null;
            NetworkObject netObj = runner.Spawn(
                prefab,
                position,
                rotation,
                FindPlayerRefForSlot(ownerPlayerId),
                (r, obj) =>
                {
                    var sync = obj.GetComponent<NetworkBuildingSync>();
                    if (sync != null) sync.PrepareBeforeSpawn(data, ownerPlayerId, startConstructed, position, rotation);
                });

            if (netObj != null)
            {
                netObj.name = $"{data.BuildingName}_P{ownerPlayerId}_{netObj.Id.Raw}";
                spawnedBuilding = netObj.GetComponent<BuildingController>();
                if (spawnedBuilding != null)
                {
                    var econ = ownerEconomy ?? PlayerEconomy.GetForPlayer(ownerPlayerId);
                    spawnedBuilding.Initialize(data, ownerPlayerId, econ, startConstructed);
                }
            }

            return spawnedBuilding;
        }

        private void DespawnObjectNetworked(GameObject go, float delay)
        {
            if (go == null) return;
            if (runner == null || !runner.IsServer) return;

            if (delay <= 0f) DespawnNow(go);
            else StartCoroutine(DespawnAfterDelayRoutine(go, delay));
        }

        private IEnumerator DespawnAfterDelayRoutine(GameObject go, float delay)
        {
            yield return new WaitForSeconds(delay);
            DespawnNow(go);
        }

        private void DespawnNow(GameObject go)
        {
            if (go == null) return;
            if (runner != null && runner.IsRunning && go.TryGetComponent<NetworkObject>(out var netObj) && netObj.IsValid)
            {
                runner.Despawn(netObj);
            }
            else
            {
                Destroy(go);
            }
        }

        private PlayerRef FindPlayerRefForSlot(int slot)
        {
            foreach (var kv in playerSlots)
            {
                if (kv.Value == slot) return kv.Key;
            }
            return runner != null ? runner.LocalPlayer : PlayerRef.None;
        }

        #endregion

        #region Full-Screen Main Menu, Waiting Room, Loading Screen & In-Game Badge

        private void OnGUI()
        {
            if (!showLobbyOverlay) return;

            // 1. In-Game Playing / Ended: compact top-right status badge only
            if (IsConnected && RtsNetworkContext.IsGameplayControlEnabled)
            {
                DrawInGameBadge();
                return;
            }

            // 2. Full-screen backdrop while on Main Menu, Connecting, Waiting for Opponent, or Generating Map
            if (menuBackdropTexture != null)
            {
                GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), menuBackdropTexture);
            }

            if (!IsConnected && !IsConnecting)
            {
                DrawMainMenu();
            }
            else
            {
                DrawLobbyProgressScreen();
            }
        }

        private void DrawMainMenu()
        {
            const float w = 440f;
            const float h = 300f;
            Rect box = new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);

            GUILayout.BeginArea(box, GUI.skin.window);
            GUILayout.Space(12);
            GUILayout.Label("<size=24><b>MULTIPLAYER RTS</b></size>", CenteredRichLabel());
            GUILayout.Space(4);
            GUILayout.Label("<color=#9FB6CC>1v1 Host-Authoritative Match (Photon Fusion 2)</color>", CenteredRichLabel());

            GUILayout.Space(22);
            GUILayout.BeginHorizontal();
            GUILayout.Space(20);
            GUILayout.Label("Room Name:", GUILayout.Width(86f));
            roomNameInput = GUILayout.TextField(roomNameInput, 24);
            GUILayout.Space(20);
            GUILayout.EndHorizontal();

            GUILayout.Space(20);
            GUILayout.BeginHorizontal();
            GUILayout.Space(20);
            if (GUILayout.Button("Host Game", GUILayout.Height(46f)))
            {
                StartHost(roomNameInput);
            }
            GUILayout.Space(14);
            if (GUILayout.Button("Join Game", GUILayout.Height(46f)))
            {
                StartClient(roomNameInput);
            }
            GUILayout.Space(20);
            GUILayout.EndHorizontal();

            GUILayout.FlexibleSpace();
            GUILayout.Label($"<size=12><color=#C8D4E0>{StatusMessage}</color></size>", CenteredRichLabel());
            GUILayout.Space(10);
            GUILayout.EndArea();
        }

        private void DrawLobbyProgressScreen()
        {
            const float w = 460f;
            const float h = 230f;
            Rect box = new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);

            var mc = NetworkMatchController.Instance;
            int playerCount = CountActivePlayers();
            string headline;
            string detail;

            if (IsConnecting)
            {
                headline = "Connecting to Photon...";
                detail = StatusMessage;
            }
            else if (mc == null || mc.Phase == NetworkMatchPhase.WaitingForPlayers)
            {
                headline = "Waiting for Players";
                detail = runner != null && runner.IsServer
                    ? $"Room <b>{activeRoomName}</b> is open ({playerCount}/{maxPlayers}).\nWaiting for Player 2 to join..."
                    : $"Connected to room <b>{activeRoomName}</b>.\nWaiting for Host to start match...";
            }
            else
            {
                headline = "Generating Random Map...";
                detail = $"Seed: <b>{mc.MapSeed}</b>   ({playerCount}/{maxPlayers} connected)\nSynchronizing both players before start...";
            }

            GUILayout.BeginArea(box, GUI.skin.window);
            GUILayout.Space(16);
            GUILayout.Label($"<size=20><b>{headline}</b></size>", CenteredRichLabel());
            GUILayout.Space(14);
            GUILayout.Label($"<size=14>{detail}</size>", CenteredRichLabel());

            GUILayout.FlexibleSpace();
            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Cancel / Main Menu", GUILayout.Width(180f), GUILayout.Height(34f)))
            {
                Disconnect();
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUILayout.Space(14);
            GUILayout.EndArea();
        }

        private void DrawInGameBadge()
        {
            const float w = 310f;
            float x = Screen.width - w - 12f;
            int playerCount = CountActivePlayers();

            GUILayout.BeginArea(new Rect(x, 10f, w, 92f), GUI.skin.box);
            GUILayout.Label($"<b>{StatusMessage}</b>", RichLabel());
            GUILayout.Label($"Players: {playerCount}/{maxPlayers}   Authority: {(RtsNetworkContext.IsAuthoritative ? "Host" : "Remote Host")}");
            if (GUILayout.Button("Leave Match (Main Menu)"))
            {
                Disconnect();
            }
            GUILayout.EndArea();
        }

        private int CountActivePlayers()
        {
            int count = 0;
            if (runner != null && runner.IsRunning)
            {
                foreach (var _ in runner.ActivePlayers) count++;
            }
            return count;
        }

        private static GUIStyle RichLabel() => new GUIStyle(GUI.skin.label) { richText = true };

        private static GUIStyle CenteredRichLabel() => new GUIStyle(GUI.skin.label)
        {
            richText = true,
            alignment = TextAnchor.MiddleCenter,
            wordWrap = true
        };

        #endregion

        #region INetworkRunnerCallbacks (Fusion 2.1.3)

        public void OnPlayerJoined(NetworkRunner r, PlayerRef player)
        {
            if (!r.IsServer) return;

            if (player == r.LocalPlayer)
            {
                playerSlots[player] = 0;
                return;
            }

            if (!playerSlots.ContainsKey(player))
            {
                playerSlots[player] = 1;
                Debug.Log($"[RtsNetworkSession] Remote player {player} joined as Player 2 (slot 1).");

                if (!matchGenerationStarted)
                {
                    // Both players are now connected — generate fresh random map & start synchronized handshake!
                    BeginSynchronizedMatchSetup(player);
                }
                else if (playerStates.TryGetValue(1, out var ps1) && ps1 != null)
                {
                    ps1.OwnerRef = player;
                }
            }
        }

        public void OnPlayerLeft(NetworkRunner r, PlayerRef player)
        {
            if (!r.IsServer) return;
            if (playerSlots.TryGetValue(player, out int slot))
            {
                playerSlots.Remove(player);
                if (playerStates.TryGetValue(slot, out var ps) && ps != null)
                {
                    ps.OwnerRef = PlayerRef.None;
                }
                if (hostMatchController != null)
                {
                    hostMatchController.ConnectedPlayerCount = playerSlots.Count;
                }
                Debug.Log($"[RtsNetworkSession] Player slot {slot} disconnected.");
            }
        }

        public void OnShutdown(NetworkRunner r, ShutdownReason shutdownReason)
        {
            StatusMessage = $"Disconnected ({shutdownReason})";
            IsConnecting = false;
            matchGenerationStarted = false;
            hostMatchController = null;
            playerSlots.Clear();
            playerStates.Clear();

            RtsNetworkContext.SetGameplayControlEnabled(false);
            RtsNetworkContext.UnitSpawner = null;
            RtsNetworkContext.BuildingSpawner = null;
            RtsNetworkContext.ObjectDespawner = null;
            RtsNetworkContext.SetMultiplayerState(false, isAuthoritative: true, localPlayerId: 0);
        }

        public void OnConnectedToServer(NetworkRunner r)
        {
            Debug.Log("[RtsNetworkSession] Connected to Photon Fusion server.");
        }

        public void OnDisconnectedFromServer(NetworkRunner r, NetDisconnectReason reason)
        {
            StatusMessage = $"Disconnected: {reason}";
        }

        public void OnConnectFailed(NetworkRunner r, NetAddress remoteAddress, NetConnectFailedReason reason)
        {
            StatusMessage = $"Connect failed: {reason}";
        }

        public void OnObjectExitAOI(NetworkRunner r, NetworkObject obj, PlayerRef player) { }
        public void OnObjectEnterAOI(NetworkRunner r, NetworkObject obj, PlayerRef player) { }
        public void OnInput(NetworkRunner r, NetworkInput input) { }
        public void OnInputMissing(NetworkRunner r, PlayerRef player, NetworkInput input) { }
        public void OnConnectRequest(NetworkRunner r, NetworkRunnerCallbackArgs.ConnectRequest request, byte[] token) { }
        public void OnUserSimulationMessage(NetworkRunner r, SimulationMessagePtr message) { }
        public void OnSessionListUpdated(NetworkRunner r, List<SessionInfo> sessionList) { }
        public void OnCustomAuthenticationResponse(NetworkRunner r, Dictionary<string, object> data) { }
        public void OnHostMigration(NetworkRunner r, HostMigrationToken hostMigrationToken) { }
        public void OnReliableDataReceived(NetworkRunner r, PlayerRef player, ReliableKey key, ArraySegment<byte> data) { }
        public void OnReliableDataReceived(NetworkRunner r, PlayerRef player, ReliableKey key, ReadOnlySpan<byte> data) { }
        public void OnReliableDataProgress(NetworkRunner r, PlayerRef player, ReliableKey key, float progress) { }
        public void OnSceneLoadDone(NetworkRunner r) { }
        public void OnSceneLoadStart(NetworkRunner r) { }

        #endregion
    }
}
