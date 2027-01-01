using System;
using System.Collections.Generic;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenClawTray.Services;
using Xunit;

namespace OpenClaw.Tray.Tests;

[SupportedOSPlatform("windows")]
public class ActivationRouterTests
{
    private const string Scheme = "openclaw";
    private const string ActivationWaitTimeoutVariable = "OPENCLAW_TRAY_TEST_ACTIVATION_WAIT_SECONDS";
    // Bounds stop/drain waits; a hung drain still fails, but loaded runners get scheduling headroom.
    private static readonly TimeSpan ActivationWaitTimeout =
        int.TryParse(Environment.GetEnvironmentVariable(ActivationWaitTimeoutVariable), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(10);
    // Holds the receiver's accept after the sender writes; stays well inside the sender's receive budget.
    private static readonly TimeSpan SenderHoldObservation = TimeSpan.FromMilliseconds(200);
    // Lets a held receiver outlast the sender quickly; the receiver is released only after the timeout.
    private static readonly TimeSpan ShortReceiveTimeout = TimeSpan.FromMilliseconds(300);

    private static string UniquePipeName() =>
        DeepLinkSecurityPolicy.BuildPipeName(Guid.NewGuid().ToString("N"), "test-user", 0);

    private static ActivationRouter CreateRouter() => new(Scheme, UniquePipeName());

    [Fact]
    public async Task MigrationShutdown_UsesCurrentUserIpcWithoutCreatingADeepLinkRoute()
    {
        var name = UniquePipeName();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var listener = new ActivationRouter(Scheme, name, () => requested.TrySetResult());
        await using var sender = new ActivationRouter(Scheme, name);
        var sink = new FakeSink();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await listener.StartForwardedActivationListenerAsync(sink, timeout.Token);
        Assert.True(await sender.RequestMigrationShutdownAsync(timeout.Token));
        await requested.Task.WaitAsync(timeout.Token);
        Assert.Empty(sink.Dispatched);
        Assert.IsType<ActivationPlan.Ignore>(listener.PlanLaunch(Input(
            protocolUri: "openclaw://migration-shutdown")));
    }

    [Fact]
    public async Task MigrationShutdown_SenderKeepsRequestUntilReceiverAcceptsIt()
    {
        var name = UniquePipeName();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAccept = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var listener = new ActivationRouter(Scheme, name, () => requested.TrySetResult())
        {
            BeforeAcceptForTest = token => releaseAccept.Task.WaitAsync(token),
        };
        await using var sender = new ActivationRouter(Scheme, name)
        {
            AfterMigrationShutdownWrittenForTest = () => written.TrySetResult(),
        };
        using var timeout = new CancellationTokenSource(ActivationWaitTimeout);
        await listener.StartForwardedActivationListenerAsync(new FakeSink(), timeout.Token);

        // A client can connect before the receiver accepts. A sender that closes in that window
        // makes the accept fail with ERROR_NO_DATA and the request is lost.
        var send = sender.RequestMigrationShutdownAsync(timeout.Token);
        await written.Task.WaitAsync(timeout.Token);
        // test-timing-exception: proving the sender stays connected needs a bounded window without completion.
        await Task.WhenAny(send, Task.Delay(SenderHoldObservation, timeout.Token));
        Assert.False(send.IsCompleted, "The sender finished before the receiver accepted its request.");
        releaseAccept.TrySetResult();

        Assert.True(await send);
        await requested.Task.WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task MigrationShutdown_TimedOutRequestIsWithdrawnBeforeTheReceiverAccepts()
    {
        var name = UniquePipeName();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAccept = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var listener = new ActivationRouter(Scheme, name, () => requested.TrySetResult())
        {
            BeforeAcceptForTest = token => releaseAccept.Task.WaitAsync(token),
        };
        await using var sender = new ActivationRouter(Scheme, name)
        {
            MigrationShutdownReceiveTimeout = ShortReceiveTimeout,
            AfterMigrationShutdownWrittenForTest = () => written.TrySetResult(),
        };
        var sink = new SignalingSink();
        using var timeout = new CancellationTokenSource(ActivationWaitTimeout);
        await listener.StartForwardedActivationListenerAsync(sink, timeout.Token);

        Assert.False(await sender.RequestMigrationShutdownAsync(timeout.Token));
        Assert.True(written.Task.IsCompleted, "The request timed out before it was written.");
        releaseAccept.TrySetResult();

        // The receiver handles one client at a time, so a later activation arriving first proves
        // the timed-out request was not delivered behind the manual-close fallback.
        Assert.True(await ForwardWithRetryAsync(sender, "openclaw://settings", timeout.Token));
        Assert.IsType<ActivationRoute.OpenHub>(await sink.Dispatched.Task.WaitAsync(timeout.Token));
        Assert.False(requested.Task.IsCompleted);
    }

    [Fact]
    public async Task MigrationShutdown_MissingListenerReturnsManualFallback()
    {
        await using var sender = CreateRouter();
        Assert.False(await sender.RequestMigrationShutdownAsync(CancellationToken.None));
    }

    [Fact]
    public async Task MigrationShutdown_DisabledReceiverDoesNotDisruptSubsequentActivation()
    {
        var name = UniquePipeName();
        await using var listener = new ActivationRouter(Scheme, name);
        await using var sender = new ActivationRouter(Scheme, name);
        var sink = new FakeSink();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await listener.StartForwardedActivationListenerAsync(sink, timeout.Token);
        Assert.True(await sender.RequestMigrationShutdownAsync(timeout.Token));
        Assert.True(await ForwardWithRetryAsync(sender, "openclaw://settings", timeout.Token));
        while (sink.Dispatched.Count == 0)
            await Task.Delay(10, timeout.Token);
        Assert.IsType<ActivationRoute.OpenHub>(Assert.Single(sink.Dispatched));
    }

    [Fact]
    public async Task StartForwardedActivationListenerAsync_CreatesPipeBeforeReturning()
    {
        var name = UniquePipeName();
        var releaseAccept = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var listener = new ActivationRouter(Scheme, name)
        {
            BeforeAcceptForTest = token => releaseAccept.Task.WaitAsync(token),
        };
        var sink = new SignalingSink();
        using var timeout = new CancellationTokenSource(ActivationWaitTimeout);

        await listener.StartForwardedActivationListenerAsync(sink, timeout.Token);

        using (var client = new NamedPipeClientStream(
            ".",
            name,
            PipeDirection.Out,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await client.ConnectAsync(0, timeout.Token);
            await client.WriteAsync(Encoding.UTF8.GetBytes($"{Scheme}://settings"), timeout.Token);
            await client.FlushAsync(timeout.Token);
            releaseAccept.TrySetResult();
            client.WaitForPipeDrain();
        }

        var hub = Assert.IsType<ActivationRoute.OpenHub>(await sink.Dispatched.Task.WaitAsync(timeout.Token));
        Assert.Equal("settings", hub.Page);
    }

    [Fact]
    public async Task StartForwardedActivationListenerAsync_ReturnsWithoutBlockingWhenPipeCreationFails()
    {
        var name = UniquePipeName();
        using var occupied = new NamedPipeServerStream(
            name,
            PipeDirection.In,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            inBufferSize: DeepLinkSecurityPolicy.MaxIpcMessageBytes,
            outBufferSize: 0);
        await using var listener = new ActivationRouter(Scheme, name);
        using var timeout = new CancellationTokenSource(ActivationWaitTimeout);

        await listener.StartForwardedActivationListenerAsync(new FakeSink(), CancellationToken.None)
            .WaitAsync(timeout.Token);
        await listener.StopAsync().WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task StartForwardedActivationListenerAsync_PreCanceledTokenDoesNotStartListener()
    {
        var name = UniquePipeName();
        await using var listener = new ActivationRouter(Scheme, name);
        var sink = new SignalingSink();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        using var timeout = new CancellationTokenSource(ActivationWaitTimeout);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => listener.StartForwardedActivationListenerAsync(sink, canceled.Token));

        await listener.StartForwardedActivationListenerAsync(sink, timeout.Token);
        await listener.StartForwardedActivationListenerAsync(sink, timeout.Token);

        using (var client = new NamedPipeClientStream(
            ".",
            name,
            PipeDirection.Out,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await client.ConnectAsync(0, timeout.Token);
            await client.WriteAsync(Encoding.UTF8.GetBytes($"{Scheme}://settings"), timeout.Token);
            await client.FlushAsync(timeout.Token);
            client.WaitForPipeDrain();
        }

        var hub = Assert.IsType<ActivationRoute.OpenHub>(await sink.Dispatched.Task.WaitAsync(timeout.Token));
        Assert.Equal("settings", hub.Page);
    }

    private sealed class FakeSink : IActivationPlanSink
    {
        public List<ActivationRoute> Dispatched { get; } = new();
        public List<ActivationConfirmation> Confirmations { get; } = new();
        public bool ConfirmResult { get; set; } = true;

        public Task DispatchAsync(ActivationRoute route, CancellationToken cancellationToken)
        {
            Dispatched.Add(route);
            return Task.CompletedTask;
        }

        public Task<bool> ConfirmAsync(ActivationConfirmation confirmation, CancellationToken cancellationToken)
        {
            Confirmations.Add(confirmation);
            return Task.FromResult(ConfirmResult);
        }
    }

    private sealed class SignalingSink : IActivationPlanSink
    {
        public TaskCompletionSource<ActivationRoute> Dispatched { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task DispatchAsync(ActivationRoute route, CancellationToken cancellationToken)
        {
            Dispatched.TrySetResult(route);
            return Task.CompletedTask;
        }

        public Task<bool> ConfirmAsync(ActivationConfirmation confirmation, CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    private sealed class BlockingConfirmationSink : IActivationPlanSink
    {
        private readonly TaskCompletionSource<bool> _releaseConfirmation =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> ConfirmationStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<ActivationRoute> Dispatched { get; } = new();

        public Task DispatchAsync(ActivationRoute route, CancellationToken cancellationToken)
        {
            Dispatched.Add(route);
            return Task.CompletedTask;
        }

        public Task<bool> ConfirmAsync(
            ActivationConfirmation confirmation,
            CancellationToken cancellationToken)
        {
            ConfirmationStarted.TrySetResult(true);
            return _releaseConfirmation.Task.WaitAsync(cancellationToken);
        }

        public void ReleaseConfirmation(bool result) => _releaseConfirmation.TrySetResult(result);
    }

    private static LaunchActivationInput Input(
        string? protocolUri = null,
        IReadOnlyList<string>? args = null,
        string? postSetupLaunch = null,
        bool setupShown = false,
        LaunchActivationKind kind = LaunchActivationKind.Launch) =>
        new(protocolUri, args ?? Array.Empty<string>(), postSetupLaunch, setupShown, kind);

    #region PlanLaunch precedence

    [Theory]
    [InlineData(false, null, null, null, true, null)]
    [InlineData(true, null, null, null, false, null)]
    [InlineData(false, "--background", null, null, false, null)]
    [InlineData(true, "--background", null, null, false, null)]
    [InlineData(false, "--post-setup-restart", null, null, false, null)]
    [InlineData(false, "--post-setup-restart", null, "chat", true, "chat")]
    [InlineData(false, "--background", "openclaw://settings", null, true, "settings")]
    [InlineData(true, null, "openclaw://settings", null, true, "settings")]
    [InlineData(true, "openclaw://chat", null, null, true, "chat")]
    public async Task InitialAndSecondaryLaunches_PreserveStartupKindAndExplicitIntent(
        bool startupTask, string? argument, string? protocolUri, string? postSetupLaunch,
        bool shouldDispatch, string? expectedPage)
    {
        var name = UniquePipeName();
        await using var listener = new ActivationRouter(Scheme, name);
        await using var sender = new ActivationRouter(Scheme, name);
        var initialSink = new FakeSink();
        var secondarySink = new FakeSink();
        var input = Input(
            args: argument is null ? ["app.exe"] : ["app.exe", argument],
            protocolUri: protocolUri, postSetupLaunch: postSetupLaunch,
            kind: startupTask ? LaunchActivationKind.StartupTask :
                protocolUri is not null ? LaunchActivationKind.Protocol : LaunchActivationKind.Launch);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Assert.Equal(shouldDispatch, await sender.DispatchPlanAsync(
            sender.PlanLaunch(input), initialSink, timeout.Token));
        await listener.StartForwardedActivationListenerAsync(secondarySink, timeout.Token);
        Assert.Equal(shouldDispatch, await sender.ForwardLaunchToPrimaryAsync(input, timeout.Token));
        if (shouldDispatch)
        {
            while (secondarySink.Dispatched.Count == 0)
                await Task.Delay(10, timeout.Token);
            Assert.Equal(expectedPage, Assert.IsType<ActivationRoute.OpenHub>(Assert.Single(initialSink.Dispatched)).Page);
            Assert.Equal(expectedPage, Assert.IsType<ActivationRoute.OpenHub>(Assert.Single(secondarySink.Dispatched)).Page);
        }
        else
        {
            Assert.Empty(initialSink.Dispatched);
            Assert.Empty(secondarySink.Dispatched);
        }
    }

    [Fact]
    public async Task NativeSetupRestart_UsesTheSameReceiptForInitialAndSecondaryLaunch()
    {
        var name = UniquePipeName();
        await using var listener = new ActivationRouter(Scheme, name);
        await using var sender = new ActivationRouter(Scheme, name);
        var handle = "ai-v3:" + new string('a', 64);
        var input = Input(args: ["app.exe", "--post-setup-restart"], postSetupLaunch: handle,
            kind: LaunchActivationKind.StartupTask);
        var initial = Assert.IsType<ActivationRoute.CompleteAiSetup>(
            Assert.IsType<ActivationPlan.Dispatch>(sender.PlanLaunch(input)).Route);
        Assert.Equal(handle, initial.Handle);
        var sink = new FakeSink();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await listener.StartForwardedActivationListenerAsync(sink, timeout.Token);
        Assert.True(await sender.ForwardLaunchToPrimaryAsync(input, timeout.Token));
        while (sink.Dispatched.Count == 0)
            await Task.Delay(10, timeout.Token);
        Assert.Equal(handle, Assert.IsType<ActivationRoute.CompleteAiSetup>(Assert.Single(sink.Dispatched)).Handle);
        var setupShown = input with { SetupShownDuringStartup = true };
        Assert.IsType<ActivationPlan.Ignore>(sender.PlanLaunch(setupShown));
        Assert.False(await sender.ForwardLaunchToPrimaryAsync(setupShown, timeout.Token));
    }

    [Fact]
    public void NativeActivationAdapter_PreservesStartupKindForBothEntryPaths()
    {
        // retirement_condition: replace with packaged activation tests when the native adapter is executable here.
        var app = System.IO.File.ReadAllText(System.IO.Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI", "App.xaml.cs"));
        Assert.Contains("ExtendedActivationKind.StartupTask => LaunchActivationKind.StartupTask", app);
        Assert.Contains("Kind: activation.Kind), CancellationToken.None)", app);
        Assert.Contains("setupShownDuringStartup,\n            activation.Kind)", app.Replace("\r\n", "\n"));
    }

    [Fact]
    public void PlanLaunch_ProtocolUriTakesPrecedenceOverCommandLineAndPostSetup()
    {
        var router = CreateRouter();
        var plan = router.PlanLaunch(Input(
            protocolUri: $"{Scheme}://settings",
            args: new[] { "app.exe", $"{Scheme}://dashboard" },
            postSetupLaunch: "chat"));

        var dispatch = Assert.IsType<ActivationPlan.Dispatch>(plan);
        Assert.IsType<ActivationRoute.OpenHub>(dispatch.Route);
        Assert.Equal("settings", ((ActivationRoute.OpenHub)dispatch.Route).Page);
    }

    [Fact]
    public void PlanLaunch_CommandLineArgUsedWhenNoProtocolUri()
    {
        var router = CreateRouter();
        var plan = router.PlanLaunch(Input(
            args: new[] { "app.exe", $"{Scheme}://dashboard" },
            postSetupLaunch: "chat"));

        var dispatch = Assert.IsType<ActivationPlan.Dispatch>(plan);
        Assert.IsType<ActivationRoute.OpenDashboard>(dispatch.Route);
    }

    [Fact]
    public void PlanLaunch_IgnoresNonDeepLinkCommandLineArg()
    {
        var router = CreateRouter();
        var plan = router.PlanLaunch(Input(
            args: new[] { "app.exe", "--post-setup-restart" },
            postSetupLaunch: "chat"));

        var dispatch = Assert.IsType<ActivationPlan.Dispatch>(plan);
        var route = Assert.IsType<ActivationRoute.OpenHub>(dispatch.Route);
        Assert.Equal("chat", route.Page);
    }

    [Fact]
    public void PlanLaunch_PostSetupChatFallback_WhenNoOtherCandidate()
    {
        var router = CreateRouter();
        var plan = router.PlanLaunch(Input(postSetupLaunch: "chat"));

        var dispatch = Assert.IsType<ActivationPlan.Dispatch>(plan);
        var route = Assert.IsType<ActivationRoute.OpenHub>(dispatch.Route);
        Assert.Equal("chat", route.Page);
    }

    [Theory]
    [InlineData("settings", "settings")]
    [InlineData("SETTINGS", "settings")]
    [InlineData("connection", "connection")]
    [InlineData("CONNECTION", "connection")]
    public void PlanLaunch_PostSetupWithoutGateway_OpensSettings(string target, string page)
    {
        var plan = CreateRouter().PlanLaunch(Input(postSetupLaunch: target));
        var dispatch = Assert.IsType<ActivationPlan.Dispatch>(plan);
        Assert.Equal(page, Assert.IsType<ActivationRoute.OpenHub>(dispatch.Route).Page);
    }

    [Fact]
    public void PlanLaunch_UnknownPostSetupTarget_IsNotAnActivation()
    {
        Assert.IsType<ActivationPlan.Ignore>(
            CreateRouter().PlanLaunch(Input(postSetupLaunch: "browser")));
    }

    [Fact]
    public void PlanLaunch_OpensWorkspace_WhenNoCandidatePresent()
    {
        var router = CreateRouter();
        var plan = router.PlanLaunch(Input());
        var dispatch = Assert.IsType<ActivationPlan.Dispatch>(plan);
        Assert.IsType<ActivationRoute.OpenHub>(dispatch.Route);
    }

    [Theory]
    [InlineData("--background")]
    [InlineData("--post-setup-restart")]
    public void PlanLaunch_BackgroundAndRestartRemainQuiet(string argument)
    {
        var plan = CreateRouter().PlanLaunch(Input(args: new[] { "app.exe", argument }));
        Assert.IsType<ActivationPlan.Ignore>(plan);
    }

    [Fact]
    public void PlanLaunch_ReturnsIgnore_WhenSetupShownDuringStartup_EvenWithCandidate()
    {
        var router = CreateRouter();
        var plan = router.PlanLaunch(Input(protocolUri: $"{Scheme}://settings", setupShown: true));
        Assert.IsType<ActivationPlan.Ignore>(plan);
    }

    [Fact]
    public void PlanLaunch_InvalidUri_ReturnsIgnore()
    {
        var router = CreateRouter();
        var plan = router.PlanLaunch(Input(protocolUri: "not-a-uri"));
        Assert.IsType<ActivationPlan.Ignore>(plan);
    }

    [Fact]
    public void PlanLaunch_StateChangingRoute_ReturnsConfirmWithRedactedPrompt()
    {
        var router = CreateRouter();
        var plan = router.PlanLaunch(Input(protocolUri: $"{Scheme}://agent?message=secret-value"));

        var confirm = Assert.IsType<ActivationPlan.Confirm>(plan);
        Assert.IsType<ActivationRoute.SendMessage>(confirm.Route);
        Assert.Equal("send a message to the agent", confirm.Prompt.ActionDisplayName);
        Assert.DoesNotContain("secret-value", confirm.Prompt.RedactedInput);
    }

    #endregion

    #region PlanToast

    [Fact]
    public void PlanToast_OpenChat_CarriesSessionKey()
    {
        var router = CreateRouter();
        var plan = router.PlanToast("action=open_chat;sessionKey=abc123");
        var dispatch = Assert.IsType<ActivationPlan.Dispatch>(plan);
        var route = Assert.IsType<ActivationRoute.OpenChat>(dispatch.Route);
        Assert.Equal("abc123", route.SessionKey);
    }

    [Fact]
    public void PlanToast_OpenUrl_CarriesUrl()
    {
        var router = CreateRouter();
        var plan = router.PlanToast("action=open_url;url=https://example.com");
        var dispatch = Assert.IsType<ActivationPlan.Dispatch>(plan);
        var route = Assert.IsType<ActivationRoute.OpenUrl>(dispatch.Route);
        Assert.Equal("https://example.com", route.Uri);
    }

    [Fact]
    public void PlanToast_UnknownAction_ReturnsIgnore()
    {
        var router = CreateRouter();
        var plan = router.PlanToast("action=not_a_real_action");
        Assert.IsType<ActivationPlan.Ignore>(plan);
    }

    [Fact]
    public void PlanToast_NullArgument_ReturnsIgnore()
    {
        var router = CreateRouter();
        var plan = router.PlanToast(null);
        Assert.IsType<ActivationPlan.Ignore>(plan);
    }

    #endregion

    #region DispatchPlanAsync

    [Fact]
    public async Task DispatchPlanAsync_Dispatch_CallsSinkDispatchOnly()
    {
        var router = CreateRouter();
        var sink = new FakeSink();
        var route = new ActivationRoute.OpenSetup();

        var applied = await router.DispatchPlanAsync(new ActivationPlan.Dispatch(route), sink, CancellationToken.None);

        Assert.True(applied);
        Assert.Single(sink.Dispatched);
        Assert.Empty(sink.Confirmations);
    }

    [Fact]
    public async Task DispatchPlanAsync_ConfirmAllowed_DispatchesAfterConfirmation()
    {
        var router = CreateRouter();
        var sink = new FakeSink { ConfirmResult = true };
        var route = new ActivationRoute.RestartSshTunnel();
        var prompt = new ActivationConfirmation("restart the SSH tunnel", "redacted");

        var applied = await router.DispatchPlanAsync(new ActivationPlan.Confirm(route, prompt), sink, CancellationToken.None);

        Assert.True(applied);
        Assert.Single(sink.Confirmations);
        Assert.Single(sink.Dispatched);
    }

    [Fact]
    public async Task DispatchPlanAsync_ConfirmDenied_NeverDispatches()
    {
        var router = CreateRouter();
        var sink = new FakeSink { ConfirmResult = false };
        var route = new ActivationRoute.RestartSshTunnel();
        var prompt = new ActivationConfirmation("restart the SSH tunnel", "redacted");

        var applied = await router.DispatchPlanAsync(new ActivationPlan.Confirm(route, prompt), sink, CancellationToken.None);

        Assert.False(applied);
        Assert.Single(sink.Confirmations);
        Assert.Empty(sink.Dispatched);
    }

    [Fact]
    public async Task DispatchPlanAsync_Ignore_NeverDispatchesOrConfirms()
    {
        var router = CreateRouter();
        var sink = new FakeSink();

        var applied = await router.DispatchPlanAsync(new ActivationPlan.Ignore(), sink, CancellationToken.None);

        Assert.False(applied);
        Assert.Empty(sink.Dispatched);
        Assert.Empty(sink.Confirmations);
    }

    [Fact]
    public async Task DispatchPlanAsync_AfterStop_IsRejectedWithoutCallingSink()
    {
        var router = CreateRouter();
        var sink = new FakeSink();
        await router.StopAsync();

        var applied = await router.DispatchPlanAsync(
            new ActivationPlan.Dispatch(new ActivationRoute.OpenSetup()),
            sink,
            CancellationToken.None);

        Assert.False(applied);
        Assert.Empty(sink.Dispatched);
        Assert.Empty(sink.Confirmations);
    }

    [Fact]
    public async Task StopAsync_CancelsAndDrainsInFlightDirectConfirmation()
    {
        var router = CreateRouter();
        var sink = new BlockingConfirmationSink();
        var dispatchTask = router.DispatchPlanAsync(
            new ActivationPlan.Confirm(
                new ActivationRoute.RestartSshTunnel(),
                new ActivationConfirmation("restart the SSH tunnel", "redacted")),
            sink,
            CancellationToken.None);
        await sink.ConfirmationStarted.Task.WaitAsync(ActivationWaitTimeout);

        await router.StopAsync().WaitAsync(ActivationWaitTimeout);

        Assert.True(dispatchTask.IsCompleted);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await dispatchTask);
        sink.ReleaseConfirmation(true);
        Assert.Empty(sink.Dispatched);
    }

    #endregion

    #region Forwarded activation IPC

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForwardedLaunch_IsDispatchedWhileStartupUpdateCheckIsPending(bool deepLink)
    {
        var pipeName = UniquePipeName();
        await using var listener = new ActivationRouter(Scheme, pipeName);
        await using var forwarder = new ActivationRouter(Scheme, pipeName);
        var sink = new SignalingSink();
        var releaseUpdate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await listener.StartForwardedActivationListenerAsync(sink, timeout.Token);
        var update = listener.CheckOrdinaryStartupUpdateAsync(Input(args: ["app.exe"]), () => releaseUpdate.Task);
        try
        {
            Assert.False(update.IsCompleted);
            var input = deepLink
                ? Input(protocolUri: "openclaw://settings")
                : Input(args: ["app.exe"]);
            Assert.True(await forwarder.ForwardLaunchToPrimaryAsync(input, timeout.Token));
            var route = await sink.Dispatched.Task.WaitAsync(timeout.Token);
            var hub = Assert.IsType<ActivationRoute.OpenHub>(route);
            Assert.Equal(deepLink ? "settings" : null, hub.Page);
            Assert.False(update.IsCompleted);
        }
        finally
        {
            releaseUpdate.TrySetResult(true);
            await update;
        }
    }

    [Fact]
    public async Task ForwardThenListen_DispatchesRouteFromForwardedDeepLink()
    {
        var pipeName = UniquePipeName();
        await using var listener = new ActivationRouter(Scheme, pipeName);
        var forwarder = new ActivationRouter(Scheme, pipeName);
        var sink = new FakeSink();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await listener.StartForwardedActivationListenerAsync(sink, cts.Token);

        var sent = false;
        for (var attempt = 0; attempt < 20 && !sent; attempt++)
        {
            sent = await forwarder.ForwardToPrimaryAsync($"{Scheme}://settings", cts.Token);
            if (!sent)
                await Task.Delay(50, cts.Token);
        }

        Assert.True(sent);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.Dispatched.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(25, cts.Token);

        var route = Assert.Single(sink.Dispatched);
        var hub = Assert.IsType<ActivationRoute.OpenHub>(route);
        Assert.Equal("settings", hub.Page);
    }

    [Fact]
    public async Task ForwardLaunchToPrimaryAsync_NoArgumentLaunch_DispatchesDefaultHub()
    {
        var pipeName = UniquePipeName();
        await using var listener = new ActivationRouter(Scheme, pipeName);
        var forwarder = new ActivationRouter(Scheme, pipeName);
        var sink = new FakeSink();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await listener.StartForwardedActivationListenerAsync(sink, cts.Token);

        Assert.True(await forwarder.ForwardLaunchToPrimaryAsync(
            Input(args: new[] { "app.exe" }),
            cts.Token));

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.Dispatched.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(25, cts.Token);

        var route = Assert.Single(sink.Dispatched);
        var hub = Assert.IsType<ActivationRoute.OpenHub>(route);
        Assert.Null(hub.Page);
    }

    [Fact]
    public async Task ForwardLaunchToPrimaryAsync_ListenerStartsLate_RetriesAndDispatchesDefaultHub()
    {
        var pipeName = UniquePipeName();
        await using var listener = new ActivationRouter(Scheme, pipeName);
        var forwarder = new ActivationRouter(Scheme, pipeName);
        var sink = new FakeSink();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var forwardTask = forwarder.ForwardLaunchToPrimaryAsync(
            Input(args: new[] { "app.exe" }),
            cts.Token);
        await Task.Delay(1200, cts.Token);
        await listener.StartForwardedActivationListenerAsync(sink, cts.Token);

        Assert.True(await forwardTask);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.Dispatched.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(25, cts.Token);

        var route = Assert.Single(sink.Dispatched);
        var hub = Assert.IsType<ActivationRoute.OpenHub>(route);
        Assert.Null(hub.Page);
    }

    [Fact]
    public async Task ForwardLaunchToPrimaryAsync_UnknownArgument_DoesNotDispatch()
    {
        var pipeName = UniquePipeName();
        await using var listener = new ActivationRouter(Scheme, pipeName);
        var forwarder = new ActivationRouter(Scheme, pipeName);
        var sink = new FakeSink();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await listener.StartForwardedActivationListenerAsync(sink, cts.Token);

        var sent = await forwarder.ForwardLaunchToPrimaryAsync(
            Input(args: new[] { "app.exe", "--unknown" }),
            cts.Token);

        Assert.False(sent);
        Assert.Empty(sink.Dispatched);
    }

    [Fact]
    public async Task ForwardToPrimaryAsync_RejectsInvalidUriBeforeConnecting()
    {
        var forwarder = CreateRouter();
        var result = await forwarder.ForwardToPrimaryAsync("not-a-valid-uri", CancellationToken.None);
        Assert.False(result);
    }

    [Fact]
    public async Task ForwardToPrimaryAsync_RejectsOversizedPayloadBeforeConnecting()
    {
        var forwarder = CreateRouter();
        var oversized = $"{Scheme}://send?message=" + new string('a', 9000);
        var result = await forwarder.ForwardToPrimaryAsync(oversized, CancellationToken.None);
        Assert.False(result);
    }

    [Fact]
    public async Task StopAsync_IsIdempotent()
    {
        var router = CreateRouter();
        var sink = new FakeSink();
        using var cts = new CancellationTokenSource();
        await router.StartForwardedActivationListenerAsync(sink, cts.Token);

        await router.StopAsync();
        await router.StopAsync();
    }

    [Fact]
    public async Task Listener_AcceptsNextForwardWhileConfirmationIsPending()
    {
        var pipeName = UniquePipeName();
        await using var listener = new ActivationRouter(Scheme, pipeName);
        var forwarder = new ActivationRouter(Scheme, pipeName);
        var sink = new BlockingConfirmationSink();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await listener.StartForwardedActivationListenerAsync(sink, cts.Token);

        Assert.True(await ForwardWithRetryAsync(
            forwarder,
            $"{Scheme}://agent?message=hello",
            cts.Token));
        await sink.ConfirmationStarted.Task.WaitAsync(cts.Token);

        Assert.True(await ForwardWithRetryAsync(
            forwarder,
            $"{Scheme}://settings",
            cts.Token));

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!sink.Dispatched.Exists(route => route is ActivationRoute.OpenHub { Page: "settings" }) &&
               DateTime.UtcNow < deadline)
        {
            await Task.Delay(25, cts.Token);
        }

        Assert.Contains(sink.Dispatched, route => route is ActivationRoute.OpenHub { Page: "settings" });
        sink.ReleaseConfirmation(false);
    }

    [Fact]
    public async Task StopAsync_CancelsPendingConfirmationAndPreventsLateDispatch()
    {
        var pipeName = UniquePipeName();
        var listener = new ActivationRouter(Scheme, pipeName);
        var forwarder = new ActivationRouter(Scheme, pipeName);
        var sink = new BlockingConfirmationSink();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            // The listener gets a timer-free token so only StopAsync can cancel the pending
            // confirmation; the test's own 10 s timer must not mask a shutdown bug.
            await listener.StartForwardedActivationListenerAsync(sink, CancellationToken.None);

            Assert.True(await ForwardWithRetryAsync(
                forwarder,
                $"{Scheme}://agent?message=hello",
                cts.Token));
            await sink.ConfirmationStarted.Task.WaitAsync(cts.Token);

            await listener.StopAsync().WaitAsync(ActivationWaitTimeout);

            sink.ReleaseConfirmation(true);
            Assert.DoesNotContain(sink.Dispatched, route => route is ActivationRoute.SendMessage);
        }
        finally
        {
            // Unblock a confirmation that ignored cancellation, then bound the dispose: a plain
            // dispose awaits the same stop task, so a shutdown bug would hang instead of fail.
            sink.ReleaseConfirmation(false);
            await listener.DisposeAsync().AsTask().WaitAsync(ActivationWaitTimeout);
        }
    }

    private static async Task<bool> ForwardWithRetryAsync(
        ActivationRouter forwarder,
        string uri,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (await forwarder.ForwardToPrimaryAsync(uri, cancellationToken))
                return true;
            await Task.Delay(50, cancellationToken);
        }

        return false;
    }

    #endregion
}
