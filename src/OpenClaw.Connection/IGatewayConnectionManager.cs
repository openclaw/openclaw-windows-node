using OpenClaw.Shared;
using OpenClaw.Connection.NativeGateway;

namespace OpenClaw.Connection;

/// <summary>
/// Stable public façade for the complete active-gateway connection lifecycle.
/// The implementation owns operator/state orchestration and delegates cohesive
/// node, bootstrap-token, and device-pair workflows to internal domain owners.
/// </summary>
public interface IGatewayConnectionManager : IDisposable, IAsyncDisposable
{
    // ─── State ───
    GatewayConnectionSnapshot CurrentSnapshot { get; }
    string? ActiveGatewayUrl { get; }

    // ─── Events ───
    event EventHandler<GatewayConnectionSnapshot> StateChanged;
    event EventHandler<ConnectionDiagnosticEvent> DiagnosticEvent;
    event EventHandler<OperatorClientChangedEventArgs> OperatorClientChanged;

    // ─── Lifecycle ───
    Task ConnectAsync(string? gatewayId = null);
    Task ConnectAsync(string? gatewayId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ConnectAsync(gatewayId);
    }
    Task ConnectNodeOnlyAsync(string? gatewayId = null);
    Task DisconnectAsync();
    /// <summary>
    /// Records user-disconnect intent and tears down the connection. A supplied Gateway id
    /// pins both intent and teardown to that Gateway, even after its saved record is removed.
    /// A different live Gateway is left connected. Omit the id for the current active Gateway.
    /// </summary>
    Task DisconnectByUserAsync(string? gatewayId = null);
    Task ReconnectAsync();
    Task<bool> ReconnectIfCurrentAsync(string gatewayId, CancellationToken cancellationToken = default);
    Task<bool> RecoverSshTunnelAsync(SshTunnelExit tunnelExit);
    Task<bool> RestartSshTunnelAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
    Task SwitchGatewayAsync(string gatewayId);
    void SetGatewayConnectionIntent(string gatewayId, bool shouldBeConnected);
    bool IsAutomaticReconnectAllowed(string gatewayId);

    Task<NativeGatewayPassiveStatus?> GetNativeGatewayRecoveryStatusAsync(
        string gatewayId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<NativeGatewayPassiveStatus?>(null);

    Task<NativeGatewayRecoveryOperationResult?> StartNativeGatewayRecoveryOperationAsync(
        string gatewayId,
        string operationId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<NativeGatewayRecoveryOperationResult?>(null);

    Task<NativeGatewayRecoveryOperationResult?> GetNativeGatewayRecoveryOperationAsync(
        string gatewayId,
        string operationId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<NativeGatewayRecoveryOperationResult?>(null);

    /// <summary>
    /// True while a user-initiated gateway lifecycle action (manual WSL start/stop/restart) is in
    /// progress. Managed-local auto-repair observes this to suppress itself so a manual restart and an
    /// automatic repair cannot run concurrent distro restarts.
    /// </summary>
    bool IsManualGatewayLifecycleInProgress { get; }

    /// <summary>
    /// Acquires the shared gateway-lifecycle lease for a manual WSL operation (awaiting it so it is
    /// mutually exclusive with an in-flight auto-repair restart). Dispose the returned scope to release.
    /// </summary>
    Task<IDisposable> BeginManualGatewayLifecycleOperationAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Drive the node connection for the active gateway and await its terminal state.
    /// Operator must already be Connected (caller responsibility — usually the easy-button
    /// setup engine, which only invokes this after PairOperator completes).
    /// <para>
    /// Behavior:
    ///   - If the node is already Connected + Paired, returns immediately.
    ///   - Otherwise calls the internal node-start path (bypassing the
    ///     auto-start <c>shouldStartNodeConnection</c> gate) and waits for the
    ///     manager's snapshot to reach <c>NodeState=Connected, NodePairingStatus=Paired</c>.
    ///   - Throws <see cref="InvalidOperationException"/> if the operator is not connected
    ///     or there is no node connector wired.
    ///   - Throws <see cref="InvalidOperationException"/> on terminal node failure
    ///     (Error / PairingRejected) with the snapshot's error message.
    ///   - Throws <see cref="TimeoutException"/> after the default 35s window if the
    ///     caller did not pass a cancellation token; respects the caller's token otherwise.
    /// </para>
    /// </summary>
    Task EnsureNodeConnectedAsync(CancellationToken cancellationToken = default);

    // ─── Setup ───
    Task<SetupCodeResult> ValidateConnectionAsync(
        GatewayRecord candidate, GatewayValidationIdentity identity,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new SetupCodeResult(
            SetupCodeOutcome.ConnectionFailed, "Native connection validation is unavailable."));

    Task<SetupCodeResult> ApplySetupCodeAsync(string setupCode, SshTunnelConfig? sshTunnel = null);
    Task<SetupCodeResult> ConnectWithSharedTokenAsync(string gatewayUrl, string token, SshTunnelConfig? sshTunnel = null);

    // ─── Operator Client Access ───
    /// <summary>
    /// The active operator client for data requests. Null when disconnected.
    /// </summary>
    IOperatorGatewayClient? OperatorClient { get; }

    // ─── Diagnostics ───
    ConnectionDiagnostics Diagnostics { get; }
}
