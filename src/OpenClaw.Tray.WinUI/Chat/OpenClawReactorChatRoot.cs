using Microsoft.UI;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Reactor.Hooks;
using Microsoft.UI.Reactor.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClaw.Shared.Themes;
using OpenClawTray.Helpers;
using OpenClawTray.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using static Microsoft.UI.Reactor.Factories;

namespace OpenClawTray.Chat;

public sealed record OpenClawReactorChatRootProps(
    IChatDataProvider Provider,
    ChatComposerSession ComposerSession,
    string? InitialThreadId = null,
    Func<string, Task>? OnReadAloud = null,
    Action? OnStopSpeaking = null,
    Func<string, bool>? TryCopyText = null,
    bool InitialThreadIsExplicitSelection = true,
    IChatAgentRosterSource? AgentRosterSource = null,
    string UserDisplayName = "",
    ImageSource? UserProfilePicture = null,
    bool Compact = false)
{
    /// <summary>Optional session dashboard source for the conversation side panel.</summary>
    internal ChatDashboardBinding? Dashboards { get; init; }

    /// <summary>Side-panel state for this mount, shared with window chrome such as the title-bar toggle.</summary>
    internal ChatConversationPanelState Panels { get; init; } = new();

    /// <summary>The Gateway offers Ask OpenClaw, so the empty chat leaves system health to that tab.</summary>
    internal bool AskOpenClawAvailable { get; init; }

    /// <summary>
    /// Helper conversations (Ask OpenClaw) render their live cards in the question slot above the
    /// composer, given the viewport width and height. A helper mount shows no welcome or placement pickers.
    /// </summary>
    internal Func<double, double, Element>? HelperAccessory { get; init; }

    /// <summary>
    /// Read at each render: hides the composer while the helper waits for a card answer or a secret,
    /// and supplies its connected placeholder (the helper's prompt or a text step's hint).
    /// </summary>
    internal Func<ChatHelperComposerState>? HelperComposer { get; init; }

    /// <summary>Assistant identity for providers without a roster or identity source.</summary>
    internal ChatAgentIdentity? AssistantIdentityOverride { get; init; }

    /// <summary>Text-only composer: no attachments, voice, model or command controls.</summary>
    internal bool MinimalComposer { get; init; }
}

/// <summary>
/// Production Reactor root for the native chat surface. It owns the provider
/// subscription and renders the message timeline and composer in one tree.
/// </summary>
public sealed class OpenClawReactorChatRoot : Component<OpenClawReactorChatRootProps>
{
    private sealed record PagedSubagentSelection(
        OpenClawChatDataProvider Provider,
        ChatThread Thread,
        string ParentSessionKey,
        string ParentSessionId,
        long ResetGeneration,
        long ConnectionGeneration,
        long ConnectionEpoch,
        ChatToolDetailsProfileState Profile)
    {
        internal bool IsCurrent(OpenClawChatDataProvider? provider) =>
            provider is not null
            && ReferenceEquals(provider, Provider)
            && provider.ToolDetailsGeneration == ConnectionGeneration
            && provider.ToolOutputConnectionEpoch == ConnectionEpoch
            && provider.ToolDetailsProfileState == Profile
            && string.Equals(provider.GetSessionId(ParentSessionKey), ParentSessionId, StringComparison.Ordinal)
            && provider.GetResetGeneration(ParentSessionKey) == ResetGeneration;
    }

    private static App? CurrentApp => Application.Current as App;
    private static bool s_showToolCalls = true;
    private const int WelcomeComposerSlideMilliseconds = 260;
    private static bool s_showChatThinking = true;
    private static int s_toolCallsCollapseVersion;
    private static event EventHandler? ToolCallsVisibilityChanged;

    private string? _pendingSelectedThreadId;
    private bool _initialSelectionApplied;
    private PagedSubagentSelection? _pagedSubagentSelection;
    // The composer controller keeps the first render's SelectThread, so selection reads the latest paged roster here.
    private Func<string, PagedSubagentSelection?>? _resolvePagedSubagent;
    private ChatConversationPanelState _panels => Props.Panels;
    private readonly ChatSessionFilesState _files = new();
    private readonly ChatSessionDetailsReader _sessionDetails = new();

    public static void SetToolCallsVisible(bool visible)
    {
        if (s_showToolCalls == visible)
            return;

        if (!visible && s_showToolCalls)
            s_toolCallsCollapseVersion++;

        s_showToolCalls = visible;
        ToolCallsVisibilityChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>
    /// Applies the Settings "Show thinking" preference (web <c>chatShowThinking</c>) to every
    /// live chat host. It gates supplied reasoning only; run progress stays visible.
    /// </summary>
    public static void SetThinkingVisible(bool visible)
    {
        if (s_showChatThinking == visible)
            return;

        s_showChatThinking = visible;
        ToolCallsVisibilityChanged?.Invoke(null, EventArgs.Empty);
    }

    public override Element Render()
    {
        var props = Props;
        var placementController = props.ComposerSession.Placement;
        var (snapshot, setSnapshot) = UseState<ChatDataSnapshot?>(null, threadSafe: true);
        var latestSnapshot = UseRef<ChatDataSnapshot?>(null);
        var markdownLinkActionCallbacksRef = UseRef<ChatMarkdownLinkActionCallbacks?>(null);
        var markdownLinkActionCallbacks = markdownLinkActionCallbacksRef.Current ??=
            new ChatMarkdownLinkActionCallbacks();
        var (_, setDraftRevision) = UseState(0L, threadSafe: true);
        UseEffect((Func<Action>)(() =>
        {
            long revision = 0;
            void Changed() => setDraftRevision(++revision);
            props.ComposerSession.Controller.DraftChanged += Changed;
            return () => props.ComposerSession.Controller.DraftChanged -= Changed;
        }), props.ComposerSession);
        var (_, setPanelRevision) = UseState(0L, threadSafe: true);
        var (_, setSessionDetailsRevision) = UseState(0L, threadSafe: true);
        UseEffect((Func<Action>)(() =>
        {
            long revision = 0;
            long detailsRevision = 0;
            var native = props.Provider as OpenClawChatDataProvider;
            void Invalidated(object? sender, EventArgs args) => setPanelRevision(Interlocked.Increment(ref revision));
            void DetailsChanged(object? sender, EventArgs args) =>
                setSessionDetailsRevision(Interlocked.Increment(ref detailsRevision));
            void PlacementChanged() => DetailsChanged(null, EventArgs.Empty);
            var placement = _panels.SessionDetails;
            if (native is not null) native.ToolDetailsInvalidated += Invalidated;
            _sessionDetails.Changed += DetailsChanged;
            placement.Changed += PlacementChanged;
            return () =>
            {
                if (native is not null) native.ToolDetailsInvalidated -= Invalidated;
                _sessionDetails.Changed -= DetailsChanged;
                placement.Changed -= PlacementChanged;
                _panels.Invalidate();
                _files.Bind(null, 0, 0, 0, false, null);
            };
        }), props.Provider);
        UseEffect((Func<Action>)(() => () => _sessionDetails.Dispose()), Array.Empty<object>());
        var dashboardBinding = props.Dashboards;
        var (_, setDashboardRevision) = UseState(0L, threadSafe: true);
        UseEffect((Func<Action>)(() =>
        {
            if (dashboardBinding is null) return static () => { };
            long revision = 0;
            void Changed() => setDashboardRevision(Interlocked.Increment(ref revision));
            dashboardBinding.View.Changed += Changed;
            dashboardBinding.PendingOpenChanged += Changed;
            dashboardBinding.DashboardAvailabilityChanged += Changed;
            return () =>
            {
                dashboardBinding.View.Changed -= Changed;
                dashboardBinding.PendingOpenChanged -= Changed;
                dashboardBinding.DashboardAvailabilityChanged -= Changed;
            };
        }), (object?)dashboardBinding ?? this);
        var (_, setArtworkRevision) = UseState(ChatBackgroundArtwork.Revision, threadSafe: true);
        UseEffect((Func<Action>)(() =>
        {
            void Changed() => setArtworkRevision(ChatBackgroundArtwork.Revision);
            ChatBackgroundArtwork.Changed += Changed;
            return () => ChatBackgroundArtwork.Changed -= Changed;
        }), this);
        var (viewportWidth, setViewportWidth) = UseState(800d);
        var (viewportHeight, setViewportHeight) = UseState(620d);
        var (taskComposerHeight, setTaskComposerHeight) = UseState(ChatVisuals.ComposerMinHeight + ChatVisuals.ComposerBottomInset);
        var (taskQuestionHeight, setTaskQuestionHeight) = UseState(0d);
        var (taskPendingHeight, setTaskPendingHeight) = UseState(0d);
        var (taskReviewHeight, setTaskReviewHeight) = UseState(0d);
        var (taskPillHeight, setTaskPillHeight) = UseState(0d);
        // The Details card's placement must never see the 800px default as a real measurement.
        var (viewportMeasured, setViewportMeasured) = UseState(false);
        // The conversation's window offset, by which the Details card clears the title row and its toggle.
        var (conversationTop, setConversationTop) = UseState(0d);
        var (collapsedQuestionId, setCollapsedQuestionId) = UseState<string?>(null);
        var questionsOwner = (props.Provider as OpenClawChatDataProvider)?.Questions;
        var (questionSnapshot, setQuestionSnapshot) = UseState(questionsOwner?.Snapshot(), threadSafe: true);
        UseEffect((Func<Action>)(() =>
        {
            if (questionsOwner is null)
            {
                setQuestionSnapshot(null);
                return static () => { };
            }
            EventHandler changed = (_, _) => setQuestionSnapshot(questionsOwner.Snapshot());
            questionsOwner.Changed += changed;
            setQuestionSnapshot(questionsOwner.Snapshot());
            return () => questionsOwner.Changed -= changed;
        }), questionsOwner);
        var initialSelection = props.InitialThreadId
            ?? (props.Provider as OpenClawChatDataProvider)?.CachedLastChatState?.DefaultThreadId;
        if (!_initialSelectionApplied)
        {
            _pendingSelectedThreadId = props.InitialThreadIsExplicitSelection ? props.InitialThreadId : null;
            _initialSelectionApplied = true;
        }
        var (selectedId, setSelectedId) = UseState<string?>(initialSelection, threadSafe: true);
        var selectedIdRef = UseRef<string?>(initialSelection);
        selectedIdRef.Current = selectedId;
        var (scrollToBottomToken, setScrollToBottomToken) = UseState(0, threadSafe: true);
        var (showToolCalls, setShowToolCalls) = UseState(s_showToolCalls, threadSafe: true);
        var (showChatThinking, setShowChatThinking) = UseState(s_showChatThinking, threadSafe: true);
        var (toolCallsCollapseVersion, setToolCallsCollapseVersion) =
            UseState(s_toolCallsCollapseVersion, threadSafe: true);
        var (firstSendInFlight, setFirstSendInFlight) = UseState(false, threadSafe: true);

        UseEffect((Func<Action>)(() =>
        {
            EventHandler visibilityChanged = (_, _) =>
            {
                // Collapse-all and show or hide tools reflow the transcript; rows glide to their new places.
                ChatTranscriptReflow.CaptureAll();
                setShowToolCalls(s_showToolCalls);
                setShowChatThinking(s_showChatThinking);
                setToolCallsCollapseVersion(s_toolCallsCollapseVersion);
            };
            ToolCallsVisibilityChanged += visibilityChanged;
            return () => ToolCallsVisibilityChanged -= visibilityChanged;
        }), Array.Empty<object>());

        UseEffect((Func<Action>)(() =>
        {
            var provider = props.Provider;
            EventHandler<ChatDataChangedEventArgs> onChanged = (_, args) =>
            {
                latestSnapshot.Current = args.Snapshot;
                setSnapshot(args.Snapshot);
                if (args.Snapshot.ComposeTarget.SessionKey is { } composeKey
                    && args.Snapshot.Timelines.TryGetValue(composeKey, out var timeline)
                    && timeline.Entries.Any(entry => entry.Kind == ChatTimelineItemKind.User))
                {
                    setFirstSendInFlight(false);
                }

                if (selectedIdRef.Current is null && args.Snapshot.DefaultThreadId is { } defaultThreadId)
                {
                    selectedIdRef.Current = defaultThreadId;
                    setSelectedId(defaultThreadId);
                }
            };

            provider.Changed += onChanged;
            _ = LoadAsync(
                provider,
                value =>
                {
                    latestSnapshot.Current = value;
                    setSnapshot(value);
                },
                () => selectedIdRef.Current,
                next =>
                {
                    selectedIdRef.Current = next;
                    setSelectedId(next);
                });
            return () => provider.Changed -= onChanged;
        }), props.Provider);

        if (snapshot is null)
            return RenderLoading();

        var nativeProvider = props.Provider as OpenClawChatDataProvider;
        var pagedChild = _pagedSubagentSelection is { } pendingChild
            && pendingChild.IsCurrent(nativeProvider)
            ? pendingChild.Thread
            : null;
        var selectedMaterializedThread = ChatLifecycleSelectionPolicy.ResolveSelectedThread(
            selectedId, snapshot.Threads, pagedChild);
        if (selectedMaterializedThread is null
            && !props.Compact
            && selectedId is not null
            && snapshot.DefaultThreadId is { } fallbackId
            && ChatLifecycleSelectionPolicy.ShouldFallback(
                selectedId,
                _pendingSelectedThreadId,
                fallbackId))
        {
            selectedIdRef.Current = fallbackId;
            setSelectedId(fallbackId);
            selectedMaterializedThread = snapshot.Threads.FirstOrDefault(thread =>
                string.Equals(thread.Id, fallbackId, StringComparison.Ordinal));
        }

        var effectiveThread = selectedMaterializedThread
            ?? CreateComposeOnlyThread(props.Provider, snapshot, props.Compact ? selectedId : null);
        var draft = props.ComposerSession.Controller.FindDraft(effectiveThread?.Id);
        if (draft is not null && effectiveThread is not null)
            effectiveThread = draft.Project(effectiveThread, nativeProvider?.DefaultAgentId);
        if (selectedMaterializedThread is { } selected && string.Equals(_pendingSelectedThreadId, selected.Id, StringComparison.Ordinal))
            _pendingSelectedThreadId = null;

        var connectionState = ToConnectionState(snapshot.ConnectionStatus);
        var isGatewayConnected = string.Equals(connectionState, "connected", StringComparison.Ordinal);
        if (isGatewayConnected
            && selectedMaterializedThread is not null
            && nativeProvider is not null)
        {
            RunFireAndForget(ct => nativeProvider.LoadHistoryAsync(selectedMaterializedThread.Id, force: false, ct));
        }

        var timeline = effectiveThread is not null
            && snapshot.Timelines.TryGetValue(effectiveThread.Id, out var currentTimeline)
            ? currentTimeline
            : ChatTimelineState.Initial();
        var timelineGeneration = effectiveThread is not null
            && snapshot.TimelineGenerations?.TryGetValue(effectiveThread.Id, out var generation) == true
                ? generation
                : 0L;
        var historyRevision = effectiveThread is not null
            && snapshot.HistoryRevisions?.TryGetValue(effectiveThread.Id, out var revision) == true
                ? revision
                : 0L;
        var entryMetadata = effectiveThread is not null && props.Provider is OpenClawChatDataProvider metadataProvider
            ? metadataProvider.GetEntryMetadata(effectiveThread.Id)
            : null;
        var entries = (IReadOnlyList<ChatTimelineItem>)timeline.Entries;
        var contextUsage = ChatUsageFormatter.ResolveContext(entries, entryMetadata, effectiveThread);
        var queuedMessages = effectiveThread is not null
            && snapshot.QueuedMessagesByThread?.TryGetValue(effectiveThread.Id, out var queued) == true
                ? queued
                : Array.Empty<ChatQueuedMessage>();
        var hasPendingQueuedSend = queuedMessages.Any(message =>
            message.SendState is ChatQueuedMessageSendState.Queued or ChatQueuedMessageSendState.Sending);
        var showThinking = timeline.TurnActive;
        var isEmptyConversation = entries.Count == 0 && queuedMessages.Count == 0
            && !showThinking && timeline.PendingPermission is null;
        var isComposeOnly = effectiveThread is not null && selectedMaterializedThread is null;
        var placementHistoryReady = isGatewayConnected
            && (isComposeOnly
                ? draft is not null || placementController?.IsKnownCreatedSession(effectiveThread!.Id) == true
                    || snapshot.ComposeTarget.IsReady
                    && string.Equals(snapshot.ComposeTarget.SessionKey, effectiveThread?.Id, StringComparison.Ordinal)
                : effectiveThread is not null
                    && snapshot.CurrentHistoryThreads?.Contains(effectiveThread.Id) == true);
        var welcomeEligible = isEmptyConversation
            && isGatewayConnected
            && (
                (isComposeOnly && placementHistoryReady)
                || (!isComposeOnly && timeline.HistoryLoaded));
        var welcomeEligibilityKey = welcomeEligible
            ? $"{effectiveThread?.Id}|{isComposeOnly}|{timeline.HistoryLoaded}"
            : null;
        var welcomeEligibilityKeyRef = UseRef<string?>(welcomeEligibilityKey);
        welcomeEligibilityKeyRef.Current = welcomeEligibilityKey;
        var (settledWelcomeKey, setSettledWelcomeKey) = UseState<string?>(null, threadSafe: true);
        UseEffect((Func<Action>)(() =>
        {
            if (welcomeEligibilityKey is null)
            {
                setSettledWelcomeKey(null);
                return static () => { };
            }

            var cancelled = false;
            var expectedKey = welcomeEligibilityKey;
            _ = Task.Run(async () =>
            {
                await Task.Delay(800);
                if (!cancelled
                    && string.Equals(
                        welcomeEligibilityKeyRef.Current,
                        expectedKey,
                        StringComparison.Ordinal))
                {
                    setSettledWelcomeKey(expectedKey);
                }
            });
            return () => cancelled = true;
        }),
            welcomeEligibilityKey);

        var emptyConversationIsAuthoritative = welcomeEligibilityKey is not null
            && string.Equals(
                settledWelcomeKey,
                welcomeEligibilityKey,
                StringComparison.Ordinal);
        var historyFailed = isGatewayConnected
            && !isComposeOnly
            && effectiveThread is not null
            && snapshot.FailedHistoryThreads?.Contains(effectiveThread.Id) == true;
        var mode = historyFailed && isEmptyConversation
            ? ReactorChatTimelineMode.HistoryUnavailable
            : effectiveThread is null
                   || (isEmptyConversation && !emptyConversationIsAuthoritative && props.HelperAccessory is null)
            ? ReactorChatTimelineMode.Loading
            : isEmptyConversation
                ? ReactorChatTimelineMode.Empty
                : ReactorChatTimelineMode.Timeline;
        var dataProvider = props.Provider as OpenClawChatDataProvider;
        Func<string, ChatMediaContentInfo, CancellationToken, Task<AssistantMediaResolutionResult>>?
            mediaResolver = dataProvider is null ? null : dataProvider.ResolveAssistantMediaAsync;
        Func<string, ChatMediaContentInfo, CancellationToken, Task<AssistantFileDownloadStatus>>?
            fileDownloader = dataProvider is null ? null : dataProvider.DownloadAssistantFileAsync;
        var panelSession = effectiveThread?.Id;
        var panelSessionId = panelSession is null ? null : nativeProvider?.GetSessionId(panelSession);
        var panelResetGeneration = panelSession is null ? 0 : nativeProvider?.GetResetGeneration(panelSession) ?? 0;
        var panelAgentId = effectiveThread?.AgentId;
        var panelConnection = nativeProvider?.ToolDetailsGeneration ?? 0;
        var panelProfile = nativeProvider?.ToolDetailsProfileState ?? default;
        bool PanelSourceCurrent() => panelSession is not null && selectedIdRef.Current == panelSession &&
            (nativeProvider is null || panelProfile.IsAvailable &&
                nativeProvider.ToolDetailsProfileState == panelProfile &&
                nativeProvider.ToolDetailsGeneration == panelConnection &&
                nativeProvider.GetSessionId(panelSession) == panelSessionId &&
                nativeProvider.GetResetGeneration(panelSession) == panelResetGeneration) &&
            latestSnapshot.Current is { } current &&
            string.Equals(ToConnectionState(current.ConnectionStatus), "connected", StringComparison.Ordinal) &&
            (nativeProvider is null || current.CurrentHistoryThreads?.Contains(panelSession) == true) &&
            (current.TimelineGenerations?.GetValueOrDefault(panelSession) ?? 0) == timelineGeneration &&
            (current.HistoryRevisions?.GetValueOrDefault(panelSession) ?? 0) == historyRevision;
        bool SubagentsSourceCurrent() => panelSession is not null && selectedIdRef.Current == panelSession &&
            (nativeProvider is null || nativeProvider.ToolDetailsGeneration == panelConnection &&
                nativeProvider.GetSessionId(panelSession) == panelSessionId &&
                nativeProvider.GetResetGeneration(panelSession) == panelResetGeneration) &&
            latestSnapshot.Current is { } current &&
            string.Equals(ToConnectionState(current.ConnectionStatus), "connected", StringComparison.Ordinal);
        bool SessionDetailsSourceCurrent() => selectedIdRef.Current == panelSession &&
            nativeProvider is not null &&
            panelSession is not null &&
            !string.IsNullOrWhiteSpace(panelSessionId) &&
            panelProfile.IsAvailable &&
            nativeProvider.ToolDetailsProfileState == panelProfile &&
            nativeProvider.GetSessionId(panelSession) == panelSessionId &&
            nativeProvider.GetResetGeneration(panelSession) == panelResetGeneration &&
            nativeProvider.ToolDetailsGeneration == panelConnection &&
            latestSnapshot.Current is { } current &&
            string.Equals(ToConnectionState(current.ConnectionStatus), "connected", StringComparison.Ordinal) &&
            current.CurrentHistoryThreads?.Contains(panelSession) == true &&
            (current.TimelineGenerations?.GetValueOrDefault(panelSession) ?? 0) == timelineGeneration &&
            (current.HistoryRevisions?.GetValueOrDefault(panelSession) ?? 0) == historyRevision;
        var browserProfileId = ChatBrowserProfileIdentity.Create(
            nativeProvider?.GatewayBridge.GatewayRecordId,
            nativeProvider?.GatewayBridge.LinkBrowserProfileId);
        _panels.Bind(props.Provider, panelSession, panelConnection, timelineGeneration, historyRevision,
            entries, PanelSourceCurrent, panelProfile.Revision, SubagentsSourceCurrent,
            browserProfileId, panelProfile.IsRefreshing, panelProfile.IsRetired,
            sessionId: panelSessionId, resetGeneration: panelResetGeneration);
        var details = _panels.SessionDetails;
        var subagentsPresented = _panels.Presented
            && _panels.Selected == ChatConversationPanelState.SubagentsSlot;
        _sessionDetails.Bind(nativeProvider, effectiveThread,
            details.ShouldRead || subagentsPresented, SessionDetailsSourceCurrent);
        var linkReaderBridge = nativeProvider?.GatewayBridge;
        var readerCatalogConnectionEpochBeforeRead = linkReaderBridge?.LinkReaderConnectionEpoch;
        var readerCatalogWasReady = linkReaderBridge is
            { IsConnected: true, HasHandshakeSnapshot: true };
        var advertisedLinkReaders = linkReaderBridge?.AdvertisedControlUiLinkReaders
            ?? Array.Empty<ControlUiLinkReaderDescriptor>();
        var readerCatalogIsAuthoritative = ChatLinkReaderPolicy.IsReaderCatalogSnapshotAuthoritative(
            readerCatalogWasReady,
            readerCatalogConnectionEpochBeforeRead,
            linkReaderBridge is { IsConnected: true, HasHandshakeSnapshot: true },
            linkReaderBridge?.LinkReaderConnectionEpoch);
        var readerCatalogKey = ChatLinkReaderPolicy.CreateReaderCatalogKey(advertisedLinkReaders);
        UseEffect((Func<Action>)(() =>
        {
            _panels.ReconcileLinkReaders(advertisedLinkReaders, readerCatalogIsAuthoritative);
            return static () => { };
        }), advertisedLinkReaders, readerCatalogIsAuthoritative);
        var dashboardTarget = isGatewayConnected && selectedMaterializedThread is { } boardThread
            ? new OpenClaw.Shared.Dashboards.BoardSessionTarget(boardThread.Id, boardThread.AgentId)
            : null;
        // Explicit opens may target a session missing from the chat list, such as an archived board.
        var explicitDashboardTarget = dashboardTarget ?? (isGatewayConnected && effectiveThread is { } openThread
            ? new OpenClaw.Shared.Dashboards.BoardSessionTarget(openThread.Id, openThread.AgentId)
            : null);
        var dashboardView = dashboardBinding?.View;
        // The live snapshot feeds the pill and timeline; the tab and details card add this parent's paged roster.
        var subagentChildren = isGatewayConnected && effectiveThread is not null
            ? snapshot.Threads.Where(child => ChatSubagentPresentation.IsDirectSubagent(child, effectiveThread.Id)).ToArray()
            : Array.Empty<ChatThread>();
        var pagedSubagents = isGatewayConnected && effectiveThread is not null
            ? _sessionDetails.Snapshot?.Children.Value?.Rows ?? []
            : [];
        var allSubagentChildren = effectiveThread is { } parentThread
            ? ChatSubagentPresentation.MergeChildren(parentThread.Id, pagedSubagents, subagentChildren)
            : Array.Empty<ChatThread>();
        // Placement facts are reported after rendering, because a change re-renders this root.
        var detailsPresentation = $"{RuntimeHelpers.GetHashCode(props.Provider)}|{effectiveThread?.Id}|{effectiveThread?.AgentId}|{panelSessionId}";
        var detailsKnown = ChatSessionDetailsPresentation.HasEnvironment(effectiveThread);
        // Live-only subagents render in the card before the paged roster read returns them.
        var detailsHaveContent = _sessionDetails.Snapshot?.HasContent == true
            || allSubagentChildren.Count > 0
            || dashboardTarget is { } dashboardWithContent
                && dashboardBinding?.HasBoardContentFor(dashboardWithContent.SessionKey) == true;
        UseEffect((Func<Action>)(() =>
        {
            details.Sync(detailsPresentation, viewportMeasured ? viewportWidth : null, detailsKnown, detailsHaveContent);
            return static () => { };
        }), detailsPresentation, viewportMeasured, viewportWidth, detailsKnown, detailsHaveContent);
        // A docked card keeps its own column, so the transcript, composer and gutters lay out beside it.
        // The column is released as the card starts closing, and the chat slides back while the card slides out.
        var detailsReserve = details.Reserving ? ChatSessionDetailsState.DockedSpace : 0;
        var contentWidth = viewportWidth - detailsReserve;
        var panelRevision = _panels.Revision;
        UseEffect((Func<Action>)(() => dashboardBinding is null || dashboardTarget is null
                ? static () => { }
                : dashboardBinding.Watch(_panels, dashboardTarget)),
            (object?)dashboardTarget ?? this, (object?)dashboardView?.Client ?? this,
            dashboardView?.Connected ?? false, dashboardView?.ConnectionRevision ?? 0);
        UseEffect((Func<Action>)(() =>
        {
            if (explicitDashboardTarget is not null &&
                dashboardBinding?.TryTakePendingOpen(explicitDashboardTarget.SessionKey) == true)
                _panels.OpenDashboard(explicitDashboardTarget);
            return static () => { };
        }), (object?)explicitDashboardTarget ?? this, (object?)dashboardBinding?.PendingOpen ?? this);
        _files.Bind(isGatewayConnected && !isComposeOnly ? panelSession : null, panelConnection, timelineGeneration,
            historyRevision, timeline.TurnActive, nativeProvider is null ? null : nativeProvider.ListSessionFilesAsync);

        var childRoster = _sessionDetails.Snapshot?.Children;
        var subagentRosterIncomplete = childRoster is not null
            && ChatSubagentPresentation.IsRosterIncomplete(childRoster.State, childRoster.Value);
        var timelineProps = new ChatTimelinePresentationContext(
            effectiveThread?.Id,
            entries,
            effectiveThread is not null && snapshot.OlderHistoryThreads?.Contains(effectiveThread.Id) == true,
            dataProvider is not null && effectiveThread is { } historyThread
                ? () => dataProvider.LoadOlderHistoryAsync(historyThread.Id) : null,
            entryMetadata,
            timelineGeneration,
            "OpenClaw Windows Tray",
            "Assistant",
            effectiveThread?.Model,
            showToolCalls
                ? ChatUsageFormatter.Format(entries, entryMetadata) ?? ChatUsageFormatter.Format(effectiveThread)
                : null,
            showThinking,
            showToolCalls,
            toolCallsCollapseVersion,
            props.OnReadAloud,
            props.OnStopSpeaking,
            scrollToBottomToken,
            effectiveThread is { } permissionThread
                ? (requestId, action) => OnPermission(permissionThread.Id, requestId, action)
                : null,
            mediaResolver,
            queuedMessages,
            props.ComposerSession.Controller.CancelQueuedMessage,
            ChatRunProgressProjection.Project(timeline,
                effectiveThread is not null && questionSnapshot?.Prompts.Any(prompt =>
                    prompt.Request.Status == "pending" && ChatQuestionCoordinator.Matches(
                        prompt.Request, effectiveThread.Id, effectiveThread.AgentId)) == true,
                awaitingSubagents: isGatewayConnected && effectiveThread?.WaitingForSubagents == true,
                metadata: entryMetadata,
                subagentWait: isGatewayConnected
                    ? ChatSubagentPresentation.ProjectWait(
                        effectiveThread, timeline, snapshot.Threads, entryMetadata, questionSnapshot, snapshot.Timelines)
                    : null),
            fileDownloader,
            Session: effectiveThread,
            ShowReasoning: showChatThinking &&
                (effectiveThread?.ReasoningLevel ?? effectiveThread?.ReasoningDefault) == "on",
            ShowReasoningPreview: showChatThinking &&
                (effectiveThread?.ReasoningLevel ?? effectiveThread?.ReasoningDefault) is "on" or "stream",
            ReasoningStream: showChatThinking && timeline.TurnActive &&
                (timeline.RunUsage?.RunId is null || timeline.RunUsage.RunId == timeline.ReasoningStream?.RunId)
                    ? timeline.ReasoningStream : null,
            HistoryRevision: historyRevision,
            ToolOutputConnectionEpoch: dataProvider?.ToolOutputConnectionEpoch,
            LoadToolOutputAsync: dataProvider is null ? null : dataProvider.LoadToolOutputAsync,
            ToolDetailsProfileState: dataProvider?.ToolDetailsProfileState ?? default,
            ReadToolDetailsProfileState: dataProvider is null ? null : dataProvider.ReadToolDetailsProfileState,
            UserDisplayName: props.UserDisplayName,
            UserProfilePicture: props.UserProfilePicture,
            OnOpenToolDetails: _panels.IsReady ? request => _panels.Open(request, panelRevision) : null,
            ChildThreads: subagentChildren,
            OnOpenWorkspaceFile: nativeProvider is not null && _panels.AreSubagentsReady && panelSession is { } fileSession
                ? path => _panels.OpenFile(new(fileSession, path), panelRevision) : null,
            CanOpenSession: isGatewayConnected && panelSession is { } toolParentSession
                ? key => latestSnapshot.Current is { } current &&
                    string.Equals(ToConnectionState(current.ConnectionStatus), "connected", StringComparison.Ordinal) &&
                    ChatToolRowLinks.IsOpenableSubagent(
                        current.Threads, selectedIdRef.Current, toolParentSession, key)
                : null,
            CanOpenHandoffSession: isGatewayConnected && panelSession is { } handoffParentSession
                ? key => latestSnapshot.Current is { } current &&
                    string.Equals(ToConnectionState(current.ConnectionStatus), "connected", StringComparison.Ordinal) &&
                    ChatToolRowLinks.IsOpenableHandoffChild(
                        current.Threads, selectedIdRef.Current, handoffParentSession, key)
                : null,
            OnOpenSession: isGatewayConnected
                ? key => props.ComposerSession.Controller.TrySelectSession(key) : null,
            OnOpenAssistantFile: nativeProvider is not null && _panels.AreSubagentsReady && panelSession is { } artifactSession
                ? media => _panels.OpenFile(new(artifactSession,
                    ChatAssistantMediaRenderer.DisplayName(media), media.Reference.ArtifactId, media.Reference.AgentId,
                    media.MimeType ?? media.Reference.MimeType, media.Reference.SizeBytes), panelRevision)
                : null,
            ActiveReasoningId: timeline.ActiveReasoningId,
            SkillUndo: dataProvider?.SkillUndo);
        var identitySource = props.Provider as IChatAgentIdentitySource;
        var assistantAgentId = effectiveThread?.AgentId ?? "main";
        var avatarCacheRef = UseRef<AgentAvatarImageCache?>(null);
        var avatarCache = avatarCacheRef.Current ??= new AgentAvatarImageCache();
        UseEffect((Func<Action>)(() => () => avatarCache.Dispose()), avatarCache);
        var rosterSource = props.AgentRosterSource;
        var (rosterAgent, setRosterAgent) =
            UseState<ChatAgentPresentation?>(rosterSource?.FindAgent(assistantAgentId), threadSafe: true);
        UseEffect((Func<Action>)(() =>
        {
            if (rosterSource is null)
            {
                setRosterAgent(null);
                return static () => { };
            }

            void RefreshRoster()
            {
                avatarCache.Clear();
                setRosterAgent(rosterSource.FindAgent(assistantAgentId));
            }

            rosterSource.AgentRosterChanged += OnAgentRosterChanged;
            RefreshRoster();
            return () => rosterSource.AgentRosterChanged -= OnAgentRosterChanged;

            void OnAgentRosterChanged(object? sender, EventArgs args) => RefreshRoster();
        }), assistantAgentId, (object?)rosterSource ?? this);
        var selectedRosterAgent = string.Equals(rosterAgent?.AgentId, assistantAgentId, StringComparison.Ordinal)
            ? rosterAgent
            : null;
        var (loadedAssistantIdentity, setLoadedAssistantIdentity) =
            UseState<ChatAgentIdentity?>(null, threadSafe: true);
        // One Gateway identity serves the welcome header and transcript avatars for the current agent.
        UseEffect((Func<Action>)(() =>
        {
            if (!isGatewayConnected || identitySource is null || selectedRosterAgent is not null)
            {
                setLoadedAssistantIdentity(null);
                return static () => { };
            }

            var cancelled = false;
            _ = LoadIdentityAsync();
            return () => cancelled = true;

            async Task LoadIdentityAsync()
            {
                try
                {
                    var identity = await identitySource.LoadAgentIdentityAsync(assistantAgentId);
                    if (!cancelled)
                        setLoadedAssistantIdentity(identity);
                }
                catch (Exception ex)
                {
                    if (!cancelled)
                        OpenClawTray.Services.Logger.Warn($"[Chat] Agent identity unavailable: {ex.GetType().Name}");
                }
            }
        }), assistantAgentId, isGatewayConnected, (object?)identitySource ?? this, selectedRosterAgent ?? (object)this);
        var assistantIdentity = props.AssistantIdentityOverride ?? selectedRosterAgent?.ToChatAgentIdentity() ??
            (string.Equals(loadedAssistantIdentity?.AgentId, assistantAgentId, StringComparison.Ordinal)
                ? loadedAssistantIdentity
                : null);

        _resolvePagedSubagent = threadId =>
        {
            var pagedChild = pagedSubagents.FirstOrDefault(child =>
                child.Id == threadId && child.IsSubagent && !child.IsArchived
                && child.ParentSessionKey == panelSession);
            return pagedChild is not null
                && nativeProvider is not null
                && panelSession is { } parentSessionKey
                && panelSessionId is { } parentSessionId
                && nativeProvider.ToolOutputConnectionEpoch is { } connectionEpoch
                && panelProfile.IsAvailable
                    ? new(nativeProvider, pagedChild, parentSessionKey, parentSessionId,
                        panelResetGeneration, panelConnection, connectionEpoch, panelProfile)
                    : null;
        };

        void SelectThread(string threadId)
        {
            _pagedSubagentSelection = _resolvePagedSubagent?.Invoke(threadId);
            if (selectedIdRef.Current != threadId) _panels.Invalidate();
            props.Dashboards?.CancelPendingOpenExcept(threadId);
            _pendingSelectedThreadId = threadId;
            selectedIdRef.Current = threadId;
            setSelectedId(threadId);
            if (!props.Compact && props.ComposerSession.Controller.FindDraft(threadId) is null
                && props.Provider is OpenClawChatDataProvider native)
                native.RememberSelectedThread(threadId);
        }

        // Bound once (idempotent) so the composer controller can hand a freshly
        // created "/new" session or Workspace selection back to the root's
        // selection state without the controller depending on Reactor state directly.
        props.ComposerSession.Controller.BindSelectionHandoff(SelectThread);

        Action<string>? onSuggestionPicked = null;
        if (mode == ReactorChatTimelineMode.Empty && effectiveThread is { } suggestionThread)
        {
            onSuggestionPicked = suggestion =>
            {
                if (firstSendInFlight)
                    return;

                setFirstSendInFlight(true);
                setScrollToBottomToken(scrollToBottomToken + 1);
                async Task SendSuggestionAsync()
                {
                    try
                    {
                        await props.ComposerSession.Controller.SendSuggestionAsync(
                            suggestionThread.Id, suggestionThread.Title, suggestion);
                    }
                    finally
                    {
                        setFirstSendInFlight(false);
                    }
                }
                ObserveFireAndForget(SendSuggestionAsync());
            };
        }

        // The first send from an authoritatively empty conversation mounts the transcript fresh;
        // its first rows are new messages, not loaded history, so they keep their entrance.
        var emptyConversationId = UseRef<string?>(null);
        var admitInitialEntrances = mode == ReactorChatTimelineMode.Timeline && effectiveThread is not null
            && string.Equals(emptyConversationId.Current, effectiveThread.Id, StringComparison.Ordinal);
        emptyConversationId.Current = mode == ReactorChatTimelineMode.Empty ? effectiveThread?.Id : null;
        var linkReaderDispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        bool LinkPreviewSourceCurrent()
        {
            if (panelSession is null || selectedIdRef.Current != panelSession ||
                latestSnapshot.Current is not { } current ||
                !string.Equals(ToConnectionState(current.ConnectionStatus), "connected", StringComparison.Ordinal) ||
                current.CurrentHistoryThreads?.Contains(panelSession) != true ||
                (current.TimelineGenerations?.GetValueOrDefault(panelSession) ?? 0) != timelineGeneration ||
                nativeProvider is null || !panelProfile.IsAvailable ||
                nativeProvider.ToolDetailsProfileState != panelProfile ||
                nativeProvider.ToolDetailsGeneration != panelConnection)
                return false;

            var currentThread = current.Threads.FirstOrDefault(thread => thread.Id == panelSession);
            return currentThread is null ||
                string.Equals(currentThread.AgentId, panelAgentId, StringComparison.Ordinal);
        }

        bool LinkReaderSourceCurrent(IChatGatewayBridge bridge, long connectionEpoch)
        {
            var currentBridge = nativeProvider?.GatewayBridge;
            var currentProfile = nativeProvider?.ToolDetailsProfileState ?? default;
            if (panelSession is null || browserProfileId is null ||
                selectedIdRef.Current != panelSession ||
                latestSnapshot.Current is not { } current ||
                !string.Equals(ToConnectionState(current.ConnectionStatus), "connected", StringComparison.Ordinal) ||
                !bridge.IsConnected || bridge.LinkReaderConnectionEpoch != connectionEpoch ||
                nativeProvider is null || !currentProfile.IsAvailable || currentProfile.IsRetired ||
                currentBridge is null ||
                !string.Equals(
                    ChatBrowserProfileIdentity.Create(
                        currentBridge.GatewayRecordId, currentBridge.LinkBrowserProfileId),
                    browserProfileId,
                    StringComparison.Ordinal))
                return false;

            var currentThread = current.Threads.FirstOrDefault(thread => thread.Id == panelSession);
            return currentThread is null ||
                string.Equals(currentThread.AgentId, panelAgentId, StringComparison.Ordinal);
        }

        bool CanLoadLinkPreview(Uri uri)
        {
            var bridge = nativeProvider?.GatewayBridge;
            return CurrentApp?.Settings?.ToSettingsData().ShowChatLinkPreviews == true &&
                LinkPreviewSourceCurrent() &&
                bridge is { IsConnected: true, LinkReaderConnectionEpoch: not null } &&
                ChatLinkReaderPolicy.IsPreviewMethodAvailable(
                    uri, bridge.AdvertisedControlUiLinkReaders, bridge.IsLinkReaderMethodAdvertised);
        }

        bool OpenReaderTab(
            IChatGatewayBridge bridge,
            ControlUiLinkReaderDescriptor reader,
            Uri uri,
            long connectionEpoch,
            bool refresh = false)
        {
            var opened = _panels.OpenLinkReader(reader, uri, panelRevision);
            if (opened is null)
                return _panels.OpenBrowser(uri, newTab: true, panelRevision);
            if (opened.ShouldLoad)
            {
                var cancellation = _panels.BeginLinkReaderRequest(opened.Tab.Id);
                if (cancellation is not null)
                    RunFireAndForget(_ => LoadLinkReaderAsync(
                        bridge, reader, uri, opened.Tab.Id, connectionEpoch, refresh, cancellation));
            }
            return true;
        }

        async Task LoadLinkReaderAsync(
            IChatGatewayBridge bridge,
            ControlUiLinkReaderDescriptor reader,
            Uri uri,
            string tabId,
            long connectionEpoch,
            bool refresh,
            CancellationTokenSource cancellation)
        {
            ChatLinkReaderDocument? document = null;
            string? error = null;
            var clearCachedDocument = false;
            try
            {
                var parameters = ChatLinkReaderPolicy.CreateDetailRequestParameters(
                    uri, reader, effectiveThread?.AgentId, panelSession, refresh);

                var response = await bridge.RequestLinkReaderAsync(
                    reader.DetailMethod, parameters, connectionEpoch, cancellation.Token).ConfigureAwait(false);
                if (bridge.IsConnected && bridge.LinkReaderConnectionEpoch == connectionEpoch &&
                    ChatLinkReaderPolicy.FindCurrentReaderDescriptor(
                        reader, bridge.AdvertisedControlUiLinkReaders) is not null &&
                    !ChatLinkReaderResponseParser.TryParseDocument(response, uri, out document))
                    error = ChatMarkdownPresentation.Localized(
                        "Chat_LinkReader_Unavailable", "This preview is unavailable");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Chat] Link-reader request failed ({ex.GetType().Name}).");
                clearCachedDocument = ChatLinkReaderPolicy.IsAuthorizationFailure(ex);
                error = ChatMarkdownPresentation.Localized(
                    "Chat_LinkReader_Unavailable", "This preview is unavailable");
            }
            finally
            {
                var dispatched = linkReaderDispatcher.TryEnqueue(() =>
                    {
                        try
                        {
                            if (!cancellation.IsCancellationRequested)
                            {
                                if (bridge.IsConnected &&
                                    bridge.LinkReaderConnectionEpoch == connectionEpoch &&
                                    ChatLinkReaderPolicy.FindCurrentReaderDescriptor(
                                        reader, bridge.AdvertisedControlUiLinkReaders) is not null &&
                                    LinkReaderSourceCurrent(bridge, connectionEpoch))
                                    _panels.UpdateLinkReaderTab(
                                        tabId, cancellation, document, error, clearCachedDocument);
                                else
                                    _panels.RetireLinkReaderRequest(tabId, cancellation);
                            }
                        }
                        finally
                        {
                            _panels.CompleteLinkReaderRequest(tabId, cancellation);
                        }
                    });
                if (!dispatched)
                    _panels.CompleteLinkReaderRequest(tabId, cancellation);
            }
        }

        bool OpenInlineChatLink(Uri uri)
        {
            if (!_panels.IsReady)
            {
                var currentProfile = nativeProvider?.ToolDetailsProfileState ?? default;
                if (nativeProvider is null || panelSession is null || !currentProfile.IsRefreshing ||
                    currentProfile.IsRetired ||
                    selectedIdRef.Current != panelSession ||
                    nativeProvider.ToolDetailsProfileState != currentProfile ||
                    nativeProvider.ToolDetailsGeneration != panelConnection ||
                    latestSnapshot.Current is not { } current ||
                    !string.Equals(ToConnectionState(current.ConnectionStatus), "connected", StringComparison.Ordinal) ||
                    current.CurrentHistoryThreads?.Contains(panelSession) != true)
                    return false;

                return _panels.DeferBrowserOpen(
                    uri, _panels.Revision, currentProfile.Revision, panelConnection);
            }
            var bridge = nativeProvider?.GatewayBridge;
            if (bridge is { IsConnected: true, LinkReaderConnectionEpoch: long epoch } &&
                ChatLinkReaderPolicy.TryResolveReader(uri, bridge.AdvertisedControlUiLinkReaders, out var reader) &&
                reader is not null)
                return OpenReaderTab(bridge, reader, uri, epoch);
            return _panels.OpenBrowser(uri, newTab: true, panelRevision);
        }

        UseEffect((Func<Action>)(() =>
        {
            if (_panels.TakeDeferredBrowserOpen() is { } uri)
                ChatMarkdownLinkActionCallbacks.OpenInlineOrFallback(
                    uri,
                    OpenInlineChatLink,
                    externalUri => RunFireAndForget(
                        _ => ChatMarkdownLinkActions.OpenDeferredExternallyAsync(externalUri)));
            while (_panels.TakeDiscardedBrowserOpen() is { } discardedUri)
                RunFireAndForget(_ => ChatMarkdownLinkActions.OpenDeferredExternallyAsync(discardedUri));
            return static () => { };
        }), (object?)panelSession ?? this, panelConnection, panelRevision, panelProfile);

        async Task<ChatMarkdownPreviewResult?> LoadLinkPreviewAsync(
            Uri uri, CancellationToken cancellationToken)
        {
            if (!CanLoadLinkPreview(uri) ||
                nativeProvider?.GatewayBridge is not { IsConnected: true, LinkReaderConnectionEpoch: long epoch } bridge)
                return null;

            var readers = bridge.AdvertisedControlUiLinkReaders;
            var isPagePreview = !ChatLinkReaderPolicy.TryResolveReaderClaim(uri, readers, out var reader);
            string method;
            object parameters;
            if (!isPagePreview)
            {
                if (reader?.PreviewMethod is not { } previewMethod ||
                    !bridge.IsLinkReaderMethodAdvertised(previewMethod))
                    return null;
                method = previewMethod;
                var readerParameters = new Dictionary<string, object?> { ["url"] = uri.AbsoluteUri };
                if (!string.IsNullOrWhiteSpace(effectiveThread?.AgentId))
                    readerParameters["agentId"] = effectiveThread.AgentId;
                if (reader.SessionScoped && !string.IsNullOrWhiteSpace(panelSession))
                    readerParameters["sessionKey"] = panelSession;
                parameters = readerParameters;
            }
            else
            {
                method = "controlUi.linkPreview";
                parameters = new { url = uri.AbsoluteUri };
            }

            bool IsCurrent() =>
                bridge.IsConnected &&
                bridge.LinkReaderConnectionEpoch == epoch &&
                LinkPreviewSourceCurrent() &&
                ChatLinkReaderPolicy.IsPreviewRouteCurrent(
                    uri,
                    isPagePreview ? null : reader,
                    bridge.AdvertisedControlUiLinkReaders,
                    bridge.IsLinkReaderMethodAdvertised) &&
                CanLoadLinkPreview(uri);

            try
            {
                var response = isPagePreview
                    ? await bridge.RequestPageLinkPreviewAsync(uri, epoch, cancellationToken).ConfigureAwait(false)
                    : await bridge.RequestLinkReaderAsync(method, parameters, epoch, cancellationToken)
                        .ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                    return null;
                var valid = isPagePreview
                    ? ChatLinkReaderResponseParser.TryParsePagePreview(response, out var pagePreview)
                    : ChatLinkReaderResponseParser.TryParsePreview(response, uri, out pagePreview);
                var current = IsCurrent();
                return new ChatMarkdownPreviewResult(
                    current && valid ? pagePreview?.Title : null,
                    current && valid ? pagePreview?.Description : null,
                    IsCurrent);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Chat] Link-preview request failed ({ex.GetType().Name}).");
                return new ChatMarkdownPreviewResult(null, null, IsCurrent);
            }
        }

        var linkPreviewSource = (
            SelectedSession: selectedIdRef.Current,
            Session: panelSession,
            AgentId: panelAgentId,
            ConnectionEpoch: panelConnection,
            TimelineGeneration: timelineGeneration,
            HistoryRevision: historyRevision,
            Profile: panelProfile,
            IsConnected: isGatewayConnected,
            ReaderCatalog: readerCatalogKey,
            HasCurrentHistory: panelSession is not null &&
                latestSnapshot.Current?.CurrentHistoryThreads?.Contains(panelSession) == true,
            IsEnabled: CurrentApp?.Settings?.ToSettingsData().ShowChatLinkPreviews == true);
        markdownLinkActionCallbacks.Update(
            OpenInlineChatLink,
            () => CurrentApp?.Settings?.ToSettingsData().OpenChatLinksExternally == true,
            LoadLinkPreviewAsync,
            CanLoadLinkPreview,
            RetryLinkReader,
            linkPreviewSource);

        void RetryLinkReader(string tabId)
        {
            var tab = _panels.BrowserTabs.FirstOrDefault(candidate => candidate.Id == tabId);
            var bridge = nativeProvider?.GatewayBridge;
            if (tab?.Reader is not { } currentReader ||
                bridge is not { IsConnected: true, LinkReaderConnectionEpoch: long epoch } ||
                !ChatLinkReaderPolicy.TryResolveReader(
                    tab.Uri, bridge.AdvertisedControlUiLinkReaders, out var eligibleReader) ||
                eligibleReader is null ||
                eligibleReader.PluginId != currentReader.PluginId ||
                eligibleReader.Id != currentReader.Id)
                return;
            OpenReaderTab(bridge, eligibleReader, tab.Uri, epoch, refresh: true);
        }

        var timelineElement = Component<ReactorChatTimeline, ReactorChatTimelineProps>(new ReactorChatTimelineProps(
            mode,
            timelineProps,
            HistoryRevision: historyRevision,
            TryCopyText: props.TryCopyText,
            HistoryFailed: historyFailed,
            OnRetryHistory: historyFailed && nativeProvider is not null && effectiveThread is { } retryThread
                ? () => RunFireAndForget(ct => nativeProvider.RetryHistoryAsync(retryThread.Id, ct))
                : null,
            AssistantIdentity: assistantIdentity,
            AssistantAgentId: assistantAgentId,
            AssistantCatalog: props.ComposerSession.Placement?.State.Catalog,
            AssistantAvatarImageSource: avatarCache,
            AssistantRosterAgent: selectedRosterAgent,
            ViewportWidth: contentWidth,
            AdmitInitialEntrances: admitInitialEntrances,
            HistoryNavigationScope: effectiveThread is not null && nativeProvider is not null
                ? nativeProvider.GetHistoryNavigationScope(effectiveThread.Id) : default,
            OnOpenInlineLink: markdownLinkActionCallbacks.OpenInlineLink,
            OpenChatLinksExternally: markdownLinkActionCallbacks.OpenExternally,
            LoadLinkPreview: markdownLinkActionCallbacks.LoadPreview,
            CanLoadLinkPreview: markdownLinkActionCallbacks.CanLoadPreview)
        {
            LinkActionCallbacks = markdownLinkActionCallbacks,
            CompactTranscript = props.Compact,
        });

        var pendingQuestion = effectiveThread is null ? null : questionSnapshot?.Prompts.FirstOrDefault(prompt =>
            prompt.Request.Status == "pending"
            && ChatQuestionCoordinator.Matches(prompt.Request, effectiveThread.Id, effectiveThread.AgentId));
        var questionCollapsed = pendingQuestion is not null && collapsedQuestionId == pendingQuestion.Request.Id;
        var helperComposer = props.HelperComposer?.Invoke();
        var composerVisible = (pendingQuestion is null || questionCollapsed) && helperComposer?.Hidden != true;
        Element composerElement;
        if (effectiveThread is null)
        {
            composerElement = Empty();
        }
        else
        {
            var composerInputs = new ChatComposerInputs(
                ConnectionState: connectionState,
                TurnActive: timeline.TurnActive,
                CurrentThread: effectiveThread,
                AvailableModels: snapshot.AvailableModels,
                ModelChoices: snapshot.ModelChoices,
                MessageOptionsDisabled: hasPendingQueuedSend,
                QueuedMessages: queuedMessages,
                AvailableCommands: snapshot.AvailableCommands,
                CommandsSupported: snapshot.CommandsSupported,
                SessionModelCatalogEligible: selectedMaterializedThread is not null
                    && nativeProvider?.SupportsSessionScopedModelCatalog == true,
                ModelCatalogRevision: nativeProvider?.ModelCatalogRevision ?? 0)
            {
                IsVisible = composerVisible,
                ShowPlacementPickers = !props.Compact && placementHistoryReady
                    && mode == ReactorChatTimelineMode.Empty
                    && draft?.UsesGatewayDefaultAgent != true
                    && props.AgentRosterSource?.AgentsListUnsupported != true
                    && props.HelperAccessory is null,
                PlacementTargetIsEmpty = isEmptyConversation,
                PlacementHistoryReady = placementHistoryReady,
                PlacementTargetIsNew = isComposeOnly,
                PlacementRequiresCreation = draft is { UsesGatewayDefaultAgent: false },
                PlacementDraft = draft,
                AgentIdentity = assistantIdentity,
                AgentRosterPresentation = selectedRosterAgent,
                ContextUsage = contextUsage
            };
            composerElement = Component<ReactorChatComposer, ReactorChatComposerViewProps>(new(
                props.ComposerSession,
                composerInputs,
                snapshot,
                () => setScrollToBottomToken(scrollToBottomToken + 1),
                Compact: props.Compact,
                Throughput: props.Provider as IChatThroughputSource,
                Minimal: props.MinimalComposer,
                PlaceholderOverride: helperComposer?.Placeholder));
        }

        var questions = props.HelperAccessory is { } helperAccessory
            ? helperAccessory(viewportWidth, viewportHeight)
            : props.Provider is OpenClawChatDataProvider { Questions: { } questionCoordinator }
            && effectiveThread is not null
                ? Component<ReactorQuestionPanel, ReactorQuestionPanelProps>(
                    new(questionCoordinator, effectiveThread.Id, effectiveThread.AgentId, contentWidth, viewportHeight,
                        collapsed => setCollapsedQuestionId(collapsed ? pendingQuestion?.Request.Id : null), questionCollapsed))
                : Empty();
        var composerAreaRef = this.UseElementRef<ChatMotionHost>();
        var showWelcome = !props.Compact && mode == ReactorChatTimelineMode.Empty && props.HelperAccessory is null;
        var taskWelcomeMode = UseRef(showWelcome);
        taskWelcomeMode.Current = showWelcome;
        var ensureTaskComposerVisible = UseMemo<Action>(() => () =>
        {
            if (taskWelcomeMode.Current && composerAreaRef.Current is { } area)
                area.DispatcherQueue.TryEnqueue(() =>
                {
                    if (area.IsLoaded && taskWelcomeMode.Current
                        && ChatMotion.FindByAutomationId(area, "ChatWritingSurface") is FrameworkElement writing)
                        writing.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                });
        }, Array.Empty<object>());
        var taskSuggestions = props.Provider is OpenClawChatDataProvider { TaskSuggestions: { } taskCoordinator }
            && effectiveThread is not null
                ? Component<ReactorTaskSuggestionPanel, ReactorTaskSuggestionPanelProps>(
                    new(taskCoordinator, effectiveThread.Id, effectiveThread.AgentId, viewportWidth, viewportHeight,
                        taskComposerHeight + (showWelcome ? 24 : 0) + taskQuestionHeight + taskPendingHeight + taskReviewHeight + taskPillHeight,
                        ensureTaskComposerVisible))
                : Empty();
        // The first send moves the composer from the centered welcome block to the bottom.
        // Measure its input box (the same control in both layouts, unlike the welcome block
        // around it) where it is now; after layout it slides from there, without moving focus.
        var composerContentRef = this.UseElementRef<Grid>();
        var composerWasWelcome = UseRef(false);
        if (composerWasWelcome.Current && !showWelcome
            && composerContentRef.Current is { } composerContent && composerAreaRef.Current is { } composerScroller
            && ChatMotion.FindByAutomationId(composerContent, "ChatComposerInput") is { } composerInput)
            ChatMotion.SlideFromCurrentPosition(composerInput, composerScroller, WelcomeComposerSlideMilliseconds);
        composerWasWelcome.Current = showWelcome;
        // Keep the composer at the same tree position across the first send. Moving
        // the control into a different parent would lose focus, caret and flyouts.
        var composerArea = ChatMotion.Host(ScrollViewer(
            Grid([GridSize.Star()], [GridSize.Auto, GridSize.Auto],
                Border(composerElement.WithKey("chat-composer"))
                    .OnMount(control => ObserveTaskReservedRow(control, setTaskComposerHeight, writingSurfaceOnly: true))
                    .OnUnmount(StopObservingTaskReservedRow)
                    .WithKey("chat-composer-intrinsic").Grid(row: 0),
                showWelcome
                    ? ReactorChatWelcome.Secondary(
                            ChatWelcomePresentation.RecentChats(snapshot.Threads, effectiveThread?.Id, effectiveThread?.AgentId),
                            key => props.ComposerSession.Controller.TrySelectSession(key), onSuggestionPicked, firstSendInFlight,
                            props.AskOpenClawAvailable)
                        .Margin(ChatVisuals.Gutter(contentWidth), 12, ChatVisuals.Gutter(contentWidth), 24)
                        .Grid(row: 1)
                    : Empty().Grid(row: 1))
                .Margin(0, showWelcome ? 24 : 0, 0, 0)
                .VAlign(showWelcome ? VerticalAlignment.Center : VerticalAlignment.Top)
                .Ref(composerContentRef))
            .Set(scroll =>
            {
                scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                scroll.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                scroll.VerticalContentAlignment = showWelcome ? VerticalAlignment.Center : VerticalAlignment.Top;
            })
            .MaxHeight(props.Compact ? 260 : double.PositiveInfinity)
            .IsVisible(composerVisible)
            .AutomationId("ChatComposerArea"))
            .Ref(composerAreaRef)
            .OnUnmountAdd(ChatMotion.Reset)
            .WithKey("chat-composer-area");
        // A docked card spans the reserved trailing column. A floating one covers only the transcript row, so like the
        // web card above its chat footer it ends above the questions, queue, review and pills stacked over the composer.
        var detailsCard = ChatMotion.Host(Border(Component<ReactorChatSessionDetails, ReactorChatSessionDetailsProps>(
                    new(effectiveThread, _sessionDetails.Snapshot,
                        nativeProvider is not null && _panels.AreSubagentsReady && panelSession is { } outputSession
                            ? artifact => _panels.OpenFile(new(outputSession, artifact.Title, artifact.Id,
                                effectiveThread?.AgentId, artifact.MimeType, artifact.SizeBytes), panelRevision)
                            : null,
                        avatarCache, _sessionDetails.Retry, details.Opened,
                        isGatewayConnected ? key => props.ComposerSession.Controller.TrySelectSession(key) : null,
                        _panels.AreSubagentsReady ? () => { _panels.OpenSubagents(panelRevision); } : null,
                        RunProgress: timelineProps.RunProgress,
                        OnRefreshProgress: _sessionDetails.CanRefreshProgress ? _sessionDetails.RefreshProgress : null,
                        OnClearProgress: _sessionDetails.CanClearProgress ? _sessionDetails.ClearProgress : null,
                        ProgressActionState: _sessionDetails.ProgressActionState,
                        HasDashboard: dashboardTarget is { } outputDashboard
                            && dashboardBinding?.HasBoardContentFor(outputDashboard.SessionKey) == true,
                        OnOpenDashboard: dashboardTarget is { } openDashboard
                            ? () => _panels.OpenDashboard(openDashboard) : null,
                        Subagents: allSubagentChildren)))
                .CornerRadius(8)
                // Opaque, like the web's popover surface: a floating card covers transcript text.
                .Background(Theme.Ref("ChatSessionDetailsSurfaceBrush"))
                .BorderBrush(Theme.Ref("ChatStrokeBrush"))
                .BorderThickness(1)
                // Only the floating card is raised above the transcript it covers.
                .Translation(0, 0, details.Docked ? 0 : 32)
                .Set(card => card.Shadow ??= new Microsoft.UI.Xaml.Media.ThemeShadow())
                // The collapsed card owns its vertical spacing, so a closed card adds no height to auto rows.
                .Margin(0, details.TopFor(conversationTop), 0, ChatSessionDetailsState.CardGap)
                .IsVisible(details.Rendered))
            .ExitWhenClosing(details.Closing,
                new System.Numerics.Vector3((float)(ChatSessionDetailsState.CardWidth
                    + ChatSessionDetailsState.InlineInset), 0, 0),
                ChatSessionDetailsState.MotionMilliseconds, details.CompleteClose)
            .EnterWhenShown(details.Opened, new System.Numerics.Vector3((float)(ChatSessionDetailsState.CardWidth / 2), 0, 0),
                ChatSessionDetailsState.MotionMilliseconds, animate: details.Animate)
            .HAlign(HorizontalAlignment.Right)
            .VAlign(details.Docked ? VerticalAlignment.Stretch : VerticalAlignment.Top)
            .Width(ChatSessionDetailsState.WidthFor(viewportWidth))
            .Margin(0, 0, ChatSessionDetailsState.InlineInset, 0)
            .WithKey("chat-session-details")
            .Grid(row: 0, column: 0, rowSpan: details.Docked || showWelcome ? 6 : 1, columnSpan: 2);
        // Each slot beside the card moves as one, so the chat slides aside as the card docks and back as it closes.
        var chatShift = (float)(ChatSessionDetailsState.DockedSpace / 2);
        var chatShiftAnimates = details.Reserving ? details.Animate : details.Closing;
        Element Aside(Element content, int row) =>
            ChatMotion.Host(content)
                .ShiftWhenReserved(details.Reserving, chatShift, ChatSessionDetailsState.MotionMilliseconds, chatShiftAnimates)
                .WithKey("chat-aside-" + row)
                .Grid(row: row);
        var conversation = Grid(
            [GridSize.Star(), GridSize.Px(detailsReserve)],
            [showWelcome ? GridSize.Auto : props.Compact ? (isEmptyConversation ? GridSize.Auto : GridSize.Star()) : GridSize.Star(),
                GridSize.Auto, GridSize.Auto, GridSize.Auto, GridSize.Auto, showWelcome ? GridSize.Star() : GridSize.Auto],
            // Theme artwork behind everything else, as the dashboard draws it behind its new-session page and chats.
            (props.Compact
                    ? Empty()
                    : ChatBackgroundArtwork.Render(showWelcome ? ThemeBackgroundSurface.NewSession : ThemeBackgroundSurface.Conversation))
                .WithKey("chat-background-artwork").Grid(row: 0, rowSpan: 6),
            Aside(showWelcome || (props.Compact && isEmptyConversation)
                ? Empty()
                : props.Compact
                    ? Border(timelineElement)
                    : timelineElement, 0),
            Aside(Border(VStack(0, taskSuggestions, Border(questions)
                .OnMount(control => ObserveTaskReservedRow(control, setTaskQuestionHeight)).OnUnmount(StopObservingTaskReservedRow))), 1),
            // A stable wrapper keeps the panel's own mount and unmount (and its fade) inside this slot.
            Aside(Border(ReactorChatPendingMessages.Render(timelineProps, contentWidth, viewportHeight))
                .OnMount(control => ObserveTaskReservedRow(control, setTaskPendingHeight)).OnUnmount(StopObservingTaskReservedRow), 2),
            Aside(Border(Component<ReactorChatProviderReview, ReactorChatProviderReviewProps>(
                    new(isGatewayConnected ? effectiveThread?.ProviderReview : null, contentWidth)))
                .OnMount(control => ObserveTaskReservedRow(control, setTaskReviewHeight)).OnUnmount(StopObservingTaskReservedRow), 3),
            // Panel pills share one reading-width row; each pill hides itself when it has nothing to open.
            Aside(Border(HStack(6,
                    Component<ReactorChatSubagentsPill, ReactorChatSubagentsPillProps>(new(_panels, subagentChildren))
                        .WithKey("chat-subagents-pill"),
                    Component<ReactorChatFilesPill, ReactorChatFilesPillProps>(
                            new(_panels, _files, panelRevision, _panels.AreSubagentsReady, _files.Version))
                        .WithKey("chat-files-pill")))
                .MaxWidth(ChatVisuals.ReadingWidth)
                .Margin(ChatVisuals.Gutter(contentWidth), 0, ChatVisuals.Gutter(contentWidth), 0)
                .HAlign(HorizontalAlignment.Stretch)
                .OnMount(control => ObserveTaskReservedRow(control, setTaskPillHeight)).OnUnmount(StopObservingTaskReservedRow), 4),
            Aside(composerArea, 5),
            detailsCard)
            .Background(Theme.Ref("ChatCanvasBrush"))
            .Set(grid =>
            {
                grid.Style = (Style)Application.Current.Resources["ChatCanvasStyle"];
                grid.ClearValue(Microsoft.UI.Xaml.Controls.Panel.BackgroundProperty);
            })
            .HAlign(HorizontalAlignment.Stretch)
            .VAlign(VerticalAlignment.Stretch)
            .OnMount(control => ObserveConversationViewport(control, width =>
            {
                setViewportMeasured(true);
                setViewportWidth(width);
            }, setViewportHeight, setConversationTop))
            .OnUnmount(StopObservingConversationViewport);
        var subagents = Component<ReactorChatSubagents, ReactorChatSubagentsProps>(
            new(allSubagentChildren, _panels, subagentRosterIncomplete));
        var files = Component<ReactorChatFiles, ReactorChatFilesProps>(
            new(_files, _files.Version, timelineProps.OnOpenWorkspaceFile));
        var launcher = ReactorChatPanelLauncher.Render(_panels, panelRevision,
            dashboardView is null ? null : explicitDashboardTarget);
        return Component<ReactorConversationPanelHost, ReactorConversationPanelHostProps>(
            new(conversation, _panels, props.ComposerSession.SetConversationVisible, timelineProps, subagents,
                dashboardView, files,
                nativeProvider is null ? null : nativeProvider.LoadWorkspaceFileAsync, launcher,
                LinkActions: markdownLinkActionCallbacks));
    }

    private sealed record ConversationViewportHandlers(SizeChangedEventHandler Size, RoutedEventHandler Loaded, EventHandler<object> Layout, Action Deactivate);
    private static readonly ConditionalWeakTable<FrameworkElement, ConversationViewportHandlers> ConversationViewports = new();
    private static void ObserveConversationViewport(FrameworkElement element, Action<double> widthChanged,
        Action<double> heightChanged, Action<double> topChanged)
    {
        var active = true;
        var queued = false;
        var previousWidth = double.NaN;
        var previousHeight = double.NaN;
        var previousTop = double.NaN;
        void Publish()
        {
            queued = false;
            if (!active || !element.IsLoaded || element.ActualHeight <= 0) return;
            var height = element.ActualHeight;
            var slot = Microsoft.UI.Xaml.Controls.Primitives.LayoutInformation.GetLayoutSlot(element);
            if (slot.Height > 0) height = Math.Min(height, slot.Height);
            for (var parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
                if (parent is FrameworkElement ancestor && ancestor.ActualHeight > 0) height = Math.Min(height, ancestor.ActualHeight);
            if (element.XamlRoot is { } root)
            {
                height = Math.Min(height, root.Size.Height);
                // Published before the width, so the first docked placement does not move.
                try
                {
                    var top = element.TransformToVisual(null).TransformPoint(default).Y;
                    if (Math.Abs(top - previousTop) >= .25 || double.IsNaN(previousTop)) { previousTop = top; topChanged(top); }
                }
                catch (ArgumentException) { }
            }
            // Auto rows can overflow their Star allocation. Their enlarged ActualHeight
            // is not extra room for tasks and must never feed the reservation loop.
            if (Math.Abs(element.ActualWidth - previousWidth) >= .25 || double.IsNaN(previousWidth))
            { previousWidth = element.ActualWidth; widthChanged(previousWidth); }
            if (Math.Abs(height - previousHeight) >= .25 || double.IsNaN(previousHeight))
            { previousHeight = height; heightChanged(height); }
        }
        void Queue()
        {
            if (!active || queued) return;
            queued = true;
            if (!element.DispatcherQueue.TryEnqueue(Publish)) queued = false;
        }
        SizeChangedEventHandler size = (_, _) => Queue();
        RoutedEventHandler loaded = (_, _) => Queue();
        EventHandler<object> layout = (_, _) => Queue();
        ConversationViewports.Add(element, new(size, loaded, layout, () => active = false));
        element.SizeChanged += size; element.Loaded += loaded; element.LayoutUpdated += layout;
        Queue();
    }
    private static void StopObservingConversationViewport(FrameworkElement element)
    {
        if (!ConversationViewports.TryGetValue(element, out var handlers)) return;
        handlers.Deactivate();
        element.SizeChanged -= handlers.Size; element.Loaded -= handlers.Loaded; element.LayoutUpdated -= handlers.Layout;
        ConversationViewports.Remove(element);
    }

    private sealed record TaskReservedRowHandlers(SizeChangedEventHandler Size, RoutedEventHandler Loaded, Action Deactivate);
    private static readonly ConditionalWeakTable<FrameworkElement, TaskReservedRowHandlers> TaskReservedRows = new();
    private static void ObserveTaskReservedRow(FrameworkElement row, Action<double> changed, bool writingSurfaceOnly = false)
    {
        var previous = double.NaN;
        var active = true;
        var queued = false;
        void Publish()
        {
            // Do not replace the intrinsic fallback with a mount-time zero. Later zeros
            // still retract a previously visible auxiliary row after it collapses.
            if (!active || !row.IsLoaded || (row.ActualHeight <= 0 && double.IsNaN(previous))) return;
            var writing = writingSurfaceOnly ? ChatMotion.FindByAutomationId(row, "ChatWritingSurface") as FrameworkElement : null;
            if (writingSurfaceOnly && row.ActualHeight <= 0 && !double.IsNaN(previous))
            {
                if (previous != 0) { previous = 0; changed(0); }
                return;
            }
            if (writingSurfaceOnly && writing is not { ActualHeight: > 0 }) return;
            var height = writingSurfaceOnly
                ? writing!.ActualHeight + ChatVisuals.ComposerBottomInset + ChatVisuals.TurnGap
                : row.ActualHeight + row.Margin.Top + row.Margin.Bottom;
            if (Math.Abs(height - previous) < .25) return;
            previous = height;
            changed(height);
        }
        void QueuePublish()
        {
            if (!active || queued) return;
            queued = true;
            if (!row.DispatcherQueue.TryEnqueue(() => { queued = false; Publish(); })) queued = false;
        }
        // WinUI may raise the event before IsLoaded and final Auto-row geometry are
        // visible. Publish on its dispatcher after that layout turn, not a pre-load zero.
        SizeChangedEventHandler handler = (_, _) => QueuePublish();
        RoutedEventHandler loaded = (_, _) => QueuePublish();
        TaskReservedRows.Add(row, new(handler, loaded, () => active = false));
        row.SizeChanged += handler;
        row.Loaded += loaded;
        QueuePublish();
    }
    private static void StopObservingTaskReservedRow(FrameworkElement row)
    {
        if (!TaskReservedRows.TryGetValue(row, out var handler)) return;
        handler.Deactivate();
        row.SizeChanged -= handler.Size;
        row.Loaded -= handler.Loaded;
        TaskReservedRows.Remove(row);
    }

    private static Element RenderLoading() =>
        Component<ReactorChatTimeline, ReactorChatTimelineProps>(new(
            ReactorChatTimelineMode.Loading,
            new ChatTimelinePresentationContext(null, Array.Empty<ChatTimelineItem>(), false, null)));

    private ChatThread? CreateComposeOnlyThread(
        IChatDataProvider provider,
        ChatDataSnapshot snapshot,
        string? explicitThreadId = null)
    {
        var composeKey = explicitThreadId ?? _pendingSelectedThreadId
            ?? (snapshot.ComposeTarget.IsReady ? snapshot.ComposeTarget.SessionKey : null);
        if (composeKey is null)
            return null;

        var cached = (provider as OpenClawChatDataProvider)?.CachedLastChatState;
        return new ChatThread
        {
            Id = composeKey,
            AgentId = _pendingSelectedThreadId is null
                ? snapshot.ComposeTarget.AgentId
                : SessionDisplayResolver.Resolve(new SessionInfo { Key = composeKey }).AgentId
                    ?? snapshot.ComposeTarget.AgentId,
            Title = _pendingSelectedThreadId is null
                ? cached?.ThreadTitle ?? "OpenClaw Windows Tray"
                : LocalizationHelper.GetString("Chat_PendingNewSessionTitle"),
            Model = cached?.Model,
            ModelProvider = cached?.ModelProvider,
            Status = ChatThreadStatus.Running,
            Activity = ChatActivity.Idle,
        };
    }

    private void OnPermission(string threadId, string requestId, string action) =>
        RunFireAndForget(ct => Props.Provider.RespondToPermissionAsync(threadId, requestId, action, ct));

    private static string ToConnectionState(string? value) =>
        value?.StartsWith("Incompatible", StringComparison.OrdinalIgnoreCase) == true
            ? "incompatible-gateway"
            : value?.StartsWith("Connected", StringComparison.OrdinalIgnoreCase) == true
                ? "connected"
                : value?.StartsWith("Connecting", StringComparison.OrdinalIgnoreCase) == true
                    ? "connecting"
                    : "disconnected";

    private static void RunFireAndForget(Func<CancellationToken, Task> operation)
    {
        _ = Task.Run(async () =>
        {
            try { await operation(CancellationToken.None); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"[chat] operation failed: {ex}"); }
        });
    }

    private static void ObserveFireAndForget(Task task)
    {
        _ = ObserveAsync(task);

        static async Task ObserveAsync(Task operation)
        {
            try { await operation; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"[chat] operation failed: {ex}"); }
        }
    }

    private static async Task LoadAsync(
        IChatDataProvider provider,
        Action<ChatDataSnapshot?> setSnapshot,
        Func<string?> getSelected,
        Action<string?> setSelected)
    {
        try
        {
            var snapshot = await provider.LoadAsync();
            setSnapshot(snapshot);
            if (getSelected() is null && snapshot.DefaultThreadId is { } defaultThreadId)
                setSelected(defaultThreadId);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[chat] load failed: {ex}");
        }
    }
}
