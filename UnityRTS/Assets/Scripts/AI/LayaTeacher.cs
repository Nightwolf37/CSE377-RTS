using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Networking;
using RTS.Networking;

namespace RTS.AI
{
    /// <summary>
    /// Live Laya Teaching Mode (`T` key or HUD button) adapted from the CSE-377 Laya lab:
    /// - Captures a Fog-of-War-safe snapshot + 3-head legal action masks via <see cref="LayaStateProjector"/>.
    /// - Freezes <c>Time.timeScale = 0</c> in single-player (stays real-time in Photon multiplayer to preserve sync).
    /// - Lets the player pick the ideal legal move for Production, Workers, and Army + optional note,
    ///   then POSTs directly to <c>http://127.0.0.1:8766/laya/teach</c> (instant 2x vote weight, zero retraining).
    /// </summary>
    public class LayaTeacher : MonoBehaviour
    {
        public static LayaTeacher Instance { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            Instance = null;
        }

        public static bool IsTeachingOverlayOpen => Instance != null && Instance.isOpen;

        public static bool IsScreenPointOverTeacher(Vector2 screenPos)
        {
            if (Instance == null || !Instance.isOpen) return false;
            Rect rect = Instance.GetOverlayRect();
            Vector2 inverted = new Vector2(screenPos.x, Screen.height - screenPos.y);
            return rect.Contains(inverted);
        }

        [Header("Laya Teacher Settings")]
        [SerializeField] private string commanderServiceUrl = "http://127.0.0.1:8766";
        [SerializeField] private bool enableTeachHotkey = true;

        private bool isOpen;
        private bool pausedTimeScale;
        private float savedTimeScale = 1f;
        private bool isSubmitting;
        private bool showFullHardMask;

        private LayaStateDto capturedState;
        private LayaLegalMaskDto hardMask;
        private LayaLegalMaskDto softMask;
        private string selectedProduction;
        private string selectedWorkers;
        private string selectedArmy;
        private string teachNote = "";
        private string feedbackBanner = "";
        private bool feedbackIsError;

        private GUIStyle boxStyle;
        private GUIStyle headerStyle;
        private GUIStyle labelStyle;
        private GUIStyle selectedBtnStyle;
        private Texture2D bgTex;
        private Texture2D selectedTex;

        public string CommanderServiceUrl
        {
            get => commanderServiceUrl;
            set => commanderServiceUrl = value;
        }

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(this);
                return;
            }
            Instance = this;
        }

        private void OnDisable()
        {
            RestoreTimeScaleIfNeeded();
        }

        private void OnDestroy()
        {
            RestoreTimeScaleIfNeeded();
            if (bgTex != null) Destroy(bgTex);
            if (selectedTex != null) Destroy(selectedTex);
            if (Instance == this) Instance = null;
        }

        private void Update()
        {
            if (!RtsNetworkContext.IsGameplayControlEnabled)
            {
                if (isOpen) CloseOverlay();
                return;
            }

            var kb = Keyboard.current;
            if (kb == null) return;

            if (isOpen)
            {
                if (kb.escapeKey.wasPressedThisFrame)
                {
                    CloseOverlay();
                }
                return;
            }

            if (enableTeachHotkey && !AiCommanderPanel.IsChatInputFocused && kb.tKey.wasPressedThisFrame)
            {
                OpenTeachingMode();
            }
        }

        public void OpenTeachingMode()
        {
            int localPlayerId = RtsNetworkContext.LocalPlayerId;
            AiSafeSnapshot snap = AiSafeSnapshot.CaptureForPlayer(localPlayerId);
            capturedState = LayaStateProjector.Project(snap);
            hardMask = LayaStateProjector.BuildHardLegalMask(capturedState);
            softMask = LayaStateProjector.BuildSoftLegalMask(capturedState, hardMask);

            var fallback = LayaStateProjector.RunFallback(capturedState, softMask);
            selectedProduction = fallback.production;
            selectedWorkers = fallback.workers;
            selectedArmy = fallback.army;
            teachNote = "";
            feedbackBanner = "Pick the right legal moves for this situation and click Save (2x vote weight, zero retraining).";
            feedbackIsError = false;
            isOpen = true;

            if (!RtsNetworkContext.IsMultiplayerActive)
            {
                savedTimeScale = Time.timeScale;
                Time.timeScale = 0f;
                pausedTimeScale = true;
            }
        }

        public void CloseOverlay()
        {
            isOpen = false;
            RestoreTimeScaleIfNeeded();
        }

        private void RestoreTimeScaleIfNeeded()
        {
            if (pausedTimeScale)
            {
                Time.timeScale = savedTimeScale > 0f ? savedTimeScale : 1f;
                pausedTimeScale = false;
            }
        }

        public Rect GetOverlayRect()
        {
            float w = Mathf.Min(760f, Screen.width - 40f);
            float h = Mathf.Min(540f, Screen.height - 40f);
            return new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);
        }

        private void OnGUI()
        {
            if (!isOpen || capturedState == null) return;
            EnsureStyles();

            Rect rect = GetOverlayRect();
            GUILayout.BeginArea(rect, boxStyle);

            // Header
            GUILayout.BeginHorizontal();
            string pauseNote = pausedTimeScale ? "PAUSED" : "MP LIVE";
            GUILayout.Label($"<b>Laya Live Teaching Mode [T]</b>  <color=#FFE066>[{pauseNote} | Phase: {capturedState.phase}]</color>", headerStyle);
            GUILayout.FlexibleSpace();
            showFullHardMask = GUILayout.Toggle(showFullHardMask, "Show full hard legal mask", GUILayout.Width(175f));
            if (GUILayout.Button("Close [Esc]", GUILayout.Width(86f)))
            {
                CloseOverlay();
                GUILayout.EndHorizontal();
                GUILayout.EndArea();
                return;
            }
            GUILayout.EndHorizontal();

            // Compact snapshot summary
            GUILayout.Label(
                $"<color=#C8DCF0>Res: W {capturedState.wood} | I {capturedState.iron} | F {capturedState.food} | G {capturedState.gold}   " +
                $"Pop: {capturedState.currentPopulation}/{capturedState.maxPopulation} (free {capturedState.freePop})   " +
                $"Workers: {capturedState.workerCount} (idle {capturedState.idleWorkers})   " +
                $"Army: {capturedState.friendlyMilitaryCount} vs {capturedState.enemyMilitaryCount} (ratio {capturedState.armyRatio:F2})</color>",
                labelStyle);

            GUILayout.Space(6f);
            LayaLegalMaskDto activeMask = showFullHardMask ? hardMask : softMask;

            // 3 columns for Production / Workers / Army
            GUILayout.BeginHorizontal();
            DrawHeadColumn("1. Production Head", activeMask.production, ref selectedProduction);
            GUILayout.Space(8f);
            DrawHeadColumn("2. Workers Head", activeMask.workers, ref selectedWorkers);
            GUILayout.Space(8f);
            DrawHeadColumn("3. Army Head", activeMask.army, ref selectedArmy);
            GUILayout.EndHorizontal();

            GUILayout.Space(8f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Tactical Note:", labelStyle, GUILayout.Width(90f));
            teachNote = GUILayout.TextField(teachNote, 240, GUILayout.ExpandWidth(true));
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);
            if (!string.IsNullOrEmpty(feedbackBanner))
            {
                string c = feedbackIsError ? "#FF8877" : "#88EE99";
                GUILayout.Label($"<color={c}>{feedbackBanner}</color>", labelStyle);
            }

            GUILayout.FlexibleSpace();
            GUILayout.BeginHorizontal();
            GUI.enabled = !isSubmitting;
            if (GUILayout.Button(isSubmitting ? "Saving..." : "Save to Laya Memory (2x Weight)", GUILayout.Height(32f)))
            {
                StartCoroutine(SubmitTeachCoroutine());
            }
            GUI.enabled = true;
            GUILayout.Space(10f);
            if (GUILayout.Button("Cancel", GUILayout.Width(100f), GUILayout.Height(32f)))
            {
                CloseOverlay();
            }
            GUILayout.EndHorizontal();

            GUILayout.EndArea();
        }

        private void DrawHeadColumn(string title, List<string> options, ref string selected)
        {
            GUILayout.BeginVertical(GUI.skin.box, GUILayout.ExpandWidth(true), GUILayout.MinHeight(280f));
            GUILayout.Label($"<b>{title}</b>", labelStyle);
            GUILayout.Space(3f);

            if (options != null)
            {
                for (int i = 0; i < options.Count; i++)
                {
                    string opt = options[i];
                    bool isSel = string.Equals(opt, selected, StringComparison.Ordinal);
                    GUIStyle style = isSel ? selectedBtnStyle : GUI.skin.button;
                    if (GUILayout.Button($"{i + 1}. {opt}", style, GUILayout.Height(24f)))
                    {
                        selected = opt;
                    }
                }
            }
            GUILayout.EndVertical();
        }

        private IEnumerator SubmitTeachCoroutine()
        {
            if (!IsLoopbackUrl(commanderServiceUrl))
            {
                feedbackIsError = true;
                feedbackBanner = "Refused non-loopback Commander/Laya URL.";
                yield break;
            }

            isSubmitting = true;
            feedbackIsError = false;
            feedbackBanner = "Sending taught example to Laya (/laya/teach)...";

            var payload = new
            {
                state = capturedState,
                moves = new Dictionary<string, string>
                {
                    { "production", selectedProduction ?? "NONE" },
                    { "workers", selectedWorkers ?? "GATHER_WOOD" },
                    { "army", selectedArmy ?? "HOLD" }
                },
                note = string.IsNullOrWhiteSpace(teachNote)
                    ? $"Taught in Unity ({capturedState.phase}): {selectedProduction} / {selectedWorkers} / {selectedArmy}"
                    : teachNote.Trim()
            };

            string url = commanderServiceUrl.TrimEnd('/') + "/laya/teach";
            string jsonBody = JsonConvert.SerializeObject(payload);

            using (var req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
            {
                req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(jsonBody));
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/json");
                req.SetRequestHeader("Accept", "application/json");
                if (UnityAiBridgeServer.Instance != null && UnityAiBridgeServer.Instance.ListeningPort > 0)
                {
                    req.SetRequestHeader("X-Unity-Bridge-Port", UnityAiBridgeServer.Instance.ListeningPort.ToString());
                }
                req.timeout = 8;

                yield return req.SendWebRequest();
                isSubmitting = false;

                if (req.result != UnityWebRequest.Result.Success)
                {
                    feedbackIsError = true;
                    feedbackBanner = $"Failed to teach Laya: {req.error} (is `python ai/agent/service.py` running on 127.0.0.1:8766?)";
                    yield break;
                }

                try
                {
                    JObject resp = JObject.Parse(req.downloadHandler.text);
                    string stored = resp.Value<string>("stored") ?? "taught";
                    int mem = resp.Value<int?>("memory") ?? 0;
                    int taught = resp.Value<int?>("taught") ?? 0;
                    feedbackIsError = false;
                    feedbackBanner = $"Saved {stored}! Laya memory={mem} (taught={taught}) — active immediately with 2x weight.";
                }
                catch
                {
                    feedbackIsError = false;
                    feedbackBanner = "Saved to Laya memory — active immediately!";
                }
            }
        }

        private static bool IsLoopbackUrl(string rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return false;
            if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
            string host = uri.Host.ToLowerInvariant();
            return host == "127.0.0.1" || host == "localhost" || host == "::1";
        }

        private void EnsureStyles()
        {
            if (boxStyle != null) return;
            bgTex = MakeTex(new Color(0.06f, 0.09f, 0.14f, 0.96f));
            selectedTex = MakeTex(new Color(0.18f, 0.48f, 0.72f, 0.96f));

            boxStyle = new GUIStyle(GUI.skin.box) { padding = new RectOffset(14, 14, 12, 12) };
            boxStyle.normal.background = bgTex;

            headerStyle = new GUIStyle(GUI.skin.label) { richText = true, fontSize = 14 };
            labelStyle = new GUIStyle(GUI.skin.label) { richText = true, wordWrap = true, fontSize = 12 };

            selectedBtnStyle = new GUIStyle(GUI.skin.button) { fontStyle = FontStyle.Bold };
            selectedBtnStyle.normal.background = selectedTex;
            selectedBtnStyle.normal.textColor = Color.white;
        }

        private static Texture2D MakeTex(Color c)
        {
            var t = new Texture2D(1, 1);
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }
    }
}
