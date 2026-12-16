using OpenClaw.Connection;
using OpenClaw.SetupEngine;
using OpenClawTray.Services;
using OpenClaw.TestSupport;

namespace OpenClaw.Tray.Tests;

public sealed class SetupDashboardHandoffTests
{
    private static GatewayRecord Gateway => new()
    {
        Id = "gateway-a", Url = "wss://gateway.example/control/",
    };

    private static GatewayAiSetupCompletion Receipt(SetupCompletionIntent intent = SetupCompletionIntent.CustodianOnboarding) =>
        new(intent, Gateway.Id, GatewayDashboardBinding.Capture(Gateway), "provider/model", "agent-a", 7,
            IdentityBinding: new string('B', 64), SessionKey: "agent:agent-a:main");

    private static SetupNativeCompletion Native(GatewayAiSetupCompletion receipt) =>
        new(receipt, new(SetupNativeDestination.Chat, "agent:agent-a:main"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeStartup_DoesNotWaitForUpdatePromptOrExitForInstaller(bool acceptInstaller)
    {
        using var directory = new TempDirectory();
        var clock = new StartupClock();
        var store = new SetupDashboardHandoffStore(directory.Path, clock);
        var handle = store.Issue(Native(Receipt()));
        var router = new ActivationRouter("openclaw", "unused-source-test");
        var input = new LaunchActivationInput(null, [], handle, false);
        var heldPrompt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var updateCalls = 0;
        var startup = router.CheckOrdinaryStartupUpdateAsync(input, () =>
        {
            updateCalls++;
            clock.Now += TimeSpan.FromMinutes(6);
            return acceptInstaller ? Task.FromResult(false) : heldPrompt.Task;
        });
        Assert.True(await startup.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(0, updateCalls);
        using var lease = store.Acquire(handle).Lease;
        Assert.NotNull(lease);
        Assert.False(lease!.IsExpired);
        Assert.Equal(handle, Assert.IsType<ActivationRoute.CompleteAiSetup>(
            Assert.IsType<ActivationPlan.Dispatch>(router.PlanLaunch(input)).Route).Handle);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("chat")]
    [InlineData("ai-v3:invalid")]
    public async Task OrdinaryStartup_StillRunsUpdateAndHonorsInstallerExit(string? target)
    {
        var router = new ActivationRouter("openclaw", "unused-source-test");
        var updates = 0;
        Assert.False(await router.CheckOrdinaryStartupUpdateAsync(new(null, [], target, false),
            () => { updates++; return Task.FromResult(false); }));
        Assert.Equal(1, updates);
    }

    [Theory]
    [InlineData(SetupCompletionIntent.Dashboard)]
    [InlineData(SetupCompletionIntent.CustodianOnboarding)]
    public void RestartAndForwardedActivation_PreserveTypedReceipt(SetupCompletionIntent intent)
    {
        var receipt = Receipt(intent);
        using var directory = new TempDirectory();
        var store = new SetupDashboardHandoffStore(directory.Path);
        var encoded = store.Issue(Native(receipt));
        Assert.Equal(encoded, SetupDashboardHandoff.ParseHandle(encoded));
        var router = new ActivationRouter("openclaw", "unused-source-test");
        foreach (var input in new[]
        {
            new LaunchActivationInput(null, [], encoded, false),
            new LaunchActivationInput(
                "openclaw://setup-dashboard?handle=" + Uri.EscapeDataString(encoded), [], null, false),
        })
        {
            var plan = Assert.IsType<ActivationPlan.Dispatch>(router.PlanLaunch(input));
            Assert.Equal(encoded, Assert.IsType<ActivationRoute.CompleteAiSetup>(plan.Route).Handle);
        }
        using var lease = store.Acquire(encoded).Lease;
        Assert.Equal(receipt, lease!.Completion);
        lease.Consume();
    }

    [Theory]
    [InlineData("chat", "chat")]
    [InlineData("settings", "settings")]
    [InlineData("connection", "connection")]
    public void OldRestartArguments_KeepTheirRoutes(string value, string page)
    {
        var router = new ActivationRouter("openclaw", "unused-source-test");
        var plan = Assert.IsType<ActivationPlan.Dispatch>(
            router.PlanLaunch(new(null, [], value, false)));
        Assert.Equal(page, Assert.IsType<ActivationRoute.OpenHub>(plan.Route).Page);
    }

    [Theory]
    [InlineData("ai-v1:invalid")]
    [InlineData("ai-v2:0000000000000000000000000000000000000000000000000000000000000000")]
    public void RetiredOrInvalidHandoff_IsVisibleFailureRoute_NotGlobalDashboardFallback(string handle)
    {
        var router = new ActivationRouter("openclaw", "unused-source-test");
        var plan = Assert.IsType<ActivationPlan.Dispatch>(
            router.PlanLaunch(new(null, [], handle, false)));
        Assert.Null(Assert.IsType<ActivationRoute.CompleteAiSetup>(plan.Route).Handle);
        using var directory = new TempDirectory();
        var store = new SetupDashboardHandoffStore(directory.Path);
        Assert.Equal(SetupHandoffAcquisitionStatus.Invalid, store.Acquire(handle).Status);
        Assert.Throws<SetupNativeOwnershipException>(() => store.Issue(Native(Receipt() with { ModelTarget = "utility" })));
        Assert.Throws<InvalidOperationException>(() => store.Issue(Native(Receipt() with { VerifiedGeneration = 0 })));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("channels", "/channels")]
    public async Task OrdinaryDashboard_UsesRequestedPathAndNormalCredentials(string? path, string suffix)
    {
        string? launched = null;
        var launcher = new GatewayDashboardLauncher(() => true,
            () => new(Gateway.Url, "synthetic shared", false, CredentialResolver.SourceSharedGatewayToken),
            url => { launched = url; return Task.FromResult(true); },
            () => throw new InvalidOperationException("Unexpected failure"));
        Assert.True(await launcher.OpenAsync(path));
        Assert.Equal("https://gateway.example/control" + suffix + "#token=synthetic%20shared", launched);
        Assert.DoesNotContain("custodian", launched);
    }

    [Theory]
    [InlineData(CredentialResolver.SourceDeviceToken, false)]
    [InlineData(CredentialResolver.SourceBootstrapToken, true)]
    public async Task DeviceAndBootstrapTokens_NeverEnterBrowserUrl(string source, bool bootstrap)
    {
        string? launched = null;
        var launcher = new GatewayDashboardLauncher(() => true,
            () => new(Gateway.Url, "do-not-export", bootstrap, source),
            url => { launched = url; return Task.FromResult(true); },
            () => throw new InvalidOperationException("Unexpected failure"));
        Assert.True(await launcher.OpenAsync());
        Assert.Equal("https://gateway.example/control", launched);
    }

    [Theory]
    [InlineData("tunnel")]
    [InlineData("credential")]
    [InlineData("browser")]
    [InlineData("exception")]
    public async Task Failure_IsReportedOnceWithoutAutomaticRetry(string failure)
    {
        var launches = 0;
        var failures = 0;
        var launcher = new GatewayDashboardLauncher(() => failure != "tunnel",
            () => failure == "credential" ? null : new(Gateway.Url, "shared", false, CredentialResolver.SourceSharedGatewayToken),
            _ =>
            {
                launches++;
                if (failure == "exception") throw new InvalidOperationException("synthetic-secret-url");
                return Task.FromResult(false);
            }, () => failures++);
        Assert.False(await launcher.OpenAsync());
        Assert.Equal(failure is "browser" or "exception" ? 1 : 0, launches);
        Assert.Equal(1, failures);
    }

    private static readonly SshTunnelConfig DashboardTunnel = new("user", "ssh.example", 18789, 19001);

    // Mutable profile state so a test can switch the profile or replace the tunnel during the wait.
    private sealed class DashboardProfile
    {
        public string Token = "shared";
        public SshTunnelConfig Tunnel = DashboardTunnel;
        public long Generation = 7;
        public bool LifecycleInProgress;
        public bool DispatchLeaseHeld;
    }

    private static GatewayDashboardLauncher ForwardLauncher(
        string gatewayUrl, List<string> steps, bool forwardOwned, Action reportFailure, List<string>? opened = null,
        bool sharedToken = true, Func<CancellationToken, Task>? onForwardWait = null, DashboardProfile? profile = null)
    {
        profile ??= new DashboardProfile();
        return new(() => { steps.Add("tunnel"); return true; },
            () =>
            {
                steps.Add("credential");
                return sharedToken
                    ? new(gatewayUrl, profile.Token, false, CredentialResolver.SourceSharedGatewayToken)
                    : new(gatewayUrl, "bootstrap", true, CredentialResolver.SourceBootstrapToken);
            },
            url => { steps.Add(profile.DispatchLeaseHeld ? "browser" : "browser-unleased"); opened?.Add(url); return Task.FromResult(true); },
            reportFailure,
            resolveSshTunnel: () => profile.Tunnel,
            waitForOwnedForward: async (tunnel, ct) =>
            {
                Assert.Equal(DashboardTunnel, tunnel);
                steps.Add("forward");
                var generation = profile.Generation;
                if (onForwardWait is not null)
                    await onForwardWait(ct);
                return forwardOwned ? generation : null;
            },
            isForwardStillOwned: (tunnel, generation) =>
                tunnel == profile.Tunnel && generation == profile.Generation,
            tryAcquireDispatchLease: () =>
            {
                if (profile.LifecycleInProgress) return null;
                profile.DispatchLeaseHeld = true;
                return new LeaseStub(() => profile.DispatchLeaseHeld = false);
            });
    }

    [Theory]
    [InlineData("ws://localhost:19001")]
    [InlineData("ws://LOCALHOST.:19001")]
    [InlineData("ws://\uFF4C\uFF4F\uFF43\uFF41\uFF4C\uFF48\uFF4F\uFF53\uFF54:19001")]
    [InlineData("ws://dash.localhost:19001")]
    [InlineData("ws://127.0.0.1.:19001")]
    [InlineData("ws://127.1:19001")]
    [InlineData("ws://2130706433:19001")]
    public async Task UnownedTunnelForward_NeverReceivesTheTokenUrl(string gatewayUrl)
    {
        var steps = new List<string>();
        var failures = 0;
        var launcher = ForwardLauncher(gatewayUrl, steps, forwardOwned: false, () => failures++);
        Assert.False(await launcher.OpenAsync());
        Assert.Equal(["tunnel", "credential", "forward"], steps);
        Assert.Equal(1, failures);
    }

    // Only localhost names and 127.0.0.1 reach the URL; other local literals fail closed.
    [Theory]
    [InlineData("ws://[::1]:19001")]
    [InlineData("ws://127.0.0.2:19001")]
    [InlineData("ws://[::ffff:127.0.0.1]:19001")]
    [InlineData("ws://0.0.0.0:19001")]
    [InlineData("ws://[::]:19001")]
    public async Task LocalAddressTheForwardDoesNotBind_IsRejectedEvenWhenTheForwardIsOwned(string gatewayUrl)
    {
        var steps = new List<string>();
        var failures = 0;
        var launcher = ForwardLauncher(gatewayUrl, steps, forwardOwned: true, () => failures++);
        Assert.False(await launcher.OpenAsync());
        Assert.Equal(["tunnel", "credential"], steps);
        Assert.Equal(1, failures);
    }

    // The readiness probe checks ssh's ownership of forward port 19001 on 127.0.0.1, which is the only
    // address ssh binds. localhost names can resolve to [::1], so http URLs open on the literal 127.0.0.1.
    [Theory]
    [InlineData("ws://localhost:19001", "http://127.0.0.1:19001/chat#token=shared")]
    [InlineData("ws://dash.localhost:19001", "http://127.0.0.1:19001/chat#token=shared")]
    [InlineData("ws://127.0.0.1:19001", "http://127.0.0.1:19001/chat#token=shared")]
    [InlineData("wss://127.0.0.1:19001", "https://127.0.0.1:19001/chat#token=shared")]
    public async Task OwnedTunnelForward_OpensTheOwnedIpv4EndpointAfterVerification(string gatewayUrl, string expected)
    {
        var steps = new List<string>();
        var opened = new List<string>();
        var launcher = ForwardLauncher(gatewayUrl + "/chat", steps, forwardOwned: true,
            () => throw new InvalidOperationException("Unexpected failure"), opened);
        Assert.True(await launcher.OpenAsync());
        Assert.Equal(["tunnel", "credential", "forward", "credential", "browser"], steps);
        Assert.Equal(expected, Assert.Single(opened));
    }

    // Rewriting an https localhost URL to 127.0.0.1 would break a certificate issued for localhost,
    // and keeping localhost could reach a [::1] listener ssh does not own, so the Dashboard fails closed.
    [Theory]
    [InlineData("wss://localhost:19001")]
    [InlineData("wss://dash.localhost:19001")]
    public async Task NamedTlsTunnelForward_FailsClosedWithoutWaitingOrDispatch(string gatewayUrl)
    {
        var steps = new List<string>();
        var failures = 0;
        var launcher = ForwardLauncher(gatewayUrl, steps, forwardOwned: true, () => failures++);
        Assert.False(await launcher.OpenAsync());
        Assert.Equal(["tunnel", "credential"], steps);
        Assert.Equal(1, failures);
    }

    // Spellings browsers normalize to the forward are allowed only after the same verification.
    [Theory]
    [InlineData("ws://LOCALHOST.:19001")]
    [InlineData("ws://\uFF4C\uFF4F\uFF43\uFF41\uFF4C\uFF48\uFF4F\uFF53\uFF54:19001")]
    [InlineData("ws://127.1:19001")]
    [InlineData("ws://127.0.0.1.:19001")]
    public async Task OwnedTunnelForward_OpensNormalizedHostsOnlyAfterVerification(string gatewayUrl)
    {
        var steps = new List<string>();
        var opened = new List<string>();
        var launcher = ForwardLauncher(gatewayUrl + "/chat", steps, forwardOwned: true,
            () => throw new InvalidOperationException("Unexpected failure"), opened);
        Assert.True(await launcher.OpenAsync());
        Assert.Equal(["tunnel", "credential", "forward", "credential", "browser"], steps);
        var openedUri = new Uri(Assert.Single(opened));
        Assert.Equal("127.0.0.1", openedUri.Host);
        Assert.Equal(19001, openedUri.Port);
    }

    [Fact]
    public async Task UnownedTlsTunnelForward_NeverReceivesTheTokenUrl()
    {
        var steps = new List<string>();
        var failures = 0;
        var launcher = ForwardLauncher("wss://127.0.0.1:19001", steps, forwardOwned: false, () => failures++);
        Assert.False(await launcher.OpenAsync());
        Assert.Equal(["tunnel", "credential", "forward"], steps);
        Assert.Equal(1, failures);
    }

    [Fact]
    public async Task LoopbackUrlOffTheTunnelForwardPort_IsRejected()
    {
        var steps = new List<string>();
        var failures = 0;
        var launcher = ForwardLauncher("ws://127.0.0.1:19002", steps, forwardOwned: true, () => failures++);
        Assert.False(await launcher.OpenAsync());
        Assert.Equal(["tunnel", "credential"], steps);
        Assert.Equal(1, failures);
    }

    // The Gateway connection authenticates only through the SSH forward, so a remote host on an SSH
    // profile is unverified and must not receive the shared token.
    [Theory]
    [InlineData("ws://gateway.example:18789")]
    [InlineData("wss://gateway.example")]
    public async Task TokenBearingRemoteUrlWithTunnel_FailsClosedWithoutBrowserDispatch(string gatewayUrl)
    {
        var steps = new List<string>();
        var failures = 0;
        var launcher = ForwardLauncher(gatewayUrl, steps, forwardOwned: true, () => failures++);
        Assert.False(await launcher.OpenAsync());
        Assert.Equal(["tunnel", "credential"], steps);
        Assert.Equal(1, failures);
    }

    [Fact]
    public async Task TokenlessRemoteUrlWithTunnel_OpensWithoutWaitingForTheLocalForward()
    {
        var steps = new List<string>();
        var opened = new List<string>();
        var launcher = ForwardLauncher("ws://gateway.example:18789", steps, forwardOwned: false,
            () => throw new InvalidOperationException("Unexpected failure"), opened, sharedToken: false);
        Assert.True(await launcher.OpenAsync());
        Assert.Equal(["tunnel", "credential", "credential", "browser"], steps);
        Assert.Equal("http://gateway.example:18789", Assert.Single(opened));
    }

    [Fact]
    public async Task CancelledForwardWait_PropagatesWithoutLaunchingOrReportingFailure()
    {
        var steps = new List<string>();
        var failures = 0;
        using var cts = new CancellationTokenSource();
        var launcher = ForwardLauncher("ws://localhost:19001", steps, forwardOwned: true, () => failures++,
            onForwardWait: async ct =>
            {
                cts.Cancel();
                await Task.Delay(Timeout.Infinite, ct);
            });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => launcher.OpenAsync(cancellationToken: cts.Token));
        Assert.Equal(["tunnel", "credential", "forward"], steps);
        Assert.Equal(0, failures);
    }

    // The wait yields, so the tunnel or profile can change before the browser is asked to open. The
    // launcher must recheck the same credential, tunnel and ssh generation with no await before dispatch.
    [Theory]
    [InlineData("tunnel replaced")]
    [InlineData("tunnel config changed")]
    [InlineData("profile switched")]
    [InlineData("lifecycle lease acquired")]
    public async Task ChangeDuringForwardWait_FailsClosedWithoutBrowserDispatch(string change)
    {
        var steps = new List<string>();
        var failures = 0;
        var profile = new DashboardProfile();
        var launcher = ForwardLauncher("ws://localhost:19001", steps, forwardOwned: true, () => failures++,
            onForwardWait: _ =>
            {
                switch (change)
                {
                    case "tunnel replaced": profile.Generation++; break;
                    case "tunnel config changed": profile.Tunnel = DashboardTunnel with { RemotePort = 18790 }; break;
                    // A switch has taken the lease but not yet changed the credential, tunnel or generation.
                    case "lifecycle lease acquired": profile.LifecycleInProgress = true; break;
                    default: profile.Token = "other-profile"; break;
                }
                return Task.CompletedTask;
            },
            profile: profile);

        Assert.False(await launcher.OpenAsync());
        Assert.DoesNotContain(steps, step => step.StartsWith("browser", StringComparison.Ordinal));
        Assert.Equal(1, failures);
    }

    // Readiness can complete just as shutdown cancels. The final synchronous check must stop dispatch.
    [Fact]
    public async Task CancellationAfterForwardReady_PropagatesWithoutLaunchingOrReportingFailure()
    {
        var steps = new List<string>();
        var failures = 0;
        using var cts = new CancellationTokenSource();
        var launcher = ForwardLauncher("ws://localhost:19001", steps, forwardOwned: true, () => failures++,
            onForwardWait: _ =>
            {
                cts.Cancel();
                return Task.CompletedTask;
            });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => launcher.OpenAsync(cancellationToken: cts.Token));
        Assert.DoesNotContain(steps, step => step.StartsWith("browser", StringComparison.Ordinal));
        Assert.Equal(0, failures);
    }

    private static readonly SshTunnelConfig ProfileATunnel = new("userA", "hostA", 18789, 19001);

    private static readonly SshTunnelConfig ProfileBTunnel = new("userB", "hostB", 18789, 19001);

    // Switching saved profiles changes the active record (and its token) but can leave legacy SSH settings
    // describing profile A. The Dashboard starts and verifies the active record's tunnel, the same way the
    // ownership check compares the running ssh config. If profile A's tunnel is still the one running on the
    // shared port (the restart did not happen), it must not carry profile B's token.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProfileSwitchWithStaleSettings_OpensOnlyThroughActiveProfileTunnel(bool tunnelRestarts)
    {
        SshTunnelConfig? running = ProfileATunnel;
        SshTunnelConfig? Resolve() => GatewayDashboardLauncher.ResolveProfileTunnel(
            hasActiveProfile: true, profileTunnel: ProfileBTunnel, settingsTunnel: ProfileATunnel);
        var steps = new List<string>();
        var failures = 0;
        var launcher = new GatewayDashboardLauncher(
            () =>
            {
                steps.Add("tunnel");
                if (tunnelRestarts)
                    running = Resolve();
                return true;
            },
            () => new("ws://localhost:19001", "profile-b-token", false, CredentialResolver.SourceSharedGatewayToken),
            _ => { steps.Add("browser"); return Task.FromResult(true); },
            () => failures++,
            resolveSshTunnel: Resolve,
            waitForOwnedForward: (tunnel, _) => Task.FromResult<long?>(tunnel == running ? 7 : null),
            isForwardStillOwned: (tunnel, generation) => tunnel == running && generation == 7);

        Assert.Equal(tunnelRestarts, await launcher.OpenAsync());
        Assert.Equal(tunnelRestarts ? ["tunnel", "browser"] : ["tunnel"], steps);
        Assert.Equal(tunnelRestarts ? 0 : 1, failures);
    }

    private static readonly GatewayRecord SshProfile = new()
    {
        Id = "ssh-profile", Url = "ws://localhost:19001", SharedGatewayToken = "ssh-token", SshTunnel = ProfileATunnel,
    };

    private static readonly GatewayRecord DirectProfile = new()
    {
        Id = "direct-profile", Url = "wss://direct.example", SharedGatewayToken = "direct-token",
    };

    private static InteractiveGatewayCredential? CredentialFor(GatewayRecord? record) =>
        record is null ? null : new(record.Url, record.SharedGatewayToken!, false, CredentialResolver.SourceSharedGatewayToken);

    // End to end with the real SshTunnelService and a fake ssh process that binds the forward: the
    // launcher waits for ownership, then the tunnel is stopped or replaced (a new ssh process on the same
    // port) before dispatch. Only the unchanged tunnel may receive the token URL.
    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("replaced", false)]
    [InlineData("stopped", false)]
    public async Task RealSshTunnelService_ReplacedAfterReadiness_NeverReceivesTheTokenUrl(string change, bool opens)
    {
        var localPort = FreeLoopbackPort();
        var tunnel = new SshTunnelConfig("user", "ssh.example", 18789, localPort);
        var profile = SshProfile with { Url = $"ws://localhost:{localPort}", SshTunnel = tunnel };
        using var service = new SshTunnelService(OpenClaw.Shared.NullLogger.Instance) { SshExecutable = FindFakeSsh() };
        var opened = new List<string>();
        var failures = 0;
        var launcher = new GatewayDashboardLauncher(
            () => { service.EnsureStartedForDashboard(tunnel); return true; },
            () => throw new InvalidOperationException("The snapshot target replaces separate credential reads"),
            url => { opened.Add(url); return Task.FromResult(true); },
            () => failures++,
            waitForOwnedForward: async (forward, ct) =>
            {
                var generation = await service.WaitForCurrentForwardReadyAsync(forward, ct);
                Assert.NotNull(generation);
                if (change != "unchanged")
                    service.Stop();
                if (change == "replaced")
                {
                    service.EnsureStartedForDashboard(tunnel);
                    Assert.NotNull(await service.WaitForCurrentForwardReadyAsync(forward, ct));
                }
                return generation;
            },
            isForwardStillOwned: service.IsCurrentForwardOwned,
            resolveTarget: () => GatewayDashboardLauncher.ResolveTarget(profile, null, CredentialFor),
            isLocalPortForwardedBySsh: service.IsLocalPortForwarded);

        Assert.Equal(opens, await launcher.OpenAsync());
        Assert.Equal(opens ? 1 : 0, opened.Count);
        Assert.Equal(opens ? 0 : 1, failures);
        if (opens)
            Assert.Equal($"http://127.0.0.1:{localPort}#token=ssh-token", opened[0]);
    }

    private static int FreeLoopbackPort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    // Same lookup as SshTunnelServiceTests: the process test host stands in for ssh.exe.
    private static string FindFakeSsh()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var configuration = System.Reflection.Assembly.GetExecutingAssembly()
            .GetCustomAttributes(typeof(System.Reflection.AssemblyConfigurationAttribute), false)
            .OfType<System.Reflection.AssemblyConfigurationAttribute>()
            .Single().Configuration;
        var hostPath = Path.Combine(root, "tests", "OpenClaw.Shared.TestHost", "bin", configuration, "net10.0",
            "OpenClaw.Shared.TestHost.exe");
        Assert.True(File.Exists(hostPath), $"Process test host was not built: {hostPath}");
        return hostPath;
    }

    // Background registry adoption can replace an SSH profile with a direct one between reading the
    // credential and reading the tunnel. The SSH credential must not be paired with no tunnel and dispatched.
    [Fact]
    public async Task SshProfileReplacedByDirectDuringResolution_FailsClosedWithoutBrowserDispatch()
    {
        var active = SshProfile;
        var launches = 0;
        var failures = 0;
        var launcher = new GatewayDashboardLauncher(() => true,
            () =>
            {
                var credential = CredentialFor(active);
                active = DirectProfile;
                return credential;
            },
            _ => { launches++; return Task.FromResult(true); },
            () => failures++,
            resolveSshTunnel: () => active.SshTunnel,
            waitForOwnedForward: (_, _) => Task.FromResult<long?>(7),
            isForwardStillOwned: (_, _) => true);

        Assert.False(await launcher.OpenAsync());
        Assert.Equal((0, 1), (launches, failures));
    }

    // App's wiring: one active-record read supplies credential, tunnel and id. Even if adoption replaces
    // the SSH profile mid-resolution, the target keeps the SSH tunnel (so the forward must be verified),
    // and the pre-dispatch recheck sees the new profile and fails closed.
    [Theory]
    [InlineData("direct profile adopted")]
    [InlineData("same id, tunnel removed")]
    public async Task SnapshotTarget_KeepsCredentialWithItsTunnelAndFailsClosedWhenTheProfileChanges(string change)
    {
        GatewayRecord? active = SshProfile;
        var replacement = change == "direct profile adopted"
            ? DirectProfile
            : SshProfile with { SshTunnel = null };
        var verified = new List<SshTunnelConfig>();
        var launches = 0;
        var failures = 0;
        GatewayDashboardTarget? Resolve() => GatewayDashboardLauncher.ResolveTarget(active, null, record =>
        {
            var credential = CredentialFor(record);
            active = replacement;
            return credential;
        });
        var launcher = new GatewayDashboardLauncher(() => true,
            () => throw new InvalidOperationException("The snapshot target replaces separate credential reads"),
            _ => { launches++; return Task.FromResult(true); },
            () => failures++,
            waitForOwnedForward: (tunnel, _) => { verified.Add(tunnel); return Task.FromResult<long?>(7); },
            isForwardStillOwned: (_, _) => true,
            resolveTarget: Resolve);

        Assert.False(await launcher.OpenAsync());
        Assert.Equal(ProfileATunnel, Assert.Single(verified));
        Assert.Equal((0, 1), (launches, failures));
    }

    [Fact]
    public void ProfileTunnel_IsTheOnlySourceWhenAProfileIsActive()
    {
        Assert.Equal(ProfileBTunnel, GatewayDashboardLauncher.ResolveProfileTunnel(true, ProfileBTunnel, ProfileATunnel));
        Assert.Null(GatewayDashboardLauncher.ResolveProfileTunnel(true, null, ProfileATunnel));
        Assert.Equal(ProfileATunnel, GatewayDashboardLauncher.ResolveProfileTunnel(false, null, ProfileATunnel));
    }

    // A profile switch that completes just before the Dashboard acquires the lifecycle lease must be seen:
    // the profile is read under the lease, so the new profile's tunnel starts, never the old one.
    [Fact]
    public void ProfileTunnelStart_ReadsTheActiveProfileUnderTheLifecycleLease()
    {
        var profileB = SshProfile with { Id = "profile-b", SshTunnel = ProfileBTunnel };
        GatewayRecord? active = SshProfile;
        var started = new List<SshTunnelConfig>();
        var leaseHeld = false;

        Assert.True(GatewayDashboardLauncher.EnsureActiveProfileTunnel(
            () => active,
            legacyTunnelConfigured: false,
            () => { active = profileB; leaseHeld = true; return new LeaseStub(() => leaseHeld = false); },
            tunnel => { Assert.True(leaseHeld); started.Add(tunnel); return true; },
            () => throw new InvalidOperationException("No legacy tunnel")));

        Assert.Equal(ProfileBTunnel, Assert.Single(started));
        Assert.False(leaseHeld);
    }

    [Fact]
    public void ProfileTunnelStart_FailsClosedWhileTheLeaseIsHeldOrForAProfileThatAppearedUnleased()
    {
        var started = 0;
        Assert.False(GatewayDashboardLauncher.EnsureActiveProfileTunnel(
            () => SshProfile, false, () => null, _ => { started++; return true; }, () => true));
        // No lifecycle lease available (held, or no connection manager yet): the legacy tunnel is not started either.
        Assert.False(GatewayDashboardLauncher.EnsureActiveProfileTunnel(
            () => null, legacyTunnelConfigured: true, () => null,
            _ => { started++; return true; }, () => { started++; return true; }));
        // No profile at the first read and no legacy tunnel: nothing is started without a lease.
        GatewayRecord? active = null;
        Assert.True(GatewayDashboardLauncher.EnsureActiveProfileTunnel(
            () => { var current = active; active = SshProfile; return current; }, false,
            () => throw new InvalidOperationException("No lease is needed without a profile or legacy tunnel"),
            _ => { started++; return true; }, () => true));
        Assert.Equal(0, started);
    }

    // Without a profile or a legacy SSH tunnel, the legacy starter (EnsureSshTunnelConfigured) would call
    // Stop() on the shared tunnel service without holding the lease, interrupting another lifecycle owner.
    // Negative control: a configured legacy tunnel is started, under the lease.
    [Fact]
    public void NoProfileAndNoLegacyTunnel_DoesNotTouchTheTunnelService()
    {
        var legacyCalls = 0;
        var leaseHeld = false;
        Assert.True(GatewayDashboardLauncher.EnsureActiveProfileTunnel(
            () => null, legacyTunnelConfigured: false,
            () => throw new InvalidOperationException("No lease is needed"),
            _ => throw new InvalidOperationException("No profile tunnel"),
            () => { legacyCalls++; return true; }));
        Assert.Equal(0, legacyCalls);

        Assert.True(GatewayDashboardLauncher.EnsureActiveProfileTunnel(
            () => null, legacyTunnelConfigured: true,
            () => { leaseHeld = true; return new LeaseStub(() => leaseHeld = false); },
            _ => throw new InvalidOperationException("No profile tunnel"),
            () => { Assert.True(leaseHeld); legacyCalls++; return true; }));
        Assert.Equal(1, legacyCalls);
    }

    // SwitchGatewayAsync, under the lifecycle lease: SetActive(B), disconnect, then a bounded (5 s) stop of
    // profile A's tunnel. A direct profile B whose loopback URL shares A's forward port would otherwise send
    // B's token through A's still-running ssh forward, during the switch or after a timed-out stop.
    [Theory]
    [InlineData("ws://127.0.0.1:19001", true, 19001, false)]
    [InlineData("ws://localhost:19001", false, 19001, false)]
    [InlineData("ws://127.0.0.1:19003", false, 19001, false)]
    [InlineData("wss://direct.example", true, null, false)]
    [InlineData("ws://127.0.0.1:19001", false, null, true)]
    [InlineData("ws://127.0.0.1:19001", false, 19011, true)]
    [InlineData("wss://direct.example", false, 443, true)]
    public async Task DirectProfile_NeverDispatchesDuringASwitchOrThroughARunningSshForward(
        string url, bool lifecycleInProgress, int? forwardedPort, bool opens)
    {
        var direct = DirectProfile with { Url = url };
        var launches = 0;
        var failures = 0;
        var launcher = new GatewayDashboardLauncher(() => true,
            () => throw new InvalidOperationException("The snapshot target replaces separate credential reads"),
            _ => { launches++; return Task.FromResult(true); },
            () => failures++,
            waitForOwnedForward: (_, _) => throw new InvalidOperationException("A direct profile has no forward"),
            tryAcquireDispatchLease: () => lifecycleInProgress ? null : new LeaseStub(() => { }),
            resolveTarget: () => GatewayDashboardLauncher.ResolveTarget(direct, null, CredentialFor),
            isLocalPortForwardedBySsh: port => port == forwardedPort || port == forwardedPort + 2);

        Assert.Equal(opens, await launcher.OpenAsync());
        Assert.Equal(opens ? (1, 0) : (0, 1), (launches, failures));
    }

    // Saved Gateways > Open Dashboard (direct record) uses the same dispatch guard as the tray launcher:
    // it must hold the lifecycle lease through the launch, and never dispatch through an ssh-held port.
    [Theory]
    [InlineData("ws://127.0.0.1:19001", false, 19001, false)]
    [InlineData("ws://localhost:19003", false, 19001, false)]
    [InlineData("ws://127.0.0.1:19001", true, null, false)]
    [InlineData("ws://127.0.0.1:19001", false, 19011, true)]
    [InlineData("wss://direct.example", false, 443, true)]
    public void SavedRowDirectDispatch_HoldsTheLeaseAndRefusesAnSshHeldPort(
        string url, bool leaseHeldElsewhere, int? forwardedPort, bool dispatches)
    {
        var leaseHeld = false;
        var lease = GatewayDashboardLauncher.TryAcquireDirectDispatch(url,
            () =>
            {
                if (leaseHeldElsewhere) return null;
                leaseHeld = true;
                return new LeaseStub(() => leaseHeld = false);
            },
            port => port == forwardedPort || port == forwardedPort + 2);

        Assert.Equal(dispatches, lease is not null);
        Assert.Equal(dispatches, leaseHeld);
        lease?.Dispose();
        Assert.False(leaseHeld);
    }

    // The saved direct row re-reads its record under the lease; any address, token, tunnel or ownership
    // change during the await (or removal) must fail closed.
    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("removed", false)]
    [InlineData("tunnel added", false)]
    [InlineData("url", false)]
    [InlineData("token", false)]
    [InlineData("is local", false)]
    [InlineData("distro", false)]
    [InlineData("package", false)]
    [InlineData("runtime contract", false)]
    [InlineData("tailscale operator", false)]
    [InlineData("legacy distro rename", false)]
    [InlineData("legacy name dropped", false)]
    [InlineData("legacy spacing edit", true)]
    [InlineData("legacy migrated to explicit", true)]
    [InlineData("friendly rename", true)]
    [InlineData("native distro", false)]
    public void SavedRowDirectRecord_LaunchesOnlyWhenUnchangedUnderTheLease(string change, bool launches)
    {
        var clicked = new GatewayRecord
        {
            Id = "gw-1",
            Url = "ws://127.0.0.1:19001",
            SharedGatewayToken = "token-a",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            NativePackageFamilyName = null,
        };
        GatewayRecord? current = change switch
        {
            "removed" => null,
            "tunnel added" => clicked with { SshTunnel = DashboardTunnel },
            "url" => clicked with { Url = "ws://127.0.0.1:19002" },
            "token" => clicked with { SharedGatewayToken = "token-b" },
            "is local" => clicked with { IsLocal = false },
            "distro" => clicked with { SetupManagedDistroName = "OtherDistro" },
            "runtime contract" => clicked with { NativeRuntimeContract = "other-contract" },
            "friendly rename" => clicked with { FriendlyName = "Renamed Gateway" },
            _ => clicked with { },
        };
        // Legacy rows carry their managed distro only in a "Local (<distro>)" display name.
        if (change.StartsWith("legacy", StringComparison.Ordinal))
        {
            clicked = clicked with { SetupManagedDistroName = null, FriendlyName = "Local (OpenClawGateway)" };
            current = clicked with
            {
                FriendlyName = change switch
                {
                    "legacy distro rename" => "Local (OtherDistro)",
                    "legacy spacing edit" => "Local ( OpenClawGateway )",
                    "legacy migrated to explicit" => clicked.FriendlyName,
                    _ => "My Gateway",
                },
                SetupManagedDistroName = change == "legacy migrated to explicit" ? "OpenClawGateway" : null,
            };
        }
        // Native to native: only the package identity differs.
        if (change == "package")
        {
            clicked = clicked with { SetupManagedDistroName = null, NativePackageFamilyName = "OpenClaw.Gateway_4z8rq6x2v1m9t" };
            current = clicked with { NativePackageFamilyName = "Contoso.Gateway_4z8rq6x2v1m9t" };
        }
        // Native records keep the raw distro field even though it never resolves to a WSL owner.
        if (change == "native distro")
        {
            clicked = clicked with { SetupManagedDistroName = null, NativePackageFamilyName = "OpenClaw.Gateway_4z8rq6x2v1m9t" };
            current = clicked with { SetupManagedDistroName = "OtherDistro" };
        }
        // Same effective (absent) token, so only the operator mode differs.
        if (change == "tailscale operator")
        {
            clicked = clicked with { SharedGatewayToken = null };
            current = clicked with { OperatorAuthentication = OperatorAuthenticationMode.PersonalTailscale };
        }

        Assert.Equal(launches, GatewayDashboardLauncher.IsUnchangedDirectRecord(clicked, current));
    }

    [Fact]
    public async Task VerifiedForwardDispatch_HoldsTheLifecycleLeaseUntilTheBrowserLaunchReturns()
    {
        var steps = new List<string>();
        var profile = new DashboardProfile();
        var launcher = ForwardLauncher("ws://localhost:19001", steps, forwardOwned: true, () => { }, profile: profile);

        Assert.True(await launcher.OpenAsync());
        Assert.Contains("browser", steps);
        Assert.DoesNotContain("browser-unleased", steps);
        Assert.False(profile.DispatchLeaseHeld);
    }

    // Saved Gateways > Open Dashboard is bound to the clicked profile; background adoption that changes the
    // active profile before or during the open must not redirect the click (and its token) to another one.
    [Theory]
    [InlineData("before open")]
    [InlineData("during forward wait")]
    public async Task ExpectedProfile_FailsClosedWhenAnotherProfileBecomesActive(string when)
    {
        var profileB = SshProfile with { Id = "profile-b", SshTunnel = ProfileBTunnel };
        GatewayRecord? active = when == "before open" ? profileB : SshProfile;
        var launches = 0;
        var failures = 0;
        var launcher = new GatewayDashboardLauncher(() => true,
            () => throw new InvalidOperationException("The snapshot target replaces separate credential reads"),
            _ => { launches++; return Task.FromResult(true); },
            () => failures++,
            waitForOwnedForward: (_, _) => { active = profileB; return Task.FromResult<long?>(7); },
            isForwardStillOwned: (_, _) => true,
            resolveTarget: () => GatewayDashboardLauncher.ResolveTarget(active, null, CredentialFor));

        Assert.False(await launcher.OpenAsync(expectedProfileId: SshProfile.Id));
        Assert.Equal((0, 1), (launches, failures));

        active = SshProfile;
        Assert.True(await new GatewayDashboardLauncher(() => true, () => null,
            _ => { launches++; return Task.FromResult(true); }, () => failures++,
            waitForOwnedForward: (_, _) => Task.FromResult<long?>(7),
            isForwardStillOwned: (_, _) => true,
            resolveTarget: () => GatewayDashboardLauncher.ResolveTarget(active, null, CredentialFor))
            .OpenAsync(expectedProfileId: SshProfile.Id));
        Assert.Equal((1, 1), (launches, failures));
    }

    private sealed class LeaseStub(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    [Fact]
    public void EndpointBinding_ExcludesRotatingTokensButIncludesSshRealm()
    {
        var original = Gateway with { SshTunnel = new("user", "ssh.example", 18789, 19001) };
        var binding = GatewayDashboardBinding.Capture(original);
        Assert.Equal(binding, GatewayDashboardBinding.Capture(original with { SharedGatewayToken = "rotated" }));
        Assert.NotEqual(binding, GatewayDashboardBinding.Capture(
            original with { SshTunnel = original.SshTunnel! with { Host = "other.example" } }));
    }

    [Fact]
    public async Task CancelledDispatchGate_PropagatesWithoutLaunchingOrReportingFailure()
    {
        var launches = 0;
        var failures = 0;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var launcher = new GatewayDashboardLauncher(() => true,
            () => new(Gateway.Url, "synthetic", false, CredentialResolver.SourceSharedGatewayToken),
            _ => { launches++; return Task.FromResult(true); }, () => failures++);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            launcher.OpenAsync("channels", () => cts.Token.ThrowIfCancellationRequested()));
        Assert.Equal(0, launches);
        Assert.Equal(0, failures);
    }

    [Fact]
    public async Task ExplicitDashboardRetry_KeepsRequestedPathAndClearsFailureOnlyAfterOpen()
    {
        var urls = new List<string>();
        var failures = 0;
        var opened = 0;
        var launcher = new GatewayDashboardLauncher(() => true,
            () => new(Gateway.Url, "synthetic", false, CredentialResolver.SourceSharedGatewayToken),
            url => { urls.Add(url); return Task.FromResult(urls.Count == 2); },
            () => failures++, () => opened++);
        Assert.False(await launcher.OpenAsync("channels"));
        Assert.Equal(0, opened);
        Assert.Single(urls);
        Assert.True(await launcher.OpenAsync("channels"));
        Assert.Equal(urls[0], urls[1]);
        Assert.Equal(1, failures);
        Assert.Equal(1, opened);
    }

    [Fact]
    public async Task SetupChannelDashboardFailureRetainsReceiptForExplicitRetry()
    {
        using var directory = new TempDirectory();
        var store = new SetupDashboardHandoffStore(directory.Path);
        var completion = new SetupNativeCompletion(Receipt(),
            new(SetupNativeDestination.Channels, "agent:agent-a:main"));
        var handle = store.Issue(completion);
        var browserCalls = 0;
        var launcher = new SetupNativeHandoffLauncher(() => Gateway,
            (_, _) => Task.FromResult(new SetupVerifiedNativeRoute(Receipt(), completion.Target.SessionKey)),
            async (_, _) =>
            {
                var dashboard = new GatewayDashboardLauncher(() => true,
                    () => new(Gateway.Url, "synthetic", false, CredentialResolver.SourceSharedGatewayToken),
                    _ => Task.FromResult(++browserCalls > 1), () => { });
                if (!await dashboard.OpenAsync("channels", () => { }))
                    throw new IOException("Synthetic browser dispatch failure");
            }, _ => { });

        Assert.False(await launcher.OpenAsync(store, handle));
        Assert.Equal(SetupHandoffAcquisitionStatus.RetryRequired, store.Acquire(handle).Status);
        Assert.True(await launcher.OpenAsync(store, handle, explicitRetry: true));
        Assert.Equal(2, browserCalls);
        Assert.Equal(SetupHandoffAcquisitionStatus.Invalid, store.Acquire(handle, explicitRetry: true).Status);
    }

    private sealed class StartupClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 9, 25, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
