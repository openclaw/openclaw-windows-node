using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenClaw.Shared;
using OpenClawTray.Chat;
using OpenClawTray.Helpers;
using OpenClawTray.Presentation;
using OpenClawTray.Services;
using static Microsoft.UI.Reactor.Factories;

namespace OpenClawTray.Windows;

// Applies the Home tab strip: "Home" (the selected agent's main chat) and "Ask OpenClaw" (the Gateway's
// built-in setup and repair helper). WorkspaceHomeTabs decides visibility, selection and landing;
// AskOpenClawConversation owns the helper state. This partial mounts the helper on the shared chat
// surface (AskOpenClawChatDataProvider plus ReactorAskOpenClawCards), mirrors the selected tab, saves
// the user's tab choice per Gateway and applies the helper's navigation requests.
public sealed partial class WorkspaceWindow
{
    // No emoji: brand marks use BrandMark, so the transcript shows the generated agent face.
    private static readonly ChatAgentIdentity AskOpenClawIdentity =
        new(AskOpenClawChatDataProvider.AgentId, "OpenClaw");

    private readonly Border _askHost = new();
    private AskOpenClawConversation? _askConversation;
    private AskOpenClawChatDataProvider? _askProvider;
    private MountedReactorChat? _askChat;
    private string? _askComposerScope;
    private int _askDraftRevision;
    private bool _updatingHomeTabs;

    private AskOpenClawConversation AskConversation => _askConversation ??= CreateAskConversation();

    private AskOpenClawConversation CreateAskConversation()
    {
        // A Gateway switch updates the registry (scope) before the client; never pair the new scope with the old Gateway.
        var conversation = new AskOpenClawConversation(
            () => !IsClosed && CurrentApp.ConnectionManager?.CurrentSnapshot.GatewayId == CurrentApp.Registry?.ActiveGatewayId
                ? CurrentApp.GatewayClient
                : null,
            CurrentPinScope);
        conversation.Changed += OnAskConversationChanged;
        return conversation;
    }

    private void WireHomeTabs()
    {
        HomeTabHome.Text = Text("HomeTab_Home");
        HomeTabAskOpenClaw.Text = Text("HomeTab_AskOpenClaw");
        _chat.ApplyAskOpenClawAvailable(HelperAvailable());
    }

    private void UnwireHomeTabs()
    {
        if (_askConversation is { } conversation) conversation.Changed -= OnAskConversationChanged;
        // Disposing the mount disposes its composer session and detaches the host.
        _askChat?.Dispose();
        _askChat = null;
        _askComposerScope = null;
        if (_askProvider is { } provider)
        {
            _askProvider = null;
            _ = provider.DisposeAsync();
        }
        _askHost.Child = null;
    }

    private static bool HelperAvailable() =>
        CurrentApp.GatewayClient is { } client && SystemAgentChatClient.IsAvailable(client);

    private string? HomeKey() =>
        WorkspaceProjection.HomeSessionKey(_state.Sessions, SelectedAgentId, CurrentApp.GatewayClient?.MainSessionKey);

    private FrameworkElement EnsureAskHost()
    {
        if (_askChat is null)
            MountAskChat();
        _ = AskConversation.ActivateAsync();
        return _askHost;
    }

    // Ask OpenClaw renders on the same chat surface as an agent chat. The conversation stays the only
    // state owner; the provider projects it and the cards accessory carries its questions and steps.
    private void MountAskChat()
    {
        var conversation = AskConversation;
        var provider = new AskOpenClawChatDataProvider(
            conversation,
            ReactorAskOpenClawCards.EchoText,
            ReactorAskOpenClawCards.StatusText);
        var placeholder = LocalizationHelper.GetString("AskOpenClaw_ComposerPlaceholder");
        // Models sets up the active Gateway's providers, remote or local; Local AI setup refuses a
        // Gateway this app did not install.
        Action onSetUpAi = () => OpenCompanion(CompanionPageId.DefaultModel);
        Action onOpenControlUi = () => OpenDashboard();
        ChatComposerSession? composer = null;
        ChatComposerSession? draftSource = null;
        try
        {
            var factory = CurrentApp.Services!.GetRequiredService<IChatComposerFactory>();
            composer = ReactorChatHostExtensions.CreateComposerSession(
                _askHost, factory, provider,
                onVoiceRequest: null, onAttachClick: null, onSpeakerMuteChanged: null, initialMuted: true,
                onSandboxSettingsClick: () => CurrentApp.ShowHub("sandbox"),
                onComposerChanged: () =>
                {
                    // Keeps the typed draft across tab switches; the conversation never stores secrets.
                    if (draftSource is { } source) conversation.UpdateDraft(source.ViewModel.Draft, _askDraftRevision);
                });
            draftSource = composer;
            var session = composer;
            composer = null;
            _askChat = this.MountReactorChat(_askHost, provider, session,
                initialThreadId: AskOpenClawChatDataProvider.ThreadId,
                configure: props => props with
                {
                    HelperAccessory = (width, height) => Component<ReactorAskOpenClawCards, ReactorAskOpenClawCardsProps>(
                        new ReactorAskOpenClawCardsProps(conversation, onSetUpAi, onOpenControlUi, width, height)),
                    HelperComposer = () => AskOpenClawChatDataProvider.ComposerState(conversation.Snapshot(), placeholder),
                    AssistantIdentityOverride = AskOpenClawIdentity,
                    MinimalComposer = true,
                });
            _askProvider = provider;
        }
        catch
        {
            composer?.Dispose();
            _ = provider.DisposeAsync();
            throw;
        }

        var snapshot = conversation.Snapshot();
        _askComposerScope = CurrentPinScope();
        _askDraftRevision = snapshot.DraftRevision;
        _askChat.TryPrefillDraft(snapshot.Draft);
    }

    private bool IsAskOpenClawShown() =>
        Destination.Page == WorkspacePageId.AskOpenClaw &&
        ContentHost.Visibility == Visibility.Visible &&
        ContentHost.Children.Contains(_askHost);

    /// <summary>The tab the title row shows, or null when the strip is hidden.</summary>
    private WorkspaceHomeTab? VisibleHomeTab() =>
        SettingsSection.Visibility == Visibility.Visible
            ? null
            : WorkspaceHomeTabs.SelectedTab(Destination, HomeKey(), HelperAvailable());

    /// <summary>Shows the tabs instead of the session title. Returns false when the session title applies.</summary>
    private bool ApplyHomeTabsTitle()
    {
        if (VisibleHomeTab() is not { } tab)
        {
            HomeTabs.Visibility = Visibility.Collapsed;
            SessionTitleText.Visibility = Visibility.Visible;
            return false;
        }
        SessionTitleText.Visibility = Visibility.Collapsed;
        HomeTabs.Visibility = Visibility.Visible;
        SessionTitleHost.Visibility = Visibility.Visible;
        var item = tab == WorkspaceHomeTab.AskOpenClaw ? HomeTabAskOpenClaw : HomeTabHome;
        if (!ReferenceEquals(HomeTabs.SelectedItem, item))
        {
            _updatingHomeTabs = true;
            try { HomeTabs.SelectedItem = item; }
            finally { _updatingHomeTabs = false; }
        }
        return true;
    }

    private void OnHomeTabSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_updatingHomeTabs || IsClosed || HomeTabs.Visibility != Visibility.Visible) return;
        var tab = ReferenceEquals(sender.SelectedItem, HomeTabAskOpenClaw) ? WorkspaceHomeTab.AskOpenClaw : WorkspaceHomeTab.Home;
        if (VisibleHomeTab() == tab) return;
        if (tab == WorkspaceHomeTab.AskOpenClaw && !HelperAvailable())
        {
            QueueTitleRowLayout();
            return;
        }
        SaveHomeTab(tab);
        Navigate(WorkspaceHomeTabs.Destination(tab, HomeKey()), preserveConversation: false);
    }

    private void SaveHomeTab(WorkspaceHomeTab tab)
    {
        if (CurrentApp.SettingsStore is not { } store) return;
        var scope = CurrentPinScope();
        if (store.Current.HomeTabFor(scope) == tab) return;
        try
        {
            store.Update(store.CreateOrigin(), editor => editor.SetHomeTab(scope, tab));
        }
        catch (Exception ex)
        {
            // The tab still switches; only the remembered choice is lost.
            Logger.Warn($"[Workspace] Home tab save failed ({ex.GetType().Name}).");
        }
    }

    /// <summary>Opens Home on the remembered tab. Falling back to the main chat never rewrites the preference.</summary>
    private WorkspaceDestination ResolveHomeDestination() =>
        WorkspaceHomeTabs.ResolveHome(
            CurrentApp.SettingsStore?.Current.HomeTabFor(CurrentPinScope()) ?? WorkspaceHomeTab.Home,
            HelperAvailable(), HomeKey());

    /// <summary>Connection or Gateway changes: drop the helper where it is not offered and resync it.</summary>
    private void OnHomeTabsConnectionChanged()
    {
        if (IsClosed) return;
        var client = CurrentApp.GatewayClient;
        _chat.ApplyAskOpenClawAvailable(HelperAvailable());
        if (WorkspaceHomeTabs.ShouldPruneHelper(client?.IsConnectedToGateway == true, HelperAvailable()) &&
            _navigation.PruneAskOpenClaw(WorkspaceHomeTabs.Destination(WorkspaceHomeTab.Home, HomeKey())))
            RenderPrunedDestination();
        UpdateHistoryButtons();
        if (_askConversation is { } conversation)
            _ = conversation.OnConnectionChangedAsync(helperIsVisible: IsAskOpenClawShown());
        QueueTitleRowLayout();
    }

    private void OnAskConversationChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsClosed || _askConversation is not { } conversation) return;
            ApplyAskDraft(conversation.Snapshot());
            if (conversation.TakePendingAction() is { } action && IsAskOpenClawShown())
                HandleAskAction(action);
        });

    // The conversation restores an unsent message or offers a text step's initial value by bumping its
    // draft revision. The prefill never replaces text the user is typing.
    private void ApplyAskDraft(AskOpenClawSnapshot snapshot)
    {
        if (_askChat is not { } chat) return;
        var scope = CurrentPinScope();
        if (!string.Equals(_askComposerScope, scope, StringComparison.Ordinal))
        {
            _askComposerScope = scope;
            chat.ClearComposerDraft();
        }
        if (snapshot.DraftRevision == _askDraftRevision) return;
        _askDraftRevision = snapshot.DraftRevision;
        chat.TryPrefillDraft(snapshot.Draft);
    }

    private void HandleAskAction(AskOpenClawPendingAction action)
    {
        switch (action.Kind)
        {
            case AskOpenClawActionKind.ModelAccounts:
                OpenCompanion(CompanionPageId.DefaultModel);
                return;
            case AskOpenClawActionKind.OpenAgent when !string.IsNullOrWhiteSpace(action.AgentId):
                _agentSelection.Select(action.AgentId);
                RefreshSidebar();
                break;
        }
        // Leaving the helper at its request is the user's own tab change.
        SaveHomeTab(WorkspaceHomeTab.Home);
        var destination = WorkspaceHomeTabs.Destination(WorkspaceHomeTab.Home, HomeKey());
        Navigate(destination, preserveConversation: false);
        if (action is { Kind: AskOpenClawActionKind.OpenAgent, HatchDraft: true } && destination.SessionKey is { } key)
            QueueHatchDraft(key);
    }

    // Best effort: the chat applies its session at low priority, so prefill after that pass and only
    // into the agent's own chat. The draft is never sent and never replaces text the user typed.
    private void QueueHatchDraft(string sessionKey) =>
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (IsClosed || Destination.Page != WorkspacePageId.Home || _chat.CurrentSessionKey != sessionKey) return;
            if (!_chat.TryPrefillComposerDraft(LocalizationHelper.GetString("AskOpenClaw_HatchDraft")))
                Logger.Info("[Workspace] Ask OpenClaw hatch draft was not prefilled.");
        });
}
