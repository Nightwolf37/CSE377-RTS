using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;
using RTS.Buildings;
using RTS.Data;
using RTS.Entities;
using RTS.Networking;

namespace RTS.Core
{
    public enum MatchState
    {
        Playing,
        Victory,
        Defeat
    }

    /// <summary>
    /// Tracks match win/lose conditions:
    /// - Victory: all enemy Town Centers are destroyed.
    /// - Defeat: all local player Town Centers are destroyed.
    /// Automatically discovers and monitors Town Centers and exposes restart/observe controls.
    /// </summary>
    public class MatchManager : MonoBehaviour
    {
        public static MatchManager Instance { get; private set; }

        [Header("Match Configuration")]
        [SerializeField] private int localPlayerId = 0;
        [Tooltip("Pause Time.timeScale when Victory or Defeat triggers.")]
        [SerializeField] private bool pauseOnMatchEnd = true;

        private readonly HashSet<BuildingController> trackedTownCenters = new HashSet<BuildingController>();
        private float previousTimeScale = 1f;

        public MatchState State { get; private set; } = MatchState.Playing;
        public int LocalPlayerId => localPlayerId;
        public int WinnerPlayerId { get; private set; } = -1;
        public string ResultReason { get; private set; } = "";
        public float ElapsedMatchTime { get; private set; } = 0f;
        public bool IsMatchOver => State != MatchState.Playing;

        public event Action<MatchState, int, string> OnMatchEnded;

        public static MatchManager GetOrCreate()
        {
            if (Instance != null) return Instance;

            Instance = FindFirstObjectByType<MatchManager>();
            if (Instance != null) return Instance;

            var go = new GameObject("MatchManager");
            Instance = go.AddComponent<MatchManager>();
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
        }

        private void Start()
        {
            DiscoverTownCenters();
        }

        private void OnDestroy()
        {
            foreach (var tc in trackedTownCenters)
            {
                if (tc != null) tc.OnDestroyed -= HandleTownCenterDestroyed;
            }
            trackedTownCenters.Clear();

            if (Instance == this)
            {
                if (pauseOnMatchEnd && IsMatchOver && Time.timeScale == 0f)
                {
                    Time.timeScale = 1f;
                }
                Instance = null;
            }
        }

        private void Update()
        {
            if (State == MatchState.Playing)
            {
                ElapsedMatchTime += Time.deltaTime;
            }
        }

        /// <summary>Scan the scene and subscribe to every active Town Center.</summary>
        public void DiscoverTownCenters()
        {
            var buildings = FindObjectsByType<BuildingController>(FindObjectsSortMode.None);
            for (int i = 0; i < buildings.Length; i++)
            {
                RegisterTownCenter(buildings[i]);
            }
        }

        /// <summary>Register a Town Center so its destruction is evaluated for win/lose.</summary>
        public void RegisterTownCenter(BuildingController building)
        {
            if (building == null || building.BuildingType != BuildingType.TownCenter) return;
            if (!trackedTownCenters.Add(building)) return;

            building.OnDestroyed += HandleTownCenterDestroyed;
        }

        public void SetLocalPlayerId(int playerId)
        {
            localPlayerId = playerId;
        }

        public void ResetForMultiplayerMatch(int localId)
        {
            localPlayerId = localId;
            State = MatchState.Playing;
            WinnerPlayerId = -1;
            ResultReason = "";
            ElapsedMatchTime = 0f;

            foreach (var tc in trackedTownCenters)
            {
                if (tc != null) tc.OnDestroyed -= HandleTownCenterDestroyed;
            }
            trackedTownCenters.Clear();
            DiscoverTownCenters();
        }

        public void SetNetworkElapsedTime(float elapsed)
        {
            ElapsedMatchTime = elapsed;
        }

        /// <summary>Applies authoritative match end state replicated from the Host.</summary>
        public void ApplyNetworkMatchEnd(int winnerPlayerId, string reason)
        {
            if (State != MatchState.Playing) return;
            MatchState result = winnerPlayerId == localPlayerId ? MatchState.Victory : MatchState.Defeat;
            string localReason = string.IsNullOrEmpty(reason)
                ? (result == MatchState.Victory ? "Enemy Town Center destroyed!" : "Your Town Center was destroyed!")
                : reason;
            EndMatch(result, winnerPlayerId, localReason);
        }

        private void HandleTownCenterDestroyed(RtsEntity destroyedEntity)
        {
            if (State != MatchState.Playing) return;
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative) return;

            var destroyedTc = destroyedEntity as BuildingController;
            if (destroyedTc == null) return;

            trackedTownCenters.Remove(destroyedTc);
            int lostPlayerId = destroyedTc.OwnerPlayerId;

            // Check if the affected player still has any other living Town Center
            if (HasAnyAliveTownCenterFor(lostPlayerId, exclude: destroyedTc))
            {
                return;
            }

            int winner = FindAnyOtherAliveOwner(lostPlayerId);
            string reason = $"Player {lostPlayerId + 1}'s Town Center was destroyed!";

            if (RtsNetworkContext.IsMultiplayerActive)
            {
                RtsNetworkContext.NotifyMatchEnded(winner, reason);
                ApplyNetworkMatchEnd(winner, reason);
                return;
            }

            if (lostPlayerId == localPlayerId)
            {
                EndMatch(MatchState.Defeat, winnerPlayerId: winner, "Your Town Center was destroyed!");
            }
            else if (destroyedTc.IsEnemyOf(localPlayerId))
            {
                // Victory once no enemy Town Centers remain
                if (!HasAnyAliveEnemyTownCenter(exclude: destroyedTc))
                {
                    EndMatch(MatchState.Victory, winnerPlayerId: localPlayerId, "Enemy Town Center destroyed!");
                }
            }
        }

        private bool HasAnyAliveTownCenterFor(int playerId, BuildingController exclude)
        {
            foreach (var tc in trackedTownCenters)
            {
                if (tc != null && tc != exclude && tc.IsAlive && tc.BelongsTo(playerId))
                    return true;
            }
            return false;
        }

        private bool HasAnyAliveEnemyTownCenter(BuildingController exclude)
        {
            foreach (var tc in trackedTownCenters)
            {
                if (tc != null && tc != exclude && tc.IsAlive && tc.IsEnemyOf(localPlayerId))
                    return true;
            }
            return false;
        }

        private int FindAnyOtherAliveOwner(int excludedPlayerId)
        {
            foreach (var tc in trackedTownCenters)
            {
                if (tc != null && tc.IsAlive && tc.OwnerPlayerId != excludedPlayerId)
                    return tc.OwnerPlayerId;
            }
            return 1;
        }

        private void EndMatch(MatchState result, int winnerPlayerId, string reason)
        {
            State = result;
            WinnerPlayerId = winnerPlayerId;
            ResultReason = reason;

            if (pauseOnMatchEnd && !RtsNetworkContext.IsMultiplayerActive)
            {
                previousTimeScale = Time.timeScale > 0f ? Time.timeScale : 1f;
                Time.timeScale = 0f;
            }

            Debug.Log($"[MatchManager] Match ended: {result} — {reason}");
            OnMatchEnded?.Invoke(State, WinnerPlayerId, ResultReason);
        }

        /// <summary>Unpauses the game if the player wants to continue inspecting the scene after match end.</summary>
        public void ResumeObserving()
        {
            if (Time.timeScale == 0f)
            {
                Time.timeScale = previousTimeScale > 0f ? previousTimeScale : 1f;
            }
        }

        /// <summary>Restarts the current scene cleanly with normal time scale.</summary>
        public void RestartMatch()
        {
            Time.timeScale = 1f;
            Scene active = SceneManager.GetActiveScene();
            if (active.buildIndex >= 0)
            {
                SceneManager.LoadScene(active.buildIndex);
            }
            else if (!string.IsNullOrEmpty(active.name))
            {
                SceneManager.LoadScene(active.name);
            }
        }
    }
}
