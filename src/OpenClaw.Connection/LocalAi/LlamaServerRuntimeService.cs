// <summary>
// Owns the native llama-server router process for the lifetime of the Windows companion:
// starts it via the managed process host, polls health until ready, publishes/quiesces the
// endpoint through ILocalAiEndpointLifecycle, and supervises restarts with bounded attempts,
// timeouts, and capped rotating logs.
// Usage:
//   var runtime = new LlamaServerRuntimeService(new LlamaServerRuntimeOptions { Paths = paths });
//   runtime.StateChanged += (_, args) => UpdateUi(args.Snapshot);
//   LocalAiRuntimeSnapshot snapshot = await runtime.EnsureStartedAsync(cancellationToken);
//   snapshot = await runtime.ReplaceInstallAsync(replacement, cancellationToken); // leaves it stopped
//   await using var _ = runtime; // StopAsync, RestartAsync, and RefreshAsync are also available
// </summary>
using OpenClaw.Shared;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;
using System.Net;
using System.Text;

namespace OpenClaw.Connection.LocalAi;

/// <summary>Configures paths, lifecycle ownership, timing, and process limits for a llama-server runtime.</summary>
public sealed record LlamaServerRuntimeOptions
{
    public required LocalAiPaths Paths { get; init; }
    public Uri InitialEndpoint { get; init; } = new("http://127.0.0.1:18803/v1");
    public ILocalAiEndpointLifecycle EndpointLifecycle { get; init; } = NullLocalAiEndpointLifecycle.Instance;
    public Func<string?>? GetApiKey { get; init; }
    public Func<LocalAiResolvedInstall, int?>? GetRecoveryPort { get; init; }
    /// <summary>
    /// Maps Companion-visible paths to the physical paths visible to the native child.
    /// Persisted Local AI paths remain canonical and logical.
    /// </summary>
    public Func<string, string> ResolveChildProcessPath { get; init; } = LocalAiChildProcessPathResolver.Resolve;
    /// <summary>
    /// The first start after an install pays a Windows Defender scan of the freshly
    /// extracted ~700 MB CUDA runtime (measured 26.0 s cold, 0.17 s once cached), and a
    /// later signature update can invalidate that cache and charge it again.
    /// </summary>
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(90);
    public TimeSpan HealthPollInterval { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan RestartDelay { get; init; } = TimeSpan.FromSeconds(2);
    public int MaxRestartAttempts { get; init; } = 2;
    public long MaxLogBytes { get; init; } = 8 * 1024 * 1024;
    public int LogBackupCount { get; init; } = 2;
    public int MaxLogLineCharacters { get; init; } = 16 * 1024;
}

internal interface ILlamaServerRuntimePlatform
{
    DateTimeOffset UtcNow { get; }
    WindowsTcpListenerSnapshotResult CaptureListeners();
    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}

internal sealed class SystemLlamaServerRuntimePlatform : ILlamaServerRuntimePlatform
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    public WindowsTcpListenerSnapshotResult CaptureListeners() => WindowsTcpListenerSnapshot.Capture();
    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken);
}

internal sealed class LocalAiVerifiedModelLease : IDisposable
{
    private readonly IDisposable _handle;

    public LocalAiVerifiedModelLease(IDisposable handle, string resolvedPath)
    {
        _handle = handle ?? throw new ArgumentNullException(nameof(handle));
        ResolvedPath = string.IsNullOrWhiteSpace(resolvedPath)
            ? throw new ArgumentException("The resolved model path is required.", nameof(resolvedPath))
            : resolvedPath;
    }

    public string ResolvedPath { get; }

    public void Dispose() => _handle.Dispose();
}

internal interface ILocalAiModelFileVerifier
{
    Task<LocalAiVerifiedModelLease?> TryOpenAsync(
        string cacheRoot,
        string candidatePath,
        long expectedSizeBytes,
        Sha256Digest expectedSha256,
        CancellationToken cancellationToken);
}

internal sealed class HuggingFaceLocalAiModelFileVerifier : ILocalAiModelFileVerifier
{
    public async Task<LocalAiVerifiedModelLease?> TryOpenAsync(
        string cacheRoot,
        string candidatePath,
        long expectedSizeBytes,
        Sha256Digest expectedSha256,
        CancellationToken cancellationToken)
    {
        VerifiedHuggingFaceCacheFile? verified =
            await HuggingFaceHubCache.TryOpenVerifiedCacheEntryAsync(
                    cacheRoot,
                    candidatePath,
                    expectedSizeBytes,
                    expectedSha256,
                    progress: null,
                    cancellationToken)
                .ConfigureAwait(false);
        return verified is null
            ? null
            : new LocalAiVerifiedModelLease(verified, verified.ResolvedPath);
    }
}

/// <summary>
/// Owns the native llama-server router for the lifetime of the Windows companion.
/// The router starts without a model; the first inference request triggers the
/// model load defined by the verified preset.
/// </summary>
public sealed class LlamaServerRuntimeService : ILocalAiRuntime
{
    private readonly LlamaServerRuntimeOptions _options;
    private readonly LocalAiManifestStore _manifestStore;
    private readonly IOpenClawLogger _logger;
    private readonly ILocalAiManagedProcessHost _processHost;
    private readonly ILlamaServerRuntimePlatform _platform;
    private readonly ILlamaServerClient _client;
    private readonly ILocalAiModelFileVerifier _modelFileVerifier;
    private readonly IHostHardwareProbe _hardwareProbe;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _exitTasksGate = new();
    private readonly HashSet<Task> _exitTasks = [];
    private readonly object _snapshotGate = new();
    private LocalAiRuntimeSnapshot _snapshot;
    private ILocalAiManagedProcess? _managedProcess;
    private LocalAiVerifiedModelLease? _verifiedModel;
    private readonly List<LocalAiVerifiedModelLease> _verifiedAdditionalAssets = [];
    private string? _runtimeModelPath;
    private LocalAiResolvedInstall? _install;
    private long _generation;
    private int _restartAttempts;
    private bool _stopping;
    private bool _explicitStopRequested;
    private bool _automaticResumeSuppressed;
    private bool _gatewayRouteRequiresResolution;
    private bool _disposed;
    private bool _acceptExitTasks = true;
    private int _disposeStarted;

    public LlamaServerRuntimeService(LlamaServerRuntimeOptions options, IOpenClawLogger? logger = null)
        : this(
            options,
            logger ?? NullLogger.Instance,
            new WindowsLocalAiManagedProcessHost(logger ?? NullLogger.Instance),
            new SystemLlamaServerRuntimePlatform(),
            new LlamaServerClient(options?.GetApiKey),
            new HuggingFaceLocalAiModelFileVerifier())
    {
    }

    internal LlamaServerRuntimeService(
        LlamaServerRuntimeOptions options,
        IOpenClawLogger logger,
        ILocalAiManagedProcessHost processHost,
        ILlamaServerRuntimePlatform platform,
        ILlamaServerClient client,
        ILocalAiModelFileVerifier? modelFileVerifier = null,
        IHostHardwareProbe? hardwareProbe = null)
    {
        _options = ValidateOptions(options);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _processHost = processHost ?? throw new ArgumentNullException(nameof(processHost));
        _platform = platform ?? throw new ArgumentNullException(nameof(platform));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _modelFileVerifier = modelFileVerifier ?? new HuggingFaceLocalAiModelFileVerifier();
        _hardwareProbe = hardwareProbe ?? new CudaHostHardwareProbe();
        _manifestStore = new LocalAiManifestStore(options.Paths);
        _gatewayRouteRequiresResolution = options.EndpointLifecycle.HasReleasableOwnership;
        _snapshot = LocalAiRuntimeSnapshot.Initial(options.InitialEndpoint, platform.UtcNow) with
        {
            // An unbound runtime has not attempted a route write. Durable native
            // ownership still requires reconciliation, even before this process starts.
            GatewayRouteRequiresResolution = _gatewayRouteRequiresResolution,
        };
    }

    /// <summary>Raised after the service publishes a changed runtime snapshot.</summary>
    public event EventHandler<LocalAiRuntimeSnapshotChangedEventArgs>? StateChanged;

    /// <summary>Whether the configured endpoint lifecycle retains durable Gateway ownership.</summary>
    public bool HasReleasableOwnership => _options.EndpointLifecycle.HasReleasableOwnership;
    /// <summary>Whether callers must select a native Gateway before starting the runtime.</summary>
    public bool RequiresNativeSelection => _options.EndpointLifecycle.RequiresNativeSelection;
    /// <summary>Forwards native Gateway selection changes from the configured endpoint lifecycle.</summary>
    public event EventHandler? SelectionChanged
    {
        add => _options.EndpointLifecycle.SelectionChanged += value;
        remove => _options.EndpointLifecycle.SelectionChanged -= value;
    }

    /// <summary>Releases durable Gateway ownership after the runtime has stopped cleanly.</summary>
    public async Task<LocalAiRuntimeSnapshot> ReleaseOwnershipAsync(CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_managedProcess is not null || Snapshot.State != LocalAiRuntimeState.Stopped ||
                _gatewayRouteRequiresResolution)
                throw new InvalidOperationException("Stop Local AI successfully before releasing its Gateway ownership.");
            await _options.EndpointLifecycle.ReleaseOwnershipAsync(cancellationToken).ConfigureAwait(false);
            _explicitStopRequested = false;
            return Snapshot;
        }
        finally { _operationGate.Release(); }
    }

    /// <summary>
    /// Stops and withdraws the current installation, then atomically commits a validated replacement.
    /// The replacement stays stopped until callers explicitly start it.
    /// </summary>
    public async Task<LocalAiRuntimeSnapshot> ReplaceInstallAsync(
        LocalAiInstallManifest replacement,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_install is null && !await TryLoadInstallAsync(cancellationToken).ConfigureAwait(false))
                throw new LocalAiModelSwitchException("Local AI is not installed.");
            LocalAiResolvedInstall previous = _install!;

            // The old route is withdrawn with the old receipt before the new one is saved, so
            // the Gateway never routes a primary model the receipt no longer describes.
            _automaticResumeSuppressed = true;
            await _options.EndpointLifecycle.SetAutomaticRecoveryEnabledAsync(false, cancellationToken).ConfigureAwait(false);
            _explicitStopRequested = true;
            LocalAiRuntimeSnapshot stopped = await StopCoreAsync(LocalAiQuiesceReason.Teardown, cancellationToken)
                .ConfigureAwait(false);
            if (stopped.State != LocalAiRuntimeState.Stopped || _gatewayRouteRequiresResolution)
            {
                throw new LocalAiModelSwitchException(stopped.Detail ??
                    "The previous Local AI model could not be withdrawn from the Gateway. Its installation was kept.");
            }

            LocalAiResolvedInstall next = _manifestStore.ResolveAndValidate(replacement with
            {
                Endpoint = null,
                RequestedPort = previous.Manifest.RequestedPort,
                GatewayFallbackModel = previous.Manifest.GatewayFallbackModel,
            });
            // The lifecycle journals the previous model, then runs this commit inside its receipt lease,
            // so binding and manifest change as one transaction. An interrupted commit is settled by the
            // next manifest load (TryLoadInstallAsync).
            await _options.EndpointLifecycle.CommitModelRebindAsync(previous, next, async () =>
            {
                try
                {
                    await _manifestStore.SaveAsync(next.Manifest, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new LocalAiModelSwitchException(
                        $"The new Local AI model could not be saved, so the previous model was kept: {Sanitize(ex.Message)}");
                }
            }, cancellationToken).ConfigureAwait(false);
            _install = next;
            DisposeVerifiedModelHandle();
            return Publish(
                LocalAiRuntimeState.Stopped,
                LocalAiOwnership.None,
                null,
                modelState: LocalAiModelAvailabilityState.Verified);
        }
        finally { _operationGate.Release(); }
    }

    /// <summary>Records the cloud primary to restore when the managed Local AI route is withdrawn.</summary>
    public async Task SetGatewayFallbackModelAsync(string? model, CancellationToken cancellationToken = default)
    {
        LocalAiGatewayModelPolicy.ValidateFallbackModel(model);
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_install is null && !await TryLoadInstallAsync(cancellationToken).ConfigureAwait(false))
                return;
            // The lifecycle receipt is updated first and is idempotent: if the manifest write
            // below fails, retrying the same fallback repairs both instead of returning early.
            await _options.EndpointLifecycle.SetFallbackModelAsync(model, cancellationToken).ConfigureAwait(false);
            await SaveGatewayFallbackManifestAsync(model, cancellationToken).ConfigureAwait(false);
        }
        finally { _operationGate.Release(); }
    }

    /// <summary>
    /// Writes a cloud primary through the caller callback and records it as the fallback under the
    /// endpoint lifecycle's durable ownership rules.
    /// </summary>
    public async Task SetGatewayPrimaryAndFallbackModelAsync(string model, Func<CancellationToken, Task> writePrimary,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writePrimary);
        LocalAiGatewayModelPolicy.ValidateFallbackModel(model);
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            bool installed = _install is not null || await TryLoadInstallAsync(cancellationToken).ConfigureAwait(false);
            // Without an install there is no manifest to update, but a durable receipt may still exist,
            // so the lifecycle check runs either way.
            await _options.EndpointLifecycle.SetPrimaryAndFallbackModelAsync(model, writePrimary, cancellationToken)
                .ConfigureAwait(false);
            if (installed)
                await SaveGatewayFallbackManifestAsync(model, cancellationToken).ConfigureAwait(false);
        }
        finally { _operationGate.Release(); }
    }

    private async Task SaveGatewayFallbackManifestAsync(string? model, CancellationToken cancellationToken)
    {
        if (string.Equals(_install!.Manifest.GatewayFallbackModel, model, StringComparison.Ordinal))
            return;
        LocalAiInstallManifest updated = _install.Manifest with { GatewayFallbackModel = model };
        await _manifestStore.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
        _install = _manifestStore.ResolveAndValidate(updated);
    }

    /// <summary>Returns the latest thread-safe published runtime snapshot.</summary>
    public LocalAiRuntimeSnapshot Snapshot
    {
        get { lock (_snapshotGate) return _snapshot; }
    }

    /// <summary>Starts the runtime and publishes its route after endpoint health verification.</summary>
    public Task<LocalAiRuntimeSnapshot> EnsureStartedAsync(CancellationToken cancellationToken = default) =>
        EnsureStartedAsync(cancellationToken, null);

    private StartProgress? _explicitStartProgress;
    private bool _preserveEndpointOnPublicationFailure;

    private sealed class StartProgress(IProgress<LocalAiRuntimeStartStage> target, CancellationToken cancellationToken)
        : IProgress<LocalAiRuntimeStartStage>, IDisposable
    {
        private volatile bool _active = true;
        public void Report(LocalAiRuntimeStartStage stage)
        {
            if (_active && !cancellationToken.IsCancellationRequested) target.Report(stage);
        }
        public void Dispose() => _active = false;
    }

    /// <summary>Starts the runtime while reporting startup stages through the supplied progress sink.</summary>
    public Task<LocalAiRuntimeSnapshot> EnsureStartedAsync(CancellationToken cancellationToken,
        IProgress<LocalAiRuntimeStartStage>? progress) =>
        EnsureStartedAsync(cancellationToken, progress, static _ => Task.CompletedTask);

    /// <summary>Starts the runtime while reporting startup stages through the supplied progress sink.</summary>
    public async Task<LocalAiRuntimeSnapshot> EnsureStartedAsync(CancellationToken cancellationToken,
        IProgress<LocalAiRuntimeStartStage>? progress,
        Func<CancellationToken, Task> confirmCurrent)
    {
        ArgumentNullException.ThrowIfNull(confirmCurrent);
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        // Held only by this explicit Start under the existing operation gate.
        _explicitStartProgress = progress is null ? null : new(progress, cancellationToken);
        bool admitted = false;
        bool completedSuccessfully = false;
        try
        {
            ThrowIfDisposed();
            // The caller may have checked the selected Gateway before waiting. Recheck
            // now, before withdrawal or publication, so a newer selection wins.
            await confirmCurrent(cancellationToken).ConfigureAwait(false);
            _explicitStartProgress?.Report(LocalAiRuntimeStartStage.CheckingConfiguration);
            if (_install is not null || await TryLoadInstallAsync(cancellationToken).ConfigureAwait(false))
                await _options.EndpointLifecycle.PrepareStartAsync(_install!, cancellationToken).ConfigureAwait(false);
            await _options.EndpointLifecycle.SetAutomaticRecoveryEnabledAsync(false, cancellationToken).ConfigureAwait(false);
            admitted = true;
            _automaticResumeSuppressed = false;
            _explicitStopRequested = false;
            _restartAttempts = 0;
            _explicitStartProgress?.Report(LocalAiRuntimeStartStage.StartingRuntime);
            var started = await EnsureStartedCoreAsync(cancellationToken).ConfigureAwait(false);
            if (started.State == LocalAiRuntimeState.Healthy)
            {
                var completed = await _options.EndpointLifecycle.CompleteStartAsync(
                    _install!, cancellationToken, _explicitStartProgress).ConfigureAwait(false);
                if (!completed.Success)
                {
                    _gatewayRouteRequiresResolution = true;
                    return PublishManagedFailure(completed.Detail ?? "Local AI publication requires reconciliation.");
                }
                await _options.EndpointLifecycle.SetAutomaticRecoveryEnabledAsync(true, CancellationToken.None).ConfigureAwait(false);
                completedSuccessfully = true;
            }
            return completedSuccessfully ? started : SuppressIncompleteStart();
        }
        finally
        {
            try
            {
                if (admitted && !completedSuccessfully) SuppressIncompleteStart();
            }
            finally
            {
                _explicitStartProgress?.Dispose();
                _explicitStartProgress = null;
                _operationGate.Release();
            }
        }
    }

    private LocalAiRuntimeSnapshot SuppressIncompleteStart()
    {
        // Failed admission leaves prior intent untouched. An admitted but incomplete
        // start retains cleanup ownership, never permission to republish implicitly.
        _automaticResumeSuppressed = true;
        _explicitStopRequested = _managedProcess is { HasExited: false } || _gatewayRouteRequiresResolution;
        if (Snapshot.State is LocalAiRuntimeState.Healthy or LocalAiRuntimeState.Starting or LocalAiRuntimeState.Stopping)
        {
            _gatewayRouteRequiresResolution = true;
            _explicitStopRequested = true;
            const string detail = "Local AI startup did not complete. Retry explicitly to reconcile its Gateway route.";
            return _managedProcess is { HasExited: false }
                ? PublishManagedFailure(detail)
                : PublishTerminalCleanupFailure(detail);
        }
        return Snapshot;
    }

    /// <summary>Resumes automatic operation when recovery is enabled and no explicit stop is pending.</summary>
    public async Task<LocalAiRuntimeSnapshot> ResumeAsync(CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        LocalAiResumeAdmission? admission = null;
        try
        {
            ThrowIfDisposed();
            if (_automaticResumeSuppressed || !_options.EndpointLifecycle.AutomaticRecoveryEnabled)
                return Snapshot;
            // A refused admission (an unconfirmed route the owner cannot recover) starts and quiesces nothing.
            if (_install is not null || await TryLoadInstallAsync(cancellationToken).ConfigureAwait(false))
            {
                admission = await _options.EndpointLifecycle.PrepareResumeAsync(_install!, cancellationToken)
                    .ConfigureAwait(false);
                if (admission is null) return Snapshot;
            }
            _restartAttempts = 0;
            return await EnsureStartedCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            admission?.Dispose();
            _operationGate.Release();
        }
    }

    /// <summary>Reconciles a stopped runtime with durable route ownership before returning its state.</summary>
    public async Task<LocalAiRuntimeSnapshot> ReconcileStoppedAsync(CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_options.EndpointLifecycle.AutomaticRecoveryEnabled) return Snapshot;
            _automaticResumeSuppressed = true;
            _explicitStopRequested = true;
            return await StopCoreAsync(LocalAiQuiesceReason.Teardown, cancellationToken).ConfigureAwait(false);
        }
        finally { _operationGate.Release(); }
    }

    /// <summary>Refreshes the runtime snapshot from the current process and endpoint state.</summary>
    public async Task<LocalAiRuntimeSnapshot> RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await RefreshCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <summary>Stops the native runtime and withdraws its managed Gateway route.</summary>
    public async Task<LocalAiRuntimeSnapshot> StopAsync(CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_managedProcess is null && !_gatewayRouteRequiresResolution)
                await _options.EndpointLifecycle.PrepareUnownedStopAsync(cancellationToken).ConfigureAwait(false);
            _automaticResumeSuppressed = true;
            await _options.EndpointLifecycle.SetAutomaticRecoveryEnabledAsync(false, cancellationToken).ConfigureAwait(false);
            _explicitStopRequested = true;
            LocalAiRuntimeSnapshot stopped = await StopCoreAsync(
                    LocalAiQuiesceReason.Teardown,
                    cancellationToken)
                .ConfigureAwait(false);
            // Keep a confirmed receiptless withdrawal releasable across read-only refresh.
            _explicitStopRequested =
                (_install is null && stopped.State == LocalAiRuntimeState.Stopped &&
                    _options.EndpointLifecycle.HasReleasableOwnership) ||
                (stopped.State == LocalAiRuntimeState.Failed &&
                    (_gatewayRouteRequiresResolution || _managedProcess is { HasExited: false }));
            return stopped;
        }
        catch (Exception ex)
        {
            bool processStillRunning = _managedProcess is { HasExited: false };
            _explicitStopRequested = _gatewayRouteRequiresResolution || processStillRunning;
            if (Snapshot.State == LocalAiRuntimeState.Stopping)
            {
                string outcome = ex is OperationCanceledException ? "canceled" : "interrupted";
                if (processStillRunning)
                {
                    PublishManagedFailure(
                        $"Local AI stop was {outcome}; the managed listener remains running.");
                }
                else
                {
                    PublishTerminalCleanupFailure($"Local AI stop was {outcome}.");
                }
            }
            throw;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <summary>Stops and then starts the runtime as one serialized explicit operation.</summary>
    public async Task<LocalAiRuntimeSnapshot> RestartAsync(CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        _preserveEndpointOnPublicationFailure = false;
        bool admitted = false;
        bool completedSuccessfully = false;
        try
        {
            ThrowIfDisposed();
            if (_install is not null || await TryLoadInstallAsync(cancellationToken).ConfigureAwait(false))
                await _options.EndpointLifecycle.PrepareStartAsync(_install!, cancellationToken).ConfigureAwait(false);
            await _options.EndpointLifecycle.SetAutomaticRecoveryEnabledAsync(false, cancellationToken).ConfigureAwait(false);
            admitted = true;
            _automaticResumeSuppressed = false;
            _explicitStopRequested = false;
            LocalAiResolvedInstall? restartInstall = _install;
            try
            {
                LocalAiRuntimeSnapshot stopped = await StopCoreAsync(
                        LocalAiQuiesceReason.EndpointCycle,
                        cancellationToken)
                    .ConfigureAwait(false);
                restartInstall ??= _install;
                if (_managedProcess is not null || stopped.State == LocalAiRuntimeState.Failed)
                    return SuppressIncompleteStart();

                _restartAttempts = 0;
                LocalAiRuntimeSnapshot restarted = await EnsureStartedCoreAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (restarted.State is LocalAiRuntimeState.Failed or LocalAiRuntimeState.NotInstalled &&
                    restartInstall is not null && !_preserveEndpointOnPublicationFailure)
                {
                    LocalAiResolvedInstall cleanupInstall = _install ?? restartInstall;
                    bool withdrawn = await WithdrawRouteAsync(
                        cleanupInstall,
                        "after restart startup did not complete").ConfigureAwait(false);
                    if (!withdrawn)
                    {
                        return _managedProcess is { HasExited: false }
                            ? PublishManagedFailure(
                                "Local AI restart did not complete and gateway routing could not be safely disabled; the managed listener remains running.")
                            : PublishTerminalCleanupFailure(
                                "Local AI restart did not complete and gateway routing could not be safely disabled.");
                    }
                    if (_managedProcess is { HasExited: false })
                    {
                        ++_generation;
                        await DisposeManagedProcessAsync(CancellationToken.None).ConfigureAwait(false);
                        return PublishTerminalCleanupFailure("Local AI restart did not complete.");
                    }
                }
                if (restarted.State == LocalAiRuntimeState.Healthy)
                {
                    var completed = await _options.EndpointLifecycle.CompleteStartAsync(_install!, cancellationToken).ConfigureAwait(false);
                    if (!completed.Success)
                    {
                        _gatewayRouteRequiresResolution = true;
                        return PublishManagedFailure(completed.Detail ?? "Local AI publication requires reconciliation.");
                    }
                    await _options.EndpointLifecycle.SetAutomaticRecoveryEnabledAsync(true, CancellationToken.None).ConfigureAwait(false);
                    completedSuccessfully = true;
                }
                return completedSuccessfully ? restarted : SuppressIncompleteStart();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LocalAiResolvedInstall? interruptedInstall = restartInstall ?? _install;
                if (interruptedInstall is not null && !_preserveEndpointOnPublicationFailure)
                    await CompleteInterruptedRestartAsync(interruptedInstall, "interrupted").ConfigureAwait(false);
                throw;
            }
            catch (OperationCanceledException)
            {
                LocalAiResolvedInstall? canceledInstall = restartInstall ?? _install;
                if (canceledInstall is not null && !_preserveEndpointOnPublicationFailure)
                    await CompleteInterruptedRestartAsync(canceledInstall, "canceled").ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            if (admitted && !completedSuccessfully)
                SuppressIncompleteStart();
            _operationGate.Release();
        }
    }

    private async Task<LocalAiRuntimeSnapshot> EnsureStartedCoreAsync(CancellationToken cancellationToken)
    {
        _preserveEndpointOnPublicationFailure = false;
        if (!await TryLoadInstallAsync(cancellationToken).ConfigureAwait(false))
            return Snapshot;

        LocalAiResolvedInstall install = _install!;
        if (_managedProcess is { HasExited: false })
            return await RefreshCoreAsync(cancellationToken).ConfigureAwait(false);
        if (_managedProcess is not null)
            await DisposeManagedProcessAsync(CancellationToken.None).ConfigureAwait(false);

        WindowsTcpListenerSnapshotResult beforeStart = _platform.CaptureListeners();
        if (!beforeStart.Ipv4Complete)
        {
            return await FailStartupAsync(
                    LocalAiRuntimeState.Conflict,
                    "TCP listener ownership could not be determined.",
                    install,
                    stopUnsafeListener: true)
                .ConfigureAwait(false);
        }

        int? recoveryPort = _options.GetRecoveryPort?.Invoke(install);
        int requestedPort = recoveryPort ?? install.Manifest.RequestedPort;
        if (!LocalAiPortPolicy.TryValidate(requestedPort, out var recoveryPortError))
            throw new InvalidDataException(recoveryPortError);
        if (requestedPort != LocalAiPortPolicy.Automatic &&
            FindEndpointListeners(beforeStart, requestedPort).Count > 0)
        {
            return await FailStartupAsync(
                    LocalAiRuntimeState.Conflict,
                    recoveryPort is not null
                        ? "The previous Local AI port is in use. Free that port before recovering the unconfirmed Gateway route."
                        : "The configured llama-server port is already in use.",
                    install)
                .ConfigureAwait(false);
        }

        LocalAiEndpointLifecycleResult quiesced;
        try
        {
            quiesced = await QuiesceRouteAsync(
                    install,
                    LocalAiQuiesceReason.EndpointCycle,
                    cancellationToken,
                    republishes: true)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await CancelStartupAsync(install, terminalTeardownRequired: true).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error("The Local AI gateway provider withdrawal failed before startup.", ex);
            bool withdrawn = await WithdrawRouteAsync(
                    install,
                    "after endpoint-cycle withdrawal was interrupted")
                .ConfigureAwait(false);
            return withdrawn
                ? Publish(LocalAiRuntimeState.Failed, LocalAiOwnership.None, Sanitize(ex.Message))
                : PublishTerminalCleanupFailure(
                    $"Local AI startup failed: {Sanitize(ex.Message)} Gateway routing could not be safely disabled.");
        }
        if (!quiesced.Success)
        {
            return await FailStartupAsync(
                    LocalAiRuntimeState.Failed,
                    quiesced.Detail ?? "The Local AI gateway provider could not be safely disabled.",
                    install)
                .ConfigureAwait(false);
        }

        if (quiesced.RestoreEndpoint is { } restore)
        {
            // The stale withdrawal left a live route. Never let an automatic bind silently move it.
            var listeners = _platform.CaptureListeners();
            if (!listeners.Ipv4Complete)
                return PublishTerminalCleanupFailure("TCP listener ownership could not be determined.");
            if (restore != install.Endpoint || (requestedPort != LocalAiPortPolicy.Automatic && requestedPort != restore.Port))
                return PublishTerminalCleanupFailure("The selected Local AI runtime is not ready after Gateway reconnection.");
            if (FindEndpointListeners(listeners, restore.Port).Count > 0)
                return PublishTerminalCleanupFailure(
                    "The previous Local AI port is in use. Free that port before recovering the unconfirmed Gateway route.");
            requestedPort = restore.Port;
            recoveryPort = restore.Port;
        }

        LocalAiProcessStartSpec spec;
        try
        {
            await ValidateInstalledFilesAsync(install, cancellationToken).ConfigureAwait(false);
            LocalAiPortPolicy.Validate(requestedPort);
            _runtimeModelPath = ResolveChildProcessPath(GetRuntimeModelPath(install));
            string? draftModelPath = GetRuntimeDraftModelPath();
            if (draftModelPath is not null)
                draftModelPath = ResolveChildProcessPath(draftModelPath);
            LocalModelInfo model = LlamaServerRouterConfiguration.ResolveInstalledPlan(install).Model;
            LlamaServerRouterConfiguration.ValidateSplitWeightsColocated(model, _runtimeModelPath,
                [.. _verifiedAdditionalAssets.Select(asset => ResolveChildProcessPath(asset.ResolvedPath))]);
            // The projector is the last additional asset, after the draft checkpoint and weight shards.
            string? projectorPath = model.Recipe.VisionProjector is null
                ? null
                : ResolveChildProcessPath(_verifiedAdditionalAssets[^1].ResolvedPath);
            LlamaServerRouterLaunchPlan launchPlan = LlamaServerRouterConfiguration.BuildForVerifiedRuntime(
                _options.Paths,
                install,
                _runtimeModelPath,
                draftModelPath,
                requestedPort,
                projectorPath);
            if (string.Equals(install.Manifest.ModelCatalogId, LocalModelCatalog.NemotronBoltModelId,
                    StringComparison.OrdinalIgnoreCase))
            {
                HostHardwareInfo hardware;
                try { hardware = _hardwareProbe.Probe(); }
                catch (Exception ex)
                {
                    throw new InvalidDataException("Memory availability could not be confirmed. Recheck before starting Local AI.", ex);
                }
                // Recheck the receipt's exact tier after file verification. A
                // restart must never rewrite it to a smaller current-fit tier.
                var eligibility = LocalInferenceEligibility.EvaluateRecordedProfile(hardware,
                    LlamaServerRouterConfiguration.ResolveInstalledPlan(install));
                if (!eligibility.CanOffer)
                    throw new InvalidDataException("The installed Local AI profile does not fit current memory or hardware. Free memory and recheck before starting.");
            }
            if (_options.GetApiKey?.Invoke() is { } apiKey)
                launchPlan = launchPlan with
                {
                    Environment = launchPlan.Environment.SetItem(
                        "LLAMA_API_KEY", LocalAiApiCredentialStore.RequireApiKey(apiKey)),
                };
            await WritePresetAtomicallyAsync(launchPlan, cancellationToken).ConfigureAwait(false);
            launchPlan = ResolveChildProcessLaunchPlan(launchPlan);
            spec = new LocalAiProcessStartSpec(
                ResolveChildProcessPath(install.ExecutablePath),
                ResolveChildProcessPath(Path.GetDirectoryName(install.ExecutablePath)!),
                launchPlan.Arguments,
                launchPlan.Environment,
                _options.Paths.StandardOutputLogPath,
                _options.Paths.StandardErrorLogPath,
                _options.MaxLogBytes,
                _options.LogBackupCount,
                _options.MaxLogLineCharacters);
        }
        catch (OperationCanceledException)
        {
            await CancelStartupAsync(install, terminalTeardownRequired: true).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            System.Security.Cryptography.CryptographicException)
        {
            _logger.Error("Could not prepare the managed llama-server router.", ex);
            return await FailStartupAsync(
                    LocalAiRuntimeState.Failed,
                    Sanitize(ex.Message),
                    install,
                    detailCode: ex is SplitWeightsNotColocatedException
                        ? LocalAiRuntimeDetailCode.SplitWeightsNotColocated
                        : LocalAiRuntimeDetailCode.None)
                .ConfigureAwait(false);
        }

        long generation = ++_generation;
        Publish(LocalAiRuntimeState.Starting, LocalAiOwnership.CompanionManaged, "Starting the local AI router.");

        try
        {
            using var startupTimeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _lifetime.Token);
            startupTimeout.CancelAfter(_options.StartupTimeout);
            CancellationToken startToken = startupTimeout.Token;
            _managedProcess = await _processHost.StartProcessAsync(
                    spec,
                    exit => OnManagedProcessExited(generation, exit),
                    startToken)
                .ConfigureAwait(false);

            DateTimeOffset deadline = _platform.UtcNow + _options.StartupTimeout;
            while (_platform.UtcNow < deadline)
            {
                startToken.ThrowIfCancellationRequested();
                if (_managedProcess.HasExited)
                    throw new InvalidOperationException("Managed llama-server exited during startup.");

                EndpointOwnershipObservation ownership = DiscoverOwnedEndpoint(install, _managedProcess);
                if (!ownership.IsComplete)
                {
                    return await FailStartupAsync(
                            LocalAiRuntimeState.Conflict,
                            "TCP listener ownership could not be determined.",
                            install,
                            stopUnsafeListener: true)
                        .ConfigureAwait(false);
                }
                if (ownership.ConflictDetail is not null)
                {
                    return await FailStartupAsync(
                            LocalAiRuntimeState.Conflict,
                            ownership.ConflictDetail,
                            install,
                            stopUnsafeListener: true)
                        .ConfigureAwait(false);
                }
                if (ownership.Endpoint is not null)
                {
                    if (recoveryPort is not null && ownership.Endpoint.Port != recoveryPort)
                        return await FailStartupAsync(LocalAiRuntimeState.Conflict,
                            "Managed llama-server did not bind the requested fixed port.", install,
                            stopUnsafeListener: true).ConfigureAwait(false);
                    string runtimeModelPath = GetRuntimeModelPath(install);
                    LlamaServerRouterProbeResult probe = await _client.ProbeManagedModelAsync(
                            ownership.Endpoint,
                            install.Manifest.ModelAlias,
                            runtimeModelPath,
                            startToken)
                        .ConfigureAwait(false);
                    if (probe.IsReadyForManagedModel(runtimeModelPath))
                    {
                        LocalAiInstallManifest verifiedManifest = install.Manifest with
                        {
                            Endpoint = ownership.Endpoint.AbsoluteUri,
                        };
                        await _manifestStore.SaveAsync(verifiedManifest, cancellationToken).ConfigureAwait(false);
                        _install = _manifestStore.ResolveAndValidate(verifiedManifest);

                        LocalAiEndpointLifecycleResult published = await PublishRouteAsync(
                                _install,
                                cancellationToken)
                            .ConfigureAwait(false);
                        if (!published.Success)
                        {
                            return await FailPublicationAsync(
                                    published, _install,
                                    "The Local AI gateway provider could not be safely published.")
                                .ConfigureAwait(false);
                        }

                        return PublishHealthy(probe);
                    }
                }

                await _platform.DelayAsync(_options.HealthPollInterval, startToken).ConfigureAwait(false);
            }

            return await FailStartupAsync(
                    LocalAiRuntimeState.Failed,
                    "The local AI router did not become healthy before the startup timeout.",
                    install)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            !cancellationToken.IsCancellationRequested &&
            !_lifetime.IsCancellationRequested)
        {
            return await FailStartupAsync(
                    LocalAiRuntimeState.Failed,
                    "The local AI router did not become healthy before the startup timeout.",
                    _install ?? install)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await CancelStartupAsync(
                    _install ?? install,
                    terminalTeardownRequired: true)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error("Managed llama-server startup failed.", ex);
            return await FailStartupAsync(
                    LocalAiRuntimeState.Failed,
                    Sanitize(ex.Message),
                    _install ?? install)
                .ConfigureAwait(false);
        }
    }

    private LlamaServerRouterLaunchPlan ResolveChildProcessLaunchPlan(LlamaServerRouterLaunchPlan launchPlan)
    {
        string physicalPresetPath = ResolveChildProcessPath(launchPlan.PresetPath);
        var arguments = launchPlan.Arguments.ToBuilder();
        int presetFlag = arguments.IndexOf("--models-preset");
        if (presetFlag < 0 || presetFlag + 1 >= arguments.Count)
            throw new InvalidDataException("The llama-server launch plan is missing its models preset path.");
        arguments[presetFlag + 1] = physicalPresetPath;
        return launchPlan with
        {
            Arguments = arguments.MoveToImmutable(),
            PresetPath = physicalPresetPath,
        };
    }

    private string ResolveChildProcessPath(string path)
    {
        string resolved = _options.ResolveChildProcessPath(path);
        if (string.IsNullOrWhiteSpace(resolved) || !Path.IsPathFullyQualified(resolved))
            throw new InvalidDataException("A Local AI child-process path did not resolve to an absolute path.");
        return Path.GetFullPath(resolved);
    }

    private async Task<LocalAiRuntimeSnapshot> RefreshCoreAsync(CancellationToken cancellationToken)
    {
        bool installLoaded = false;
        if (_explicitStopRequested)
        {
            if (_install is not null || Snapshot.State != LocalAiRuntimeState.Stopped ||
                _gatewayRouteRequiresResolution)
                return Snapshot;
            if (_options.EndpointLifecycle.HasReleasableOwnership)
            {
                installLoaded = await TryLoadInstallAsync(cancellationToken, preserveUnavailableSnapshot: true)
                    .ConfigureAwait(false);
                if (!installLoaded)
                    return Snapshot;
            }
            _explicitStopRequested = false;
        }
        if (_gatewayRouteRequiresResolution && _install is not null &&
            (_managedProcess is null || _managedProcess.HasExited))
        {
            return Snapshot;
        }

        if (!installLoaded && !await TryLoadInstallAsync(cancellationToken).ConfigureAwait(false))
            return Snapshot;

        try
        {
            ValidateInstalledFilesForStatus(_install!);
        }
        catch (InvalidDataException ex)
        {
            return Publish(LocalAiRuntimeState.Failed, LocalAiOwnership.None, Sanitize(ex.Message));
        }

        if (_managedProcess is null || _managedProcess.HasExited)
        {
            if (_install!.Endpoint is { } persistedEndpoint)
            {
                WindowsTcpListenerSnapshotResult snapshot = _platform.CaptureListeners();
                if (!snapshot.Ipv4Complete)
                    return Publish(LocalAiRuntimeState.Conflict, LocalAiOwnership.None, "TCP listener ownership could not be determined.");
                if (FindEndpointListeners(snapshot, persistedEndpoint.Port).Count > 0)
                {
                    return Publish(
                        LocalAiRuntimeState.Conflict,
                        LocalAiOwnership.None,
                        "A process not owned by this companion is using the last verified Local AI endpoint.");
                }
            }

            return Publish(
                LocalAiRuntimeState.Stopped,
                LocalAiOwnership.None,
                null,
                modelState: LocalAiModelAvailabilityState.Verified);
        }

        LocalAiResolvedInstall install = _install!;
        EndpointOwnershipObservation ownership = DiscoverOwnedEndpoint(install, _managedProcess);
        if (!ownership.IsComplete)
        {
            LocalAiRuntimeSnapshot? failure = await QuiesceOrStopAsync(
                    install,
                    LocalAiQuiesceReason.EndpointCycle,
                    stopAfterQuiesce: true,
                    stopUnsafeProcessOnFailure: true,
                    cancellationToken)
                .ConfigureAwait(false);
            return failure ?? Publish(
                LocalAiRuntimeState.Conflict,
                LocalAiOwnership.None,
                "TCP listener ownership could not be determined.");
        }
        if (ownership.ConflictDetail is not null)
        {
            LocalAiRuntimeSnapshot? failure = await QuiesceOrStopAsync(
                    install,
                    LocalAiQuiesceReason.EndpointCycle,
                    stopAfterQuiesce: true,
                    stopUnsafeProcessOnFailure: true,
                    cancellationToken)
                .ConfigureAwait(false);
            return failure ?? Publish(
                LocalAiRuntimeState.Conflict,
                LocalAiOwnership.None,
                ownership.ConflictDetail);
        }
        if (ownership.Endpoint is null)
        {
            LocalAiRuntimeSnapshot? failure = await QuiesceOrStopAsync(
                    install,
                    LocalAiQuiesceReason.EndpointCycle,
                    stopAfterQuiesce: false,
                    stopUnsafeProcessOnFailure: false,
                    cancellationToken)
                .ConfigureAwait(false);
            return failure ?? Publish(
                LocalAiRuntimeState.Starting,
                LocalAiOwnership.CompanionManaged,
                "The local AI router has not opened its endpoint yet.",
                _managedProcess.ProcessId,
                _managedProcess.StartedAtUtc);
        }

        string runtimeModelPath = GetRuntimeModelPath(install);
        LlamaServerRouterProbeResult probe = await _client.ProbeManagedModelAsync(
                ownership.Endpoint,
                install.Manifest.ModelAlias,
                runtimeModelPath,
                cancellationToken)
            .ConfigureAwait(false);
        if (probe.IsReadyForManagedModel(runtimeModelPath))
        {
            bool endpointChanged = install.Endpoint != ownership.Endpoint;
            if (endpointChanged && _options.GetRecoveryPort?.Invoke(install) is { } required &&
                required != ownership.Endpoint.Port)
                return PublishManagedFailure("Managed llama-server did not bind the requested fixed port.");
            if (_snapshot.State != LocalAiRuntimeState.Healthy || endpointChanged)
            {
                if (endpointChanged && _snapshot.State == LocalAiRuntimeState.Healthy)
                {
                    LocalAiRuntimeSnapshot? failure = await QuiesceOrStopAsync(
                            install,
                            LocalAiQuiesceReason.EndpointCycle,
                            stopAfterQuiesce: false,
                            stopUnsafeProcessOnFailure: false,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (failure is not null)
                        return failure;
                }

                LocalAiEndpointLifecycleResult published;
                try
                {
                    install = await BindVerifiedEndpointAsync(
                            install,
                            ownership.Endpoint,
                            cancellationToken)
                        .ConfigureAwait(false);
                    published = await PublishRouteAsync(
                            install,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try
                    {
                        using var recoveryTimeout = new CancellationTokenSource(_options.ShutdownTimeout);
                        install = await BindVerifiedEndpointAsync(
                                install,
                                ownership.Endpoint,
                                recoveryTimeout.Token)
                            .ConfigureAwait(false);
                        LocalAiEndpointLifecycleResult recovered = await PublishRouteAsync(
                                install,
                                recoveryTimeout.Token)
                            .ConfigureAwait(false);
                        if (recovered.Success)
                        {
                            PublishHealthy(probe);
                        }
                        else
                        {
                            await FailPublicationAsync(
                                    recovered, install,
                                    "The canceled Local AI endpoint refresh could not restore gateway routing.")
                                .ConfigureAwait(false);
                        }
                    }
                    catch (Exception recoveryException)
                    {
                        await FailStartupAsync(
                                LocalAiRuntimeState.Failed,
                                $"The canceled Local AI endpoint refresh could not restore gateway routing: {Sanitize(recoveryException.Message)}",
                                _install ?? install)
                            .ConfigureAwait(false);
                    }
                    throw;
                }
                catch (Exception ex)
                {
                    await FailStartupAsync(
                            LocalAiRuntimeState.Failed,
                            $"The verified Local AI endpoint could not be republished: {Sanitize(ex.Message)}",
                            _install ?? install)
                        .ConfigureAwait(false);
                    throw;
                }
                if (!published.Success)
                {
                    return await FailPublicationAsync(
                            published, _install ?? install,
                            "The verified Local AI endpoint could not be republished.")
                        .ConfigureAwait(false);
                }
            }

            return PublishHealthy(probe);
        }

        LocalAiRuntimeSnapshot? quiesceFailure = await QuiesceOrStopAsync(
                install,
                LocalAiQuiesceReason.EndpointCycle,
                stopAfterQuiesce: false,
                stopUnsafeProcessOnFailure: false,
                cancellationToken)
            .ConfigureAwait(false);
        if (quiesceFailure is not null)
            return quiesceFailure;

        return Publish(
            LocalAiRuntimeState.Starting,
            LocalAiOwnership.CompanionManaged,
            probe.Detail ?? "The local AI router has not verified the managed model yet.",
            _managedProcess.ProcessId,
            _managedProcess.StartedAtUtc);
    }

    private async Task<LocalAiRuntimeSnapshot?> QuiesceOrStopAsync(
        LocalAiResolvedInstall install,
        LocalAiQuiesceReason reason,
        bool stopAfterQuiesce,
        bool stopUnsafeProcessOnFailure,
        CancellationToken cancellationToken)
    {
        if (stopUnsafeProcessOnFailure && !stopAfterQuiesce)
        {
            throw new ArgumentException(
                "Unsafe-process cleanup is only valid when the endpoint will be stopped.",
                nameof(stopUnsafeProcessOnFailure));
        }

        LocalAiEndpointLifecycleResult quiesced;
        try
        {
            quiesced = await QuiesceRouteAsync(install, reason, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            LocalAiQuiesceReason recoveryReason = stopUnsafeProcessOnFailure
                ? LocalAiQuiesceReason.EndpointCycle
                : LocalAiQuiesceReason.Teardown;
            bool withdrawn = await RetryQuiesceAsync(
                        install,
                        recoveryReason,
                        "after refresh withdrawal was interrupted")
                    .ConfigureAwait(false);
            if (withdrawn)
            {
                ++_generation;
                await DisposeManagedProcessAsync(CancellationToken.None).ConfigureAwait(false);
                string detail = recoveryReason == LocalAiQuiesceReason.Teardown
                    ? "The Local AI endpoint cycle was interrupted; terminal gateway routing was restored."
                    : "The Local AI provider was withdrawn after an interrupted endpoint cycle; the managed primary remains selected until Local AI is started or stopped.";
                Publish(
                    LocalAiRuntimeState.Failed,
                    LocalAiOwnership.None,
                    detail);
            }
            else if (stopUnsafeProcessOnFailure)
            {
                ++_generation;
                await DisposeManagedProcessAsync(CancellationToken.None).ConfigureAwait(false);
                PublishTerminalCleanupFailure(
                    "The Local AI gateway provider withdrawal did not complete; the untrusted managed listener was stopped.");
            }
            else
            {
                await PublishRefreshCleanupFailureAsync(
                        "The Local AI gateway provider withdrawal did not complete.")
                    .ConfigureAwait(false);
            }
            throw;
        }
        if (quiesced.Success && !stopAfterQuiesce)
            return null;
        if (quiesced.Success)
        {
            ++_generation;
            await DisposeManagedProcessAsync(CancellationToken.None).ConfigureAwait(false);
            return null;
        }

        if (stopUnsafeProcessOnFailure)
        {
            bool retried = await RetryQuiesceAsync(
                    install,
                    LocalAiQuiesceReason.EndpointCycle,
                    "after refresh endpoint-cycle withdrawal failed")
                .ConfigureAwait(false);
            if (retried)
            {
                if (stopAfterQuiesce)
                {
                    ++_generation;
                    await DisposeManagedProcessAsync(CancellationToken.None).ConfigureAwait(false);
                }
                return null;
            }
            ++_generation;
            await DisposeManagedProcessAsync(CancellationToken.None).ConfigureAwait(false);
            return PublishTerminalCleanupFailure(
                $"{quiesced.Detail ?? "The Local AI gateway provider could not be safely disabled."} The untrusted managed listener was stopped.");
        }

        bool teardownSucceeded = reason != LocalAiQuiesceReason.Teardown &&
            await WithdrawRouteAsync(
                    install,
                    "after refresh withdrawal failed")
                .ConfigureAwait(false);
        if (!teardownSucceeded)
        {
            return await PublishRefreshCleanupFailureAsync(quiesced.Detail).ConfigureAwait(false);
        }

        ++_generation;
        await DisposeManagedProcessAsync(CancellationToken.None).ConfigureAwait(false);
        return Publish(
            LocalAiRuntimeState.Failed,
            LocalAiOwnership.None,
            quiesced.Detail ?? "The Local AI gateway provider could not be safely disabled.");
    }

    private async Task<LocalAiResolvedInstall> BindVerifiedEndpointAsync(
        LocalAiResolvedInstall install,
        Uri endpoint,
        CancellationToken cancellationToken)
    {
        if (install.Endpoint == endpoint)
            return install;

        LocalAiInstallManifest verifiedManifest = install.Manifest with
        {
            Endpoint = endpoint.AbsoluteUri,
        };
        await _manifestStore.SaveAsync(verifiedManifest, cancellationToken).ConfigureAwait(false);
        _install = _manifestStore.ResolveAndValidate(verifiedManifest);
        return _install;
    }

    private async Task<bool> TryLoadInstallAsync(CancellationToken cancellationToken, bool preserveUnavailableSnapshot = false)
    {
        try
        {
            _install = await _manifestStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _logger.Error("Could not load the local AI installation manifest.", ex);
            if (!preserveUnavailableSnapshot)
                Publish(LocalAiRuntimeState.Failed, LocalAiOwnership.None, Sanitize(ex.Message));
            return false;
        }

        if (_install is not null)
        {
            try
            {
                await _options.EndpointLifecycle.SettleModelRebindAsync(_manifestStore.LoadAsync, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
            {
                _logger.Error("Could not settle the Local AI Gateway binding with the installation manifest.", ex);
                if (!preserveUnavailableSnapshot)
                    Publish(LocalAiRuntimeState.Failed, LocalAiOwnership.None, Sanitize(ex.Message));
                return false;
            }
            return true;
        }
        if (!preserveUnavailableSnapshot)
            Publish(LocalAiRuntimeState.NotInstalled, LocalAiOwnership.None, "Local AI is not installed.");
        return false;
    }

    private async Task ValidateInstalledFilesAsync(
        LocalAiResolvedInstall install,
        CancellationToken cancellationToken)
    {
        DisposeVerifiedModelHandle();
        ValidateInstalledFilesForStatus(install);

        if (!install.Manifest.UsesHubCache)
        {
            _runtimeModelPath = install.ModelPath;
            return;
        }

        _verifiedModel =
            await _modelFileVerifier.TryOpenAsync(
                    install.Manifest.ModelCacheRoot!,
                    install.ModelPath,
                    install.Manifest.ModelAsset.SizeBytes,
                    new Sha256Digest(install.Manifest.ModelAsset.Sha256),
                    cancellationToken)
                .ConfigureAwait(false);
        if (_verifiedModel is null)
        {
            _runtimeModelPath = null;
            throw new InvalidDataException(
                "The shared Hugging Face cache model is unsafe or no longer matches its receipt.");
        }

        // Schema-5 extra assets (a DFlash draft checkpoint) are loaded natively
        // by llama-server exactly like the primary weights, and they
        // live in the same shared, user-writable hub cache. Rehash them here and hold
        // the handles for the process lifetime, so a file swapped after setup cannot
        // reach the loader with only a structural path check behind it.
        foreach ((LocalAiAssetReceipt receipt, string cachedPath) in
                 install.Manifest.AdditionalModelAssetsOrEmpty
                     .Zip(install.Manifest.AdditionalModelPathsOrEmpty))
        {
            LocalAiVerifiedModelLease? verifiedAsset =
                await _modelFileVerifier.TryOpenAsync(
                        install.Manifest.ModelCacheRoot!,
                        cachedPath,
                        receipt.SizeBytes,
                        new Sha256Digest(receipt.Sha256),
                        cancellationToken)
                    .ConfigureAwait(false);
            if (verifiedAsset is null)
            {
                DisposeVerifiedModelHandle();
                throw new InvalidDataException(
                    $"The shared Hugging Face cache asset '{receipt.FileName}' is unsafe or no longer matches its receipt.");
            }

            _verifiedAdditionalAssets.Add(verifiedAsset);
        }

        _runtimeModelPath = _verifiedModel.ResolvedPath;
    }

    private static void ValidateInstalledFilesForStatus(LocalAiResolvedInstall install)
    {
        if (!File.Exists(install.ExecutablePath))
            throw new InvalidDataException("The managed llama-server executable is missing.");
        string implementationLibrary = Path.Combine(
            Path.GetDirectoryName(install.ExecutablePath)!,
            LlamaRuntimeCatalog.ServerImplementationLibraryName);
        if (!File.Exists(implementationLibrary) ||
            (File.GetAttributes(implementationLibrary) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException(
                "The managed llama-server implementation library is missing or unsafe.");
        }
        if (install.Manifest.UsesHubCache)
        {
            if (!File.Exists(install.ModelPath))
                throw new InvalidDataException("The managed GGUF model is missing.");
            return;
        }

        var model = new FileInfo(install.ModelPath);
        if (!model.Exists || model.Length != install.Manifest.ModelAsset.SizeBytes)
            throw new InvalidDataException("The managed GGUF model is missing or has an unexpected size.");
    }

    private async Task WritePresetAtomicallyAsync(
        LlamaServerRouterLaunchPlan plan,
        CancellationToken cancellationToken)
    {
        _options.Paths.EnsureDirectories();
        string temporaryPath = Path.Combine(
            _options.Paths.RootDirectory,
            $".{Path.GetFileName(plan.PresetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            _ = _options.Paths.ResolveContainedPath(Path.GetFileName(temporaryPath), nameof(temporaryPath));
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                16 * 1024,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                byte[] content = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(plan.PresetContent);
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            _ = _options.Paths.ResolveContainedPath(
                Path.GetRelativePath(_options.Paths.RootDirectory, plan.PresetPath),
                nameof(plan.PresetPath));
            File.Move(temporaryPath, plan.PresetPath, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch { }
        }
    }

    private async Task<LocalAiRuntimeSnapshot> StopCoreAsync(
        LocalAiQuiesceReason reason,
        CancellationToken cancellationToken)
    {
        if (_install is null && !await TryLoadInstallAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reason != LocalAiQuiesceReason.Teardown || _managedProcess is not null ||
                !_options.EndpointLifecycle.HasReleasableOwnership)
                return Snapshot;
            await _options.EndpointLifecycle.ConfirmWithdrawnWithoutInstallAsync(cancellationToken).ConfigureAwait(false);
            _gatewayRouteRequiresResolution = false;
            return Publish(LocalAiRuntimeState.Stopped, LocalAiOwnership.None,
                "The original Gateway confirmed withdrawal. The Local AI installation receipt still needs repair.");
        }

        LocalAiEndpointLifecycleResult quiesced;
        try
        {
            quiesced = await QuiesceRouteAsync(_install!, reason, cancellationToken,
                    republishes: reason == LocalAiQuiesceReason.EndpointCycle)
                .ConfigureAwait(false);
            if (quiesced.RestoreEndpoint is not null && _managedProcess is { HasExited: false })
            {
                // A cold start can restore the port. A live Restart cannot release it while still routed.
                _preserveEndpointOnPublicationFailure = true;
                cancellationToken.ThrowIfCancellationRequested();
                var withdrawn = await _options.EndpointLifecycle.WithdrawRetainedRouteAsync(_install!, cancellationToken)
                    .ConfigureAwait(false);
                if (!withdrawn.Success || withdrawn.RestoreEndpoint is not null)
                    return PublishManagedFailure(withdrawn.Detail ??
                        "The Local AI route could not be safely disabled; the managed listener remains running.");
                _preserveEndpointOnPublicationFailure = false;
            }
        }
        catch
        {
            if (reason == LocalAiQuiesceReason.Teardown)
            {
                bool withdrawn = await WithdrawRouteAsync(
                        _install!,
                        "after explicit stop withdrawal was interrupted")
                    .ConfigureAwait(false);
                if (withdrawn)
                {
                    ++_generation;
                    await DisposeManagedProcessAsync(CancellationToken.None).ConfigureAwait(false);
                    PublishTerminalCleanupFailure("Local AI stop was interrupted.");
                }
                else if (_managedProcess is { HasExited: false })
                {
                    PublishManagedFailure(
                        "Local AI stop was interrupted, but gateway routing could not be safely disabled; the managed listener remains running.");
                }
                else
                {
                    ++_generation;
                    await DisposeManagedProcessAsync(CancellationToken.None).ConfigureAwait(false);
                    PublishTerminalCleanupFailure(
                        "Local AI stop was interrupted, but gateway routing could not be safely disabled.");
                }
            }
            throw;
        }
        if (!quiesced.Success)
        {
            if (reason == LocalAiQuiesceReason.EndpointCycle)
            {
                bool withdrawn = await WithdrawRouteAsync(
                        _install!,
                        "after restart withdrawal failed")
                    .ConfigureAwait(false);
                if (withdrawn)
                {
                    ++_generation;
                    await DisposeManagedProcessAsync(CancellationToken.None).ConfigureAwait(false);
                    return Publish(
                        LocalAiRuntimeState.Failed,
                        LocalAiOwnership.None,
                        quiesced.Detail ?? "The Local AI gateway provider could not be safely disabled.");
                }
            }
            return Publish(
                LocalAiRuntimeState.Failed,
                _managedProcess is null ? LocalAiOwnership.None : LocalAiOwnership.CompanionManaged,
                quiesced.Detail ?? "The Local AI gateway provider could not be safely disabled.",
                _managedProcess?.ProcessId,
                _managedProcess?.StartedAtUtc);
        }

        if (_managedProcess is null)
        {
            ++_generation;
            return Publish(
                LocalAiRuntimeState.Stopped,
                LocalAiOwnership.None,
                null,
                modelState: LocalAiModelAvailabilityState.Verified);
        }

        _stopping = true;
        ++_generation;
        Publish(LocalAiRuntimeState.Stopping, LocalAiOwnership.CompanionManaged, "Stopping the local AI router.", _managedProcess.ProcessId, _managedProcess.StartedAtUtc);
        try
        {
            await DisposeManagedProcessAsync(cancellationToken).ConfigureAwait(false);
            return Publish(
                LocalAiRuntimeState.Stopped,
                LocalAiOwnership.None,
                null,
                modelState: LocalAiModelAvailabilityState.Verified);
        }
        finally
        {
            _stopping = false;
        }
    }

    private Task<LocalAiRuntimeSnapshot> FailPublicationAsync(
        LocalAiEndpointLifecycleResult result, LocalAiResolvedInstall install, string fallbackDetail)
    {
        string detail = result.Detail ?? fallbackDetail;
        if (!result.PreserveEndpoint)
            return FailStartupAsync(LocalAiRuntimeState.Failed, detail, install);
        _preserveEndpointOnPublicationFailure = true;
        _gatewayRouteRequiresResolution = true;
        return Task.FromResult(PublishManagedFailure(detail));
    }

    private async Task<LocalAiRuntimeSnapshot> FailStartupAsync(
        LocalAiRuntimeState state,
        string detail,
        LocalAiResolvedInstall? routeToWithdraw = null,
        bool stopUnsafeListener = false,
        LocalAiRuntimeDetailCode detailCode = LocalAiRuntimeDetailCode.None)
    {
        bool withdrawalFailed = routeToWithdraw is not null &&
            !await WithdrawRouteAsync(routeToWithdraw, "after a failed start").ConfigureAwait(false);
        if (withdrawalFailed && _managedProcess is { HasExited: false })
        {
            if (stopUnsafeListener)
            {
                ++_generation;
                await DisposeManagedProcessAsync(CancellationToken.None).ConfigureAwait(false);
                return PublishTerminalCleanupFailure(
                    $"{detail} The Local AI route could not be safely disabled; the untrusted managed listener was stopped.");
            }
            return PublishManagedFailure(
                $"{detail} The Local AI route could not be safely disabled; the managed listener remains running.");
        }

        ++_generation;
        await DisposeManagedProcessAsync(CancellationToken.None).ConfigureAwait(false);
        if (withdrawalFailed)
        {
            return PublishTerminalCleanupFailure(
                $"{detail} The Local AI route could not be safely disabled.");
        }
        // The code applies only when the published detail is exactly the one it names.
        return Publish(state, LocalAiOwnership.None, detail, detailCode: detailCode);
    }

    private async Task CancelStartupAsync(
        LocalAiResolvedInstall install,
        bool terminalTeardownRequired)
    {
        bool withdrawalFailed = terminalTeardownRequired &&
            !await WithdrawRouteAsync(install, "after startup cancellation").ConfigureAwait(false);
        if (withdrawalFailed && _managedProcess is { HasExited: false })
        {
            PublishManagedFailure(
                "Local AI startup was canceled, but gateway routing could not be safely disabled; the managed listener remains running.");
            return;
        }

        ++_generation;
        await DisposeManagedProcessAsync(CancellationToken.None).ConfigureAwait(false);
        if (withdrawalFailed)
        {
            PublishTerminalCleanupFailure(
                "Local AI startup was canceled, but gateway routing could not be safely disabled.");
            return;
        }
        Publish(LocalAiRuntimeState.Stopped, LocalAiOwnership.None, "Local AI startup was canceled.");
    }

    private async Task<bool> WithdrawRouteAsync(LocalAiResolvedInstall install, string context)
        => await RetryQuiesceAsync(
                install,
                LocalAiQuiesceReason.Teardown,
                context)
            .ConfigureAwait(false);

    private async Task<bool> RetryQuiesceAsync(
        LocalAiResolvedInstall install,
        LocalAiQuiesceReason reason,
        string context)
    {
        try
        {
            LocalAiEndpointLifecycleResult withdrawn = await QuiesceRouteAsync(
                    install,
                    reason,
                    CancellationToken.None)
                .ConfigureAwait(false);
            if (!withdrawn.Success)
            {
                _logger.Warn($"{withdrawn.Detail ?? "The Local AI route could not be withdrawn"} {context}.");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warn($"The Local AI route could not be withdrawn {context}: {Sanitize(ex.Message)}");
            return false;
        }
    }

    private async Task<LocalAiEndpointLifecycleResult> QuiesceRouteAsync(
        LocalAiResolvedInstall install,
        LocalAiQuiesceReason reason,
        CancellationToken cancellationToken,
        bool republishes = false)
    {
        _gatewayRouteRequiresResolution = true;

        LocalAiEndpointLifecycleResult result = await (republishes
            ? _options.EndpointLifecycle.QuiesceForRepublishAsync(install, cancellationToken)
            : _options.EndpointLifecycle.QuiesceAsync(install, reason, cancellationToken))
            .ConfigureAwait(false);
        if (reason == LocalAiQuiesceReason.Teardown && result.Success)
            _gatewayRouteRequiresResolution = false;
        return result;
    }

    private async Task<LocalAiEndpointLifecycleResult> PublishRouteAsync(
        LocalAiResolvedInstall install,
        CancellationToken cancellationToken)
    {
        _preserveEndpointOnPublicationFailure = false;
        LocalAiEndpointLifecycleResult result = await _options.EndpointLifecycle
            .PublishAsync(install, cancellationToken, _explicitStartProgress)
            .ConfigureAwait(false);
        if (result.Success)
            _gatewayRouteRequiresResolution = false;
        return result;
    }

    private LocalAiRuntimeSnapshot PublishManagedFailure(string detail) =>
        Publish(
            LocalAiRuntimeState.Failed,
            LocalAiOwnership.CompanionManaged,
            detail,
            _managedProcess?.ProcessId,
            _managedProcess?.StartedAtUtc);

    private LocalAiRuntimeSnapshot PublishTerminalCleanupFailure(string detail) =>
        Publish(
            LocalAiRuntimeState.Failed,
            LocalAiOwnership.None,
            detail);

    private async Task<LocalAiRuntimeSnapshot> PublishRefreshCleanupFailureAsync(string? detail)
    {
        const string fallbackDetail =
            "The Local AI gateway provider could not be safely disabled during endpoint refresh.";
        if (_managedProcess is { HasExited: false })
        {
            return PublishManagedFailure(
                $"{detail ?? fallbackDetail} The managed listener remains running.");
        }

        ++_generation;
        if (_managedProcess is not null)
            await _managedProcess.DisposeAsync().ConfigureAwait(false);
        _managedProcess = null;
        DisposeVerifiedModelHandle();
        return PublishTerminalCleanupFailure(detail ?? fallbackDetail);
    }

    private async Task CompleteInterruptedRestartAsync(LocalAiResolvedInstall install, string outcome)
    {
        bool withdrawn = await WithdrawRouteAsync(
                install,
                $"after restart was {outcome}")
            .ConfigureAwait(false);
        if (!withdrawn)
        {
            if (_managedProcess is { HasExited: false })
            {
                PublishManagedFailure(
                    $"Local AI restart was {outcome}, but gateway routing could not be safely disabled; the managed listener remains running.");
            }
            else
            {
                ++_generation;
                await DisposeManagedProcessAsync(CancellationToken.None).ConfigureAwait(false);
                PublishTerminalCleanupFailure(
                    $"Local AI restart was {outcome}, but gateway routing could not be safely disabled.");
            }
            return;
        }

        ++_generation;
        await DisposeManagedProcessAsync(CancellationToken.None).ConfigureAwait(false);
        PublishTerminalCleanupFailure($"Local AI restart was {outcome}.");
    }

    private async Task DisposeManagedProcessAsync(
        CancellationToken cancellationToken,
        bool preserveForRetry = true)
    {
        ILocalAiManagedProcess? process = _managedProcess;
        _managedProcess = null;
        if (process is null)
        {
            DisposeVerifiedModelHandle();
            return;
        }
        bool preserved = false;
        try
        {
            await process.StopAsync(_options.ShutdownTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (preserveForRetry)
            {
                if (!process.HasExited)
                {
                    _managedProcess = process;
                    preserved = true;
                    PublishManagedFailure(
                        $"The managed listener remains running because it could not be stopped: {Sanitize(ex.Message)}");
                }
                else
                {
                    PublishTerminalCleanupFailure(
                        $"The managed Local AI listener shutdown failed after the process exited: {Sanitize(ex.Message)}");
                }
                throw;
            }
            if (!process.HasExited)
            {
                try
                {
                    await process.StopAsync(_options.ShutdownTimeout, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception stopException)
                {
                    _logger.Warn(
                        $"The managed Local AI process could not be stopped during final disposal: {Sanitize(stopException.Message)}");
                }
            }
        }
        finally
        {
            if (!preserved)
            {
                await process.DisposeAsync().ConfigureAwait(false);
                DisposeVerifiedModelHandle();
            }
        }
    }

    private void OnManagedProcessExited(long generation, LocalAiManagedProcessExit exit)
    {
        Task exitTask;
        lock (_exitTasksGate)
        {
            if (!_acceptExitTasks)
                return;
            exitTask = Task.Run(() => HandleManagedProcessExitedAsync(generation, exit));
            _exitTasks.Add(exitTask);
        }
        _ = RemoveCompletedExitTaskAsync(exitTask);
    }

    private async Task HandleManagedProcessExitedAsync(long generation, LocalAiManagedProcessExit exit)
    {
        LocalAiResolvedInstall? restartInstall = null;
        try
        {
            await _operationGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed || _stopping || generation != _generation)
                    return;
                ILocalAiManagedProcess? exited = _managedProcess;
                _managedProcess = null;
                if (exited is not null)
                    await exited.DisposeAsync().ConfigureAwait(false);
                DisposeVerifiedModelHandle();

                bool willRestart = !_automaticResumeSuppressed && !_explicitStopRequested &&
                    _restartAttempts < _options.MaxRestartAttempts;
                restartInstall = _install;
                if (_install is not null)
                {
                    if (willRestart)
                    {
                        LocalAiEndpointLifecycleResult quiesced;
                        try
                        {
                            quiesced = await QuiesceRouteAsync(
                                    _install,
                                    LocalAiQuiesceReason.EndpointCycle,
                                    CancellationToken.None,
                                    republishes: true)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            bool withdrawn = await WithdrawRouteAsync(
                                    _install,
                                    "after automatic-restart withdrawal was interrupted")
                                .ConfigureAwait(false);
                            if (withdrawn)
                            {
                                Publish(
                                    LocalAiRuntimeState.Failed,
                                    LocalAiOwnership.None,
                                    $"The Local AI gateway provider withdrawal failed after the router exited: {Sanitize(ex.Message)}");
                            }
                            else
                            {
                                PublishTerminalCleanupFailure(
                                    $"The Local AI gateway provider withdrawal failed after the router exited: {Sanitize(ex.Message)} Terminal gateway routing could not be restored.");
                            }
                            return;
                        }
                        if (!quiesced.Success)
                        {
                            bool withdrawn = await WithdrawRouteAsync(
                                    _install,
                                    "after automatic-restart withdrawal failed")
                                .ConfigureAwait(false);
                            if (withdrawn)
                            {
                                Publish(
                                    LocalAiRuntimeState.Failed,
                                    LocalAiOwnership.None,
                                    quiesced.Detail ?? "The Local AI gateway provider could not be safely disabled after the router exited.");
                            }
                            else
                            {
                                PublishTerminalCleanupFailure(
                                    $"{quiesced.Detail ?? "The Local AI gateway provider could not be safely disabled after the router exited."} Terminal gateway routing could not be restored.");
                            }
                            return;
                        }
                    }
                    else if (!await WithdrawRouteAsync(
                            _install,
                            "after automatic restart attempts were exhausted")
                        .ConfigureAwait(false))
                    {
                        Publish(
                            LocalAiRuntimeState.Failed,
                            LocalAiOwnership.None,
                            "The Local AI gateway provider could not be safely disabled after restart attempts were exhausted.");
                        return;
                    }
                }
                Publish(
                    LocalAiRuntimeState.Failed,
                    LocalAiOwnership.None,
                    $"Managed llama-server exited unexpectedly{(exit.ExitCode.HasValue ? $" with code {exit.ExitCode.Value}" : string.Empty)}.");
                if (!willRestart)
                    return;
                _restartAttempts++;
            }
            finally
            {
                _operationGate.Release();
            }

            await _platform.DelayAsync(_options.RestartDelay, CancellationToken.None).ConfigureAwait(false);
            await _operationGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_disposed && !_stopping && !_automaticResumeSuppressed &&
                    !_explicitStopRequested && generation == _generation)
                {
                    LocalAiRuntimeSnapshot restarted;
                    try
                    {
                        restarted = await EnsureStartedCoreAsync(_lifetime.Token)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        if (restartInstall is not null)
                            await CompleteAutomaticRestartFailureAsync(restartInstall).ConfigureAwait(false);
                        throw;
                    }
                    if (restarted.State is LocalAiRuntimeState.Failed or LocalAiRuntimeState.NotInstalled &&
                        restartInstall is not null)
                    {
                        await CompleteAutomaticRestartFailureAsync(restartInstall).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _operationGate.Release();
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Managed llama-server automatic restart failed.", ex);
        }
    }

    private async Task CompleteAutomaticRestartFailureAsync(LocalAiResolvedInstall restartInstall)
    {
        LocalAiResolvedInstall cleanupInstall = _install ?? restartInstall;
        bool withdrawn = await WithdrawRouteAsync(
                cleanupInstall,
                "after automatic restart startup did not complete")
            .ConfigureAwait(false);
        if (!withdrawn)
        {
            if (_managedProcess is { HasExited: false })
            {
                PublishManagedFailure(
                    "Automatic Local AI restart did not complete and gateway routing could not be safely disabled; the managed listener remains running.");
            }
            else
            {
                PublishTerminalCleanupFailure(
                    "Automatic Local AI restart did not complete and gateway routing could not be safely disabled.");
            }
            return;
        }

        if (_managedProcess is { HasExited: false })
        {
            ++_generation;
            await DisposeManagedProcessAsync(CancellationToken.None).ConfigureAwait(false);
            PublishTerminalCleanupFailure("Automatic Local AI restart did not complete.");
        }
    }

    private async Task RemoveCompletedExitTaskAsync(Task exitTask)
    {
        await exitTask.ConfigureAwait(false);
        lock (_exitTasksGate)
            _exitTasks.Remove(exitTask);
    }

    private EndpointOwnershipObservation DiscoverOwnedEndpoint(
        LocalAiResolvedInstall install,
        ILocalAiManagedProcess process)
    {
        WindowsTcpListenerSnapshotResult snapshot = _platform.CaptureListeners();
        if (!snapshot.Ipv4Complete)
            return new(false, null, null);

        WindowsTcpListenerInfo[] loopbackListeners = snapshot.Listeners
            .Where(IsIpv4LoopbackListener)
            .ToArray();
        if (snapshot.Listeners.Any(listener =>
                listener.ProcessId == process.ProcessId &&
                listener.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                !IsIpv4LoopbackListener(listener)))
        {
            return new(
                true,
                null,
                "Managed llama-server opened an IPv4 listener outside the loopback interface.");
        }
        WindowsTcpListenerInfo[] processListeners = loopbackListeners
            .Where(listener => listener.ProcessId == process.ProcessId)
            .ToArray();
        WindowsTcpListenerInfo[] ownedListeners = processListeners
            .Where(listener => IsManagedListener(listener, process))
            .ToArray();
        if (processListeners.Length != ownedListeners.Length)
        {
            return new(
                true,
                null,
                "A llama-server listener was found, but its process start time could not be verified.");
        }

        int requestedPort = install.Manifest.RequestedPort;
        if (requestedPort != LocalAiPortPolicy.Automatic)
        {
            IReadOnlyList<WindowsTcpListenerInfo> requestedListeners = FindEndpointListeners(snapshot, requestedPort);
            if (requestedListeners.Any(listener => !IsManagedListener(listener, process)))
                return new(true, null, "Another process owns the configured llama-server endpoint.");
            if (ownedListeners.Any(listener => listener.Port != requestedPort))
                return new(true, null, "Managed llama-server did not bind the requested fixed port.");
            if (requestedListeners.Count == 0)
                return new(true, null, null);
            return new(true, BuildEndpoint(requestedPort), null);
        }

        int[] ownedPorts = ownedListeners.Select(listener => listener.Port).Distinct().ToArray();
        if (ownedPorts.Length == 0)
            return new(true, null, null);
        if (ownedPorts.Length != 1)
            return new(true, null, "Managed llama-server opened more than one candidate loopback endpoint.");

        int selectedPort = ownedPorts[0];
        if (FindEndpointListeners(snapshot, selectedPort).Any(listener => !IsManagedListener(listener, process)))
            return new(true, null, "Another process shares the managed llama-server endpoint.");
        return new(true, BuildEndpoint(selectedPort), null);
    }

    private static IReadOnlyList<WindowsTcpListenerInfo> FindEndpointListeners(
        WindowsTcpListenerSnapshotResult snapshot,
        int port) => snapshot.Listeners
            .Where(listener => listener.Port == port && IsIpv4EndpointListener(listener))
            .ToArray();

    private static bool IsIpv4EndpointListener(WindowsTcpListenerInfo listener) =>
        IsIpv4LoopbackListener(listener) || listener.Address.Equals(IPAddress.Any);

    private static bool IsIpv4LoopbackListener(WindowsTcpListenerInfo listener) =>
        listener.Address.Equals(IPAddress.Loopback);

    private static Uri BuildEndpoint(int port) =>
        new UriBuilder(Uri.UriSchemeHttp, "127.0.0.1", port, "/v1").Uri;

    private LocalAiRuntimeSnapshot PublishHealthy(LlamaServerRouterProbeResult probe) =>
        Publish(
            LocalAiRuntimeState.Healthy,
            LocalAiOwnership.CompanionManaged,
            probe.Detail,
            _managedProcess?.ProcessId,
            _managedProcess?.StartedAtUtc,
            probe.ModelState);

    private static bool IsManagedListener(
        WindowsTcpListenerInfo listener,
        ILocalAiManagedProcess process) =>
        listener.ProcessId == process.ProcessId &&
            listener.ProcessStartTimeUtc is { } started &&
            Math.Abs((started - process.StartedAtUtc.UtcDateTime).TotalSeconds) < 1;

    private LocalAiRuntimeSnapshot Publish(
        LocalAiRuntimeState state,
        LocalAiOwnership ownership,
        string? detail,
        int? processId = null,
        DateTimeOffset? processStartedAtUtc = null,
        LocalAiModelAvailabilityState modelState = LocalAiModelAvailabilityState.Unknown,
        LocalAiRuntimeDetailCode detailCode = LocalAiRuntimeDetailCode.None)
    {
        DateTimeOffset now = _platform.UtcNow;
        if (state == LocalAiRuntimeState.NotInstalled)
            modelState = LocalAiModelAvailabilityState.NotInstalled;
        LocalAiModelEvidence evidence = BuildModelEvidence(modelState, now);
        var value = new LocalAiRuntimeSnapshot(
            state,
            ownership,
            _install?.Endpoint ?? _options.InitialEndpoint,
            _install?.Manifest.EngineVersion,
            _install?.Manifest.ModelCatalogId,
            evidence,
            processId,
            processStartedAtUtc,
            detail,
            now,
            _install?.Manifest.ContextLength,
            _install?.Manifest.KeyCachePrecision,
            _install?.Manifest.ValueCachePrecision,
            _install?.Manifest.DraftKeyCachePrecision,
            _install?.Manifest.DraftValueCachePrecision)
        {
            GatewayRouteRequiresResolution = _gatewayRouteRequiresResolution,
            DetailCode = detailCode,
        };
        lock (_snapshotGate)
            _snapshot = value;

        EventHandler<LocalAiRuntimeSnapshotChangedEventArgs>? handler = StateChanged;
        if (handler is not null)
        {
            foreach (EventHandler<LocalAiRuntimeSnapshotChangedEventArgs> subscriber in handler.GetInvocationList())
            {
                try { subscriber(this, new(value)); }
                catch (Exception ex) { _logger.Warn($"A local AI state observer failed: {Sanitize(ex.Message)}"); }
            }
        }
        return value;
    }

    private LocalAiModelEvidence BuildModelEvidence(
        LocalAiModelAvailabilityState state,
        DateTimeOffset now) => state switch
        {
            LocalAiModelAvailabilityState.NotInstalled => LocalAiModelEvidence.NotInstalled(now),
            LocalAiModelAvailabilityState.Verified when _install is not null => new(
                state,
                now,
                _install.Manifest.ModelAsset.Sha256,
                _install.Manifest.ModelAsset.SizeBytes),
            LocalAiModelAvailabilityState.Loaded when _install is not null => new(
                state,
                now,
                _install.Manifest.ModelAsset.Sha256,
                _install.Manifest.ModelAsset.SizeBytes,
                _install.Manifest.ModelAlias),
            _ => LocalAiModelEvidence.Unknown(now),
        };

    /// <summary>Stops owned resources and releases process, file, and synchronization handles.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            return;

        _lifetime.Cancel();

        Task[] exitTasks;
        lock (_exitTasksGate)
        {
            _acceptExitTasks = false;
            exitTasks = [.. _exitTasks];
        }

        try
        {
            await _operationGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed)
                    return;
                _stopping = true;
                ++_generation;
                if (_install is not null)
                {
                    try
                    {
                        LocalAiEndpointLifecycleResult quiesced = await _options.EndpointLifecycle
                            .QuiesceAsync(_install, LocalAiQuiesceReason.Teardown, CancellationToken.None)
                            .ConfigureAwait(false);
                        if (!quiesced.Success)
                            _logger.Warn(quiesced.Detail ?? "The Local AI gateway provider could not be disabled during shutdown.");
                    }
                    catch (Exception ex)
                    {
                        _logger.Warn($"The Local AI gateway provider could not be disabled during shutdown: {Sanitize(ex.Message)}");
                    }
                }
                await DisposeManagedProcessAsync(
                        CancellationToken.None,
                        preserveForRetry: false)
                    .ConfigureAwait(false);
                _disposed = true;
                _client.Dispose();
            }
            finally
            {
                _stopping = false;
                _operationGate.Release();
            }
        }
        finally
        {
            await Task.WhenAll(exitTasks).ConfigureAwait(false);
            _operationGate.Dispose();
            _lifetime.Dispose();
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private void DisposeVerifiedModelHandle()
    {
        _verifiedModel?.Dispose();
        _verifiedModel = null;
        foreach (LocalAiVerifiedModelLease lease in _verifiedAdditionalAssets)
            lease.Dispose();
        _verifiedAdditionalAssets.Clear();
        _runtimeModelPath = null;
    }

    /// <summary>
    /// The handle-resolved path of the draft checkpoint this process verified and still
    /// holds open, or null when the recipe has no additional assets. Additional assets are
    /// verified in catalog order and the draft checkpoint is always first, matching
    /// <see cref="LocalModelCatalog.AdditionalArtifacts"/>.
    /// </summary>
    private string? GetRuntimeDraftModelPath() =>
        _verifiedAdditionalAssets.Count == 0 ? null : _verifiedAdditionalAssets[0].ResolvedPath;

    private string GetRuntimeModelPath(LocalAiResolvedInstall install)
    {
        if (_runtimeModelPath is not null)
            return _runtimeModelPath;
        if (install.Manifest.UsesHubCache)
            throw new InvalidOperationException("The verified shared-cache model identity is unavailable.");
        return install.ModelPath;
    }

    private static LlamaServerRuntimeOptions ValidateOptions(LlamaServerRuntimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Paths);
        ArgumentNullException.ThrowIfNull(options.ResolveChildProcessPath);
        ArgumentNullException.ThrowIfNull(options.EndpointLifecycle);
        if (!options.InitialEndpoint.IsAbsoluteUri ||
            options.InitialEndpoint.Scheme != Uri.UriSchemeHttp ||
            !string.Equals(options.InitialEndpoint.Host, "127.0.0.1", StringComparison.Ordinal) ||
            options.InitialEndpoint.Port is <= 0 or > 65535 ||
            options.InitialEndpoint.Port == 80 ||
            !string.Equals(options.InitialEndpoint.AbsolutePath, "/v1", StringComparison.Ordinal) ||
            !string.IsNullOrEmpty(options.InitialEndpoint.Query) ||
            !string.IsNullOrEmpty(options.InitialEndpoint.Fragment) ||
            !string.IsNullOrEmpty(options.InitialEndpoint.UserInfo))
        {
            throw new ArgumentException("The initial local AI endpoint must use an explicit IPv4 loopback port.", nameof(options));
        }
        if (options.StartupTimeout <= TimeSpan.Zero ||
            options.HealthPollInterval <= TimeSpan.Zero ||
            options.ShutdownTimeout <= TimeSpan.Zero ||
            options.RestartDelay < TimeSpan.Zero)
        {
            throw new ArgumentException("Runtime timeouts must be positive.", nameof(options));
        }
        if (options.MaxRestartAttempts < 0 ||
            options.MaxLogBytes <= 0 ||
            options.LogBackupCount < 0 ||
            options.MaxLogLineCharacters <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Runtime limits are invalid.");
        }
        return options;
    }

    private static string Sanitize(string value) => TokenSanitizer.SanitizeLogMessage(value);

    private sealed record EndpointOwnershipObservation(
        bool IsComplete,
        Uri? Endpoint,
        string? ConflictDetail);
}
