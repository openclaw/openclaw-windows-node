using OpenClaw.Connection;
using OpenClaw.Connection.LocalAi;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;
using OpenClawTray.Presentation;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace OpenClaw.Tray.Tests.Presentation;

public sealed class LocalAiPageViewModelTests
{
    [Theory]
    [InlineData(null, "wss://user:synthetic-password@gateway.example:18789/proxy/chat?token=synthetic-query#synthetic-fragment", "wss://gateway.example:18789/proxy/chat")]
    [InlineData(null, "wss://gateway.example:18789/proxy/chat", "wss://gateway.example:18789/proxy/chat")]
    [InlineData("Home Gateway", "wss://user:synthetic-password@gateway.example:18789/proxy/chat?token=synthetic-query#synthetic-fragment", "Home Gateway")]
    [InlineData("", "wss://gateway.example:18789/proxy/chat?token=synthetic-query", "")]
    [InlineData(null, null, null)]
    [InlineData(null, "", "")]
    public void GatewayDetail_SanitizesOnlyUrlFallbackAndPreservesSnapshot(
        string? name, string? gatewayUrl, string? expectedDetail)
    {
        var snapshot = GatewayConnectionSnapshot.Idle with
        {
            GatewayName = name,
            GatewayUrl = gatewayUrl,
        };
        var runtimeHost = new FakePermissionsPageRuntimeHost { ConnectionSnapshot = snapshot };
        using var gatewaySource = new PermissionsPageRuntimeSource(runtimeHost);
        using var viewModel = new LocalAiPageViewModel(
            new FakeLocalAiRuntime(CreateInstalledSnapshot()), gatewaySource, new FakeAppCommands(),
            new RecordingUiDispatcher(), new FixedHardwareProbe(HostHardwareInfo.Unknown), new FakeLocalAiModelSwitcher());

        Assert.Equal(expectedDetail, viewModel.GatewayDetail);
        Assert.Same(snapshot, runtimeHost.ConnectionSnapshot);
        Assert.Equal(gatewayUrl, gatewaySource.Current.ConnectionSnapshot.GatewayUrl);
        Assert.Equal(name, gatewaySource.Current.ConnectionSnapshot.GatewayName);
    }

    [Theory]
    [InlineData(LocalAiRuntimeState.Stopped)]
    [InlineData(LocalAiRuntimeState.Healthy)]
    public async Task NativeSelectionBlocksStartAndRestartButPreservesRecoveryActions(LocalAiRuntimeState state)
    {
        var snapshot = CreateInstalledSnapshot(state) with
        {
            Ownership = state == LocalAiRuntimeState.Healthy
                ? LocalAiOwnership.CompanionManaged : LocalAiOwnership.None,
            GatewayRouteRequiresResolution = false,
        };
        var runtime = new FakeLocalAiRuntime(snapshot);
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        using var viewModel = new LocalAiPageViewModel(runtime, gatewaySource, new FakeAppCommands(),
            new RecordingUiDispatcher(), new FixedHardwareProbe(HostHardwareInfo.Unknown), new FakeLocalAiModelSwitcher());
        await ActivateAndWaitForAvailabilityAsync(viewModel);
        int changes = 0;
        viewModel.PropertyChanged += (_, _) => changes++;

        runtime.SetNativeSelectionRequired(true);

        Assert.Equal(1, changes);
        Assert.True(viewModel.RequiresNativeSelection);
        Assert.False(viewModel.CanStart);
        Assert.False(viewModel.CanRestart);
        Assert.Equal(state == LocalAiRuntimeState.Healthy, viewModel.CanStop);
        Assert.True(viewModel.CanOpenLogs);
        Assert.False(await viewModel.StartAsync());
        Assert.False(await viewModel.RestartAsync());
        Assert.Equal(0, runtime.StartCount);
        Assert.Equal(0, runtime.RestartCount);

        runtime.SetNativeSelectionRequired(false);

        Assert.Equal(2, changes);
        Assert.False(viewModel.RequiresNativeSelection);
        Assert.Equal(state == LocalAiRuntimeState.Stopped, viewModel.CanStart);
        Assert.Equal(state == LocalAiRuntimeState.Healthy, viewModel.CanRestart);
        viewModel.Deactivate();
        runtime.SetNativeSelectionRequired(true);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task SplitWeightFailureShowsTheLocalizedResourceWithTheSameEnglishText()
    {
        string english = new SplitWeightsNotColocatedException().Message;
        var runtime = new FakeLocalAiRuntime(CreateInstalledSnapshot(LocalAiRuntimeState.Failed) with
        {
            Detail = english,
            DetailCode = LocalAiRuntimeDetailCode.SplitWeightsNotColocated,
        });
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        using var viewModel = new LocalAiPageViewModel(runtime, gatewaySource, new FakeAppCommands(),
            new RecordingUiDispatcher(), new FixedHardwareProbe(HostHardwareInfo.Unknown), new FakeLocalAiModelSwitcher());
        await ActivateAndWaitForAvailabilityAsync(viewModel);

        Assert.Equal("LocalAiPage_Engine_SplitWeightsNotColocated", viewModel.EngineDetailResourceKey);
        Assert.Equal(english, viewModel.EngineDetail);
        string resources = Path.Combine(TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Strings", "en-us", "Resources.resw");
        string localized = System.Xml.Linq.XDocument.Load(resources).Descendants("data")
            .Single(data => data.Attribute("name")?.Value == viewModel.EngineDetailResourceKey)
            .Element("value")!.Value;
        Assert.Equal(english, localized);
    }

    [Fact]
    public async Task UncodedRuntimeDetailKeepsItsOwnText()
    {
        var runtime = new FakeLocalAiRuntime(CreateInstalledSnapshot(LocalAiRuntimeState.Failed) with
        {
            Detail = "The configured llama-server port is already in use.",
        });
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        using var viewModel = new LocalAiPageViewModel(runtime, gatewaySource, new FakeAppCommands(),
            new RecordingUiDispatcher(), new FixedHardwareProbe(HostHardwareInfo.Unknown), new FakeLocalAiModelSwitcher());
        await ActivateAndWaitForAvailabilityAsync(viewModel);

        Assert.Null(viewModel.EngineDetailResourceKey);
        Assert.Equal("The configured llama-server port is already in use.", viewModel.EngineDetail);
    }

    [Fact]
    public async Task UnresolvedStoppedNativeOwnerKeepsExplicitStopAvailableBeforeReceiptHydration()
    {
        var initial = LocalAiRuntimeSnapshot.Initial(new Uri("http://127.0.0.1:18803/v1"), DateTimeOffset.UtcNow);
        var runtime = new FakeLocalAiRuntime(initial)
        {
            HasReleasableOwnership = true,
            StopResult = initial with { GatewayRouteRequiresResolution = false },
        };
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        using var viewModel = new LocalAiPageViewModel(runtime, gatewaySource, new FakeAppCommands(),
            new RecordingUiDispatcher(), new FixedHardwareProbe(HostHardwareInfo.Unknown), new FakeLocalAiModelSwitcher());
        Assert.False(viewModel.CanStart);
        Assert.True(viewModel.CanStop);
        Assert.False(viewModel.CanReleaseOwnership);
        Assert.True(await viewModel.StopAsync());
        Assert.True(viewModel.CanReleaseOwnership);
        Assert.True(await viewModel.ReleaseOwnershipAsync());
        Assert.Equal(1, runtime.StopCount);
        Assert.Equal(1, runtime.ReleaseCount);
    }

    [Fact]
    public async Task ExplicitReleaseIsDistinctFromStopAndRequiresStoppedCleanRuntime()
    {
        var runtime = new FakeLocalAiRuntime(CreateInstalledSnapshot())
        {
            HasReleasableOwnership = true,
            StopResult = CreateInstalledSnapshot(LocalAiRuntimeState.Stopped) with
            { Ownership = LocalAiOwnership.None, GatewayRouteRequiresResolution = false },
        };
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        using var viewModel = new LocalAiPageViewModel(runtime, gatewaySource, new FakeAppCommands(),
            new RecordingUiDispatcher(), new FixedHardwareProbe(HostHardwareInfo.Unknown), new FakeLocalAiModelSwitcher());
        Assert.True(viewModel.ShowReleaseOwnership);
        Assert.False(viewModel.CanReleaseOwnership);
        Assert.False(await viewModel.ReleaseOwnershipAsync());
        Assert.True(await viewModel.StopAsync());
        Assert.True(runtime.HasReleasableOwnership);
        Assert.True(viewModel.CanReleaseOwnership);
        Assert.True(await viewModel.ReleaseOwnershipAsync(), viewModel.ActionError);
        Assert.False(viewModel.ShowReleaseOwnership);
        Assert.Equal(1, runtime.ReleaseCount);
    }

    [Fact]
    public async Task UnsupportedHardware_KeepsExistingRuntimeManagementAvailable()
    {
        var runtime = new FakeLocalAiRuntime(CreateInstalledSnapshot());
        var runtimeHost = new FakePermissionsPageRuntimeHost
        {
            ConnectionSnapshot = GatewayConnectionSnapshot.Idle with
            {
                OperatorState = RoleConnectionState.Idle,
            },
        };
        using var gatewaySource = new PermissionsPageRuntimeSource(runtimeHost);
        var commands = new FakeAppCommands();
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            commands,
            new RecordingUiDispatcher(),
            new FixedHardwareProbe(HostHardwareInfo.Unknown), new FakeLocalAiModelSwitcher());

        Assert.False(viewModel.IsAvailabilityKnown);
        Assert.True(viewModel.IsSetupAvailable);
        Assert.False(viewModel.CanApplyModel);

        await ActivateAndWaitForAvailabilityAsync(viewModel);

        Assert.True(viewModel.IsAvailabilityKnown);
        Assert.False(viewModel.IsLocalAiAvailable);
        Assert.False(viewModel.IsSetupAvailable);
        Assert.Equal(LocalInferenceUnavailableReasonKind.NoNvidiaGpu, viewModel.LocalAiUnavailableReason?.Kind);
        Assert.False(viewModel.CanStart);
        Assert.True(viewModel.CanStop);
        Assert.True(viewModel.CanRestart);
        Assert.True(viewModel.CanOpenLogs);
        Assert.False(viewModel.CanRetrySetup);
        Assert.False(viewModel.CanApplyModel);
        Assert.True(viewModel.CanRepairConnection);
        Assert.False(viewModel.CanOpenChat);
        Assert.True(await viewModel.StopAsync());
        Assert.True(await viewModel.RestartAsync());
        Assert.True(viewModel.OpenLogs());
        Assert.False(viewModel.RetrySetup());
        Assert.False(await viewModel.ApplyModelAsync());
        Assert.True(viewModel.RepairConnection());
        Assert.False(viewModel.OpenChat());
        Assert.Equal(1, commands.OpenLocalAiLogsCount);
        Assert.Equal(0, commands.ShowOnboardingCount);
        Assert.Equal(1, commands.ReconnectCount);
        Assert.Empty(commands.Navigations);
        Assert.Equal(1, runtime.StopCount);
        Assert.Equal(1, runtime.RestartCount);
    }

    [Fact]
    public async Task UnsupportedHardware_KeepsChatAvailableForHealthyConnectedRuntime()
    {
        var runtime = new FakeLocalAiRuntime(CreateInstalledSnapshot());
        var runtimeHost = new FakePermissionsPageRuntimeHost
        {
            ConnectionSnapshot = GatewayConnectionSnapshot.Idle with
            {
                OperatorState = RoleConnectionState.Connected,
            },
        };
        using var gatewaySource = new PermissionsPageRuntimeSource(runtimeHost);
        var commands = new FakeAppCommands();
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            commands,
            new RecordingUiDispatcher(),
            new FixedHardwareProbe(HostHardwareInfo.Unknown), new FakeLocalAiModelSwitcher());

        await ActivateAndWaitForAvailabilityAsync(viewModel);

        Assert.False(viewModel.IsLocalAiAvailable);
        Assert.True(viewModel.CanOpenChat);
        Assert.True(viewModel.OpenChat());
        Assert.Equal(["chat"], commands.Navigations);
    }

    [Fact]
    public async Task UnsupportedHardware_KeepsInstalledStoppedRuntimeStartAvailable()
    {
        var runtime = new FakeLocalAiRuntime(CreateInstalledSnapshot(LocalAiRuntimeState.Stopped));
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            new FakeAppCommands(),
            new RecordingUiDispatcher(),
            new FixedHardwareProbe(HostHardwareInfo.Unknown), new FakeLocalAiModelSwitcher());

        await ActivateAndWaitForAvailabilityAsync(viewModel);

        Assert.False(viewModel.IsSetupAvailable);
        Assert.True(viewModel.CanStart);
        Assert.True(await viewModel.StartAsync());
        Assert.Equal(1, runtime.StartCount);
    }

    [Fact]
    public async Task FailClosedConflict_AllowsExplicitStopRecovery()
    {
        LocalAiRuntimeSnapshot conflict = CreateInstalledSnapshot(LocalAiRuntimeState.Conflict) with
        {
            Ownership = LocalAiOwnership.None,
            ModelEvidence = LocalAiModelEvidence.Unknown(DateTimeOffset.UtcNow),
            ProcessId = null,
            ProcessStartedAtUtc = null,
        };
        var runtime = new FakeLocalAiRuntime(conflict)
        {
            StopResult = conflict with
            {
                State = LocalAiRuntimeState.Stopped,
                Ownership = LocalAiOwnership.None,
            },
        };
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            new FakeAppCommands(),
            new RecordingUiDispatcher(),
            new FixedHardwareProbe(HostHardwareInfo.Unknown), new FakeLocalAiModelSwitcher());

        await ActivateAndWaitForAvailabilityAsync(viewModel);

        Assert.True(viewModel.CanStop);
        Assert.True(await viewModel.StopAsync());
        Assert.Equal(1, runtime.StopCount);
    }

    [Theory]
    [InlineData(LocalAiOwnership.None)]
    [InlineData(LocalAiOwnership.CompanionManaged)]
    public async Task FailedCleanup_AllowsExplicitStopRecovery(LocalAiOwnership ownership)
    {
        LocalAiRuntimeSnapshot failed = CreateInstalledSnapshot(LocalAiRuntimeState.Failed) with
        {
            Ownership = ownership,
            ModelEvidence = ownership == LocalAiOwnership.None
                ? LocalAiModelEvidence.Unknown(DateTimeOffset.UtcNow)
                : CreateInstalledSnapshot().ModelEvidence,
            ProcessId = ownership == LocalAiOwnership.CompanionManaged ? 1234 : null,
            ProcessStartedAtUtc = ownership == LocalAiOwnership.CompanionManaged
                ? DateTimeOffset.UtcNow
                : null,
        };
        var runtime = new FakeLocalAiRuntime(failed)
        {
            StopResult = failed with
            {
                State = LocalAiRuntimeState.Stopped,
                Ownership = LocalAiOwnership.None,
            },
        };
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            new FakeAppCommands(),
            new RecordingUiDispatcher(),
            new FixedHardwareProbe(HostHardwareInfo.Unknown), new FakeLocalAiModelSwitcher());

        await ActivateAndWaitForAvailabilityAsync(viewModel);

        Assert.False(viewModel.CanStart);
        Assert.True(viewModel.CanStop);
        Assert.True(await viewModel.StopAsync());
        Assert.Equal(1, runtime.StopCount);
    }

    [Fact]
    public async Task UnsupportedHardware_BlocksFreshSetupRetry()
    {
        var runtime = new FakeLocalAiRuntime(LocalAiRuntimeSnapshot.Initial(
            new Uri("http://127.0.0.1:18080"),
            DateTimeOffset.UtcNow));
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            new FakeAppCommands(),
            new RecordingUiDispatcher(),
            new FixedHardwareProbe(HostHardwareInfo.Unknown), new FakeLocalAiModelSwitcher());

        await ActivateAndWaitForAvailabilityAsync(viewModel);

        Assert.False(viewModel.IsSetupAvailable);
        Assert.False(viewModel.CanStart);
        Assert.False(viewModel.CanRetrySetup);
    }

    /// <summary>
    /// A stale/unknown selected model ID (for example, a model removed from the catalog since
    /// it was configured) must not report qualified hardware as unavailable and block the user
    /// from retrying setup with a different, compatible catalog model.
    /// </summary>
    [Fact]
    public async Task UnknownSelectedModel_StillReportsQualifiedHardwareAsAvailable()
    {
        var runtime = new FakeLocalAiRuntime(LocalAiRuntimeSnapshot.Initial(
            new Uri("http://127.0.0.1:18080"),
            DateTimeOffset.UtcNow) with
        {
            ModelId = "no-longer-in-catalog",
        });
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            new FakeAppCommands(),
            new RecordingUiDispatcher(),
            new FixedHardwareProbe(CreateQualifiedHardware()), new FakeLocalAiModelSwitcher());

        await ActivateAndWaitForAvailabilityAsync(viewModel);

        Assert.True(viewModel.IsLocalAiAvailable);
        Assert.True(viewModel.IsSetupAvailable);
        Assert.True(viewModel.CanRetrySetup);
        Assert.Null(viewModel.LocalAiUnavailableReason);
    }

    /// <summary>
    /// Incomplete hardware facts (a partial/transient CUDA read, e.g. a GPU present without a
    /// stable ID or CUDA version) are inconclusive, not a definitive "unsupported device", so
    /// the page must classify this the same as a thrown probe failure: an error state that keeps
    /// recheck available, instead of a permanent IsLocalAiAvailable=false.
    /// </summary>
    [Fact]
    public async Task IncompleteHardwareFacts_IsTreatedAsRetryableProbeErrorNotDefinitiveUnavailable()
    {
        var runtime = new FakeLocalAiRuntime(LocalAiRuntimeSnapshot.Initial(
            new Uri("http://127.0.0.1:18080"),
            DateTimeOffset.UtcNow));
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        HostHardwareInfo qualified = CreateQualifiedHardware();
        HostHardwareInfo incomplete = qualified with
        {
            Gpus = [qualified.Gpus[0] with { CudaMajorVersion = null }],
        };
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            new FakeAppCommands(),
            new RecordingUiDispatcher(),
            new FixedHardwareProbe(incomplete), new FakeLocalAiModelSwitcher());

        await ActivateAndWaitForAvailabilityResultAsync(viewModel);

        Assert.False(viewModel.IsAvailabilityKnown);
        Assert.False(viewModel.IsLocalAiAvailable);
        Assert.True(viewModel.HasAvailabilityProbeError);
        Assert.True(viewModel.CanRecheckAvailability);
        Assert.Equal(LocalInferenceUnavailableReasonKind.HardwareFactsIncomplete, viewModel.LocalAiUnavailableReason?.Kind);
    }

    [Fact]
    public async Task ProbeFailure_UsesUnknownStateUntilRecheckSucceeds()
    {
        var runtime = new FakeLocalAiRuntime(LocalAiRuntimeSnapshot.Initial(
            new Uri("http://127.0.0.1:18080"),
            DateTimeOffset.UtcNow));
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            new FakeAppCommands(),
            new RecordingUiDispatcher(),
            new SequencedHardwareProbe(
                () => throw new InvalidOperationException("probe failed"),
                CreateQualifiedHardware), new FakeLocalAiModelSwitcher());

        Assert.False(viewModel.RecheckAvailability());

        await ActivateAndWaitForAvailabilityResultAsync(viewModel);

        Assert.False(viewModel.IsAvailabilityKnown);
        Assert.False(viewModel.IsLocalAiAvailable);
        Assert.True(viewModel.HasAvailabilityProbeError);
        Assert.True(viewModel.ShowAvailabilityInfoBar);
        Assert.True(viewModel.IsSetupAvailable);
        Assert.True(viewModel.CanRetrySetup);
        Assert.True(viewModel.CanRecheckAvailability);
        Assert.Equal(LocalInferenceUnavailableReasonKind.HardwareFactsIncomplete, viewModel.LocalAiUnavailableReason?.Kind);

        Assert.True(viewModel.RecheckAvailability());
        await WaitForAsync(viewModel, () => viewModel.IsAvailabilityKnown);

        Assert.True(viewModel.IsAvailabilityKnown);
        Assert.True(viewModel.IsLocalAiAvailable);
        Assert.False(viewModel.HasAvailabilityProbeError);
        Assert.False(viewModel.ShowAvailabilityInfoBar);
        Assert.True(viewModel.IsSetupAvailable);
        Assert.False(viewModel.CanRecheckAvailability);
        Assert.Null(viewModel.LocalAiUnavailableReason);

        // Availability is now a known success (no probe error), so a further recheck request is
        // not meaningful and must be refused rather than silently re-running the probe.
        Assert.False(viewModel.RecheckAvailability());
    }

    /// <summary>
    /// While an availability probe (initial check or a recheck) is in flight, the Hub must show
    /// explicit checking progress rather than silently hiding all availability chrome; the
    /// coordinating InfoBar visibility must stay up until a result (success or failure) applies.
    /// </summary>
    [Fact]
    public async Task IsCheckingAvailability_IsTrueWhileProbeInFlightAndClearsAfterResult()
    {
        var runtime = new FakeLocalAiRuntime(LocalAiRuntimeSnapshot.Initial(
            new Uri("http://127.0.0.1:18080"),
            DateTimeOffset.UtcNow));
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        var probeGate = new TaskCompletionSource();
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            new FakeAppCommands(),
            new RecordingUiDispatcher(),
            new GatedHardwareProbe(probeGate.Task, CreateQualifiedHardware), new FakeLocalAiModelSwitcher());

        Assert.False(viewModel.IsCheckingAvailability);

        viewModel.Activate(null);

        await WaitForConditionAsync(() => viewModel.IsCheckingAvailability, TimeSpan.FromSeconds(5));
        Assert.True(viewModel.IsCheckingAvailability);
        Assert.True(viewModel.ShowAvailabilityInfoBar);
        Assert.False(viewModel.HasAvailabilityProbeError);
        Assert.False(viewModel.CanRecheckAvailability);

        probeGate.TrySetResult();
        await WaitForAsync(viewModel, () => viewModel.IsAvailabilityKnown);

        Assert.False(viewModel.IsCheckingAvailability);
        Assert.True(viewModel.IsLocalAiAvailable);
        Assert.False(viewModel.ShowAvailabilityInfoBar);
    }

    /// <summary>
    /// StartAvailabilityRefresh() must assign the new probe slot before raising its
    /// PropertyChanged notification, so a UI bound to that event (like the Hub page) reliably
    /// observes IsCheckingAvailability already true the moment a recheck starts, instead of only
    /// after the probe has already completed (which could hide the checking/recheck progress UI
    /// entirely for a fast probe).
    /// </summary>
    [Fact]
    public async Task RecheckAvailability_SynchronouslyNotifiesIsCheckingAvailability()
    {
        var runtime = new FakeLocalAiRuntime(LocalAiRuntimeSnapshot.Initial(
            new Uri("http://127.0.0.1:18080"),
            DateTimeOffset.UtcNow));
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            new FakeAppCommands(),
            new RecordingUiDispatcher(),
            new SequencedHardwareProbe(
                () => throw new InvalidOperationException("probe failed"),
                CreateQualifiedHardware), new FakeLocalAiModelSwitcher());

        await ActivateAndWaitForAvailabilityResultAsync(viewModel);
        Assert.True(viewModel.HasAvailabilityProbeError);

        bool observedCheckingInNotification = false;
        viewModel.PropertyChanged += (_, _) =>
        {
            if (viewModel.IsCheckingAvailability)
                observedCheckingInNotification = true;
        };

        Assert.True(viewModel.RecheckAvailability());

        // StartAvailabilityRefresh() runs synchronously up to its own notification (the probe
        // itself is fire-and-forget), so this must already be true by the time RecheckAvailability
        // returns -- not just eventually true once the probe happens to finish.
        Assert.True(observedCheckingInNotification);

        // A generous polling wait (rather than the shared WaitForAsync's fixed 5s event-driven
        // wait) tolerates thread-pool warm-up jitter from adjacent tests that briefly block a
        // worker thread (e.g. GatedHardwareProbe/BlockingFirstHardwareProbe); the assertion above
        // already proves the notification-ordering fix, so this is only draining the recheck's
        // background probe before the ViewModel is disposed.
        await WaitForConditionAsync(() => viewModel.IsAvailabilityKnown, TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task ProbeFailure_PublishesChangeWhenRecheckBecomesAvailable()
    {
        var runtime = new FakeLocalAiRuntime(LocalAiRuntimeSnapshot.Initial(
            new Uri("http://127.0.0.1:18080"),
            DateTimeOffset.UtcNow));
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            new FakeAppCommands(),
            new RecordingUiDispatcher(),
            new SequencedHardwareProbe(
                () => throw new InvalidOperationException("probe failed")), new FakeLocalAiModelSwitcher());

        var observed = new List<(bool HasError, bool CanRecheck)>();
        var recheckAvailable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.PropertyChanged += (_, _) =>
        {
            var snapshot = (viewModel.HasAvailabilityProbeError, viewModel.CanRecheckAvailability);
            observed.Add(snapshot);
            if (snapshot is (true, true))
                recheckAvailable.TrySetResult();
        };

        viewModel.Activate(null);
        await recheckAvailable.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(observed, state => state is (true, true));

        // The failed-probe result and the cancellation clear that unlocks recheck are applied
        // together in one property-changed notification, so an error-but-not-yet-rechecked
        // transient state must never be observed.
        Assert.DoesNotContain(observed, state => state is (true, false));
    }

    [Fact]
    public async Task QualifiedHardware_EnablesApplicableOptionsAndRoutesActions()
    {
        var runtime = new FakeLocalAiRuntime(CreateInstalledSnapshot());
        var runtimeHost = new FakePermissionsPageRuntimeHost
        {
            ConnectionSnapshot = GatewayConnectionSnapshot.Idle with
            {
                OperatorState = RoleConnectionState.Connected,
            },
        };
        using var gatewaySource = new PermissionsPageRuntimeSource(runtimeHost);
        var commands = new FakeAppCommands();
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            commands,
            new RecordingUiDispatcher(),
            new FixedHardwareProbe(CreateQualifiedHardware()), new FakeLocalAiModelSwitcher());

        await ActivateAndWaitForAvailabilityAsync(viewModel);

        Assert.True(viewModel.IsLocalAiAvailable);
        Assert.True(viewModel.IsSetupAvailable);
        Assert.Null(viewModel.LocalAiUnavailableReason);
        Assert.Equal("256K", viewModel.ContextLengthText);
        Assert.Equal("Q8_0 target + MTP draft", viewModel.KvCacheText);
        Assert.True(viewModel.CanStop);
        Assert.True(viewModel.CanRestart);
        Assert.True(viewModel.CanOpenLogs);
        Assert.True(viewModel.CanOpenChat);
        Assert.True(viewModel.OpenLogs());
        Assert.True(viewModel.OpenChat());
        Assert.Equal(1, commands.OpenLocalAiLogsCount);
        Assert.Equal(["chat"], commands.Navigations);
    }

    [Fact]
    public async Task StaleAvailabilityProbe_DoesNotOverwriteNewerResult()
    {
        var runtime = new FakeLocalAiRuntime(LocalAiRuntimeSnapshot.Initial(
            new Uri("http://127.0.0.1:18080"),
            DateTimeOffset.UtcNow));
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        var probe = new BlockingFirstHardwareProbe(CreateQualifiedHardware);
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            new FakeAppCommands(),
            new RecordingUiDispatcher(),
            probe, new FakeLocalAiModelSwitcher());

        viewModel.Activate(null);
        await probe.FirstProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        viewModel.Deactivate();
        viewModel.Activate(null);
        await WaitForAsync(viewModel, () => viewModel.IsAvailabilityKnown && viewModel.IsLocalAiAvailable);

        probe.ReleaseFirstProbe();
        await Task.Delay(100);

        Assert.True(viewModel.IsAvailabilityKnown);
        Assert.True(viewModel.IsLocalAiAvailable);
        Assert.False(viewModel.HasAvailabilityProbeError);
        Assert.Null(viewModel.LocalAiUnavailableReason);
    }

    /// <summary>
    /// Guards against a probe-completion race: if the dispatcher defers the queued UI callback
    /// (a real WinUI <c>DispatcherQueue.TryEnqueue</c> callback does not run inline), the
    /// eventual callback must still see itself as the current probe and apply the successful
    /// result, instead of a premature field clear making it drop the result.
    /// </summary>
    [Fact]
    public async Task DelayedDispatch_AppliesSuccessfulProbeResultWhenQueuedCallbackRunsLater()
    {
        var runtime = new FakeLocalAiRuntime(CreateInstalledSnapshot());
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        var dispatcher = new RecordingUiDispatcher { HasThreadAccess = false, RunEnqueuedImmediately = false };
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            new FakeAppCommands(),
            dispatcher,
            new FixedHardwareProbe(CreateQualifiedHardware()), new FakeLocalAiModelSwitcher());

        viewModel.Activate(null);

        // Activation starts both the runtime snapshot refresh and the availability probe; both
        // complete on a background thread and each queues one UI callback that the dispatcher
        // holds back instead of running inline.
        await WaitForConditionAsync(() => dispatcher.EnqueuedCount >= 2, TimeSpan.FromSeconds(5));

        Assert.False(viewModel.IsAvailabilityKnown);
        Assert.False(viewModel.HasAvailabilityProbeError);
        Assert.False(viewModel.CanRecheckAvailability);

        dispatcher.FlushPending();

        Assert.True(viewModel.IsAvailabilityKnown);
        Assert.True(viewModel.IsLocalAiAvailable);
        Assert.False(viewModel.HasAvailabilityProbeError);
        Assert.Null(viewModel.LocalAiUnavailableReason);
        Assert.False(viewModel.CanRecheckAvailability);
    }

    /// <summary>
    /// Same race as <see cref="DelayedDispatch_AppliesSuccessfulProbeResultWhenQueuedCallbackRunsLater"/>,
    /// but for a failed probe: the deferred callback must still mark the probe error and leave
    /// recheck available once it finally runs.
    /// </summary>
    [Fact]
    public async Task DelayedDispatch_AppliesFailedProbeResultWhenQueuedCallbackRunsLater()
    {
        var runtime = new FakeLocalAiRuntime(LocalAiRuntimeSnapshot.Initial(
            new Uri("http://127.0.0.1:18080"),
            DateTimeOffset.UtcNow));
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        var dispatcher = new RecordingUiDispatcher { HasThreadAccess = false, RunEnqueuedImmediately = false };
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            new FakeAppCommands(),
            dispatcher,
            new SequencedHardwareProbe(() => throw new InvalidOperationException("probe failed")), new FakeLocalAiModelSwitcher());

        viewModel.Activate(null);

        await WaitForConditionAsync(() => dispatcher.EnqueuedCount >= 2, TimeSpan.FromSeconds(5));

        Assert.False(viewModel.IsAvailabilityKnown);
        Assert.False(viewModel.HasAvailabilityProbeError);

        dispatcher.FlushPending();

        Assert.False(viewModel.IsAvailabilityKnown);
        Assert.False(viewModel.IsLocalAiAvailable);
        Assert.True(viewModel.HasAvailabilityProbeError);
        Assert.True(viewModel.CanRecheckAvailability);
        Assert.Equal(LocalInferenceUnavailableReasonKind.HardwareFactsIncomplete, viewModel.LocalAiUnavailableReason?.Kind);
    }

    /// <summary>
    /// If the dispatcher refuses the enqueue entirely (e.g. it is shutting down),
    /// <c>ApplyAvailabilityResultOnUiThread</c> must relinquish the current-probe slot before
    /// disposing the token, not just dispose it. Otherwise the ViewModel is stuck reporting
    /// <see cref="LocalAiPageViewModel.IsCheckingAvailability"/> forever, and a later
    /// deactivate/dispose tries to cancel the already-disposed token and throws
    /// <see cref="ObjectDisposedException"/>.
    /// </summary>
    [Fact]
    public async Task RejectedEnqueue_ReleasesProbeSlotAndDoesNotThrowOnLaterDeactivate()
    {
        var runtime = new FakeLocalAiRuntime(LocalAiRuntimeSnapshot.Initial(
            new Uri("http://127.0.0.1:18080"),
            DateTimeOffset.UtcNow));
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        var dispatcher = new RecordingUiDispatcher { HasThreadAccess = false, RejectEnqueue = true };
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            new FakeAppCommands(),
            dispatcher,
            new FixedHardwareProbe(CreateQualifiedHardware()), new FakeLocalAiModelSwitcher());

        viewModel.Activate(null);

        await WaitForConditionAsync(() => !viewModel.IsCheckingAvailability, TimeSpan.FromSeconds(5));

        // The probe result was never applied (the dispatcher refused it), but the probe slot
        // must be released so nothing is stuck "checking" forever.
        Assert.False(viewModel.IsCheckingAvailability);
        Assert.False(viewModel.IsAvailabilityKnown);

        // Deactivating must not try to Cancel() an already-disposed token.
        var exception = Record.Exception(() => viewModel.Deactivate());
        Assert.Null(exception);
    }

    [Theory]
    [InlineData(LocalAiModelAvailabilityState.Unknown)]
    [InlineData(LocalAiModelAvailabilityState.NotInstalled)]
    public void MissingModel_UsesLocalAiSetupRouteAndDoesNotOfferModelSwitch(
        LocalAiModelAvailabilityState modelState)
    {
        using var harness = new LocalAiHarness(modelState);

        Assert.False(harness.ViewModel.CanApplyModel);
        Assert.False(harness.ViewModel.HasInstalledModel);
        Assert.True(harness.ViewModel.CanRetrySetup);

        Assert.True(harness.ViewModel.RetrySetup());

        Assert.Equal(0, harness.Commands.ShowGatewayWizardCount);
        Assert.Equal(0, harness.Commands.ShowOnboardingCount);
        Assert.Equal(1, harness.Commands.ShowLocalAiSetupCount);
    }

    [Fact]
    public async Task ModelSwitch_IsUnavailableDuringRuntimeAction()
    {
        using var harness = new LocalAiHarness(
            LocalAiModelAvailabilityState.Verified,
            LocalAiRuntimeState.Stopped);
        harness.ViewModel.CustomModelReference = "unsloth/Qwen3-0.6B-GGUF:Q4_K_M";
        harness.Runtime.BlockStart();

        Task<bool> startTask = harness.ViewModel.StartAsync();

        Assert.True(harness.ViewModel.HasInstalledModel);
        Assert.False(harness.ViewModel.CanApplyModel);
        Assert.False(await harness.ViewModel.ApplyModelAsync());

        harness.Runtime.CompleteStart();
        Assert.True(await startTask);
    }

    [Fact]
    public async Task CustomReference_TakesPrecedenceOverSelectedCatalogModel()
    {
        var switcher = new FakeLocalAiModelSwitcher();
        using var viewModel = await CreateActivatedSwitchViewModelAsync(switcher);
        viewModel.SelectedModelOptionId = viewModel.ModelOptions.First(option => !option.IsCurrent).ModelId;
        viewModel.CustomModelReference = "  unsloth/Qwen3-0.6B-GGUF:Q4_K_M ";

        Assert.True(await viewModel.ApplyModelAsync(), viewModel.SwitchError);

        Assert.Equal(["custom:unsloth/Qwen3-0.6B-GGUF:Q4_K_M", "switch:False"], switcher.Calls);
        Assert.Equal(string.Empty, viewModel.CustomModelReference);
    }

    [Fact]
    public async Task OversizedCustomModel_RequiresExplicitForceBeforeSwitching()
    {
        var switcher = new FakeLocalAiModelSwitcher { RequiresForce = true };
        using var viewModel = await CreateActivatedSwitchViewModelAsync(switcher);
        viewModel.CustomModelReference = "owner/huge-GGUF:Q8_0";

        Assert.False(await viewModel.ApplyModelAsync());
        Assert.NotNull(viewModel.FitWarning);
        Assert.DoesNotContain(switcher.Calls, call => call.StartsWith("switch:", StringComparison.Ordinal));

        Assert.True(await viewModel.ForceApplyModelAsync(), viewModel.SwitchError);
        Assert.Equal("switch:True", switcher.Calls[^1]);
        Assert.Null(viewModel.FitWarning);
    }

    [Fact]
    public async Task SwitchFailure_SurfacesUserFacingMessageAndLeavesSelection()
    {
        var switcher = new FakeLocalAiModelSwitcher
        {
            SwitchFailure = new LocalAiModelSwitchException("The model download failed: disk full"),
        };
        using var viewModel = await CreateActivatedSwitchViewModelAsync(switcher);
        viewModel.CustomModelReference = "owner/model-GGUF";

        Assert.False(await viewModel.ApplyModelAsync());

        Assert.Equal("The model download failed: disk full", viewModel.SwitchError);
        Assert.Equal("owner/model-GGUF", viewModel.CustomModelReference);
        Assert.False(viewModel.IsSwitchingModel);
        Assert.True(viewModel.CanApplyModel);
    }

    [Fact]
    public async Task ModelSwitch_DiskWarningClearsWhenSelectionChanges()
    {
        var switcher = new FakeLocalAiModelSwitcher
        {
            SwitchFailure = new LocalAiModelSwitchException("Not enough space.") { DiskShortage = new(ModelCacheBytes: 1L << 30) },
        };
        using var viewModel = await CreateActivatedSwitchViewModelAsync(switcher);
        viewModel.CustomModelReference = "owner/model-GGUF";
        Assert.False(await viewModel.ApplyModelAsync());
        Assert.Equal(1L << 30, viewModel.SwitchDiskShortage?.ModelCacheBytes);

        viewModel.CustomModelReference = "owner/other-GGUF";
        Assert.Null(viewModel.SwitchDiskShortage);
    }

    [Fact]
    public async Task CancelDuringDownload_ReportsCanceledAndReenablesApply()
    {
        var switcher = new FakeLocalAiModelSwitcher { BlockSwitch = true };
        using var viewModel = await CreateActivatedSwitchViewModelAsync(switcher);
        viewModel.CustomModelReference = "owner/model-GGUF";

        Task<bool> apply = viewModel.ApplyModelAsync();
        await WaitForAsync(viewModel, () => viewModel.SwitchProgress?.Phase == LocalAiModelSwitchPhase.Downloading);
        Assert.True(viewModel.CanCancelModelSwitch);
        viewModel.CancelModelSwitch();

        Assert.False(await apply);
        Assert.True(viewModel.SwitchCanceled);
        Assert.True(viewModel.CanApplyModel);
    }

    [Fact]
    public async Task VerifyingALargeModel_DoesNotFloodTheUiWithFullRefreshes()
    {
        var switcher = new FakeLocalAiModelSwitcher { VerifyReports = 16 * 1024 };
        using var viewModel = await CreateActivatedSwitchViewModelAsync(switcher);
        viewModel.CustomModelReference = "owner/model-GGUF";
        int fullRefreshes = 0;
        viewModel.PropertyChanged += (_, e) => { if (e.PropertyName is null) fullRefreshes++; };

        Assert.True(await viewModel.ApplyModelAsync(), viewModel.SwitchError);

        // Start, two phase changes, and completion; never one per buffered report.
        Assert.InRange(fullRefreshes, 1, 10);
    }

    [Fact]
    public async Task SwitchLeftRunningByAnotherPage_KeepsThisPageBusyAndReloadsWhenItEnds()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var switcher = new FakeLocalAiModelSwitcher { Hold = hold };
        using var first = await CreateActivatedSwitchViewModelAsync(switcher);
        first.CustomModelReference = "owner/model-GGUF";

        Task<bool> apply = first.ApplyModelAsync();
        await WaitForAsync(first, () => first.SwitchProgress?.Phase == LocalAiModelSwitchPhase.StartingRuntime);
        Assert.False(first.CanCancelModelSwitch);
        first.Deactivate();

        using var second = await CreateActivatedSwitchViewModelAsync(switcher);
        second.CustomModelReference = "owner/other-GGUF";
        Assert.True(second.IsBusy);
        Assert.True(second.IsSwitchInProgressElsewhere);
        Assert.False(second.CanApplyModel);
        Assert.False(await second.ApplyModelAsync());
        Assert.Single(switcher.Calls, call => call.StartsWith("switch:", StringComparison.Ordinal));

        int loads = switcher.LoadInstalledPlanCalls;
        hold.SetResult();
        Assert.True(await apply);
        await WaitForAsync(second, () =>
            !second.IsBusy && second.IsAvailabilityKnown && switcher.LoadInstalledPlanCalls > loads);

        Assert.False(second.IsSwitchInProgressElsewhere);
        Assert.True(second.CanApplyModel);
    }

    private static async Task<LocalAiPageViewModel> CreateActivatedSwitchViewModelAsync(FakeLocalAiModelSwitcher switcher)
    {
        LocalInferencePlan installed = LocalInferenceEligibility.Evaluate(CreateQualifiedHardware(), LocalModelCatalog.Models[0].Id).Plan!;
        switcher.InstalledPlan = installed;
        var runtime = new FakeLocalAiRuntime(CreateInstalledSnapshot());
        var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        var viewModel = new LocalAiPageViewModel(runtime, gatewaySource, new FakeAppCommands(),
            new RecordingUiDispatcher(), new FixedHardwareProbe(CreateQualifiedHardware()), switcher);
        await ActivateAndWaitForAvailabilityAsync(viewModel);
        Assert.True(viewModel.ModelOptions[0].IsCurrent);
        return viewModel;
    }

    private static async Task ActivateAndWaitForAvailabilityAsync(LocalAiPageViewModel viewModel)
    {
        await ActivateAndWaitForAvailabilityResultAsync(viewModel);
        await WaitForAsync(viewModel, () => viewModel.IsAvailabilityKnown);
    }

    private static async Task ActivateAndWaitForAvailabilityResultAsync(LocalAiPageViewModel viewModel)
    {
        viewModel.Activate(null);
        await WaitForAsync(viewModel, () => viewModel.IsAvailabilityKnown || viewModel.HasAvailabilityProbeError);
    }

    private static async Task WaitForAsync(LocalAiPageViewModel viewModel, Func<bool> condition)
    {
        if (condition())
            return;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PropertyChangedEventHandler handler = (_, _) =>
        {
            if (!condition())
                return;
            completion.TrySetResult();
        };
        viewModel.PropertyChanged += handler;
        try
        {
            // The condition can change after the first check but before subscription.
            // Recheck once subscribed so that transition cannot be missed.
            if (condition())
                completion.TrySetResult();
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            viewModel.PropertyChanged -= handler;
        }
    }

    private static async Task WaitForConditionAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition was not met within the timeout.");
            await Task.Delay(10);
        }
    }

    /// <summary>A 32 GB RTX Spark, whose SKU default is Inkling 2 Mini (UD-IQ3_XXS).</summary>
    private static HostHardwareInfo Create32GbSparkHardware() => CreateSparkHardware(30, "GPU-spark32");

    /// <summary>
    /// An RTX Spark too small for the 65K Inkling profile. The SKU table gives this device no
    /// recommended default, which is a statement about fresh installs rather than about what the
    /// device can run: it still holds Bonsai 2 when that model is chosen explicitly.
    /// </summary>
    private static HostHardwareInfo CreateUnrecommendedSparkHardware() =>
        CreateSparkHardware(12, "GPU-spark12", Architecture.X64);

    private static HostHardwareInfo CreateSparkHardware(
        long gpuGiB, string stableId, Architecture architecture = Architecture.Arm64) =>
        new(
            architecture,
            TotalPhysicalMemoryBytes: 128_000_000_000,
            AvailablePhysicalMemoryBytes: 96_000_000_000,
            Gpus:
            [
                new GpuInfo(
                    GpuVendor.Nvidia,
                    "NVIDIA RTX Spark N1X",
                    GpuVisibleMemoryBytes: gpuGiB * 1024 * 1024 * 1024,
                    FreeGpuVisibleMemoryBytes: gpuGiB * 1024 * 1024 * 1024,
                    DriverVersion: "620.0",
                    CudaMajorVersion: 13,
                    StableId: stableId),
            ],
            VulkanAvailable: false);

    private static LocalAiPageViewModel CreateViewModel(
        LocalAiRuntimeSnapshot snapshot,
        HostHardwareInfo hardware,
        out FakeAppCommands commands,
        out PermissionsPageRuntimeSource gatewaySource)
    {
        var runtime = new FakeLocalAiRuntime(snapshot);
        var runtimeHost = new FakePermissionsPageRuntimeHost
        {
            ConnectionSnapshot = GatewayConnectionSnapshot.Idle with
            {
                OperatorState = RoleConnectionState.Idle,
            },
        };
        gatewaySource = new PermissionsPageRuntimeSource(runtimeHost);
        commands = new FakeAppCommands();
        return new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            commands,
            new RecordingUiDispatcher(),
            new FixedHardwareProbe(hardware), new FakeLocalAiModelSwitcher());
    }

    /// <summary>
    /// A Spark with no SKU default whose managed receipt names a model this hardware still runs
    /// keeps the Local AI entry point available, so a broken or unverified runtime can reach
    /// Retry Setup and an installed model can still be changed.
    /// </summary>
    [Fact]
    public async Task UnrecommendedSpark_WithValidManagedReceipt_KeepsRetrySetupReachable()
    {
        LocalAiRuntimeSnapshot snapshot = CreateInstalledSnapshot() with
        {
            ModelId = LocalModelCatalog.Bonsai2ModelId,
            State = LocalAiRuntimeState.Failed,
            ModelEvidence = new LocalAiModelEvidence(
                LocalAiModelAvailabilityState.Unknown,
                DateTimeOffset.UtcNow),
        };
        using var viewModel = CreateViewModel(
            snapshot, CreateUnrecommendedSparkHardware(), out _, out PermissionsPageRuntimeSource source);
        using (source)
        {
            await ActivateAndWaitForAvailabilityAsync(viewModel);

            Assert.True(viewModel.IsAvailabilityKnown);
            Assert.True(viewModel.IsLocalAiAvailable);
            Assert.True(viewModel.IsSetupAvailable);
            Assert.True(viewModel.CanRetrySetup);
        }
    }

    /// <summary>
    /// The same Spark with no managed installation still receives no default, so Local AI
    /// stays unavailable for a fresh setup on that SKU.
    /// </summary>
    [Fact]
    public async Task UnrecommendedSpark_WithNoManagedReceipt_StaysUnavailable()
    {
        LocalAiRuntimeSnapshot snapshot = CreateInstalledSnapshot() with
        {
            ModelId = null,
            State = LocalAiRuntimeState.NotInstalled,
            Ownership = LocalAiOwnership.None,
            ModelEvidence = new LocalAiModelEvidence(
                LocalAiModelAvailabilityState.Unknown,
                DateTimeOffset.UtcNow),
        };
        using var viewModel = CreateViewModel(
            snapshot, CreateUnrecommendedSparkHardware(), out _, out PermissionsPageRuntimeSource source);
        using (source)
        {
            await ActivateAndWaitForAvailabilityAsync(viewModel);

            Assert.True(viewModel.IsAvailabilityKnown);
            Assert.False(viewModel.IsLocalAiAvailable);
            Assert.False(viewModel.IsSetupAvailable);
            Assert.False(viewModel.CanRetrySetup);
            Assert.False(viewModel.CanApplyModel);
            // NotRecommendedForSku has no dedicated reason kind, so this currently surfaces the
            // generic Unknown copy. Asserted so the behavior is recorded rather than assumed.
            Assert.Equal(
                LocalInferenceUnavailableReasonKind.Unknown,
                viewModel.LocalAiUnavailableReason?.Kind);
        }
    }

    /// <summary>A fresh 32 GB Spark recommends its SKU default, Inkling 2 Mini (UD-IQ3_XXS), at 128K.</summary>
    [Fact]
    public async Task Spark32Gb_RecommendsInkling2Mini()
    {
        HostHardwareInfo hardware = Create32GbSparkHardware() with { LocalAiDiskSpace = new(256L << 30, 256L << 30, true) };
        using var viewModel = CreateViewModel(
            LocalAiRuntimeSnapshot.Initial(new Uri("http://127.0.0.1:18080"), DateTimeOffset.UtcNow),
            hardware, out _, out PermissionsPageRuntimeSource source);
        using (source)
        {
            await ActivateAndWaitForAvailabilityAsync(viewModel);

            Assert.True(viewModel.IsLocalAiAvailable);
            var option = Assert.Single(viewModel.ModelOptions, candidate => candidate.IsRecommended);
            Assert.Equal(LocalModelCatalog.Inkling2MiniIq3XxsModelId, option.ModelId);
            Assert.Equal(LocalModelCatalog.ReducedContextTokens, option.ContextTokens);
        }
    }

    /// <summary>
    /// The runtime refresh can publish the managed receipt after the availability probe has
    /// already read the earlier snapshot. Availability must be recomputed when that happens,
    /// otherwise a first visit leaves a Spark with no SKU default fixed at NotRecommendedForSku
    /// with Retry Setup and Change Model disabled and Recheck unavailable, until the page is reopened.
    /// </summary>
    [Fact]
    public async Task UnrecommendedSpark_WhenReceiptArrivesAfterAvailability_RecomputesAndKeepsRetrySetupReachable()
    {
        LocalAiRuntimeSnapshot pending = CreateInstalledSnapshot() with
        {
            ModelId = null,
            State = LocalAiRuntimeState.Failed,
            ModelEvidence = new LocalAiModelEvidence(
                LocalAiModelAvailabilityState.Unknown,
                DateTimeOffset.UtcNow),
        };
        var refreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new FakeLocalAiRuntime(pending)
        {
            RefreshDelay = refreshGate.Task,
            RefreshResult = pending with { ModelId = LocalModelCatalog.Bonsai2ModelId },
        };
        using var gatewaySource = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        using var viewModel = new LocalAiPageViewModel(
            runtime,
            gatewaySource,
            new FakeAppCommands(),
            new RecordingUiDispatcher(),
            new FixedHardwareProbe(CreateUnrecommendedSparkHardware()), new FakeLocalAiModelSwitcher());

        await ActivateAndWaitForAvailabilityAsync(viewModel);

        // The receipt has not been published yet, so the SKU alone leaves the entry point closed.
        Assert.False(viewModel.IsLocalAiAvailable);
        Assert.False(viewModel.CanRetrySetup);

        refreshGate.TrySetResult();
        await WaitForAsync(viewModel, () => viewModel.IsLocalAiAvailable);

        Assert.True(viewModel.IsSetupAvailable);
        Assert.True(viewModel.CanRetrySetup);
    }

    /// <summary>
    /// A receipt naming a model this catalog no longer knows reports that model's own failure,
    /// so the page explains what to fix instead of showing the SKU's generic message.
    /// </summary>
    [Fact]
    public async Task UnrecommendedSpark_WithUnknownReceiptModel_ReportsThatModelsReason()
    {
        LocalAiRuntimeSnapshot snapshot = CreateInstalledSnapshot() with
        {
            ModelId = "no-such-model-id",
        };
        using var viewModel = CreateViewModel(
            snapshot, CreateUnrecommendedSparkHardware(), out _, out PermissionsPageRuntimeSource source);
        using (source)
        {
            await ActivateAndWaitForAvailabilityAsync(viewModel);

            Assert.True(viewModel.IsAvailabilityKnown);
            Assert.False(viewModel.IsLocalAiAvailable);
            Assert.Equal(
                LocalInferenceUnavailableReasonKind.UnknownModel,
                viewModel.LocalAiUnavailableReason?.Kind);
        }
    }

    [Fact]
    public async Task EightGiBHardware_OffersSmallerProfileAndKeepsSetupAvailable()
    {
        const long gib = 1024L * 1024 * 1024;
        HostHardwareInfo hardware = new(Architecture.X64, 32 * gib, 24 * gib,
            [new GpuInfo(GpuVendor.Nvidia, "NVIDIA RTX 4060", 8 * gib, 8 * gib,
                CudaMajorVersion: 13, StableId: "GPU-synthetic-4060")], false, new(20 * gib, 20 * gib, true));
        using var viewModel = CreateViewModel(
            LocalAiRuntimeSnapshot.Initial(new Uri("http://127.0.0.1:18080"), DateTimeOffset.UtcNow),
            hardware, out _, out PermissionsPageRuntimeSource source);
        using (source)
        {
            await ActivateAndWaitForAvailabilityAsync(viewModel);
            Assert.True(viewModel.IsLocalAiAvailable);
            Assert.True(viewModel.CanRetrySetup);
            Assert.Null(viewModel.LocalAiUnavailableReason);
            Assert.Contains("Bonsai 2", viewModel.ProfileRecommendation!.SelectedModelName);
            Assert.Equal(8192, viewModel.ProfileRecommendation.ContextTokens);
            Assert.False(viewModel.ShowAvailabilityInfoBar);
        }
    }

    [Fact]
    public async Task OversizedInstalledModel_KeepsReplacementSetupReachableWithoutSwitchingReceipt()
    {
        const long gib = 1024L * 1024 * 1024;
        var hardware = new HostHardwareInfo(Architecture.X64, 32 * gib, 24 * gib,
            [new GpuInfo(GpuVendor.Nvidia, "NVIDIA RTX 4060", 8 * gib, 8 * gib,
                CudaMajorVersion: 13, StableId: "GPU-synthetic-4060")], false, new(20 * gib, 20 * gib, true));
        var installed = CreateInstalledSnapshot(LocalAiRuntimeState.Failed) with
        { ModelId = LocalModelCatalog.Default.Id };
        using var viewModel = CreateViewModel(installed, hardware, out _, out PermissionsPageRuntimeSource source);
        using (source)
        {
            await ActivateAndWaitForAvailabilityAsync(viewModel);
            Assert.True(viewModel.CanApplyModel);
            Assert.Contains(viewModel.ModelOptions, option => option.DisplayName.Contains("Bonsai 2"));
            Assert.DoesNotContain(viewModel.ModelOptions, option => option.ModelId == LocalModelCatalog.Default.Id);
            Assert.Equal(LocalModelCatalog.Default.DisplayName, viewModel.ModelName);
            Assert.Contains("Bonsai 2", viewModel.ProfileRecommendation!.SelectedModelName);
        }
    }

    [Fact]
    public async Task DiskShortage_RecheckRefreshesFactsAndEnablesSetup()
    {
        const long gib = 1024L * 1024 * 1024;
        var hardware = new HostHardwareInfo(Architecture.X64, 32 * gib, 24 * gib,
            [new GpuInfo(GpuVendor.Nvidia, "NVIDIA RTX 4060", 8 * gib, 8 * gib,
                CudaMajorVersion: 13, StableId: "GPU-synthetic-4060")], false, new(4 * gib, 4 * gib, true));
        var runtime = new FakeLocalAiRuntime(LocalAiRuntimeSnapshot.Initial(
            new Uri("http://127.0.0.1:18080"), DateTimeOffset.UtcNow));
        using var source = new PermissionsPageRuntimeSource(new FakePermissionsPageRuntimeHost());
        using var viewModel = new LocalAiPageViewModel(runtime, source, new FakeAppCommands(),
            new RecordingUiDispatcher(), new SequencedHardwareProbe(() => hardware,
                () => hardware with { LocalAiDiskSpace = new(16 * gib, 16 * gib, true) }), new FakeLocalAiModelSwitcher());
        await ActivateAndWaitForAvailabilityAsync(viewModel);
        Assert.Equal(LocalInferenceUnavailableReasonKind.InsufficientDiskSpace, viewModel.LocalAiUnavailableReason?.Kind);
        Assert.False(viewModel.CanRetrySetup);
        Assert.True(viewModel.CanRecheckAvailability);
        Assert.True(viewModel.RecheckAvailability());
        await WaitForAsync(viewModel, () => viewModel.IsLocalAiAvailable);
        Assert.True(viewModel.CanRetrySetup);
        Assert.False(viewModel.CanRecheckAvailability);
    }

    private static HostHardwareInfo CreateQualifiedHardware() =>
        new(
            Architecture.X64,
            TotalPhysicalMemoryBytes: 256_000_000_000,
            AvailablePhysicalMemoryBytes: 128_000_000_000,
            Gpus:
            [
                new GpuInfo(
                    GpuVendor.Nvidia,
                    "NVIDIA Test GPU",
                    GpuVisibleMemoryBytes: 128_000_000_000,
                    FreeGpuVisibleMemoryBytes: 128_000_000_000,
                    DriverVersion: "620.0",
                    CudaMajorVersion: 13,
                    StableId: "GPU-test"),
            ],
            VulkanAvailable: false);

    private static LocalAiRuntimeSnapshot CreateInstalledSnapshot(
        LocalAiRuntimeState state = LocalAiRuntimeState.Healthy)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string modelId = LocalModelCatalog.Models[0].Id;
        return new LocalAiRuntimeSnapshot(
            state,
            LocalAiOwnership.CompanionManaged,
            new Uri("http://127.0.0.1:18080"),
            "test",
            modelId,
            new LocalAiModelEvidence(
                LocalAiModelAvailabilityState.Verified,
                now,
                new string('0', 64),
                sizeBytes: 1),
            ProcessId: 1234,
            ProcessStartedAtUtc: now,
            Detail: null,
            UpdatedAtUtc: now,
            ContextLength: LocalModelCatalog.NativeContextTokens,
            KeyCachePrecision: KvCachePrecision.Q8_0,
            ValueCachePrecision: KvCachePrecision.Q8_0,
            DraftKeyCachePrecision: KvCachePrecision.Q8_0,
            DraftValueCachePrecision: KvCachePrecision.Q8_0);
    }

    private sealed class FixedHardwareProbe(HostHardwareInfo hardware) : IHostHardwareProbe
    {
        public HostHardwareInfo Probe() => hardware;
    }

    private sealed class FakeLocalAiModelSwitcher : ILocalAiModelSwitcher
    {
        public LocalInferencePlan? InstalledPlan { get; set; }
        public bool RequiresForce { get; init; }
        public bool BlockSwitch { get; init; }
        public Exception? SwitchFailure { get; init; }
        public int VerifyReports { get; init; }
        public TaskCompletionSource? Hold { get; init; }
        public List<string> Calls { get; } = [];
        public int LoadInstalledPlanCalls { get; private set; }
        public bool IsSwitching { get; private set; }
        public event EventHandler? IsSwitchingChanged;

        public Task<LocalInferencePlan?> LoadInstalledPlanAsync(CancellationToken ct)
        {
            LoadInstalledPlanCalls++;
            return Task.FromResult(InstalledPlan);
        }

        public Task<LocalAiModelSwitchTarget> PrepareCatalogAsync(HostHardwareInfo hardware, string modelId, CancellationToken ct)
        {
            Calls.Add($"catalog:{modelId}");
            return Task.FromResult(Target(hardware));
        }

        public Task<LocalAiModelSwitchTarget> PrepareCustomAsync(HostHardwareInfo hardware, string reference, CancellationToken ct)
        {
            Calls.Add($"custom:{reference}");
            return Task.FromResult(Target(hardware) with { RequiresForce = RequiresForce });
        }

        public async Task<LocalAiRuntimeSnapshot> SwitchAsync(
            LocalAiModelSwitchTarget target, bool force, IProgress<LocalAiModelSwitchProgress>? progress, CancellationToken ct)
        {
            Calls.Add($"switch:{force}");
            IsSwitching = true;
            IsSwitchingChanged?.Invoke(this, EventArgs.Empty);
            try
            {
                progress?.Report(new(LocalAiModelSwitchPhase.Downloading, 1, 10));
                for (long mib = 1; mib <= VerifyReports; mib++)
                    progress?.Report(new(LocalAiModelSwitchPhase.Verifying, mib << 20, (long)VerifyReports << 20));
                if (Hold is not null)
                {
                    progress?.Report(new(LocalAiModelSwitchPhase.StartingRuntime));
                    await Hold.Task;
                }
                if (BlockSwitch)
                    await Task.Delay(Timeout.Infinite, ct);
                if (SwitchFailure is not null)
                    throw SwitchFailure;
                return CreateInstalledSnapshot() with { ModelId = target.Plan.Model.Id };
            }
            finally
            {
                IsSwitching = false;
                IsSwitchingChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private static LocalAiModelSwitchTarget Target(HostHardwareInfo hardware)
        {
            LocalInferencePlan plan = LocalInferenceEligibility.Evaluate(hardware, LocalModelCatalog.Bonsai2ModelId).Plan!;
            return new LocalAiModelSwitchTarget(plan, "GPU-test", "NVIDIA Test GPU", 10, 128_000_000_000, false);
        }
    }

    private sealed class SequencedHardwareProbe(params Func<HostHardwareInfo>[] attempts) : IHostHardwareProbe
    {
        private readonly Queue<Func<HostHardwareInfo>> _attempts = new(attempts);

        public HostHardwareInfo Probe()
        {
            if (_attempts.Count == 0)
                throw new InvalidOperationException("No probe attempts configured.");
            return _attempts.Dequeue().Invoke();
        }
    }

    private sealed class BlockingFirstHardwareProbe(Func<HostHardwareInfo> secondAttempt) : IHostHardwareProbe
    {
        private readonly TaskCompletionSource _firstProbeStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseFirstProbe =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _attempts;

        public TaskCompletionSource FirstProbeStarted => _firstProbeStarted;

        public HostHardwareInfo Probe()
        {
            if (Interlocked.Increment(ref _attempts) == 1)
            {
                _firstProbeStarted.TrySetResult();
                _releaseFirstProbe.Task.GetAwaiter().GetResult();
                return HostHardwareInfo.Unknown;
            }

            return secondAttempt();
        }

        public void ReleaseFirstProbe() => _releaseFirstProbe.TrySetResult();
    }

    /// <summary>Blocks inside <see cref="Probe"/> until <paramref name="release"/> completes, so a
    /// test can observe the ViewModel's "checking" state before letting the probe resolve.</summary>
    private sealed class GatedHardwareProbe(Task release, Func<HostHardwareInfo> result) : IHostHardwareProbe
    {
        public HostHardwareInfo Probe()
        {
            release.GetAwaiter().GetResult();
            return result();
        }
    }

    /// <summary>Harness for the "installed model" (change-model / retry-setup) scenarios, which
    /// exercise runtime/model state independent of the hardware-availability probe.</summary>
    private sealed class LocalAiHarness : IDisposable
    {
        private readonly FakeLocalAiRuntime _runtime;
        private readonly PermissionsPageRuntimeSource _gatewaySource;
        private readonly RecordingUiDispatcher _dispatcher;

        public LocalAiHarness(
            LocalAiModelAvailabilityState modelState,
            LocalAiRuntimeState runtimeState = LocalAiRuntimeState.Healthy)
        {
            _runtime = new FakeLocalAiRuntime(CreateSnapshot(modelState, runtimeState));
            var gatewayHost = new FakePermissionsPageRuntimeHost();
            _gatewaySource = new PermissionsPageRuntimeSource(gatewayHost);
            Commands = new FakeAppCommands();
            _dispatcher = new RecordingUiDispatcher();
            ViewModel = new LocalAiPageViewModel(
                _runtime,
                _gatewaySource,
                Commands,
                _dispatcher,
                new FixedHardwareProbe(HostHardwareInfo.Unknown), new FakeLocalAiModelSwitcher());
        }

        public FakeAppCommands Commands { get; }
        public FakeLocalAiRuntime Runtime => _runtime;
        public LocalAiPageViewModel ViewModel { get; }

        public void Dispose()
        {
            ViewModel.Dispose();
            Commands.Dispose();
            _gatewaySource.Dispose();
            _dispatcher.Dispose();
            _runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        private static LocalAiRuntimeSnapshot CreateSnapshot(
            LocalAiModelAvailabilityState modelState,
            LocalAiRuntimeState runtimeState)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            LocalAiModelEvidence evidence = modelState switch
            {
                LocalAiModelAvailabilityState.Verified => new(
                    modelState,
                    now,
                    new string('a', 64),
                    1024),
                LocalAiModelAvailabilityState.Loaded => new(
                    modelState,
                    now,
                    new string('a', 64),
                    1024,
                    "test-model"),
                LocalAiModelAvailabilityState.NotInstalled => LocalAiModelEvidence.NotInstalled(now),
                _ => LocalAiModelEvidence.Unknown(now),
            };

            return new LocalAiRuntimeSnapshot(
                modelState is LocalAiModelAvailabilityState.Verified or LocalAiModelAvailabilityState.Loaded
                    ? runtimeState
                    : LocalAiRuntimeState.NotInstalled,
                modelState is LocalAiModelAvailabilityState.Verified or LocalAiModelAvailabilityState.Loaded
                    ? LocalAiOwnership.CompanionManaged
                    : LocalAiOwnership.None,
                new Uri("http://127.0.0.1:11983"),
                "test",
                "test-model",
                evidence,
                null,
                null,
                null,
                now);
        }
    }

    private sealed class FakeLocalAiRuntime(LocalAiRuntimeSnapshot snapshot) : ILocalAiRuntime
    {
        public bool RequiresNativeSelection { get; private set; }
        public event EventHandler? SelectionChanged;
        public void SetNativeSelectionRequired(bool required)
        {
            RequiresNativeSelection = required;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
        public bool HasReleasableOwnership { get; set; }
        public int ReleaseCount { get; private set; }
        public Task<LocalAiRuntimeSnapshot> ReleaseOwnershipAsync(CancellationToken cancellationToken = default)
        {
            ReleaseCount++;
            HasReleasableOwnership = false;
            return Task.FromResult(Snapshot);
        }
        private TaskCompletionSource<LocalAiRuntimeSnapshot>? _startCompletion;

        public LocalAiRuntimeSnapshot Snapshot { get; private set; } = snapshot;
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public int RestartCount { get; private set; }
        public LocalAiRuntimeSnapshot? StopResult { get; init; }
        public event EventHandler<LocalAiRuntimeSnapshotChangedEventArgs>? StateChanged
        {
            add { }
            remove { }
        }

        /// <summary>Makes <see cref="EnsureStartedAsync"/> await until <see cref="CompleteStart"/> is
        /// called, so tests can observe view-model state while a start is still in flight.</summary>
        public void BlockStart() =>
            _startCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void CompleteStart() => _startCompletion?.TrySetResult(Snapshot);

        public Task<LocalAiRuntimeSnapshot> ResumeAsync(CancellationToken cancellationToken = default) =>
            EnsureStartedAsync(cancellationToken);
        public Task<LocalAiRuntimeSnapshot> EnsureStartedAsync(CancellationToken cancellationToken = default)
        {
            StartCount++;
            return _startCompletion?.Task ?? Task.FromResult(Snapshot);
        }

        public Task<LocalAiRuntimeSnapshot> StopAsync(CancellationToken cancellationToken = default)
        {
            StopCount++;
            Snapshot = StopResult ?? Snapshot;
            return Task.FromResult(Snapshot);
        }

        public Task<LocalAiRuntimeSnapshot> RestartAsync(CancellationToken cancellationToken = default)
        {
            RestartCount++;
            return Task.FromResult(Snapshot);
        }

        /// <summary>Snapshot the refresh publishes, letting a test model a receipt that the runtime
        /// only resolves after construction.</summary>
        public LocalAiRuntimeSnapshot? RefreshResult { get; init; }

        /// <summary>Holds the refresh open until this completes, so a test can land the refresh
        /// after the availability probe has already read the earlier snapshot.</summary>
        public Task? RefreshDelay { get; init; }

        public async Task<LocalAiRuntimeSnapshot> RefreshAsync(CancellationToken cancellationToken = default)
        {
            if (RefreshDelay is { } delay)
                await delay.ConfigureAwait(false);
            Snapshot = RefreshResult ?? Snapshot;
            return Snapshot;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
