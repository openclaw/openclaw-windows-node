using System.Diagnostics;
using System.Text.RegularExpressions;
using OpenClaw.Connection.Migration;
using Xunit.Sdk;

namespace OpenClaw.Tray.Tests;

public sealed class InnoMigrationContractTests
{
    [Fact]
    public void StorePreviewGuard_PrecedesInstanceForwardingAndNormalServices()
    {
        var app = Read("src", "OpenClaw.Tray.WinUI", "App.xaml.cs");
        var launch = app[app.IndexOf("private async Task OnLaunchedAsync", StringComparison.Ordinal)..];
        var guard = launch.IndexOf("await StoreMigrationStartupGuard.ShouldStopLaunchAsync(DeepLinkPipeName)", StringComparison.Ordinal);
        Assert.True(guard > launch.IndexOf("await CliUninstallHandler.RunAsync", StringComparison.Ordinal));
        Assert.True(guard < launch.IndexOf("GetLaunchActivation()", StringComparison.Ordinal));
        Assert.True(guard < launch.IndexOf("_mutex = new Mutex(", StringComparison.Ordinal));
        Assert.True(guard < launch.IndexOf("new ActivationRouter(", StringComparison.Ordinal));
        Assert.True(guard < launch.IndexOf("new SettingsManager()", StringComparison.Ordinal));
        Assert.DoesNotContain("new InnoInstallationDetector(", app);
        Assert.DoesNotContain("new MigrationStartupRecordReader(", app);
        Assert.DoesNotContain("new StoreMigrationStartupCoordinator(", app);

        var helper = Read("src", "OpenClaw.Tray.WinUI", "Helpers", "StoreMigrationStartupGuard.cs");
        Assert.Matches(@"#if !STORE_MIGRATION_PREVIEW && !PRODUCTION_MIGRATION\s+return false;\s+#else", helper);
        Assert.Contains("new StoreMigrationWorkflow(", helper);
        Assert.Contains("new StoreMigrationWindow(", helper);
        Assert.Contains("return !await window.ShowAsync()", helper);
        Assert.DoesNotContain("MessageBoxW", helper);
        helper = Read("src", "OpenClaw.Tray.WinUI", "Helpers", "StoreMigrationOperations.cs");
        Assert.Contains("new StoreMigrationStartupCoordinator(", helper);
        Assert.Contains("new StoreMigrationConsentCoordinator(", helper);
        Assert.Contains("MigrationRecordCodec.PackageName", helper);
        Assert.Contains("MigrationRecordCodec.PackagePublisher", helper);
        Assert.DoesNotContain("File.Write", helper);
        Assert.DoesNotContain("SetPackagedAutoStartAsync", helper);
        Assert.Contains("new InnoMutexLeaseProvider()", helper);
        Assert.Contains("new StoreMigrationAdoptionPreparationCoordinator(", helper);
        Assert.Contains("new MigrationPreparation(_binding!)", helper);
        Assert.Contains("new StoreMigrationCompletionCoordinator(", helper);
        var workflow = Read("src", "OpenClaw.Tray.WinUI", "Services", "StoreMigrationWorkflow.cs");
        Assert.Contains("StoreMigrationCompletionState.InnoRunning => StoreMigrationStage.CloseSource", workflow);
        Assert.Contains("new StoreMigrationFinalizationCoordinator(", helper);
        Assert.Contains("new MigrationFinalizationRecordCleaner(", helper);
        Assert.Contains("new InnoSourceRemovalVerifier(_binding!, AppIdentity.MutexBaseName)", helper);
        Assert.Contains("new MigrationInventoryCapture(_binding!)", helper);
        Assert.Contains("AutoStartManager.SetAutoStartAsync(enabled)", helper);
        // Finalization can run inside OnLaunched, before XAML content exists. StartupTask.GetAsync
        // on the UI thread there fail-fasts through Microsoft.UI.Xaml (0xc000027b), bypassing every
        // managed catch and stranding the receipt so every later launch dies the same way. The call
        // must stay marshalled off the UI thread.
        Assert.Contains(
            "await Task.Run(() => AutoStartManager.SetAutoStartAsync(enabled)).ConfigureAwait(false)",
            helper);
        Assert.DoesNotContain(".GetAwaiter().GetResult()", helper);
        // A Windows startup refusal is a durable answer, not a transient failure. The applier must
        // translate it so finalization clears the receipt instead of blocking every future launch.
        Assert.Contains("catch (AutoStartRefusedException exception) when (exception.IsDurable)", helper);
        Assert.Contains(
            "throw new StoreMigrationAutoStartRefusedException(exception.Message, exception)",
            helper);
        // The refusal has to reach the user: finalization succeeds, so the window would otherwise
        // close silently and leave the startup task quietly disabled.
        Assert.Contains("StoreMigrationFinalizationState.StartupPreferenceRefused", workflow);
        Assert.Contains("StoreMigrationStage.StartupRefused", workflow);
        // Migration leaves gateway state in place and inventory capture already rejects damaged
        // identities, so completion must not resolve credentials. Reintroducing a resolver here
        // would re-block installs that simply never finished pairing.
        Assert.DoesNotContain("CredentialResolver", helper);
        Assert.DoesNotContain("TaskDialogIndirect", helper);
        Assert.Contains("RequestMigrationShutdownAsync", helper);
        Assert.Contains("coordinator.Retry()", helper);
        Assert.DoesNotContain("Process.Kill", helper);

        var finalizer = Read("src", "OpenClaw.Connection", "Migration",
            "StoreMigrationFinalizationCoordinator.cs");
        Assert.Contains("IStoreMigrationAutoStartApplier", finalizer);
        Assert.Contains("IInnoSourceRemovalVerifier", finalizer);
        Assert.Contains("MigrationInventory.Capture", finalizer);
        Assert.Contains("new Mutex(false, _mutexName, out var createdNew)", finalizer);
        Assert.DoesNotContain("IMigrationSourceLeaseProvider", finalizer);
        Assert.DoesNotContain("InnoMutex", finalizer);
        Assert.DoesNotContain("WaitOne", finalizer);
        Assert.DoesNotContain("ReleaseMutex", finalizer);
        Assert.DoesNotContain("SettingsManager", finalizer);
        Assert.DoesNotContain("CliUninstall", finalizer);
    }

    /// <summary>
    /// The migration lock coordinates with a Store migration that most users will never run.
    /// It must never become a reason an ordinary user cannot start or uninstall the app: only
    /// a live contended lock may block, and an unreadable one must degrade instead.
    /// </summary>
    [Fact]
    public void InaccessibleMigrationLock_BlocksNeitherStartupNorUninstall()
    {
        var guard = Read("src", "OpenClaw.Tray.WinUI", "Helpers", "InnoMigrationStartupGuard.cs");
        var acquire = guard.IndexOf("MigrationOperationLock.AcquireRuntime(binding)", StringComparison.Ordinal);
        var busy = guard.IndexOf("catch (IOException ex) when (MigrationOperationLock.IsBusy(ex))",
            StringComparison.Ordinal);
        Assert.True(busy > acquire, "Only a contended lock may block Inno startup.");
        var receipt = guard.IndexOf("MigrationRecordCodec.ReadCompletion", StringComparison.Ordinal);
        var degrade = guard.IndexOf("continuing without it", StringComparison.Ordinal);
        Assert.InRange(degrade, busy, receipt);
        // The degraded path must fall through to the receipt check rather than showing guidance,
        // because ShowGuidance returns true and would stop the launch it is meant to preserve.
        Assert.DoesNotContain("ShowGuidance", guard[degrade..receipt]);

        var installer = Read("installer.iss");
        var uninstall = installer[installer.IndexOf("function InitializeUninstall", StringComparison.Ordinal)..];
        uninstall = uninstall[..uninstall.IndexOf("procedure DeinitializeUninstall", StringComparison.Ordinal)];
        Assert.Matches(@"if \(LastError = 32\) or \(LastError = 33\) then\s+begin\s+Result := False;", uninstall);
        Assert.Single(Regex.Matches(uninstall, @"Result := False;"));
        Assert.Contains("MigrationOperationUnavailable := True;", uninstall);

        // An unavailable lock must still suppress destructive cleanup, since the cleanup child
        // cannot join a lock the uninstaller never obtained.
        var choice = installer[installer.IndexOf("procedure EnsureLocalGatewayCleanupChoice", StringComparison.Ordinal)..];
        var suppression = choice.IndexOf("if MigrationOperationUnavailable then", StringComparison.Ordinal);
        Assert.InRange(suppression, 0, choice.IndexOf("MigrationResult := CheckCompletedStoreMigration",
            StringComparison.Ordinal));
        Assert.Contains("WarnMigrationCheckUnavailable;", choice[suppression..]);
    }

    /// <summary>
    /// Preservation is a dead end unless the notice carries the removal path itself. No document
    /// in this repository is linked from the uninstaller, and the user may have no app left.
    /// </summary>
    [Fact]
    public void PreservationNotice_CarriesItsOwnRemovalInstructions()
    {
        var installer = Read("installer.iss");
        var warn = installer[installer.IndexOf("procedure WarnMigrationCheckUnavailable", StringComparison.Ordinal)..];
        warn = warn[..warn.IndexOf("procedure EnsureLocalGatewayCleanupChoice", StringComparison.Ordinal)];

        Assert.Contains("wsl --unregister {#MyDistroName}", warn);
        Assert.Contains("Settings > Local Gateway > ", warn);
        Assert.DoesNotContain("uninstall documentation", warn);
        // The silent path skips the dialog, so the log line is the only audit trail an
        // enterprise administrator gets. It must name what was left behind.
        var log = warn[..warn.IndexOf("if not UninstallSilent()", StringComparison.Ordinal)];
        Assert.Contains("{#MyDistroName}", log);
        Assert.Contains(@"{localappdata}\{#MyInstallDir}\wsl\{#MyDistroName}", log);

        var doc = Read("docs", "uninstall-portable.md");
        Assert.Contains("Installer Uninstall Preserved the Local Gateway", doc);
        Assert.Contains("wsl --unregister OpenClawGateway", doc);
    }

    [Fact]
    public void InnoPreview_GatesHandoffAndUsesCanonicalShutdown()
    {
        var helper = Read("src", "OpenClaw.Tray.WinUI", "Helpers", "InnoMigrationHandoff.cs");
        Assert.Contains("#if INNO_MIGRATION_PREVIEW || PRODUCTION_MIGRATION", helper);
        Assert.Contains("!AppIdentity.IsDev && !PackageHelper.IsPackaged", helper);
        Assert.Contains("!GatewayFixtureIsolation.IsEnabled", helper);
        Assert.Contains(".HasValidConsent(installation.Version.ToString())", helper);
        Assert.Contains("Environment.ProcessPath", helper);
        var about = Read("src", "OpenClaw.Tray.WinUI", "Pages", "AboutPage.xaml.cs");
        var aboutXaml = Read("src", "OpenClaw.Tray.WinUI", "Pages", "AboutPage.xaml");
        Assert.Contains("x:Name=\"StoreMigrationCard\"", aboutXaml);
        Assert.Contains("Migration2_InnoRecommendation", aboutXaml);
        Assert.Contains("Migration2_InnoCardTitle", aboutXaml);
        Assert.Contains("Migration2_InnoCardDescription", aboutXaml);
        var card = aboutXaml[
            aboutXaml.IndexOf("x:Name=\"StoreMigrationCard\"", StringComparison.Ordinal)..
            aboutXaml.IndexOf("<InfoBar x:Name=\"StoreMigrationStatus\"", StringComparison.Ordinal)];
        var titleHeaderStart = card.IndexOf("<toolkit:SettingsCard.Header>", StringComparison.Ordinal);
        var titleHeaderEnd = card.IndexOf("</toolkit:SettingsCard.Header>", StringComparison.Ordinal);
        var titleHeader = card[titleHeaderStart..titleHeaderEnd];
        Assert.Contains("x:Name=\"StoreMigrationAction\"", card);
        Assert.Contains("Style=\"{StaticResource AccentButtonStyle}\"", card);
        Assert.Contains("<Button.ContentTemplate>", card);
        Assert.Contains("<Grid ColumnSpacing=\"8\">", titleHeader);
        Assert.Contains("<ColumnDefinition Width=\"Auto\"/>", titleHeader);
        Assert.Contains("<ColumnDefinition Width=\"*\"/>", titleHeader);
        Assert.Contains("Grid.Column=\"1\" x:Uid=\"Migration2_InnoCardTitle\"", titleHeader);
        // The card carries no decorative icon tile so its text column aligns with
        // every other settings row, and the action shares that single row.
        Assert.DoesNotContain("<FontIcon", card);
        // HubWindow enforces MinWidth=1000, so any AdaptiveTrigger below that is
        // permanently satisfied and its fallback state can never render. Keeping
        // one here would assert behavior no proof run can ever observe.
        Assert.DoesNotContain("<AdaptiveTrigger", aboutXaml);
        Assert.DoesNotContain("<VisualStateManager.VisualStateGroups>", aboutXaml);
        Assert.Contains("HorizontalAlignment=\"Right\"", card);
        Assert.True(card.IndexOf("Migration2_InnoRecommendation", StringComparison.Ordinal) <
            card.IndexOf("Migration2_InnoCardTitle", StringComparison.Ordinal));
        Assert.Contains("StoreMigrationCard.Visibility = InnoMigrationHandoff.IsAvailable", about);
        Assert.Contains("LocalizationHelper.GetString(\"Migration2_InnoConsentTitle\")", about);
        Assert.Contains("DefaultButton = ContentDialogButton.Close", about);
        Assert.True(about.IndexOf("await confirmation.ShowAsync()", StringComparison.Ordinal) <
            about.IndexOf("await InnoMigrationHandoff.GrantAndLaunchAsync()", StringComparison.Ordinal));
        Assert.True(helper.IndexOf(".Grant(", StringComparison.Ordinal) <
            helper.IndexOf("Launcher.LaunchUriAsync", StringComparison.Ordinal));
        var app = Read("src", "OpenClaw.Tray.WinUI", "App.xaml.cs");
        Assert.Contains("InnoMigrationHandoff.CreateShutdownHandler(_dispatcherQueue!, ExitApplication)", app);
        Assert.DoesNotContain("Process.Kill", helper);

        var project = System.Xml.Linq.XDocument.Parse(Read("src", "OpenClaw.Tray.WinUI", "Migration.Build.props"));
        var target = project.Descendants("Target").Single(element =>
            (string?)element.Attribute("Name") == "ValidateInnoMigrationPreview");
        Assert.Contains("'$(Configuration)' != 'Debug'", target.ToString());
        Assert.Contains("'$(PackageMsix)' == 'true'", target.ToString());
        Assert.DoesNotContain(project.Descendants("InnoMigrationPreview"), element => element.Value == "true");
        Assert.Empty(project.Descendants("MigrationPreviewStoreProductId"));
    }

    [Fact]
    public void InnoHandoff_OffersSetupRecoveryOnlyForTheRecognizedPayloadFailure()
    {
        var helper = Read("src", "OpenClaw.Tray.WinUI", "Helpers", "InnoMigrationHandoff.cs");
        Assert.Contains("requiresInstallerRepair ? \"Migration2_InnoRepairRequired\" : \"Migration2_InnoFailed\"", helper);
        Assert.Contains("isOwnProcess && detected.Status == InnoInstallationStatus.Unsupported", helper);
        Assert.Contains("detected.RequiresInstallerRepair", helper);
        var about = Read("src", "OpenClaw.Tray.WinUI", "Pages", "AboutPage.xaml.cs");
        Assert.DoesNotContain("InnoMigrationHandoff.Check", about);
        Assert.Contains("canDownloadSetup: messageKey == \"Migration2_InnoRepairRequired\"", about);
        var download = about[about.IndexOf("private async Task DownloadMigrationSetupAsync()", StringComparison.Ordinal)..];
        download = download[..download.IndexOf("private void ShowStoreMigrationStatus", StringComparison.Ordinal)];
        Assert.Contains("Launcher.LaunchUriAsync(InnoMigrationHandoff.InstallerUri)", download);
        Assert.Contains("StoreMigrationLinkFailure.Present(message, address)", about);
        Assert.Contains("StoreMigrationSetupAddress.Text = presented.SelectableAddress", about);
        Assert.Contains("StoreMigrationSetupAddress.Visibility = Visibility.Collapsed", about);
        Assert.DoesNotContain("string.Format(CultureInfo.CurrentCulture, message, address)", about);
        Assert.DoesNotContain("Process.Start", download);
        Assert.DoesNotContain("GrantAndLaunchAsync", download);
        var xaml = Read("src", "OpenClaw.Tray.WinUI", "Pages", "AboutPage.xaml");
        Assert.Contains("x:Uid=\"Migration2_InnoDownloadSetup\"", xaml);
        Assert.Contains("Click=\"OnDownloadMigrationSetup\"", xaml);
        var statusBar = xaml[
            xaml.IndexOf("x:Name=\"StoreMigrationStatus\"", StringComparison.Ordinal)..
            xaml.IndexOf("<toolkit:SettingsExpander x:Uid=\"SettingsPage_AppInfoExpander\"", StringComparison.Ordinal)];
        Assert.Contains("x:Name=\"StoreMigrationSetupAddress\"", statusBar);
        Assert.Contains("IsTextSelectionEnabled=\"True\"", statusBar);
    }

    [Fact]
    public void RemovalLabels_UseValidatedRegistrationAndPackageMetadata()
    {
        var detector = Read("src", "OpenClaw.Connection", "Migration", "InnoInstallationDetector.cs");
        Assert.Contains("architecture, version, registration.DisplayName)", detector);
        var operations = Read("src", "OpenClaw.Tray.WinUI", "Helpers", "StoreMigrationOperations.cs");
        Assert.Contains("StoreDisplayName = package.DisplayName", operations);
        Assert.True(operations.IndexOf("identity.Name != MigrationRecordCodec.PackageName", StringComparison.Ordinal)
            < operations.IndexOf("StoreDisplayName = package.DisplayName", StringComparison.Ordinal));
        var window = Read("src", "OpenClaw.Tray.WinUI", "Windows", "StoreMigrationWindow.xaml.cs");
        Assert.Contains("Migration2_AwaitingRemovalWithApps", window);
        Assert.Contains("string.IsNullOrWhiteSpace(_workflow.RemovalSourceDisplayName)", window);
        Assert.Contains("string.IsNullOrWhiteSpace(_workflow.RemovalStoreDisplayName)", window);
        Assert.Contains("string.IsNullOrWhiteSpace(_workflow.RemovalStoreVersion)", window);
        Assert.DoesNotContain("Process.Start", window);
    }

    [Fact]
    public void MigrationWindow_HasAccessibleNamedActionsAndNoInventedProgress()
    {
        var xaml = Read("src", "OpenClaw.Tray.WinUI", "Windows", "StoreMigrationWindow.xaml");
        Assert.Contains("AutomationProperties.AutomationId=\"MigrationPrimary\"", xaml);
        Assert.Contains("AutomationProperties.AutomationId=\"MigrationDismiss\"", xaml);
        Assert.Contains("AutomationProperties.AutomationId=\"MigrationInstalledApps\"", xaml);
        Assert.Contains("AutomationProperties.AutomationId=\"MigrationDiscardRecords\"", xaml);
        Assert.Contains("AutomationProperties.LiveSetting=\"Polite\"", xaml);
        Assert.Contains("TextWrapping=\"Wrap\"", xaml);
        Assert.DoesNotContain("ProgressBar", xaml);
        var code = Read("src", "OpenClaw.Tray.WinUI", "Windows", "StoreMigrationWindow.xaml.cs");
        Assert.Contains("ms-settings:appsfeatures", code);
        Assert.Contains("StoreMigrationStage.AwaitingRemoval", code);
        Assert.Contains("StoreMigrationStage.Consent or StoreMigrationStage.Recovery", code);
        Assert.Contains("or StoreMigrationStage.StartupRefused ? Dismiss : Primary", code);
        // Recovery must keep a way forward: retry, the Installed apps shortcut, and the discard
        // offer. Collapsing Primary there stranded the user with no in-app escape.
        Assert.Contains("_workflow.CanDiscardRecords", code);
        var workflow = Read("src", "OpenClaw.Tray.WinUI", "Services", "StoreMigrationWorkflow.cs");
        Assert.DoesNotContain("StoreMigrationStage.Ready or StoreMigrationStage.Recovery", workflow);
        Assert.Contains("args.Cancel = true", code);
    }

    [Fact]
    public void MigrationWindow_ReusesNativeOnboardingArtworkAndWrappingCompactActions()
    {
        var xaml = Read("src", "OpenClaw.Tray.WinUI", "Windows", "StoreMigrationWindow.xaml");
        var document = System.Xml.Linq.XDocument.Parse(xaml);
        System.Xml.Linq.XNamespace names = "http://schemas.microsoft.com/winfx/2006/xaml";
        var hero = document.Descendants().Single(element => (string?)element.Attribute(names + "Name") == "MascotHero");
        Assert.Equal("OnboardingMascot", hero.Name.LocalName);
        Assert.Equal("using:OpenClaw.SetupEngine.UI.Controls", hero.Name.NamespaceName);
        Assert.Equal("Center", (string?)hero.Attribute("HorizontalAlignment"));
        Assert.DoesNotContain("OpenClawMascot.png", xaml);
        var actions = document.Descendants().Single(element => (string?)element.Attribute(names + "Name") == "Actions");
        Assert.Equal("560", (string?)actions.Attribute("MaxWidth"));
        foreach (var button in actions.Elements().Where(element => element.Name.LocalName == "Button"))
        {
            Assert.Equal("{StaticResource WrappedAction}", (string?)button.Attribute("ContentTemplate"));
            Assert.NotEqual("Stretch", (string?)button.Attribute("HorizontalAlignment"));
            Assert.Null(button.Attribute("Width"));
        }
    }

    [Fact]
    public void StorePreviewBuildGate_RequiresExplicitNonShippingConfiguration()
    {
        var project = System.Xml.Linq.XDocument.Parse(Read("src", "OpenClaw.Tray.WinUI", "Migration.Build.props"));
        var define = project.Descendants("DefineConstants")
            .Single(element => element.Value.Contains("STORE_MIGRATION_PREVIEW", StringComparison.Ordinal));
        Assert.Equal("'$(StoreMigrationPreview)' == 'true'", define.Parent!.Attribute("Condition")!.Value);
        var guard = project.Descendants("Target").Single(element => (string?)element.Attribute("Name") == "ValidateStoreMigrationPreview");
        Assert.Equal("'$(StoreMigrationPreview)' == 'true'", (string?)guard.Attribute("Condition"));
        var configurationError = guard.Elements("Error").First();
        Assert.Equal("'$(Configuration)' != 'Debug' or '$(PackageMsix)' != 'true' or '$(DevBuild)' == 'true'",
            (string?)configurationError.Attribute("Condition"));
        Assert.Contains("StoreMigrationPreviewMinimumSourceVersion", guard.ToString());
        Assert.DoesNotContain(project.Descendants("StoreMigrationPreview"), element => element.Value == "true");
        Assert.Empty(project.Descendants("StoreMigrationPreviewMinimumSourceVersion"));
    }

    /// <summary>
    /// A durable startup refusal is invisible otherwise: finalization clears the receipt and the
    /// app launches normally, so the only signal the user ever gets that OpenClaw will never start
    /// at sign-in again would be a log line. The notice must be shown, and it must not block launch.
    /// This branch now lives in the migration window rather than the pre-launch message box, so the
    /// stage must be reached before the allows-normal-startup fold and must stay outside BlocksStartup.
    /// </summary>
    [Fact]
    public void StartupRefusal_NotifiesTheUserWithoutBlockingLaunch()
    {
        var workflow = Read("src", "OpenClaw.Tray.WinUI", "Services", "StoreMigrationWorkflow.cs");
        var refusal = workflow.IndexOf(
            "result.State == StoreMigrationFinalizationState.StartupPreferenceRefused", StringComparison.Ordinal);
        Assert.True(refusal > 0, "Finalization must special-case a durable startup refusal.");
        Assert.True(refusal < workflow.IndexOf("result.AllowsNormalStartup ?", StringComparison.Ordinal),
            "The refusal must be handled before it is folded into Ready.");
        Assert.Contains("StoreMigrationStage.Ready or StoreMigrationStage.StartupRefused", workflow);

        var window = Read("src", "OpenClaw.Tray.WinUI", "Windows", "StoreMigrationWindow.xaml.cs");
        Assert.Contains(@"LocalizationHelper.GetString(""Migration_StoreStartupRefused"")", window);
        // A refused startup preference is the one state with nothing to retry, so it is now the
        // only state that collapses the primary action.
        Assert.Contains("_workflow.Stage is StoreMigrationStage.StartupRefused", window);
        Assert.Contains("or StoreMigrationStage.StartupRefused ? Dismiss : Primary", window);
    }

    [Theory]
    [InlineData("en-us", "Settings > Apps > Startup")]
    [InlineData("fr-fr", "Paramètres > Applications > Démarrage")]
    [InlineData("nl-nl", "Instellingen > Apps > Opstarten")]
    [InlineData("pt-br", "Configurações > Aplicativos > Inicializar")]
    [InlineData("zh-cn", "设置 > 应用 > 启动")]
    [InlineData("zh-tw", "設定 > 應用程式 > 啟動")]
    public void StartupRefusalNotice_PointsAtTheWindowsStartupSettingInEveryLocale(
        string locale, string startupSetting)
    {
        var resources = System.Xml.Linq.XDocument.Parse(
            Read("src", "OpenClaw.Tray.WinUI", "Strings", locale, "Resources.resw"));
        var notice = resources.Root!.Elements("data")
            .Single(element => (string?)element.Attribute("name") == "Migration_StoreStartupRefused")
            .Element("value")!.Value;

        Assert.Contains(startupSetting, notice);
        Assert.Contains("OpenClaw Companion", notice);
        Assert.DoesNotContain("—", notice);
    }

    [Theory]
    [InlineData("en-us", "blocked from starting normally", "uninstall the previous app", "This preview will not change your setup yet.", "This preview has not changed your setup.")]
    [InlineData("fr-fr", "ne pourra plus démarrer normalement", "désinstaller l'application précédente", "Cet aperçu ne modifiera pas encore votre configuration.", "Cet aperçu n'a pas modifié votre configuration.")]
    [InlineData("nl-nl", "niet meer normaal kunnen starten", "de vorige app verwijderen", "Dit voorbeeld wijzigt uw configuratie nog niet.", "Dit voorbeeld heeft uw configuratie niet gewijzigd.")]
    [InlineData("pt-br", "não poderá mais iniciar normalmente", "desinstalar o aplicativo anterior", "Esta prévia ainda não alterará sua configuração.", "Esta prévia não alterou sua configuração.")]
    [InlineData("zh-cn", "旧版应用将无法正常启动", "卸载旧版应用", "此预览尚不会更改您的配置。", "此预览未更改您的配置。")]
    [InlineData("zh-tw", "舊版應用程式將無法正常啟動", "解除安裝舊版應用程式", "此預覽尚不會變更您的設定。", "此預覽未變更您的設定。")]
    public void Consent_DisclosesStartupBlockAndRequiredRemovalInEveryLocale(
        string locale, string startupBlock, string removal, string oldConsent, string oldRetry)
    {
        var resources = System.Xml.Linq.XDocument.Parse(
            Read("src", "OpenClaw.Tray.WinUI", "Strings", locale, "Resources.resw"));
        string Value(string key) => resources.Root!.Elements("data")
            .Single(element => (string?)element.Attribute("name") == key).Element("value")!.Value;

        var yes = Value("Migration_StoreYes");
        var no = Value("Migration_StoreNo");
        Assert.DoesNotContain(":", yes + no);
        Assert.DoesNotContain("：", yes + no);
        var consent = string.Format(Value("Migration_StoreConsent"), yes, no);
        var retry = string.Format(Value("Migration_StoreCloseInno"), yes, no);
        Assert.Contains(startupBlock, consent);
        Assert.Contains(removal, consent);
        Assert.Contains(yes, consent);
        Assert.Contains(no, consent);
        Assert.Contains(yes, retry);
        Assert.Contains(no, retry);
        Assert.Contains("{0}", Value("Migration_StoreConsent"));
        Assert.Contains("{1}", Value("Migration_StoreConsent"));
        Assert.Contains("{0}", Value("Migration_StoreCloseInno"));
        Assert.Contains("{1}", Value("Migration_StoreCloseInno"));
        Assert.DoesNotContain(oldConsent, consent);
        Assert.DoesNotContain(oldRetry, Value("Migration_StoreCloseInno"));
        if (locale == "en-us")
        {
            Assert.Contains("protected migration records", consent);
            Assert.Contains("If validation succeeds", consent);
            Assert.Contains("reopen the Store app to finish migration", consent);
            Assert.Contains("Your setup and gateway will be preserved", consent);
            Assert.Contains("nothing is uninstalled automatically", consent);
            Assert.Contains("without starting migration", consent);
            Assert.Contains("Uninstall only after", Value("Migration_StoreCloseInno"));
        }
    }

    [Fact]
    public void StoreMigrationChoices_UseDirectButtonLabelsWithoutNativeActionLegends()
    {
        var helper = Read("src", "OpenClaw.Tray.WinUI", "Helpers", "StoreMigrationStartupGuard.cs");
        Assert.DoesNotContain("ShowChoice(", helper);
        Assert.DoesNotContain("MessageBoxW", helper);
        var window = Read("src", "OpenClaw.Tray.WinUI", "Windows", "StoreMigrationWindow.xaml.cs");
        Assert.Contains("Primary.Content = LocalizationHelper.GetString(", window);
        Assert.Contains("Dismiss.Content = LocalizationHelper.GetString(", window);
        Assert.Contains("\"Migration_StoreMigrate\" : \"Migration_StoreRetry\"", window);
        Assert.Contains("\"Migration_StoreNotNow\" : \"Migration2_Close\"", window);
        Assert.DoesNotContain("Migration_StoreYes", window);
        Assert.DoesNotContain("Migration_StoreNo\"", window);
    }

    [Fact]
    public void CompletedMigrationGuard_PrecedesSettingsAndActivation()
    {
        var app = Read("src", "OpenClaw.Tray.WinUI", "App.xaml.cs");
        var launch = app[app.IndexOf("private async Task OnLaunchedAsync", StringComparison.Ordinal)..];
        var guard = launch.IndexOf("InnoMigrationStartupGuard.ShouldStopLaunch(out _innoMigrationLease)", StringComparison.Ordinal);
        Assert.True(guard > launch.IndexOf("await CliUninstallHandler.RunAsync", StringComparison.Ordinal));
        Assert.True(guard > launch.IndexOf("_mutex = new Mutex(true, mutexName", StringComparison.Ordinal));
        Assert.Contains("if (ownsMutex && InnoMigrationStartupGuard.ShouldStopLaunch(out _innoMigrationLease))", launch);
        Assert.True(guard < launch.IndexOf("new ActivationRouter(", StringComparison.Ordinal));
        Assert.True(guard < launch.IndexOf("new SettingsManager()", StringComparison.Ordinal));
        Assert.DoesNotContain("MigrationRecordCodec", app);
        var helper = Read("src", "OpenClaw.Tray.WinUI", "Helpers", "InnoMigrationStartupGuard.cs");
        Assert.Contains("#if !INNO_MIGRATION_PREVIEW && !PRODUCTION_MIGRATION", helper);
        Assert.Contains("AppIdentity.IsDev || PackageHelper.IsPackaged", helper);
        Assert.Contains("MigrationRecordCodec.ReadCompletion", helper);
        Assert.Contains("Migration_InnoCompleted", helper);
        Assert.Contains("GatewayFixtureIsolation.IsEnabled", helper);
        var acquire = helper.IndexOf("runtimeLease = MigrationOperationLock.AcquireRuntime(binding)", StringComparison.Ordinal);
        Assert.True(acquire > 0 && acquire < helper.IndexOf("MigrationRecordCodec.ReadCompletion", StringComparison.Ordinal));
        var lockFailure = helper[acquire..helper.IndexOf("var path =", StringComparison.Ordinal)];
        Assert.Contains("InvalidDataException", lockFailure);
        Assert.Contains("return ShowGuidance(\"Migration_InnoCheckFailed\")", lockFailure);
        var receiptRejected = helper[helper.IndexOf("Migration completion receipt rejected", StringComparison.Ordinal)..];
        Assert.Contains("return false;", receiptRejected);
        Assert.DoesNotContain("_innoMigrationLease", Read("src", "OpenClaw.Tray.WinUI", "App.AppShutdownCoordinator.cs"));
        Assert.DoesNotContain("_innoMigrationLease?.Dispose", app);
    }

    [Fact]
    public void Installer_ChecksCompletionBeforeChoiceAndNeverDeletesPreservedState()
    {
        var installer = Read("installer.iss");
        Assert.Contains("Source: \"scripts\\Uninstall-LocalGateway.ps1\"", installer);
        Assert.Contains("Source: \"scripts\\Test-InnoMigration.ps1\"", installer);
        Assert.Contains("Source: \"src\\OpenClaw.Connection\\Migration\\MigrationRecordCodec.cs\"", installer);
        AssertPreservationGuards(installer);
    }

    [Theory]
    [InlineData("if MigrationResult <> 0 then", "if MigrationResult = 10 then")]
    [InlineData("LocalGatewayCleanupRequested := False;",
        "LocalGatewayCleanupRequested := False;\n    LocalGatewayCleanupSucceeded := True;")]
    [InlineData("    Exit;\n  end;\n\n  if UninstallSilent()", "  end;\n\n  if UninstallSilent()")]
    [InlineData("  if not LocalGatewayCleanupRequested then\n    Exit;", "")]
    [InlineData("if Started and (ResultCode = 10) then", "if Started and (ResultCode = 11) then")]
    [InlineData("    end;\n\n    if Started and (ResultCode = 0) then",
        "      LocalGatewayCleanupSucceeded := True;\n    end;\n\n    if Started and (ResultCode = 0) then")]
    [InlineData("if Started and (ResultCode = 0) then", "if ResultCode = 0 then")]
    [InlineData("  if not LocalGatewayCleanupSucceeded then\n    Exit;", "")]
    public void Installer_PreservationContractsRejectUnsafeMutations(string original, string replacement)
    {
        var installer = Read("installer.iss").ReplaceLineEndings("\n");
        Assert.Contains(original, installer);
        var mutated = installer.Replace(original, replacement, StringComparison.Ordinal);
        Assert.ThrowsAny<XunitException>(() => AssertPreservationGuards(mutated));
    }

    private static void AssertPreservationGuards(string installer)
    {
        // These source contracts intentionally pin the small Pascal safety branches.
        // Runtime installer proof is still required; matching keywords alone is not enough.
        Assert.Matches(
            @"MigrationResult := CheckCompletedStoreMigration;\s+" +
            @"if MigrationResult <> 0 then\s+begin\s+" +
            @"LocalGatewayCleanupRequested := False;\s+" +
            @"if MigrationResult = 10 then\s+Log\('[^']*'\)\s+" +
            @"else if MigrationResult = 11 then\s+(?://[^\n]*\n\s*)*ReportStoreAppOwnsGateway\s+" +
            @"else\s+WarnMigrationCheckUnavailable;\s+Exit;\s+end;\s+if UninstallSilent\(\)",
            installer);
        // An unverifiable migration state must be reported, not silently swallowed, and a
        // registered Store app must divert before the wsl --unregister advice is shown.
        // Anything that is not a positively observed absence diverts to the uncertainty
        // message, so the destructive advice can never be the fall-through default.
        Assert.Matches(
            @"procedure WarnMigrationCheckUnavailable;\s+var\s+Presence: String;\s+begin\s+" +
            @"(?://[^\n]*\n\s*)*" +
            @"Presence := StorePackagePresence;\s+" +
            @"if Presence = 'Present' then\s+begin\s+ReportStoreAppOwnsGateway;\s+Exit;\s+end;\s+" +
            @"if Presence <> 'Absent' then\s+begin\s+(?://[^\n]*\n\s*)*" +
            @"ReportStoreAppStateUnknown;\s+Exit;\s+end;\s+" +
            @"Log\([\s\S]*?\);\s+" +
            @"if not UninstallSilent\(\) then\s+MsgBox\(",
            installer);
        // A known-installed Store app gets its own report, so the generic path's
        // wsl --unregister advice can never reach the state it would destroy.
        Assert.Matches(
            @"procedure ReportStoreAppOwnsGateway;\s+begin\s+" +
            @"Log\([\s\S]*?\);\s+" +
            @"if not UninstallSilent\(\) then\s+MsgBox\(",
            installer);
        Assert.Matches(
            @"begin\s+if not LocalGatewayCleanupRequested then\s+Exit;\s+" +
            @"LocalGatewayCleanupSucceeded := False;\s+repeat",
            installer);
        Assert.Matches(
            @"if Started and \(ResultCode = 10\) then\s+begin\s+" +
            @"Log\('[^']*'\);\s+Exit;\s+end;\s+" +
            @"if Started and \(ResultCode = 11\) then\s+begin\s+" +
            @"(?://[^\n]*\n\s*)*ReportStoreAppOwnsGateway;\s+Exit;\s+end;\s+" +
            @"if Started and \(ResultCode = 0\) then\s+begin\s+" +
            @"LocalGatewayCleanupSucceeded := True;\s+Log\('[^']*'\);\s+Exit;\s+end;",
            installer);
        Assert.Single(Regex.Matches(installer, @"LocalGatewayCleanupSucceeded\s*:=\s*True;"));
        var deleteStart = installer.IndexOf("procedure DeleteGeneratedAppState;", StringComparison.Ordinal);
        var deleteEnd = installer.IndexOf("procedure RemoveAppAutoStart;", deleteStart, StringComparison.Ordinal);
        Assert.True(deleteStart >= 0 && deleteEnd > deleteStart);
        var deleteGeneratedState = installer[deleteStart..deleteEnd];
        Assert.Contains("if not LocalGatewayCleanupSucceeded then", deleteGeneratedState);
        Assert.DoesNotContain("DelTree(ExpandConstant('{app}'), True, True, True)", deleteGeneratedState);
        Assert.True(deleteGeneratedState.IndexOf("AddBackslash(ExpandConstant('{app}'))", StringComparison.Ordinal) <
                    deleteGeneratedState.IndexOf("if CompareText(AppDir, GeneratedRoot) <> 0 then", StringComparison.Ordinal));
        Assert.True(deleteGeneratedState.IndexOf("if CompareText(AppDir, GeneratedRoot) <> 0 then", StringComparison.Ordinal) <
                    deleteGeneratedState.IndexOf("DeleteGeneratedChild('Logs', True);", StringComparison.Ordinal));
    }

    [Fact]
    public void CleanupScript_RechecksReceiptBeforeAnyDestructiveWork()
    {
        var script = Read("scripts", "Uninstall-LocalGateway.ps1");
        var main = script[script.LastIndexOf("\ntry {", StringComparison.Ordinal)..];
        Assert.True(main.IndexOf("Test-InnoMigration.ps1", StringComparison.Ordinal) <
                    main.IndexOf("$script:WslPath = Get-WslExePath", StringComparison.Ordinal));
        Assert.Contains("if ($migrationResult -eq 10)", main);
        Assert.Contains("exit 10", main);
        Assert.Contains("if ($migrationResult -ne 0)", main);
        Assert.True(main.IndexOf("$migrationOperationLock = [IO.FileStream]::new(", StringComparison.Ordinal) <
                    main.IndexOf("$checker =", StringComparison.Ordinal));
        Assert.Contains("[IO.FileMode]::OpenOrCreate, [IO.FileAccess]::Read, [IO.FileShare]::Read", main);
        Assert.Matches(@"finally\s*\{\s*if \(\$null -ne \$migrationOperationLock\) \{\s*" +
                       @"\$migrationOperationLock.Dispose\(\)", main);
        var logger = script[script.IndexOf("function Write-GatewayLog", StringComparison.Ordinal)..
            script.IndexOf("function Add-CleanupWarning", StringComparison.Ordinal)];
        Assert.DoesNotContain("Test-InnoMigration", logger);
    }

    [Fact]
    public void CleanupScript_RefusesToDeleteThroughAReparsePoint()
    {
        var script = Read("scripts", "Uninstall-LocalGateway.ps1");
        var cleanup = script[script.IndexOf("$identityDir = Join-Path $gatewaysDir $id", StringComparison.Ordinal)..];
        var guard = cleanup.IndexOf("[System.IO.FileAttributes]::ReparsePoint", StringComparison.Ordinal);
        var delete = cleanup.IndexOf("Remove-Item -LiteralPath $identityDir -Recurse", StringComparison.Ordinal);

        // Remove-Item -Recurse follows junctions on Windows PowerShell 5.1, so the guard has
        // to run first or the recursive delete destroys whatever the junction targets.
        Assert.True(guard > 0, "Identity cleanup must reject reparse points.");
        Assert.True(guard < delete, "The reparse-point guard must precede the recursive delete.");
        Assert.Contains(@"\A[A-Za-z0-9._-]+\z", cleanup);

        // Checking only the leaf is not enough: a junction at 'gateways' redirects the whole
        // subtree while the identity directory itself still looks ordinary.
        var walk = cleanup.IndexOf("$probe = $identityDir", StringComparison.Ordinal);
        Assert.True(walk > 0 && walk < delete, "The guard must walk ancestors, not just the leaf.");
        Assert.Contains("Split-Path -Path $probe -Parent", cleanup);
    }

    [Fact]
    public void Installer_StopsTheReparseWalkAtAUncShareRoot()
    {
        var installer = Read("installer.iss");
        var walk = installer[installer.IndexOf("function MigrationPathIsOrdinary", StringComparison.Ordinal)..
            installer.IndexOf("function InitializeUninstall:", StringComparison.Ordinal)];

        // ExtractFileDir has no fixed point on a UNC path: it yields '\\server', which is not
        // a filesystem object. Probing it fails with a code that is neither 2 nor 3, so the
        // guard would Exit False and refuse the uninstall on redirected AppData.
        Assert.Contains("MigrationPathIsUncRoot", installer);
        var stop = walk.IndexOf("if MigrationPathIsUncRoot(Path) then", StringComparison.Ordinal);
        var ascend = walk.IndexOf("Parent := ExtractFileDir(Path);", StringComparison.Ordinal);
        Assert.True(stop > 0, "The walk must recognise a UNC share root.");
        Assert.True(stop < ascend, "The walk must stop at the share root before ascending past it.");
    }

    [Fact]
    public void CleanupScript_BoundsEveryChildProcessWait()
    {
        var script = Read("scripts", "Uninstall-LocalGateway.ps1");
        // A hung wsl.exe or checker must not block uninstall forever, and a
        // timed-out operation is indeterminate rather than successful.
        Assert.DoesNotMatch(@"-Wait\b", script);
        Assert.DoesNotMatch(@"(?m)^\s*(\$\w+ = )?Start-Process\b", script);
        Assert.Contains("$process.WaitForExit($TimeoutMilliseconds)", script);
        Assert.Contains("-TimeoutMilliseconds ($WslTimeoutSeconds * 1000)", script);
        Assert.Contains("-TimeoutMilliseconds ($MigrationCheckTimeoutSeconds * 1000)", script);
        Assert.Contains("did not finish within $WslTimeoutSeconds seconds", script);
        Assert.Contains("did not finish within $MigrationCheckTimeoutSeconds seconds", script);
    }

    [Fact]
    public void CleanupScript_KeepsCheckerDiagnostics()
    {
        var script = Read("scripts", "Uninstall-LocalGateway.ps1");
        // Exit 2 is an irreversible-decision input. Losing the checker's stderr
        // reduces every support case to an opaque exit code.
        Assert.Contains("Migration preservation check output:", script);
        Assert.Contains("Migration preservation check exited $migrationResult.", script);
        // Child arguments must use the shared quoting helper, not hand-rolled quotes.
        Assert.Contains("'-AppRoot', (ConvertTo-ProcessArgument $AppRoot)", script);
        AssertBoundedProcessHelper(script);
    }

    [Fact]
    public void CleanupScript_ReportsPreDestructiveFailuresAsUncertain()
    {
        var script = Read("scripts", "Uninstall-LocalGateway.ps1").ReplaceLineEndings("\n");
        // Read-only discovery stays inside the admission phase; only the two
        // genuinely destructive steps leave it. A deleted flag flip must fail here.
        Assert.Matches(
            @"function Enter-DestructivePhase \{\s+#[^\n]*\n\s+\$script:MigrationAdmissionPhase = \$false\s+\}",
            script);
        Assert.Matches(
            @"function Remove-GatewayDirectory \{\s+if \(-not \(Test-GeneratedDataRoot\)\) \{\s+" +
            @"Write-GatewayLog ""Ownership uncertain: install directory is not the generated-data root; leaving wsl\\\$DistroName in place.""\s+" +
            @"return\s+\}\s+Enter-DestructivePhase",
            script);
        Assert.Matches(
            @"Enter-DestructivePhase\s+\$unregisterResult = Invoke-Wsl -Arguments @\('--unregister'",
            script);
        Assert.Equal(2, Regex.Matches(script, @"^\s*Enter-DestructivePhase\s*$",
            RegexOptions.Multiline).Count);
        Assert.Matches(
            @"\$failureExitCode = if \(\$script:MigrationAdmissionPhase\) \{ 2 \} else \{ 1 \}",
            script);
        Assert.Contains("exit $failureExitCode", script);
        // Locating wsl.exe and listing distros destroy nothing, so they must not
        // sit past the admission boundary in the main flow.
        var main = script[script.LastIndexOf("\ntry {", StringComparison.Ordinal)..];
        Assert.DoesNotMatch(
            @"Enter-DestructivePhase[\s\S]*?\$script:WslPath = Get-WslExePath",
            main);
    }

    [Fact]
    public void Installer_RoutesCheckerUncertaintyToPreservationNotRetry()
    {
        var installer = Read("installer.iss");
        // Exit 2 means "unknown", so offering Retry against an unchanging verdict
        // is misleading. It must reach the preservation notice instead.
        Assert.Matches(
            @"if Started and \(ResultCode = 2\) then\s+begin\s+" +
            @"WarnMigrationCheckUnavailable;\s+Exit;\s+end;",
            installer);
        // The installer's own failure codes must not collide with the script contract.
        Assert.DoesNotMatch(@"ResultCode := [0-9];", installer);
        // The preservation notice must not name files uninstall is about to delete.
        Assert.DoesNotContain("run Uninstall-LocalGateway.ps1 from", installer);
        // These helpers run during usUninstall, before Inno removes files, so they
        // need no retention flag. Retaining them stranded all three in {app} on
        // every uninstall that kept the local gateway, including the ordinary
        // non-migration "keep my gateway" choice.
        foreach (var helper in new[]
        {
            "scripts\\Uninstall-LocalGateway.ps1", "scripts\\Test-InnoMigration.ps1",
            "src\\OpenClaw.Connection\\Migration\\MigrationRecordCodec.cs"
        })
            Assert.DoesNotMatch(
                Regex.Escape($"Source: \"{helper}\"") + @"[^\n]*uninsneveruninstall",
                installer);
    }

    // The preserve path must not hand the user the command that destroys what it just
    // preserved. Exit 11 means "the Store app is registered and is probably using this
    // gateway", so routing it back to the generic could-not-confirm advice, which tells
    // the user to run wsl --unregister, would reopen the data loss by other means.
    [Fact]
    public void Installer_DoesNotAdviseUnregisteringWhenTheStoreAppOwnsTheGateway()
    {
        var installer = Read("installer.iss");
        var procedure = installer[installer.IndexOf(
            "procedure ReportStoreAppOwnsGateway;", StringComparison.Ordinal)..];
        // Terminate at the next procedure, not at WarnMigrationCheckUnavailable, so this
        // stays pinned to the ownership message alone. Slicing past a neighbouring
        // procedure would let these assertions be satisfied by the wrong one.
        procedure = procedure[..procedure.IndexOf(
            "procedure ReportStoreAppStateUnknown;", StringComparison.Ordinal)];

        Assert.Contains("Do not run", procedure);
        // The destructive instruction belongs only to the genuinely-uncertain path.
        Assert.DoesNotContain("If OpenClaw is already removed", procedure);

        var choice = installer[installer.IndexOf(
            "procedure EnsureLocalGatewayCleanupChoice;", StringComparison.Ordinal)..];
        var elevenBranch = choice.IndexOf("MigrationResult = 11", StringComparison.Ordinal);
        Assert.True(elevenBranch >= 0, "Exit 11 must have its own branch.");
        Assert.True(
            choice.IndexOf("ReportStoreAppOwnsGateway", elevenBranch, StringComparison.Ordinal) >= 0,
            "Exit 11 must route to the Store-app-owns-gateway message.");
    }

    // Every route to "could not confirm" is reachable on a machine that has already
    // migrated: an undecryptable receipt, a watchdog that cannot start, a missing
    // PowerShell. In those states the generic advice tells the user to run
    // wsl --unregister, which destroys the gateway the installed Store app is using.
    // Package presence must gate the message itself, not just the one branch where the
    // checker managed to report exit 11.
    [Fact]
    public void Installer_ChecksForTheStoreAppBeforeAdvisingUnregister()
    {
        var installer = Read("installer.iss");
        var warn = installer[installer.IndexOf(
            "procedure WarnMigrationCheckUnavailable;", StringComparison.Ordinal)..];
        warn = warn[..warn.IndexOf("procedure EnsureLocalGatewayCleanupChoice;", StringComparison.Ordinal)];

        var guard = warn.IndexOf("Presence := StorePackagePresence;", StringComparison.Ordinal);
        Assert.True(guard >= 0, "The uncertain path must consult package presence.");

        // Match the advice itself, not the explanatory comment that also names the command.
        var destructive = warn.IndexOf("wsl --unregister {#MyDistroName}'", StringComparison.Ordinal);
        Assert.True(destructive > 0, "The uncertain path still owns the unregister advice.");
        Assert.True(
            guard < destructive,
            "The package-presence guard must precede the destructive advice.");
        Assert.True(
            warn.IndexOf("ReportStoreAppOwnsGateway", guard, StringComparison.Ordinal) < destructive,
            "A registered Store app must divert to the non-destructive message.");
        // Only a positively observed absence may reach the unregister advice. Expressing the
        // safe route as "anything that is not Absent" keeps preservation the default, so an
        // unrecognized state cannot fall through to permanent data loss guidance.
        Assert.Contains("if Presence <> 'Absent' then", warn[guard..destructive]);
        Assert.True(
            warn.IndexOf("ReportStoreAppStateUnknown", guard, StringComparison.Ordinal) < destructive,
            "Uncertainty must divert before the destructive advice.");
        // Without the early exit the guard would fall through and print both messages.
        Assert.Contains("Exit;", warn[guard..destructive]);
    }

    // Absence is only meaningful if it is read from the identity the Store app actually
    // registers under, and only if the unreadable and empty shapes fail closed. The
    // Packages key is user-writable, so an empty enumeration is tampering, not absence.
    [Fact]
    public void Installer_PinsTheStorePackageIdentity()
    {
        var installer = Read("installer.iss");
        Assert.Contains(
            $"#define MyStorePackageName \"{MigrationRecordCodec.PackageName}\"",
            installer);

        var function = installer[installer.IndexOf(
            "function StorePackagePresence: String;", StringComparison.Ordinal)..];
        function = function[..function.IndexOf(
            "procedure ReportStoreAppOwnsGateway;", StringComparison.Ordinal)];

        Assert.Contains("AppModel\\Repository\\Packages", function);
        Assert.Contains("'{#MyStorePackageName}'", function);
        // Case-insensitive prefix match anchored at position 1, so a package merely
        // containing the name cannot masquerade as ours.
        Assert.Contains("Pos(Prefix, Lowercase(Names[I])) = 1", function);

        var unreadable = function.IndexOf("if not RegGetSubkeyNames", StringComparison.Ordinal);
        var empty = function.IndexOf("if GetArrayLength(Names) = 0 then", StringComparison.Ordinal);
        Assert.True(unreadable >= 0 && empty > unreadable);
        // Both uncertain shapes must yield Indeterminate. That still suppresses the
        // destructive advice, but it must not be reported to the user as a known
        // installation, because neither shape observed one.
        Assert.Contains("Result := 'Indeterminate';", function[unreadable..empty]);
        Assert.Contains("Result := 'Indeterminate';", function[empty..]);
        // Present is reachable only from an actual prefix match, never from uncertainty.
        Assert.Single(Regex.Matches(function, @"Result := 'Present';"));
        // The only Absent is the fully-enumerated, no-match outcome at the end.
        Assert.Equal(
            function.LastIndexOf("Result := 'Absent';", StringComparison.Ordinal),
            function.IndexOf("Result := 'Absent';", StringComparison.Ordinal));
    }

    // Preserving the gateway and claiming to know why are different acts. The unreadable
    // and tampered-hive shapes observe no package at all, so the notice for them must not
    // assert that the Store app is installed and using the gateway, and must still
    // withhold the wsl --unregister advice that the genuinely-absent path owns.
    [Fact]
    public void Installer_DescribesAnUnreadablePackageRegistryAsUncertainNotOwned()
    {
        var installer = Read("installer.iss");
        var unknown = installer[installer.IndexOf(
            "procedure ReportStoreAppStateUnknown;", StringComparison.Ordinal)..];
        unknown = unknown[..unknown.IndexOf(
            "procedure WarnMigrationCheckUnavailable;", StringComparison.Ordinal)];

        // No ownership claim: the phrases the Present path uses must not appear here.
        Assert.DoesNotContain("is installed on this PC and is using", unknown);
        Assert.DoesNotContain("keeps working", unknown);
        Assert.Contains("could not check whether", unknown);
        // Uncertainty still preserves, and still refuses to hand over the destructive command.
        Assert.Contains("left in place", unknown);
        Assert.DoesNotContain("wsl --unregister", unknown);
        Assert.Contains("Settings > Local Gateway > Remove Local Gateway", unknown);

        // The silent path shows no dialog, so the log line is the only audit trail. It must
        // name what was left behind, exactly as the genuinely-absent path does.
        var log = unknown[..unknown.IndexOf("if not UninstallSilent()", StringComparison.Ordinal)];
        Assert.Contains("could not be read", log);
        Assert.Contains("{#MyDistroName}", log);
        Assert.Contains(@"{localappdata}\{#MyInstallDir}\wsl\{#MyDistroName}", log);
        Assert.Contains("were left in place", log);
    }

    [Fact]
    public void Checker_ReportsUncertaintyWhenItsWatchdogCannotStart()
    {
        var script = Read("scripts", "Test-InnoMigration.ps1");
        var start = script.IndexOf("-TimeoutMilliseconds ($TimeoutSeconds * 1000)", StringComparison.Ordinal);
        var handler = script[start..script.IndexOf("if ($null -ne $watchdogResult)", start, StringComparison.Ordinal)];
        // Falling back to the inline Add-Type check would reintroduce the unbounded
        // stall the watchdog exists to prevent, and installer.iss waits for this
        // process with ewWaitUntilTerminated.
        Assert.Contains("exit 2", handler);
        Assert.DoesNotContain("$watchdogResult = $null", handler);
    }

    [Fact]
    public void Checker_TreatsUnverifiableReceiptAsPreserveNotAbsent()
    {
        var script = Read("scripts", "Test-InnoMigration.ps1");
        var handler = script[script.LastIndexOf("} catch {", StringComparison.Ordinal)..];
        // Only a genuinely absent receipt may authorize the existing uninstall
        // policy. Schema, DPAPI, or binding drift must fail closed.
        Assert.Contains("[IO.FileNotFoundException]", handler);
        Assert.Contains("[IO.DirectoryNotFoundException]", handler);
        Assert.DoesNotContain("CryptographicException", handler);
        Assert.DoesNotContain("InvalidDataException", handler);
        Assert.Single(Regex.Matches(handler, @"exit 0"));
        Assert.Contains("exit 2", handler);
        Assert.Contains("-TimeoutMilliseconds ($TimeoutSeconds * 1000)", script);
        // $PSHOME resolves to the PowerShell 7 directory under pwsh, which has no
        // powershell.exe. The watchdog must name Windows PowerShell explicitly.
        Assert.DoesNotContain("Join-Path $PSHOME", script);
        Assert.Contains("System32\\WindowsPowerShell\\v1.0\\powershell.exe", script);
        Assert.Contains("$watchdogResult.Output.Trim()", script);
        AssertBoundedProcessHelper(script);
    }

    private static void AssertBoundedProcessHelper(string script)
    {
        // Start-Process -PassThru returns a null ExitCode once output is redirected,
        // which silently turned every verdict into exit 0. Drive the process directly,
        // and start both reads before waiting so a full pipe cannot deadlock.
        Assert.Contains("$psi.UseShellExecute = $false", script);
        Assert.Contains("[System.Diagnostics.Process]::Start($psi)", script);
        Assert.Matches(
            @"\$stdout = \$process\.StandardOutput\.ReadToEndAsync\(\)\s+" +
            @"\$stderr = \$process\.StandardError\.ReadToEndAsync\(\)\s+\r?\n?\s*" +
            @"if \(-not \$process\.WaitForExit\(\$TimeoutMilliseconds\)\)",
            script);
        Assert.Contains("ExitCode = [int]$process.ExitCode", script);    }

    [Fact]
    public void Installer_HoldsMigrationLockThroughEntireUninstall()
    {
        var installer = Read("installer.iss");
        var initialize = installer[installer.IndexOf("function InitializeUninstall:", StringComparison.Ordinal)..
            installer.IndexOf("procedure DeinitializeUninstall;", StringComparison.Ordinal)];
        Assert.Contains("#ifndef DevBuild", initialize);
        Assert.Contains(@"{userappdata}\{#MyInstallDir}\store-migration", initialize);
        Assert.Contains(@"'\prepare.lock'", initialize);
        Assert.Contains("if not MigrationPathIsOrdinary(LockPath) then", initialize);
        Assert.Contains("else if ForceDirectories(Directory) then", initialize);
        // A rejected reparse path must never reach ForceDirectories, so the two checks
        // stay sequential rather than relying on Pascal Script short-circuit evaluation.
        Assert.DoesNotContain("MigrationPathIsOrdinary(LockPath) and", initialize);
        Assert.Matches(@"OpenMigrationOperationFile\(\s*LockPath, \$80000000, 1, 0, 4, \$80, 0\)", initialize);
        Assert.Matches(
            @"if MigrationOperationHandle <> THandle\(-1\) then\s+begin\s+" +
            @"MigrationOperationLocked := True;\s+MigrationOperationUnavailable := False;",
            initialize);
        Assert.Matches(@"procedure DeinitializeUninstall;\s*begin\s*if MigrationOperationLocked then\s*begin\s*" +
                       @"CloseMigrationOperationFile\(MigrationOperationHandle\);", installer);
        Assert.Single(Regex.Matches(installer, @"CloseMigrationOperationFile\(MigrationOperationHandle\)"));
    }

    [Fact]
    public void Installer_ReadsAttributeFailureAsSignedSentinel()
    {
        var installer = Read("installer.iss");
        var scan = installer[installer.IndexOf("function MigrationPathIsOrdinary", StringComparison.Ordinal)..
            installer.IndexOf("function InitializeUninstall:", StringComparison.Ordinal)];

        // Pascal Script resolves the type of an unsigned $FFFFFFFF literal
        // inconsistently, so the failure sentinel is compared as a signed -1.
        Assert.Contains("function MigrationPathAttributes(FileName: String): Integer;", installer);
        Assert.Contains("Attributes: Integer;", scan);
        Assert.Contains("if Attributes = -1 then", scan);
        Assert.DoesNotContain("= $FFFFFFFF", scan);
        Assert.Contains("else if (Attributes and $400) <> 0 then", scan);
    }

    [Fact]
    public void RecordPackageIdentity_MatchesStoreManifest()
    {
        var manifest = System.Xml.Linq.XDocument.Parse(Read("src", "OpenClaw.Tray.WinUI", "Package.appxmanifest"));
        var identity = manifest.Root!.Elements().Single(element => element.Name.LocalName == "Identity");
        Assert.Equal(OpenClaw.Connection.Migration.MigrationRecordCodec.PackageName, identity.Attribute("Name")!.Value);
        Assert.Equal(OpenClaw.Connection.Migration.MigrationRecordCodec.PackagePublisher, identity.Attribute("Publisher")!.Value);
    }

    [Theory]
    [InlineData("gateways")]
    [InlineData("identity")]
    [InlineData("child")]
    public void CleanupScript_DoesNotDeleteThroughAJunction(string junctionAt)
    {
        // The shipped guard text is executed against a real junction. The source-order assertions
        // above passed while the guard still checked only the leaf, so they cannot stand alone.
        var temp = Path.Combine(Path.GetTempPath(), "oc-junction-" + Guid.NewGuid().ToString("N"));
        var sentinel = Path.Combine(temp, "valuable");
        var dataDir = Path.Combine(temp, "data");
        var gateways = Path.Combine(dataDir, "gateways");
        var identity = Path.Combine(gateways, "victim");
        try
        {
            Directory.CreateDirectory(dataDir);
            if (junctionAt == "gateways")
            {
                Directory.CreateDirectory(Path.Combine(sentinel, "victim"));
                File.WriteAllText(Path.Combine(sentinel, "victim", "keep.txt"), "keep");
                Junction(gateways, sentinel);
            }
            else if (junctionAt == "child")
            {
                // A junction planted inside the identity directory. The ancestor walk cannot see
                // it, and Remove-Item -Recurse on 5.1 deletes straight through it.
                Directory.CreateDirectory(sentinel);
                File.WriteAllText(Path.Combine(sentinel, "keep.txt"), "keep");
                Directory.CreateDirectory(identity);
                Junction(Path.Combine(identity, "link"), sentinel);
            }
            else
            {
                Directory.CreateDirectory(sentinel);
                File.WriteAllText(Path.Combine(sentinel, "keep.txt"), "keep");
                Directory.CreateDirectory(gateways);
                Junction(identity, sentinel);
            }

            var output = RunGuard(dataDir, identity);

            Assert.StartsWith("WARNED", output);
            Assert.True(File.Exists(Path.Combine(sentinel, junctionAt == "gateways" ? "victim" : "", "keep.txt")),
                $"The junction target was deleted through '{junctionAt}'.");
        }
        finally
        {
            TryRemove(gateways);
            TryRemove(identity);
            TryRemove(temp);
        }
    }

    [Fact]
    public void CleanupScript_StillDeletesAnOrdinaryIdentityDirectory()
    {
        var temp = Path.Combine(Path.GetTempPath(), "oc-junction-" + Guid.NewGuid().ToString("N"));
        var dataDir = Path.Combine(temp, "data");
        var identity = Path.Combine(dataDir, "gateways", "victim");
        try
        {
            Directory.CreateDirectory(identity);
            File.WriteAllText(Path.Combine(identity, "device-key.json"), "{}");

            var output = RunGuard(dataDir, identity);

            // The guard must not become so strict that ordinary cleanup stops working.
            Assert.StartsWith("NOWARN", output);
            Assert.False(Directory.Exists(identity));
        }
        finally
        {
            TryRemove(temp);
        }
    }

    /// <summary>
    /// Runs the guard exactly as shipped, lifted out of the surrounding uninstall so the test does
    /// not touch WSL, scheduled tasks, or the registry.
    /// </summary>
    private static string RunGuard(string dataDir, string identityDir)
    {
        var script = Read("scripts", "Uninstall-LocalGateway.ps1");
        const string start = "if (Test-Path -LiteralPath $identityDir -PathType Container) {";
        const string end = "Write-GatewayLog \"Deleted identity directory for local gateway record $id.\"";
        var from = script.IndexOf(start, StringComparison.Ordinal);
        var to = script.IndexOf(end, StringComparison.Ordinal);
        Assert.True(from > 0 && to > from, "The identity cleanup guard could not be located.");
        var guard = script[from..(to + end.Length)] + "\n}";

        var harness = $$"""
            $ErrorActionPreference = 'Stop'
            $DataDir = '{{dataDir}}'
            $identityDir = '{{identityDir}}'
            $id = 'victim'
            $script:warnings = @()
            function Add-CleanupWarning { param($Message) $script:warnings += $Message }
            function Write-GatewayLog { param($Message) }
            foreach ($once in @(1)) {
            {{guard}}
            }
            if ($script:warnings) { "WARNED: $($script:warnings -join '; ')" } else { 'NOWARN' }
            """;

        var file = Path.Combine(Path.GetTempPath(), "oc-guard-" + Guid.NewGuid().ToString("N") + ".ps1");
        File.WriteAllText(file, harness);
        try
        {
            // Windows PowerShell 5.1 specifically: that is what Inno runs during uninstall, and
            // its Remove-Item is the one that follows junctions.
            var info = new System.Diagnostics.ProcessStartInfo("powershell.exe")
            {
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{file}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = System.Diagnostics.Process.Start(info)!;
            var output = process.StandardOutput.ReadToEnd().Trim();
            var error = process.StandardError.ReadToEnd().Trim();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, $"Guard harness failed: {error}");
            return output;
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static void Junction(string link, string target)
    {
        var info = new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            Arguments = $"/d /c mklink /J \"{link}\" \"{target}\"",
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = System.Diagnostics.Process.Start(info)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"Could not create junction: {error}");
    }

    private static void TryRemove(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task GatewayUninstall_PassesWslControlFlagsUnquoted()
    {
        // Real VM proof showed every wsl.exe call failing with
        // "/bin/sh: --list: not found" and exit 127. wsl.exe matches its control
        // flags against the raw command line, so a quoted "--unregister" is run
        // as a command inside the distro and the gateway is never unregistered.
        // Source-text assertions cannot catch this; exercise the real function.
        var result = await RunGatewayProbeAsync(ProcessArgumentProbe);
        Assert.Contains("CONTRACT-OK", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GatewayUninstall_TreatsAWslLessHostAsNothingToRemove()
    {
        // Real uninstall proof on a host without WSL showed wsl.exe writing
        // UTF-16LE into an 8-bit-decoded pipe, so every output pattern matched
        // NUL-interleaved text and never fired. Exercise the real functions
        // rather than asserting on source text, which cannot catch that.
        var result = await RunGatewayProbeAsync(GatewayOutputProbe);
        Assert.Contains("CONTRACT-OK", result, StringComparison.Ordinal);
    }

    private static async Task<string> RunGatewayProbeAsync(string probe)
    {
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var target = Path.Combine(root, "scripts", "Uninstall-LocalGateway.ps1");
        var probePath = Path.Combine(Path.GetTempPath(), $"openclaw-gateway-contract-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(probePath, probe.Replace("<SCRIPT_PATH>", target, StringComparison.Ordinal));

        try
        {
            var powershell = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32",
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe");
            var startInfo = new ProcessStartInfo(powershell)
            {
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", probePath })
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var process = Process.Start(startInfo);
            Assert.NotNull(process);
            var standardOutput = process.StandardOutput.ReadToEndAsync();
            var standardError = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            return $"{await standardOutput}{Environment.NewLine}{await standardError}";
        }
        finally
        {
            try { File.Delete(probePath); } catch (IOException) { }
        }
    }

    private const string ProcessArgumentProbe = @"
$ErrorActionPreference = 'Stop'
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile('<SCRIPT_PATH>', [ref]$tokens, [ref]$errors)
$found = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'ConvertTo-ProcessArgument'
}.GetNewClosure(), $true)
if (-not $found) { throw 'Missing function ConvertTo-ProcessArgument.' }
. ([scriptblock]::Create($found.Extent.Text))

foreach ($flag in @('--list', '--quiet', '--terminate', '--unregister', '-File', '-AppRoot')) {
    $actual = ConvertTo-ProcessArgument $flag
    if ($actual -ne $flag) {
        throw ""wsl.exe control flag must stay unquoted: $flag became $actual.""
    }
}

# A bare distro name needs no quotes either, and quoting it is what wsl.exe
# rejected in the real uninstall proof.
if ((ConvertTo-ProcessArgument 'OpenClawGateway') -ne 'OpenClawGateway') {
    throw 'A simple value must not be quoted.'
}

# Values that genuinely need quoting must still be protected, or a path with a
# space would split into two arguments.
if ((ConvertTo-ProcessArgument 'C:\Program Files\OpenClaw') -ne '""C:\Program Files\OpenClaw""') {
    throw 'A value containing a space must be quoted.'
}
if ((ConvertTo-ProcessArgument 'C:\dir with space\') -ne '""C:\dir with space\\""') {
    throw 'A trailing backslash must be doubled so it cannot escape the closing quote.'
}
if ((ConvertTo-ProcessArgument 'say ""hi""') -ne '""say \""hi\""""') {
    throw 'An embedded quote must be escaped.'
}
if ((ConvertTo-ProcessArgument '') -ne '""""') {
    throw 'An empty argument must survive as an empty quoted token.'
}

Write-Output 'CONTRACT-OK'
";


    private const string GatewayOutputProbe = @"
$ErrorActionPreference = 'Stop'
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile('<SCRIPT_PATH>', [ref]$tokens, [ref]$errors)
foreach ($name in @('ConvertTo-CleanProcessOutput', 'Test-DistroNotFound')) {
    $found = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }.GetNewClosure(), $true)
    if (-not $found) { throw ""Missing function $name."" }
    . ([scriptblock]::Create($found.Extent.Text))
}

function New-Utf16Bleed {
    param([string]$Text)
    return (-join ($Text.ToCharArray() | ForEach-Object { ""$_`0"" }))
}

$raw = New-Utf16Bleed 'The Windows Subsystem for Linux is not installed.'
if (Test-DistroNotFound $raw) {
    throw 'NUL-interleaved output must not match directly; sanitizing is what makes detection work.'
}

$clean = ConvertTo-CleanProcessOutput $raw
if ($clean -ne 'The Windows Subsystem for Linux is not installed.') {
    throw ""Sanitizer did not normalize UTF-16 output: $clean""
}
if (-not (Test-DistroNotFound $clean)) {
    throw 'A host without WSL holds no gateway, so uninstall must treat it as nothing to remove.'
}
if (-not (Test-DistroNotFound (ConvertTo-CleanProcessOutput (New-Utf16Bleed 'There is no distribution with the supplied name.')))) {
    throw 'Existing distro-not-found detection regressed.'
}
if (Test-DistroNotFound 'Access is denied.') {
    throw 'A genuine failure must never be reported as already removed.'
}

Write-Output 'CONTRACT-OK'
";
    private static string Read(params string[] segments) =>
        File.ReadAllText(Path.Combine(new[] { TestRepositoryPaths.GetRepositoryRoot() }.Concat(segments).ToArray()));
}
