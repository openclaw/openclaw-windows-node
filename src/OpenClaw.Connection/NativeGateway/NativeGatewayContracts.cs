namespace OpenClaw.Connection.NativeGateway;

/// <summary>A current-user installed package and its package-qualified execution aliases.</summary>
public sealed record NativeGatewayPackage(
    string PackageFamilyName,
    string Version,
    string OpenClawAliasPath,
    string ClawCtlAliasPath)
{
    public NativeGatewayContract Contract { get; init; }
}

public enum NativeGatewayContract
{
    Unknown,
    Legacy,
    IsolatedSessionV1
}

/// <summary>A safe-to-display failure of the qualified Gateway integration contract.</summary>
/// <param name="awaitingExternalLifecycle">
/// True only when Companion did not request the current lifecycle change and the package still
/// reports a non-running state on the selected endpoint (for example an external restart). A later
/// attempt may observe it again; it never grants credentials or lifecycle ownership.
/// </param>
public class NativeGatewayContractException(string message, bool awaitingExternalLifecycle = false)
    : InvalidOperationException(message)
{
    public bool AwaitingExternalLifecycle { get; } = awaitingExternalLifecycle;
}

/// <summary>
/// The package reports its Gateway running, but Companion could not verify which listener is its
/// endpoint: the package does not attest its listeners, or the attested listener on Companion's
/// port did not answer the Gateway protocol check. Credentials are never sent; the running
/// service itself is kept.
/// </summary>
/// <param name="transient">
/// True only for an attested listener that did not answer the protocol check in time, which can
/// recover on its own; a later reconnect re-verifies it without starting or stopping anything.
/// Unattested listeners need a newer package, so they stay terminal.
/// </param>
public sealed class NativeGatewayEndpointUnverifiedException(string message, bool transient = false)
    : NativeGatewayContractException(message)
{
    public bool Transient { get; } = transient;
}

public sealed record IsolatedGatewayConfiguration(int Port, string Token);

public sealed record IsolatedGatewayListener(
    int Port, int ProcessId, DateTime ProcessStartTimeUtc, ulong SequenceNumber);

public sealed record IsolatedGatewayLaunch(string AttemptId, string? Disposition = null);

/// <summary>A conditional stop was refused; it must never fall back to an unconditional stop.</summary>
public sealed class NativeGatewayLaunchOwnershipException(string reason)
    : InvalidOperationException($"The Gateway package refused attempt-owned cleanup ({reason}). No unconditional stop was requested.");

/// <summary>
/// The caller's deadline or cancellation ended a call that only observed the Gateway: it waited for
/// the lifecycle gate or for a start Companion did not request, and started nothing to roll back.
/// It remains an <see cref="OperationCanceledException"/> for every existing caller.
/// </summary>
public sealed class NativeGatewayObservationCanceledException(Exception innerException, CancellationToken token)
    : OperationCanceledException("The native Gateway was still being observed when the caller's deadline ended.", innerException, token);

public sealed record IsolatedGatewayStatus(
    string State,
    int? Port,
    string? AgentUserSid,
    IReadOnlyList<IsolatedGatewayListener> Listeners,
    string? SessionState = null,
    string? ReadinessState = null,
    string? ReadinessReason = null)
{
    public bool SupportsLaunchReceipts { get; init; }
    public IsolatedGatewayLaunch? Launch { get; init; }
    public bool ReportedFailure { get; init; }
    public string? FailureDetail { get; init; }
    public NativeGatewayRecoveryCapabilities? RecoveryCapabilities { get; init; }
    public NativeGatewayMaintenanceNotice? Maintenance { get; init; }

    /// <summary>
    /// Whether the package reports the Gateway running on <paramref name="port"/>. A package that
    /// cannot name one endpoint among several owned listeners (for example the MCP App sandbox
    /// beside the Gateway port, or a plugin's loopback proxy opened later) omits
    /// <see cref="Port"/>; <paramref name="port"/> must then be one
    /// of the attested listeners, and the caller must still confirm it is the Gateway endpoint.
    /// Live listener identity is verified separately.
    /// </summary>
    public bool IsRunningOn(int port) =>
        State == "running" &&
        (Port is int reported ? reported == port : Listeners.Any(listener => listener.Port == port));

    /// <summary>Display-safe summary: lifecycle states are validated sets; a reason is kept only when it is a token-shaped code.</summary>
    public string Describe()
    {
        var text = $"gateway {State}, session {SessionState ?? "unreported"}, readiness {ReadinessState ?? "unreported"}";
        return ReadinessReason is { } reason && IsReasonCode(reason) ? $"{text} ({reason})" : text;
    }

    private static bool IsReasonCode(string value) =>
        value.Length is > 0 and <= 64 && value[0] != '-' &&
        value.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');
}

public sealed record NativeGatewayMaintenanceStore(
    string Kind,
    int FoundVersion,
    int SupportedVersion);

public sealed record NativeGatewayMaintenanceNotice(
    string Direction,
    IReadOnlyList<NativeGatewayMaintenanceStore> Stores,
    string Action);

public sealed record NativeGatewayRecoveryCapabilities(
    int Version,
    bool RepairOperations,
    bool PassiveStatus,
    bool ArtifactPreparation,
    int? DoctorUpdatePhaseProtocol)
{
    public string PackageVersion { get; init; } = string.Empty;
    public string? Reason { get; init; }

    public bool SupportsRepairCheck =>
        Version == 1 && RepairOperations && DoctorUpdatePhaseProtocol == 1;

    public bool SupportsPassiveStatus => Version == 1 && PassiveStatus;
}

public sealed record NativeGatewayRecoveryTarget(
    string ApplicationId,
    string SandboxId,
    string Generation,
    string PackageVersion,
    string ApplicationDirectory)
{
    public bool Matches(NativeGatewayRecoveryTarget other) =>
        string.Equals(ApplicationId, other.ApplicationId, StringComparison.Ordinal) &&
        string.Equals(SandboxId, other.SandboxId, StringComparison.Ordinal) &&
        Generation == other.Generation &&
        string.Equals(PackageVersion, other.PackageVersion, StringComparison.Ordinal) &&
        string.Equals(ApplicationDirectory, other.ApplicationDirectory, StringComparison.OrdinalIgnoreCase);
}

public sealed record NativeGatewayRecoveryOperation(
    string Id,
    NativeGatewayRecoveryTarget Target,
    string Phase,
    string Outcome,
    bool Restart,
    bool StartRevoked,
    bool BackupVerified,
    bool DoctorCompleted,
    bool AdmissionConfirmed,
    bool StartConfirmed,
    string? Reason);

public sealed record NativeGatewayRecoveryOperationResult(
    string Outcome,
    NativeGatewayRecoveryOperation? Operation,
    string? Reason);

public sealed record NativeGatewayPassiveStatus(
    NativeGatewayRecoveryTarget? Target,
    bool? ExpectedRunning,
    string SessionState,
    string GatewayState,
    string Observation,
    string? Reason,
    string? OperationId,
    NativeGatewayRecoveryOperationResult? Operation,
    NativeGatewayRecoveryCapabilities? RecoveryCapabilities);

public sealed class NativeGatewayMaintenanceException(
    NativeGatewayMaintenanceNotice maintenance,
    NativeGatewayRecoveryCapabilities? recoveryCapabilities)
    : NativeGatewayContractException(
        "The Gateway data needs maintenance before this Gateway package can start.")
{
    public NativeGatewayMaintenanceNotice Maintenance { get; } = maintenance;
    public NativeGatewayRecoveryCapabilities? RecoveryCapabilities { get; } = recoveryCapabilities;
}

/// <summary>The package's redacted diagnostics ZIP as reported by <c>clawctl collect-logs --json</c>.</summary>
public sealed record NativeGatewayDiagnosticsBundle(string? Path, string Included, IReadOnlyList<string> Notes);

/// <summary>No matching trusted package is registered. Other validation failures are not install requests.</summary>
public sealed class NativeGatewayPackageNotInstalledException : InvalidOperationException
{
    public NativeGatewayPackageNotInstalledException()
        : base("A supported OpenClaw Gateway MSIX is not registered for this Windows user. " +
            "Complete installation from Microsoft Store, then retry native setup.")
    {
    }
}

/// <summary>Resolves only an already installed, trusted OpenClaw Gateway package. Never installs it.</summary>
public interface INativeGatewayPackageResolver
{
    /// <exception cref="NativeGatewayPackageNotInstalledException">No matching package is registered.</exception>
    Task<NativeGatewayPackage> ResolveAsync(CancellationToken cancellationToken);

    /// <summary>Resolves a saved profile's exact family without selecting a different installed Gateway.</summary>
    async Task<NativeGatewayPackage> ResolveAsync(string expectedFamily, CancellationToken cancellationToken)
    {
        NativeGatewayPaths.ValidateFamilyName(expectedFamily);
        var package = await ResolveAsync(cancellationToken);
        NativeGatewayPaths.ValidatePackage(package, expectedFamily);
        return package;
    }

    /// <summary>
    /// Maps Companion's logical data path to the physical path visible to another package
    /// identity. Used only at the launch boundary; registry/state ownership remains logical.
    /// </summary>
    string ResolveDataPath(string path) => path;
}

/// <summary>
/// Owns native gateway runtime handoffs, not its installation or persisted state.
/// Ensure is an explicit start/retry request; Stop and Dispose never schedule subsequent restarts.
/// </summary>
public interface INativeGatewayRuntime : IAsyncDisposable
{
    Task EnsureRunningAsync(GatewayRecord record, CancellationToken cancellationToken);
    /// <summary>Explicit user-requested restart, unlike Stop which only detaches owned starts.</summary>
    async Task RestartAsync(GatewayRecord record, CancellationToken cancellationToken)
    {
        await StopAsync(cancellationToken).ConfigureAwait(false);
        await EnsureRunningAsync(record, cancellationToken).ConfigureAwait(false);
    }
    Task StopAsync(CancellationToken cancellationToken);
    /// <summary>
    /// Hands a verified Gateway to its next owner without stopping it. Runtimes whose Gateway
    /// cannot outlive this owner stop instead.
    /// </summary>
    Task ReleaseAsync(CancellationToken cancellationToken) => StopAsync(cancellationToken);
    Task<GatewayEndpointProvenance> InspectAsync(GatewayRecord record, CancellationToken cancellationToken);
    /// <summary>Fresh ownership inspection without starting or waiting for a lifecycle operation. Busy runtimes deny handoff.</summary>
    GatewayEndpointProvenance Inspect(GatewayRecord record);
}

/// <summary>Versioned, package-backed recovery observations and explicit recovery requests.</summary>
public interface INativeGatewayRecoveryRuntime
{
    Task<NativeGatewayPassiveStatus?> GetRecoveryStatusAsync(
        GatewayRecord record,
        NativeGatewayRecoveryCapabilities expectedCapabilities,
        CancellationToken cancellationToken);

    Task<NativeGatewayRecoveryOperationResult?> StartRecoveryOperationAsync(
        GatewayRecord record,
        NativeGatewayRecoveryCapabilities expectedCapabilities,
        string operationId,
        CancellationToken cancellationToken);

    Task<NativeGatewayRecoveryOperationResult?> GetRecoveryOperationAsync(
        GatewayRecord record,
        NativeGatewayRecoveryCapabilities expectedCapabilities,
        string operationId,
        CancellationToken cancellationToken);
}
