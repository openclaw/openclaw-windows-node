using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using OpenClaw.Connection;
using OpenClaw.Connection.NativeGateway;
using OpenClaw.SetupEngine;
using OpenClaw.SetupEngine.UI;
using OpenClaw.SetupEngine.UI.Controls;
using OpenClaw.SetupEngine.UI.Pages;
using OpenClaw.Shared;
using OpenClaw.TestSupport;
using OpenClaw.TestSupport.Gateway;
using OpenClawTray.Services;
using Xunit.Abstractions;

namespace OpenClaw.Tray.UITests;

/// <summary>Real product UI and operator protocol with synthetic provider replies and a non-launching native host.</summary>
[Collection(UICollection.Name)]
public sealed class NativeSharedFlowTests(UIThreadFixture ui, ITestOutputHelper output)
{
    private const string Token = "native-ui-loopback-fixture-not-a-production-token";
    private const string Model = "fixture/browse";
    private const string Family = "OpenClaw.Gateway_123456789abcd";

    [Theory]
    [InlineData("Native", ElementTheme.Dark)]
    [InlineData("Native", ElementTheme.Light)]
    [InlineData("Wsl", ElementTheme.Dark)]
    [InlineData("Wsl", ElementTheme.Light)]
    [InlineData("LocalExisting", ElementTheme.Dark)]
    [InlineData("LocalExisting", ElementTheme.Light)]
    [InlineData("Remote", ElementTheme.Dark)]
    [InlineData("Remote", ElementTheme.Light)]
    [InlineData("Unknown", ElementTheme.Dark)]
    public async Task Ready_GatewayRowAndStepsFollowHowTheGatewayWasReached(string kind, ElementTheme theme)
    {
        await WithNativeAsync(async (window, frame, registry, _, server, completed) =>
        {
            var page = Assert.IsType<AiSetupPage>(frame.Content);
            await WaitAsync(() => Find<ItemsControl>(page, "CandidateChoices").IsEnabled &&
                TestSupport.FindDescendants<SettingsCard>(Find<ItemsControl>(page, "CandidateChoices")).Any(),
                "native candidates");
            TestSupport.InvokeSettingsCardAction(page,
                Assert.Single(TestSupport.FindDescendants<SettingsCard>(Find<ItemsControl>(page, "CandidateChoices"))),
                "ChoiceAction_Click");
            await WaitAsync(() => completed.Count == 1, "native preparation publication before Ready");
            GatewayRecord? Describe(string id) => kind switch
            {
                "Native" => registry.GetById(id),
                "Wsl" => new GatewayRecord { Id = id, Url = "ws://127.0.0.1:18789", SetupManagedDistroName = "OpenClawGateway" },
                "LocalExisting" => new GatewayRecord { Id = id, Url = "ws://127.0.0.1:18789" },
                "Remote" => new GatewayRecord { Id = id, Url = "wss://gateway.example.test", FriendlyName = "Home lab" },
                _ => null,
            };
            var (title, summary, setUp) = kind switch
            {
                "Native" => ("Native Gateway running", "Hosted on this PC", OnboardingDesignStepState.Done),
                "Wsl" => ("WSL Gateway running", "Hosted on this PC in WSL", OnboardingDesignStepState.Done),
                "LocalExisting" => ("Gateway connected", "Running on this PC", OnboardingDesignStepState.Skipped),
                "Remote" => ("Remote Gateway connected", "Home lab", OnboardingDesignStepState.Skipped),
                _ => ("Gateway connected", "Verified for this setup", OnboardingDesignStepState.Done),
            };
            await WithPublishedReadyAsync(window, registry, server, Assert.Single(completed), theme,
                async (readyWindow, ready, _, _) =>
                {
                    Assert.Equal(title, Find<TextBlock>(ready, "GatewayTitle").Text);
                    Assert.Equal(summary, Find<TextBlock>(ready, "GatewaySummary").Text);
                    Assert.Equal(new[]
                    {
                        OnboardingDesignStepState.Done, setUp,
                        OnboardingDesignStepState.Done, OnboardingDesignStepState.Current,
                    }, (await OnboardingNativeProof.CompanionAsync(ready)).Steps.States!);
                    await SaveViewportsAsync(readyWindow, ready, $"ready-gateway-{kind}-{theme}");
                }, findGateway: Describe);
        });
    }

    [Theory]
    [InlineData(ElementTheme.Light, false)]
    [InlineData(ElementTheme.Dark, false)]
    [InlineData(ElementTheme.Light, true)]
    [InlineData(ElementTheme.Dark, true)]
    public async Task NativeInstall_UsesSharedAiVerificationAndOnlyOffersChat(ElementTheme theme, bool isolated)
    {
        await WithNativeAsync(async (window, frame, registry, runtime, server, completed) =>
        {
            var page = Assert.IsType<AiSetupPage>(frame.Content);
            await WaitAsync(() => Find<ItemsControl>(page, "CandidateChoices").IsEnabled &&
                TestSupport.FindDescendants<SettingsCard>(Find<ItemsControl>(page, "CandidateChoices")).Any(),
                "native candidates");
            Assert.Empty(registry.GetAll());
            Assert.Equal(Visibility.Collapsed, Find<StackPanel>(page, "LocalAiSection").Visibility);
            Assert.Equal(Visibility.Collapsed, Find<Expander>(page, "NativeRecovery").Visibility);
            Assert.Empty(Find<TextBlock>(page, "NativeOutput").Text);
            Assert.Equal(Visibility.Collapsed, Find<Button>(page, "LegacyButton").Visibility);
            var steps = (await OnboardingNativeProof.CompanionAsync(page)).Steps;
            Assert.Equal(new[]
            {
                OnboardingDesignStepState.Done, OnboardingDesignStepState.Done,
                OnboardingDesignStepState.Current, OnboardingDesignStepState.Upcoming,
            }, steps.States!);
            page.UpdateLayout();
            await ui.YieldToRenderAsync();
            await SaveViewportsAsync(window, page, $"native-shared-ai-Chat-{theme}");
            var card = Assert.Single(TestSupport.FindDescendants<SettingsCard>(Find<ItemsControl>(page, "CandidateChoices")));
            TestSupport.InvokeSettingsCardAction(page, card, "ChoiceAction_Click");
            await WaitAsync(() => completed.Count == 1, "native preparation publication before Ready");
            Assert.IsType<AiCompletionPage>(frame.Content);
            Assert.False(runtime.Running);
            Assert.Equal("native-ui", registry.ActiveGatewayId);
            if (isolated)
            {
                Assert.Equal(NativeGatewayPackageClient.IsolatedContract, registry.GetActive()!.NativeRuntimeContract);
                Assert.DoesNotContain(server.Requests, request => request.Method == "system.run");
                Assert.Contains(server.Requests, request => request.Method == "logs.tail");
                Assert.False(File.Exists(NativeGatewayPaths.GetConfigPath(registry, "native-ui")));
            }
            Assert.True(server.Requests.Count(request => request.Method == "openclaw.setup.verify") >= 3);
            Assert.DoesNotContain(server.Requests, request => request.Method == "wizard.start");
            await WithPublishedReadyAsync(window, registry, server, Assert.Single(completed), theme,
                async (readyWindow, ready, navigated, normalRuntime) =>
                {
                    var choices = Find<SetupFooterPanel>(ready, "ChatActionPanel");
                    Assert.Single(choices.Children);
                    AssertNoCompletionFooterActions(ready);
                    Assert.Null(ready.FindName("SkipButton"));
                    Assert.Null(ready.FindName("FinishButton"));
                    Assert.False(Find<InfoBar>(ready, "ErrorBar").IsOpen);
                    Assert.Same(Find<Button>(ready, "RecoveryButton"), Find<InfoBar>(ready, "ErrorBar").ActionButton);
                    Assert.Empty(navigated);
                    Assert.Null(ready.FindName("NativeSummary"));
                    Assert.Null(ready.FindName("NativeGatewaySummary"));
                    Assert.Null(ready.FindName("NativeCapabilitiesSummary"));
                    await SaveViewportsAsync(readyWindow, ready, $"native-shared-ready-Chat-{theme}");
                    var probes = server.Requests.Count(request => request.Method == "openclaw.setup.verify");
                    var starts = normalRuntime.Starts;
                    var stops = normalRuntime.Stops;
                    var target = Assert.IsType<Button>(ready.FindName("ChatAction"));
                    var handle = WinRT.Interop.WindowNative.GetWindowHandle(readyWindow);
                    var automationId = target.Name;
                    await Task.Run(() =>
                    {
                        var nativeWindow = System.Windows.Automation.AutomationElement.FromHandle(handle);
                        var nativeChoice = nativeWindow.FindFirst(System.Windows.Automation.TreeScope.Descendants,
                            new System.Windows.Automation.PropertyCondition(
                                System.Windows.Automation.AutomationElement.AutomationIdProperty, automationId));
                        Assert.NotNull(nativeChoice);
                        Assert.IsType<System.Windows.Automation.InvokePattern>(nativeChoice.GetCurrentPattern(
                            System.Windows.Automation.InvokePattern.Pattern)).Invoke();
                    });
                    await WaitAsync(() => navigated.Count == 1, "native destination navigation");
                    Assert.Equal(SetupNativeDestination.Chat, Assert.Single(navigated).Target.Destination);
                    Assert.Single(completed);
                    Assert.Equal(probes, server.Requests.Count(request => request.Method == "openclaw.setup.verify"));
                    Assert.Equal(starts, normalRuntime.Starts);
                    Assert.Equal(stops, normalRuntime.Stops);
                });
        }, theme: theme, isolated: isolated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfigurationChangeWithdrawsReadyWithoutReplayingSetup(bool duringMount)
    {
        await WithNativeAsync(async (window, frame, registry, _, server, completed) =>
        {
            var ai = Assert.IsType<AiSetupPage>(frame.Content);
            await WaitAsync(() => Find<ItemsControl>(ai, "CandidateChoices").IsEnabled &&
                TestSupport.FindDescendants<SettingsCard>(Find<ItemsControl>(ai, "CandidateChoices")).Any(),
                "AI candidate loaded");
            TestSupport.InvokeSettingsCardAction(ai,
                Assert.Single(TestSupport.FindDescendants<SettingsCard>(Find<ItemsControl>(ai, "CandidateChoices"))),
                "ChoiceAction_Click");
            await WaitAsync(() => completed.Count == 1, "setup preparation published");
            await WithPublishedReadyAsync(window, registry, server, Assert.Single(completed), ElementTheme.Light,
                async (readyWindow, _, navigated, runtime) =>
                {
                    var before = await WaitForRequestQuiescenceAsync(server);
                    var starts = runtime.Starts;
                    var stops = runtime.Stops;
                    await server.NotifyConfigurationChangedAsync();
                    var readyFrame = Assert.IsType<SetupShellLayout>(readyWindow.Content).Frame;
                    await WaitAsync(() => readyFrame.Content is AiCompletionPage recovery &&
                        Find<InfoBar>(recovery, "ErrorBar").IsOpen, "configuration event withdraws Ready");
                    Assert.Empty(navigated);
                    await AssertOnlyConfigurationRefreshAsync(server, before);
                    Assert.Equal(starts, runtime.Starts);
                    Assert.Equal(stops, runtime.Stops);
                }, invalidateDuringMount: duringMount, exerciseUnrelatedMetadata: true);
        }, isolated: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadyWithdrawalLogBlamesTheRevisionOnlyWhenItChanged(bool revisionChanged)
    {
        await WithNativeAsync(async (window, frame, registry, _, server, completed) =>
        {
            var ai = Assert.IsType<AiSetupPage>(frame.Content);
            await WaitAsync(() => Find<ItemsControl>(ai, "CandidateChoices").IsEnabled &&
                TestSupport.FindDescendants<SettingsCard>(Find<ItemsControl>(ai, "CandidateChoices")).Any(),
                "AI candidate loaded");
            TestSupport.InvokeSettingsCardAction(ai,
                Assert.Single(TestSupport.FindDescendants<SettingsCard>(Find<ItemsControl>(ai, "CandidateChoices"))),
                "ChoiceAction_Click");
            await WaitAsync(() => completed.Count == 1, "setup preparation published");
            OpenClawGatewayClient? client = null;
            await WithPublishedReadyAsync(window, registry, server, Assert.Single(completed), ElementTheme.Light,
                async (readyWindow, ready, navigated, _) =>
                {
                    var gateway = Assert.IsType<OpenClawGatewayClient>(client);
                    await WaitForRequestQuiescenceAsync(server);
                    var verified = System.Text.Json.Nodes.JsonNode.Parse(
                        (await ReadTrackedConfigurationAsync(gateway)).GetRawText())!.AsObject();
                    if (revisionChanged) verified["hash"] = "fixture-revision-after-verification";
                    var served = JsonSerializer.SerializeToElement(verified);
                    var revisionUnavailable = !revisionChanged;
                    server.OverrideConfigRead(_ => Volatile.Read(ref revisionUnavailable)
                        ? new { valid = false } : served);
                    var logMark = await MarkTrayLogAsync();
                    if (!revisionChanged)
                    {
                        // Open chat withdraws the proof through its own failed revision read and keeps Ready mounted.
                        var chat = Find<Button>(ready, "ChatAction");
                        typeof(AiReadyPage).GetMethod("OpenChat_Click", BindingFlags.NonPublic | BindingFlags.Instance)!
                            .Invoke(ready, [chat, new RoutedEventArgs()]);
                        await WaitAsync(() => Find<InfoBar>(ready, "ErrorBar").IsOpen &&
                            Find<ProgressBar>(ready, "BusyProgress").Visibility == Visibility.Collapsed,
                            "chat selection reports its failed revision read");
                        Volatile.Write(ref revisionUnavailable, false);
                    }
                    await gateway.RequestConfigAsync();
                    var readyFrame = Assert.IsType<SetupShellLayout>(readyWindow.Content).Frame;
                    await WaitAsync(() => readyFrame.Content is AiCompletionPage recovery &&
                        Find<InfoBar>(recovery, "ErrorBar").IsOpen, "configuration read withdraws Ready");
                    var cause = await WaitForReadinessInvalidationAsync(logMark);
                    if (revisionChanged)
                        Assert.Contains("the Gateway configuration revision changed after verification", cause);
                    else
                    {
                        Assert.DoesNotContain("revision changed", cause);
                        Assert.Contains("the Gateway configuration revision is unchanged", cause);
                    }
                    Assert.Empty(navigated);
                }, operatorClient: connected => client = connected);
        }, isolated: true);
    }

    [Fact]
    public async Task CompletionFailureIsTracedOncePerAttemptWithoutRawText()
    {
        await WithNativeAsync(async (window, frame, _, _, _, _) =>
        {
            await Assert.IsType<AiSetupPage>(frame.Content).CloseAsync();
            var proof = new GatewayAiSetupCompletion(SetupCompletionIntent.CustodianOnboarding,
                "native-ui", new string('A', 64), Model, "main", 1,
                IdentityBinding: new string('B', 64), SessionKey: "agent:main:main");
            var attempts = 0;
            using var owner = new SetupCompletionPreparation(proof,
                _ => Task.CompletedTask,
                (_, _) =>
                {
                    attempts++;
                    throw Assert.IsType<SetupNativeCompletionTimeoutException>(Activator.CreateInstance(
                        typeof(SetupNativeCompletionTimeoutException), BindingFlags.Instance | BindingFlags.NonPublic,
                        binder: null, args: [SetupNativeCompletionPhase.Verification, new IOException("private fixture content")],
                        culture: null));
                },
                (_, _) => throw new InvalidOperationException("Must not finalize"),
                (_, _) => throw new InvalidOperationException("Must not publish"));
            typeof(SetupWindow).GetField("_completionPreparation", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(window, owner);
            frame.Navigate(typeof(AiCompletionPage));
            var recovery = Assert.IsType<AiCompletionPage>(frame.Content);
            using var trace = new StringWriter();
            using var listener = new TextWriterTraceListener(trace);
            Trace.Listeners.Add(listener);
            try
            {
                int Reports()
                {
                    listener.Flush();
                    return trace.ToString().Split(
                        "Setup completion failed (SetupNativeCompletionTimeoutException; phase: Verification).").Length - 1;
                }
                await Assert.IsAssignableFrom<Task>(typeof(SetupWindow)
                    .GetMethod("ObservePreparationAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(window, [owner, false]));
                Assert.Equal(1, attempts);
                Assert.Equal(1, Reports());

                // Retry repaints the recorded failure before replaying; only the new attempt's failure is logged.
                var retry = Find<Button>(recovery, "RetryButton");
                Assert.Equal(Visibility.Visible, retry.Visibility);
                typeof(AiCompletionPage).GetMethod("Retry_Click", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(recovery, [retry, new RoutedEventArgs()]);
                await Assert.IsAssignableFrom<Task>(typeof(SetupWindow)
                    .GetField("_preparationTask", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window));
                Assert.Equal(2, attempts);
                Assert.Equal(2, Reports());
                Assert.DoesNotContain("private fixture content", trace.ToString());
            }
            finally { Trace.Listeners.Remove(listener); }
            window.Close();
            await WaitAsync(() => window.IsClosed, "setup closes after completion failure");
        }, isolated: true);
    }

    [Fact]
    public async Task FailedReturnFromFinishingKeepsDiagnosticsWithoutRestoringNavigation()
    {
        var collections = new List<FrameworkElement>();
        await WithNativeAsync(async (window, frame, _, runtime, _, completed) =>
        {
            await Assert.IsType<AiSetupPage>(frame.Content).CloseAsync();
            var proof = new GatewayAiSetupCompletion(SetupCompletionIntent.CustodianOnboarding,
                "native-ui", new string('A', 64), Model, "main", 1,
                IdentityBinding: new string('B', 64), SessionKey: "agent:main:main");
            using var owner = new SetupCompletionPreparation(proof,
                _ => Task.CompletedTask,
                (_, _) => throw new InvalidOperationException("Must not verify"),
                (_, _) => throw new InvalidOperationException("Must not finalize"),
                (_, _) => throw new InvalidOperationException("Must not publish"));
            typeof(SetupWindow).GetField("_completionPreparation", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(window, owner);
            frame.Navigate(typeof(AiCompletionPage));
            typeof(SetupWindow).GetMethod("RefreshCompletionRecovery", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(window, null);
            var recovery = Assert.IsType<AiCompletionPage>(frame.Content);
            var back = Find<Button>(recovery, "BackButton");
            await WaitAsync(() => back.IsLoaded, "finishing Back action loaded");
            runtime.DisposeFailure = new IOException("Synthetic native release failure");
            Invoke(back);
            await Assert.IsAssignableFrom<Task>(typeof(SetupWindow)
                .GetField("_preparationTask", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(window));
            Assert.Same(recovery, frame.Content);
            Assert.True(Find<InfoBar>(recovery, "ErrorBar").IsOpen);
            Assert.Equal(Visibility.Collapsed, Find<Button>(recovery, "RetryButton").Visibility);
            Assert.Equal(Visibility.Collapsed, back.Visibility);
            var collect = Find<Button>(recovery, "CollectLogsButton");
            Assert.Equal(Visibility.Visible, collect.Visibility);
            Assert.True(collect.IsEnabled);
            Invoke(collect);
            await WaitAsync(() => collections.Count == 1, "failed cleanup diagnostics callback");
            Assert.Same(recovery, Assert.Single(collections));
            foreach (var handler in new[] { "Retry_Click", "Back_Click" })
                typeof(AiCompletionPage).GetMethod(handler, BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(recovery, [recovery, new RoutedEventArgs()]);
            Assert.Same(recovery, frame.Content);
            Assert.Equal(Visibility.Collapsed, back.Visibility);
            Assert.Null(recovery.FindName("CloseButton"));
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENCLAW_UI_PROOF_DIR")))
            {
                window.AppWindow.Move(new(120, 120));
                OnboardingNativeProof.ActivateOwned(window);
                using (await OnboardingNativeProof.CaptureAsync(window, "finishing-cleanup-failed-diagnostics", output,
                    ["Finishing setup", "Collect logs"], requiredContent: recovery)) { }
            }
            window.Close();
            await WaitAsync(() => window.IsClosed, "failed cleanup can close setup from the title bar");
            Assert.Empty(completed);
        }, isolated: true, collectLogs: source =>
        {
            collections.Add(source);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task NativeApiUnavailable_StaysOnExplicitFallbackWithoutPublishing()
    {
        await WithNativeAsync(async (_, frame, registry, _, server, completed) =>
        {
            var page = Assert.IsType<AiSetupPage>(frame.Content);
            await WaitAsync(() => Find<Button>(page, "LegacyButton").Visibility == Visibility.Visible, "explicit unsupported fallback");
            Assert.Empty(registry.GetAll());
            Assert.Empty(completed);
            Assert.DoesNotContain(server.Requests, request => request.Method == "wizard.start");
        }, supported: false);
    }

    private static void AssertNoCompletionFooterActions(AiReadyPage page)
    {
        var root = Assert.IsType<Grid>(page.Content);
        var children = root.Children.OfType<FrameworkElement>().ToArray();
        // The footer row holds only the single Open chat action; no Return, Skip or Finish buttons.
        var footer = Assert.Single(children, element => Grid.GetRow(element) > 1);
        Assert.Same(page.FindName("ChatActionPanel"), footer);
        Assert.Same(page.FindName("ChatAction"), Assert.Single(TestSupport.FindDescendants<Button>(footer)));
        var header = children.Where(element => Grid.GetRow(element) == 0).ToArray();
        Assert.Empty(header.OfType<Button>());
        Assert.Empty(header.SelectMany(element => TestSupport.FindDescendants<Button>(element)));
        Assert.Empty(header.SelectMany(element => TestSupport.FindDescendants<SettingsCard>(element)));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public async Task NativeStartupUsesVisibleChoiceAndRetainsItAcrossRegistrationRetry(
        bool selectedStartup, bool failOnce, bool isolated)
    {
        var applications = new List<bool>();
        await WithNativeAsync(async (window, frame, registry, runtime, server, completed) =>
        {
            var ai = Assert.IsType<AiSetupPage>(frame.Content);
            await WaitAsync(() => Find<ItemsControl>(ai, "CandidateChoices").IsEnabled &&
                TestSupport.FindDescendants<SettingsCard>(Find<ItemsControl>(ai, "CandidateChoices")).Any(), "native AI choice");
            Assert.Empty(applications);
            var candidate = Assert.Single(TestSupport.FindDescendants<SettingsCard>(Find<ItemsControl>(ai, "CandidateChoices")));
            TestSupport.InvokeSettingsCardAction(ai, candidate, "ChoiceAction_Click");
            (int Stops, int Verifications)? beforeRetry = null;
            if (failOnce)
            {
                await WaitAsync(() => frame.Content is AiCompletionPage finishing &&
                    Find<InfoBar>(finishing, "ErrorBar").IsOpen &&
                    Find<Button>(finishing, "RetryButton").IsEnabled, "startup failure before Ready");
                var finishing = Assert.IsType<AiCompletionPage>(frame.Content);
                Assert.Empty(completed);
                Assert.Equal([selectedStartup], applications);
                Assert.Equal(selectedStartup, window.AutoStartAfterSetup);
                beforeRetry = (runtime.Stops,
                    server.Requests.Count(request => request.Method == "openclaw.setup.verify"));
                Assert.True(beforeRetry.Value.Stops > 0);
                Assert.True(beforeRetry.Value.Verifications >= 3);
                Invoke(Find<Button>(finishing, "RetryButton"));
            }
            await WaitAsync(() => completed.Count == 1, "startup choice applied before preparation publication");
            if (beforeRetry is { } finalized)
            {
                Assert.Equal(finalized.Stops, runtime.Stops);
                Assert.Equal(finalized.Verifications,
                    server.Requests.Count(request => request.Method == "openclaw.setup.verify"));
            }
            Assert.IsType<AiCompletionPage>(frame.Content);
            Assert.Equal(failOnce ? [selectedStartup, selectedStartup] : new[] { selectedStartup }, applications);
            Assert.Equal("native-ui", registry.ActiveGatewayId);
            var data = window.DataDir;
            using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "settings.json")));
            Assert.Equal(selectedStartup, saved.RootElement.GetProperty("AutoStart").GetBoolean());
        }, isolated: isolated, startupRegistrationAllowed: true,
            applyStartup: (enabled, _) =>
            {
                applications.Add(enabled);
                return failOnce && applications.Count == 1
                    ? Task.FromException(new IOException("Synthetic startup registration failure"))
                    : Task.CompletedTask;
            },
            beforeAi: async (window, frame) =>
            {
                await WaitAsync(() => frame.Content is CapabilitiesPage { IsLoaded: true }, "native capability choice");
                var page = Assert.IsType<CapabilitiesPage>(frame.Content);
                var row = Find<SettingsCard>(page, "StartupPreferenceRow");
                Assert.Equal(Visibility.Visible, row.Visibility);
                var toggle = Find<ToggleSwitch>(page, "StartupPreferenceToggle");
                row.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                await ui.YieldToRenderAsync();
                await OnboardingNativeProof.NextCompositionAsync();
                page.UpdateLayout();
                var scroll = Assert.Single(Assert.IsType<Grid>(page.Content).Children.OfType<ScrollViewer>());
                OnboardingNativeProof.AssertFullyVisible(toggle, scroll);
                toggle.IsOn = !selectedStartup;
                toggle.IsOn = selectedStartup;
                Assert.Equal(selectedStartup, window.AutoStartAfterSetup);
                Assert.Empty(applications);
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IsolatedConsoleGapOrFailureUsesExistingErrorRecoveryWithoutHostLog(bool unavailable)
    {
        const string oldLine = """{"_meta":{"name":"openclaw","path":{"method":"console.log"}},"message":"stale sign-in prompt"}""";
        const string currentLine = """{"_meta":{"name":"openclaw","path":{"method":"console.log"}},"message":"current provider guidance"}""";
        await WithNativeAsync(async (_, frame, registry, _, server, completed) =>
        {
            var page = Assert.IsType<AiSetupPage>(frame.Content);
            await WaitAsync(() => Find<InfoBar>(page, "ErrorBar").IsOpen &&
                Find<Expander>(page, "NativeRecovery").Visibility == Visibility.Visible, "isolated console recovery");
            var error = Find<InfoBar>(page, "ErrorBar").Message;
            Assert.Contains(unavailable ? "unavailable" : "skipped", error);
            Assert.Contains("terminal", error);
            Assert.DoesNotContain("stale sign-in prompt", Find<TextBlock>(page, "NativeOutput").Text);
            if (!unavailable) Assert.Contains("current provider guidance", Find<TextBlock>(page, "NativeOutput").Text);
            Assert.Contains(server.Requests, request => request.Method == "logs.tail");
            Assert.DoesNotContain(server.Requests, request => request.Method == "wizard.start");
            Assert.False(File.Exists(NativeGatewayPaths.GetConfigPath(registry, "native-ui")));
            Assert.Empty(registry.GetAll());
            Assert.Empty(completed);
        }, isolated: true, logReply: parameters =>
        {
            if (!parameters.TryGetProperty("cursor", out _))
                return new { file = "agent.log", cursor = 100, size = 100, lines = new[] { oldLine } };
            if (unavailable)
                return new { malformed = true };
            return new { file = "agent.log", cursor = 200, size = 200, skippedBytes = 10, lines = new[] { currentLine } };
        });
    }

    [Theory]
    [InlineData(ElementTheme.Light)]
    [InlineData(ElementTheme.Dark)]
    public async Task MinimumWindow_SharedAiAndVerifiedChatRemainsReachable(ElementTheme theme)
    {
        await WithNativeAsync(async (window, frame, registry, _, server, completed) =>
        {
            var page = Assert.IsType<AiSetupPage>(frame.Content);
            await WaitAsync(() => Find<ItemsControl>(page, "CandidateChoices").IsEnabled &&
                TestSupport.FindDescendants<SettingsCard>(Find<ItemsControl>(page, "CandidateChoices")).Any(), "minimum AI ready");
            await SetupWindowMinimumSizeTests.ResizeBelowMinimumAsync(window, ui, output, $"native-ai-{theme}");
            Assert.Equal(Visibility.Collapsed, Find<Expander>(page, "NativeRecovery").Visibility);
            page.UpdateLayout();
            await OnboardingNativeProof.NextCompositionAsync(TimeSpan.FromMilliseconds(400));
            var root = Assert.IsType<Grid>(window.Content);
            OnboardingNativeProof.AssertFullyVisible(Find<Button>(page, "RefreshButton"), root);
            await SettleCaptureAsync(window);
            await SetupWindowMinimumSizeTests.SaveViewportsAsync(window, page, ui, output, $"setup-minimum-shared-ai-{theme}");
            var card = Assert.Single(TestSupport.FindDescendants<SettingsCard>(Find<ItemsControl>(page, "CandidateChoices")));
            TestSupport.InvokeSettingsCardAction(page, card, "ChoiceAction_Click");
            await WaitAsync(() => completed.Count == 1, "minimum preparation completed");
            Assert.Equal("native-ui", registry.ActiveGatewayId);
            await WithPublishedReadyAsync(window, registry, server, Assert.Single(completed), theme,
                async (readyWindow, ready, navigated, _) =>
                {
                    await SetupWindowMinimumSizeTests.ResizeBelowMinimumAsync(readyWindow, ui, output, $"native-ready-{theme}");
                    Assert.Null(ready.FindName("NativeSummary"));
                    ready.UpdateLayout();
                    await OnboardingNativeProof.NextCompositionAsync(TimeSpan.FromMilliseconds(400));
                    var readyRoot = Assert.IsAssignableFrom<FrameworkElement>(readyWindow.Content);
                    Assert.Single(Find<SetupFooterPanel>(ready, "ChatActionPanel").Children);
                    OnboardingNativeProof.AssertFullyVisible((await OnboardingNativeProof.CompanionAsync(ready)).Steps, readyRoot);
                    await SetupWindowMinimumSizeTests.SaveViewportsAsync(
                        readyWindow, ready, ui, output, $"setup-minimum-ready-{theme}");
                    Assert.Empty(navigated);
                });
        }, theme: theme);
    }

    [Fact]
    public async Task NativeCancel_RetainsProfileAndNodeIdentityWithoutPublishing()
    {
        await WithNativeAsync(async (window, frame, registry, runtime, _, completed) =>
        {
            var page = Assert.IsType<AiSetupPage>(frame.Content);
            await WaitAsync(() => Find<InfoBar>(page, "ErrorBar").IsOpen &&
                Find<Expander>(page, "NativeRecovery").Visibility == Visibility.Visible, "native error before cancel");
            var recovery = Find<Expander>(page, "NativeRecovery");
            recovery.IsExpanded = true;
            await OnboardingNativeProof.NextCompositionAsync(TimeSpan.FromMilliseconds(400));
            Invoke(Assert.Single(TestSupport.FindDescendants<Button>(recovery), button => (string?)button.Tag == "CancelSetup"));
            await WaitAsync(() => frame.Content is CapabilitiesPage { IsLoaded: true }, "native cancel returns to access");
            Assert.Null(window.NativeSetupSession);
            Assert.False(runtime.Running);
            Assert.Empty(completed);
            Assert.Empty(registry.GetAll());
            Assert.True(File.Exists(NativeGatewayPaths.GetConfigPath(registry, "native-ui")));
            var identity = new DeviceIdentity(registry.GetIdentityDirectory("native-ui"));
            identity.LoadExisting();
            Assert.Equal("fixture-node-token", identity.NodeDeviceToken);
        }, failDetectionOnce: true);
    }

    [Fact]
    public async Task UncertainProviderCancellation_DoesNotRestartOrPublish()
    {
        await WithNativeAsync(async (_, frame, registry, runtime, server, completed) =>
        {
            var page = Assert.IsType<AiSetupPage>(frame.Content);
            await WaitAsync(() => Find<ItemsControl>(page, "CandidateChoices").IsEnabled &&
                TestSupport.FindDescendants<SettingsCard>(Find<ItemsControl>(page, "CandidateChoices")).Any(), "candidate");
            var card = Assert.Single(TestSupport.FindDescendants<SettingsCard>(Find<ItemsControl>(page, "CandidateChoices")));
            TestSupport.InvokeSettingsCardAction(page, card, "ChoiceAction_Click");
            var dialog = Assert.IsType<OpenClaw.SetupEngine.UI.Controls.ProviderSetupDialog>(
                typeof(AiSetupPage).GetField("_providerDialog", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(page));
            await WaitAsync(() => dialog.IsLoaded && dialog.CanSubmit &&
                dialog.Title?.ToString() == "Native provider input", "provider prompt");
            Assert.Equal(Visibility.Collapsed, Find<Expander>(dialog, "NativeRecovery").Visibility);
            var stops = runtime.Stops;
            Invoke(Find<Button>(dialog, "CancelButton"));
            await WaitAsync(() => server.Requests.Any(request => request.Method == "wizard.cancel"), "cancel request");
            var recovery = Find<Expander>(dialog, "NativeRecovery");
            await WaitAsync(() => recovery.Visibility == Visibility.Visible, "uncertain recovery");
            recovery.IsExpanded = true;
            await OnboardingNativeProof.NextCompositionAsync(TimeSpan.FromMilliseconds(400));
            Invoke(Assert.Single(TestSupport.FindDescendants<Button>(recovery), button => (string?)button.Tag == "RestartGateway"));
            await WaitAsync(() => Find<InfoBar>(dialog, "DialogError").IsOpen, "uncertain cancellation");
            Assert.Equal(stops, runtime.Stops);
            Assert.Single(server.Requests, request => request.Method == "openclaw.setup.activate.start");
            Assert.Empty(registry.GetAll());
            Assert.Empty(completed);
        }, holdProvider: true);
    }

    [Theory]
    [InlineData(ElementTheme.Light)]
    [InlineData(ElementTheme.Dark)]
    public async Task NativeRecovery_ErrorOnlyAndHiddenAgainAfterSuccessfulRefresh(ElementTheme theme)
    {
        await WithNativeAsync(async (window, frame, registry, _, _, completed) =>
        {
            var page = Assert.IsType<AiSetupPage>(frame.Content);
            var recovery = Find<Expander>(page, "NativeRecovery");
            await WaitAsync(() => Find<InfoBar>(page, "ErrorBar").IsOpen &&
                recovery.Visibility == Visibility.Visible, "native recovery error");
            await SetupWindowMinimumSizeTests.ResizeBelowMinimumAsync(window, ui, output, $"native-error-{theme}");
            recovery.IsExpanded = true;
            page.UpdateLayout();
            await OnboardingNativeProof.NextCompositionAsync(TimeSpan.FromMilliseconds(400));
            Assert.Equal(new[] { "OpenTerminal", "RestartGateway", "RestartAi", "CancelSetup" },
                TestSupport.FindDescendants<Button>(recovery).Where(button => button.Tag is string).Select(button => (string)button.Tag));
            await SettleCaptureAsync(window);
            await SetupWindowMinimumSizeTests.SaveViewportsAsync(window, page, ui, output, $"native-error-recovery-{theme}");
            Invoke(Find<Button>(page, "RefreshButton"));
            await WaitAsync(() => Find<ItemsControl>(page, "CandidateChoices").IsEnabled &&
                !Find<InfoBar>(page, "ErrorBar").IsOpen, "healthy native setup restored");
            Assert.Equal(Visibility.Collapsed, recovery.Visibility);
            Assert.False(recovery.IsExpanded);
            Assert.Empty(Find<TextBlock>(page, "NativeOutput").Text);
            var dialog = Assert.IsType<OpenClaw.SetupEngine.UI.Controls.ProviderSetupDialog>(
                typeof(AiSetupPage).GetField("_providerDialog", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(page));
            Assert.Equal(Visibility.Collapsed, Find<Expander>(dialog, "NativeRecovery").Visibility);
            await SettleCaptureAsync(window);
            await SetupWindowMinimumSizeTests.SaveViewportsAsync(window, page, ui, output, $"native-normal-after-recovery-{theme}");
            Assert.Empty(registry.GetAll());
            Assert.Empty(completed);
        }, theme: theme, failDetectionOnce: true);
    }

    private async Task WithNativeAsync(
        Func<SetupWindow, Frame, GatewayRegistry, Runtime, FixtureGatewayServer, List<SetupNativePreparation>, Task> assertion,
        ElementTheme theme = ElementTheme.Light, bool supported = true, bool holdProvider = false, bool failDetectionOnce = false,
        Func<string, JsonElement, object>? wizardReply = null, bool isolated = false,
        Func<JsonElement, object>? logReply = null, bool startupRegistrationAllowed = false,
        Func<bool, CancellationToken, Task>? applyStartup = null,
        Func<SetupWindow, Frame, Task>? beforeAi = null,
        Func<FrameworkElement, Task>? collectLogs = null)
    {
        OnboardingNativeProof.AssertIsolatedRoots();
        var detectionAttempts = 0;
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup((method, parameters) =>
        {
            if (method == "openclaw.setup.detect" && failDetectionOnce && detectionAttempts++ == 0)
                return new { malformed = true };
            if (wizardReply is not null && method.StartsWith("wizard.", StringComparison.Ordinal))
                return wizardReply(method, parameters);
            return method switch
            {
                "logs.tail" => logReply?.Invoke(parameters) ??
                    new { file = "fixture-agent.log", cursor = 0, size = 0, lines = Array.Empty<string>() },
                "openclaw.setup.detect" => new
                {
                    candidates = new[] { new { kind = "existing-model", label = "Fixture native AI", detail = "Synthetic provider", modelRef = Model, recommended = true } },
                    manualProviders = Array.Empty<object>(), workspace = "fixture", setupComplete = true, configuredModel = Model,
                },
                "openclaw.setup.activate.start" when holdProvider => JsonSerializer.SerializeToElement(new
                {
                    sessionId = parameters.GetProperty("sessionId").GetString(), done = false, status = "running",
                    step = new { id = "native-input", type = "text", title = "Native provider input", executor = "client" },
                }),
                "openclaw.setup.activate.start" => new
                {
                    sessionId = parameters.GetProperty("sessionId").GetString(), done = true, status = "done",
                    modelActivation = new { modelRef = Model, gatewayRestartRequired = false },
                },
                "openclaw.setup.verify" => new { ok = true, modelRef = Model, latencyMs = 1 },
                "wizard.cancel" => new { status = holdProvider ? "running" : "cancelled" },
                _ => throw new InvalidOperationException("Unexpected native UI fixture method."),
            };
        }, supported), Token);
        using var temp = new TempDirectory("native-shared-ui-");
        var data = temp.Combine("data");
        var registry = new GatewayRegistry(data);
        var configPath = NativeGatewayPaths.GetConfigPath(registry, "native-ui");
        if (!isolated)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            File.WriteAllText(configPath, JsonSerializer.Serialize(new
            {
                gateway = new { mode = "local", bind = "loopback", port = server.Endpoint.Port,
                    auth = new { mode = "token", token = Token } },
            }));
        }
        var identity = new DeviceIdentity(registry.GetIdentityDirectory("native-ui"));
        identity.Initialize();
        identity.StoreDeviceTokenForRole("node", "fixture-node-token");
        var runtime = new Runtime(server);
        var service = new NativeGatewaySetupService(registry, new Resolver(), new Host(isolated, server.Endpoint.Port), () => runtime);
        await using var native = await service.PrepareAsync(new("native-ui", server.Endpoint.Port, Family)
        {
            Contract = isolated ? NativeGatewayContract.IsolatedSessionV1 : NativeGatewayContract.Legacy,
        }, default);
        var setupConfig = temp.Combine("setup.json");
        File.WriteAllText(setupConfig, JsonSerializer.Serialize(new SetupConfig()));
        await ui.RunOnUIAsync(async () =>
        {
            var resources = OnboardingWindowsFlowTests.LoadProgressResources(Environment.GetEnvironmentVariable("OPENCLAW_REPO_ROOT")!);
            Application.Current.Resources.MergedDictionaries.Add(resources);
            SetupWindow? window = null;
            var completed = new List<SetupNativePreparation>();
            try
            {
                window = OnboardingNativeProof.CreateWindow(() => new SetupWindow(configPath: setupConfig,
                    dataDir: data, localDataDir: temp.Combine("local"), commandLineArgs: [],
                    startupRegistrationAllowed: startupRegistrationAllowed,
                    applyNativeStartup: applyStartup ??
                        ((_, _) => throw new InvalidOperationException("No OS startup changes in this fixture.")),
                    collectLogs: collectLogs,
                    publishNativePreparation: (preparation, _) =>
                    {
                        Assert.Equal(native.Record.Id, registry.ActiveGatewayId);
                        Assert.False(runtime.Running);
                        Assert.IsType<AiCompletionPage>(Find<Frame>(Assert.IsType<Grid>(window!.Content), "RootFrame").Content);
                        completed.Add(preparation);
                        return Task.CompletedTask;
                    }));
                window.SelectGatewayRoute(SetupGatewayRoute.Native);
                if (beforeAi is null)
                    await NavigatePreparedAiAsync(window, native);
                else
                    window.NavigateToCapabilities();
                window.Activate();
                window.AppWindow.Move(new(-32000, -32000));
                var root = Assert.IsType<Grid>(window.Content);
                await OnboardingNativeProof.ApplyThemeSurfaceAsync(root, theme);
                var frame = Find<Frame>(root, "RootFrame");
                if (beforeAi is not null)
                {
                    await beforeAi(window, frame);
                    await NavigatePreparedAiAsync(window, native);
                }
                await WaitAsync(() => frame.Content is AiSetupPage { IsLoaded: true }, "shared native AI mounted");
                await assertion(window, frame, registry, runtime, server, completed);
            }
            finally
            {
                if (window is not null) { window.Close(); await window.CleanupCompleted; }
                Application.Current.Resources.MergedDictionaries.Remove(resources);
            }
        });
    }

    private static async Task NavigatePreparedAiAsync(SetupWindow window, NativeGatewaySetupSession native)
    {
        await using var preparation = await GatewayAiPreparation.PrepareNativeAsync(native, CancellationToken.None);
        var page = new NativeGatewaySetupPage();
        Action<NativeAiPreparation> navigate = prepared =>
            typeof(SetupWindow).GetMethod("NavigateToNativeAiSetup", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(window, [native, prepared]);
        Func<CancellationToken, Task> authorize = native.AuthorizeAsync;
        await Assert.IsAssignableFrom<Task>(
            typeof(NativeGatewaySetupPage).GetMethod("CompleteAiPreparationAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(page, [preparation, null, native.IsIsolated ? native.Record : null,
                    authorize, native.LifetimeToken, navigate, CancellationToken.None]));
    }

    private async Task WithPublishedReadyAsync(SetupWindow setupWindow, GatewayRegistry registry,
        FixtureGatewayServer server, SetupNativePreparation preparation, ElementTheme theme,
        Func<SetupReadyWindow, AiReadyPage, List<SetupNativeCompletion>, Runtime, Task> assertion,
        bool invalidateDuringMount = false, bool exerciseUnrelatedMetadata = false,
        Func<string, GatewayRecord?>? findGateway = null, Action<OpenClawGatewayClient>? operatorClient = null)
    {
        var data = Assert.IsType<string>(typeof(SetupWindow).GetProperty("DataDir",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(setupWindow));
        var normalRuntime = new Runtime(server);
        await using var manager = new GatewayConnectionManager(
            new CredentialResolver(DeviceIdentityFileReader.Instance), new GatewayClientFactory(),
            registry, NullLogger.Instance, nativeGatewayRuntime: normalRuntime);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var startupOccurrence = server.Requests.Count(request => request.Method == "agents.list") + 1;
        await manager.ConnectAsync(preparation.Verification.GatewayId, deadline.Token);
        // Connect completes before the client's initial background reads. Drain their final request
        // before asserting that Ready invalidation and navigation issue no new requests.
        await server.WaitForCompletedRequestAsync("agents.list", occurrence: startupOccurrence,
            cancellationToken: deadline.Token);
        operatorClient?.Invoke(Assert.IsType<OpenClawGatewayClient>(manager.OperatorClient));
        Task<SetupVerifiedNativeRoute> VerifyAsync(CancellationToken ct) =>
            SetupNativeCompletionVerifier.VerifyAsync(data, preparation.Verification, ct, manager, captureReadiness: true);
        var store = new SetupDashboardHandoffStore(data);
        var handle = store.IssuePreparation(preparation);
        var navigated = new List<SetupNativeCompletion>();
        var failures = new List<SetupNativeLaunchFailure>();
        SetupReadyWindow? readyWindow = null;
        SetupReadyObservation? observation = null;
        try
        {
            readyWindow = OnboardingNativeProof.CreateWindow(() => new SetupReadyWindow(VerifyAsync,
                (choice, _) => { navigated.Add(choice); return Task.CompletedTask; },
                binding => observation = new SetupReadyObservation(manager, registry, null, binding,
                    () => readyWindow!.DispatcherQueue.TryEnqueue(() => readyWindow.Invalidate())),
                () => Assert.IsType<SetupReadyObservation>(observation).RequireCurrent(),
                () => throw new InvalidOperationException("No Connection navigation expected."),
                findGateway));
            SetupWindowMinimumSizeTests.AssertInitialWindowSize(readyWindow, output);
            readyWindow.Activate();
            readyWindow.AppWindow.Move(new(-32000, -32000));
            var readyFrame = Assert.IsType<SetupShellLayout>(readyWindow.Content).Frame;
            async Task AssertUnrelatedMetadataPreservesReadyAsync()
            {
                var page = Assert.IsType<AiReadyPage>(readyFrame.Content);
                var requests = await WaitForRequestQuiescenceAsync(server);
                var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var client = Assert.IsType<OpenClawGatewayClient>(manager.OperatorClient);
                EventHandler observer = (_, _) => received.TrySetResult();
                client.ModelCatalogInvalidated += observer;
                try
                {
                    await server.NotifyChatMetadataChangedAsync();
                    await received.Task.WaitAsync(deadline.Token);
                    await ui.YieldToRenderAsync();
                    Assert.Same(page, readyFrame.Content);
                    AssertNoNewRequests(server, requests);
                    Assert.Empty(navigated);
                }
                finally { client.ModelCatalogInvalidated -= observer; }
            }
            var launcher = new SetupNativeHandoffLauncher(() => registry.GetActive(),
                (_, ct) => VerifyAsync(ct),
                (_, _) => throw new InvalidOperationException("Preparation must not select a destination."),
                failures.Add,
                showPreparing: (_, _) => { readyWindow.ShowPreparing(); return Task.CompletedTask; },
                verifyPreparation: (_, ct) => readyWindow.VerifyAsync(ct),
                showReady: async (route, ct) =>
                {
                    await readyWindow.ShowReadyAsync(route, ct);
                    var pending = Assert.IsType<AiReadyPage>(readyFrame.Content);
                    Assert.NotEqual("All set!", Find<TextBlock>(pending, "Heading").Text);
                    Assert.Equal(Visibility.Collapsed, Find<SetupFooterPanel>(pending, "ChatActionPanel").Visibility);
                    Assert.Empty(navigated);
                    if (exerciseUnrelatedMetadata)
                        await AssertUnrelatedMetadataPreservesReadyAsync();
                    if (invalidateDuringMount)
                    {
                        var requests = await WaitForRequestQuiescenceAsync(server);
                        await server.NotifyConfigurationChangedAsync();
                        await WaitAsync(() => readyFrame.Content is AiCompletionPage,
                            "configuration event invalidates pending mount");
                        await AssertOnlyConfigurationRefreshAsync(server, requests);
                    }
                },
                readyConsumed: readyWindow.CommitPresentation);
            var opened = await launcher.OpenAsync(store, handle, ct: deadline.Token);
            if (invalidateDuringMount)
            {
                Assert.False(opened);
                Assert.Single(failures);
                Assert.Empty(navigated);
                Assert.IsType<AiCompletionPage>(readyFrame.Content);
                return;
            }
            Assert.True(opened);
            Assert.Empty(failures);
            Assert.Equal(SetupHandoffAcquisitionStatus.Invalid, store.Acquire(handle).Status);
            var ready = Assert.IsType<AiReadyPage>(readyFrame.Content);
            Assert.Equal("All set!", Find<TextBlock>(ready, "Heading").Text);
            if (exerciseUnrelatedMetadata)
            {
                await AssertUnrelatedMetadataPreservesReadyAsync();
                Assert.Equal(Visibility.Visible, Find<SetupFooterPanel>(ready, "ChatActionPanel").Visibility);
            }
            await OnboardingNativeProof.ApplyThemeSurfaceAsync(
                Assert.IsType<Grid>(Assert.IsType<SetupShellLayout>(readyWindow.Content).Content), theme);
            await ui.YieldToRenderAsync();
            await assertion(readyWindow, ready, navigated, normalRuntime);
        }
        finally
        {
            observation?.Dispose();
            if (readyWindow is not null)
            {
                if (!readyWindow.IsClosed) readyWindow.Close();
                await readyWindow.CleanupCompleted;
            }
        }
    }

    private static T Find<T>(FrameworkElement owner, string name) where T : FrameworkElement => Assert.IsType<T>(owner.FindName(name));
    private static Task WaitAsync(Func<bool> condition, string label) => TestSupport.WaitForRenderedConditionAsync(condition, label);

    private static async Task<JsonElement> ReadTrackedConfigurationAsync(OpenClawGatewayClient client)
    {
        var received = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<JsonElement> observer = (_, config) => received.TrySetResult(config);
        client.ConfigUpdated += observer;
        try
        {
            await client.RequestConfigAsync();
            return await received.Task.WaitAsync(RequestQuietTimeout);
        }
        finally { client.ConfigUpdated -= observer; }
    }

    private const string ReadinessInvalidatedPrefix = "[setup-ready] Readiness invalidated: ";

    // Logger writes on a background channel; a persisted mark proves earlier queued lines are already written.
    private static async Task<string> MarkTrayLogAsync()
    {
        var mark = $"[test] readiness log mark {Guid.NewGuid():N}";
        Logger.Info(mark);
        await WaitAsync(() => ReadTrayLog().Contains(mark, StringComparison.Ordinal), "tray log mark is written");
        return mark;
    }

    private static async Task<string> WaitForReadinessInvalidationAsync(string mark)
    {
        string? cause = null;
        await WaitAsync(() => (cause = ReadTrayLog().Split('\n')
            .SkipWhile(line => !line.Contains(mark, StringComparison.Ordinal))
            .FirstOrDefault(line => line.Contains(ReadinessInvalidatedPrefix, StringComparison.Ordinal))) is not null,
            "readiness invalidation reaches the tray log");
        return cause!.Trim();
    }

    private static string ReadTrayLog()
    {
        try
        {
            using var stream = new FileStream(Logger.LogFilePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return new StreamReader(stream).ReadToEnd();
        }
        catch (IOException) { return ""; }
    }

    private const string RequestQuietWindowVariable = "OPENCLAW_UI_REQUEST_QUIET_MS";
    private const string RequestQuietTimeoutVariable = "OPENCLAW_UI_REQUEST_QUIET_TIMEOUT_SECONDS";
    // Longer than the client's 500 ms delayed post-hello batch.
    private static readonly TimeSpan RequestQuietWindow =
        int.TryParse(Environment.GetEnvironmentVariable(RequestQuietWindowVariable), out var ms) && ms > 0
            ? TimeSpan.FromMilliseconds(ms) : TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RequestQuietTimeout =
        int.TryParse(Environment.GetEnvironmentVariable(RequestQuietTimeoutVariable), out var s) && s > 0
            ? TimeSpan.FromSeconds(s) : TimeSpan.FromSeconds(15);

    private static async Task<int> WaitForRequestQuiescenceAsync(FixtureGatewayServer server)
    {
        var total = Stopwatch.StartNew();
        var quiet = Stopwatch.StartNew();
        var count = server.Requests.Count;
        while (quiet.Elapsed < RequestQuietWindow)
        {
            if (total.Elapsed > RequestQuietTimeout)
                Assert.Fail($"Fixture Gateway requests did not go quiet within {RequestQuietTimeout}. Latest: " +
                    string.Join(", ", server.Requests.Skip(Math.Max(0, count - 10)).Select(request => request.Method)));
            await Task.Delay(50);
            var now = server.Requests.Count;
            if (now != count) { count = now; quiet.Restart(); }
        }
        return count;
    }

    private static void AssertNoNewRequests(FixtureGatewayServer server, int before) =>
        Assert.True(server.Requests.Count == before,
            $"Expected no new Gateway requests; got: {string.Join(", ", server.Requests.Skip(before).Select(request => request.Method))}");

    private static async Task AssertOnlyConfigurationRefreshAsync(FixtureGatewayServer server, int before)
    {
        // config.changed refreshes the normal client's roster independently of Ready invalidation.
        var occurrence = server.Requests.Take(before).Count(request => request.Method == "agents.list") + 1;
        using var deadline = new CancellationTokenSource(RequestQuietTimeout);
        try
        {
            await server.WaitForCompletedRequestAsync("agents.list", occurrence: occurrence,
                cancellationToken: deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            // The handoff launcher handles cancellation as recovery; a test timeout must escape it.
            Assert.Fail("Timed out waiting for the configuration roster refresh. Requests: " +
                string.Join(", ", server.Requests.Skip(before).Select(request => request.Method)));
        }
        Assert.Equal(["agents.list"], server.Requests.Skip(before).Select(request => request.Method));
    }

    private static void Invoke(Button button) =>
        Assert.IsAssignableFrom<IInvokeProvider>(
            FrameworkElementAutomationPeer.CreatePeerForElement(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private async Task<WizardPage> EnterFallbackAsync(Frame frame)
    {
        var ai = Assert.IsType<AiSetupPage>(frame.Content);
        var legacy = Find<Button>(ai, "LegacyButton");
        await WaitAsync(() => legacy.Visibility == Visibility.Visible && legacy.IsEnabled, "explicit fallback offered");
        Invoke(legacy);
        await WaitAsync(() => frame.Content is WizardPage { IsLoaded: true }, "native fallback mounted");
        var wizard = Assert.IsType<WizardPage>(frame.Content);
        await WaitAsync(() => Find<Button>(wizard, "PrimaryButton").IsEnabled &&
            Find<TextBlock>(wizard, "TitleText").Text == "Native fallback question", "native fallback started");
        return wizard;
    }

    private static object FallbackQuestion(string sessionId = "native-fallback") => new
    {
        sessionId, done = false, status = "running",
        step = new { id = "native-question", type = "note", title = "Native fallback question", message = "Synthetic local fixture." },
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeFallback_FinalSigtermStaysAnError(bool isolated)
    {
        const string terminalError = "Error: TUI exited from signal SIGTERM";
        var nextRequests = 0;
        await WithNativeAsync(async (window, frame, registry, _, server, completed) =>
        {
            var wizard = await EnterFallbackAsync(frame);
            Invoke(Find<Button>(wizard, "PrimaryButton"));
            await WaitAsync(() =>
                Find<TextBlock>(wizard, "TitleText").Text == "done" &&
                Find<Button>(wizard, "PrimaryButton").IsEnabled, "native final acknowledgement");
            Invoke(Find<Button>(wizard, "PrimaryButton"));
            await WaitAsync(() =>
                ReferenceEquals(frame.Content, wizard) &&
                Find<TextBlock>(wizard, "ErrorText").Text == terminalError &&
                Equals(Find<Button>(wizard, "PrimaryButton").Content, "Start wizard again"),
                "native final SIGTERM stays an error");
            Assert.Equal(Visibility.Visible, Find<TextBlock>(wizard, "ErrorText").Visibility);
            Assert.Equal("Wizard needs attention", Find<TextBlock>(wizard, "StatusText").Text);
            Assert.NotNull(window.NativeSetupSession);
            Assert.False(window.NativeSetupSession.IsPublished);
            Assert.Empty(registry.GetAll());
            Assert.Empty(completed);
            Assert.Equal(2, nextRequests);
            Assert.Equal(2, server.Requests.Count(request => request.Method == "wizard.next"));
        }, supported: false, isolated: isolated, wizardReply: (method, _) => method switch
        {
            "wizard.start" => FallbackQuestion(),
            "wizard.next" when ++nextRequests == 1 => new
            {
                sessionId = "native-fallback", done = false, status = "running",
                stepIndex = 1, totalSteps = 2,
                step = new { id = "done", type = "note", title = "done", message = "Finish setup." },
            },
            "wizard.next" => new { sessionId = "native-fallback", done = true, status = "done", error = terminalError },
            "wizard.cancel" => new { status = "cancelled" },
            _ => throw new InvalidOperationException("Unexpected wizard request."),
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeFallback_RejectsNextAndCancelAfterOwnershipChanges(bool isolated)
    {
        await WithNativeAsync(async (_, frame, registry, runtime, server, completed) =>
        {
            var wizard = await EnterFallbackAsync(frame);
            Assert.Single(server.Requests, request => request.Method == "wizard.start");
            runtime.Provenance = GatewayEndpointProvenanceKind.UnknownListener;
            Invoke(Find<Button>(wizard, "PrimaryButton"));
            await WaitAsync(() => Find<TextBlock>(wizard, "ErrorText").Visibility == Visibility.Visible, "ownership rejection");
            Assert.DoesNotContain(server.Requests, request => request.Method is "wizard.next" or "wizard.cancel");
            Assert.Equal(0, runtime.Disposals);
            Assert.Empty(registry.GetAll());
            Assert.Empty(completed);
        }, supported: false, isolated: isolated, wizardReply: (method, _) => method == "wizard.cancel"
            ? new { status = "cancelled" } : FallbackQuestion());
    }

    [Fact]
    public async Task NativeFallback_PositiveNextAndPageCleanupKeepTheWindowRuntimeOwner()
    {
        Runtime? ownedRuntime = null;
        await WithNativeAsync(async (window, frame, registry, runtime, server, completed) =>
        {
            ownedRuntime = runtime;
            var wizard = await EnterFallbackAsync(frame);
            Invoke(Find<Button>(wizard, "PrimaryButton"));
            await WaitAsync(() => server.Requests.Any(request => request.Method == "wizard.next") &&
                Find<Button>(wizard, "PrimaryButton").IsEnabled, "native fallback next");
            frame.Navigate(typeof(Page));
            var cleanup = typeof(WizardPage).GetMethod("CancelAndWaitAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var closing = Assert.IsAssignableFrom<Task>(cleanup.Invoke(wizard, null));
            Assert.Same(closing, cleanup.Invoke(wizard, null));
            await closing;
            await WaitAsync(() => server.ActiveConnectionCount == 0, "fallback socket disposed");
            Assert.Single(server.Requests, request => request.Method == "wizard.next");
            Assert.Single(server.Requests, request => request.Method == "wizard.cancel");
            Assert.Equal(0, runtime.Disposals);
            Assert.NotNull(window.NativeSetupSession);
            Assert.Empty(registry.GetAll());
            Assert.Empty(completed);
        }, supported: false, wizardReply: (method, _) => method == "wizard.cancel"
            ? new { status = "cancelled" } : FallbackQuestion());
        Assert.Equal(1, Assert.IsType<Runtime>(ownedRuntime).Disposals);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WizardMore_BuildAndResetBeforeMountKeepOneExpansionButton(bool gatewayMore)
    {
        await ui.ResetContainerAsync();
        await ui.RunOnUIAsync(async () =>
        {
            var resources = OnboardingWindowsFlowTests.LoadProgressResources(Environment.GetEnvironmentVariable("OPENCLAW_REPO_ROOT")!);
            Application.Current.Resources.MergedDictionaries.Add(resources);
            WizardPage? wizard = null;
            try
            {
                wizard = new WizardPage();
                var select = Find<ListView>(wizard, "SelectOptions");
                var panel = Assert.IsType<StackPanel>(Find<Border>(wizard, "StepCard").Child);
                var originalChildren = panel.Children.ToArray();
                Assert.False(wizard.IsLoaded);
                Assert.Null(wizard.XamlRoot);
                Assert.Null(select.Parent);

                const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
                typeof(WizardPage).GetField("_stepType", flags)!.SetValue(wizard, "select");
                var build = typeof(WizardPage).GetMethod("BuildOptions", flags)!;
                var reset = typeof(WizardPage).GetMethod("ResetInputs", flags)!;
                var moreField = typeof(WizardPage).GetField("_moreOptionsButton", flags)!;
                var options = gatewayMore
                    ? new[] { new { value = "skip", label = "Skip for now" }, new { value = "__more", label = "More" } }
                    : new[] { new { value = "skip", label = "Skip for now" } }
                        .Concat(Enumerable.Range(1, 6).Select(i => new { value = $"provider-{i}", label = $"Provider {i}" })).ToArray();
                var step = JsonSerializer.SerializeToElement(new { options });
                string[] expectedVisible = gatewayMore
                    ? ["skip"]
                    : ["skip", "provider-1", "provider-2", "provider-3", "provider-4", "provider-5"];

                Button Build()
                {
                    Assert.True(Assert.IsType<bool>(build.Invoke(wizard, [step, default(JsonElement)])));
                    Assert.Equal(expectedVisible, select.Items.Cast<ListViewItem>()
                        .Select(item => Assert.IsType<WizardOptionValue>(item.Tag).Value));
                    var builtMore = Assert.Single(panel.Children.OfType<Button>());
                    Assert.Same(builtMore, moreField.GetValue(wizard));
                    Assert.Same(builtMore, panel.Children[panel.Children.IndexOf(select) + 1]);
                    return builtMore;
                }

                var previousMore = Build();
                reset.Invoke(wizard, null);
                Assert.Null(moreField.GetValue(wizard));
                Assert.Empty(select.Items);
                Assert.Equal(originalChildren, panel.Children.ToArray());
                var more = Build();
                Assert.NotSame(previousMore, more);
                Assert.False(wizard.IsLoaded);
                ui.Container.Children.Add(wizard);
                await WaitAsync(() => wizard.IsLoaded && more.IsLoaded, "pre-mount More button loaded");
                if (!gatewayMore)
                {
                    Invoke(more);
                    Assert.Null(moreField.GetValue(wizard));
                    Assert.DoesNotContain(more, panel.Children);
                    Assert.Equal(["skip", "provider-1", "provider-2", "provider-3", "provider-4", "provider-5", "provider-6"],
                        select.Items.Cast<ListViewItem>().Select(item => Assert.IsType<WizardOptionValue>(item.Tag).Value));
                }
            }
            finally
            {
                if (wizard is not null)
                {
                    ui.Container.Children.Remove(wizard);
                    await Assert.IsAssignableFrom<Task>(typeof(WizardPage)
                        .GetMethod("CancelAndWaitAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(wizard, null));
                }
                Application.Current.Resources.MergedDictionaries.Remove(resources);
            }
        });
    }

    [Fact]
    public async Task NativeFallback_GatewayMoreRejectsAnOverlappingContinue()
    {
        using var nextStarted = new ManualResetEventSlim();
        using var releaseNext = new ManualResetEventSlim();
        try
        {
            await WithNativeAsync(async (_, frame, _, _, server, _) =>
            {
                var wizard = await EnterFallbackAsync(frame);
                var moreField = typeof(WizardPage)
                    .GetField("_moreOptionsButton", BindingFlags.NonPublic | BindingFlags.Instance)!;
                Button? more = null;
                await TestSupport.WaitForRenderedConditionAsync(
                    () => (more = moreField.GetValue(wizard) as Button) is { IsLoaded: true },
                    "Gateway More button loaded",
                    () => $"field={(moreField.GetValue(wizard) is Button b ? $"Button(Parent={b.Parent?.GetType().Name ?? "null"}, IsLoaded={b.IsLoaded}, XamlRoot={(b.XamlRoot is null ? "null" : "set")})" : "null")}, page.IsLoaded={wizard.IsLoaded}");
                var continueButton = Find<Button>(wizard, "PrimaryButton");

                Invoke(more!);
                Assert.True(nextStarted.Wait(TimeSpan.FromSeconds(5)));
                await WaitAsync(() => !continueButton.IsEnabled, "Continue disabled while More is in flight");

                var overlapping = Assert.IsAssignableFrom<Task>(typeof(WizardPage)
                    .GetMethod("SendCurrentAnswerAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(wizard, [false]));
                await overlapping;
                Assert.Single(server.Requests, request => request.Method == "wizard.next");

                releaseNext.Set();
                await WaitAsync(() => continueButton.IsEnabled, "Continue restored after More completes");
                Assert.Single(server.Requests, request => request.Method == "wizard.next");
            }, supported: false, wizardReply: (method, _) => method switch
            {
                "wizard.start" => new
                {
                    sessionId = "native-fallback",
                    done = false,
                    status = "running",
                    step = new
                    {
                        id = "native-question",
                        type = "select",
                        title = "Native fallback question",
                        message = "Synthetic local fixture.",
                        options = new[]
                        {
                            new { value = "skip", label = "Skip for now" },
                            new { value = "__more", label = "More" },
                        },
                    },
                },
                "wizard.next" => WaitForMoreReply(),
                "wizard.cancel" => new { status = "cancelled" },
                _ => throw new InvalidOperationException($"Unexpected wizard method: {method}"),
            });
        }
        finally
        {
            releaseNext.Set();
        }

        object WaitForMoreReply()
        {
            nextStarted.Set();
            Assert.True(releaseNext.Wait(TimeSpan.FromSeconds(10)));
            return new
            {
                sessionId = "native-fallback",
                done = false,
                status = "running",
                step = new
                {
                    id = "native-question-expanded",
                    type = "select",
                    title = "Native fallback question",
                    message = "Synthetic local fixture.",
                    options = new[]
                    {
                        new { value = "skip", label = "Skip for now" },
                        new { value = "provider", label = "Provider" },
                    },
                },
            };
        }
    }

    [Fact]
    public async Task NativeFallback_StaleBindingCannotSendThroughReplacement()
    {
        var starts = 0;
        await WithNativeAsync(async (_, frame, _, _, server, _) =>
        {
            var wizard = await EnterFallbackAsync(frame);
            var connection = typeof(WizardPage).GetField("_connection", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(wizard);
            var generation = typeof(WizardPage).GetField("_operationGeneration", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(wizard);
            await Assert.IsAssignableFrom<Task>(typeof(WizardPage).GetMethod("StartOverAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(wizard, null));
            Assert.NotSame(connection, typeof(WizardPage).GetField("_connection", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(wizard));
            Assert.Equal(2, server.Requests.Count(request => request.Method == "wizard.start"));
            var before = await WaitForRequestQuiescenceAsync(server);
            var request = Assert.IsAssignableFrom<Task>(typeof(WizardPage).GetMethod("SendWizardRequestAsync",
                BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(wizard,
                    [connection, generation, "wizard.next", new { sessionId = "native-fallback-1" }, 1000]));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
            AssertNoNewRequests(server, before);
        }, supported: false, wizardReply: (method, _) => method == "wizard.cancel"
            ? new { status = "cancelled" }
            : FallbackQuestion("native-fallback-" + Interlocked.Increment(ref starts)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeFallback_OptionalPolicyUsesAuthenticatedWrapperForCancelConfigAndHealth(bool loseAfterCancel)
    {
        Runtime? nativeRuntime = null;
        await WithNativeAsync(async (_, frame, registry, runtime, server, completed) =>
        {
            nativeRuntime = runtime;
            var wizard = await EnterFallbackAsync(frame);
            await WaitForRequestQuiescenceAsync(server);
            Invoke(Find<Button>(wizard, "PrimaryButton"));
            await WaitAsync(() => loseAfterCancel
                ? Find<TextBlock>(wizard, "ErrorText").Visibility == Visibility.Visible
                : frame.Content is CompletePage { IsLoaded: true }, "compatibility policy outcome");
            var requests = server.Requests.ToArray();
            var cancel = Array.FindIndex(requests, request => request.Method == "wizard.cancel");
            Assert.True(cancel >= 0);
            if (loseAfterCancel)
            {
                Assert.DoesNotContain(requests.Skip(cancel + 1), request => request.Method is "config.get" or "health");
                Assert.Empty(registry.GetAll());
            }
            else
            {
                Assert.Contains(requests.Skip(cancel + 1), request => request.Method == "config.get");
                Assert.Contains(requests.Skip(cancel + 1), request => request.Method == "health");
                Assert.Equal("native-ui", registry.ActiveGatewayId);
            }
            Assert.Empty(completed);
        }, supported: false, wizardReply: (method, _) =>
        {
            if (method == "wizard.cancel" && loseAfterCancel)
                nativeRuntime!.Provenance = GatewayEndpointProvenanceKind.UnknownListener;
            return method switch
            {
                "wizard.start" => FallbackQuestion(),
                "wizard.cancel" => new { status = "cancelled" },
                _ => new { sessionId = "native-fallback", done = false, status = "running",
                    step = new { id = "optional", type = "note", title = "Optional apps" } },
            };
        });
    }

    private static async Task SettleCaptureAsync(Window window)
    {
        var root = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
        foreach (var mascot in TestSupport.FindDescendants<OpenClaw.SetupEngine.UI.Controls.OnboardingMascot>(root))
            mascot.IsAnimationEnabled = false;
        root.UpdateLayout();
        await OnboardingNativeProof.NextCompositionAsync(TimeSpan.FromMilliseconds(400));
    }

    private async Task SaveViewportsAsync(Window window, Page page, string name)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENCLAW_UI_PROOF_DIR"))) return;
        await SettleCaptureAsync(window);
        var root = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
        var scroll = Assert.Single(Assert.IsType<Grid>(page.Content).Children.OfType<ScrollViewer>());
        var original = scroll.VerticalOffset;
        var offset = 0d;
        var index = 0;
        try
        {
            do
            {
                scroll.ChangeView(null, offset, null, disableAnimation: true);
                await WaitAsync(() => Math.Abs(scroll.VerticalOffset - offset) < 1, "native proof viewport");
                root.UpdateLayout();
                await ui.YieldToRenderAsync();
                await OnboardingArtworkRenderingTests.SaveProofAsync(root, $"{name}-{++index:D2}", output);
                if (offset >= scroll.ScrollableHeight) break;
                offset = Math.Min(offset + scroll.ViewportHeight, scroll.ScrollableHeight);
            } while (index < 8);
            Assert.True(offset >= scroll.ScrollableHeight);
        }
        finally
        {
            scroll.ChangeView(null, original, null, disableAnimation: true);
            await ui.YieldToRenderAsync();
        }
    }

    private sealed class Resolver : INativeGatewayPackageResolver
    {
        public Task<NativeGatewayPackage> ResolveAsync(CancellationToken ct) =>
            Task.FromResult(new NativeGatewayPackage(Family, "0.0.0.1", @"C:\fixture\openclaw.exe", @"C:\fixture\clawctl.exe"));
        public string ResolveDataPath(string path) => path;
    }

    private sealed class Host(bool isolated, int port) : INativeGatewaySetupHost
    {
        public Task<NativeGatewayContract> DetectContractAsync(NativeGatewayPackage p, CancellationToken ct) =>
            Task.FromResult(isolated ? NativeGatewayContract.IsolatedSessionV1 : NativeGatewayContract.Legacy);
        public Task<IsolatedGatewayConfiguration> PrepareIsolatedConfigurationAsync(
            NativeGatewayPackage p, int preferred, CancellationToken ct) => Task.FromResult(new IsolatedGatewayConfiguration(port, Token));
        public Task<IsolatedGatewayConfiguration> CheckIsolatedPairingConfigurationAsync(
            NativeGatewayPackage p, CancellationToken ct) => Task.FromResult(new IsolatedGatewayConfiguration(port, Token));
        public Task ApplyIsolatedCapabilitiesAsync(NativeGatewayPackage p, IReadOnlyList<string> commands, CancellationToken ct) => Task.CompletedTask;
        public Task PreparePackageAsync(NativeGatewayPackage p, IReadOnlyDictionary<string, string> env, CancellationToken ct) => Task.CompletedTask;
        public Task ValidateConfigurationAsync(NativeGatewayPackage p, IReadOnlyDictionary<string, string> env, CancellationToken ct) => Task.CompletedTask;
        public Task VerifyHealthAsync(NativeGatewayPackage p, IReadOnlyDictionary<string, string> env, CancellationToken ct) => Task.CompletedTask;
        public Task<string> ListDevicePairingRequestsAsync(NativeGatewayPackage p, IReadOnlyDictionary<string, string> env, CancellationToken ct) => throw new InvalidOperationException("No package CLI in fixture.");
        public Task<string> ApproveDevicePairingAsync(NativeGatewayPackage p, string id, IReadOnlyDictionary<string, string> env, CancellationToken ct) => throw new InvalidOperationException("No package CLI in fixture.");
        public IDisposable OpenRecoveryTerminal(NativeGatewayPackage p, IReadOnlyDictionary<string, string> env) => throw new InvalidOperationException("No terminal in fixture.");
    }

    private sealed class Runtime(FixtureGatewayServer server) : INativeGatewayRuntime
    {
        public bool Running { get; private set; }
        public int Starts { get; private set; }
        public int Stops { get; private set; }
        public int Disposals { get; private set; }
        public Exception? DisposeFailure { get; set; }
        public GatewayEndpointProvenanceKind Provenance { get; set; } = GatewayEndpointProvenanceKind.ExpectedManagedGateway;
        public GatewayEndpointProvenance Inspect(GatewayRecord record) => new(Provenance, server.Endpoint.Port);
        public Task<GatewayEndpointProvenance> InspectAsync(GatewayRecord record, CancellationToken ct) => Task.FromResult(Inspect(record));
        public Task EnsureRunningAsync(GatewayRecord record, CancellationToken ct) { Starts++; Running = true; return Task.CompletedTask; }
        public async Task StopAsync(CancellationToken ct) { Stops++; Running = false; await server.CloseConnectionsAsync(ct); }
        public async ValueTask DisposeAsync()
        {
            Disposals++;
            await StopAsync(default);
            if (DisposeFailure is { } failure)
            {
                DisposeFailure = null;
                throw failure;
            }
        }
    }
}
