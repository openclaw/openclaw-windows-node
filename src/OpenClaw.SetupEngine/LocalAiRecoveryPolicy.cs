using OpenClaw.Connection;
using OpenClaw.Connection.LocalAi;

namespace OpenClaw.SetupEngine;

public static class LocalAiRecoveryPolicy
{
    public static bool CanRecoverExistingGateway(
        ExistingConfigDetector.ExistingConfig existing,
        string expectedGatewayId,
        string targetDistroName,
        string expectedGatewayUrl) =>
        OwnsExistingGateway(existing, expectedGatewayId, targetDistroName) &&
        GatewayRecordEditing.AreEquivalentLoopbackEndpoints(
            existing.LocalGatewayUrl,
            expectedGatewayUrl);

    /// <summary>
    /// True when the detected registered distro is app-owned and its saved local gateway is
    /// <paramref name="expectedGatewayId"/>. Nothing may run inside the distro before this holds.
    /// </summary>
    public static bool OwnsExistingGateway(
        ExistingConfigDetector.ExistingConfig existing,
        string expectedGatewayId,
        string targetDistroName) =>
        existing.HasLocalGateway &&
        string.Equals(
            existing.LocalGatewayId,
            expectedGatewayId,
            StringComparison.Ordinal) &&
        existing.HasDistro &&
        existing.DistroIsAppOwned &&
        string.Equals(
            existing.DistroName,
            targetDistroName,
            StringComparison.OrdinalIgnoreCase);
}

internal sealed record LocalAiRecoveryConfigurationBaseline(
    bool LocalAiEnabled,
    string? LocalAiSelectedModelId,
    int LocalAiPort,
    bool RollbackOnFailure,
    bool SkipWizard,
    string DistroName,
    int GatewayPort,
    string? GatewayUrl,
    string? SelectedProfileId,
    string? InstalledReceiptModelId,
    bool NetworkingConsent)
{
    public static LocalAiRecoveryConfigurationBaseline Capture(SetupConfig config) =>
        new(
            config.LocalAi.Enabled,
            config.LocalAi.SelectedModelId,
            config.LocalAi.Port,
            config.RollbackOnFailure,
            config.SkipWizard,
            config.DistroName,
            config.GatewayPort,
            config.GatewayUrl,
            config.LocalAi.SelectedProfileId,
            config.LocalAi.InstalledReceiptModelId,
            config.LocalAi.WslMirroredNetworkingConsent);

    public void Restore(SetupConfig config)
    {
        config.LocalAi.Enabled = LocalAiEnabled;
        config.LocalAi.SelectedModelId = LocalAiSelectedModelId;
        config.LocalAi.Port = LocalAiPort;
        config.RollbackOnFailure = RollbackOnFailure;
        config.SkipWizard = SkipWizard;
        config.DistroName = DistroName;
        config.GatewayPort = GatewayPort;
        config.GatewayUrl = GatewayUrl;
        config.LocalAi.SelectedProfileId = SelectedProfileId;
        config.LocalAi.InstalledReceiptModelId = InstalledReceiptModelId;
        config.LocalAi.WslMirroredNetworkingConsent = NetworkingConsent;
    }
}

public sealed class ValidateLocalAiRecoveryGatewayStep : SetupStep
{
    private readonly Func<string, string, string?, string?, ExistingConfigDetector.ExistingConfig> _detect;
    private readonly Func<string, GatewayRegistrySnapshot> _loadRegistry;
    private readonly Func<string, CancellationToken, Task<int?>>? _readManagedListenerPort;
    private readonly bool _finalCheck;

    public ValidateLocalAiRecoveryGatewayStep(bool finalCheck = false)
        : this(ExistingConfigDetector.Detect, finalCheck: finalCheck)
    {
    }

    internal ValidateLocalAiRecoveryGatewayStep(
        Func<string, string, string?, string?, ExistingConfigDetector.ExistingConfig> detect,
        Func<string, GatewayRegistrySnapshot>? loadRegistry = null,
        bool finalCheck = false,
        Func<string, CancellationToken, Task<int?>>? readManagedListenerPort = null)
    {
        _detect = detect ?? throw new ArgumentNullException(nameof(detect));
        _loadRegistry = loadRegistry ?? LoadRegistry;
        _readManagedListenerPort = readManagedListenerPort;
        _finalCheck = finalCheck;
    }

    public override string Id => _finalCheck
        ? "revalidate-local-ai-recovery-gateway"
        : "validate-local-ai-recovery-gateway";
    public override string DisplayName => _finalCheck
        ? "Recheck gateway before Local AI recovery changes"
        : "Verify existing gateway for Local AI recovery";
    public override bool CanRetry => false;

    public override async Task<StepResult> ExecuteAsync(SetupContext ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var expectedGatewayId = ctx.Config.LocalAiRecoveryGatewayId;
        if (string.IsNullOrWhiteSpace(expectedGatewayId))
        {
            return StepResult.Terminal(
                "Local AI recovery is missing its managed gateway identity. Close recovery and retry.");
        }

        var registry = _loadRegistry(ctx.DataDir);
        var owners = registry.Records
            .Where(record =>
                GatewayRecordEditing.IsSetupManagedLocalRecord(record) &&
                !string.IsNullOrWhiteSpace(record.Id) &&
                !string.IsNullOrWhiteSpace(
                    GatewayRecordEditing.ResolveManagedDistroName(record)))
            .ToArray();
        if ((ctx.ExpectedGatewayRegistry is { } expected && !GatewayRegistry.HasSameSetupAuthority(expected, registry)) ||
            owners.Length != 1 ||
            !string.Equals(owners[0].Id, expectedGatewayId, StringComparison.Ordinal) ||
            !string.Equals(
                GatewayRecordEditing.ResolveManagedDistroName(owners[0])?.Trim(),
                ctx.Config.DistroName.Trim(),
                StringComparison.OrdinalIgnoreCase))
        {
            return StepResult.Terminal(
                "The managed gateway owner changed before Local AI recovery. Close recovery and review Connection settings.");
        }

        if (!string.Equals(registry.ActiveId, expectedGatewayId, StringComparison.Ordinal))
        {
            return StepResult.Terminal(
                "The selected gateway is not the managed WSL gateway. Close recovery and review Connection settings.");
        }

        if (!GatewayRecordEditing.AreEquivalentLoopbackEndpoints(
                GatewayRecordEditing.RecoveryAdministrationUrl(owners[0], ctx.Config.GatewayPort),
                ctx.Config.EffectiveGatewayUrl))
        {
            return StepResult.Terminal(
                "The managed gateway owner changed before Local AI recovery. Close recovery and review Connection settings.");
        }

        ExistingConfigDetector.ExistingConfig existing;
        try
        {
            existing = _detect(
                ctx.DataDir,
                ctx.Config.DistroName,
                ctx.LocalDataDir,
                expectedGatewayId);
        }
        catch (Exception ex)
        {
            ctx.Logger.Warn($"Local AI recovery gateway inspection failed: {ex.Message}");
            return StepResult.Terminal(
                "OpenClaw could not safely verify the existing managed gateway. Close recovery and run full setup.");
        }

        // The detector reports the saved chat URL. For Tailscale Serve that is
        // wss://*.ts.net, while recovery administers the proven loopback listener.
        // The listener is read only inside a distro proven app-owned for this gateway.
        // This compare uses that listener and does not write the registry.
        if (GatewayRecordEditing.IsManagedTailscaleServeRecord(owners[0]))
        {
            if (!LocalAiRecoveryPolicy.OwnsExistingGateway(existing, expectedGatewayId, ctx.Config.DistroName))
            {
                return StepResult.Terminal(
                    "The existing app-managed gateway is unavailable. Close recovery and run full setup.");
            }

            var proven = await ReadProvenListenerPortAsync(
                GatewayRecordEditing.ResolveManagedDistroName(owners[0])!.Trim(), ctx, ct);
            if (proven is not int port || port != ctx.Config.GatewayPort)
            {
                return StepResult.Terminal(
                    "OpenClaw could not verify the managed gateway listener port. Close recovery and review Connection settings.");
            }

            existing = existing with
            {
                LocalGatewayUrl = GatewayRecordEditing.RecoveryAdministrationUrl(
                    owners[0], ctx.Config.GatewayPort),
            };
        }

        // Inspection can outlive a selection or ownership change. Read both from one fresh snapshot.
        ct.ThrowIfCancellationRequested();
        if (!GatewayRegistry.HasSameSetupAuthority(registry, _loadRegistry(ctx.DataDir)))
            return StepResult.Terminal(
                "The managed gateway owner or selection changed during inspection. Close recovery and review Connection settings.");

        return LocalAiRecoveryPolicy.CanRecoverExistingGateway(
                existing,
                expectedGatewayId,
                ctx.Config.DistroName,
                ctx.Config.EffectiveGatewayUrl)
            ? StepResult.Ok("Existing app-managed gateway verified for Local AI recovery.")
            : StepResult.Terminal(
                "The existing app-managed gateway is unavailable. Close recovery and run full setup.");
    }

    private async Task<int?> ReadProvenListenerPortAsync(string distroName, SetupContext ctx, CancellationToken ct)
    {
        try
        {
            return _readManagedListenerPort is null
                ? await ManagedGatewayListenerPort.TryReadAsync(
                    ctx.Commands, distroName, ctx.Config.Wsl.User, requireDefaultUser: false, ct)
                : await _readManagedListenerPort(distroName, ct).WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ctx.Logger.Warn($"Local AI recovery could not read the managed gateway port: {ex.Message}");
            return null;
        }
    }

    private static GatewayRegistrySnapshot LoadRegistry(string dataDir)
    {
        var registry = new GatewayRegistry(dataDir);
        registry.Load();
        return registry.GetSnapshot();
    }
}

public sealed class PreserveLocalAiRecoveryGatewayStep : SetupStep
{
    private readonly Func<SetupContext, CancellationToken, Task<StepResult>> _restart;
    private readonly Func<LocalAiResolvedInstall, CancellationToken, Task<bool>> _probeOriginalEndpoint;

    public PreserveLocalAiRecoveryGatewayStep()
        : this(StartGatewayStep.RestartAndWaitForHealthAsync, ProbeOriginalEndpointAsync)
    {
    }

    internal PreserveLocalAiRecoveryGatewayStep(
        Func<SetupContext, CancellationToken, Task<StepResult>> restart,
        Func<LocalAiResolvedInstall, CancellationToken, Task<bool>>? probeOriginalEndpoint = null)
    {
        _restart = restart ?? throw new ArgumentNullException(nameof(restart));
        _probeOriginalEndpoint = probeOriginalEndpoint ?? ProbeOriginalEndpointAsync;
    }

    public override string Id => "preserve-local-ai-recovery-gateway";
    public override string DisplayName => "Preserve gateway during Local AI recovery";
    public override bool CanRetry => false;
    // A cold WSL restart can consume two CLI attempts plus the full health window.
    public override TimeSpan GetRollbackTimeout(SetupContext ctx) =>
        TimeSpan.FromSeconds(Math.Max(
            Math.Max(1, ctx.Config.RollbackTimeoutSeconds),
            Math.Max(1, ctx.Config.Gateway.HealthTimeoutSeconds) + 75));

    public override Task<StepResult> ExecuteAsync(SetupContext ctx, CancellationToken ct) =>
        Task.FromResult(StepResult.Ok("Gateway recovery guard armed."));

    public override async Task RollbackAsync(SetupContext ctx, CancellationToken ct)
    {
        Exception? receiptError = null;
        if (ctx.LocalAiRecoveryOriginalInstall is { } originalInstall)
        {
            if (!ctx.LocalAiRecoveryReceiptRollbackAllowed)
            {
                ctx.Logger.Warn(
                    "The previous Local AI endpoint receipt was not restored because gateway provider rollback did not complete.");
            }
            else if (!await _probeOriginalEndpoint(originalInstall, ct).ConfigureAwait(false))
            {
                ctx.Logger.Warn(
                    "The previous Local AI endpoint could not be verified as healthy; preserving the replacement " +
                    "receipt instead of restoring a receipt for an endpoint that is not confirmed reachable.");
            }
            else
            {
                try
                {
                    var store = new LocalAiManifestStore(new LocalAiPaths(ctx.LocalDataDir));
                    await store.SaveAsync(originalInstall.Manifest, ct).ConfigureAwait(false);
                    ctx.LocalAiResolvedInstall = store.ResolveAndValidate(originalInstall.Manifest);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    receiptError = ex;
                    ctx.Logger.Warn(
                        $"Restoring the previous Local AI endpoint receipt failed ({ex.GetType().Name}).");
                }
            }
            ctx.LocalAiRecoveryProviderTransition = false;
            ctx.LocalAiRecoveryReceiptRollbackAllowed = false;
            ctx.LocalAiGatewayPriorState = null;
        }

        if (ctx.LocalAiRecoveryStoppedWsl)
        {
            StepResult restart = await _restart(ctx, ct);
            if (!restart.IsSuccess)
                throw new InvalidOperationException(restart.Message);

            ctx.LocalAiRecoveryStoppedWsl = false;
        }

        if (receiptError is not null)
        {
            throw new InvalidOperationException(
                "The previous Local AI endpoint receipt could not be restored.",
                receiptError);
        }
    }

    /// <summary>
    /// Confirms the original (pre-recovery) llama-server endpoint is actually alive before the
    /// Gateway is pointed back at it. A stale manifest receipt alone cannot tell us whether the
    /// original process is still running.
    /// </summary>
    private static async Task<bool> ProbeOriginalEndpointAsync(
        LocalAiResolvedInstall original,
        CancellationToken ct)
    {
        using var client = new LlamaServerClient();
        return await ProbeOriginalEndpointAsync(
            original, ct, client, LocalAiChildProcessPathResolver.Resolve).ConfigureAwait(false);
    }

    internal static async Task<bool> ProbeOriginalEndpointAsync(
        LocalAiResolvedInstall original,
        CancellationToken ct,
        ILlamaServerClient client,
        Func<string, string> resolveFilePath)
    {
        ct.ThrowIfCancellationRequested();
        if (original.Endpoint is null)
            return true;

        string modelPath;
        try
        {
            modelPath = resolveFilePath(original.ModelPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Rollback logs the failed verification and preserves the replacement receipt.
            // Never compare the router's physical model path with an unresolved MSIX alias.
            return false;
        }

        LlamaServerRouterProbeResult probe = await client.ProbeManagedModelAsync(
            original.Endpoint,
            original.Manifest.ModelAlias,
            modelPath,
            ct).ConfigureAwait(false);
        return probe.IsHealthy;
    }
}
