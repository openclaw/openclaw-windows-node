using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using OpenClaw.Shared;
using OpenClaw.Shared.Telemetry;
using OpenClaw.Connection.NativeGateway;

namespace OpenClaw.Connection;

/// <summary>
/// Public connection lifecycle façade and sole writer of the overall connection
/// state machine, operator lifecycle, active gateway context, and tunnel state.
/// Node, bootstrap-token, and device-pair workflows are delegated to their
/// dedicated connection-domain owners through typed internal ports.
/// </summary>
public sealed class GatewayConnectionManager :
    IGatewayConnectionManager,
    INodeLifecycleSource,
    INodeConnectionStateSink,
    INodeConnectionStateSource,
    IEndpointCredentialSecurity,
    IGatewayAttemptLeaseSource,
    IOperatorReconnectScheduler,
    IV2SignatureRequirementSink,
    IOperatorApprovalGatewayLeaseSource
{
    internal const string OperatorConnectSpanName = "openclaw.connection.operator.connect";
    internal const string OperatorReconnectSpanName = "openclaw.connection.operator.reconnect";
    internal const string OperatorPrepareSpanName = "openclaw.connection.operator.prepare";
    internal const string OperatorTransportSpanName = "openclaw.connection.operator.transport";
    internal const string OperatorHandshakeSpanName = "openclaw.connection.operator.handshake";
    internal const string AttemptsMetricName = "openclaw.connection.attempts";
    internal const string AttemptDurationMetricName = "openclaw.connection.attempt.duration";
    internal const string StateTransitionsMetricName = "openclaw.connection.state.transitions";
    internal const string SharedTokenHandshakeTimeoutEnvironmentVariable =
        "OPENCLAW_SHARED_TOKEN_HANDSHAKE_TIMEOUT_MS";
    private const int DefaultSharedTokenHandshakeTimeoutMilliseconds = 15_000;
    private static readonly TimeSpan SharedTokenResultDeliveryMargin = TimeSpan.FromMilliseconds(500);
    private const string SettingsConflictKeepsRestoredCredentialsDetail =
        " Saved settings could not be updated. The rejected credentials were not restored.";
    private const string SettingsCleanupFailedDetail =
        " Saved settings could not be cleared. Open Connection settings and reconnect to a saved Gateway, or add one if the list is empty.";
    private const string UnverifiedListenerOwnershipMessage =
        "Managed local gateway port is owned by a different or unverified process";
    private const string UnverifiedGatewayAnswerMessage =
        "Native Gateway endpoint ownership could not be verified. Companion could not verify which Gateway answered.";

    private const string RoleTag = "openclaw.connection.role";
    private const string OperationTag = "openclaw.connection.operation";
    private const string StateScopeTag = "openclaw.connection.state.scope";
    private const string StateFromTag = "openclaw.connection.state.from";
    private const string StateToTag = "openclaw.connection.state.to";
    private static readonly Counter<long> ConnectionAttempts = OpenClawTelemetry.CreateCounter(
        AttemptsMetricName,
        unit: "{attempt}",
        description: "Number of OpenClaw gateway connection attempts.");
    private static readonly Histogram<double> ConnectionAttemptDuration = OpenClawTelemetry.CreateHistogram(
        AttemptDurationMetricName,
        unit: "ms",
        description: "Duration of OpenClaw gateway connection attempts.");
    private static readonly Counter<long> ConnectionStateTransitions = OpenClawTelemetry.CreateCounter(
        StateTransitionsMetricName,
        unit: "{transition}",
        description: "Number of OpenClaw gateway connection state transitions.");

    private readonly ConnectionStateMachine _stateMachine = new();
    private readonly ConnectionDiagnostics _diagnostics;
    private readonly ICredentialResolver _credentialResolver;
    private readonly IGatewayClientFactory _clientFactory;
    private readonly GatewayRegistry _registry;
    private readonly IOpenClawLogger _logger;
    private readonly INativeGatewayRuntime? _nativeGatewayRuntime;
    private GatewayRecord? _nativeGatewayRecord;
    private readonly IDeviceIdentityStore? _identityStore;
    private readonly INodeConnector? _nodeConnector;
    private readonly ISshTunnelManager? _tunnelManager;
    private readonly Func<bool>? _isNodeEnabled;
    private readonly IClock _clock;
    private readonly Func<GatewayRecord, string, bool>? _shouldStartNodeConnection;
    private readonly Func<TimeSpan, Task> _reconnectDelay;
    private readonly Func<GatewayRecord, CancellationToken, Task<GatewayEndpointProvenance>>?
        _endpointProvenanceProbe;
    private readonly Func<ISshTunnelManager> _validationTunnelFactory;
    private readonly TimeSpan _credentialHandoffTimeout;
    private readonly TimeProvider _credentialHandoffTimeProvider;
    internal Func<string, string, string, CancellationToken, Task<SetupCodeResult>>? SharedTokenValidator { get; set; }
    internal TimeSpan SharedTokenValidationBudget { get; set; } = TimeSpan.FromSeconds(15);
    internal TimeSpan? SharedTokenHandshakeTimeout { get; set; }
    internal Action? BeforeSharedTokenCandidatePublish { get; set; }
    internal bool SharedTokenAttemptInheritsUnadmittedBaseline =>
        _sharedTokenAttemptInheritsUnadmittedBaseline;
    internal Func<Task>? SharedTokenObservationReacquire { get; set; }
    internal Func<Task>? BeforeSharedTokenAuthenticationLease { get; set; }
    internal Action? SharedTokenReceiptWaitStarted { get; set; }

    public bool StartRuntimeWithCommittedSettings { get; private set; } = true;

    private bool IsNativeGateway(string? gatewayId) =>
        gatewayId is not null &&
        _registry.GetById(gatewayId)?.NativePackageFamilyName is not null;

    private bool IsManagedWslGateway(string? gatewayId)
    {
        var record = gatewayId is null ? null : _registry.GetById(gatewayId);
        return record is not null &&
            (record.IsLocal || GatewayRecordEditing.ResolveManagedDistroName(record) is not null);
    }
    private readonly TimeSpan _manualSshRestartTimeout;
    private readonly TimeSpan _manualSshRestartCleanupTimeout;
    private readonly SemaphoreSlim _transitionSemaphore = new(1, 1);
    private readonly object _disposeLock = new();
    private readonly object _telemetryLock = new();
    private readonly object _operatorFailureLock = new();
    private readonly object _operatorProtocolCompatibilityLock = new();
    private readonly object _connectionIntentLock = new();
    private readonly HashSet<string> _userDisconnectedGatewayIds = new(StringComparer.Ordinal);
    // Planned-restart state per gateway: the last update run observed and when it was observed.
    private readonly Dictionary<string, (GatewayUpdateRunObservation Run, DateTime ObservedAt)> _gatewayUpdateRuns =
        new(StringComparer.Ordinal);
    /// <summary>
    /// How long a running update observation defers crash repair. A Gateway that has not come back
    /// by then is treated as crashed, so a failed update cannot disable repair indefinitely.
    /// </summary>
    internal static readonly TimeSpan GatewayUpdateRestartWindow = TimeSpan.FromMinutes(5);
    // Shared exclusive lease serializing destructive gateway lifecycle operations (manual WSL
    // start/stop/restart vs auto-repair distro restart). _manualLeaseHolders counts manual holders so
    // the monitor can additionally suppress starting new repairs while a manual action runs.
    private readonly SemaphoreSlim _gatewayLifecycleLease = new(1, 1);
    private readonly BootstrapTokenLifecycle _bootstrapTokenLifecycle;
    private readonly NodeConnectionCoordinator _nodeConnectionCoordinator;
    private readonly DevicePairApprovalCoordinator _devicePairApprovalCoordinator;
    private int _manualLeaseHolders;

    private long _generation;
    private CancellationTokenSource? _operationCts;
    private IGatewayClientLifecycle? _activeLifecycle;
    private string? _activeIdentityPath; // identity directory for the active connection
    private string? _activeGatewayRecordId; // gateway record ID for node credential resolution
    private SshTunnelConfig? _activeSshTunnel;
    private bool _disposed;
    private Task? _disposeTask;
    private bool _gatewayNeedsV2Signature; // remembered across reconnects
    private TelemetryAttempt? _operatorTelemetryAttempt;
    private GatewayConnectionSnapshot _lastTelemetrySnapshot = GatewayConnectionSnapshot.Idle;
    private long _pendingOperatorFailureGeneration;
    private GatewayErrorKind? _pendingOperatorFailureKind;
    private readonly Dictionary<long, AdmissionReceipt> _admissionReceipts = new();
    private readonly HashSet<long> _observedSharedTokenGenerations = new();
    private readonly object _manualSwitchGate = new();
    private TaskCompletionSource? _activeSwitchWait;
    private int _switchesWaitingForLease;
    private TaskCompletionSource<bool>? _pendingSwitchOutcome;
    private GatewayRegistrySnapshot? _unadmittedSharedTokenBaseline;
    private string? _unadmittedSharedTokenCandidateId;
    private string? _unadmittedSharedTokenRecoveryGatewayId;
    private RoleConnectionState? _unadmittedSharedTokenRecoveryState;
    private long _unadmittedSharedTokenEpoch;
    private bool _sharedTokenAttemptInheritsUnadmittedBaseline;
    private bool _unadmittedSharedTokenAdmitted;
    private readonly object _pendingAttemptWriteGate = new();
    private readonly List<PendingAttemptWrite> _pendingAttemptWrites = new();
    private RoleConnectionState? _priorSharedTokenAdmissionState;
    private long _sharedTokenOperatorEpoch;
    private string? _sharedTokenOperatorGatewayId;
    private bool _priorSharedTokenOperatorAdmitted;
    private long _pendingOperatorProtocolGeneration;
    private GatewayProtocolCompatibility _pendingOperatorProtocolCompatibility =
        GatewayProtocolCompatibility.Unknown;
    private long _manualSshRestartGeneration;
    private CancellationTokenSource? _manualSshRestartCts;

    private const string NodeTunnelStartFailedMessage =
        "Node mode is enabled, but the SSH tunnel for node startup could not be started.";

    public event EventHandler<GatewayConnectionSnapshot>? StateChanged;
    public event EventHandler<ConnectionDiagnosticEvent>? DiagnosticEvent;
    public event EventHandler<OperatorClientChangedEventArgs>? OperatorClientChanged;

    public GatewayConnectionManager(
        ICredentialResolver credentialResolver,
        IGatewayClientFactory clientFactory,
        GatewayRegistry registry,
        IOpenClawLogger logger,
        IClock? clock = null,
        IDeviceIdentityStore? identityStore = null,
        INodeConnector? nodeConnector = null,
        Func<bool>? isNodeEnabled = null,
        ConnectionDiagnostics? diagnostics = null,
        ISshTunnelManager? tunnelManager = null,
        Func<GatewayRecord, string, bool>? shouldStartNodeConnection = null,
        Func<TimeSpan, Task>? reconnectDelay = null,
        Func<GatewayRecord, CancellationToken, Task<GatewayEndpointProvenance>>?
            endpointProvenanceProbe = null,
        Func<ISshTunnelManager>? validationTunnelFactory = null,
        TimeSpan? credentialHandoffTimeout = null,
        TimeSpan? manualSshRestartTimeout = null,
        TimeSpan? manualSshRestartCleanupTimeout = null,
        INativeGatewayRuntime? nativeGatewayRuntime = null,
        TimeProvider? credentialHandoffTimeProvider = null)
    {
        _credentialResolver = credentialResolver ?? throw new ArgumentNullException(nameof(credentialResolver));
        _clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _nativeGatewayRuntime = nativeGatewayRuntime;
        _identityStore = identityStore;
        _nodeConnector = nodeConnector;
        _tunnelManager = tunnelManager;
        _isNodeEnabled = isNodeEnabled;
        _clock = clock ?? SystemClock.Instance;
        _shouldStartNodeConnection = shouldStartNodeConnection;
        _reconnectDelay = reconnectDelay ?? Task.Delay;
        _endpointProvenanceProbe = endpointProvenanceProbe;
        _validationTunnelFactory = validationTunnelFactory ?? (() => new SshTunnelService(_logger));
        _credentialHandoffTimeout = credentialHandoffTimeout ?? TimeSpan.FromSeconds(5);
        _credentialHandoffTimeProvider = credentialHandoffTimeProvider ?? TimeProvider.System;
        _manualSshRestartTimeout = manualSshRestartTimeout ?? TimeSpan.FromSeconds(35);
        _manualSshRestartCleanupTimeout =
            manualSshRestartCleanupTimeout ?? TimeSpan.FromSeconds(5);
        if (_credentialHandoffTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(credentialHandoffTimeout));
        if (_manualSshRestartTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(manualSshRestartTimeout));
        if (_manualSshRestartCleanupTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(manualSshRestartCleanupTimeout));
        _diagnostics = diagnostics ?? new ConnectionDiagnostics(clock: clock);
        _diagnostics.EventRecorded += (_, e) => DiagnosticEvent?.Invoke(this, e);
        _bootstrapTokenLifecycle = new BootstrapTokenLifecycle(
            _registry,
            _identityStore,
            this,
            this,
            this,
            this,
            _logger,
            _diagnostics);
        _nodeConnectionCoordinator = new NodeConnectionCoordinator(
            this,
            this,
            this,
            this,
            this,
            _bootstrapTokenLifecycle,
            _credentialResolver,
            _nodeConnector,
            _logger,
            _diagnostics,
            _reconnectDelay,
            ConnectionAttempts,
            ConnectionAttemptDuration);
        _devicePairApprovalCoordinator = new DevicePairApprovalCoordinator(
            _nodeConnectionCoordinator,
            this,
            _logger,
            _diagnostics,
            _reconnectDelay);

        if (_nodeConnector != null)
        {
            _nodeConnector.StatusChanged += OnNodeStatusChanged;
            _nodeConnector.PairingStatusChanged += OnNodePairingStatusChanged;
            _nodeConnector.DeviceTokenReceived += OnNodeDeviceTokenReceived;
            if (_nodeConnector is INodeConnectorTelemetryEvents telemetryEvents)
            {
                telemetryEvents.TransportConnected += OnNodeTransportConnected;
                telemetryEvents.ConnectionFailure += OnNodeConnectionFailure;
                telemetryEvents.ProtocolCompatibilityChanged += OnNodeProtocolCompatibilityChanged;
            }
        }
    }

    // ─── State ───

    public GatewayConnectionSnapshot CurrentSnapshot => _stateMachine.Current;
    public string? ActiveGatewayUrl => _stateMachine.Current.GatewayUrl;
    public IOperatorGatewayClient? OperatorClient => _activeLifecycle?.DataClient;
    /// <summary>Internal access to the concrete client for auto-approve and other manager-internal operations.</summary>
    internal OpenClawGatewayClient? ConcreteOperatorClient => _activeLifecycle?.DataClient;
    public ConnectionDiagnostics Diagnostics => _diagnostics;

    internal async Task<OpenClawGatewayClient> RequireNativeSetupClientAsync(
        GatewayRecord expected, CancellationToken ct, bool allowRuntimeStart = true)
    {
        var client = ConcreteOperatorClient;
        void RequireCurrent()
        {
            var active = _registry.GetActive();
            if (_disposed || client is null || !ReferenceEquals(client, ConcreteOperatorClient) ||
                !client.IsConnectedToGateway || !client.HasHandshakeSnapshot ||
                CurrentSnapshot.GatewayId != expected.Id ||
                CurrentSnapshot.OperatorState != RoleConnectionState.Connected ||
                active?.NativePackageFamilyName is null ||
                GatewayDashboardBinding.Capture(active) != GatewayDashboardBinding.Capture(expected))
                throw new InvalidOperationException("The native Gateway connection is not ready for setup verification.");
        }
        RequireCurrent();
        var authorization = await NativeGatewayEndpointSecurity.AuthorizeAsync(_nativeGatewayRuntime, expected, ct,
            allowStart: allowRuntimeStart);
        RequireCurrent();
        if (!authorization.Allowed)
            throw new InvalidOperationException(authorization.Detail);
        return client!;
    }

    // ─── Lifecycle ───

    public Task ConnectAsync(string? gatewayId = null) => ConnectAsync(gatewayId, CancellationToken.None);

    public Task ConnectAsync(string? gatewayId, CancellationToken cancellationToken) =>
        ConnectWithIntentAsync(gatewayId, cancellationToken, deferRetryableEndpointDenial: false);

    /// <summary>
    /// Unattended startup connect. A Gateway that is still starting is left to the client's reconnect
    /// loop, which proves endpoint ownership before every dial. Interactive callers use ConnectAsync.
    /// </summary>
    public Task ConnectAtStartupAsync(string? gatewayId, CancellationToken cancellationToken = default) =>
        ConnectWithIntentAsync(gatewayId, cancellationToken, deferRetryableEndpointDenial: true);

    private async Task ConnectWithIntentAsync(
        string? gatewayId, CancellationToken cancellationToken, bool deferRetryableEndpointDenial)
    {
        ThrowIfDisposed();
        await _transitionSemaphore.WaitAsync(cancellationToken);
        try
        {
            var targetId = gatewayId ?? _registry.ActiveGatewayId;
            if (targetId is not null)
                SetGatewayConnectionIntent(targetId, shouldBeConnected: true);
            await ConnectCoreAsync(gatewayId, "connect", cancellationToken, deferRetryableEndpointDenial);
        }
        finally
        {
            _transitionSemaphore.Release();
        }
    }

    public async Task ConnectNodeOnlyAsync(string? gatewayId = null)
    {
        ThrowIfDisposed();
        long? preparedGeneration = null;

        await _transitionSemaphore.WaitAsync();
        try
        {
            preparedGeneration = await PrepareNodeOnlyConnectCoreAsync(gatewayId);
        }
        finally
        {
            _transitionSemaphore.Release();
        }

        if (!preparedGeneration.HasValue)
            return;

        var startResult = await _nodeConnectionCoordinator.StartAsync(preparedGeneration.Value);
        if (startResult.Outcome == NodeStartOutcome.Started)
        {
            EmitStateChanged();
        }
        else
        {
            if (Interlocked.Read(ref _generation) != preparedGeneration.Value ||
                _tunnelManager?.IsActive != true)
            {
                return;
            }

            var enteredTransition = await _transitionSemaphore
                .WaitAsync(TimeSpan.FromSeconds(1))
                .ConfigureAwait(false);
            if (!enteredTransition)
            {
                _logger.Warn("[ConnMgr] Timed out waiting to clean up failed node-only tunnel");
                _diagnostics.Record(
                    "tunnel",
                    "Timed out waiting to clean up failed node-only tunnel");
                return;
            }

            try
            {
                if (Interlocked.Read(ref _generation) == preparedGeneration.Value &&
                    _activeLifecycle == null &&
                    _tunnelManager?.IsActive == true)
                {
                    await StopTunnelAfterFailedConnectionAsync("node-only connection failure");
                }
            }
            finally
            {
                _transitionSemaphore.Release();
            }
        }
    }

    /// <summary>Core connect logic. Caller must hold <see cref="_transitionSemaphore"/>.</summary>
    private async Task ConnectCoreAsync(
        string? gatewayId = null,
        string operation = "connect",
        CancellationToken externalCancellationToken = default,
        bool deferRetryableEndpointDenial = false,
        TaskCompletionSource<SetupCodeResult>? admission = null)
    {
            var id = gatewayId ?? _registry.ActiveGatewayId;
            if (id == null)
            {
                _logger.Warn("[ConnMgr] No gateway ID specified and no active gateway");
                return;
            }

            var record = _registry.GetById(id);
            if (record == null)
            {
                _logger.Warn($"[ConnMgr] Gateway {id} not found in registry");
                return;
            }

            if (!_stateMachine.CanTransition(ConnectionTrigger.ConnectRequested))
            {
                _logger.Warn($"[ConnMgr] Cannot connect from state {_stateMachine.Current.OperatorState}");
                return;
            }

            // Cancel any in-flight operation
            var gen = Interlocked.Increment(ref _generation);
            var sharedTokenOperatorEpoch = _sharedTokenOperatorEpoch;
            var sharedTokenOperatorGatewayId = _sharedTokenOperatorGatewayId;
            var newOperationCts = externalCancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(externalCancellationToken)
                : new CancellationTokenSource();
            var oldCts = Interlocked.Exchange(ref _operationCts, newOperationCts);
            oldCts?.Cancel();
            oldCts?.Dispose();

            // Dispose old client
            await DisposeActiveClientAsync();
            await PrepareNativeGatewayTargetAsync(record);
            StartOperatorTelemetryAttempt(operation, gen);

            // Update snapshot with gateway info
            _stateMachine.Current = _stateMachine.Current with
            {
                LifecycleGeneration = gen,
                GatewayId = record.Id,
                GatewayUrl = record.Url,
                GatewayName = record.FriendlyName
            };

            // Per-gateway identity directory — each gateway has its own keypair + tokens
            var perGatewayIdentityDir = _registry.GetIdentityDirectory(record.Id);
            if (!Directory.Exists(perGatewayIdentityDir))
                Directory.CreateDirectory(perGatewayIdentityDir);

            var credentialResolution = _credentialResolver.ResolveOperatorDetailed(record, perGatewayIdentityDir);
            var credential = credentialResolution.Credential;
            if (HasPersistedIdentityFailure(credentialResolution))
            {
                _diagnostics.RecordCredentialResolutionResult(credentialResolution);
                _diagnostics.Record(
                    "identity",
                    "Stored device identity could not be loaded for operator connection",
                    credentialResolution.Detail);
                _stateMachine.TryTransition(ConnectionTrigger.ConnectRequested);
                _stateMachine.SetOperatorCredentialResolution(credentialResolution);
                _stateMachine.TryTransition(
                    ConnectionTrigger.WebSocketError,
                    DeviceIdentityLoadException.RecoveryMessage);
                CompleteOperatorTelemetryAttempt(
                    gen,
                    "failure",
                    ConnectionErrorCategory.InternalError);
                EmitStateChanged();
                return;
            }

            var credentialSelection = _bootstrapTokenLifecycle.SelectOperatorCredential(
                record,
                credentialResolution);
            credentialResolution = credentialSelection.Resolution;
            credential = credentialResolution.Credential;
            _diagnostics.RecordCredentialResolutionResult(credentialResolution);
            _activeIdentityPath = perGatewayIdentityDir;
            _activeGatewayRecordId = record.Id;
            _activeSshTunnel = record.SshTunnel;
            _gatewayNeedsV2Signature = record.IsLocal || record.RequiresV2Signature;
            _bootstrapTokenLifecycle.BeginOperatorConnect(
                new GatewayAttemptStamp(gen, record.Id),
                credentialSelection.UsedBootstrapToken);
            SyncNodeIntentFromSettings();

            if (credential == null)
            {
                _logger.Warn("[ConnMgr] No credential available for gateway");
                // Must go through Connecting → Error since AuthenticationFailed requires Connecting state
                _stateMachine.TryTransition(ConnectionTrigger.ConnectRequested);
                _stateMachine.SetOperatorCredentialResolution(credentialResolution);
                _stateMachine.TryTransition(
                    ConnectionTrigger.AuthenticationFailed,
                    CredentialResolutionFailureFormatter.Format(
                        ConnectionCredentialRole.Operator,
                        credentialResolution));
                CompleteOperatorTelemetryAttempt(
                    gen,
                    "failure",
                    ConnectionErrorCategory.AuthFailure);
                EmitStateChanged();
                return;
            }

            var connectWhenEndpointAuthorized = false;
            var endpointAuthorization = await AuthorizeCredentialForEndpointAsync(
                    record,
                    credential,
                    _operationCts!.Token).ConfigureAwait(false);
            var expectedEndpointOwnership = endpointAuthorization.OwnershipProof;
            if (_disposed ||
                Interlocked.Read(ref _generation) != gen ||
                _operationCts?.IsCancellationRequested != false)
            {
                return;
            }
            if (!endpointAuthorization.Allowed && endpointAuthorization.Retryable && deferRetryableEndpointDenial)
            {
                // A temporary endpoint state (for example the package startup task still starting the
                // Gateway) is handled like a transport failure: the client's reconnect loop re-proves
                // ownership before every attempt and sends credentials only after that succeeds.
                // The client then dials only after that loop's authorization, never before it.
                // Only unattended startup opts in; callers that report their own result fail fast.
                connectWhenEndpointAuthorized = true;
                _diagnostics.Record(
                    "setup",
                    "Deferred operator credential until the endpoint is ready",
                    endpointAuthorization.Detail);
            }
            else if (!endpointAuthorization.Allowed)
            {
                _stateMachine.TryTransition(ConnectionTrigger.ConnectRequested);
                _stateMachine.SetOperatorCredentialResolution(credentialResolution);
                _stateMachine.SetOperatorErrorKind(endpointAuthorization.FailureKind);
                _stateMachine.SetOperatorGatewayMaintenance(
                    endpointAuthorization.Maintenance,
                    endpointAuthorization.RecoveryCapabilities);
                _stateMachine.TryTransition(
                    endpointAuthorization.FailureKind == GatewayErrorKind.Network
                        ? ConnectionTrigger.WebSocketError
                        : ConnectionTrigger.AuthenticationFailed,
                    endpointAuthorization.Detail);
                _diagnostics.Record("setup", "Blocked strong credential before managed-local endpoint ownership was proven", endpointAuthorization.Detail);
                CompleteOperatorTelemetryAttempt(
                    gen,
                    "failure",
                    endpointAuthorization.FailureKind == GatewayErrorKind.Network
                        ? ConnectionErrorCategory.NetworkUnreachable
                        : ConnectionErrorCategory.AuthFailure);
                EmitStateChanged();
                return;
            }

            // Transition to Connecting
            var prevState = _stateMachine.Current.OverallState;
            _stateMachine.TryTransition(ConnectionTrigger.ConnectRequested);
            _stateMachine.SetOperatorCredentialResolution(credentialResolution);
            _diagnostics.RecordStateChange(prevState, _stateMachine.Current.OverallState);
            EmitStateChanged();

            // Create client via factory — use a diagnostic-tee logger so client handshake
            // logs appear in the Connection Status window timeline.
            // When SSH tunnel is configured, start the tunnel and connect to the local URL.
            var connectUrl = record.Url;
            SshTunnelStartResult? startedTunnel = null;
            if (record.SshTunnel != null && _tunnelManager != null)
            {
                var tunnel = record.SshTunnel;
                if (string.IsNullOrWhiteSpace(tunnel.User) || string.IsNullOrWhiteSpace(tunnel.Host) ||
                    tunnel.SshPort is < 1 or > 65535 ||
                    tunnel.RemotePort is < 1 or > 65535 || tunnel.LocalPort is < 1 or > 65535)
                {
                    _logger.Warn("[ConnMgr] SSH tunnel config is incomplete");
                    _diagnostics.Record("tunnel", "SSH tunnel config is incomplete");
                    _stateMachine.TryTransition(ConnectionTrigger.AuthenticationFailed, "SSH tunnel config is incomplete");
                    CompleteOperatorTelemetryAttempt(
                        gen,
                        "failure",
                        ConnectionErrorCategory.SshTunnelFailure);
                    EmitStateChanged();
                    return;
                }
                try
                {
                    startedTunnel = await _tunnelManager
                        .StartOwnedAsync(tunnel, _operationCts!.Token)
                        .ConfigureAwait(false);
                    connectUrl = startedTunnel.Url;
                    var tunnelAuthorization = await AuthorizeCredentialForEndpointAsync(
                        record,
                        credential,
                        _operationCts.Token,
                        requireSshTunnelOwnership: true).ConfigureAwait(false);
                    if (!tunnelAuthorization.Allowed)
                    {
                        _stateMachine.SetOperatorErrorKind(tunnelAuthorization.FailureKind);
                        _stateMachine.TryTransition(
                            tunnelAuthorization.FailureKind == GatewayErrorKind.Network
                                ? ConnectionTrigger.WebSocketError
                                : ConnectionTrigger.AuthenticationFailed,
                            tunnelAuthorization.Detail);
                        await StopOwnedTunnelAfterFailedConnectionAsync(
                            startedTunnel,
                            "SSH tunnel ownership authorization failure");
                        CompleteOperatorTelemetryAttempt(
                            gen,
                            "failure",
                            ConnectionErrorCategory.SshTunnelFailure);
                        EmitStateChanged();
                        return;
                    }
                    expectedEndpointOwnership = tunnelAuthorization.OwnershipProof;
                    _diagnostics.Record("tunnel", $"SSH tunnel started → {connectUrl}");
                }
                catch (Exception ex)
                {
                    _logger.Error($"[ConnMgr] SSH tunnel start failed: {ex.Message}");
                    _diagnostics.Record("tunnel", "SSH tunnel start failed", ex.Message);
                    _stateMachine.TryTransition(ConnectionTrigger.WebSocketError, $"SSH tunnel failed: {ex.Message}");
                    if (startedTunnel is not null)
                    {
                        await StopOwnedTunnelAfterFailedConnectionAsync(
                            startedTunnel,
                            "SSH tunnel startup or authorization failure");
                    }
                    CompleteOperatorTelemetryAttempt(
                        gen,
                        "failure",
                        ConnectionErrorCategory.SshTunnelFailure);
                    EmitStateChanged();
                    return;
                }
            }
            else if (record.SshTunnel != null)
            {
                const string detail =
                    "SSH tunnel manager is unavailable, so credentials were not sent.";
                _diagnostics.Record("tunnel", detail);
                _stateMachine.SetOperatorErrorKind(GatewayErrorKind.Network);
                _stateMachine.TryTransition(ConnectionTrigger.AuthenticationFailed, detail);
                CompleteOperatorTelemetryAttempt(
                    gen,
                    "failure",
                    ConnectionErrorCategory.SshTunnelFailure);
                EmitStateChanged();
                return;
            }
            var diagLogger = new DiagnosticTeeLogger(_logger, _diagnostics);
            IGatewayClientLifecycle lifecycle;
            try
            {
                var httpCredential =
                    InteractiveGatewayCredentialResolver.ResolveForAssistantMediaHttpSurface(
                        record,
                        credential);
                var interactiveHttpToken = string.Empty;
                if (connectWhenEndpointAuthorized)
                {
                    // The endpoint was just denied; reconnect authorization attaches the HTTP
                    // credential once ownership is proven, so do not preflight it under the lock.
                }
                else if (httpCredential is not null)
                {
                    var httpAuthorization = await AuthorizeCredentialForEndpointAsync(
                            record,
                            httpCredential,
                            _operationCts!.Token)
                        .ConfigureAwait(false);
                    if (_disposed ||
                        Interlocked.Read(ref _generation) != gen ||
                        _operationCts?.IsCancellationRequested != false)
                    {
                        return;
                    }
                    if (httpAuthorization.Allowed)
                    {
                        interactiveHttpToken = httpCredential.Token;
                    }
                    else
                    {
                        _diagnostics.Record(
                            "credentials",
                            "Interactive HTTP credential was withheld",
                            httpAuthorization.Detail);
                    }
                }
                else
                {
                    _diagnostics.Record(
                        "credentials",
                        "Interactive HTTP credential was unavailable");
                }

                var clientCredential = credential with
                {
                    InteractiveHttpToken = interactiveHttpToken,
                };
                lifecycle = _clientFactory.Create(
                    connectUrl,
                    clientCredential,
                    perGatewayIdentityDir,
                    diagLogger);
            }
            catch (DeviceIdentityLoadException ex)
            {
                var detail = BuildIdentityFailureDetail(ex);
                _logger.Error($"[ConnMgr] Stored device identity load failed: {detail}");
                _diagnostics.Record(
                    "identity",
                    "Stored device identity could not be loaded",
                    detail);
                _stateMachine.TryTransition(
                    ConnectionTrigger.WebSocketError,
                    DeviceIdentityLoadException.RecoveryMessage);
                if (startedTunnel is not null)
                {
                    await StopOwnedTunnelAfterFailedConnectionAsync(
                        startedTunnel,
                        "operator identity load failure");
                }
                CompleteOperatorTelemetryAttempt(
                    gen,
                    "failure",
                    ConnectionErrorCategory.InternalError);
                EmitStateChanged();
                return;
            }

            var operatorOperationCancellation = _operationCts!.Token;
            async Task<ReconnectAuthorizationResult> AuthorizeLiveCredentialHandoffAsync(
                CancellationToken cancellationToken,
                bool allowRuntimeStart)
            {
                // Clear the assistant-media HTTP credential up front so any
                // in-flight media request never outlives this handoff attempt;
                // it is only restored below once the fresh credential (or its
                // interactive HTTP fallback) is re-authorized for this generation.
                lifecycle.DataClient.SetAssistantMediaAuthToken(null);
                var handoff = await AuthorizeCredentialHandoffAsync(
                        record,
                        credential,
                        expectedEndpointOwnership,
                        () => IsCurrentGatewayAttempt(gen, record.Id) &&
                            IsAutomaticReconnectAllowed(record.Id),
                        operatorOperationCancellation,
                        cancellationToken,
                        "operator",
                        allowRuntimeStart)
                    .ConfigureAwait(false);
                var authorization = handoff.Result;
                if (!authorization.Allowed &&
                    authorization.FailureKind != GatewayErrorKind.Unknown)
                {
                    await RecordOperatorCredentialHandoffFailureAsync(
                            authorization.Detail ?? "Operator credential handoff was not authorized.",
                            authorization.FailureKind,
                            handoff.Maintenance,
                            handoff.RecoveryCapabilities,
                            operatorOperationCancellation,
                            gen,
                            record.Id)
                        .ConfigureAwait(false);
                }

                // The operator decision covers only this record while it stays selected. A registry
                // edit or selection change, even without a new generation, supersedes the handoff.
                bool IsHandoffStillCurrent()
                {
                    if (!IsCurrentGatewayAttempt(gen, record.Id) ||
                        !IsAutomaticReconnectAllowed(record.Id) ||
                        cancellationToken.IsCancellationRequested ||
                        operatorOperationCancellation.IsCancellationRequested ||
                        !string.Equals(_registry.ActiveGatewayId, record.Id, StringComparison.Ordinal))
                    {
                        return false;
                    }
                    var latest = _registry.GetById(record.Id);
                    return latest is not null && IsSameCredentialHandoffRecord(latest, record);
                }

                string? httpTokenToPublish = null;
                if (authorization.Allowed && IsHandoffStillCurrent())
                {
                    var currentRecord = _registry.GetById(record.Id);
                    if (currentRecord is not null && IsSameCredentialHandoffRecord(currentRecord, record))
                    {
                        GatewayCredential? currentHttpFallback = null;
                        if (string.IsNullOrWhiteSpace(currentRecord.OperatorSharedGatewayToken))
                        {
                            currentHttpFallback = _credentialResolver.ResolveOperator(
                                currentRecord,
                                perGatewayIdentityDir);
                        }
                        var reconnectHttpCredential =
                            InteractiveGatewayCredentialResolver.ResolveForAssistantMediaHttpSurface(
                                currentRecord,
                                currentHttpFallback);
                        if (reconnectHttpCredential is null)
                        {
                            _diagnostics.Record(
                                "credentials",
                                "Interactive HTTP credential was unavailable during reconnect");
                        }
                        else
                        {
                            // Native ownership does not depend on the credential, so the HTTP
                            // credential follows the operator inspection instead of a second one.
                            EndpointCredentialAuthorization httpAuthorization;
                            try
                            {
                                httpAuthorization = currentRecord.NativePackageFamilyName is not null
                                    ? EndpointCredentialAuthorization.AllowedResult
                                    : await AuthorizeCredentialForEndpointAsync(
                                            currentRecord,
                                            reconnectHttpCredential,
                                            cancellationToken,
                                            allowRuntimeStart: allowRuntimeStart)
                                        .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                // The supersession check below denies this handoff.
                                httpAuthorization = new(false, GatewayErrorKind.Unknown, string.Empty);
                            }
                            if (httpAuthorization.Allowed)
                            {
                                httpTokenToPublish = reconnectHttpCredential.Token;
                            }
                            else if (IsHandoffStillCurrent())
                            {
                                _diagnostics.Record(
                                    "credentials",
                                    "Interactive HTTP credential was withheld during reconnect",
                                    httpAuthorization.Detail);
                            }
                        }
                    }
                }

                // The HTTP check awaits, so a disconnect, switch, registry edit or cancellation may
                // have superseded this attempt after the operator credential was allowed. Recheck
                // before either credential leaves this method.
                if (authorization.Allowed && !IsHandoffStillCurrent())
                {
                    lifecycle.DataClient.SetAssistantMediaAuthToken(null);
                    return new ReconnectAuthorizationResult(
                        false,
                        GatewayErrorKind.Unknown,
                        "operator connection attempt was superseded.");
                }

                if (httpTokenToPublish is not null)
                    lifecycle.DataClient.SetAssistantMediaAuthToken(httpTokenToPublish);
                return authorization;
            }

            // The handshake runs on an already-open socket, so it may only re-inspect ownership.
            // Starting or waiting for the Gateway happens before the reconnect opens a new socket.
            lifecycle.DataClient.HandshakeAuthorizationAsync = async cancellationToken =>
            {
                var authorization = await AuthorizeLiveCredentialHandoffAsync(
                    cancellationToken, allowRuntimeStart: false).ConfigureAwait(false);
                NoteTerminalSharedTokenDenial(gen, authorization);
                return authorization;
            };
            lifecycle.DataClient.ReconnectAuthorizationAsync = async cancellationToken =>
            {
                var authorization = await AuthorizeLiveCredentialHandoffAsync(
                    cancellationToken, allowRuntimeStart: true).ConfigureAwait(false);
                NoteTerminalSharedTokenDenial(gen, authorization);
                return authorization;
            };
            _activeLifecycle = lifecycle;
            OperatorClientChanged?.Invoke(this, new OperatorClientChangedEventArgs
            {
                OldClient = null,
                NewClient = lifecycle.DataClient,
                GatewayRecordId = record.Id
            });

            // Subscribe to client events with generation and gateway guards.
            var subscribedGatewayId = record.Id;
            lifecycle.StatusChanged += (s, status) =>
            {
                if (!IsCurrentGatewayAttempt(gen, subscribedGatewayId)) return;
                _ = HandleOperatorStatusChangedAsync(status, gen, admission);
            };
            lifecycle.AuthenticationFailed += (s, msg) =>
            {
                if (!IsCurrentGatewayAttempt(gen, subscribedGatewayId)) return;
                var handlerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                PublishSharedTokenAuthReceipt(gen, handlerDone, msg);
                _ = FinishSharedTokenAuthenticationAsync();
                async Task FinishSharedTokenAuthenticationAsync()
                {
                    try
                    {
                        await HandleAuthenticationFailedAsync(
                            msg, new GatewayAttemptStamp(gen, subscribedGatewayId), admission).ConfigureAwait(false);
                    }
                    finally
                    {
                        handlerDone.TrySetResult();
                    }
                }
            };
            lifecycle.DataClient.ConnectionFailure += (s, kind) =>
            {
                if (!IsCurrentGatewayAttempt(gen, subscribedGatewayId)) return;
                if (kind == GatewayErrorKind.Network)
                {
                    RecordOperatorFailureKind(gen, kind);
                    if (!HasRecordedEndpointDenial(gen, GatewayErrorKind.Network))
                        return;
                    SettleSharedTokenAdmission(admission, gen, new SetupCodeResult(
                        SetupCodeOutcome.ConnectionFailed,
                        DescribeSharedTokenEndpointDenial(gen),
                        GatewayCommitted: true,
                        ErrorKind: GatewayErrorKind.Network));
                    return;
                }

                RecordOperatorFailureKind(gen, kind);
                if (kind == GatewayErrorKind.ProtocolMismatch)
                {
                    SettleSharedTokenAdmission(admission, gen, new SetupCodeResult(
                        SetupCodeOutcome.ConnectionFailed,
                        DescribeSharedTokenProtocolMismatch(ReadOperatorProtocolCompatibility(gen)),
                        GatewayCommitted: true,
                        ErrorKind: GatewayErrorKind.ProtocolMismatch));
                }
                else if (kind == GatewayErrorKind.LocalPortConflict)
                {
                    SettleSharedTokenAdmission(admission, gen, new SetupCodeResult(
                        SetupCodeOutcome.ConnectionFailed,
                        DescribeListenerOwnershipFailure(),
                        GatewayCommitted: true,
                        ErrorKind: GatewayErrorKind.LocalPortConflict));
                }
            };
            lifecycle.DataClient.ProtocolCompatibilityChanged += (s, compatibility) =>
            {
                if (!IsCurrentGatewayAttempt(gen, subscribedGatewayId)) return;
                RecordOperatorProtocolCompatibility(gen, compatibility);
            };
            lifecycle.DataClient.TransportConnected += (s, e) =>
            {
                if (!IsCurrentGatewayAttempt(gen, subscribedGatewayId)) return;
                TransitionOperatorTelemetryPhase(gen, OperatorHandshakeSpanName);
            };
            lifecycle.DataClient.HandshakeSucceeded += (s, e) =>
            {
                if (!IsCurrentGatewayAttempt(gen, subscribedGatewayId)) return;
                NoteAdmissionSuccess(gen);
                _ = HandleHandshakeSucceededAsync(gen);
                MarkUnadmittedSharedTokenAdmission(
                    subscribedGatewayId, sharedTokenOperatorEpoch, sharedTokenOperatorGatewayId, RoleConnectionState.Connected);
                admission?.TrySetResult(new(SetupCodeOutcome.Success, GatewayCommitted: true));
                ObserveBackgroundFault(
                    ReconcileGatewayUpdateAsync(lifecycle.DataClient, gen, subscribedGatewayId, operatorOperationCancellation),
                    "[ConnMgr] Could not reconcile the active gateway update");
            };
            lifecycle.DataClient.UpdateRunChanged += (s, update) =>
                ObserveGatewayUpdate(gen, subscribedGatewayId, update);
            lifecycle.DataClient.DeviceTokenReceived += (s, e) =>
            {
                ObserveBackgroundFault(
                    HandleDeviceTokenReceivedAsync(
                        e,
                        new GatewayAttemptStamp(gen, subscribedGatewayId),
                        perGatewayIdentityDir),
                    "[ConnMgr] Device token handler failed");
            };
            lifecycle.DataClient.PairingRequired += (s, requestId) =>
            {
                if (!IsCurrentGatewayAttempt(gen, subscribedGatewayId)) return;
                _ = HandlePairingRequiredAsync(requestId, gen);
                MarkUnadmittedSharedTokenAdmission(
                    subscribedGatewayId, sharedTokenOperatorEpoch, sharedTokenOperatorGatewayId, RoleConnectionState.PairingRequired);
                admission?.TrySetResult(new(SetupCodeOutcome.Success, GatewayCommitted: true));
            };
            lifecycle.DataClient.NodePairListUpdated += (s, list) =>
            {
                if (!IsCurrentGatewayAttempt(gen, subscribedGatewayId)) return;
                _devicePairApprovalCoordinator.HandleNodePairListUpdated(
                    list,
                    new GatewayAttemptStamp(gen, subscribedGatewayId),
                    _nodeConnectionCoordinator.CaptureCurrentAttempt(),
                    _nodeConnector?.NodeDeviceId);
            };
            lifecycle.DataClient.V2SignatureFallback += (s, e) =>
            {
                _ = HandleV2SignatureFallbackAsync(gen, subscribedGatewayId);
            };

            // Local gateways only support v2 signatures — skip the v3 attempt entirely
            // to avoid a spurious "metadata-upgrade" re-pairing triggered by the v3→v2 fallback.
            if (record.IsLocal || record.RequiresV2Signature)
                _gatewayNeedsV2Signature = true;

            // If we already know this gateway needs v2, tell the client upfront
            if (_gatewayNeedsV2Signature)
                lifecycle.DataClient.UseV2Signature = true;

            // Connect (fire and forget — the event handlers will drive state transitions)
            var ct = _operationCts!.Token;
            TransitionOperatorTelemetryPhase(gen, OperatorTransportSpanName);
            _ = Task.Run(async () =>
            {
                try
                {
                    if (connectWhenEndpointAuthorized)
                        await lifecycle.ConnectWhenEndpointAuthorizedAsync();
                    else
                        await lifecycle.ConnectAsync(ct);
                }
                catch (OperationCanceledException) { /* Expected: connect was cancelled. */ }
                catch (Exception ex)
                {
                    _logger.Error($"[ConnMgr] Connect failed: {ex.Message}");
                    CompleteOperatorTelemetryAttempt(
                        gen,
                        "failure",
                        ConnectionErrorCategory.InternalError);
                }
            }, ct);
    }

    /// <summary>
    /// Starts the node role without requiring an operator credential. This is the
    /// durable tray restart path for already-paired Windows nodes whose registry
    /// record only has a persisted NodeDeviceToken.
    /// </summary>
    private async Task<long?> PrepareNodeOnlyConnectCoreAsync(string? gatewayId = null)
    {
        var id = gatewayId ?? _registry.ActiveGatewayId;
        if (id == null)
        {
            _logger.Warn("[ConnMgr] No gateway ID specified and no active gateway for node-only connect");
            return null;
        }

        var record = _registry.GetById(id);
        if (record == null)
        {
            _logger.Warn($"[ConnMgr] Gateway {id} not found in registry for node-only connect");
            return null;
        }

        var perGatewayIdentityDir = _registry.GetIdentityDirectory(record.Id);
        if (!Directory.Exists(perGatewayIdentityDir))
            Directory.CreateDirectory(perGatewayIdentityDir);

        // Same-gateway node reapproval reconnects keep a live or still-handshaking operator alive
        // so it can request the post-handshake node.list; all other paths reset lifecycle/tunnel state.
        var preservesOperatorConnection =
            _activeLifecycle != null &&
            _stateMachine.Current.OperatorState is RoleConnectionState.Connected or RoleConnectionState.Connecting &&
            string.Equals(_activeGatewayRecordId, record.Id, StringComparison.Ordinal) &&
            string.Equals(_stateMachine.Current.GatewayUrl, record.Url, StringComparison.Ordinal) &&
            Equals(_activeSshTunnel, record.SshTunnel);
        var gen = Interlocked.Read(ref _generation);
        if (!preservesOperatorConnection)
        {
            gen = Interlocked.Increment(ref _generation);
            var oldCts = Interlocked.Exchange(ref _operationCts, new CancellationTokenSource());
            oldCts?.Cancel();
            oldCts?.Dispose();

            await DisposeActiveClientAsync();
        }

        await PrepareNativeGatewayTargetAsync(record);
        _activeIdentityPath = perGatewayIdentityDir;
        _activeGatewayRecordId = record.Id;
        _activeSshTunnel = record.SshTunnel;
        _gatewayNeedsV2Signature = record.IsLocal || record.RequiresV2Signature;
        _stateMachine.Current = _stateMachine.Current with
        {
            LifecycleGeneration = gen,
            GatewayId = record.Id,
            GatewayUrl = record.Url,
            GatewayName = record.FriendlyName
        };
        _stateMachine.SetNodeEnabled(true);
        _stateMachine.StartNodeConnecting();
        _stateMachine.SetNodeCredentialSource(null);

        var nodeCredentialResolution = _credentialResolver.ResolveNodeDetailed(record, perGatewayIdentityDir);
        var nodeCredential = nodeCredentialResolution.Credential;
        if (HasPersistedIdentityFailure(nodeCredentialResolution))
        {
            _diagnostics.RecordCredentialResolutionResult(nodeCredentialResolution);
            _diagnostics.Record(
                "identity",
                "Stored device identity could not be loaded for node-only connection",
                nodeCredentialResolution.Detail);
            _stateMachine.SetNodeCredentialResolution(nodeCredentialResolution);
            _stateMachine.BlockNodeStart(
                DeviceIdentityLoadException.RecoveryMessage,
                preserveCredentialResolution: true);
            EmitStateChanged();
            _nodeConnectionCoordinator.RecordPreflightTelemetryFailure(
                ConnectionErrorCategory.InternalError);
            return null;
        }
        if (nodeCredential == null)
        {
            _logger.Warn("[ConnMgr] No node credential available for node-only connect");
            _diagnostics.RecordCredentialResolutionResult(nodeCredentialResolution);
            _stateMachine.SetNodeCredentialResolution(nodeCredentialResolution);
            _stateMachine.BlockNodeStart(
                CredentialResolutionFailureFormatter.Format(
                    ConnectionCredentialRole.Node,
                    nodeCredentialResolution),
                preserveCredentialResolution: true);
            EmitStateChanged();
            _nodeConnectionCoordinator.RecordPreflightTelemetryFailure(
                ConnectionErrorCategory.AuthFailure);
            return null;
        }

        var nodeEndpointAuthorization = await AuthorizeCredentialForEndpointAsync(
                record,
                nodeCredential,
                _operationCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
        if (_disposed ||
            Interlocked.Read(ref _generation) != gen ||
            _operationCts?.IsCancellationRequested != false)
        {
            return null;
        }
        if (!nodeEndpointAuthorization.Allowed)
        {
            if (record.NativePackageFamilyName is not null)
                _stateMachine.SetNodeErrorKind(nodeEndpointAuthorization.FailureKind);
            _diagnostics.Record("setup", "Blocked node credential before managed-local endpoint ownership was proven", nodeEndpointAuthorization.Detail);
            _stateMachine.SetNodeCredentialResolution(nodeCredentialResolution);
            _stateMachine.BlockNodeStart(nodeEndpointAuthorization.Detail, preserveCredentialResolution: true);
            EmitStateChanged();
            _nodeConnectionCoordinator.RecordPreflightTelemetryFailure(
                ConnectionErrorCategory.AuthFailure);
            return null;
        }

        _diagnostics.RecordCredentialResolutionResult(nodeCredentialResolution);
        if (!preservesOperatorConnection)
            _stateMachine.SetOperatorCredentialSource(null);
        _diagnostics.Record("node", $"Starting node-only connection to {record.Url}",
            $"Credential source: {nodeCredential.Source}");

        SshTunnelStartResult? startedTunnel = null;
        if (!preservesOperatorConnection && record.SshTunnel is not null)
        {
            startedTunnel = await TryStartTunnelForNodeOnlyAsync(record);
            if (startedTunnel is null)
            {
                _stateMachine.SetNodeCredentialResolution(nodeCredentialResolution);
                _stateMachine.BlockNodeStart(NodeTunnelStartFailedMessage, preserveCredentialResolution: true);
                EmitStateChanged();
                _nodeConnectionCoordinator.RecordPreflightTelemetryFailure(
                    ConnectionErrorCategory.SshTunnelFailure);
                return null;
            }
        }

        if (record.SshTunnel is not null)
        {
            var tunnelAuthorization = await AuthorizeCredentialForEndpointAsync(
                record,
                nodeCredential,
                _operationCts?.Token ?? CancellationToken.None,
                requireSshTunnelOwnership: true).ConfigureAwait(false);
            if (!tunnelAuthorization.Allowed)
            {
                if (!preservesOperatorConnection)
                {
                    await StopOwnedTunnelAfterFailedConnectionAsync(
                        startedTunnel!,
                        "node-only ownership proof failure");
                }

                _stateMachine.SetNodeCredentialResolution(nodeCredentialResolution);
                _stateMachine.BlockNodeStart(
                    tunnelAuthorization.Detail,
                    preserveCredentialResolution: true);
                EmitStateChanged();
                _nodeConnectionCoordinator.RecordPreflightTelemetryFailure(
                    ConnectionErrorCategory.AuthFailure);
                return null;
            }
        }

        return Interlocked.Read(ref _generation) == gen ? gen : null;
    }

    private async Task<SshTunnelStartResult?> TryStartTunnelForNodeOnlyAsync(
        GatewayRecord record)
    {
        if (record.SshTunnel == null)
            return null;

        if (_tunnelManager == null)
        {
            _diagnostics.Record("tunnel", "No tunnel manager available for node-only SSH connection");
            return null;
        }

        var tunnel = record.SshTunnel;
        if (string.IsNullOrWhiteSpace(tunnel.User) ||
            string.IsNullOrWhiteSpace(tunnel.Host) ||
            tunnel.RemotePort is < 1 or > 65535 ||
            tunnel.LocalPort is < 1 or > 65535)
        {
            _logger.Warn("[ConnMgr] SSH tunnel config is incomplete for node-only connect");
            _diagnostics.Record("tunnel", "SSH tunnel config is incomplete for node-only connect");
            return null;
        }

        try
        {
            var startedTunnel = await _tunnelManager
                .StartOwnedAsync(tunnel, _operationCts!.Token)
                .ConfigureAwait(false);
            _diagnostics.Record(
                "tunnel",
                $"SSH tunnel started for node-only connect → {startedTunnel.Url}");
            return startedTunnel;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Error($"[ConnMgr] SSH tunnel start failed for node-only connect: {ex.Message}");
            _diagnostics.Record("tunnel", "SSH tunnel start failed for node-only connect", ex.Message);
            return null;
        }
    }

    private async Task StopOwnedTunnelAfterFailedConnectionAsync(
        SshTunnelStartResult startedTunnel,
        string operation)
    {
        if (_tunnelManager is null)
            return;

        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            if (await _tunnelManager.StopIfOwnedAsync(
                    startedTunnel.Config,
                    startedTunnel.OwnershipGeneration,
                    stopCts.Token).ConfigureAwait(false))
            {
                _diagnostics.Record("tunnel", $"SSH tunnel stopped after {operation}");
            }
        }
        catch (OperationCanceledException)
        {
            _logger.Warn($"[ConnMgr] Tunnel stop timed out after {operation}");
        }
        catch (Exception ex)
        {
            _logger.Warn($"[ConnMgr] Tunnel stop failed after {operation}: {ex.Message}");
        }
    }

    private async Task StopTunnelAfterFailedConnectionAsync(string operation)
    {
        if (_tunnelManager?.IsActive != true)
            return;

        try
        {
            var stopTask = _tunnelManager.StopAsync();
            if (await Task.WhenAny(stopTask, Task.Delay(TimeSpan.FromSeconds(5))) != stopTask)
            {
                _logger.Warn($"[ConnMgr] Tunnel stop timed out after {operation}");
                return;
            }

            await stopTask;
            _diagnostics.Record("tunnel", $"SSH tunnel stopped after {operation}");
        }
        catch (Exception ex)
        {
            _logger.Warn($"[ConnMgr] Tunnel stop failed after {operation}: {ex.Message}");
            _diagnostics.Record("tunnel", $"SSH tunnel stop failed after {operation}", ex.Message);
        }
    }

    /// <summary>Disconnects only if an observation from CurrentSnapshot still identifies the published connection.</summary>
    public async Task<bool> DisconnectIfCurrentAsync(GatewayConnectionSnapshot expected)
    {
        ThrowIfDisposed();
        await _transitionSemaphore.WaitAsync();
        try
        {
            var current = CurrentSnapshot;
            // Compare published contexts, not an attempt counter that may have
            // advanced before teardown failed without publishing a replacement.
            if (current.LifecycleGeneration != expected.LifecycleGeneration ||
                !string.Equals(current.GatewayId, expected.GatewayId, StringComparison.Ordinal) ||
                !string.Equals(current.GatewayUrl, expected.GatewayUrl, StringComparison.Ordinal))
                return false;
            await DisconnectCoreAsync();
            return true;
        }
        finally { _transitionSemaphore.Release(); }
    }

    public async Task DisconnectAsync()
    {
        ThrowIfDisposed();
        await _transitionSemaphore.WaitAsync();
        try
        {
            await DisconnectCoreAsync(stopNativeGateway: true);
        }
        finally
        {
            _transitionSemaphore.Release();
        }
    }

    public async Task DisconnectByUserAsync(string? gatewayId = null)
    {
        ThrowIfDisposed();
        await _transitionSemaphore.WaitAsync();
        try
        {
            var targetGatewayId = gatewayId ?? _registry.ActiveGatewayId;
            if (targetGatewayId is not null)
                SetGatewayConnectionIntent(targetGatewayId, shouldBeConnected: false);

            // Saved-row removal has already cleared the registry's active id. Pin teardown
            // to its live owner so a queued switch cannot disconnect the replacement.
            // A failed connect/stop can retain runtime or published state without a client.
            var ownedGatewayId = _activeGatewayRecordId ?? _nativeGatewayRecord?.Id
                ?? _stateMachine.Current.GatewayId;
            if (gatewayId is not null &&
                !string.Equals(ownedGatewayId, gatewayId, StringComparison.Ordinal))
                return;

            await DisconnectCoreAsync(stopNativeGateway: true);
        }
        finally
        {
            _transitionSemaphore.Release();
        }
    }

    /// <summary>Core disconnect logic. Caller must hold <see cref="_transitionSemaphore"/>.</summary>
    private async Task DisconnectCoreAsync(bool stopNativeGateway = false)
    {
        CancelOperatorTelemetryAttempt("canceled", ConnectionErrorCategory.Cancelled);
        var generation = Interlocked.Increment(ref _generation);
        _nodeConnectionCoordinator.CancelTelemetry(
            "canceled",
            ConnectionErrorCategory.Cancelled);
        var oldCts = Interlocked.Exchange(ref _operationCts, null);
        oldCts?.Cancel();
        oldCts?.Dispose();

        var prev = _stateMachine.Current.OverallState;
        await DisposeActiveClientAsync();
        if (stopNativeGateway ||
            (_nativeGatewayRecord is not null &&
             !string.Equals(_nativeGatewayRecord.Id, _registry.ActiveGatewayId, StringComparison.Ordinal)))
        {
            await StopNativeGatewayAsync();
        }
        SyncNodeIntentFromSettings();
        _stateMachine.TryTransition(ConnectionTrigger.DisconnectRequested);
        _stateMachine.Current = _stateMachine.Current with { LifecycleGeneration = generation };
        _diagnostics.RecordStateChange(prev, _stateMachine.Current.OverallState);
        EmitStateChanged();
    }

    public async Task ReconnectAsync()
    {
        ThrowIfDisposed();
        await _transitionSemaphore.WaitAsync();
        try
        {
            var gatewayId = _registry.ActiveGatewayId;
            if (gatewayId is not null)
                SetGatewayConnectionIntent(gatewayId, shouldBeConnected: true);
            await DisconnectCoreAsync();
            await ConnectCoreAsync(operation: "reconnect");
        }
        finally
        {
            _transitionSemaphore.Release();
        }
    }

    /// <summary>
    /// Reconnects the active gateway ONLY if <paramref name="gatewayId"/> is still the active
    /// gateway, and honors cancellation. Used by managed-local auto-repair so a gateway switch
    /// during a repair cannot disrupt the newly selected gateway, and so a shutdown-cancelled
    /// repair does not drive a reconnect into a disposing manager. Returns true if it reconnected,
    /// false if the active gateway changed (no-op).
    /// </summary>
    public async Task<bool> ReconnectIfCurrentAsync(string gatewayId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _transitionSemaphore.WaitAsync(cancellationToken);
        try
        {
            return await ReconnectIfCurrentCoreAsync(gatewayId, cancellationToken);
        }
        finally
        {
            _transitionSemaphore.Release();
        }
    }

    /// <summary>Caller must hold <see cref="_transitionSemaphore"/>.</summary>
    private async Task<bool> ReconnectIfCurrentCoreAsync(
        string gatewayId,
        CancellationToken cancellationToken)
    {
        if (!IsAutomaticReconnectAllowed(gatewayId))
            return false;

        if (!string.Equals(_registry.ActiveGatewayId, gatewayId, StringComparison.Ordinal))
            return false;

        cancellationToken.ThrowIfCancellationRequested();
        await DisconnectCoreAsync();
        cancellationToken.ThrowIfCancellationRequested();

        // Registry writes can occur outside the transition semaphore.
        if (!string.Equals(_registry.ActiveGatewayId, gatewayId, StringComparison.Ordinal))
            return false;
        if (!IsAutomaticReconnectAllowed(gatewayId))
            return false;

        await ConnectCoreAsync(gatewayId, operation: "reconnect");

        // Credential failure or record removal must not look like a launched reconnect to auto-repair.
        return _stateMachine.Current.OperatorState is not RoleConnectionState.Error
            && _registry.GetById(gatewayId) is not null
            && string.Equals(_registry.ActiveGatewayId, gatewayId, StringComparison.Ordinal);
    }

    public async Task<bool> RecoverSshTunnelAsync(SshTunnelExit tunnelExit)
    {
        ThrowIfDisposed();
        await _transitionSemaphore.WaitAsync();
        try
        {
            var activeGateway = _registry.GetActive();
            if (tunnelExit.Owner != SshTunnelOwner.GatewayConnectionManager ||
                activeGateway?.SshTunnel != tunnelExit.Tunnel ||
                !IsAutomaticReconnectAllowed(activeGateway.Id) ||
                _tunnelManager?.IsRestartPending(tunnelExit) != true)
            {
                return false;
            }

            // DisconnectCoreAsync retires the gateway clients but deliberately leaves the
            // tunnel alone. Keep its generation token valid until ConnectCoreAsync replaces
            // the failed process, while preventing a delayed callback from reviving an old gateway.
            await DisconnectCoreAsync();

            var currentGateway = _registry.GetActive();
            if (currentGateway?.Id != activeGateway.Id ||
                currentGateway.SshTunnel != tunnelExit.Tunnel ||
                !IsAutomaticReconnectAllowed(activeGateway.Id) ||
                _tunnelManager?.IsRestartPending(tunnelExit) != true)
            {
                return false;
            }

            await ConnectCoreAsync(activeGateway.Id, "reconnect");
            return _stateMachine.Current.OperatorState is not RoleConnectionState.Error
                && _registry.GetById(activeGateway.Id) is not null
                && _tunnelManager?.IsActive == true
                && string.Equals(_registry.ActiveGatewayId, activeGateway.Id, StringComparison.Ordinal);
        }
        finally
        {
            _transitionSemaphore.Release();
        }
    }

    public async Task<bool> RestartSshTunnelAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var restartGeneration = Interlocked.Increment(ref _manualSshRestartGeneration);
        using var restartCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        restartCts.CancelAfter(_manualSshRestartTimeout);
        var previousRestartCts = Interlocked.Exchange(ref _manualSshRestartCts, restartCts);
        try { previousRestartCts?.Cancel(); }
        catch (ObjectDisposedException) { }

        EventHandler<GatewayConnectionSnapshot>? stateHandler = null;
        TaskCompletionSource<bool>? handshakeCompletion = null;
        long connectionGeneration = 0;
        long tunnelGeneration = 0;
        IGatewayClientLifecycle? lifecycle = null;
        GatewayRecord? expectedGatewayRecord = null;
        string? gatewayId = null;
        SshTunnelConfig? tunnelConfig = null;
        SshTunnelConfig? ownedTunnelConfig = null;
        var succeeded = false;

        try
        {
            await _transitionSemaphore.WaitAsync(restartCts.Token).ConfigureAwait(false);
            try
            {
                if (restartGeneration != Interlocked.Read(ref _manualSshRestartGeneration))
                    return false;

                var activeRecord = _registry.GetActive();
                expectedGatewayRecord = activeRecord;
                gatewayId = activeRecord?.Id;
                tunnelConfig = activeRecord?.SshTunnel;
                if (activeRecord is null ||
                    tunnelConfig is null ||
                    _tunnelManager is null)
                {
                    return false;
                }
                ownedTunnelConfig = tunnelConfig with
                {
                    User = tunnelConfig.User.Trim(),
                    Host = tunnelConfig.Host.Trim(),
                };

                var previousTunnelGeneration = _tunnelManager.OwnershipGeneration;
                var previousTunnelWasActive = _tunnelManager.IsActive;
                var previousTunnelConfig = _tunnelManager.ActiveConfig;
                if (previousTunnelWasActive && previousTunnelConfig is null)
                    return false;

                if (previousTunnelWasActive)
                {
                    var stopped = await _tunnelManager.StopIfOwnedAsync(
                            previousTunnelConfig!,
                            previousTunnelGeneration,
                            restartCts.Token)
                        .ConfigureAwait(false);
                    if (!stopped)
                        return false;
                }
                else if (_tunnelManager.IsActive)
                {
                    return false;
                }

                var stoppedTunnelGeneration = _tunnelManager.OwnershipGeneration;
                SetGatewayConnectionIntent(activeRecord.Id, shouldBeConnected: true);
                await DisconnectCoreAsync().ConfigureAwait(false);
                if (restartGeneration != Interlocked.Read(ref _manualSshRestartGeneration) ||
                    !IsCurrentSshRegistryRecord(activeRecord) ||
                    _tunnelManager.OwnershipGeneration != stoppedTunnelGeneration)
                {
                    return false;
                }

                try
                {
                    await ConnectCoreAsync(
                            activeRecord.Id,
                            operation: "reconnect",
                            restartCts.Token)
                        .ConfigureAwait(false);
                }
                finally
                {
                    connectionGeneration = Interlocked.Read(ref _generation);
                    lifecycle = _activeLifecycle;
                    tunnelGeneration = _tunnelManager.OwnershipGeneration;
                }
                if (lifecycle is null ||
                    !IsCurrentGatewayAttempt(connectionGeneration, activeRecord.Id) ||
                    !_tunnelManager.IsActive ||
                    _tunnelManager.ActiveConfig != ownedTunnelConfig)
                {
                    return false;
                }

                handshakeCompletion = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                stateHandler = (_, snapshot) =>
                {
                    if (restartGeneration != Interlocked.Read(ref _manualSshRestartGeneration) ||
                        connectionGeneration != Interlocked.Read(ref _generation) ||
                        !ReferenceEquals(lifecycle, _activeLifecycle))
                    {
                        handshakeCompletion.TrySetResult(false);
                        return;
                    }

                    if (snapshot.OperatorState == RoleConnectionState.Connected)
                        handshakeCompletion.TrySetResult(true);
                    else if (snapshot.OperatorState is RoleConnectionState.Error
                        or RoleConnectionState.PairingRequired)
                        handshakeCompletion.TrySetResult(false);
                };
                StateChanged += stateHandler;
                if (_stateMachine.Current.OperatorState == RoleConnectionState.Connected)
                    handshakeCompletion.TrySetResult(true);
                else if (_stateMachine.Current.OperatorState is RoleConnectionState.Error
                    or RoleConnectionState.PairingRequired)
                    handshakeCompletion.TrySetResult(false);
            }
            finally
            {
                _transitionSemaphore.Release();
            }

            if (handshakeCompletion is null ||
                !await handshakeCompletion.Task.WaitAsync(restartCts.Token).ConfigureAwait(false))
            {
                return false;
            }

            await _transitionSemaphore.WaitAsync(restartCts.Token).ConfigureAwait(false);
            try
            {
                var activeRecordId = _registry.ActiveGatewayId;
                if (restartGeneration != Interlocked.Read(ref _manualSshRestartGeneration) ||
                    connectionGeneration != Interlocked.Read(ref _generation) ||
                    !ReferenceEquals(lifecycle, _activeLifecycle) ||
                    _stateMachine.Current.OperatorState != RoleConnectionState.Connected ||
                    !lifecycle.DataClient.IsConnectedToGateway ||
                    gatewayId is null ||
                    activeRecordId is null ||
                    !string.Equals(activeRecordId, gatewayId, StringComparison.Ordinal) ||
                    expectedGatewayRecord is null ||
                    tunnelConfig is null ||
                    ownedTunnelConfig is null ||
                    !IsCurrentSshRegistryRecord(expectedGatewayRecord) ||
                    _tunnelManager is null ||
                    !_tunnelManager.IsActive ||
                    _tunnelManager.OwnershipGeneration != tunnelGeneration ||
                    _tunnelManager.ActiveConfig != ownedTunnelConfig)
                {
                    return false;
                }

                succeeded = await _tunnelManager.IsOwnedListenerReadyAsync(
                        tunnelConfig,
                        tunnelConfig.LocalPort,
                        restartCts.Token)
                    .ConfigureAwait(false);
                succeeded = succeeded &&
                    restartGeneration == Interlocked.Read(ref _manualSshRestartGeneration) &&
                    connectionGeneration == Interlocked.Read(ref _generation) &&
                    ReferenceEquals(lifecycle, _activeLifecycle) &&
                    _stateMachine.Current.OperatorState == RoleConnectionState.Connected &&
                    lifecycle.DataClient.IsConnectedToGateway &&
                    _tunnelManager.OwnershipGeneration == tunnelGeneration &&
                    _tunnelManager.ActiveConfig == ownedTunnelConfig &&
                    IsCurrentSshRegistryRecord(expectedGatewayRecord);
                return succeeded;
            }
            finally
            {
                _transitionSemaphore.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (stateHandler is not null)
                StateChanged -= stateHandler;

            if (!succeeded)
            {
                await CleanupManualSshRestartAsync(
                        restartGeneration,
                        connectionGeneration,
                        lifecycle,
                        tunnelGeneration,
                        tunnelConfig)
                    .ConfigureAwait(false);
            }

            Interlocked.CompareExchange(ref _manualSshRestartCts, null, restartCts);
        }
    }

    private bool IsCurrentSshRegistryRecord(GatewayRecord expectedRecord)
    {
        var currentRecord = _registry.GetById(expectedRecord.Id);
        return currentRecord is not null &&
            string.Equals(_registry.ActiveGatewayId, expectedRecord.Id, StringComparison.Ordinal) &&
            IsSameCredentialHandoffRecord(currentRecord, expectedRecord);
    }

    private async Task CleanupManualSshRestartAsync(
        long restartGeneration,
        long connectionGeneration,
        IGatewayClientLifecycle? lifecycle,
        long tunnelGeneration,
        SshTunnelConfig? tunnelConfig)
    {
        if (restartGeneration != Interlocked.Read(ref _manualSshRestartGeneration) ||
            connectionGeneration == 0)
            return;

        using var cleanupCts = new CancellationTokenSource(_manualSshRestartCleanupTimeout);
        try
        {
            await _transitionSemaphore.WaitAsync(cleanupCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.Warn("[ConnMgr] Timed out waiting to clean up a failed manual SSH restart.");
            return;
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            return;
        }
        try
        {
            if (restartGeneration != Interlocked.Read(ref _manualSshRestartGeneration) ||
                connectionGeneration != Interlocked.Read(ref _generation) ||
                !ReferenceEquals(lifecycle, _activeLifecycle))
            {
                return;
            }

            await DisconnectCoreAsync().ConfigureAwait(false);
            if (tunnelConfig is not null && _tunnelManager is not null)
            {
                await _tunnelManager.StopIfOwnedAsync(
                        tunnelConfig,
                        tunnelGeneration,
                        cleanupCts.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cleanupCts.IsCancellationRequested)
        {
            _logger.Warn("[ConnMgr] Timed out cleaning up a failed manual SSH restart.");
        }
        finally
        {
            _transitionSemaphore.Release();
        }
    }

    public void SetGatewayConnectionIntent(string gatewayId, bool shouldBeConnected)
    {
        if (string.IsNullOrWhiteSpace(gatewayId))
            return;

        lock (_connectionIntentLock)
        {
            if (shouldBeConnected)
                _userDisconnectedGatewayIds.Remove(gatewayId);
            else
                _userDisconnectedGatewayIds.Add(gatewayId);
        }
    }

    public bool IsAutomaticReconnectAllowed(string gatewayId)
    {
        if (string.IsNullOrWhiteSpace(gatewayId))
            return false;
        lock (_connectionIntentLock)
        {
            return !_userDisconnectedGatewayIds.Contains(gatewayId);
        }
    }

    public Task<NativeGatewayPassiveStatus?> GetNativeGatewayRecoveryStatusAsync(
        string gatewayId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var current = _stateMachine.Current;
        if (_disposed || string.IsNullOrWhiteSpace(gatewayId) ||
            _registry.ActiveGatewayId != gatewayId || current.GatewayId != gatewayId ||
            current.GatewayMaintenance is null ||
            current.GatewayRecoveryCapabilities is not { SupportsPassiveStatus: true } capabilities ||
            _nativeGatewayRuntime is not INativeGatewayRecoveryRuntime recoveryRuntime ||
            _registry.GetById(gatewayId) is not { NativeRuntimeContract: NativeGatewayPackageClient.IsolatedContract } record)
            return Task.FromResult<NativeGatewayPassiveStatus?>(null);

        return recoveryRuntime.GetRecoveryStatusAsync(record, capabilities, cancellationToken);
    }

    public bool IsAutomaticGatewayRepairAllowed(string gatewayId)
    {
        if (string.IsNullOrWhiteSpace(gatewayId))
            return false;

        lock (_connectionIntentLock)
        {
            return !_userDisconnectedGatewayIds.Contains(gatewayId) &&
                !IsGatewayUpdateRestartPendingLocked(gatewayId);
        }
    }

    private bool IsGatewayUpdateRestartPendingLocked(string gatewayId) =>
        _gatewayUpdateRuns.TryGetValue(gatewayId, out var entry) &&
        entry.Run.IsRunning &&
        _clock.UtcNow - entry.ObservedAt < GatewayUpdateRestartWindow;

    private void ObserveGatewayUpdate(long generation, string gatewayId, GatewayUpdateRunObservation update)
    {
        lock (_connectionIntentLock)
        {
            if (!IsCurrentGatewayAttempt(generation, gatewayId))
                return;

            if (_gatewayUpdateRuns.TryGetValue(gatewayId, out var entry))
            {
                var previous = entry.Run;
                if (update.UpdatedAtMs < previous.UpdatedAtMs ||
                    (!update.IsRunning && update.RunId != previous.RunId) ||
                    (update.RunId == previous.RunId && update.IsRunning &&
                     (!previous.IsRunning || update.UpdatedAtMs is null)))
                    return;
            }

            _gatewayUpdateRuns[gatewayId] = (update, _clock.UtcNow);
        }
    }

    /// <summary>
    /// Runs after each handshake. The Gateway is back, so the planned-restart state survives only
    /// when its receipt still reports the same run as running. A missing method or scope, a failed
    /// lookup or an unknown run clears it, so a later outage takes the crash path.
    /// </summary>
    private async Task ReconcileGatewayUpdateAsync(
        OpenClawGatewayClient client, long generation, string gatewayId, CancellationToken cancellationToken)
    {
        const string method = "update.runs.get";
        const int maxAttempts = 3;
        var requestBudget = TimeSpan.FromSeconds(5);
        GatewayUpdateRunObservation? active;
        lock (_connectionIntentLock)
        {
            active = _gatewayUpdateRuns.TryGetValue(gatewayId, out var entry) && entry.Run.IsRunning
                ? entry.Run
                : null;
        }

        if (active is null || client.SessionMutationConnectionEpoch is not { } epoch)
            return;

        var receipt = active with { IsRunning = false };
        var canQuery = client.AdvertisedServerMethods.Contains(method, StringComparer.Ordinal) &&
            client.GrantedOperatorScopes.Contains("operator.admin", StringComparer.Ordinal);
        for (var attempt = 1; canQuery && attempt <= maxAttempts; attempt++)
        {
            if (cancellationToken.IsCancellationRequested ||
                client.SessionMutationConnectionEpoch != epoch ||
                !IsCurrentGatewayAttempt(generation, gatewayId))
                return;

            JsonElement response;
            try
            {
                response = await client.SendBoundedRequestOnConnectionAsync(
                    method, new { runId = active.RunId }, epoch, requestBudget, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < maxAttempts &&
                !cancellationToken.IsCancellationRequested &&
                (ex is GatewayRequestNotSentException or GatewayRequestOutcomeUnknownException ||
                 GatewayRequestErrors.Code(ex) == "UNAVAILABLE"))
            {
                await _reconnectDelay(TimeSpan.FromMilliseconds(250 * attempt))
                    .WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.Warn($"[ConnMgr] Could not read the gateway update receipt: {ex.Message}");
                break;
            }

            if (response.ValueKind == JsonValueKind.Object &&
                response.TryGetProperty("run", out var run) &&
                GatewayUpdateRunObservation.Parse(run) is { } parsed &&
                parsed.RunId == active.RunId)
                receipt = parsed;
            break;
        }

        if (!cancellationToken.IsCancellationRequested && client.SessionMutationConnectionEpoch == epoch)
            ObserveGatewayUpdate(generation, gatewayId, receipt);
    }

    /// <summary>
    /// True while a user-initiated gateway lifecycle action (manual WSL start/stop/restart) is in
    /// progress. Managed-local auto-repair observes this to suppress STARTING a new repair.
    /// </summary>
    public bool IsManualGatewayLifecycleInProgress => Volatile.Read(ref _manualLeaseHolders) > 0;

    /// <summary>
    /// Acquires the shared gateway-lifecycle lease for a user-initiated manual WSL operation, awaiting
    /// it so the manual op is MUTUALLY EXCLUSIVE with an in-flight auto-repair distro restart (whose
    /// host-side terminate could otherwise kill the manual op's freshly booted VM). Also marks a manual
    /// holder so the monitor additionally suppresses starting new repairs. Dispose releases the lease.
    /// </summary>
    private int _callersWaitingForTransitionLock;

    private async Task WaitForTransitionLockAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _callersWaitingForTransitionLock);
        try
        {
            await _transitionSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _callersWaitingForTransitionLock);
        }
    }

    public async Task<IDisposable> BeginManualGatewayLifecycleOperationAsync(CancellationToken cancellationToken = default)
    {
        await _gatewayLifecycleLease.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _manualLeaseHolders);
        return new LeaseScope(this, isManual: true);
    }

    /// <summary>
    /// Non-blocking attempt to acquire the shared gateway-lifecycle lease for an automatic repair's
    /// destructive restart. Returns null if a manual (or another) operation holds it, so the coordinator
    /// aborts instead of running a concurrent restart. Dispose releases the lease.
    /// </summary>
    public IDisposable? TryAcquireGatewayLifecycleLease()
        => _gatewayLifecycleLease.Wait(0) ? new LeaseScope(this, isManual: false) : null;

    private void ReleaseGatewayLifecycleLease(bool isManual)
    {
        if (isManual)
            Interlocked.Decrement(ref _manualLeaseHolders);

        // Guard against a shutdown dispose-race: the manager may dispose the lease while a manual op
        // still holds a scope, so releasing here can hit a disposed semaphore. The manual-holder count
        // is already decremented above, so the monitor cannot get stuck-suppressed.
        // slopwatch-ignore: SW003 Shutdown dispose-race is expected; the count is already corrected and no caller state improves by surfacing it.
        try { _gatewayLifecycleLease.Release(); }
        catch (ObjectDisposedException) { }
        catch (SemaphoreFullException) { }
    }

    private sealed class LeaseScope(GatewayConnectionManager owner, bool isManual) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.ReleaseGatewayLifecycleLease(isManual);
        }
    }

    private void SignalManualSwitch()
    {
        lock (_manualSwitchGate)
            _activeSwitchWait?.TrySetResult();
    }

    private Task BeginSwitchObservation()
    {
        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_manualSwitchGate)
        {
            _activeSwitchWait = wait;
            if (_switchesWaitingForLease > 0)
                wait.TrySetResult();
        }
        return wait.Task;
    }

    private void EndSwitchObservation(Task wait)
    {
        lock (_manualSwitchGate)
        {
            if (_activeSwitchWait?.Task == wait)
                _activeSwitchWait = null;
        }
    }

    public async Task SwitchGatewayAsync(string gatewayId)
    {
        ThrowIfDisposed();
        var switchOutcome = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_manualSwitchGate)
            _pendingSwitchOutcome = switchOutcome;
        Interlocked.Increment(ref _switchesWaitingForLease);
        SignalManualSwitch();
        try
        {
        using var lifecycleLease = await BeginManualGatewayLifecycleOperationAsync();
        await WaitForTransitionLockAsync().ConfigureAwait(false);
        try
        {
            if (_registry.GetById(gatewayId) == null)
            {
                _logger.Warn($"[ConnMgr] Cannot switch gateway — record {gatewayId} not found");
                _diagnostics.Record("state", "Switch gateway failed", $"Gateway record not found: {gatewayId}");
                switchOutcome.TrySetResult(false);
                return;
            }

            var previousActiveId = _registry.ActiveGatewayId;
            _diagnostics.Record("state", $"Switching active gateway to {gatewayId}");
            SetGatewayConnectionIntent(gatewayId, shouldBeConnected: true);
            _registry.SetActive(gatewayId);
            try
            {
                _registry.Save();
            }
            catch (Exception ex)
            {
                _registry.SetActive(previousActiveId);
                _logger.Warn($"[ConnMgr] Failed to persist active gateway switch: {ex.Message}");
                _diagnostics.Record("state", "Switch gateway failed", $"Could not persist active gateway: {ex.Message}");
                switchOutcome.TrySetResult(false);
                throw;
            }

            switchOutcome.TrySetResult(true);

            await DisconnectCoreAsync();
            // Stop tunnel when switching gateways — the new one may not need it.
            // Use a bounded timeout to avoid blocking all connection transitions.
            if (_tunnelManager?.IsActive == true)
            {
                try
                {
                    var tunnelStop = _tunnelManager.StopAsync();
                    if (await Task.WhenAny(tunnelStop, Task.Delay(TimeSpan.FromSeconds(5))) != tunnelStop)
                        _logger.Warn("[ConnMgr] Tunnel stop timed out during gateway switch");
                }
                catch (Exception ex) { _logger.Warn($"[ConnMgr] Tunnel stop error on gateway switch: {ex.Message}"); }
            }
            await ConnectCoreAsync(gatewayId);
        }
        finally
        {
            _transitionSemaphore.Release();
        }
        }
        finally
        {
            switchOutcome.TrySetResult(false);
            Interlocked.Decrement(ref _switchesWaitingForLease);
            lock (_manualSwitchGate)
            {
                if (_pendingSwitchOutcome == switchOutcome)
                    _pendingSwitchOutcome = null;
            }
        }
    }

    public async Task<SetupCodeResult> ApplySetupCodeAsync(string setupCode, SshTunnelConfig? sshTunnel = null)
    {
        ThrowIfDisposed();

        // 1. Decode setup code
        var decoded = SetupCodeDecoder.Decode(setupCode);
        if (!decoded.Success || string.IsNullOrWhiteSpace(decoded.Url))
            return new SetupCodeResult(SetupCodeOutcome.InvalidCode, decoded.Error ?? "Could not decode setup code");

        var gatewayUrl = GatewayUrlHelper.NormalizeForWebSocket(decoded.Url);

        // 2. Validate URL
        if (!GatewayUrlHelper.IsValidGatewayUrl(gatewayUrl))
            return new SetupCodeResult(SetupCodeOutcome.InvalidUrl, "Invalid gateway URL");

        using var lifecycleLease = await BeginManualGatewayLifecycleOperationAsync();
        await WaitForTransitionLockAsync().ConfigureAwait(false);
        try
        {
            var existing = _registry.FindByUrl(gatewayUrl);

            // 4. Create or update gateway record
            var recordId = existing?.Id ?? Guid.NewGuid().ToString();

            // Setup codes from `openclaw qr` always provide bootstrap tokens.
            // Store as BootstrapToken so the credential resolver passes IsBootstrapToken=true,
            // causing the client to send auth.bootstrapToken (not auth.token).
            var record = (existing ?? new GatewayRecord { Id = recordId }) with
            {
                Url = gatewayUrl,
                SharedGatewayToken = existing?.SharedGatewayToken, // preserve existing shared token if any
                BootstrapToken = decoded.Token ?? existing?.BootstrapToken,
                SshTunnel = sshTunnel ?? existing?.SshTunnel,
            };
            var previousRecord = existing;
            var previousActiveId = _registry.ActiveGatewayId;
            _registry.AddOrUpdate(record);
            _registry.SetActive(recordId);
            try
            {
                _registry.Save();
            }
            catch (Exception ex)
            {
                if (previousRecord == null)
                    _registry.Remove(recordId);
                else
                    _registry.AddOrUpdate(previousRecord);
                _registry.SetActive(previousActiveId);
                _logger.Warn($"[ConnMgr] Failed to persist setup-code gateway update: {ex.Message}");
                return new SetupCodeResult(SetupCodeOutcome.ConnectionFailed, ex.Message);
            }
            SetGatewayConnectionIntent(recordId, shouldBeConnected: true);

            // 3. Disconnect current gateway only after the new active gateway is persisted.
            await DisconnectCoreAsync();

            // Ensure identity directory
            var identityDir = _registry.GetIdentityDirectory(recordId);
            if (!Directory.Exists(identityDir))
                Directory.CreateDirectory(identityDir);

            // Force bootstrap for this connection without destroying durable device tokens.
            // A successful pairing replaces them; a failed attempt leaves the prior pairing intact.
            _diagnostics.Record("setup", $"Setup code applied for {GatewayUrlHelper.SanitizeForDisplay(gatewayUrl)}");

            // 5. Connect to new gateway
            if (!string.IsNullOrWhiteSpace(decoded.Token))
                _bootstrapTokenLifecycle.ForceBootstrapForNextConnect(recordId);
            try
            {
                await ConnectCoreAsync(recordId);
            }
            finally
            {
                _bootstrapTokenLifecycle.ClearForcedBootstrap(recordId);
            }
            if (_stateMachine.Current.OperatorState == RoleConnectionState.Error)
            {
                return new SetupCodeResult(
                    SetupCodeOutcome.ConnectionFailed,
                    _stateMachine.Current.OperatorError ?? "Gateway connection failed.");
            }
        }
        finally
        {
            _transitionSemaphore.Release();
        }

        return new SetupCodeResult(SetupCodeOutcome.Success, GatewayUrl: gatewayUrl);
    }

    public Task<SetupCodeResult> ConnectWithSharedTokenAsync(
        string gatewayUrl,
        string token,
        SshTunnelConfig? sshTunnel = null) =>
        ConnectWithSharedTokenAsync(
            gatewayUrl,
            token,
            sshTunnel,
            onGatewayCommitted: null);

    public async Task<SetupCodeResult> ConnectWithSharedTokenAsync(
        string gatewayUrl,
        string token,
        SshTunnelConfig? sshTunnel,
        Func<GatewayRecord, CancellationToken, Task>? onGatewayCommitted,
        Func<CancellationToken, Task>? onAttemptStarted = null,
        Func<CancellationToken, Task>? onNoActiveGateway = null,
        CancellationToken cancellationToken = default,
        DateTimeOffset? callerDeadlineUtc = null,
        Func<CancellationToken, Task>? onRejectedSettingsCleared = null)
    {
        ThrowIfDisposed();

        if (!GatewayUrlHelper.IsValidGatewayUrl(gatewayUrl))
            return new SetupCodeResult(SetupCodeOutcome.InvalidUrl, "Invalid gateway URL");

        ISshTunnelManager? isolatedValidationTunnel = null;
        SshTunnelConfig? isolatedValidationConfig = null;
        var gatewayCommitted = false;

        try
        {
            // The caller's cancellation stops a queued attempt before it saves.
            // Handshake observation keeps its own budget after the save.
            var timeout = SharedTokenHandshakeTimeout ?? ResolveSharedTokenHandshakeTimeout(
                Environment.GetEnvironmentVariable(SharedTokenHandshakeTimeoutEnvironmentVariable));
            var lifecycleLease = await BeginManualGatewayLifecycleOperationAsync(cancellationToken)
                .ConfigureAwait(false);
            var lifecycleLeaseDisposed = false;
            long sharedTokenAttemptEpoch = 0;
            var observedByThisAttempt = new HashSet<long>();
            var transitionLockHeld = false;
            try
            {
                await WaitForTransitionLockAsync(cancellationToken).ConfigureAwait(false);
                transitionLockHeld = true;
                var live = _registry.GetSnapshot();
                var previous = live;
                var inheritsUnadmitted = false;
                if (!_unadmittedSharedTokenAdmitted &&
                    _unadmittedSharedTokenCandidateId is not null &&
                    live.ActiveId == _unadmittedSharedTokenCandidateId &&
                    _unadmittedSharedTokenBaseline is { } pendingBaseline)
                {
                    previous = pendingBaseline;
                    inheritsUnadmitted = true;
                }

                _sharedTokenAttemptInheritsUnadmittedBaseline = inheritsUnadmitted;
                try
                {
                    if (onAttemptStarted is not null)
                        await onAttemptStarted(CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    _sharedTokenAttemptInheritsUnadmittedBaseline = false;
                }
                var existing = _registry.FindByUrl(gatewayUrl);
                var recordId = existing?.Id ?? Guid.NewGuid().ToString();
                var wasDisconnected = !IsAutomaticReconnectAllowed(recordId);
                var identityDir = _registry.GetIdentityDirectory(recordId);
                var hasDurableTokens =
                    DeviceIdentity.HasStoredDeviceTokenForRole(identityDir, "operator", _logger) ||
                    DeviceIdentity.HasStoredDeviceTokenForRole(identityDir, "node", _logger);

                if (existing != null && hasDurableTokens)
                {
                    var validationUrl = gatewayUrl;
                    if (sshTunnel is not null)
                    {
                        if (_tunnelManager is null)
                        {
                            return new SetupCodeResult(
                                SetupCodeOutcome.ConnectionFailed,
                                "SSH tunnel manager is unavailable; shared token was not sent.");
                        }

                        var excludedPorts = new HashSet<int>();
                        if (_tunnelManager.ActiveConfig is { } activeConfig)
                        {
                            excludedPorts.Add(activeConfig.LocalPort);
                            if (activeConfig.IncludeBrowserProxyForward)
                                excludedPorts.Add(activeConfig.LocalPort + 2);
                        }
                        var validationConfig = sshTunnel with
                        {
                            IncludeBrowserProxyForward = false,
                            LocalPort = GetAvailableLoopbackPort(excludedPorts),
                        };
                        isolatedValidationConfig = validationConfig;
                        isolatedValidationTunnel = _validationTunnelFactory();
                        try
                        {
                            validationUrl = await isolatedValidationTunnel
                                .StartAsync(validationConfig, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            return new SetupCodeResult(
                                SetupCodeOutcome.ConnectionFailed,
                                $"SSH tunnel validation failed: {ex.Message}");
                        }
                    }

                    var validationRecord = existing with
                    {
                        Url = validationUrl,
                        SharedGatewayToken = token,
                        SshTunnel = sshTunnel,
                    };
                    var validationCredential = new GatewayCredential(
                        token,
                        IsBootstrapToken: false,
                        CredentialResolver.SourceSharedGatewayToken);
                    var validationAuthorization = await AuthorizeCredentialForEndpointAsync(
                        validationRecord,
                        validationCredential,
                        cancellationToken).ConfigureAwait(false);
                    if (!validationAuthorization.Allowed)
                    {
                        return new SetupCodeResult(
                            SetupCodeOutcome.ConnectionFailed,
                            validationAuthorization.Detail,
                            ErrorKind: validationAuthorization.FailureKind);
                    }

                    var validation = SharedTokenValidator is not null
                        ? await SharedTokenValidator(
                            validationUrl, token, identityDir, cancellationToken).ConfigureAwait(false)
                        : await ValidateSharedTokenBeforeReplacementAsync(
                        validationUrl,
                        token,
                        identityDir,
                        validationRecord,
                        isolatedValidationTunnel,
                        isolatedValidationConfig,
                        isolatedValidationTunnel?.OwnershipGeneration,
                        cancellationToken);
                    if (validation.Outcome != SetupCodeOutcome.Success)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            return new SetupCodeResult(
                                SetupCodeOutcome.ConnectionFailed,
                                "The shared-token connection was cancelled before it saved a gateway.");
                        }
                        return validation;
                    }
                }

                var record = ((existing ?? new GatewayRecord { Id = recordId }) with
                    {
                        Url = gatewayUrl,
                        SharedGatewayToken = token,
                        BootstrapToken = null,
                        SshTunnel = sshTunnel,
                    })
                    .PreserveAdvancedFields(existing);
                if (cancellationToken.IsCancellationRequested)
                {
                    return new SetupCodeResult(
                        SetupCodeOutcome.ConnectionFailed,
                        "The shared-token connection was cancelled before it saved a gateway.");
                }

                if (inheritsUnadmitted && _unadmittedSharedTokenAdmitted)
                {
                    inheritsUnadmitted = false;
                    previous = live;
                }

                var previousActiveId = previous.ActiveId;
                var observedState = CurrentSnapshot.OperatorState;
                var previousState = inheritsUnadmitted && _unadmittedSharedTokenRecoveryGatewayId is not null
                    ? _unadmittedSharedTokenRecoveryState ?? observedState
                    : observedState;
                var restoreLiveGatewayId = inheritsUnadmitted
                    ? _unadmittedSharedTokenRecoveryGatewayId
                    : _activeGatewayRecordId == previousActiveId && OperatorClient is not null &&
                      observedState is RoleConnectionState.Connected or RoleConnectionState.Connecting or RoleConnectionState.PairingRequired
                        ? previousActiveId : null;
                var preWrite = live;
                var rollbackBaselineRowId = inheritsUnadmitted ? _unadmittedSharedTokenCandidateId : null;
                var ownedBaseline = _unadmittedSharedTokenBaseline;
                var ownedCandidateId = _unadmittedSharedTokenCandidateId;
                var ownedEpoch = _unadmittedSharedTokenEpoch;
                var ownedRecoveryGatewayId = _unadmittedSharedTokenRecoveryGatewayId;
                var ownedRecoveryState = _unadmittedSharedTokenRecoveryState;
                var ownedAdmitted = _unadmittedSharedTokenAdmitted;
                BeforeSharedTokenCandidatePublish?.Invoke();
                var committed = _registry.SaveActiveCandidate(live, record, cancellationToken, callerDeadlineUtc);
                if (inheritsUnadmitted && _unadmittedSharedTokenAdmitted)
                {
                    inheritsUnadmitted = false;
                    previous = preWrite;
                    rollbackBaselineRowId = null;
                    previousActiveId = previous.ActiveId;
                    previousState = observedState;
                    restoreLiveGatewayId = _activeGatewayRecordId == previousActiveId && OperatorClient is not null &&
                        observedState is RoleConnectionState.Connected or RoleConnectionState.Connecting or RoleConnectionState.PairingRequired
                        ? previousActiveId : null;
                }
                gatewayCommitted = true;
                _unadmittedSharedTokenBaseline = previous;
                _unadmittedSharedTokenCandidateId = recordId;
                if (!inheritsUnadmitted)
                {
                    _unadmittedSharedTokenRecoveryGatewayId = restoreLiveGatewayId;
                    _unadmittedSharedTokenRecoveryState = observedState;
                }
                sharedTokenAttemptEpoch = ++_unadmittedSharedTokenEpoch;
                lock (_pendingAttemptWriteGate)
                    _pendingAttemptWrites.Add(new PendingAttemptWrite(sharedTokenAttemptEpoch, record));
                _unadmittedSharedTokenAdmitted = false;

                var admittedOperatorNeedsConfirmation = false;
                void SettlePriorSharedTokenAdmission()
                {
                    if (!_priorSharedTokenOperatorAdmitted)
                        return;
                    previous = preWrite;
                    rollbackBaselineRowId = null;
                    inheritsUnadmitted = false;
                    _unadmittedSharedTokenBaseline = preWrite;
                    previousActiveId = previous.ActiveId;
                    var admittedState = _priorSharedTokenAdmissionState;
                    _priorSharedTokenAdmissionState = null;
                    if (admittedState == RoleConnectionState.PairingRequired)
                        previousState = RoleConnectionState.PairingRequired;
                    else
                    {
                        previousState = RoleConnectionState.Connected;
                        admittedOperatorNeedsConfirmation = CurrentSnapshot.OperatorState != RoleConnectionState.Connected;
                    }
                    restoreLiveGatewayId = _activeGatewayRecordId == previousActiveId && OperatorClient is not null
                        ? previousActiveId : null;
                    _unadmittedSharedTokenRecoveryGatewayId = restoreLiveGatewayId;
                    _unadmittedSharedTokenRecoveryState = previousState;
                    _priorSharedTokenOperatorAdmitted = false;
                }

                try
                {
                    if (onGatewayCommitted is not null)
                    {
                        await onGatewayCommitted(record, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warn($"[ConnMgr] Failed to persist shared-token gateway update: {ex.Message}");
                    SettlePriorSharedTokenAdmission();
                    if (inheritsUnadmitted)
                    {
                        GatewayRegistrySnapshot actual;
                        try
                        {
                            actual = _registry.ReplaceSnapshotAndSave(committed, preWrite);
                        }
                        catch (Exception rollbackError)
                        {
                            _logger.Warn($"[ConnMgr] Shared-token settings failure could not restore the pending gateway: {rollbackError.Message}");
                            try
                            {
                                actual = _registry.AdoptPersistedSnapshot(committed);
                            }
                            catch (InvalidOperationException)
                            {
                                try { actual = _registry.CapturePersistedSnapshot(); }
                                catch { actual = _registry.GetSnapshot(); }
                            }
                        }
                        if (SameActiveGatewayRecord(actual, preWrite))
                        {
                            _unadmittedSharedTokenBaseline = ownedBaseline;
                            _unadmittedSharedTokenCandidateId = ownedCandidateId;
                            _unadmittedSharedTokenEpoch = ownedEpoch;
                            _unadmittedSharedTokenRecoveryGatewayId = ownedRecoveryGatewayId;
                            _unadmittedSharedTokenRecoveryState = ownedRecoveryState;
                            _unadmittedSharedTokenAdmitted = ownedAdmitted;
                            var compensatedEpoch = sharedTokenAttemptEpoch;
                            sharedTokenAttemptEpoch = 0;
                            RetirePendingAttemptEpoch(compensatedEpoch);
                            return new SetupCodeResult(
                                SetupCodeOutcome.ConnectionFailed,
                                ex.Message,
                                GatewayCommitted: false);
                        }

                        var winner = actual.ActiveId is { } winnerId
                            ? actual.Records.FirstOrDefault(saved => saved.Id == winnerId)
                            : null;
                        var settingsDetail = "";
                        try
                        {
                            if (winner is not null && onGatewayCommitted is not null)
                                await onGatewayCommitted(winner, CancellationToken.None).ConfigureAwait(false);
                            else if (winner is null && (preWrite.Records.Count > 0 || preWrite.ActiveId is not null) &&
                                     onRejectedSettingsCleared is not null)
                                await onRejectedSettingsCleared(CancellationToken.None).ConfigureAwait(false);
                            else if (winner is null && onNoActiveGateway is not null)
                                await onNoActiveGateway(CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception settingsError)
                        {
                            _logger.Warn($"[ConnMgr] Shared-token settings could not follow the saved gateway: {settingsError.Message}");
                            settingsDetail = " Saved settings could not follow the saved gateway.";
                        }
                        var priorRecord = preWrite.ActiveId is { } priorId
                            ? preWrite.Records.FirstOrDefault(saved => saved.Id == priorId)
                            : null;
                        var connectedToPrior = _activeGatewayRecordId is not null &&
                            string.Equals(_activeGatewayRecordId, preWrite.ActiveId, StringComparison.Ordinal);
                        if (connectedToPrior &&
                            (winner is null || priorRecord is null || !SameGatewayRecord(winner, priorRecord)))
                            await DisconnectCoreAsync().ConfigureAwait(false);
                        var savedCandidate = actual.Records.FirstOrDefault(saved => saved.Id == record.Id);
                        var candidateStillSelected = savedCandidate is not null &&
                            string.Equals(actual.ActiveId, record.Id, StringComparison.Ordinal) &&
                            savedCandidate.SharedGatewayToken == record.SharedGatewayToken &&
                            savedCandidate.BootstrapToken == record.BootstrapToken &&
                            savedCandidate.SshTunnel == record.SshTunnel;
                        if (!candidateStillSelected)
                            RetirePendingAttemptEpoch(sharedTokenAttemptEpoch);
                        return new SetupCodeResult(
                            SetupCodeOutcome.ConnectionFailed,
                            ex.Message + settingsDetail,
                            GatewayCommitted: candidateStillSelected);
                    }

                    // The settings callback already restores its prior values when it fails.
                    var callbackRollback = await RestoreSharedTokenCandidateAsync(
                        record, previous, preWrite, committed, rollbackBaselineRowId, null, onNoActiveGateway, onRejectedSettingsCleared, ex.Message, sharedTokenAttemptEpoch).ConfigureAwait(false);
                    return callbackRollback.Result;
                }

                SettlePriorSharedTokenAdmission();

                if (isolatedValidationTunnel is not null)
                {
                    await StopAndDisposeValidationTunnelAsync(isolatedValidationTunnel).ConfigureAwait(false);
                    isolatedValidationTunnel = null;
                    isolatedValidationConfig = null;
                }
                var previousProfileAllowsRuntime = previousActiveId is not null &&
                    IsAutomaticReconnectAllowed(previousActiveId);
                if (wasDisconnected)
                    SetGatewayConnectionIntent(recordId, shouldBeConnected: true);
                long? observationStart = null;
                var newerOwner = false;

                // Observe the first definitive outcome, not connection health at some later poll.
                // Event handlers need the transition lock; keep the manual lease across the wait.
                async Task<SetupCodeResult> ConnectAndObserveAsync(string id, bool alreadyAccepted = false)
                {
                    var admission = new TaskCompletionSource<SetupCodeResult>(TaskCreationOptions.RunContinuationsAsynchronously);

                    bool TryPreserveSelectionWhileUndoingRejectedRow()
                    {
                        try
                        {
                            var liveNow = _registry.GetSnapshot();
                            if (string.Equals(liveNow.ActiveId, record.Id, StringComparison.Ordinal))
                                return false;
                            var committedForCleanup = committed;
                            var previousForCleanup = previous;
                            var preWriteForCleanup = preWrite;
                            var candidateForCleanup = ApplyLearnedV2Signature(
                                record, ref committedForCleanup, ref previousForCleanup, ref preWriteForCleanup);
                            if (!TryBuildSharedTokenPartialRollback(
                                    liveNow, committedForCleanup, previousForCleanup, preWriteForCleanup,
                                    rollbackBaselineRowId, PendingAttemptRecords(), candidateForCleanup, out var cleaned))
                                return false;
                            var saved = _registry.ReplaceSnapshotAndSave(liveNow, cleaned);
                            RetirePendingAttemptEpoch(sharedTokenAttemptEpoch);
                            if (string.Equals(saved.ActiveId, record.Id, StringComparison.Ordinal))
                                return false;
                            var savedRow = saved.Records.FirstOrDefault(existing => existing.Id == record.Id);
                            return savedRow is null ||
                                savedRow.SharedGatewayToken != record.SharedGatewayToken ||
                                savedRow.BootstrapToken != record.BootstrapToken ||
                                savedRow.SshTunnel != record.SshTunnel;
                        }
                        catch (Exception ex)
                        {
                            _logger.Warn($"[ConnMgr] Shared-token rejection could not remove the replaced row: {ex.Message}");
                            return false;
                        }
                    }

                    async Task<SetupCodeResult> FinishIfRemoved(SetupCodeResult result)
                    {
                        if (!string.Equals(id, record.Id, StringComparison.Ordinal))
                            return result;

                        var snapshot = _registry.GetSnapshot();
                        if (snapshot.ActiveId == id ||
                            snapshot.Records.Any(existing =>
                                string.Equals(existing.Id, id, StringComparison.Ordinal)))
                            return result;

                        var settingsDetail = await ReconcileStoppedSharedTokenAttemptSettingsAsync(
                            record,
                            previous,
                            onGatewayCommitted,
                            onNoActiveGateway,
                            onRejectedSettingsCleared).ConfigureAwait(false);
                        if (result.Outcome != SetupCodeOutcome.ConnectionFailed)
                        {
                            result = new SetupCodeResult(
                                SetupCodeOutcome.ConnectionFailed,
                                "The shared-token connection was stopped or replaced.",
                                GatewayCommitted: false,
                                SelectionCleanupSettled: true);
                        }
                        else
                        {
                            result = result with
                            {
                                GatewayCommitted = false,
                                SelectionCleanupSettled = true
                            };
                        }
                        if (settingsDetail is not null)
                            result = result with { ErrorMessage = (result.ErrorMessage ?? "") + settingsDetail };
                        return result;
                    }

                    var observedGeneration = Interlocked.Read(ref _generation) + 1;
                    RememberSharedTokenObservation(observedGeneration, observedByThisAttempt);
                    await ConnectCoreAsync(id, admission: admission).ConfigureAwait(false);
                    if (_registry.GetById(id) is null)
                    {
                        var removed = await FinishIfRemoved(new SetupCodeResult(
                            SetupCodeOutcome.ConnectionFailed,
                            "The gateway connection did not start.",
                            GatewayCommitted: false)).ConfigureAwait(false);
                        return removed with { SelectionCleanupSettled = true };
                    }
                    if (_disposed)
                        throw new ObjectDisposedException(nameof(GatewayConnectionManager));
                    if (_operationCts is null || CurrentSnapshot.OperatorState == RoleConnectionState.Error)
                    {
                        if (CurrentSnapshot.OperatorErrorKind == GatewayErrorKind.ProtocolMismatch)
                        {
                            return await FinishIfRemoved(new(
                                SetupCodeOutcome.ConnectionFailed,
                                DescribeSharedTokenProtocolMismatch(CurrentSnapshot.OperatorProtocolCompatibility),
                                GatewayCommitted: true,
                                ErrorKind: GatewayErrorKind.ProtocolMismatch)).ConfigureAwait(false);
                        }

                        if (CurrentSnapshot.OperatorErrorKind == GatewayErrorKind.LocalPortConflict)
                        {
                            return await FinishIfRemoved(new(
                                SetupCodeOutcome.ConnectionFailed,
                                DescribeListenerOwnershipFailure(),
                                GatewayCommitted: true,
                                ErrorKind: GatewayErrorKind.LocalPortConflict)).ConfigureAwait(false);
                        }

                        if (CurrentSnapshot.GatewayMaintenance is not null)
                        {
                            return await FinishIfRemoved(new(
                                SetupCodeOutcome.ConnectionFailed,
                                CurrentSnapshot.OperatorError ??
                                    "The Gateway data needs maintenance before this Gateway package can start.",
                                GatewayCommitted: true,
                                ErrorKind: CurrentSnapshot.OperatorErrorKind ?? GatewayErrorKind.Network)).ConfigureAwait(false);
                        }

                        if (CurrentSnapshot.OperatorErrorKind == GatewayErrorKind.Network &&
                            OperatorClient is null &&
                            IsNativeGateway(CurrentSnapshot.GatewayId) &&
                            !string.IsNullOrWhiteSpace(CurrentSnapshot.OperatorError))
                        {
                            return await FinishIfRemoved(new(
                                SetupCodeOutcome.ConnectionFailed,
                                CurrentSnapshot.OperatorError,
                                GatewayCommitted: true,
                                ErrorKind: GatewayErrorKind.Network)).ConfigureAwait(false);
                        }

                        if (CurrentSnapshot.OperatorErrorKind == GatewayErrorKind.Network &&
                            OperatorClient is null &&
                            IsManagedWslGateway(CurrentSnapshot.GatewayId))
                        {
                            return await FinishIfRemoved(new(
                                SetupCodeOutcome.ConnectionFailed,
                                CurrentSnapshot.OperatorError ?? "The gateway connection did not start.",
                                GatewayCommitted: true,
                                ErrorKind: GatewayErrorKind.Network)).ConfigureAwait(false);
                        }

                        return await FinishIfRemoved(new(
                            SetupCodeOutcome.ConnectionFailed,
                            CurrentSnapshot.OperatorError ?? "The gateway connection did not start.",
                            GatewayCommitted: alreadyAccepted)).ConfigureAwait(false);
                    }

                    // A successful shared-token prevalidation does not replace the live handshake.
                    // Keep watching this client for protocol and listener failures inside the same budget.
                    observationStart ??= _credentialHandoffTimeProvider.GetTimestamp();
                    TimeSpan RemainingObservation()
                    {
                        var handshakeLeft = timeout - _credentialHandoffTimeProvider.GetElapsedTime(observationStart.Value);
                        if (callerDeadlineUtc is not { } deadline)
                            return handshakeLeft < TimeSpan.Zero ? TimeSpan.Zero : handshakeLeft;
                        var callerLeft = deadline - _credentialHandoffTimeProvider.GetUtcNow() - SharedTokenResultDeliveryMargin;
                        var left = handshakeLeft < callerLeft ? handshakeLeft : callerLeft;
                        return left < TimeSpan.Zero ? TimeSpan.Zero : left;
                    }
                    var remaining = RemainingObservation();
                    if (remaining <= TimeSpan.Zero)
                        return await FinishIfRemoved(new(SetupCodeOutcome.Success, GatewayCommitted: true)).ConfigureAwait(false);

                    var generation = Interlocked.Read(ref _generation);
                    RememberSharedTokenObservation(generation, observedByThisAttempt);
                    var cancellation = _operationCts.Token;
                    var observationStartedAt = observationStart.Value;
                    _transitionSemaphore.Release();
                    transitionLockHeld = false;
                    SetupCodeResult outcome;
                    var timedOut = false;
                    var cancelled = false;
                    var switchPreempted = false;
                    var deliverSavedBeforeDeadline = false;
                    try
                    {
                        while (true)
                        {
                            remaining = RemainingObservation();
                            if (remaining <= TimeSpan.Zero)
                            {
                                timedOut = true;
                                outcome = new(SetupCodeOutcome.Success, GatewayCommitted: true);
                                break;
                            }

                            var admissionWait = admission.Task.WaitAsync(
                                remaining, _credentialHandoffTimeProvider, cancellation);
                            var switchWait = BeginSwitchObservation();
                            Task finished;
                            try
                            {
                                finished = await Task.WhenAny(admissionWait, switchWait).ConfigureAwait(false);
                            }
                            finally
                            {
                                EndSwitchObservation(switchWait);
                            }
                            if (finished == admissionWait || admissionWait.IsCompleted)
                            {
                                outcome = await admissionWait.ConfigureAwait(false);
                                break;
                            }

                            if (lifecycleLease is not null && !lifecycleLeaseDisposed)
                            {
                                lifecycleLease.Dispose();
                                lifecycleLeaseDisposed = true;
                            }
                            Task<bool>? switchOutcome;
                            lock (_manualSwitchGate)
                                switchOutcome = _pendingSwitchOutcome?.Task;
                            var switchSaved = switchOutcome is not null &&
                                await switchOutcome.ConfigureAwait(false);
                            if (switchSaved)
                            {
                                switchPreempted = true;
                                outcome = new(
                                    SetupCodeOutcome.ConnectionFailed,
                                    "The shared-token connection was stopped or replaced.",
                                    GatewayCommitted: true);
                                break;
                            }
                        }
                    }
                    catch (TimeoutException)
                    {
                        timedOut = true;
                        outcome = new(SetupCodeOutcome.Success, GatewayCommitted: true);
                    }
                    catch (OperationCanceledException) when (alreadyAccepted)
                    {
                        outcome = new(SetupCodeOutcome.Success, GatewayCommitted: true);
                    }
                    catch (OperationCanceledException) when (admission.Task.IsCompletedSuccessfully)
                    {
                        outcome = await admission.Task.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled = true;
                        outcome = new(
                            SetupCodeOutcome.ConnectionFailed,
                            "The shared-token connection was stopped or replaced.",
                            GatewayCommitted: true);
                    }
                    finally
                    {
                        if (callerDeadlineUtc is null)
                        {
                            if (SharedTokenObservationReacquire is not null)
                                await SharedTokenObservationReacquire().ConfigureAwait(false);
                            await _transitionSemaphore.WaitAsync().ConfigureAwait(false);
                            transitionLockHeld = true;
                        }
                        else
                        {
                            var lockBudget = RemainingObservation();
                            if (lockBudget > TimeSpan.Zero && SharedTokenObservationReacquire is not null)
                            {
                                var reacquire = SharedTokenObservationReacquire();
                                using var delayCancel = new CancellationTokenSource();
                                var delay = Task.Delay(lockBudget, delayCancel.Token);
                                if (await Task.WhenAny(reacquire, delay).ConfigureAwait(false) != reacquire)
                                {
                                    deliverSavedBeforeDeadline = true;
                                    _ = reacquire.ContinueWith(
                                        static task => _ = task.Exception,
                                        CancellationToken.None,
                                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                                        TaskScheduler.Default);
                                }
                                else
                                {
                                    delayCancel.Cancel();
                                    await reacquire.ConfigureAwait(false);
                                }
                            }
                            else if (lockBudget <= TimeSpan.Zero && SharedTokenObservationReacquire is not null)
                            {
                                deliverSavedBeforeDeadline = true;
                            }

                            if (!deliverSavedBeforeDeadline)
                            {
                                lockBudget = RemainingObservation();
                                var wait = lockBudget <= TimeSpan.Zero ? TimeSpan.Zero : lockBudget;
                                if (!await _transitionSemaphore.WaitAsync(wait).ConfigureAwait(false))
                                    deliverSavedBeforeDeadline = true;
                                else
                                    transitionLockHeld = true;
                            }
                        }
                    }
                    bool RollsBackRecordedRejection()
                    {
                        if (!admission.Task.IsCompletedSuccessfully)
                            return false;
                        var recorded = admission.Task.Result;
                        if (recorded.Outcome != SetupCodeOutcome.ConnectionFailed || recorded.GatewayCommitted)
                            return false;
                        if (AdmissionFailureIsAfterObservation(generation, observationStartedAt, timeout))
                            return false;
                        if (alreadyAccepted &&
                            recorded.ErrorKind is not (
                                GatewayErrorKind.ProtocolMismatch or
                                GatewayErrorKind.LocalPortConflict or
                                GatewayErrorKind.Network))
                            return false;
                        return true;
                    }

                    var handlerOutstanding = !admission.Task.IsCompleted &&
                        TryGetInWindowAuthHandler(generation, observationStartedAt, timeout, out _);
                    if (deliverSavedBeforeDeadline && !RollsBackRecordedRejection() && !handlerOutstanding)
                        return await FinishIfRemoved(new(SetupCodeOutcome.Success, GatewayCommitted: true)).ConfigureAwait(false);
                    if ((switchPreempted || timedOut || cancelled || handlerOutstanding) &&
                        !admission.Task.IsCompleted &&
                        TryGetInWindowAuthHandler(generation, observationStartedAt, timeout, out var pendingHandler))
                    {
                        SharedTokenReceiptWaitStarted?.Invoke();
                        if (transitionLockHeld)
                        {
                            _transitionSemaphore.Release();
                            transitionLockHeld = false;
                        }
                        var mismatchPastCallerBudget = false;
                        try
                        {
                            if (pendingHandler is not null &&
                                callerDeadlineUtc is not null &&
                                InWindowSharedTokenMismatch(generation, observationStartedAt, timeout))
                            {
                                var handlerBudget = RemainingObservation();
                                var settledInBudget = false;
                                if (handlerBudget > TimeSpan.Zero)
                                {
                                    using var handlerCancel = new CancellationTokenSource();
                                    var handlerDelay = Task.Delay(handlerBudget, handlerCancel.Token);
                                    if (await Task.WhenAny(pendingHandler, handlerDelay).ConfigureAwait(false) == pendingHandler)
                                    {
                                        handlerCancel.Cancel();
                                        await pendingHandler.ConfigureAwait(false);
                                        settledInBudget = true;
                                    }
                                }

                                if (!settledInBudget)
                                    mismatchPastCallerBudget = true;
                            }
                            else if (pendingHandler is not null)
                            {
                                await pendingHandler.ConfigureAwait(false);
                            }

                            if (!mismatchPastCallerBudget && admission.Task.IsCompletedSuccessfully)
                                outcome = await admission.Task.ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (admission.Task.IsCompletedSuccessfully)
                        {
                            outcome = await admission.Task.ConfigureAwait(false);
                        }
                        finally
                        {
                            if (callerDeadlineUtc is null)
                            {
                                await _transitionSemaphore.WaitAsync().ConfigureAwait(false);
                                transitionLockHeld = true;
                            }
                            else
                            {
                                var relockBudget = RemainingObservation();
                                var relockWait = relockBudget <= TimeSpan.Zero ? TimeSpan.Zero : relockBudget;
                                if (await _transitionSemaphore.WaitAsync(relockWait).ConfigureAwait(false))
                                    transitionLockHeld = true;
                            }
                        }

                        if (mismatchPastCallerBudget && pendingHandler is not null)
                        {
                            ArmDeferredSharedTokenRestore(
                                pendingHandler,
                                admission,
                                generation,
                                observationStartedAt,
                                timeout,
                                record,
                                previous,
                                preWrite,
                                committed,
                                rollbackBaselineRowId,
                                onGatewayCommitted,
                                onNoActiveGateway,
                                onRejectedSettingsCleared,
                                sharedTokenAttemptEpoch);
                            return new(
                                SetupCodeOutcome.ConnectionFailed,
                                "The shared token was rejected. The previous Gateway profile is being restored.",
                                GatewayCommitted: false,
                                SelectionCleanupSettled: true);
                        }
                    }
                    if (!transitionLockHeld && RollsBackRecordedRejection())
                    {
                        await _transitionSemaphore.WaitAsync().ConfigureAwait(false);
                        transitionLockHeld = true;
                    }
                    if (!transitionLockHeld)
                        return await FinishIfRemoved(new(SetupCodeOutcome.Success, GatewayCommitted: true)).ConfigureAwait(false);
                    if (switchPreempted && !admission.Task.IsCompleted)
                    {
                        if (!_disposed &&
                            Interlocked.Read(ref _generation) != generation &&
                            NewerConnectOwnsLifecycle())
                            newerOwner = true;
                        return outcome;
                    }
                    if (admission.Task.IsCompletedSuccessfully)
                    {
                        var recorded = await admission.Task.ConfigureAwait(false);
                        if (recorded.Outcome == SetupCodeOutcome.ConnectionFailed &&
                            AdmissionFailureIsAfterObservation(generation, observationStartedAt, timeout))
                        {
                            outcome = new(SetupCodeOutcome.Success, GatewayCommitted: true);
                        }
                        else if (alreadyAccepted &&
                            recorded.Outcome == SetupCodeOutcome.ConnectionFailed &&
                            recorded.ErrorKind is not (
                                GatewayErrorKind.ProtocolMismatch or
                                GatewayErrorKind.LocalPortConflict or
                                GatewayErrorKind.Network))
                        {
                            outcome = new(SetupCodeOutcome.Success, GatewayCommitted: true);
                        }
                        else if (recorded.Outcome == SetupCodeOutcome.ConnectionFailed || !timedOut)
                        {
                            outcome = recorded;
                        }
                    }
                    if (_disposed || Interlocked.Read(ref _generation) != generation)
                    {
                        if (!_disposed && NewerConnectOwnsLifecycle())
                        {
                            newerOwner = true;
                            if (outcome.Outcome == SetupCodeOutcome.ConnectionFailed &&
                                !outcome.GatewayCommitted &&
                                TryPreserveSelectionWhileUndoingRejectedRow())
                                return outcome with { SelectionCleanupSettled = true };
                            return outcome.GatewayCommitted
                                ? outcome
                                : outcome with { GatewayCommitted = true };
                        }

                        if (admission.Task.IsCompletedSuccessfully)
                        {
                            var recorded = await admission.Task.ConfigureAwait(false);
                            var keepAcceptedReplacement = alreadyAccepted &&
                                recorded.ErrorKind is not (
                                    GatewayErrorKind.ProtocolMismatch or
                                    GatewayErrorKind.LocalPortConflict or
                                    GatewayErrorKind.Network);
                            if (recorded.Outcome == SetupCodeOutcome.ConnectionFailed &&
                                !AdmissionFailureIsAfterObservation(generation, observationStartedAt, timeout) &&
                                (recorded.GatewayCommitted || keepAcceptedReplacement))
                            {
                                if (_registry.GetSnapshot().ActiveId != id)
                                    return await FinishIfRemoved(recorded).ConfigureAwait(false);

                                newerOwner = true;
                                var settingsDetail = await ReconcileStoppedSharedTokenAttemptSettingsAsync(
                                    record,
                                    previous,
                                    onGatewayCommitted,
                                    onNoActiveGateway,
                                    onRejectedSettingsCleared).ConfigureAwait(false);
                                var returned = recorded.GatewayCommitted
                                    ? recorded
                                    : recorded with { GatewayCommitted = true };
                                if (settingsDetail is not null)
                                    returned = returned with { ErrorMessage = (returned.ErrorMessage ?? "") + settingsDetail };
                                return returned;
                            }

                            if (recorded.Outcome == SetupCodeOutcome.ConnectionFailed &&
                                !recorded.GatewayCommitted &&
                                !AdmissionFailureIsAfterObservation(generation, observationStartedAt, timeout))
                            {
                                newerOwner = true;
                                return recorded;
                            }
                        }

                        throw new OperationCanceledException("The shared-token connection was stopped or replaced.");
                    }

                    return await FinishIfRemoved(outcome).ConfigureAwait(false);
                }

                string failure;
                try
                {
                    await DisconnectCoreAsync();

                    // The replacement shared token was validated above. Preserve durable device tokens;
                    // they remain the preferred credential until a successful re-pair replaces them.
                    if (!Directory.Exists(identityDir))
                        Directory.CreateDirectory(identityDir);

                    if (lifecycleLease is not null && !lifecycleLeaseDisposed)
                    {
                        lifecycleLease.Dispose();
                        lifecycleLeaseDisposed = true;
                    }
                    _sharedTokenOperatorEpoch = sharedTokenAttemptEpoch;
                    _sharedTokenOperatorGatewayId = recordId;
                    var outcome = await ConnectAndObserveAsync(recordId, existing is not null && hasDurableTokens);
                    if (outcome.GatewayCommitted || outcome.SelectionCleanupSettled)
                        return outcome with { GatewayUrl = gatewayUrl };
                    failure = outcome.ErrorMessage ?? "Gateway connection failed.";
                }
                catch (Exception ex) when (ex is OperationCanceledException || _disposed || !transitionLockHeld)
                {
                    var stoppedMessage = "The shared-token connection was stopped or replaced.";
                    if (ex is OperationCanceledException && !_disposed && transitionLockHeld && gatewayCommitted)
                    {
                        var settingsDetail = await ReconcileStoppedSharedTokenAttemptSettingsAsync(
                            record,
                            previous,
                            onGatewayCommitted,
                            onNoActiveGateway,
                            onRejectedSettingsCleared).ConfigureAwait(false);
                        if (settingsDetail is not null)
                            stoppedMessage += settingsDetail;
                    }

                    return new(SetupCodeOutcome.ConnectionFailed, stoppedMessage,
                        gatewayUrl, IsActiveCandidate(record, _registry.GetSnapshot()));
                }
                catch (Exception ex)
                {
                    if (existing is not null && hasDurableTokens)
                        return new(SetupCodeOutcome.ConnectionFailed, ex.Message, gatewayUrl, GatewayCommitted: true);
                    failure = ex.Message;
                }

                if (lifecycleLeaseDisposed)
                {
                    var acquired = TryAcquireGatewayLifecycleLease();
                    if (acquired is not null)
                    {
                        lifecycleLease = acquired;
                        lifecycleLeaseDisposed = false;
                    }
                    else if (Volatile.Read(ref _callersWaitingForTransitionLock) == 0)
                    {
                        if (transitionLockHeld)
                        {
                            _transitionSemaphore.Release();
                            transitionLockHeld = false;
                        }

                        lifecycleLease = await BeginManualGatewayLifecycleOperationAsync(CancellationToken.None)
                            .ConfigureAwait(false);
                        lifecycleLeaseDisposed = false;
                        await _transitionSemaphore.WaitAsync().ConfigureAwait(false);
                        transitionLockHeld = true;
                    }
                }
                var restoredId = previous.ActiveId;
                var restoredAllowsRuntime = restoredId is not null &&
                    (string.Equals(restoredId, recordId, StringComparison.Ordinal)
                        ? previousProfileAllowsRuntime
                        : IsAutomaticReconnectAllowed(restoredId));
                var recoverPreviousRuntime = !newerOwner &&
                    restoredAllowsRuntime &&
                    IsAutomaticReconnectAllowed(recordId);
                StartRuntimeWithCommittedSettings = recoverPreviousRuntime;
                (SetupCodeResult rollback, bool restored) restore;
                try
                {
                    restore = await RestoreSharedTokenCandidateAsync(
                        record, previous, preWrite, committed, rollbackBaselineRowId, onGatewayCommitted, onNoActiveGateway, onRejectedSettingsCleared, failure, sharedTokenAttemptEpoch).ConfigureAwait(false);
                }
                finally
                {
                    StartRuntimeWithCommittedSettings = true;
                }

                var (rollback, restored) = restore;
                try
                {
                    var selected = _registry.GetActive();
                    _stateMachine.Current = CurrentSnapshot with
                    {
                        GatewayId = selected?.Id,
                        GatewayUrl = selected?.Url,
                        GatewayName = selected?.FriendlyName
                    };
                    if (!newerOwner)
                        await DisconnectCoreAsync().ConfigureAwait(false);
                    else
                        EmitStateChanged();
                    if (restored && !newerOwner)
                    {
                        // Read this attempt's Stop before putting an older Stop flag back.
                        var stoppedDuringAttempt = !IsAutomaticReconnectAllowed(recordId);
                        if (wasDisconnected)
                            SetGatewayConnectionIntent(recordId, shouldBeConnected: false);
                        async Task<bool> ConfirmRecoveredOperatorAsync(string gatewayId)
                        {
                            var recoveryGeneration = Interlocked.Read(ref _generation);
                            var remaining = observationStart is { } started
                                ? timeout - _credentialHandoffTimeProvider.GetElapsedTime(started)
                                : timeout;
                            bool RecoveryStillCurrent() =>
                                Interlocked.Read(ref _generation) == recoveryGeneration &&
                                IsAutomaticReconnectAllowed(gatewayId);
                            if (remaining <= TimeSpan.Zero || !RecoveryStillCurrent())
                                return false;
                            if (CurrentSnapshot.OperatorState == RoleConnectionState.Connected &&
                                CurrentSnapshot.GatewayId == gatewayId)
                                return true;

                            var confirmed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            void OnState(object? _, GatewayConnectionSnapshot snapshot)
                            {
                                if (!RecoveryStillCurrent())
                                {
                                    confirmed.TrySetResult(false);
                                    return;
                                }
                                if (snapshot.GatewayId == gatewayId &&
                                    snapshot.OperatorState == RoleConnectionState.Connected)
                                    confirmed.TrySetResult(true);
                                else if (snapshot.GatewayId == gatewayId &&
                                    snapshot.OperatorState == RoleConnectionState.Error)
                                    confirmed.TrySetResult(false);
                            }

                            StateChanged += OnState;
                            _transitionSemaphore.Release();
                            transitionLockHeld = false;
                            try
                            {
                                if (!RecoveryStillCurrent())
                                    return false;
                                if (CurrentSnapshot.OperatorState == RoleConnectionState.Connected &&
                                    CurrentSnapshot.GatewayId == gatewayId)
                                    return true;
                                if (CurrentSnapshot.GatewayId == gatewayId &&
                                    CurrentSnapshot.OperatorState == RoleConnectionState.Error)
                                    return false;
                                return await confirmed.Task.WaitAsync(remaining, _credentialHandoffTimeProvider)
                                    .ConfigureAwait(false);
                            }
                            catch (TimeoutException)
                            {
                                return false;
                            }
                            finally
                            {
                                StateChanged -= OnState;
                                await _transitionSemaphore.WaitAsync().ConfigureAwait(false);
                                transitionLockHeld = true;
                            }
                        }

                        if (!stoppedDuringAttempt &&
                            restoreLiveGatewayId is not null &&
                            _registry.GetById(restoreLiveGatewayId) is not null &&
                            IsAutomaticReconnectAllowed(restoreLiveGatewayId))
                        {
                            if (previousState != RoleConnectionState.Connected)
                            {
                                await ConnectCoreAsync(restoreLiveGatewayId).ConfigureAwait(false);
                                if (CurrentSnapshot.OperatorState == RoleConnectionState.Error)
                                    throw new InvalidOperationException(CurrentSnapshot.OperatorError);
                                return rollback;
                            }
                            var generationBeforeRecovery = Interlocked.Read(ref _generation);
                            var recovery = await ConnectAndObserveAsync(restoreLiveGatewayId).ConfigureAwait(false);
                            var recoveryGeneration = generationBeforeRecovery + 1;
                            var inBudget = observationStart is { } receiptStart &&
                                AdmissionSuccessIsWithinObservation(recoveryGeneration, receiptStart, timeout);
                            var recoveredGateway = string.Equals(
                                    CurrentSnapshot.GatewayId, restoreLiveGatewayId, StringComparison.Ordinal) &&
                                Interlocked.Read(ref _generation) == recoveryGeneration;
                            var recovered = recovery.Outcome == SetupCodeOutcome.Success &&
                                inBudget &&
                                recoveredGateway &&
                                (CurrentSnapshot.OperatorState == RoleConnectionState.Connected ||
                                    admittedOperatorNeedsConfirmation &&
                                    await ConfirmRecoveredOperatorAsync(restoreLiveGatewayId).ConfigureAwait(false));
                            if (!recovered)
                                return rollback with { ErrorMessage = $"{rollback.ErrorMessage} The previous connection could not be confirmed. Open Connection settings and reconnect." };
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return rollback with { ErrorMessage = $"{rollback.ErrorMessage} The previous connection could not be confirmed. Check Connection settings." };
                }
                catch (Exception ex)
                {
                    return rollback with { ErrorMessage = $"{rollback.ErrorMessage} The previous gateway connection was not restored. Open Connection settings and reconnect a valid gateway. {ex.Message}" };
                }
                return rollback;
            }
            finally
            {
                StartRuntimeWithCommittedSettings = true;
                if (sharedTokenAttemptEpoch != 0 &&
                    sharedTokenAttemptEpoch == _unadmittedSharedTokenEpoch)
                {
                    _unadmittedSharedTokenCandidateId = null;
                    _unadmittedSharedTokenBaseline = null;
                    _unadmittedSharedTokenRecoveryGatewayId = null;
                    _unadmittedSharedTokenRecoveryState = null;
                    _unadmittedSharedTokenAdmitted = false;
                    lock (_pendingAttemptWriteGate)
                        _pendingAttemptWrites.Clear();
                    _priorSharedTokenOperatorAdmitted = false;
                    _priorSharedTokenAdmissionState = null;
                }
                if (lifecycleLease is not null && !lifecycleLeaseDisposed)
                {
                    lifecycleLease.Dispose();
                    lifecycleLeaseDisposed = true;
                }
                ReleaseSharedTokenObservation(observedByThisAttempt);
                if (isolatedValidationTunnel is not null)
                    await StopAndDisposeValidationTunnelAsync(isolatedValidationTunnel).ConfigureAwait(false);

                if (transitionLockHeld)
                    _transitionSemaphore.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !gatewayCommitted)
        {
            return new SetupCodeResult(
                SetupCodeOutcome.ConnectionFailed,
                "The shared-token connection was cancelled before it saved a gateway.");
        }
        catch (DeviceIdentityLoadException ex)
        {
            var detail = BuildIdentityFailureDetail(ex);
            _logger.Error($"[ConnMgr] Stored device identity load failed while updating shared credentials: {detail}");
            _diagnostics.Record(
                "identity",
                "Stored device identity could not be loaded while updating shared credentials",
                detail);
            return new SetupCodeResult(
                SetupCodeOutcome.ConnectionFailed,
                DeviceIdentityLoadException.RecoveryMessage,
                GatewayUrl: gatewayCommitted ? gatewayUrl : null,
                GatewayCommitted: gatewayCommitted);
        }
        catch (Exception ex)
        {
            _logger.Error($"[ConnMgr] ConnectWithSharedToken failed: {ex.Message}");
            return new SetupCodeResult(
                SetupCodeOutcome.ConnectionFailed,
                ex.Message,
                GatewayUrl: gatewayCommitted ? gatewayUrl : null,
                GatewayCommitted: gatewayCommitted);
        }
    }

    internal static TimeSpan ResolveSharedTokenHandshakeTimeout(string? raw)
    {
        if (int.TryParse(raw, out var milliseconds) && milliseconds >= 0)
            return TimeSpan.FromMilliseconds(milliseconds);

        return TimeSpan.FromMilliseconds(DefaultSharedTokenHandshakeTimeoutMilliseconds);
    }

    private static string DescribeSharedTokenProtocolMismatch(GatewayProtocolCompatibility compatibility) =>
        compatibility.State switch
        {
            GatewayProtocolCompatibilityState.GatewayTooOld =>
                "The gateway protocol is older than this Companion supports.",
            GatewayProtocolCompatibilityState.GatewayTooNew =>
                "The gateway protocol is newer than this Companion supports.",
            _ => "The gateway protocol is not compatible with this Companion."
        };

    private async Task<(SetupCodeResult Result, bool Restored)?> TryRestoreSharedTokenCandidatePreservingOtherEditsAsync(
        GatewayRecord candidate,
        GatewayRegistrySnapshot previous,
        GatewayRegistrySnapshot preWrite,
        GatewayRegistrySnapshot committed,
        string? rollbackBaselineRowId,
        Func<GatewayRecord, CancellationToken, Task>? onGatewayCommitted,
        Func<CancellationToken, Task>? onNoActiveGateway,
        Func<CancellationToken, Task>? onRejectedSettingsCleared,
        string failure,
        long attemptEpoch)
    {
        SetupCodeResult Failed(string detail, bool active = false) =>
            new(SetupCodeOutcome.ConnectionFailed, failure + detail, candidate.Url, active);

        async Task<(SetupCodeResult Result, bool Restored)?> ApplyAsync(GatewayRegistrySnapshot source)
        {
            if (GatewayRegistry.HasSameSetupAuthority(source, committed) ||
                !TryBuildSharedTokenPartialRollback(source, committed, previous, preWrite, rollbackBaselineRowId, PendingAttemptRecords(), candidate, out var rolledBack))
                return null;

            try
            {
                var saved = _registry.ReplaceSnapshotAndSave(source, rolledBack);
                RetirePendingAttemptEpoch(attemptEpoch);
                try
                {
                    var active = saved.Records.FirstOrDefault(record => record.Id == saved.ActiveId);
                    if (active is not null && onGatewayCommitted is not null)
                        await onGatewayCommitted(active, CancellationToken.None).ConfigureAwait(false);
                    else if (active is null && previous.ActiveId is not null)
                    {
                        if (onRejectedSettingsCleared is not null)
                            await onRejectedSettingsCleared(CancellationToken.None).ConfigureAwait(false);
                    }
                    else if (active is null && onNoActiveGateway is not null)
                        await onNoActiveGateway(CancellationToken.None).ConfigureAwait(false);
                    return (Failed(""), saved.ActiveId == previous.ActiveId);
                }
                catch (Exception settingsError)
                {
                    _logger.Warn($"[ConnMgr] Failed to restore shared-token settings: {settingsError.Message}");
                    return (Failed(SettingsConflictKeepsRestoredCredentialsDetail),
                        saved.ActiveId == previous.ActiveId);
                }
            }
            catch (Exception partialError)
            {
                _logger.Warn($"[ConnMgr] Shared-token partial rollback failed: {partialError.Message}");
                return null;
            }
        }

        var applied = await ApplyAsync(_registry.GetSnapshot()).ConfigureAwait(false);
        if (applied is not null)
            return applied;
        if (!GatewayRegistry.HasSameSetupAuthority(_registry.GetSnapshot(), committed))
            return null;

        GatewayRegistrySnapshot disk;
        try
        {
            disk = _registry.ReadPersistedSnapshot();
        }
        catch (Exception diskError)
        {
            _logger.Warn($"[ConnMgr] Shared-token partial rollback could not read the saved registry: {diskError.Message}");
            return null;
        }

        if (!TryBuildSharedTokenPartialRollback(disk, committed, previous, preWrite, rollbackBaselineRowId, PendingAttemptRecords(), candidate, out _))
            return null;

        try
        {
            var adopted = _registry.AdoptPersistedSnapshot(committed);
            return await ApplyAsync(adopted).ConfigureAwait(false);
        }
        catch (Exception adoptError)
        {
            _logger.Warn($"[ConnMgr] Shared-token partial rollback could not adopt the saved registry: {adoptError.Message}");
            return null;
        }
    }

    private static bool TryBuildSharedTokenPartialRollback(
        GatewayRegistrySnapshot source,
        GatewayRegistrySnapshot committed,
        GatewayRegistrySnapshot previous,
        GatewayRegistrySnapshot preWrite,
        string? rollbackBaselineRowId,
        IReadOnlyList<GatewayRecord> pendingAttemptWrites,
        GatewayRecord candidate,
        out GatewayRegistrySnapshot rolledBack)
    {
        rolledBack = source;
        var committedCandidate = committed.Records.FirstOrDefault(record => record.Id == candidate.Id);
        var sourceCandidate = source.Records.FirstOrDefault(record => record.Id == candidate.Id);
        if (committedCandidate is null || sourceCandidate is null || !SameRejectedCredential(committedCandidate, sourceCandidate))
            return false;

        var records = source.Records.ToList();
        var previousCandidate = previous.Records.FirstOrDefault(record => record.Id == candidate.Id);
        var preWriteCandidate = preWrite.Records.FirstOrDefault(record => record.Id == candidate.Id);
        var restoredCandidate = RestoreSharedTokenCandidateRow(
            candidate.Id, rollbackBaselineRowId, previousCandidate, preWriteCandidate, pendingAttemptWrites);
        if (restoredCandidate is null)
            records.RemoveAll(record => record.Id == candidate.Id);
        else
        {
            var index = records.FindIndex(record => record.Id == candidate.Id);
            records[index] = RestoreFieldsOwnedByPendingAttempts(
                sourceCandidate, restoredCandidate, pendingAttemptWrites);
        }

        if (rollbackBaselineRowId is not null &&
            !string.Equals(rollbackBaselineRowId, candidate.Id, StringComparison.Ordinal))
        {
            var ownedIndex = records.FindIndex(record => record.Id == rollbackBaselineRowId);
            var baselineRow = previous.Records.FirstOrDefault(record => record.Id == rollbackBaselineRowId);
            if (ownedIndex >= 0 && baselineRow is not null)
                records[ownedIndex] = RestoreFieldsOwnedByPendingAttempts(
                    records[ownedIndex], baselineRow, pendingAttemptWrites);
        }

        var candidateStillActive = string.Equals(source.ActiveId, candidate.Id, StringComparison.Ordinal);
        var previousRemoved = candidateStillActive &&
            previous.ActiveId is { } previousActiveId &&
            previousActiveId != candidate.Id &&
            source.Records.All(record => record.Id != previousActiveId);
        var activeId = previousRemoved
            ? null
            : candidateStillActive ? previous.ActiveId : source.ActiveId;
        if (activeId is not null && records.All(record => record.Id != activeId))
            return false;

        rolledBack = new GatewayRegistrySnapshot(records, activeId);
        return true;
    }

    private GatewayRecord ApplyLearnedV2Signature(
        GatewayRecord candidate,
        ref GatewayRegistrySnapshot committed,
        ref GatewayRegistrySnapshot previous,
        ref GatewayRegistrySnapshot preWrite)
    {
        if (candidate.RequiresV2Signature || _registry.GetById(candidate.Id)?.RequiresV2Signature != true)
            return candidate;

        GatewayRegistrySnapshot WithV2(GatewayRegistrySnapshot snapshot) => snapshot with
        {
            Records = snapshot.Records.Select(record => record.Id == candidate.Id && record.SshTunnel == candidate.SshTunnel
                ? record with { RequiresV2Signature = true } : record).ToArray()
        };
        committed = WithV2(committed);
        previous = WithV2(previous);
        preWrite = WithV2(preWrite);
        return candidate with { RequiresV2Signature = true };
    }

    private static GatewayRecord? RestoreSharedTokenCandidateRow(
        string candidateId,
        string? rollbackBaselineRowId,
        GatewayRecord? previousCandidate,
        GatewayRecord? preWriteCandidate,
        IReadOnlyList<GatewayRecord> pendingAttemptWrites)
    {
        if (!string.Equals(candidateId, rollbackBaselineRowId, StringComparison.Ordinal))
            return preWriteCandidate ?? previousCandidate;
        if (previousCandidate is null)
            return null;
        if (preWriteCandidate is null)
            return previousCandidate;
        return RestoreFieldsOwnedByPendingAttempts(preWriteCandidate, previousCandidate, pendingAttemptWrites);
    }

    private static GatewayRecord RestoreFieldsOwnedByPendingAttempts(
        GatewayRecord current,
        GatewayRecord baseline,
        IReadOnlyList<GatewayRecord> pendingAttemptWrites)
    {
        if (pendingAttemptWrites.Any(write => write.Id == current.Id && write.SharedGatewayToken == current.SharedGatewayToken))
            current = current with { SharedGatewayToken = baseline.SharedGatewayToken };
        if (pendingAttemptWrites.Any(write => write.Id == current.Id && write.BootstrapToken == current.BootstrapToken))
            current = current with { BootstrapToken = baseline.BootstrapToken };
        if (pendingAttemptWrites.Any(write => write.Id == current.Id && write.SshTunnel == current.SshTunnel))
            current = current with { SshTunnel = baseline.SshTunnel };
        return current;
    }

    private readonly record struct PendingAttemptWrite(long Epoch, GatewayRecord Record);

    private GatewayRecord[] PendingAttemptRecords()
    {
        lock (_pendingAttemptWriteGate)
            return _pendingAttemptWrites.Select(write => write.Record).ToArray();
    }

    private void RetirePendingAttemptEpoch(long epoch)
    {
        if (epoch == 0)
            return;
        lock (_pendingAttemptWriteGate)
            _pendingAttemptWrites.RemoveAll(write => write.Epoch == epoch);
    }

    private static bool SameGatewayRecord(GatewayRecord left, GatewayRecord right) =>
        (left with { LastConnected = null }) == (right with { LastConnected = null });

    private static bool SameRejectedCredential(GatewayRecord left, GatewayRecord right) =>
        string.Equals(left.Id, right.Id, StringComparison.Ordinal) &&
        string.Equals(left.Url, right.Url, StringComparison.Ordinal) &&
        left.SharedGatewayToken == right.SharedGatewayToken &&
        left.BootstrapToken == right.BootstrapToken &&
        left.SshTunnel == right.SshTunnel;

    private static bool SameActiveGatewayRecord(GatewayRegistrySnapshot actual, GatewayRegistrySnapshot expected)
    {
        if (!string.Equals(actual.ActiveId, expected.ActiveId, StringComparison.Ordinal))
            return false;
        var saved = actual.ActiveId is { } savedId
            ? actual.Records.FirstOrDefault(record => record.Id == savedId)
            : null;
        var wanted = expected.ActiveId is { } wantedId
            ? expected.Records.FirstOrDefault(record => record.Id == wantedId)
            : null;
        return saved is not null && wanted is not null && SameGatewayRecord(saved, wanted);
    }

    private static bool IsActiveCandidate(GatewayRecord candidate, GatewayRegistrySnapshot snapshot) =>
        snapshot.ActiveId == candidate.Id &&
        snapshot.Records.Any(r => (r with { LastConnected = null }) == (candidate with { LastConnected = null }));

    private async Task<string?> ReconcileStoppedSharedTokenAttemptSettingsAsync(
        GatewayRecord candidate,
        GatewayRegistrySnapshot previous,
        Func<GatewayRecord, CancellationToken, Task>? onGatewayCommitted,
        Func<CancellationToken, Task>? onNoActiveGateway,
        Func<CancellationToken, Task>? onRejectedSettingsCleared)
    {
        if (IsActiveCandidate(candidate, _registry.GetSnapshot()))
            return null;

        try
        {
            var observed = _registry.GetSnapshot();
            var active = observed.Records.FirstOrDefault(record => record.Id == observed.ActiveId);
            if (active is not null)
            {
                if (onGatewayCommitted is not null)
                    await onGatewayCommitted(active, CancellationToken.None).ConfigureAwait(false);
                return null;
            }

            if (previous.ActiveId is not null)
            {
                if (onRejectedSettingsCleared is not null)
                    await onRejectedSettingsCleared(CancellationToken.None).ConfigureAwait(false);
                return null;
            }

            if (onNoActiveGateway is not null)
            {
                StartRuntimeWithCommittedSettings = false;
                try
                {
                    await onNoActiveGateway(CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    StartRuntimeWithCommittedSettings = true;
                }
            }
            return null;
        }
        catch (Exception settingsError)
        {
            _logger.Warn($"[ConnMgr] Failed to reconcile shared-token settings after stop: {settingsError.Message}");
            return SettingsCleanupFailedDetail;
        }
    }

    // Only the transaction's own saved state may be undone. A live edit or another
    // instance's write need not advance the connection generation.
    private async Task<(SetupCodeResult Result, bool Restored)> RestoreSharedTokenCandidateAsync(
        GatewayRecord candidate,
        GatewayRegistrySnapshot previous,
        GatewayRegistrySnapshot preWrite,
        GatewayRegistrySnapshot committed,
        string? rollbackBaselineRowId,
        Func<GatewayRecord, CancellationToken, Task>? onGatewayCommitted,
        Func<CancellationToken, Task>? onNoActiveGateway,
        Func<CancellationToken, Task>? onRejectedSettingsCleared,
        string failure,
        long attemptEpoch,
        IReadOnlyList<GatewayRecord>? pendingAttemptWrites = null)
    {
        SetupCodeResult Failed(string detail, bool active = false) =>
            new(SetupCodeOutcome.ConnectionFailed, failure + detail, candidate.Url, GatewayCommitted: active);

        // The current attempt can learn the signature version before rejection.
        // Carry only that monotonic change into both sides of the guarded rollback.
        candidate = ApplyLearnedV2Signature(candidate, ref committed, ref previous, ref preWrite);

        var rollbackTarget = previous;
        var pendingWrites = pendingAttemptWrites ?? PendingAttemptRecords();
        if (TryBuildSharedTokenPartialRollback(committed, committed, previous, preWrite, rollbackBaselineRowId, pendingWrites, candidate, out var undone))
            rollbackTarget = undone;
        var expected = committed;
        try
        {
            expected = _registry.ReplaceSnapshotAndSave(committed, rollbackTarget);
            RetirePendingAttemptEpoch(attemptEpoch);
            try
            {
                var active = expected.Records.FirstOrDefault(r => r.Id == expected.ActiveId);
                if (active is not null && onGatewayCommitted is not null)
                    await onGatewayCommitted(active, CancellationToken.None).ConfigureAwait(false);
                else if (active is null && onNoActiveGateway is not null)
                    await onNoActiveGateway(CancellationToken.None).ConfigureAwait(false);
                return (Failed(""), true);
            }
            catch (Exception settingsError)
            {
                _logger.Warn($"[ConnMgr] Failed to restore shared-token settings: {settingsError.Message}");
                return (Failed(SettingsConflictKeepsRestoredCredentialsDetail), true);
            }
        }
        catch (Exception rollbackError)
        {
            _logger.Warn($"[ConnMgr] Shared-token rollback failed: {rollbackError.Message}");
            var partial = await TryRestoreSharedTokenCandidatePreservingOtherEditsAsync(
                candidate, previous, preWrite, committed, rollbackBaselineRowId, onGatewayCommitted, onNoActiveGateway, onRejectedSettingsCleared, failure, attemptEpoch).ConfigureAwait(false);
            if (partial is not null)
                return partial.Value;
            try
            {
                GatewayRegistrySnapshot observed;
                try { observed = _registry.AdoptPersistedSnapshot(expected); }
                catch (InvalidOperationException) { observed = _registry.CapturePersistedSnapshot(); }
                var candidateActive = IsActiveCandidate(candidate, observed);
                var active = observed.Records.FirstOrDefault(r => r.Id == observed.ActiveId);
                if (!candidateActive && active is not null && onGatewayCommitted is not null)
                    await onGatewayCommitted(active, CancellationToken.None).ConfigureAwait(false);
                else if (active is null && previous.ActiveId is not null)
                {
                    if (onRejectedSettingsCleared is not null)
                        await onRejectedSettingsCleared(CancellationToken.None).ConfigureAwait(false);
                }
                else if (active is null && onNoActiveGateway is not null)
                    await onNoActiveGateway(CancellationToken.None).ConfigureAwait(false);
                return (Failed(candidateActive
                    ? " The new gateway is still active. Open Connection settings and reconnect a valid gateway."
                    : " The saved gateway changed during rollback. Open Connection settings and check the active gateway.",
                    candidateActive), false);
            }
            catch (Exception reconciliationError)
            {
                _logger.Warn($"[ConnMgr] Cannot reconcile shared-token rollback: {reconciliationError.Message}");
                return (Failed(" The saved gateway could not be confirmed. Reopen the app and review Connection settings."), false);
            }
        }
    }

    internal void WireSharedTokenValidationObservers(
        OpenClawGatewayClient client,
        string gatewayUrl,
        TaskCompletionSource<SetupCodeResult> completion)
    {
        var ownershipDetail = (string?)null;
        GatewayErrorKind? denialKind = null;
        var compatibility = GatewayProtocolCompatibility.Unknown;
        var handshake = client.HandshakeAuthorizationAsync;
        if (handshake is not null)
        {
            client.HandshakeAuthorizationAsync = async cancellationToken =>
            {
                var authorization = await handshake(cancellationToken).ConfigureAwait(false);
                if (!authorization.Allowed &&
                    authorization.FailureKind is GatewayErrorKind.LocalPortConflict or GatewayErrorKind.Network &&
                    !string.IsNullOrWhiteSpace(authorization.Detail))
                {
                    ownershipDetail = authorization.Detail;
                    denialKind = authorization.FailureKind;
                }

                return authorization;
            };
        }

        client.ProtocolCompatibilityChanged += (_, value) => compatibility = value;
        client.ConnectionFailure += (_, kind) =>
        {
            if (kind == GatewayErrorKind.Network)
            {
                if (denialKind != GatewayErrorKind.Network || string.IsNullOrWhiteSpace(ownershipDetail))
                    return;
                completion.TrySetResult(new SetupCodeResult(
                    SetupCodeOutcome.ConnectionFailed,
                    ownershipDetail,
                    gatewayUrl,
                    ErrorKind: GatewayErrorKind.Network));
                return;
            }

            if (kind is not (GatewayErrorKind.LocalPortConflict or GatewayErrorKind.ProtocolMismatch))
                return;

            var detail = kind == GatewayErrorKind.ProtocolMismatch
                ? DescribeSharedTokenProtocolMismatch(compatibility)
                : ownershipDetail ?? UnverifiedListenerOwnershipMessage;
            completion.TrySetResult(new SetupCodeResult(
                SetupCodeOutcome.ConnectionFailed,
                detail,
                gatewayUrl,
                ErrorKind: kind));
        };
        client.HandshakeSucceeded += (_, _) =>
            completion.TrySetResult(new SetupCodeResult(SetupCodeOutcome.Success, GatewayUrl: gatewayUrl));
        client.AuthenticationFailed += (_, message) =>
            completion.TrySetResult(new SetupCodeResult(
                SetupCodeOutcome.ConnectionFailed,
                message,
                gatewayUrl,
                ErrorKind: GatewayErrorClassifier.ClassifyWithCode(message)));
        client.StatusChanged += (_, status) =>
        {
            if (status is ConnectionStatus.Error or ConnectionStatus.Disconnected)
                completion.TrySetResult(new SetupCodeResult(
                    SetupCodeOutcome.ConnectionFailed,
                    "Shared token validation failed",
                    gatewayUrl));
        };
    }

    private async Task<SetupCodeResult> ValidateSharedTokenBeforeReplacementAsync(
        string gatewayUrl,
        string token,
        string identityDir,
        GatewayRecord existing,
        ISshTunnelManager? validationTunnel,
        SshTunnelConfig? validationTunnelConfig,
        long? expectedTunnelOwnershipGeneration,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(identityDir);
        using var client = CreateSharedTokenValidationClient(
            gatewayUrl,
            token,
            identityDir,
            existing,
            validationTunnel,
            validationTunnelConfig,
            expectedTunnelOwnershipGeneration);

        var completion = new TaskCompletionSource<SetupCodeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        WireSharedTokenValidationObservers(client, gatewayUrl, completion);
        using var disposeOnCallerCancel = cancellationToken.Register(static state => ((OpenClawGatewayClient)state!).Dispose(), client);

        try
        {
            await client.ConnectAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(SharedTokenValidationBudget);
            return await completion.Task.WaitAsync(budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new SetupCodeResult(SetupCodeOutcome.ConnectionFailed, "Timed out validating shared gateway token");
        }
        catch (Exception ex)
        {
            return new SetupCodeResult(SetupCodeOutcome.ConnectionFailed, ex.Message);
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await client.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Warn($"[ConnMgr] Shared-token validation disconnect failed: {ex.Message}");
                }
            }
        }
    }

    public Task<SetupCodeResult> ValidateConnectionAsync(
        GatewayRecord candidate, GatewayValidationIdentity identity,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var excludedPorts = new HashSet<int>();
        if (_tunnelManager?.ActiveConfig is { } active)
        {
            excludedPorts.Add(active.LocalPort);
            if (active.IncludeBrowserProxyForward)
                excludedPorts.Add(active.LocalPort + 2);
        }
        return new GatewayConnectionValidator(
            _credentialResolver, _validationTunnelFactory,
            AuthorizeValidationCredentialHandshakeAsync, _logger)
            .ValidateAsync(candidate, identity, excludedPorts, cancellationToken);
    }

    internal OpenClawGatewayClient CreateSharedTokenValidationClient(
        string gatewayUrl,
        string token,
        string identityDir,
        GatewayRecord validationRecord,
        ISshTunnelManager? validationTunnel,
        SshTunnelConfig? validationTunnelConfig,
        long? expectedTunnelOwnershipGeneration = null)
    {
        var diagLogger = new DiagnosticTeeLogger(_logger, _diagnostics);
        expectedTunnelOwnershipGeneration ??= validationTunnel?.OwnershipGeneration;
        var credential = new GatewayCredential(token, false, CredentialResolver.SourceSharedGatewayToken);
        return GatewayConnectionValidator.CreateClient(
            gatewayUrl, credential, identityDir, validationRecord, diagLogger,
            cancellationToken => AuthorizeValidationCredentialHandshakeAsync(
                validationRecord, credential, validationTunnel, validationTunnelConfig,
                expectedTunnelOwnershipGeneration, cancellationToken));
    }

    internal static async Task<ReconnectAuthorizationResult> AuthorizeValidationTunnelHandshakeAsync(
        ISshTunnelManager validationTunnel,
        SshTunnelConfig validationTunnelConfig,
        long expectedOwnershipGeneration,
        CancellationToken cancellationToken)
    {
        var allowed = await validationTunnel
            .IsOwnedListenerReadyAsync(
                validationTunnelConfig,
                validationTunnelConfig.LocalPort,
                cancellationToken)
            .ConfigureAwait(false);
        return allowed && validationTunnel.OwnershipGeneration == expectedOwnershipGeneration
            ? new ReconnectAuthorizationResult(true, GatewayErrorKind.Unknown, string.Empty)
            : new ReconnectAuthorizationResult(
                false,
                GatewayErrorKind.LocalPortConflict,
                "The isolated SSH validation listener changed before authentication, so the shared token was not sent.");
    }

    internal async Task<ReconnectAuthorizationResult> AuthorizeValidationCredentialHandshakeAsync(
        GatewayRecord validationRecord,
        GatewayCredential validationCredential,
        ISshTunnelManager? validationTunnel,
        SshTunnelConfig? validationTunnelConfig,
        long? expectedTunnelOwnershipGeneration,
        CancellationToken cancellationToken)
    {
        if (validationTunnel is not null && validationTunnelConfig is not null)
        {
            if (!expectedTunnelOwnershipGeneration.HasValue)
            {
                return new ReconnectAuthorizationResult(
                    false,
                    GatewayErrorKind.LocalPortConflict,
                    "The isolated SSH validation listener ownership could not be pinned, so the shared token was not sent.");
            }
            return await AuthorizeValidationTunnelHandshakeAsync(
                    validationTunnel,
                    validationTunnelConfig,
                    expectedTunnelOwnershipGeneration.Value,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var authorization = await AuthorizeCredentialForEndpointAsync(
                validationRecord,
                validationCredential,
                cancellationToken)
            .ConfigureAwait(false);
        return new ReconnectAuthorizationResult(
            authorization.Allowed,
            authorization.FailureKind,
            authorization.Detail);
    }

    private async Task StopAndDisposeValidationTunnelAsync(ISshTunnelManager tunnel)
    {
        try
        {
            if (tunnel.IsActive)
                await tunnel.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warn($"[ConnMgr] Failed to stop the isolated SSH validation tunnel: {ex.Message}");
        }
        finally
        {
            try
            {
                tunnel.Dispose();
            }
            catch (Exception ex)
            {
                _logger.Warn($"[ConnMgr] Failed to dispose the isolated SSH validation tunnel: {ex.Message}");
            }
        }
    }

    private static int GetAvailableLoopbackPort(IReadOnlySet<int> excludedPorts)
    {
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                if (!excludedPorts.Contains(port))
                    return port;
            }
            finally
            {
                listener.Stop();
            }
        }

        throw new InvalidOperationException("Unable to allocate an isolated SSH validation port.");
    }

    // ─── Event Handlers ───

    private async Task HandleOperatorStatusChangedAsync(
        ConnectionStatus status, long gen, TaskCompletionSource<SetupCodeResult>? admission = null)
    {
        await _transitionSemaphore.WaitAsync();
        try
        {
            if (Interlocked.Read(ref _generation) != gen) return;

            // Check client's pairing status while holding the transition lock so
            // a completed pairing cannot race with a stale disconnect/error event.
            var isPairingPending = _activeLifecycle?.DataClient?.IsPairingRequired == true;
            if (isPairingPending && status is ConnectionStatus.Disconnected or ConnectionStatus.Error)
                return;

            switch (status)
            {
                case ConnectionStatus.Connected:
                    _diagnostics.RecordWebSocketEvent("WebSocket connected");
                    ClearOperatorFailureKind(gen);
                    _stateMachine.TryTransition(ConnectionTrigger.WebSocketConnected);
                    break;
                case ConnectionStatus.Disconnected:
                    _diagnostics.RecordWebSocketEvent("WebSocket disconnected");
                    // Don't overwrite PairingRequired — gateway closes socket after pairing required
                    if (_stateMachine.Current.OperatorState != RoleConnectionState.PairingRequired)
                        _stateMachine.TryTransition(ConnectionTrigger.WebSocketDisconnected);
                    CompleteOperatorTelemetryAttempt(
                        gen,
                        "failure",
                        ConnectionErrorCategory.ServerClose);
                    break;
                case ConnectionStatus.Error:
                    _diagnostics.RecordWebSocketEvent("WebSocket error");
                    if (_stateMachine.Current.OperatorState != RoleConnectionState.PairingRequired)
                    {
                        _stateMachine.SetOperatorProtocolCompatibility(
                            ReadOperatorProtocolCompatibility(gen));
                        // AuthenticationFailed and Status=Error are raised back-to-back and handled
                        // asynchronously. If the auth handler already promoted the failure to a more
                        // specific terminal kind (for example LocalPortConflict), never let the later
                        // generic status handler overwrite it with the original token/transport kind.
                        var failureKind = ReadOperatorFailureKind(gen);
                        if (failureKind == GatewayErrorKind.ProtocolMismatch ||
                            _stateMachine.Current.OperatorState != RoleConnectionState.Error ||
                            _stateMachine.Current.OperatorErrorKind is null)
                        {
                            _stateMachine.SetOperatorErrorKind(failureKind);
                            _stateMachine.TryTransition(
                                ConnectionTrigger.WebSocketError,
                                "Transport error");
                        }
                    }
                    CompleteOperatorTelemetryAttempt(
                        gen,
                        "failure",
                        MapConnectionErrorCategory(ReadOperatorFailureKind(gen)));
                    if (ReadOperatorFailureKind(gen) == GatewayErrorKind.ProtocolMismatch)
                    {
                        SettleSharedTokenAdmission(admission, gen, new SetupCodeResult(
                            SetupCodeOutcome.ConnectionFailed,
                            DescribeSharedTokenProtocolMismatch(ReadOperatorProtocolCompatibility(gen)),
                            GatewayCommitted: true,
                            ErrorKind: GatewayErrorKind.ProtocolMismatch));
                    }
                    break;
                case ConnectionStatus.Connecting:
                    _diagnostics.RecordWebSocketEvent("WebSocket connecting");
                    break;
            }
            EmitStateChanged();
        }
        finally
        {
            _transitionSemaphore.Release();
        }
    }

    private async Task HandleAuthenticationFailedAsync(
        string message, GatewayAttemptStamp attempt, TaskCompletionSource<SetupCodeResult>? admission)
    {
        if (BeforeSharedTokenAuthenticationLease is not null)
            await BeforeSharedTokenAuthenticationLease().ConfigureAwait(false);

        // Keep both ownership inspections and publication under the same lease. The client's
        // immediately following Status=Error must not publish a generic error between them.
        using var lease = await ((IGatewayAttemptLeaseSource)this)
            .AcquireCurrentAttemptAsync(attempt, CancellationToken.None).ConfigureAwait(false);
        if (lease is null || attempt.GatewayRecordId is not { } gatewayId)
        {
            if (lease is null &&
                admission is not null &&
                GatewayErrorClassifier.IsSharedGatewayTokenMismatch(message))
            {
                SettleSharedTokenAdmission(
                    admission,
                    attempt.LifecycleGeneration,
                    new SetupCodeResult(
                        SetupCodeOutcome.ConnectionFailed,
                        message,
                        GatewayCommitted: false,
                        ErrorKind: GatewayErrorClassifier.ClassifyWithCode(message)));
            }
            return;
        }

        var gen = attempt.LifecycleGeneration;
        var classified = GatewayErrorClassifier.ClassifyWithCode(message);
        var recordedKind = ReadOperatorFailureKind(gen);
        var failureKind = recordedKind == GatewayErrorKind.Network && classified != GatewayErrorKind.Network
            ? classified
            : recordedKind ?? classified;
        NativeGatewayMaintenanceException? maintenanceError = null;
        string? unverifiedListenerDetail = null;
        try
        {
            var activeRecord = _registry.GetById(gatewayId);
            var provenance = activeRecord?.NativePackageFamilyName is not null
                ? _nativeGatewayRuntime is not null
                    ? await _nativeGatewayRuntime.InspectAsync(activeRecord, CancellationToken.None).ConfigureAwait(false)
                    : new GatewayEndpointProvenance(GatewayEndpointProvenanceKind.UnknownListener, 0)
                : activeRecord is not null &&
                  GatewayRecordEditing.ResolveManagedDistroName(activeRecord) is not null &&
                  _endpointProvenanceProbe is not null
                    ? await _endpointProvenanceProbe(activeRecord, CancellationToken.None).ConfigureAwait(false)
                    : null;
            bool nativeInspectionUnavailable =
                activeRecord?.NativePackageFamilyName is not null &&
                provenance is not null && NativeGatewayEndpointSecurity.IsInspectionUnavailable(provenance);
            if (nativeInspectionUnavailable)
            {
                failureKind = GatewayErrorKind.Network;
                var detail = provenance?.Detail;
                unverifiedListenerDetail = string.IsNullOrWhiteSpace(detail) ||
                    detail.Contains("Credentials were not sent", StringComparison.Ordinal)
                    ? UnverifiedGatewayAnswerMessage
                    : detail;
            }
            var unexpectedManagedLocalOwner = !nativeInspectionUnavailable &&
                provenance?.Kind is GatewayEndpointProvenanceKind.ConflictingOpenClawGateway
                    or GatewayEndpointProvenanceKind.UnknownListener;

            // A wrong local process may report either shared-token mismatch OR device-token mismatch.
            // In both cases the real failure is endpoint identity, not credentials: never disclose the
            // shared/bootstrap fallback and let the provenance-gated collision repair own recovery.
            if (activeRecord is not null &&
                unexpectedManagedLocalOwner &&
                failureKind is GatewayErrorKind.DeviceTokenMismatch or GatewayErrorKind.Auth)
            {
                failureKind = GatewayErrorKind.LocalPortConflict;
                _diagnostics.Record(
                    "setup",
                    "Managed local gateway port is owned by a different or unverified process",
                    $"gatewayId={activeRecord.Id}");
            }

            if (failureKind == GatewayErrorKind.DeviceTokenMismatch &&
                _activeIdentityPath is { } identityPath &&
                IsCurrentGatewayAttempt(gen, gatewayId) &&
                await _bootstrapTokenLifecycle.TryScheduleOperatorTokenRecoveryUnderLeaseAsync(
                    attempt, identityPath, message, CancellationToken.None).ConfigureAwait(false))
            {
                return;
            }
        }
        catch (NativeGatewayMaintenanceException ex)
        {
            failureKind = GatewayErrorKind.Network;
            maintenanceError = ex;
        }

        if (IsCurrentGatewayAttempt(gen, gatewayId))
        {
            var maintenanceFailure = maintenanceError is not null;
            var ownershipFailure = failureKind == GatewayErrorKind.LocalPortConflict;
            var reported = maintenanceFailure
                ? maintenanceError!.Message
                : ownershipFailure
                    ? "Managed local gateway port is owned by a different or unverified process"
                    : unverifiedListenerDetail ?? message;
            PublishOperatorAuthenticationFailure(gen, reported, failureKind, maintenanceError);
            var rejected = !maintenanceFailure &&
                !ownershipFailure &&
                unverifiedListenerDetail is null &&
                GatewayErrorClassifier.IsSharedGatewayTokenMismatch(message);
            SettleSharedTokenAdmission(admission, gen, new(SetupCodeOutcome.ConnectionFailed, reported,
                GatewayCommitted: !rejected,
                ErrorKind: failureKind));
        }
    }

    private void PublishOperatorAuthenticationFailure(
        long gen,
        string message,
        GatewayErrorKind failureKind,
        NativeGatewayMaintenanceException? maintenanceError)
    {
        _diagnostics.Record("error", "Authentication failed", message);
        _stateMachine.SetOperatorProtocolCompatibility(
            ReadOperatorProtocolCompatibility(gen));
        _stateMachine.SetOperatorErrorKind(failureKind);
        if (maintenanceError is not null)
            _stateMachine.SetOperatorGatewayMaintenance(
                maintenanceError.Maintenance, maintenanceError.RecoveryCapabilities);
        _stateMachine.TryTransition(
            ConnectionTrigger.AuthenticationFailed, maintenanceError?.Message ?? message);
        CompleteOperatorTelemetryAttempt(
            gen,
            "failure",
            MapConnectionErrorCategory(failureKind));
        EmitStateChanged();
    }

    private long _endpointDenialGeneration;
    private GatewayErrorKind? _endpointDenialKind;
    private string? _endpointDenialDetail;

    private bool HasRecordedEndpointDenial(long generation, GatewayErrorKind kind)
    {
        lock (_operatorFailureLock)
            return _endpointDenialGeneration == generation && _endpointDenialKind == kind;
    }

    private void NoteTerminalSharedTokenDenial(long generation, ReconnectAuthorizationResult authorization)
    {
        if (!authorization.Allowed && !authorization.Retryable)
            NoteSharedTokenEndpointDenial(generation, authorization.FailureKind, authorization.Detail);
    }

    private void NoteSharedTokenEndpointDenial(long generation, GatewayErrorKind kind, string? detail)
    {
        lock (_operatorFailureLock)
        {
            _endpointDenialGeneration = generation;
            _endpointDenialKind = kind;
            _endpointDenialDetail = detail;
        }
    }

    private string DescribeSharedTokenEndpointDenial(long generation)
    {
        lock (_operatorFailureLock)
        {
            if (_endpointDenialGeneration == generation &&
                _endpointDenialKind == GatewayErrorKind.Network &&
                !string.IsNullOrWhiteSpace(_endpointDenialDetail))
            {
                return _endpointDenialDetail.Contains("Credentials were not sent", StringComparison.Ordinal)
                    ? UnverifiedGatewayAnswerMessage
                    : _endpointDenialDetail;
            }
        }

        var snapshotDetail = CurrentSnapshot.OperatorError;
        return string.IsNullOrWhiteSpace(snapshotDetail) ||
            snapshotDetail.Contains("Credentials were not sent", StringComparison.Ordinal)
            ? UnverifiedGatewayAnswerMessage
            : snapshotDetail;
    }

    private string DescribeListenerOwnershipFailure()
    {
        var detail = CurrentSnapshot.OperatorError;
        return string.IsNullOrWhiteSpace(detail) ? UnverifiedListenerOwnershipMessage : detail;
    }

    private void PublishSharedTokenAuthReceipt(long generation, TaskCompletionSource handlerDone, string message)
    {
        lock (_operatorFailureLock)
        {
            if (!_observedSharedTokenGenerations.Contains(generation))
                return;
            var receipt = AdmissionReceiptSlot(generation);
            receipt.Timestamp ??= _credentialHandoffTimeProvider.GetTimestamp();
            receipt.Handler = handlerDone;
            receipt.SharedTokenMismatch = GatewayErrorClassifier.IsSharedGatewayTokenMismatch(message);
        }
    }

    private bool InWindowSharedTokenMismatch(long generation, long observationStart, TimeSpan timeout)
    {
        lock (_operatorFailureLock)
        {
            if (!_admissionReceipts.TryGetValue(generation, out var receipt) ||
                !receipt.SharedTokenMismatch ||
                receipt.Timestamp is not long stamp)
                return false;
            return _credentialHandoffTimeProvider.GetElapsedTime(observationStart, stamp) <= timeout;
        }
    }

    private void ArmDeferredSharedTokenRestore(
        Task handler,
        TaskCompletionSource<SetupCodeResult> admission,
        long generation,
        long observationStart,
        TimeSpan timeout,
        GatewayRecord candidate,
        GatewayRegistrySnapshot previous,
        GatewayRegistrySnapshot preWrite,
        GatewayRegistrySnapshot committed,
        string? rollbackBaselineRowId,
        Func<GatewayRecord, CancellationToken, Task>? onGatewayCommitted,
        Func<CancellationToken, Task>? onNoActiveGateway,
        Func<CancellationToken, Task>? onRejectedSettingsCleared,
        long attemptEpoch)
    {
        var pending = PendingAttemptRecords();
        _ = Task.Run(async () =>
        {
            try
            {
                await handler.ConfigureAwait(false);
                if (!admission.Task.IsCompletedSuccessfully)
                    return;
                var recorded = await admission.Task.ConfigureAwait(false);
                if (recorded.Outcome != SetupCodeOutcome.ConnectionFailed ||
                    recorded.GatewayCommitted ||
                    AdmissionFailureIsAfterObservation(generation, observationStart, timeout))
                    return;

                using var lease = await BeginManualGatewayLifecycleOperationAsync(CancellationToken.None)
                    .ConfigureAwait(false);
                await _transitionSemaphore.WaitAsync().ConfigureAwait(false);
                try
                {
                    await RestoreSharedTokenCandidateAsync(
                        candidate,
                        previous,
                        preWrite,
                        committed,
                        rollbackBaselineRowId,
                        onGatewayCommitted,
                        onNoActiveGateway,
                        onRejectedSettingsCleared,
                        recorded.ErrorMessage ?? "The shared token was rejected.",
                        attemptEpoch,
                        pending).ConfigureAwait(false);
                }
                finally
                {
                    _transitionSemaphore.Release();
                }
            }
            catch (Exception ex)
            {
                _logger.Warn($"[ConnMgr] Deferred shared-token restore failed: {ex.Message}");
            }
        });
    }

    private bool TryGetInWindowAuthHandler(
        long generation, long observationStart, TimeSpan timeout, out Task? handler)
    {
        lock (_operatorFailureLock)
        {
            handler = null;
            if (!_admissionReceipts.TryGetValue(generation, out var receipt) ||
                receipt.Handler is null ||
                receipt.Timestamp is not long stamp)
                return false;
            handler = receipt.Handler.Task;
            return _credentialHandoffTimeProvider.GetElapsedTime(observationStart, stamp) <= timeout;
        }
    }

    private void NoteAdmissionReceipt(long generation)
    {
        lock (_operatorFailureLock)
        {
            if (!_observedSharedTokenGenerations.Contains(generation))
                return;
            var receipt = AdmissionReceiptSlot(generation);
            receipt.Timestamp ??= _credentialHandoffTimeProvider.GetTimestamp();
        }
    }

    private void NoteAdmissionSuccess(long generation)
    {
        lock (_operatorFailureLock)
        {
            if (!_observedSharedTokenGenerations.Contains(generation))
                return;
            var receipt = AdmissionReceiptSlot(generation);
            receipt.SuccessTimestamp ??= _credentialHandoffTimeProvider.GetTimestamp();
        }
    }

    private void RememberSharedTokenObservation(long generation, HashSet<long> attemptGenerations)
    {
        lock (_operatorFailureLock)
        {
            _observedSharedTokenGenerations.Add(generation);
            attemptGenerations.Add(generation);
        }
    }

    private void ReleaseSharedTokenObservation(HashSet<long> attemptGenerations)
    {
        lock (_operatorFailureLock)
        {
            foreach (var generation in attemptGenerations)
            {
                _observedSharedTokenGenerations.Remove(generation);
                _admissionReceipts.Remove(generation);
            }
        }
    }

    private bool AdmissionSuccessIsWithinObservation(long generation, long observationStart, TimeSpan timeout)
    {
        lock (_operatorFailureLock)
        {
            if (!_admissionReceipts.TryGetValue(generation, out var receipt) ||
                receipt.SuccessTimestamp is not long stamp)
                return false;
            return _credentialHandoffTimeProvider.GetElapsedTime(observationStart, stamp) <= timeout;
        }
    }

    private AdmissionReceipt AdmissionReceiptSlot(long generation)
    {
        if (!_admissionReceipts.TryGetValue(generation, out var receipt))
        {
            receipt = new AdmissionReceipt();
            _admissionReceipts[generation] = receipt;
        }

        return receipt;
    }

    private sealed class AdmissionReceipt
    {
        public long? Timestamp { get; set; }
        public long? SuccessTimestamp { get; set; }
        public TaskCompletionSource? Handler { get; set; }
        public bool SharedTokenMismatch { get; set; }
    }

    private bool NewerConnectOwnsLifecycle()
    {
        if (OperatorClient is not null || _activeGatewayRecordId is not null)
            return true;

        var snapshot = CurrentSnapshot;
        return snapshot.LifecycleGeneration == Interlocked.Read(ref _generation) &&
               snapshot.OperatorState == RoleConnectionState.Error &&
               !string.IsNullOrEmpty(snapshot.GatewayId);
    }

    private bool AdmissionFailureIsAfterObservation(long generation, long observationStart, TimeSpan timeout)
    {
        lock (_operatorFailureLock)
        {
            if (!_admissionReceipts.TryGetValue(generation, out var receipt) ||
                receipt.Timestamp is not long stamp)
                return false;
            return _credentialHandoffTimeProvider.GetElapsedTime(observationStart, stamp) > timeout;
        }
    }

    private void SettleSharedTokenAdmission(
        TaskCompletionSource<SetupCodeResult>? admission,
        long generation,
        SetupCodeResult result)
    {
        if (result.Outcome == SetupCodeOutcome.ConnectionFailed)
            NoteAdmissionReceipt(generation);
        admission?.TrySetResult(result);
    }

    private void RecordOperatorFailureKind(long generation, GatewayErrorKind kind)
    {
        lock (_operatorFailureLock)
        {
            _pendingOperatorFailureGeneration = generation;
            _pendingOperatorFailureKind = kind;
        }
    }

    private GatewayErrorKind? ReadOperatorFailureKind(long generation)
    {
        lock (_operatorFailureLock)
        {
            return _pendingOperatorFailureGeneration == generation
                ? _pendingOperatorFailureKind
                : null;
        }
    }

    private void ClearOperatorFailureKind(long generation)
    {
        lock (_operatorFailureLock)
        {
            if (_pendingOperatorFailureGeneration != generation)
                return;
            _pendingOperatorFailureKind = null;
        }
    }

    private void RecordOperatorProtocolCompatibility(
        long generation,
        GatewayProtocolCompatibility compatibility)
    {
        lock (_operatorProtocolCompatibilityLock)
        {
            _pendingOperatorProtocolGeneration = generation;
            _pendingOperatorProtocolCompatibility = compatibility;
        }

        lock (_telemetryLock)
        {
            if (_operatorTelemetryAttempt?.Generation == generation)
                _operatorTelemetryAttempt.ProtocolCompatibility = compatibility;
        }
    }

    private GatewayProtocolCompatibility ReadOperatorProtocolCompatibility(long generation)
    {
        lock (_operatorProtocolCompatibilityLock)
        {
            return _pendingOperatorProtocolGeneration == generation
                ? _pendingOperatorProtocolCompatibility
                : GatewayProtocolCompatibility.Unknown;
        }
    }

    private static ConnectionErrorCategory MapConnectionErrorCategory(
        GatewayErrorKind? errorKind) =>
        errorKind switch
        {
            GatewayErrorKind.Auth or
            GatewayErrorKind.TokenDrift or
            GatewayErrorKind.DeviceTokenMismatch or
            GatewayErrorKind.ScopeMismatch => ConnectionErrorCategory.AuthFailure,
            GatewayErrorKind.PairingRequired => ConnectionErrorCategory.PairingPending,
            GatewayErrorKind.PairingRejected => ConnectionErrorCategory.PairingRejected,
            GatewayErrorKind.RateLimited => ConnectionErrorCategory.RateLimited,
            GatewayErrorKind.Tunnel => ConnectionErrorCategory.SshTunnelFailure,
            GatewayErrorKind.Network or
            GatewayErrorKind.Tls => ConnectionErrorCategory.NetworkUnreachable,
            GatewayErrorKind.Server => ConnectionErrorCategory.ServerClose,
            GatewayErrorKind.ProtocolMismatch => ConnectionErrorCategory.ProtocolMismatch,
            GatewayErrorKind.LocalPortConflict => ConnectionErrorCategory.InternalError,
            GatewayErrorKind.Unknown => ConnectionErrorCategory.InternalError,
            null => ConnectionErrorCategory.NetworkUnreachable,
            _ => ConnectionErrorCategory.InternalError
        };

    // Auto credential recovery clears a device token and falls back to a stronger shared/bootstrap
    // credential. Restrict that to trusted endpoints (mirrors the Mac app, which only retries
    // credentials on loopback or explicitly trusted transport): a loopback/local endpoint (traffic
    // never leaves the machine), an owned SSH tunnel (encrypted, user-configured), or a validated
    // TLS endpoint (wss/https). A plain ws:// remote endpoint is never eligible.
    private async Task<bool> IsRecoverySafeEndpointAsync(
        GatewayRecord record,
        CancellationToken cancellationToken)
    {
        if (record.NativePackageFamilyName is not null)
        {
            if (_nativeGatewayRuntime is null)
                return false;
            return (await _nativeGatewayRuntime.InspectAsync(record, cancellationToken).ConfigureAwait(false)).Kind ==
                GatewayEndpointProvenanceKind.ExpectedManagedGateway;
        }
        if (!GatewayCredentialRecoveryPolicy.IsTransportSafe(record, allowUnmanagedLoopback: true))
            return false;
        if (GatewayRecordEditing.IsLoopbackEndpoint(record.Url))
        {
            if (record.IsLocal || GatewayRecordEditing.ResolveManagedDistroName(record) is not null)
            {
                if (_endpointProvenanceProbe is null)
                    return false;
                return (await _endpointProvenanceProbe(record, cancellationToken).ConfigureAwait(false)).Kind ==
                    GatewayEndpointProvenanceKind.ExpectedManagedGateway;
            }
            return true;
        }
        if (record.SshTunnel is not null)
        {
            return _tunnelManager is not null &&
                await _tunnelManager
                    .IsOwnedListenerReadyAsync(
                        record.SshTunnel,
                        record.SshTunnel.LocalPort,
                        cancellationToken)
                    .ConfigureAwait(false);
        }
        return true;
    }

    private async Task<EndpointCredentialAuthorization> AuthorizeCredentialForEndpointAsync(
        GatewayRecord record,
        GatewayCredential credential,
        CancellationToken cancellationToken,
        bool requireSshTunnelOwnership = false,
        bool allowRuntimeStart = true,
        bool retryManagedUpdateStartup = false)
    {
        if (record.NativePackageFamilyName is not null)
        {
            return await NativeGatewayEndpointSecurity.AuthorizeAsync(
                _nativeGatewayRuntime, record, cancellationToken, allowRuntimeStart).ConfigureAwait(false);
        }
        if (record.SshTunnel is not null)
        {
            if (!requireSshTunnelOwnership)
                return EndpointCredentialAuthorization.AllowedResult;

            if (_tunnelManager is null ||
                !await _tunnelManager
                    .IsOwnedListenerReadyAsync(
                        record.SshTunnel,
                        record.SshTunnel.LocalPort,
                        cancellationToken)
                    .ConfigureAwait(false))
            {
                return new EndpointCredentialAuthorization(
                    false,
                    _tunnelManager?.IsActive == true
                        ? GatewayErrorKind.LocalPortConflict
                        : GatewayErrorKind.Network,
                    "The configured SSH listener is not owned by the active OpenClaw tunnel, so credentials were not sent.");
            }

            return EndpointCredentialAuthorization.AllowWithProof(
                EndpointOwnershipProof.ForSshTunnel(_tunnelManager.OwnershipGeneration));
        }

        var isStrongCredential =
            credential.IsBootstrapToken ||
            string.Equals(
                credential.Source,
                CredentialResolver.SourceSharedGatewayToken,
                StringComparison.Ordinal) ||
            string.Equals(
                credential.Source,
                CredentialResolver.SourceBootstrapToken,
                StringComparison.Ordinal);
        var isManagedLoopback =
            (record.IsLocal || GatewayRecordEditing.ResolveManagedDistroName(record) is not null) &&
            GatewayRecordEditing.IsLoopbackEndpoint(record.Url);
        if (!isManagedLoopback)
            return EndpointCredentialAuthorization.AllowedResult;
        if (!isStrongCredential)
        {
            // Still populate the shared provenance cache used by Chat/Dashboard, but a device token
            // does not need the stronger-credential gate.
            if (_endpointProvenanceProbe is not null)
                _ = await _endpointProvenanceProbe(record, cancellationToken).ConfigureAwait(false);
            return EndpointCredentialAuthorization.AllowedResult;
        }
        if (_endpointProvenanceProbe is null)
        {
            return new EndpointCredentialAuthorization(
                false,
                GatewayErrorKind.LocalPortConflict,
                "Managed-local endpoint ownership could not be verified, so OpenClaw did not send the shared or bootstrap token.");
        }

        var provenance = await _endpointProvenanceProbe(record, cancellationToken).ConfigureAwait(false);
        if (provenance.Kind == GatewayEndpointProvenanceKind.ExpectedManagedGateway)
            return EndpointCredentialAuthorization.AllowWithProof(
                EndpointOwnershipProof.ForManagedGateway(provenance));

        if (retryManagedUpdateStartup &&
            (provenance.Kind == GatewayEndpointProvenanceKind.NoListener ||
             provenance is
             {
                 Kind: GatewayEndpointProvenanceKind.UnknownListener,
                 FailureReason: GatewayEndpointProvenanceFailureReason.ListenerSnapshotChanged
                     or GatewayEndpointProvenanceFailureReason.ManagedGatewayOwnerNotListening,
             }))
        {
            return new EndpointCredentialAuthorization(
                false,
                GatewayErrorKind.Network,
                "Waiting for the managed WSL Gateway to own its listener after the update restart.",
                Retryable: true);
        }

        if (provenance.Kind == GatewayEndpointProvenanceKind.NoListener)
        {
            return new EndpointCredentialAuthorization(
                false,
                GatewayErrorKind.Network,
                "The managed WSL gateway is not listening yet. Automatic repair can restart it without sending credentials.");
        }

        return new EndpointCredentialAuthorization(
            false,
            GatewayErrorKind.LocalPortConflict,
            provenance.Detail ??
                "The managed gateway address is owned by an unverified process. OpenClaw did not send the shared or bootstrap token.");
    }

    /// <summary>
    /// A reconnect decision plus the typed maintenance notice its endpoint owner reported, so a
    /// Store update that needs repair keeps its recovery guidance after reconnect.
    /// </summary>
    private readonly record struct CredentialHandoffAuthorization(
        ReconnectAuthorizationResult Result,
        NativeGatewayMaintenanceNotice? Maintenance = null,
        NativeGatewayRecoveryCapabilities? RecoveryCapabilities = null)
    {
        public static implicit operator CredentialHandoffAuthorization(ReconnectAuthorizationResult result) =>
            new(result);
    }

    private async Task<CredentialHandoffAuthorization> AuthorizeCredentialHandoffAsync(
        GatewayRecord expectedRecord,
        GatewayCredential credential,
        EndpointOwnershipProof? expectedOwnership,
        Func<bool> isCurrentAttempt,
        CancellationToken operationCancellationToken,
        CancellationToken handshakeCancellationToken,
        string role,
        bool allowRuntimeStart = true)
    {
        var budget = expectedRecord.NativePackageFamilyName is not null
            ? NativeGatewayEndpointSecurity.CredentialHandoffTimeout : _credentialHandoffTimeout;
        using var timeoutCts = new CancellationTokenSource(budget, _credentialHandoffTimeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            operationCancellationToken,
            handshakeCancellationToken,
            timeoutCts.Token);

        try
        {
            if (!isCurrentAttempt())
            {
                return new ReconnectAuthorizationResult(
                    false,
                    GatewayErrorKind.Unknown,
                    $"{role} connection attempt was superseded.");
            }

            var currentRecord = _registry.GetById(expectedRecord.Id);
            if (currentRecord is null ||
                !string.Equals(_registry.ActiveGatewayId, expectedRecord.Id, StringComparison.Ordinal) ||
                !IsSameCredentialHandoffRecord(currentRecord, expectedRecord))
            {
                return new ReconnectAuthorizationResult(
                    false,
                    GatewayErrorKind.LocalPortConflict,
                    $"The active gateway endpoint, credentials, or SSH configuration changed before the {role} credential handoff.");
            }

            // Only retry before opening a fresh socket. Ownership observed later
            // cannot authorize a handshake on an already-open socket.
            bool retryManagedUpdateStartup;
            lock (_connectionIntentLock)
            {
                retryManagedUpdateStartup = allowRuntimeStart &&
                    IsGatewayUpdateRestartPendingLocked(currentRecord.Id);
            }

            var authorization = await AuthorizeCredentialForEndpointAsync(
                    currentRecord,
                    credential,
                    linkedCts.Token,
                    requireSshTunnelOwnership: true,
                    allowRuntimeStart: allowRuntimeStart,
                    retryManagedUpdateStartup: retryManagedUpdateStartup)
                .ConfigureAwait(false);
            if (!isCurrentAttempt())
            {
                return new ReconnectAuthorizationResult(
                    false,
                    GatewayErrorKind.Unknown,
                    $"{role} connection attempt was superseded.");
            }

            var verifiedRecord = _registry.GetById(expectedRecord.Id);
            if (verifiedRecord is null ||
                !string.Equals(_registry.ActiveGatewayId, expectedRecord.Id, StringComparison.Ordinal) ||
                !IsSameCredentialHandoffRecord(verifiedRecord, expectedRecord))
            {
                return new ReconnectAuthorizationResult(
                    false,
                    GatewayErrorKind.LocalPortConflict,
                    $"The active gateway endpoint, credentials, or SSH configuration changed during the {role} credential handoff.");
            }

            if (authorization.Allowed &&
                expectedOwnership is not null &&
                authorization.OwnershipProof != expectedOwnership)
            {
                return new ReconnectAuthorizationResult(
                    false,
                    GatewayErrorKind.LocalPortConflict,
                    $"Endpoint ownership changed after preflight, so {role} credentials were not sent.");
            }

            return new CredentialHandoffAuthorization(
                new ReconnectAuthorizationResult(
                    authorization.Allowed,
                    authorization.FailureKind,
                    authorization.Detail,
                    authorization.Retryable),
                authorization.Maintenance,
                authorization.RecoveryCapabilities);
        }
        catch (OperationCanceledException error)
        {
            if (!isCurrentAttempt() || operationCancellationToken.IsCancellationRequested)
            {
                return new ReconnectAuthorizationResult(
                    false,
                    GatewayErrorKind.Unknown,
                    $"{role} connection attempt was superseded or canceled.");
            }

            // The outer budget can expire during Companion's own start, which the runtime rolls back.
            // Retrying would repeat that start, so that timeout stays terminal. A budget spent only
            // observing (waiting for the lifecycle gate or an external start) started nothing.
            return new ReconnectAuthorizationResult(
                false,
                GatewayErrorKind.Network,
                expectedRecord.NativePackageFamilyName is not null
                    ? $"Timed out starting or re-verifying the owned native Gateway before the {role} credential handoff."
                    : $"Timed out re-verifying the owned SSH listener before the {role} credential handoff.",
                Retryable: error is NativeGatewayObservationCanceledException);
        }
    }

    private static bool IsSameCredentialHandoffRecord(
        GatewayRecord current,
        GatewayRecord expected) =>
        string.Equals(current.Id, expected.Id, StringComparison.Ordinal) &&
        string.Equals(current.Url, expected.Url, StringComparison.Ordinal) &&
        string.Equals(
            current.SharedGatewayToken,
            expected.SharedGatewayToken,
            StringComparison.Ordinal) &&
        string.Equals(
            current.BootstrapToken,
            expected.BootstrapToken,
            StringComparison.Ordinal) &&
        current.IsLocal == expected.IsLocal &&
        current.OperatorAuthentication == expected.OperatorAuthentication &&
        string.Equals(
            current.NativePackageFamilyName,
            expected.NativePackageFamilyName,
            StringComparison.Ordinal) &&
        (current.RequiresV2Signature || !expected.RequiresV2Signature) &&
        string.Equals(
            current.SetupManagedDistroName,
            expected.SetupManagedDistroName,
            StringComparison.Ordinal) &&
        string.Equals(
            GatewayRecordEditing.ResolveManagedDistroName(current),
            GatewayRecordEditing.ResolveManagedDistroName(expected),
            StringComparison.Ordinal) &&
        current.SshTunnel == expected.SshTunnel;

    private async Task HandleHandshakeSucceededAsync(long gen)
    {
        NodeAutomaticStartPlan? nodeStartPlan = null;
        await _transitionSemaphore.WaitAsync();
        try
        {
            if (Interlocked.Read(ref _generation) != gen) return;

            var prev = _stateMachine.Current.OverallState;
            _diagnostics.Record("state", "Handshake succeeded (hello-ok)");
            _stateMachine.SetOperatorProtocolCompatibility(
                ReadOperatorProtocolCompatibility(gen));
            _stateMachine.TryTransition(ConnectionTrigger.HandshakeSucceeded);
            CompleteOperatorTelemetryAttempt(gen, "success");
            var nodeModeIntended = SyncNodeIntentFromSettings();
            _bootstrapTokenLifecycle.ResetOperatorRecoveryAfterHandshake(
                new GatewayAttemptStamp(gen, _activeGatewayRecordId));

            // Update device ID from client
            if (_activeLifecycle?.DataClient is { } client)
            {
                _stateMachine.SetOperatorDeviceId(client.OperatorDeviceId);
            }

            nodeStartPlan = _nodeConnectionCoordinator.PrepareAutomaticStart(
                gen,
                nodeModeIntended);
            if (nodeStartPlan.Disposition is
                NodeAutomaticStartDisposition.MissingActiveGateway or
                NodeAutomaticStartDisposition.MissingGatewayRecord or
                NodeAutomaticStartDisposition.MissingConnector)
            {
                _stateMachine.BlockNodeStart(nodeStartPlan.BlockDetail!);
            }
            else if (nodeStartPlan.Disposition == NodeAutomaticStartDisposition.Start)
            {
                _stateMachine.SetNodeEnabled(true);
                _stateMachine.StartNodeConnecting();
                _stateMachine.SetNodeCredentialSource(null);
            }

            _diagnostics.RecordStateChange(prev, _stateMachine.Current.OverallState);
            EmitStateChanged();

            // Stamp LastConnected so auto-reconnect on next startup can use this gateway.
            // Uses the atomic Update helper to avoid overwriting concurrent registry changes.
            if (_activeGatewayRecordId != null)
            {
                try
                {
                    _registry.Update(_activeGatewayRecordId, r => r with { LastConnected = _clock.UtcNow });
                    _registry.Save();
                    _diagnostics.Record("state", "Stamped LastConnected on gateway record");
                }
                catch (Exception ex)
                {
                    _logger.Warn($"[ConnMgr] Failed to stamp LastConnected: {ex.Message}");
                }
            }
        }
        finally
        {
            _transitionSemaphore.Release();
        }

        if (nodeStartPlan?.Disposition == NodeAutomaticStartDisposition.Start)
            await _nodeConnectionCoordinator.StartAutomaticAsync(nodeStartPlan);
    }

    private async Task HandleDeviceTokenReceivedAsync(
        DeviceTokenReceivedEventArgs token,
        GatewayAttemptStamp attempt,
        string identityPath)
    {
        var result = await _bootstrapTokenLifecycle.HandleDeviceTokenReceivedAsync(
            attempt,
            identityPath,
            token,
            CancellationToken.None).ConfigureAwait(false);
        if (result.Outcome != DeviceTokenHandlingOutcome.IdentityLoadFailure &&
            result.Outcome != DeviceTokenHandlingOutcome.Stored)
        {
            return;
        }

        var gatewayRecordId = attempt.GatewayRecordId ?? string.Empty;
        await _transitionSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsCurrentGatewayAttempt(attempt.LifecycleGeneration, gatewayRecordId))
            {
                return;
            }

            if (result.Outcome == DeviceTokenHandlingOutcome.IdentityLoadFailure)
            {
                _stateMachine.TryTransition(
                    ConnectionTrigger.WebSocketError,
                    DeviceIdentityLoadException.RecoveryMessage);
                EmitStateChanged();
                return;
            }

            // Stored: refresh the assistant-media HTTP credential bound to the
            // fresh operator device token when this connection relies on a
            // device token rather than a shared gateway token.
            if (!string.Equals(token.Role, "operator", StringComparison.OrdinalIgnoreCase))
                return;

            var currentRecord = _registry.GetById(gatewayRecordId);
            if (currentRecord is null ||
                !string.IsNullOrWhiteSpace(currentRecord.OperatorSharedGatewayToken))
            {
                return;
            }

            var deviceCredential = new GatewayCredential(
                token.Token,
                IsBootstrapToken: false,
                CredentialResolver.SourceDeviceToken);
            var authorization = await AuthorizeCredentialForEndpointAsync(
                    currentRecord,
                    deviceCredential,
                    _operationCts?.Token ?? CancellationToken.None)
                .ConfigureAwait(false);
            if (!IsCurrentGatewayAttempt(attempt.LifecycleGeneration, gatewayRecordId))
                return;
            if (authorization.Allowed)
            {
                _activeLifecycle?.DataClient.SetAssistantMediaAuthToken(token.Token);
            }
            else
            {
                _activeLifecycle?.DataClient.SetAssistantMediaAuthToken(null);
                _diagnostics.Record(
                    "credentials",
                    "Interactive HTTP device credential was withheld after token refresh",
                    authorization.Detail);
            }
        }
        finally
        {
            _transitionSemaphore.Release();
        }
    }

    private async Task HandleV2SignatureFallbackAsync(long gen, string gatewayRecordId)
    {
        await _transitionSemaphore.WaitAsync();
        try
        {
            RememberGatewayNeedsV2Signature(
                gatewayRecordId,
                markActiveAttempt: IsCurrentGatewayAttempt(gen, gatewayRecordId));
        }
        finally
        {
            _transitionSemaphore.Release();
        }
    }

    private void RememberGatewayNeedsV2Signature(string? gatewayRecordId, bool markActiveAttempt = true)
    {
        if (markActiveAttempt)
            _gatewayNeedsV2Signature = true;

        if (string.IsNullOrWhiteSpace(gatewayRecordId))
            return;

        try
        {
            _registry.Update(gatewayRecordId, r => r.RequiresV2Signature ? r : r with { RequiresV2Signature = true });
            _registry.Save();
            _diagnostics.Record("credential", "Remembered gateway v2 signature requirement");
        }
        catch (Exception ex)
        {
            _logger.Warn($"[ConnMgr] Failed to persist v2 signature requirement: {ex.Message}");
        }
    }

    private async Task HandlePairingRequiredAsync(string? requestId, long gen)
    {
        await _transitionSemaphore.WaitAsync();
        try
        {
            if (Interlocked.Read(ref _generation) != gen) return;

            var prev = _stateMachine.Current.OverallState;
            _diagnostics.Record("pairing", $"Pairing required — waiting for approval (requestId={requestId})");
            _stateMachine.TryTransition(ConnectionTrigger.PairingPending);
            CompleteOperatorTelemetryAttempt(
                gen,
                "pairing_required",
                ConnectionErrorCategory.PairingPending);
            // Store requestId in snapshot so setup flows can use it for explicit approval
            _stateMachine.SetOperatorPairingRequestId(requestId);
            _diagnostics.RecordStateChange(prev, _stateMachine.Current.OverallState);
            EmitStateChanged();
        }
        finally
        {
            _transitionSemaphore.Release();
        }
    }

    // ─── Node Connection ───

    /// <summary>
    /// Drive the node connection for the active gateway and await its terminal state.
    /// See <see cref="IGatewayConnectionManager.EnsureNodeConnectedAsync"/> for contract.
    /// </summary>
    public async Task EnsureNodeConnectedAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        // Honor a pre-canceled token before any side effects (Hanselman review #4).
        cancellationToken.ThrowIfCancellationRequested();

        if (_nodeConnector == null)
            throw new InvalidOperationException("No node connector is configured on the manager.");

        var snapshot = _stateMachine.Current;
        if (snapshot.OperatorState != RoleConnectionState.Connected)
        {
            throw new InvalidOperationException(
                $"Operator must be Connected before EnsureNodeConnectedAsync (current: {snapshot.OperatorState}).");
        }

        if (_activeGatewayRecordId == null || _activeIdentityPath == null)
            throw new InvalidOperationException("No active gateway is configured.");

        // Already paired? short-circuit. (Idempotent — safe to call repeatedly.)
        if (snapshot.NodeState == RoleConnectionState.Connected
            && snapshot.NodePairingStatus == PairingStatus.Paired)
        {
            return;
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void Handler(object? _, GatewayConnectionSnapshot s)
        {
            switch (s.NodeState)
            {
                case RoleConnectionState.Connected
                    when s.NodePairingStatus == PairingStatus.Paired:
                    tcs.TrySetResult(true);
                    break;
                case RoleConnectionState.PairingRejected:
                    tcs.TrySetException(new InvalidOperationException(
                        s.NodeError ?? "Node pairing was rejected by the gateway."));
                    break;
                case RoleConnectionState.Error:
                    tcs.TrySetException(new InvalidOperationException(
                        s.NodeError ?? "Node connection failed."));
                    break;
                // PairingRequired / Connecting / Idle — keep waiting. Gateway-owned
                // node command trust requires explicit operator approval. Explicitly
                // typed device-pair role upgrades may auto-approve; other pending
                // device-pair cases surface as a timeout so the caller can run the
                // WSL CLI device-approver before retrying.
            }
        }

        StateChanged += Handler;
        try
        {
            var startResult = await _nodeConnectionCoordinator.StartAsync(
                Interlocked.Read(ref _generation));
            var startAttempted = startResult.Outcome == NodeStartOutcome.Started;

            if (!startAttempted)
            {
                tcs.TrySetException(new InvalidOperationException(
                    "Node connection could not be started — see ConnectionDiagnostics for the credential/record-resolution failure."));
            }
            else
            {
                // Re-evaluate state in case the connector reached terminal state synchronously
                // (test connectors may; production NodeConnector is async).
                Handler(this, _stateMachine.Current);
            }

            // Hanselman review #3: only apply the default 35s timeout when the caller
            // didn't supply a cancellable token. A caller that DOES pass one is signaling
            // they own the deadline (e.g. setup engine with its own retry budget).
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (!cancellationToken.CanBeCanceled)
            {
                cts.CancelAfter(TimeSpan.FromSeconds(35));
            }

            try
            {
                await tcs.Task.WaitAsync(cts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out waiting for the node to connect and pair with the gateway.");
            }
        }
        finally
        {
            StateChanged -= Handler;
        }
    }

    private bool SyncNodeIntentFromSettings()
    {
        var enabled = _isNodeEnabled?.Invoke() ?? false;
        if (_stateMachine.Current.NodeConnectionIntended != enabled ||
            (!enabled && _stateMachine.Current.NodeState != RoleConnectionState.Disabled))
        {
            _stateMachine.SetNodeEnabled(enabled);
        }

        return enabled;
    }

    private void MarkUnadmittedSharedTokenAdmission(
        string gatewayId,
        long operatorEpoch,
        string? operatorGatewayId,
        RoleConnectionState admissionState)
    {
        if (operatorEpoch != 0 &&
            operatorEpoch != _unadmittedSharedTokenEpoch &&
            string.Equals(gatewayId, operatorGatewayId, StringComparison.Ordinal))
        {
            _priorSharedTokenOperatorAdmitted = true;
            _priorSharedTokenAdmissionState = admissionState;
            RetirePendingAttemptEpoch(operatorEpoch);
            return;
        }

        if (operatorEpoch != 0 &&
            operatorEpoch == _unadmittedSharedTokenEpoch &&
            string.Equals(gatewayId, _unadmittedSharedTokenCandidateId, StringComparison.Ordinal))
        {
            _unadmittedSharedTokenAdmitted = true;
            RetirePendingAttemptEpoch(operatorEpoch);
        }
    }

    private bool IsCurrentGatewayAttempt(long expectedGeneration, string expectedGatewayId) =>
        !_disposed &&
        Interlocked.Read(ref _generation) == expectedGeneration &&
        string.Equals(_activeGatewayRecordId, expectedGatewayId, StringComparison.Ordinal);

    private static string BuildIdentityFailureDetail(DeviceIdentityLoadException ex)
    {
        var cause = ex.InnerException;
        return cause == null
            ? ex.GetType().Name
            : $"{cause.GetType().Name}: {cause.Message}";
    }

    private static bool HasPersistedIdentityFailure(GatewayCredentialResolution resolution) =>
        resolution.PrimaryStatus is GatewayCredentialResolutionStatus.Unreadable
            or GatewayCredentialResolutionStatus.Corrupt
        || resolution.Status is GatewayCredentialResolutionStatus.Unreadable
            or GatewayCredentialResolutionStatus.Corrupt;

    private void OnNodeStatusChanged(object? sender, ConnectionStatus status)
    {
        _nodeConnectionCoordinator.HandleStatusChanged(status);
    }

    private void OnNodeTransportConnected(object? sender, EventArgs e)
    {
        _nodeConnectionCoordinator.HandleTransportConnected();
    }

    private async Task RecordOperatorCredentialHandoffFailureAsync(
        string detail,
        GatewayErrorKind failureKind,
        NativeGatewayMaintenanceNotice? maintenance,
        NativeGatewayRecoveryCapabilities? recoveryCapabilities,
        CancellationToken cancellationToken,
        long expectedLifecycleGeneration,
        string expectedGatewayId)
    {
        if (!IsCurrentGatewayAttempt(expectedLifecycleGeneration, expectedGatewayId))
            return;

        await _transitionSemaphore.WaitAsync(cancellationToken);
        try
        {
            if (!IsCurrentGatewayAttempt(expectedLifecycleGeneration, expectedGatewayId))
                return;

            _stateMachine.SetOperatorErrorKind(failureKind);
            _stateMachine.SetOperatorGatewayMaintenance(maintenance, recoveryCapabilities);
            _stateMachine.TryTransition(
                failureKind == GatewayErrorKind.Network
                    ? ConnectionTrigger.WebSocketError
                    : ConnectionTrigger.AuthenticationFailed,
                detail);
            EmitStateChanged();
        }
        finally
        {
            _transitionSemaphore.Release();
        }
    }

    private void OnNodeConnectionFailure(object? sender, GatewayErrorKind errorKind)
    {
        _nodeConnectionCoordinator.HandleConnectionFailure(errorKind);
    }

    private void OnNodeProtocolCompatibilityChanged(
        object? sender,
        GatewayProtocolCompatibility compatibility)
    {
        _nodeConnectionCoordinator.HandleProtocolCompatibilityChanged(compatibility);
    }

    private void OnNodeDeviceTokenReceived(object? sender, DeviceTokenReceivedEventArgs e)
    {
        _nodeConnectionCoordinator.HandleDeviceTokenReceived(e);
    }

    private void OnNodePairingStatusChanged(object? sender, PairingStatusEventArgs e)
    {
        var attempt = _nodeConnectionCoordinator.CaptureCurrentAttempt();
        _nodeConnectionCoordinator.ObservePairingTelemetry(e, attempt);

        AsyncEventHandlerGuard.Run(
            () => OnNodePairingStatusChangedAsync(e, attempt),
            _logger,
            nameof(OnNodePairingStatusChanged),
            ex => _diagnostics.Record("node", "Node pairing handler failed", ex.Message));
    }

    private async Task OnNodePairingStatusChangedAsync(
        PairingStatusEventArgs e,
        NodeAttemptStamp attempt)
    {
        if (!await _nodeConnectionCoordinator.PublishPairingStatusAsync(e, attempt)
                .ConfigureAwait(false))
            return;

        _devicePairApprovalCoordinator.HandlePairingStatus(e, attempt);
    }

    GatewayAttemptStamp INodeLifecycleSource.CaptureGatewayAttempt() =>
        new(Interlocked.Read(ref _generation), _activeGatewayRecordId);

    bool INodeLifecycleSource.IsCurrentLifecycle(GatewayAttemptStamp attempt) =>
        !_disposed &&
        Interlocked.Read(ref _generation) == attempt.LifecycleGeneration &&
        string.Equals(
            _activeGatewayRecordId,
            attempt.GatewayRecordId,
            StringComparison.Ordinal);

    CancellationToken INodeLifecycleSource.GetLifecycleCancellationToken(
        GatewayAttemptStamp attempt) =>
        ((INodeLifecycleSource)this).IsCurrentLifecycle(attempt)
            ? _operationCts?.Token ?? CancellationToken.None
            : new CancellationToken(canceled: true);

    NodeConnectionTarget? INodeLifecycleSource.GetNodeConnectionTarget(
        GatewayAttemptStamp attempt)
    {
        if (!((INodeLifecycleSource)this).IsCurrentLifecycle(attempt) ||
            attempt.GatewayRecordId is null ||
            _activeIdentityPath is null)
        {
            return null;
        }

        var record = _registry.GetById(attempt.GatewayRecordId);
        return record is null
            ? null
            : new NodeConnectionTarget(
                attempt,
                record,
                _activeIdentityPath,
                _gatewayNeedsV2Signature);
    }

    bool INodeLifecycleSource.ShouldStartNodeConnection(
        NodeConnectionTarget target)
    {
        if (_shouldStartNodeConnection is not null)
            return _shouldStartNodeConnection(target.Record, target.IdentityPath);
        return _isNodeEnabled?.Invoke() ?? false;
    }

    async Task<bool> INodeConnectionStateSink.PublishNodeStartingAsync(
        NodeAttemptStamp attempt,
        CancellationToken cancellationToken)
    {
        await _transitionSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_nodeConnectionCoordinator.IsCurrentNodeAttempt(attempt))
                return false;

            var before = _stateMachine.Current;
            _stateMachine.SetNodeEnabled(true);
            _stateMachine.StartNodeConnecting();
            _stateMachine.SetNodeCredentialSource(null);
            if (_stateMachine.Current != before)
                EmitStateChanged();
            return true;
        }
        finally
        {
            _transitionSemaphore.Release();
        }
    }

    async Task<bool> INodeConnectionStateSink.PublishNodeBlockedAsync(
        NodeAttemptStamp attempt,
        string detail,
        GatewayCredentialResolution? resolution,
        bool preserveCredentialResolution,
        CancellationToken cancellationToken)
    {
        await _transitionSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_nodeConnectionCoordinator.IsCurrentNodeAttempt(attempt))
                return false;

            if (resolution is not null)
                _stateMachine.SetNodeCredentialResolution(resolution);
            _stateMachine.BlockNodeStart(detail, preserveCredentialResolution);
            EmitStateChanged();
            return true;
        }
        finally
        {
            _transitionSemaphore.Release();
        }
    }

    async Task<bool> INodeConnectionStateSink.PublishNodeCredentialResolvedAsync(
        NodeAttemptStamp attempt,
        GatewayCredentialResolution resolution,
        CancellationToken cancellationToken)
    {
        await _transitionSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_nodeConnectionCoordinator.IsCurrentNodeAttempt(attempt))
                return false;

            _stateMachine.SetNodeCredentialSource(resolution.Credential?.Source);
            _stateMachine.SetNodeCredentialResolution(resolution);
            return true;
        }
        finally
        {
            _transitionSemaphore.Release();
        }
    }

    async Task<bool> INodeConnectionStateSink.PublishNodeStatusAsync(
        NodeAttemptStamp attempt,
        ConnectionStatus status,
        NodeConnectorSnapshot connector,
        CancellationToken cancellationToken)
    {
        await _transitionSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_nodeConnectionCoordinator.IsCurrentNodeAttempt(attempt))
                return false;

            switch (status)
            {
                case ConnectionStatus.Connected:
                    _stateMachine.SetNodeProtocolCompatibility(
                        connector.ProtocolCompatibility);
                    _stateMachine.TryTransition(ConnectionTrigger.NodeConnected);
                    break;
                case ConnectionStatus.Connecting:
                    _stateMachine.StartNodeConnecting();
                    break;
                case ConnectionStatus.Disconnected:
                    if (_stateMachine.Current.NodeState != RoleConnectionState.PairingRequired)
                        _stateMachine.TryTransition(ConnectionTrigger.NodeDisconnected);
                    break;
                case ConnectionStatus.Error:
                    if (_stateMachine.Current.NodeState != RoleConnectionState.PairingRequired)
                    {
                        _stateMachine.SetNodeProtocolCompatibility(
                            connector.ProtocolCompatibility);
                        _stateMachine.SetNodeErrorKind(connector.FailureKind);
                        _stateMachine.TryTransition(
                            ConnectionTrigger.NodeError,
                            string.IsNullOrWhiteSpace(_stateMachine.Current.NodeError)
                                ? "Node transport error"
                                : _stateMachine.Current.NodeError);
                    }
                    break;
            }

            var current = _stateMachine.Current;
            if (connector.PairingStatus == PairingStatus.Pending &&
                !string.IsNullOrWhiteSpace(current.NodePairingRequestId))
            {
                _stateMachine.SetNodeInfo(
                    connector.NodeDeviceId,
                    connector.PairingStatus,
                    current.NodePairingRequestId,
                    current.NodePairingApprovalKind);
            }
            else
            {
                _stateMachine.SetNodeInfo(
                    connector.NodeDeviceId,
                    connector.PairingStatus);
            }

            EmitStateChanged();
            return true;
        }
        finally
        {
            _transitionSemaphore.Release();
        }
    }

    async Task<bool> INodeConnectionStateSink.PublishNodePairingAsync(
        NodeAttemptStamp attempt,
        PairingStatusEventArgs pairing,
        NodeConnectorSnapshot connector,
        CancellationToken cancellationToken)
    {
        await _transitionSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_nodeConnectionCoordinator.IsCurrentNodeAttempt(attempt))
                return false;

            _stateMachine.SetNodeProtocolCompatibility(
                connector.ProtocolCompatibility);
            switch (pairing.Status)
            {
                case PairingStatus.Paired:
                    _stateMachine.TryTransition(ConnectionTrigger.NodePaired);
                    break;
                case PairingStatus.Pending:
                    _stateMachine.TryTransition(ConnectionTrigger.NodePairingRequired);
                    break;
                case PairingStatus.Rejected:
                    _stateMachine.TryTransition(ConnectionTrigger.NodePairingRejected);
                    break;
            }

            _stateMachine.SetNodeInfo(
                connector.NodeDeviceId,
                connector.PairingStatus,
                pairing.RequestId,
                pairing.ApprovalKind);
            EmitStateChanged();
            return true;
        }
        finally
        {
            _transitionSemaphore.Release();
        }
    }

    bool INodeConnectionStateSource.IsOperatorConnectedUnderAttemptLease(
        NodeAttemptStamp attempt) =>
        _nodeConnectionCoordinator.IsCurrentNodeAttempt(attempt) &&
        _stateMachine.Current.OperatorState == RoleConnectionState.Connected;

    Task<EndpointCredentialAuthorization>
        IEndpointCredentialSecurity.AuthorizeCredentialAsync(
            GatewayRecord record,
            GatewayCredential credential,
            CancellationToken cancellationToken) =>
        AuthorizeCredentialForEndpointAsync(
            record,
            credential,
            cancellationToken,
            requireSshTunnelOwnership: true);

    async Task<ReconnectAuthorizationResult>
        IEndpointCredentialSecurity.AuthorizeCredentialHandoffAsync(
            GatewayRecord expectedRecord,
            GatewayCredential credential,
            EndpointOwnershipProof? expectedOwnership,
            Func<bool> isCurrentAttempt,
            CancellationToken operationCancellationToken,
            CancellationToken handshakeCancellationToken,
            string role,
            bool allowRuntimeStart) =>
        (await AuthorizeCredentialHandoffAsync(
            expectedRecord,
            credential,
            expectedOwnership,
            isCurrentAttempt,
            operationCancellationToken,
            handshakeCancellationToken,
            role,
            allowRuntimeStart).ConfigureAwait(false)).Result;

    Task<bool> IEndpointCredentialSecurity.IsRecoverySafeEndpointAsync(
        GatewayRecord record,
        CancellationToken cancellationToken) =>
        IsRecoverySafeEndpointAsync(record, cancellationToken);

    async Task<GatewayAttemptLease?> IGatewayAttemptLeaseSource.AcquireCurrentAttemptAsync(
        GatewayAttemptStamp attempt,
        CancellationToken cancellationToken)
    {
        await _transitionSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (((INodeLifecycleSource)this).IsCurrentLifecycle(attempt))
            return new GatewayAttemptLease(_transitionSemaphore);

        _transitionSemaphore.Release();
        return null;
    }

    void IOperatorReconnectScheduler.ScheduleOperatorReconnect(
        OperatorReconnectRequest request)
    {
        ObserveBackgroundFault(
            ScheduleOperatorReconnectAsync(request),
            request.Reason == OperatorReconnectReason.PostBootstrapHandoff
                ? "[ConnMgr] Post-bootstrap operator reconnect failed"
                : "[ConnMgr] Operator token recovery reconnect failed");
    }

    private async Task ScheduleOperatorReconnectAsync(
        OperatorReconnectRequest request)
    {
        try
        {
            await _reconnectDelay(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
            if (_disposed || request.Attempt.GatewayRecordId is null)
            {
                return;
            }

            using var lease = await ((IGatewayAttemptLeaseSource)this)
                .AcquireCurrentAttemptAsync(request.Attempt, CancellationToken.None)
                .ConfigureAwait(false);
            if (lease is null)
                return;

            await ReconnectIfCurrentCoreAsync(
                    request.Attempt.GatewayRecordId, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            var prefix = request.Reason == OperatorReconnectReason.PostBootstrapHandoff
                ? "[ConnMgr] Post-bootstrap operator reconnect failed"
                : "[ConnMgr] Operator token recovery reconnect failed";
            _logger.Warn($"{prefix}: {ex.Message}");
            if (request.Reason == OperatorReconnectReason.PostBootstrapHandoff)
            {
                _diagnostics.Record(
                    "credential",
                    "Post-bootstrap operator reconnect failed",
                    ex.Message);
            }
        }
    }

    void IV2SignatureRequirementSink.RememberGatewayNeedsV2Signature(
        string gatewayRecordId,
        bool markActiveAttempt) =>
        RememberGatewayNeedsV2Signature(gatewayRecordId, markActiveAttempt);

    OperatorApprovalGatewayLease?
        IOperatorApprovalGatewayLeaseSource.TryAcquireOperatorApprovalGateway(
            NodeAttemptStamp attempt)
    {
        if (!_nodeConnectionCoordinator.IsCurrentNodeAttempt(attempt) ||
            attempt.GatewayAttempt.GatewayRecordId is null ||
            !string.Equals(
                _activeGatewayRecordId,
                attempt.GatewayAttempt.GatewayRecordId,
                StringComparison.Ordinal) ||
            _activeLifecycle?.DataClient is not { } client)
        {
            return null;
        }

        return new OperatorApprovalGatewayLease(attempt, client);
    }

    // ─── Helpers ───

    private void EmitStateChanged()
    {
        var snapshot = _stateMachine.Current;
        RecordTelemetryStateTransitions(snapshot);
        // Always fire when any part of the snapshot changed — not just OverallState.
        // Node sub-state changes (e.g. Idle→PairingRequired) may not change OverallState
        // but the UI still needs to update.
        StateChanged?.Invoke(this, snapshot);
    }

    private void StartOperatorTelemetryAttempt(string operation, long generation)
    {
        var tags = new[]
        {
            OpenClawTelemetryTag.String(RoleTag, "operator"),
            OpenClawTelemetryTag.String(OperationTag, operation),
            OpenClawTelemetryTag.String(OpenClawTelemetryTagKey.Source, "gateway_connection")
        };
        var rootActivity = OpenClawTelemetry.StartDetachedActivity(
            operation == "connect" ? OperatorConnectSpanName : OperatorReconnectSpanName,
            tags);
        var attempt = new TelemetryAttempt(
            generation,
            operation,
            Stopwatch.GetTimestamp(),
            rootActivity)
        {
            PhaseActivity = rootActivity == null
                ? null
                : OpenClawTelemetry.StartDetachedActivity(
                    OperatorPrepareSpanName,
                    rootActivity.Context,
                    tags)
        };
        TelemetryAttempt? superseded;

        lock (_telemetryLock)
        {
            superseded = _operatorTelemetryAttempt;
            _operatorTelemetryAttempt = attempt;
        }

        if (superseded != null)
            FinishConnectionTelemetryAttempt(superseded, "operator", "superseded", null);
        OpenClawTelemetry.Add(ConnectionAttempts, tags: tags);
    }

    private void TransitionOperatorTelemetryPhase(long generation, string spanName)
    {
        TelemetryAttempt attempt;
        Activity? previousPhase;
        ActivityContext parentContext;
        string operation;
        long phaseGeneration;

        lock (_telemetryLock)
        {
            if (_operatorTelemetryAttempt is not { } active ||
                active.Generation != generation ||
                active.Activity == null)
            {
                return;
            }

            attempt = active;
            previousPhase = attempt.PhaseActivity;
            attempt.PhaseActivity = null;
            phaseGeneration = ++attempt.PhaseGeneration;
            parentContext = attempt.Activity.Context;
            operation = attempt.Operation;
        }

        FinishTelemetryActivity(previousPhase, "success", null);
        var nextPhase = OpenClawTelemetry.StartDetachedActivity(
            spanName,
            parentContext,
            [
                OpenClawTelemetryTag.String(RoleTag, "operator"),
                OpenClawTelemetryTag.String(OperationTag, operation),
                OpenClawTelemetryTag.String(OpenClawTelemetryTagKey.Source, "gateway_connection")
            ]);

        var accepted = false;
        lock (_telemetryLock)
        {
            if (ReferenceEquals(_operatorTelemetryAttempt, attempt) &&
                attempt.PhaseGeneration == phaseGeneration)
            {
                attempt.PhaseActivity = nextPhase;
                accepted = true;
            }
        }

        if (!accepted)
            FinishTelemetryActivity(nextPhase, "superseded", null);
    }

    private void CompleteOperatorTelemetryAttempt(
        long generation,
        string outcome,
        ConnectionErrorCategory? errorCategory = null)
    {
        TelemetryAttempt? attempt;
        lock (_telemetryLock)
        {
            if (_operatorTelemetryAttempt is not { } active ||
                active.Generation != generation)
                return;

            attempt = active;
            _operatorTelemetryAttempt = null;
        }

        FinishConnectionTelemetryAttempt(attempt, "operator", outcome, errorCategory);
    }

    private void CancelOperatorTelemetryAttempt(
        string outcome,
        ConnectionErrorCategory? errorCategory)
    {
        TelemetryAttempt? attempt;
        lock (_telemetryLock)
        {
            attempt = _operatorTelemetryAttempt;
            _operatorTelemetryAttempt = null;
        }

        if (attempt != null)
            FinishConnectionTelemetryAttempt(attempt, "operator", outcome, errorCategory);
    }

    private static void FinishConnectionTelemetryAttempt(
        TelemetryAttempt attempt,
        string role,
        string outcome,
        ConnectionErrorCategory? errorCategory)
    {
        var tags = new List<OpenClawTelemetryTag>
        {
            OpenClawTelemetryTag.String(RoleTag, role),
            OpenClawTelemetryTag.String(OperationTag, attempt.Operation),
            OpenClawTelemetryTag.String(OpenClawTelemetryTagKey.Outcome, outcome)
        };
        var compatibility = attempt.ProtocolCompatibility;
        tags.Add(OpenClawTelemetryTag.Number(
            OpenClawTelemetryTagKey.ClientProtocol,
            GatewayProtocolContract.CurrentVersion));
        tags.Add(OpenClawTelemetryTag.String(
            OpenClawTelemetryTagKey.GatewayProtocol,
            compatibility.GatewayProtocol switch
            {
                < GatewayProtocolContract.MinimumSupportedVersion => "older",
                > GatewayProtocolContract.MaximumSupportedVersion => "newer",
                not null => "current",
                _ => "unknown"
            }));
        tags.Add(OpenClawTelemetryTag.String(
            OpenClawTelemetryTagKey.ProtocolCompatibility,
            compatibility.NormalizedState));
        if (errorCategory.HasValue)
        {
            tags.Add(OpenClawTelemetryTag.String(
                OpenClawTelemetryTagKey.ErrorCategory,
                errorCategory.Value.ToString().ToLowerInvariant()));
        }
        FinishTelemetryActivity(attempt.PhaseActivity, outcome, errorCategory);
        FinishTelemetryActivity(attempt.Activity, outcome, errorCategory, tags);

        OpenClawTelemetry.Record(
            ConnectionAttemptDuration,
            Stopwatch.GetElapsedTime(attempt.StartTimestamp).TotalMilliseconds,
            tags);
    }

    private static void FinishTelemetryActivity(
        Activity? activity,
        string outcome,
        ConnectionErrorCategory? errorCategory,
        IEnumerable<OpenClawTelemetryTag>? tags = null)
    {
        if (activity == null)
            return;

        if (tags != null)
        {
            foreach (var tag in tags)
                activity.SetTag(tag.Key, tag.Value);
        }
        else
        {
            activity.SetTag(OpenClawTelemetryTagKey.Outcome.ToTelemetryName(), outcome);
            if (errorCategory.HasValue)
            {
                activity.SetTag(
                    OpenClawTelemetryTagKey.ErrorCategory.ToTelemetryName(),
                    errorCategory.Value.ToString().ToLowerInvariant());
            }
        }

        activity.SetStatus(
            outcome is "failure" or "pairing_rejected"
                ? ActivityStatusCode.Error
                : outcome == "success"
                    ? ActivityStatusCode.Ok
                    : ActivityStatusCode.Unset);
        OpenClawTelemetry.StopDetachedActivity(activity);
    }

    private void RecordTelemetryStateTransitions(GatewayConnectionSnapshot snapshot)
    {
        GatewayConnectionSnapshot previous;
        lock (_telemetryLock)
        {
            previous = _lastTelemetrySnapshot;
            _lastTelemetrySnapshot = snapshot;
        }

        RecordTelemetryStateTransition("operator", previous.OperatorState, snapshot.OperatorState);
        RecordTelemetryStateTransition("node", previous.NodeState, snapshot.NodeState);
        RecordTelemetryStateTransition("overall", previous.OverallState, snapshot.OverallState);
    }

    private static void RecordTelemetryStateTransition<TState>(
        string scope,
        TState from,
        TState to)
        where TState : struct, Enum
    {
        if (EqualityComparer<TState>.Default.Equals(from, to))
            return;

        OpenClawTelemetry.Add(
            ConnectionStateTransitions,
            tags:
            [
                OpenClawTelemetryTag.String(StateScopeTag, scope),
                OpenClawTelemetryTag.String(StateFromTag, from.ToString().ToLowerInvariant()),
                OpenClawTelemetryTag.String(StateToTag, to.ToString().ToLowerInvariant())
            ]);
    }

    private async Task PrepareNativeGatewayTargetAsync(GatewayRecord record)
    {
        if (_nativeGatewayRecord is not null &&
            (!string.Equals(_nativeGatewayRecord.Id, record.Id, StringComparison.Ordinal) ||
             !string.Equals(_nativeGatewayRecord.Url, record.Url, StringComparison.Ordinal) ||
             !string.Equals(_nativeGatewayRecord.NativePackageFamilyName, record.NativePackageFamilyName, StringComparison.Ordinal) ||
             _nativeGatewayRecord.IsLocal != record.IsLocal ||
             _nativeGatewayRecord.SshTunnel != record.SshTunnel))
        {
            await StopNativeGatewayAsync();
        }
        if (record.NativePackageFamilyName is not null)
            _nativeGatewayRecord = record;
    }

    private async Task StopNativeGatewayAsync()
    {
        if (_nativeGatewayRuntime is not null && _nativeGatewayRecord is not null)
            await _nativeGatewayRuntime.StopAsync(CancellationToken.None).ConfigureAwait(false);
        _nativeGatewayRecord = null;
    }

    private async Task DisposeActiveClientAsync()
    {
        await _nodeConnectionCoordinator.RetireAsync().ConfigureAwait(false);
        _devicePairApprovalCoordinator.Reset();

        var old = _activeLifecycle;
        var oldGatewayRecordId = _activeGatewayRecordId;
        _activeLifecycle = null;
        _activeGatewayRecordId = null;
        _activeSshTunnel = null;
        if (old != null)
        {
            OperatorClientChanged?.Invoke(this, new OperatorClientChangedEventArgs
            {
                OldClient = old.DataClient,
                NewClient = null,
                OldGatewayRecordId = oldGatewayRecordId,
            });
            old.Dispose();
        }
    }

    private async Task<bool> WaitWithTimeoutAsync(Task task, TimeSpan timeout, string operation)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false);
        if (completed != task)
        {
            _logger.Warn($"[ConnMgr] {operation} timed out after {timeout.TotalSeconds:F1}s");
            return false;
        }

        await task.ConfigureAwait(false);
        return true;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public ValueTask DisposeAsync()
    {
        var task = EnsureDisposeTask();
        return new ValueTask(task);
    }

    public void Dispose()
    {
        ObserveBackgroundFault(EnsureDisposeTask(), "[ConnMgr] Dispose error");
    }

    private Task EnsureDisposeTask()
    {
        lock (_disposeLock)
        {
            return _disposeTask ??= DisposeCoreAsync();
        }
    }

    private async Task DisposeCoreAsync()
    {
        if (_disposed) return;
        _disposed = true;
        CancelOperatorTelemetryAttempt("disposed", ConnectionErrorCategory.Disposed);
        try { Volatile.Read(ref _manualSshRestartCts)?.Cancel(); }
        catch (ObjectDisposedException) { }
        _bootstrapTokenLifecycle.Stop();
        _operationCts?.Cancel();

        // Unsubscribe from node events before disposing the semaphore
        // to prevent guarded async handlers from racing the disposed semaphore.
        if (_nodeConnector != null)
        {
            _nodeConnector.StatusChanged -= OnNodeStatusChanged;
            _nodeConnector.PairingStatusChanged -= OnNodePairingStatusChanged;
            _nodeConnector.DeviceTokenReceived -= OnNodeDeviceTokenReceived;
            if (_nodeConnector is INodeConnectorTelemetryEvents telemetryEvents)
            {
                telemetryEvents.TransportConnected -= OnNodeTransportConnected;
                telemetryEvents.ConnectionFailure -= OnNodeConnectionFailure;
                telemetryEvents.ProtocolCompatibilityChanged -= OnNodeProtocolCompatibilityChanged;
            }
        }
        await _devicePairApprovalCoordinator.StopAsync().ConfigureAwait(false);
        await _nodeConnectionCoordinator.StopAsync().ConfigureAwait(false);
        // Acquire semaphore briefly to ensure no in-flight reconnect/switch is mid-transition.
        // Use a short timeout — if something is stuck, proceed with disposal anyway,
        // but do not dispose the semaphore out from under the holder.
        var semaphoreEntered = false;
        try
        {
            semaphoreEntered = await _transitionSemaphore.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            if (!semaphoreEntered)
                _logger.Warn("[ConnMgr] Dispose timed out waiting for transition semaphore");
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            _stateMachine.TryTransition(ConnectionTrigger.Disposed);
            await DisposeActiveClientAsync();
            // Stop tunnel on app shutdown with timeout to avoid stalling exit.
            if (_tunnelManager?.IsActive == true)
            {
                try { await WaitWithTimeoutAsync(_tunnelManager.StopAsync(), TimeSpan.FromSeconds(3), "Tunnel stop"); }
                catch (Exception ex) { _logger.Warn($"[ConnMgr] Tunnel stop error during dispose: {ex.Message}"); }
            }
            _operationCts?.Dispose();
            _operationCts = null;
        }
        finally
        {
            if (_nativeGatewayRuntime is not null)
            {
                try { await _nativeGatewayRuntime.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { _logger.Warn($"[ConnMgr] Native gateway dispose failed: {ex.Message}"); }
            }
            if (semaphoreEntered)
            {
                try { _transitionSemaphore.Release(); }
                catch (Exception ex) { _logger.Debug($"[ConnMgr] Dispose: transition semaphore release failed: {ex.Message}"); }
                _transitionSemaphore.Dispose();
            }

            // slopwatch-ignore: SW003 Best-effort disposal of the lifecycle lease; failure cannot improve caller state.
            try { _gatewayLifecycleLease.Dispose(); }
            catch (Exception ex) { _logger.Debug($"[ConnMgr] Dispose: lifecycle lease dispose failed: {ex.Message}"); }

            GC.SuppressFinalize(this);
        }
    }

    private sealed record TelemetryAttempt(
        long Generation,
        string Operation,
        long StartTimestamp,
        Activity? Activity)
    {
        public Activity? PhaseActivity { get; set; }
        public string? PhaseName { get; set; }
        public long PhaseGeneration { get; set; }
        public GatewayProtocolCompatibility ProtocolCompatibility { get; set; } =
            GatewayProtocolCompatibility.Unknown;
    }

    private void ObserveBackgroundFault(Task task, string message)
    {
        if (task.IsFaulted)
        {
            _logger.Warn($"{message}: {task.Exception.GetBaseException().Message}");
            return;
        }

        if (task.IsCanceled)
        {
            _logger.Warn($"{message}: canceled");
            return;
        }

        if (!task.IsCompleted)
        {
            _ = task.ContinueWith(
                t => _logger.Warn($"{message}: {t.Exception!.GetBaseException().Message}"),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}

/// <summary>
/// Logger that tees messages to both the underlying logger and the diagnostics ring buffer.
/// Client handshake logs tagged with [HANDSHAKE] appear in the Connection Status timeline.
/// </summary>
internal sealed class DiagnosticTeeLogger : IOpenClawLogger
{
    private readonly IOpenClawLogger _inner;
    private readonly ConnectionDiagnostics _diagnostics;

    public DiagnosticTeeLogger(IOpenClawLogger inner, ConnectionDiagnostics diagnostics)
    {
        _inner = inner;
        _diagnostics = diagnostics;
    }

    public void Info(string message)
    {
        _inner.Info(message);
        // Forward handshake-related and connection-relevant messages to timeline
        if (message.Contains("[HANDSHAKE]") || message.Contains("challenge") ||
            message.Contains("hello-ok") || message.Contains("Handshake") ||
            message.Contains("  role=") || message.Contains("  scopes=") ||
            message.Contains("  deviceId=") || message.Contains("  nonce=") ||
            message.Contains("  signedAt=") || message.Contains("  sigToken") ||
            message.Contains("  signature ") || message.Contains("  isBootstrap") ||
            message.Contains("signed:") || message.Contains("auth:") ||
            message.Contains("gateway connected") || message.Contains("gateway reconnecting") ||
            message.Contains("[NODE]"))
        {
            // Strip redundant [HANDSHAKE] prefix since the category tag already shows "handshake"
            var clean = message.Replace("[HANDSHAKE] ", "");
            _diagnostics.Record("handshake", clean);
        }
    }

    public void Debug(string message) => _inner.Debug(message);

    public void Trace(string message) => _inner.Trace(message);

    public void Warn(string message)
    {
        _inner.Warn(message);
        var clean = message.Replace("[HANDSHAKE] ", "").Replace("[NODE] ", "");
        _diagnostics.Record("warning", clean);
    }

    public void Error(string message, Exception? ex = null)
    {
        _inner.Error(message, ex);
        _diagnostics.Record("error", message);
    }
}
