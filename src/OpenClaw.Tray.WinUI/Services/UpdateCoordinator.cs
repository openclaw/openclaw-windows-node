using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenClaw.Shared;
using OpenClawTray.Dialogs;
using OpenClawTray.Helpers;
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClawTray.Services;

/// <summary>
/// Coordinates update checks, user prompts, download, and installation.
/// All public methods must be called from the UI thread.
/// </summary>
internal sealed class UpdateCoordinator(
    AppState appState,
    SettingsManager? settings,
    Func<IOperatorGatewayClient?> getGatewayClient,
    Func<XamlRoot?> getXamlRoot,
    Action exit,
    Func<IUpdateBackend>? createUpdater = null)
{
    private readonly SettingsManager? _settings = settings;
    private readonly UpdateBackendLoader _updaterLoader =
        new(createUpdater ?? ReleaseUpdateBackendFactory.Create);
    private readonly Func<IOperatorGatewayClient?> _getGatewayClient =
        getGatewayClient ?? throw new ArgumentNullException(nameof(getGatewayClient));

    // Cross-path concurrency for update checks, split into two phases:
    //  - _updateCheckGate: held only during the metadata/network check.
    //    Short timeout so contended callers don't block on user thinking.
    //  - _updateInstallInProgress: Interlocked flag covering the user-facing
    //    UpdateDialog + download + install. Prevents two parallel installs
    //    without holding a lock across user interaction.
    private readonly SemaphoreSlim _updateCheckGate = new(1, 1);
#if !DEBUG
    private int _updateInstallInProgress;
#endif
    private int _manualUpdateCheckInFlight;

    public static UpdateCommandCenterInfo BuildInitialInfo() => new()
    {
        Status = "Not checked",
        CurrentVersion = AppVersionInfo.Version
    };

    public async Task<bool> CheckForUpdatesAsync(bool userInitiated = false)
    {
        // === Stage 1: metadata check (gate-protected) ===
        if (!await _updateCheckGate.WaitAsync(TimeSpan.FromSeconds(30)))
        {
            Logger.Warn("Update check gate timed out: another check is in progress");
            appState.UpdateInfo = new UpdateCommandCenterInfo
            {
                Status = "Failed",
                CurrentVersion = AppVersionInfo.Version,
                CheckedAt = DateTime.UtcNow,
                Detail = "another update check is already in progress; try again in a moment"
            };
            return true; // Don't block launch
        }

        if (PackageHelper.IsPackaged)
        {
            // A Store-installed package is updated by Windows, not by the release updater.
            // Self-updating from GitHub releases would bypass the Store, and the
            // packaged app must not claim update ownership from a legacy install.
            Logger.Info("Skipping update check in packaged build; updates are managed by the Microsoft Store");
            appState.UpdateInfo = new UpdateCommandCenterInfo
            {
                Status = "Skipped",
                CurrentVersion = AppVersionInfo.Version,
                CheckedAt = DateTime.UtcNow,
                Detail = "managed by the Microsoft Store"
            };
            _updateCheckGate.Release();
            return true;
        }

        if (AppIdentity.IsDev)
        {
            Logger.Info("Skipping release-channel update check in development build");
            appState.UpdateInfo = new UpdateCommandCenterInfo
            {
                Status = "Skipped",
                CurrentVersion = AppVersionInfo.Version,
                CheckedAt = DateTime.UtcNow,
                Detail = LocalizationHelper.GetString(
                    "Update_Message_Skipped_Dev")
            };
            _updateCheckGate.Release();
            return true;
        }

#if DEBUG
        try
        {
            Logger.Info("Skipping update check in debug build");
            appState.UpdateInfo = new UpdateCommandCenterInfo
            {
                Status = "Skipped",
                CurrentVersion = AppVersionInfo.Version,
                CheckedAt = DateTime.UtcNow,
                Detail = LocalizationHelper.GetString(
                    "Update_Message_Skipped_Debug")
            };
            return true;
        }
        finally
        {
            _updateCheckGate.Release();
        }
#else
        string releaseTag;
        string changelog;
        IUpdateBackend updater;
        try
        {
            var backend = _updaterLoader.Load();
            if (backend is null)
            {
                ReportUpdaterUnavailable(_updaterLoader.Failure!);
                return true;
            }
            updater = backend;
            Logger.Info("Checking for updates...");
            appState.UpdateInfo = new UpdateCommandCenterInfo
            {
                Status = "Checking",
                CurrentVersion = AppVersionInfo.Version,
                CheckedAt = DateTime.UtcNow
            };
            var checkOutcome = await UpdateCheckPipeline.CheckAsync(
                updater,
                AppVersionInfo.Version);
            var updateFound = checkOutcome.UpdateFound;
            if (checkOutcome.ActivatedFallbackTag is not null)
            {
                Logger.Info(
                    $"Using OpenClaw stable correction ordering for update {checkOutcome.ActivatedFallbackTag}");
            }

            if (!updateFound)
            {
                Logger.Info("No updates available");
                appState.UpdateInfo = new UpdateCommandCenterInfo
                {
                    Status = "Current",
                    CurrentVersion = AppVersionInfo.Version,
                    CheckedAt = DateTime.UtcNow,
                    Detail = "no updates available"
                };
                return true;
            }

            if (UpdateReleasePolicy.Classify(checkOutcome.SelectedRelease) ==
                    ReleaseSecurityClassification.Ordinary &&
                CompanionUpdateSuppressionPolicy.ShouldSuppress(
                    await TryGetGatewayUpdateStatusAsync(_getGatewayClient()),
                    checkOutcome))
            {
                Logger.Info(
                    "Skipping ordinary companion update: authenticated Gateway is on extended-stable");
                appState.UpdateInfo = new UpdateCommandCenterInfo
                {
                    Status = "Skipped",
                    CurrentVersion = AppVersionInfo.Version,
                    CheckedAt = DateTime.UtcNow,
                    Detail = LocalizationHelper.GetString(
                        "Update_Message_Skipped_ExtendedStable")
                };
                return true;
            }

            var release = checkOutcome.SelectedRelease;
            if (string.IsNullOrEmpty(release?.TagName))
            {
                // Defensive: the updater says an update is available but the
                // release has no tag. Don't silently claim "up to date" —
                // surface as Failed so the user sees something is off.
                Logger.Warn("Update reported available but release has no TagName");
                appState.UpdateInfo = new UpdateCommandCenterInfo
                {
                    Status = "Failed",
                    CurrentVersion = AppVersionInfo.Version,
                    CheckedAt = DateTime.UtcNow,
                    Detail = "update metadata incomplete (missing version tag)"
                };
                return true;
            }

            releaseTag = release.TagName;
            changelog = updater.GetChangelog() ?? "No release notes available.";
            Logger.Info($"Update available: {releaseTag}");
            appState.UpdateInfo = new UpdateCommandCenterInfo
            {
                Status = UpdateCommandCenterInfo.AvailableStatus,
                CurrentVersion = AppVersionInfo.Version,
                LatestVersion = releaseTag,
                CheckedAt = DateTime.UtcNow,
                Detail = "prompted"
            };

            if (!string.IsNullOrWhiteSpace(_settings?.SkippedUpdateTag) &&
                string.Equals(_settings.SkippedUpdateTag, releaseTag, StringComparison.OrdinalIgnoreCase) &&
                !userInitiated)
            {
                Logger.Info($"Skipping update prompt for remembered version {releaseTag}");
                // Replace the whole object rather than mutating Detail in place:
                // AppState.UpdateInfo only fires PropertyChanged on assignment, not on mutation.
                appState.UpdateInfo = new UpdateCommandCenterInfo
                {
                    Status = UpdateCommandCenterInfo.AvailableStatus,
                    CurrentVersion = AppVersionInfo.Version,
                    LatestVersion = releaseTag,
                    CheckedAt = DateTime.UtcNow,
                    Detail = UpdateCommandCenterInfo.SkippedByUserDetail
                };
                return true;
            }
        }
        catch (Exception ex) when (UpdateBackendLoader.IsDependencyFailure(ex))
        {
            ReportUpdaterUnavailable(ex);
            return true;
        }
        catch (OperationCanceledException)
        {
            Logger.Info("Update check cancelled");
            appState.UpdateInfo = new UpdateCommandCenterInfo
            {
                Status = "Failed",
                CurrentVersion = AppVersionInfo.Version,
                CheckedAt = DateTime.UtcNow,
                Detail = "update check cancelled"
            };
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Update check failed: {ex.Message}");
            appState.UpdateInfo = new UpdateCommandCenterInfo
            {
                Status = "Failed",
                CurrentVersion = AppVersionInfo.Version,
                CheckedAt = DateTime.UtcNow,
                Detail = ex.Message
            };
            return true;
        }
        finally
        {
            // Release the gate BEFORE user interaction & download/install.
            // Holding it across these long phases would silently time-out
            // any concurrent manual click.
            _updateCheckGate.Release();
        }

        // === Stage 2: user-interactive prompt + download/install ===
        // Gate is released. Use Interlocked flag so concurrent callers can't
        // start a second parallel install while we're prompting/downloading.
        if (Interlocked.CompareExchange(ref _updateInstallInProgress, 1, 0) != 0)
        {
            Logger.Info("Update prompt/install already in progress; skipping");
            appState.UpdateInfo = new UpdateCommandCenterInfo
            {
                Status = "Failed",
                CurrentVersion = AppVersionInfo.Version,
                CheckedAt = DateTime.UtcNow,
                Detail = "an update is already being downloaded or installed"
            };
            return true;
        }

        try
        {
            var dialog = new UpdateDialog(releaseTag, changelog);
            UpdateDialogResult result;
            try
            {
                result = await dialog.ShowAsync();
            }
            catch (COMException ex)
            {
                // Visual tree torn down mid-await (e.g. window closed).
                // Treat as "remind me later" rather than tainting Status with
                // "Failed" — the network check itself succeeded.
                Logger.Warn($"[Update] Prompt dialog dismissed before completion: 0x{ex.HResult:X8}");
                return true;
            }
            catch (InvalidOperationException ex)
            {
                // Another ContentDialog is already open on this XamlRoot.
                Logger.Warn($"[Update] Prompt dialog could not be shown: {ex.Message}");
                return true;
            }

            if (result == UpdateDialogResult.Download)
            {
                // Assign a fresh object rather than mutating .Detail in place:
                // a concurrent loser of the install-flag CAS may have just
                // overwritten appState.UpdateInfo with a "Failed" object,
                // and mutating its Detail would leave Status="Failed" with
                // our "download requested" detail — briefly inconsistent.
                appState.UpdateInfo = new UpdateCommandCenterInfo
                {
                    Status = UpdateCommandCenterInfo.AvailableStatus,
                    CurrentVersion = AppVersionInfo.Version,
                    LatestVersion = releaseTag,
                    CheckedAt = DateTime.UtcNow,
                    Detail = "download requested"
                };
                if (_settings != null)
                {
                    _settings.SkippedUpdateTag = string.Empty;
                    _settings.Save();
                }
                bool installed;
                try
                {
                    installed = await DownloadAndInstallUpdateAsync(updater);
                }
                catch (UpdateDownloadHeaderTimedOutException)
                {
                    Logger.Warn("Update download response headers timed out.");
                    appState.UpdateInfo = new UpdateCommandCenterInfo
                    {
                        Status = "Failed",
                        CurrentVersion = AppVersionInfo.Version,
                        LatestVersion = releaseTag,
                        CheckedAt = DateTime.UtcNow,
                        Detail = UpdateCommandCenterInfo.ResponseHeaderTimedOutDetail
                    };
                    try
                    {
                        await new UpdateDownloadTimeoutDialog("Update_Message_ResponseHeaderTimedOut").ShowAsync();
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"[Update] Download timeout notice could not be shown: {ex.Message}");
                    }
                    return true;
                }
                catch (UpdateDownloadInactivityCanceledException)
                {
                    Logger.Warn("Update download inactivity deadline expired.");
                    appState.UpdateInfo = new UpdateCommandCenterInfo
                    {
                        Status = "Failed",
                        CurrentVersion = AppVersionInfo.Version,
                        LatestVersion = releaseTag,
                        CheckedAt = DateTime.UtcNow,
                        Detail = UpdateCommandCenterInfo.DownloadTimedOutDetail
                    };
                    try
                    {
                        await new UpdateDownloadTimeoutDialog().ShowAsync();
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"[Update] Download timeout notice could not be shown: {ex.Message}");
                    }
                    return true;
                }
                catch (OperationCanceledException)
                {
                    Logger.Info("Update download canceled.");
                    appState.UpdateInfo = new UpdateCommandCenterInfo
                    {
                        Status = UpdateCommandCenterInfo.AvailableStatus,
                        CurrentVersion = AppVersionInfo.Version,
                        LatestVersion = releaseTag,
                        CheckedAt = DateTime.UtcNow,
                        Detail = "download canceled"
                    };
                    return true;
                }
                if (!installed && _updaterLoader.Failure is null)
                {
                    appState.UpdateInfo = new UpdateCommandCenterInfo
                    {
                        Status = "Failed",
                        CurrentVersion = AppVersionInfo.Version,
                        CheckedAt = DateTime.UtcNow,
                        Detail = "download or install failed"
                    };
                }
                return !installed; // Don't launch if update succeeded
            }

            if (result == UpdateDialogResult.Skip && _settings != null)
            {
                _settings.SkippedUpdateTag = releaseTag;
                _settings.Save();
                appState.UpdateInfo = new UpdateCommandCenterInfo
                {
                    Status = UpdateCommandCenterInfo.AvailableStatus,
                    CurrentVersion = AppVersionInfo.Version,
                    LatestVersion = releaseTag,
                    CheckedAt = DateTime.UtcNow,
                    Detail = UpdateCommandCenterInfo.SkippedByUserDetail
                };
            }
            else if (userInitiated && _settings != null
                && string.Equals(_settings.SkippedUpdateTag, releaseTag,
                                 StringComparison.OrdinalIgnoreCase))
            {
                // User explicitly bypassed the remembered skip for THIS
                // release and picked RemindLater — clear the stale tag.
                _settings.SkippedUpdateTag = string.Empty;
                _settings.Save();
            }

            return true; // RemindLater or Skip - continue launch
        }
        catch (Exception ex)
        {
            Logger.Warn($"Update prompt/install failed: {ex.Message}");
            appState.UpdateInfo = new UpdateCommandCenterInfo
            {
                Status = "Failed",
                CurrentVersion = AppVersionInfo.Version,
                CheckedAt = DateTime.UtcNow,
                Detail = ex.Message
            };
            return true;
        }
        finally
        {
            Interlocked.Exchange(ref _updateInstallInProgress, 0);
        }
#endif
    }

    private static async Task<GatewayUpdateStatus?> TryGetGatewayUpdateStatusAsync(
        IOperatorGatewayClient? gatewayClient)
    {
        if (gatewayClient is null)
            return null;

        if (!gatewayClient.HasHandshakeSnapshot &&
            !await WaitForGatewayHandshakeAsync(gatewayClient))
        {
            Logger.Info(
                "Gateway update channel unavailable before deadline; using companion updater");
            return null;
        }

        if (!GatewayUpdateStatusLookup.CanQuery(
                gatewayClient.HasHandshakeSnapshot,
                gatewayClient.IsConnectedToGateway,
                gatewayClient.GrantedOperatorScopes))
        {
            Logger.Info(
                "Gateway update channel unavailable or unauthorized; using companion updater");
            return null;
        }

        return await GatewayUpdateStatusLookup.TryGetAsync(
            () => gatewayClient.GetUpdateStatusAsync(),
            ex => Logger.Info(
                $"Gateway update channel unavailable; using companion updater: {ex.Message}"));
    }

    private static async Task<bool> WaitForGatewayHandshakeAsync(
        IOperatorGatewayClient gatewayClient)
    {
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnHandshakeSucceeded(object? sender, EventArgs args) =>
            completion.TrySetResult();

        gatewayClient.HandshakeSucceeded += OnHandshakeSucceeded;
        try
        {
            if (gatewayClient.HasHandshakeSnapshot)
                return true;

            await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return gatewayClient.HasHandshakeSnapshot;
        }
        catch (TimeoutException)
        {
            return false;
        }
        finally
        {
            gatewayClient.HandshakeSucceeded -= OnHandshakeSucceeded;
        }
    }

    // Re-entrancy guard: the button/menu/deep-link are all fire-and-forget
    // (`_ = CheckForUpdatesUserInitiatedAsync()`), so a double-click would
    // otherwise open two ContentDialogs on the same XamlRoot which throws
    // COMException. One in-flight manual check at a time is enough.
    public async Task CheckForUpdatesUserInitiatedAsync()
    {
        if (Interlocked.CompareExchange(ref _manualUpdateCheckInFlight, 1, 0) != 0)
        {
            Logger.Info("Manual update check ignored: another check is already in progress");
            return;
        }

        try
        {
            Logger.Info("Manual update check requested");
            // Pass userInitiated=true so an explicit click bypasses the
            // "remind me later" SkippedUpdateTag — the user is asking *now*.
            var shouldContinue = await CheckForUpdatesAsync(userInitiated: true);

            // The "Available" path already prompts via UpdateDialog. For the
            // other terminal states a manual click would otherwise produce no
            // UI at all, leaving users wondering whether the click registered.
            // Surface each explicitly with a small OK dialog.
            var info = appState.UpdateInfo;
            if (info != null)
            {
                switch (info.Status)
                {
                    case "Current":
                        await ShowUpdateInfoDialogAsync(
                            "UpToDate",
                            LocalizationHelper.GetString("Update_Title_UpToDate"),
                            LocalizationHelper.Format("Update_Message_UpToDate", info.CurrentVersion));
                        break;
                    case "Failed":
                        if (string.Equals(
                                info.Detail,
                                UpdateCommandCenterInfo.DownloadTimedOutDetail,
                                StringComparison.Ordinal) ||
                            string.Equals(
                                info.Detail,
                                UpdateCommandCenterInfo.ResponseHeaderTimedOutDetail,
                                StringComparison.Ordinal))
                        {
                            break;
                        }

                        // Format string ends with "\n\n{0}"; an empty Detail
                        // would leave a dangling blank line. Trim only the
                        // newline characters we added, never arbitrary
                        // whitespace from the localized string.
                        var failedMessage = LocalizationHelper
                            .Format("Update_Message_Failed", info.Detail ?? "")
                            .TrimEnd('\r', '\n');
                        await ShowUpdateInfoDialogAsync(
                            "Failed",
                            LocalizationHelper.GetString("Update_Title_Failed"),
                            failedMessage);
                        break;
                    // User-skipped versions keep Status="Available". This state
                    // only represents an app build whose update channel is
                    // intentionally disabled.
                    case "Skipped":
                        await ShowUpdateInfoDialogAsync(
                            "Skipped",
                            LocalizationHelper.GetString("Update_Title_Skipped"),
                            info.Detail ??
                            LocalizationHelper.GetString(
                                PackageHelper.IsPackaged
                                    ? "Update_Message_Skipped_Store"
                                    : AppIdentity.IsDev
                                        ? "Update_Message_Skipped_Dev"
                                        : "Update_Message_Skipped_Debug"));
                        break;
                }
            }

            if (!shouldContinue)
                exit();
        }
        finally
        {
            Interlocked.Exchange(ref _manualUpdateCheckInFlight, 0);
        }
    }

    private void ReportUpdaterUnavailable(Exception error)
    {
        _updaterLoader.MarkUnavailable(error);
        Logger.Warn($"Updater dependency unavailable: {error}");
        appState.UpdateInfo = new UpdateCommandCenterInfo
        {
            Status = "Failed",
            CurrentVersion = AppVersionInfo.Version,
            CheckedAt = DateTime.UtcNow,
            Detail = LocalizationHelper.GetString("Update_Message_Unavailable") +
                "\n\n" + UpdateBackendLoader.ReleasesUrl
        };
    }

    private async Task ShowUpdateInfoDialogAsync(string logKey, string title, string message)
    {
        // Prefer the Hub window when open so the dialog appears modal to what
        // the user is actually looking at; fall back to the hidden keep-alive
        // window so the dialog still renders if the Hub has been dismissed.
        var xamlRoot = getXamlRoot();
        if (xamlRoot == null)
        {
            Logger.Warn($"[Update] No XAML root available to show dialog: {logKey}");
            return;
        }

        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = LocalizationHelper.GetString("Update_OK"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = xamlRoot
        };
        if (logKey == "Failed" && _updaterLoader.Failure is not null)
        {
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
            content.Children.Add(new HyperlinkButton
            {
                Content = LocalizationHelper.GetString("Update_ManualDownload"),
                NavigateUri = new Uri(UpdateBackendLoader.ReleasesUrl)
            });
            dialog.Content = content;
        }
        try
        {
            await dialog.ShowAsync();
        }
        catch (COMException ex)
        {
            // ContentDialog.ShowAsync throws COMException if its XamlRoot's
            // visual tree is torn down mid-await (e.g. Hub window closed).
            Logger.Warn($"[Update] Dialog dismissed before completion ({logKey}): 0x{ex.HResult:X8}");
        }
        catch (InvalidOperationException ex)
        {
            // WinUI throws InvalidOperationException when another ContentDialog
            // is already open on the same thread/XamlRoot. The re-entrancy
            // guard only blocks duplicate *update* dialogs; collisions with
            // other features' dialogs (onboarding, connection, etc.) must be
            // tolerated here so the fire-and-forget call sites don't crash.
            Logger.Warn($"[Update] Dialog could not be shown ({logKey}): {ex.Message}");
        }
    }

    private async Task<bool> DownloadAndInstallUpdateAsync(IUpdateBackend updater)
    {
        DownloadProgressDialog? progressDialog = null;
        using var downloadDeadline = UpdateDownloadDeadline.Start();
        using var windowClosed = new CancellationTokenSource();
        using var downloadCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            downloadDeadline.Token, windowClosed.Token);
        void CancelBecauseWindowClosed(object? sender, EventArgs args)
        {
            try { windowClosed.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        try
        {
            progressDialog = new DownloadProgressDialog();
            progressDialog.Closed += CancelBecauseWindowClosed;
            progressDialog.ShowAsync(); // Fire and forget

            var attempt = await UpdateDownloadCancellation.FinishAsync(
                updater.DownloadAndInstallAsync(
                    () => TryCloseProgressDialog(progressDialog),
                    downloadCancellation.Token,
                    downloadDeadline.ReportDownloadedBytes),
                downloadCancellation.Token);
            if (attempt.ResponseHeaderTimedOut)
                throw new UpdateDownloadHeaderTimedOutException();
            if (attempt.IndependentCancellation)
                Logger.Error("Update download failed before the window or deadline canceled it.");
            if (!attempt.Installed)
                TryCloseProgressDialog(progressDialog);
            return attempt.Installed;
        }
        catch (UpdateDownloadHeaderTimedOutException)
        {
            TryCloseProgressDialog(progressDialog);
            throw;
        }
        catch (OperationCanceledException)
        {
            var closedByUser = windowClosed.IsCancellationRequested;
            TryCloseProgressDialog(progressDialog);
            if (UpdateDownloadCancellation.StoppedForInactivity(
                    closedByUser, downloadDeadline.Token.IsCancellationRequested))
                throw new UpdateDownloadInactivityCanceledException();
            throw;
        }
        catch (Exception ex) when (UpdateBackendLoader.IsDependencyFailure(ex))
        {
            ReportUpdaterUnavailable(ex);
            TryCloseProgressDialog(progressDialog);
            return false;
        }
        catch (Exception ex)
        {
            Logger.Error($"Update failed: {ex.Message}");
            TryCloseProgressDialog(progressDialog);
            return false;
        }
        finally
        {
            if (progressDialog is not null)
                progressDialog.Closed -= CancelBecauseWindowClosed;
        }
    }

    private static void TryCloseProgressDialog(DownloadProgressDialog? dialog)
    {
        if (dialog == null) return;
        try
        {
            dialog.Close();
        }
        // slopwatch-ignore: SW003 Shutdown cancellation or disposal is expected and the caller already preserves the safe state.
        catch (COMException)
        {
            // Window already closed — closing a closed WinUI window throws
            // COMException 0x80070578. Swallow so a real exception in the
            // outer catch isn't masked by this cleanup failure.
        }
        // slopwatch-ignore: SW003 Shutdown cancellation or disposal is expected and the caller already preserves the safe state.
        catch (InvalidOperationException)
        {
            // Same as above for other "already-disposed" race variants.
        }
    }
}
