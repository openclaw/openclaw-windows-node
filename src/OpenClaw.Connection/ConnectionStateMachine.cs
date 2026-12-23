using OpenClaw.Connection.NativeGateway;

namespace OpenClaw.Connection;

/// <summary>
/// Pure-logic state machine enforcing valid operator sub-FSM transitions.
/// Not thread-safe — callers must serialize access via a semaphore.
/// Owns no I/O, no events, no async methods.
/// </summary>
internal sealed class ConnectionStateMachine
{
    public GatewayConnectionSnapshot Current { get; set; } = GatewayConnectionSnapshot.Idle;

    private RoleConnectionState _operatorState = RoleConnectionState.Idle;
    private RoleConnectionState _nodeState = RoleConnectionState.Idle;
    private string? _operatorError;
    private OpenClaw.Shared.GatewayErrorKind? _operatorErrorKind;
    private NativeGatewayMaintenanceNotice? _gatewayMaintenance;
    private NativeGatewayRecoveryCapabilities? _gatewayRecoveryCapabilities;
    private string? _nodeError;
    private OpenClaw.Shared.GatewayErrorKind? _nodeErrorKind;
    private OpenClaw.Shared.GatewayProtocolCompatibility _operatorProtocolCompatibility =
        OpenClaw.Shared.GatewayProtocolCompatibility.Unknown;
    private OpenClaw.Shared.GatewayProtocolCompatibility _nodeProtocolCompatibility =
        OpenClaw.Shared.GatewayProtocolCompatibility.Unknown;
    private string? _operatorCredentialSource;
    private string? _nodeCredentialSource;
    private GatewayCredentialResolutionStatus? _operatorCredentialStatus;
    private GatewayCredentialResolutionStatus? _nodeCredentialStatus;
    private bool _operatorCredentialFallbackUsed;
    private bool _nodeCredentialFallbackUsed;
    private bool _operatorCredentialBootstrapRequired;
    private bool _nodeCredentialBootstrapRequired;
    private string? _operatorCredentialDetail;
    private string? _nodeCredentialDetail;
    private bool _nodeEnabled;

    /// <summary>
    /// Attempt to apply a trigger to the operator or node sub-FSM.
    /// Returns true if the transition was valid, false otherwise.
    /// Updates <see cref="Current"/> on success.
    /// </summary>
    public bool TryTransition(ConnectionTrigger trigger, string? detail = null)
    {
        if (!CanTransition(trigger))
            return false;

        ApplyTransition(trigger, detail);
        RebuildSnapshot();
        return true;
    }

    /// <summary>Check whether a trigger is currently valid.</summary>
    public bool CanTransition(ConnectionTrigger trigger)
    {
        return trigger switch
        {
            // ─── Operator triggers ───
            ConnectionTrigger.ConnectRequested =>
                _operatorState is RoleConnectionState.Idle or RoleConnectionState.Error,

            ConnectionTrigger.ConnectRequestSent =>
                _operatorState == RoleConnectionState.Connecting,

            ConnectionTrigger.ChallengeReceived =>
                _operatorState == RoleConnectionState.Connecting,

            ConnectionTrigger.WebSocketConnected =>
                _operatorState is RoleConnectionState.Connecting or RoleConnectionState.Error,

            ConnectionTrigger.HandshakeSucceeded =>
                _operatorState is RoleConnectionState.Connecting
                    or RoleConnectionState.PairingRequired
                    or RoleConnectionState.Error,

            ConnectionTrigger.PairingPending =>
                _operatorState is RoleConnectionState.Connecting or RoleConnectionState.Connected or RoleConnectionState.Error,

            ConnectionTrigger.PairingApproved =>
                _operatorState == RoleConnectionState.PairingRequired,

            ConnectionTrigger.PairingRejected =>
                _operatorState is RoleConnectionState.Connecting or RoleConnectionState.PairingRequired,

            ConnectionTrigger.AuthenticationFailed =>
                _operatorState == RoleConnectionState.Connecting,

            ConnectionTrigger.RateLimited =>
                _operatorState is RoleConnectionState.Connecting or RoleConnectionState.Connected,

            ConnectionTrigger.WebSocketDisconnected =>
                _operatorState is RoleConnectionState.Connecting or RoleConnectionState.Connected
                    or RoleConnectionState.PairingRequired,

            ConnectionTrigger.WebSocketError =>
                _operatorState is RoleConnectionState.Connecting or RoleConnectionState.Connected,

            ConnectionTrigger.DisconnectRequested =>
                _operatorState is not RoleConnectionState.Idle,

            ConnectionTrigger.ReconnectScheduled =>
                _operatorState == RoleConnectionState.Error,

            ConnectionTrigger.ReconnectSuppressed =>
                _operatorState == RoleConnectionState.Error,

            ConnectionTrigger.Cancelled =>
                _operatorState == RoleConnectionState.Connecting,

            ConnectionTrigger.Disposed =>
                true, // from any state

            // ─── Node triggers ───
            ConnectionTrigger.NodeConnected =>
                _nodeState is RoleConnectionState.Connecting or RoleConnectionState.Idle,

            ConnectionTrigger.NodeDisconnected =>
                _nodeState is not RoleConnectionState.Idle and not RoleConnectionState.Disabled,

            ConnectionTrigger.NodePairingRequired =>
                _nodeState is RoleConnectionState.Connecting or RoleConnectionState.Connected or RoleConnectionState.Error,

            ConnectionTrigger.NodePaired =>
                _nodeState == RoleConnectionState.PairingRequired,

            ConnectionTrigger.NodePairingRejected =>
                _nodeState is RoleConnectionState.Connecting or RoleConnectionState.PairingRequired,

            ConnectionTrigger.NodeError =>
                _nodeState is not RoleConnectionState.Idle and not RoleConnectionState.Disabled,

            ConnectionTrigger.NodeRateLimited =>
                _nodeState is RoleConnectionState.Connecting or RoleConnectionState.Connected,

            _ => false
        };
    }

    /// <summary>Set node enabled/disabled. Updates snapshot.</summary>
    public void SetNodeEnabled(bool enabled)
    {
        _nodeEnabled = enabled;
        if (!enabled)
        {
            _nodeState = RoleConnectionState.Disabled;
            _nodeError = null;
            _nodeErrorKind = null;
            _nodeProtocolCompatibility = OpenClaw.Shared.GatewayProtocolCompatibility.Unknown;
            _nodeCredentialSource = null;
            _nodeCredentialStatus = null;
            _nodeCredentialFallbackUsed = false;
            _nodeCredentialBootstrapRequired = false;
            _nodeCredentialDetail = null;
        }
        else if (_nodeState == RoleConnectionState.Disabled)
        {
            _nodeState = RoleConnectionState.Idle;
            _nodeError = null;
            _nodeErrorKind = null;
            _nodeProtocolCompatibility = OpenClaw.Shared.GatewayProtocolCompatibility.Unknown;
        }
        RebuildSnapshot();
    }

    /// <summary>Reset to idle state.</summary>
    public void Reset()
    {
        _operatorState = RoleConnectionState.Idle;
        _nodeState = _nodeEnabled ? RoleConnectionState.Idle : RoleConnectionState.Disabled;
        _operatorError = null;
        _operatorErrorKind = null;
        _gatewayMaintenance = null;
        _gatewayRecoveryCapabilities = null;
        _nodeError = null;
        _nodeErrorKind = null;
        _operatorProtocolCompatibility = OpenClaw.Shared.GatewayProtocolCompatibility.Unknown;
        _nodeProtocolCompatibility = OpenClaw.Shared.GatewayProtocolCompatibility.Unknown;
        _operatorCredentialSource = null;
        _nodeCredentialSource = null;
        _operatorCredentialStatus = null;
        _nodeCredentialStatus = null;
        _operatorCredentialFallbackUsed = false;
        _nodeCredentialFallbackUsed = false;
        _operatorCredentialBootstrapRequired = false;
        _nodeCredentialBootstrapRequired = false;
        _operatorCredentialDetail = null;
        _nodeCredentialDetail = null;
        RebuildSnapshot();
    }

    /// <summary>Start the node sub-FSM in Connecting state.</summary>
    public void StartNodeConnecting()
    {
        if (_nodeState is RoleConnectionState.Idle or RoleConnectionState.Error)
        {
            _nodeState = RoleConnectionState.Connecting;
            _nodeError = null;
            _nodeErrorKind = null;
            _nodeProtocolCompatibility = OpenClaw.Shared.GatewayProtocolCompatibility.Unknown;
            RebuildSnapshot();
        }
    }

    /// <summary>Update the operator device ID in the snapshot.</summary>
    internal void SetOperatorDeviceId(string? deviceId)
    {
        Current = Current with { OperatorDeviceId = deviceId };
    }

    internal void SetOperatorCredentialSource(string? source)
    {
        _operatorCredentialSource = source;
        _operatorCredentialStatus = string.IsNullOrEmpty(source)
            ? null
            : GatewayCredentialResolutionStatus.Resolved;
        _operatorCredentialFallbackUsed = false;
        _operatorCredentialBootstrapRequired = false;
        _operatorCredentialDetail = null;
        RebuildSnapshot();
    }

    internal void SetOperatorCredentialResolution(GatewayCredentialResolution resolution)
    {
        _operatorCredentialSource = resolution.Credential?.Source;
        _operatorCredentialStatus = resolution.Status;
        _operatorCredentialFallbackUsed = resolution.FallbackUsed;
        _operatorCredentialBootstrapRequired = resolution.BootstrapRequired;
        _operatorCredentialDetail = resolution.Detail;
        RebuildSnapshot();
    }

    internal void SetOperatorErrorKind(OpenClaw.Shared.GatewayErrorKind? kind)
    {
        _operatorErrorKind = kind;
        RebuildSnapshot();
    }

    internal void SetOperatorGatewayMaintenance(
        NativeGatewayMaintenanceNotice? maintenance,
        NativeGatewayRecoveryCapabilities? recoveryCapabilities)
    {
        _gatewayMaintenance = maintenance;
        _gatewayRecoveryCapabilities = recoveryCapabilities;
        RebuildSnapshot();
    }

    internal void SetOperatorProtocolCompatibility(
        OpenClaw.Shared.GatewayProtocolCompatibility compatibility)
    {
        _operatorProtocolCompatibility = compatibility;
        RebuildSnapshot();
    }

    internal void SetNodeErrorKind(OpenClaw.Shared.GatewayErrorKind? kind)
    {
        _nodeErrorKind = kind;
        RebuildSnapshot();
    }

    internal void SetNodeProtocolCompatibility(
        OpenClaw.Shared.GatewayProtocolCompatibility compatibility)
    {
        _nodeProtocolCompatibility = compatibility;
        RebuildSnapshot();
    }

    /// <summary>Update node info (device ID, pairing status, optional request ID) in the snapshot.</summary>
    internal void SetNodeInfo(
        string? deviceId,
        OpenClaw.Shared.PairingStatus pairingStatus,
        string? pairingRequestId = null,
        OpenClaw.Shared.PairingApprovalKind? pairingApprovalKind = null)
    {
        var requestId = pairingStatus == OpenClaw.Shared.PairingStatus.Pending
            ? pairingRequestId
            : null;
        var explicitApprovalKind = pairingApprovalKind is { } kind && kind != OpenClaw.Shared.PairingApprovalKind.Unknown
            ? kind
            : (OpenClaw.Shared.PairingApprovalKind?)null;
        var approvalKind = pairingStatus == OpenClaw.Shared.PairingStatus.Pending && !string.IsNullOrWhiteSpace(requestId)
            ? explicitApprovalKind ??
              (string.Equals(requestId, Current.NodePairingRequestId, StringComparison.Ordinal)
                  ? Current.NodePairingApprovalKind
                  : OpenClaw.Shared.PairingApprovalKind.Unknown)
            : OpenClaw.Shared.PairingApprovalKind.Unknown;

        Current = Current with
        {
            NodeDeviceId = deviceId,
            NodePairingStatus = pairingStatus,
            NodePairingRequestId = requestId,
            NodePairingApprovalKind = approvalKind
        };
    }

    internal void SetNodeCredentialSource(string? source)
    {
        _nodeCredentialSource = source;
        _nodeCredentialStatus = string.IsNullOrEmpty(source)
            ? null
            : GatewayCredentialResolutionStatus.Resolved;
        _nodeCredentialFallbackUsed = false;
        _nodeCredentialBootstrapRequired = false;
        _nodeCredentialDetail = null;
        RebuildSnapshot();
    }

    internal void SetNodeCredentialResolution(GatewayCredentialResolution resolution)
    {
        _nodeCredentialSource = resolution.Credential?.Source;
        _nodeCredentialStatus = resolution.Status;
        _nodeCredentialFallbackUsed = resolution.FallbackUsed;
        _nodeCredentialBootstrapRequired = resolution.BootstrapRequired;
        _nodeCredentialDetail = resolution.Detail;
        RebuildSnapshot();
    }

    internal void BlockNodeStart(string detail, bool preserveCredentialResolution = false)
    {
        _nodeEnabled = true;
        _nodeState = RoleConnectionState.Error;
        _nodeError = detail;
        _nodeCredentialSource = null;
        if (!preserveCredentialResolution)
        {
            _nodeCredentialStatus = null;
            _nodeCredentialFallbackUsed = false;
            _nodeCredentialBootstrapRequired = false;
            _nodeCredentialDetail = null;
        }
        else
        {
            _nodeCredentialStatus ??= GatewayCredentialResolutionStatus.Missing;
            _nodeCredentialDetail ??= detail;
        }
        RebuildSnapshot();
    }

    /// <summary>Update the operator pairing request ID in the snapshot.</summary>
    internal void SetOperatorPairingRequestId(string? requestId)
    {
        Current = Current with { OperatorPairingRequestId = requestId };
    }

    private void ApplyTransition(ConnectionTrigger trigger, string? detail)
    {
        switch (trigger)
        {
            // ─── Operator transitions ───
            case ConnectionTrigger.ConnectRequested:
                _operatorState = RoleConnectionState.Connecting;
                _operatorError = null;
                _operatorErrorKind = null;
                _gatewayMaintenance = null;
                _gatewayRecoveryCapabilities = null;
                _operatorProtocolCompatibility = OpenClaw.Shared.GatewayProtocolCompatibility.Unknown;
                break;

            case ConnectionTrigger.ConnectRequestSent:
            case ConnectionTrigger.ChallengeReceived:
            case ConnectionTrigger.WebSocketConnected:
                // Stay in Connecting — these are sub-steps of the connect sequence
                break;

            case ConnectionTrigger.HandshakeSucceeded:
                _operatorState = RoleConnectionState.Connected;
                _operatorError = null;
                _operatorErrorKind = null;
                _gatewayMaintenance = null;
                _gatewayRecoveryCapabilities = null;
                break;

            case ConnectionTrigger.PairingPending:
                _operatorState = RoleConnectionState.PairingRequired;
                break;

            case ConnectionTrigger.PairingApproved:
                _operatorState = RoleConnectionState.Connecting;
                break;

            case ConnectionTrigger.PairingRejected:
                _operatorState = RoleConnectionState.Error;
                _operatorError = detail ?? "Pairing rejected";
                _operatorErrorKind = OpenClaw.Shared.GatewayErrorKind.PairingRejected;
                break;

            case ConnectionTrigger.AuthenticationFailed:
                _operatorState = RoleConnectionState.Error;
                _operatorError = detail ?? "Authentication failed";
                _operatorErrorKind ??= OpenClaw.Shared.GatewayErrorClassifier.ClassifyWithCode(_operatorError);
                break;

            case ConnectionTrigger.RateLimited:
                _operatorState = RoleConnectionState.Error;
                _operatorError = detail ?? "Rate limited";
                _operatorErrorKind = OpenClaw.Shared.GatewayErrorKind.RateLimited;
                break;

            case ConnectionTrigger.WebSocketDisconnected:
                if (_operatorState == RoleConnectionState.PairingRequired)
                {
                    // Gateway closes WebSocket after PAIRING_REQUIRED — stay in PairingRequired
                    // (don't transition to Error; user needs to approve then reconnect)
                }
                else
                {
                    _operatorState = RoleConnectionState.Connecting;
                    _operatorError = null;
                    _operatorErrorKind = null;
                }
                break;

            case ConnectionTrigger.WebSocketError:
                _operatorState = RoleConnectionState.Error;
                _operatorError = detail ?? "WebSocket error";
                _operatorErrorKind ??= OpenClaw.Shared.GatewayErrorClassifier.Classify(_operatorError);
                break;

            case ConnectionTrigger.DisconnectRequested:
            case ConnectionTrigger.Disposed:
                _operatorState = RoleConnectionState.Idle;
                _nodeState = _nodeEnabled ? RoleConnectionState.Idle : RoleConnectionState.Disabled;
                _operatorError = null;
                _operatorErrorKind = null;
                _gatewayMaintenance = null;
                _gatewayRecoveryCapabilities = null;
                _nodeError = null;
                _nodeErrorKind = null;
                _operatorProtocolCompatibility = OpenClaw.Shared.GatewayProtocolCompatibility.Unknown;
                _nodeProtocolCompatibility = OpenClaw.Shared.GatewayProtocolCompatibility.Unknown;
                _operatorCredentialSource = null;
                _nodeCredentialSource = null;
                _operatorCredentialStatus = null;
                _nodeCredentialStatus = null;
                _operatorCredentialFallbackUsed = false;
                _nodeCredentialFallbackUsed = false;
                _operatorCredentialBootstrapRequired = false;
                _nodeCredentialBootstrapRequired = false;
                _operatorCredentialDetail = null;
                _nodeCredentialDetail = null;
                break;

            case ConnectionTrigger.ReconnectScheduled:
                _operatorState = RoleConnectionState.Connecting;
                _operatorError = null;
                _operatorErrorKind = null;
                _gatewayMaintenance = null;
                _gatewayRecoveryCapabilities = null;
                _operatorProtocolCompatibility = OpenClaw.Shared.GatewayProtocolCompatibility.Unknown;
                break;

            case ConnectionTrigger.ReconnectSuppressed:
                // No-op; stay in Error
                break;

            case ConnectionTrigger.Cancelled:
                _operatorState = RoleConnectionState.Idle;
                _operatorError = null;
                _operatorErrorKind = null;
                _gatewayMaintenance = null;
                _gatewayRecoveryCapabilities = null;
                break;

            // ─── Node transitions ───
            case ConnectionTrigger.NodeConnected:
                _nodeState = RoleConnectionState.Connected;
                _nodeError = null;
                _nodeErrorKind = null;
                break;

            case ConnectionTrigger.NodeDisconnected:
                if (_nodeErrorKind == OpenClaw.Shared.GatewayErrorKind.ProtocolMismatch)
                    break;

                _nodeState = RoleConnectionState.Idle;
                _nodeError = null;
                _nodeErrorKind = null;
                _nodeProtocolCompatibility = OpenClaw.Shared.GatewayProtocolCompatibility.Unknown;
                break;

            case ConnectionTrigger.NodePairingRequired:
                _nodeState = RoleConnectionState.PairingRequired;
                _nodeError = null;
                _nodeErrorKind = null;
                break;

            case ConnectionTrigger.NodePaired:
                _nodeState = RoleConnectionState.Connected;
                _nodeError = null;
                _nodeErrorKind = null;
                break;

            case ConnectionTrigger.NodePairingRejected:
                _nodeState = RoleConnectionState.PairingRejected;
                _nodeError = detail ?? "Node pairing rejected";
                break;

            case ConnectionTrigger.NodeError:
                _nodeState = RoleConnectionState.Error;
                _nodeError = detail ?? "Node error";
                break;

            case ConnectionTrigger.NodeRateLimited:
                _nodeState = RoleConnectionState.RateLimited;
                _nodeError = detail ?? "Node rate limited";
                break;
        }
    }

    private void RebuildSnapshot()
    {
        var (protocolCompatibility, protocolRole) =
            GatewayConnectionSnapshot.DeriveProtocolCompatibility(
                _operatorProtocolCompatibility,
                _nodeProtocolCompatibility,
                _nodeEnabled);
        Current = Current with
        {
            OverallState = GatewayConnectionSnapshot.DeriveOverall(_operatorState, _nodeState, _nodeEnabled),
            OperatorState = _operatorState,
            OperatorError = _operatorError,
            OperatorErrorKind = _operatorErrorKind,
            GatewayMaintenance = _gatewayMaintenance,
            GatewayRecoveryCapabilities = _gatewayRecoveryCapabilities,
            OperatorCredentialSource = _operatorCredentialSource,
            OperatorCredentialStatus = _operatorCredentialStatus,
            OperatorCredentialFallbackUsed = _operatorCredentialFallbackUsed,
            OperatorCredentialBootstrapRequired = _operatorCredentialBootstrapRequired,
            OperatorCredentialDetail = _operatorCredentialDetail,
            OperatorProtocolCompatibility = _operatorProtocolCompatibility,
            OperatorPairingRequired = _operatorState == RoleConnectionState.PairingRequired,
            // Clear requestId when no longer in PairingRequired to prevent stale reads
            OperatorPairingRequestId = _operatorState == RoleConnectionState.PairingRequired
                ? Current.OperatorPairingRequestId : null,
            NodeConnectionIntended = _nodeEnabled,
            NodeState = _nodeState,
            NodeError = _nodeError,
            NodeErrorKind = _nodeErrorKind,
            NodeCredentialSource = _nodeCredentialSource,
            NodeCredentialStatus = _nodeCredentialStatus,
            NodeCredentialFallbackUsed = _nodeCredentialFallbackUsed,
            NodeCredentialBootstrapRequired = _nodeCredentialBootstrapRequired,
            NodeCredentialDetail = _nodeCredentialDetail,
            NodeProtocolCompatibility = _nodeProtocolCompatibility,
            ProtocolCompatibility = protocolCompatibility,
            ProtocolCompatibilityRole = protocolRole,
            // Clear requestId when no longer in PairingRequired to prevent stale reads
            NodePairingRequestId = _nodeState == RoleConnectionState.PairingRequired
                ? Current.NodePairingRequestId : null,
            NodePairingStatus = _nodeState switch
            {
                RoleConnectionState.PairingRequired => OpenClaw.Shared.PairingStatus.Pending,
                RoleConnectionState.PairingRejected => OpenClaw.Shared.PairingStatus.Rejected,
                RoleConnectionState.Connected => OpenClaw.Shared.PairingStatus.Paired,
                _ => OpenClaw.Shared.PairingStatus.Unknown
            }
        };
    }
}
