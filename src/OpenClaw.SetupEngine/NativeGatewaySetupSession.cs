using System.Text.Json;
using System.Text.Json.Nodes;
using OpenClaw.Connection;
using OpenClaw.Connection.NativeGateway;
using OpenClaw.Shared;

namespace OpenClaw.SetupEngine;

/// <summary>
/// Owns a staged native profile and runtime while the shared WinUI wizard owns RPC
/// and rendering. Successful wizard completion or a validated optional-setup handoff
/// permits final config/health verification before publication.
/// </summary>
public sealed class NativeGatewaySetupSession(
    GatewayRegistry registry,
    NativeGatewaySetupDraft draft,
    GatewayRecord record,
    NativeGatewayPackage package,
    IReadOnlyDictionary<string, string> environment,
    INativeGatewaySetupHost host,
    INativeGatewayRuntime runtime,
    TimeProvider? timeProvider = null) : IAsyncDisposable
{
    private static readonly TimeSpan HealthPollInterval = TimeSpan.FromSeconds(2);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private int _operatorTokenRecoveryUsed;
    private bool _wizardCompleted;
    private bool _optionalSetupDeferred;
    private bool _disposed;
    private bool _published;
    private bool _finalizationAdmitted;
    private string? _identityBinding;
    private IDisposable? _terminal;
    // A logger can span replacement sessions after Retry.
    private static long s_connectionAttempt;
    private long? _admissionStartedAt;
    internal TimeProvider AdmissionTimeProvider { get; } = timeProvider ?? TimeProvider.System;

    internal TimeSpan BeginAdmission()
    {
        _admissionStartedAt ??= AdmissionTimeProvider.GetTimestamp();
        return GetAdmissionRemaining()!.Value;
    }

    internal TimeSpan? GetAdmissionRemaining()
    {
        if (_admissionStartedAt is not { } startedAt)
            return null;

        var remaining = IsolatedGatewayRuntime.AdmissionTimeout -
            AdmissionTimeProvider.GetElapsedTime(startedAt);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    internal void EndAdmission() => _admissionStartedAt = null;

    internal long NextConnectionAttempt() => Interlocked.Increment(ref s_connectionAttempt);

    internal void ReportHandshakeObservation(long connectionAttempt, GatewayHandshakeObservation observation)
    {
        if (!_disposed && !_lifetime.IsCancellationRequested)
            host.ReportHandshakeObservation(connectionAttempt, observation);
    }

    public GatewayRecord Record { get; private set; } = record;
    public bool IsIsolated => draft.Contract == NativeGatewayContract.IsolatedSessionV1;
    public bool IsPublished => _published;
    public string IdentityDirectory => registry.GetIdentityDirectory(draft.GatewayId);
    public string ConsoleLogPath => Path.Combine(
        NativeGatewayPaths.GetStateDirectory(registry, draft.GatewayId), "wizard-console.log");
    public CancellationToken LifetimeToken => _lifetime.Token;
    public static string GetPairingGuidance(string? requestId)
    {
        var instruction = ApprovalRequestHelper.IsSafeRequestId(requestId)
            ? $"Run openclaw devices approve {requestId}."
            : "Run openclaw devices list, then approve the request for this Companion.";
        return $"This Companion needs pairing approval. Open the Gateway terminal below, which uses this setup profile. {instruction} Then choose Retry.";
    }

    private string ConfigPath => NativeGatewayPaths.GetConfigPath(registry, draft.GatewayId);
    private string ReloadBackupPath => ConfigPath + ".setup-reload.json";

    public void OpenRecoveryTerminal()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _terminal?.Dispose();
        _terminal = host.OpenRecoveryTerminal(package, environment);
    }

    public Task PrepareWizardAsync(CancellationToken cancellationToken) => PrepareConnectionAsync(cancellationToken);

    public async Task PrepareConnectionAsync(CancellationToken cancellationToken)
    {
        // A failed final health check restored reload already. Suspend again before
        // starting a new wizard, not when retrying finalization itself.
        if (!_published && !IsIsolated && !File.Exists(ReloadBackupPath))
            await RestartAsync(cancellationToken);
        await AuthorizeAsync(cancellationToken);
    }

    internal async Task PrepareConnectionForAdmissionAsync(CancellationToken cancellationToken)
    {
        if (_published || IsIsolated || File.Exists(ReloadBackupPath))
            return;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _gate.WaitAsync(linked.Token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await PrepareRestartCoreAsync(linked.Token);
        }
        finally { _gate.Release(); }
    }

    internal async Task PrepareAsync(CancellationToken cancellationToken)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _gate.WaitAsync(operation.Token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!IsIsolated)
                SuspendReload();
            await ValidateConfigurationAsync(operation.Token);
            await AuthorizeWithinAdmissionBudgetAsync(operation.Token);
        }
        finally { _gate.Release(); }
    }

    private async Task ValidateConfigurationAsync(CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(
            NativeGatewaySetupService.ConfigurationValidationTimeout, AdmissionTimeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            await host.ValidateConfigurationAsync(package, environment, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException error) when (
            deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested &&
            !_lifetime.IsCancellationRequested)
        {
            int seconds = (int)NativeGatewaySetupService.ConfigurationValidationTimeout.TotalSeconds;
            throw new TimeoutException(
                $"Native Gateway configuration validation exceeded its {seconds}-second budget.", error);
        }
    }

    private async Task AuthorizeWithinAdmissionBudgetAsync(CancellationToken cancellationToken)
    {
        var remaining = BeginAdmission();
        if (remaining == TimeSpan.Zero)
            throw CreateAdmissionTimeout();

        using var deadline = new CancellationTokenSource(remaining, AdmissionTimeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _lifetime.Token, deadline.Token);
        try
        {
            await AuthorizeCoreAsync(linked.Token);
        }
        catch (OperationCanceledException error) when (
            deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested &&
            !_lifetime.IsCancellationRequested)
        {
            throw CreateAdmissionTimeout(error);
        }
    }

    private static TimeoutException CreateAdmissionTimeout(Exception? innerException = null) =>
        new($"The native Gateway admission budget of " +
            $"{IsolatedGatewayRuntime.AdmissionTimeout.TotalSeconds:0} seconds expired after configuration validation.",
            innerException);

    public async Task AuthorizeAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _gate.WaitAsync(linked.Token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await AuthorizeCoreAsync(linked.Token);
        }
        finally { _gate.Release(); }
    }

    public async Task ApproveWizardPairingAsync(string? requestId, CancellationToken cancellationToken)
    {
        if (!ApprovalRequestHelper.IsSafeRequestId(requestId))
            throw new InvalidOperationException("The Gateway did not supply a safe pairing request for this Companion.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _gate.WaitAsync(linked.Token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await AuthorizeCoreAsync(linked.Token);
            await RequireIsolatedPairingConfigurationAsync(linked.Token);
            RequirePairingConfiguration();
            var identity = new DeviceIdentity(IdentityDirectory);
            identity.Initialize();
            var approvalEnvironment = IsIsolated
                ? new Dictionary<string, string>()
                : new Dictionary<string, string>(environment)
                {
                    // Legacy CLI bootstrap needs the dedicated profile and explicit target.
                    ["OPENCLAW_GATEWAY_URL"] = "",
                    ["OPENCLAW_GATEWAY_PORT"] = draft.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["OPENCLAW_GATEWAY_TOKEN"] = Record.SharedGatewayToken ??
                        throw new InvalidOperationException("The setup Gateway credential is unavailable for pairing."),
                };
            var normalizedId = requestId!.Trim();
            var listing = await host.ListDevicePairingRequestsAsync(
                package, approvalEnvironment, linked.Token);
            ApprovalRequestHelper.RequireMatchingDeviceRequest(
                listing, normalizedId, identity.DeviceId, identity.PublicKeyBase64Url);
            // Recheck after the CLI read and before issuing the exact approval.
            await AuthorizeCoreAsync(linked.Token);
            await RequireIsolatedPairingConfigurationAsync(linked.Token);
            RequirePairingConfiguration();
            var result = await host.ApproveDevicePairingAsync(
                package, normalizedId, approvalEnvironment, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            var approved = ApprovalRequestHelper.TryReadApprovedRequestId(result);
            if (!approved.Success || approved.RequestId != normalizedId)
                throw new InvalidOperationException("The Gateway did not confirm this Companion's pairing approval.");
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Retires an operator device token the verified Gateway has just rejected so the
    /// next attempt can fall back to the shared setup credential and re-pair. Allowed
    /// once per staged session. Gateway ownership and the setup credential are
    /// re-verified first, so a token is never discarded because an unverified listener
    /// refused it.
    /// </summary>
    /// <returns><c>true</c> if the rejected token was retired.</returns>
    internal async Task<bool> RecoverRejectedOperatorTokenAsync(
        string rejectedToken, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _operatorTokenRecoveryUsed, 1, 0) != 0)
            return false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _gate.WaitAsync(linked.Token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await AuthorizeCoreAsync(linked.Token);
            await RequireIsolatedPairingConfigurationAsync(linked.Token);
            RequirePairingConfiguration();
            return DeviceIdentity.TryClearDeviceTokenForRoleIfMatches(
                IdentityDirectory, "operator", rejectedToken);
        }
        finally { _gate.Release(); }
    }

    private void RequirePairingConfiguration()
    {
        if (IsIsolated)
            return;
        var configured = NativeGatewaySetupService.ReadConfiguredRecord(draft, File.ReadAllText(ConfigPath));
        if (configured.SharedGatewayToken != Record.SharedGatewayToken)
            throw new InvalidOperationException("The setup Gateway credential changed. Restart setup before pairing.");
    }

    private async Task RequireIsolatedPairingConfigurationAsync(CancellationToken cancellationToken)
    {
        if (!IsIsolated)
            return;
        IsolatedGatewayConfiguration configuration =
            await host.CheckIsolatedPairingConfigurationAsync(package, cancellationToken);
        if (configuration.Port != new Uri(Record.Url).Port ||
            !string.Equals(configuration.Token, Record.SharedGatewayToken, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The isolated Gateway port or token changed. Restart Companion setup before pairing.");
        }
    }

    private async Task AuthorizeCoreAsync(CancellationToken cancellationToken)
    {
        RequireCurrentProfile();
        await RequireIsolatedPairingConfigurationAsync(cancellationToken);
        // Never let loopback or an existing device token bypass package workload inspection.
        host.ReportProgress(NativeGatewaySetupStage.StartingGateway);
        await runtime.EnsureRunningAsync(Record, cancellationToken);
        host.ReportProgress(NativeGatewaySetupStage.VerifyingEndpoint);
        var provenance = await runtime.InspectAsync(Record, cancellationToken);
        if (NativeGatewayEndpointSecurity.IsInspectionUnavailable(provenance))
            throw new NativeGatewayListenerException(provenance);
        if (provenance.Kind != GatewayEndpointProvenanceKind.ExpectedManagedGateway)
            throw new InvalidOperationException(provenance.Detail is { Length: > 0 } detail
                ? $"Native gateway ownership could not be verified. No credential was sent. {detail}"
                : "Native gateway ownership could not be verified. No credential was sent.");
        cancellationToken.ThrowIfCancellationRequested();
    }

    internal void RequireCurrentProfile()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _lifetime.Token.ThrowIfCancellationRequested();
        if (!IsIsolated)
        {
            var configured = NativeGatewaySetupService.ReadConfiguredRecord(draft, File.ReadAllText(ConfigPath));
            if (GatewayDashboardBinding.Capture(configured) != GatewayDashboardBinding.Capture(Record) ||
                configured.SharedGatewayToken != Record.SharedGatewayToken)
                throw new SetupNativeOwnershipException();
        }
        else if (Record.Id != draft.GatewayId || Record.NativePackageFamilyName != draft.PackageFamilyName ||
            Record.NativeRuntimeContract != NativeGatewayPackageClient.IsolatedContract ||
            NativeGatewayPaths.ValidateRecord(Record).Port != draft.Port)
            throw new SetupNativeOwnershipException();
        if (_identityBinding is { } admitted)
            SetupCompletionAuthority.RequirePersistedIdentity(IdentityDirectory, admitted);
    }

    internal void AdmitIdentity(string? identityBinding)
    {
        if (string.IsNullOrWhiteSpace(identityBinding))
            throw new SetupNativeOwnershipException();
        var admitted = Interlocked.CompareExchange(ref _identityBinding, identityBinding, null);
        if (admitted is not null && admitted != identityBinding)
            throw new SetupNativeOwnershipException();
    }

    public void RequireCompletion(GatewayAiSetupCompletion proof)
    {
        RequireCurrentProfile();
        if (proof.GatewayId != Record.Id || proof.EndpointBinding != GatewayDashboardBinding.Capture(Record) ||
            proof.ModelTarget is not null || proof.VerifiedGeneration <= 0 ||
            !SetupCompletionAuthority.IsValid(proof.IdentityBinding, proof.SessionKey, proof.AgentId))
            throw new SetupNativeOwnershipException();
        SetupCompletionAuthority.RequirePersistedIdentity(IdentityDirectory, proof.IdentityBinding);
        if (_published)
        {
            registry.Load();
            var active = registry.GetActive();
            if (active?.Id != proof.GatewayId || GatewayDashboardBinding.Capture(active) != proof.EndpointBinding)
                throw new SetupNativeOwnershipException();
        }
    }

    public Task<SetupVerifiedNativeRoute> VerifyAsync(GatewayAiSetupCompletion expected, CancellationToken ct) =>
        VerifyAsync(expected, ct, null);

    public async Task<SetupVerifiedNativeRoute> VerifyAsync(GatewayAiSetupCompletion expected, CancellationToken ct,
        IProgress<SetupLoadingStep>? progress)
    {
        RequireCompletion(expected);
        await using var connection = await NativeGatewaySetupConnection.ConnectAsync(this, ct, progress);
        return await VerifyConnectionAsync(connection, expected, ct, progress);
    }

    private async Task<SetupVerifiedNativeRoute> VerifyConnectionAsync(
        NativeGatewaySetupConnection connection, GatewayAiSetupCompletion expected, CancellationToken ct,
        IProgress<SetupLoadingStep>? progress = null, SetupNotReadyRetry? notReadyRetry = null)
    {
        SetupNativeVerification.RequireRoute(expected, connection.Route);
        var client = new GatewayAiSetupClient(connection, expected.ModelRef, expected.Intent, expected.RequiresManagedLocalAi);
        progress?.Report(SetupLoadingStep.VerifyModel);
        var result = new SetupVerifiedNativeRoute(
            await SetupNativeCompletionVerifier.VerifyModelAsync(
                client, expected.ModelRef, ct, AdmissionTimeProvider, notReadyRetry),
            connection.Route.SessionKey ?? "");
        SetupNativeVerification.RequireSame(expected, result);
        return result;
    }

    public async Task RestartAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _gate.WaitAsync(linked.Token);
        try
        {
            await PrepareRestartCoreAsync(linked.Token);
            if (IsIsolated)
                await runtime.RestartAsync(Record, linked.Token);
            await AuthorizeCoreAsync(linked.Token);
        }
        finally { _gate.Release(); }
    }

    private async Task PrepareRestartCoreAsync(CancellationToken cancellationToken)
    {
        BeginWizard();
        _terminal?.Dispose();
        _terminal = null;
        if (!IsIsolated)
            await runtime.StopAsync(cancellationToken);
        // Upstream may have changed configuration before an error. Validate before restart.
        if (!IsIsolated)
        {
            Record = NativeGatewaySetupService.ReadConfiguredRecord(draft, File.ReadAllText(ConfigPath));
            SuspendReload();
        }
        await ValidateConfigurationAsync(cancellationToken);
    }

    public void MarkWizardCompleted() => _wizardCompleted = true;
    public void MarkOptionalSetupDeferred() => _optionalSetupDeferred = true;
    public void BeginWizard()
    {
        if (_published)
            throw new InvalidOperationException(
                "This Gateway setup has already been published. Retry completion instead of restarting onboarding.");
        _wizardCompleted = false;
        _optionalSetupDeferred = false;
    }

    public Task<GatewayRecord> CompleteAsync(
        CancellationToken cancellationToken, CapabilitiesConfig? capabilities = null) =>
        CompleteCoreAsync(cancellationToken, capabilities, null);

    public Task<GatewayRecord> CompleteVerifiedAsync(
        GatewayAiSetupCompletion proof, CapabilitiesConfig capabilities, CancellationToken cancellationToken,
        Func<IGatewayAiSetupTransport, CancellationToken, Task>? afterVerification = null,
        IProgress<SetupLoadingStep>? progress = null)
    {
        RequireCompletion(proof);
        return CompleteCoreAsync(cancellationToken, capabilities, proof, afterVerification, progress);
    }

    private async Task<(NativeGatewaySetupConnection Connection, long Generation)> ConnectHealthyForFinalizationAsync(
        GatewayAiSetupCompletion proof, CancellationToken ct, IProgress<SetupLoadingStep>? progress)
    {
        var remaining = BeginAdmission();
        var startedAt = AdmissionTimeProvider.GetTimestamp();
        using var deadline = new CancellationTokenSource(remaining, AdmissionTimeProvider);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        NativeGatewaySetupConnection? connection = null;
        try
        {
            if (remaining == TimeSpan.Zero)
                throw CreateAdmissionTimeout();
            progress?.Report(SetupLoadingStep.ConnectGateway);
            await AuthorizeCoreAsync(bounded.Token);
            connection = await NativeGatewaySetupConnection.ConnectForFinalizationAsync(
                this, AuthorizeCoreAsync, bounded.Token, progress);
            SetupNativeVerification.RequireRoute(proof, connection.Route);
            var generation = connection.Generation;
            progress?.Report(SetupLoadingStep.CheckHealth);
            while (true)
            {
                bounded.Token.ThrowIfCancellationRequested();
                RequireFinalizationGeneration(connection, generation);
                var healthBudget = remaining - AdmissionTimeProvider.GetElapsedTime(startedAt);
                if (healthBudget <= TimeSpan.Zero)
                    throw CreateAdmissionTimeout();
                var timeoutMs = (int)Math.Min(
                    NativeGatewayCliTimeout.ResolveTimeout().TotalMilliseconds, healthBudget.TotalMilliseconds);
                // Operator admission can precede startup readiness. Do not probe a model
                // until this generation's authenticated health confirms core readiness.
                var health = await connection.RequestAsync("health", new { }, Math.Max(1, timeoutMs), bounded.Token);
                bounded.Token.ThrowIfCancellationRequested();
                if (AdmissionTimeProvider.GetElapsedTime(startedAt) >= remaining)
                    throw CreateAdmissionTimeout();
                RequireFinalizationGeneration(connection, generation);
                if (health.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("The Gateway health response is not an object.");
                // Gateways before coreReady (for example 2026.11.1) keep the prior contract:
                // exact-model verification alone decides availability.
                if (!health.TryGetProperty("coreReady", out var coreReady))
                    return (connection, generation);
                if (coreReady.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException(
                        "The Gateway health response reports malformed coreReady startup readiness.");
                if (coreReady.GetBoolean())
                    return (connection, generation);
                await Task.Delay(HealthPollInterval, AdmissionTimeProvider, bounded.Token);
            }
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            if (connection is not null)
                await connection.DisposeAsync();
            if (error is NativeGatewaySetupConnection.NativeAdmissionCanceledException pending)
                throw new GatewayStartupUnavailableException(pending.Startup);
            throw CreateAdmissionTimeout(error);
        }
        catch
        {
            if (connection is not null)
                await connection.DisposeAsync();
            throw;
        }
        finally
        {
            // Explicit Local AI withdrawal has its own admission. Finalization replay
            // remains blocked independently of this operation's connection budget.
            EndAdmission();
        }
    }

    private static void RequireFinalizationGeneration(NativeGatewaySetupConnection connection, long generation)
    {
        if (!connection.IsConnected || connection.Generation != generation)
            throw new SetupNativeOwnershipException();
    }

    private async Task<GatewayRecord> CompleteCoreAsync(
        CancellationToken cancellationToken, CapabilitiesConfig? capabilities, GatewayAiSetupCompletion? proof,
        Func<IGatewayAiSetupTransport, CancellationToken, Task>? afterVerification = null,
        IProgress<SetupLoadingStep>? progress = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _gate.WaitAsync(linked.Token);
        var stopRuntime = false;
        try
        {
            if (proof is null && !_wizardCompleted && !_optionalSetupDeferred)
                throw new InvalidOperationException("Finish the Gateway wizard before completing native setup.");
            if (_published)
                return Record;
            if (_finalizationAdmitted)
                throw new InvalidOperationException(
                    "Native setup finalization was already admitted. Close setup before starting again; its mutations cannot be replayed.");
            _finalizationAdmitted = proof is not null;
            stopRuntime = true;

            // Focused setup has drained its operator. Keep isolated stop ownership
            // through RestartAsync; StopAsync would discard that lifecycle attribution.
            if (!IsIsolated || proof is null)
            {
                progress?.Report(SetupLoadingStep.StopGateway);
                await runtime.StopAsync(linked.Token);
            }
            linked.Token.ThrowIfCancellationRequested();
            if (IsIsolated)
            {
                if (capabilities is not null)
                {
                    progress?.Report(SetupLoadingStep.ApplyCapabilities);
                    await host.ApplyIsolatedCapabilitiesAsync(
                        package, capabilities.GetEnabledCommandIds().ToArray(), linked.Token);
                }
                progress?.Report(SetupLoadingStep.CheckConfiguration);
                IsolatedGatewayConfiguration configured =
                    await host.CheckIsolatedPairingConfigurationAsync(package, linked.Token);
                if (configured.Port != draft.Port || configured.Token != Record.SharedGatewayToken)
                    throw new InvalidOperationException(
                        "The isolated Gateway credential or port changed during setup. " +
                        "Restart setup before publishing this Companion connection.");
            }
            else
            {
                RestoreReload();
                if (capabilities is not null)
                {
                    progress?.Report(SetupLoadingStep.ApplyCapabilities);
                    ApplyCapabilities(capabilities);
                }
                Record = NativeGatewaySetupService.ReadConfiguredRecord(draft, File.ReadAllText(ConfigPath));
            }
            progress?.Report(SetupLoadingStep.CheckConfiguration);
            await ValidateConfigurationAsync(linked.Token);
            if (proof is not null)
            {
                RequireCompletion(proof);
                if (IsIsolated)
                {
                    progress?.Report(SetupLoadingStep.RestartGateway);
                    await runtime.RestartAsync(Record, linked.Token);
                }
                // The owner gate stays held while a fresh connection verifies the restarted runtime.
                var healthy = await ConnectHealthyForFinalizationAsync(proof, linked.Token, progress);
                await using var connection = healthy.Connection;
                RequireFinalizationGeneration(connection, healthy.Generation);
                // The restarted Gateway answers "unavailable" until its configuration reload settles.
                // Ask again briefly, only on the generation that passed health.
                await VerifyConnectionAsync(connection, proof, linked.Token, progress,
                    SetupNotReadyRetry.For(() => RequireFinalizationGeneration(connection, healthy.Generation)));
                RequireFinalizationGeneration(connection, healthy.Generation);
                if (afterVerification is not null)
                {
                    progress?.Report(SetupLoadingStep.ReconcileLocalAi);
                    await afterVerification(connection, linked.Token);
                    RequireFinalizationGeneration(connection, healthy.Generation);
                }
                RequireCompletion(proof);
            }
            else
            {
                progress?.Report(SetupLoadingStep.ConnectGateway);
                await AuthorizeCoreAsync(linked.Token);
                progress?.Report(SetupLoadingStep.CheckHealth);
                await host.VerifyHealthAsync(package, environment, linked.Token);
            }
            // A verified isolated Gateway stays up through publication so the restarted
            // Companion adopts it instead of waiting through another cold start.
            bool handOff = IsIsolated && proof is not null;
            if (!handOff)
            {
                progress?.Report(SetupLoadingStep.StopGateway);
                await runtime.StopAsync(linked.Token);
            }
            linked.Token.ThrowIfCancellationRequested();
            progress?.Report(SetupLoadingStep.PublishGateway);
            registry.Load();
            var beforePublication = registry.GetSnapshot();
            if (registry.GetById(Record.Id) is not null)
                throw new SetupNativeOwnershipException();
            registry.AddOrUpdate(Record);
            registry.SetActive(Record.Id);
            registry.Save(beforePublication);
            _published = true;
            if (handOff)
            {
                await runtime.ReleaseAsync(CancellationToken.None);
                stopRuntime = false;
            }
            // Keep the credential-free draft descriptor. CreateDraftAsync recognizes
            // the published ID and replaces it instead of taking over an active gateway.
            return Record;
        }
        catch (Exception error) when (IsIsolated && proof is not null &&
            (error is TimeoutException or OperationCanceledException ||
             error is NativeGatewayListenerException listener &&
                NativeGatewayEndpointSecurity.IsInspectionUnavailable(listener.Provenance)))
        {
            // A missed readiness observation is not rollback authority. Retain the runtime
            // until explicit session disposal; a second finalization cannot replay mutations.
            stopRuntime = false;
            throw;
        }
        finally
        {
            try
            {
                if (stopRuntime)
                {
                    progress?.Report(SetupLoadingStep.StopGateway);
                    await runtime.StopAsync(CancellationToken.None);
                }
            }
            finally { _gate.Release(); }
        }
    }

    private void ApplyCapabilities(CapabilitiesConfig capabilities)
    {
        var config = ReadConfigurationObject();
        // The native package uses the modern node-command policy schema.
        var keys = ConfigureGatewayStep.NodeCommandsAllowKey.Split('.');
        var section = config;
        foreach (var key in keys[..^1])
        {
            if (!section.TryGetPropertyValue(key, out var child))
                section[key] = child = new JsonObject();
            section = child as JsonObject
                ?? throw new InvalidDataException(
                    $"Native Gateway configuration section '{key}' must be a JSON object.");
        }
        section[keys[^1]] = new JsonArray(
            capabilities.GetEnabledCommandIds().Select(command => (JsonNode?)JsonValue.Create(command)).ToArray());
        AtomicFile.WriteAllText(ConfigPath, config.ToJsonString());
    }

    private JsonObject ReadConfigurationObject()
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(ConfigPath)) as JsonObject
                ?? throw new InvalidDataException("Native Gateway configuration must be a JSON object.");
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new InvalidDataException("Native Gateway configuration contains invalid JSON.", ex);
        }
    }

    private void SuspendReload()
    {
        var config = ReadConfigurationObject();
        var gateway = config["gateway"] as JsonObject
            ?? throw new InvalidDataException("Native Gateway configuration section 'gateway' must be a JSON object.");
        var reload = gateway["reload"] as JsonObject;
        // A durable, credential-free backup also survives a Companion crash.
        if (!File.Exists(ReloadBackupPath))
            AtomicFile.WriteAllText(ReloadBackupPath, new JsonObject
            {
                ["present"] = reload?.ContainsKey("mode") == true,
                ["mode"] = reload?["mode"]?.DeepClone(),
            }.ToJsonString());
        if (reload is null)
            gateway["reload"] = reload = new JsonObject();
        reload["mode"] = "off";
        var logging = config["logging"] as JsonObject;
        if (logging is null)
            config["logging"] = logging = new JsonObject();
        logging["file"] = Path.Combine(environment["OPENCLAW_STATE_DIR"], "wizard-console.log");
        AtomicFile.WriteAllText(ConfigPath, config.ToJsonString());
    }

    private void RestoreReload()
    {
        if (!File.Exists(ReloadBackupPath))
            return;
        var backup = JsonNode.Parse(File.ReadAllText(ReloadBackupPath))!;
        var config = ReadConfigurationObject();
        var gateway = config["gateway"] as JsonObject
            ?? throw new InvalidDataException("Native Gateway configuration section 'gateway' must be a JSON object.");
        var reload = gateway["reload"] as JsonObject;
        if (reload is null)
            gateway["reload"] = reload = new JsonObject();
        if (backup["present"]!.GetValue<bool>())
            reload["mode"] = backup["mode"]?.DeepClone();
        else
            reload.Remove("mode");
        AtomicFile.WriteAllText(ConfigPath, config.ToJsonString());
        File.Delete(ReloadBackupPath);
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync();
        await _gate.WaitAsync();
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            _terminal?.Dispose();
            _terminal = null;
            await runtime.DisposeAsync();
            if (!IsIsolated)
                RestoreReload();
        }
        finally { _gate.Release(); }
    }
}
