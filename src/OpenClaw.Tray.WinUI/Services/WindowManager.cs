// <summary>
// Owns the application's WinUI window lifetimes, workspace navigation and setup-window presentation.
// It marshals UI work through its dispatcher and must never activate or expose windows after shutdown begins.
// Usage:
//   IWindowManager windows = new WindowManager(dispatcherQueue, callbacks);
//   windows.ShowHub("settings");
//   await windows.ShowLocalAiSetupAsync();
// </summary>
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenClaw.Connection;
using OpenClaw.Connection.LocalAi;
using OpenClaw.SetupEngine;
using OpenClaw.Shared;
using OpenClawTray.Helpers;
using OpenClawTray.Presentation;
using OpenClawTray.Windows;
using SetupCompletedEventArgs = OpenClaw.SetupEngine.UI.SetupCompletedEventArgs;
using SetupWindow = OpenClaw.SetupEngine.UI.SetupWindow;

namespace OpenClawTray.Services;

internal sealed record WindowManagerCallbacks(
    Func<AppState?> GetAppState,
    Func<AppNotificationService?> GetAppNotificationService,
    Func<GatewayConnectionManager?> GetConnectionManager,
    Func<GatewayRegistry?> GetGatewayRegistry,
    Func<SettingsManager?> GetSettings,
    Func<GatewayDirectConnectService?> GetGatewayDirectConnectService,
    Func<ILocalAiRuntime?> GetLocalAiRuntime,
    Func<NodeService?> GetNodeService,
    Func<IPageActivator?> GetPageActivator,
    Func<string?> GetPendingChatSessionKey,
    Func<string[]?> GetStartupArgs,
    Func<string, bool> IsDeepLinkArg,
    Func<bool> RequiresSetup,
    Action Connect,
    Action Disconnect,
    EventHandler SettingsSaved,
    EventHandler AdvancedSetupRequested,
    EventHandler<SetupCompletedEventArgs> SetupCompleted,
    Action<Window?> ApplyTheme,
    Func<SetupNativeCompletion, CancellationToken, Task>? PublishNativeCompletion = null,
    Func<bool, CancellationToken, Task>? ApplyNativeStartup = null,
    Func<ISettingsStore?>? GetSettingsStore = null,
    Func<LocalAiGatewayLifecycle?>? GetLocalAiGatewayLifecycle = null,
    Func<SetupNativePreparation, CancellationToken, Task>? PublishNativePreparation = null,
    Func<SetupNativeCompletion, string, CancellationToken, Task<bool>>? OpenSetupDashboard = null,
    Action<bool>? MainWindowVisibilityChanged = null,
    Action? SuspendSetupTargetLease = null,
    Action? ResumeSetupTargetLease = null);

/// <summary>
/// Coordinates every application-owned window and transitions between workspace, onboarding and setup UI.
/// Callers interact through <see cref="IWindowManager"/> so this class retains lifetime ownership.
/// </summary>
internal sealed class WindowManager : IWindowManager
{
    private const string ShuttingDownMessage = "The application is shutting down.";

    // True while an in-process setup window holds the app's shared setup-target lease released.
    private bool _setupTargetLeaseSuspended;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    private readonly DispatcherQueue _dispatcherQueue;
    private readonly WindowManagerCallbacks _callbacks;
    private readonly HashSet<Window> _mainWindows = [];
    private Window? _keepAliveWindow;
    private readonly WindowsSessionEndingSignal _sessionEnding = new();
    private WinUIEx.Messaging.WindowMessageMonitor? _sessionMonitor;
    private WorkspaceWindow? _workspaceWindow;
    private Window? _lastActiveMainWindow;
    private ConnectionStatusWindow? _connectionStatusWindow;
    private SetupWindow? _setupWindow;
    private OpenClaw.SetupEngine.UI.SetupReadyWindow? _readyWindow;
    private int _openReadyWindows;

    /// <summary>True while a setup completion window holds a readiness proof bound to the Gateway config revision.</summary>
    public bool IsNativeSetupCompletionOpen => Volatile.Read(ref _openReadyWindows) > 0;

    /// <summary>Raised on the UI thread after a setup completion window closes.</summary>
    public event EventHandler? NativeSetupCompletionClosed;
    private OpenClaw.SetupEngine.UI.SetupLoadingWindow? _restartProgressWindow;
    private Func<CancellationToken, Task<SetupVerifiedNativeRoute>>? _readyVerification;
    private SetupReadyObservation? _readyObservation;
    private GatewayAiSetupCompletion? _readyProof;
    private readonly SetupHandoffPresentationOwnership _handoffPresentationOwnership = new();
    private bool _isShuttingDown;
    private Task? _closeForShutdownTask;
    private bool _nativeSetupFailureVisible;
    private ContentDialog? _nativeSetupFailureDialog;
    private int _nativeSetupFailureVersion;

    internal WindowManager(
        DispatcherQueue dispatcherQueue,
        WindowManagerCallbacks callbacks)
    {
        _dispatcherQueue = dispatcherQueue;
        _callbacks = callbacks;
    }

    // Member names keep the historical "Hub" prefix; the surface they describe is the single
    // Workspace window, which hosts chat and Settings.
    public Window? ActiveHubWindow =>
        _isShuttingDown ? null :
            _lastActiveMainWindow is WorkspaceWindow { IsClosed: false } workspace ? workspace :
            _workspaceWindow is { IsClosed: false } ? _workspaceWindow : null;

    public bool IsHubOpen => !_isShuttingDown && _workspaceWindow is { IsClosed: false };

    public bool HasVisibleMainWindow => !_isShuttingDown && _mainWindows.Any(window =>
        window.AppWindow.IsVisible &&
        window.AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized });

    private void ObserveMainWindowVisibility(Window window)
    {
        _mainWindows.Add(window);
        window.AppWindow.Changed += OnMainWindowChanged;
        window.Closed += OnObservedMainWindowClosed;
        _callbacks.MainWindowVisibilityChanged?.Invoke(HasVisibleMainWindow);
    }

    private void OnMainWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!_isShuttingDown)
            _callbacks.MainWindowVisibilityChanged?.Invoke(HasVisibleMainWindow);
    }

    private void OnObservedMainWindowClosed(object sender, WindowEventArgs args)
    {
        if (sender is not Window window) return;
        window.AppWindow.Changed -= OnMainWindowChanged;
        window.Closed -= OnObservedMainWindowClosed;
        _mainWindows.Remove(window);
        if (!_isShuttingDown)
            _callbacks.MainWindowVisibilityChanged?.Invoke(HasVisibleMainWindow);
    }

    public bool IsChatVisible => ChatVisibilityPolicy.IsChatVisible(
        _isShuttingDown,
        _workspaceWindow is { IsChatVisible: true });

    public XamlRoot? DialogXamlRoot =>
        _isShuttingDown
            ? null
            : (ActiveHubWindow?.Content as FrameworkElement)?.XamlRoot
              ?? (_workspaceWindow?.Content as FrameworkElement)?.XamlRoot
              ?? (_keepAliveWindow?.Content as FrameworkElement)?.XamlRoot;

    public XamlRoot? RuntimeAnchorXamlRoot =>
        _isShuttingDown ? null : (_keepAliveWindow?.Content as FrameworkElement)?.XamlRoot;

    public ISessionEndingSignal SessionEnding => _sessionEnding;

    public XamlRoot? SetupXamlRoot =>
        _isShuttingDown ? null : (_setupWindow?.Content as FrameworkElement)?.XamlRoot;

    public bool CanNavigateHubBack() => ActiveHubWindow is WorkspaceWindow { CanGoBack: true };

    public void NavigateHubBack()
    {
        if (ActiveHubWindow is WorkspaceWindow workspace)
            workspace.NavigateBack();
    }

    public void InitializeRuntimeAnchor()
    {
        if (_keepAliveWindow is not null || _isShuttingDown)
        {
            return;
        }

        _keepAliveWindow = new Window
        {
            Content = new Grid(),
        };
        _sessionMonitor = new WinUIEx.Messaging.WindowMessageMonitor(_keepAliveWindow);
        // ENDSESSION_CLOSEAPP can mean app servicing or a system restart, so don't filter on LParam.
        _sessionMonitor.WindowMessageReceived += (_, args) =>
            _sessionEnding.ObserveWindowMessage(args.Message.MessageId, args.Message.WParam != 0);
        _callbacks.ApplyTheme(_keepAliveWindow);
        // This anchor is never activated. Hidden windows do not need shell switcher registration.
        _keepAliveWindow.AppWindow.MoveAndResize(
            new global::Windows.Graphics.RectInt32(-32000, -32000, 1, 1));
    }

    public void BeginShutdown() => _isShuttingDown = true;

    private bool _dashboardFailureVisible;

    public async Task ShowDashboardLaunchFailureAsync(Action? retry)
    {
        if (_isShuttingDown || _dashboardFailureVisible)
            return;
        var message = LocalizationHelper.GetString("Onboarding_DashboardLaunchFailed");
        _callbacks.GetAppNotificationService()?.Show(new AppNotification
        {
            Id = GatewayDashboardLauncher.FailureNotificationId,
            Title = LocalizationHelper.GetString("ChatDashboardButton.Content"),
            Message = message,
            Source = "connection",
            Severity = AppNotificationSeverity.Error,
            DedupeKey = GatewayDashboardLauncher.FailureNotificationId,
            ActionLabel = LocalizationHelper.GetString("HubWindow_NavigationViewItem_88.Content"),
            ActionRoute = "connection",
        });
        ShowHub("connection");
        _dashboardFailureVisible = true;
        for (var attempt = 0; DialogXamlRoot is null && !_isShuttingDown && attempt < 10; attempt++)
            await Task.Delay(50);
        if (DialogXamlRoot is not { } root)
        {
            _dashboardFailureVisible = false;
            return;
        }
        var retryRequested = false;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = LocalizationHelper.GetString("ChatDashboardButton.Content"),
                Content = message,
                PrimaryButtonText = retry is null ? "" : LocalizationHelper.GetString("Onboarding_Retry"),
                CloseButtonText = LocalizationHelper.GetString("ActivityCloseButton.Content"),
            };
            retryRequested = await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally { _dashboardFailureVisible = false; }
        if (retryRequested && !_isShuttingDown)
            retry?.Invoke();
    }

    public void ShowCanvas(CanvasWindowRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_isShuttingDown)
        {
            request.Dispatch(tag => ShowHub(tag));
        }
    }

    /// <summary>Shows the workspace and optionally navigates it before activation.</summary>
    public void ShowHub(string? navigateTo = null, bool activate = true)
    {
        var admission = ShowHubCoreAsync(navigateTo, activate);
        AsyncEventHandlerGuard.Run(async () => await admission,
            new AppLogger(), nameof(ShowHub));
    }

    public Task<bool> TryShowHubAsync(string navigateTo, string? chatSessionKey = null) =>
        ShowHubCoreAsync(navigateTo, activate: true, chatSessionKey, usePendingChatSession: false);

    /// <summary>Shows the native setup completion experience until it is closed or committed.</summary>
    public async Task ShowNativeSetupAsync(SetupNativeCompletion completion, CancellationToken ct)
    {
        var request = new SetupNativeNavigationRequest(completion);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (_isShuttingDown)
                throw new InvalidOperationException(ShuttingDownMessage);
            var active = _callbacks.GetGatewayRegistry()?.GetActive();
            if (active is null || active.Id != completion.Verification.GatewayId ||
                GatewayDashboardBinding.Capture(active) != completion.Verification.EndpointBinding)
                throw new SetupNativeOwnershipException();
            var manager = _callbacks.GetConnectionManager();
            var client = manager?.OperatorClient;
            if (client?.IsConnectedToGateway == true &&
                manager?.CurrentSnapshot.OperatorState == RoleConnectionState.Connected)
            {
                request.GetConnectedClient(_callbacks.GetGatewayRegistry(), manager);
                break;
            }
            await Task.Delay(100, ct);
        }
        ct.ThrowIfCancellationRequested();
        if (_isShuttingDown)
            throw new InvalidOperationException(ShuttingDownMessage);
        if (HubPageRegistry.GetNativeSetupDashboardPath(completion.Target.Destination) is { } dashboardPath)
        {
            var openDashboard = _callbacks.OpenSetupDashboard
                ?? throw new InvalidOperationException("The Gateway dashboard launcher is unavailable.");
            if (!await openDashboard(completion, dashboardPath, ct))
                throw new InvalidOperationException("The Gateway dashboard could not be opened.");
            return;
        }
        Window window;
        if (request.WorkspaceDestination is { } destination)
            ShowWorkspace(destination, activate: false, preserveCurrent: false, nativeRequest: request);
        if (_workspaceWindow is not { } workspace)
            throw new InvalidOperationException("The native window is unavailable.");
        await workspace.WaitForNativeSetupAsync(request, ct);
        window = workspace;
        ct.ThrowIfCancellationRequested();
        request.GetConnectedClient(_callbacks.GetGatewayRegistry(), _callbacks.GetConnectionManager());
        if (SetupDashboardLiveFacts.Capture(_callbacks.GetConnectionManager()) is { } facts &&
            !facts.Matches(completion.Verification))
            throw new SetupNativeOwnershipException();
        if (_isShuttingDown || window is WorkspaceWindow { IsClosed: true })
            throw new InvalidOperationException("The native window closed.");
        ct.ThrowIfCancellationRequested();
        _lastActiveMainWindow = window;
        window.Activate();
    }

    public Task ShowNativeSetupPreparingAsync(GatewayAiSetupCompletion proof,
        Func<CancellationToken, Task<SetupVerifiedNativeRoute>> verify, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_isShuttingDown) throw new InvalidOperationException("The application is shutting down.");
        if (_readyWindow is { IsClosed: false })
        {
            if (_readyProof is not null && _readyProof != proof)
                throw new InvalidOperationException("A different setup completion window is already open.");
            _readyObservation?.Dispose();
            _readyObservation = null;
        }
        _readyProof = proof;
        _readyVerification = verify;
        var created = _readyWindow is not { IsClosed: false };
        try
        {
            var ready = EnsureReadyWindow();
            ready.ShowPreparing();
            ready.Activate();
        }
        catch (Exception error) when (created && error is COMException or InvalidOperationException)
        {
            CloseUnpresentedReadyWindow();
            throw;
        }
        return Task.CompletedTask;
    }

    public IProgress<SetupLoadingStep>? NativeSetupProgress => _readyWindow?.Progress;

    public void ShowNativeSetupStartupProgress()
    {
        if (_isShuttingDown) return;
        var created = _readyWindow is not { IsClosed: false };
        try { EnsureReadyWindow().Activate(); }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        {
            Logger.Warn($"Early setup progress could not be shown ({error.GetType().Name}). Handoff will retry presentation.");
            if (created) CloseUnpresentedReadyWindow();
        }
    }

    // A completion window that never appeared cannot be closed by the user, yet it would hold the
    // Gateway file-policy write deferral (IsNativeSetupCompletionOpen) until the app exits.
    private void CloseUnpresentedReadyWindow()
    {
        if (_readyWindow is not { IsClosed: false } window) return;
        try { window.Close(); }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        {
            Logger.Warn($"Unpresented setup completion window could not be closed ({error.GetType().Name}).");
        }
    }

    public void FinishNativeLaunchPresentation()
    {
        if (_readyProof is null) _readyWindow?.Close();
    }

    public void FailNativeSetupStartupProgress()
    {
        if (_readyProof is null) _readyWindow?.ShowFailure();
    }

    public void SettleDeferredNativeSetupPresentation(SetupHandoffAcquisitionStatus status, Action retry)
    {
        if (_isShuttingDown) return;
        var action = SetupDeferredPresentationPolicy.Project(status,
            _readyWindow is { IsClosed: false } && _readyProof is null, _handoffPresentationOwnership.IsActive);
        if (action == SetupDeferredPresentation.CloseUnboundShell)
            _readyWindow?.Close();
        else if (action == SetupDeferredPresentation.OfferRetry)
            AsyncEventHandlerGuard.Run(() => ShowNativeSetupFailureAsync(SetupNativeLaunchFailure.Unavailable, retry),
                new AppLogger(), "Deferred setup recovery presentation");
    }

    public IDisposable BeginNativeSetupPresentation() => _handoffPresentationOwnership.Acquire();

    public void ShowSetupRestartProgress()
    {
        if (_isShuttingDown || _restartProgressWindow is not null) return;
        try
        {
            var passive = new OpenClaw.SetupEngine.UI.SetupLoadingWindow();
            _restartProgressWindow = passive;
            ObserveMainWindowVisibility(passive);
            passive.Closed += (_, _) =>
            {
                if (ReferenceEquals(_restartProgressWindow, passive)) _restartProgressWindow = null;
            };
            _callbacks.ApplyTheme(passive);
            passive.Activate();
        }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        {
            Logger.Warn($"Passive setup progress could not be shown ({error.GetType().Name}). Owned shutdown will continue.");
        }
    }

    public void ReportSetupShutdownProgress(SetupLoadingStep step) => _restartProgressWindow?.Report(step);

    private OpenClaw.SetupEngine.UI.SetupReadyWindow EnsureReadyWindow()
    {
        if (_readyWindow is { IsClosed: false } existing) return existing;
        var ready = new OpenClaw.SetupEngine.UI.SetupReadyWindow(
            ct => _readyVerification?.Invoke(ct) ??
                Task.FromException<SetupVerifiedNativeRoute>(new InvalidOperationException("No setup handoff has been admitted.")),
            ShowNativeSetupAsync,
            binding =>
            {
                _readyObservation?.Dispose();
                _readyObservation = new SetupReadyObservation(
                    _callbacks.GetConnectionManager() ?? throw new InvalidOperationException("The Gateway owner is unavailable."),
                    _callbacks.GetGatewayRegistry() ?? throw new InvalidOperationException("The Gateway registry is unavailable."),
                    _callbacks.GetLocalAiRuntime(), binding, () =>
                    {
                        _dispatcherQueue.TryEnqueue(() =>
                        {
                            if (ReferenceEquals(_readyObservation?.Binding, binding))
                                _readyWindow?.Invalidate();
                        });
                    });
                return _readyObservation;
            },
            () => _readyObservation?.RequireCurrent(),
            () =>
            {
                _readyWindow?.Close();
                ShowHub("connection");
            },
            gatewayId => _callbacks.GetGatewayRegistry()?.GetById(gatewayId),
            collectLogs: ShowSetupDiagnosticsAsync);
        _readyWindow = ready;
        Interlocked.Increment(ref _openReadyWindows);
        ObserveMainWindowVisibility(ready);
        ready.Closed += (_, _) =>
        {
            Interlocked.Decrement(ref _openReadyWindows);
            if (ReferenceEquals(_readyWindow, ready))
            {
                _readyObservation?.Dispose();
                _readyObservation = null;
                _readyWindow = null;
                _readyProof = null;
                _readyVerification = null;
            }
            NativeSetupCompletionClosed?.Invoke(this, EventArgs.Empty);
        };
        _callbacks.ApplyTheme(ready);
        return ready;
    }

    public Task ShowNativeSetupReadyAsync(SetupVerifiedNativeRoute route, CancellationToken ct) =>
        _readyWindow is { IsClosed: false } window
            ? window.ShowReadyAsync(route, ct)
            : Task.FromException(new InvalidOperationException("The setup completion window closed."));

    public void CommitNativeSetupReady()
    {
        _readyWindow?.CommitPresentation();
        if (_readyWindow?.IsReady != true) return;
        _nativeSetupFailureVersion++;
        _nativeSetupFailureDialog?.Hide();
    }

    public Task<SetupVerifiedNativeRoute> VerifyNativeSetupReadyAsync(CancellationToken ct) =>
        _readyWindow is { IsClosed: false } window
            ? window.VerifyAsync(ct)
            : Task.FromException<SetupVerifiedNativeRoute>(new InvalidOperationException("The setup completion window closed."));

    public async Task ShowNativeSetupFailureAsync(SetupNativeLaunchFailure failure, Action? retry)
    {
        if (failure == SetupNativeLaunchFailure.Invalid && _readyWindow?.IsReady == true) return;
        if (_nativeSetupFailureVisible && failure == SetupNativeLaunchFailure.Unavailable) return;
        var failureVersion = ++_nativeSetupFailureVersion;
        _readyWindow?.ShowFailure(failure == SetupNativeLaunchFailure.Unavailable ? retry : null);
        var title = LocalizationHelper.GetString("Onboarding_Ready_LaunchFailedTitle");
        var message = LocalizationHelper.GetString("Onboarding_Ready_Launch" + failure);
        _callbacks.GetAppNotificationService()?.Show(new AppNotification
        {
            Id = SetupNativeHandoffLauncher.FailureNotificationId,
            Title = title,
            Message = message,
            Severity = AppNotificationSeverity.Error,
            Source = "setup",
            DedupeKey = SetupNativeHandoffLauncher.FailureNotificationId,
            ActionRoute = "connection",
        });
        if (_nativeSetupFailureVisible)
        {
            _nativeSetupFailureDialog?.Hide();
            return;
        }
        _nativeSetupFailureVisible = true;
        var retryRequested = false;
        try
        {
            ShowHub("connection");
            for (var attempt = 0; DialogXamlRoot is null && !_isShuttingDown && attempt < 10; attempt++)
                await Task.Delay(50);
            if (DialogXamlRoot is not { } root)
            {
                Logger.Error("Native setup destination failed; the persistent notification is available in Connection.");
                return;
            }
            if (failureVersion != _nativeSetupFailureVersion) return;
            if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root)
                .Any(popup => popup.Child is ContentDialog))
            {
                // A root hosts one ContentDialog; the persistent notification already reports the failure.
                Logger.Warn("Native setup destination failed while another dialog is open; the persistent notification is available.");
                return;
            }
            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = title,
                Content = message,
                CloseButtonText = LocalizationHelper.GetString("Onboarding_Ready_Close"),
                PrimaryButtonText = failure == SetupNativeLaunchFailure.Unavailable && retry is not null
                    ? LocalizationHelper.GetString("Onboarding_Ready_Retry") : "",
            };
            _nativeSetupFailureDialog = dialog;
            retryRequested = await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally
        {
            _nativeSetupFailureDialog = null;
            _nativeSetupFailureVisible = false;
        }
        if (retryRequested && failureVersion == _nativeSetupFailureVersion && !_isShuttingDown)
            retry?.Invoke();
    }

    private Task<bool> ShowHubCoreAsync(
        string? navigateTo, bool activate, string? chatSessionKey = null, bool usePendingChatSession = true)
    {
        if (_isShuttingDown)
        {
            return Task.FromResult(false);
        }

        return WorkspaceNavigation.DispatchAsync(navigateTo, destination =>
        {
            if (_callbacks.RequiresSetup())
            {
                AsyncEventHandlerGuard.Run(
                    ShowOnboardingAsync,
                    new AppLogger(),
                    nameof(ShowOnboardingAsync));
                return Task.FromResult(false);
            }

            return Task.FromResult(ShowWorkspace(destination, activate, preserveCurrent: navigateTo is null or "hub",
                chatSessionKey: chatSessionKey, usePendingChatSession: usePendingChatSession));
        }, tag => Task.FromResult(ShowWorkspace(
            WorkspaceDestination.Settings("settings"), activate, preserveCurrent: false, settingsTag: tag)),
            path => ((IAppCommands)Application.Current).TryOpenDashboardAsync(path));
    }

    private bool ShowWorkspace(
        WorkspaceDestination destination, bool activate, bool preserveCurrent,
        SetupNativeNavigationRequest? nativeRequest = null, string? settingsTag = null,
        string? chatSessionKey = null, bool usePendingChatSession = true)
    {
        if (_workspaceWindow is null || _workspaceWindow.IsClosed)
        {
            if (_callbacks.GetAppState() is not { } state ||
                _callbacks.GetAppNotificationService() is not { } notifications)
            {
                Logger.Warn("[WindowManager] Workspace cannot open before application services are ready.");
                return false;
            }

            _workspaceWindow = new WorkspaceWindow(state, notifications, ShowConnectionStatus);
            ObserveMainWindowVisibility(_workspaceWindow);
            _callbacks.ApplyTheme(_workspaceWindow);
            _workspaceWindow.SettingsSaved += OnWorkspaceSettingsSaved;
            _workspaceWindow.Closed += OnWorkspaceClosed;
            _workspaceWindow.Activated += OnMainWindowActivated;
        }

        var admitted = false;
        if (nativeRequest is not null)
        {
            nativeRequest.RequireWorkspaceDestination(destination);
            _workspaceWindow.NavigateNativeSetup(nativeRequest);
        }
        else if (settingsTag is not null)
        {
            admitted = _workspaceWindow.TryOpenSettings(settingsTag);
        }
        else if (!preserveCurrent)
        {
            if (destination.Page == WorkspacePageId.Home)
            {
                var sessionKey = chatSessionKey ?? (usePendingChatSession ? _callbacks.GetPendingChatSessionKey() : null);
                if (sessionKey is { Length: > 0 })
                    destination = destination with { SessionKey = sessionKey };
            }
            admitted = _workspaceWindow.TryNavigate(destination);
        }
        if (_workspaceWindow.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter &&
            presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized)
            presenter.Restore(activate);
        if (activate)
        {
            _lastActiveMainWindow = _workspaceWindow;
            _workspaceWindow.Activate();
            if (!SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(_workspaceWindow)))
                Logger.Warn("Windows declined the Workspace foreground activation request.");
        }
        else
            _workspaceWindow.AppWindow.Show(activateWindow: false);
        return admitted;
    }

    private void OnWorkspaceSettingsSaved(object? sender, EventArgs e) => _callbacks.SettingsSaved(sender, e);

    private void OnWorkspaceClosed(object sender, WindowEventArgs args)
    {
        if (sender is WorkspaceWindow workspace)
        {
            workspace.Closed -= OnWorkspaceClosed;
            workspace.Activated -= OnMainWindowActivated;
            workspace.SettingsSaved -= OnWorkspaceSettingsSaved;
        }
        if (ReferenceEquals(sender, _lastActiveMainWindow))
            _lastActiveMainWindow = null;
        if (ReferenceEquals(sender, _workspaceWindow))
        {
            _workspaceWindow = null;
            ResetNavigationScope();
        }
    }

    private void OnMainWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated && sender is Window window)
            _lastActiveMainWindow = window;
    }

    private void ResetNavigationScope()
    {
        try
        {
            _callbacks.GetPageActivator()?.Reset();
        }
        catch (Exception ex)
        {
            Logger.Warn($"[WindowManager] Navigation scope reset on hub close failed: {ex.Message}");
        }
    }

    public void ShowConnectionStatus()
    {
        if (_isShuttingDown)
        {
            return;
        }

        if (_connectionStatusWindow is { IsClosed: false })
        {
            if (_connectionStatusWindow.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter &&
                presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized)
                presenter.Restore();
            _connectionStatusWindow.Activate();
            return;
        }

        var registry = _callbacks.GetGatewayRegistry();
        var manager = _callbacks.GetConnectionManager();
        if (registry is null || manager is null)
        {
            return;
        }

        _connectionStatusWindow = new ConnectionStatusWindow(
            manager.Diagnostics,
            registry,
            manager);
        _connectionStatusWindow.Closed += OnConnectionStatusClosed;
        _callbacks.ApplyTheme(_connectionStatusWindow);
        if (ActiveHubWindow is { } owner)
        {
            var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
                owner.AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest).WorkArea;
            var size = _connectionStatusWindow.AppWindow.Size;
            size.Width = Math.Min(size.Width, Math.Max(1, area.Width - 32));
            size.Height = Math.Min(size.Height, Math.Max(1, area.Height - 32));
            _connectionStatusWindow.AppWindow.MoveAndResize(new global::Windows.Graphics.RectInt32(
                Math.Max(area.X, area.X + area.Width - size.Width - 16),
                Math.Clamp(owner.AppWindow.Position.Y + 48, area.Y, Math.Max(area.Y, area.Y + area.Height - size.Height)),
                size.Width, size.Height));
        }
        _connectionStatusWindow.Activate();
    }

    private void OnConnectionStatusClosed(object sender, WindowEventArgs args)
    {
        if (sender is not ConnectionStatusWindow window)
        {
            return;
        }

        window.Closed -= OnConnectionStatusClosed;
        if (ReferenceEquals(_connectionStatusWindow, window))
        {
            _connectionStatusWindow = null;
        }
    }

    /// <summary>Shows onboarding and starts at its initial Gateway setup milestone.</summary>
    public async Task ShowOnboardingAsync()
    {
        await EnsureSetupWindowAsync(
            startAtGatewayInstalledMilestone: false,
            localAiRecoveryTarget: null);
    }

    /// <summary>Shows Local AI setup for the active Gateway selection.</summary>
    public async Task ShowLocalAiSetupAsync()
    {
        if (_callbacks.GetGatewayRegistry()?.GetActive() is
            { NativePackageFamilyName: not null,
              NativeRuntimeContract: OpenClaw.Connection.NativeGateway.NativeGatewayPackageClient.IsolatedContract } native)
        {
            var (window, created) = await EnsureSetupWindowAsync(
                startAtGatewayInstalledMilestone: true, localAiRecoveryTarget: null);
            if (created && window is { IsClosed: false })
                window.TryNavigateToExistingNativeLocalAi(native);
            return;
        }
        if (_callbacks.GetLocalAiGatewayLifecycle?.Invoke()?.HasNativeBinding == true)
        {
            Logger.Warn("Local AI WSL recovery is blocked by retained native Gateway ownership");
            _callbacks.GetAppNotificationService()?.Show(new AppNotification
            {
                Id = $"local-ai-native-owner-{Guid.NewGuid():N}",
                Title = "Local AI setup needs attention",
                Message = "Reconnect the original native Gateway, stop Local AI and release its Gateway ownership before repairing it for WSL.",
                Severity = AppNotificationSeverity.Warning,
                Source = "local-ai",
                ActionRoute = "local-ai",
                DedupeKey = "local-ai-native-owner",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            ShowHub("local-ai");
            return;
        }
        var resolution = await ResolveLocalAiSetupRouteAsync(allowTailscaleServe: true);
        if (resolution.Route == LocalAiSetupRoute.Provision &&
            _callbacks.GetGatewayRegistry()?.GetActive() is not null)
        {
            // Provision means no app-managed Gateway exists, so the active Gateway (remote or
            // user-managed) cannot host Local AI. Explain instead of silently opening onboarding.
            Logger.Info("Local AI setup requires an app-managed gateway; the active gateway is not one");
            _callbacks.GetAppNotificationService()?.Show(new AppNotification
            {
                Id = $"local-ai-unmanaged-gateway-{Guid.NewGuid():N}",
                Title = LocalizationHelper.GetString("LocalAiPage_UnmanagedGateway_Title"),
                Message = LocalizationHelper.GetString("LocalAiPage_UnmanagedGateway_Message"),
                // Only Warning/Error render as a banner; Informational would be invisible here.
                Severity = AppNotificationSeverity.Warning,
                Source = "local-ai",
                ActionLabel = LocalizationHelper.GetString("HubWindow_NavigationViewItem_88.Content"),
                ActionRoute = "connection",
                DedupeKey = "local-ai-unmanaged-gateway",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            ShowHub("connection");
            return;
        }
        if (resolution.Route == LocalAiSetupRoute.Provision)
        {
            Logger.Info("Local AI recovery requires an existing app-managed gateway; opening full setup");
            await ShowOnboardingAsync();
            return;
        }
        if (resolution.Route == LocalAiSetupRoute.Blocked ||
            resolution.RecoveryTarget is null)
        {
            Logger.Warn("Local AI setup could not safely identify one existing app-managed gateway");
            _callbacks.GetAppNotificationService()?.Show(new AppNotification
            {
                Id = $"local-ai-setup-owner-{Guid.NewGuid():N}",
                Title = "Local AI setup needs attention",
                Message = "OpenClaw could not safely identify the managed WSL gateway. Review Connection settings before retrying setup.",
                Severity = AppNotificationSeverity.Warning,
                Source = "local-ai",
                DedupeKey = "local-ai-setup-owner",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            ShowHub("connection");
            return;
        }

        await ShowLocalAiSetupRecoveryAsync(resolution.RecoveryTarget);
    }

    private async Task<LocalAiSetupResolution> ResolveLocalAiSetupRouteAsync(bool allowTailscaleServe)
    {
        try
        {
            return await new LocalAiSetupRouteResolver(_callbacks.GetGatewayRegistry,
                AppIdentity.ResolveRoamingDataDirectory(), AppIdentity.ResolveSetupLocalDataDirectory(),
                AppIdentity.SetupDistroName, allowTailscaleServe: allowTailscaleServe).ResolveAsync();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Local AI recovery gateway inspection failed: {ex.Message}");
            return new(LocalAiSetupRoute.Blocked);
        }
    }

    private ISetupLocalAiHost CreateLocalAiSetupHost() => new SetupLocalAiHost(
        () => ResolveLocalAiSetupRouteAsync(allowTailscaleServe: false), _callbacks.GetGatewayRegistry, _callbacks.GetLocalAiRuntime,
        ct => new LocalAiManifestStore(new(AppIdentity.ResolveSetupLocalDataDirectory())).LoadAsync(ct),
        LocalAiInstallationObservation.InspectAsync,
        ct => Task.Run(() => new OpenClaw.Shared.Inference.CudaHostHardwareProbe().Probe(), ct).WaitAsync(ct),
        () => new LocalAiGatewayProviderCoordinator(new WslExeCommandRunner(new AppLogger()),
            new LocalAiGatewayDistroResolver(_callbacks.GetGatewayRegistry()), new AppLogger(),
            LocalizationHelper.GetString),
          ReconcileSetupConnectionAsync, NotifySetupRegistryRecovery,
          _callbacks.GetLocalAiGatewayLifecycle?.Invoke());

    private async Task ReconcileSetupConnectionAsync(GatewayRecord? before, GatewayRecord? after)
    {
        var manager = _callbacks.GetConnectionManager();
        if (manager is null) return;
        var snapshot = manager.CurrentSnapshot;
        var currentRegistry = _callbacks.GetGatewayRegistry();
        var currentActive = currentRegistry?.GetActive();
        if (snapshot.GatewayId is null || before is null ||
            snapshot.GatewayId != before.Id || snapshot.GatewayUrl != before.Url ||
            (currentActive is null) != (after is null) ||
            currentActive is not null && after is not null &&
            (currentActive with { LastConnected = null }) != (after with { LastConnected = null }))
            return;
        var reset = after is null ||
            (before with { LastConnected = null }) != (after with { LastConnected = null }) ||
            snapshot.GatewayId != after.Id;
        if (!reset && after is not null && manager.OperatorClient?.AuthenticatedSigningDeviceId is { } signing &&
            currentRegistry is { } registry)
        {
            var path = registry.GetIdentityDirectory(after.Id);
            try { SetupCompletionAuthority.RequirePersistedIdentity(path, SetupCompletionAuthority.CaptureIdentity(path, signing)); }
            catch (SetupNativeOwnershipException) { reset = true; }
        }
        if (reset) await manager.DisconnectIfCurrentAsync(snapshot);
    }

    private void NotifySetupRegistryRecovery()
    {
        Logger.Error("Setup registry settlement needs attention. Reopen the app to reload saved gateways; unsaved changes were not committed.");
        _dispatcherQueue.TryEnqueue(() => _callbacks.GetAppNotificationService()?.Show(new AppNotification
        {
            Id = "setup-registry-recovery",
            Title = LocalizationHelper.GetString("Onboarding_RegistryRecovery_Title"),
            Message = LocalizationHelper.GetString("Onboarding_RegistryRecovery_Message"),
            Severity = AppNotificationSeverity.Error, Source = "setup", ActionRoute = "connection",
        }));
    }

    private async Task ShowLocalAiSetupRecoveryAsync(LocalAiRecoveryTarget target)
    {
        var (setupWindow, created) = await EnsureSetupWindowAsync(
            startAtGatewayInstalledMilestone: false,
            localAiRecoveryTarget: target);
        if (!_isShuttingDown && !created && setupWindow is { IsClosed: false })
        {
            Logger.Info("Setup window already open; leaving current setup page visible to avoid interrupting active setup");
        }
    }

    /// <summary>Shows onboarding at the Gateway-installed milestone.</summary>
    public async Task ShowGatewayWizardAsync()
    {
        var (setupWindow, created) = await EnsureSetupWindowAsync(
            startAtGatewayInstalledMilestone: true,
            localAiRecoveryTarget: null);
        if (!_isShuttingDown && !created && setupWindow is { IsClosed: false })
        {
            if (setupWindow.TryNavigateToGatewayInstalledMilestone())
            {
                Logger.Info("Setup window already open; switched to direct OpenClaw onboard handoff");
            }
            else
            {
                Logger.Info("Setup window already open; leaving current setup page visible to avoid interrupting active setup");
            }
        }
    }

    private void NotifyIncompleteNativeConnection()
    {
        if (!_dispatcherQueue.TryEnqueue(() =>
        {
            _callbacks.GetAppNotificationService()?.Show(new AppNotification
            {
                Title = LocalizationHelper.GetString("Onboarding_NativeConnection_Title"),
                Message = LocalizationHelper.GetString("Onboarding_NativeConnection_Failed"),
                Severity = AppNotificationSeverity.Error,
                Source = "connection",
                DedupeKey = "native-setup-incomplete-commit",
                Persistence = AppNotificationPersistence.Persistent
            });
            if (!_isShuttingDown)
                ShowHub("connection");
        }))
            Logger.Error("Native setup connection needs attention, but its notification could not be dispatched.");
    }

    /// <summary>
    /// The app holds a shared lease on the WSL setup target while it runs normally. Any
    /// in-process setup window takes that target exclusively, so the lease is released for as
    /// long as a setup window exists and reacquired when it closes.
    /// </summary>
    private void SuspendSetupTargetLease()
    {
        if (_setupTargetLeaseSuspended)
            return;
        _setupTargetLeaseSuspended = true;
        _callbacks.SuspendSetupTargetLease?.Invoke();
    }

    private void ResumeSetupTargetLease()
    {
        if (!_setupTargetLeaseSuspended)
            return;
        _setupTargetLeaseSuspended = false;
        _callbacks.ResumeSetupTargetLease?.Invoke();
    }

    private async Task<(SetupWindow? Window, bool Created)> EnsureSetupWindowAsync(
        bool startAtGatewayInstalledMilestone,
        LocalAiRecoveryTarget? localAiRecoveryTarget)
    {
        if (_isShuttingDown || _callbacks.GetSettings() is null)
        {
            return (null, false);
        }

        while (_setupWindow is not null)
        {
            var existingSetupWindow = _setupWindow;
            await existingSetupWindow.WaitForInitialContentReadyAsync();
            if (_isShuttingDown)
            {
                return (null, false);
            }

            if (!existingSetupWindow.IsClosed)
            {
                if (ReferenceEquals(_setupWindow, existingSetupWindow))
                {
                    existingSetupWindow.BringToFrontForSetupLaunch();
                }
                return (existingSetupWindow, false);
            }

            await existingSetupWindow.CleanupCompleted;
            if (ReferenceEquals(_setupWindow, existingSetupWindow))
            {
                _setupWindow = null;
            }

            if (_isShuttingDown)
            {
                return (null, false);
            }
        }

        if (_isShuttingDown)
        {
            return (null, false);
        }

        // Setup takes the shared target exclusively for its run, so this process must not keep
        // the shared lease while a setup window exists.
        SuspendSetupTargetLease();
        SetupWindow? setupWindow = null;
        try
        {
            var settingsWriter = new SetupSettingsWriter(_callbacks.GetSettingsStore?.Invoke()
                ?? throw new InvalidOperationException("The settings owner is unavailable. Reopen the app before setup."));
            setupWindow = new SetupWindow(
                startAtGatewayInstalledMilestone: startAtGatewayInstalledMilestone,
                startAtLocalAiRecoveryReview: localAiRecoveryTarget is not null,
                dataDir: AppIdentity.ResolveRoamingDataDirectory(),
                localDataDir: AppIdentity.ResolveSetupLocalDataDirectory(),
                distroNameOverride: AppIdentity.SetupDistroName,
                gatewayPortOverride: AppIdentity.SetupGatewayPort,
                localAiRecoveryGatewayId: localAiRecoveryTarget?.GatewayId,
                localAiRecoveryDistroName: localAiRecoveryTarget?.DistroName,
                localAiRecoveryGatewayPort: localAiRecoveryTarget?.GatewayPort,
                localAiRecoveryModelId: localAiRecoveryTarget?.ModelCatalogId,
                localAiRecoveryRequestedPort: localAiRecoveryTarget?.RequestedLocalAiPort,
                localAiHost: CreateLocalAiSetupHost(),
                connectionManager: _callbacks.GetConnectionManager(),
                publishNativeCompletion: _callbacks.PublishNativeCompletion,
                publishNativePreparation: _callbacks.PublishNativePreparation,
                applyNativeStartup: _callbacks.ApplyNativeStartup,
                startupRegistrationAllowed: !AppIdentity.IsIsolated,
                persistChoices: (config, startup, onlyStartup) =>
                {
                    settingsWriter.Apply(config.CreatePatch(startup, onlyStartup),
                        onlyStartup ? null : config.SystemRunPreset,
                        initializationOnly: !config.SystemRunPresetIsExplicit);
                    if (!onlyStartup) config.SystemRunPresetIsExplicit = false;
                },
                nativeConnectionHost: _callbacks.GetGatewayDirectConnectService() is { } directConnect &&
                    _callbacks.GetGatewayRegistry() is { } registry
                    ? new SetupNativeConnectionHost(directConnect, registry, new AppLogger(), NotifyIncompleteNativeConnection)
                    : null,
                collectLogs: ShowSetupDiagnosticsAsync,
                commandLineArgs: SetupWindowArgumentProjection.Project(
                    _callbacks.GetStartupArgs(),
                    _callbacks.IsDeepLinkArg,
                    Environment.ProcessId))
            {
                Title = AppIdentity.DecorateWindowTitle("OpenClaw Setup"),
            };
            _setupWindow = setupWindow;
            ObserveMainWindowVisibility(setupWindow);
            _callbacks.ApplyTheme(setupWindow);
            setupWindow.AdvancedSetupRequested += _callbacks.AdvancedSetupRequested;
            setupWindow.SetupCompleted += _callbacks.SetupCompleted;
            setupWindow.Closed += OnSetupClosed;
            await setupWindow.WaitForInitialContentReadyAsync();
            if (!_isShuttingDown && ReferenceEquals(_setupWindow, setupWindow) && !setupWindow.IsClosed)
            {
                setupWindow.BringToFrontForSetupLaunch();
                Logger.Info("Opened tray-hosted setup window");
            }

            return (setupWindow, true);
        }
        catch (Exception ex)
        {
            if (setupWindow is not null)
            {
                setupWindow.AdvancedSetupRequested -= _callbacks.AdvancedSetupRequested;
                setupWindow.SetupCompleted -= _callbacks.SetupCompleted;
                setupWindow.Closed -= OnSetupClosed;
                try
                {
                    if (!setupWindow.IsClosed)
                    {
                        setupWindow.Close();
                    }
                    await setupWindow.CleanupCompleted;
                }
                catch (Exception cleanupException)
                {
                    Logger.Warn($"Failed to clean up setup window after open failure: {cleanupException.Message}");
                }
                finally
                {
                    if (ReferenceEquals(_setupWindow, setupWindow))
                    {
                        _setupWindow = null;
                    }
                }
            }

            ResumeSetupTargetLease();
            Logger.Error($"Failed to open setup window: {ex}");
            return (null, false);
        }
    }

    private async Task ShowSetupDiagnosticsAsync(FrameworkElement page)
    {
        if (_isShuttingDown || page.XamlRoot is not { } root)
            throw new InvalidOperationException("The setup diagnostics window is unavailable.");
        var app = (App)Application.Current;
        var state = app.BuildCommandCenterState();
        var events = app.GetConnectionDiagnosticEvents().ToArray();
        var bundle = await Task.Run(() => DiagnosticsBundleBuilder.Build(state, events));
        if (_isShuttingDown || !page.IsLoaded || !ReferenceEquals(page.XamlRoot, root))
            throw new InvalidOperationException("The setup diagnostics window has closed.");
        var dialog = new DiagnosticsBundleDialog
        {
            XamlRoot = root,
            Title = LocalizationHelper.GetString("DiagnosticsBundleDialog_DiagnosticsBundle.Title"),
        };
        dialog.Configure(bundle,
            LocalizationHelper.GetString("DiagnosticsBundleDialog_ReviewBeforeSharingMessage.Text"),
            $"openclaw-setup-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
            ResolveWindowHandle);
        await dialog.ShowAsync();

        IntPtr ResolveWindowHandle()
        {
            if (!page.IsLoaded || _isShuttingDown) return IntPtr.Zero;
            if (_setupWindow is { IsClosed: false } setup && ReferenceEquals((setup.Content as FrameworkElement)?.XamlRoot, root))
                return WinRT.Interop.WindowNative.GetWindowHandle(setup);
            if (_readyWindow is { IsClosed: false } ready && ReferenceEquals((ready.Content as FrameworkElement)?.XamlRoot, root))
                return WinRT.Interop.WindowNative.GetWindowHandle(ready);
            return IntPtr.Zero;
        }
    }

    private void OnSetupClosed(object sender, WindowEventArgs args)
    {
        if (sender is not SetupWindow setupWindow)
        {
            return;
        }

        setupWindow.AdvancedSetupRequested -= _callbacks.AdvancedSetupRequested;
        setupWindow.SetupCompleted -= _callbacks.SetupCompleted;
        setupWindow.Closed -= OnSetupClosed;
        AsyncEventHandlerGuard.Run(
            () => CompleteSetupCloseAsync(setupWindow),
            new AppLogger(),
            nameof(OnSetupClosed));
    }

    private async Task CompleteSetupCloseAsync(SetupWindow setupWindow)
    {
        await setupWindow.CleanupCompleted;
        if (ReferenceEquals(_setupWindow, setupWindow))
        {
            _setupWindow = null;
        }

        if (_setupWindow is null)
        {
            // The setup window released the exclusive target lock with its own cleanup, so the
            // app can hold the shared lease again.
            ResumeSetupTargetLease();
        }

        var registry = _callbacks.GetGatewayRegistry();
        if (registry is null)
            return;
        var before = registry.GetActive();
        // The file lease can wait up to its own bound. Keep that wait off the UI thread.
        // Registry change handlers marshal themselves back to the dispatcher.
        var adoption = await Task.Run(() => registry.TryAdoptExternalSnapshot());
        if (adoption == ExternalSnapshotAdoption.UnsavedEdits)
        {
            Logger.Warn("Gateway list was not refreshed after setup closed because this session has unsaved Gateway edits.");
            NotifySetupRegistryRecovery();
            return;
        }

        if (adoption != ExternalSnapshotAdoption.Adopted)
        {
            Logger.Warn("Gateway list was not refreshed after setup closed because the saved list could not be read.");
            return;
        }

        Logger.Info("Gateway list refreshed after setup closed.");
        await ReconcileSetupConnectionAsync(before, registry.GetActive());
    }

    public void CloseSetup()
    {
        if (!_isShuttingDown)
        {
            _setupWindow?.Close();
        }
    }

    public void ApplyThemeToOpenWindows()
    {
        if (_isShuttingDown)
        {
            return;
        }

        _callbacks.ApplyTheme(_keepAliveWindow);
        _callbacks.ApplyTheme(_workspaceWindow);
        _callbacks.ApplyTheme(_connectionStatusWindow);
        _callbacks.ApplyTheme(_setupWindow);
        _callbacks.ApplyTheme(_readyWindow);
        _callbacks.ApplyTheme(_restartProgressWindow);
    }

    public void UpdateHubTitleBarStatus(
        GatewayConnectionSnapshot snapshot,
        ConnectionStatus status)
    {
        if (!_isShuttingDown)
        {
            _workspaceWindow?.UpdateConnectionStatus(snapshot, status);
        }
    }

    public void RefreshHubDiagnosticsNavigationVisibility()
    {
        if (!_isShuttingDown)
        {
            _workspaceWindow?.SettingsView?.RefreshDiagnosticsNavVisibility();
        }
    }

    public void SetPendingChatSessionKey(string? sessionKey)
    {
        if (!_isShuttingDown)
            _workspaceWindow?.ChatPage.QueueSession(sessionKey);
    }

    public void ShowWorkspaceChatAndStartVoice()
    {
        if (_isShuttingDown)
        {
            return;
        }

        ShowHub("chat");
        _workspaceWindow?.ChatPage.TriggerAutoStartVoice();
    }

    public IntPtr GetHubWindowHandle() =>
        ActiveHubWindow is { } window
            ? WinRT.Interop.WindowNative.GetWindowHandle(window)
            : IntPtr.Zero;

    public IntPtr GetOnboardingWindowHandle() =>
        !_isShuttingDown && _setupWindow is { IsClosed: false }
            ? WinRT.Interop.WindowNative.GetWindowHandle(_setupWindow)
            : IntPtr.Zero;

    /// <summary>Begins shutdown and closes every window owned by this manager.</summary>
    public Task CloseForShutdownAsync()
    {
        BeginShutdown();
        return _closeForShutdownTask ??= CloseOwnedWindowsAsync();
    }

    private async Task CloseOwnedWindowsAsync()
    {
        List<Exception>? failures = null;
        // Detach on the HWND thread before an awaited window cleanup can fail.
        _sessionMonitor?.Dispose();
        _sessionMonitor = null;

        if (_workspaceWindow is not null)
        {
            _workspaceWindow.Closed -= OnWorkspaceClosed;
            _workspaceWindow.Activated -= OnMainWindowActivated;
            TryClose("Workspace window", _workspaceWindow.Close, ref failures);
            _workspaceWindow = null;
        }

        var setupWindow = _setupWindow;
        _readyObservation?.Dispose();
        _readyObservation = null;
        var readyWindow = _readyWindow;
        TryClose("Ready window", () => readyWindow?.Close(), ref failures);
        if (readyWindow is { IsClosed: true })
            await readyWindow.CleanupCompleted;
        _readyWindow = null;
        if (setupWindow is not null)
        {
            setupWindow.AdvancedSetupRequested -= _callbacks.AdvancedSetupRequested;
            setupWindow.SetupCompleted -= _callbacks.SetupCompleted;
            setupWindow.Closed -= OnSetupClosed;
            if (!setupWindow.IsClosed)
            {
                try
                {
                    setupWindow.Close();
                }
                catch (Exception ex)
                {
                    (failures ??= []).Add(
                        new InvalidOperationException("Setup window shutdown failed.", ex));
                }
            }

            if (setupWindow.IsClosed)
            {
                try
                {
                    await setupWindow.CleanupCompleted;
                }
                catch (Exception ex)
                {
                    (failures ??= []).Add(
                        new InvalidOperationException("Setup window cleanup failed.", ex));
                }
            }

            if (ReferenceEquals(_setupWindow, setupWindow))
            {
                _setupWindow = null;
            }
        }

        if (_connectionStatusWindow is not null)
        {
            _connectionStatusWindow.Closed -= OnConnectionStatusClosed;
            TryClose("Connection status window", _connectionStatusWindow.Close, ref failures);
            _connectionStatusWindow = null;
        }

        _lastActiveMainWindow = null;
        TryClose("Runtime anchor window", () => _keepAliveWindow?.Close(), ref failures);
        _keepAliveWindow = null;
        TryClose("Setup restart progress", () => _restartProgressWindow?.Close(), ref failures);
        _restartProgressWindow = null;

        if (failures is { Count: > 0 })
        {
            throw new AggregateException("One or more owned windows failed to close.", failures);
        }

        Logger.Info("[WindowManager] Closed owned windows");
    }

    private static void TryClose(
        string surface,
        Action close,
        ref List<Exception>? failures)
    {
        try
        {
            close();
        }
        catch (Exception ex)
        {
            (failures ??= []).Add(
                new InvalidOperationException($"{surface} shutdown failed.", ex));
        }
    }
}
