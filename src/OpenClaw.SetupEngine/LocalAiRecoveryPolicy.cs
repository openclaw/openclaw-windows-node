using System.Globalization;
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

    internal static bool OwnsExistingGateway(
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
    private const int TailscaleServePort = 443;
    private static readonly TimeSpan GatewayPortReadTimeout = TimeSpan.FromSeconds(15);
    private readonly Func<string, string, string?, string?, ExistingConfigDetector.ExistingConfig> _detect;
    private readonly Func<string, IReadOnlyList<GatewayRecord>> _loadGatewayRecords;
    private readonly bool _finalCheck;

    public ValidateLocalAiRecoveryGatewayStep(bool finalCheck = false)
        : this(ExistingConfigDetector.Detect, LoadGatewayRecords, finalCheck)
    {
    }

    internal ValidateLocalAiRecoveryGatewayStep(
        Func<string, string, string?, string?, ExistingConfigDetector.ExistingConfig> detect,
        Func<string, IReadOnlyList<GatewayRecord>> loadGatewayRecords,
        bool finalCheck = false)
    {
        _detect = detect ?? throw new ArgumentNullException(nameof(detect));
        _loadGatewayRecords =
            loadGatewayRecords ?? throw new ArgumentNullException(nameof(loadGatewayRecords));
        _finalCheck = finalCheck;
    }

    public override string Id => _finalCheck
        ? "revalidate-local-ai-recovery-gateway"
        : "validate-local-ai-recovery-gateway";
    public override string DisplayName => _finalCheck
        ? "Recheck gateway before Local AI recovery changes"
        : "Verify existing gateway for Local AI recovery";
    public override bool CanRetry => false;

    public override Task<StepResult> ExecuteAsync(SetupContext ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var expectedGatewayId = ctx.Config.LocalAiRecoveryGatewayId;
        if (string.IsNullOrWhiteSpace(expectedGatewayId))
        {
            return Task.FromResult(StepResult.Terminal(
                "Local AI recovery is missing its managed gateway identity. Close recovery and retry."));
        }

        var owners = _loadGatewayRecords(ctx.DataDir)
            .Where(record =>
                GatewayRecordEditing.IsSetupManagedLocalRecord(record) &&
                !string.IsNullOrWhiteSpace(record.Id) &&
                !string.IsNullOrWhiteSpace(
                    GatewayRecordEditing.ResolveManagedDistroName(record)))
            .ToArray();
        var usesTailscaleServe = owners.Length == 1 && GatewayRecordEditing.IsManagedTailscaleServeRecord(owners[0]);
        if (owners.Length != 1 ||
            !string.Equals(owners[0].Id, expectedGatewayId, StringComparison.Ordinal) ||
            !string.Equals(
                GatewayRecordEditing.ResolveManagedDistroName(owners[0])?.Trim(),
                ctx.Config.DistroName.Trim(),
                StringComparison.OrdinalIgnoreCase) ||
            (!usesTailscaleServe && !GatewayRecordEditing.AreEquivalentLoopbackEndpoints(
                owners[0].Url,
                ctx.Config.EffectiveGatewayUrl)))
        {
            return Task.FromResult(StepResult.Terminal(
                "The managed gateway owner changed before Local AI recovery. Close recovery and review Connection settings."));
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
            return Task.FromResult(StepResult.Terminal(
                "OpenClaw could not safely verify the existing managed gateway. Close recovery and run full setup."));
        }

        if (usesTailscaleServe)
            return VerifyTailscaleServeGatewayAsync(ctx, owners[0], existing, ct);

        return Task.FromResult(
            LocalAiRecoveryPolicy.CanRecoverExistingGateway(
                existing,
                expectedGatewayId,
                ctx.Config.DistroName,
                ctx.Config.EffectiveGatewayUrl)
                ? StepResult.Ok("Existing app-managed gateway verified for Local AI recovery.")
                : StepResult.Terminal(
                    "The existing app-managed gateway is unavailable. Close recovery and run full setup."));
    }

    /// <summary>
    /// The saved Tailscale Serve address hides the listener port, so read it from the app-owned
    /// Gateway as the account that later steps configure and restart. The saved record is not changed.
    /// </summary>
    private async Task<StepResult> VerifyTailscaleServeGatewayAsync(
        SetupContext ctx,
        GatewayRecord owner,
        ExistingConfigDetector.ExistingConfig existing,
        CancellationToken ct)
    {
        if (!LocalAiRecoveryPolicy.OwnsExistingGateway(existing, owner.Id, ctx.Config.DistroName))
        {
            return StepResult.Terminal(
                "The existing app-managed gateway is unavailable. Close recovery and run full setup.");
        }

        var account = await ResolveInstalledGatewayAccountAsync(ctx, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (account is null)
        {
            return StepResult.Terminal(
                "OpenClaw could not verify the managed gateway listener port. Close recovery and review Connection settings.");
        }

        var servicePort = await ReadServiceListenPortAsync(ctx, account, ct).ConfigureAwait(false);
        var servePort = await ReadServeListenPortAsync(ctx, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        // The config file can name a port the running service and Serve are not using.
        // Those two have to agree before any provider write or restart.
        if (servicePort is not int port || servePort != port || port is < 1 or > 65535 or TailscaleServePort ||
            (_finalCheck && port != ctx.Config.GatewayPort))
        {
            return StepResult.Terminal(
                "OpenClaw could not verify the managed gateway listener port. Close recovery and review Connection settings.");
        }

        // Another gateway can be selected, or this one edited, while the distro responds.
        var registry = new GatewayRegistry(ctx.DataDir);
        registry.Load();
        if (registry.GetActive() is not { } active ||
            active with { LastConnected = null } != owner with { LastConnected = null })
        {
            return StepResult.Terminal(
                "The selected gateway changed before Local AI recovery. Close recovery and review Connection settings.");
        }

        ctx.Config.GatewayPort = port;
        ctx.Config.GatewayUrl = null;
        ctx.LocalAiRecoveryUser = account;
        return StepResult.Ok("Existing app-managed gateway verified for Local AI recovery.");
    }

    private async Task<string?> ResolveInstalledGatewayAccountAsync(SetupContext ctx, CancellationToken ct)
    {
        const string active = "systemctl --user is-active openclaw-gateway.service";
        var configured = ctx.Config.Wsl.User;
        if (await ServiceIsActiveAsync(ctx, active, configured, ct).ConfigureAwait(false))
            return configured;

        if (!await ServiceIsActiveAsync(ctx, active, user: null, ct).ConfigureAwait(false))
            return null;

        var who = await ctx.Commands.RunInWslAsync(
            ctx.Config.DistroName, "whoami", GatewayPortReadTimeout, ct: ct, inputViaStdin: true)
            .ConfigureAwait(false);
        var name = who.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault();
        return who.ExitCode == 0 && !who.TimedOut && WslConfig.IsValidLinuxUserName(name) ? name : null;
    }

    private static async Task<bool> ServiceIsActiveAsync(
        SetupContext ctx, string command, string? user, CancellationToken ct)
    {
        var read = await ctx.Commands.RunInWslAsync(
            ctx.Config.DistroName, command, GatewayPortReadTimeout, ct: ct, user: user, inputViaStdin: true)
            .ConfigureAwait(false);
        return !read.TimedOut && read.ExitCode == 0;
    }

    private async Task<int?> ReadServiceListenPortAsync(SetupContext ctx, string account, CancellationToken ct)
    {
        const string command = """
            # openclaw-gateway-listen-port
            pid=$(systemctl --user show openclaw-gateway.service -p MainPID --value 2>/dev/null) || exit 1
            case "$pid" in ''|0|*[!0-9]*) exit 1 ;; esac
            ss -ltnpH | grep -F "pid=${pid},"
            """;
        var read = await ctx.Commands.RunInWslAsync(
            ctx.Config.DistroName, command, GatewayPortReadTimeout, ct: ct, user: account, inputViaStdin: true)
            .ConfigureAwait(false);
        return read.TimedOut || read.ExitCode != 0 ? null : ParseSingleListenPort(read.Stdout);
    }

    private async Task<int?> ReadServeListenPortAsync(SetupContext ctx, CancellationToken ct)
    {
        var read = await ctx.Commands.RunInWslAsync(
            ctx.Config.DistroName,
            "/usr/bin/tailscale serve status --json",
            GatewayPortReadTimeout,
            ct: ct,
            user: "root",
            inputViaStdin: true).ConfigureAwait(false);
        if (read.TimedOut || read.ExitCode != 0)
            return null;
        return TailscaleSetupPolicy.TryReadUniqueLoopbackProxyPort(read.Stdout, out var port) ? port : null;
    }

    // ss -ltnpH columns are State, Recv-Q, Send-Q, Local Address:Port, Peer Address:Port,
    // then users:(("name",pid=N,fd=N)). The last colon on the line belongs to that process
    // column. Every row has to name the same port. A row that cannot be read is not ignored.
    private static int? ParseSingleListenPort(string stdout)
    {
        int? found = null;
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TryReadListenPort(line, out var candidate) || candidate is < 1 or > 65535)
                return null;
            if (found is null)
                found = candidate;
            else if (found != candidate)
                return null;
        }

        return found;
    }

    private static bool TryReadListenPort(string line, out int port)
    {
        var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var address = fields.Length == 1 ? fields[0] : fields.Length >= 4 ? fields[3] : null;
        if (address is null)
        {
            port = 0;
            return false;
        }

        var colon = address.LastIndexOf(':');
        var text = colon < 0 ? address : address[(colon + 1)..];
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port);
    }

    private static IReadOnlyList<GatewayRecord> LoadGatewayRecords(string dataDir)
    {
        var registry = new GatewayRegistry(dataDir);
        registry.Load();
        return registry.GetAll();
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
