using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClaw.TestSupport;
using OpenClaw.Tray.Tests.Presentation;
using OpenClawTray.Chat;
using OpenClawTray.Presentation;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests.Chat;

/// <summary>
/// A switch to another saved Gateway, from the operator client to <c>sessions.viewers.set</c>. The operator client is
/// replaced through null (GatewayConnectionManager.DisposeActiveClientAsync), and each change reaches the chat page as
/// a provider change. With no provider the page keeps the mounted chat as a pending selection; with the new provider
/// it mounts a new composer with that chat handed off as an explicit selection, before any projection. Once the new
/// Gateway's sessions load, the chat view shows that selection compose-only when the Gateway does not list it
/// (OpenClawReactorChatRoot). Window history keeps chat keys without their Gateway, so Back and Forward can restore the
/// previous Gateway's chat later. <see cref="Page"/> makes ChatPage's and WorkspaceWindow's calls in their order with the
/// production tracker, policy, history, composer session and reporter.
/// </summary>
public sealed class ChatGatewaySwitchDeclarationTests
{
    private const string PreviousGatewayChat = "agent:main:telegram:direct:previous-gateway-peer";
    private const string NewGatewayChat = "agent:main:new-gateway-chat";

    [Fact]
    public void Remount_DeclaresNothingOfThePreviousGateway_UntilTheChatShownIsOneTheNewGatewayLists()
    {
        using var page = new Page();
        page.SwitchClient(page.PreviousClient, page.PreviousProvider);
        page.Navigate(PreviousGatewayChat);
        page.Project(PreviousGatewayChat, listed: true);
        Assert.Equal(new[] { PreviousGatewayChat }, page.PreviousWire.DeclaredKeys);

        page.SwitchClient(null, null);
        page.SwitchClient(page.CurrentClient, page.CurrentProvider);
        // Mounted from the new provider with the previous Gateway's chat handed off, before any projection.
        Assert.Equal(PreviousGatewayChat, page.Shown.Requested);
        Assert.Null(page.Composer!.ViewedChat);
        Assert.Empty(page.CurrentWire.Calls);

        // The new Gateway's sessions load without that chat, so the chat view shows it compose-only.
        page.Project(PreviousGatewayChat, listed: false);
        Assert.Equal(new ViewedChat(PreviousGatewayChat, "main"), page.Composer.ViewedChat);
        Assert.Null(page.Shown.Requested);
        Assert.Empty(page.CurrentWire.Calls);

        // The user opens a chat the new Gateway lists.
        page.Navigate(NewGatewayChat);
        Assert.Empty(page.CurrentWire.Calls);
        page.Project(NewGatewayChat, listed: true);
        Assert.Equal(new[] { NewGatewayChat }, page.CurrentWire.DeclaredKeys);
        Assert.Single(page.PreviousWire.Calls);
    }

    [Fact]
    public void NewChatDraft_OnTheNewGateway_EndsTheWait()
    {
        // A new-chat draft belongs to the composer that shows it; it is reported, and declared once created.
        using var page = new Page();
        page.SwitchClient(page.PreviousClient, page.PreviousProvider);
        page.Navigate(PreviousGatewayChat);
        page.Project(PreviousGatewayChat, listed: true);
        page.SwitchClient(null, null);
        page.SwitchClient(page.CurrentClient, page.CurrentProvider);
        page.Project(PreviousGatewayChat, listed: false);
        Assert.True(page.Shown.AwaitingListedChat);
        var draft = ChatDraft.Create("main");

        page.Navigate(draft.Key);
        page.Project(draft.Key, listed: false, draft);
        Assert.False(page.Shown.AwaitingListedChat);
        Assert.Empty(page.CurrentWire.Calls);
        draft.RememberGatewaySessionKey(NewGatewayChat);
        page.Project(draft.Key, listed: false, draft);

        Assert.Equal(new[] { NewGatewayChat }, page.CurrentWire.DeclaredKeys);
    }

    [Fact]
    public void BackToThePreviousGatewaysChat_AfterTheWaitEnded_DeclaresNothingUntilAListedChatIsShown()
    {
        // History keeps chat keys without their Gateway. After the switch the user opens a chat the new Gateway lists,
        // which ends the wait, then goes Back to the chat that was open on the previous Gateway, and Forward again.
        using var page = new Page();
        page.SwitchClient(page.PreviousClient, page.PreviousProvider);
        page.Navigate(PreviousGatewayChat);
        page.Project(PreviousGatewayChat, listed: true);
        page.SwitchClient(null, null);
        page.SwitchClient(page.CurrentClient, page.CurrentProvider);
        page.Project(PreviousGatewayChat, listed: false);
        page.Navigate(NewGatewayChat);
        page.Project(NewGatewayChat, listed: true);
        Assert.False(page.Shown.AwaitingListedChat);

        page.Back(listed: [NewGatewayChat]);
        Assert.Equal(PreviousGatewayChat, page.History.Current.SessionKey);
        page.Project(PreviousGatewayChat, listed: false);
        Assert.Equal(new[] { NewGatewayChat, "" }, page.CurrentWire.DeclaredKeys);
        page.Forward(listed: [NewGatewayChat]);
        page.Project(NewGatewayChat, listed: true);

        Assert.Equal(new[] { NewGatewayChat, "", NewGatewayChat }, page.CurrentWire.DeclaredKeys);
        Assert.Single(page.PreviousWire.Calls);
    }

    [Fact]
    public void ReturningToTheSameDraft_DoesNotRequireAChangedProjection()
    {
        using var page = new Page();
        page.SwitchClient(page.CurrentClient, page.CurrentProvider);
        var draft = ChatDraft.Create("main");
        page.Composer!.Controller.RegisterDraft(draft);
        page.Navigate(draft.Key);
        page.Project(draft.Key, listed: false, draft);
        Assert.NotNull(page.ReportedNewChat);

        page.History.Navigate(new WorkspaceDestination(WorkspacePageId.Settings));
        page.Back(listed: []);
        page.Project(draft.Key, listed: false, draft);
        Assert.NotNull(page.ReportedNewChat);
        Assert.Empty(page.CurrentWire.Calls);
    }

    [Fact]
    public void FirstMountAfterAQueuedNavigation_CannotReuseAnotherProvidersListing()
    {
        using var page = new Page();
        // The page has no composer yet. A lists the key at queue time but B owns the first mount.
        page.Navigate(PreviousGatewayChat, listed: true);
        page.SwitchClient(page.CurrentClient, page.CurrentProvider);
        page.Project(PreviousGatewayChat, listed: false);
        Assert.Empty(page.CurrentWire.Calls);

        page.Navigate(NewGatewayChat, listed: true);
        page.Project(NewGatewayChat, listed: true);
        Assert.Equal(new[] { NewGatewayChat }, page.CurrentWire.DeclaredKeys);
    }

    [Fact]
    public void EventOnlyThread_DoesNotConfirmAnUnlistedToastUntilTheRosterArrives()
    {
        using var page = new Page();
        page.SwitchClient(page.CurrentClient, page.CurrentProvider);
        page.Navigate(NewGatewayChat);
        var row = new SessionInfo { Key = NewGatewayChat };
        page.ProjectThread(ChatSnapshotProjector.ToThread(row, "Event only"));
        Assert.Empty(page.CurrentWire.Calls);

        row.IsGatewayListed = true;
        page.ProjectThread(ChatSnapshotProjector.ToThread(row, "Event only"));
        Assert.Equal(new[] { NewGatewayChat }, page.CurrentWire.DeclaredKeys);
    }

    [Fact]
    public void OldToastAfterSwitch_ClearsTheCurrentChatWithoutDeclaringTheUnlistedKey()
    {
        using var page = new Page();
        page.SwitchClient(page.PreviousClient, page.PreviousProvider);
        page.Navigate(PreviousGatewayChat);
        page.Project(PreviousGatewayChat, listed: true);
        page.SwitchClient(null, null);
        page.SwitchClient(page.CurrentClient, page.CurrentProvider);
        page.Navigate(NewGatewayChat);
        page.Project(NewGatewayChat, listed: true);

        // A toast carries just a key. It is no longer in the sidebar or the active provider's list.
        page.Navigate(PreviousGatewayChat);
        Assert.Equal(new[] { NewGatewayChat, "" }, page.CurrentWire.DeclaredKeys);
        page.Project(PreviousGatewayChat, listed: false);
        Assert.Equal(new[] { NewGatewayChat, "" }, page.CurrentWire.DeclaredKeys);

        page.Navigate(NewGatewayChat);
        page.Project(NewGatewayChat, listed: true);
        Assert.Equal(new[] { NewGatewayChat, "", NewGatewayChat }, page.CurrentWire.DeclaredKeys);
    }

    [Fact]
    public void ToastBeforeRoster_DeclaresTheSameChatOnlyOnceItBecomesListed()
    {
        using var page = new Page();
        page.SwitchClient(page.CurrentClient, page.CurrentProvider);
        page.Navigate(NewGatewayChat);
        page.Project(NewGatewayChat, listed: false);
        Assert.Empty(page.CurrentWire.Calls);

        page.Project(NewGatewayChat, listed: true);
        Assert.Equal(new[] { NewGatewayChat }, page.CurrentWire.DeclaredKeys);
    }

    [Fact]
    public void ListedDestination_ReplacesAnUnconfirmedToastWithoutWaitingForAnotherRender()
    {
        using var page = new Page();
        page.SwitchClient(page.CurrentClient, page.CurrentProvider);
        page.Navigate(NewGatewayChat);
        page.Project(NewGatewayChat, listed: true);
        page.Navigate(PreviousGatewayChat);
        // The composer still shows B. Re-selecting it may not produce a new projection.
        page.Navigate(NewGatewayChat, listed: true);
        Assert.Equal(new[] { NewGatewayChat, "", NewGatewayChat }, page.CurrentWire.DeclaredKeys);
    }

    [Fact]
    public void ListedDestination_IsDeclaredBeforeTheComposerRendersIt()
    {
        using var page = new Page();
        page.SwitchClient(page.CurrentClient, page.CurrentProvider);
        page.Navigate(NewGatewayChat, listed: true);
        Assert.Equal(new[] { NewGatewayChat }, page.CurrentWire.DeclaredKeys);
    }

    [Fact]
    public void ChatPickedInTheChatView_IsDeclaredWhenCommitted_BeforeTheViewRendersIt()
    {
        // The composer commits the pick and the chat view renders it on a later pass. Meanwhile the Gateway must not
        // keep the chat the user left as viewed (it would not notify about it).
        using var page = new Page();
        page.SwitchClient(page.PreviousClient, page.PreviousProvider);
        page.Navigate("agent:main:one");
        page.Project("agent:main:one", listed: true);
        page.ChatViewReady();

        Assert.True(page.Composer!.Controller.TrySelectSession("agent:main:two"));

        Assert.Equal("agent:main:two", page.History.Current.SessionKey);
        Assert.Equal(new[] { "agent:main:one", "agent:main:two" }, page.PreviousWire.DeclaredKeys);
        page.Project("agent:main:two", listed: true);
        Assert.Null(page.Shown.Requested);
        Assert.Equal(new[] { "agent:main:one", "agent:main:two" }, page.PreviousWire.DeclaredKeys);
    }

    /// <summary>
    /// The declaration path of ChatPage (ShowReactorSurface, QueueSession, the composer callbacks and
    /// ShowsNativeConversation), WorkspaceWindow.SyncChatViewers and OpenClawChatCoordinator.SetOperatorClient.
    /// </summary>
    private sealed class Page : IDisposable
    {
        private readonly TempDirectory _settingsDirectory = new();
        private readonly SettingsStore _settings;
        private readonly ChatComposerFactory _factory;
        private readonly Queue<Action> _posted = new();
        private readonly object _window = new();
        private IChatDataProvider? _currentProvider;
        private IChatDataProvider? _mountedProvider;
        private string? _mountedThreadId;
        private string? _pendingSessionKey;
        private bool _chatVisible = true;

        public Page()
        {
            var dispatcher = new RecordingUiDispatcher();
            _settings = new SettingsStore(new SettingsManager(_settingsDirectory.Path), dispatcher);
            _factory = new ChatComposerFactory(dispatcher, _settings, new SandboxStatusStore());
            (PreviousClient, PreviousWire) = ViewersGatewayProxy.Create();
            (CurrentClient, CurrentWire) = ViewersGatewayProxy.Create();
            Viewers = new ChatSessionViewers(NullLogger.Instance, _posted.Enqueue, new ManualTimeProvider(),
                TimeSpan.FromSeconds(30));
        }

        public IOperatorGatewayClient PreviousClient { get; }
        public ViewersGatewayProxy PreviousWire { get; }
        public IChatDataProvider PreviousProvider { get; } = new FakeChatDataProviderForComposerTests();
        public IOperatorGatewayClient CurrentClient { get; }
        public ViewersGatewayProxy CurrentWire { get; }
        public IChatDataProvider CurrentProvider { get; } = new FakeChatDataProviderForComposerTests();
        public ChatSessionViewers Viewers { get; }
        public ChatShownConversation Shown { get; } = new();
        public WorkspaceNavigationHistory History { get; } = new();
        public ChatComposerSession? Composer { get; private set; }
        public int Renders { get; private set; }
        public NewChatTarget? ReportedNewChat =>
            ChatVisibilityPolicy.ReportedNewChat(ShowsNativeConversation, Shown.Requested, Composer?.NewChat);

        private bool ShowsNativeConversation =>
            Composer is not null &&
            ChatVisibilityPolicy.IsCurrentGatewayConversation(_mountedProvider, _currentProvider) &&
            !Shown.AwaitingListedChat;

        /// <summary>App.OnOperatorClientChanged: the coordinator follows the client, then the page the provider.</summary>
        public void SwitchClient(IOperatorGatewayClient? client, IChatDataProvider? provider)
        {
            Viewers.SetClient(client);
            _currentProvider = provider;
            ShowSurface();
        }

        /// <summary>WorkspaceWindow.Navigate: history, then RenderDestination.</summary>
        public void Navigate(string sessionKey, bool listed = false)
        {
            History.Navigate(new WorkspaceDestination(WorkspacePageId.Home, sessionKey));
            Render(sessionKey, listed);
        }

        /// <summary>
        /// WorkspaceWindow.NavigateBack and NavigateForward use the same provider list as direct navigation.
        /// </summary>
        public void Back(IReadOnlyCollection<string> listed) => Restore(History.GoBack(), listed);

        public void Forward(IReadOnlyCollection<string> listed) => Restore(History.GoForward(), listed);

        private void Restore(bool moved, IReadOnlyCollection<string> listed)
        {
            Assert.True(moved);
            if (History.Current is not { Page: WorkspacePageId.Home, SessionKey: { } sessionKey })
            {
                _chatVisible = false;
                Sync();
                return;
            }
            Render(sessionKey, listed.Contains(sessionKey));
        }

        // WorkspaceWindow.RenderDestination for a chat: QueueSession, a sync, then the page's surface refresh.
        private void Render(string sessionKey, bool listed)
        {
            _chatVisible = true;
            _pendingSessionKey = sessionKey;
            var currentDraft = Composer?.Controller.FindDraft(Composer.ViewModel.Inputs?.CurrentThread.Id);
            Shown.Request(sessionKey, listed ? [new SessionInfo { Key = sessionKey, IsGatewayListed = true }] : [],
                _currentProvider, currentDraft);
            Sync();
            ShowSurface();
        }

        /// <summary>The chat view's first render binds its selection hand-off (OpenClawReactorChatRoot).</summary>
        public void ChatViewReady() => Composer!.Controller.BindSelectionHandoff(_ => { });

        /// <summary>The chat view projects a thread: one the provider lists, or a compose-only selection or draft.</summary>
        public void Project(string threadId, bool listed, ChatDraft? draft = null) =>
            ProjectThread(ChatSnapshotProjector.ToThread(
                new SessionInfo { Key = threadId, IsGatewayListed = listed }, threadId), !listed, draft);

        public void ProjectThread(ChatThread thread, bool composeOnly = false, ChatDraft? draft = null) =>
            Composer!.ApplyInputs(new ChatComposerInputs(
                "connected", false, thread, [], null, false, [], null, false)
            {
                PlacementTargetIsNew = composeOnly,
                PlacementDraft = draft,
            });

        // ChatPage.ShowReactorSurface, with TrySelectSession for a selection on the mounted composer.
        private void ShowSurface()
        {
            var pendingSessionKey = _pendingSessionKey;
            if (pendingSessionKey is not null)
                _pendingSessionKey = null;
            else
                Shown.EndUnhandedRequest();
            var threadIdToMount = pendingSessionKey ?? _mountedThreadId;
            if (Composer is not null && ReferenceEquals(_mountedProvider, _currentProvider))
            {
                if (pendingSessionKey is not null)
                {
                    _mountedThreadId = pendingSessionKey;
                    Shown.HandedOff(pendingSessionKey);
                }
                return;
            }
            DisposeComposer();
            if (_currentProvider is not { } provider)
            {
                _pendingSessionKey = threadIdToMount;
                return;
            }
            Shown.Mounting(provider);
            ChatComposerSession? mounted = null;
            mounted = _factory.Create(provider, new ChatComposerHostActions(null, null, null, null,
                SessionSelected: (sessionKey, previousSessionKey) =>
                {
                    if (ReferenceEquals(Composer, mounted))
                        ComposerSessionSelected(sessionKey, previousSessionKey);
                },
                ViewedChatChanged: _ =>
                {
                    if (!ReferenceEquals(Composer, mounted)) return;
                    Renders++;
                    Shown.ComposerRendered();
                    Shown.ComposerShows(Composer?.ShowsListedChat == true, Composer?.ViewModel.Inputs?.CurrentThread.Id);
                    Sync();
                },
                DeclarationChanged: () =>
                {
                    if (!ReferenceEquals(Composer, mounted)) return;
                    Shown.ComposerShows(Composer?.ShowsListedChat == true, Composer?.ViewModel.Inputs?.CurrentThread.Id);
                    Sync();
                }), false);
            Composer = mounted;
            _mountedProvider = provider;
            _mountedThreadId = threadIdToMount;
            if (pendingSessionKey is not null)
                Shown.HandedOff(pendingSessionKey);
            if (mounted.ViewedChat is not null)
                Shown.ComposerRendered();
            Shown.ComposerShows(mounted.ShowsListedChat, mounted.ViewModel.Inputs?.CurrentThread.Id);
            Sync();
        }

        // ChatPage.OnComposerSessionSelected, raising SessionSelected to WorkspaceWindow.OnChatSessionSelected.
        private void ComposerSessionSelected(string sessionKey, string? previousSessionKey)
        {
            _mountedThreadId = sessionKey;
            Shown.HandedOff(sessionKey);
            if (History.SelectChatSession(sessionKey, previousSessionKey))
                Sync();
            Sync();
        }

        private void DisposeComposer()
        {
            Composer?.Dispose();
            Composer = null;
            _mountedProvider = null;
            _mountedThreadId = null;
        }

        // WorkspaceWindow.SyncChatViewers, then the dispatcher turn it posts.
        private void Sync()
        {
            Viewers.Show(_window, _chatVisible ? ChatVisibilityPolicy.DeclaredChat(
                ShowsNativeConversation, Shown.Requested, Composer?.ViewedChat, key => Composer?.Controller.FindDraft(key),
                "main") : null);
            while (_posted.TryDequeue(out var action))
                action();
        }

        public void Dispose()
        {
            DisposeComposer();
            Viewers.Dispose();
            _settings.Dispose();
            _settingsDirectory.Dispose();
        }
    }
}
