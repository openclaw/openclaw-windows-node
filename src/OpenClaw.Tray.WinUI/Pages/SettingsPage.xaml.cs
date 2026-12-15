using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using OpenClaw.Connection;
using OpenClaw.Shared;
using OpenClawTray.Helpers;
using OpenClawTray.Presentation;
using OpenClawTray.Services;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClawTray.Pages;

public sealed partial class SettingsPage : Page
{
    private static App CurrentApp => (App)Microsoft.UI.Xaml.Application.Current!;
    private SettingsPageViewModel? _viewModel;
    private bool _localGatewayInstalled;
    private bool _uninstallInitiatedThisSession;
    private CancellationTokenSource? _uninstallCts;


    private enum UninstallUiState { Idle, InProgress, Success, Failure }

    private static string GatewayDescription(string key) =>
        LocalizationHelper.GetString(key).Replace("OpenClawGateway", AppIdentity.SetupDistroName, StringComparison.Ordinal);

    private static string GatewayIdleBodyText => GatewayDescription("SettingsPage_RemovesTheWSLDistro.Text");

    public SettingsPage()
    {
        InitializeComponent();
        AutomationProperties.SetName(AutoStartToggle, LocalizationHelper.GetString("SettingsRow_AutoStart_Header.Text"));
        AutomationProperties.SetName(AppThemeComboBox, LocalizationHelper.GetString("SettingsRow_AppTheme_Header.Text"));
        AutomationProperties.SetName(GlobalHotkeyToggle, LocalizationHelper.GetString("SettingsRow_GlobalHotkey_Header.Text"));
        AutomationProperties.SetName(UseLegacyWebChatToggle, LocalizationHelper.GetString("SettingsRow_LegacyChat_Header.Text"));
        AutomationProperties.SetName(NotificationsToggle, LocalizationHelper.GetString("SettingsRow_Notifications_Header.Header"));
        AutomationProperties.SetName(ShowDiagnosticsToggle, LocalizationHelper.GetString("SettingsRow_ShowDiagnostics_Header.Text"));
        LocalGatewaySetupDescriptionText.Text = GatewayDescription("SettingsPage_LocalGatewaySetup_Description.Text");
        GatewayBodyText.Text = GatewayIdleBodyText;
        DataContextChanged += OnDataContextChanged;
    }

    public void Initialize()
    {
        if (CurrentApp.Settings is { } settings)
            LoadGatewaySection(settings);
    }

    /// <summary>
    /// The Settings view model is assigned as the page DataContext by the navigation activation
    /// hook. The two-way bindings handle load/persist; the page only subscribes to the view-only
    /// side effects it applies on the UI thread: the saved indicator, and refreshing the
    /// view-owned gateway section when settings change externally.
    /// </summary>
    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (_viewModel != null)
        {
            _viewModel.SavedIndicated -= OnViewModelSavedIndicated;
            _viewModel.ExternalChanged -= OnViewModelExternalChanged;
        }

        _viewModel = args.NewValue as SettingsPageViewModel;

        if (_viewModel != null)
        {
            _viewModel.SavedIndicated += OnViewModelSavedIndicated;
            _viewModel.ExternalChanged += OnViewModelExternalChanged;
            _viewModel.DefaultThemeLabel = LocalizationHelper.GetString("SettingsPage_GatewayTheme_Default");
        }
    }

    private void OnViewModelSavedIndicated(object? sender, EventArgs e) => ShowSavedIndicator();

    /// <summary>
    /// The gateway management section is view-owned (not settings-bound), so it must be refreshed
    /// when settings change from another source, matching the page's previous live-refresh behavior.
    /// </summary>
    private void OnViewModelExternalChanged(object? sender, EventArgs e)
    {
        if (CurrentApp.Settings is { } settings)
            LoadGatewaySection(settings);
    }

    // ── Saved indicator ──

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _savedIndicatorTimer;
    private void ShowSavedIndicator()
    {
        SavedInfoBar.IsOpen = true;
        if (_savedIndicatorTimer == null)
        {
            _savedIndicatorTimer = DispatcherQueue.CreateTimer();
            _savedIndicatorTimer.Interval = TimeSpan.FromSeconds(1.5);
            _savedIndicatorTimer.Tick += (t, _) => { SavedInfoBar.IsOpen = false; t.Stop(); };
        }
        _savedIndicatorTimer.Stop();
        _savedIndicatorTimer.Start();
    }

    private void LoadGatewaySection(SettingsManager settings)
    {
        var setupStatePath = Path.Combine(SetupExistingGatewayClassifier.ResolveLocalDataPath(), "setup-state.json");
        var activeGateway = CurrentApp.Registry?.GetActive();
        var activeGatewayAccess = GatewayHostAccessClassifier.Classify(activeGateway);
        _localGatewayInstalled = SetupExistingGatewayClassifier.HasWslInstallationForSettings(
            File.Exists(setupStatePath), CurrentApp.Registry?.GetAll(), activeGateway, settings.GatewayUrl);

        OpenClawOnboardCard.Visibility = activeGatewayAccess.CanControlWslGateway
            ? Visibility.Visible : Visibility.Collapsed;
        LocalGatewayExpander.Visibility = ComputeLocalGatewaySectionVisibility();

        // MSIX warning: Path A (conservative) — show when packaged AND gateway installed.
        MsixWarningBar.IsOpen = PackageHelper.IsPackaged && _localGatewayInstalled;
    }

    /// <summary>
    /// Returns Visible for the installed-gateway management card when a local gateway exists
    /// OR an uninstall has been initiated this view session (latch). The latch prevents the
    /// card from collapsing mid-flight when
    /// the engine deletes setup-state.json before the result InfoBar is shown.
    /// Resets on page navigation — the card hides again on clean Settings re-open.
    /// </summary>
    private Visibility ComputeLocalGatewaySectionVisibility()
    {
        return (_localGatewayInstalled || _uninstallInitiatedThisSession)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnOpenLocalGatewaySetup(object sender, RoutedEventArgs e)
    {
        ((IAppCommands)CurrentApp).ShowOnboarding();
    }

    private void OnOpenGatewayWizard(object sender, RoutedEventArgs e)
    {
        ((IAppCommands)CurrentApp).ShowGatewayWizard();
    }

    private void OnRemoveGateway(object sender, RoutedEventArgs e) =>
        AsyncEventHandlerGuard.Run(
            OnRemoveGatewayAsync,
            new OpenClawTray.AppLogger(),
            nameof(OnRemoveGateway));

    private async Task OnRemoveGatewayAsync()
    {
        var dialogContent = new StackPanel { Spacing = 8 };
        dialogContent.Children.Add(new TextBlock
        {
            Text = "This will permanently remove the following:",
            TextWrapping = TextWrapping.Wrap
        });
        dialogContent.Children.Add(new TextBlock
        {
            Text = $"• WSL distro: {AppIdentity.SetupDistroName} (and its disk image)\n" +
                   "• Autostart registry entry\n" +
                   "• Gateway credentials (token and bootstrap token cleared)\n" +
                   "• Setup state (onboarding will reset)",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.7
        });
        dialogContent.Children.Add(new TextBlock
        {
            Text = "Preserved: Your MCP token and root device key are NOT deleted.\n" +
                   "Removed: Local gateway identity credentials and registry records.",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.7
        });
        dialogContent.Children.Add(new TextBlock
        {
            Text = "This cannot be undone.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Microsoft.UI.Xaml.Thickness(0, 4, 0, 0),
            Opacity = 0.7
        });

        var dialog = new ContentDialog
        {
            Title = "Remove Local Gateway?",
            Content = dialogContent,
            PrimaryButtonText = "Remove Local Gateway",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        var dialogResult = await dialog.ShowAsync();
        if (dialogResult != ContentDialogResult.Primary) return;

        _uninstallInitiatedThisSession = true;
        LocalGatewayExpander.Visibility = ComputeLocalGatewaySectionVisibility();

        ApplyUninstallUiState(UninstallUiState.InProgress);
        UninstallResultBar.IsOpen = false;

        _uninstallCts = new CancellationTokenSource();
        Process? proc = null;
        string? jsonOutput = null;
        IDisposable? setupTargetLeaseHandoff = null;
        try
        {
            var exePath = ResolveCurrentExecutablePath()
                ?? throw new FileNotFoundException("OpenClaw tray executable could not be resolved for local gateway removal.");

            jsonOutput = Path.Combine(Path.GetTempPath(), $"openclaw-uninstall-{Guid.NewGuid():N}.json");

            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--uninstall");
            psi.ArgumentList.Add("--confirm-destructive");
            psi.ArgumentList.Add("--json-output");
            psi.ArgumentList.Add(jsonOutput);

            // The tray holds the shared WSL setup-target lease for its lifetime, and the uninstall
            // child opens that same target exclusively before it starts. Release the lease for the
            // child's run and retake it when the child exits, so removal does not deadlock on the
            // parent's own admission.
            setupTargetLeaseHandoff = CurrentApp.SuspendSetupTargetLeaseForExclusiveOperation();
            proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start OpenClaw uninstall process.");
            await proc.WaitForExitAsync(_uninstallCts.Token);

            if (proc.ExitCode == 0)
            {
                CurrentApp.Registry?.Load();
                OpenClawOnboardCard.Visibility = Visibility.Collapsed;
                ApplyUninstallUiState(UninstallUiState.Success);
                UninstallResultBar.Severity = InfoBarSeverity.Success;
                UninstallResultBar.Title = LocalizationHelper.GetString("SettingsPage_LocalGatewayRemovedTitle");
                UninstallResultBar.Message = LocalizationHelper.GetString("SettingsPage_LocalGatewayRemovedMessage");
                UninstallResultBar.ActionButton = null;
                UninstallResultBar.IsOpen = true;
            }
            else
            {
                ApplyUninstallUiState(UninstallUiState.Failure);
                var errorMsg = LocalizationHelper.GetString("SettingsPage_LocalGatewayRemovalErrorsMessage");
                if (File.Exists(jsonOutput))
                {
                    try
                    {
                        var json = File.ReadAllText(jsonOutput);
                        using var doc = System.Text.Json.JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("message", out var msg) && msg.GetString() is { Length: > 0 } m)
                            errorMsg = m;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"SettingsPage: Failed to parse uninstall result JSON '{jsonOutput}': {ex.Message}");
                    }
                }
                ShowUninstallError(errorMsg);
            }

            // Clean up temp file
            try { if (File.Exists(jsonOutput)) File.Delete(jsonOutput); }
            catch (Exception ex) { Logger.Warn($"SettingsPage: Failed to delete uninstall result file '{jsonOutput}': {ex.Message}"); }
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (proc is { HasExited: false })
                {
                    proc.Kill(entireProcessTree: true);
                    await proc.WaitForExitAsync(CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"SettingsPage: Failed to stop uninstall process during cancellation: {ex.Message}");
            }

            ApplyUninstallUiState(UninstallUiState.Failure);
            UninstallResultBar.Severity = InfoBarSeverity.Warning;
            UninstallResultBar.Title = LocalizationHelper.GetString("SettingsPage_LocalGatewayRemovalCancelledTitle");
            UninstallResultBar.Message = LocalizationHelper.GetString("SettingsPage_LocalGatewayRemovalCancelledMessage");
            UninstallResultBar.ActionButton = null;
            UninstallResultBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"SettingsPage: gateway uninstall failed: {ex}");
            ApplyUninstallUiState(UninstallUiState.Failure);
            ShowUninstallError(ex.Message);
        }
        finally
        {
            // The child has exited (or was killed); retake the shared lease the tray holds while
            // it normally runs.
            setupTargetLeaseHandoff?.Dispose();
            proc?.Dispose();
            try { if (jsonOutput is not null && File.Exists(jsonOutput)) File.Delete(jsonOutput); }
            catch (Exception ex) { Logger.Warn($"SettingsPage: Failed to delete uninstall result file '{jsonOutput}': {ex.Message}"); }
            _uninstallCts?.Dispose();
            _uninstallCts = null;
        }
    }

    private static string? ResolveCurrentExecutablePath()
    {
        if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
            return Environment.ProcessPath;

        try
        {
            return Process.GetCurrentProcess().MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }

    private void ShowUninstallError(string message)
    {
        var logsPath = Path.Combine(AppIdentity.ResolveLocalDataDirectory(), "Logs");

        var viewLogsButton = new Button { Content = LocalizationHelper.GetString("SettingsPage_ViewLogs") };
        viewLogsButton.Click += (_, _) =>
        {
            try { System.Diagnostics.Process.Start("explorer.exe", logsPath); }
            catch (Exception ex) { Logger.Warn($"SettingsPage: Failed to open logs folder '{logsPath}': {ex.Message}"); }
        };

        UninstallResultBar.Severity = InfoBarSeverity.Error;
        UninstallResultBar.Title = LocalizationHelper.GetString("SettingsPage_LocalGatewayRemovalFailedTitle");
        UninstallResultBar.Message = message;
        UninstallResultBar.ActionButton = viewLogsButton;
        UninstallResultBar.IsOpen = true;
    }

    private void ApplyUninstallUiState(UninstallUiState state)
    {
        switch (state)
        {
            case UninstallUiState.Idle:
            case UninstallUiState.Failure:
                RemoveGatewayButton.Content = LocalizationHelper.GetString("SettingsPage_RemoveLocalGatewayButton");
                RemoveGatewayButton.IsEnabled = true;
                RemoveGatewayButton.Visibility = Visibility.Visible;
                GatewayBodyText.Text = GatewayIdleBodyText;
                break;

            case UninstallUiState.InProgress:
            {
                var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                sp.Children.Add(new ProgressRing
                {
                    IsActive = true,
                    Width = 16,
                    Height = 16,
                    VerticalAlignment = VerticalAlignment.Center
                });
                sp.Children.Add(new TextBlock
                {
                    Text = LocalizationHelper.GetString("SettingsPage_RemovingDistro"),
                    VerticalAlignment = VerticalAlignment.Center
                });
                RemoveGatewayButton.Content = sp;
                RemoveGatewayButton.IsEnabled = false;
                RemoveGatewayButton.Visibility = Visibility.Visible;
                GatewayBodyText.Text = LocalizationHelper.GetString("SettingsPage_RemovingLocalGatewayMessage");
                break;
            }

            case UninstallUiState.Success:
                RemoveGatewayButton.Visibility = Visibility.Collapsed;
                MsixWarningBar.IsOpen = false;
                break;
        }
    }
}
