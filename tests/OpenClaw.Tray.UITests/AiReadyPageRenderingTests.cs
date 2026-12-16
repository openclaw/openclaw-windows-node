using System.Reflection;
using System.Text.Json;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenClaw.Connection;
using OpenClaw.SetupEngine;
using OpenClaw.SetupEngine.UI;
using OpenClaw.SetupEngine.UI.Controls;
using OpenClaw.SetupEngine.UI.Pages;
using OpenClaw.TestSupport;
using OpenClawTray.Helpers;
using OpenClawTray.Services;
using Xunit.Abstractions;

namespace OpenClaw.Tray.UITests;

/// <summary>Synthetic rendering only. Never activates a destination, connects a Gateway, or finalizes setup.</summary>
[Collection(UICollection.Name)]
public sealed class AiReadyPageRenderingTests(UIThreadFixture ui, ITestOutputHelper output)
{
    [Fact]
    public async Task FinishingFailureMergesReadinessRefreshWithoutBypassingRetryGuards()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new AiCompletionPage();
            var retries = 0;
            var refreshes = 0;
            var collections = 0;
            var collection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            page.ShowFailure();
            Func<FrameworkElement, Task> collectLogs = async source =>
            {
                Assert.Same(page, source);
                collections++;
                await collection.Task;
            };
            page.ConfigureRecovery(() =>
            {
                refreshes++;
                page.ShowFailure(retry: () => retries++);
            }, collectLogs);
            var readiness = Assert.IsType<Button>(page.FindName("RetryButton"));
            var collect = Assert.IsType<Button>(page.FindName("CollectLogsButton"));
            Assert.Equal(Visibility.Visible, readiness.Visibility);
            Assert.Equal(Visibility.Visible, collect.Visibility);
            var check = typeof(AiCompletionPage).GetMethod("Retry_Click", BindingFlags.Instance | BindingFlags.NonPublic)!;
            check.Invoke(page, [readiness, new RoutedEventArgs()]);
            Assert.Equal(1, refreshes);
            Assert.Equal(1, retries);
            page.ConfigureRecovery(() =>
            {
                refreshes++;
                page.ShowFailure();
            }, collectLogs);
            check.Invoke(page, [readiness, new RoutedEventArgs()]);
            Assert.Equal(2, refreshes);
            Assert.Equal(1, retries);
            var click = typeof(AiCompletionPage).GetMethod("CollectLogs_Click", BindingFlags.Instance | BindingFlags.NonPublic)!;
            click.Invoke(page, [collect, new RoutedEventArgs()]);
            click.Invoke(page, [collect, new RoutedEventArgs()]);
            page.ConfigureRecovery(() => refreshes++, collectLogs);
            Assert.False(collect.IsEnabled);
            click.Invoke(page, [collect, new RoutedEventArgs()]);
            Assert.Equal(1, collections);
            Assert.Equal(2, refreshes);
            Assert.Equal(1, retries);
            collection.SetResult();
            await TestSupport.WaitForRenderedConditionAsync(() => collect.IsEnabled, "log collection settles");

            page.ConfigureRecovery(() => refreshes++, _ => Task.FromException(new IOException("private fixture content")));
            click.Invoke(page, [collect, new RoutedEventArgs()]);
            await TestSupport.WaitForRenderedConditionAsync(
                () => Assert.IsType<TextBlock>(page.FindName("DiagnosticsStatus")).Visibility == Visibility.Visible,
                "log collection failure is visible");
            var status = Assert.IsType<TextBlock>(page.FindName("DiagnosticsStatus"));
            Assert.Contains("IOException", status.Text);
            Assert.DoesNotContain("private fixture content", status.Text);
            Assert.True(collect.IsEnabled);
            Assert.Equal(1, retries);
            Assert.Null(page.FindName("RefreshButton"));
            Assert.Null(page.FindName("CloseButton"));
        });
    }

    [Theory]
    [InlineData(SetupNativeCompletionPhase.PageDrain, "Closing the previous AI setup page timed out.")]
    [InlineData(SetupNativeCompletionPhase.Connection, "Connecting to the native Gateway timed out.")]
    [InlineData(SetupNativeCompletionPhase.ModelRecovery, "Waiting for Local AI recovery timed out.")]
    [InlineData(SetupNativeCompletionPhase.ModelVerification, "Verifying the selected AI model timed out.")]
    [InlineData(SetupNativeCompletionPhase.Verification, "Verification timed out or was cancelled.")]
    public async Task FinishingFailureRetainsSafePhaseGuidanceAndReadinessRecovery(
        SetupNativeCompletionPhase phase, string expected)
    {
        await ui.RunOnUIAsync(() =>
        {
            var page = new AiCompletionPage();
            var refreshed = 0;
            var error = Assert.IsType<SetupNativeCompletionTimeoutException>(Activator.CreateInstance(
                typeof(SetupNativeCompletionTimeoutException), BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null, args: [phase, new IOException("private fixture content")], culture: null));
            using var trace = new StringWriter();
            using var listener = new System.Diagnostics.TextWriterTraceListener(trace);
            System.Diagnostics.Trace.Listeners.Add(listener);
            try
            {
                page.ShowFailure(error: error);
                page.ConfigureRecovery(() => refreshed++, collectLogs: null);
                listener.Flush();
                Assert.StartsWith(expected, Assert.IsType<TextBlock>(page.FindName("Detail")).Text);
                Assert.DoesNotContain("private fixture content", trace.ToString());
                Assert.DoesNotContain("Setup completion failed", trace.ToString());
                Assert.False(Assert.IsType<ProgressBar>(page.FindName("Progress")).Visibility == Visibility.Visible);
                Assert.Equal(Visibility.Collapsed, Assert.IsType<Button>(page.FindName("BackButton")).Visibility);
                var readiness = Assert.IsType<Button>(page.FindName("RetryButton"));
                Assert.Equal(Visibility.Visible, readiness.Visibility);
                typeof(AiCompletionPage).GetMethod("Retry_Click", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(page, [readiness, new RoutedEventArgs()]);
                Assert.Equal(1, refreshed);
                Assert.Null(page.FindName("CloseButton"));
            }
            finally { System.Diagnostics.Trace.Listeners.Remove(listener); }
        });
    }

    [Theory]
    [InlineData(ElementTheme.Light)]
    [InlineData(ElementTheme.Dark)]
    public async Task OpenReadyAndRestartProgressFollowLiveAppThemeWithoutRemounting(ElementTheme initialTheme)
    {
        OnboardingNativeProof.AssertIsolatedRoots();
        await ui.RunOnUIAsync(async () =>
        {
            var resources = OnboardingWindowsFlowTests.LoadProgressResources(
                Environment.GetEnvironmentVariable("OPENCLAW_REPO_ROOT")!);
            Application.Current.Resources.MergedDictionaries.Add(resources);
            string? preference = initialTheme == ElementTheme.Light
                ? SettingsManager.AppThemeLight : SettingsManager.AppThemeDark;
            var applied = new List<Window>();
            var manager = new WindowManager(ui.Dispatcher, new WindowManagerCallbacks(
                GetAppState: () => null, GetAppNotificationService: () => null,
                GetConnectionManager: () => null, GetGatewayRegistry: () => null,
                GetSettings: () => null, GetGatewayDirectConnectService: () => null,
                GetLocalAiRuntime: () => null, GetNodeService: () => null,
                GetPageActivator: () => null,
                GetPendingChatSessionKey: () => null, GetStartupArgs: () => null,
                IsDeepLinkArg: _ => false, RequiresSetup: () => false,
                Connect: () => { }, Disconnect: () => { },
                SettingsSaved: (_, _) => { }, AdvancedSetupRequested: (_, _) => { },
                SetupCompleted: (_, _) => { },
                ApplyTheme: window =>
                {
                    if (window is not null) applied.Add(window);
                    ThemeHelper.ApplyTheme(window, preference);
                }));
            SetupReadyWindow? ready = null;
            try
            {
                var proof = new GatewayAiSetupCompletion(SetupCompletionIntent.CustodianOnboarding,
                    "synthetic-theme", new string('A', 64), "synthetic/model", "main", 1,
                    IdentityBinding: new string('B', 64), SessionKey: "agent:main:main");
                ready = OnboardingNativeProof.CreateWindow(() => new SetupReadyWindow(
                    ct => VerifySyntheticAsync(proof, ct),
                    (_, _) => throw new InvalidOperationException("Must not navigate"),
                    _ => new Observation(), () => { }, () => { }));
                typeof(WindowManager).GetField("_readyWindow", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(manager, ready);
                ready.Activate();
                ready.AppWindow.Move(new(-32000, -32000));
                manager.ShowSetupRestartProgress();
                var progress = Assert.IsType<SetupLoadingWindow>(
                    typeof(WindowManager).GetField("_restartProgressWindow", BindingFlags.NonPublic | BindingFlags.Instance)!
                        .GetValue(manager));
                progress.AppWindow.Move(new(-32000, -32000));
                await ready.ShowReadyAsync(await VerifySyntheticAsync(proof, CancellationToken.None), CancellationToken.None);
                ready.CommitPresentation();
                var shell = Assert.IsType<OpenClaw.SetupEngine.UI.Controls.SetupShellLayout>(ready.Content);
                var frame = shell.Frame;
                var page = Assert.IsType<AiReadyPage>(frame.Content);
                var readyRoot = Assert.IsType<Grid>(page.Content);
                var progressRoot = Assert.IsType<SetupLoadingView>(progress.Content);
                foreach (var theme in new[] { initialTheme, initialTheme == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light })
                {
                    preference = theme == ElementTheme.Light ? SettingsManager.AppThemeLight : SettingsManager.AppThemeDark;
                    applied.Clear();
                    manager.ApplyThemeToOpenWindows();
                    await TestSupport.WaitForRenderedConditionAsync(
                        () => readyRoot.ActualTheme == theme && progressRoot.ActualTheme == theme,
                        "Ready and restart progress reflect the live app theme");
                    Assert.Equal(2, applied.Count);
                    Assert.Contains(ready, applied);
                    Assert.Contains(progress, applied);
                    Assert.Equal(theme, shell.RequestedTheme);
                    Assert.Equal(theme, progressRoot.RequestedTheme);
                    Assert.Same(page, frame.Content);
                    output.WriteLine($"Live theme {theme}: Ready={readyRoot.ActualTheme}; restart progress={progressRoot.ActualTheme}.");
                }
                ready.Invalidate();
                var recovery = Assert.IsType<AiCompletionPage>(frame.Content);
                preference = initialTheme == ElementTheme.Light ? SettingsManager.AppThemeLight : SettingsManager.AppThemeDark;
                manager.ApplyThemeToOpenWindows();
                await TestSupport.WaitForRenderedConditionAsync(
                    () => recovery.ActualTheme == initialTheme && progressRoot.ActualTheme == initialTheme,
                    "Ready recovery reflects the live app theme");
                preference = null;
                manager.ApplyThemeToOpenWindows();
                await ui.YieldToRenderAsync();
                Assert.Equal(ElementTheme.Default, shell.RequestedTheme);
                Assert.Equal(ElementTheme.Default, progressRoot.RequestedTheme);
                applied.Clear();
                manager.BeginShutdown();
                preference = SettingsManager.AppThemeDark;
                manager.ApplyThemeToOpenWindows();
                Assert.Empty(applied);
                Assert.Equal(ElementTheme.Default, shell.RequestedTheme);
                Assert.Equal(ElementTheme.Default, progressRoot.RequestedTheme);
            }
            finally
            {
                try { await manager.CloseForShutdownAsync(); }
                finally
                {
                    if (ready is { IsClosed: false }) { ready.Close(); await ready.CleanupCompleted; }
                    Application.Current.Resources.MergedDictionaries.Remove(resources);
                }
            }
        });
    }

    [Theory]
    [InlineData(ElementTheme.Light)]
    [InlineData(ElementTheme.Dark)]
    public async Task VerifiedReadyPage_ShowsChatActionWithoutIssuingOrFinalizing(ElementTheme theme)
    {
        OnboardingNativeProof.AssertIsolatedRoots();
        using var temp = new TempDirectory("native-ready-proof-");
        var data = temp.Combine("data");
        var config = new SetupConfig();
        config.WindowsNodeContext.Enabled = false;
        var configPath = temp.Combine("config.json");
        File.WriteAllText(configPath, JsonSerializer.Serialize(config));
        var registry = new GatewayRegistry(data);
        var gateway = registry.AddOrUpdate(new() { Id = "synthetic-ready", Url = "wss://synthetic.example/control/" });
        registry.SetActive(gateway.Id);
        registry.Save();
        var identity = new OpenClaw.Shared.DeviceIdentity(registry.GetIdentityDirectory(gateway.Id));
        identity.Initialize();
        var proof = new GatewayAiSetupCompletion(SetupCompletionIntent.CustodianOnboarding,
            gateway.Id, GatewayDashboardBinding.Capture(gateway), "synthetic/model", "synthetic", 1,
            IdentityBinding: SetupCompletionAuthority.CaptureIdentity(registry.GetIdentityDirectory(gateway.Id), identity.DeviceId),
            SessionKey: "agent:synthetic:main");
        await ui.RunOnUIAsync(async () =>
        {
            var resources = OnboardingWindowsFlowTests.LoadProgressResources(
                Environment.GetEnvironmentVariable("OPENCLAW_REPO_ROOT")!);
            Application.Current.Resources.MergedDictionaries.Add(resources);
            SetupReadyWindow? window = null;
            try
            {
                var route = await VerifySyntheticAsync(proof, CancellationToken.None);
                var verificationAttempts = 0;
                window = OnboardingNativeProof.CreateWindow(() => new SetupReadyWindow(
                    ct =>
                    {
                        verificationAttempts++;
                        return VerifySyntheticAsync(proof, ct);
                    },
                    (_, _) => throw new InvalidOperationException("Must not navigate"),
                    _ => new Observation(), () => { }, () => { }));
                SetupWindowMinimumSizeTests.AssertInitialWindowSize(window, output);
                var size = window.AppWindow.Size;
                var frame = Assert.IsType<OpenClaw.SetupEngine.UI.Controls.SetupShellLayout>(window.Content).Frame;
                using var navigation = OnboardingNativeProof.TrackNavigation(frame);
                if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENCLAW_UI_PROOF_DIR")))
                    window.Activate();
                else
                    OnboardingNativeProof.ActivateOwned(window);
                // Synthetic verification exercises rendering, not a live Gateway or inference.
                await window.ShowReadyAsync(route, CancellationToken.None);
                await TestSupport.WaitForRenderedConditionAsync(() => frame.Content is AiReadyPage { IsLoaded: true },
                    "native ready page mounted");
                var page = Assert.IsType<AiReadyPage>(frame.Content);
                var chatActionPanel = Assert.IsType<SetupFooterPanel>(page.FindName("ChatActionPanel"));
                Assert.Equal(Visibility.Collapsed, chatActionPanel.Visibility);
                Assert.NotEqual("All set!", Assert.IsType<TextBlock>(page.FindName("Heading")).Text);
                window.Invalidate();
                var beforeConsumption = Assert.IsType<AiCompletionPage>(frame.Content);
                var returnButton = Assert.IsType<Button>(beforeConsumption.FindName("BackButton"));
                Assert.Equal(Visibility.Visible, returnButton.Visibility);
                Assert.True(returnButton.IsEnabled);
                var readiness = Assert.IsType<Button>(beforeConsumption.FindName("RetryButton"));
                Assert.Equal(Visibility.Visible, readiness.Visibility);
                typeof(AiCompletionPage).GetMethod("Retry_Click", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(beforeConsumption, [readiness, new RoutedEventArgs()]);
                Assert.Same(beforeConsumption, frame.Content);
                Assert.Equal(0, verificationAttempts);
                await window.ShowReadyAsync(await VerifySyntheticAsync(proof, CancellationToken.None), CancellationToken.None);
                page = Assert.IsType<AiReadyPage>(frame.Content);
                chatActionPanel = Assert.IsType<SetupFooterPanel>(page.FindName("ChatActionPanel"));
                var root = Assert.IsType<Grid>(page.Content);
                await OnboardingNativeProof.ApplyThemeSurfaceAsync(root, theme);
                window.CommitPresentation();
                Assert.Equal(Visibility.Visible, chatActionPanel.Visibility);
                var chatAction = Assert.IsType<Button>(page.FindName("ChatAction"));
                Assert.Same(chatAction, Assert.Single(chatActionPanel.Children));
                Assert.True(chatAction.IsEnabled);
                Assert.Null(page.FindName("SkipButton"));
                Assert.Null(page.FindName("ReturnButton"));
                Assert.Null(page.FindName("FinishButton"));
                Assert.Null(page.FindName("RecommendedBadge"));
                Assert.Equal("Open chat", chatAction.Content);
                Assert.Equal("synthetic/model", Assert.IsType<TextBlock>(page.FindName("ModelSummary")).Text);
                Assert.Equal(Visibility.Visible, Assert.IsType<StackPanel>(page.FindName("SummaryPanel")).Visibility);
                Assert.Equal("AI ready", Assert.IsType<TextBlock>(page.FindName("ModelTitle")).Text);
                Assert.False(Assert.IsType<InfoBar>(page.FindName("ErrorBar")).IsOpen);
                Assert.False(Directory.Exists(Path.Combine(data, "setup-dashboard-handoff")));
                Assert.False(File.Exists(Path.Combine(data, "settings.json")));
                Assert.Equal(size, window.AppWindow.Size);
                var minimum = await SetupWindowMinimumSizeTests.ResizeBelowMinimumAsync(window, ui, output, $"ready-{theme}");
                await SetupWindowMinimumSizeTests.SaveViewportsAsync(window, page, ui, output, $"ready-minimum-{theme}");
                window.AppWindow.Resize(new(minimum.Width + 120, minimum.Height + 120));
                await ui.YieldToRenderAsync();
                var resized = window.AppWindow.Size;
                SetupWindowMinimumSizeTests.RefreshMinimumSize(window);
                Assert.Equal(resized, window.AppWindow.Size);
                if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENCLAW_UI_PROOF_DIR")))
                {
                    using (await OnboardingNativeProof.CaptureAsync(window, $"followup-native-ready-{theme}", output,
                        ["Open chat"], requiredContent: page)) { }
                    chatAction.IsEnabled = false;
                    Assert.False(chatAction.IsEnabled);
                    using (await OnboardingNativeProof.CaptureAsync(window, $"followup-native-ready-disabled-{theme}", output,
                        ["Open chat"], requiredContent: page)) { }
                    chatAction.IsEnabled = true;
                }
                window.Invalidate();
                var failure = Assert.IsType<AiCompletionPage>(frame.Content);
                Assert.True(Assert.IsType<InfoBar>(failure.FindName("ErrorBar")).IsOpen);
                Assert.Equal(Visibility.Visible, Assert.IsType<Button>(failure.FindName("RetryButton")).Visibility);
                Assert.Equal(Visibility.Visible, Assert.IsType<Button>(failure.FindName("BackButton")).Visibility);
                Assert.False(File.Exists(Path.Combine(data, "settings.json")));
                if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENCLAW_UI_PROOF_DIR")))
                    OnboardingNativeProof.AssertSourceUnchanged();
            }
            finally
            {
                if (window is not null)
                {
                    window.Close();
                    await window.CleanupCompleted;
                    SetupWindowMinimumSizeTests.AssertSizingDetached(window);
                }
                Application.Current.Resources.MergedDictionaries.Remove(resources);
            }
        });
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task StartupAvailabilityControlsPreferencePersistenceAndNativeFinalization(
        bool startupRegistrationAllowed, bool selectedStartup, bool preservePreference)
    {
        OnboardingNativeProof.AssertIsolatedRoots();
        using var temp = new TempDirectory("native-startup-policy-");
        var data = temp.Combine("data");
        var config = new SetupConfig();
        config.WindowsNodeContext.Enabled = false;
        config.Settings.AutoStart = true;
        var configPath = temp.Combine("config.json");
        File.WriteAllText(configPath, JsonSerializer.Serialize(config));
        var registry = new GatewayRegistry(data);
        var gateway = registry.AddOrUpdate(new() { Id = "synthetic-startup", Url = "wss://synthetic.example/" });
        registry.SetActive(gateway.Id);
        registry.Save();
        var identity = new OpenClaw.Shared.DeviceIdentity(registry.GetIdentityDirectory(gateway.Id));
        identity.Initialize();
        var proof = new GatewayAiSetupCompletion(SetupCompletionIntent.CustodianOnboarding,
            gateway.Id, GatewayDashboardBinding.Capture(gateway), "synthetic/model", "synthetic", 1,
            IdentityBinding: SetupCompletionAuthority.CaptureIdentity(registry.GetIdentityDirectory(gateway.Id), identity.DeviceId),
            SessionKey: "agent:synthetic:main");
        await ui.RunOnUIAsync(async () =>
        {
            var resources = OnboardingWindowsFlowTests.LoadProgressResources(
                Environment.GetEnvironmentVariable("OPENCLAW_REPO_ROOT")!);
            Application.Current.Resources.MergedDictionaries.Add(resources);
            SetupWindow? window = null;
            try
            {
                var startupCalls = new List<bool>();
                var failStartupOnce = startupRegistrationAllowed && !preservePreference;
                window = OnboardingNativeProof.CreateWindow(() => new SetupWindow(configPath: configPath,
                    dataDir: data, localDataDir: temp.Combine("local"), commandLineArgs: [],
                    startupRegistrationAllowed: startupRegistrationAllowed,
                    applyNativeStartup: (enabled, _) =>
                    {
                        startupCalls.Add(enabled);
                        if (!failStartupOnce) return Task.CompletedTask;
                        failStartupOnce = false;
                        return Task.FromException(new IOException("Synthetic startup registration failure"));
                    },
                    publishNativePreparation: (_, _) => throw new InvalidOperationException("Must not publish")));
                window.SelectGatewayRoute(SetupGatewayRoute.Existing, gatewayAvailable: true);
                window.AutoStartAfterSetup = selectedStartup;
                if (preservePreference)
                {
                    typeof(SetupWindow).GetField("_persistStartupPreferenceOnComplete",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, false);
                    File.WriteAllText(Path.Combine(data, "settings.json"), """{"AutoStart":false}""");
                }
                Assert.Equal(startupRegistrationAllowed, window.ShowStartupPreference);
                Assert.Equal(startupRegistrationAllowed && selectedStartup, window.AutoStartAfterSetup);
                var finalize = typeof(SetupWindow).GetMethod("FinalizeNativeChoiceAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                if (failStartupOnce)
                    await Assert.ThrowsAsync<IOException>(() =>
                        Assert.IsAssignableFrom<Task>(finalize.Invoke(window, [proof, CancellationToken.None])));
                await Assert.IsAssignableFrom<Task>(finalize.Invoke(window, [proof, CancellationToken.None]));
                await Assert.IsAssignableFrom<Task>(finalize.Invoke(window, [proof, CancellationToken.None]));
                Assert.Equal(startupRegistrationAllowed && !preservePreference
                    ? [selectedStartup, selectedStartup] : Array.Empty<bool>(), startupCalls);
                using var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "settings.json")));
                Assert.Equal(startupRegistrationAllowed && !preservePreference && selectedStartup,
                    settings.RootElement.GetProperty("AutoStart").GetBoolean());
            }
            finally
            {
                if (window is not null)
                {
                    window.Close();
                    await window.CleanupCompleted;
                }
                Application.Current.Resources.MergedDictionaries.Remove(resources);
            }
        });
    }

    private static async Task<SetupVerifiedNativeRoute> VerifySyntheticAsync(
        GatewayAiSetupCompletion proof, CancellationToken ct)
    {
        var binding = await SetupNativeReadyBinding.VerifyAsync(new SyntheticTransport(proof), proof, ct);
        return new(binding.Proof, binding.Proof.SessionKey!, binding);
    }

    private sealed class SyntheticTransport(GatewayAiSetupCompletion proof) : IGatewayAiSetupTransport
    {
        public GatewayAiSetupRoute Route => new(proof.GatewayId, proof.AgentId, "synthetic",
            proof.EndpointBinding, proof.IdentityBinding, proof.SessionKey);
        public long Generation => proof.VerifiedGeneration;
        public bool IsConnected => true;
        public IReadOnlyCollection<string> Methods => ["openclaw.setup.verify"];
        public IReadOnlyCollection<string> OperatorScopes => ["operator.admin"];
        public Task<JsonElement> RequestAsync(string method, object parameters, int timeoutMs, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(method switch
            {
                "config.get" => JsonSerializer.SerializeToElement(new { hash = "synthetic-revision", valid = true }),
                "openclaw.setup.verify" => JsonSerializer.SerializeToElement(new { ok = true, modelRef = proof.ModelRef, latencyMs = 1 }),
                _ => throw new InvalidOperationException("No mutations are permitted in rendering proof."),
            });
        }

    }

    private sealed class Observation : IDisposable
    {
        public void Dispose() { }
    }
}
