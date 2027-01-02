using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenClaw.TestSupport.Gateway;

/// <summary>Safe diagnostic metadata only. Request IDs, credentials and payloads are never retained.</summary>
public sealed record GatewayFixtureRequest(
    string Method,
    string? SessionKey,
    string Outcome,
    string? Decision = null,
    string? ApprovalId = null,
    bool AdvertisesExecApprovals = false,
    string? ModelCatalogView = null,
    bool? IncludeModelDetails = null,
    string? AgentId = null,
    bool IsUnscopedCronCatalogRead = false,
    bool IsChildSessionList = false);

public sealed record GatewayFixtureEvent(string Event, int DeliveredConnections);

/// <summary>
/// An independently owned, operator-only loopback Gateway. Responses are selected by
/// method and parameters, not consumed from a tape. No request is forwarded anywhere.
/// </summary>
public sealed class FixtureGatewayServer : IAsyncDisposable
{
    /// <summary>
    /// Request label for the one plain-HTTP route the fixture serves, the authenticated profile photo.
    /// The colon is outside the WebSocket method alphabet, so it cannot collide with a Gateway method.
    /// </summary>
    public const string AvatarRequestMethod = "http:users.avatar";

    /// <summary>
    /// Request label for the Companion's reads of the Control UI's stylesheets (built-in theme resolution). The
    /// fixture answers them 404, as a Gateway with its Control UI disabled does, so the bundled theme table applies.
    /// </summary>
    public const string ControlUiRequestMethod = "http:control-ui";

    /// <summary>
    /// Flat colour of the authenticated scenario profile's photo. It is neither a Windows accent nor the
    /// initials fallback, so finding it in a rendered window proves the photo was decoded.
    /// </summary>
    public const int OwnerAvatarRgb = 0x2ECC40;

    private const string AvatarRoutePrefix = "/api/users/";
    private const string AvatarRouteSuffix = "/avatar";
    private const int MaximumRequestHeadBytes = 16 * 1024;

    // An 8x8 PNG of OwnerAvatarRgb. A constant keeps this library free of an image-encoding dependency.
    private static readonly byte[] OwnerAvatarPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAEUlEQVR42mPQO+OAFTEMLQkAqApOgZtsmosAAAAASUVORK5CYII=");

    private readonly GatewayScenario _scenario;
    private readonly byte[] _tokenHash;
    private readonly TcpListener _listener;
    private readonly TcpListener? _sandboxListener;
    private readonly Task _sandboxLoop = Task.CompletedTask;
    private readonly CancellationTokenSource _lifetime;
    private readonly object _sync = new();
    private readonly List<Task> _connections = [];
    private readonly List<GatewayFixtureRequest> _requests = [];
    private readonly List<GatewayFixtureEvent> _events = [];
    private readonly List<int> _unexpectedIndices = [];
    private readonly HashSet<int> _subscriptions = [];
    private readonly HashSet<string> _issuedApprovalIds = new(StringComparer.Ordinal);
    private readonly Dictionary<int, ActiveConnection> _authenticatedConnections = [];
    private readonly Dictionary<string, TaskCompletionSource> _historyGates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource> _responseGates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<JsonElement>> _interceptedRequests = new(StringComparer.Ordinal);
    private TaskCompletionSource? _sessionMutationGate;
    private TaskCompletionSource? _agentsListGate;
    private JsonElement? _agentsRoster;
    private bool _agentsListUnsupported;
    private bool _systemsInventoryUnavailable;
    private TaskCompletionSource? _chatSendGate;
    private TaskCompletionSource? _connectionHandshakeGate;
    private TaskCompletionSource<bool>? _chatAbortGate;
    private int _chatEventSequence;
    private TaskCompletionSource? _nextSessionListGate;
    private TaskCompletionSource? _heldSessionList;
    private TaskCompletionSource? _sessionListCaptured;
    private readonly Dictionary<string, Func<JsonElement, object>> _readResponses = new(StringComparer.Ordinal);
    private Func<JsonElement, object>? _sessionListRead;
    private readonly TaskCompletionSource _handshake = NewSignal();
    private readonly TaskCompletionSource _accepted = NewSignal();
    private TaskCompletionSource _requestChanged = NewSignal();
    private readonly Task _acceptLoop;
    private Task? _disposal;
    private int _connectionCount;
    private int _activeConnectionCount;
    private int _sharedCredentialConnects;
    private int _deviceTokenRejections;
    private static readonly JsonElement EmptyParameters = JsonSerializer.SerializeToElement(new { });
    private sealed record ActiveConnection(WebSocket Socket, SemaphoreSlim SendLock, CancellationToken CancellationToken,
        bool ChatOnlyAssistantText, bool InteractiveApprovals)
    {
        public int Borrowers { get; set; }
        public bool Retired { get; set; }
        public TaskCompletionSource Drained { get; } = NewSignal();
    }

    public Uri Endpoint { get; }
    public InteractiveGatewayRuntime? Interactive { get; }
    public IReadOnlyList<GatewayFixtureEvent> Events
    {
        get { lock (_sync) return _events.ToArray(); }
    }

    /// <summary>
    /// The only device token this fixture accepts. A connect carrying any other
    /// device token is answered with <c>AUTH_DEVICE_TOKEN_MISMATCH</c>, modelling a
    /// gateway whose pairing record no longer matches the caller's stored credential.
    /// When null, every presented device token is rejected.
    /// </summary>
    public string? AcceptedDeviceToken { get; set; }

    /// <summary>
    /// Raised on the server side immediately before a presented device token is
    /// answered with <c>AUTH_DEVICE_TOKEN_MISMATCH</c>. Lets a test change the
    /// authority a caller will re-verify during recovery, so recovery-time
    /// rejection can be exercised through the production connect path.
    /// </summary>
    public Action? DeviceTokenRejected { get; set; }

    /// <summary>Pre-authentication startup rejections before this fixture admits an operator.</summary>
    public int StartupRejectionsRemaining { get; set; }
    public int StartupRetryAfterMs { get; set; } = 100;
    public Action? StartupRejected { get; set; }
    public bool CloseAfterStartupRejection { get; set; } = true;

    /// <summary>Connect attempts that presented no device token, so the shared credential was judged.</summary>
    public int SharedCredentialConnects => Volatile.Read(ref _sharedCredentialConnects);

    /// <summary>Connect attempts whose presented device token was rejected.</summary>
    public int DeviceTokenRejections => Volatile.Read(ref _deviceTokenRejections);
    public Task HandshakeCompleted => _handshake.Task;
    public Task ConnectionAccepted => _accepted.Task;
    public int ConnectionCount => Volatile.Read(ref _connectionCount);
    public int ActiveConnectionCount => Volatile.Read(ref _activeConnectionCount);
    public int SubscriptionCount
    {
        get { lock (_sync) return _subscriptions.Count; }
    }
    public IReadOnlyList<GatewayFixtureRequest> Requests
    {
        get { lock (_sync) return _requests.ToArray(); }
    }
    public IReadOnlyList<GatewayFixtureRequest> UnexpectedRequests
    {
        get { lock (_sync) return _unexpectedIndices.Select(i => _requests[i]).ToArray(); }
    }

    private FixtureGatewayServer(GatewayScenario scenario, string token, CancellationToken cancellationToken,
        TimeSpan? eventDelay, TimeSpan? interactionTimeout)
    {
        _scenario = scenario;
        _tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (scenario.IsInteractive)
            Interactive = new InteractiveGatewayRuntime(scenario, BroadcastAsync, CloseConnectionsAsync,
                _lifetime.Token, eventDelay ?? TimeSpan.FromMilliseconds(350), interactionTimeout ?? TimeSpan.FromSeconds(60));
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Endpoint = new Uri($"ws://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
        if (scenario.Boards is { } boards)
        {
            // The widget sandbox proxy needs its own origin, like the Gateway's sandbox listener.
            _sandboxListener = new TcpListener(IPAddress.Loopback, 0);
            _sandboxListener.Start();
            boards.SandboxPort = ((IPEndPoint)_sandboxListener.LocalEndpoint).Port;
            _sandboxLoop = SandboxLoopAsync(_sandboxListener);
        }
        _acceptLoop = AcceptLoopAsync();
    }

    public static Task<FixtureGatewayServer> StartAsync(
        GatewayScenario scenario, string token, CancellationToken cancellationToken = default,
        TimeSpan? eventDelay = null, TimeSpan? interactionTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new FixtureGatewayServer(scenario, token, cancellationToken, eventDelay, interactionTimeout));
    }

    private async Task BroadcastAsync(string eventName, object payload)
    {
        ActiveConnection[] targets;
        lock (_sync) targets = _authenticatedConnections.Values.ToArray();
        // The Gateway omits agent assistant text for clients that render chat frames only.
        var assistantText = eventName == "agent" && IsAssistantTextEvent(JsonSerializer.SerializeToElement(payload));
        var delivered = 0;
        foreach (var target in targets)
        {
            if (assistantText && target.ChatOnlyAssistantText)
                continue;
            try
            {
                using var send = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, target.CancellationToken);
                send.CancelAfter(TimeSpan.FromSeconds(5));
                if (target.Socket.State != WebSocketState.Open) continue;
                await SendAsync(target.Socket, target.SendLock, new { type = "event", @event = eventName, payload }, send.Token);
                delivered++;
            }
            catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested) { target.Socket.Abort(); }
            catch (WebSocketException) { target.Socket.Abort(); }
            catch (ObjectDisposedException) { }
        }
        // Zero recipients is expected during a scripted disconnect. Histories remain
        // authoritative for reconnect; never retain message or question content here.
        lock (_sync) _events.Add(new GatewayFixtureEvent(eventName, delivered));
    }

    private const string ChatOnlyAssistantTextCapability = "chat-only-assistant-text";

    private static bool HasCapability(JsonElement parameters, string capability) =>
        parameters.ValueKind == JsonValueKind.Object &&
        parameters.TryGetProperty("caps", out var caps) &&
        caps.ValueKind == JsonValueKind.Array &&
        caps.EnumerateArray().Any(cap => cap.ValueKind == JsonValueKind.String && cap.GetString() == capability);

    private static bool IsAssistantTextEvent(JsonElement payload) =>
        ReadString(payload, "stream") == "assistant" &&
        payload.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
        (ReadString(data, "text") is not null || ReadString(data, "delta") is not null);

    private bool _refuseConnections;

    /// <summary>Simulates an unreachable Gateway: new sockets are dropped and open ones are closed.</summary>
    public Task GoOfflineAsync(CancellationToken cancellationToken = default)
    {
        Volatile.Write(ref _refuseConnections, true);
        return CloseConnectionsAsync(cancellationToken);
    }

    /// <summary>Accepts connections again after <see cref="GoOfflineAsync"/>.</summary>
    public void GoOnline() => Volatile.Write(ref _refuseConnections, false);

    /// <summary>Holds new handshakes so native reconnect UI can be observed without racing the server.</summary>
    public void HoldConnectionHandshakes()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);
            if (_connectionHandshakeGate is not null)
                throw new InvalidOperationException("Connection handshakes are already held.");
            _connectionHandshakeGate = NewSignal();
        }
    }

    public void ReleaseConnectionHandshakes()
    {
        lock (_sync)
        {
            var gate = _connectionHandshakeGate ?? throw new InvalidOperationException("Connection handshakes are not held.");
            _connectionHandshakeGate = null;
            gate.TrySetResult();
        }
    }

    public Task PublishUpdateRestartAsync(string runId) =>
        BroadcastAsync("shutdown", new { reason = "gateway restarting", restartExpectedMs = 1500, updateRunId = runId });

    public async Task CloseConnectionsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var connections = AcquireConnections(onlyOpen: false);
        try
        {
            foreach (var connection in connections)
            {
                try
                {
                    using var close = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connection.CancellationToken);
                    close.CancelAfter(TimeSpan.FromSeconds(5));
                    await connection.SendLock.WaitAsync(close.Token);
                    try
                    {
                        if (connection.Socket.State == WebSocketState.Open)
                            await connection.Socket.CloseOutputAsync((WebSocketCloseStatus)1012, "Fixture restart", close.Token);
                    }
                    finally { connection.SendLock.Release(); }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { connection.Socket.Abort(); }
                catch (WebSocketException) { connection.Socket.Abort(); }
                catch (ObjectDisposedException) { }
            }
        }
        finally { ReleaseConnections(connections); }
    }

    private ActiveConnection[] AcquireConnections(bool onlyOpen)
    {
        lock (_sync)
        {
            var connections = _authenticatedConnections.OrderByDescending(pair => pair.Key)
                .Select(pair => pair.Value)
                .Where(connection => !onlyOpen || connection.Socket.State == WebSocketState.Open)
                .ToArray();
            foreach (var connection in connections) connection.Borrowers++;
            return connections;
        }
    }

    private void ReleaseConnections(ActiveConnection[] connections)
    {
        lock (_sync)
        {
            foreach (var connection in connections)
                if (--connection.Borrowers == 0 && connection.Retired) connection.Drained.TrySetResult();
        }
    }

    /// <summary>Holds subsequent reads of this history until ReleaseHistory. Other requests continue normally.</summary>
    public void HoldHistory(string sessionKey)
    {
        if (!_scenario.ContainsSession(sessionKey))
            throw new ArgumentException("Unknown fixture session key.", nameof(sessionKey));
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);
            if (!_historyGates.TryAdd(sessionKey, NewSignal()))
                throw new InvalidOperationException("History is already held for this session.");
        }
    }

    public void ReleaseHistory(string sessionKey)
    {
        lock (_sync)
        {
            if (!_historyGates.Remove(sessionKey, out var signal))
                throw new InvalidOperationException("History is not held for this session.");
            signal.TrySetResult();
        }
    }

    public void HoldSessionMutations()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);
            if (_sessionMutationGate is not null)
                throw new InvalidOperationException("Session mutations are already held.");
            _sessionMutationGate = NewSignal();
        }
    }

    public void ReleaseSessionMutations()
    {
        lock (_sync)
        {
            var gate = _sessionMutationGate ?? throw new InvalidOperationException("Session mutations are not held.");
            _sessionMutationGate = null;
            gate.TrySetResult();
        }
    }

    public void HoldChatSends()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);
            if (_chatSendGate is not null)
                throw new InvalidOperationException("Chat sends are already held.");
            _chatSendGate = NewSignal();
        }
    }

    public void ReleaseChatSends()
    {
        lock (_sync)
        {
            var gate = _chatSendGate ??
                throw new InvalidOperationException("Chat sends are not held.");
            _chatSendGate = null;
            gate.TrySetResult();
        }
    }

    public void HoldChatAborts()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);
            if (_chatAbortGate is not null)
                throw new InvalidOperationException("Chat aborts are already held.");
            _chatAbortGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void ReleaseChatAborts(bool fail = false)
    {
        lock (_sync)
        {
            var gate = _chatAbortGate ?? throw new InvalidOperationException("Chat aborts are not held.");
            _chatAbortGate = null;
            gate.TrySetResult(fail);
        }
    }

    public string[] ChatRunIds(string sessionKey) => _scenario.ChatRunIds(sessionKey);

    public Task PublishChatUserAsync(string sessionKey, string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return PublishEventAsync(new
        {
            type = "event",
            @event = "chat",
            payload = new
            {
                sessionKey,
                state = "final",
                ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                message = new { role = "user", content = new[] { new { type = "text", text } } }
            }
        }, cancellationToken);
    }

    public Task PublishChatRunEventAsync(string sessionKey, string runId, string stream, object data,
        CancellationToken cancellationToken = default) =>
        PublishChatRunEventAsync("agent", sessionKey, runId, stream, data, cancellationToken);

    public Task PublishSessionToolEventAsync(string sessionKey, string runId, object data,
        CancellationToken cancellationToken = default) =>
        PublishChatRunEventAsync("session.tool", sessionKey, runId, "tool", data, cancellationToken);

    private Task PublishChatRunEventAsync(string eventName, string sessionKey, string runId, string stream, object data,
        CancellationToken cancellationToken = default)
    {
        ValidateChatRun(sessionKey, runId);
        if (stream is not ("lifecycle" or "assistant" or "tool" or "item"))
            throw new ArgumentException("Expected a lifecycle, assistant, tool or item stream.", nameof(stream));
        ArgumentNullException.ThrowIfNull(data);
        var message = new
        {
            type = "event", @event = eventName,
            payload = new
            {
                sessionKey, runId, stream, data,
                seq = Interlocked.Increment(ref _chatEventSequence),
                ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }
        };
        if (!IsAssistantTextEvent(JsonSerializer.SerializeToElement(message.payload)))
            return PublishEventAsync(message, cancellationToken);
        return PublishAssistantTextAsync(message, cancellationToken);
    }

    // Like the Gateway, agent assistant text is withheld from clients that render chat frames only.
    private async Task PublishAssistantTextAsync(object message, CancellationToken cancellationToken)
    {
        var acquired = AcquireConnections(onlyOpen: true);
        try
        {
            if (acquired.Length == 0)
                throw new InvalidOperationException("No authenticated fixture connection is available.");
            var targets = acquired.Where(target => !target.ChatOnlyAssistantText).ToArray();
            if (targets.Length > 0)
                await PublishEventAsync(targets, message, cancellationToken);
        }
        finally { ReleaseConnections(acquired); }
    }

    public Task PublishChatFinalAsync(string sessionKey, string runId, string text,
        CancellationToken cancellationToken = default)
    {
        ValidateChatRun(sessionKey, runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return PublishEventAsync(new
        {
            type = "event", @event = "chat",
            payload = new { sessionKey, runId, state = "final", message = new { role = "assistant", content = text } }
        }, cancellationToken);
    }

    /// <summary>
    /// Publishes one agent frame at a caller-chosen timestamp. The run does not have to be a chat.send receipt.
    /// </summary>
    public Task PublishTimestampedAgentAsync(string sessionKey, string runId, string stream, object data,
        long timestampMs, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        if (stream is not ("lifecycle" or "assistant" or "tool" or "item"))
            throw new ArgumentException("Expected a lifecycle, assistant, tool or item stream.", nameof(stream));
        ArgumentNullException.ThrowIfNull(data);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timestampMs);
        return PublishEventAsync(new
        {
            type = "event", @event = "agent",
            payload = new
            {
                sessionKey, runId, stream, data,
                seq = Interlocked.Increment(ref _chatEventSequence),
                ts = timestampMs
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Publishes one chat frame at a caller-chosen timestamp. A null run id omits the field.
    /// </summary>
    public Task PublishTimestampedChatAsync(string sessionKey, string role, string text, string state,
        long timestampMs, string? runId = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (state is not ("final" or "error" or "aborted" or "delta"))
            throw new ArgumentException("Expected a chat state.", nameof(state));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timestampMs);
        var payload = new Dictionary<string, object?>
        {
            ["sessionKey"] = sessionKey,
            ["state"] = state,
            ["ts"] = timestampMs,
            ["message"] = new Dictionary<string, object?>
            {
                ["role"] = role,
                ["content"] = role == "assistant" ? text : (object)new[] { new { type = "text", text } }
            }
        };
        if (!string.IsNullOrWhiteSpace(runId))
            payload["runId"] = runId;
        return PublishEventAsync(new { type = "event", @event = "chat", payload }, cancellationToken);
    }

    /// <summary>
    /// Publishes a session.message whose run id is only in message metadata.
    /// </summary>
    public Task PublishTimestampedTranscriptAsync(string sessionKey, string role, string text, long timestampMs,
        string persistedRunId, string sessionId, string? messageId = null, int? messageSeq = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentException.ThrowIfNullOrWhiteSpace(persistedRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timestampMs);
        var metadata = new Dictionary<string, object?> { ["runId"] = persistedRunId };
        if (!string.IsNullOrWhiteSpace(messageId))
            metadata["id"] = messageId;
        if (messageSeq is not null)
            metadata["seq"] = messageSeq;
        var message = new Dictionary<string, object?>
        {
            ["role"] = role,
            ["content"] = role == "assistant" ? text : (object)new[] { new { type = "text", text } },
            ["__openclaw"] = metadata
        };
        var payload = new Dictionary<string, object?>
        {
            ["sessionKey"] = sessionKey,
            ["ts"] = timestampMs,
            ["sessionId"] = sessionId,
            ["message"] = message
        };
        if (role != "assistant")
            payload["state"] = "final";
        return PublishEventAsync(new { type = "event", @event = "session.message", payload }, cancellationToken);
    }

    /// <summary>Publishes the producer's optional terminal content and authoritative display-tail override.</summary>
    public Task PublishChatTerminalAsync(string sessionKey, string runId, string state,
        string? text = null, IReadOnlyList<object>? displayContent = null, bool yielded = false,
        CancellationToken cancellationToken = default)
    {
        ValidateChatRun(sessionKey, runId);
        if (state is not ("final" or "error" or "aborted"))
            throw new ArgumentException("Expected a terminal chat state.", nameof(state));
        var payload = new Dictionary<string, object?>
        {
            ["sessionKey"] = sessionKey, ["runId"] = runId, ["state"] = state,
            ["seq"] = Interlocked.Increment(ref _chatEventSequence),
        };
        if (yielded)
            payload["yielded"] = true;
        if (text is not null)
        {
            var message = new Dictionary<string, object?> { ["role"] = "assistant",
                ["content"] = new[] { new { type = "text", text } } };
            if (displayContent is not null)
                message["openclawDisplayContent"] = displayContent;
            payload["message"] = message;
        }
        return PublishEventAsync(new { type = "event", @event = "chat", payload }, cancellationToken);
    }

    public Task PublishChatSnapshotAsync(string sessionKey, string runId, string text,
        bool includeRunId, CancellationToken cancellationToken = default)
    {
        ValidateChatRun(sessionKey, runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return PublishEventAsync(new
        {
            type = "event", @event = "session.message",
            payload = new
            {
                sessionKey, runId = includeRunId ? runId : null,
                message = new { role = "assistant", content = text }
            }
        }, cancellationToken);
    }

    public Task PublishPersistedAssistantAsync(string sessionKey, string runId, string messageId,
        int messageSequence, string text, CancellationToken cancellationToken = default)
    {
        ValidateChatRun(sessionKey, runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return PublishEventAsync(new
        {
            type = "event", @event = "session.message",
            payload = new
            {
                sessionKey, runId, hasActiveRun = true, activeRunIds = new[] { runId },
                messageId, messageSeq = messageSequence,
                message = new
                {
                    role = "assistant", timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    __openclaw = new { id = messageId, seq = messageSequence, runId },
                    content = new[] { new { type = "text", text,
                        textSignature = JsonSerializer.Serialize(new { v = 1, id = messageId, phase = "final_answer" }) } },
                }
            }
        }, cancellationToken);
    }

    private void ValidateChatRun(string sessionKey, string runId)
    {
        if (!_scenario.ContainsChatRun(sessionKey, runId))
            throw new ArgumentException("Chat run was not issued for this fixture session.", nameof(runId));
    }

    public Task PublishChatContentAsync(string sessionKey, string runId, IReadOnlyList<object> content,
        bool isFinal, CancellationToken cancellationToken = default)
    {
        ValidateChatRun(sessionKey, runId);
        ArgumentNullException.ThrowIfNull(content);
        if (content.Count == 0)
            throw new ArgumentException("Chat content must contain at least one block.", nameof(content));
        return PublishEventAsync(new
        {
            type = "event", @event = "chat",
            payload = new
            {
                sessionKey, runId, state = isFinal ? "final" : "delta",
                message = new { role = "assistant", content }
            }
        }, cancellationToken);
    }

    /// <summary>Hold replies for one method after the scenario has produced their payloads.</summary>
    public void HoldResponses(string method)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);
            if (!_responseGates.TryAdd(method, NewSignal()))
                throw new InvalidOperationException($"Responses for {method} are already held.");
        }
    }

    public void ReleaseResponses(string method)
    {
        lock (_sync)
        {
            if (!_responseGates.Remove(method, out var gate))
                throw new InvalidOperationException($"Responses for {method} are not held.");
            gate.TrySetResult();
        }
    }

    /// <summary>
    /// Takes the next request for one method before the scenario applies it and never replies.
    /// The test decides when the Gateway applies it, for example after a disconnect loses the reply.
    /// </summary>
    public Task<JsonElement> InterceptNextRequest(string method)
    {
        var intercepted = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);
            if (!_interceptedRequests.TryAdd(method, intercepted))
                throw new InvalidOperationException($"A {method} request is already intercepted.");
        }
        return intercepted.Task;
    }

    /// <summary>Replaces only the synthetic agents.list response; authentication remains unchanged.</summary>
    public void SetAgentsRoster(JsonElement roster)
    {
        if (roster.ValueKind != JsonValueKind.Object ||
            !roster.TryGetProperty("agents", out var agents) || agents.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("An agents roster object is required.", nameof(roster));
        lock (_sync)
            _agentsRoster = roster.Clone();
    }

    public void RejectAgentsListAsUnsupported()
    {
        lock (_sync)
            _agentsListUnsupported = true;
    }

    /// <summary>Injects a real inventory-read failure for isolated Systems recovery proof.</summary>
    public void SetSystemsInventoryUnavailable(bool unavailable)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);
            _systemsInventoryUnavailable = unavailable;
        }
    }

    public void HoldAgentsList()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);
            if (_agentsListGate is not null)
                throw new InvalidOperationException("An agents listing is already held.");
            _agentsListGate = NewSignal();
        }
    }

    public void ReleaseAgentsList()
    {
        lock (_sync)
        {
            var gate = _agentsListGate ?? throw new InvalidOperationException("No agents listing is held.");
            _agentsListGate = null;
            gate.TrySetResult();
        }
    }

    /// <summary>
    /// Hold one listing snapshot while subsequent requests remain independent.
    /// This hold skips child listings scoped by <c>spawnedBy</c>, which complete normally.
    /// </summary>
    public Task HoldNextSessionList()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);
            if (_heldSessionList is not null)
                throw new InvalidOperationException("A session listing is already held.");
            _nextSessionListGate = _heldSessionList = NewSignal();
            _sessionListCaptured = NewSignal();
            return _sessionListCaptured.Task;
        }
    }

    public void ReleaseSessionList()
    {
        lock (_sync)
        {
            var held = _heldSessionList ?? throw new InvalidOperationException("No session listing is held.");
            _heldSessionList = _nextSessionListGate = null;
            _sessionListCaptured = null;
            held.TrySetResult();
        }
    }

    public void OverrideSearchRead(string method, Func<JsonElement, object> response)
    {
        if (method is not ("skills.status" or "sessions.search" or "sessions.list"))
            throw new ArgumentException("Only search reads may be overridden.", nameof(method));
        lock (_sync) _readResponses[method] = response;
    }

    /// <summary>Supplies raw history or a bounded saved-message response without changing production projection.</summary>
    public void OverrideChatRead(string method, Func<JsonElement, object> response)
    {
        if (method is not ("chat.history" or "chat.message.get"))
            throw new ArgumentException("Only transcript reads may be overridden.", nameof(method));
        lock (_sync) _readResponses[method] = response;
    }

    /// <summary>Inject a producer FORBIDDEN reply without exposing test-internal exception types.</summary>
    public void ForbidProfileRead() => OverrideProfileRead(_ =>
        throw new FixtureRequestException("FORBIDDEN", "Synthetic profile access failure."));

    public void OverrideSessionListRead(Func<JsonElement, object> response)
    {
        lock (_sync) _sessionListRead = response;
    }

    public Task PublishTranscriptEventAsync(string eventName, object payload)
    {
        if (eventName is not ("session.message" or "sessions.changed"))
            throw new ArgumentException("Only transcript events are supported.", nameof(eventName));
        return BroadcastAsync(eventName, payload);
    }

    public void OverrideProfileRead(Func<JsonElement, object> response)
    {
        lock (_sync) _readResponses["users.self"] = response;
    }

    public void OverridePluginUiDescriptors(Func<JsonElement, object> response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (!_scenario.ReadMethods.Contains("plugins.uiDescriptors", StringComparer.Ordinal))
            throw new InvalidOperationException("The fixture scenario does not advertise plugins.uiDescriptors.");
        lock (_sync) _readResponses["plugins.uiDescriptors"] = response;
    }

    public Task NotifyPluginsChangedAsync(long generation, CancellationToken cancellationToken = default) =>
        PublishEventAsync(new
        {
            type = "event",
            @event = "plugins.changed",
            payload = new { generation },
        }, cancellationToken);

    public Task NotifyPluginControlUiChangedAsync(string revision, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(revision);
        return PublishEventAsync(new
        {
            type = "event",
            @event = "plugins.controlUi.changed",
            payload = new { revision },
        }, cancellationToken);
    }

    public Task PublishSelfProfileChangedAsync() =>
        BroadcastAsync("sessions.changed", new { reason = "profile-identity" });

    /// <summary>Publishes synthetic channel health and presence through the real Gateway event path.</summary>
    public Task PublishHealthAsync(object payload)
    {
        lock (_sync) _readResponses["health"] = _ => payload;
        return BroadcastAsync("health", payload);
    }

    public void FailSearchRead(string method) => OverrideSearchRead(method, _ =>
        throw new FixtureRequestException("FIXTURE_SEARCH_FAILURE", "Synthetic read failure."));

    public void ClearSearchReadOverride(string method)
    {
        lock (_sync) _readResponses.Remove(method);
    }

    /// <summary>Releases the gate immediately. Await response/UI readiness separately after releasing.</summary>
    public Task ReleaseHistoryAsync(string sessionKey)
    {
        ReleaseHistory(sessionKey);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Waits for receipt, including a request currently held at a history gate.
    /// Occurrence is one-based and includes earlier requests in this server's lifetime.
    /// </summary>
    public async Task<GatewayFixtureRequest> WaitForRequestAsync(
        string method, string? sessionKey = null, int occurrence = 1, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(occurrence);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        while (true)
        {
            Task changed;
            lock (_sync)
            {
                var request = _requests.Where(r => r.Method == method && (sessionKey is null || r.SessionKey == sessionKey))
                    .Skip(occurrence - 1).FirstOrDefault();
                if (request is not null)
                    return request;
                changed = _requestChanged.Task;
            }
            await changed.WaitAsync(wait.Token);
        }
    }

    public async Task<GatewayFixtureRequest> WaitForCompletedRequestAsync(
        string method,
        string? sessionKey = null,
        int occurrence = 1,
        CancellationToken cancellationToken = default,
        Func<GatewayFixtureRequest, bool>? match = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(occurrence);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        while (true)
        {
            Task changed;
            lock (_sync)
            {
                var request = _requests
                    .Where(request => request.Method == method
                        && (sessionKey is null || request.SessionKey == sessionKey)
                        && (match is null || match(request))
                        && request.Outcome != "pending")
                    .Skip(occurrence - 1)
                    .FirstOrDefault();
                if (request is not null)
                    return request;
                changed = _requestChanged.Task;
            }
            await changed.WaitAsync(wait.Token);
        }
    }

    /// <summary>One canonical top-level exec request for the read-only Inbox scenario.
    /// The authenticated transport is unchanged. This never issues a resolvable approval ID.</summary>
    public async Task PublishInboxFeedApprovalAsync(CancellationToken cancellationToken = default)
    {
        var targets = AcquireConnections(onlyOpen: true);
        try
        {
            if (targets.Length == 0)
                throw new InvalidOperationException("No authenticated fixture connection is available.");
            var payload = _scenario.CreateInboxLiveApproval();
            await PublishEventAsync(targets, new { type = "event", @event = "exec.approval.requested", payload }, cancellationToken);
            // PublishEventAsync returns after the first successful send, not a broadcast.
            lock (_sync) _events.Add(new GatewayFixtureEvent("exec.approval.requested", 1));
        }
        finally { ReleaseConnections(targets); }
    }

    /// <summary>Require Companion to be the sole recipient. All Inbox fixture scope sets authorize
    /// review, but Gateway 2026.12.21 does not send these events to exec-only clients.</summary>
    public async Task PublishInboxDashboardApprovalAsync(string prefix, CancellationToken cancellationToken = default)
    {
        var targets = AcquireConnections(onlyOpen: true);
        try
        {
            if (targets.Length != 1)
                throw new InvalidOperationException($"Expected one authenticated fixture connection, found {targets.Length}.");
            if (!targets[0].InteractiveApprovals)
                throw new InvalidOperationException($"No interactive operator advertising approvals for {prefix}.");
            var payload = _scenario.CreateInboxDashboardApproval(prefix);
            var name = $"{prefix}.approval.requested";
            await PublishEventAsync(targets, new { type = "event", @event = name, payload }, cancellationToken);
            lock (_sync) _events.Add(new GatewayFixtureEvent(name, 1));
        }
        finally { ReleaseConnections(targets); }
    }

    /// <summary>Invalidates synthetic scheduler reads through the real top-level cron event.</summary>
    public Task PublishCronChangedAsync()
    {
        if (!_scenario.ReadMethods.Contains("cron.list", StringComparer.Ordinal))
            throw new InvalidOperationException("The scenario has no scheduler inventory.");
        return BroadcastAsync("cron", new { action = "updated" });
    }

    /// <summary>Announces a plugin inventory change, which invalidates plugin themes, through the real event.</summary>
    public Task PublishPluginsChangedAsync()
    {
        if (_scenario.Themes is null)
            throw new InvalidOperationException("The scenario has no theme catalog.");
        return BroadcastAsync("plugins.changed", new { reason = "fixture" });
    }

    /// <summary>Announces a profile preference change, which invalidates imported themes, through the real event.</summary>
    public Task PublishUserPrefsChangedAsync()
    {
        if (_scenario.Themes is null)
            throw new InvalidOperationException("The scenario has no theme catalog.");
        return BroadcastAsync("users.prefs.changed", new { profileId = _scenario.AuthenticatedProfileId });
    }

    public Task PublishCronChangedAsync(string jobId, string sessionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);
        if (!_scenario.ReadMethods.Contains("cron.list", StringComparer.Ordinal))
            throw new InvalidOperationException("The scenario has no scheduler inventory.");
        return BroadcastAsync("cron", new { action = "updated", jobId, sessionKey });
    }

    public Task PublishCronChangedAsync(string jobId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        if (!_scenario.ReadMethods.Contains("cron.list", StringComparer.Ordinal))
            throw new InvalidOperationException("The scenario has no scheduler inventory.");
        return BroadcastAsync("cron", new { action = "updated", jobId });
    }

    public Task PublishCronInventoryChangedAsync()
    {
        if (!_scenario.ReadMethods.Contains("cron.list", StringComparer.Ordinal))
            throw new InvalidOperationException("The scenario has no scheduler inventory.");
        return BroadcastAsync("cron.inventory.changed", new { });
    }

    public Task PublishSessionProcessesChangedAsync(string sessionKey, string? agentId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);
        if (!_scenario.ReadMethods.Contains("sessions.processes.list", StringComparer.Ordinal))
            throw new InvalidOperationException("The scenario has no session process inventory.");
        return BroadcastAsync("sessions.processes.changed", new { sessionKey, agentId });
    }

    public Task NotifySessionChangedAsync(
        string? reason,
        string? sessionKey,
        string? agentId,
        CancellationToken cancellationToken = default) =>
        PublishEventAsync(new
        {
            type = "event",
            @event = "sessions.changed",
            payload = new { reason, sessionKey, agentId },
        }, cancellationToken);

    public async Task PublishAgentEventAsync(
        string sessionKey,
        object data,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionKey);
        ArgumentNullException.ThrowIfNull(data);
        var targets = AcquireConnections(onlyOpen: true);
        try
        {
            if (targets.Length == 0)
                throw new InvalidOperationException("No authenticated fixture connection is available.");

            var eventData = JsonSerializer.SerializeToElement(data);
            var approvalId = ReadString(eventData, "approvalId");
            if (ReadString(eventData, "phase") == "requested"
                && approvalId is { Length: <= 64 }
                && approvalId.StartsWith("fixture-", StringComparison.Ordinal))
            {
                lock (_sync)
                    _issuedApprovalIds.Add(approvalId);
            }

            var message = new
            {
                type = "event",
                @event = "agent",
                payload = new
                {
                    runId = "",
                    seq = 0,
                    stream = "approval",
                    ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    sessionKey,
                    data = eventData,
                },
            };
            await PublishEventAsync(targets, message, cancellationToken);
        }
        finally
        {
            ReleaseConnections(targets);
        }
    }

    /// <summary>Definite synthetic resolution for task-card/question-row layout proof.</summary>
    public Task PublishTaskProofQuestionResolvedAsync(string id)
    {
        if (_scenario.TaskSuggestions is null) throw new InvalidOperationException("Task layout fixture required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return BroadcastAsync("question.resolved", new { id, status = "answered" });
    }

    public Task NotifySessionsChangedAsync(CancellationToken cancellationToken = default) =>
        PublishEventAsync(new { type = "event", @event = "sessions.changed", payload = new { } }, cancellationToken);

    public Task NotifyConfigurationChangedAsync(CancellationToken cancellationToken = default) =>
        PublishEventAsync(new { type = "event", @event = "config.changed", payload = new { } }, cancellationToken);

    public Task NotifyChatMetadataChangedAsync(CancellationToken cancellationToken = default) =>
        PublishEventAsync(new { type = "event", @event = "chat.metadata.changed",
            payload = new { modelCatalogChanged = false, authChanged = false } }, cancellationToken);

    public Task NotifyProgressCardChangedAsync(string sessionKey, int revision, CancellationToken cancellationToken = default)
    {
        var boards = _scenario.Boards
            ?? throw new InvalidOperationException("The fixture server has no dashboard scenario.");
        boards.SetProgressCard(sessionKey, revision, $"Fixture progress revision {revision}.");
        return PublishEventAsync(new
        {
            type = "event",
            @event = "progressCard.changed",
            payload = new { sessionKey, revision },
        }, cancellationToken);
    }

    public async Task CompleteProgressRefreshAsync(
        string sessionKey,
        CancellationToken cancellationToken = default)
    {
        var boards = _scenario.Boards
            ?? throw new InvalidOperationException("The fixture server has no dashboard scenario.");
        var completed = boards.CompleteProgressRefresh(sessionKey);
        await PublishEventAsync(new
        {
            type = "event",
            @event = "progressCard.changed",
            payload = new { sessionKey = completed.SessionKey, revision = completed.Revision },
        }, cancellationToken);
    }

    private async Task PublishEventAsync(object message, CancellationToken cancellationToken)
    {
        var targets = AcquireConnections(onlyOpen: true);
        try
        {
            if (targets.Length == 0)
                throw new InvalidOperationException("No authenticated fixture connection is available.");
            await PublishEventAsync(targets, message, cancellationToken);
        }
        finally { ReleaseConnections(targets); }
    }

    private static async Task PublishEventAsync(
        ActiveConnection[] targets, object message, CancellationToken cancellationToken)
    {
        foreach (var target in targets)
        {
            try
            {
                using var send = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    target.CancellationToken);
                await SendAsync(target.Socket, target.SendLock, message, send.Token);
                return;
            }
            catch (OperationCanceledException) when (target.CancellationToken.IsCancellationRequested) { }
            catch (ObjectDisposedException) { }
            catch (WebSocketException) { }
        }

        throw new InvalidOperationException("Authenticated fixture connections closed before the event was sent.");
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                var tcp = await _listener.AcceptTcpClientAsync(_lifetime.Token);
                if (Volatile.Read(ref _refuseConnections))
                {
                    tcp.Dispose();
                    continue;
                }
                var id = Interlocked.Increment(ref _connectionCount);
                lock (_sync)
                    _connections.Add(ServeConnectionAsync(tcp, id));
                _accepted.TrySetResult();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (SocketException) when (_lifetime.IsCancellationRequested) { }
        finally
        {
            _listener.Stop();
            _accepted.TrySetCanceled(_lifetime.Token);
            _handshake.TrySetCanceled(_lifetime.Token);
        }
    }

    private async Task SandboxLoopAsync(TcpListener listener)
    {
        try
        {
            while (true)
            {
                var tcp = await listener.AcceptTcpClientAsync(_lifetime.Token);
                _ = ServeSandboxAsync(tcp);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (SocketException) when (_lifetime.IsCancellationRequested) { }
        finally { listener.Stop(); }
    }

    private async Task ServeSandboxAsync(TcpClient tcp)
    {
        using (tcp)
        {
            try
            {
                var stream = tcp.GetStream();
                var path = RequestPath(await ReadRequestHeadAsync(stream, _lifetime.Token));
                if (path?.Split('?', 2)[0] == FixtureBoards.SandboxPath)
                {
                    if (_scenario.Boards!.BeforeSandboxResponse is { } beforeResponse)
                        await beforeResponse(_lifetime.Token);
                    await WriteHttpAsync(stream, 200, "text/html; charset=utf-8", FixtureBoards.SandboxDocument(),
                        FixtureBoards.SandboxContentSecurityPolicy(), _lifetime.Token);
                }
                else
                    await WriteHttpAsync(stream, 404, "text/plain", "Not Found", null, _lifetime.Token);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or SocketException) { }
        }
    }

    private async Task ServeConnectionAsync(TcpClient tcp, int connectionId)
    {
        using (tcp)
        using (var connection = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
        using (var sendLock = new SemaphoreSlim(1, 1))
        {
            Interlocked.Increment(ref _activeConnectionCount);
            var pending = new List<Task>();
            WebSocket? socket = null;
            ActiveConnection? activeConnection = null;
            try
            {
                var stream = tcp.GetStream();
                var head = await ReadRequestHeadAsync(stream, connection.Token);
                if (_scenario.Boards is { } boards && RequestPath(head) is { } path &&
                    path.StartsWith(FixtureBoards.BoardPathPrefix, StringComparison.Ordinal))
                {
                    // Ticketed widget documents share the Gateway origin, like the real board HTTP route.
                    var (status, body) = boards.ServeWidget(path);
                    await WriteHttpAsync(stream, status, "text/html; charset=utf-8", body, null, connection.Token);
                    return;
                }
                if (await TryServeAvatarAsync(stream, head, connection.Token))
                    return;
                if (await TryRefuseControlUiAsync(stream, head, connection.Token))
                    return;
                socket = await UpgradeAsync(stream, head, connection.Token);
                var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
                await SendAsync(socket, sendLock, new
                {
                    type = "event", @event = "connect.challenge",
                    payload = new { nonce, ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }
                }, connection.Token);
                var authenticated = false;
                while (!connection.IsCancellationRequested)
                {
                    var json = await ReceiveAsync(socket, connection.Token);
                    if (json is null)
                    {
                        await sendLock.WaitAsync(connection.Token);
                        try
                        {
                            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Fixture connection closed.", connection.Token);
                        }
                        finally { sendLock.Release(); }
                        break;
                    }

                    JsonElement root;
                    try
                    {
                        using var document = JsonDocument.Parse(json);
                        root = document.RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        var malformed = Record("<malformed>", null);
                        await SendErrorAsync(socket, sendLock, null, "INVALID_REQUEST", "Expected a Gateway JSON request.", connection.Token);
                        Complete(malformed, "error:INVALID_REQUEST", unexpected: true);
                        continue;
                    }

                    var id = ReadString(root, "id");
                    var method = ReadString(root, "method");
                    if (ReadString(root, "type") != "req" || string.IsNullOrWhiteSpace(id) || !ValidMethod(method))
                    {
                        var malformed = Record("<malformed>", null);
                        await SendErrorAsync(socket, sendLock, id, "INVALID_REQUEST", "Expected a request type, string id and method.", connection.Token);
                        Complete(malformed, "error:INVALID_REQUEST", unexpected: true);
                        continue;
                    }

                    var parameters = root.TryGetProperty("params", out var p) ? p : EmptyParameters;
                    var key = ReadString(parameters, "sessionKey") ?? ReadString(parameters, "key")
                        ?? ReadString(parameters, "parentSessionKey");
                    var childList = IsChildSessionList(method!, parameters);
                    var requestIndex = Record(
                        method!,
                        (_scenario.ContainsSession(key ?? "") || Interactive?.ContainsSession(key ?? "") == true) ? key : key is null ? null : "<unknown>",
                        SafeApprovalDecision(method!, parameters),
                        SafeApprovalId(method!, parameters),
                        method == "connect" && HasCapability(parameters, "exec-approvals"),
                        method == "models.list" && ReadString(parameters, "view") is "default" or "configured" or "all"
                            ? ReadString(parameters, "view") : null,
                        method == "models.list" && parameters.ValueKind == JsonValueKind.Object
                            && parameters.TryGetProperty("includeDetails", out var details)
                            && details.ValueKind is JsonValueKind.True or JsonValueKind.False
                                ? details.GetBoolean() : null,
                        // Agent scope is a synthetic fixture identifier, recorded to prove request scoping.
                        method!.StartsWith("cron.", StringComparison.Ordinal) ? ReadString(parameters, "agentId") : null,
                        method == "cron.list" && IsUnscopedCronCatalog(parameters),
                        childList);
                    if (!authenticated || method == "connect")
                    {
                        try
                        {
                            if (authenticated)
                                throw new FixtureRequestException("INVALID_REQUEST", "Operator is already connected.");
                            if (method != "connect")
                                throw new FixtureRequestException("AUTH_REQUIRED", "Operator connect is required before reading fixture data.");
                            Task? handshakeGate;
                            lock (_sync) handshakeGate = _connectionHandshakeGate?.Task;
                            if (handshakeGate is not null) await handshakeGate.WaitAsync(connection.Token);
                            if (StartupRejectionsRemaining > 0)
                            {
                                StartupRejectionsRemaining--;
                                await SendAsync(socket, sendLock, new
                                {
                                    type = "res", id, ok = false,
                                    error = new
                                    {
                                        code = "UNAVAILABLE", message = "Gateway starting", retryable = true,
                                        retryAfterMs = StartupRetryAfterMs, details = new { reason = "startup-sidecars" }
                                    }
                                }, connection.Token);
                                Complete(requestIndex, "error:UNAVAILABLE");
                                StartupRejected?.Invoke();
                                if (CloseAfterStartupRejection)
                                {
                                    await socket.CloseOutputAsync((WebSocketCloseStatus)1013, "gateway starting", connection.Token);
                                    return;
                                }
                                continue;
                            }
                            var role = Authenticate(parameters, nonce);
                            await SendAsync(socket, sendLock, new
                            {
                                type = "res", id, ok = true,
                                payload = _scenario.CreateHello($"fixture-connection-{connectionId}", role)
                            }, connection.Token);
                            authenticated = true;
                            lock (_sync)
                                _authenticatedConnections[connectionId] =
                                    activeConnection = new ActiveConnection(socket, sendLock, connection.Token,
                                        HasCapability(parameters, ChatOnlyAssistantTextCapability),
                                        role == "operator" && parameters.TryGetProperty("client", out var client) &&
                                        ReadString(client, "id") == "gateway-client" && ReadString(client, "mode") == "ui" &&
                                        HasCapability(parameters, "approvals"));
                            Complete(requestIndex, "ok");
                            _handshake.TrySetResult();
                        }
                        catch (FixtureRequestException ex)
                        {
                            await SendErrorAsync(socket, sendLock, id, ex.Code, ex.Message, connection.Token, ex.DetailCode);
                            Complete(requestIndex, $"error:{ex.Code}");
                        }
                        continue;
                    }

                    Task? gate;
                    Task<bool>? abortOutcome;
                    TaskCompletionSource<JsonElement>? intercepted = null;
                    lock (_sync)
                    {
                        gate = method is "sessions.patch" or "sessions.delete" or "sessions.create"
                            ? _sessionMutationGate?.Task
                            : method == "agents.list" ? _agentsListGate?.Task
                            : method == "chat.send"
                                ? _chatSendGate?.Task
                            : method == "sessions.list" && !childList ? _nextSessionListGate?.Task
                            : method == "chat.history" && key is not null && _historyGates.TryGetValue(key, out var held)
                                ? held.Task : null;
                        abortOutcome = method == "chat.abort" ? _chatAbortGate?.Task : null;
                        if (method == "sessions.list" && !childList) _nextSessionListGate = null;
                        if (_responseGates.TryGetValue(method!, out var responseGate))
                        {
                            if (gate is not null)
                                throw GateConflict(requestIndex, $"A response gate already applies to {method}.");
                            gate = responseGate.Task;
                        }
                        // An interception never replies, so it would silently skip a held response.
                        // Taking it under this lock keeps a concurrent registration from bypassing the check.
                        if (_interceptedRequests.ContainsKey(method!))
                        {
                            if (gate is not null || abortOutcome is not null)
                                throw GateConflict(requestIndex, $"Intercepting {method} would bypass its response gate.");
                            if (parameters.ValueKind == JsonValueKind.Object)
                                _interceptedRequests.Remove(method!, out intercepted);
                        }
                    }
                    pending.RemoveAll(task => task.IsCompletedSuccessfully);
                    pending.Add(RespondAsync(socket, sendLock, id!, method!, parameters, requestIndex, connectionId,
                        gate, abortOutcome, intercepted, connection.Token));
                }
            }
            catch (OperationCanceledException) when (connection.IsCancellationRequested ||
                socket?.State is WebSocketState.Aborted or WebSocketState.Closed) { }
            catch (WebSocketException) when (activeConnection is null ||
                socket?.State is WebSocketState.Aborted or WebSocketState.Closed) { }
            catch (IOException) when (connection.IsCancellationRequested) { }
            catch (InvalidDataException) when (socket is null)
            {
                Complete(Record("<upgrade>", null), "error:INVALID_UPGRADE", unexpected: true);
            }
            catch (IOException) when (socket is null)
            {
                Complete(Record("<upgrade>", null), "error:UPGRADE_DISCONNECTED", unexpected: true);
            }
            finally
            {
                await connection.CancelAsync();
                socket?.Abort();
                Task borrowers = Task.CompletedTask;
                lock (_sync)
                {
                    _authenticatedConnections.Remove(connectionId);
                    if (activeConnection is not null)
                    {
                        activeConnection.Retired = true;
                        if (activeConnection.Borrowers == 0) activeConnection.Drained.TrySetResult();
                        borrowers = activeConnection.Drained.Task;
                    }
                }
                try { await Task.WhenAll(pending); }
                finally
                {
                    // Snapshots may still own a queued send or restart close after removal.
                    // Keep their semaphore alive until those admitted operations release it.
                    try { await borrowers; }
                    finally
                    {
                        socket?.Dispose();
                        lock (_sync) _subscriptions.Remove(connectionId);
                        Interlocked.Decrement(ref _activeConnectionCount);
                    }
                }
            }
        }
    }

    private async Task RespondAsync(
        WebSocket socket, SemaphoreSlim sendLock, string id, string method, JsonElement parameters,
        int requestIndex, int connectionId, Task? gate, Task<bool>? abortOutcome,
        TaskCompletionSource<JsonElement>? intercepted, CancellationToken cancellationToken)
    {
        try
        {
            object payload;
            try
            {
                if (parameters.ValueKind != JsonValueKind.Object)
                    throw new FixtureRequestException("INVALID_PARAMS", "params must be an object.");
                if (intercepted is not null)
                {
                    Complete(requestIndex, "intercepted");
                    intercepted.TrySetResult(parameters.Clone());
                    return;
                }
                if (method == "exec.approval.resolve" && Interactive is null)
                {
                    var approvalId = ReadString(parameters, "id");
                    lock (_sync)
                    {
                        if (approvalId is null || !_issuedApprovalIds.Contains(approvalId))
                            throw new FixtureRequestException(
                                "INVALID_PARAMS",
                                "Approval ID was not issued by the fixture.");
                    }
                }
                Func<JsonElement, object>? readResponse;
                lock (_sync)
                {
                    if (method == "sessions.list" && !id.StartsWith("search:", StringComparison.Ordinal))
                        readResponse = _sessionListRead;
                    else
                        _readResponses.TryGetValue(method, out readResponse);
                }
                JsonElement? agentsRoster;
                bool agentsListUnsupported;
                bool systemsInventoryUnavailable;
                lock (_sync)
                {
                    agentsRoster = method == "agents.list" ? _agentsRoster : null;
                    agentsListUnsupported = method == "agents.list" && _agentsListUnsupported;
                    systemsInventoryUnavailable = method == "environments.list" && _systemsInventoryUnavailable;
                }
                if (agentsListUnsupported)
                    throw new FixtureRequestException("INVALID_REQUEST", "unknown method: agents.list");
                if (systemsInventoryUnavailable)
                    throw new FixtureRequestException("UNAVAILABLE", "Fixture Systems inventory is temporarily unavailable.");
                payload = readResponse is not null ? readResponse(parameters)
                    : agentsRoster is { } roster ? roster
                    : Interactive is not null && InteractiveGatewayRuntime.Methods.Contains(method, StringComparer.Ordinal)
                    ? await Interactive.RespondAsync(method, parameters, cancellationToken)
                    : _scenario.Respond(method, parameters,
                        Interactive is null ? null : Interactive.ContainsSession);
                if (method == "exec.approval.resolve" && Interactive is null)
                {
                    var approvalId = ReadString(parameters, "id");
                    lock (_sync)
                    {
                        if (approvalId is null || !_issuedApprovalIds.Remove(approvalId))
                            throw new FixtureRequestException(
                                "INVALID_PARAMS",
                                "Approval ID was already consumed by the fixture.");
                    }
                }
            }
            catch (FixtureRequestException ex)
            {
                if (gate is not null)
                    await gate.WaitAsync(cancellationToken);
                Complete(requestIndex, $"error:{ex.Code}", ex.Unexpected);
                await SendErrorAsync(socket, sendLock, id, ex.Code, ex.Message, cancellationToken, ex.DetailCode);
                return;
            }
            catch (InvalidOperationException) when (Interactive is not null
                && InteractiveGatewayRuntime.Methods.Contains(method, StringComparer.Ordinal)
                && !cancellationToken.IsCancellationRequested)
            {
                Complete(requestIndex, "error:INTERNAL", unexpected: true);
                await SendErrorAsync(socket, sendLock, id, "INTERNAL", "Interactive fixture failed. Check fixture playback diagnostics.", cancellationToken);
                return;
            }
            if (method == "sessions.subscribe")
                lock (_sync) _subscriptions.Add(connectionId);
            if (method == "sessions.list" && gate is not null && !IsChildSessionList(method, parameters))
                lock (_sync) _sessionListCaptured?.TrySetResult();
            if (gate is not null)
                await gate.WaitAsync(cancellationToken);
            if (abortOutcome is not null && await abortOutcome.WaitAsync(cancellationToken))
            {
                await SendErrorAsync(socket, sendLock, id, "FIXTURE_ABORT_FAILED",
                    "Fixture abort rejected.", cancellationToken);
                Complete(requestIndex, "error:FIXTURE_ABORT_FAILED");
                return;
            }
            var reply = payload as FixtureReply;
            try
            {
                await SendAsync(socket, sendLock, new { type = "res", id, ok = true, payload = reply?.Payload ?? payload }, cancellationToken);
                if (reply is not null)
                    foreach (var frame in reply.Events)
                        await SendAsync(socket, sendLock, frame, cancellationToken);
                Complete(requestIndex, "ok");
            }
            finally
            {
                if (Interactive is not null) await Interactive.AcknowledgeAsync(method, payload);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Complete(requestIndex, "cancelled");
        }
        catch (WebSocketException) when (cancellationToken.IsCancellationRequested || socket.State != WebSocketState.Open)
        {
            Complete(requestIndex, "disconnected");
        }
    }

    private string Authenticate(JsonElement p, string nonce)
    {
        if (p.ValueKind != JsonValueKind.Object)
            throw new FixtureRequestException("INVALID_PARAMS", "connect params must be an object.");
        p.TryGetProperty("auth", out var auth);
        var presentedDeviceToken = auth.ValueKind == JsonValueKind.Object ? ReadString(auth, "deviceToken") : null;
        if (!string.IsNullOrEmpty(presentedDeviceToken))
        {
            // A paired caller sends its device token alone, so it is the sole credential to judge.
            if (AcceptedDeviceToken is null || !CryptographicOperations.FixedTimeEquals(
                    SHA256.HashData(Encoding.UTF8.GetBytes(AcceptedDeviceToken)),
                    SHA256.HashData(Encoding.UTF8.GetBytes(presentedDeviceToken))))
            {
                Interlocked.Increment(ref _deviceTokenRejections);
                DeviceTokenRejected?.Invoke();
                throw new FixtureRequestException("AUTH_DEVICE_TOKEN_MISMATCH", "Unauthorized: device token mismatch.");
            }
        }
        else
        {
            Interlocked.Increment(ref _sharedCredentialConnects);
            if (auth.ValueKind != JsonValueKind.Object || ReadString(auth, "token") is not { } token
                || !CryptographicOperations.FixedTimeEquals(_tokenHash, SHA256.HashData(Encoding.UTF8.GetBytes(token))))
                throw new FixtureRequestException("AUTH_TOKEN_MISMATCH", "Unauthorized: fixture token mismatch.");
        }
        var role = ReadString(p, "role");
        if (role is not ("operator" or "node"))
            throw new FixtureRequestException("INVALID_PARAMS", "Fixture Gateway supports only the operator and node roles.");
        if (!p.TryGetProperty("minProtocol", out var min) || min.ValueKind != JsonValueKind.Number || !min.TryGetInt32(out var minimum)
            || !p.TryGetProperty("maxProtocol", out var max) || max.ValueKind != JsonValueKind.Number || !max.TryGetInt32(out var maximum)
            || minimum > _scenario.ProtocolVersion || maximum < _scenario.ProtocolVersion || minimum > maximum)
            throw new FixtureRequestException("PROTOCOL_MISMATCH", "Fixture Gateway protocol range mismatch.");
        if (!p.TryGetProperty("client", out var client) || string.IsNullOrWhiteSpace(ReadString(client, "id"))
            || !p.TryGetProperty("device", out var device) || ReadString(device, "nonce") != nonce
            || string.IsNullOrWhiteSpace(ReadString(device, "id"))
            || string.IsNullOrWhiteSpace(ReadString(device, "publicKey"))
            || string.IsNullOrWhiteSpace(ReadString(device, "signature")))
            throw new FixtureRequestException("INVALID_PARAMS", "Expected a signed operator envelope for this challenge.");
        return role;
    }

    // Only the shared paged-catalog wire shape. Missing agentId alone is NOT enough:
    // typed page/global-overview queries retain their filters/sort and remain independently scoped.
    // Record one safe boolean, never arbitrary parameters or a claimed caller identity.
    private static bool IsUnscopedCronCatalog(JsonElement parameters) =>
        parameters.ValueKind == JsonValueKind.Object
        && parameters.EnumerateObject().Count() == 3
        && parameters.TryGetProperty("includeDisabled", out var disabled) && disabled.ValueKind == JsonValueKind.True
        && parameters.TryGetProperty("offset", out var offset) && offset.ValueKind == JsonValueKind.Number && offset.TryGetInt32(out var start) && start >= 0
        && parameters.TryGetProperty("limit", out var limit) && limit.ValueKind == JsonValueKind.Number && limit.TryGetInt32(out var count) && count > 0 && count <= 200;

    private int Record(
        string method,
        string? key,
        string? decision = null,
        string? approvalId = null,
        bool advertisesExecApprovals = false,
        string? modelCatalogView = null,
        bool? includeModelDetails = null,
        string? agentId = null,
        bool isUnscopedCronCatalogRead = false,
        bool isChildSessionList = false)
    {
        lock (_sync)
        {
            var index = _requests.Count;
            _requests.Add(new GatewayFixtureRequest(method, key, "pending", decision, approvalId,
                advertisesExecApprovals, modelCatalogView, includeModelDetails, agentId, isUnscopedCronCatalogRead,
                isChildSessionList));
            SignalRequestChanged();
            return index;
        }
    }

    // A conflicting gate setup faults the connection. Record the request so it is not left pending.
    private InvalidOperationException GateConflict(int requestIndex, string message)
    {
        Complete(requestIndex, "error:GATE_CONFLICT", unexpected: true);
        return new InvalidOperationException(message);
    }

    private void Complete(int index, string outcome, bool unexpected = false)
    {
        lock (_sync)
        {
            _requests[index] = _requests[index] with { Outcome = outcome };
            if (unexpected)
                _unexpectedIndices.Add(index);
            SignalRequestChanged();
        }
    }

    private void SignalRequestChanged()
    {
        var previous = _requestChanged;
        _requestChanged = NewSignal();
        previous.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static string? SafeApprovalDecision(string method, JsonElement parameters)
    {
        if (method != "exec.approval.resolve")
            return null;
        var decision = ReadString(parameters, "decision");
        return decision is "allow-once" or "allow-always" or "deny"
            ? decision
            : "<unknown>";
    }

    private static string? SafeApprovalId(string method, JsonElement parameters)
    {
        if (method != "exec.approval.resolve")
            return null;
        var approvalId = ReadString(parameters, "id");
        return approvalId is { Length: <= 64 } && approvalId.StartsWith("fixture-", StringComparison.Ordinal)
            ? approvalId
            : "<unknown>";
    }

    private static bool IsChildSessionList(string method, JsonElement parameters) =>
        method == "sessions.list" && !string.IsNullOrWhiteSpace(ReadString(parameters, "spawnedBy"));
    private static string? ReadString(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
    private static bool ValidMethod(string? method) => method is { Length: > 0 and <= 96 }
        && method.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static Task SendErrorAsync(
        WebSocket socket, SemaphoreSlim sendLock, string? id, string code, string message, CancellationToken ct, string? detailCode = null) =>
        SendAsync(socket, sendLock, new
        {
            type = "res", id, ok = false,
            error = new { code, message, details = new { code = detailCode ?? code } }
        }, ct);

    private static async Task SendAsync(WebSocket socket, SemaphoreSlim sendLock, object value, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        await sendLock.WaitAsync(ct);
        try { await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, ct); }
        finally { sendLock.Release(); }
    }

    private static async Task<string?> ReceiveAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            if (result.MessageType != WebSocketMessageType.Text || message.Length + result.Count > 1_048_576)
                throw new InvalidDataException("Fixture expects text requests up to 1 MiB.");
            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(message.GetBuffer(), 0, checked((int)message.Length));
        }
    }

    /// <summary>
    /// Reads one HTTP request head, exactly through CRLFCRLF so a coalesced first WebSocket frame is not consumed.
    /// Same bounded leaf as Shared.Tests LoopbackWebSocketServer.
    /// </summary>
    private static async Task<string[]> ReadRequestHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        var headers = new List<byte>();
        var next = new byte[1];
        while (headers.Count < MaximumRequestHeadBytes)
        {
            if (await stream.ReadAsync(next.AsMemory(), ct) == 0)
                throw new EndOfStreamException("Connection ended during the fixture HTTP request head.");
            headers.Add(next[0]);
            if (headers.Count >= 4 && headers[^4] == '\r' && headers[^3] == '\n'
                && headers[^2] == '\r' && headers[^1] == '\n')
                break;
        }
        if (headers.Count == MaximumRequestHeadBytes)
            throw new InvalidDataException("Fixture HTTP request head exceeded 16 KiB.");
        return Encoding.ASCII.GetString(headers.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
    }

    private static string? RequestPath(string[] lines)
    {
        var parts = lines.Length == 0 ? [] : lines[0].Split(' ');
        return parts.Length == 3 && parts[0] == "GET" && parts[2] == "HTTP/1.1" ? parts[1] : null;
    }

    private static async Task WriteHttpAsync(
        NetworkStream stream, int status, string contentType, string body, string? csp, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var reason = status switch { 200 => "OK", 401 => "Unauthorized", 404 => "Not Found", _ => "Error" };
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {bytes.Length}\r\n" +
            "Cache-Control: no-store\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n" +
            (csp is null ? "" : $"Content-Security-Policy: {csp}\r\n") + "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>
    /// Answers the Companion's Control UI reads (index.html as text/html, linked or theme stylesheets as text/css)
    /// with 404, like a Gateway whose Control UI is disabled. Anything else, including a bare <c>GET /</c>, is left
    /// for the upgrade check, which rejects and records it.
    /// </summary>
    private async Task<bool> TryRefuseControlUiAsync(NetworkStream stream, string[] head, CancellationToken ct)
    {
        if (RequestPath(head) is not { } target ||
            head.Any(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)))
            return false;
        var accept = head.FirstOrDefault(line => line.StartsWith("Accept:", StringComparison.OrdinalIgnoreCase))
            ?.Split(':', 2)[1].Trim();
        var path = target.Split('?', 2)[0];
        var isControlUiRead = accept == "text/html" ? path == "/"
            : accept == "text/css" && (path.StartsWith("/assets/", StringComparison.Ordinal) ||
                path.StartsWith("/themes/", StringComparison.Ordinal)) && path.EndsWith(".css", StringComparison.Ordinal);
        if (!isControlUiRead)
            return false;
        var index = Record(ControlUiRequestMethod, null);
        var recorded = "not-served";
        try
        {
            await WriteHttpAsync(stream, 404, "text/plain", "Not Found", null, ct);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            recorded = "disconnected";
        }
        finally
        {
            Complete(index, recorded);
        }
        return true;
    }

    /// <summary>
    /// Serves the one plain-HTTP route the Companion window needs besides the WebSocket: the authenticated
    /// scenario profile photo. Any other HTTP request is left for the upgrade check, which rejects and records it.
    /// </summary>
    private async Task<bool> TryServeAvatarAsync(NetworkStream stream, string[] head, CancellationToken ct)
    {
        if (!TryReadAvatarProfileId(head, out var profileId))
            return false;

        // Credentials are judged before the profile, so an unauthenticated caller learns nothing about which ids exist.
        var (outcome, response) =
            !HasAcceptedBearer(head) ? ("error:UNAUTHORIZED", AvatarResponse("401 Unauthorized", null))
            : profileId != _scenario.AuthenticatedProfileId ? ("error:NOT_FOUND", AvatarResponse("404 Not Found", null))
            : ("ok", AvatarResponse("200 OK", OwnerAvatarPng));
        var index = Record(AvatarRequestMethod, null);
        var recorded = "cancelled";
        try
        {
            await stream.WriteAsync(response, ct);
            recorded = outcome;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // A caller that abandons a superseded fetch is not fixture drift and must not read as a rejected upgrade.
            recorded = "disconnected";
        }
        finally
        {
            Complete(index, recorded, unexpected: recorded.StartsWith("error:", StringComparison.Ordinal));
        }
        return true;
    }

    private static bool TryReadAvatarProfileId(string[] head, out string profileId)
    {
        profileId = "";
        if (head.FirstOrDefault()?.Split(' ') is not ["GET", var target, "HTTP/1.1"])
            return false;
        // The query carries an opaque revision. It never selects the response and is never recorded.
        var path = target.Split('?', 2)[0];
        var idLength = path.Length - AvatarRoutePrefix.Length - AvatarRouteSuffix.Length;
        if (idLength <= 0 || !path.StartsWith(AvatarRoutePrefix, StringComparison.Ordinal)
            || !path.EndsWith(AvatarRouteSuffix, StringComparison.Ordinal))
            return false;
        var escapedId = path.Substring(AvatarRoutePrefix.Length, idLength);
        if (escapedId.Contains('/'))
            return false;
        profileId = Uri.UnescapeDataString(escapedId);
        return true;
    }

    private bool HasAcceptedBearer(string[] head)
    {
        const string scheme = "Bearer ";
        var header = head.FirstOrDefault(line => line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
            ?.Split(':', 2)[1].Trim();
        if (header is null || !header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            return false;
        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(header[scheme.Length..].Trim()));
        // One bearer is either the shared token or, once a device is paired, the accepted device token.
        return CryptographicOperations.FixedTimeEquals(_tokenHash, presented)
            || AcceptedDeviceToken is { } deviceToken && CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(deviceToken)), presented);
    }

    private static byte[] AvatarResponse(string status, byte[]? image)
    {
        var body = image ?? [];
        var contentType = image is null ? "" : "Content-Type: image/png\r\n";
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\n{contentType}Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        return [.. head, .. body];
    }

    private static async Task<WebSocket> UpgradeAsync(NetworkStream stream, string[] lines, CancellationToken ct)
    {
        var key = lines.FirstOrDefault(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))?.Split(':', 2)[1].Trim();
        if (lines.Length == 0 || !lines[0].StartsWith("GET / HTTP/1.1", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(key))
            throw new InvalidDataException("Expected a loopback WebSocket upgrade.");
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        var response = $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct);
        return WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(30));
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync)
            return new ValueTask(_disposal ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        await _lifetime.CancelAsync();
        lock (_sync)
        {
            foreach (var gate in _historyGates.Values)
                gate.TrySetCanceled(_lifetime.Token);
            _historyGates.Clear();
            foreach (var intercepted in _interceptedRequests.Values)
                intercepted.TrySetCanceled(_lifetime.Token);
            _interceptedRequests.Clear();
            _sessionMutationGate?.TrySetCanceled();
            _sessionMutationGate = null;
            _chatSendGate?.TrySetCanceled();
            _chatSendGate = null;
            _connectionHandshakeGate?.TrySetCanceled();
            _connectionHandshakeGate = null;
            _chatAbortGate?.TrySetCanceled();
            _chatAbortGate = null;
        }
        await _acceptLoop;
        await _sandboxLoop;
        Task[] connections;
        lock (_sync) connections = _connections.ToArray();
        try { await Task.WhenAll(connections); }
        finally
        {
            try { if (Interactive is not null) await Interactive.DisposeAsync(); }
            finally { _lifetime.Dispose(); }
        }
    }
}
