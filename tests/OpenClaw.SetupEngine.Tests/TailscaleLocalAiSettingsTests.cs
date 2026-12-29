using System.Runtime.InteropServices;
using OpenClaw.Connection;
using OpenClaw.Connection.LocalAi;
using OpenClaw.Shared;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;
using OpenClaw.TestSupport;
using OpenClawTray.Services;

namespace OpenClaw.SetupEngine.Tests;

/// <summary>
/// Settings > Local AI setup for an app-owned WSL Gateway saved as a Tailscale Serve address.
/// Real route, validation, configuration, restart and rollback owners run against simulated WSL accounts.
/// </summary>
public sealed class TailscaleLocalAiSettingsTests
{
    private const string ServeUrl = "wss://gateway.tailnet.ts.net";
    private const string LoopbackUrl = "ws://127.0.0.1:18890";
    private const string Distro = "OpenClawGateway";

    [Theory]
    [InlineData("openclaw", "openclaw")]
    [InlineData("gatewayuser", "openclaw")]
    public async Task Settings_InstallsForServeGatewayAsConfiguredAccount(string configuredUser, string distroDefaultUser)
    {
        using var temp = new TempDirectory();
        var saved = SaveRegistry(temp.Path, ServeUrl);
        var wsl = new FakeWsl(configuredUser, distroDefaultUser) { HitStartLimitOnce = true };

        var run = await InstallFromSettingsAsync(temp.Path, wsl, configuredUser);

        Assert.True(run.Result.Outcome == PipelineOutcome.Success, run.Result.Message);
        Assert.Equal(1, run.NetworkChanges);
        Assert.Equal(1, wsl.ConfigurationWrites);
        Assert.Equal(
            ["active", "service", "serve", "active", "service", "serve", "capture", "write", "restart", "reset", "restart", "probe:18890"],
            wsl.Calls.Select(call => call.Kind));
        Assert.All(wsl.Calls.Where(call => call.Kind != "serve"), call => Assert.Equal(configuredUser, call.User));
        Assert.All(wsl.Calls.Where(call => call.Kind == "serve"), call => Assert.Equal("root", call.User));
        Assert.Equal(saved, ReadRegistry(temp.Path));
    }

    [Fact]
    public async Task Settings_FailedServeInstallRestartsGatewayAsConfiguredAccount()
    {
        using var temp = new TempDirectory();
        var saved = SaveRegistry(temp.Path, ServeUrl);
        var wsl = new FakeWsl("gatewayuser", "openclaw") { FailConfiguration = true };

        var run = await InstallFromSettingsAsync(temp.Path, wsl, "gatewayuser");

        Assert.Equal(PipelineOutcome.Failed, run.Result.Outcome);
        Assert.Equal(["restart", "probe:18890"], wsl.Calls.TakeLast(2).Select(call => call.Kind));
        Assert.All(wsl.Calls.Where(call => call.Kind != "serve"), call => Assert.Equal("gatewayuser", call.User));
        Assert.All(wsl.Calls.Where(call => call.Kind == "serve"), call => Assert.Equal("root", call.User));
        Assert.Equal(saved, ReadRegistry(temp.Path));
    }

    [Theory]
    [InlineData("selection", 1)]
    [InlineData("selection", 2)]
    [InlineData("owner", 1)]
    [InlineData("owner", 2)]
    [InlineData("address", 1)]
    [InlineData("address", 2)]
    public async Task Settings_ServeGatewayChangesDuringPortRead_WritesNothing(string change, int changedRead)
    {
        using var temp = new TempDirectory();
        SaveRegistry(temp.Path, ServeUrl);
        byte[]? changed = null;
        var wsl = new FakeWsl("openclaw", "openclaw")
        {
            OnPortRead = read =>
            {
                if (read != changedRead) return;
                var other = LoadRegistry(temp.Path);
                var owner = other.GetById("managed")!;
                if (change == "selection") other.SetActive("remote");
                else other.AddOrUpdate(change == "owner"
                    ? owner with { SetupManagedDistroName = "Replacement" }
                    : owner with { Url = "wss://replacement.tailnet.ts.net" });
                other.Save();
                changed = ReadRegistry(temp.Path);
            },
        };

        var run = await InstallFromSettingsAsync(temp.Path, wsl, "openclaw");

        Assert.Equal(PipelineOutcome.Failed, run.Result.Outcome);
        Assert.Contains("changed", run.Result.Message);
        var expected = changedRead == 1
            ? ["active", "service", "serve"]
            : new[] { "active", "service", "serve", "active", "service", "serve" };
        Assert.Equal(expected, wsl.Calls.Select(call => call.Kind));
        Assert.Equal(0, run.NetworkChanges);
        Assert.Equal(changed, ReadRegistry(temp.Path));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Settings_ServeGatewayWithoutUsableListenerPort_IsBlocked(bool serviceAgrees, bool serveAgrees)
    {
        using var temp = new TempDirectory();
        var saved = SaveRegistry(temp.Path, ServeUrl);
        var wsl = new FakeWsl("openclaw", "openclaw")
        {
            ServicePort = _ => serviceAgrees ? 18890 : null,
            ServePort = _ => serveAgrees ? 18890 : 18891,
        };

        var run = await InstallFromSettingsAsync(temp.Path, wsl, "openclaw");

        Assert.Equal(PipelineOutcome.Failed, run.Result.Outcome);
        Assert.Contains("listener port", run.Result.Message);
        Assert.Equal(0, run.NetworkChanges);
        Assert.Equal(saved, ReadRegistry(temp.Path));
    }

    [Fact]
    public async Task Settings_ServeListenerPortMovesBeforeChanges_WritesNothing()
    {
        using var temp = new TempDirectory();
        SaveRegistry(temp.Path, ServeUrl);
        var wsl = new FakeWsl("openclaw", "openclaw")
        {
            ServicePort = read => read == 1 ? 18890 : 18891,
            ServePort = read => read == 1 ? 18890 : 18891,
        };

        var run = await InstallFromSettingsAsync(temp.Path, wsl, "openclaw");

        Assert.Equal(PipelineOutcome.Failed, run.Result.Outcome);
        Assert.DoesNotContain(wsl.Calls, call => call.Kind is "capture" or "write" or "restart");
        Assert.Equal(0, run.NetworkChanges);
    }

    [Fact]
    public async Task Settings_RecoveryUsesInstalledAccountWhenBundledUserDoesNotOwnTheService()
    {
        using var temp = new TempDirectory();
        SaveRegistry(temp.Path, ServeUrl);
        var wsl = new FakeWsl("gatewayuser", "gatewayuser");

        var run = await InstallFromSettingsAsync(temp.Path, wsl, "openclaw");

        Assert.True(run.Result.Outcome == PipelineOutcome.Success, run.Result.Message);
        Assert.Contains(wsl.Calls, call => call.Kind == "whoami" && call.User is null);
        Assert.All(wsl.Calls.Where(call => call.Kind is "service" or "capture" or "write" or "restart" or "probe:18890"),
            call => Assert.Equal("gatewayuser", call.User));
    }

    [Fact]
    public async Task Settings_ConfigFilePortDisagreesWithRunningListener_UsesTheListener()
    {
        using var temp = new TempDirectory();
        SaveRegistry(temp.Path, ServeUrl);
        var wsl = new FakeWsl("openclaw", "openclaw") { PortRead = _ => (0, "18891") };

        var run = await InstallFromSettingsAsync(temp.Path, wsl, "openclaw");

        Assert.True(run.Result.Outcome == PipelineOutcome.Success, run.Result.Message);
        Assert.DoesNotContain(wsl.Calls, call => call.Kind == "port");
        Assert.Contains(("probe:18890", "openclaw"), wsl.Calls);
    }

    [Fact]
    public async Task Settings_SocketStatusRowsEndingInUsersStillReadTheListenerPort()
    {
        using var temp = new TempDirectory();
        SaveRegistry(temp.Path, ServeUrl);
        var wsl = new FakeWsl("openclaw", "openclaw") { ServiceOutput = _ => AgreeingSocketRows };

        var run = await InstallFromSettingsAsync(temp.Path, wsl, "openclaw");

        Assert.True(run.Result.Outcome == PipelineOutcome.Success, run.Result.Message);
        Assert.Contains(("probe:18890", "openclaw"), wsl.Calls);
    }

    [Fact]
    public async Task Settings_SocketStatusRowsOnDifferentPorts_AreBlocked()
    {
        using var temp = new TempDirectory();
        var saved = SaveRegistry(temp.Path, ServeUrl);
        var wsl = new FakeWsl("openclaw", "openclaw") { ServiceOutput = _ => DisagreeingSocketRows };

        var run = await InstallFromSettingsAsync(temp.Path, wsl, "openclaw");

        Assert.Equal(PipelineOutcome.Failed, run.Result.Outcome);
        Assert.Contains("listener port", run.Result.Message);
        Assert.DoesNotContain(wsl.Calls, call => call.Kind is "capture" or "write" or "restart");
        Assert.Equal(saved, ReadRegistry(temp.Path));
    }

    // ss -ltnpH rows. The process column is users:(("name",pid=N,fd=N)), so a last-colon
    // scan of the whole line does not see the listener port. IPv6 puts extra colons in
    // the local address. Both rows are what one service pid can print.
    private const string AgreeingSocketRows = """
        LISTEN 0 511 127.0.0.1:18890 *:* users:(("openclaw-gateway",pid=321,fd=22))
        LISTEN 0 511 [::1]:18890 *:* users:(("openclaw-gateway",pid=321,fd=23))
        """;

    private const string DisagreeingSocketRows = """
        LISTEN 0 511 127.0.0.1:18890 *:* users:(("openclaw-gateway",pid=321,fd=22))
        LISTEN 0 511 [::1]:18891 *:* users:(("openclaw-gateway",pid=321,fd=23))
        """;

    [Theory]
    [InlineData("no-distro")]
    [InlineData("not-app-owned")]
    [InlineData("other-gateway")]
    public async Task Settings_ServeOwnershipUnproven_RunsNothingInDistro(string evidence)
    {
        using var temp = new TempDirectory();
        SaveRegistry(temp.Path, ServeUrl);
        var existing = Existing(temp.Path) with
        {
            HasDistro = evidence != "no-distro",
            DistroIsAppOwned = evidence != "not-app-owned",
            LocalGatewayId = evidence == "other-gateway" ? "other" : "managed",
        };
        var registry = LoadRegistry(temp.Path);
        Assert.Equal(LocalAiSetupRoute.Blocked,
            (await SettingsResolver(registry, temp.Path, () => existing).ResolveAsync()).Route);

        var wsl = new FakeWsl("openclaw", "openclaw");
        var context = Context(temp.Path, wsl, new SetupConfig { DistroName = Distro, LocalAiRecoveryGatewayId = "managed" });
        var result = await Validation(finalCheck: false, () => existing).ExecuteAsync(context, default);

        Assert.Equal(StepOutcome.FailedTerminal, result.Outcome);
        Assert.Empty(wsl.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Settings_ServeGatewayNotSelected_IsBlocked(bool switchDuringInspection)
    {
        using var temp = new TempDirectory();
        SaveRegistry(temp.Path, ServeUrl, activeId: switchDuringInspection ? "managed" : "remote");
        var registry = LoadRegistry(temp.Path);
        var resolver = SettingsResolver(registry, temp.Path, () =>
        {
            registry.SetActive("remote");
            return Existing(temp.Path);
        });

        Assert.Equal(LocalAiSetupRoute.Blocked, (await resolver.ResolveAsync()).Route);
    }

    [Theory]
    [InlineData("wss://gateway.example")]
    [InlineData("ws://gateway.tailnet.ts.net")]
    [InlineData("wss://gateway.tailnet.ts.net:8443")]
    [InlineData("wss://user:secret@gateway.tailnet.ts.net")]
    [InlineData("wss://gateway.tailnet.ts.net/path")]
    [InlineData("wss://gateway.tailnet.ts.net?token=secret")]
    public async Task Settings_OtherRemoteAddress_IsBlocked(string url)
    {
        using var temp = new TempDirectory();
        SaveRegistry(temp.Path, url);

        Assert.Equal(LocalAiSetupRoute.Blocked,
            (await SettingsResolver(LoadRegistry(temp.Path), temp.Path).ResolveAsync()).Route);
    }

    [Theory]
    [InlineData("managed")]
    [InlineData("remote")]
    public async Task Settings_LoopbackInstallKeepsSavedPortAndDefaultRestartAccount(string activeId)
    {
        using var temp = new TempDirectory();
        var saved = SaveRegistry(temp.Path, LoopbackUrl, activeId);
        var wsl = new FakeWsl("openclaw", "openclaw");

        var run = await InstallFromSettingsAsync(temp.Path, wsl, "openclaw");

        Assert.True(run.Result.Outcome == PipelineOutcome.Success, run.Result.Message);
        Assert.Equal([("capture", "openclaw"), ("write", "openclaw"), ("restart", null), ("probe:18890", null)], wsl.Calls);
        Assert.Equal(saved, ReadRegistry(temp.Path));
    }

    [Fact]
    public async Task InWindow_UseStaysUnavailableForServeGateway()
    {
        using var temp = new TempDirectory();
        SaveRegistry(temp.Path, ServeUrl);
        var registry = LoadRegistry(temp.Path);
        var install = LocalAiOnboardingTests.Install();
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(install, LocalAiRuntimeState.Healthy));
        var resolver = new LocalAiSetupRouteResolver(() => registry, temp.Path, temp.Path, Distro,
            (_, _) => Existing(temp.Path));
        var host = new SetupLocalAiHost(() => resolver.ResolveAsync(), () => registry, () => runtime,
            _ => Task.FromResult<LocalAiResolvedInstall?>(install), (_, _) => Task.FromResult(true),
            _ => Task.FromResult(Hardware), () => throw new InvalidOperationException("Provider admission must not run."));

        var observed = await host.ObserveAsync(default);

        Assert.Equal(LocalAiOnboardingState.UnsupportedGateway, observed.State);
        Assert.False(observed.CanUse);
        Assert.False(observed.CanReview);
        await Assert.ThrowsAsync<LocalAiSelectionRejectedException>(() => host.UseAsync(observed, default));
        Assert.Equal(0, runtime.Calls);
    }

    private static readonly HostHardwareInfo Hardware = new(Architecture.X64, 128L << 30, 100L << 30,
        [new(GpuVendor.Nvidia, "Test GPU", 96L << 30, 80L << 30, DriverVersion: "615.0",
            CudaMajorVersion: 13, StableId: "GPU-test")], false);

    private static LocalAiSetupRouteResolver SettingsResolver(GatewayRegistry registry, string directory,
        Func<ExistingConfigDetector.ExistingConfig>? detect = null) =>
        new(() => registry, directory, directory, Distro, (_, _) => detect?.Invoke() ?? Existing(directory),
            allowTailscaleServe: true);

    private static async Task<(PipelineResult Result, int NetworkChanges)> InstallFromSettingsAsync(
        string directory, FakeWsl wsl, string configuredUser)
    {
        var resolution = await SettingsResolver(LoadRegistry(directory), directory).ResolveAsync();
        Assert.Equal(LocalAiSetupRoute.Recovery, resolution.Route);
        var target = resolution.RecoveryTarget!;

        // SetupWindow applies the recovery target to its loaded configuration this way.
        var config = new SetupConfig
        {
            DistroName = target.DistroName,
            LocalAiRecoveryGatewayId = target.GatewayId,
            RollbackOnFailure = true,
            SkipWizard = true,
        };
        if (target.GatewayPort is > 0 and <= 65535)
            config.GatewayPort = target.GatewayPort;
        config.Wsl.User = configuredUser;
        config.LocalAi.Enabled = true;
        var context = Context(directory, wsl, config);
        context.LocalAiResolvedInstall = LocalAiOnboardingTests.Install();
        context.LocalAiEligibility = LocalInferenceEligibility.Evaluate(Hardware);

        // Same order as BuildLocalAiRecoverySteps, without the download, GPU and .wslconfig steps.
        var network = new SimulatedNetworkingStep();
        var result = await new SetupPipeline([
            Validation(finalCheck: false),
            new PreserveLocalAiRecoveryGatewayStep(),
            Validation(finalCheck: true),
            network,
            new ConfigureLocalAiGatewayStep(),
            new RestartGatewayStep(),
        ]).RunAsync(context);
        return (result, network.Runs);
    }

    private static ValidateLocalAiRecoveryGatewayStep Validation(bool finalCheck,
        Func<ExistingConfigDetector.ExistingConfig>? detect = null) =>
        new((dataDir, _, _, _) => detect?.Invoke() ?? Existing(dataDir),
            dataDir => LoadRegistry(dataDir).GetAll(), finalCheck);

    private static SetupContext Context(string directory, ICommandRunner commands, SetupConfig config) =>
        new(config, new SetupLogger(filePath: null), new TransactionJournal(filePath: null), commands,
            CancellationToken.None, directory, directory);

    private static ExistingConfigDetector.ExistingConfig Existing(string directory) =>
        new(true, "managed", LoadRegistry(directory).GetById("managed")!.Url, true, true, true, Distro, true, 0, []);

    private static byte[] SaveRegistry(string directory, string managedUrl, string activeId = "managed")
    {
        var registry = new GatewayRegistry(directory);
        registry.AddOrUpdate(new GatewayRecord
        {
            Id = "managed", Url = managedUrl, IsLocal = true, SetupManagedDistroName = Distro,
            SharedGatewayToken = "synthetic-token", OperatorAuthentication = OperatorAuthenticationMode.PersonalTailscale,
        });
        registry.AddOrUpdate(new GatewayRecord { Id = "remote", Url = "wss://other.example" });
        registry.SetActive(activeId);
        registry.Save();
        return ReadRegistry(directory);
    }

    private static GatewayRegistry LoadRegistry(string directory)
    {
        var registry = new GatewayRegistry(directory);
        registry.Load();
        return registry;
    }

    private static byte[] ReadRegistry(string directory) => File.ReadAllBytes(Path.Combine(directory, "gateways.json"));

    private sealed class SimulatedNetworkingStep : SetupStep
    {
        public int Runs { get; private set; }
        public override string Id => "simulated-networking";
        public override string DisplayName => Id;
        public override bool CanRetry => false;
        public override Task<StepResult> ExecuteAsync(SetupContext ctx, CancellationToken ct)
        {
            Runs++;
            ctx.LocalAiRecoveryStoppedWsl = true;
            return Task.FromResult(StepResult.Ok());
        }
    }

    /// <summary>Only the account that owns the Gateway can read its port, configure it or restart it.</summary>
    private sealed class FakeWsl(string gatewayUser, string defaultUser) : ICommandRunner
    {
        private int _portReads;
        private bool _hitStartLimit;
        public List<(string Kind, string? User)> Calls { get; } = [];
        public int ConfigurationWrites { get; private set; }
        public bool HitStartLimitOnce { get; init; }
        public bool FailConfiguration { get; init; }
        public Action<int>? OnPortRead { get; init; }
        public Func<int, (int ExitCode, string Output)> PortRead { get; init; } = _ => (0, "18890");
        public Func<int, int?> ServicePort { get; init; } = _ => 18890;
        public Func<int, int?> ServePort { get; init; } = _ => 18890;
        public Func<int, string?>? ServiceOutput { get; init; }
        private int _serviceReads;
        private int _serveReads;

        public Task<CommandResult> RunInWslAsync(string distroName, string command, TimeSpan timeout,
            IReadOnlyDictionary<string, string>? environment = null, CancellationToken ct = default,
            string? user = null, bool inputViaStdin = false)
        {
            Assert.Equal(Distro, distroName);
            var ownsGateway = (user ?? defaultUser) == gatewayUser;
            if (command.Contains("is-active openclaw-gateway.service"))
            {
                Calls.Add(("active", user));
                return ownsGateway ? Result(0, "active\n") : Result(3, "inactive\n");
            }
            if (command.Contains("whoami", StringComparison.Ordinal))
            {
                Calls.Add(("whoami", user));
                return Result(0, defaultUser + "\n");
            }
            if (command.Contains("openclaw-gateway-listen-port", StringComparison.Ordinal))
            {
                Calls.Add(("service", user));
                _serviceReads++;
                OnPortRead?.Invoke(_serviceReads);
                if (!ownsGateway)
                    return Result(1);
                if (ServiceOutput?.Invoke(_serviceReads) is string sockets)
                    return Result(0, sockets);
                var port = ServicePort(_serviceReads);
                return port is int listening
                    ? Result(0, listening.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n")
                    : Result(1);
            }
            if (command.Contains("tailscale serve status --json", StringComparison.Ordinal))
            {
                Calls.Add(("serve", user));
                _serveReads++;
                var port = ServePort(_serveReads);
                return port is int listening
                    ? Result(0, "{\"Web\":{\"gateway.tailnet.ts.net:443\":{\"Handlers\":{\"/\":{\"Proxy\":\"http://127.0.0.1:" +
                        listening.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\"}}}}}")
                    : Result(1);
            }
            if (command.Contains("config get gateway.port"))
            {
                Calls.Add(("port", user));
                _portReads++;
                OnPortRead?.Invoke(_portReads);
                var (exitCode, output) = PortRead(_portReads);
                return ownsGateway ? Result(exitCode, output + "\r\n") : Result(0, "18789\r\n");
            }
            if (command.Contains("gateway restart"))
            {
                Calls.Add(("restart", user));
                if (HitStartLimitOnce && !_hitStartLimit)
                {
                    _hitStartLimit = true;
                    return Result(1, "", "start-limit-hit");
                }
                return ownsGateway ? Result(0) : Result(1, "", "Unit openclaw-gateway.service not found.");
            }
            if (command.Contains("reset-failed"))
            {
                Calls.Add(("reset", user));
                return Result(0);
            }
            if (command.Contains("/startupz"))
            {
                Calls.Add((command.Contains("127.0.0.1:18890/") ? "probe:18890" : "probe:other", user));
                return Result(0, "{}\n200 application/json");
            }
            if (environment is not null)
            {
                Calls.Add(("write", user));
                if (FailConfiguration) return Result(1);
                ConfigurationWrites++;
                return Result(0, "LOCAL_AI_GATEWAY_CONFIGURED");
            }
            Assert.Contains("capture_value", command);
            Calls.Add(("capture", user));
            return Result(0, "OPENCLAW_LOCAL_AI_PROVIDER_B64=MISSING\nOPENCLAW_LOCAL_AI_PRIMARY_B64=MISSING");
        }

        public Task<CommandResult> RunAsync(string executable, string[] arguments, TimeSpan timeout,
            IReadOnlyDictionary<string, string>? environment = null, string? workingDirectory = null,
            string? stdinInput = null, CancellationToken ct = default, Stream? stdinStream = null) =>
            throw new InvalidOperationException("Only managed distro commands are expected.");

        private static Task<CommandResult> Result(int exitCode, string stdout = "", string stderr = "") =>
            Task.FromResult(new CommandResult(exitCode, stdout, stderr, TimeSpan.Zero, false));
    }
}
