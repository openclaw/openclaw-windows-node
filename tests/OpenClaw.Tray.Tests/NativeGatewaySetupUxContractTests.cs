using System.Xml.Linq;
using OpenClaw.TestSupport;

namespace OpenClaw.Tray.Tests;

public sealed class NativeGatewaySetupUxContractTests
{
    [Fact]
    public void FocusedLocalAiShowsActualPhasesAndFencesLateProgress()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var pages = Path.Combine(root, "src", "OpenClaw.SetupEngine.UI", "Pages");
        var source = File.ReadAllText(Path.Combine(pages, "AiSetupPage.xaml.cs"));
        Assert.Contains("await _localUse!.UseAsync(selected, ct, CreateLocalProgress(ct))", source);
        Assert.Contains("_localObservation.RefreshAsync(CreateLocalProgress(ct))", source);
        Assert.Contains("generation == _generation && scope == _progressScope", source);
        Assert.Contains("if (DispatcherQueue.HasThreadAccess) Apply();", source);
        Assert.Contains("finally { ++_progressScope; }", source);
        Assert.Contains("_submittingAnswer = submittingAnswer;", source);
        Assert.Contains("_submittingAnswer = false;", source);
        Assert.Contains("GatewayAiSetupPresentation.ShowProviderDialog", source);
        Assert.Contains("ProviderActivity.Visibility = Visible(inlineProvider);", source);
        Assert.Contains("if (_localObservation is not null && _localExpectedModel is null)", source);
        Assert.Contains("SetActivity(\"LocalProgress_Verifying\")", source);
        Assert.Contains("SetActivity(\"LocalProgress_Detecting\")", source);
        var document = XDocument.Load(Path.Combine(pages, "AiSetupPage.xaml"));
        Assert.Contains(document.Descendants(), element =>
            (string?)element.Attribute("AutomationProperties.AutomationId") == "OnboardingAiProgress");
        foreach (var directory in Directory.GetDirectories(Path.Combine(root, "src", "OpenClaw.Tray.WinUI", "Strings")))
        {
            var resources = XDocument.Load(Path.Combine(directory, "Resources.resw"));
            foreach (var stage in new[] { "CheckingHardware", "CheckingFiles", "PreparingGateway",
                         "StartingRuntime", "PublishingProvider", "Verifying", "Detecting", "Console" })
                Assert.Contains(resources.Descendants("data"), element =>
                    (string?)element.Attribute("name") == "Onboarding_AiSetup_LocalProgress_" + stage);
        }
    }

    [Theory]
    [InlineData("NativeGatewaySetupPage.xaml")]
    [InlineData("WizardPage.xaml")]
    public void NativePackagePages_UseSharedHeroAndKeepWrappingActions(string file)
    {
        var pages = Path.Combine(TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.SetupEngine.UI", "Pages");
        var document = XDocument.Load(Path.Combine(pages, file));
        XNamespace names = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Named(string name) => document.Descendants().Single(
            element => (string?)element.Attribute(names + "Name") == name);
        // The setup companion owns the mascot and step timeline; pages keep the shared hero.
        Assert.DoesNotContain(document.Descendants(), element => element.Name.LocalName is "OnboardingMascot" or "Image");
        Assert.Contains(document.Descendants(), element =>
            (string?)element.Attribute("Style") == "{StaticResource SetupHeroTitleTextStyle}");
        var footer = Named("NavigationFooter");
        Assert.Equal("Auto", (string?)footer.Attribute("RowDefinitions"));
        foreach (var action in footer.Elements().Where(element =>
                     element.Name.LocalName is "Button" or "DropDownButton"))
        {
            Assert.Equal("0", (string?)action.Attribute("Grid.Row"));
            if (file == "NativeGatewaySetupPage.xaml")
            {
                Assert.Equal("{StaticResource SetupFooterButtonMinWidth}", (string?)action.Attribute("MinWidth"));
                Assert.Equal("Right", (string?)action.Attribute("HorizontalAlignment"));
            }
            else
                Assert.Equal("0", (string?)action.Attribute("MinWidth"));
            Assert.Equal("{StaticResource WrappedFooterAction}", (string?)action.Attribute("ContentTemplate"));
        }
        var source = File.ReadAllText(Path.Combine(pages, "NativeGatewaySetupPage.xaml.cs"));
        Assert.Contains("status.Header = header", source);
        Assert.DoesNotContain("Width = 280", source);
        Assert.Contains("StepsPanel.Children.Add(status)", source);
    }

    [Fact]
    public void GatewayPreparationNeverReopensSharedLoadingScreenFromAiPage()
    {
        var source = File.ReadAllText(Path.Combine(TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.SetupEngine.UI", "Pages", "AiSetupPage.xaml.cs"));
        Assert.DoesNotContain("SetupLoadingGroup.GatewayPreparation", source);
        var navigation = source[source.IndexOf("protected override void OnNavigatedTo", StringComparison.Ordinal)..
            source.IndexOf("protected override void OnNavigatedFrom", StringComparison.Ordinal)];
        Assert.Contains("_args.Preparation?.Take()", navigation);
        Assert.DoesNotContain(".Loading?.Begin(", navigation);
        Assert.Contains("SetupActivitySteps.Visibility = Visible(_activities.Count > 0", source);
        Assert.Contains("SetupLoadingGroup.LocalAi", source);
    }

    [Fact]
    public void ConsoleFailureRecovery_IsIndependentOfWizardErrorAndSurvivesNormalStepClears()
    {
        // Retire when the WinUI wizard exposes a mounted log-failure interaction fixture.
        var pages = Path.Combine(TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.SetupEngine.UI", "Pages");
        var document = XDocument.Load(Path.Combine(pages, "WizardPage.xaml"));
        XNamespace names = "http://schemas.microsoft.com/winfx/2006/xaml";
        var recovery = document.Descendants().Single(e => (string?)e.Attribute(names + "Name") == "ConsoleRecovery");
        Assert.Contains(recovery.Descendants(), e =>
            (string?)e.Attribute("Click") == "OpenGatewayTerminal_Click");
        Assert.DoesNotContain(recovery.Ancestors(), e =>
            (string?)e.Attribute(names + "Name") is "GatewayRecovery" or "ConsoleBanner");
        var source = File.ReadAllText(Path.Combine(pages, "WizardPage.xaml.cs"));
        var clear = source[source.IndexOf("private void ClearConsoleBanner()", StringComparison.Ordinal)..
            source.IndexOf("private static FrameworkElement BuildLinkLine", StringComparison.Ordinal)];
        Assert.DoesNotContain("ConsoleRecovery", clear);
        Assert.DoesNotContain("ConsoleIssueText", clear);
        var tail = source[source.IndexOf("private async Task<WizardConsoleTail> StartConsoleTailAsync", StringComparison.Ordinal)..
            source.IndexOf("private void StopConsoleTail()", StringComparison.Ordinal)];
        Assert.Contains("ShowConsoleIssue(issue)", tail);
        Assert.Contains("ShowConsoleIssue(GatewayLogTailIssue.Unavailable)", tail);
        Assert.Contains("if (ReferenceEquals(_consoleTail, tail))", tail);
        Assert.Contains("ConsoleRecovery.Visibility = Visibility.Visible", tail);
    }

    [Fact]
    public void NativeAcquisition_ExplainsWinGetAndMicrosoftStoreInLocalizedResources()
    {
        var expectedElapsedUnit = new Dictionary<string, string>
        {
            ["en-us"] = "{0} min",
            ["fr-fr"] = "{0} min",
            ["it-it"] = "{0} min",
            ["nl-nl"] = "{0} min",
            ["pt-br"] = "{0} min",
            ["zh-cn"] = "{0} 分钟",
            ["zh-tw"] = "{0} 分鐘",
        };
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var strings = Path.Combine(root, "src", "OpenClaw.Tray.WinUI", "Strings");
        foreach (var path in Directory.GetFiles(strings, "Resources.resw", SearchOption.AllDirectories))
        {
            var document = XDocument.Load(path);
            var resources = document.Descendants("data")
                .ToDictionary(element => (string)element.Attribute("name")!,
                    element => element.Element("value")?.Value);
            Assert.Contains("WinGet", resources["Onboarding_Native_Acquisition.Text"]);
            Assert.Contains("Microsoft Store", resources["Onboarding_Native_Acquisition.Text"]);
            Assert.Contains("WinGet", resources["Onboarding_Native_InstallingPackage"]);
            Assert.Contains("Microsoft Store", resources["Onboarding_Native_InstallingPackageWaiting"]);
            var locale = Path.GetFileName(Path.GetDirectoryName(path))!;
            if (!expectedElapsedUnit.TryGetValue(locale, out var expected))
                Assert.Fail($"Add an elapsed-minute unit expectation for {locale}");
            Assert.Contains(expected!, resources["Onboarding_Native_InstallingPackageWaiting"]);
            Assert.Contains("WinGet", resources["Onboarding_Native_VerifyingPackage"]);
            Assert.Contains("WinGet", resources["Onboarding_Native_Cancelled"]);
            Assert.False(resources.ContainsKey("Onboarding_Native_InstallerOpened"));
            Assert.DoesNotContain(document.Root!.Nodes().OfType<XText>(),
                node => !string.IsNullOrWhiteSpace(node.Value));
        }
    }

    [Fact]
    public void CleanupRegistrationWarning_IsVisibleInBothSetupRoutesAndLocalized()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var pages = Path.Combine(root, "src", "OpenClaw.SetupEngine.UI", "Pages");
        var progressSource = File.ReadAllText(Path.Combine(pages, "ProgressPage.xaml.cs"));
        var nativeSource = File.ReadAllText(Path.Combine(pages, "NativeGatewaySetupPage.xaml.cs"));
        Assert.Contains("ctx.ShowGatewayCleanupUnavailableWarning = ShowGatewayCleanupUnavailableWarning", progressSource);
        Assert.Contains("GatewayCleanupWarningBar.IsOpen = true", progressSource);
        Assert.Contains("GatewayCleanupWarningBar.IsOpen = true", nativeSource);

        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        foreach (var (file, uid) in new[]
                 {
                     ("ProgressPage.xaml", "Onboarding_GatewayCleanupWarning"),
                     ("NativeGatewaySetupPage.xaml", "Onboarding_Native_GatewayCleanupWarning"),
                 })
        {
            var document = XDocument.Load(Path.Combine(pages, file));
            Assert.Contains(document.Descendants(), element =>
                (string?)element.Attribute(xaml + "Name") == "GatewayCleanupWarningBar" &&
                (string?)element.Attribute(xaml + "Uid") == uid &&
                (string?)element.Attribute("Severity") == "Warning");
        }

        var strings = Path.Combine(root, "src", "OpenClaw.Tray.WinUI", "Strings");
        var warningKeys = new[] { "Onboarding_GatewayCleanupWarning", "Onboarding_Native_GatewayCleanupWarning" };
        foreach (var path in Directory.GetFiles(strings, "Resources.resw", SearchOption.AllDirectories))
        {
            var resources = XDocument.Load(path).Descendants("data")
                .ToDictionary(element => (string)element.Attribute("name")!,
                    element => element.Element("value")?.Value);
            foreach (var key in warningKeys)
            {
                Assert.False(string.IsNullOrWhiteSpace(resources[key + ".Title"]));
                Assert.False(string.IsNullOrWhiteSpace(resources[key + ".Message"]));
            }
        }
    }

    [Fact]
    public void HttpSurfaces_UseSharedNativeAwareAuthorizerInsteadOfWslOnlyGate()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var tray = Path.Combine(root, "src", "OpenClaw.Tray.WinUI");
        var app = File.ReadAllText(Path.Combine(tray, "App.xaml.cs"));
        Assert.Contains("new InteractiveGatewayEndpointAuthorizer(", app);
        Assert.Contains("nativeGatewayRuntime, managedLocalPortProvenance.IsStrongCredentialAllowed, appLogger", app);
        foreach (var path in new[] { "App.xaml.cs", Path.Combine("Pages", "ChatPage.xaml.cs"),
                     Path.Combine("Pages", "ConnectionPage.xaml.cs") })
        {
            var source = File.ReadAllText(Path.Combine(tray, path));
            Assert.Contains("InteractiveEndpointAuthorizer", source);
            Assert.Contains("IsCredentialAllowed(", source);
            Assert.DoesNotContain(".IsStrongCredentialAllowed(", source);
        }
    }

    [Fact]
    public void NativeSetup_RetryRechecksDraftPortAndRendersAggregateLaunchFailure()
    {
        var source = File.ReadAllText(Path.Combine(TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.SetupEngine.UI", "Pages", "NativeGatewaySetupPage.xaml.cs"));
        Assert.Contains("window.NativeSetupDraft = await service.CreateDraftAsync(cancellationToken)", source);
        Assert.DoesNotContain("window.NativeSetupDraft ??=", source);
    }

    [Fact]
    public void NativeSetup_IsDistinctFromWslAndRechecksCapabilityWithoutIsolationWarning()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var pages = Path.Combine(root, "src", "OpenClaw.SetupEngine.UI", "Pages");
        var welcome = File.ReadAllText(Path.Combine(pages, "WelcomePage.xaml.cs"));
        Assert.Contains("SelectGatewayRoute(SetupGatewayRoute.Native)", welcome);
        Assert.Contains("NavigateToCapabilities()", welcome);
        var xaml = File.ReadAllText(Path.Combine(pages, "NativeGatewaySetupPage.xaml"));
        Assert.DoesNotContain("Not isolated", xaml);
        Assert.DoesNotContain("ConsentCheck", xaml);
        Assert.Contains("StepsPanel", xaml);
        Assert.DoesNotContain("InstallButton", xaml);
        Assert.DoesNotContain("CheckButton", xaml);
        Assert.DoesNotContain("SetupButton", xaml);
        var source = File.ReadAllText(Path.Combine(pages, "NativeGatewaySetupPage.xaml.cs"));
        Assert.DoesNotContain("ConsentCheck", source);
        Assert.Contains("await window.GetNativeGatewayEligibilityAsync()", source);
        Assert.Contains("eligibility != NativeGatewayEligibility.Available", source);
        Assert.Contains("Loaded += (_, _) => StartOperation()", source);
        Assert.Contains("await NativeGatewayPackageAcquisition.EnsureAsync(", source);
        Assert.Contains("new SetupPhaseStatus()", source);
        Assert.Contains("SetupInstallationStatus.Complete", source);
        Assert.Contains("SetupInstallationStatus.Failed", source);
        Assert.Contains("NativeGatewaySetupService", source);
        Assert.Contains("_installer.InstallAsync(commands, cancellationToken)", source);
        Assert.DoesNotContain("LaunchUriAsync", source);
        Assert.DoesNotContain("LaunchFileAsync", source);
        Assert.DoesNotContain("Architecture.Arm64", source);
        Assert.DoesNotContain("StorageFile", source);
        Assert.Contains("Onboarding_Native_InstallingPackage", source);
        Assert.Contains("Onboarding_Native_InstallingPackageWaiting", source);
        Assert.Contains("Onboarding_Native_VerifyingPackage", source);
        Assert.DoesNotContain("Onboarding_Native_InstallerOpened", source);
        Assert.Contains("NavigateToNativeAiSetup(session, prepared)", source);
        Assert.True(source.IndexOf("GatewayAiPreparation.PrepareNativeAsync", StringComparison.Ordinal) <
            source.IndexOf("NavigateToNativeAiSetup(session, prepared)", StringComparison.Ordinal));
        Assert.DoesNotContain("NavigateToNativeWizard", source);
        Assert.Contains("void ReportProgress(string message)", source);
        Assert.Contains("SetupLoadingView.DetailFor(step)", source);
        Assert.Contains("GatewayAiPreparation.PrepareNativeAsync(session, cancellationToken, progress)", source);
        Assert.DoesNotContain("BeginLoading(", source);
        Assert.DoesNotContain("SetLoadingCancellation(", source);
        Assert.Contains("IsLoaded && IsBusy && !cancellationToken.IsCancellationRequested", source);
        Assert.Contains("_operationCts?.Token == cancellationToken", source);
        Assert.Contains("if (DispatcherQueue.HasThreadAccess) Apply();", source);
        Assert.Contains("DispatcherQueue.TryEnqueue(Apply)", source);
        var stages = source[source.IndexOf("void ReportStage(", StringComparison.Ordinal)..
            source.IndexOf("var progress =", StringComparison.Ordinal)];
        Assert.Contains("NativeGatewaySetupStage.StartingGateway or NativeGatewaySetupStage.VerifyingEndpoint", stages);
        Assert.Contains("SetCurrentStep(3)", stages);
        Assert.Contains("Unloaded += (_, _) => _operationCts?.Cancel()", source);
        Assert.Contains("new NativeGatewaySetupHost(log, ReportProgress, ReportStage)", source);
        var operation = source[source.IndexOf("private async Task RunOperationAsync", StringComparison.Ordinal)..
            source.IndexOf("private async Task ConfigureAsync", StringComparison.Ordinal)];
        Assert.Contains("var log = SetupWindow.Active?.NativeSetupLog;", operation);
        Assert.Contains("using var logLease = log?.RetainForOperation();", operation);
        Assert.Contains("AttachLog(log);", operation);
        Assert.True(operation.IndexOf("var log = SetupWindow.Active?.NativeSetupLog;", StringComparison.Ordinal) <
                    operation.IndexOf("using var logLease = log?.RetainForOperation();", StringComparison.Ordinal));
        Assert.True(operation.IndexOf("using var logLease = log?.RetainForOperation();", StringComparison.Ordinal) <
                    operation.IndexOf("AttachLog(log);", StringComparison.Ordinal));
        Assert.True(operation.IndexOf("using var logLease = log?.RetainForOperation();", StringComparison.Ordinal) <
                    operation.IndexOf("await ", StringComparison.Ordinal));
        Assert.True(source.IndexOf("if (SetupPreview.IsActive)", StringComparison.Ordinal) <
                    source.IndexOf("_operation = RunOperationAsync", StringComparison.Ordinal));
        Assert.DoesNotContain("message => StatusText.Text = message", source);
        Assert.DoesNotContain("BuildDefaultSteps", source);
        Assert.DoesNotContain("CleanBeforeRun", source);
        Assert.DoesNotContain("MxcAvailability", source);
    }

    [Fact]
    public void Welcome_RecommendsProbedNativeWhileKeepingWslAlwaysVisible()
    {
        var pages = Path.Combine(TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.SetupEngine.UI", "Pages");
        var document = XDocument.Load(Path.Combine(pages, "WelcomePage.xaml"));
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace names = "http://schemas.microsoft.com/winfx/2006/xaml";
        var primary = Assert.Single(document.Descendants(xaml + "ListView"));
        Assert.Equal("GatewayChoiceSelector", (string?)primary.Attribute(names + "Name"));
        Assert.Equal("Single", (string?)primary.Attribute("SelectionMode"));
        Assert.Equal(new[] { "InstallChoice", "ConnectChoice", "NativeChoice" },
            primary.Elements(xaml + "ListViewItem").Select(element => (string?)element.Attribute(names + "Name")));
        var native = primary.Elements().Last();
        Assert.Equal("False", (string?)native.Attribute("IsEnabled"));
        var nativeBadge = Assert.Single(native.Descendants(), element =>
            element.Name.LocalName == "RecommendedBadge" &&
            (string?)element.Attribute(names + "Name") == "NativeRecommendedBadge");
        Assert.Null(nativeBadge.Attribute("Visibility"));
        Assert.Empty(document.Descendants(xaml + "Expander"));
        Assert.DoesNotContain(document.Descendants(), element =>
            (string?)element.Attribute("Content") == "Check again");
        var wsl = primary.Elements(xaml + "ListViewItem").First();
        Assert.Null(wsl.Attribute("Visibility"));
        Assert.Null(wsl.Attribute("IsEnabled"));
        Assert.Contains(wsl.Descendants(), element =>
            (string?)element.Attribute(names + "Name") == "WslRecommendedBadge");
        var source = File.ReadAllText(Path.Combine(pages, "WelcomePage.xaml.cs"));
        Assert.Contains("window.GetNativeGatewayEligibilityAsync()", source);
        Assert.Contains("NativeGatewaySetupEligibility.ResolveSelection", source);
        Assert.Contains("generation != _probeGeneration", source);
        Assert.Contains("NativeGatewayEligibility.CapabilityUnavailable", source);
        Assert.Contains("ms-settings:windowsupdate", source);
        Assert.Contains("ShowWindowsUpdateError()", source);
        Assert.Contains("NativeGatewayEligibility.Available", source);
        Assert.Contains("ApplyNativeChoicePresentation(null)", source);
        Assert.Contains("ApplyNativeChoicePresentation(eligibility)", source);
        Assert.Contains("PlaceNativeChoice(available ? 0 : GatewayChoiceSelector.Items.Count - 1)", source);
        Assert.Contains("object? selectedItem = GatewayChoiceSelector.SelectedItem", source);
        Assert.Contains("GatewayChoiceSelector.Items.RemoveAt(currentIndex)", source);
        Assert.Contains("GatewayChoiceSelector.Items.Insert(targetIndex, NativeChoice)", source);
        Assert.Contains("GatewayChoiceSelector.SelectedItem = selectedItem", source);
        Assert.DoesNotContain("NativeChoice.Visibility", source);
        Assert.DoesNotContain("NativeRecommendedBadge.Visibility", source);
        Assert.Contains("WslRecommendedBadge.Visibility = available ? Visibility.Collapsed : Visibility.Visible", source);
        Assert.Contains("GatewaySetupChoice.Wsl => InstallChoice", source);
        Assert.Contains("ReferenceEquals(GatewayChoiceSelector.SelectedItem, InstallChoice)", source);
        Assert.Contains("_selectedChoice is GatewaySetupChoice.Existing or GatewaySetupChoice.Wsl", source);
        Assert.Contains("else if (_selectedChoice == GatewaySetupChoice.Wsl)", source);
        Assert.Contains("nameof(DetectLocalAiAvailabilityAsync)", source);
        Assert.DoesNotContain("InstallChoice.Visibility", source);
        Assert.DoesNotContain("AlternativeOptions", source);
        Assert.DoesNotContain("WslChoiceSelector", source);
        Assert.DoesNotContain("ShowAlternatives", source);
        Assert.DoesNotContain("NativeRecheck", source);
    }

    [Fact]
    public void Welcome_KeepsUnsupportedNativeChoiceLastWithSeparateSupportCard()
    {
        var pages = Path.Combine(TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.SetupEngine.UI", "Pages");
        var document = XDocument.Load(Path.Combine(pages, "WelcomePage.xaml"));
        XNamespace names = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Named(string name) => document.Descendants().Single(
            element => (string?)element.Attribute(names + "Name") == name);
        var native = Named("NativeChoice");
        Assert.Equal("False", (string?)native.Attribute("IsEnabled"));
        var nativeBadge = Assert.Single(native.Descendants(), element =>
            element.Name.LocalName == "RecommendedBadge" &&
            (string?)element.Attribute(names + "Name") == "NativeRecommendedBadge");
        Assert.Null(nativeBadge.Attribute("Visibility"));
        var card = Named("NativeSupportCard");
        var selector = Named("GatewayChoiceSelector");
        Assert.Contains(card, selector.ElementsAfterSelf());
        // A quiet note under the choices, not a separate card surface.
        Assert.Null(card.Attribute("Background"));
        Assert.Contains(card, Named("NativeSupportStatus").Ancestors());
        Assert.Contains(card, Named("WindowsUpdateButton").Ancestors());
        Assert.DoesNotContain(native, card.Ancestors());
        var source = File.ReadAllText(Path.Combine(pages, "WelcomePage.xaml.cs"));
        Assert.Contains("NativeChoice.IsEnabled = available", source);
        Assert.Contains("PlaceNativeChoice(available ? 0 : GatewayChoiceSelector.Items.Count - 1)", source);
        Assert.DoesNotContain("NativeChoice.Visibility", source);
        Assert.DoesNotContain("NativeRecommendedBadge.Visibility", source);
        Assert.Contains("WslRecommendedBadge.Visibility = available ? Visibility.Collapsed : Visibility.Visible", source);
        Assert.Contains("NativeSupportCard.Visibility = available ? Visibility.Collapsed : Visibility.Visible", source);
        Assert.Contains("\", \" + SetupLocalization.GetString(\"Onboarding_Native_Recommended.Text\")", source);
    }

    [Fact]
    public void Welcome_GatewayLabelsMatchEnglishResourcesAndAccessibleNames()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var pages = Path.Combine(root, "src", "OpenClaw.SetupEngine.UI", "Pages");
        var document = XDocument.Load(Path.Combine(pages, "WelcomePage.xaml"));
        XNamespace names = "http://schemas.microsoft.com/winfx/2006/xaml";
        var resources = XDocument.Load(Path.Combine(root, "src", "OpenClaw.Tray.WinUI", "Strings", "en-us", "Resources.resw"))
            .Descendants("data").ToDictionary(
                element => (string)element.Attribute("name")!, element => element.Element("value")?.Value);
        var choice = document.Descendants().Single(element => (string?)element.Attribute(names + "Name") == "NativeChoice");
        var title = choice.Descendants().Single(element =>
            (string?)element.Attribute(names + "Uid") == "Onboarding_Native_Title");
        Assert.Equal("Install a local native gateway", (string?)title.Attribute("Text"));
        Assert.Equal("Install a local native gateway", resources["Onboarding_Native_Title.Text"]);
        var wsl = document.Descendants().Single(element => (string?)element.Attribute(names + "Name") == "InstallChoice");
        Assert.Equal("Install a local Gateway (WSL), recommended", (string?)wsl.Attribute("AutomationProperties.Name"));
        Assert.Equal("Install a local Gateway (WSL)", resources["Onboarding_Copy_GatewayLocalTitle.Text"]);
        Assert.Equal("Install and set up an OpenClaw gateway on this device", resources["Onboarding_Native_Description.Text"]);
        var source = File.ReadAllText(Path.Combine(pages, "WelcomePage.xaml.cs"));
        Assert.Contains("AutomationProperties.SetName(InstallChoice, SetupLocalization.GetString(\"Onboarding_Wsl_Title.Text\"))", source);
    }

    [Fact]
    public void Welcome_NativeBadgeSharesHeadingWithoutRedundantSuccessCopy()
    {
        var pages = Path.Combine(TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.SetupEngine.UI", "Pages");
        var document = XDocument.Load(Path.Combine(pages, "WelcomePage.xaml"));
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace names = "http://schemas.microsoft.com/winfx/2006/xaml";
        var native = document.Descendants(xaml + "ListViewItem")
            .Single(element => (string?)element.Attribute(names + "Name") == "NativeChoice");
        var heading = native.Descendants(xaml + "StackPanel")
            .Single(element => (string?)element.Attribute("Orientation") == "Horizontal" &&
                element.Elements().Any(child => (string?)child.Attribute(names + "Uid") == "Onboarding_Native_Title"));
        Assert.Contains(heading.Elements(), element =>
            (string?)element.Attribute(names + "Uid") == "Onboarding_Native_Title");
        Assert.Contains(heading.Descendants(), element =>
            element.Name.LocalName == "RecommendedBadge" &&
            (string?)element.Attribute(names + "Name") == "NativeRecommendedBadge");
        var description = heading.ElementsAfterSelf().First();
        Assert.Equal("Onboarding_Native_Description", (string?)description.Attribute(names + "Uid"));
        Assert.Equal("Install and set up an OpenClaw gateway on this device", (string?)description.Attribute("Text"));
        Assert.Empty(description.ElementsAfterSelf());
        Assert.DoesNotContain(document.Descendants(), element =>
            (string?)element.Attribute(names + "Name") is "NativeSupportAvailablePanel" or "NativeSupportAvailableText");
        var state = Assert.Single(document.Descendants(), element =>
            (string?)element.Attribute(names + "Name") == "NativeRecommendedState");
        // Recommendation only moves the inline label; the accent glyph tile follows selection.
        Assert.DoesNotContain(state.Descendants(), element => element.Name.LocalName == "Setter");
        Assert.Equal("SetupGlyphTile", Assert.Single(document.Descendants(), element =>
            (string?)element.Attribute(names + "Name") == "NativeIconBackground").Name.LocalName);
        var source = File.ReadAllText(Path.Combine(pages, "WelcomePage.xaml.cs"));
        Assert.Contains("SetupGlyphTile.SyncSelection(GatewayChoiceSelector)", source);
        Assert.Contains("VisualStateManager.GoToState(this, \"WslRecommendedState\", false)", source);
        Assert.Contains("available ? \"NativeRecommendedState\" : \"WslRecommendedState\"", source);
        Assert.Contains("NativeSupportStatusPanel.Visibility = available ? Visibility.Collapsed : Visibility.Visible", source);
        Assert.Contains("NativeGatewayEligibilityText.Apply(NativeSupportStatus, eligibility)", source);
        Assert.Equal(3, source.Split("NativeGatewayEligibilityText.ApplyPlain(", StringSplitOptions.None).Length - 1);
        Assert.Contains("CreatePeerForElement(NativeSupportStatus)", source);
        var eligibilityText = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.SetupEngine.UI", "NativeGatewayEligibilityText.cs"));
        Assert.Contains("AutomationProperties.SetName(target, text)", eligibilityText);
        Assert.Contains("target.ClearValue(AutomationProperties.NameProperty)", eligibilityText);
    }

    [Fact]
    public void Welcome_NativeUnavailableEmphasisTokensRemainLocalizedSubstrings()
    {
        var stringsDir = Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI", "Strings");

        foreach (var directory in Directory.GetDirectories(stringsDir))
        {
            var resources = XDocument.Load(Path.Combine(directory, "Resources.resw"))
                .Descendants("data")
                .ToDictionary(
                    element => (string)element.Attribute("name")!,
                    element => element.Element("value")?.Value ?? "");
            string guidance = resources["Onboarding_Native_SupportUnavailable"];
            var ranges = new List<(int Start, int Length)>();

            foreach (var suffix in new[]
                     {
                         "Lead",
                         "Alternatives",
                         "InsiderProgram",
                         "Channels",
                         "WindowsVersion",
                         "WindowsUpdate",
                     })
            {
                string emphasis = resources[$"Onboarding_Native_SupportUnavailable{suffix}"];
                Assert.False(string.IsNullOrWhiteSpace(emphasis));
                int start = guidance.IndexOf(emphasis, StringComparison.Ordinal);
                Assert.True(start >= 0, $"{suffix} is not a substring in {directory}");
                ranges.Add((start, emphasis.Length));
            }

            ranges.Sort((left, right) => left.Start.CompareTo(right.Start));
            Assert.All(ranges.Zip(ranges.Skip(1)), pair =>
                Assert.True(pair.First.Start + pair.First.Length <= pair.Second.Start));
        }
    }

    [Theory]
    [InlineData("en-us", "isolation-session capability", "does not guarantee availability", "WSL", "existing gateway", "If you need to update Windows")]
    [InlineData("fr-fr", "capacité de session isolée", "ne garantit pas sa disponibilité", "WSL", "Gateway existant", "Si vous devez mettre Windows à jour")]
    [InlineData("it-it", "funzionalità di sessione isolata", "non ne garantisce la disponibilità", "WSL", "Gateway esistente", "Se devi aggiornare Windows")]
    [InlineData("nl-nl", "isolatiesessiefunctionaliteit", "garandeert niet dat deze beschikbaar is", "WSL", "bestaande Gateway", "Als u Windows moet bijwerken")]
    [InlineData("pt-br", "capacidade de sessão isolada", "não garante sua disponibilidade", "WSL", "Gateway existente", "Se precisar atualizar o Windows")]
    [InlineData("zh-cn", "隔离会话功能", "并不保证此功能可用", "WSL", "现有 Gateway", "如果需要更新 Windows")]
    [InlineData("zh-tw", "隔離工作階段功能", "並不保證此功能可用", "WSL", "現有 Gateway", "如果需要更新 Windows")]
    public void Welcome_NativeUnavailableGuidanceExplainsCapabilityAndAlternativesEvenOnNewerWindows(
        string locale, string capability, string noGuarantee, string wsl, string existing, string conditionalUpdate)
    {
        var document = XDocument.Load(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI",
            "Strings", locale, "Resources.resw"));
        string guidance = document.Descendants("data")
            .Single(element => (string?)element.Attribute("name") == "Onboarding_Native_SupportUnavailable")
            .Element("value")!.Value;

        Assert.Contains(capability, guidance);
        Assert.Contains(noGuarantee, guidance);
        Assert.Contains(wsl, guidance);
        Assert.Contains(existing, guidance);
        Assert.Contains(conditionalUpdate, guidance);
    }

    [Theory]
    [InlineData("en-us", "Advanced options", "clean reinstall", "vary by device", "reopen this page")]
    [InlineData("fr-fr", "Options avancées", "réinstallation complète", "varier selon l'appareil", "rouvrir cette page")]
    [InlineData("it-it", "Opzioni avanzate", "reinstallazione pulita", "variare a seconda del dispositivo", "riaprire questa pagina")]
    [InlineData("nl-nl", "Geavanceerde opties", "schone herinstallatie", "per apparaat verschillen", "Open deze pagina")]
    [InlineData("pt-br", "Opções avançadas", "reinstalação limpa", "variar conforme o dispositivo", "reabrir esta página")]
    [InlineData("zh-cn", "高级选项", "全新安装系统", "因设备而异", "重新打开此页面")]
    [InlineData("zh-tw", "進階選項", "全新安裝系統", "因裝置而異", "重新開啟此頁面")]
    public void Welcome_NativeUnavailableGuidanceIncludesEnrollmentTradeoffAndRecheck(
        string locale, string advancedOptions, string cleanReinstall, string rollout, string reopen)
    {
        var document = XDocument.Load(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI",
            "Strings", locale, "Resources.resw"));
        string guidance = document.Descendants("data")
            .Single(element => (string?)element.Attribute("name") == "Onboarding_Native_SupportUnavailable")
            .Element("value")!.Value;

        Assert.Contains(advancedOptions, guidance);
        Assert.Contains("26H1", guidance);
        Assert.Contains("25H2/26H2", guidance);
        Assert.Contains(cleanReinstall, guidance);
        Assert.Contains(rollout, guidance);
        Assert.Contains(reopen, guidance);
        Assert.Equal(3, guidance.Split("\n\n", StringSplitOptions.None).Length);
    }

    [Fact]
    public void NativeWizard_UsesSharedPageAndRpc_WithFailClosedStagedAuthorization()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var window = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.SetupEngine.UI", "SetupWindow.xaml.cs"));
        var wizard = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.SetupEngine.UI", "Pages", "WizardPage.xaml.cs"));
        var host = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.SetupEngine.UI", "NativeGatewaySetupHost.cs"));
        Assert.Contains("NativeSetupSession = session;", window);
        Assert.Contains("NavigateTo(typeof(WizardPage), _config)", window);
        Assert.Contains("ApplyStartupPreference: _startupRegistrationAllowed && _persistStartupPreferenceOnComplete", window);
        Assert.Contains("WizardPage wizardPage => wizardPage.CancelAndWaitAsync()", window);
        Assert.Contains("await nativeCleanup", window);
        Assert.Contains("await ReleaseNativeSetupAsync()", window);
        Assert.Contains("NativeGatewaySetupConnection.ConnectAsync(native, _pageLifetime.Token)", wizard);
        Assert.DoesNotContain("new OpenClawGatewayClient", wizard);
        var gatewaySession = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.SetupEngine", "SetupGatewaySession.cs"));
        Assert.Contains("if (record.NativePackageFamilyName is not null)", gatewaySession);
        var adapter = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.SetupEngine", "NativeGatewaySetupConnection.cs"));
        Assert.Contains("await owner.PrepareConnectionForAdmissionAsync(ct)", adapter);
        Assert.Contains("owner.AuthorizeAsync", adapter);
        Assert.Contains("NativeGatewaySetupSession.GetPairingGuidance(requestId)", adapter);
        Assert.Contains("await owner.ApproveWizardPairingAsync(error.RequestId, linked.Token)", adapter);
        // Pairing and device-token recovery are each budgeted once per connect sequence,
        // and recovery never runs on the finalization path (allowPairing: false).
        Assert.Contains("allowPairing && !pairingAttempted", adapter);
        Assert.Contains("allowPairing && !recoveryAttempted", adapter);
        Assert.Contains("observedFailure == GatewayErrorKind.DeviceTokenMismatch", adapter);
        Assert.Contains("await owner.RecoverRejectedOperatorTokenAsync(storedDeviceToken, linked.Token)", adapter);
        var nativeConnection = adapter[
            adapter.IndexOf("private static async Task<NativeGatewaySetupConnection> ConnectCoreAsync", StringComparison.Ordinal)..
            adapter.IndexOf("public async Task<JsonElement> RequestAsync", StringComparison.Ordinal)];
        Assert.True(nativeConnection.IndexOf("for (var attempt", StringComparison.Ordinal) <
                    nativeConnection.IndexOf("new OpenClawGatewayClient", StringComparison.Ordinal));
        Assert.Contains("client.Dispose();", nativeConnection);
        Assert.Contains("client.HandshakeAuthorizationAsync = client.ReconnectAuthorizationAsync =", nativeConnection);
        Assert.True(nativeConnection.IndexOf("client.HandshakeAuthorizationAsync =", StringComparison.Ordinal) <
                    nativeConnection.IndexOf("await client.ConnectAsync()", StringComparison.Ordinal));
        Assert.DoesNotContain("client.DisconnectAsync()", nativeConnection);
        Assert.Contains("[\"devices\", \"list\", \"--json\"]", host);
        Assert.Contains("[\"devices\", \"approve\", requestId, \"--json\"]", host);
        Assert.Equal(2, host.Split("environment, CliCommandTimeout, \"").Length - 1);
        Assert.Contains("WizardPayloadHelpers.GetNativeTerminalError(payload)", wizard);
        Assert.Contains("ShowError(SetupLogger.Sanitize(nativeError))", wizard);
        Assert.Matches(
            @"if \(_nativeSession is null && !string.IsNullOrWhiteSpace\(error\)\)\s*\{\s*var decision = SetupWizardRunner.DecideTerminalWizardError\(",
            wizard);
        Assert.DoesNotContain("--url", host);
        Assert.DoesNotContain("--latest", host);
        Assert.Contains("new { mode = \"local\", installDaemon = false }", wizard);
        Assert.Contains("SendWizardRequestAsync(connection, generation, \"wizard.start\"", wizard);
        Assert.Contains("SendWizardRequestAsync(connection, generation, \"wizard.next\"", wizard);
        Assert.Contains("SendWizardRequestAsync(connection, generation, \"wizard.cancel\"", wizard);
        Assert.Equal(1, wizard.Split(".SendWizardRequestAsync(", StringSplitOptions.None).Length - 1);
        Assert.Contains("await native.RequestAsync(method, parameters, timeoutMs, ct)", wizard);
        Assert.Contains("return new(connection.Client, connection)", wizard);
        Assert.Contains("ReferenceEquals(connection, _connection)", wizard);
        Assert.Contains("(method, parameters, timeout) => SendWizardRequestAsync(connection, generation", wizard);
        var close = wizard[wizard.IndexOf("private async Task CancelAndWaitCoreAsync", StringComparison.Ordinal)..
            wizard.IndexOf("private Task StartWizardAsync", StringComparison.Ordinal)];
        Assert.DoesNotContain("_nativeSession", close);
        Assert.Contains("await startTask", close);
        Assert.Contains("_nativeSession?.MarkWizardCompleted()", wizard);
        Assert.Contains("await native.CompleteAsync(native.LifetimeToken, _config!.Capabilities)", wizard);
        Assert.Contains("await native.RestartAsync(native.LifetimeToken)", wizard);
        Assert.Contains("nativeLogPath: isolated ? null : _nativeSession?.ConsoleLogPath", wizard);
        Assert.Contains("StartConsoleTailAsync(connection, generation)", wizard);
        Assert.Contains("WizardConsoleTail.CreateGatewayLogReader(", wizard);
        var focused = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.SetupEngine.UI", "Pages", "AiSetupPage.xaml.cs"));
        Assert.Contains("NativeSession is { IsIsolated: false }", focused);
        var preparation = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.SetupEngine.UI", "NativeAiPreparation.cs"));
        Assert.Contains("WizardConsoleTail.CreateGatewayLogReader(transport.RequestAsync)", preparation);
        Assert.Contains("AttachIsolatedConsole(preparedConsole)", focused);
        Assert.Contains("Onboarding_Wizard_GatewayConsoleGap", focused);
        Assert.Contains("Onboarding_Wizard_GatewayConsoleUnavailable", focused);
        Assert.DoesNotContain("onboard", host);
        Assert.DoesNotContain("wsl.exe", host);
        Assert.DoesNotContain("RunInWslAsync", host);
        Assert.Contains("[\"setup\"]", host);
        Assert.Contains("[\"config\", \"validate\", \"--json\"]", host);
        Assert.Contains("[\"gateway\", \"health\", \"--json\", \"--timeout\", timeoutMilliseconds]", host);
        Assert.False(File.Exists(Path.Combine(root, "src", "OpenClaw.SetupEngine", "NativeGatewayTerminalCommand.cs")));
    }

    [Fact]
    public void NativeFocusedFlow_UsesOwnedTransportAndFreshVerificationWithoutForgedWizardCompletion()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var ui = Path.Combine(root, "src", "OpenClaw.SetupEngine.UI");
        var window = File.ReadAllText(Path.Combine(ui, "SetupWindow.xaml.cs"));
        var ai = File.ReadAllText(Path.Combine(ui, "Pages", "AiSetupPage.xaml.cs"));
        var session = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.SetupEngine", "NativeGatewaySetupSession.cs"));
        var start = window.IndexOf("internal void NavigateToNativeAiSetup", StringComparison.Ordinal);
        var route = window[start..window.IndexOf("internal async Task CancelNativeAiSetupAsync", start, StringComparison.Ordinal)];
        Assert.Contains("typeof(AiSetupPage)", route);
        Assert.DoesNotContain("WizardPage", route);
        Assert.Contains("NativeGatewaySetupConnection.ConnectAsync(native, ct, _loading)", ai);
        Assert.Contains("await native.RestartAsync(token)", ai);
        Assert.Contains("native.VerifyAsync(proof, ct, _finishingLoading)", window);
        Assert.Contains("native.CompleteVerifiedAsync(proof, _config.Capabilities, ct,", window);
        Assert.Contains("ReconcileNativeAsync", window);
        Assert.Contains("await afterVerification(connection, linked.Token)", session);
        Assert.DoesNotContain("MarkWizardCompleted", ai);
        Assert.DoesNotContain("MarkWizardCompleted", window);
        Assert.Contains("ConnectForFinalizationAsync", session);
        Assert.Contains("await VerifyConnectionAsync(connection, proof, linked.Token, progress,", session);
        Assert.Contains("SetupNotReadyRetry.For(() => RequireFinalizationGeneration(connection, healthy.Generation))", session);
        Assert.Contains("registry.Save(beforePublication)", session);
        foreach (var file in new[] { Path.Combine(ui, "Pages", "AiSetupPage.xaml"),
                     Path.Combine(ui, "Controls", "ProviderSetupDialog.xaml") })
        {
            var xaml = File.ReadAllText(file);
            foreach (var action in new[] { "OpenTerminal", "RestartGateway", "RestartAi", "CancelSetup" })
                Assert.Contains($"Tag=\"{action}\"", xaml);
        }
        var ready = File.ReadAllText(Path.Combine(ui, "Pages", "AiReadyPage.xaml"));
        Assert.DoesNotContain("NativeSummary", ready);
        Assert.DoesNotContain("NativeGatewaySummary", ready);
        Assert.DoesNotContain("NativeCapabilitiesSummary", ready);
        Assert.DoesNotContain("Onboarding_Native_FeaturesNote", ready);
        Assert.Contains("GatewayAiSetupPresentation.ShowNativeRecovery", ai);
        Assert.DoesNotContain("UpdateNativeRecovery(true", ai);
    }

    [Fact]
    public void OptionalSetup_UsesOnePolicyAndValidatedHandoffForNativeWslAndHeadless()
    {
        // Retire when WizardPage's RPC loop has an injectable behavioral test seam.
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var wizard = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.SetupEngine.UI", "Pages", "WizardPage.xaml.cs"));
        var runner = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.SetupEngine", "SetupWizardRunner.cs"));
        foreach (var source in new[] { wizard, runner })
        {
            Assert.Contains("WizardOnboardingPolicy.Evaluate(", source);
            Assert.Contains("WizardOptionalSetupHandoff.CompleteAsync(", source);
            Assert.DoesNotContain("\"Optional apps\"", source);
            Assert.DoesNotContain("\"Search provider\"", source);
        }

        var handoff = wizard[
            wizard.IndexOf("if (onboarding.Action == WizardOnboardingAction.Finish)", StringComparison.Ordinal)..
            wizard.IndexOf("object next = onboarding.Action", StringComparison.Ordinal)];
        Assert.Contains("_nativeSession?.MarkOptionalSetupDeferred()", handoff);
        Assert.Contains("await CompleteSetupAsync(generation)", handoff);
        Assert.DoesNotContain("MarkWizardCompleted", handoff);
        Assert.True(handoff.IndexOf("WizardOptionalSetupHandoff.CompleteAsync", StringComparison.Ordinal) <
                    handoff.IndexOf("MarkOptionalSetupDeferred", StringComparison.Ordinal));
        Assert.Contains("SetupWizardRunner.IsInstallDaemonParameterUnsupported(ex)", wizard);
    }

    [Fact]
    public void NativeCompletion_DoesNotClaimWslRunningOrDevicePaired()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var complete = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.SetupEngine.UI", "Pages", "CompletePage.xaml.cs"));
        var start = complete.IndexOf("if (args.NativeGatewayUrl", StringComparison.Ordinal);
        var native = complete[start..complete.IndexOf("\n            else", start, StringComparison.Ordinal)];
        Assert.DoesNotContain("SummaryPanel.Visibility = Visibility.Collapsed", native);
        Assert.Contains("DevicePairedSummaryCard.Visibility = Visibility.Collapsed", native);
        Assert.Contains("NativeFeaturesNote.Visibility = Visibility.Visible", native);
        Assert.Contains("Onboarding_Native_ConfiguredTitle", native);
        Assert.Contains("args.NativeCapabilitySummary", native);
        Assert.Contains("NodeModeBanner.Visibility = Visibility.Collapsed", native);
        Assert.Contains("Onboarding_Native_Configured", native);
    }

    [Fact]
    public void NativeCapabilities_ReusePermissionsButDoNotProbeOrInstallWslAddons()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.SetupEngine.UI", "Pages", "CapabilitiesPage.xaml.cs"));
        var window = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.SetupEngine.UI", "SetupWindow.xaml.cs"));
        var policy = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.SetupEngine", "OnboardingFlowPolicy.cs"));
        Assert.Contains("SetupWindow.Active?.AccessDraft", source);
        Assert.Contains("_draft.SetCapability(capability, toggle.IsOn)", source);
        Assert.DoesNotContain("TailscaleToggle", source);
        Assert.Contains("StartupPreferenceRow.Visibility = window?.ShowStartupPreference == true &&", source);
        Assert.Contains("_draft.Route != SetupGatewayRoute.ManagedWsl", source);
        Assert.DoesNotContain("SetupGatewayRoute.ManagedWsl or SetupGatewayRoute.Native", source);
        Assert.Contains("OnboardingAccessDestination.NativeGatewaySetup", window);
        Assert.Contains("NavigateToNativeGatewaySetup()", window);
        Assert.Contains("SetupGatewayRoute.Native => OnboardingAccessDestination.NativeGatewaySetup", policy);
    }

    [Fact]
    public void NativeFinalization_SavesCapabilityChoicesBeforeReleasingSessionAndShowingSuccess()
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var wizard = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.SetupEngine.UI", "Pages", "WizardPage.xaml.cs"));
        var completion = wizard[wizard.IndexOf("private async Task CompleteSetupAsync", StringComparison.Ordinal)..];
        Assert.True(completion.IndexOf("_nativeFinalizationInProgress = true", StringComparison.Ordinal) <
                    completion.IndexOf("await native.CompleteAsync", StringComparison.Ordinal));
        Assert.True(completion.IndexOf("HideRecoveryActions()", StringComparison.Ordinal) <
                    completion.IndexOf("await native.CompleteAsync", StringComparison.Ordinal));
        Assert.Contains("finally", completion);
        Assert.Contains("_nativeFinalizationInProgress = false", completion);
        foreach (var method in new[] { "StartOverAsync()", "SkipWizardAsync()" })
        {
            var start = wizard.IndexOf($"private async Task {method}", StringComparison.Ordinal);
            var body = wizard[start..wizard.IndexOf("var generation = AdvanceOperationGeneration()", start, StringComparison.Ordinal)];
            Assert.Contains("if (_nativeFinalizationInProgress)", body);
        }
        Assert.True(completion.IndexOf("await native.CompleteAsync", StringComparison.Ordinal) <
                    completion.IndexOf("setupWindow.SaveNativeCapabilities()", StringComparison.Ordinal));
        Assert.True(completion.IndexOf("setupWindow.SaveNativeCapabilities()", StringComparison.Ordinal) <
                    completion.IndexOf("await setupWindow.ReleaseNativeSetupAsync()", StringComparison.Ordinal));
        Assert.True(completion.IndexOf("await setupWindow.ReleaseNativeSetupAsync()", StringComparison.Ordinal) <
                    completion.IndexOf("setupWindow.NavigateToNativeComplete", StringComparison.Ordinal));
        var window = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.SetupEngine.UI", "SetupWindow.xaml.cs"));
        Assert.Contains("_persistStartupPreferenceOnComplete = false;", window);
        Assert.Contains("SaveSetupChoices(AutoStartAfterSetup)", window);
        Assert.Contains("NavigateToCapabilities(back: true)", window);
        var cancelStart = wizard.IndexOf("window.NavigateToNativeCapabilities()", StringComparison.Ordinal);
        Assert.True(cancelStart >= 0);
        Assert.DoesNotContain("window.NavigateToNativeGatewaySetup()", wizard);
    }

    [Fact]
    public void NativeCopy_IsPresentInEverySupportedLocale()
    {
        var strings = Path.Combine(TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI", "Strings");
        var expected = XDocument.Load(Path.Combine(strings, "en-us", "Resources.resw")).Descendants("data")
            .Select(element => (string?)element.Attribute("name"))
            .Where(name => name?.StartsWith("Onboarding_Native_", StringComparison.Ordinal) == true ||
                           name == "Onboarding_Wsl_Title.Text")
            .ToArray();
        Assert.NotEmpty(expected);
        foreach (var file in Directory.EnumerateFiles(strings, "Resources.resw", SearchOption.AllDirectories))
        {
            var keys = XDocument.Load(file).Descendants("data").ToDictionary(
                element => (string)element.Attribute("name")!, element => element.Element("value")?.Value);
            foreach (var key in expected)
                Assert.True(keys.TryGetValue(key!, out var text) && !string.IsNullOrWhiteSpace(text), $"{file}: {key}");
        }
    }

    [Fact]
    public void PackageResolver_DoesNotUseUnqualifiedPathAliasOrInstallPackage()
    {
        var path = Path.Combine(TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.SetupEngine.UI",
            "NativeGatewayPackageResolver.cs");
        var source = File.ReadAllText(path);
        Assert.Contains("FindPackagesForUser(string.Empty)", source);
        // Trust gating and branch selection live in NativeGatewayPackageIdentity.IsCandidate (behavior-tested
        // in OpenClaw.Connection.Tests); the resolver must apply it to every registered package.
        Assert.Contains(
            "NativeGatewayPackageIdentity.IsCandidate( package.Id.Name, package.Id.Publisher, package.Id.FamilyName, expectedFamily, devPatch)",
            System.Text.RegularExpressions.Regex.Replace(source, @"\s+", " "));
        Assert.DoesNotContain("NativeGatewayPackageIdentity.IsSelectable(", source);
        Assert.DoesNotContain("NativeGatewayPackageIdentity.IsResolvable(", source);
        Assert.Contains("ResolveCoreAsync(null, cancellationToken)", source);
        Assert.Contains("ResolveCoreAsync(expectedFamily, cancellationToken)", source);
        Assert.Contains("packages.Length > 1", source);
        Assert.Contains("package.Status.VerifyIsOK()", source);
        Assert.Contains("\"Microsoft\", \"WindowsApps\", family", source);
        Assert.DoesNotContain("AddPackageAsync", source);
        Assert.DoesNotContain("Add-AppxPackage", source);
        Assert.Contains("NativeGatewayDataPathMapper.Resolve(", source);
        Assert.DoesNotContain("LogFileLauncher.ResolveRealPath", source);
    }
}
