using System.ComponentModel;
using System.Collections.Immutable;
using Microsoft.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OpenClaw.Connection;
using OpenClaw.SetupEngine;
using OpenClaw.Shared;
using OpenClawTray.Controls;
using OpenClawTray.Dialogs;
using OpenClawTray.Helpers;
using OpenClawTray.Pages;
using OpenClawTray.Presentation;
using OpenClawTray.Services;
using WinUIEx;

namespace OpenClawTray.Windows;

public sealed partial class WorkspaceWindow : WindowEx
{
    private static App CurrentApp => (App)Application.Current;
    // VK_OEM_COMMA; VirtualKey has no named member for it.
    private const global::Windows.System.VirtualKey SettingsShortcutKey = (global::Windows.System.VirtualKey)188;
    private const string SettingsShortcutText = "Ctrl+,";
    private const double SidebarMinContentWidth = 480;
    private const double SidebarMaxWidth = 480;
    private const int TitleBarActionsFadeMilliseconds = 150;
    // Matches ReopenPaneSlot's Height in WorkspaceWindow.xaml.
    private const double ReopenPaneSlotHeight = 56;
    private readonly WorkspacePaneAnimator _paneAnimator;
    // The open state an animated pane toggle is heading to; null when the pane is at rest.
    private bool? _paneTarget;
    private readonly AppState _state;
    private readonly Action _openTimeline;
    private readonly AppNotificationService _notifications;
    private readonly InboxFeed _inbox;
    private readonly WorkspaceIdentitySource _identity;
    private readonly WorkspaceSessionMenuController _sessionMenu;
    private OpenClawTray.Chat.ChatQuestionCoordinator? _questionCoordinator;
    private int _questionRefreshQueued;
    private readonly WorkspaceNavigationHistory _navigation = new();
    private readonly WorkspaceSessionOrder _sessionOrder = new();
    private readonly ChatPage _chat = new();
    // Side-panel state of the mounted chat, mirrored by the title-bar toggle and Expand buttons.
    private OpenClawTray.Chat.ChatConversationPanelState? _sidePanel;
    private readonly WorkspaceTitleRow _titleRow;
    private bool _titleRowLayoutQueued;
    private readonly GatewayStatusContent _gatewayStatusContent = new();
    private readonly Flyout _gatewayStatusFlyout = new() { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.TopEdgeAlignedLeft };
    private readonly FlyoutShowRequest _workspaceSearchShow;
    // Sidebar rows keyed by session key; SyncSessionItems keeps MenuItems in step with these.
    private readonly KeyedMenuRows _sessionItems = new(poolRetiredRows: true);
    private readonly Dictionary<NavigationViewItem, Action> _sessionActionVisibility = [];
    // Counts non-modifier key presses and pointer presses so a slow Archive does not take focus the user already moved.
    private int _userInputCount;
    private bool _updating;
    private bool _creatingSession;
    // Session switches commit sidebar/navigation state synchronously; the chat surface is
    // applied on one later low-priority dispatcher turn so the click paints first, and rapid
    // clicks coalesce onto the latest ChatPage.QueueSession value.
    private bool _chatApplyQueued;
    private bool _showingAgentCreation;
    private readonly ProfileAutoFillCoordinator _profileAutoFill = CurrentApp.ProfileAutoFill;
    private IOperatorGatewayClient? _refreshingClient;
    private readonly HubCommandExecutor _commandExecutor = new();
    private readonly HubSearchController _search;
    private readonly WorkspaceAgentSelection _agentSelection = new();
    // Settings lives in this window as a retained sibling of the chat section. Chat is only
    // collapsed while Settings is visible, so its control identity, draft and focus survive.
    private SettingsShellView? _settings;
    private SettingsShellView? _preparedSettings;
    private Microsoft.UI.Xaml.Controls.Control? _chatFocus;
    private string? _chatFocusSessionKey;

    /// <summary>Raised when a Settings page saved a user setting.</summary>
    internal event EventHandler? SettingsSaved;

    public bool IsClosed { get; private set; }
    internal bool IsChatVisible => !IsClosed && ChatVisibilityPolicy.IsWorkspaceChatVisible(
        IsClosed,
        AppWindow.IsVisible,
        AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter
            { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized },
        Destination.Page);
    internal string? SelectedAgentId => _agentSelection.AgentId;
    internal WorkspaceDestination Destination => _navigation.Current;
    internal ChatPage ChatPage => _chat;
    internal bool CanGoBack => (IsSettingsVisible && _settings?.HasOpenDashboard == true) || _navigation.CanGoBack;

    internal WorkspaceWindow(
        AppState state, AppNotificationService notifications, Action openTimeline)
    {
        InitializeComponent();
        _state = state;
        _paneAnimator = new WorkspacePaneAnimator(ApplyAnimatedPaneWidth);
        WorkspaceSearchFlyout.FlyoutPresenterStyle = SearchHost.CreatePresenterStyle();
        _search = new(CaptureSearch, new Presentation.Adapters.WinUIDispatcher(DispatcherQueue),
            category => Logger.Warn($"[Search] {category}"));
        _notifications = notifications;
        // App creates the feed with the notification service; a window-owned fallback would never unsubscribe.
        _inbox = CurrentApp.InboxFeed
            ?? throw new InvalidOperationException("The Inbox feed is created with the app notification service.");
        _openTimeline = openTimeline;
        _identity = new WorkspaceIdentitySource(UpdateOwnerIdentity,
            category => Logger.Warn(WorkspaceIdentitySource.DescribeUnavailable(category)));
        _profileAutoFill.ProfileChanged += OnProfileAutoFilled;
        _sessionMenu = new WorkspaceSessionMenuController(
            () => IsClosed ? null : CurrentApp.GatewayClient,
            key => _state.Sessions.FirstOrDefault(s => s.Key == key),
            () => _state.Sessions,
            () => Root.XamlRoot,
            () => WinRT.Interop.WindowNative.GetWindowHandle(this),
            ForkSessionAsync,
            LeaveSession,
            ShowInfo,
            ReportError,
            showArchiveUndo: ShowArchiveUndo,
            clearArchiveUndo: ClearArchiveUndo,
            archiveNotifications: _notifications);
        _gatewayStatusFlyout.Content = _gatewayStatusContent;
        _workspaceSearchShow = new FlyoutShowRequest(WorkspaceSearchFlyout, OpenCommandCenter);
        var searchLabel = LocalizationHelper.GetString("TitleSearchBox.PlaceholderText");
        AutomationProperties.SetName(WorkspaceSearchButton, searchLabel);
        ToolTipService.SetToolTip(WorkspaceSearchButton, searchLabel);
        _gatewayStatusFlyout.Opening += (_, _) => _gatewayStatusContent.Initialize(
            () => _gatewayStatusFlyout.Hide(),
            () => OpenCompanion(CompanionPageId.Connection),
            () => ((IAppCommands)CurrentApp).Reconnect());
        Title = Text("Title");
        // The window keeps its localized name while the content shows the active session title.
        AutomationProperties.SetName(WorkspaceTitleBar, Title);
        this.SetWindowSize(1280, 860);
        ExtendsContentIntoTitleBar = true;
        this.SetIcon("Assets\\openclaw.ico");
        SetTitleBar(WorkspaceTitleBar);
        // The default Transparent brush is hit-testable and would take clicks meant for the side panel's
        // tabs under the bar; null paints nothing over Mica and lets those clicks through.
        WorkspaceTitleBar.Background = null;
        // Tall caption buttons share one row with the side panel's tabs and toggle, as in the web Control UI.
        AppWindow.TitleBar.PreferredHeightOption = Microsoft.UI.Windowing.TitleBarHeightOption.Tall;
        WorkspaceTitleBar.SizeChanged += (_, _) => QueueTitleRowLayout();
        _titleRow = new WorkspaceTitleRow(AppWindow, WorkspaceTitleBar, TitleBarRightActions, SessionDetailsToggleButton,
            SessionTitleHost, TitleBarPassthroughCanvas, SidePanelTabsPassthrough, QueueTitleRowLayout);
        // A joined side panel would cover the operation banner above chat, so the row is withdrawn while it shows.
        OperationInfo.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (_, _) => QueueTitleRowLayout());
        // TitleBar skips collapsed content when it builds drag regions and does not rebuild on visibility alone.
        SessionDetailsToggleButton.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => QueueTitleRowLayout());
        NewAgentLabel.Text = LocalizationHelper.GetString("AgentCreation_Title");
        AutomationProperties.SetName(NewAgentOption, NewAgentLabel.Text);
        // ComboBox temporarily removes its selected presentation while the popup is open.
        AssistantSelector.DropDownOpened += (_, _) => AssistantSelector.MinHeight = AssistantSelector.ActualHeight;
        AssistantSelector.DropDownClosed += (_, _) => AssistantSelector.ClearValue(FrameworkElement.MinHeightProperty);
        NavView.RegisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, (_, _) => UpdatePanePresentation());
        UpdatePanePresentation();
        HomeLabel.Text = Text("Home");
        AutomationProperties.SetName(HomeItem, Text("Home"));
        SetTitleBarLabel(SessionDetailsToggleButton, Text("SessionDetails"));
        TitleBarFooter.Layout = WorkspacePaneFooterLayout.TitleBar;
        ConfigureFooter(ChatFooter);
        ConfigureFooter(TitleBarFooter);
        _state.PropertyChanged += OnStateChanged;
        CurrentApp.ChatProviderChanged += OnChatProviderChanged;
        BindQuestionCoordinator();
        _inbox.Changed += OnNotificationsChanged;
        _chat.Loaded += (_, _) =>
        {
            if (Destination.Page == WorkspacePageId.Home) _chat.Initialize(this);
        };
        _chat.SessionSelected += OnChatSessionSelected;
        _chat.SessionPromoted += OnChatSessionPromoted;
        _chat.ConversationPanelsChanged += OnChatPanelsChanged;
        _chat.RenderedSessionChanged += QueueTitleRowLayout;
        _chat.ViewedChatChanged += SyncChatViewers;
        AppWindow.Changed += OnAppWindowChangedForChatViewers;
        Activated += OnActivatedForChatViewers;
        Closed += OnClosed;
        Root.Loaded += OnLoaded;
        // Additional mouse-button presses arrive as moves while another button is held.
        // Observe both routes even when a child control handles the event.
        var navigationPointerHandler = new Microsoft.UI.Xaml.Input.PointerEventHandler(OnNavigationPointerChanged);
        Root.AddHandler(UIElement.PointerPressedEvent, navigationPointerHandler, handledEventsToo: true);
        Root.AddHandler(UIElement.PointerMovedEvent, navigationPointerHandler, handledEventsToo: true);
        // Preview runs before a Button turns Enter into Click, so Click captures a count that includes its own key.
        // A modifier alone moves nothing, so pressing Ctrl or Shift keeps a pending Undo handoff.
        Root.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler((_, e) =>
        {
            if (!IsModifierKey(e.Key)) _userInputCount++;
        }), handledEventsToo: true);
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => _userInputCount++), handledEventsToo: true);
        // As in the web chat, any press outside a floating Details card closes it.
        Root.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler(OnSessionDetailsOutsidePressed), handledEventsToo: true);
        // The no-gateway accessibility fixture publishes its explicit roster before this window exists.
        RefreshSidebar(rosterUpdated:
            _state.AgentsListUnsupported ||
            (Environment.GetEnvironmentVariable("OPENCLAW_ACCESSIBILITY_TEST_SESSIONS") == "1"
            && Environment.GetEnvironmentVariable("OPENCLAW_TRAY_DATA_DIR") is { Length: > 0 }));
        WirePins();
        WireHomeTabs();
    }

    internal static string Text(string key) => LocalizationHelper.GetString($"WorkspaceShell_{key}");

    // Tells the Gateway which conversation is on screen (sessions.viewers.set), or which new chat before it
    // exists (sessions.newChat.shown), so it can load that chat's model when the chat is opened, focused or
    // shown again. ChatSessionViewers and ChatNewChatSignal own the timing rules and ChatVisibilityPolicy picks
    // the conversation; this window supplies its visibility, minimized state and page, re-syncs when
    // navigation commits a session, and reports its activation.
    private void SyncChatViewers()
    {
        CurrentApp.ChatSessionViewers?.Show(this, IsChatVisible
            ? ChatVisibilityPolicy.DeclaredChat(_chat.ShowsNativeConversation, _chat.RequestedSessionKey,
                _chat.ComposerChat, _chat.FindDraft, SelectedAgentId)
            : null);
        CurrentApp.ChatNewChatSignal?.Show(this, IsChatVisible
            ? ChatVisibilityPolicy.ReportedNewChat(_chat.ShowsNativeConversation, _chat.RequestedSessionKey,
                _chat.ComposerNewChat)
            : null);
    }

    private void OnAppWindowChangedForChatViewers(
        Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowChangedEventArgs args) =>
        SyncChatViewers();

    // Activation re-checks visibility. A window activated with its chat on screen also reports that the user
    // returned to that chat (sessions.viewers.focused, or a new chat reported again), so its model loads again.
    private void OnActivatedForChatViewers(object sender, WindowActivatedEventArgs args)
    {
        if (IsClosed) return;
        SyncChatViewers();
        if (args.WindowActivationState == WindowActivationState.Deactivated) return;
        CurrentApp.ChatSessionViewers?.Focus(this);
        CurrentApp.ChatNewChatSignal?.Focus(this);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RenderDestination();
        _ = RefreshAsync();
    }

    internal void Navigate(WorkspaceDestination destination, bool preserveConversation = true) =>
        TryNavigate(destination, preserveConversation);

    internal bool TryNavigate(WorkspaceDestination destination, bool preserveConversation = true)
    {
        if (IsClosed) return false;
        // Older or disconnected Gateways do not offer the helper; deep links and MCP report the refusal.
        if (destination.Page == WorkspacePageId.AskOpenClaw && !HelperAvailable()) return false;
        if (preserveConversation && destination is { Page: WorkspacePageId.Home, SessionKey: null })
            destination = _navigation.ChatDestination;
        if (_deferred.ShouldDefer(destination != Destination) && DeferWhileModalOpen(() => Navigate(destination, preserveConversation)))
            return false;
        _chat.RetainNativeSetupForDestination(destination);
        if (!_navigation.Navigate(destination))
        {
            // Re-rendering Settings is idempotent and also re-arms a deactivated section.
            if (destination.Page == WorkspacePageId.Settings)
            {
                if (Root.XamlRoot is not null) RenderDestination();
            }
            else if (ContentHost.Children.FirstOrDefault() is FrameworkElement current)
                SignalContentReady(current);
            return IsDestinationShown(destination);
        }
        if (Root.XamlRoot is not null)
            RenderDestination();
        return IsDestinationShown(destination);
    }

    private bool IsDestinationShown(WorkspaceDestination destination) =>
        !IsClosed && Root.XamlRoot is not null && Destination == destination &&
        (destination.Page == WorkspacePageId.Settings
            ? _settings?.IsSectionShown(destination.CompanionTag ?? "settings") == true
            : destination.Page == WorkspacePageId.Home
                ? ContentHost.Children.Contains(_chat)
                : destination.Page == WorkspacePageId.AskOpenClaw
                    ? IsAskOpenClawShown()
                    : ContentHost.Children.FirstOrDefault() is NotificationsPage);

    internal void OpenCompanion(CompanionPageId page, string? agentId = null) =>
        OpenSettings(WorkspaceNavigation.CompanionTag(page, agentId ?? SelectedAgentId ?? "main"));

    /// <summary>
    /// Shows a Settings section in this window. The section becomes one history entry; the visible
    /// chat's agent selection is never changed by Settings agent routes.
    /// </summary>
    internal void OpenSettings(string tag) => OpenSettings(tag, embedded: false);

    internal void OpenSettings(string tag, bool embedded) => TryOpenSettings(tag, embedded);

    internal bool TryOpenSettings(string tag, bool embedded = false)
    {
        if (IsClosed) return false;
        if (tag == "command-center")
        {
            OpenCommandCenter();
            return false;
        }
        return TryNavigate(WorkspaceDestination.Settings(
            WorkspaceNavigation.NormalizeSettingsTag(tag, _settings?.CurrentAgentId ?? SelectedAgentId ?? "main"), embedded));
    }

    /// <summary>The Settings view while it exists; null before Settings was first opened.</summary>
    internal SettingsShellView? SettingsView => _settings;
    internal bool IsSettingsVisible => !IsClosed && Destination.Page == WorkspacePageId.Settings;

    internal void OpenTimeline() => _openTimeline();

    /// <summary>
    /// Opens the search of the visible surface: the Settings flyout while Settings is shown,
    /// otherwise the main-screen flyout. Neither changes the page, conversation or draft.
    /// </summary>
    private bool _commandCenterPending;

    internal void OpenCommandCenter()
    {
        if (IsClosed) return;
        if (!Root.IsLoaded)
        {
            // A window opened by app.navigate has no loaded anchors yet; open once its tree is live.
            if (_commandCenterPending) return;
            _commandCenterPending = true;
            void Retry(object? s, RoutedEventArgs e)
            {
                Root.Loaded -= Retry;
                DispatcherQueue.TryEnqueue(() =>
                {
                    _commandCenterPending = false;
                    OpenCommandCenter();
                });
            }
            Root.Loaded += Retry;
            return;
        }
        if (OpenModalDialog() is { } dialog)
        {
            // Keep one request and open search after the dialog closes; navigation intents are not touched.
            // The second hop runs after the deferred navigation drain queued by the same Closed event,
            // so search opens on the surface navigation leaves visible.
            if (_commandCenterPending) return;
            _commandCenterPending = true;
            dialog.Closed += (_, _) => DispatcherQueue.TryEnqueue(() => DispatcherQueue.TryEnqueue(() =>
            {
                _commandCenterPending = false;
                OpenCommandCenter();
            }));
            return;
        }
        if (_workspaceSearchShow.DeferUntilClosed() || _settings?.DeferCommandSearchUntilClosed() == true)
            return;
        if (IsSettingsVisible && !Destination.Embedded)
        {
            if (_settings is { IsLoaded: true }) _settings.OpenCommandCenter();
            else if (_settings is not null && !_commandCenterPending)
            {
                // Settings was just created by navigation; open its search once it is live.
                _commandCenterPending = true;
                void SettingsLoaded(object? s, RoutedEventArgs e)
                {
                    _settings.Loaded -= SettingsLoaded;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        _commandCenterPending = false;
                        OpenCommandCenter();
                    });
                }
                _settings.Loaded += SettingsLoaded;
            }
            return;
        }
        var anchor = WorkspaceSearchButton.IsLoaded && NavView.IsPaneOpen
            ? (FrameworkElement)WorkspaceSearchButton
            : ReopenPaneButton;
        _workspaceSearchShow.ShowAt(anchor);
    }

    private HubSearchContext CaptureSearch()
    {
        var agent = IsSettingsVisible ? _settings!.CurrentAgentId : SelectedAgentId ?? "";
        var client = CurrentApp.GatewayClient;
        var items = HubCommandCatalog.BuildSearch(_state, agent, client?.GrantedOperatorScopes.Contains("operator.admin") == true);
        return new(client, agent, items,
            _state.Sessions.Select(session => session.Clone()).ToArray(), _state.SelfProfileRevision,
            _state.Status == ConnectionStatus.Connected);
    }

    private void OnWorkspaceSearchOpening(object sender, object e) =>
        WorkspaceSearchHost.Begin(_search, ExecuteSearch, () => WorkspaceSearchFlyout.Hide(), "WorkspaceSearchBox");

    private void OnWorkspaceSearchClosed(object sender, object e) => WorkspaceSearchHost.End();
    private void OnWorkspaceSearchOpened(object sender, object e) => WorkspaceSearchHost.FocusInput();

    private void ExecuteSearch(HubSearchTarget target) => _commandExecutor.Execute(target, destination =>
    {
        if (destination.Kind == HubSearchTargetKind.Session)
            SelectSession(destination.Value);
        else
        {
            OnSettingsWorkspaceRoute(destination.Value);
            if (destination.Focus is not null) _settings?.RevealSearchTarget(destination);
        }
    });

    internal void SelectSession(string sessionKey) =>
        Navigate(new(WorkspacePageId.Home, sessionKey));

    private void NavigateHome() =>
        Navigate(ResolveHomeDestination(), preserveConversation: false);

    private void OnChatSessionSelected(string sessionKey, string? previousSessionKey)
    {
        if (IsClosed)
            return;

        var navigated = _navigation.SelectChatSession(sessionKey, previousSessionKey);
        if (!navigated)
            return;

        var session = _state.Sessions.FirstOrDefault(session => session.Key == sessionKey)
            ?? new SessionInfo { Key = sessionKey };
        _agentSelection.Select(SessionDisplayResolver.Resolve(session).AgentId);
        RefreshSidebar();
        UpdateNavigationSelection();
        UpdateHistoryButtons();
        SyncChatViewers();
    }

    private void OnChatSessionPromoted(string draftKey, string sessionKey)
    {
        if (IsClosed)
            return;

        if (_navigation.Current.SessionKey == draftKey)
        {
            if (_navigation.PromoteSession(draftKey, sessionKey))
                RenderDestination();
        }
        else if (_navigation.PromoteSession(draftKey, sessionKey))
        {
            UpdateNavigationSelection();
            UpdateHistoryButtons();
        }

        // The created conversation can now be declared, even when it kept the draft's key.
        SyncChatViewers();
        _ = RefreshSessionsAfterDraftPromotionAsync();
    }

    private async Task RefreshSessionsAfterDraftPromotionAsync()
    {
        if (CurrentApp.GatewayClient is not { IsConnectedToGateway: true } client)
            return;

        try
        {
            await client.RequestSessionsAsync();
        }
        catch (Exception ex)
        {
            if (!IsClosed && ReferenceEquals(client, CurrentApp.GatewayClient))
                ReportError("refresh-sessions", ex);
        }
    }

    internal void NavigateNativeSetup(SetupNativeNavigationRequest request)
    {
        var destination = request.WorkspaceDestination
            ?? throw new SetupNativeOwnershipException();
        // A one-shot request never binds or initializes a surface underneath any shared-root dialog.
        // Only ordinary destination intent may survive until the dialog closes.
        if (OpenModalDialog() is not null)
        {
            if (destination != Destination) Navigate(destination);
            return;
        }
        _chat.BindNativeSetupRequest(request);
        Navigate(destination, preserveConversation: false);
        // An already selected session does not render again; apply the new verified binding too.
        if (Root.XamlRoot is not null)
            _chat.Initialize(this);
    }

    internal async Task WaitForNativeSetupAsync(SetupNativeNavigationRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        request.RequireWorkspaceDestination(Destination);
        await _chat.WaitForNativeSetupAsync(request, ct);
        ct.ThrowIfCancellationRequested();
        request.RequireWorkspaceDestination(Destination);
        if (IsClosed)
            throw new InvalidOperationException("The native window closed.");
    }

    internal async Task StartAgentChatAsync(WorkspaceAgent agent)
    {
        _chat.InvalidateNativeSetupForNavigation();
        _agentSelection.Select(agent.Id);
        RefreshSidebar();
        if (agent.LatestSessionKey is { } sessionKey)
            SelectSession(sessionKey);
        else
            await NewSessionAsync();
    }

    private void RenderDestination()
    {
        _chat.InvalidatePendingSessionNavigation();
        _chat.RetainNativeSetupForDestination(Destination);
        if (Destination.Page == WorkspacePageId.Settings)
        {
            RenderSettings();
            return;
        }
        LeaveSettings();
        if (Destination.Page == WorkspacePageId.Home && Destination.SessionKey is { } sessionKey)
        {
            if (_state.Sessions.Any(session => session.Key == sessionKey) && !IsListedByCurrentChatProvider(sessionKey))
                _chat.RestoreSession(sessionKey, listed: false);
            var session = _state.Sessions.FirstOrDefault(session => session.Key == sessionKey)
                ?? new SessionInfo { Key = sessionKey };
            _agentSelection.Select(SessionDisplayResolver.Resolve(session).AgentId);
            if (session.Unread)
                _ = _sessionMenu.AcknowledgeReadAsync(session);
            RefreshSidebar();
            // Queue before initialization so history restores the existing chat host's session.
            _chat.QueueSession(sessionKey);
            // Declare the destination now, as the web UI declares its route; the chat host renders it later.
            SyncChatViewers();
        }
        if (Destination.Page == WorkspacePageId.Home && ContentHost.Children.Contains(_chat))
        {
            QueueChatApply();
            UpdateNavigationSelection();
            UpdateHistoryButtons();
            UpdateTitleBarActions();
            return;
        }
        ContentHost.Children.Clear();
        var destination = Destination;
        if (destination.Page == WorkspacePageId.Home)
        {
            ContentHost.Children.Add(_chat);
        }
        else if (destination.Page == WorkspacePageId.AskOpenClaw)
        {
            ContentHost.Children.Add(EnsureAskHost());
        }
        else
        {
            var notifications = new NotificationsPage();
            notifications.Initialize(_inbox, InboxCommands(openPage: null));
            ContentHost.Children.Add(notifications);
        }

        UpdateNavigationSelection();
        UpdateHistoryButtons();
        UpdateTitleBarActions();
        if (ContentHost.Children.FirstOrDefault() is FrameworkElement content)
            SignalContentReady(content);
    }

    private void UpdateHistoryButtons()
    {
        var back = CanGoBack;
        var forward = _navigation.CanGoForward;
        BackButton.IsEnabled = back;
        ForwardButton.IsEnabled = forward;
        SettingsBackButton.IsEnabled = back;
        SettingsForwardButton.IsEnabled = forward;
    }

    private SettingsShellView EnsureSettings()
    {
        if (_settings is { } existing)
            return existing;
        var view = _preparedSettings ?? new SettingsShellView();
        _preparedSettings = null;
        view.AppModel = _state;
        view.NavigateRequested = tag => OpenSettings(tag);
        view.PageNavigationChanged = UpdateHistoryButtons;
        view.PageContentChanged = () => UpdateEmbeddedPageTopAllocation(view);
        view.WorkspaceRouteRequested = OnSettingsWorkspaceRoute;
        view.ExitRequested = ExitSettings;
        view.PruneRequested = PruneSettingsHistory;
        view.SearchController = _search;
        view.SearchNavigation = ExecuteSearch;
        view.CommandCenterRequested = OpenCommandCenter;
        view.SettingsSaved += OnSettingsViewSaved;
        view.BindAppNotifications(_notifications);
        if (CurrentApp.Settings is { } settings)
            view.ApplyNavPaneState(settings);
        view.BindToAppState();
        SettingsSection.Children.Insert(0, view);
        _settings = view;
        ConfigureFooter(view.Footer);
        return view;
    }

    private void OnSettingsViewSaved(object? sender, EventArgs e) => SettingsSaved?.Invoke(this, e);

    private void RenderSettings()
    {
        var view = EnsureSettings();
        _sidebarInvoked = false;
        if (SettingsSection.Visibility != Visibility.Visible)
        {
            _chatFocus = Root.XamlRoot is { } root
                ? Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) as Microsoft.UI.Xaml.Controls.Control
                : null;
            _chatFocusSessionKey = SessionKeyOf(_chatFocus);
            _chat.SuspendSurface();
            NavigationSection.Visibility = Visibility.Collapsed;
            SettingsSection.Visibility = Visibility.Visible;
            SettingsHistoryBar.Visibility = Visibility.Visible;
            HideFooterFlyouts();
            UpdateTitleBarActions();
        }
        ApplySettingsPresentation(view);
        UpdateNavigationSelection();
        UpdateHistoryButtons();
        var tag = Destination.CompanionTag ?? "settings";
        // SettingsShellView publishes the accessibility readiness signal once the page has settled.
        view.ShowSection(tag);
    }

    /// <summary>
    /// Leaves Settings without recreating chat: deactivates every Settings page and returns focus
    /// to the control that held it before Settings opened.
    /// </summary>
    private void LeaveSettings()
    {
        if (SettingsSection.Visibility != Visibility.Visible)
            return;
        // A deliberate click or key press on another sidebar row owns focus; only Back/Forward and
        // other non-row exits restore the control that opened Settings.
        var focus = WorkspaceDestination.SettingsExitFocus(_chatFocus,
            _sidebarInvoked ? SettingsExitCause.SidebarActivation : SettingsExitCause.History);
        _sidebarInvoked = false;
        _chatFocus = null;
        _settings?.Deactivate();
        _settings?.ContentOnly = false;
        _settings?.SetHostContentTopInset(0);
        SettingsSection.Margin = new Thickness(0);
        ContentHost.Visibility = Visibility.Visible;
        SettingsSection.Visibility = Visibility.Collapsed;
        SettingsHistoryBar.Visibility = Visibility.Collapsed;
        EmbeddedOperationInfo.IsOpen = false;
        NavigationSection.Visibility = Visibility.Visible;
        HideFooterFlyouts();
        UpdateTitleBarActions();
        if (focus is not null)
        {
            // A pooled session row can be rebound to another session while Settings is open (see
            // SyncSessionItems). Restore focus to a session row only if it still shows the same session.
            var focusSession = _chatFocusSessionKey;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!IsClosed && Destination.Page != WorkspacePageId.Settings && focus.IsLoaded &&
                    (SessionKeyOf(focus) is not { } current || current == focusSession))
                    focus.Focus(FocusState.Programmatic);
            });
        }
        _chatFocusSessionKey = null;
    }

    // Focus may sit on a descendant of the row (for example its presenter), so walk up the visual tree.
    private static string? SessionKeyOf(object? control)
    {
        for (var node = control as DependencyObject; node is not null; node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node))
            if (node is NavigationViewItem { Tag: WorkspaceSession session })
                return session.Key;
        return null;
    }

    private void OnSettingsWorkspaceRoute(string tag)
    {
        WorkspaceNavigation.Dispatch(tag, destination =>
        {
            if (destination.Page == WorkspacePageId.Home && destination.SessionKey is null &&
                CurrentApp.PendingChatSessionKey is { Length: > 0 } sessionKey)
                SelectSession(sessionKey);
            else
                Navigate(destination);
        }, OpenSettings, OpenDashboard);
    }

    /// <summary>
    /// Back to app: leaves full Settings for the app destination it was opened from, as one ordinary
    /// history entry. The retained chat host and draft are reused, a modal dialog defers the change,
    /// and focus returns to the control that opened Settings.
    /// </summary>
    private void ExitSettings()
    {
        if (!IsSettingsVisible || Destination.Embedded) return;
        // Resolve the target and its focus only when the exit actually runs, after any dialog closes.
        if (DeferWhileModalOpen(ExitSettings)) return;
        _sidebarInvoked = false;
        // Like Back/Forward, never return to a pinned Gateway page that is no longer available.
        if (!HelperAvailable())
            _navigation.PruneAskOpenClaw(ResolveHomeDestination());
        PruneUnavailableGatewayHistory();
        var destination = _navigation.AppDestination;
        Navigate(destination);
        // LeaveSettings restores chat focus. A rebuilt Notifications page or a pinned page beside the
        // sidebar has no saved control, so focus moves to the destination instead of a hidden button.
        if (destination.Page != WorkspacePageId.Home)
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => FocusAppDestination(destination));
    }

    private void FocusAppDestination(WorkspaceDestination destination)
    {
        if (IsClosed || Destination != destination) return;
        // The pin row is unfocusable while the main sidebar is hidden; the page itself is the fallback.
        if (destination.Embedded && TryFocus(NavView.SelectedItem as DependencyObject)) return;
        var page = destination.Embedded ? (DependencyObject)SettingsSection : ContentHost;
        TryFocus(Microsoft.UI.Xaml.Input.FocusManager.FindFirstFocusableElement(page));
    }

    private static bool TryFocus(DependencyObject? target) => target switch
    {
        Control control => control.Focus(FocusState.Programmatic),
        Microsoft.UI.Xaml.Documents.Hyperlink link => link.Focus(FocusState.Programmatic),
        _ => false,
    };

    // Bubbling KeyDown, so the focused control handles Escape first (PreviewKeyDown would steal it).
    private void OnRootKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != global::Windows.System.VirtualKey.Escape) return;
        var inDetails = IsInSessionDetails(e.OriginalSource as DependencyObject, orToggle: false);
        if (!e.Handled && _sidePanel?.SessionDetails.TryEscape(inDetails) == true)
        {
            e.Handled = true;
            // As on the web, an Escape close returns focus to the toggle.
            SessionDetailsToggleButton.Focus(FocusState.Programmatic);
            return;
        }
        if (!SettingsEscapePolicy.ExitsSettings(Destination, e.Handled, e.KeyStatus.WasKeyDown,
                overlayOpen: HasOpenOverlay(), focusInEditor: IsInEscapeOwningEditor(e.OriginalSource as DependencyObject)))
            return;
        e.Handled = true;
        ExitSettings();
    }

    private bool HasOpenOverlay() =>
        Root.XamlRoot is { } xamlRoot && Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot)
            .Any(popup => popup.Child is not ToolTip);

    private bool IsInEscapeOwningEditor(DependencyObject? source)
    {
        for (var element = source; element is not null; element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element))
        {
            if (element is TextBox or PasswordBox or RichEditBox or AutoSuggestBox or ComboBox or NumberBox)
                return true;
            if (ReferenceEquals(element, Root))
                return false;
        }
        return false;
    }

    private bool IsInSessionDetails(DependencyObject? source, bool orToggle)
    {
        for (var element = source; element is not null; element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element))
        {
            if ((orToggle && ReferenceEquals(element, SessionDetailsToggleButton)) ||
                AutomationProperties.GetAutomationId(element) == OpenClawTray.Chat.ReactorChatSessionDetails.PaneAutomationId)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Drops unavailable Settings sections from the single history. A pruned current section is
    /// replaced by <paramref name="fallbackTag"/> without a history entry and rendered.
    /// </summary>
    private void PruneSettingsHistory(Func<string, bool> shouldRemove, string? fallbackTag)
    {
        if (IsClosed) return;
        var changed = _navigation.PruneSettings(
            shouldRemove, fallbackTag is null ? _navigation.Current : WorkspaceDestination.PrunedFallback(_navigation.Current, fallbackTag));
        UpdateHistoryButtons();
        if (!changed || fallbackTag is null || Root.XamlRoot is null)
            return;
        // The required render is retained apart from any replaceable intent and waits for every open dialog.
        var modal = OpenModalDialog();
        if (modal is not null || _deferred.HasPending)
        {
            _deferred.DeferRender();
            if (modal is not null) ArmDeferredDrain(modal);
        }
        else
            RenderDestination();
    }

    private void RenderPrunedDestination()
    {
        if (!IsClosed && Root.XamlRoot is not null)
            RenderDestination();
    }

    // Back and Forward never land on a Gateway section while the Gateway is unavailable.
    private void PruneUnavailableGatewayHistory()
    {
        if (_state.Status != ConnectionStatus.Connected)
            PruneSettingsHistory(HubPageRegistry.IsGatewayPageTag, null);
    }

    private void QueueChatApply()
    {
        if (_chatApplyQueued) return;
        // TryEnqueue fails only while the dispatcher shuts down; the window is closing then.
        _chatApplyQueued = DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ApplyQueuedChat);
    }

    private void ApplyQueuedChat()
    {
        _chatApplyQueued = false;
        if (IsClosed || Destination.Page != WorkspacePageId.Home || !ContentHost.Children.Contains(_chat))
            return;
        _chat.Initialize(this);
        SignalContentReady(_chat);
    }

    private void UpdateNavigationSelection()
    {
        QueueTitleRowLayout();
        UpdateWorkspaceContentTopAllocation();
        var wasUpdating = _updating;
        _updating = true;
        try
        {
            var items = NavView.MenuItems.OfType<NavigationViewItem>();
            var selected = Destination.Page == WorkspacePageId.Home
                ? items.FirstOrDefault(item => item.Tag is WorkspaceSession session && session.Key == Destination.SessionKey)
                    ?? HomeItem
                : Destination.Page == WorkspacePageId.AskOpenClaw
                    ? HomeItem
                : Destination is { Page: WorkspacePageId.Settings, Embedded: true }
                    ? items.FirstOrDefault(item => item.Tag is PinnedPageTag pin && IsPinDestination(pin))
                    : null;
            if (ReferenceEquals(NavView.SelectedItem, selected)) return;
            // WinUI treats selecting a nonselecting item as an invocation and restores the old
            // selection. Allow only this guarded projection; actual pin invocations stay nonselecting.
            var selectsOnInvoked = selected?.SelectsOnInvoked ?? true;
            try
            {
                if (selected is not null) selected.SelectsOnInvoked = true;
                NavView.SelectedItem = selected;
            }
            finally
            {
                if (selected is not null) selected.SelectsOnInvoked = selectsOnInvoked;
            }
        }
        finally { _updating = wasUpdating; }
    }

    private bool IsPinDestination(PinnedPageTag pin) =>
        pin.Tag == DashboardsRoute.Tag
            ? DashboardsRoute.IsDashboardsTag(Destination.CompanionTag)
            : WorkspaceNavigation.NormalizeSettingsTag(PinnedPages.ResolveRoute(pin.Tag, SelectedAgentId),
                _settings?.CurrentAgentId ?? SelectedAgentId ?? "main") == Destination.CompanionTag;

    private void SignalContentReady(FrameworkElement content)
    {
        var destination = Destination;
        void Signal() => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            if (Environment.GetEnvironmentVariable("OPENCLAW_VISUAL_TEST") == "1")
                await Task.Delay(400); // Let native entry transitions settle for capture.
            if (!IsClosed && Destination == destination && ContentHost.Children.Contains(content))
            {
                var paneSuffix = NavView.IsPaneOpen ? "" : "-Hidden";
                await VisualTestCapture.CaptureAsync(Root, $"Workspace-{destination.Page}-{Root.ActualTheme}{paneSuffix}");
                AccessibilityNavigationSignal.WritePageReady(content.GetType().Name);
            }
        });
        if (content.IsLoaded) Signal();
        else
        {
            RoutedEventHandler? loaded = null;
            loaded = (_, _) =>
            {
                content.Loaded -= loaded;
                Signal();
            };
            content.Loaded += loaded;
        }
    }

    private void RefreshSidebar(bool rosterUpdated = false)
    {
        if (IsClosed) return;
        _updating = true;
        var rosterAgents = WorkspaceProjection.Agents(_state.AgentsList, _state.Sessions, _state.AgentIdentities);
        _agentSelection.Refresh(CurrentApp.ConnectionManager?.CurrentSnapshot.GatewayId,
            _state.AgentsList, rosterAgents, rosterUpdated, _state.AgentsListUnsupported);
        IReadOnlyList<WorkspaceAgent> agents = _agentSelection.HasCurrentRoster ? rosterAgents : [];
        var previousItems = AssistantSelector.Items.OfType<ComboBoxItem>()
            .Where(item => item.Tag is WorkspaceAgent)
            .ToDictionary(item => ((WorkspaceAgent)item.Tag).Id, StringComparer.Ordinal);
        var desiredItems = new List<ComboBoxItem>();
        foreach (var agent in agents)
        {
            var item = previousItems.GetValueOrDefault(agent.Id) ?? new ComboBoxItem
            {
                ContentTemplate = (DataTemplate)Root.Resources["AgentIdentityTemplate"],
                Padding = new Thickness(2, 8, 12, 8),
                // Compensate the native item's leading template margin, not the popup's scroll extent.
                Margin = new Thickness(-5, 0, 0, 0)
            };
            UpdateAssistantItem(AssistantSelector, item, agent);
            desiredItems.Add(item);
        }
        desiredItems.Add(NewAgentOption);
        // Keep the open popup and selected container alive across independent roster/session responses.
        WorkspaceItemsSync.Arrange(AssistantSelector.Items, 0, desiredItems.Cast<object>().ToList());
        while (AssistantSelector.Items.Count > desiredItems.Count)
            AssistantSelector.Items.RemoveAt(AssistantSelector.Items.Count - 1);
        AssistantSelector.IsEnabled = _agentSelection.CanOpenAssistantMenu(_state.Status);
        RestoreAssistantSelection();
        AssistantSelector.PlaceholderText = Text(agents.Count == 0 ? "NoAgents" : "SelectAssistant");
        RefreshSessionRows();
        NewAgentOption.IsEnabled = !_showingAgentCreation;
        var selectionRequired = !_agentSelection.IsReady;
        NewSessionButton.IsEnabled =
            !_creatingSession && _state.Status == ConnectionStatus.Connected && !selectionRequired;
        AutomationProperties.SetHelpText(NewSessionButton, selectionRequired ? Text("SelectAssistant") : string.Empty);
        ToolTipService.SetToolTip(NewSessionButton, selectionRequired ? Text("SelectAssistant") : null);
        _updating = false;
        // Before layout, NavigationView is still minimal and selecting an item closes its pane.
        if (Root.IsLoaded)
            UpdateNavigationSelection();
    }

    private void RefreshSessionRows()
    {
        IReadOnlyList<WorkspaceSession> sessions = _agentSelection.HasSessionAccess
            ? WorkspaceProjection.Sessions(_state.Sessions, SelectedAgentId, _sessionOrder,
                CurrentApp.GatewayClient?.MainSessionKey, ConnectedQuestions()) : [];
        SyncSessionItems(_sessionItems, sessions, "WorkspaceSession", NavView.MenuItems.IndexOf(SessionsEmpty) + 1);
        SessionsEmpty.Content = Text("NoSessions");
        SessionsEmpty.Visibility = sessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static void UpdateAssistantItem(ComboBox selector, ComboBoxItem item, WorkspaceAgent agent)
    {
        if (Equals(item.Content, agent))
            return;

        // ComboBox caches its closed selection separately from the item's content.
        // Re-select under RefreshSidebar's _updating guard so identity hydration cannot navigate.
        var selected = ReferenceEquals(selector.SelectedItem, item);
        if (selected) selector.SelectedItem = null;
        item.Content = agent;
        item.Tag = agent;
        AutomationProperties.SetName(item, $"{agent.Name}, {agent.Id}");
        AutomationProperties.SetAutomationId(item, $"WorkspaceAgent:{agent.Id}");
        if (selected) selector.SelectedItem = item;
    }

    /// <summary>
    /// Reconciles one sidebar section in place. Rows are cached by session key so a reused
    /// row keeps its container; destroying the selected row inside SelectionChanged forced
    /// NavigationView to reselect and re-layout on every session switch. Rows that leave the list
    /// stay alive in a pool (see <see cref="KeyedMenuRows"/>) so WinUI cannot call into a collected
    /// row on the next pane change; new sessions take pooled rows first.
    /// </summary>
    private void SyncSessionItems(
        KeyedMenuRows rows, IReadOnlyList<WorkspaceSession> sessions, string automationPrefix, int start)
    {
        var byKey = new Dictionary<string, WorkspaceSession>(StringComparer.Ordinal);
        foreach (var session in sessions)
            byKey.TryAdd(session.Key, session);
        var keys = sessions.Select(session => session.Key).ToList();
        var shown = ReconcileRowsKeepingFocus(Root.XamlRoot, focusedRow => rows.Sync(NavView.MenuItems, start, keys,
            key => CreateSessionItem(byKey[key], automationPrefix),
            (key, row) =>
            {
                // A pooled row may have been the selected row of an earlier session.
                var item = (NavigationViewItem)row;
                item.IsSelected = false;
                AutomationProperties.SetAutomationId(item, $"{automationPrefix}:{key}");
                ApplySessionItem(item, byKey[key]);
            }, keepMounted: focusedRow));
        foreach (var (key, row) in keys.Distinct(StringComparer.Ordinal).Zip(shown))
        {
            if (row is not NavigationViewItem item) continue;
            if (!Equals(item.Tag, byKey[key])) ApplySessionItem(item, byKey[key]);
            _sessionActionVisibility[item]();
        }
    }

    /// <summary>
    /// Runs a sidebar row reconciliation without letting it take focus held outside the rows.
    /// NavigationView's ItemsRepeater learns of focus changes from asynchronous focus events, so removing
    /// a row it still records as focused moves focus to a neighboring row, even when focus left that row
    /// earlier in the same dispatcher turn (for example for Archive's Undo). The reconciliation receives
    /// the row that contains focus, if any, so it can keep that row mounted.
    /// </summary>
    internal static T ReconcileRowsKeepingFocus<T>(XamlRoot? root, Func<NavigationViewItem?, T> reconcile)
    {
        if (root is null) return reconcile(null);
        var focused = FocusManager.GetFocusedElement(root) as Control;
        DependencyObject? row = focused;
        while (row is not null and not NavigationViewItem)
            row = VisualTreeHelper.GetParent(row);
        var state = focused?.FocusState ?? FocusState.Unfocused;
        var result = reconcile(row as NavigationViewItem);
        // Focus inside a removed row must move on, so only focus held outside the rows is restored.
        if (row is null && focused is not null && state != FocusState.Unfocused
            && !ReferenceEquals(FocusManager.GetFocusedElement(root), focused))
            focused.Focus(state);
        return result;
    }

    private NavigationViewItem CreateSessionItem(WorkspaceSession session, string automationPrefix)
    {
        var item = new NavigationViewItem();
        AutomationProperties.SetAutomationId(item, $"{automationPrefix}:{session.Key}");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var grid = BuildSessionContent(session);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);
        item.Content = grid;
        ApplySessionItem(item, session);
        WireSessionActionVisibility(item, actions);
        return item;
    }

    internal static Grid BuildSessionContent(WorkspaceSession session)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
        UpdateSessionIndicator(grid, session);
        var title = TitleFade.Create(session.Title);
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);
        return grid;
    }

    private static void UpdateSessionIndicator(Grid grid, WorkspaceSession session)
    {
        if (grid.Children.OfType<WorkspaceSessionIndicator>().FirstOrDefault() is { } previous)
            grid.Children.Remove(previous);
        if (session.IsAwaitingAnswer || session.IsWorking || session.IsUnread || session.HasRunError || session.Icon is not null)
        {
            var indicator = new WorkspaceSessionIndicator(session);
            ToolTipService.SetToolTip(indicator, SessionStatusLabel(session));
            grid.Children.Add(indicator);
        }
    }

    private static string? SessionStatusLabel(WorkspaceSession session)
    {
        if (session.IsAwaitingAnswer) return LocalizationHelper.GetString("Chat_Run_Answer");
        if (session.HasRunError)
        {
            var error = LocalizationHelper.GetString("SessionsHub_StoppedWithError");
            return session.IsWorking ? $"{error}, {Text("SessionWorking")}" : error;
        }
        return session.IsQueued ? LocalizationHelper.GetString("SessionsHub_StatusQueued") :
            session.IsWorking ? Text("SessionWorking") : session.IsUnread ? Text("SessionUnread") : null;
    }

    private void ApplySessionItem(NavigationViewItem item, WorkspaceSession session)
    {
        if (item.Tag is WorkspaceSession && item.Content is Grid grid)
        {
            TitleFade.SetText(grid.Children.OfType<TextBlock>().Single(), session.Title);
            UpdateSessionIndicator(grid, session);
        }
        item.Tag = session;
        item.ContextFlyout = _sessionMenu.CreateFlyout(session);
        ToolTipService.SetToolTip(item, session.Title);
        ApplySessionAccessibility(item, session);
    }

    internal static void ApplySessionAccessibility(NavigationViewItem item, WorkspaceSession session)
    {
        AutomationProperties.SetName(item, session.Title);
        var statusParts = new[]
        {
            session.IsPinned ? Text("SessionPinned") : null,
            SessionStatusLabel(session),
            session.IsUnread && (session.IsWorking || session.HasRunError || session.IsAwaitingAnswer) ? Text("SessionUnread") : null,
        }.Where(part => part is not null).ToArray();
        // Always set: a reused row must clear a stale "Unread" or "Working" status.
        AutomationProperties.SetItemStatus(item, string.Join(", ", statusParts));
    }

    private void UpdateSessionActions(NavigationViewItem item, StackPanel actions, WorkspaceSession session)
    {
        var entries = _sessionMenu.BuildRowActions(session);
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            var label = Text(entry.LabelKey);
            var id = $"WorkspaceSessionAction{entry.Action}:{session.Key}";
            if (index < actions.Children.Count && actions.Children[index] is Button existing &&
                AutomationProperties.GetAutomationId(existing) == id)
            {
                if (AutomationProperties.GetName(existing) != label)
                {
                    AutomationProperties.SetName(existing, label);
                    ToolTipService.SetToolTip(existing, label);
                    ((SessionStrokeIcon)existing.Content).IsFilled = entry.Icon == WorkspaceSessionMenuIcon.Unpin;
                }
                continue;
            }
            var button = new Button
            {
                Content = new SessionStrokeIcon
                {
                    Kind = entry.Action == WorkspaceSessionMenuAction.TogglePin ? SessionStrokeIconKind.Pin : SessionStrokeIconKind.Archive,
                    IconSize = 14, StrokeWidth = 1.6, IsFilled = entry.Icon == WorkspaceSessionMenuIcon.Unpin,
                },
                Style = (Style)Root.Resources["WorkspaceSessionActionButtonStyle"],
            };
            AutomationProperties.SetName(button, label);
            AutomationProperties.SetAutomationId(button, id);
            ToolTipService.SetToolTip(button, label);
            button.Click += (_, _) =>
            {
                if (item.Tag is not WorkspaceSession current || current.Key != session.Key)
                    return;
                // Archive removes the focused row, so a keyboard user continues at its Undo,
                // unless they press a non-modifier key or the pointer before Undo appears.
                var focusUndo = entry.Action == WorkspaceSessionMenuAction.ToggleArchive && !current.IsArchived
                    && button.FocusState == FocusState.Keyboard;
                var input = _userInputCount;
                AsyncEventHandlerGuard.Run(async () =>
                {
                    await _sessionMenu.ExecuteRowActionAsync(entry.Action, current);
                    if (focusUndo && !IsClosed && _sessionMenu.OffersArchiveUndo(current.Key)
                        && (EmbeddedOperationInfo.IsOpen ? EmbeddedOperationInfo : OperationInfo) is { ActionButton: Button undo } info)
                        FocusWhenLoaded(undo, () => !IsClosed && input == _userInputCount
                            && info.IsOpen && ReferenceEquals(info.ActionButton, undo));
                }, new AppLogger(), $"WorkspaceSessionAction{entry.Action}");
            };
            actions.Children.Insert(index, button);
        }
        while (actions.Children.Count > entries.Count) actions.Children.RemoveAt(actions.Children.Count - 1);
    }

    private void WireSessionActionVisibility(NavigationViewItem item, StackPanel actions)
    {
        var pointerOver = false;
        var key = ((WorkspaceSession)item.Tag).Key;
        void Update()
        {
            var session = (WorkspaceSession)item.Tag;
            if (key != session.Key)
            {
                key = session.Key;
                pointerOver = false;
            }
            var focused = item.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as DependencyObject : null;
            var visible = pointerOver || IsFocusVisible(focused) && IsVisualDescendantOrSelf(focused, item);
            if (visible) UpdateSessionActions(item, actions, session);
            actions.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        _sessionActionVisibility[item] = Update;
        item.Loaded += (_, _) => Update();
        void SetPointerOver(bool value)
        {
            if (pointerOver == value) return;
            pointerOver = value;
            Update();
        }
        // The native presenter and its child controls can handle the pointer before the row.
        // A move inside a newly mounted or rebound row must also restore its hover state.
        PointerEventHandler enteredOrMoved = (_, _) => SetPointerOver(true);
        item.AddHandler(UIElement.PointerEnteredEvent, enteredOrMoved, true);
        item.AddHandler(UIElement.PointerMovedEvent, enteredOrMoved, true);
        item.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) => SetPointerOver(false)), true);
        item.Unloaded += (_, _) =>
        {
            if (item.IsLoaded) return;
            pointerOver = false;
            actions.Visibility = Visibility.Collapsed;
        };
        item.GotFocus += (_, _) => Update();
        item.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(Update);
        Update();
    }

    // Like the web's hover-or-focus-visible: a mouse click focuses the row, but the actions follow
    // the pointer; keyboard and programmatic focus keep them visible.
    private static bool IsFocusVisible(DependencyObject? element) =>
        element switch
        {
            Control control => control.FocusState is FocusState.Keyboard or FocusState.Programmatic,
            _ => false,
        };

    private static bool IsVisualDescendantOrSelf(DependencyObject? element, DependencyObject ancestor)
    {
        while (element is not null)
        {
            if (ReferenceEquals(element, ancestor))
                return true;
            element = VisualTreeHelper.GetParent(element);
        }
        return false;
    }

    internal async Task RefreshAsync()
    {
        if (IsClosed || CurrentApp.GatewayClient is not { IsConnectedToGateway: true } client ||
            ReferenceEquals(client, _refreshingClient))
            return;
        _refreshingClient = client;
        try
        {
            await Task.WhenAll(client.RequestAgentsListAsync(), client.RequestSessionsAsync());
        }
        catch (Exception ex)
        {
            if (!IsClosed && ReferenceEquals(client, CurrentApp.GatewayClient))
                ReportError("refresh", ex);
        }
        finally
        {
            if (!IsClosed && ReferenceEquals(client, _refreshingClient))
            {
                _refreshingClient = null;
            }
        }
    }

    private Task NewSessionAsync()
    {
        if (_creatingSession)
            return Task.CompletedTask;
        if (CurrentApp.GatewayClient is not { IsConnectedToGateway: true } client)
        {
            ShowError(Text("ConnectionRequired"));
            OpenCompanion(CompanionPageId.Connection);
            return Task.CompletedTask;
        }

        RefreshSidebar();
        if (!_agentSelection.IsReady)
        {
            ShowError(Text("SelectAssistant"));
            AssistantSelector.Focus(FocusState.Programmatic);
            return Task.CompletedTask;
        }

        if (CurrentApp.ChatProvider is not { PlacementGateway: not null } provider)
        {
            ShowError(Text("SessionUnsupported"));
            return Task.CompletedTask;
        }
        SelectSession(_chat.QueueNewChatDraft(
            provider,
            SelectedAgentId,
            useGatewayDefaultAgent: SelectedAgentId is null));
        return Task.CompletedTask;
    }

    private Task ForkSessionAsync(SessionCreateRequest request)
    {
        if (_creatingSession)
            return Task.CompletedTask;
        if (CurrentApp.GatewayClient is not { IsConnectedToGateway: true } client)
        {
            ShowError(Text("ConnectionRequired"));
            return Task.CompletedTask;
        }
        return CreateAndSelectSessionAsync(client, request, "fork-session", "ForkFailed", "ForkUnsupported");
    }

    private async Task CreateAndSelectSessionAsync(
        IOperatorGatewayClient client, SessionCreateRequest request,
        string operation, string failedKey, string unsupportedKey)
    {
        _chat.InvalidateNativeSetupForNavigation();
        _creatingSession = true;
        RefreshSidebar();
        try
        {
            var result = await client.CreateSessionAsync(request);
            if (IsClosed || !ReferenceEquals(client, CurrentApp.GatewayClient) || !client.IsConnectedToGateway)
                return;
            if (!result.IsSupported || !result.Ok || string.IsNullOrWhiteSpace(result.Key))
            {
                ShowError(result.Error ?? Text(result.IsSupported ? failedKey : unsupportedKey));
                return;
            }
            SelectSession(result.Key);
            if (string.Equals(operation, "fork-session", StringComparison.Ordinal))
                _chat.RememberCreatedSession(result.Key);
            await client.RequestSessionsAsync();
        }
        catch (Exception ex)
        {
            if (!IsClosed && ReferenceEquals(client, CurrentApp.GatewayClient))
                ReportError(operation, ex);
        }
        finally
        {
            _creatingSession = false;
            if (!IsClosed) RefreshSidebar();
        }
    }

    internal void ShowInfo(string message, InfoBarSeverity severity)
    {
        _sessionMenu.ClearPendingArchiveUndo();
        Logger.Info($"[Workspace] {message}");
        if (IsClosed) return;
        ShowOperation(message, severity);
    }

    internal void ShowError(string message)
    {
        _sessionMenu.ClearPendingArchiveUndo();
        Logger.Warn($"[Workspace] {message}");
        if (IsClosed) return;
        ShowOperation(message, InfoBarSeverity.Error);
    }

    // An embedded Settings section covers the chat's InfoBar, so the same message also shows above it.
    private void ShowOperation(string message, InfoBarSeverity severity, Func<Task>? action = null)
    {
        OperationInfo.Severity = severity;
        OperationInfo.Message = message;
        OperationInfo.ActionButton = action is null ? null : CreateArchiveUndoButton(action);
        OperationInfo.IsOpen = true;
        EmbeddedOperationInfo.Severity = severity;
        EmbeddedOperationInfo.Message = message;
        EmbeddedOperationInfo.ActionButton = action is null ? null : CreateArchiveUndoButton(action);
        EmbeddedOperationInfo.IsOpen = OperationInfo.IsOpen && IsSettingsVisible && Destination.Embedded;
    }

    private void ShowArchiveUndo(string message, Func<Task> undo)
    {
        Logger.Info($"[Workspace] {message}");
        if (!IsClosed)
            ShowOperation(message, InfoBarSeverity.Success, undo);
    }

    private static Button CreateArchiveUndoButton(Func<Task> undo)
    {
        var label = LocalizationHelper.GetString("SessionsHub_Undo");
        var button = new Button { Content = label };
        AutomationProperties.SetName(button, label);
        AutomationProperties.SetAutomationId(button, "WorkspaceArchiveUndo");
        button.Click += (_, args) =>
        {
            AsyncEventHandlerGuard.Run(undo, new AppLogger(), nameof(ShowArchiveUndo));
        };
        return button;
    }

    // A fast archive can finish before its new Undo enters the tree, where Focus fails and
    // removing the row has already moved focus elsewhere. Focus once Undo loads, if still current.
    internal static void FocusWhenLoaded(Control target, Func<bool> isCurrent)
    {
        if (target.IsLoaded)
        {
            if (isCurrent()) target.Focus(FocusState.Keyboard);
            return;
        }
        void OnLoaded(object sender, RoutedEventArgs args)
        {
            target.Loaded -= OnLoaded;
            if (isCurrent()) target.Focus(FocusState.Keyboard);
        }
        target.Loaded += OnLoaded;
    }

    private static bool IsModifierKey(global::Windows.System.VirtualKey key) => key is
        global::Windows.System.VirtualKey.Shift or global::Windows.System.VirtualKey.Control or global::Windows.System.VirtualKey.Menu
        or global::Windows.System.VirtualKey.LeftShift or global::Windows.System.VirtualKey.RightShift
        or global::Windows.System.VirtualKey.LeftControl or global::Windows.System.VirtualKey.RightControl
        or global::Windows.System.VirtualKey.LeftMenu or global::Windows.System.VirtualKey.RightMenu
        or global::Windows.System.VirtualKey.LeftWindows or global::Windows.System.VirtualKey.RightWindows;

    private void ClearArchiveUndo()
    {
        OperationInfo.ActionButton = null;
        EmbeddedOperationInfo.ActionButton = null;
    }

    // Closing either visible copy dismisses the notice; layout may hide the mirror without dismissing it.
    private void OnOperationClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (args.Reason == InfoBarCloseReason.CloseButton)
        {
            _sessionMenu.ClearPendingArchiveUndo();
            OperationInfo.IsOpen = false;
            EmbeddedOperationInfo.IsOpen = false;
        }
    }

    // Set by a sidebar row invocation and consumed by the next Settings exit or render, so a row that is
    // merely focused (then Back/Forward) never counts as the cause of leaving Settings.
    private bool _sidebarInvoked;

    private void ReportError(string operation, Exception ex)
    {
        Logger.Error($"[Workspace] {operation} failed: {ex}");
        ShowError(ex.Message);
    }

    private void LeaveSession(string key)
    {
        var next = WorkspaceProjection.Sessions(_state.Sessions, SelectedAgentId, _sessionOrder)
            .FirstOrDefault(session => session.Key != key);
        var wasChatDestination = _navigation.ChatDestination.SessionKey == key;
        var wasCurrent = _navigation.RemoveSession(key, next?.Key);
        if (wasChatDestination)
            _chat.ClearRemovedSession(key);
        else
            _chat.DiscardSessionDraft(key);
        if (wasCurrent)
            RenderDestination();
        UpdateNavigationSelection();
        UpdateHistoryButtons();
    }

    internal void OnSessionDeleted(string key) => LeaveSession(key);

    private void OnStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppState.Sessions) or nameof(AppState.AgentsList) or
            nameof(AppState.Status) or nameof(AppState.SelfProfileRevision))
            _search.Refresh();
        if (e.PropertyName is nameof(AppState.Status) or nameof(AppState.Presence) or nameof(AppState.SelfProfileRevision))
            RefreshOwnerIdentity(e.PropertyName == nameof(AppState.SelfProfileRevision));
        if (e.PropertyName is nameof(AppState.AgentsList) or nameof(AppState.AgentsListUnsupported)
            or nameof(AppState.AgentIdentities) or nameof(AppState.Sessions) or nameof(AppState.Status))
            RefreshSidebar(rosterUpdated: e.PropertyName == nameof(AppState.AgentsList) ||
                e.PropertyName == nameof(AppState.AgentsListUnsupported) && _state.AgentsListUnsupported);
        if (e.PropertyName == nameof(AppState.Status))
        {
            _sessionMenu.ClearPendingArchiveUndo();
            RebuildPins();
        }

        if (e.PropertyName == nameof(AppState.Status) && _state.Status == ConnectionStatus.Connected)
            _ = RefreshAsync();
        if (e.PropertyName == nameof(AppState.Status))
        {
            UpdateConnectionStatus(CurrentApp.ConnectionManager?.CurrentSnapshot, _state.Status);
            OnHomeTabsConnectionChanged();
        }
        if (e.PropertyName == nameof(AppState.UpdateInfo))
            UpdateAvailableBadge();
    }

    private void OnChatProviderChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsClosed) return;
            BindQuestionCoordinator();
            RefreshSidebar();
        });
    }

    private void BindQuestionCoordinator()
    {
        var next = CurrentApp.ChatProvider?.Questions;
        if (ReferenceEquals(next, _questionCoordinator))
            return;

        if (_questionCoordinator is { } previous)
            previous.Changed -= OnQuestionCoordinatorChanged;
        _questionCoordinator = next;
        if (next is not null)
        {
            next.Changed += OnQuestionCoordinatorChanged;
            next.Start();
        }
    }

    private void OnQuestionCoordinatorChanged(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _questionRefreshQueued, 1) != 0) return;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _questionRefreshQueued, 0);
            if (IsClosed) return;
            var prompts = ConnectedQuestions();
            foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
            {
                if (item.Tag is not WorkspaceSession row) continue;
                var waiting = WorkspaceProjection.AwaitsAnswer(row.Key, row.AgentId, prompts);
                if (row.IsAwaitingAnswer != waiting) ApplySessionItem(item, row with { IsAwaitingAnswer = waiting });
            }
        })) Interlocked.Exchange(ref _questionRefreshQueued, 0);
    }

    private IReadOnlyList<OpenClawTray.Chat.ChatQuestionPrompt>? ConnectedQuestions() =>
        _questionCoordinator?.Snapshot() is { Connected: true } snapshot ? snapshot.Prompts : null;

    internal void UpdateConnectionStatus(GatewayConnectionSnapshot? snapshot, ConnectionStatus status)
    {
        if (_identity.SetConnection(CurrentApp.GatewayClient, status))
            _ = _identity.RefreshAsync();
        var (labelKey, accent) = ConnectionStatusPresenter.Pill(snapshot?.OverallState, status);
        var label = LocalizationHelper.GetString(labelKey);
        foreach (var footer in Footers)
            footer.ApplyConnection(label, accent);
    }

    private void RefreshOwnerIdentity(bool invalidate = false)
    {
        _identity.SetConnection(CurrentApp.GatewayClient, _state.Status);
        _ = _identity.RefreshAsync(invalidate);
    }

    private UserAvatarImage? _shownAvatar;
    private Microsoft.UI.Xaml.Media.Imaging.BitmapImage? _ownerImage;

    private string OwnerLabel() =>
        _identity.FooterLabel(Text("Owner.Text"));

    private void UpdateOwnerIdentity()
    {
        var name = _identity.DisplayName;
        var label = OwnerLabel();
        if (!IsClosed && name is not null)
            AsyncEventHandlerGuard.Run(_profileAutoFill.ObserveAsync, new AppLogger(), nameof(UpdateOwnerIdentity));
        var avatar = _identity.Avatar;
        var avatarChanged = !ReferenceEquals(avatar, _shownAvatar);
        if (avatarChanged)
        {
            _shownAvatar = avatar;
            _ownerImage = null;
        }
        foreach (var footer in Footers)
        {
            footer.ApplyIdentity(label, name ?? "");
            footer.ApplyAvatar(_ownerImage);
        }
        _chat.ApplyUserIdentity(name ?? "", _ownerImage);
        if (!avatarChanged || avatar is null) return;
        AsyncEventHandlerGuard.Run(() => ShowOwnerAvatarAsync(avatar), new AppLogger(), nameof(UpdateOwnerIdentity));
    }

    private async Task ShowOwnerAvatarAsync(UserAvatarImage avatar)
    {
        Microsoft.UI.Xaml.Media.Imaging.BitmapImage image;
        try
        {
            using var stream = new global::Windows.Storage.Streams.InMemoryRandomAccessStream();
            await stream.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(avatar.Bytes));
            stream.Seek(0);
            image = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 48 };
            await image.SetSourceAsync(stream);
        }
        catch (Exception ex) when (WorkspaceIdentitySource.IsAvatarDecodeFailure(ex))
        {
            new AppLogger().Warn($"Owner avatar could not be decoded ({ex.GetType().Name}); initials shown.");
            return;
        }
        if (ReferenceEquals(avatar, _shownAvatar))
        {
            _ownerImage = image;
            foreach (var footer in Footers)
                footer.ApplyAvatar(image);
            _chat.ApplyUserIdentity(_identity.DisplayName ?? "", image);
        }
    }

    /// <summary>Every live footer: Chat pane, Chat title bar and, once created, Settings pane.</summary>
    private IEnumerable<WorkspacePaneFooter> Footers
    {
        get
        {
            yield return ChatFooter;
            yield return TitleBarFooter;
            if (_settings is { } settings)
                yield return settings.Footer;
        }
    }

    /// <summary>Wires one footer to the window-owned state and commands, then applies current state.</summary>
    private void ConfigureFooter(WorkspacePaneFooter footer)
    {
        footer.BindNotifications(_inbox, InboxCommands(openPage: () => Navigate(new(WorkspacePageId.Notifications))));
        footer.DashboardRequested += (_, _) => OpenDashboard();
        if (footer.Layout != WorkspacePaneFooterLayout.TitleBar)
            footer.SetOwnerMenu(BuildOwnerMenu(footer));
        UpdateOwnerIdentity();
        UpdateConnectionStatus(CurrentApp.ConnectionManager?.CurrentSnapshot, _state.Status);
        UpdateNotificationsBadge();
        UpdateAvailableBadge();
    }

    private void UpdateAvailableBadge()
    {
        var text = _state.UpdateInfo?.IsUpdateAvailable == true ? Text("AccountUpdateAvailable") : null;
        foreach (var footer in Footers)
            footer.ApplyUpdateAvailable(text);
    }

    private string? ResolveDashboardPath()
    {
        var destination = Destination;
        var sessionKey = destination.Page == WorkspacePageId.Home
            ? destination.SessionKey ?? _chat.CurrentSessionKey
            : null;
        return HubSearchCatalog.ContextualDashboardPath(
            destination, sessionKey);
    }

    private void OpenDashboard(string? path = null) =>
        ((IAppCommands)CurrentApp).OpenDashboard(path ?? ResolveDashboardPath());

    /// <summary>Footer popups are anchored to one section; switching sections closes them.</summary>
    private void HideFooterFlyouts()
    {
        _workspaceSearchShow.Cancel();
        _gatewayStatusFlyout.Hide();
        foreach (var footer in Footers)
            footer.HideFlyouts();
    }

    private void OnAssistantChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        if (ReferenceEquals(AssistantSelector.SelectedItem, NewAgentOption))
        {
            _updating = true;
            RestoreAssistantSelection();
            _updating = false;
            AssistantSelector.IsDropDownOpen = false;
            AsyncEventHandlerGuard.Run(NewAgentAsync, new AppLogger(), nameof(OnAssistantChanged));
            return;
        }
        if (AssistantSelector.SelectedItem is not ComboBoxItem { Tag: WorkspaceAgent agent }) return;
        AsyncEventHandlerGuard.Run(() => StartAgentChatAsync(agent), new AppLogger(), nameof(OnAssistantChanged));
    }

    private void RestoreAssistantSelection() =>
        AssistantSelector.SelectedItem = AssistantSelector.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => item.Tag is WorkspaceAgent agent && agent.Id == SelectedAgentId);

    private async Task NewAgentAsync()
    {
        if (_showingAgentCreation || Root.XamlRoot is null) return;
        _showingAgentCreation = true;
        NewAgentOption.IsEnabled = false;
        try
        {
            await new AgentCreationDialog(Root.XamlRoot,
                new AgentCreationService(() => IsClosed ? null : CurrentApp.GatewayClient)).ShowAsync();
            await RefreshAsync();
        }
        finally
        {
            _showingAgentCreation = false;
            if (!IsClosed) NewAgentOption.IsEnabled = true;
        }
    }

    private void OnProfileAutoFilled(object? sender, EventArgs e)
    {
        if (!IsClosed)
            RefreshOwnerIdentity(invalidate: true);
    }

    private void OnNavigationChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs e)
    {
        if (_updating) return;
        if (e.SelectedItemContainer?.Tag is string route)
        {
            if (route == "home") NavigateHome();
            else Navigate(new(WorkspaceNavigation.Routes[route]), preserveConversation: false);
            UpdateNavigationSelection();
        }
        else if (e.SelectedItemContainer?.Tag is WorkspaceSession session)
            SelectSession(session.Key);
    }

    private void OnNewConversation(object sender, RoutedEventArgs e) =>
        AsyncEventHandlerGuard.Run(NewSessionAsync, new AppLogger(), nameof(OnNewConversation));
    private void OnNotificationsChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsClosed) UpdateNotificationsBadge();
        });

    private void UpdateNotificationsBadge()
    {
        var badge = _inbox.Snapshot.Badge;
        var helpText = badge.IsVisible
            ? LocalizationHelper.Format("Inbox_CountFormat", badge.Count)
            : LocalizationHelper.GetString("Inbox_NothingWaiting");
        foreach (var footer in Footers)
            footer.ApplyInboxBadge(badge, helpText);
    }

    /// <summary>Gateway facts navigate without dismissal; app reminders use the separate admission callback.</summary>
    private InboxViewCommands InboxCommands(Action? openPage) => new(
        OpenGatewayInboxRoute,
        ((IAppCommands)CurrentApp).TryNavigateAsync,
        () => OnSettingsWorkspaceRoute(InboxRoutes.NotificationSettings),
        () => ((IAppCommands)CurrentApp).OpenDashboard(),
        openPage,
        AskOpenClaw);

    /// <summary>Sends an Inbox failure's explain prompt to the main conversation and shows it.</summary>
    private void AskOpenClaw(string question)
    {
        if (InboxChatPrompt.TrySend(CurrentApp.ChatProvider, CurrentApp.GatewayClient, question, out var sessionKey))
            SelectSession(sessionKey);
        else
            OpenCompanion(CompanionPageId.Connection);
    }

    private void OpenGatewayInboxRoute(string route)
    {
        if (AppNotificationActionRoutes.TryGetChatSessionKey(route, out var sessionKey) && sessionKey is not null)
        {
            SelectSession(sessionKey);
            return;
        }
        if (string.Equals(route, "chat", StringComparison.OrdinalIgnoreCase))
        {
            // "Open chat" means the agent's main chat, even when Home remembers the Ask OpenClaw tab.
            Navigate(new WorkspaceDestination(WorkspacePageId.Home, HomeKey()), preserveConversation: false);
            return;
        }
        try
        {
            OnSettingsWorkspaceRoute(route);
        }
        catch (ArgumentException ex)
        {
            new AppLogger().Warn($"[Inbox] Ignored unknown notification route: {ex.Message}");
        }
    }
    private void OnBack(object sender, RoutedEventArgs e) => NavigateBack();
    private void OnForward(object sender, RoutedEventArgs e) => NavigateForward();
    private void OnNavigationPointerChanged(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        var update = e.GetCurrentPoint(Root).Properties.PointerUpdateKind;
        if (update == Microsoft.UI.Input.PointerUpdateKind.XButton1Pressed)
        {
            e.Handled = true;
            NavigateBack();
        }
        else if (update == Microsoft.UI.Input.PointerUpdateKind.XButton2Pressed)
        {
            e.Handled = true;
            NavigateForward();
        }
    }

    private void OnTogglePane(object sender, RoutedEventArgs e)
    {
        var open = !NavView.IsPaneOpen;
        if (_paneTarget is { } heading)
            open = !heading;
        if (TryAnimatePane(open))
            return;
        if (open)
        {
            NavView.OpenPaneLength = SidebarColumn.ActualWidth;
            NavView.IsPaneVisible = true;
        }
        NavView.IsPaneOpen = open;
        FocusPaneToggle();
    }

    private void FocusPaneToggle() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!IsClosed)
            (NavView.IsPaneOpen ? CollapsePaneButton : ReopenPaneButton).Focus(FocusState.Programmatic);
    });

    // With Windows animations on, the pane width eases frame by frame and the content beside it
    // follows, while the reopen row grows or shrinks in step. The pane stays logically open until
    // a close lands at zero width. Returns false when animations are off, so the pane changes at once.
    private bool TryAnimatePane(bool open)
    {
        if (!OpenClawTray.Chat.ChatMotion.AnimationsEnabled)
        {
            if (_paneTarget is not null)
                SettlePane();
            return false;
        }
        var length = SidebarColumn.ActualWidth;
        if (length <= 0)
            return false;
        var from = _paneAnimator.IsRunning ? _paneAnimator.Current : open ? 0 : length;
        _paneTarget = open;
        PinPaneContent(length);
        SidebarSplitter.Visibility = Visibility.Collapsed;
        ReopenPaneSlot.Visibility = Visibility.Visible;
        if (open && !NavView.IsPaneOpen)
        {
            NavView.OpenPaneLength = from;
            NavView.IsPaneVisible = true;
            NavView.IsPaneOpen = true;
            FocusPaneToggle();
        }
        _paneAnimator.Run(from, open ? length : 0, () =>
        {
            if (IsClosed)
                return;
            var closing = _paneTarget == false;
            SettlePane();
            if (closing)
                FinishAnimatedPaneClose();
        });
        return true;
    }

    private void ApplyAnimatedPaneWidth(double width)
    {
        NavView.OpenPaneLength = Math.Max(0, width);
        // The reopen row grows as the pane leaves (and shrinks as it returns), so the content
        // below it moves down with the slide instead of dropping 56 DIP when the close lands.
        var length = SidebarColumn.ActualWidth;
        ReopenPaneSlot.Height = length > 0
            ? ReopenPaneSlotHeight * Math.Clamp(1 - width / length, 0, 1)
            : ReopenPaneSlotHeight;
        if (_settings is { } settings && IsSettingsVisible)
            UpdateEmbeddedPageTopAllocation(settings);
    }

    // Ends an animated toggle at its target width and returns the reopen row and pane content
    // to their layout values.
    private void SettlePane()
    {
        _paneAnimator.Cancel();
        var open = _paneTarget != false;
        _paneTarget = null;
        PinPaneContent(null);
        ReopenPaneSlot.Height = ReopenPaneSlotHeight;
        NavView.OpenPaneLength = open ? SidebarColumn.ActualWidth : 0;
        UpdatePanePresentation();
    }

    // While the width animates, the pane's content keeps its full width and slides with the
    // pane's trailing edge instead of re-wrapping at every intermediate width.
    private void PinPaneContent(double? width)
    {
        if (FindTemplatePart(NavView, "PaneContentGrid") is not FrameworkElement content)
            return;
        if (width is { } pinned)
        {
            content.Width = pinned;
            content.HorizontalAlignment = HorizontalAlignment.Right;
        }
        else
        {
            content.ClearValue(FrameworkElement.WidthProperty);
            content.ClearValue(FrameworkElement.HorizontalAlignmentProperty);
        }
    }

    private static DependencyObject? FindTemplatePart(DependencyObject root, string name)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is FrameworkElement { Name: var childName } && childName == name)
                return child;
            if (FindTemplatePart(child, name) is { } match)
                return match;
        }
        return null;
    }

    private void UpdateWorkspaceContentTopAllocation()
    {
        var top = Destination.Page == WorkspacePageId.Notifications
            ? (NavView.IsPaneOpen ? WorkspaceSettingsLayout.NavigationChromeHeight : 0)
            : 32;
        WorkspaceContentLayout.Margin = new Thickness(0, top, 0, 0);
    }

    private void UpdatePanePresentation()
    {
        // An animated toggle keeps the splitter hidden and the reopen row present until it lands.
        var atRest = _paneTarget is null;
        SidebarSplitter.Visibility = NavView.IsPaneOpen && atRest ? Visibility.Visible : Visibility.Collapsed;
        UpdateWorkspaceContentTopAllocation();
        ReopenPaneButton.Visibility = NavView.IsPaneOpen ? Visibility.Collapsed : Visibility.Visible;
        ReopenPaneSlot.Visibility = NavView.IsPaneOpen && atRest ? Visibility.Collapsed : Visibility.Visible;
        CollapsePaneButton.Visibility = NavView.IsPaneOpen ? Visibility.Visible : Visibility.Collapsed;
        if (_settings is { } settings && IsSettingsVisible)
            ApplySettingsPresentation(settings);
        if (!NavView.IsPaneOpen)
        {
            ChatFooter.HideFlyouts();
            _gatewayStatusFlyout.Hide();
        }
        UpdateTitleBarActions();
    }

    private void OnNavigationSizeChanged(object sender, SizeChangedEventArgs e)
    {
        SidebarColumn.MaxWidth = Math.Max(SidebarColumn.MinWidth,
            Math.Min(SidebarMaxWidth, e.NewSize.Width - SidebarMinContentWidth));
    }

    private void OnSidebarPreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(global::Windows.System.VirtualKey.Menu)
            .HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
        var delta = e.Key switch
        {
            global::Windows.System.VirtualKey.Left => -SidebarSplitter.KeyboardIncrement,
            global::Windows.System.VirtualKey.Right => SidebarSplitter.KeyboardIncrement,
            _ => 0,
        };
        if (delta == 0) return;
        if (SidebarSplitter.FlowDirection == FlowDirection.RightToLeft) delta = -delta;
        var next = SidebarColumn.ActualWidth + delta;
        var boundary = delta < 0 ? SidebarColumn.MinWidth : SidebarColumn.MaxWidth;
        var scale = NavigationSection.XamlRoot.RasterizationScale;
        // Toolkit rejects 191.99998 at a 192-DIP minimum. Match the rendered pixel at either limit.
        if (Math.Round(next * scale) != Math.Round(boundary * scale)) return;
        SidebarColumn.Width = new GridLength(boundary);
        e.Handled = true;
    }

    private void OnSidebarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        NavView.OpenPaneLength = e.NewSize.Width;
        // The full-bleed title bar starts where the pane ends, so it follows the resized sidebar.
        ShellLeadColumn.Width = new GridLength(e.NewSize.Width);
        if (_settings is { } settings && IsSettingsVisible)
            UpdateEmbeddedPageTopAllocation(settings);
    }

    // An embedded section sits to the right of the sidebar, which stays visible and usable. The
    // chat underneath is hidden so it cannot take focus, and the sidebar's Back/Forward serve
    // history unless the pane is collapsed, when the Settings history bar returns.
    private void ApplySettingsPresentation(SettingsShellView view)
    {
        var embedded = Destination.Embedded;
        if (embedded && !view.ContentOnly)
            view.Footer.HideFlyouts();
        view.ContentOnly = embedded;
        NavigationSection.Visibility = embedded ? Visibility.Visible : Visibility.Collapsed;
        ContentHost.Visibility = embedded ? Visibility.Collapsed : Visibility.Visible;
        var paneOpen = NavView.IsPaneOpen;
        UpdateEmbeddedPageTopAllocation(view);
        SettingsHistoryBar.Visibility = embedded && paneOpen ? Visibility.Collapsed : Visibility.Visible;
        EmbeddedOperationInfo.Severity = OperationInfo.Severity;
        EmbeddedOperationInfo.Message = OperationInfo.Message;
        EmbeddedOperationInfo.IsOpen = embedded && OperationInfo.IsOpen;
        UpdateTitleBarActions();
    }

    private void UpdateEmbeddedPageTopAllocation(SettingsShellView view)
    {
        var embedded = IsSettingsVisible && Destination.Embedded;
        var paneOpen = NavView.IsPaneOpen;
        var allocation = WorkspaceSettingsLayout.EmbeddedPageTopAllocation(
            embedded, paneOpen, view.CurrentPage is ISettingsPageContentInset);
        view.SetHostContentTopInset(allocation.PageTopInset);
        SettingsSection.Margin = embedded
            ? new Thickness(paneOpen ? NavView.OpenPaneLength : 0, allocation.HostMarginTop, 0, 0)
            : new Thickness(0);
        EmbeddedOperationInfo.Margin = new Thickness(0, allocation.PageTopInset, 0, 0);
    }

    private void UpdateTitleBarActions()
    {
        var settingsFooterVisible = SettingsSection.Visibility == Visibility.Visible
            && _settings is { ContentOnly: false };
        var visibility = WorkspaceFooterPlacement.ShowTitleBarActions(
            settingsFooterVisible: settingsFooterVisible,
            chatPaneOpen: NavView.IsPaneOpen) ? Visibility.Visible : Visibility.Collapsed;
        UpdateSidePanelButtons();
        if (TitleBarFooter.Visibility != visibility)
        {
            if (visibility == Visibility.Collapsed) TitleBarFooter.HideFlyouts();
            TitleBarFooter.Visibility = visibility;
            if (visibility == Visibility.Visible)
                FadeInTitleBarFooter();
        }
        QueueTitleRowLayout();
    }

    // Dashboard and the bell move to the title bar as the pane closes; they fade in there instead
    // of popping. Windows animations off shows them at once.
    private void FadeInTitleBarFooter()
    {
        if (!OpenClawTray.Chat.ChatMotion.AnimationsEnabled)
            return;
        TitleBarFooter.OpacityTransition = null;
        TitleBarFooter.Opacity = 0;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsClosed) return;
            TitleBarFooter.OpacityTransition = new ScalarTransition
            {
                Duration = TimeSpan.FromMilliseconds(TitleBarActionsFadeMilliseconds),
            };
            TitleBarFooter.Opacity = 1;
        });
    }

    private void OnTitleBarRightActionsSizeChanged(object sender, SizeChangedEventArgs e) => QueueTitleRowLayout();

    private void OnSessionTitleSizeChanged(object sender, SizeChangedEventArgs e) => QueueTitleRowLayout();

    // Coalesces geometry updates after the triggering layout pass.
    private void QueueTitleRowLayout()
    {
        if (_titleRowLayoutQueued || IsClosed) return;
        _titleRowLayoutQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _titleRowLayoutQueued = false;
            if (!IsClosed) UpdateTitleRowLayout();
        });
    }

    private void UpdateTitleRowLayout()
    {
        var key = Destination.Page == WorkspacePageId.Home
            ? Destination.SessionKey ?? _chat.CurrentSessionKey : null;
        var title = !_agentSelection.HasSessionAccess ? ""
            : _state.Sessions.FirstOrDefault(candidate => candidate.Key == key) is { } session
                ? SessionTitleFormatter.Format(session, _state.Sessions)
                : _chat.RenderedSubagentTitle(key) ?? "";
        SessionTitleText.Text = title;
        ToolTipService.SetToolTip(SessionTitleText, title);
        if (!ApplyHomeTabsTitle())
            SessionTitleHost.Visibility = string.IsNullOrWhiteSpace(title) ? Visibility.Collapsed : Visibility.Visible;
        _titleRow.Update(_sidePanel, IsChatSurfaceShown() && !OperationInfo.IsOpen && !_chat.HasBannerAboveChat,
            // Expanded tabs also leave the session title and reopen-sidebar button clear.
            NavView.IsPaneOpen ? 0 : PaneToggleChrome.ActualWidth);
    }

    private void OnChatPanelsChanged()
    {
        if (IsClosed) return;
        SetSidePanel(_chat.ConversationPanels);
        UpdateTitleBarActions();
    }

    private void SetSidePanel(OpenClawTray.Chat.ChatConversationPanelState? next)
    {
        if (ReferenceEquals(next, _sidePanel)) return;
        if (_sidePanel is { } previous)
        {
            previous.Changed -= OnSidePanelChanged;
            previous.SessionDetails.Changed -= OnSessionDetailsChanged;
            previous.SessionDetails.SetTriggerAttached(false);
        }
        _sidePanel = next;
        if (next is null) return;
        next.Changed += OnSidePanelChanged;
        next.SessionDetails.Changed += OnSessionDetailsChanged;
    }

    private void OnSidePanelChanged()
    {
        if (IsClosed) return;
        UpdateTitleBarActions();
        QueueTitleRowLayout();
    }

    private void OnSessionDetailsChanged()
    {
        if (!IsClosed) UpdateSessionDetailsButton();
    }

    private bool IsChatSurfaceShown() =>
        _sidePanel is not null && Destination.Page == WorkspacePageId.Home
        && SettingsSection.Visibility != Visibility.Visible
        && ContentHost.Visibility == Visibility.Visible && ContentHost.Children.Contains(_chat);

    /// <summary>Mirrors the chat side panel in the title bar.</summary>
    private void UpdateSidePanelButtons()
    {
        var panel = _sidePanel;
        var chatVisible = IsChatSurfaceShown();
        var toggle = chatVisible ? Visibility.Visible : Visibility.Collapsed;
        var expand = chatVisible && panel!.CanExpand ? Visibility.Visible : Visibility.Collapsed;
        if (panel is not null)
        {
            var split = panel.Presented && !panel.IsExpanded;
            SetTitleBarLabel(ToggleSidePanelButton, Text(split ? "SidePanelMinimize" : "SidePanelShow"));
            SetTitleBarLabel(ExpandSidePanelButton, Text(panel.IsExpanded ? "SidePanelRestore" : "SidePanelExpand"));
            ExpandSidePanelIcon.Glyph = panel.IsExpanded ? FluentIconCatalog.BackToWindow : FluentIconCatalog.FullScreen;
        }
        ToggleSidePanelButton.Visibility = toggle;
        ExpandSidePanelButton.Visibility = expand;
        panel?.SessionDetails.SetTriggerAttached(chatVisible);
        UpdateSessionDetailsButton();
    }

    // ToggleButton flips IsChecked before Click, so the card's state is reapplied after every change and click.
    private void UpdateSessionDetailsButton()
    {
        var details = _sidePanel?.SessionDetails;
        SessionDetailsToggleButton.Visibility = details?.ShowsTrigger == true ? Visibility.Visible : Visibility.Collapsed;
        SessionDetailsToggleButton.IsChecked = details?.Opened == true;
    }

    private static void SetTitleBarLabel(ButtonBase button, string label)
    {
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
    }

    private void OnSessionDetailsToggle(object sender, RoutedEventArgs e)
    {
        _sidePanel?.SessionDetails.Toggle(keyboard: SessionDetailsToggleButton.FocusState == FocusState.Keyboard);
        UpdateSessionDetailsButton();
    }

    private void OnSessionDetailsOutsidePressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_sidePanel?.SessionDetails is { Opened: true, Docked: false } details
            && !IsInSessionDetails(e.OriginalSource as DependencyObject, orToggle: true))
            details.DismissOutside();
    }

    private void OnToggleSidePanel(object sender, RoutedEventArgs e) => _sidePanel?.ToggleOpen();

    private void OnExpandSidePanel(object sender, RoutedEventArgs e) => _sidePanel?.ToggleExpanded();
    private void OnPaneClosed(NavigationView sender, object args)
    {
        if (NavView.IsPaneOpen || IsClosed) return;
        NavView.IsPaneVisible = false;
        // An animated close lands at zero width; the hidden pane gets its length back for the next open.
        NavView.OpenPaneLength = SidebarColumn.ActualWidth;
    }

    // An animated close has already slid the pane to zero width, so the native close that follows
    // has nothing left to slide; PaneClosed then hides the pane as it does for any close.
    private void FinishAnimatedPaneClose()
    {
        NavView.IsPaneOpen = false;
        FocusPaneToggle();
    }
    internal void NavigateBack()
    {
        if (DeferWhileModalOpen(NavigateBack)) return;
        _sidebarInvoked = false;
        if (IsSettingsVisible && _settings?.TryReturnToDashboardGallery() == true)
            return;
        PruneUnavailableGatewayHistory();
        if (_navigation.GoBack()) RenderRestoredDestination();
        else UpdateHistoryButtons();
    }
    private void NavigateForward()
    {
        if (DeferWhileModalOpen(NavigateForward)) return;
        _sidebarInvoked = false;
        PruneUnavailableGatewayHistory();
        if (_navigation.GoForward()) RenderRestoredDestination();
        else UpdateHistoryButtons();
    }

    // History keeps chat keys without their Gateway, so after a switch to another saved Gateway Back or Forward can
    // restore the previous Gateway's chat. The chat page declares a restored chat this Gateway does not list only once
    // it shows a chat this Gateway lists.
    private void RenderRestoredDestination()
    {
        if (Destination is { Page: WorkspacePageId.Home, SessionKey: { } sessionKey })
            _chat.RestoreSession(sessionKey, IsListedByCurrentChatProvider(sessionKey));
        RenderDestination();
    }

    private bool IsListedByCurrentChatProvider(string sessionKey) =>
        CurrentApp.ChatProvider?.GatewayBridge.GetSessionList()?.Any(session => session.Key == sessionKey) == true;

    private readonly DeferredNavigation _deferred = new();

    private ContentDialog? OpenModalDialog() =>
        Root.XamlRoot is { } xamlRoot
            ? Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot)
                .Select(popup => popup.Child).OfType<ContentDialog>().FirstOrDefault()
            : null;

    /// <summary>
    /// Policy: while a ContentDialog is open on the shared root, destination changes wait for
    /// that dialog to close, then the latest deferred change runs once. Dialogs are never cancelled
    /// by navigation, so app-wide update, failure and approval dialogs keep their own outcome, and no
    /// dialog can be left over a page that did not open it.
    /// </summary>
    private bool DeferWhileModalOpen(Action navigate)
    {
        if (OpenModalDialog() is not { } dialog)
            return false;
        _deferred.Defer(navigate);
        ArmDeferredDrain(dialog);
        return true;
    }

    private void ArmDeferredDrain(ContentDialog dialog)
    {
        if (!_deferred.TryArm()) return;
        dialog.Closed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (IsClosed) return;
            if (!_deferred.Run(() => OpenModalDialog() is not null, RenderPrunedDestination)
                && OpenModalDialog() is { } next && !ReferenceEquals(next, dialog))
                ArmDeferredDrain(next);
        });
    }
    private void OnKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(global::Windows.System.VirtualKey.Control)
            .HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down);
        var alt = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(global::Windows.System.VirtualKey.Menu)
            .HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down);
        var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(global::Windows.System.VirtualKey.Shift)
            .HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down);
        // Ctrl+Shift+D opens the Gateway Dashboard from Chat and Settings, matching the footer tooltip.
        // Auto-repeat while the keys are held must not open one browser tab per repeat.
        if (ctrl && shift && !alt && e.Key == global::Windows.System.VirtualKey.D)
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) OpenDashboard();
        }
        // Ctrl+E is the search shortcut shown in the placeholder; Ctrl+K remains its alias.
        // Settings keeps its existing F alias; Chat leaves F to its own content.
        // AltGr arrives as Ctrl+Alt, so Alt must be up or AltGr+E cannot type characters such as Polish "ę".
        else if (ctrl && !alt && (e.Key == global::Windows.System.VirtualKey.K ||
                     e.Key == global::Windows.System.VirtualKey.E ||
                     (IsSettingsVisible && e.Key == global::Windows.System.VirtualKey.F)))
        {
            e.Handled = true;
            OpenCommandCenter();
        }
        else if (ctrl && !shift && !alt && e.Key == SettingsShortcutKey)
        {
            // Ctrl+, opens Settings, as shown beside the account menu's Settings row.
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) OpenCompanion(CompanionPageId.Settings);
        }
        else if (alt && e.Key == global::Windows.System.VirtualKey.Left)
        {
            e.Handled = true;
            NavigateBack();
        }
        else if (alt && e.Key == global::Windows.System.VirtualKey.Right)
        {
            e.Handled = true;
            NavigateForward();
        }
    }

    private MenuFlyout BuildOwnerMenu(WorkspacePaneFooter footer)
    {
        var menu = new MenuFlyout();
        var showConnectionStatus = false;
        void RequestConnectionStatus() => showConnectionStatus = true;
        // Rebuilt on every open so the profile, saved Gateways, status and update badge are current.
        menu.Opening += (_, _) =>
        {
            if (IsClosed) return;
            UpdateConnectionStatus(CurrentApp.ConnectionManager?.CurrentSnapshot, _state.Status);
            PopulateOwnerMenu(menu, RequestConnectionStatus);
        };
        menu.Closed += (_, _) =>
        {
            if (!showConnectionStatus || IsClosed) return;
            showConnectionStatus = false;
            _gatewayStatusFlyout.Placement = footer.Layout == WorkspacePaneFooterLayout.Rail
                ? Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.RightEdgeAlignedBottom
                : Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.TopEdgeAlignedLeft;
            _gatewayStatusFlyout.ShowAt(footer.OwnerAnchor);
        };
        PopulateOwnerMenu(menu, RequestConnectionStatus);
        return menu;
    }

    /// <summary>
    /// Account menu: profile, Gateway submenu (plus Retry now while offline), Settings with the update
    /// badge, Pair a device, and Help &amp; about. <see cref="WorkspaceAccountMenu"/> owns the projection.
    /// </summary>
    private void PopulateOwnerMenu(MenuFlyout menu, Action requestConnectionStatus)
    {
        var snapshot = CurrentApp.ConnectionManager?.CurrentSnapshot;
        var registry = CurrentApp.Registry;
        var model = WorkspaceAccountMenu.Project(new(
            registry?.GetAll() ?? [], registry?.GetActive()?.Id, snapshot?.OverallState, _state.Status,
            _state.GatewaySelf?.ServerVersion, _state.UpdateInfo,
            WorkspaceAccountMenuInput.IsOperatorConnected(snapshot, _state.Status)));
        var statusLabel = LocalizationHelper.GetString(model.StatusLabelKey);
        var connected = model.OperatorConnected;
        var commands = (IAppCommands)CurrentApp;

        menu.Items.Clear();
        var ownerLabel = OwnerLabel();
        var ownerDetail = WorkspaceAccountMenu.ProfileDetail(ownerLabel, _identity.Email);
        var profile = new AccountMenuItem
        {
            Style = AccountMenuItem.ProfileStyle,
            Text = ownerLabel,
            Description = ownerDetail,
            Picture = _ownerImage,
            PictureName = _identity.DisplayName ?? "",
            IsEnabled = connected,
        };
        AutomationProperties.SetAutomationId(profile, "WorkspaceOwnerProfile");
        AutomationProperties.SetName(profile, ownerLabel);
        if (ownerDetail is not null) AutomationProperties.SetHelpText(profile, ownerDetail);
        profile.Click += (_, _) => OpenDashboard(WorkspaceAccountMenu.ProfileDashboardPath);
        menu.Items.Add(profile);
        menu.Items.Add(new MenuFlyoutSeparator());

        var gatewayDetail = model.ServerVersion is { } version
            ? LocalizationHelper.Format("WorkspaceShell_AccountGatewayVersionFormat", statusLabel, version)
            : statusLabel;
        var gateway = new MenuFlyoutSubItem
        {
            Style = (Style)Application.Current.Resources["AccountMenuSubItemStyle"],
            Text = model.ActiveGatewayName ?? Text("AccountNoGateway"),
            Tag = gatewayDetail,
            Icon = new FontIcon { Style = ChatFooter.BadgeStyle(model.StatusAccent) },
        };
        AutomationProperties.SetAutomationId(gateway, "WorkspaceOwnerGateway");
        AutomationProperties.SetHelpText(gateway, gatewayDetail);
        PopulateGatewayMenu(gateway, model, statusLabel, requestConnectionStatus);
        menu.Items.Add(gateway);
        if (model.ShowRetry)
            menu.Items.Add(MenuItem("AccountRetry", "WorkspaceOwnerRetry", FluentIconCatalog.Refresh, () =>
            {
                if (WorkspaceAccountMenu.NeedsRetry(CurrentApp.ConnectionManager?.CurrentSnapshot?.OverallState, _state.Status))
                    commands.Reconnect();
            }));
        menu.Items.Add(new MenuFlyoutSeparator());

        var settingsLabel = Text("Settings");
        var settings = new AccountMenuItem
        {
            Style = AccountMenuItem.ItemStyle,
            Text = settingsLabel,
            Icon = FluentIconCatalog.Build(FluentIconCatalog.Settings),
            // While an update routes this row to About, Ctrl+, (always Settings) is not its shortcut.
            KeyboardAcceleratorTextOverride = model.SettingsTarget == CompanionPageId.Settings ? SettingsShortcutText : "",
            Badge = model.UpdateAvailable ? Text("AccountUpdateBadge") : null,
        };
        AutomationProperties.SetAutomationId(settings, "WorkspaceOwnerSettings");
        if (model.UpdateAvailable)
            AutomationProperties.SetName(settings,
                LocalizationHelper.Format("WorkspaceShell_AccountSettingsUpdateFormat", settingsLabel));
        settings.Click += (_, _) => OpenCompanion(model.SettingsTarget);
        menu.Items.Add(settings);
        menu.Items.Add(MenuItem("PairDevice", "WorkspaceOwnerPairDevice", FluentIconCatalog.Devices,
            () => OpenDashboard(WorkspaceAccountMenu.PairDeviceDashboardPath)));

        var help = new MenuFlyoutSubItem
        {
            Text = Text("Help"),
            Icon = FluentIconCatalog.Build(FluentIconCatalog.Help),
        };
        AutomationProperties.SetAutomationId(help, "WorkspaceOwnerHelp");
        foreach (var (label, url) in new[]
        {
            ("Documentation", "https://docs.openclaw.ai"),
            ("Support", SupportLinks.OfficialSupportUrl),
            ("Community", "https://openclaw.ai/discord?from=openclaw-windows-node-community"),
            ("ReleaseNotes", "https://docs.openclaw.ai/releases"),
        })
            help.Items.Add(MenuItem(label, null, null, () => _ = OpenLinkAsync(url)));
        var github = new MenuFlyoutItem { Text = LocalizationHelper.GetString("SettingsPage_AppInfoGitHub.Content") };
        github.Click += (_, _) => _ = OpenLinkAsync("https://github.com/openclaw/openclaw-windows-node");
        help.Items.Add(github);
        help.Items.Add(new MenuFlyoutSeparator());
        help.Items.Add(MenuItem("GetApps", null, null, () => _ = OpenLinkAsync("https://docs.openclaw.ai/platforms")));
        help.Items.Add(MenuItem("ConnectionTimeline", null, null, OpenTimeline));
        help.Items.Add(new MenuFlyoutSeparator());
        var about = MenuItem("About", "WorkspaceOwnerAbout", null, () => OpenCompanion(CompanionPageId.About),
            metadata: AppVersionInfo.Version);
        AutomationProperties.SetHelpText(about, AppVersionInfo.Version);
        help.Items.Add(about);
        menu.Items.Add(help);
    }

    private void PopulateGatewayMenu(
        MenuFlyoutSubItem menu, WorkspaceAccountMenuModel model, string statusLabel, Action requestConnectionStatus)
    {
        var commands = (IAppCommands)CurrentApp;
        for (var index = 0; index < model.Gateways.Count; index++)
        {
            var saved = model.Gateways[index];
            // Plain items keep one icon column like the parent menu; a radio check column would add a
            // second empty column before every row. The current Gateway carries its live status dot.
            var item = new AccountMenuItem
            {
                Style = AccountMenuItem.ItemStyle,
                Text = saved.Name,
                Metadata = saved.IsActive ? statusLabel : saved.Host,
            };
            if (saved.IsActive)
            {
                item.Icon = new FontIcon { Style = ChatFooter.BadgeStyle(model.StatusAccent) };
                AutomationProperties.SetItemStatus(item, Text("AccountCurrentGateway"));
            }
            AutomationProperties.SetAutomationId(item, $"WorkspaceOwnerGateway_{index}");
            AutomationProperties.SetHelpText(item, saved.IsActive
                ? LocalizationHelper.Format("WorkspaceShell_AccountCurrentGatewayStatusFormat", statusLabel)
                : saved.Host);
            if (!saved.IsActive)
                item.Click += (_, _) => AsyncEventHandlerGuard.Run(
                    () => SwitchGatewayAsync(saved.Id), new AppLogger(), nameof(PopulateGatewayMenu));
            menu.Items.Add(item);
        }
        if (model.Gateways.Count > 0)
            menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(MenuItem("AccountAddGateway", "WorkspaceOwnerAddGateway", FluentIconCatalog.Add, OpenAddGateway));
        var reconnect = MenuItem("AccountReconnect", "WorkspaceOwnerReconnect", FluentIconCatalog.Refresh, commands.Reconnect);
        reconnect.IsEnabled = model.ActiveGatewayName is not null;
        menu.Items.Add(reconnect);
        var title = LocalizationHelper.GetString("ConnectionStatusWindow.Title");
        var status = new AccountMenuItem
        {
            Style = AccountMenuItem.ItemStyle,
            Text = title,
            Icon = FluentIconCatalog.Build(FluentIconCatalog.About),
            Metadata = statusLabel,
        };
        AutomationProperties.SetAutomationId(status, "WorkspaceOwnerConnectionStatus");
        AutomationProperties.SetName(status, $"{title}: {statusLabel}");
        status.Click += (_, _) => requestConnectionStatus();
        menu.Items.Add(status);
        menu.Items.Add(MenuItem("AccountConnectionSettings", "WorkspaceOwnerConnectionSettings", FluentIconCatalog.Settings,
            () => OpenCompanion(CompanionPageId.Connection)));
        var dashboard = MenuItem("AccountGatewayDashboard", "WorkspaceOwnerGatewayDashboard", FluentIconCatalog.OpenInBrowser,
            () => OpenDashboard(WorkspaceAccountMenu.GatewaySettingsDashboardPath));
        dashboard.IsEnabled = model.ActiveGatewayName is not null;
        menu.Items.Add(dashboard);
    }

    private static MenuFlyoutItem MenuItem(string key, string? automationId, string? glyph, Action action, string? metadata = null)
    {
        MenuFlyoutItem item = metadata is null
            ? new MenuFlyoutItem()
            : new AccountMenuItem { Style = AccountMenuItem.ItemStyle, Metadata = metadata };
        item.Text = Text(key);
        if (glyph is not null) item.Icon = FluentIconCatalog.Build(glyph);
        if (automationId is not null) AutomationProperties.SetAutomationId(item, automationId);
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>Switches through the same manager path as the Connection page's saved-gateway Connect action.</summary>
    private static async Task SwitchGatewayAsync(string gatewayId)
    {
        if (CurrentApp.ConnectionManager is not { } manager) return;
        try
        {
            await manager.SwitchGatewayAsync(gatewayId);
        }
        catch (Exception ex)
        {
            CurrentApp.ShowTransientConnectionError(ex.Message);
        }
    }

    /// <summary>Opens Connection settings with its Add gateway form, once the page is shown.</summary>
    private void OpenAddGateway()
    {
        // Already on Connection: keep the live page (and any form in progress) instead of re-rendering it.
        if (IsSettingsVisible && _settings?.CurrentPage is ConnectionPage current && current.IsLoaded)
        {
            current.BeginAddGateway();
            return;
        }
        OpenCompanion(CompanionPageId.Connection);
        AsyncEventHandlerGuard.Run(async () =>
        {
            if (_settings is not { } settings) return;
            await settings.WaitForCurrentContentReadyAsync();
            if (IsClosed || settings.CurrentPage is not ConnectionPage page) return;
            if (page.IsLoaded) page.BeginAddGateway();
            else
            {
                void Loaded(object sender, RoutedEventArgs e) { page.Loaded -= Loaded; page.BeginAddGateway(); }
                page.Loaded += Loaded;
            }
        }, new AppLogger(), nameof(OpenAddGateway));
    }

    internal async Task OpenLinkAsync(string url)
    {
        try
        {
            if (!await global::Windows.System.Launcher.LaunchUriAsync(new Uri(url)))
                ShowError(Text("LinkFailed"));
        }
        catch (Exception ex) { ReportError("open-link", ex); }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        IsClosed = true;
        // A closed window shows no chat; the app and its Gateway connection keep running in the tray.
        SyncChatViewers();
        AppWindow.Changed -= OnAppWindowChangedForChatViewers;
        Activated -= OnActivatedForChatViewers;
        _chat.ViewedChatChanged -= SyncChatViewers;
        _sessionActionVisibility.Clear();
        CurrentApp.ChatProviderChanged -= OnChatProviderChanged;
        if (_questionCoordinator is { } questionCoordinator)
            questionCoordinator.Changed -= OnQuestionCoordinatorChanged;
        _questionCoordinator = null;
        _sessionMenu.ClearPendingArchiveUndo();
        _paneAnimator.Cancel();
        WorkspaceSearchFlyout.Hide();
        _search.Dispose();
        _profileAutoFill.ProfileChanged -= OnProfileAutoFilled;
        _identity.SetConnection(null, ConnectionStatus.Disconnected);
        _state.PropertyChanged -= OnStateChanged;
        UnwirePins();
        _inbox.Changed -= OnNotificationsChanged;
        _workspaceSearchShow.Cancel();
        foreach (var footer in Footers)
            footer.Close();
        _gatewayStatusFlyout.Hide();
        ContentHost.Children.Clear();
        UnwireHomeTabs();
        _preparedSettings?.Dispose();
        _preparedSettings = null;
        if (_settings is { } settings)
        {
            settings.SettingsSaved -= OnSettingsViewSaved;
            settings.Dispose();
            SettingsSection.Children.Clear();
            _settings = null;
        }
        try { CurrentApp.PageActivator?.Reset(); }
        catch (Exception ex) { Logger.Warn($"[Workspace] Navigation scope reset on close failed: {ex.Message}"); }
        _deferred.Clear();
        _chatFocus = null;
        _chat.CloseSurface();
        _chat.SessionSelected -= OnChatSessionSelected;
        _chat.SessionPromoted -= OnChatSessionPromoted;
        _chat.ConversationPanelsChanged -= OnChatPanelsChanged;
        SetSidePanel(null);
        _titleRow.Dispose();
    }
}
