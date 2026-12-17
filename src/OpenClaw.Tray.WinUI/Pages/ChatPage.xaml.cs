using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Extensions.DependencyInjection;
using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClaw.Shared.Capabilities;
using OpenClawTray.Chat;
using OpenClawTray.Dialogs;
using OpenClawTray.Helpers;
using OpenClawTray.Services;
using OpenClawTray.Presentation;
using OpenClaw.SetupEngine;
using OpenClawTray.Windows;
using OpenClaw.Connection;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage.Streams;

namespace OpenClawTray.Pages;

public sealed partial class ChatPage : Page
{
    private static App CurrentApp => (App)Microsoft.UI.Xaml.Application.Current!;
    private Window? _ownerWindow;
    internal event Action<string, string?>? SessionSelected;
    internal event Action<string, string>? SessionPromoted;
    private string? _pendingSessionKey;
    private readonly Dictionary<string, ChatDraft> _pendingDrafts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _knownCreatedSessionKeys = new(StringComparer.Ordinal);
    private object? _draftAuthorityIdentity;
    private string? _deferredWebViewSessionKey;
    private bool _composerHadUnsentContent;
    private readonly PendingVoiceActivation _pendingVoice = new();
    private MountedReactorChat? _reactorHost;
    private ChatDashboardBinding? _dashboards;
    private string _userDisplayName = "";
    private Microsoft.UI.Xaml.Media.ImageSource? _userProfilePicture;
    private bool _askOpenClawAvailable;
    private IChatDataProvider? _mountedProvider;
    private IChatDataProvider? _accessibilityTestProvider;
    private string? _mountedThreadId;
    private bool _sessionRemoved;
    private string? _chatUrl;
    private bool _webViewInitialized;
    private bool _webViewMode;
    private bool _pageActive;
    private readonly SetupNativeChatBinding _nativeSetupBinding = new();
    private readonly SetupNativeChatPresentation _nativeSetupPresentation = new();
    private readonly SetupNativeChatRefresh _nativeSetupRefresh;
    private SetupNativeChatWarning? _displayedNativeSetupWarning;
    // Invalidates queued refreshes and async credential work on surface, binding, or lifetime changes.
    private int _surfaceGeneration;

    internal string? CurrentSessionKey => _sessionRemoved
        ? null
        : _reactorHost?.CurrentThreadId ?? _mountedThreadId;

    /// <summary>The title of the rendered subagent <paramref name="sessionKey"/>. Session details can open a
    /// child that the workspace session list never paged in.</summary>
    internal string? RenderedSubagentTitle(string? sessionKey) =>
        !_sessionRemoved && _reactorHost?.CurrentThread is { IsSubagent: true } thread && thread.Id == sessionKey
            ? thread.Title
            : null;

    /// <summary>Raised on the UI thread after the native chat renders a different session.</summary>
    internal event Action? RenderedSessionChanged;

    /// <summary>Side-panel state of the visible native chat, or null while none is mounted or shown.</summary>
    internal ChatConversationPanelState? ConversationPanels =>
        ChatHost.Visibility == Visibility.Visible ? _reactorHost?.ConversationPanels : null;

    /// <summary>A banner shows above the native chat, which a side panel joined to the caption row would cover.</summary>
    internal bool HasBannerAboveChat => SpeechStatusBar.IsOpen;

    /// <summary>Raised on the UI thread when <see cref="ConversationPanels"/> or <see cref="HasBannerAboveChat"/> may have changed.</summary>
    internal event Action? ConversationPanelsChanged;

    /// <summary>
    /// True while this active page shows the native conversation host: not another surface, a removed
    /// conversation, a placeholder, or the WebView2 fallback (whose web client declares its own chats), and
    /// not a conversation still mounted from the Gateway this app was connected to before a switch. After the
    /// remount for the new Gateway, not until the composer shows a conversation that Gateway lists: the chat
    /// carried over is the previous Gateway's.
    /// </summary>
    internal bool ShowsNativeConversation =>
        _pageActive && !_webViewMode && !_sessionRemoved && ChatHost.Visibility == Visibility.Visible &&
        ChatVisibilityPolicy.IsCurrentGatewayConversation(_mountedProvider, (App.Current as App)?.ChatProvider) &&
        !_shownConversation.AwaitingListedChat;

    /// <summary>The conversation the native composer last rendered; null for an uncreated draft.</summary>
    internal ViewedChat? ComposerChat => _reactorHost?.ViewedChat;

    /// <summary>The uncreated new-chat draft the native composer shows when it would run on this Gateway.</summary>
    internal ShownNewChat? ComposerNewChat => _reactorHost?.NewChat;

    private readonly ChatShownConversation _shownConversation = new();

    /// <summary>The session navigation asked this page to show and the composer has not rendered yet.</summary>
    internal string? RequestedSessionKey => _shownConversation.Requested;

    /// <summary>
    /// The new-chat draft with this local key, queued by navigation or opened in the composer; null for a
    /// Gateway session key. Its <see cref="ChatDraft.GatewaySessionKey"/> is set once the Gateway created it.
    /// </summary>
    internal ChatDraft? FindDraft(string sessionKey) =>
        _pendingDrafts.GetValueOrDefault(sessionKey) ?? _reactorHost?.FindDraft(sessionKey);

    /// <summary>
    /// Raised on the UI thread when <see cref="ShowsNativeConversation"/>, <see cref="ComposerChat"/> or
    /// <see cref="ComposerNewChat"/> may have changed; the owning window decides what to tell the Gateway.
    /// </summary>
    internal event Action? ViewedChatChanged;

    internal void ApplyUserIdentity(string displayName, Microsoft.UI.Xaml.Media.ImageSource? profilePicture)
    {
        _userDisplayName = displayName;
        _userProfilePicture = profilePicture;
        _reactorHost?.ApplyUserIdentity(displayName, profilePicture);
    }

    /// <summary>Workspace mirrors whether the Gateway offers Ask OpenClaw, which owns the system-health starter.</summary>
    internal void ApplyAskOpenClawAvailable(bool available)
    {
        _askOpenClawAvailable = available;
        _reactorHost?.ApplyAskOpenClawAvailable(available);
    }

    private void RequireNativeSetupOwner()
    {
        _nativeSetupBinding.Request?.GetConnectedClient(CurrentApp.Registry, CurrentApp.ConnectionManager);
    }

    internal void BindNativeSetupRequest(SetupNativeNavigationRequest request)
    {
        request.GetConnectedClient(CurrentApp.Registry, CurrentApp.ConnectionManager);
        _nativeSetupBinding.Bind(request);
        SynchronizeNativeSetupBinding();
        _pendingVoice.Cancel();
    }

    internal void RetainNativeSetupForDestination(WorkspaceDestination destination)
    {
        _nativeSetupBinding.RetainForDestination(destination);
        SynchronizeNativeSetupBinding();
    }

    internal void InvalidateNativeSetupForNavigation()
    {
        _nativeSetupBinding.Invalidate();
        SynchronizeNativeSetupBinding();
    }

    private void SynchronizeNativeSetupBinding()
    {
        if (_nativeSetupPresentation.Bind(_nativeSetupBinding.Request))
        {
            _surfaceGeneration++;
            var request = _nativeSetupBinding.Request;
            _pendingSessionKey = request?.Completion.Target.SessionKey;
            if (!string.IsNullOrEmpty(_pendingSessionKey))
                _sessionRemoved = false;
            ApplyNativeSetupWarning(SetupNativeChatWarning.None, "binding change");
        }
        ReconcileNativeSetupObserver();
    }

    private void ReconcileNativeSetupObserver() =>
        _nativeSetupRefresh.Reconcile(_pageActive, _nativeSetupBinding.Request,
            (App.Current as App)?.ConnectionManager);

    internal async Task WaitForNativeSetupAsync(SetupNativeNavigationRequest request, CancellationToken ct)
    {
        _nativeSetupBinding.RequireCurrent(request, ct);
        while (_reactorHost is null || !_nativeSetupPresentation.IsReady || !_pageActive || !IsLoaded)
        {
            _nativeSetupBinding.RequireCurrent(request, ct);
            RequireNativeSetupOwner();
            await Task.Delay(50, ct);
        }
        _nativeSetupBinding.RequireCurrent(request, ct);
        RequireNativeSetupOwner();
        if (_webViewMode || _mountedThreadId != request.Completion.Target.SessionKey)
            throw new SetupNativeOwnershipException();
        ct.ThrowIfCancellationRequested();
    }
    private readonly SemaphoreSlim _speakerMuteGate = new(1, 1);
    // Concurrent native-runtime Inspect calls deny each other, including overlapping
    // refreshes or a closing page's work while its replacement is initialized.
    private static readonly SemaphoreSlim s_chatCredentialGate = new(1, 1);
    private int _voiceSettingsDialogOpen;
    private bool _navigationStarted;
    private CancellationTokenSource? _navigationCts;
    private global::Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2NavigationCompletedEventArgs>? _navCompletedHandler;
    private global::Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2NavigationStartingEventArgs>? _navStartingHandler;
    private IGatewayConnectionManager? _connectionManager;
    private IChatPagePanelHost? _panelHost;
    private IChatPagePanelHost PanelHost => _panelHost ??= new ChatPagePanelHost(this);
    private string? _pendingWebViewSessionKey;

    public ChatPage()
    {
        InitializeComponent();
        _nativeSetupRefresh = new SetupNativeChatRefresh(
            action => DispatcherQueue?.TryEnqueue(() => action()) == true,
            () => (App.Current as App)?.ChatProvider,
            (request, manager, source) =>
            {
                if (!_pageActive || !ReferenceEquals(request, _nativeSetupBinding.Request) ||
                    !ReferenceEquals(manager, (App.Current as App)?.ConnectionManager))
                {
                    ReconcileNativeSetupObserver();
                    return;
                }
                ApplyChatSurface(source);
            },
            outcome => Logger.Debug($"[SetupChat] {outcome}"));
        // Setup and placeholder states hide a retained chat host; window chrome must stop mirroring it.
        ChatHost.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            ConversationPanelsChanged?.Invoke();
            ViewedChatChanged?.Invoke();
        });
        SpeechStatusBar.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (_, _) => ConversationPanelsChanged?.Invoke());
        Unloaded += OnUnloaded;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => SuspendSurface();

    internal void SuspendSurface()
    {
        _pageActive = false;
        if ((App.Current as App)?.ChatSpeech is { } speech)
        {
            speech.SpeechStateChanged -= OnSpeechStateChanged;
            SpeechStatusBar.IsOpen = false;
            speech.StopGatewaySpeaking();
            speech.SetSpeechTarget(null);
        }
        _surfaceGeneration++;
        InvalidatePendingSessionNavigation();
        ReconcileNativeSetupObserver();
        _pendingVoice.Cancel();
        _reactorHost?.SetHostVisible(false);

        // Don't tear down the native chat host — preserve it across page
        // navigations so that scroll position, selected session, and loaded
        // history survive. ShowReactorSurface's _mountedProvider check
        // will reuse the existing host when the page reloads.
        // DisposeReactorHost() is intentionally NOT called here.

        _navigationCts?.Cancel();
        if (WebView.CoreWebView2 != null)
        {
            if (_navCompletedHandler != null)
                WebView.CoreWebView2.NavigationCompleted -= _navCompletedHandler;
            if (_navStartingHandler != null)
                WebView.CoreWebView2.NavigationStarting -= _navStartingHandler;
        }

        if (App.Current is App app)
        {
            app.SettingsChanged -= OnSettingsSaved;
            app.ChatProviderChanged -= OnAppChatProviderChanged;
        }
        _dashboards?.Detach();

        if (App.Current is App app2)
            app2.SpeakerMuteChanged -= OnSpeakerMuteChanged;

        // MEDIUM 6: detach the static debug-override subscription so that
        // an unloaded ChatPage doesn't keep responding to overrides changes
        // (the page keeps the static handler alive otherwise).
        OpenClawTray.Chat.DebugChatSurfaceOverrides.Changed -= OnDebugOverrideChanged;
        ViewedChatChanged?.Invoke();
    }

    /// <summary>Trigger voice recording programmatically (e.g. from V hotkey).</summary>
    public void TriggerAutoStartVoice()
    {
        _pendingVoice.Request(nativeSurface: !_webViewMode);
        ConsumePendingVoice();
    }

    private void ConsumePendingVoice()
    {
        if (_reactorHost is { HasVoiceTrigger: true } host &&
            _pendingVoice.TryConsume(_pageActive, composerReady:
                ChatHost.Visibility == Visibility.Visible &&
                (_nativeSetupBinding.Request is null || _nativeSetupPresentation.IsReady)))
            host.TriggerVoiceRecording();
    }

    internal void Initialize(Window ownerWindow)
    {
        ArgumentNullException.ThrowIfNull(ownerWindow);
        if (!_pageActive) _surfaceGeneration++;
        _pageActive = true;
        _ownerWindow = ownerWindow;
        _reactorHost?.SetHostVisible(!_sessionRemoved);

        // Re-mount on settings change so toggling "Use standard Gateway Chat
        // interface" swaps the surface live.
        CurrentApp.SettingsChanged -= OnSettingsSaved;
        CurrentApp.SettingsChanged += OnSettingsSaved;

        if (App.Current is App app)
        {
            app.ChatProviderChanged -= OnAppChatProviderChanged;
            app.ChatProviderChanged += OnAppChatProviderChanged;
            app.SpeakerMuteChanged -= OnSpeakerMuteChanged;
            app.SpeakerMuteChanged += OnSpeakerMuteChanged;
            (_dashboards ??= new ChatDashboardBinding(DispatcherQueue)).Attach(app);
        }

        // Also react to Workspace's diagnostic renderer override.
        OpenClawTray.Chat.DebugChatSurfaceOverrides.Changed -= OnDebugOverrideChanged;
        OpenClawTray.Chat.DebugChatSurfaceOverrides.Changed += OnDebugOverrideChanged;

        if (CurrentApp.ChatSpeech is { } speech)
        {
            speech.SpeechStateChanged -= OnSpeechStateChanged;
            speech.SpeechStateChanged += OnSpeechStateChanged;
            OnSpeechStateChanged(speech.SpeechState);
        }
        ApplyChatSurface();
        ViewedChatChanged?.Invoke();
    }

    private void OnSpeechStateChanged(GatewaySpeechPlaybackState state)
    {
        if (!_pageActive || !ReferenceEquals(CurrentApp.ChatSpeech?.SpeechState, state)) return;
        SpeechStatusBar.Message = GatewaySpeechPresentation.Format(state, LocalizationHelper.GetString);
        SpeechStatusBar.Severity = state.Phase == GatewaySpeechPhase.Failed
            ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
        SpeechStatusBar.IsOpen = state.Phase != GatewaySpeechPhase.Idle;
    }

    private void OnStopGatewaySpeech(object sender, RoutedEventArgs e) => CurrentApp.StopChatSpeaking();

    internal void CloseSurface()
    {
        OnUnloaded(this, new RoutedEventArgs());
        DisposeReactorHost();
        _ownerWindow = null;
    }

    private void OnSettingsSaved(object? sender, EventArgs e) => QueueSurfaceRefresh("settings");

    private void OnDebugOverrideChanged(object? sender, EventArgs e) => QueueSurfaceRefresh("settings");

    private void OnSpeakerMuteChanged(bool muted)
    {
        DispatcherQueue?.TryEnqueue(() => _reactorHost?.SetSpeakerMuted(muted));
    }

    private void OnAppChatProviderChanged(object? sender, EventArgs e)
    {
        QueueSurfaceRefresh("provider change");
    }

    private void QueueSurfaceRefresh(string source)
    {
        var generation = _surfaceGeneration;
        var request = _nativeSetupBinding.Request;
        if (DispatcherQueue?.TryEnqueue(() =>
        {
            if (!_pageActive || generation != _surfaceGeneration ||
                !ReferenceEquals(request, _nativeSetupBinding.Request)) return;
            ReconcileNativeSetupObserver();
            if (request is not null)
                _nativeSetupRefresh.Request(source);
            else
                ApplyChatSurface(source);
        }) != true)
            Logger.Debug("[SetupChat] surface dispatch unavailable");
    }

    internal void QueueSession(string? sessionKey)
    {
        if (!string.IsNullOrEmpty(sessionKey) && _nativeSetupBinding.Request is { } request &&
            sessionKey != request.Completion.Target.SessionKey)
            InvalidateNativeSetupForNavigation();
        (App.Current as App)?.ChatSpeech?.SetSpeechTarget(sessionKey);
        _pendingSessionKey = sessionKey;
        RequestConversation(sessionKey);
        if (!string.IsNullOrEmpty(sessionKey))
            _sessionRemoved = false;
    }

    // Toast activation can queue a key before Workspace renders a destination. Neither a retained
    // sidebar row nor a past creation proves the session still exists.
    private void RequestConversation(string? sessionKey)
    {
        var provider = string.IsNullOrWhiteSpace(sessionKey) ? null : (App.Current as App)?.ChatProvider;
        var currentDraft = _reactorHost?.CurrentThreadId is { } threadId ? _reactorHost.FindDraft(threadId) : null;
        _shownConversation.Request(sessionKey, provider?.GatewayBridge.GetSessionList(), provider, currentDraft);
    }

    internal void InvalidatePendingSessionNavigation() => _reactorHost?.InvalidatePendingSessionNavigation();

    internal string QueueNewChatDraft(
        IChatDataProvider provider, string? agentId, bool useGatewayDefaultAgent = false)
    {
        BindDraftAuthority(provider);
        var draft = ChatDraft.Create(agentId, useGatewayDefaultAgent);
        _pendingDrafts.Add(draft.Key, draft);
        return draft.Key;
    }

    private ChatDraft[] TakePendingDrafts(IChatDataProvider provider)
    {
        BindDraftAuthority(provider);
        if (!HasUnsentComposerContent)
            foreach (var key in _pendingDrafts.Where(pair => pair.Value.IsCompleted)
                         .Select(pair => pair.Key).ToArray())
                _pendingDrafts.Remove(key);
        return _pendingDrafts.Values.Where(draft => !draft.IsCompleted).ToArray();
    }

    private void BindDraftAuthority(IChatDataProvider provider)
    {
        var identity = GetDraftAuthorityIdentity(provider);
        if (_draftAuthorityIdentity is not null && !ReferenceEquals(_draftAuthorityIdentity, identity))
        {
            _pendingDrafts.Clear();
            _knownCreatedSessionKeys.Clear();
        }
        _draftAuthorityIdentity = identity;
    }

    private static object GetDraftAuthorityIdentity(IChatDataProvider provider) =>
        provider is OpenClawChatDataProvider native
            ? native.GatewayAuthorityIdentity
            : provider;

    internal void RememberCreatedSession(string sessionKey)
    {
        if (string.IsNullOrWhiteSpace(sessionKey)) return;
        if (CurrentApp.ChatProvider is { } provider)
            BindDraftAuthority(provider);
        _knownCreatedSessionKeys.Add(sessionKey);
        _reactorHost?.MarkCreatedSession(sessionKey);
    }

    private void RememberCreatedSession(IChatDataProvider provider, string sessionKey)
    {
        var identity = provider is OpenClawChatDataProvider native
            ? native.GatewayAuthorityIdentity
            : provider;
        if (!ReferenceEquals(_draftAuthorityIdentity, identity)) return;
        RememberCreatedSession(sessionKey);
    }

    internal void ClearRemovedSession(string key)
    {
        var app = App.Current as App;
        app?.ChatSpeech?.StopGatewaySpeaking();
        app?.ChatSpeech?.SetSpeechTarget(null);
        _sessionRemoved = true;
        _surfaceGeneration++;
        _pendingSessionKey = null;
        _shownConversation.Clear();
        _pendingWebViewSessionKey = null;
        if (app is not null && app.PendingChatSessionKey == key)
            app.PendingChatSessionKey = null;
        if (app is not null && app.PendingChatDashboardSessionKey == key)
            app.PendingChatDashboardSessionKey = null;
        _dashboards?.CancelPendingOpen();
        InvalidateNativeSetupForNavigation();
        _pendingVoice.Cancel();
        _navigationCts?.Cancel();
        _navigationStarted = false;
        _chatUrl = null;
        _mountedThreadId = null;
        _reactorHost?.InvalidatePendingSessionNavigation();
        DiscardSessionDraft(key);
        if (_reactorHost is { } host)
        {
            // Hide rather than dispose so drafts in other conversations survive removal.
            host.SetHostVisible(false);
        }
        StopWebViewNavigation();
        ShowRemovedSession();
    }

    internal void DiscardSessionDraft(string key)
    {
        _knownCreatedSessionKeys.Remove(key);
        if (_reactorHost is { } host)
            host.DiscardConversationDraft(key);
        else
            ChatDraft.ForgetUnmountedSession(_pendingDrafts.Values, key);
    }

    private void ShowRemovedSession()
    {
        ChatHost.Visibility = WebView.Visibility = ToolbarBorder.Visibility =
            PlaceholderPanel.Visibility = WaitingPanel.Visibility = ErrorPanel.Visibility =
            NativeSetupError.Visibility = LoadingRing.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = false;
        RemovedSessionPlaceholder.Visibility = Visibility.Visible;
    }

    internal void OnComposerSessionSelected(string sessionKey, string? previousSessionKey = null)
    {
        if (_sessionRemoved)
            return;
        if (_nativeSetupBinding.Request is { } request &&
            sessionKey != request.Completion.Target.SessionKey)
            InvalidateNativeSetupForNavigation();
        (App.Current as App)?.ChatSpeech?.SetSpeechTarget(sessionKey);
        _mountedThreadId = sessionKey;
        // The composer committed this chat and renders it on a later pass. Like navigation, it is what the page
        // shows from now on, also when the window's history already holds it.
        _shownConversation.HandedOff(sessionKey);
        SessionSelected?.Invoke(sessionKey, previousSessionKey);
        ViewedChatChanged?.Invoke();
    }

    private void OnComposerSessionPromoted(
        IChatDataProvider sourceProvider,
        string draftKey,
        string sessionKey)
    {
        if (CurrentApp.ChatProvider is not { } currentProvider)
            return;
        var currentIdentity = GetDraftAuthorityIdentity(currentProvider);
        if (!ReferenceEquals(currentIdentity, GetDraftAuthorityIdentity(sourceProvider)))
        {
            BindDraftAuthority(currentProvider);
            return;
        }

        BindDraftAuthority(currentProvider);
        if (!_pendingDrafts.TryGetValue(draftKey, out var draft) ||
            !string.Equals(draft.TargetKey, sessionKey, StringComparison.Ordinal))
            return;

        var activeSessionKey = _pendingSessionKey
            ?? CurrentApp.PendingChatSessionKey
            ?? _reactorHost?.CurrentThreadId
            ?? _mountedThreadId;
        var isActivePromotion =
            string.Equals(activeSessionKey, draftKey, StringComparison.Ordinal) ||
            string.Equals(activeSessionKey, sessionKey, StringComparison.Ordinal);
        var newlyKnown = !_knownCreatedSessionKeys.Contains(sessionKey);
        if (newlyKnown)
            RememberCreatedSession(currentProvider, sessionKey);
        // The created conversation is what this page shows from now on, before the composer renders it.
        void ReplaceInHistory() => SessionPromoted?.Invoke(draftKey, sessionKey);
        if (isActivePromotion && !_sessionRemoved)
            _shownConversation.Promote(currentProvider, sessionKey, ReplaceInHistory);
        else
            ReplaceInHistory();
        if (!isActivePromotion || _sessionRemoved)
            return;

        _pendingSessionKey = sessionKey;
        if (_pageActive && draft.IsCompleted)
            ApplyChatSurface("draft session materialized");
    }

    private bool HasPendingDraftForActiveSession()
    {
        if (_sessionRemoved)
            return false;
        var activeSessionKey = _pendingSessionKey
            ?? CurrentApp.PendingChatSessionKey
            ?? _reactorHost?.CurrentThreadId
            ?? _mountedThreadId;
        if (string.IsNullOrWhiteSpace(activeSessionKey))
            return false;
        var hasUnsentContent = HasUnsentComposerContent;
        return _pendingDrafts.Values.Any(draft =>
            (!draft.IsCompleted || hasUnsentContent) &&
            (string.Equals(draft.Key, activeSessionKey, StringComparison.Ordinal) ||
             string.Equals(draft.TargetKey, activeSessionKey, StringComparison.Ordinal)));
    }

    private bool HasUnsentComposerContent => _reactorHost?.HasUnsentComposerContent == true;

    /// <summary>Fills an empty composer without sending or focusing it; false when the composer is absent or in use.</summary>
    internal bool TryPrefillComposerDraft(string text) => _reactorHost?.TryPrefillDraft(text) == true;

    private void OnComposerChanged(IChatDataProvider sourceProvider)
    {
        if (!_pageActive ||
            CurrentApp.ChatProvider is not { } currentProvider ||
            !ReferenceEquals(
                GetDraftAuthorityIdentity(currentProvider),
                GetDraftAuthorityIdentity(sourceProvider)))
        {
            return;
        }

        var hasUnsentContent = HasUnsentComposerContent;
        if (hasUnsentContent == _composerHadUnsentContent)
            return;
        _composerHadUnsentContent = hasUnsentContent;

        if (!hasUnsentContent &&
            CurrentApp.Settings is { } settings &&
            ChatSurfaceResolver.UseLegacyWebChat(settings.UseLegacyWebChat))
        {
            QueueSurfaceRefresh("composer cleared");
        }
    }

    private void OnWorkspaceOpenConnection(object sender, RoutedEventArgs e) =>
        ((IAppCommands)CurrentApp).Navigate("connection");

    private void ApplyChatSurface(string source = "binding")
    {
        ReconcileNativeSetupObserver();
        if (_nativeSetupBinding.Request is null)
            ApplyNativeSetupWarning(SetupNativeChatWarning.None, source);
        if (!_pageActive || CurrentApp.Settings is not { } settings) return;
        var generation = ++_surfaceGeneration;
        if (_sessionRemoved)
        {
            ShowRemovedSession();
            return;
        }
        RemovedSessionPlaceholder.Visibility = Visibility.Collapsed;
        if (_nativeSetupBinding.Request is { } request)
        {
            _nativeSetupPresentation.Evaluate(
                () => request.GetConnectedClient(CurrentApp.Registry, CurrentApp.ConnectionManager),
                client => _nativeSetupRefresh.IsProviderCurrent(client, CurrentApp.ChatProvider),
                target =>
                {
                    if (target is not null) _pendingSessionKey = target;
                    ShowReactorSurface();
                    return _reactorHost is not null &&
                        _mountedThreadId == request.Completion.Target.SessionKey;
                },
                BlockNativeSetupChat,
                DeferNativeSetupChat);
            ApplyNativeSetupWarning(_nativeSetupPresentation.Warning, source);
            ConsumePendingVoice();
            return;
        }

        if (ChatSurfaceResolver.ShouldUseLegacyWebChat(
            ChatSurfaceResolver.UseLegacyWebChat(settings.UseLegacyWebChat),
            HasPendingDraftForActiveSession(),
            HasUnsentComposerContent))
            _ = ApplyWebViewSurfaceAsync(settings, generation);
        else
            ShowReactorSurface();
    }

    private void BlockNativeSetupChat()
    {
        if (_reactorHost is not null) DisposeReactorHost();
        HideNativeSetupChat();
    }

    private void DeferNativeSetupChat()
    {
        _reactorHost?.CancelVoiceRecording();
        HideNativeSetupChat();
        if (_nativeSetupPresentation.Warning == SetupNativeChatWarning.None)
            WaitingPanel.Visibility = Visibility.Visible;
    }

    private void HideNativeSetupChat()
    {
        StopWebViewNavigation();
        ChatHost.Visibility = WebView.Visibility = PlaceholderPanel.Visibility = Visibility.Collapsed;
        WaitingPanel.Visibility = ErrorPanel.Visibility = LoadingRing.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = false;
    }

    internal void ApplyNativeSetupWarning(SetupNativeChatWarning warning, string source)
    {
        if (_displayedNativeSetupWarning == warning) return;
        var hadWarning = _displayedNativeSetupWarning is not null and not SetupNativeChatWarning.None;
        _displayedNativeSetupWarning = warning;
        var key = warning switch
        {
            SetupNativeChatWarning.Unavailable => "ChatPage_SetupUnavailable",
            SetupNativeChatWarning.AuthorityUnconfirmed => "ChatPage_SetupAuthorityUnconfirmed",
            SetupNativeChatWarning.RenderingFailed => "ChatPage_SetupRenderingFailed",
            _ => null,
        };
        NativeSetupError.Severity = warning == SetupNativeChatWarning.Unavailable
            ? InfoBarSeverity.Warning : InfoBarSeverity.Error;
        NativeSetupError.Message = key is null ? string.Empty : LocalizationHelper.GetString(key);
        NativeSetupCheckAgain.IsEnabled = key is not null;
        NativeSetupError.Visibility = key is null ? Visibility.Collapsed : Visibility.Visible;
        NativeSetupError.IsOpen = key is not null;
        if (key is not null || hadWarning)
            Logger.Info($"[SetupChat] {source}: " +
                (key is null ? (_nativeSetupBinding.Request is null ? "binding cleared" : "recovered") : warning.ToString()));
    }

    private void OnNativeSetupCheckAgain(object sender, RoutedEventArgs e)
    {
        if (!_pageActive || _nativeSetupBinding.Request is null) return;
        var restoreFocus = NativeSetupCheckAgain.FocusState != FocusState.Unfocused;
        ApplyChatSurface("explicit recheck");
        if (restoreFocus && !NativeSetupError.IsOpen &&
            Microsoft.UI.Xaml.Input.FocusManager.FindFirstFocusableElement(ChatHost) is Control control)
            control.Focus(FocusState.Programmatic);
    }

    private static InteractiveGatewayCredential? ResolveChatCredential(
        GatewayRegistry? registry,
        InteractiveGatewayEndpointAuthorizer? authorizer,
        string? gatewayUrl,
        string? legacyToken,
        string? legacyBootstrapToken) =>
        InteractiveGatewayCredentialResolver.TryResolve(
            registry,
            SettingsManager.SettingsDirectoryPath,
            DeviceIdentityFileReader.Instance,
            gatewayUrl,
            legacyToken,
            legacyBootstrapToken,
            (record, candidate) => authorizer?.IsCredentialAllowed(record, candidate) == true,
            out var credential)
            ? credential
            : null;

    private void ShowReactorSurface()
    {
        if (_sessionRemoved &&
            string.IsNullOrEmpty(_pendingSessionKey) &&
            string.IsNullOrEmpty((App.Current as App)?.PendingChatSessionKey))
        {
            ShowRemovedSession();
            return;
        }

        // Hide WebView2-specific UI; mount the Reactor host (idempotent).
        _webViewMode = false;
        StopWebViewNavigation();
        WaitingPanel.Visibility = Visibility.Collapsed;
        WebView.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = false;
        LoadingRing.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        ToolbarBorder.Visibility = Visibility.Collapsed;
        HomeButton.Visibility = Visibility.Collapsed;
        RefreshButton.Visibility = Visibility.Collapsed;
        DevToolsButton.Visibility = Visibility.Collapsed;

        var app = App.Current as App;
        var provider = ResolveChatProvider(app);
        // A missing IChatComposerFactory registration is a composition bug, not a
        // "disconnected" state: once the DI container exists, require it so the
        // failure surfaces loudly through the existing app-level unhandled-exception
        // handler/crash log rather than being silently treated as "no provider yet".
        // Only an as-yet-uninitialized container (a normal startup race, same timing
        // window during which the provider itself is also legitimately absent) is
        // still tolerated here.
        var composerFactory = app?.Services is { } services
            ? services.GetRequiredService<IChatComposerFactory>()
            : null;
        Func<string, Task>? readAloud = app is null ? null : ReadChatTextAloudAsync;

        // Select through the existing controller, preserving the draft and host.
        // Remount only when the provider or root is not ready.
        var pendingSessionKey = _pendingSessionKey ?? (App.Current as App)?.PendingChatSessionKey;
        if (!string.IsNullOrEmpty(pendingSessionKey))
        {
            if (_shownConversation.Requested != pendingSessionKey)
                RequestConversation(pendingSessionKey);
            _deferredWebViewSessionKey = pendingSessionKey;
            _pendingSessionKey = null;
            if (App.Current is App currentApp)
            {
                currentApp.PendingChatSessionKey = null;
                if (currentApp.PendingChatDashboardSessionKey == pendingSessionKey)
                    _dashboards?.RequestOpen(pendingSessionKey);
                else
                    _dashboards?.CancelPendingOpen();
                currentApp.PendingChatDashboardSessionKey = null;
            }
        }
        else
        {
            // Nothing will be handed to the composer, so it shows its current or default conversation.
            _shownConversation.EndUnhandedRequest();
        }
        var threadIdToMount = pendingSessionKey ?? _mountedThreadId;
        var forceRemount = !string.IsNullOrEmpty(pendingSessionKey);
        var newDrafts = provider is not null && composerFactory is not null
            ? TakePendingDrafts(provider) : [];
        if (_reactorHost is not null && ReferenceEquals(_mountedProvider, provider))
            foreach (var draft in newDrafts)
                _reactorHost.RegisterDraft(draft);
        if (forceRemount && _reactorHost is not null
            && ReferenceEquals(_mountedProvider, provider)
            && _reactorHost.TrySelectSession(pendingSessionKey!))
        {
            _mountedThreadId = pendingSessionKey;
            _shownConversation.HandedOff(pendingSessionKey!);
            forceRemount = false;
        }

        CurrentApp.ChatSpeech?.SetSpeechTarget(pendingSessionKey ?? _reactorHost?.CurrentThreadId ?? threadIdToMount);

        if (_reactorHost is not null
            && ReferenceEquals(_mountedProvider, provider)
            && !forceRemount)
        {
            PlaceholderPanel.Visibility = Visibility.Collapsed;
            ChatHost.Visibility = Visibility.Visible;
            // Check for pending auto-start voice even when already mounted
            ConsumePendingVoice();
            return;
        }

        DisposeReactorHost();

        if (provider is null || composerFactory is null)
        {
            _pendingSessionKey = threadIdToMount;
            // If we already have a mounted chat, keep it visible rather than
            // flashing the disconnected placeholder. The ChatProviderChanged
            // event will remount when the provider becomes available again.
            if (_reactorHost is not null)
                return;

            PlaceholderPanel.Visibility = Visibility.Visible;
            ChatHost.Visibility = Visibility.Collapsed;
            return;
        }

        PlaceholderPanel.Visibility = Visibility.Collapsed;
        ChatHost.Visibility = Visibility.Visible;
        var ownerWindow = _ownerWindow ?? throw new InvalidOperationException("Chat requires an owning window.");
        _shownConversation.Mounting(provider);
        MountedReactorChat? mountedHost = null;
        var composerSession = ReactorChatHostExtensions.CreateComposerSession(
            ChatHost,
            composerFactory,
            provider,
            onVoiceRequest: VoiceTranscribeAsync,
            onAttachClick: OnAttachClicked,
            onSpeakerMuteChanged: muted => _ = OnSpeakerMuteChangedAsync(muted),
            initialMuted: ShouldStartSpeakerMuted(CurrentApp.Settings),
            onSandboxSettingsClick: () => CurrentApp.ShowHub("sandbox"),
            onSessionNavigationStarting: () =>
            {
                if (_pageActive && ReferenceEquals(_reactorHost, mountedHost))
                {
                    CurrentApp.ChatSpeech?.StopGatewaySpeaking();
                    InvalidateNativeSetupForNavigation();
                }
            },
            onSessionSelected: (sessionKey, previousSessionKey) =>
            {
                if (ReferenceEquals(_reactorHost, mountedHost))
                    OnComposerSessionSelected(sessionKey, previousSessionKey);
            },
            onSpeechTargetChanged: sessionKey =>
            {
                if (_pageActive && !_sessionRemoved && ReferenceEquals(_reactorHost, mountedHost))
                    CurrentApp.ChatSpeech?.SetSpeechTarget(sessionKey);
                RenderedSessionChanged?.Invoke();
            },
            onSessionCreated: sessionKey => RememberCreatedSession(provider, sessionKey),
            onSessionPromoted: (draftKey, sessionKey) =>
                OnComposerSessionPromoted(provider, draftKey, sessionKey),
            onComposerChanged: () => OnComposerChanged(provider),
            onViewedChatChanged: _ =>
            {
                if (!ReferenceEquals(_reactorHost, mountedHost)) return;
                _shownConversation.ComposerRendered();
                _shownConversation.ComposerShows(_reactorHost?.ShowsListedChat == true, _reactorHost?.CurrentThreadId);
                ViewedChatChanged?.Invoke();
            },
            onDeclarationChanged: () =>
            {
                if (!ReferenceEquals(_reactorHost, mountedHost)) return;
                _shownConversation.ComposerShows(_reactorHost?.ShowsListedChat == true, _reactorHost?.CurrentThreadId);
                ViewedChatChanged?.Invoke();
            });
        foreach (var draft in newDrafts)
            composerSession.Controller.RegisterDraft(draft);
        foreach (var key in _knownCreatedSessionKeys)
            composerSession.Placement?.MarkCreatedSession(key);
        mountedHost = ownerWindow.MountReactorChat(
            ChatHost,
            provider,
            composerSession,
            initialThreadId: threadIdToMount,
            onReadAloud: readAloud,
            onStopSpeaking: () => app?.StopChatSpeaking(),
            initialThreadIsExplicitSelection: !string.IsNullOrEmpty(pendingSessionKey),
            userDisplayName: _userDisplayName,
            userProfilePicture: _userProfilePicture,
            agentRosterSource: app?.AppState,
            dashboards: _dashboards,
            askOpenClawAvailable: _askOpenClawAvailable);
        _reactorHost = mountedHost;
        _mountedProvider = provider;
        _mountedThreadId = threadIdToMount;
        _composerHadUnsentContent = mountedHost.HasUnsentComposerContent;
        ConversationPanelsChanged?.Invoke();
        if (!string.IsNullOrEmpty(pendingSessionKey))
            _shownConversation.HandedOff(pendingSessionKey);
        // The first projection may have run inside Mount, before this host became current.
        if (mountedHost.ViewedChat is not null)
            _shownConversation.ComposerRendered();
        _shownConversation.ComposerShows(mountedHost.ShowsListedChat, mountedHost.CurrentThreadId);
        ViewedChatChanged?.Invoke();
        CurrentApp.ChatSpeech?.SetSpeechTarget(_reactorHost?.CurrentThreadId ?? threadIdToMount);

        ConsumePendingVoice();
    }

    private IChatDataProvider? ResolveChatProvider(App? app)
    {
        if (app?.ChatProvider is { } liveProvider)
            return liveProvider;

        // The accessibility suite launches an isolated app process without a
        // gateway. Mount a deterministic provider only under its explicit
        // test flag so Axe scans the real Reactor timeline and composer,
        // not merely the disconnected page shell.
        if (Environment.GetEnvironmentVariable("OPENCLAW_ACCESSIBILITY_TEST_CHAT") == "1"
            && Environment.GetEnvironmentVariable("OPENCLAW_TRAY_DATA_DIR") is { Length: > 0 } dataDirectory)
        {
            if (string.Equals(
                    Environment.GetEnvironmentVariable(
                        "OPENCLAW_ACCESSIBILITY_TEST_CHAT_FIXTURE"),
                    AccessibilityHistoryCollisionFixture.FixtureName,
                    StringComparison.Ordinal))
            {
                return _accessibilityTestProvider ??=
                    AccessibilityHistoryCollisionFixture.Create(
                        dataDirectory,
                        action => DispatcherQueue.TryEnqueue(() => action()));
            }

            return _accessibilityTestProvider ??= new AccessibilityChatDataProvider();
        }

        return null;
    }

    private sealed class AccessibilityChatDataProvider : IChatDataProvider
    {
        private const string DefaultThreadId = "accessibility-main";
        private const string MainThreadId = "agent:main:main";
        private const string ForkThreadId = "agent:main:fork";
        private static readonly ChatDataSnapshot Snapshot = CreateSnapshot();

        public string DisplayName => "Accessibility test chat";

        public event EventHandler<ChatDataChangedEventArgs>? Changed
        {
            add { }
            remove { }
        }

        public event EventHandler<ChatProviderNotificationEventArgs>? NotificationRequested
        {
            add { }
            remove { }
        }

        public Task<ChatDataSnapshot> LoadAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Snapshot);

        public Task SendMessageAsync(
            string threadId,
            string message,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task StopResponseAsync(string threadId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task SetThreadSuspendedAsync(string threadId, bool suspended, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteThreadAsync(string threadId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task SetModelAsync(string threadId, string model, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task SetThinkingLevelAsync(string threadId, string thinkingLevel, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task SetPermissionModeAsync(string threadId, bool allowAll, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RespondToPermissionAsync(
            string threadId,
            string requestId,
            string action,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static ChatDataSnapshot CreateSnapshot()
        {
            static ChatTimelineState CreateTimeline(string id)
            {
                var timeline = ChatTimelineState.Initial() with
                {
                    Entries = ChatTimelineState.Initial().Entries
                        .Add(new ChatTimelineItem(
                            $"accessibility-user-{id}",
                            ChatTimelineItemKind.User,
                            $"Verify the native chat surface. Session: {id}."))
                        .Add(new ChatTimelineItem(
                            $"accessibility-assistant-{id}",
                            ChatTimelineItemKind.Assistant,
                            "The timeline and composer are ready.")),
                    NextId = 3,
                    HistoryLoaded = true,
                };

                if (!string.Equals(id, DefaultThreadId, StringComparison.Ordinal))
                    return timeline;

                timeline = ChatTimelineReducer.Apply(
                    timeline,
                    new ChatToolStartEvent(
                        "Tool",
                        "Tool",
                        ToolCallId: "proof-parent-bash",
                        IdentityStrength: ChatToolIdentityStrength.Fallback,
                        RunId: "proof-run-bash"));
                timeline = ChatTimelineReducer.Apply(
                    timeline,
                    new ChatToolPresentationEvent(
                        "proof-parent-bash",
                        "Bash",
                        ChatToolIdentityStrength.Specific,
                        new JsonObject
                        {
                            ["command"] = "powershell -NoProfile -Command Get-ChildItem .\\src",
                        },
                        ChildToolCallId: "proof-child-bash",
                        RunId: "proof-run-bash"));
                timeline = ChatTimelineReducer.Apply(
                    timeline,
                    new ChatToolOutputEvent(
                        "Synthetic output only.",
                        "proof-child-bash",
                        "proof-run-bash"));

                timeline = ChatTimelineReducer.Apply(
                    timeline,
                    new ChatToolStartEvent(
                        "Tool",
                        "Tool",
                        ToolCallId: "proof-parent-patch",
                        IdentityStrength: ChatToolIdentityStrength.Fallback,
                        RunId: "proof-run-patch"));
                timeline = ChatTimelineReducer.Apply(
                    timeline,
                    new ChatToolPresentationEvent(
                        "proof-parent-patch",
                        "Apply Patch",
                        ChatToolIdentityStrength.Specific,
                        new JsonObject
                        {
                            ["file_path"] = "src\\OpenClaw.Chat\\ChatTimelineReducer.cs",
                        },
                        ChildToolCallId: "proof-child-patch",
                        RunId: "proof-run-patch"));
                timeline = ChatTimelineReducer.Apply(
                    timeline,
                    new ChatToolOutputEvent(
                        string.Empty,
                        "proof-parent-patch",
                        "proof-run-patch"));

                timeline = ChatTimelineReducer.Apply(
                    timeline,
                    new ChatToolStartEvent(
                        "Untrusted command title omitted",
                        "Tool",
                        new JsonObject
                        {
                            ["command"] = "[redacted]",
                        },
                        ToolCallId: "proof-parent-untrusted",
                        IdentityStrength: ChatToolIdentityStrength.Fallback,
                        RunId: "proof-run-untrusted"));
                timeline = ChatTimelineReducer.Apply(
                    timeline,
                    new ChatToolOutputEvent(
                        string.Empty,
                        "proof-parent-untrusted",
                        "proof-run-untrusted"));
                return ChatTimelineReducer.Apply(timeline, new ChatTurnEndEvent());
            }

            return new ChatDataSnapshot(
                [
                    new ChatThread
                    {
                        Id = DefaultThreadId,
                        Title = "Accessibility session",
                        Status = ChatThreadStatus.Running,
                        Activity = ChatActivity.Idle,
                        Model = "test-model",
                    },
                    new ChatThread
                    {
                        Id = MainThreadId,
                        Title = $"Route target: {MainThreadId}",
                        Status = ChatThreadStatus.Running,
                        Activity = ChatActivity.Idle,
                        Model = "test-model",
                    },
                    new ChatThread
                    {
                        Id = ForkThreadId,
                        Title = $"Route target: {ForkThreadId}",
                        Status = ChatThreadStatus.Running,
                        Activity = ChatActivity.Idle,
                        Model = "test-model",
                    },
                ],
                new Dictionary<string, ChatTimelineState>
                {
                    [DefaultThreadId] = CreateTimeline(DefaultThreadId),
                    [MainThreadId] = CreateTimeline(MainThreadId),
                    [ForkThreadId] = CreateTimeline(ForkThreadId),
                },
                DefaultThreadId,
                "Connected (accessibility test)",
                ["test-model"],
                new ChatComposeTarget(DefaultThreadId, IsReady: true));
        }
    }

    private async Task ApplyWebViewSurfaceAsync(SettingsManager settings, int generation)
    {
        InteractiveGatewayCredential? credential = null;
        await s_chatCredentialGate.WaitAsync();
        try
        {
            // A newer apply (session switch, settings or provider change) or an unload superseded
            // this request; skip the wsl.exe-backed provenance check entirely.
            if (generation != _surfaceGeneration) return;
            // Capture on the UI thread (continuation resumes here); resolve off it.
            var registry = CurrentApp.Registry;
            var authorizer = CurrentApp.InteractiveEndpointAuthorizer;
            var gatewayUrl = settings.GetLegacyCredentialGatewayUrlOrNull();
            var legacyToken = settings.LegacyToken;
            var legacyBootstrapToken = settings.LegacyBootstrapToken;
            credential = await Task.Run(() => ResolveChatCredential(
                registry, authorizer, gatewayUrl, legacyToken, legacyBootstrapToken));
        }
        catch (Exception ex)
        {
            Logger.Warn($"[ChatPage] Chat credential resolution failed ({ex.GetType().Name}).");
        }
        finally
        {
            s_chatCredentialGate.Release();
        }
        if (generation != _surfaceGeneration) return;
        _chatUrl = credential is { IsBootstrapToken: false }
            ? ChatSurfaceResolver.BuildChatUrl(credential.GatewayUrl, credential.Token)
            : null;
        ShowWebViewSurface(credential);
    }

    private void ShowWebViewSurface(InteractiveGatewayCredential? credential)
    {
        if (HasUnsentComposerContent)
        {
            ShowReactorSurface();
            return;
        }

        _pendingVoice.Cancel();
        // Consume pending session key for WebView mode.
        var pendingSessionKey = _pendingSessionKey
            ?? _deferredWebViewSessionKey
            ?? (App.Current as App)?.PendingChatSessionKey;
        _deferredWebViewSessionKey = null;
        if (!string.IsNullOrEmpty(pendingSessionKey))
        {
            _pendingSessionKey = null;
            // The web client shows and declares this session; the native composer will not be asked.
            _shownConversation.EndUnhandedRequest();
            if (App.Current is App currentApp)
            {
                currentApp.PendingChatSessionKey = null;
                currentApp.PendingChatDashboardSessionKey = null;
            }
            _dashboards?.CancelPendingOpen();
            _pendingWebViewSessionKey = pendingSessionKey;
        }
        else
        {
            _pendingWebViewSessionKey = null;
        }

        // Tear down native chat (so the WebView2 owns the row) and (re)init WebView2.
        _webViewMode = true;
        DisposeReactorHost();

        ChatHost.Visibility = Visibility.Collapsed;
        PlaceholderPanel.Visibility = Visibility.Collapsed;
        ToolbarBorder.Visibility = Visibility.Visible;
        HomeButton.Visibility = Visibility.Visible;
        RefreshButton.Visibility = Visibility.Visible;
        DevToolsButton.Visibility = Visibility.Visible;

        if (_webViewInitialized)
        {
            // Already initialized: always re-navigate so a settings change
            // (token / gateway URL) reaches the WebView.
            if (!NavigateWebViewToCurrentChatUrl())
                ShowMissingChatCredentialError();
            return;
        }

        if (credential is null)
        {
            ShowMissingChatCredentialError();
            return;
        }

        _ = InitializeWebViewAsync(credential, _surfaceGeneration);
    }

    private bool NavigateWebViewToCurrentChatUrl()
    {
        if (_sessionRemoved || string.IsNullOrEmpty(_chatUrl) || WebView.CoreWebView2 is null)
            return false;

        ChatPagePanelStates.ApplyShowingWebView(PanelHost);

        var url = _chatUrl;
        if (!string.IsNullOrEmpty(_pendingWebViewSessionKey))
        {
            url = ChatSurfaceResolver.BuildChatUrlForSession(_chatUrl, _pendingWebViewSessionKey);
            _pendingWebViewSessionKey = null;
        }

        ErrorPanel.Visibility = Visibility.Collapsed;
        WebView.Visibility = Visibility.Visible;
        WebView.CoreWebView2.Navigate(url);
        return true;
    }

    private void ShowMissingChatCredentialError()
    {
        StopWebViewNavigation();
        LoadingRing.IsActive = false;
        LoadingRing.Visibility = Visibility.Collapsed;
        WebView.Visibility = Visibility.Collapsed;
        PlaceholderPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Visible;
        ErrorText.Text = LocalizationHelper.GetString("ChatPage_OpenConnectionSettings");
    }

    private void StopWebViewNavigation()
    {
        try
        {
            WebView.CoreWebView2?.Stop();
            WebView.CoreWebView2?.Navigate("about:blank");
        }
        catch (Exception ex)
        {
            Logger.Warn($"ChatPage WebView stop failed: {ex.Message}");
        }
    }

    private void DisposeReactorHost()
    {
        var host = _reactorHost;
        _reactorHost = null;
        _mountedProvider = null;
        _mountedThreadId = null;
        try { host?.Dispose(); }
        catch (Exception ex) { Logger.Debug($"ChatPage: Reactor host dispose tear-down race: {ex.Message}"); }
        if (host is not null) ConversationPanelsChanged?.Invoke();
    }

    private async Task InitializeWebViewAsync(InteractiveGatewayCredential credential, int generation)
    {
        try
        {
            if (credential.IsBootstrapToken)
            {
                PlaceholderPanel.Visibility = Visibility.Collapsed;
                ErrorPanel.Visibility = Visibility.Visible;
                ErrorText.Text = LocalizationHelper.GetString("ChatPage_GatewayPairingIncomplete");
                return;
            }

            if (!GatewayChatHelper.TryBuildChatUrl(credential.GatewayUrl, credential.Token, out var chatUrl, out var errorMessage))
            {
                PlaceholderPanel.Visibility = Visibility.Collapsed;
                ErrorPanel.Visibility = Visibility.Visible;
                ErrorText.Text = errorMessage;
                return;
            }
            _chatUrl = chatUrl;

            PlaceholderPanel.Visibility = Visibility.Collapsed;
            ErrorPanel.Visibility = Visibility.Collapsed;
            WebView.Visibility = Visibility.Collapsed;
            WaitingPanel.Visibility = Visibility.Visible;
            WaitingStatusText.Text = LocalizationHelper.GetString("ChatPage_ChatSurfaceComingOnline");
            RetryChatButton.Visibility = Visibility.Collapsed;
            LoadingRing.IsActive = true;
            LoadingRing.Visibility = Visibility.Visible;

            await GatewayChatHelper.InitializeWebView2Async(WebView);
            if (_sessionRemoved || generation != _surfaceGeneration)
                return;
            _webViewInitialized = true;

            _navCompletedHandler = (s, e) =>
            {
                if (_sessionRemoved || !_webViewMode)
                    return;
                LoadingRing.IsActive = false;
                LoadingRing.Visibility = Visibility.Collapsed;

                if (e.IsSuccess)
                {
                    // Hide the web Control UI sidebar — Hub NavigationView handles top-level nav.
                    _ = WebView.CoreWebView2.ExecuteScriptAsync(@"
                        (function() {
                            var style = document.createElement('style');
                            style.textContent = 'nav, [data-sidebar], .sidebar, aside { display: none !important; } main, [data-main], .main-content { margin-left: 0 !important; width: 100% !important; max-width: 100% !important; }';
                            document.head.appendChild(style);
                        })();
                    ");
                    ChatPagePanelStates.ApplyShowingWebView(PanelHost);
                    _ = CaptureVisualTestChatAsync();
                }
                else if (e.WebErrorStatus == CoreWebView2WebErrorStatus.ConnectionAborted ||
                         e.WebErrorStatus == CoreWebView2WebErrorStatus.CannotConnect ||
                         e.WebErrorStatus == CoreWebView2WebErrorStatus.ConnectionReset ||
                         e.WebErrorStatus == CoreWebView2WebErrorStatus.ServerUnreachable)
                {
                    ChatPagePanelStates.ApplyShowingError(PanelHost);
                    ErrorText.Text = string.Format(LocalizationHelper.GetString("ChatPage_CannotConnectToGateway"), credential.GatewayUrl);
                }
            };
            WebView.CoreWebView2.NavigationCompleted += _navCompletedHandler;

            _navStartingHandler = (s, e) =>
            {
                if (_sessionRemoved || !_webViewMode)
                    return;
                LoadingRing.IsActive = true;
                LoadingRing.Visibility = Visibility.Visible;
            };
            WebView.CoreWebView2.NavigationStarting += _navStartingHandler;

            _connectionManager = CurrentApp.ConnectionManager;
            _navigationCts?.Cancel();
            _navigationCts = new CancellationTokenSource();
            _ = NavigateWhenChatReadyAsync(_connectionManager, credential.GatewayUrl, _navigationCts.Token);
        }
        catch (Exception ex)
        {
            if (_sessionRemoved || generation != _surfaceGeneration)
            {
                Logger.Warn($"[ChatPage] Superseded WebView initialization failed ({ex.GetType().Name}).");
                return;
            }
            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;
            PlaceholderPanel.Visibility = Visibility.Collapsed;
            WebView.Visibility = Visibility.Collapsed;
            ErrorPanel.Visibility = Visibility.Visible;
            ErrorText.Text = string.Format(LocalizationHelper.GetString("ChatPage_WebView2InitFailed"), ex.Message);
        }
    }

    private async Task NavigateWhenChatReadyAsync(
        IGatewayConnectionManager? connectionManager,
        string gatewayUrl,
        CancellationToken cancellationToken)
    {
        if (_navigationStarted) return;

        try
        {
            Logger.Info("[ChatPage] Waiting for operator handshake before chat navigation");
            var ready = await ChatNavigationReadiness.WaitForOperatorHandshakeAsync(connectionManager, TimeSpan.FromSeconds(30), cancellationToken);
            if (!ready)
            {
                ShowChatReadinessFailure(LocalizationHelper.GetString("ChatPage_TimedOutHandshake"));
                Logger.Warn("[ChatPage] Timed out waiting for operator handshake before chat navigation");
                return;
            }

            Logger.Info("[ChatPage] Operator handshake ready; probing chat HTTP surface");
            ready = await ProbeChatSurfaceAsync(_chatUrl!, TimeSpan.FromSeconds(30), cancellationToken);
            if (!ready)
            {
                ShowChatReadinessFailure(string.Format(LocalizationHelper.GetString("ChatPage_TimedOutChat"), gatewayUrl));
                Logger.Warn("[ChatPage] Timed out waiting for chat HTTP surface before navigation");
                return;
            }

            WaitingStatusText.Text = LocalizationHelper.GetString("ChatPage_ChatReady");
            var app = (App)Application.Current;
            var bootstrapped = await OnboardingChatBootstrapper.BootstrapAsync(
                connectionManager?.OperatorClient,
                app.Settings,
                TimeSpan.FromSeconds(90),
                cancellationToken,
                registry: app.Registry).ConfigureAwait(true);
            if (!bootstrapped && !app.Settings.HasInjectedFirstRunBootstrap)
            {
                Logger.Warn("[ChatPage] Gateway hatching bootstrap did not complete; navigating to empty chat");
            }

            if (cancellationToken.IsCancellationRequested || _navigationStarted) return;

            _navigationStarted = true;
            ChatPagePanelStates.ApplyShowingWebView(PanelHost);
            Logger.Info("[ChatPage] Chat HTTP surface is serving; navigating WebView");
            if (!NavigateWebViewToCurrentChatUrl())
                ShowMissingChatCredentialError();
        }
        // slopwatch-ignore: SW003 Shutdown cancellation or disposal is expected and the caller already preserves the safe state.
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ShowChatReadinessFailure(string.Format(LocalizationHelper.GetString("ChatPage_ChatFailedToStart"), ex.Message));
            Logger.Warn($"[ChatPage] Chat readiness wait failed: {ex.Message}");
        }
    }

    private static async Task<bool> ProbeChatSurfaceAsync(string chatUrl, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        var attempts = 0;
        using var http = ChatReadinessClient.Create(chatUrl);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            attempts++;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, chatUrl);
                using var response = await http.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(true);

                if (ChatReadinessClient.IsReadyStatusCode(response.StatusCode))
                    return true;

                Logger.Warn($"[ChatPage] Chat readiness probe attempt {attempts} returned {(int)response.StatusCode}");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
            {
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    throw;
                Logger.Warn($"[ChatPage] Chat readiness probe attempt {attempts} failed: {ex.Message}");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(true);
        }

        return false;
    }

    private void ShowChatReadinessFailure(string message)
    {
        LoadingRing.IsActive = false;
        ChatPagePanelStates.ApplyShowingReadinessFailure(PanelHost);
        WaitingStatusText.Text = message;
    }

    private async Task CaptureVisualTestChatAsync()
    {
        if (Environment.GetEnvironmentVariable("OPENCLAW_VISUAL_TEST") != "1") return;
        if (WebView.CoreWebView2 == null) return;

        try
        {
            await Task.Delay(5000);
            var outputDir = Environment.GetEnvironmentVariable("OPENCLAW_VISUAL_TEST_DIR");
            if (string.IsNullOrWhiteSpace(outputDir)) return;

            Directory.CreateDirectory(outputDir);
            var path = Path.Combine(outputDir, $"chat-{DateTime.Now:yyyyMMddHHmmss}.png");
            using var stream = new InMemoryRandomAccessStream();
            await WebView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
            stream.Seek(0);
            var reader = new DataReader(stream);
            await reader.LoadAsync((uint)stream.Size);
            var bytes = new byte[stream.Size];
            reader.ReadBytes(bytes);
            await File.WriteAllBytesAsync(path, bytes);
            Logger.Info($"[VisualTest] Captured chat WebView {path}");
        }
        catch (Exception ex)
        {
            Logger.Warn($"[VisualTest] Chat WebView capture failed: {ex.Message}");
        }
    }

    private static bool TryBuildChatUrl(string gatewayUrl, string token, out string url, out string errorMessage)
    {
        url = string.Empty;
        errorMessage = string.Empty;

        if (!GatewayUrlHelper.TryNormalizeWebSocketUrl(gatewayUrl, out var normalizedUrl) ||
            !Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var gatewayUri))
        {
            errorMessage = string.Format(LocalizationHelper.GetString("ChatPage_InvalidGatewayUrl"), gatewayUrl);
            return false;
        }

        var scheme = gatewayUri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
        var builder = new UriBuilder(gatewayUri) { Scheme = scheme, Port = gatewayUri.Port };
        var baseUrl = builder.Uri.GetLeftPart(UriPartial.Authority);
        url = $"{baseUrl}?token={Uri.EscapeDataString(token)}";
        return true;
    }

    private void OnHome(object sender, RoutedEventArgs e)
    {
        if (_webViewMode && _webViewInitialized && !string.IsNullOrEmpty(_chatUrl))
            WebView.CoreWebView2?.Navigate(_chatUrl);
    }

    private void OnRefresh(object sender, RoutedEventArgs e)
    {
        if (_webViewMode && _webViewInitialized)
            WebView.CoreWebView2?.Reload();
    }

    private void OnDevTools(object sender, RoutedEventArgs e)
    {
        if (_webViewMode && _webViewInitialized)
            WebView.CoreWebView2?.OpenDevToolsWindow();
    }

    private void OnPopout(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_chatUrl)) return;
        try { Process.Start(new ProcessStartInfo(_chatUrl) { UseShellExecute = true }); }
        catch (Exception ex) { Logger.Warn($"ChatPage: popout shell launch failed for url: {ex.Message}"); }
    }

    private void OnRetryChat(object sender, RoutedEventArgs e)
    {
        if (!_webViewInitialized || string.IsNullOrEmpty(_chatUrl))
            return;

        _navigationStarted = false;
        _navigationCts?.Cancel();
        _navigationCts = new CancellationTokenSource();
        ChatPagePanelStates.ApplyShowingRetryInProgress(PanelHost);
        LoadingRing.IsActive = true;
        _ = NavigateWhenChatReadyAsync(_connectionManager, CurrentApp.Registry?.GetById(CurrentApp.Registry.ActiveGatewayId ?? "")?.Url ?? "gateway", _navigationCts.Token);
    }

    private async Task<string?> VoiceTranscribeAsync(CancellationToken cancellationToken, Action? onRecordingStarted)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_pageActive) return null;
        var generation = _surfaceGeneration;
        if (CurrentApp.Settings?.NodeSttEnabled != true)
        {
            await ShowVoiceSettingsDialogAsync(
                LocalizationHelper.GetString("ChatVoiceDialog_InputOffTitle"),
                LocalizationHelper.GetString("ChatVoiceDialog_InputOffMessage"),
                LocalizationHelper.GetString("ChatVoiceDialog_OpenPermissionsSettings"),
                NavigateToPermissionsSettings);
            return null;
        }

        var voiceService = CurrentApp.VoiceServiceInstance;
        var host = _reactorHost;
        if (voiceService is null)
        {
            await ShowVoiceSettingsDialogAsync(
                LocalizationHelper.GetString("ChatVoiceDialog_InputOffTitle"),
                LocalizationHelper.GetString("ChatVoiceDialog_InputOffMessage"),
                LocalizationHelper.GetString("ChatVoiceDialog_OpenPermissionsSettings"),
                NavigateToPermissionsSettings);
            return null;
        }

        // If the STT model isn't downloaded yet, prompt the user and open voice settings.
        if (!voiceService.IsModelDownloaded)
        {
            await ShowVoiceSettingsDialogAsync(
                LocalizationHelper.GetString("ChatVoiceDialog_ModelRequiredTitle"),
                LocalizationHelper.GetString("ChatVoiceDialog_ModelRequiredMessage"),
                LocalizationHelper.GetString("ChatVoiceDialog_OpenVoiceSettings"),
                NavigateToVoiceSettings);
            return null;
        }

        // A partial is posted to the dispatcher and can run after the listen returns,
        // including after a fresh recording has already shown its own preview.
        var preview = new VoiceCapturePreviewGate();
        bool IsCurrentCapture() => !cancellationToken.IsCancellationRequested && _pageActive &&
            generation == _surfaceGeneration && ReferenceEquals(host, _reactorHost);
        void OnTranscription(string text) => preview.Post(
            body => { DispatcherQueue.TryEnqueue(() => body()); },
            IsCurrentCapture,
            () => host?.SetVoiceTranscript(text));
        void OnAudioLevel(float level) => preview.Post(
            body => { DispatcherQueue.TryEnqueue(() => body()); },
            IsCurrentCapture,
            () => host?.SetVoiceAudioLevel(level));

        onRecordingStarted?.Invoke();
        try
        {
            var args = new SttListenArgs
            {
                TimeoutMs = 120_000,
                Language = ""
            };
            var result = await voiceService.ListenOnceAsync(args, cancellationToken, OnTranscription, OnAudioLevel);
            return result?.Text;
        }
        finally
        {
            // Stop cancels the token before this runs. Still clear this surface.
            preview.Complete(
                _pageActive && generation == _surfaceGeneration && ReferenceEquals(host, _reactorHost),
                () =>
                {
                    host?.SetVoiceTranscript(null);
                    host?.SetVoiceAudioLevel(0f);
                });
        }
    }

    private async Task ReadChatTextAloudAsync(string text)
    {
        if (!await EnsureTtsReadyForChatAsync())
            return;

        await CurrentApp.SpeakChatTextAsync(text);
    }

    private async Task OnSpeakerMuteChangedAsync(bool muted)
    {
        if (!await _speakerMuteGate.WaitAsync(0))
            return;

        try
        {
            if (muted)
            {
                (App.Current as App)?.SetChatSpeakerMuted(true);
                return;
            }

            if (IsTtsReadyForChat())
            {
                (App.Current as App)?.SetChatSpeakerMuted(false);
                return;
            }

            (App.Current as App)?.SetChatSpeakerMuted(true);
            _reactorHost?.SetSpeakerMuted(true);
            await ShowTtsUnavailableDialogAsync();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Speaker mute change failed: {ex.Message}");
        }
        finally
        {
            _speakerMuteGate.Release();
        }
    }

    private async Task<bool> EnsureTtsReadyForChatAsync()
    {
        if (IsTtsReadyForChat())
            return true;

        await ShowTtsUnavailableDialogAsync();
        return false;
    }

    private static bool IsTtsReadyForChat()
    {
        return SpeechSetupReadiness.IsChatTtsPlaybackReady(CurrentApp.Settings);
    }

    private async Task ShowTtsUnavailableDialogAsync()
    {
        await ShowVoiceSettingsDialogAsync(
            LocalizationHelper.GetString("ChatVoiceDialog_OutputOffTitle"),
            LocalizationHelper.GetString("ChatVoiceDialog_OutputOffMessage"),
            LocalizationHelper.GetString("ChatVoiceDialog_OpenPermissionsSettings"),
            NavigateToPermissionsSettings);
    }

    private static bool ShouldStartSpeakerMuted(SettingsManager? settings)
    {
        return !SpeechSetupReadiness.IsAutomaticChatTtsEnabled(settings);
    }

    private async Task ShowVoiceSettingsDialogAsync(string title, string message, string primaryButtonText, Action openSettings)
    {
        if (Interlocked.Exchange(ref _voiceSettingsDialogOpen, 1) == 1)
            return;

        var tcs = new TaskCompletionSource();
        if (DispatcherQueue is null || !DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                var dialog = new ContentDialog
                {
                    Title = title,
                    Content = message,
                    PrimaryButtonText = primaryButtonText,
                    CloseButtonText = LocalizationHelper.GetString("ChatVoiceDialog_Dismiss"),
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = Content?.XamlRoot
                };
                dialog.Opened += (s, _) =>
                {
                    if (s is ContentDialog d)
                    {
                        foreach (var popup in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(d.XamlRoot))
                        {
                            if (popup.Child is UIElement overlay && overlay != d)
                            {
                                overlay.Tapped += (_, _) => d.Hide();
                                break;
                            }
                        }
                    }
                };

                if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                    openSettings();
            }
            catch (InvalidOperationException ex)
            {
                Logger.Warn($"Voice settings dialog could not be shown: {ex.Message}");
            }
            finally
            {
                tcs.TrySetResult();
            }
        }))
        {
            Interlocked.Exchange(ref _voiceSettingsDialogOpen, 0);
            return;
        }

        try
        {
            await tcs.Task;
        }
        finally
        {
            Interlocked.Exchange(ref _voiceSettingsDialogOpen, 0);
        }
    }

    private void NavigateToVoiceSettings()
    {
        ((IAppCommands)CurrentApp).Navigate("voice");
    }

    private void NavigateToPermissionsSettings()
    {
        ((IAppCommands)CurrentApp).Navigate("permissions");
    }

    private void OnAttachClicked(Action<IReadOnlyList<ChatAttachment>> addAttachments)
    {
        Logger.Info("[ChatPage] OnAttachClicked invoked");
        _ = PickAndAttachFileAsync(addAttachments);
    }

    private async Task PickAndAttachFileAsync(
        Action<IReadOnlyList<ChatAttachment>> addAttachments)
    {
        try
        {
            if (_ownerWindow is null)
            {
                throw new InvalidOperationException("Chat has no owning window for the attachment picker.");
            }

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_ownerWindow);
            var paths = await Win32FilePickerHelper.PickMultipleFilesAsync(hwnd, LocalizationHelper.GetString("ChatPage_AttachFile"));

            if (paths.Count == 0)
            {
                Logger.Info("[ChatPage] File picker cancelled by user");
                return;
            }

            var attachments = new List<ChatAttachment>(paths.Count);
            foreach (var path in paths)
            {
                Logger.Info($"[ChatPage] File selected: {path}");
                attachments.Add(await ChatAttachment.FromFileAsync(path));
            }
            addAttachments(attachments);
        }
        catch (InvalidOperationException ex)
        {
            Logger.Warn($"[ChatPage] Attachment rejected: {ex.Message}");
            await ShowAttachmentErrorAsync(ex.Message);
        }
        catch (Exception ex)
        {
            Logger.Error($"[ChatPage] File picker error: {ex}");
        }
    }

    private async Task ShowAttachmentErrorAsync(string message)
    {
        try
        {
            var dialog = new ContentDialog
            {
                Title = LocalizationHelper.GetString("ChatPage_CannotAttachFile"),
                Content = message,
                CloseButtonText = LocalizationHelper.GetString("ChatPage_OK"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = this.XamlRoot
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex) { Logger.Debug($"ChatPage: dialog display failed (already logged upstream): {ex.Message}"); }
    }

    // WinUI adapter for ChatPagePanelStates. Maps the pure ChatPanelVisibility
    // enum onto Microsoft.UI.Xaml.Visibility on the named ChatPage panels so
    // panel-transition logic can be unit-tested without a WinUI runtime.
    //
    // All setters mutate UIElement.Visibility and therefore must run on the
    // UI thread; Debug.Assert enforces this in debug builds. The owning
    // ChatPage's PanelHost lazy init is also UI-thread-only by construction
    // (only called from event handlers and UI flows that already dispatch).
    private sealed class ChatPagePanelHost : IChatPagePanelHost
    {
        private readonly ChatPage _page;
        public ChatPagePanelHost(ChatPage page) => _page = page;

        public ChatPanelVisibility WebView
        {
            get => From(_page.WebView.Visibility);
            set { AssertUiThread(); _page.WebView.Visibility = To(value); }
        }

        public ChatPanelVisibility ErrorPanel
        {
            get => From(_page.ErrorPanel.Visibility);
            set { AssertUiThread(); _page.ErrorPanel.Visibility = To(value); }
        }

        public ChatPanelVisibility WaitingPanel
        {
            get => From(_page.WaitingPanel.Visibility);
            set { AssertUiThread(); _page.WaitingPanel.Visibility = To(value); }
        }

        public ChatPanelVisibility RetryChatButton
        {
            get => From(_page.RetryChatButton.Visibility);
            set { AssertUiThread(); _page.RetryChatButton.Visibility = To(value); }
        }

        public ChatPanelVisibility LoadingRing
        {
            get => From(_page.LoadingRing.Visibility);
            set { AssertUiThread(); _page.LoadingRing.Visibility = To(value); }
        }

        public ChatPanelVisibility PlaceholderPanel
        {
            get => From(_page.PlaceholderPanel.Visibility);
            set { AssertUiThread(); _page.PlaceholderPanel.Visibility = To(value); }
        }

        private void AssertUiThread()
        {
            // Null DispatcherQueue is itself an anomaly during a setter call
            // (means the page is detached or torn down) -- default to false
            // so the assert fires loudly instead of silently passing.
            System.Diagnostics.Debug.Assert(
                _page.DispatcherQueue?.HasThreadAccess ?? false,
                "ChatPagePanelHost mutated off the UI thread (or DispatcherQueue is null)");
        }

        private static ChatPanelVisibility From(Visibility v) =>
            v == Visibility.Visible ? ChatPanelVisibility.Visible : ChatPanelVisibility.Collapsed;

        private static Visibility To(ChatPanelVisibility v) =>
            v == ChatPanelVisibility.Visible ? Visibility.Visible : Visibility.Collapsed;
    }
}
