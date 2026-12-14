using Microsoft.UI.Xaml;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Input;
using OpenClaw.Connection;
using OpenClaw.Connection.LocalAi;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;
using OpenClaw.TestSupport;
using OpenClawTray.Pages;
using OpenClawTray.Presentation;
using OpenClawTray.Presentation.Adapters;
using OpenClawTray.Services;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Text.Json;
using OpenClaw.SetupEngine;
using OpenClaw.SetupEngine.UI;
using OpenClaw.SetupEngine.UI.Controls;
using Xunit.Abstractions;

namespace OpenClaw.Tray.UITests;

[Collection(UICollection.Name)]
[Trait("Category", "NativeOnboardingProof")]
public sealed class LocalAiHardwareProfileTests(UIThreadFixture ui, ITestOutputHelper output)
{
    [Theory]
    [InlineData(LocalAiRuntimeState.Stopped, ElementTheme.Light)]
    [InlineData(LocalAiRuntimeState.Stopped, ElementTheme.Dark)]
    [InlineData(LocalAiRuntimeState.Healthy, ElementTheme.Light)]
    [InlineData(LocalAiRuntimeState.Healthy, ElementTheme.Dark)]
    public async Task LocalAiPage_NativeSelectionExplainsDisabledStartAndRestart(
        LocalAiRuntimeState state, ElementTheme theme)
    {
        OnboardingNativeProof.AssertIsolatedRoots();
        await ui.ResetContainerAsync();
        await ui.RunOnUIAsync(async () =>
        {
            var originalSize = ui.TestWindow.AppWindow.Size;
            var originalPosition = ui.TestWindow.AppWindow.Position;
            FitWindow(ui.TestWindow);
            var now = DateTimeOffset.UtcNow;
            var runtime = new InertRuntime
            {
                RequiresNativeSelection = true,
                Snapshot = new(state, state == LocalAiRuntimeState.Healthy
                    ? LocalAiOwnership.CompanionManaged : LocalAiOwnership.None,
                    new Uri("http://127.0.0.1:18080"), "fixture", LocalModelCatalog.Qwen35BModelId,
                    new(LocalAiModelAvailabilityState.Verified, now, new string('a', 64), 1),
                    state == LocalAiRuntimeState.Healthy ? 1234 : null,
                    state == LocalAiRuntimeState.Healthy ? now : null,
                    null, now) { GatewayRouteRequiresResolution = false },
            };
            using var viewModel = new LocalAiPageViewModel(runtime, new InertGateway(),
                new InertCommands(), new WinUIDispatcher(ui.Dispatcher), new HardwareProbe(8), new InertSwitcher());
            var page = new LocalAiPage { DataContext = viewModel };
            ui.Container.Children.Add(page);
            try
            {
                viewModel.Activate(null);
                await OnboardingNativeProof.ApplyThemeSurfaceAsync(ui.Container, theme);
                await TestSupport.WaitForRenderedConditionAsync(
                    () => page.IsLoaded && viewModel.IsAvailabilityKnown, "Local AI selection guidance");
                var guidance = Assert.IsType<TextBlock>(page.FindName("NativeSelectionGuidanceText"));
                var start = Assert.IsType<Button>(page.FindName("StartButton"));
                var restart = Assert.IsType<Button>(page.FindName("RestartButton"));
                Assert.Equal(Visibility.Visible, guidance.Visibility);
                Assert.Contains("Use Local AI", guidance.Text);
                Assert.Contains("WSL Gateway", guidance.Text);
                Assert.False(start.IsEnabled);
                Assert.False(restart.IsEnabled);
                Assert.Equal(state == LocalAiRuntimeState.Healthy,
                    Assert.IsType<Button>(page.FindName("StopButton")).IsEnabled);
                OnboardingNativeProof.ActivateOwned(ui.TestWindow);
                await OnboardingNativeProof.AssertNativeLabelAfterWpfLoadAsync(
                    WinRT.Interop.WindowNative.GetWindowHandle(ui.TestWindow), guidance.Text);
                // Verify the full visible text through UIA; OCR anchors avoid the capital-I/l ambiguity.
                using (await OnboardingNativeProof.CaptureAsync(ui.TestWindow,
                    $"local-ai-native-selection-{state}-{theme}", output,
                    ["Before starting or restarting", "native Gateway"],
                    new { state = state.ToString(), theme = theme.ToString(), syntheticRuntime = true,
                        startEnabled = start.IsEnabled, restartEnabled = restart.IsEnabled },
                    requiredContent: page)) { }

                runtime.SetNativeSelectionRequired(false);
                Assert.Equal(Visibility.Collapsed, guidance.Visibility);
                Assert.Equal(state == LocalAiRuntimeState.Stopped, start.IsEnabled);
                Assert.Equal(state == LocalAiRuntimeState.Healthy, restart.IsEnabled);
            }
            finally
            {
                ui.Container.Children.Clear();
                ui.TestWindow.AppWindow.Resize(originalSize);
                ui.TestWindow.AppWindow.Move(originalPosition);
            }
        });
    }

#if LOCAL_AI_BASELINE
    private static readonly bool IsBaseline = true;
#else
    private static readonly bool IsBaseline = false;
#endif

    [Theory]
    [InlineData(8, ElementTheme.Light)]
    [InlineData(8, ElementTheme.Dark)]
    [InlineData(6, ElementTheme.Light)]
    [InlineData(6, ElementTheme.Dark)]
    [InlineData(0, ElementTheme.Light)]
    [InlineData(0, ElementTheme.Dark)]
    public async Task LocalAiPage_RendersHardwareFallbackOrUnavailable(int vramGiB, ElementTheme theme)
    {
        await ui.ResetContainerAsync();
        await ui.RunOnUIAsync(async () =>
        {
            var originalSize = ui.TestWindow.AppWindow.Size;
            var originalPosition = ui.TestWindow.AppWindow.Position;
            FitWindow(ui.TestWindow);
            using var viewModel = new LocalAiPageViewModel(new InertRuntime(), new InertGateway(),
                new InertCommands(), new WinUIDispatcher(ui.Dispatcher), new HardwareProbe(vramGiB), new InertSwitcher());
            var page = new LocalAiPage { DataContext = viewModel };
            ui.Container.Children.Add(page);
            try
            {
                viewModel.Activate(null);
                await OnboardingNativeProof.ApplyThemeSurfaceAsync(ui.Container, theme);
                await TestSupport.WaitForRenderedConditionAsync(
                    () => page.IsLoaded && viewModel.IsAvailabilityKnown, "Local AI hardware eligibility");
                if (IsBaseline)
                    Assert.Null(page.FindName("LocalAiRequirementsLink"));
                else
                    AssertRequirementsLink(page);
                var fits = vramGiB == 8;
                var fallback = page.FindName("LocalAiProfileSelectionText") as TextBlock;
                var unavailable = Assert.IsType<InfoBar>(page.FindName("LocalAiUnavailableInfoBar"));
                Assert.Equal(fits ? Visibility.Collapsed : Visibility.Visible, unavailable.Visibility);
                Assert.Equal(fits, viewModel.CanRetrySetup);
                if (fits)
                {
                    Assert.NotNull(fallback);
                    Assert.Equal(Visibility.Visible, fallback.Visibility);
                    Assert.Contains("Setup can use", fallback.Text);
                    Assert.Contains("Bonsai 2", fallback.Text);
                    Assert.Contains("8,192", fallback.Text);
                }
                else if (fallback is not null)
                    Assert.Equal(Visibility.Collapsed, fallback.Visibility);

                var detailsTip = Assert.IsType<TeachingTip>(page.FindName("LocalAiUnavailableDetailsTip"));
                try
                {
                    var label = fits ? fallback!.Text : unavailable.Title;
                    if (vramGiB == 0)
                    {
                        OnboardingNativeProof.ActivateOwned(ui.TestWindow);
                        var details = Assert.IsType<HyperlinkButton>(page.FindName("LocalAiUnavailableDetailsButton"));
                        Assert.IsAssignableFrom<IInvokeProvider>(new HyperlinkButtonAutomationPeer(details)
                            .GetPattern(PatternInterface.Invoke)).Invoke();
                        await TestSupport.WaitForRenderedConditionAsync(() => detailsTip.IsOpen, "See why explanation");
                        var reason = Assert.IsType<TextBlock>(page.FindName("LocalAiUnavailableReasonText"));
                        AssertNoNvidiaExplanation(reason.Text);
                        label = reason.Text;
                    }
                    await CaptureAsync(ui.TestWindow, page, "settings", vramGiB, theme, label);
                }
                finally
                {
                    detailsTip.IsOpen = false;
                }
            }
            finally
            {
                ui.Container.Children.Clear();
                ui.TestWindow.AppWindow.Resize(originalSize);
                ui.TestWindow.AppWindow.Move(originalPosition);
            }
        });
    }

    [NativeKeyboardTheory]
    [InlineData(ElementTheme.Light)]
    [InlineData(ElementTheme.Dark)]
    public async Task LocalAiPage_UnavailableRequirementsLink_IsInNativeTabOrder(ElementTheme theme)
    {
        OnboardingNativeProof.AssertIsolatedRoots();
        await ui.ResetContainerAsync();
        await ui.RunOnUIAsync(async () =>
        {
            var originalSize = ui.TestWindow.AppWindow.Size;
            var originalPosition = ui.TestWindow.AppWindow.Position;
            FitWindow(ui.TestWindow);
            using var viewModel = new LocalAiPageViewModel(new InertRuntime(), new InertGateway(),
                new InertCommands(), new WinUIDispatcher(ui.Dispatcher), new HardwareProbe(0), new InertSwitcher());
            var page = new LocalAiPage { DataContext = viewModel };
            ui.Container.Children.Add(page);
            try
            {
                viewModel.Activate(null);
                await OnboardingNativeProof.ApplyThemeSurfaceAsync(ui.Container, theme);
                await TestSupport.WaitForRenderedConditionAsync(
                    () => page.IsLoaded && viewModel.IsAvailabilityKnown, "unavailable Local AI keyboard navigation");
                Assert.False(viewModel.CanRetrySetup);
                var link = AssertRequirementsLink(page);
                var details = Assert.IsType<HyperlinkButton>(page.FindName("LocalAiUnavailableDetailsButton"));
                var handle = WinRT.Interop.WindowNative.GetWindowHandle(ui.TestWindow);
                await NativeKeyboardProof.ActivateAsync(handle);
                Assert.True(details.Focus(FocusState.Keyboard));
                NativeKeyboardProof.Press(handle, Windows.System.VirtualKey.Tab, shift: true);
                await TestSupport.WaitForRenderedConditionAsync(
                    () => ReferenceEquals(link, FocusManager.GetFocusedElement(page.XamlRoot)),
                    "Shift+Tab reaches requirements while setup is unavailable");
                Assert.Equal(FocusState.Keyboard, link.FocusState);
                NativeKeyboardProof.Press(handle, Windows.System.VirtualKey.Tab);
                await TestSupport.WaitForRenderedConditionAsync(
                    () => ReferenceEquals(details, FocusManager.GetFocusedElement(page.XamlRoot)),
                    "Tab leaves requirements for See why");
            }
            finally
            {
                ui.Container.Children.Clear();
                ui.TestWindow.AppWindow.Resize(originalSize);
                ui.TestWindow.AppWindow.Move(originalPosition);
            }
        });
    }

    private static HyperlinkButton AssertRequirementsLink(LocalAiPage page)
    {
        var link = Assert.IsType<HyperlinkButton>(page.FindName("LocalAiRequirementsLink"));
        Assert.True(link.IsEnabled && link.IsTabStop);
        Assert.Equal(Visibility.Visible, link.Visibility);
        Assert.Equal("Requirements and setup", new HyperlinkButtonAutomationPeer(link).GetName());
        Assert.Equal(new Uri("https://github.com/openclaw/openclaw-windows-node/blob/main/docs/LOCAL_AI_PROFILES.md"),
            link.NavigateUri);
        return link;
    }

    [Theory]
    [InlineData(8, ElementTheme.Light)]
    [InlineData(8, ElementTheme.Dark)]
    [InlineData(6, ElementTheme.Light)]
    [InlineData(6, ElementTheme.Dark)]
    [InlineData(0, ElementTheme.Light)]
    [InlineData(0, ElementTheme.Dark)]
    public async Task Onboarding_OffersOnlyFittingProfiles(int vramGiB, ElementTheme theme)
    {
        OnboardingNativeProof.AssertIsolatedRoots();
        using var directory = new TempDirectory("local-ai-profile-proof-");
        var configPath = directory.Combine("setup.json");
        File.WriteAllText(configPath, JsonSerializer.Serialize(new SetupConfig()));
        await ui.RunOnUIAsync(async () =>
        {
            var resources = OnboardingWindowsFlowTests.LoadProgressResources(
                Environment.GetEnvironmentVariable("OPENCLAW_REPO_ROOT")!);
            Application.Current.Resources.MergedDictionaries.Add(resources);
            SetupWindow? window = null;
            try
            {
                window = OnboardingNativeProof.CreateWindow(() => new SetupWindow(configPath: configPath,
                    dataDir: directory.Combine("data"), localDataDir: directory.Combine("local"), commandLineArgs: []));
                window.AccessDraft.Config.NativeLocalAiAcquisition = true;
                FitWindow(window);
                var probeField = typeof(SetupWindow).GetField("_localAiHardwareProbe", BindingFlags.NonPublic | BindingFlags.Instance)!;
                probeField.SetValue(window, Activator.CreateInstance(probeField.FieldType,
                    new Func<HostHardwareInfo>(() => new HardwareProbe(vramGiB).Probe())));
                var root = Assert.IsType<Grid>(window.Content);
                var frame = Assert.IsType<Frame>(root.FindName("RootFrame"));
                using var navigation = OnboardingNativeProof.TrackNavigation(frame);
                window.NavigateToLocalAiSetup();
                OnboardingNativeProof.ActivateOwned(window);
                await OnboardingNativeProof.ApplyThemeSurfaceAsync(root, theme);
                var page = Assert.IsAssignableFrom<Page>(frame.Content);
                var control = Assert.IsType<LocalAiSetupControl>(page.FindName("LocalAiOptions"));
                var toggle = Assert.IsType<ToggleSwitch>(control.FindName("LocalAiToggle"));
                var unavailable = Assert.IsType<InfoBar>(control.FindName("LocalAiUnavailablePanel"));
                var selector = Assert.IsType<ComboBox>(control.FindName("LocalAiModelSelector"));
                var progress = Assert.IsType<ProgressRing>(control.FindName("LocalAiAvailabilityProgressRing"));
                var fits = vramGiB == 8;
                await TestSupport.WaitForRenderedConditionAsync(
                    () => control.IsLoaded && !progress.IsActive && (fits
                        ? selector.SelectedItem is ComboBoxItem
                        : unavailable.Visibility == Visibility.Visible && unavailable.Title == "Local AI is not available"),
                    "completed onboarding hardware eligibility");
                Assert.True(toggle.IsEnabled); // Preserve the existing opt-out escape hatch on unsupported hardware.
                Assert.Equal(fits, selector.IsEnabled);
                Assert.Equal(fits ? Visibility.Collapsed : Visibility.Visible, unavailable.Visibility);
                string label;
                if (fits)
                {
                    toggle.IsOn = true;
                    var fallback = Assert.IsType<TextBlock>(control.FindName("LocalAiProfileSelectionText"));
                    Assert.Contains("Bonsai 2", fallback.Text);
                    Assert.Contains("8,192", fallback.Text);
                    Assert.Contains("Bonsai 2", Assert.IsType<ComboBoxItem>(selector.SelectedItem).Content.ToString());
                    label = fallback.Text;
                }
                else
                    label = unavailable.Title;
                if (vramGiB == 0)
                {
                    OnboardingNativeProof.ActivateOwned(window);
                    var details = Assert.IsType<HyperlinkButton>(control.FindName("LocalAiUnavailableDetailsButton"));
                    var reason = Assert.IsType<TextBlock>(control.FindName("LocalAiUnavailableReasonText"));
                    Assert.Equal(Visibility.Collapsed, reason.Visibility);
                    Assert.IsAssignableFrom<IInvokeProvider>(new HyperlinkButtonAutomationPeer(details)
                        .GetPattern(PatternInterface.Invoke)).Invoke();
                    await TestSupport.WaitForRenderedConditionAsync(
                        () => reason.IsLoaded && reason.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(reason.Text),
                        "onboarding See why explanation");
                    AssertNoNvidiaExplanation(reason.Text);
                    label = reason.Text;
                }
                await CaptureAsync(window, page, "onboarding", vramGiB, theme, label);
            }
            finally
            {
                if (window is not null)
                {
                    window.Close();
                    await window.CleanupCompleted.WaitAsync(TimeSpan.FromSeconds(10));
                }
                Application.Current.Resources.MergedDictionaries.Remove(resources);
            }
        });
    }

    [Theory]
    [InlineData(InklingTier.Discrete16GiB, ElementTheme.Light)]
    [InlineData(InklingTier.Discrete16GiB, ElementTheme.Dark)]
    [InlineData(InklingTier.Discrete24GiB, ElementTheme.Light)]
    [InlineData(InklingTier.Discrete24GiB, ElementTheme.Dark)]
    [InlineData(InklingTier.Spark32Gb, ElementTheme.Light)]
    [InlineData(InklingTier.Spark32Gb, ElementTheme.Dark)]
    [InlineData(InklingTier.Bonsai16GiB, ElementTheme.Light)]
    [InlineData(InklingTier.Bonsai16GiB, ElementTheme.Dark)]
    [InlineData(InklingTier.Qwen24GiB, ElementTheme.Light)]
    [InlineData(InklingTier.Qwen24GiB, ElementTheme.Dark)]
    public async Task Onboarding_RecommendsTheInklingTierBesideOtherModels(InklingTier tier, ElementTheme theme)
    {
        OnboardingNativeProof.AssertIsolatedRoots();
        using var directory = new TempDirectory("local-ai-inkling-proof-");
        var configPath = directory.Combine("setup.json");
        File.WriteAllText(configPath, JsonSerializer.Serialize(new SetupConfig()));
        var hardware = InklingTierHardware(tier);
        var expected = ExpectedInkling(tier);
        await ui.RunOnUIAsync(async () =>
        {
            var resources = OnboardingWindowsFlowTests.LoadProgressResources(
                Environment.GetEnvironmentVariable("OPENCLAW_REPO_ROOT")!);
            Application.Current.Resources.MergedDictionaries.Add(resources);
            SetupWindow? window = null;
            try
            {
                window = OnboardingNativeProof.CreateWindow(() => new SetupWindow(configPath: configPath,
                    dataDir: directory.Combine("data"), localDataDir: directory.Combine("local"), commandLineArgs: []));
                window.AccessDraft.Config.NativeLocalAiAcquisition = true;
                window.AccessDraft.Config.LocalAi.SelectedModelId = expected.ConfiguredId;
                FitWindow(window);
                var probeField = typeof(SetupWindow).GetField("_localAiHardwareProbe", BindingFlags.NonPublic | BindingFlags.Instance)!;
                probeField.SetValue(window, Activator.CreateInstance(probeField.FieldType,
                    new Func<HostHardwareInfo>(() => hardware)));
                var root = Assert.IsType<Grid>(window.Content);
                var frame = Assert.IsType<Frame>(root.FindName("RootFrame"));
                using var navigation = OnboardingNativeProof.TrackNavigation(frame);
                window.NavigateToLocalAiSetup();
                OnboardingNativeProof.ActivateOwned(window);
                await OnboardingNativeProof.ApplyThemeSurfaceAsync(root, theme);
                var page = Assert.IsAssignableFrom<Page>(frame.Content);
                var control = Assert.IsType<LocalAiSetupControl>(page.FindName("LocalAiOptions"));
                var selector = Assert.IsType<ComboBox>(control.FindName("LocalAiModelSelector"));
                var progress = Assert.IsType<ProgressRing>(control.FindName("LocalAiAvailabilityProgressRing"));
                await TestSupport.WaitForRenderedConditionAsync(
                    () => control.IsLoaded && !progress.IsActive && selector.SelectedItem is ComboBoxItem,
                    "Inkling tier onboarding model list");
                Assert.IsType<ToggleSwitch>(control.FindName("LocalAiToggle")).IsOn = true;
                Assert.True(selector.IsEnabled);

                // Setup lists every offered model and keeps the saved one; with nothing saved it saves
                // the recommendation, shown by name without its quantization.
                var selectedId = expected.ConfiguredId ?? expected.Id;
                var items = selector.Items.OfType<ComboBoxItem>().ToArray();
                Assert.True(items.Length > 1);
                Assert.Equal(OfferedModelIds(hardware, selectedId), items.Select(item => item.Tag as string));
                var recommended = Assert.Single(items,
                    item => (item.Content as string)?.EndsWith(" (Recommended)", StringComparison.Ordinal) == true);
                Assert.Equal(expected.Id, recommended.Tag as string);
                var recommendedText = Assert.IsType<string>(recommended.Content);
                Assert.StartsWith("Inkling 2 Mini (", recommendedText);
                Assert.EndsWith($", {expected.Context}, Q8_0 KV) (Recommended)", recommendedText);
                Assert.Equal(selectedId, Assert.IsType<ComboBoxItem>(selector.SelectedItem).Tag as string);
                Assert.Equal(selectedId, window.AccessDraft.Config.LocalAi.SelectedModelId);

                var fallback = Assert.IsType<TextBlock>(control.FindName("LocalAiProfileSelectionText"));
                string[] labels;
                if (tier == InklingTier.Spark32Gb)
                {
                    // The Spark recipe is bound to the Spark, so no fallback profile is explained.
                    Assert.Equal(Visibility.Collapsed, fallback.Visibility);
                    labels = ["2 Mini", "128K", "Recommended"];
                }
                else
                {
                    Assert.Equal(Visibility.Visible, fallback.Visibility);
                    Assert.Contains($"Setup can use {expected.Name} with {expected.Tokens} context tokens", fallback.Text);
                    OnboardingNativeProof.ActivateOwned(window);
                    await OnboardingNativeProof.AssertNativeLabelAfterWpfLoadAsync(
                        WinRT.Interop.WindowNative.GetWindowHandle(window), fallback.Text);
                    labels = expected.ConfiguredLabel is { } configuredLabel
                        ? [configuredLabel, $"{expected.Tokens} context tokens"]
                        : ["2 Mini", expected.Context, "Recommended", $"{expected.Tokens} context tokens"];
                }
                await CaptureInklingTierAsync(window, page, "onboarding", tier, theme, labels, items);
            }
            finally
            {
                if (window is not null)
                {
                    window.Close();
                    await window.CleanupCompleted.WaitAsync(TimeSpan.FromSeconds(10));
                }
                Application.Current.Resources.MergedDictionaries.Remove(resources);
            }
        });
    }

    [Theory]
    [InlineData(InklingTier.Discrete16GiB, ElementTheme.Light)]
    [InlineData(InklingTier.Discrete16GiB, ElementTheme.Dark)]
    [InlineData(InklingTier.Discrete24GiB, ElementTheme.Light)]
    [InlineData(InklingTier.Discrete24GiB, ElementTheme.Dark)]
    [InlineData(InklingTier.Spark32Gb, ElementTheme.Light)]
    [InlineData(InklingTier.Spark32Gb, ElementTheme.Dark)]
    [InlineData(InklingTier.Bonsai16GiB, ElementTheme.Light)]
    [InlineData(InklingTier.Bonsai16GiB, ElementTheme.Dark)]
    [InlineData(InklingTier.Qwen24GiB, ElementTheme.Light)]
    [InlineData(InklingTier.Qwen24GiB, ElementTheme.Dark)]
    public async Task LocalAiPage_RecommendsTheInklingTierBesideOtherModels(InklingTier tier, ElementTheme theme)
    {
        OnboardingNativeProof.AssertIsolatedRoots();
        await ui.ResetContainerAsync();
        var hardware = InklingTierHardware(tier);
        var expected = ExpectedInkling(tier);
        // The page lists models only once one is installed: the recommendation setup installed,
        // or the Bonsai 2 or Qwen3.8 27B install that predates Inkling.
        LocalInferencePlan installed = LocalInferenceEligibility.Evaluate(hardware, expected.ConfiguredId).Plan
            ?? throw new InvalidOperationException($"The {tier} fixture has no installable plan.");
        await ui.RunOnUIAsync(async () =>
        {
            var originalSize = ui.TestWindow.AppWindow.Size;
            var originalPosition = ui.TestWindow.AppWindow.Position;
            FitWindow(ui.TestWindow);
            var now = DateTimeOffset.UtcNow;
            var runtime = new InertRuntime
            {
                Snapshot = new(LocalAiRuntimeState.Stopped, LocalAiOwnership.None,
                    new Uri("http://127.0.0.1:18080"), "fixture", installed.Model.Id,
                    new(LocalAiModelAvailabilityState.Verified, now, new string('a', 64), 1),
                    null, null, null, now) { GatewayRouteRequiresResolution = false },
            };
            using var viewModel = new LocalAiPageViewModel(runtime, new InertGateway(), new InertCommands(),
                new WinUIDispatcher(ui.Dispatcher), new FixedHardwareProbe(hardware), new InertSwitcher(installed));
            var page = new LocalAiPage { DataContext = viewModel };
            ui.Container.Children.Add(page);
            try
            {
                viewModel.Activate(null);
                await OnboardingNativeProof.ApplyThemeSurfaceAsync(ui.Container, theme);
                var selector = Assert.IsType<ComboBox>(page.FindName("LocalAiModelSelector"));
                await TestSupport.WaitForRenderedConditionAsync(
                    () => page.IsLoaded && viewModel.IsAvailabilityKnown && viewModel.ModelOptions.Count > 0 &&
                        selector.SelectedItem is ComboBoxItem,
                    "Inkling tier Local AI model list");
                Assert.True(viewModel.HasInstalledModel);
                Assert.Equal(Visibility.Visible, Assert.IsType<StackPanel>(page.FindName("ChangeModelPanel")).Visibility);

                // The installed model first and selected, then every offered model.
                var items = selector.Items.OfType<ComboBoxItem>().ToArray();
                Assert.True(items.Length > 1);
                string[] expectedIds = [installed.Model.Id, .. OfferedModelIds(hardware, null).Where(id => id != installed.Model.Id)];
                Assert.Equal(expectedIds, items.Select(item => item.Tag as string));
                Assert.Equal(installed.Model.Id, Assert.IsType<ComboBoxItem>(selector.SelectedItem).Tag as string);
                var recommended = Assert.Single(viewModel.ModelOptions, option => option.IsRecommended);
                Assert.Equal(expected.Id, recommended.ModelId);
                Assert.Equal(expected.ConfiguredId is null, recommended.IsCurrent);
                // "(current)" takes precedence over "(recommended)" when the recommendation is installed.
                string Text(string id) => Assert.IsType<string>(Assert.Single(items, item => item.Tag as string == id).Content);
                Assert.StartsWith($"{expected.Name} (", Text(expected.Id));
                Assert.EndsWith($", {expected.Context} context, Q8_0 KV) " +
                    (expected.ConfiguredId is null ? "(current)" : "(recommended)"), Text(expected.Id));
                if (expected.ConfiguredId is { } configuredId)
                    Assert.EndsWith(" (current)", Text(configuredId));

                var fallback = page.FindName("LocalAiProfileSelectionText") as TextBlock;
                Assert.Equal(tier != InklingTier.Spark32Gb, fallback is { Visibility: Visibility.Visible });
                if (tier != InklingTier.Spark32Gb)
                    Assert.Contains($"Setup can use {expected.Name} with {expected.Tokens} context tokens", fallback!.Text);

                selector.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                page.UpdateLayout();
                await OnboardingNativeProof.NextCompositionAsync();
                // The selector is width-limited, so only the start of each name is a reliable OCR anchor.
                string[] labels = expected.ConfiguredLabel is { } configuredLabel ? [configuredLabel] : ["2 Mini"];
                await CaptureInklingTierAsync(ui.TestWindow, page, "settings", tier, theme, labels, items);
            }
            finally
            {
                ui.Container.Children.Clear();
                ui.TestWindow.AppWindow.Resize(originalSize);
                ui.TestWindow.AppWindow.Move(originalPosition);
            }
        });
    }

    private async Task CaptureAsync(Window window, FrameworkElement page, string surface,
        int vramGiB, ElementTheme theme, string label)
    {
        OnboardingNativeProof.ActivateOwned(window);
        // One frame per scenario preserves the visual runner's 12-frame stage contract.
        // Both stages use the same hardware; only the guidance and link are expected to change.
        string[] labels = vramGiB == 0
            ? IsBaseline
                ? ["No NVIDIA GPU", "repair the NVIDIA driver"]
                : surface == "settings"
                    ? ["Requirements and setup", "non-NVIDIA GPUs", "check its driver"]
                    : ["non-NVIDIA GPUs", "check its driver"]
            : vramGiB == 8
                ? ["Setup can use Bonsai 2", "experimental", "8,192 context tokens"]
                : ["not available"];
        using var capture = await OnboardingNativeProof.CaptureAsync(window,
            $"{(IsBaseline ? "before" : "after")}-{surface}-{vramGiB}gib-{theme}", output, labels,
            new { baseline = IsBaseline, surface, vramGiB, theme = theme.ToString(), syntheticHardware = true, exactCopy = label },
            requiredContent: page);
        OnboardingNativeProof.AssertSourceUnchanged();
    }

    private static void AssertNoNvidiaExplanation(string text)
    {
        if (IsBaseline)
        {
            Assert.Equal("No NVIDIA GPU was reported by the NVIDIA driver. Install or repair the NVIDIA driver, then try setup again.", text);
        }
        else
        {
            Assert.Contains("managed setup requires a compatible NVIDIA GPU and driver", text);
            Assert.Contains("Intel Arc and other non-NVIDIA GPUs are not supported", text);
            Assert.Contains("If this computer also has an NVIDIA GPU", text);
            Assert.DoesNotContain("Install or repair the NVIDIA driver", text);
        }
    }

    private static void FitWindow(Window window)
    {
        var workArea = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        window.AppWindow.Resize(new(Math.Min(1050, workArea.Width - 24), Math.Min(950, workArea.Height - 24)));
        window.AppWindow.Move(new(workArea.X + 12, workArea.Y + 12));
    }

    private sealed class HardwareProbe(int vramGiB) : IHostHardwareProbe
    {
        public HostHardwareInfo Probe()
        {
            var hardware = new HostHardwareInfo(Architecture.X64, 32L << 30, 24L << 30,
                vramGiB == 0 ? [] : [new(GpuVendor.Nvidia, "Synthetic RTX 4060", (long)vramGiB << 30,
                    (long)vramGiB << 30, CudaMajorVersion: 13, StableId: "synthetic-profile-proof")], false);
            // The guidance baseline already supports the same profiles and disk qualification.
            hardware = hardware with { LocalAiDiskSpace = new(20L << 30, 20L << 30, true) };
            return hardware;
        }
    }

    private sealed class InertRuntime : ILocalAiRuntime
    {
        public bool RequiresNativeSelection { get; set; }
        public event EventHandler? SelectionChanged;
        public void SetNativeSelectionRequired(bool required)
        {
            RequiresNativeSelection = required;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
        public LocalAiRuntimeSnapshot Snapshot { get; init; } = LocalAiRuntimeSnapshot.Initial(
            new Uri("http://127.0.0.1:18080"), DateTimeOffset.UtcNow);
        public event EventHandler<LocalAiRuntimeSnapshotChangedEventArgs>? StateChanged { add { } remove { } }
        public Task<LocalAiRuntimeSnapshot> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Snapshot);
        public Task<LocalAiRuntimeSnapshot> EnsureStartedAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LocalAiRuntimeSnapshot> ResumeAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LocalAiRuntimeSnapshot> StopAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LocalAiRuntimeSnapshot> RestartAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// The Inkling 2 Mini capture tiers: 16 and 24 GiB x64 discrete GPUs and a 32 GB RTX Spark with
    /// nothing chosen, and the 16 and 24 GiB cards with Bonsai 2 or Qwen3.8 27B already chosen.
    /// </summary>
    public enum InklingTier { Discrete16GiB, Discrete24GiB, Spark32Gb, Bonsai16GiB, Qwen24GiB }

    /// <summary>A tier's recommended Inkling id, name and context, and the model already chosen there (with its OCR anchor).</summary>
    private sealed record InklingExpectation(string Id, string Name, string Context, string Tokens,
        string? ConfiguredId = null, string? ConfiguredLabel = null);

    // The 32 GB Spark and 24 GiB cards run the recipe's 131,072 tokens; 16 GiB cards the 65,536 fallback.
    private static InklingExpectation ExpectedInkling(InklingTier tier) => tier switch
    {
        InklingTier.Spark32Gb => new(LocalModelCatalog.Inkling2MiniIq3XxsModelId, "Inkling 2 Mini (UD-IQ3_XXS)", "128K", "131,072"),
        InklingTier.Discrete24GiB => new(LocalModelCatalog.Inkling2MiniQ4KXlModelId, "Inkling 2 Mini (UD-Q4_K_XL)", "128K", "131,072"),
        InklingTier.Qwen24GiB => new(LocalModelCatalog.Inkling2MiniQ4KXlModelId, "Inkling 2 Mini (UD-Q4_K_XL)", "128K", "131,072",
            LocalModelCatalog.Qwen38_27BModelId, "Qwen3.8"),
        InklingTier.Bonsai16GiB => new(LocalModelCatalog.Inkling2MiniIq3XxsModelId, "Inkling 2 Mini (UD-IQ3_XXS)", "64K", "65,536",
            LocalModelCatalog.Bonsai2ModelId, "Bonsai 2"),
        _ => new(LocalModelCatalog.Inkling2MiniIq3XxsModelId, "Inkling 2 Mini (UD-IQ3_XXS)", "64K", "65,536"),
    };

    // Ample system memory and disk, so only the GPU decides. A 32 GB Spark reports about 30 GiB of CUDA-visible memory.
    private static HostHardwareInfo InklingTierHardware(InklingTier tier)
    {
        bool spark = tier == InklingTier.Spark32Gb;
        long gib = spark ? 30 : tier is InklingTier.Discrete24GiB or InklingTier.Qwen24GiB ? 24 : 16;
        string name = spark ? "NVIDIA RTX Spark N1X" : gib == 24 ? "Synthetic RTX 4090" : "Synthetic RTX 5080";
        return new(spark ? Architecture.Arm64 : Architecture.X64, 64L << 30, 48L << 30,
            [new GpuInfo(GpuVendor.Nvidia, name, gib << 30, gib << 30,
                DriverVersion: "616.30", CudaMajorVersion: 13, StableId: "synthetic-inkling-proof")],
            false, new LocalAiDiskSpaceInfo(500L << 30, 500L << 30, false));
    }

    private static string[] OfferedModelIds(HostHardwareInfo hardware, string? configuredModelId) =>
        LocalInferenceEligibility
            .OfferedPlans(hardware, id => LocalInferenceEligibility.Evaluate(hardware, id), configuredModelId)
            .Select(plan => plan.Model.Id)
            .ToArray();

    private async Task CaptureInklingTierAsync(Window window, FrameworkElement content, string surface,
        InklingTier tier, ElementTheme theme, string[] labels, IEnumerable<ComboBoxItem> listed)
    {
        OnboardingNativeProof.ActivateOwned(window);
        // OCR anchors avoid the capital-I/l ambiguity of "Inkling"; the controls carry the full text.
        using var capture = await OnboardingNativeProof.CaptureAsync(window,
            $"inkling-tier-{surface}-{tier}-{theme}", output, labels,
            new { surface, tier = tier.ToString(), theme = theme.ToString(), syntheticHardware = true,
                listed = listed.Select(item => item.Content?.ToString()).ToArray() },
            requiredContent: content);
        OnboardingNativeProof.AssertSourceUnchanged();
    }

    private sealed class FixedHardwareProbe(HostHardwareInfo hardware) : IHostHardwareProbe
    {
        public HostHardwareInfo Probe() => hardware;
    }

    private sealed class InertSwitcher(LocalInferencePlan? installedPlan = null) : ILocalAiModelSwitcher
    {
        public Task<LocalInferencePlan?> LoadInstalledPlanAsync(CancellationToken ct) => Task.FromResult<LocalInferencePlan?>(installedPlan);
        public Task<LocalAiModelSwitchTarget> PrepareCatalogAsync(HostHardwareInfo hardware, string modelId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<LocalAiModelSwitchTarget> PrepareCustomAsync(HostHardwareInfo hardware, string reference, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<LocalAiRuntimeSnapshot> SwitchAsync(LocalAiModelSwitchTarget target, bool force,
            IProgress<LocalAiModelSwitchProgress>? progress, CancellationToken ct) => throw new NotSupportedException();
        public bool IsSwitching => false;
        public event EventHandler? IsSwitchingChanged { add { } remove { } }
    }

    private sealed class InertGateway : IPermissionsPageRuntimeSource
    {
        public event EventHandler<PermissionsRuntimeSourceChangedEventArgs>? Changed { add { } remove { } }
        public PermissionsRuntimeSourceSnapshot Current { get; } = new(GatewayConnectionSnapshot.Idle,
            null, "", false, 0, [], [], PermissionsGatewayAllowlistState.NoConfig, PermissionsVoiceSetupRequirement.None);
    }

    private sealed class InertCommands : IAppCommands
    {
        public Task<bool> TryNavigateAsync(string pageTag, string? chatSessionKey = null) => Task.FromResult(false);
        public Task<bool> TryOpenDashboardAsync(string? path = null, string? expectedProfileId = null) => Task.FromResult(false);
        public void OpenDashboard(string? path = null) => throw new NotSupportedException();
        public void Navigate(string pageTag) => throw new NotSupportedException();
        public void Reconnect() => throw new NotSupportedException();
        public void Disconnect() => throw new NotSupportedException();
        public void ShowVoiceOverlay() => throw new NotSupportedException();
        public void ShowChat() => throw new NotSupportedException();
        public void CheckForUpdates() => throw new NotSupportedException();
        public void ShowOnboarding() => throw new NotSupportedException();
        public void ShowLocalAiSetup() => throw new NotSupportedException();
        public void ShowGatewayWizard() => throw new NotSupportedException();
        public void ShowConnectionStatus() => throw new NotSupportedException();
        public void NotifySettingsSaved() => throw new NotSupportedException();
        public Task<bool> ApplyAutoStart(SettingsWriteOrigin origin, bool autoStart) => throw new NotSupportedException();
        public Task<bool> ResendOpenTelemetryProbeAsync() => throw new NotSupportedException();
    }
}
