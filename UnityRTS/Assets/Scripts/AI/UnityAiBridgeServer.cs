using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine;
using RTS.Core;
using RTS.Networking;
using Debug = UnityEngine.Debug;

namespace RTS.AI
{
    [Serializable]
    public sealed class PendingPlanProposal
    {
        public string PlanId;
        public ActionPlan Plan;
        public PlanCostEstimate Estimate;
        public DateTime ProposedAtUtc;
    }

    /// <summary>
    /// Localhost-only HTTP bridge for the AI Strategic Commander.
    /// - Strictly binds <see cref="IPAddress.Loopback"/> (127.0.0.1).
    /// - Enforces per-session cryptographic bearer token auth on all endpoints.
    /// - Marshals Unity scene/state queries to the Unity main thread via <see cref="ConcurrentQueue{T}"/>
    ///   drained in <see cref="Update"/> (works even when <see cref="Time.timeScale"/> == 0).
    /// - Exposes ONLY read-only/dry-run endpoints (<c>/health</c>, <c>/snapshot</c>,
    ///   <c>/estimate-cost</c>, <c>/propose-plan</c>) and NEVER mutates game state or calls
    ///   <see cref="GameActionValidator.ExecuteApprovedPlan"/>.
    /// </summary>
    public class UnityAiBridgeServer : MonoBehaviour
    {
        public const int DefaultPort = 8765;
        private const int MaxHeaderBytes = 16 * 1024;
        private const int MaxBodyBytes = 256 * 1024;
        private const int MaxMainThreadActionsPerFrame = 64;

        public static UnityAiBridgeServer Instance { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            Instance = null;
        }

        [Header("Bridge Configuration")]
        [Tooltip("Toggle off to disable the localhost Unity AI bridge server when running without the Python AI backend.")]
        [SerializeField] private bool enableBridge = true;
        [SerializeField] private int port = DefaultPort;
        [SerializeField] private int mainThreadTimeoutMs = 5000;
        [SerializeField] private int maxPendingPlans = 16;

        private TcpListener listener;
        private CancellationTokenSource cts;
        private Task acceptLoopTask;

        private readonly ConcurrentQueue<Action> mainThreadQueue = new ConcurrentQueue<Action>();
        private readonly object proposalLock = new object();
        private readonly List<PendingPlanProposal> pendingProposals = new List<PendingPlanProposal>();

        private byte[] expectedAuthHeaderBytes;
        private string sessionToken;
        private string sessionFilePath;
        private volatile bool isRunning;

        public int ListeningPort { get; private set; }
        public string SessionFilePath => sessionFilePath;
        public bool IsListening => isRunning;

        public int PendingPlanCount
        {
            get
            {
                lock (proposalLock)
                {
                    return pendingProposals.Count;
                }
            }
        }

        public event Action<PendingPlanProposal> OnPlanProposed;

        public bool TryDequeuePendingPlan(out PendingPlanProposal proposal)
        {
            lock (proposalLock)
            {
                if (pendingProposals.Count > 0)
                {
                    proposal = pendingProposals[0];
                    pendingProposals.RemoveAt(0);
                    return true;
                }
                proposal = null;
                return false;
            }
        }

        public PendingPlanProposal[] GetPendingPlansSnapshot()
        {
            lock (proposalLock)
            {
                return pendingProposals.ToArray();
            }
        }

        public bool RemovePendingPlan(string planId)
        {
            if (string.IsNullOrEmpty(planId)) return false;
            lock (proposalLock)
            {
                for (int i = 0; i < pendingProposals.Count; i++)
                {
                    if (string.Equals(pendingProposals[i].PlanId, planId, StringComparison.Ordinal))
                    {
                        pendingProposals.RemoveAt(i);
                        return true;
                    }
                }
                return false;
            }
        }

        /// <summary>
        /// Drains queued main-thread work items. Called automatically each frame by Unity <see cref="Update"/>
        /// (even when <see cref="Time.timeScale"/> == 0f).
        /// </summary>
        public int ProcessMainThreadQueue(int maxItems = MaxMainThreadActionsPerFrame)
        {
            int processed = 0;
            while (processed < maxItems && mainThreadQueue.TryDequeue(out var work))
            {
                processed++;
                try
                {
                    work?.Invoke();
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[UnityAiBridgeServer] Main-thread action failed: {ex.Message}");
                }
            }
            return processed;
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

        private void OnEnable()
        {
            if (enableBridge)
            {
                StartServer();
            }
        }

        private void Update()
        {
            ProcessMainThreadQueue();
        }

        private void OnDisable()
        {
            StopServer();
        }

        private void OnDestroy()
        {
            StopServer();
            if (Instance == this)
            {
                Instance = null;
            }
        }

        private void OnApplicationQuit()
        {
            StopServer();
        }

        public void StartServer()
        {
            if (isRunning) return;

            int preferredPort = ResolveConfiguredPort();
            GenerateSessionToken();

            cts = new CancellationTokenSource();
            bool boundPreferredPort = false;
            int boundPort = preferredPort;

            try
            {
                listener = new TcpListener(IPAddress.Loopback, preferredPort);
                listener.Start();
                boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                boundPreferredPort = (preferredPort == 0) || (boundPort == preferredPort);
            }
            catch (SocketException ex)
            {
                try { listener?.Stop(); } catch { }
                listener = null;

                // In Multiplayer Play Mode (MPPM), two Unity instances share one machine.
                // Fall back to the next free loopback port without clobbering the primary 8765 session file.
                try
                {
                    listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                    Debug.LogWarning(
                        $"[UnityAiBridgeServer] Port {preferredPort} is already in use ({ex.SocketErrorCode}); " +
                        $"bound secondary MPPM instance to 127.0.0.1:{boundPort}.");
                }
                catch (Exception fallbackEx)
                {
                    Debug.LogError($"[UnityAiBridgeServer] Failed to start loopback bridge: {fallbackEx.Message}");
                    try { cts?.Dispose(); } catch { }
                    cts = null;
                    return;
                }
            }

            ListeningPort = boundPort;
            isRunning = true;

            WriteSessionFile(ListeningPort, usePrimarySessionFileName: boundPreferredPort);
            Debug.Log(
                $"[UnityAiBridgeServer] Listening on http://127.0.0.1:{ListeningPort} " +
                $"(session file: {sessionFilePath ?? "none"})");

            var token = cts.Token;
            acceptLoopTask = Task.Run(() => AcceptLoopAsync(token), token);
        }

        public void StopServer()
        {
            if (!isRunning && listener == null) return;
            isRunning = false;

            try { cts?.Cancel(); } catch { }
            try { listener?.Stop(); } catch { }
            listener = null;

            while (mainThreadQueue.TryDequeue(out _)) { }

            DeleteSessionFile();

            try { cts?.Dispose(); } catch { }
            cts = null;
        }

        private int ResolveConfiguredPort()
        {
            string envPort = Environment.GetEnvironmentVariable("UNITY_BRIDGE_PORT");
            if (!string.IsNullOrWhiteSpace(envPort) &&
                int.TryParse(envPort.Trim(), out int parsed) &&
                parsed >= 1024 && parsed <= 65535)
            {
                return parsed;
            }
            return port >= 0 && port <= 65535 ? port : DefaultPort;
        }

        private void GenerateSessionToken()
        {
            string envToken = Environment.GetEnvironmentVariable("UNITY_BRIDGE_TOKEN");
            if (TryNormalizeEnvToken(envToken, out string configuredToken))
            {
                sessionToken = configuredToken;
                expectedAuthHeaderBytes = Encoding.ASCII.GetBytes("Bearer " + sessionToken);
                return;
            }

            byte[] tokenBytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(tokenBytes);
            }

            var sb = new StringBuilder(tokenBytes.Length * 2);
            for (int i = 0; i < tokenBytes.Length; i++)
            {
                sb.Append(tokenBytes[i].ToString("x2"));
            }

            sessionToken = sb.ToString();
            expectedAuthHeaderBytes = Encoding.ASCII.GetBytes("Bearer " + sessionToken);
        }

        private static bool TryNormalizeEnvToken(string raw, out string token)
        {
            token = null;
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            string trimmed = raw.Trim();
            if (trimmed.Length < 8)
                return false;

            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (c < 0x21 || c > 0x7E)
                    return false;
            }

            token = trimmed;
            return true;
        }

        private void WriteSessionFile(int boundPort, bool usePrimarySessionFileName = true)
        {
            var payload = new
            {
                url = $"http://127.0.0.1:{boundPort}",
                port = boundPort,
                token = sessionToken,
                pid = Process.GetCurrentProcess().Id,
                startedUtc = DateTime.UtcNow.ToString("O")
            };
            string json = JsonConvert.SerializeObject(payload, Formatting.Indented);
            string fileName = usePrimarySessionFileName
                ? "unity_bridge_session.json"
                : $"unity_bridge_session_{boundPort}.json";

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                string primaryPath = Path.Combine(localAppData, "CSE377-RTS", fileName);
                if (TryWriteSessionFile(primaryPath, json))
                {
                    sessionFilePath = primaryPath;
                    return;
                }
            }

            string fallbackPath = Path.Combine(Path.GetTempPath(), "CSE377-RTS", fileName);
            if (TryWriteSessionFile(fallbackPath, json))
            {
                sessionFilePath = fallbackPath;
            }
        }

        private static bool TryWriteSessionFile(string path, string content)
        {
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                string tmpPath = path + "." + Process.GetCurrentProcess().Id + ".tmp";
                File.WriteAllText(tmpPath, content, new UTF8Encoding(false));
                File.Copy(tmpPath, path, overwrite: true);
                try { File.Delete(tmpPath); } catch { }
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[UnityAiBridgeServer] Failed to write session file '{path}': {ex.Message}");
                return false;
            }
        }

        private void DeleteSessionFile()
        {
            if (string.IsNullOrEmpty(sessionFilePath)) return;
            try
            {
                if (File.Exists(sessionFilePath))
                {
                    // Only delete if this file still belongs to our session token (prevents MPPM races).
                    bool ownsFile = string.IsNullOrEmpty(sessionToken);
                    if (!ownsFile)
                    {
                        string existing = File.ReadAllText(sessionFilePath, Encoding.UTF8);
                        ownsFile = existing.Contains(sessionToken, StringComparison.Ordinal);
                    }
                    if (ownsFile)
                    {
                        File.Delete(sessionFilePath);
                    }
                }
            }
            catch
            {
                // Best-effort cleanup on shutdown
            }
            sessionFilePath = null;
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && isRunning)
            {
                TcpClient client = null;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    _ = Task.Run(() => HandleClientAsync(client, ct), ct);
                }
                catch (ObjectDisposedException)
                {
                    client?.Dispose();
                    break;
                }
                catch (SocketException)
                {
                    client?.Dispose();
                    if (ct.IsCancellationRequested || !isRunning) break;
                }
                catch
                {
                    client?.Dispose();
                    if (ct.IsCancellationRequested || !isRunning) break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                try
                {
                    client.NoDelay = true;
                    using (NetworkStream stream = client.GetStream())
                    {
                        stream.ReadTimeout = 5000;
                        stream.WriteTimeout = 5000;

                        if (!TryReadHttpRequest(stream, out HttpRequestData req, out int parseErrorCode, out string parseErrorMsg))
                        {
                            await WriteJsonResponseAsync(stream, parseErrorCode, new { error = parseErrorMsg }).ConfigureAwait(false);
                            return;
                        }

                        if (!req.Headers.TryGetValue("Authorization", out string authHeader) || !IsAuthorized(authHeader))
                        {
                            await WriteJsonResponseAsync(stream, 401, new { error = "Unauthorized" }).ConfigureAwait(false);
                            return;
                        }

                        HttpResponseData resp = DispatchRequest(req, ct);
                        await WriteRawJsonResponseAsync(stream, resp.StatusCode, resp.BodyJson).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Connection closed or timed out
                }
            }
        }

        private HttpResponseData DispatchRequest(HttpRequestData req, CancellationToken ct)
        {
            try
            {
                switch (req.Path)
                {
                    case "/health":
                        if (!string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase))
                            return JsonError(405, "Method Not Allowed");

                        var health = InvokeOnMainThread(() => new
                        {
                            status = "ok",
                            ready = true,
                            matchState = MatchManager.Instance != null ? MatchManager.Instance.State.ToString() : "Unknown",
                            localPlayerId = RtsNetworkContext.LocalPlayerId,
                            gameplayControlEnabled = RtsNetworkContext.IsGameplayControlEnabled,
                            isMultiplayerActive = RtsNetworkContext.IsMultiplayerActive,
                            isAuthoritative = RtsNetworkContext.IsAuthoritative,
                            pendingPlanCount = PendingPlanCount
                        }, ct);
                        return JsonOk(200, health);

                    case "/snapshot":
                        if (!string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase))
                            return JsonError(405, "Method Not Allowed");

                        AiSafeSnapshot snapshot = InvokeOnMainThread(
                            () => AiSafeSnapshot.CaptureForPlayer(RtsNetworkContext.LocalPlayerId),
                            ct);
                        return JsonOk(200, snapshot);

                    case "/estimate-cost":
                        if (!string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase))
                            return JsonError(405, "Method Not Allowed");

                        ActionPlan estimatePlan = GameActionValidator.DeserializeActionPlanStrict(req.Body, out string estParseError);
                        if (estimatePlan == null)
                            return JsonError(400, estParseError);

                        PlanCostEstimate estimate = InvokeOnMainThread(
                            () => GameActionValidator.EstimatePlanCost(estimatePlan),
                            ct);
                        return JsonOk(200, estimate);

                    case "/propose-plan":
                        if (!string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase))
                            return JsonError(405, "Method Not Allowed");

                        ActionPlan proposedPlan = GameActionValidator.DeserializeActionPlanStrict(req.Body, out string propParseError);
                        if (proposedPlan == null)
                            return JsonError(400, propParseError);

                        var outcome = InvokeOnMainThread(() => HandleProposePlanOnMainThread(proposedPlan), ct);
                        return JsonOk(outcome.statusCode, outcome.payload);

                    default:
                        return JsonError(404, "Not Found");
                }
            }
            catch (TimeoutException)
            {
                return JsonError(504, "Main-thread dispatch timed out.");
            }
            catch (AggregateException aex) when (IsCancellationOrDisposalException(aex))
            {
                return JsonError(503, "Bridge server is shutting down.");
            }
            catch (OperationCanceledException)
            {
                return JsonError(503, "Bridge server is shutting down.");
            }
            catch (ObjectDisposedException)
            {
                return JsonError(503, "Bridge server is shutting down.");
            }
            catch (Exception ex)
            {
                return JsonError(500, $"Internal error: {ex.Message}");
            }
        }

        private (int statusCode, object payload) HandleProposePlanOnMainThread(ActionPlan plan)
        {
            plan.PlayerId = RtsNetworkContext.LocalPlayerId;
            bool valid = GameActionValidator.ValidatePlan(plan, out string failureReason);
            PlanCostEstimate estimate = GameActionValidator.EstimatePlanCost(plan);

            if (!valid)
            {
                if (estimate != null && estimate.IsValid)
                {
                    estimate.IsValid = false;
                    estimate.FailureReason = failureReason;
                    if (!string.IsNullOrEmpty(failureReason) && !estimate.MissingPrerequisites.Contains(failureReason))
                    {
                        estimate.MissingPrerequisites.Add(failureReason);
                    }
                }

                return (422, new
                {
                    accepted = false,
                    valid = false,
                    failureReason,
                    estimate
                });
            }

            PendingPlanProposal proposal = new PendingPlanProposal
            {
                PlanId = plan.PlanId,
                Plan = plan,
                Estimate = estimate,
                ProposedAtUtc = DateTime.UtcNow
            };

            int queueCount;
            lock (proposalLock)
            {
                if (pendingProposals.Count >= maxPendingPlans)
                {
                    return (429, new
                    {
                        accepted = false,
                        valid = true,
                        failureReason = $"Pending HITL proposal queue is full (max {maxPendingPlans}).",
                        estimate
                    });
                }

                pendingProposals.Add(proposal);
                queueCount = pendingProposals.Count;
            }

            OnPlanProposed?.Invoke(proposal);

            return (200, new
            {
                accepted = true,
                valid = true,
                planId = plan.PlanId,
                queueCount,
                estimate
            });
        }

        private T InvokeOnMainThread<T>(Func<T> work, CancellationToken ct)
        {
            if (!isRunning) throw new OperationCanceledException();

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            mainThreadQueue.Enqueue(() =>
            {
                if (ct.IsCancellationRequested || !isRunning)
                {
                    tcs.TrySetCanceled();
                    return;
                }

                try
                {
                    tcs.TrySetResult(work());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                if (!tcs.Task.Wait(mainThreadTimeoutMs, ct))
                {
                    throw new TimeoutException("Unity main thread did not process the request in time.");
                }
            }
            catch (AggregateException aex)
            {
                var flattened = aex.Flatten();
                if (IsCancellationOrDisposalException(flattened))
                {
                    throw new OperationCanceledException("Bridge server is shutting down.", flattened);
                }

                if (flattened.InnerExceptions.Count == 1)
                {
                    ExceptionDispatchInfo.Capture(flattened.InnerExceptions[0]).Throw();
                }

                throw;
            }

            return tcs.Task.GetAwaiter().GetResult();
        }

        private static bool IsCancellationOrDisposalException(AggregateException aex)
        {
            var flattened = aex.Flatten();
            if (flattened.InnerExceptions.Count == 0)
            {
                return false;
            }

            for (int i = 0; i < flattened.InnerExceptions.Count; i++)
            {
                var inner = flattened.InnerExceptions[i];
                if (!(inner is OperationCanceledException) && !(inner is ObjectDisposedException))
                {
                    return false;
                }
            }

            return true;
        }

        private bool IsAuthorized(string authHeader)
        {
            if (string.IsNullOrEmpty(authHeader) || expectedAuthHeaderBytes == null)
                return false;

            byte[] provided = Encoding.ASCII.GetBytes(authHeader.Trim());
            if (provided.Length != expectedAuthHeaderBytes.Length)
                return false;

            int diff = 0;
            for (int i = 0; i < provided.Length; i++)
            {
                diff |= provided[i] ^ expectedAuthHeaderBytes[i];
            }
            return diff == 0;
        }

        private static bool TryReadHttpRequest(NetworkStream stream, out HttpRequestData req, out int errorCode, out string errorMsg)
        {
            req = null;
            errorCode = 400;
            errorMsg = "Bad Request";

            byte[] buffer = new byte[MaxHeaderBytes];
            int totalRead = 0;
            int headerEndIndex = -1;

            while (totalRead < MaxHeaderBytes)
            {
                int read = stream.Read(buffer, totalRead, MaxHeaderBytes - totalRead);
                if (read <= 0) break;
                totalRead += read;

                headerEndIndex = FindHeaderTerminator(buffer, totalRead);
                if (headerEndIndex >= 0) break;
            }

            if (headerEndIndex < 0)
            {
                errorCode = totalRead >= MaxHeaderBytes ? 431 : 400;
                errorMsg = totalRead >= MaxHeaderBytes ? "Request Header Fields Too Large" : "Malformed HTTP headers";
                return false;
            }

            string headerText = Encoding.ASCII.GetString(buffer, 0, headerEndIndex);
            string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0)
            {
                errorCode = 400;
                errorMsg = "Missing request line";
                return false;
            }

            string[] requestLineParts = lines[0].Split(' ');
            if (requestLineParts.Length < 2)
            {
                errorCode = 400;
                errorMsg = "Malformed request line";
                return false;
            }

            string method = requestLineParts[0].Trim();
            string rawTarget = requestLineParts[1].Trim();
            int queryIndex = rawTarget.IndexOf('?');
            string path = queryIndex >= 0 ? rawTarget.Substring(0, queryIndex) : rawTarget;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                string key = lines[i].Substring(0, colon).Trim();
                string value = lines[i].Substring(colon + 1).Trim();
                headers[key] = value;
            }

            int contentLength = 0;
            if (headers.TryGetValue("Content-Length", out string clValue))
            {
                if (!int.TryParse(clValue, out contentLength) || contentLength < 0)
                {
                    errorCode = 400;
                    errorMsg = "Invalid Content-Length";
                    return false;
                }
                if (contentLength > MaxBodyBytes)
                {
                    errorCode = 413;
                    errorMsg = "Payload Too Large";
                    return false;
                }
            }

            string body = string.Empty;
            if (contentLength > 0)
            {
                byte[] bodyBytes = new byte[contentLength];
                int bodyStart = headerEndIndex + 4;
                int alreadyBuffered = Math.Max(0, totalRead - bodyStart);
                int toCopy = Math.Min(alreadyBuffered, contentLength);
                if (toCopy > 0)
                {
                    Buffer.BlockCopy(buffer, bodyStart, bodyBytes, 0, toCopy);
                }

                int offset = toCopy;
                while (offset < contentLength)
                {
                    int read = stream.Read(bodyBytes, offset, contentLength - offset);
                    if (read <= 0)
                    {
                        errorCode = 400;
                        errorMsg = "Incomplete request body";
                        return false;
                    }
                    offset += read;
                }

                body = Encoding.UTF8.GetString(bodyBytes, 0, contentLength);
            }

            req = new HttpRequestData
            {
                Method = method,
                Path = path,
                Headers = headers,
                Body = body
            };
            return true;
        }

        private static int FindHeaderTerminator(byte[] buffer, int length)
        {
            for (int i = 0; i <= length - 4; i++)
            {
                if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                {
                    return i;
                }
            }
            return -1;
        }

        private static HttpResponseData JsonOk(int statusCode, object payload)
        {
            return new HttpResponseData
            {
                StatusCode = statusCode,
                BodyJson = JsonConvert.SerializeObject(payload, AiJsonSettings.ResponseOutput)
            };
        }

        private static HttpResponseData JsonError(int statusCode, string message)
        {
            return JsonOk(statusCode, new { error = message });
        }

        private static Task WriteJsonResponseAsync(NetworkStream stream, int statusCode, object payload)
        {
            string json = JsonConvert.SerializeObject(payload, AiJsonSettings.ResponseOutput);
            return WriteRawJsonResponseAsync(stream, statusCode, json);
        }

        private static async Task WriteRawJsonResponseAsync(NetworkStream stream, int statusCode, string bodyJson)
        {
            byte[] bodyBytes = Encoding.UTF8.GetBytes(bodyJson ?? "{}");
            string reason = GetReasonPhrase(statusCode);
            string header =
                $"HTTP/1.1 {statusCode} {reason}\r\n" +
                "Content-Type: application/json; charset=utf-8\r\n" +
                $"Content-Length: {bodyBytes.Length}\r\n" +
                "Connection: close\r\n" +
                "Cache-Control: no-store\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);

            await stream.WriteAsync(headerBytes, 0, headerBytes.Length).ConfigureAwait(false);
            await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }

        private static string GetReasonPhrase(int statusCode)
        {
            switch (statusCode)
            {
                case 200: return "OK";
                case 400: return "Bad Request";
                case 401: return "Unauthorized";
                case 404: return "Not Found";
                case 405: return "Method Not Allowed";
                case 413: return "Payload Too Large";
                case 422: return "Unprocessable Entity";
                case 429: return "Too Many Requests";
                case 431: return "Request Header Fields Too Large";
                case 500: return "Internal Server Error";
                case 503: return "Service Unavailable";
                case 504: return "Gateway Timeout";
                default: return "Error";
            }
        }

        private sealed class HttpRequestData
        {
            public string Method;
            public string Path;
            public Dictionary<string, string> Headers;
            public string Body;
        }

        private sealed class HttpResponseData
        {
            public int StatusCode;
            public string BodyJson;
        }
    }
}
