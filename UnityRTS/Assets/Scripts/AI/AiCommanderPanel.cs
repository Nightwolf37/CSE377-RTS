using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Networking;
using RTS.Core;
using RTS.Data;
using RTS.Economy;
using RTS.Networking;

namespace RTS.AI
{
    /// <summary>
    /// In-game AI Strategic Commander chat & Human-in-the-Loop (HITL) approval HUD panel.
    /// - Communicates asynchronously with the local Python Commander Service
    ///   (http://127.0.0.1:8766/commander/query and /commander/hitl-feedback) via UnityWebRequest
    ///   so the RTS framerate never stalls and the game runs cleanly even when the backend is offline.
    /// - Enforces strict HITL execution: REJECT clears the proposal with zero game state mutations;
    ///   APPROVE runs GameActionValidator.ExecuteApprovedPlan on live state through RtsCommandRouter.
    /// - Exposes static input-focus and panel-rect helpers so camera pan/zoom, unit selection, and
    ///   gameplay hotkeys pause while typing or interacting with the panel.
    /// </summary>
    public class AiCommanderPanel : MonoBehaviour
    {
        private const string PromptControlName = "AiCommanderPromptInputField";
        private const float PanelWidth = 410f;
        private const float CollapsedButtonWidth = 190f;
        private const float CollapsedButtonHeight = 30f;

        public static AiCommanderPanel Instance { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            Instance = null;
        }

        /// <summary>True while typing inside the AI Commander chat field or Laya live-teaching overlay.</summary>
        public static bool IsChatInputFocused =>
            (Instance != null && Instance.enableAiCommander && Instance.isChatInputFocused)
            || LayaTeacher.IsTeachingOverlayOpen;

        /// <summary>Returns true if the given Unity screen position (bottom-left origin) lies over the AI panel or LayaTeacher.</summary>
        public static bool IsScreenPointOverPanel(Vector2 screenPos)
        {
            if (LayaTeacher.IsScreenPointOverTeacher(screenPos)) return true;
            if (Instance == null || !Instance.enableAiCommander) return false;
            Rect rect = Instance.GetOverlayRect();
            if (rect.width <= 0f || rect.height <= 0f) return false;
            Vector2 inverted = new Vector2(screenPos.x, Screen.height - screenPos.y);
            return rect.Contains(inverted);
        }

        [Header("AI Commander Settings")]
        [Tooltip("Toggle off to disable the AI Commander HUD when running without the Python AI backend.")]
        [SerializeField] private bool enableAiCommander = true;

        [Tooltip("Loopback URL of the local Python Commander FastAPI service (127.0.0.1:8766).")]
        [SerializeField] private string commanderServiceUrl = "http://127.0.0.1:8766";

        [Tooltip("HTTP timeout in seconds for /commander/query requests (90s allows cold-loading local Ollama models).")]
        [SerializeField] private float requestTimeoutSeconds = 90f;

        [Tooltip("Whether the AI Commander panel starts expanded on match start.")]
        [SerializeField] private bool startExpanded = false;

        [Tooltip("Allow toggling the panel open/closed with the F8 key.")]
        [SerializeField] private bool enableToggleHotkey = true;

        private bool isExpanded;
        private bool isQueryInFlight;
        private bool isChatInputFocused;
        private bool backendOffline;
        private string promptInput = "";
        private string statusBanner = "Ready. Ask the AI Commander or click a quick tactical chip.";
        private bool statusIsError;

        private CommanderQueryResponse lastResponse;
        private ActionPlan pendingPlan;
        private string pendingTurnId;
        private PlanCostEstimate liveCostEstimate;
        private float nextLiveEstimateRefreshTime;

        private Vector2 scrollPosition;
        private GUIStyle richLabelStyle;
        private GUIStyle wrappedLabelStyle;
        private GUIStyle badgeStyle;
        private GUIStyle approveButtonStyle;
        private GUIStyle rejectButtonStyle;
        private GUIStyle cardBoxStyle;
        private Texture2D darkCardTex;
        private Texture2D approveTex;
        private Texture2D rejectTex;

        public bool EnableAiCommander
        {
            get => enableAiCommander;
            set => enableAiCommander = value;
        }

        public bool IsExpanded
        {
            get => isExpanded;
            set
            {
                isExpanded = value;
                if (!isExpanded) isChatInputFocused = false;
            }
        }

        public ActionPlan PendingPlan => pendingPlan;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            isExpanded = startExpanded;

            // Ensure LayaTeacher (`T`-key live teaching) is available alongside the Commander panel.
            var teacher = GetComponent<LayaTeacher>();
            if (teacher == null)
            {
                teacher = gameObject.AddComponent<LayaTeacher>();
            }
            teacher.CommanderServiceUrl = commanderServiceUrl;
        }

        private void OnEnable()
        {
            SubscribeToBridgeProposals();
        }

        private void OnDisable()
        {
            UnsubscribeFromBridgeProposals();
            isChatInputFocused = false;
        }

        private void OnDestroy()
        {
            UnsubscribeFromBridgeProposals();
            if (darkCardTex != null) Destroy(darkCardTex);
            if (approveTex != null) Destroy(approveTex);
            if (rejectTex != null) Destroy(rejectTex);
            if (Instance == this) Instance = null;
        }

        private void Update()
        {
            if (!enableAiCommander)
            {
                isChatInputFocused = false;
                return;
            }

            if (!RtsNetworkContext.IsGameplayControlEnabled)
            {
                isChatInputFocused = false;
                return;
            }

            SubscribeToBridgeProposals();

            var kb = Keyboard.current;
            if (kb != null)
            {
                if (enableToggleHotkey && !isChatInputFocused && kb.f8Key.wasPressedThisFrame)
                {
                    IsExpanded = !IsExpanded;
                }
                else if (isChatInputFocused && kb.escapeKey.wasPressedThisFrame)
                {
                    isChatInputFocused = false;
                    GUIUtility.keyboardControl = 0;
                }
            }

            // Refresh live deterministic cost/validity preview periodically while a proposal is pending
            if (pendingPlan != null && Time.unscaledTime >= nextLiveEstimateRefreshTime)
            {
                RefreshLiveEstimate();
                nextLiveEstimateRefreshTime = Time.unscaledTime + 0.35f;
            }
        }

        /// <summary>Screen rect (IMGUI top-left coordinates) occupied by the toggle button or expanded panel.</summary>
        public Rect GetOverlayRect()
        {
            if (!enableAiCommander || !RtsNetworkContext.IsGameplayControlEnabled)
            {
                return Rect.zero;
            }

            float topY = ResolveTopAnchorY();
            if (!isExpanded)
            {
                float btnW = pendingPlan != null ? CollapsedButtonWidth + 55f : CollapsedButtonWidth;
                return new Rect(Screen.width - btnW - 12f, topY, btnW, CollapsedButtonHeight);
            }

            float panelHeight = Mathf.Clamp(Screen.height - topY - 14f, 280f, 700f);
            return new Rect(Screen.width - PanelWidth - 12f, topY, PanelWidth, panelHeight);
        }

        private float ResolveTopAnchorY()
        {
            var netSession = RtsNetworkSession.Instance;
            if (netSession != null)
            {
                Rect netRect = netSession.GetOverlayRect();
                if (netRect.width > 0f && netRect.height > 0f && netRect.width < Screen.width * 0.9f)
                {
                    return netRect.yMax + 8f;
                }
            }
            return 10f;
        }

        private void SubscribeToBridgeProposals()
        {
            var bridge = UnityAiBridgeServer.Instance;
            if (bridge != null)
            {
                bridge.OnPlanProposed -= HandleBridgePlanProposed;
                bridge.OnPlanProposed += HandleBridgePlanProposed;
            }
        }

        private void UnsubscribeFromBridgeProposals()
        {
            var bridge = UnityAiBridgeServer.Instance;
            if (bridge != null)
            {
                bridge.OnPlanProposed -= HandleBridgePlanProposed;
            }
        }

        private void HandleBridgePlanProposed(PendingPlanProposal proposal)
        {
            if (proposal == null || proposal.Plan == null) return;
            pendingPlan = proposal.Plan;
            pendingPlan.PlayerId = RtsNetworkContext.LocalPlayerId;
            pendingTurnId = string.IsNullOrEmpty(pendingTurnId) ? $"bridge-{proposal.PlanId}" : pendingTurnId;
            RefreshLiveEstimate();
            isExpanded = true;
            statusIsError = false;
            statusBanner = $"New ActionPlan '{proposal.PlanId}' queued for HITL approval.";
        }

        private void OnGUI()
        {
            if (!enableAiCommander || !RtsNetworkContext.IsGameplayControlEnabled)
            {
                isChatInputFocused = false;
                return;
            }

            EnsureStyles();
            Rect rect = GetOverlayRect();

            if (!isExpanded)
            {
                isChatInputFocused = false;
                string label = pendingPlan != null
                    ? "AI Commander [F8] (Plan Ready)"
                    : "AI Commander [F8]";
                if (GUI.Button(rect, label))
                {
                    isExpanded = true;
                }
                return;
            }

            GUILayout.BeginArea(rect, cardBoxStyle);
            DrawHeader();
            DrawPromptInputAndQuickChips();
            DrawStatusBanner();

            scrollPosition = GUILayout.BeginScrollView(scrollPosition);
            DrawAnalysisCard();
            DrawPendingPlanCard();
            GUILayout.EndScrollView();

            GUILayout.EndArea();

            // Update keyboard focus state cleanly after rendering IMGUI text field
            isChatInputFocused = string.Equals(GUI.GetNameOfFocusedControl(), PromptControlName, StringComparison.Ordinal);

            // Submit on Enter while prompt field is focused
            Event e = Event.current;
            if (isChatInputFocused &&
                e != null &&
                e.type == EventType.KeyDown &&
                (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter) &&
                !isQueryInFlight &&
                !string.IsNullOrWhiteSpace(promptInput))
            {
                e.Use();
                SubmitQuery(promptInput);
            }
        }

        private void DrawHeader()
        {
            GUILayout.BeginHorizontal();
            string modeTag = RtsNetworkContext.IsMultiplayerActive
                ? (RtsNetworkContext.IsAuthoritative ? "Host P0" : "Client P1")
                : "SP P0";
            string connTag = backendOffline
                ? "<color=#FF7766>Offline</color>"
                : "<color=#66E088>Local 8766</color>";
            GUILayout.Label($"<b>AI Commander</b>  [{modeTag} | {connTag}]", richLabelStyle);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Teach [T]", GUILayout.Width(72f)))
            {
                LayaTeacher.Instance?.OpenTeachingMode();
            }
            if (GUILayout.Button("Hide [F8]", GUILayout.Width(72f)))
            {
                IsExpanded = false;
            }
            GUILayout.EndHorizontal();
        }

        private void DrawPromptInputAndQuickChips()
        {
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            GUI.SetNextControlName(PromptControlName);
            promptInput = GUILayout.TextField(promptInput, 400, GUILayout.ExpandWidth(true));

            GUI.enabled = !isQueryInFlight && !string.IsNullOrWhiteSpace(promptInput);
            if (GUILayout.Button(isQueryInFlight ? "..." : "Ask", GUILayout.Width(54f)))
            {
                SubmitQuery(promptInput);
            }
            GUI.enabled = true;
            GUILayout.EndHorizontal();

            // Quick tactical prompt chips (2x2)
            GUILayout.Space(3f);
            GUI.enabled = !isQueryInFlight;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Assess Threat"))
            {
                SubmitQuery("Assess visible enemy threats and decide whether to defend, attack, or scout.");
            }
            if (GUILayout.Button("Optimize Economy"))
            {
                SubmitQuery("Analyze my resources, population, and idle workers to optimize my economy.");
            }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Counter Visible Army"))
            {
                SubmitQuery("Counter the visible enemy army composition using optimal unit counters.");
            }
            if (GUILayout.Button("Plan T2 Upgrade"))
            {
                SubmitQuery("Check my tech status and plan Town Center Tier 2 upgrade or Tier 2 military buildings.");
            }
            GUILayout.EndHorizontal();
            GUI.enabled = true;
        }

        private void DrawStatusBanner()
        {
            if (string.IsNullOrEmpty(statusBanner)) return;
            GUILayout.Space(3f);
            string colorHex = statusIsError ? "#FF8877" : "#A8D8FF";
            GUILayout.Label($"<color={colorHex}>{EscapeRichText(statusBanner)}</color>", wrappedLabelStyle);
        }

        private void DrawAnalysisCard()
        {
            if (lastResponse == null) return;

            GUILayout.Space(6f);
            GUILayout.BeginVertical(GUI.skin.box);

            // Posture & Confidence badge row
            string postureText = lastResponse.Safety != null && lastResponse.Safety.GuardrailBlocked
                ? "BLOCKED"
                : (!string.IsNullOrEmpty(lastResponse.Posture) ? lastResponse.Posture.ToUpperInvariant() : "ADVISORY");

            string postureColor = postureText switch
            {
                "DEFEND" => "#FF6655",
                "COUNTER" => "#FFAA44",
                "SIEGE" => "#FF77CC",
                "TECH_UP" => "#66CCFF",
                "EXPAND" => "#66EE88",
                "ECONOMY" => "#88EE66",
                "BLOCKED" => "#FF4444",
                _ => "#CCCCCC"
            };

            string confSummary = "";
            if (lastResponse.Confidence != null)
            {
                confSummary = $"  |  Intent {lastResponse.Confidence.IntentConf:P0}";
                if (lastResponse.Confidence.PostureConf.HasValue)
                {
                    confSummary += $"  |  Posture {lastResponse.Confidence.PostureConf.Value:P0}";
                }
                if (lastResponse.Confidence.ThreatUrgency.HasValue)
                {
                    confSummary += $"  |  Threat {lastResponse.Confidence.ThreatUrgency.Value:P0}";
                }
            }

            GUILayout.Label(
                $"<b>Commander Analysis</b>  <color={postureColor}>[{postureText}]</color>{confSummary}",
                badgeStyle);

            GUILayout.Space(3f);
            GUILayout.Label(EscapeRichText(lastResponse.Explanation ?? ""), wrappedLabelStyle);

            if (lastResponse.Laya != null)
            {
                string unfamiliarTag = lastResponse.Laya.IsUnfamiliar
                    ? "  <color=#FFAA44><b>[UNFAMILIAR — Press T to teach]</b></color>"
                    : "";
                GUILayout.Space(3f);
                GUILayout.Label(
                    $"<color=#88EECC><b>Laya 3-Head</b> [{EscapeRichText(lastResponse.Laya.Phase)}] " +
                    $"Prod={EscapeRichText(lastResponse.Laya.Production)} | " +
                    $"Work={EscapeRichText(lastResponse.Laya.Workers)} | " +
                    $"Army={EscapeRichText(lastResponse.Laya.Army)} " +
                    $"(conf {lastResponse.Laya.Confidence:P0}, nov {lastResponse.Laya.Novelty:F2})</color>{unfamiliarTag}",
                    wrappedLabelStyle);
            }

            if (lastResponse.LatencyMs != null)
            {
                GUILayout.Space(3f);
                GUILayout.Label(
                    $"<color=#B0B8C8>Latency: Laya {lastResponse.LatencyMs.LayaMs:F1}ms | " +
                    $"MCP {lastResponse.LatencyMs.McpMs:F1}ms | " +
                    $"LLM {lastResponse.LatencyMs.LlmMs:F1}ms | " +
                    $"Total {lastResponse.LatencyMs.TotalMs:F1}ms</color>",
                    wrappedLabelStyle);
            }

            string toolsLine = (lastResponse.ToolsUsed != null && lastResponse.ToolsUsed.Count > 0)
                ? string.Join(", ", lastResponse.ToolsUsed)
                : "none";
            GUILayout.Label($"<color=#99AABB>MCP Tools: {EscapeRichText(toolsLine)}</color>", wrappedLabelStyle);

            GUILayout.EndVertical();
        }

        private void DrawPendingPlanCard()
        {
            if (pendingPlan == null) return;

            GUILayout.Space(6f);
            GUILayout.BeginVertical(GUI.skin.box);
            GUILayout.Label($"<b><color=#FFE066>Proposed ActionPlan (HITL Approval Required)</color></b>", richLabelStyle);
            GUILayout.Label($"<b>Summary:</b> {EscapeRichText(pendingPlan.Summary ?? pendingPlan.PlanId)}", wrappedLabelStyle);

            if (!string.IsNullOrWhiteSpace(pendingPlan.Rationale))
            {
                GUILayout.Label($"<color=#C8D4E0>{EscapeRichText(pendingPlan.Rationale)}</color>", wrappedLabelStyle);
            }

            GUILayout.Space(4f);
            GUILayout.Label("<b>Action Steps:</b>", richLabelStyle);
            if (pendingPlan.Actions != null)
            {
                for (int i = 0; i < pendingPlan.Actions.Count; i++)
                {
                    string step = FormatActionStep(pendingPlan.Actions[i]);
                    GUILayout.Label($"  {i + 1}. {EscapeRichText(step)}", wrappedLabelStyle);
                }
            }

            // Live deterministic cost & prerequisite summary from GameActionValidator.EstimatePlanCost
            if (liveCostEstimate == null)
            {
                RefreshLiveEstimate();
            }

            if (liveCostEstimate != null)
            {
                GUILayout.Space(4f);
                GUILayout.Label(
                    $"<b>Live Cost:</b> Wood {liveCostEstimate.TotalWood}, Iron {liveCostEstimate.TotalIron}, " +
                    $"Food {liveCostEstimate.TotalFood}, Gold {liveCostEstimate.TotalGold}",
                    wrappedLabelStyle);
                GUILayout.Label(
                    $"<b>Pop:</b> {liveCostEstimate.CurrentPopulation} -> {liveCostEstimate.ProjectedPopulation}/{liveCostEstimate.MaxPopulation} " +
                    $"(+{liveCostEstimate.PopulationDelta})   <b>Workers Conscripted:</b> {liveCostEstimate.RequiredConscriptedWorkers}/{liveCostEstimate.AvailableWorkers}",
                    wrappedLabelStyle);

                if (!liveCostEstimate.IsValid)
                {
                    GUILayout.Label(
                        $"<color=#FF7766><b>Live Check Warning:</b> {EscapeRichText(liveCostEstimate.FailureReason ?? "Plan prerequisites no longer met")}</color>",
                        wrappedLabelStyle);
                }
                else
                {
                    GUILayout.Label("<color=#77EE88>Live Validator: Ready to execute via RtsCommandRouter</color>", wrappedLabelStyle);
                }
            }

            GUILayout.Space(6f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("APPROVE", approveButtonStyle, GUILayout.Height(30f)))
            {
                ApprovePendingPlan();
            }
            GUILayout.Space(8f);
            if (GUILayout.Button("REJECT", rejectButtonStyle, GUILayout.Height(30f)))
            {
                RejectPendingPlan();
            }
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
        }

        /// <summary>Formats a single AiAction into a concise human-readable HITL step.</summary>
        public static string FormatActionStep(AiAction action)
        {
            if (action == null) return "(empty action)";
            int unitCount = action.UnitInstanceIds != null ? action.UnitInstanceIds.Count : 0;

            switch (action.Type)
            {
                case AiActionType.TrainUnit:
                    return $"Train 1x {action.UnitType}";
                case AiActionType.PlaceBuilding:
                    return $"Build {action.BuildingType} at ({action.TargetPosition.x:F0}, {action.TargetPosition.y:F0}, {action.TargetPosition.z:F0})";
                case AiActionType.UpgradeBuilding:
                    return $"Upgrade {action.BuildingType} to next tier";
                case AiActionType.MoveUnits:
                    return $"Move {unitCount} unit(s) to ({action.TargetPosition.x:F0}, {action.TargetPosition.y:F0}, {action.TargetPosition.z:F0})";
                case AiActionType.AttackTarget:
                    return $"Attack visible enemy #{action.TargetEntityInstanceId} with {unitCount} unit(s)";
                case AiActionType.AssignWorkersToResource:
                    return $"Assign {unitCount} worker(s) to nearest {action.ResourceType}";
                case AiActionType.AssignWorkersToFarm:
                    return $"Assign {unitCount} worker(s) to nearest Farm";
                case AiActionType.StopUnits:
                    return $"Stop {unitCount} unit(s)";
                default:
                    return action.Type.ToString();
            }
        }

        /// <summary>Submits a player prompt asynchronously to the local Python Commander service.</summary>
        public void SubmitQuery(string prompt)
        {
            if (string.IsNullOrWhiteSpace(prompt) || isQueryInFlight) return;
            if (!IsLoopbackUrl(commanderServiceUrl))
            {
                statusIsError = true;
                statusBanner = "Refused non-loopback Commander service URL (must be 127.0.0.1 / localhost).";
                return;
            }

            isChatInputFocused = false;
            GUIUtility.keyboardControl = 0;
            promptInput = "";
            StartCoroutine(SendQueryCoroutine(prompt.Trim()));
        }

        /// <summary>
        /// Strict HITL REJECT: clears the pending proposal with zero game state mutation and
        /// logs hitl_decision = "REJECTED" to the Commander service telemetry endpoint.
        /// </summary>
        public void RejectPendingPlan()
        {
            if (pendingPlan == null) return;

            string rejectedTurnId = pendingTurnId ?? "manual";
            string rejectedPlanId = pendingPlan.PlanId;

            UnityAiBridgeServer.Instance?.RemovePendingPlan(rejectedPlanId);

            // Zero game state mutations — strictly clear local UI state only.
            pendingPlan = null;
            liveCostEstimate = null;
            pendingTurnId = null;

            statusIsError = false;
            statusBanner = $"Plan '{rejectedPlanId}' REJECTED — zero game state changes.";

            StartCoroutine(SendHitlFeedbackCoroutine(
                rejectedTurnId,
                rejectedPlanId,
                "REJECTED",
                validatorAccepted: null,
                validatorReason: "Player clicked REJECT in HITL UI.",
                executionResults: null));
        }

        /// <summary>
        /// Strict HITL APPROVE: runs GameActionValidator.ExecuteApprovedPlan on live state at click time
        /// (routing strictly through RtsCommandRouter) and logs hitl_decision = "APPROVED" + validator outcome.
        /// </summary>
        public void ApprovePendingPlan()
        {
            if (pendingPlan == null) return;

            ActionPlan planToExecute = pendingPlan;
            string turnId = pendingTurnId ?? "manual";
            string planId = planToExecute.PlanId;

            // Bind PlayerId authoritatively on entry (never trust external input).
            planToExecute.PlayerId = RtsNetworkContext.LocalPlayerId;

            bool executed = GameActionValidator.ExecuteApprovedPlan(planToExecute, out List<string> results);

            UnityAiBridgeServer.Instance?.RemovePendingPlan(planId);
            pendingPlan = null;
            liveCostEstimate = null;
            pendingTurnId = null;

            string summaryMsg = (results != null && results.Count > 0)
                ? string.Join(" | ", results)
                : (executed ? "Approved plan executed." : "Plan rejected by GameActionValidator.");

            statusIsError = !executed;
            statusBanner = executed
                ? $"APPROVED & Executed ({planId}): {summaryMsg}"
                : $"Validator Rejected ({planId}): {summaryMsg}";

            StartCoroutine(SendHitlFeedbackCoroutine(
                turnId,
                planId,
                "APPROVED",
                validatorAccepted: executed,
                validatorReason: executed ? "Validated and executed via RtsCommandRouter." : summaryMsg,
                executionResults: results));
        }

        private void RefreshLiveEstimate()
        {
            if (pendingPlan == null)
            {
                liveCostEstimate = null;
                return;
            }

            pendingPlan.PlayerId = RtsNetworkContext.LocalPlayerId;
            liveCostEstimate = GameActionValidator.EstimatePlanCost(pendingPlan);
        }

        private IEnumerator SendQueryCoroutine(string prompt)
        {
            isQueryInFlight = true;
            statusIsError = false;
            statusBanner = "Consulting AI Strategic Commander (Laya / MCP / LLM)...";

            string url = commanderServiceUrl.TrimEnd('/') + "/commander/query";
            string bodyJson = JsonConvert.SerializeObject(new
            {
                prompt,
                forward_to_unity = false
            });

            using (var req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
            {
                req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(bodyJson));
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/json");
                req.SetRequestHeader("Accept", "application/json");
                if (UnityAiBridgeServer.Instance != null && UnityAiBridgeServer.Instance.ListeningPort > 0)
                {
                    req.SetRequestHeader("X-Unity-Bridge-Port", UnityAiBridgeServer.Instance.ListeningPort.ToString());
                }
                req.timeout = Mathf.Max(5, Mathf.CeilToInt(requestTimeoutSeconds));

                yield return req.SendWebRequest();

                isQueryInFlight = false;

                if (req.result != UnityWebRequest.Result.Success)
                {
                    backendOffline = req.result == UnityWebRequest.Result.ConnectionError;
                    statusIsError = true;
                    string serverDetail = TryExtractErrorDetail(req.downloadHandler != null ? req.downloadHandler.text : null);
                    statusBanner = backendOffline
                        ? "AI backend offline (run `python ai/agent/service.py` on 127.0.0.1:8766)."
                        : (!string.IsNullOrEmpty(serverDetail)
                            ? $"HTTP {req.responseCode}: {serverDetail}"
                            : $"AI Commander request failed (HTTP {req.responseCode}): {req.error}");
                    yield break;
                }

                backendOffline = false;
                string raw = req.downloadHandler.text;
                if (!TryParseCommanderResponse(raw, out CommanderQueryResponse parsed, out ActionPlan parsedPlan, out string parseErr))
                {
                    statusIsError = true;
                    statusBanner = $"Invalid Commander response: {parseErr}";
                    yield break;
                }

                lastResponse = parsed;
                if (parsedPlan != null)
                {
                    parsedPlan.PlayerId = RtsNetworkContext.LocalPlayerId;
                    pendingPlan = parsedPlan;
                    pendingTurnId = parsed.TurnId;
                    RefreshLiveEstimate();
                    statusIsError = false;
                    statusBanner = "ActionPlan ready — review live costs and click APPROVE or REJECT.";
                }
                else
                {
                    pendingPlan = null;
                    liveCostEstimate = null;
                    pendingTurnId = null;
                    statusIsError = parsed.Safety != null && parsed.Safety.GuardrailBlocked;
                    statusBanner = statusIsError
                        ? "Request blocked by System One safety guardrails."
                        : "Advisory response received (no game actions proposed).";
                }
            }
        }

        private IEnumerator SendHitlFeedbackCoroutine(
            string turnId,
            string planId,
            string hitlDecision,
            bool? validatorAccepted,
            string validatorReason,
            List<string> executionResults)
        {
            if (!IsLoopbackUrl(commanderServiceUrl)) yield break;

            string url = commanderServiceUrl.TrimEnd('/') + "/commander/hitl-feedback";
            var payload = new
            {
                turn_id = turnId,
                plan_id = planId,
                hitl_decision = hitlDecision,
                validator_accepted = validatorAccepted,
                validator_reason = validatorReason,
                execution_results = executionResults ?? new List<string>()
            };
            string bodyJson = JsonConvert.SerializeObject(payload);

            using (var req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
            {
                req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(bodyJson));
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/json");
                req.timeout = 5;

                yield return req.SendWebRequest();
                // Feedback logging is best-effort; never interrupt gameplay if backend is offline.
            }
        }

        private static bool TryParseCommanderResponse(
            string json,
            out CommanderQueryResponse response,
            out ActionPlan validatedPlan,
            out string error)
        {
            response = null;
            validatedPlan = null;
            error = null;

            try
            {
                JObject root = JObject.Parse(json);
                response = new CommanderQueryResponse
                {
                    TurnId = root.Value<string>("turn_id"),
                    Explanation = root.Value<string>("explanation"),
                    Posture = root.Value<string>("posture"),
                    ToolsUsed = root["tools_used"]?.ToObject<List<string>>() ?? new List<string>()
                };

                if (root["confidence"] is JObject confObj)
                {
                    response.Confidence = new ConfidenceSummary
                    {
                        GuardrailConf = confObj.Value<float?>("guardrail_conf") ?? 0f,
                        IntentConf = confObj.Value<float?>("intent_conf") ?? 0f,
                        PostureConf = confObj.Value<float?>("posture_conf"),
                        ThreatUrgency = confObj.Value<float?>("threat_urgency"),
                        EscalatedToLlm = confObj.Value<bool?>("escalated_to_llm") ?? false
                    };
                }

                if (root["latency_ms"] is JObject latObj)
                {
                    response.LatencyMs = new LatencySummary
                    {
                        LayaMs = latObj.Value<float?>("laya_ms") ?? 0f,
                        McpMs = latObj.Value<float?>("mcp_ms") ?? 0f,
                        LlmMs = latObj.Value<float?>("llm_ms") ?? 0f,
                        TotalMs = latObj.Value<float?>("total_ms") ?? 0f
                    };
                }

                if (root["safety"] is JObject safeObj)
                {
                    response.Safety = new SafetySummary
                    {
                        GuardrailBlocked = safeObj.Value<bool?>("guardrail_blocked") ?? false,
                        SchemaValid = safeObj.Value<bool?>("schema_valid")
                    };
                }

                if (root["laya"] is JObject layaObj)
                {
                    JObject acts = layaObj["actions"] as JObject;
                    response.Laya = new LayaSummary
                    {
                        Phase = layaObj.Value<string>("phase") ?? "",
                        Production = acts?.Value<string>("production") ?? "",
                        Workers = acts?.Value<string>("workers") ?? "",
                        Army = acts?.Value<string>("army") ?? "",
                        Confidence = layaObj.Value<float?>("confidence") ?? 0f,
                        Novelty = layaObj.Value<float?>("novelty") ?? 0f,
                        IsUnfamiliar = layaObj.Value<bool?>("isUnfamiliar") ?? false
                    };
                }

                JToken planToken = root["proposed_plan"];
                if (planToken != null && planToken.Type == JTokenType.Object)
                {
                    string planJson = planToken.ToString(Formatting.None);
                    validatedPlan = GameActionValidator.DeserializeActionPlanStrict(planJson, out string planErr);
                    if (validatedPlan == null)
                    {
                        error = $"Proposed ActionPlan failed strict C# schema check: {planErr}";
                        return false;
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static string TryExtractErrorDetail(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return null;
            try
            {
                JObject obj = JObject.Parse(body);
                return obj.Value<string>("detail") ?? obj.Value<string>("error");
            }
            catch
            {
                return body.Length > 200 ? body.Substring(0, 200) : body;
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

        private static string EscapeRichText(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Replace("<", "&lt;").Replace(">", "&gt;");
        }

        private void EnsureStyles()
        {
            if (richLabelStyle != null) return;

            darkCardTex = MakeSolidTexture(new Color(0.08f, 0.10f, 0.14f, 0.93f));
            approveTex = MakeSolidTexture(new Color(0.16f, 0.56f, 0.24f, 0.95f));
            rejectTex = MakeSolidTexture(new Color(0.65f, 0.18f, 0.18f, 0.95f));

            cardBoxStyle = new GUIStyle(GUI.skin.box)
            {
                padding = new RectOffset(10, 10, 8, 8)
            };
            cardBoxStyle.normal.background = darkCardTex;

            richLabelStyle = new GUIStyle(GUI.skin.label)
            {
                richText = true,
                wordWrap = true
            };

            wrappedLabelStyle = new GUIStyle(GUI.skin.label)
            {
                richText = true,
                wordWrap = true,
                fontSize = 12
            };

            badgeStyle = new GUIStyle(GUI.skin.label)
            {
                richText = true,
                wordWrap = true,
                fontSize = 12,
                fontStyle = FontStyle.Bold
            };

            approveButtonStyle = new GUIStyle(GUI.skin.button)
            {
                fontStyle = FontStyle.Bold,
                fontSize = 13
            };
            approveButtonStyle.normal.background = approveTex;
            approveButtonStyle.normal.textColor = Color.white;
            approveButtonStyle.hover.textColor = Color.white;

            rejectButtonStyle = new GUIStyle(GUI.skin.button)
            {
                fontStyle = FontStyle.Bold,
                fontSize = 13
            };
            rejectButtonStyle.normal.background = rejectTex;
            rejectButtonStyle.normal.textColor = Color.white;
            rejectButtonStyle.hover.textColor = Color.white;
        }

        private static Texture2D MakeSolidTexture(Color color)
        {
            var tex = new Texture2D(1, 1);
            tex.SetPixel(0, 0, color);
            tex.Apply();
            return tex;
        }

        private sealed class CommanderQueryResponse
        {
            public string TurnId;
            public string Explanation;
            public string Posture;
            public List<string> ToolsUsed;
            public ConfidenceSummary Confidence;
            public LatencySummary LatencyMs;
            public SafetySummary Safety;
            public LayaSummary Laya;
        }

        private sealed class LayaSummary
        {
            public string Phase;
            public string Production;
            public string Workers;
            public string Army;
            public float Confidence;
            public float Novelty;
            public bool IsUnfamiliar;
        }

        private sealed class ConfidenceSummary
        {
            public float GuardrailConf;
            public float IntentConf;
            public float? PostureConf;
            public float? ThreatUrgency;
            public bool EscalatedToLlm;
        }

        private sealed class LatencySummary
        {
            public float LayaMs;
            public float McpMs;
            public float LlmMs;
            public float TotalMs;
        }

        private sealed class SafetySummary
        {
            public bool GuardrailBlocked;
            public bool? SchemaValid;
        }
    }
}
