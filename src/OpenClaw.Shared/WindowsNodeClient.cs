using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using OpenClaw.Shared.FileTransfer;
using OpenClaw.Shared.Telemetry;

namespace OpenClaw.Shared;

/// <summary>
/// Windows Node client - extends gateway connection to act as a node
/// Supports both operator (existing) and node (new) roles
/// </summary>
public class WindowsNodeClient : WebSocketClientBase
{
    private readonly DeviceIdentity _deviceIdentity;
    private IConnectEnvelopeSigner _connectEnvelopeSigner;
    
    // Node capabilities registry
    private readonly List<INodeCapability> _capabilities = new();
    private FrozenDictionary<string, CommandDispatchEntry> _commandMap =
        FrozenDictionary<string, CommandDispatchEntry>.Empty;
    private readonly NodeRegistration _registration;
    // Connection state
    private bool _isConnected;
    private string? _pendingConnectRequestId;
    private string? _nodeId;
    private string? _pendingNonce;  // Store nonce from challenge for signing
    private bool _isPendingApproval;  // True when connected but awaiting pairing approval
    private bool _isPaired;
    // Bridges the gap between an approval event and the next hello-ok when the gateway omits auth.deviceToken.
    private bool _pairingApprovedAwaitingReconnect;
    // Persists across disconnect/error so ShouldAutoReconnect can block reconnect
    // even after OnDisconnected clears _isPendingApproval.
    private volatile bool _pairingBlocked;
    private volatile bool _rateLimited;
    private volatile bool _protocolMismatch;
    private bool _useV2Signature; // true after v3 signature rejected by gateway
    public bool UseV2Signature { get => _useV2Signature; set => _useV2Signature = value; }
    private readonly HandshakeChallengeGate _handshakeChallengeGate = new();
    internal IConnectEnvelopeSigner ConnectEnvelopeSigner
    {
        get => _connectEnvelopeSigner;
        set => _connectEnvelopeSigner = value;
    }
    // Bug 3: source-side idempotency for PairingStatusChanged. HandleHelloOk runs on every
    // WS reconnect and re-fires PairingStatus.Paired even when nothing changed, causing a
    // toast storm in the tray UI. Track the last emitted status and only fire on transitions.
    private PairingStatus? _lastEmittedPairingStatus;
    private readonly string _gatewayToken;
    private readonly string? _bootstrapToken;
    
    // Cached serialization/validation — reused on every message instead of allocating per-call
    private static readonly JsonSerializerOptions s_ignoreNullOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly Regex s_commandValidator = new(@"^[a-zA-Z0-9._-]+$", RegexOptions.Compiled);
    private static readonly Regex s_pairingRequestIdValidator = new(@"^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$", RegexOptions.Compiled);

    // Bounded concurrency for capability invocations: prevents a slow capability (e.g. a
    // 5-minute screen.record) from blocking health pings on the same WS receive loop.
    // Invocations are fire-and-forget off the receive loop; this semaphore caps concurrency
    // at 8. When full, the gateway receives an immediate "node busy, retry" error response.
    private readonly SemaphoreSlim _invokeSemaphore = new(8, 8);
    private readonly InvocationCancellationRegistry _activeInvocations = new();
    private readonly PendingRequestRegistry _progressRequests = new();
    private readonly ConcurrentDictionary<string, GatewayFileInvocation> _fileInvocations = new();
    private static readonly TimeSpan ProgressAckTimeout = TimeSpan.FromSeconds(5);
    internal const string McpTimeoutMessage = "MCP timed out. Check whether the tool ran before retrying.";

    // Events
    public event EventHandler<NodeInvokeRequest>? InvokeReceived;
    public event EventHandler<NodeInvokeCompletedEventArgs>? InvokeCompleted;
    public event EventHandler<NodeToolTelemetryCompletion>? ToolTelemetryCompleted;
    public event EventHandler<PairingStatusEventArgs>? PairingStatusChanged;
    public event EventHandler<JsonElement>? HealthReceived;
    public event EventHandler<GatewaySelfInfo>? GatewaySelfUpdated;
    /// <summary>Raised when a device token is received from the gateway during hello-ok handshake.</summary>
    public event EventHandler<DeviceTokenReceivedEventArgs>? DeviceTokenReceived;
    /// <summary>Raised when the hello-ok handshake completes successfully.</summary>
    public event EventHandler? HandshakeSucceeded;
    /// <summary>Raised after the WebSocket transport connects, before the gateway challenge arrives.</summary>
    public event EventHandler? TransportConnected;
    /// <summary>Raised with a finite classification before a terminal handshake error is published.</summary>
    public event EventHandler<GatewayErrorKind>? ConnectionFailure;
    /// <summary>
    /// Optional fail-closed authorization invoked after connect.challenge and immediately before
    /// the credential-bearing node connect frame.
    /// </summary>
    public Func<CancellationToken, Task<ReconnectAuthorizationResult>>?
        HandshakeAuthorizationAsync { get; set; }
    /// <summary>Raised with sanitized wire-protocol compatibility details for the current handshake.</summary>
    public event EventHandler<GatewayProtocolCompatibility>? ProtocolCompatibilityChanged;

    protected override void OnReconnectAuthorizationDenied(
        ReconnectAuthorizationResult authorization)
    {
        ConnectionFailure?.Invoke(this, authorization.FailureKind);
    }
    
    public new bool IsConnected => _isConnected;
    public string? NodeId => _nodeId;
    public string GatewayUrl => GatewayUrlForDisplay;
    public IReadOnlyList<INodeCapability> Capabilities => _capabilities;
    
    /// <summary>True if connected but waiting for pairing approval on gateway</summary>
    public bool IsPendingApproval => _isPendingApproval;
    
    /// <summary>True if device is paired via a stored token or an explicit gateway approval event.</summary>
    public bool IsPaired => _isPaired || !string.IsNullOrEmpty(_deviceIdentity.NodeDeviceToken);
    
    /// <summary>Device ID for display/approval (first 16 chars of full ID)</summary>
    public string ShortDeviceId => _deviceIdentity.DeviceId.Length > 16 
        ? _deviceIdentity.DeviceId[..16] 
        : _deviceIdentity.DeviceId;
    
    /// <summary>Full device ID for approval command</summary>
    public string FullDeviceId => _deviceIdentity.DeviceId;

    /// <summary>Human-readable display name surfaced to the gateway and other nodes.</summary>
    public string DisplayName => _registration.DisplayName;

    /// <summary>Exposes the registration for internal diagnostics only.</summary>
    internal NodeRegistration Registration => _registration;

    /// <summary>Number of registered capabilities (read-only diagnostic accessor).</summary>
    public int RegisteredCapabilityCount => _registration.Capabilities.Count;

    /// <summary>Number of registered commands (read-only diagnostic accessor).</summary>
    public int RegisteredCommandCount => _registration.Commands.Count;

    /// <summary>First few registered command names for diagnostic logging.</summary>
    public IEnumerable<string> RegisteredCommandsSample => _registration.Commands.Take(5);

    protected override int ReceiveBufferSize => 65536;
    protected override string ClientRole => "node";

    protected override Task OnConnectedAsync()
    {
        _isConnected = false;
        _progressRequests.OpenConnection();
        _handshakeChallengeGate.Reset(CurrentConnectionGeneration);
        Volatile.Write(ref _pendingConnectRequestId, null);
        TransportConnected?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }
    
    public WindowsNodeClient(string gatewayUrl, string token, string dataPath, IOpenClawLogger? logger = null, string? bootstrapToken = null)
        : base(gatewayUrl, ResolveRequiredCredential(token, bootstrapToken, dataPath, logger), logger)
    {
        _gatewayToken = NormalizeOptionalCredential(token);
        _bootstrapToken = NormalizeOptionalCredential(bootstrapToken);

        // Initialize device identity
        _deviceIdentity = new DeviceIdentity(dataPath, _logger);
        _deviceIdentity.Initialize();
        _connectEnvelopeSigner = new DeviceIdentityConnectEnvelopeSigner(_deviceIdentity);
        _useV2Signature |= !string.IsNullOrEmpty(_bootstrapToken) && string.IsNullOrEmpty(_deviceIdentity.NodeDeviceToken);
        
        // Initialize registration
        _registration = new NodeRegistration
        {
            Id = _deviceIdentity.DeviceId,
            Version = AppVersionInfo.Version,
            Platform = WindowsClientMetadata.Platform,
            DeviceFamily = WindowsClientMetadata.DeviceFamily,
            DisplayName = $"Windows Node ({Environment.MachineName})"
        };
    }

    private static string NormalizeOptionalCredential(string? credential)
    {
        return string.IsNullOrWhiteSpace(credential) ? string.Empty : credential;
    }

    private static string ResolveRequiredCredential(string? token, string? bootstrapToken, string dataPath, IOpenClawLogger? logger)
    {
        var storedNodeToken = TryLoadStoredNodeToken(dataPath, logger);
        if (!string.IsNullOrEmpty(storedNodeToken))
            return storedNodeToken;

        var gatewayToken = NormalizeOptionalCredential(token);
        if (!string.IsNullOrEmpty(gatewayToken))
        {
            return gatewayToken;
        }

        var bootstrap = NormalizeOptionalCredential(bootstrapToken);
        if (!string.IsNullOrEmpty(bootstrap))
        {
            return bootstrap;
        }

        throw new ArgumentException("Token or bootstrap token is required.", nameof(token));
    }

    public static bool HasStoredNodeDeviceToken(string dataPath, IOpenClawLogger? logger = null)
    {
        return !string.IsNullOrWhiteSpace(TryLoadStoredNodeToken(dataPath, logger));
    }

    private static string? TryLoadStoredNodeToken(string dataPath, IOpenClawLogger? logger)
    {
        return DeviceIdentity.TryReadStoredDeviceTokenForRole(dataPath, "node", logger);
    }
    
    /// <summary>
    /// Register a capability handler
    /// </summary>
    public void RegisterCapability(INodeCapability capability)
    {
        if (!_capabilities.Contains(capability))
        {
            _capabilities.Add(capability);
        }
        
        // Update registration
        if (!_registration.Capabilities.Contains(capability.Category))
        {
            _registration.Capabilities.Add(capability.Category);
        }
        foreach (var cmd in capability.Commands)
        {
            if (!_registration.Commands.Contains(cmd))
            {
                _registration.Commands.Add(cmd);
            }
        }
        
        // Rebuild the O(1) command dispatch map so node.invoke lookups stay fast
        // regardless of how many capabilities or commands are registered.
        RebuildCommandMap();
        
        _logger.Info($"Registered capability: {capability.Category} ({capability.Commands.Count} commands)");
    }
    
    /// <summary>
    /// Builds a FrozenDictionary mapping each command name to the capability that owns it.
    /// First-registered capability wins on collision (matching the former FirstOrDefault semantics).
    /// </summary>
    private void RebuildCommandMap()
    {
        var map = new Dictionary<string, CommandDispatchEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var cap in _capabilities)
            foreach (var cmd in cap.Commands)
                map.TryAdd(cmd, new CommandDispatchEntry(cap, cmd));
        Volatile.Write(
            ref _commandMap,
            map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase));
    }
    
    /// <summary>
    /// Set a permission for the node
    /// </summary>
    public void SetPermission(string permission, bool value)
    {
        _registration.Permissions[permission] = value;
    }
    
    /// <summary>
    /// Disconnect from gateway
    /// </summary>
    public Task DisconnectAsync()
    {
        _isConnected = false;
        Dispose();
        RaiseStatusChanged(ConnectionStatus.Disconnected);
        _logger.Info("Node disconnected");
        return Task.CompletedTask;
    }

    protected override async Task ProcessMessageAsync(string json)
    {
        await ProcessMessageForConnectionAsync(
                json,
                CurrentConnectionGeneration)
            .ConfigureAwait(false);
    }

    protected override async Task ProcessMessageForConnectionAsync(
        string json,
        long sourceConnectionGeneration)
    {
        if (!IsCurrentConnectionGeneration(sourceConnectionGeneration))
            return;

        try
        {
            // Invocation arguments and progress can contain file data. Never log raw frames.
            
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            
            if (!root.TryGetProperty("type", out var typeProp))
            {
                _logger.Warn("[NODE] Message has no 'type' field");
                return;
            }
            var type = typeProp.GetString();
            _logger.Debug($"[NODE] Processing message type: {type}");

            if (_protocolMismatch)
            {
                _logger.Warn("[NODE] Ignoring message after terminal protocol mismatch");
                return;
            }
            
            switch (type)
            {
                case "event":
                    await HandleEventForConnectionAsync(
                        root,
                        sourceConnectionGeneration);
                    break;
                case "res":
                    HandleResponseForConnection(root, sourceConnectionGeneration);
                    break;
                case "req":
                    await HandleRequestAsync(root);
                    break;
                default:
                    _logger.Warn($"[NODE] Unknown message type: {type}");
                    break;
            }
        }
        catch (JsonException ex)
        {
            _logger.Warn($"JSON parse error: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.Error("Message processing error", ex);
        }
    }
    
    private Task HandleEventAsync(JsonElement root) =>
        HandleEventForConnectionAsync(root, CurrentConnectionGeneration);

    private async Task HandleEventForConnectionAsync(
        JsonElement root,
        long sourceConnectionGeneration)
    {
        if (!root.TryGetProperty("event", out var eventProp)) return;
        var eventType = eventProp.GetString();

        if (!_isConnected &&
            eventType is not "connect.challenge"
                and not "node.pair.requested"
                and not "device.pair.requested"
                and not "node.pair.resolved"
                and not "device.pair.resolved")
        {
            _logger.Warn($"[NODE] Ignoring pre-authentication event: {eventType}");
            return;
        }
        
        // Log all events except health/tick/agent for debugging
        if (eventType != "health" && eventType != "tick" && eventType != "agent" && eventType != "chat")
        {
            _logger.Info($"[NODE] Received event: {eventType}");
        }
        
        switch (eventType)
        {
            case "connect.challenge":
                await HandleConnectChallengeForConnectionAsync(
                    root,
                    sourceConnectionGeneration);
                break;
            case "node.pair.requested":
            case "device.pair.requested":
                HandlePairingRequestedEvent(root, eventType);
                break;
            case "node.pair.resolved":
            case "device.pair.resolved":
                await HandlePairingResolvedEventAsync(root, eventType);
                break;
            case "node.invoke.request":
                await StartNodeInvokeEventAsync(root.Clone());
                break;
            case "node.invoke.cancel":
                await HandleNodeInvokeCancelAsync(root, "payload", responseId: null);
                break;
            case "node.invoke.input":
                HandleFileInput(root, sourceConnectionGeneration);
                break;
            case "health":
                if (root.TryGetProperty("payload", out var payload))
                {
                    PublishGatewaySelf(GatewaySelfInfo.FromHealthPayload(payload));
                    HealthReceived?.Invoke(this, payload.Clone());
                }
                break;
        }
    }

    private void HandlePairingRequestedEvent(JsonElement root, string? eventType)
    {
        if (!root.TryGetProperty("payload", out var payload))
        {
            _logger.Warn($"[NODE] {eventType} has no payload");
            return;
        }

        if (!PayloadTargetsCurrentDevice(payload) || _isPendingApproval)
        {
            return;
        }

        _isPendingApproval = true;
        _isPaired = false;
        _pairingBlocked = true;
        _pairingApprovedAwaitingReconnect = false;

        var approvalKind = string.Equals(eventType, "node.pair.requested", StringComparison.OrdinalIgnoreCase)
            ? PairingApprovalKind.NodePair
            : PairingApprovalKind.DevicePair;
        var requestId = TryGetSafePairingRequestId(payload);
        var command = approvalKind == PairingApprovalKind.NodePair
            ? "openclaw nodes approve"
            : "openclaw devices approve";
        var approvalCommand = !string.IsNullOrWhiteSpace(requestId)
            ? $"{command} {requestId}"
            : approvalKind == PairingApprovalKind.NodePair
                ? "openclaw nodes pending"
                : $"{command} {_deviceIdentity.DeviceId}";
        _logger.Info($"[NODE] Pairing requested for this device via {eventType}; requestId={requestId ?? "none"}");
        _logger.Info($"To approve, run: {approvalCommand}");
        EmitPairingStatusOnTransition(new PairingStatusEventArgs(
            PairingStatus.Pending,
            _deviceIdentity.DeviceId,
            $"Run: {approvalCommand}",
            requestId: requestId,
            approvalKind: approvalKind));
    }

    private async Task HandlePairingResolvedEventAsync(JsonElement root, string? eventType)
    {
        if (!root.TryGetProperty("payload", out var payload))
        {
            _logger.Warn($"[NODE] {eventType} has no payload");
            return;
        }

        if (!PayloadTargetsCurrentDevice(payload))
        {
            return;
        }

        var decision = payload.TryGetProperty("decision", out var decisionProp)
            ? decisionProp.GetString()
            : null;

        _logger.Info($"[NODE] Pairing resolution received for this device: decision={decision ?? "unknown"}");

        if (string.Equals(decision, "approved", StringComparison.OrdinalIgnoreCase))
        {
            CancelTransportInvocations();
            _isPendingApproval = false;
            _isPaired = true;
            _pairingBlocked = false; // Allow reconnect after approval
            _pairingApprovedAwaitingReconnect = true;

            EmitPairingStatusOnTransition(new PairingStatusEventArgs(
                PairingStatus.Paired,
                _deviceIdentity.DeviceId,
                "Pairing approved; reconnecting to refresh node state."));

            _logger.Info("[NODE] Closing socket after pairing approval to refresh node connection...");
            await CloseWebSocketAsync();
            return;
        }

        if (string.Equals(decision, "rejected", StringComparison.OrdinalIgnoreCase))
        {
            CancelTransportInvocations();
            _isPendingApproval = false;
            _isPaired = false;
            _pairingApprovedAwaitingReconnect = false;

            EmitPairingStatusOnTransition(new PairingStatusEventArgs(
                PairingStatus.Rejected,
                _deviceIdentity.DeviceId,
                null));
        }
    }
    
    private async Task StartNodeInvokeEventAsync(JsonElement root)
    {
        var telemetry = new NodeToolInvocation(NodeToolTransport.Gateway);
        _logger.Info("[NODE] Received node.invoke.request event");
        
        if (!root.TryGetProperty("payload", out var payload))
        {
            _logger.Warn("[NODE] node.invoke.request has no payload");
            CompleteToolTelemetry(
                telemetry,
                NodeToolOutcome.Failure,
                NodeToolErrorCategory.InvalidRequest);
            return;
        }
        
        // Extract request ID
        string? requestId = null;
        if (payload.TryGetProperty("requestId", out var reqIdProp))
        {
            requestId = reqIdProp.GetString();
        }
        else if (payload.TryGetProperty("id", out var idProp))
        {
            requestId = idProp.GetString();
        }
        
        if (string.IsNullOrEmpty(requestId))
        {
            _logger.Warn("[NODE] node.invoke.request has no requestId");
            CompleteToolTelemetry(
                telemetry,
                NodeToolOutcome.Failure,
                NodeToolErrorCategory.InvalidRequest);
            return;
        }
        
        // Extract command
        if (!payload.TryGetProperty("command", out var cmdProp))
        {
            _logger.Warn("[NODE] node.invoke.request has no command");
            await SendGatewayResultAndCompleteTelemetryAsync(
                telemetry,
                () => SendNodeInvokeResultAsync(requestId, false, null, "Missing command"),
                NodeToolErrorCategory.InvalidRequest);
            return;
        }
        
        var command = cmdProp.GetString() ?? "";
        
        // Validate command format
        if (string.IsNullOrEmpty(command) || command.Length > 100 || 
            !s_commandValidator.IsMatch(command))
        {
            _logger.Warn($"[NODE] Invalid command format: {command}");
            await SendGatewayResultAndCompleteTelemetryAsync(
                telemetry,
                () => SendNodeInvokeResultAsync(requestId, false, null, "Invalid command format"),
                NodeToolErrorCategory.InvalidRequest);
            return;
        }
        
        // Args can be in "args" or "paramsJSON" (JSON string)
        JsonElement args = default;
        if (payload.TryGetProperty("args", out var argsEl))
        {
            // Clone to ensure the JsonElement survives document disposal after fire-and-forget
            args = argsEl.Clone();
        }
        else if (payload.TryGetProperty("paramsJSON", out var paramsJsonProp))
        {
            // paramsJSON is a JSON string that needs to be parsed
            var paramsJsonStr = paramsJsonProp.GetString();
            if (!string.IsNullOrEmpty(paramsJsonStr))
            {
                try
                {
                    using var doc = JsonDocument.Parse(paramsJsonStr);
                    args = doc.RootElement.Clone();
                }
                catch (JsonException ex)
                {
                    _logger.Warn($"[NODE] Failed to parse paramsJSON: {ex.Message}");
                }
            }
        }

        var sessionKey = ExtractGatewayNodeInvokeSessionKey(payload);
        if (payload.TryGetProperty("nodeId", out var targetNode) &&
            targetNode.GetString() != _deviceIdentity.DeviceId)
            return;
        
        _logger.Info($"[NODE] Invoking command: {command}");
        
        // Create request and dispatch to capability handlers
        var request = new NodeInvokeRequest
        {
            Id = requestId,
            Command = command,
            Args = args,
            SessionKey = sessionKey,
            Telemetry = telemetry
        };
        
        // Find capability that can handle this command
        var dispatchEntry = Volatile.Read(ref _commandMap).GetValueOrDefault(command);
        
        if (dispatchEntry == null)
        {
            _logger.Warn($"[NODE] No capability registered for command: {command}");
            await SendGatewayResultAndCompleteTelemetryAsync(
                telemetry,
                () => SendNodeInvokeResultAsync(requestId, false, null, $"Command not supported: {command}"),
                NodeToolErrorCategory.UnsupportedCommand);
            RaiseInvokeCompleted(requestId, command, false, $"Command not supported: {command}", TimeSpan.Zero);
            return;
        }
        var capability = dispatchEntry.Capability;
        telemetry.SetCommand(dispatchEntry.CanonicalName);
        
        // Reject immediately if all invoke slots are in use; otherwise fire-and-forget off
        // the receive loop so that health/pair events aren't blocked by slow capabilities.
        if (!_invokeSemaphore.Wait(0))
        {
            _logger.Warn($"[NODE] Invoke slots full, rejecting {command} ({requestId})");
            await SendGatewayResultAndCompleteTelemetryAsync(
                telemetry,
                () => SendNodeInvokeResultAsync(requestId, false, null, "node busy, retry"),
                NodeToolErrorCategory.NodeBusy);
            RaiseInvokeCompleted(requestId, command, false, "node busy, retry", TimeSpan.Zero);
            return;
        }

        if (!_activeInvocations.TryRegister(requestId, CancellationToken, out var invocation))
        {
            _invokeSemaphore.Release();
            _logger.Warn($"[NODE] Duplicate active invoke ID: {requestId}");
            await SendGatewayResultAndCompleteTelemetryAsync(
                telemetry,
                () => SendNodeInvokeResultAsync(
                    requestId,
                    false,
                    null,
                    "duplicate active request id"),
                NodeToolErrorCategory.InvalidRequest);
            RaiseInvokeCompleted(requestId, command, false, "duplicate active request id", TimeSpan.Zero);
            return;
        }

        var generation = CurrentConnectionGeneration;
        var deadline = CreateInvocationDeadline(payload, invocation!.Token, out var hasDeadline);
        GatewayFileInvocation? fileInvocation = null;
        if (NeedsFileChannel(command, args))
        {
            if (_fileInvocations.Count >= 4)
            {
                invocation.Dispose();
                deadline.Dispose();
                _invokeSemaphore.Release();
                await SendGatewayResultAndCompleteTelemetryAsync(telemetry,
                    () => SendNodeInvokeResultAsync(requestId, false, null, "file transfer capacity full"),
                    NodeToolErrorCategory.NodeBusy);
                return;
            }
            fileInvocation = new GatewayFileInvocation(generation,
                (seq, chunk, ct) => SendFileProgressAsync(requestId, generation, seq, chunk, ct), deadline.Token);
            _fileInvocations[requestId] = fileInvocation;
            request.FileChannel = fileInvocation.Channel;
        }
        var ownedFileInvocation = fileInvocation;
        var mcpCommand = dispatchEntry.CanonicalName == Mcp.McpToolBridge.GatewayMcpCommand;
        _ = Task.Run(async () =>
        {
            try
            {
                await ExecuteGatewayCapabilityAsync(
                request,
                capability,
                response => IsCurrentConnectionGeneration(generation) ? SendNodeInvokeResultAsync(
                    requestId,
                    response.Ok,
                    response.Payload,
                    response.Error,
                    response.ErrorCode, generation, FileCommandParser.Commands.Contains(command),
                    mcpCommand: mcpCommand,
                    mcpDeadline: hasDeadline && response.ErrorCode != "TIMEOUT" ? deadline.Token : null) : Task.CompletedTask,
                error => IsCurrentConnectionGeneration(generation) ? SendNodeInvokeResultAsync(requestId, false, null, error,
                    errorCode: FileCommandParser.Commands.Contains(command) ? "INVALID_REQUEST" : null,
                    generation: generation, fileCommand: FileCommandParser.Commands.Contains(command),
                    mcpCommand: mcpCommand) : Task.CompletedTask,
                invocation!, deadline.Token);
            }
            finally
            {
                if (ownedFileInvocation != null)
                {
                    _fileInvocations.TryRemove(new KeyValuePair<string, GatewayFileInvocation>(requestId, ownedFileInvocation));
                    await ownedFileInvocation.DisposeAsync();
                }
                deadline.Dispose();
            }
        },
            CancellationToken.None);
    }

    private static bool NeedsFileChannel(string command, JsonElement args) =>
        args.ValueKind == JsonValueKind.Object &&
        !(args.TryGetProperty("preflightOnly", out var preflight) && preflight.ValueKind == JsonValueKind.True) &&
        (command == "file.create" ||
            (command == "file.fetch" && args.TryGetProperty("transport", out var transport) &&
                transport.ValueKind == JsonValueKind.String && transport.GetString() == "binary"));

    private static CancellationTokenSource CreateInvocationDeadline(JsonElement payload, CancellationToken ct, out bool hasDeadline)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        hasDeadline = false;
        if (payload.TryGetProperty("timeoutMs", out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out var ms) && double.IsFinite(ms) && ms > 0 &&
            ms <= FileLimits.SafeInteger && Math.Truncate(ms) == ms)
        {
            deadline.CancelAfter((int)Math.Min(ms, FileLimits.TransferTimeoutMs));
            hasDeadline = true;
        }
        return deadline;
    }

    private void HandleFileInput(JsonElement root, long generation)
    {
        if (!root.TryGetProperty("payload", out var payload) ||
            !payload.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
            !payload.TryGetProperty("nodeId", out var node) || node.GetString() != _deviceIdentity.DeviceId ||
            !_fileInvocations.TryGetValue(id.GetString()!, out var invocation) || invocation.Generation != generation)
            return;
        try
        {
            var seq = FileFrameChannel.SafeInteger(payload.GetProperty("seq"));
            invocation.Receive(seq, payload.GetProperty("payloadJSON").GetString()!);
        }
        catch { invocation.Channel.Abort(); }
    }

    private async ValueTask<Task> SendFileProgressAsync(string invokeId, long generation, long seq, string chunk, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        var pending = _progressRequests.RegisterApproval(id, "node.invoke.progress");
        try
        {
            var frame = JsonSerializer.Serialize(new
            {
                type = "req", id, method = "node.invoke.progress",
                @params = new { invokeId, nodeId = _deviceIdentity.DeviceId, seq, chunk }
            }, FileTransportJson.Options);
            if (!await SendRawAsync(frame, generation, ct).ConfigureAwait(false))
                throw new OperationCanceledException(ct);
            return WaitForReceiptAsync();
        }
        catch { _progressRequests.TryRemove(pending.Handle); throw; }

        async Task WaitForReceiptAsync()
        {
            try
            {
                if (!await pending.Task.WaitAsync(ProgressAckTimeout, ct).ConfigureAwait(false))
                    throw new FileCommandException("PROGRESS_REJECTED", "Gateway rejected file progress.");
            }
            finally { _progressRequests.TryRemove(pending.Handle); }
        }
    }
    
    private async Task SendNodeInvokeResultAsync(
        string requestId,
        bool success,
        object? payload,
        string? error,
        string? errorCode = null,
        long? generation = null,
        bool fileCommand = false,
        bool mcpCommand = false,
        CancellationToken? mcpDeadline = null)
    {
        // Gateway expects: id (not requestId), nodeId, ok, payload (not result)
        var response = new
        {
            type = "req",
            id = Guid.NewGuid().ToString(),
            method = "node.invoke.result",
            @params = new
            {
                id = requestId,  // The original request ID from node.invoke.request
                nodeId = _deviceIdentity.DeviceId,  // Our device ID
                ok = success,
                payload = payload,
                error = error == null ? null : new { code = errorCode, message = error }
            }
        };
        
        string json;
        try
        {
            json = SerializeInvokeResult(response, fileCommand);
        }
        catch (Exception ex) when (fileCommand && IsFileSerializationFailure(ex))
        {
            // A failed serialization must still settle the invocation on the wire.
            await SendNodeInvokeResultAsync(requestId, false, null,
                ex is FileCommandException file ? file.Message : "File result could not be serialized.",
                ex is FileCommandException typed ? typed.Code : "INVALID_RESULT", generation);
            return;
        }
        _logger.Info($"[NODE] Sending invoke result for {requestId}: ok={success}");
        if (generation.HasValue && mcpCommand)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(mcpDeadline ?? CancellationToken);
            if (!mcpDeadline.HasValue)
                budget.CancelAfter(ProgressAckTimeout);
            if (!await SendMcpFrameAsync(json, generation.Value, budget.Token))
                throw new IOException("MCP result delivery was not confirmed.");
        }
        else if (generation.HasValue)
            await SendRawAsync(json, generation.Value, CancellationToken);
        else
            await SendRawAsync(json);
    }

    private static bool IsFileSerializationFailure(Exception ex) =>
        ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException or FileCommandException;

    private static string SerializeInvokeResult(object response, bool fileCommand)
    {
        var json = JsonSerializer.Serialize(response, fileCommand ? FileTransportJson.Options : s_ignoreNullOptions);
        if (fileCommand && System.Text.Encoding.UTF8.GetByteCount(json) > FileTransportJson.ResultEnvelopeBytes)
            throw new FileCommandException("FILE_TOO_LARGE", "File result exceeds its transport limit.");
        return json;
    }
    
    private Task HandleConnectChallengeAsync(JsonElement root) =>
        HandleConnectChallengeForConnectionAsync(
            root,
            CurrentConnectionGeneration);

    private async Task HandleConnectChallengeForConnectionAsync(
        JsonElement root,
        long sourceConnectionGeneration)
    {
        if (!IsCurrentConnectionGeneration(sourceConnectionGeneration))
            return;

        if (!root.TryGetProperty("payload", out var payload) ||
            payload.ValueKind != JsonValueKind.Object)
        {
            _logger.Warn("[HANDSHAKE] Ignoring malformed node challenge without an object payload.");
            return;
        }

        string? nonce = null;
        if (payload.TryGetProperty("nonce", out var nonceProp))
        {
            if (nonceProp.ValueKind != JsonValueKind.String)
            {
                _logger.Warn("[HANDSHAKE] Ignoring malformed node challenge with a non-string nonce.");
                return;
            }
            nonce = nonceProp.GetString();
        }
        var challengeTimestampMs = ConnectAuthTimestamp.ReadChallengeTimestamp(payload);

        if (!_handshakeChallengeGate.TryBegin(sourceConnectionGeneration))
        {
            _logger.Warn("[HANDSHAKE] Ignoring duplicate node challenge on the current socket.");
            return;
        }

        _logger.Info($"[HANDSHAKE] Received connect.challenge: nonce={nonce}, ts={challengeTimestampMs?.ToString() ?? "missing"}");

        _pendingNonce = nonce;
        try
        {
            if (HandshakeAuthorizationAsync is not null)
            {
                var authorization = await HandshakeAuthorizationAsync(CancellationToken)
                    .ConfigureAwait(false);
                if (!IsCurrentConnectionGeneration(sourceConnectionGeneration))
                    return;
                if (!authorization.Allowed)
                {
                    if (!_handshakeChallengeGate.TryBlock(sourceConnectionGeneration))
                        return;
                    _logger.Warn(
                        $"[HANDSHAKE] Node credential handoff blocked: {authorization.Detail}");
                    // A retryable denial is recovered by the reconnect loop after this abort, like a
                    // transport failure. A terminal failure here would re-arm a competing node start.
                    if (!authorization.Retryable)
                        ConnectionFailure?.Invoke(this, authorization.FailureKind);
                    AbortCurrentWebSocket(sourceConnectionGeneration);
                    RaiseStatusChanged(ConnectionStatus.Error);
                    return;
                }
                if (!_handshakeChallengeGate.TryAuthorize(sourceConnectionGeneration))
                    return;
            }
            else if (!_handshakeChallengeGate.TryAuthorize(sourceConnectionGeneration))
            {
                return;
            }

            var sent = await SendNodeConnectAsync(
                    nonce,
                    challengeTimestampMs,
                    sourceConnectionGeneration,
                    CancellationToken)
                .ConfigureAwait(false);
            if (!sent && IsCurrentConnectionGeneration(sourceConnectionGeneration))
                AbortCurrentWebSocket(sourceConnectionGeneration);
        }
        catch (OperationCanceledException) when (
            CancellationToken.IsCancellationRequested ||
            !IsCurrentConnectionGeneration(sourceConnectionGeneration))
        {
        }
        catch (Exception ex)
        {
            _logger.Error($"[HANDSHAKE] Node connect handoff failed: {ex.Message}");
            if (_handshakeChallengeGate.TryBlock(sourceConnectionGeneration))
            {
                ConnectionFailure?.Invoke(this, GatewayErrorKind.Network);
                AbortCurrentWebSocket(sourceConnectionGeneration);
                RaiseStatusChanged(ConnectionStatus.Error);
            }
        }
    }
    
    private const string ClientId = "node-host";  // Must be "node-host" for nodes
    
    private async Task<bool> SendNodeConnectAsync(
        string? nonce,
        long? challengeTimestampMs,
        long connectionGeneration,
        CancellationToken cancellationToken)
    {
        var isPaired = !string.IsNullOrEmpty(_deviceIdentity.NodeDeviceToken);
        var usingBootstrap = !isPaired && !string.IsNullOrEmpty(_bootstrapToken);
        var (auth, _) = BuildConnectAuth();
        var authType = auth.ContainsKey("deviceToken") ? "deviceToken"
            : auth.ContainsKey("bootstrapToken") ? "bootstrapToken" : "token";

        _logger.Info($"[HANDSHAKE] → Sending connect:");
        _logger.Info($"[HANDSHAKE]   role=node, clientId={ClientId}, mode=node");
        _logger.Info($"[HANDSHAKE]   caps={_registration.Capabilities.Count}: [{string.Join(", ", _registration.Capabilities)}]");
        _logger.Info($"[HANDSHAKE]   commands={_registration.Commands.Count}: [{string.Join(", ", _registration.Commands)}]");
        _logger.Info($"[HANDSHAKE]   isBootstrap={usingBootstrap}, hasNodeDeviceToken={isPaired}");
        _logger.Info($"[HANDSHAKE]   deviceId={_deviceIdentity.DeviceId[..Math.Min(16, _deviceIdentity.DeviceId.Length)]}...");
        _logger.Info($"[HANDSHAKE]   nonce={nonce?[..Math.Min(15, nonce?.Length ?? 0)]}...");
        _logger.Info($"[HANDSHAKE]   signature format={(_useV2Signature ? "v2" : "v3")}, platform={_registration.Platform}, family={_registration.DeviceFamily}");
        _logger.Info($"[HANDSHAKE]   auth: {{{authType}}}");

        var requestId = Guid.NewGuid().ToString();
        Volatile.Write(ref _pendingConnectRequestId, requestId);
        var sent = await SendRawAsync(
                BuildNodeConnectMessage(nonce, challengeTimestampMs, requestId),
                connectionGeneration,
                cancellationToken)
            .ConfigureAwait(false);
        if (!sent)
            Interlocked.CompareExchange(ref _pendingConnectRequestId, null, requestId);
        return sent;
    }

    private string BuildNodeConnectMessage(
        string? nonce,
        long? challengeTimestampMs,
        string? requestId = null)
    {
        var credential = SelectConnectCredential();
        var envelope = ConnectEnvelopeBuilder.PrepareNode(
            new NodeConnectEnvelopeOptions(
                requestId ?? Guid.NewGuid().ToString(),
                _registration.Version,
                _registration.Platform,
                _registration.DeviceFamily,
                _registration.DisplayName,
                _registration.Capabilities,
                _registration.Commands,
                _registration.Permissions,
                credential,
                nonce,
                challengeTimestampMs,
                _useV2Signature),
            _connectEnvelopeSigner);

        string? signature = null;
        if (envelope.CanSign)
        {
            try
            {
                signature = envelope.Sign();
            }
            catch (Exception ex)
            {
                _logger.Error($"Failed to sign payload: {ex.Message}");
            }
        }

        return envelope.Serialize(signature);
    }

    private (Dictionary<string, string> Auth, string TokenForSignature) BuildConnectAuth()
    {
        var credential = SelectConnectCredential();
        return (credential.ToAuthPayload(), credential.Value);
    }

    private ConnectCredential SelectConnectCredential()
    {
        if (!string.IsNullOrEmpty(_deviceIdentity.NodeDeviceToken))
            return new DeviceTokenConnectCredential(_deviceIdentity.NodeDeviceToken);

        if (!string.IsNullOrEmpty(_bootstrapToken))
            return new BootstrapTokenConnectCredential(_bootstrapToken);

        return new TokenConnectCredential(_gatewayToken);
    }
    
    internal void HandleResponse(JsonElement root) =>
        HandleResponseForConnection(root, CurrentConnectionGeneration);

    private void HandleResponseForConnection(
        JsonElement root,
        long sourceConnectionGeneration)
    {
        if (!IsCurrentConnectionGeneration(sourceConnectionGeneration))
            return;

        var responseId = root.TryGetProperty("id", out var idProp)
            ? idProp.GetString()
            : null;
        if (_progressRequests.TryTake(responseId, out var progress))
        {
            var ok = root.TryGetProperty("ok", out var accepted) && accepted.ValueKind == JsonValueKind.True;
            if (progress is ApprovalRequestResolution ack)
                ack.TryComplete(ok);
            else if (progress is WizardRequestResolution inventory)
                inventory.TryComplete(ok && root.TryGetProperty("payload", out var body) && body.ValueKind == JsonValueKind.Object &&
                    body.TryGetProperty("nodeId", out var node) && node.ValueKind == JsonValueKind.String &&
                    node.GetString() == FullDeviceId && body.TryGetProperty("tools", out var tools) &&
                    tools.ValueKind == JsonValueKind.Array ? tools.Clone() : default);
            return;
        }
        var pendingConnectRequestId = Volatile.Read(ref _pendingConnectRequestId);
        var isConnectResponse =
            !string.IsNullOrWhiteSpace(pendingConnectRequestId) &&
            string.Equals(responseId, pendingConnectRequestId, StringComparison.Ordinal);

        if (root.TryGetProperty("ok", out var okProp) &&
            okProp.ValueKind == JsonValueKind.False)
        {
            if (!isConnectResponse)
            {
                _logger.Warn(
                    $"[NODE] Ignoring non-connect failed reply id={responseId ?? "none"}");
                return;
            }

            if (!_handshakeChallengeGate.IsAuthorized(sourceConnectionGeneration))
            {
                _logger.Warn("[HANDSHAKE] Ignoring stale node connect denial.");
                return;
            }

            Volatile.Write(ref _pendingConnectRequestId, null);
            HandleRequestError(root);
            return;
        }

        if (!root.TryGetProperty("payload", out var payload))
        {
            if (isConnectResponse)
                HandleProtocolMismatch("connect success response has no payload");
            return;
        }

        var isHelloOk = GatewayProtocolContract.IsHelloOk(payload);
        if (isHelloOk && !isConnectResponse)
        {
            _logger.Warn("[HANDSHAKE] Ignoring uncorrelated node hello-ok.");
            return;
        }

        if (isConnectResponse &&
            !GatewayProtocolContract.TryValidateHelloOk(payload, out var protocolError))
        {
            var compatibility = GatewayProtocolCompatibility.FromGatewayExpectation(
                GatewayProtocolContract.TryGetProtocol(payload, out var protocol) ? protocol : null);
            HandleProtocolMismatch(protocolError, compatibility);
            return;
        }

        if (!isHelloOk)
            return;
        
        // Handle hello-ok (successful registration)
        if (isHelloOk)
        {
            if (!isConnectResponse ||
                !_handshakeChallengeGate.IsAuthorized(sourceConnectionGeneration))
            {
                _logger.Warn("[HANDSHAKE] Ignoring stale or uncorrelated node hello-ok.");
                return;
            }

            Volatile.Write(ref _pendingConnectRequestId, null);
            _logger.Info("[HANDSHAKE] Received hello-ok!");
            PublishGatewaySelf(GatewaySelfInfo.FromHelloOk(payload));
            var reconnectingAfterApproval = _pairingApprovedAwaitingReconnect;
            _isConnected = true;
            _rateLimited = false; // Clear transient rate-limit on successful connect
            _protocolMismatch = false;
            _ = GatewayProtocolContract.TryGetProtocol(payload, out var acceptedProtocol);
            ProtocolCompatibilityChanged?.Invoke(
                this,
                GatewayProtocolCompatibility.Compatible(acceptedProtocol));
            ResetReconnectAttempts();
            
            // Extract node ID if returned
            if (payload.TryGetProperty("nodeId", out var nodeIdProp))
            {
                _nodeId = nodeIdProp.GetString();
            }
            
            // Check for device token in auth — if present, pairing is confirmed in this response.
            // Use gotNewToken to guard the fallback check below and avoid a double-fire of
            // PairingStatusChanged when the gateway includes auth.deviceToken in hello-ok.
            bool gotNewToken = false;
            if (payload.TryGetProperty("auth", out var authPayload) &&
                authPayload.TryGetProperty("deviceToken", out var deviceTokenProp))
            {
                var deviceToken = deviceTokenProp.GetString();
                if (!string.IsNullOrEmpty(deviceToken))
                {
                    gotNewToken = true;
                    var wasWaiting = _isPendingApproval || reconnectingAfterApproval;
                    _isPendingApproval = false;
                    _isPaired = true;
                    _pairingApprovedAwaitingReconnect = false;
                    _logger.Info("Received device token - we are now paired!");
                    var scopes = TryGetAuthScopes(authPayload);
                    TryStoreHandshakeDeviceToken(deviceToken, scopes);
                    DeviceTokenReceived?.Invoke(this, new DeviceTokenReceivedEventArgs(deviceToken, scopes, "node"));
                    EmitPairingStatusOnTransition(new PairingStatusEventArgs(
                        PairingStatus.Paired,
                        _deviceIdentity.DeviceId,
                        wasWaiting ? "Pairing approved!" : null));
                }
            }

            _logger.Info($"Node registered successfully! ID: {_nodeId ?? _deviceIdentity.DeviceId[..16]}");
            
            // Pairing happens at connect time via device identity, no separate request needed.
            // Skip this block if we already fired PairingStatusChanged above via gotNewToken.
            if (!gotNewToken)
            {
                    if (string.IsNullOrEmpty(_deviceIdentity.NodeDeviceToken))
                {
                    if (reconnectingAfterApproval)
                    {
                        _isPendingApproval = false;
                        _isPaired = true;
                        _pairingApprovedAwaitingReconnect = false;
                        _logger.Info("Gateway accepted the node after pairing approval without returning a device token.");
                    }
                    else
                    {
                        _isPendingApproval = true;
                        _isPaired = false;
                        _pairingBlocked = true;
                        _logger.Info("Not yet paired - check 'openclaw devices list' for pending approval");
                        _logger.Info($"To approve, run: openclaw devices approve {_deviceIdentity.DeviceId}");
                        EmitPairingStatusOnTransition(new PairingStatusEventArgs(
                            PairingStatus.Pending, 
                            _deviceIdentity.DeviceId,
                            $"Run: openclaw devices approve {ShortDeviceId}..."));
                    }
                }
                else
                {
                    _isPendingApproval = false;
                    _isPaired = true;
                    _pairingApprovedAwaitingReconnect = false;
                    _logger.Info("Already paired with stored device token");
                    EmitPairingStatusOnTransition(new PairingStatusEventArgs(
                        PairingStatus.Paired, 
                        _deviceIdentity.DeviceId));
                }
            }

            RaiseStatusChanged(ConnectionStatus.Connected);
            HandshakeSucceeded?.Invoke(this, EventArgs.Empty);
            if (_isPaired)
            {
                StartHostStatsPublishing();
                if (PublishPluginToolsAsync is { } publish)
                {
                    var lifetime = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
                    Interlocked.Exchange(ref _pluginToolsLifetime, lifetime)?.Cancel();
                    _ = PublishToolsAsync(publish, sourceConnectionGeneration, lifetime.Token);
                }
            }
        }
    }

    private Timer? _hostStatsTimer;

    internal Func<Func<object[], CancellationToken, Task<JsonElement>>, CancellationToken, Task>? PublishPluginToolsAsync { get; set; }
    private CancellationTokenSource? _pluginToolsLifetime;

    private Task<bool> SendMcpFrameAsync(string frame, long generation, CancellationToken token)
    {
        var send = SendRawAsync(frame, generation, token);
        // Only the transport can interrupt a partial frame. Observe a late fault if the caller leaves.
        _ = send.ContinueWith(t => _logger.Debug($"[NODE] MCP send failed: {t.Exception!.GetBaseException().GetType().Name}"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return send.WaitAsync(token);
    }

    private async Task PublishToolsAsync(
        Func<Func<object[], CancellationToken, Task<JsonElement>>, CancellationToken, Task> publish,
        long generation, CancellationToken ct)
    {
        try
        {
            await publish(async (tools, token) =>
            {
                const string method = "node.pluginTools.update";
                var id = Guid.NewGuid().ToString("N");
                var pending = _progressRequests.RegisterWizard(id, method);
                try
                {
                    var frame = JsonSerializer.Serialize(new { type = "req", id, method, @params = new { tools } });
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                    budget.CancelAfter(ProgressAckTimeout);
                    if (!await SendMcpFrameAsync(frame, generation, budget.Token).ConfigureAwait(false))
                    {
                        token.ThrowIfCancellationRequested();
                        return default;
                    }
                    return await pending.Task.WaitAsync(budget.Token).ConfigureAwait(false);
                }
                finally { _progressRequests.TryRemove(pending.Handle); }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception) { _logger.Warn("[NODE] Plugin tool publication failed."); }
    }

    /// <summary>Publishes host statistics so the Gateway's Systems inventory can show this machine's resources.</summary>
    private void StartHostStatsPublishing()
    {
        StopHostStatsPublishing();
        var timer = new Timer(_ => _ = PublishHostStatsAsync(), null, TimeSpan.Zero, Systems.HostStatsSampler.Interval);
        if (Interlocked.CompareExchange(ref _hostStatsTimer, timer, null) is not null)
            timer.Dispose();
    }

    private void StopHostStatsPublishing() => Interlocked.Exchange(ref _hostStatsTimer, null)?.Dispose();

    private async Task PublishHostStatsAsync()
    {
        try
        {
            if (!_isConnected || !_isPaired || Systems.HostStatsSampler.Sample() is not { } payload)
                return;
            await SendNodeEventAsync(Systems.HostStatsSampler.EventName, payload).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warn($"Host statistics publish failed: {ex.Message}");
        }
    }

    private void TryStoreHandshakeDeviceToken(string token, string[]? scopes)
    {
        try
        {
            _deviceIdentity.StoreDeviceTokenForRole("node", token, scopes);
        }
        catch (DeviceIdentityLoadException ex)
        {
            _logger.Error(
                $"Failed to persist node device token during handshake; connection remains active: {ex.InnerException?.Message}");
        }
    }

    /// <summary>
    /// Bug 3: source-side suppression of duplicate PairingStatusChanged events from
    /// HandleHelloOk on WS reconnects. Only fire when the status differs from the last
    /// emitted status (or when nothing has been emitted yet).
    /// </summary>
    private void EmitPairingStatusOnTransition(PairingStatusEventArgs args)
    {
        if (_lastEmittedPairingStatus == args.Status)
        {
            _logger.Info($"[NODE] Suppressing duplicate pairing status event: {args.Status} for {args.DeviceId}");
            return;
        }
        _lastEmittedPairingStatus = args.Status;
        PairingStatusChanged?.Invoke(this, args);
    }

    private void HandleRequestError(JsonElement root)
    {
        var error = "Unknown error";
        var errorCode = "none";
        string? detailCode = null;
        string? pairingReason = null;
        string? pairingRequestId = null;

        if (root.TryGetProperty("error", out var errorProp) &&
            errorProp.ValueKind == JsonValueKind.Object)
        {
            if (errorProp.TryGetProperty("message", out var msgProp))
            {
                error = msgProp.GetString() ?? error;
            }
            if (errorProp.TryGetProperty("code", out var codeProp))
            {
                errorCode = codeProp.ToString();
            }
            detailCode = TryGetErrorDetailString(errorProp, "code", out var code) ? code : null;
            if (TryGetErrorDetailString(errorProp, "reason", out var reason))
            {
                pairingReason = reason;
            }
            pairingRequestId = TryGetSafeErrorDetailRequestId(errorProp);
        }

        var effectiveErrorCode = detailCode ?? errorCode;
        _logger.Info($"[HANDSHAKE] Connect error: message=\"{error}\", code={errorCode}, detailCode={detailCode ?? "none"}");

        if (!_isConnected &&
            ClassifyConnectionFailure(error, errorCode, detailCode) == GatewayErrorKind.ProtocolMismatch)
        {
            HandleProtocolMismatch(error, GatewayProtocolContract.ParseMismatch(root));
            return;
        }

        if (string.Equals(errorCode, "NOT_PAIRED", StringComparison.OrdinalIgnoreCase))
        {
            if (_isPendingApproval)
            {
                return;
            }

            _isPendingApproval = true;
            _isPaired = false;
            _pairingBlocked = true;
            _pairingApprovedAwaitingReconnect = false;

            var detail = !string.IsNullOrWhiteSpace(pairingRequestId)
                ? $"Device {ShortDeviceId} requires approval (request {pairingRequestId})"
                : $"Run: openclaw devices approve {ShortDeviceId}...";
            _logger.Info($"[NODE] Pairing required for this device; reason={pairingReason ?? "unknown"}, requestId={pairingRequestId ?? "none"}");
            _logger.Info($"To approve, run: openclaw devices approve {_deviceIdentity.DeviceId}");
            EmitPairingStatusOnTransition(new PairingStatusEventArgs(
                PairingStatus.Pending,
                _deviceIdentity.DeviceId,
                detail,
                requestId: pairingRequestId,
                approvalKind: PairingApprovalKind.DevicePair));
            return;
        }

        // Stale/rotated node DEVICE token — terminal, but the connection manager can
        // self-recover by clearing only the node device token and reconnecting with a
        // still-valid shared/bootstrap credential. Detected from the structured code
        // (top-level or details.code) or explicit device phrasing, independent of generic
        // message wording. _rateLimited stops this client's own auto-reconnect so the
        // manager owns the single recovery reconnect (no dueling loops).
        if (ClassifyConnectionFailure(error, errorCode, detailCode) == GatewayErrorKind.DeviceTokenMismatch)
        {
            _rateLimited = true;
            _logger.Warn($"[NODE] Node device token mismatch; stopping reconnect for recovery. Error: {TokenSanitizer.Sanitize(error)}");
            ConnectionFailure?.Invoke(this, GatewayErrorKind.DeviceTokenMismatch);
            RaiseStatusChanged(ConnectionStatus.Error);
            return;
        }

        // Rate-limit / terminal auth errors — stop reconnecting
        if (error.Contains("too many failed", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("origin not allowed", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("token mismatch", StringComparison.OrdinalIgnoreCase) ||
            IsTerminalAuthCode(errorCode) ||
            IsTerminalAuthCode(detailCode))
        {
            _rateLimited = true;
            _logger.Warn($"[NODE] Terminal auth error; stopping reconnect. Error: {TokenSanitizer.Sanitize(error)}");
            ConnectionFailure?.Invoke(this, ClassifyConnectionFailure(error, errorCode, detailCode));
            RaiseStatusChanged(ConnectionStatus.Error);
            return;
        }

        // v3 signature rejected — fall back to v2 for this session
        if (error.Contains("device signature invalid", StringComparison.OrdinalIgnoreCase) ||
            effectiveErrorCode == "DEVICE_AUTH_SIGNATURE_INVALID")
        {
            if (!_useV2Signature)
            {
                _useV2Signature = true;
                _logger.Warn("[NODE] v3 signature rejected, will use v2 on reconnect");
            }
        }

        _logger.Error($"Node registration failed: {TokenSanitizer.Sanitize(error)} (code: {errorCode})");
        RaiseStatusChanged(ConnectionStatus.Error);
    }

    private static GatewayErrorKind ClassifyConnectionFailure(string error, string errorCode, string? detailsCode = null)
    {
        if (error.Contains("too many failed", StringComparison.OrdinalIgnoreCase))
            return GatewayErrorKind.RateLimited;
        if (error.Contains("origin not allowed", StringComparison.OrdinalIgnoreCase))
            return GatewayErrorKind.Auth;

        return GatewayErrorClassifier.ClassifyWithCode(error, errorCode, detailsCode);
    }

    private void HandleProtocolMismatch(
        string detail,
        GatewayProtocolCompatibility? compatibility = null)
    {
        _protocolMismatch = true;
        _isConnected = false;
        Volatile.Write(ref _pendingConnectRequestId, null);
        AbortCurrentWebSocket(CurrentConnectionGeneration);
        _logger.Warn($"[NODE] Gateway protocol mismatch: {TokenSanitizer.Sanitize(detail)}");
        ProtocolCompatibilityChanged?.Invoke(
            this,
            compatibility ?? GatewayProtocolCompatibility.FromGatewayExpectation(expectedProtocol: null));
        ConnectionFailure?.Invoke(this, GatewayErrorKind.ProtocolMismatch);
        RaiseStatusChanged(ConnectionStatus.Error);
    }

    // Structured terminal-auth codes (wrong shared/bootstrap token, rate limit, token not
    // configured, device-token mismatch). These are permanent for the current connection, so the
    // node client must stop its own auto-reconnect even when the human message is generic.
    private static bool IsTerminalAuthCode(string? code) => code is
        "AUTH_TOKEN_MISMATCH" or "AUTH_BOOTSTRAP_TOKEN_INVALID" or
        "AUTH_DEVICE_TOKEN_MISMATCH" or "AUTH_RATE_LIMITED" or "AUTH_TOKEN_NOT_CONFIGURED" or
        "DEVICE_AUTH_SIGNATURE_EXPIRED";

    private bool PayloadTargetsCurrentDevice(JsonElement payload)
    {
        if (TryGetString(payload, "deviceId", out var deviceId) &&
            string.Equals(deviceId, _deviceIdentity.DeviceId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (TryGetString(payload, "nodeId", out var nodeId))
        {
            if (!string.IsNullOrEmpty(_nodeId))
            {
                return string.Equals(nodeId, _nodeId, StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(nodeId, _deviceIdentity.DeviceId, StringComparison.OrdinalIgnoreCase);
        }

        if (TryGetString(payload, "instanceId", out var instanceId) &&
            string.Equals(instanceId, _deviceIdentity.DeviceId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (payload.TryGetProperty("device", out var devicePayload))
        {
            return TryGetString(devicePayload, "id", out var nestedDeviceId) &&
                string.Equals(nestedDeviceId, _deviceIdentity.DeviceId, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static string? TryGetSafePairingRequestId(JsonElement payload)
    {
        if (!TryGetString(payload, "requestId", out var requestId) ||
            string.IsNullOrWhiteSpace(requestId))
        {
            return null;
        }

        return s_pairingRequestIdValidator.IsMatch(requestId) ? requestId : null;
    }

    private static bool TryGetErrorDetailString(
        JsonElement error,
        string propertyName,
        out string? value)
    {
        if (error.TryGetProperty("details", out var details) &&
            TryGetString(details, propertyName, out value))
        {
            return true;
        }

        if (error.TryGetProperty("data", out var data) &&
            data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("details", out details) &&
            TryGetString(details, propertyName, out value))
        {
            return true;
        }

        value = null;
        return false;
    }

    private static string? TryGetSafeErrorDetailRequestId(JsonElement error)
    {
        if (error.TryGetProperty("details", out var details) &&
            details.ValueKind == JsonValueKind.Object)
        {
            var requestId = TryGetSafePairingRequestId(details);
            if (requestId is not null)
                return requestId;
        }

        if (error.TryGetProperty("data", out var data) &&
            data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("details", out details) &&
            details.ValueKind == JsonValueKind.Object)
        {
            return TryGetSafePairingRequestId(details);
        }

        return null;
    }

    private static bool TryGetString(JsonElement element, string propertyName, out string? value)
    {
        value = null;
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(propertyName, out var prop) ||
            prop.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = prop.GetString();
        return !string.IsNullOrWhiteSpace(value);
    }

    private static string[]? TryGetAuthScopes(JsonElement authPayload)
    {
        if (!authPayload.TryGetProperty("scopes", out var scopes) || scopes.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var values = new List<string>();
        foreach (var item in scopes.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var value = item.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                    values.Add(value);
            }
        }

        return values.Count == 0 ? null : values.Distinct(StringComparer.Ordinal).ToArray();
    }
    
    private async Task HandleRequestAsync(JsonElement root)
    {
        if (!_isConnected)
        {
            _logger.Warn("[NODE] Ignoring pre-authentication request.");
            return;
        }

        if (!root.TryGetProperty("method", out var methodProp)) return;
        var method = methodProp.GetString();
        
        string? id = null;
        if (root.TryGetProperty("id", out var idProp))
        {
            id = idProp.GetString();
        }
        
        switch (method)
        {
            case "node.invoke":
                await HandleNodeInvokeAsync(root, id);
                break;
            case "node.invoke.cancel":
                await HandleNodeInvokeCancelAsync(root, "params", id);
                break;
            case "ping":
                await SendPongAsync(id);
                break;
            default:
                _logger.Warn($"Unknown request method: {method}");
                if (id != null)
                {
                    await SendErrorResponseAsync(id, $"Unknown method: {method}");
                }
                break;
        }
    }
    
    private async Task HandleNodeInvokeAsync(JsonElement root, string? requestId)
    {
        var telemetry = new NodeToolInvocation(NodeToolTransport.Gateway);
        if (requestId == null)
        {
            _logger.Warn("node.invoke without request ID");
            CompleteToolTelemetry(
                telemetry,
                NodeToolOutcome.Failure,
                NodeToolErrorCategory.InvalidRequest);
            return;
        }
        
        if (!root.TryGetProperty("params", out var paramsEl))
        {
            await SendGatewayResultAndCompleteTelemetryAsync(
                telemetry,
                () => SendErrorResponseAsync(requestId, "Missing params"),
                NodeToolErrorCategory.InvalidRequest);
            return;
        }
        
        if (!paramsEl.TryGetProperty("command", out var cmdProp))
        {
            await SendGatewayResultAndCompleteTelemetryAsync(
                telemetry,
                () => SendErrorResponseAsync(requestId, "Missing command"),
                NodeToolErrorCategory.InvalidRequest);
            return;
        }
        
        var command = cmdProp.GetString() ?? "";
        
        // Validate command format - only allow alphanumeric, dots, underscores, hyphens
        if (string.IsNullOrEmpty(command) || command.Length > 100 || 
            !s_commandValidator.IsMatch(command))
        {
            _logger.Warn($"Invalid command format: {(command.Length > 50 ? command[..50] + "..." : command)}");
            await SendGatewayResultAndCompleteTelemetryAsync(
                telemetry,
                () => SendErrorResponseAsync(requestId, "Invalid command format"),
                NodeToolErrorCategory.InvalidRequest);
            return;
        }
        
        // Clone args to ensure it survives document disposal after fire-and-forget
        var args = paramsEl.TryGetProperty("args", out var argsEl) 
            ? argsEl.Clone() 
            : default;
        _logger.Info($"Received node.invoke: {command}");
        
        var request = new NodeInvokeRequest
        {
            Id = requestId,
            Command = command,
            Args = args,
            SessionKey = ExtractGatewayNodeInvokeSessionKey(paramsEl),
            Telemetry = telemetry
        };
        
        // Find capability that can handle this command
        var dispatchEntry = Volatile.Read(ref _commandMap).GetValueOrDefault(command);
        
        if (dispatchEntry == null)
        {
            _logger.Warn($"No capability registered for command: {command}");
            await SendGatewayResultAndCompleteTelemetryAsync(
                telemetry,
                () => SendErrorResponseAsync(requestId, $"Command not supported: {command}"),
                NodeToolErrorCategory.UnsupportedCommand);
            RaiseInvokeCompleted(requestId, command, false, $"Command not supported: {command}", TimeSpan.Zero);
            return;
        }
        var capability = dispatchEntry.Capability;
        telemetry.SetCommand(dispatchEntry.CanonicalName);
        
        // Reject immediately if all invoke slots are in use; otherwise fire-and-forget off
        // the receive loop so that health/pair events aren't blocked by slow capabilities.
        if (!_invokeSemaphore.Wait(0))
        {
            _logger.Warn($"Invoke slots full, rejecting {command} ({requestId})");
            await SendGatewayResultAndCompleteTelemetryAsync(
                telemetry,
                () => SendErrorResponseAsync(requestId, "node busy, retry"),
                NodeToolErrorCategory.NodeBusy);
            RaiseInvokeCompleted(requestId, command, false, "node busy, retry", TimeSpan.Zero);
            return;
        }

        if (!_activeInvocations.TryRegister(requestId, CancellationToken, out var invocation))
        {
            _invokeSemaphore.Release();
            _logger.Warn($"Duplicate active invoke ID: {requestId}");
            await SendGatewayResultAndCompleteTelemetryAsync(
                telemetry,
                () => SendErrorResponseAsync(requestId, "duplicate active request id"),
                NodeToolErrorCategory.InvalidRequest);
            RaiseInvokeCompleted(requestId, command, false, "duplicate active request id", TimeSpan.Zero);
            return;
        }

        _ = Task.Run(
            () => ExecuteGatewayCapabilityAsync(
                request,
                capability,
                response => SendInvokeResponseAsync(response, FileCommandParser.Commands.Contains(command)),
                error => SendErrorResponseAsync(requestId, error),
                invocation!),
            CancellationToken.None);
    }

    private async Task ExecuteGatewayCapabilityAsync(
        NodeInvokeRequest request,
        INodeCapability capability,
        Func<NodeInvokeResponse, Task> sendResponse,
        Func<string, Task> sendErrorResponse,
        InvocationCancellationRegistry.InvocationCancellation invocation,
        CancellationToken? deadline = null)
    {
        using var activeInvocation = invocation;
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(
            deadline ?? activeInvocation.Token,
            request.FileChannel is FileFrameChannel channel ? channel.Token : activeInvocation.Token);
        var cancellationToken = execution.Token;
        var telemetry = request.Telemetry!;
        var stopwatch = Stopwatch.StartNew();
        var executeActivity = telemetry.StartChild(NodeToolInvocation.ExecuteSpanName);
        request.TelemetryParentContext = executeActivity?.Context ?? telemetry.Context;
        var capabilityStarted = false;
        var executeActivityCompleted = false;

        try
        {
            InvokeReceived?.Invoke(this, request);
            capabilityStarted = true;
            var response = await capability.ExecuteAsync(request, cancellationToken);
            response.Id = request.Id;

            if (!activeInvocation.TryComplete())
            {
                if (activeInvocation.CancelledByCaller)
                {
                    await SendCancellationResponseAndCompleteTelemetryAsync(
                        request,
                        telemetry,
                        executeActivity,
                        executeActivityCompleted,
                        sendErrorResponse,
                        stopwatch);
                }
                else
                {
                    NodeToolInvocation.CompleteChild(
                        executeActivity,
                        NodeToolOutcome.Canceled,
                        NodeToolErrorCategory.Other);
                    CompleteToolTelemetry(
                        telemetry,
                        NodeToolOutcome.Canceled,
                        NodeToolErrorCategory.Other);
                }
                return;
            }

            var diagnostic = response.Diagnostic;
            var outcome = diagnostic != null || !response.Ok || response.FileOutcome is { Ok: false }
                ? NodeToolOutcome.Failure
                : NodeToolOutcome.Success;
            var category = diagnostic?.ErrorCategory ??
                (outcome == NodeToolOutcome.Success ? NodeToolErrorCategory.None : NodeToolErrorCategory.CapabilityFailure);
            NodeToolInvocation.CompleteChild(
                executeActivity,
                outcome,
                category,
                diagnostic?.ExecutionMode ?? FileOutcomeTelemetry.ExecutionMode(response),
                sandboxDenialReason: diagnostic?.SandboxDenialReason);
            executeActivityCompleted = true;

            try
            {
                await sendResponse(response);
                CompleteToolTelemetry(
                    telemetry,
                    outcome,
                    category,
                    diagnostic?.ExecutionMode ?? FileOutcomeTelemetry.ExecutionMode(response));
            }
            catch (Exception sendEx)
            {
                _logger.Debug($"[NODE] Failed to deliver completed invoke {request.Id}: {sendEx.Message}");
                CompleteToolTelemetry(
                    telemetry,
                    NodeToolOutcome.Failure,
                    NodeToolErrorCategory.TransportFailure,
                    errorType: sendEx.GetType());
            }

            stopwatch.Stop();
            var mcpFailed = request.Command == Mcp.McpToolBridge.GatewayMcpCommand &&
                diagnostic?.ErrorCategory == NodeToolErrorCategory.CommandFailed;
            RaiseInvokeCompleted(
                request.Id,
                request.Command,
                response.Ok && response.FileOutcome is not { Ok: false } && !mcpFailed,
                mcpFailed ? "MCP_TOOL_REPORTED_ERROR" : response.FileOutcome?.Message ?? response.Error,
                stopwatch.Elapsed);
        }
        // slopwatch-ignore: SW003 Caller cancellation has a protocol response; shutdown cancellation does not.
        catch (OperationCanceledException) when (activeInvocation.CancelledByCaller)
        {
            await SendCancellationResponseAndCompleteTelemetryAsync(
                request,
                telemetry,
                executeActivity,
                executeActivityCompleted,
                sendErrorResponse,
                stopwatch);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var localCancellation = !activeInvocation.Token.IsCancellationRequested;
            var category = localCancellation ? NodeToolErrorCategory.Timeout : NodeToolErrorCategory.Other;
            if (!executeActivityCompleted)
            {
                NodeToolInvocation.CompleteChild(
                    executeActivity,
                    NodeToolOutcome.Canceled,
                    category);
            }
            CompleteToolTelemetry(
                telemetry,
                NodeToolOutcome.Canceled,
                category);
            if (localCancellation)
            {
                try
                {
                    if (request.Command == Mcp.McpToolBridge.GatewayMcpCommand)
                        await sendResponse(new NodeInvokeResponse { Id = request.Id, ErrorCode = "TIMEOUT", Error = McpTimeoutMessage });
                    else
                        await sendErrorResponse("File channel closed or request timed out");
                }
                catch (Exception ex)
                {
                    _logger.Debug($"[NODE] Failed to deliver timeout: {ex.GetType().Name}");
                }
            }
        }
        catch (Exception ex)
        {
            if (!activeInvocation.TryComplete())
            {
                if (activeInvocation.CancelledByCaller)
                {
                    await SendCancellationResponseAndCompleteTelemetryAsync(
                        request,
                        telemetry,
                        executeActivity,
                        executeActivityCompleted,
                        sendErrorResponse,
                        stopwatch);
                }
                else
                {
                    if (!executeActivityCompleted)
                    {
                        NodeToolInvocation.CompleteChild(
                            executeActivity,
                            NodeToolOutcome.Canceled,
                            NodeToolErrorCategory.Other);
                    }
                    CompleteToolTelemetry(
                        telemetry,
                        NodeToolOutcome.Canceled,
                        NodeToolErrorCategory.Other);
                }
                return;
            }

            var category = capabilityStarted
                ? NodeToolErrorCategory.CapabilityFailure
                : NodeToolErrorCategory.InternalFailure;
            if (!executeActivityCompleted)
            {
                NodeToolInvocation.CompleteChild(
                    executeActivity,
                    NodeToolOutcome.Failure,
                    category,
                    errorType: ex.GetType());
            }
            _logger.Error($"Command execution failed: {request.Command}", ex);

            try
            {
                await sendErrorResponse("Command execution failed");
                CompleteToolTelemetry(
                    telemetry,
                    NodeToolOutcome.Failure,
                    category,
                    errorType: ex.GetType());
            }
            catch (Exception sendEx)
            {
                _logger.Debug($"[NODE] Failed to send error response for {request.Id}: {sendEx.Message}");
                CompleteToolTelemetry(
                    telemetry,
                    NodeToolOutcome.Failure,
                    NodeToolErrorCategory.TransportFailure,
                    errorType: sendEx.GetType());
            }

            stopwatch.Stop();
            RaiseInvokeCompleted(
                request.Id,
                request.Command,
                false,
                "Command execution failed",
                stopwatch.Elapsed);
        }
        finally
        {
            _invokeSemaphore.Release();
        }
    }

    private async Task SendCancellationResponseAndCompleteTelemetryAsync(
        NodeInvokeRequest request,
        NodeToolInvocation telemetry,
        Activity? executeActivity,
        bool executeActivityCompleted,
        Func<string, Task> sendErrorResponse,
        Stopwatch stopwatch)
    {
        if (!executeActivityCompleted)
        {
            NodeToolInvocation.CompleteChild(
                executeActivity,
                NodeToolOutcome.Canceled,
                NodeToolErrorCategory.Other);
        }

        try
        {
            await sendErrorResponse("cancelled");
            CompleteToolTelemetry(
                telemetry,
                NodeToolOutcome.Canceled,
                NodeToolErrorCategory.Other);
        }
        catch (Exception sendEx)
        {
            _logger.Debug($"[NODE] Failed to send cancellation response for {request.Id}: {sendEx.Message}");
            CompleteToolTelemetry(
                telemetry,
                NodeToolOutcome.Failure,
                NodeToolErrorCategory.TransportFailure,
                errorType: sendEx.GetType());
        }

        stopwatch.Stop();
        RaiseInvokeCompleted(
            request.Id,
            request.Command,
            false,
            "cancelled",
            stopwatch.Elapsed);
    }

    private async Task SendGatewayResultAndCompleteTelemetryAsync(
        NodeToolInvocation telemetry,
        Func<Task> send,
        NodeToolErrorCategory category)
    {
        try
        {
            await send();
            CompleteToolTelemetry(telemetry, NodeToolOutcome.Failure, category);
        }
        catch (Exception ex)
        {
            CompleteToolTelemetry(
                telemetry,
                NodeToolOutcome.Failure,
                NodeToolErrorCategory.TransportFailure,
                errorType: ex.GetType());
            throw;
        }
    }

    private void CompleteToolTelemetry(
        NodeToolInvocation telemetry,
        NodeToolOutcome outcome,
        NodeToolErrorCategory category,
        NodeToolExecutionMode? executionMode = null,
        Type? errorType = null)
    {
        var completion = telemetry.Complete(outcome, category, executionMode, errorType);
        if (completion == null)
            return;

        try
        {
            ToolTelemetryCompleted?.Invoke(this, completion);
        }
        catch (Exception ex)
        {
            _logger.Warn($"[NODE] Tool telemetry completion handler failed: {ex.GetType().Name}");
        }
    }

    private async Task HandleNodeInvokeCancelAsync(
        JsonElement root,
        string containerName,
        string? responseId)
    {
        if (!root.TryGetProperty(containerName, out var container) ||
            container.ValueKind != JsonValueKind.Object ||
            !TryGetCancellationTargetId(container, out var requestId))
        {
            _logger.Warn("[NODE] node.invoke.cancel has no invokeId/requestId");
            if (responseId != null)
            {
                await SendErrorResponseAsync(responseId, "Missing invokeId");
            }
            return;
        }

        if (container.TryGetProperty("nodeId", out var node) &&
            (node.ValueKind != JsonValueKind.String || node.GetString() != _deviceIdentity.DeviceId))
            return;
        var cancelled = _activeInvocations.TryCancel(requestId);
        _logger.Info(cancelled
            ? $"[NODE] Cancelled node.invoke request: {requestId}"
            : $"[NODE] node.invoke.cancel target is not active: {requestId}");

        if (responseId != null)
        {
            await SendSuccessResponseAsync(responseId, new { cancelled });
        }
    }

    private static bool TryGetCancellationTargetId(JsonElement container, out string requestId)
    {
        foreach (var propertyName in new[] { "invokeId", "requestId" })
        {
            if (container.TryGetProperty(propertyName, out var property) &&
                property.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(property.GetString()))
            {
                requestId = property.GetString()!;
                return true;
            }
        }

        requestId = "";
        return false;
    }

    private static string? ExtractGatewayNodeInvokeSessionKey(JsonElement envelope)
    {
        if (envelope.TryGetProperty("sessionKey", out var envelopeSessionKey))
        {
            if (envelopeSessionKey.ValueKind == JsonValueKind.String)
            {
                var sessionKey = envelopeSessionKey.GetString();
                if (!string.IsNullOrWhiteSpace(sessionKey))
                    return sessionKey;
            }

            return null;
        }
        return null;
    }

    private sealed record CommandDispatchEntry(
        INodeCapability Capability,
        string CanonicalName);

    private void RaiseInvokeCompleted(string requestId, string command, bool ok, string? error, TimeSpan duration)
    {
        var handlers = InvokeCompleted;
        if (handlers is null)
            return;

        var args = new NodeInvokeCompletedEventArgs
        {
            RequestId = requestId,
            Command = command,
            Ok = ok,
            Error = error,
            Duration = duration,
            NodeId = _nodeId ?? _deviceIdentity.DeviceId
        };

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((EventHandler<NodeInvokeCompletedEventArgs>)handler)(this, args);
            }
            catch (Exception ex)
            {
                _logger.Warn(
                    $"[NODE] InvokeCompleted subscriber " +
                    $"{handler.Method.DeclaringType?.Name}.{handler.Method.Name} threw: {ex.Message}");
            }
        }
    }
    
    private async Task SendInvokeResponseAsync(NodeInvokeResponse response, bool fileCommand = false)
    {
        var msg = new
        {
            type = "res",
            id = response.Id,
            ok = response.Ok,
            payload = response.Payload,
            error = response.Ok ? null : new { code = response.ErrorCode, message = response.Error }
        };
        
        string json;
        try { json = SerializeInvokeResult(msg, fileCommand); }
        catch (Exception ex) when (fileCommand && IsFileSerializationFailure(ex))
        {
            await SendInvokeResponseAsync(new NodeInvokeResponse
            {
                Id = response.Id, Ok = false,
                ErrorCode = ex is FileCommandException file ? file.Code : "INVALID_RESULT",
                Error = ex is FileCommandException typed ? typed.Message : "File result could not be serialized."
            });
            return;
        }
        await SendRawAsync(json);
        
        _logger.Info($"Sent invoke response: ok={response.Ok}");
    }
    
    private async Task SendErrorResponseAsync(string requestId, string error)
    {
        var msg = new
        {
            type = "res",
            id = requestId,
            ok = false,
            error = new { message = error }
        };
        
        await SendRawAsync(JsonSerializer.Serialize(msg));
    }

    private async Task SendSuccessResponseAsync(string requestId, object payload)
    {
        var msg = new
        {
            type = "res",
            id = requestId,
            ok = true,
            payload
        };

        await SendRawAsync(JsonSerializer.Serialize(msg));
    }
    
    /// <summary>
    /// Sends a node.event request with JSON payload.
    /// Returns false when not connected or when the transport send fails.
    /// </summary>
    public async Task<bool> SendNodeEventAsync(string eventName, System.Text.Json.Nodes.JsonObject payload)
    {
        if (string.IsNullOrEmpty(eventName)) throw new ArgumentException("eventName is required", nameof(eventName));
        if (payload is null) throw new ArgumentNullException(nameof(payload));
        if (!_isConnected) return false;

        var msg = new
        {
            type = "req",
            id = Guid.NewGuid().ToString(),
            method = "node.event",
            @params = new
            {
                @event = eventName,
                payloadJSON = payload.ToJsonString(),
            },
        };

        try
        {
            await SendRawAsync(JsonSerializer.Serialize(msg, s_ignoreNullOptions));
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warn($"node.event '{eventName}' send failed: {ex.Message}");
            return false;
        }
    }

    private async Task SendPongAsync(string? requestId)
    {
        if (requestId == null) return;
        
        var msg = new
        {
            type = "res",
            id = requestId,
            ok = true,
            payload = new { pong = true }
        };
        
        await SendRawAsync(JsonSerializer.Serialize(msg));
    }

    private void PublishGatewaySelf(GatewaySelfInfo info)
    {
        if (!info.HasAnyDetails)
            return;

        GatewaySelfUpdated?.Invoke(this, info);
    }
    
    protected override bool ShouldAutoReconnect()
    {
        // Don't reconnect while awaiting pairing approval — each reconnect
        // generates a new pairing request on the gateway, causing a storm.
        // _pairingBlocked survives OnDisconnected (which clears _isPendingApproval).
        if (_pairingBlocked)
            return false;

        if (_rateLimited)
            return false;

        if (_protocolMismatch)
            return false;

        return true;
    }

    protected override void OnDisconnected()
    {
        StopHostStatsPublishing();
        _isConnected = false;
        Volatile.Write(ref _pendingConnectRequestId, null);
        // Don't reset pairing state when disconnected due to pairing — gateway
        // closes the socket after PAIRING_REQUIRED but we're still waiting for approval
        if (!_pairingBlocked)
        {
            _isPendingApproval = false;
            _isPaired = false;
        }
    }

    protected override Action CaptureTransportLossNotification() => CaptureTransportCleanup();

    private Action CaptureTransportCleanup()
    {
        var catalog = Interlocked.Exchange(ref _pluginToolsLifetime, null);
        var cancelInvocations = _activeInvocations.CaptureTransportCancellation();
        var fileInvocations = _fileInvocations.Values.ToArray();
        var drainProgressRequests = _progressRequests.CaptureDrain();
        // Each step runs even when an earlier one throws, so file channels and progress waiters are always released.
        return () =>
        {
            if (catalog != null)
            {
                RunTransportLossCallback(catalog.Cancel, "plugin tool cancellation");
                catalog.Dispose();
            }
            RunTransportLossCallback(cancelInvocations, "invocation cancellation");
            foreach (var invocation in fileInvocations)
                RunTransportLossCallback(invocation.Channel.Abort, "file channel abort");
            RunTransportLossCallback(drainProgressRequests, "progress drain");
        };
    }

    protected override void OnDisposing()
    {
        StopHostStatsPublishing();
        CancelTransportInvocations();
    }

    private void CancelTransportInvocations() => CaptureTransportCleanup()();
}
