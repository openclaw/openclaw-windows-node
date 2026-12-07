using System.Buffers;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using OpenClaw.Chat;
using OpenClaw.Shared;
#if !OPENCLAW_TRAY_TESTS
using OpenClawTray.Helpers;
#endif
using OpenClawTray.Services;

namespace OpenClawTray.Chat;

#if OPENCLAW_TRAY_TESTS
// Shim for the test-only compilation. The real LocalizationHelper lives in
// OpenClaw.Tray.WinUI and depends on Microsoft.Windows.ApplicationModel.Resources
// which isn't available to the test project. Returning the resource key keeps
// the notification text identifiable in tests without pulling in WinAppSDK.
internal static class LocalizationHelper
{
    public static string CurrentLanguage => CultureInfo.CurrentUICulture.Name;

    public static string GetString(string resourceKey) => resourceKey switch
    {
        "Chat_TruncationMarkerFormat" => " … [{0} bytes truncated]",
        "Chat_Permission_Allow" => "Allow once",
        "Chat_Permission_AllowAlways" => "Always allow",
        "Chat_Permission_Deny" => "Deny once",
        "Chat_Permission_CommandApprovalTitle" => "Command approval requested",
        "Chat_Permission_ResultSubmittedFormat" => "Approval {0} submitted for {1}.",
        "Chat_Error_SendReturnedStatusFormat" => "Gateway returned send status '{0}'.",
        "Chat_Error_SendFailedFormat" => "Send failed: {0}",
        "TimeAgo_JustNow" => "Just now",
        "TimeAgo_MinutesFormat" => "{0}m ago",
        "TimeAgo_HoursFormat" => "{0}h ago",
        "TimeAgo_DaysFormat" => "{0}d ago",
        _ => resourceKey
    };
}
#endif

/// <summary>Loads the Gateway-resolved identity (agent.identity.get) for one agent.</summary>
public interface IChatAgentIdentitySource
{
    Task<ChatAgentIdentity?> LoadAgentIdentityAsync(string agentId);
}

/// <summary>Provides the current Workspace presentation for a Gateway roster agent.</summary>
public interface IChatAgentRosterSource
{
    event EventHandler? AgentRosterChanged;

    bool AgentsListUnsupported => false;

    ChatAgentPresentation? FindAgent(string agentId);
}

/// <summary>The display identity already composed from the current Gateway roster and resolved identity.</summary>
public sealed record ChatAgentPresentation(
    string AgentId,
    string Name,
    string? AvatarUrl = null,
    string? Emoji = null,
    long Revision = 0)
{
    internal ChatAgentIdentity ToChatAgentIdentity() => new(AgentId, Name, AvatarUrl, Emoji);
}

/// <summary>Gateway identity for one agent. Absent values let the roster or generated face decide.</summary>
public sealed record ChatAgentIdentity(
    string AgentId,
    string? DisplayName = null,
    string? AvatarUrl = null,
    string? Emoji = null);

/// <summary>
/// Adapts <see cref="IChatGatewayBridge"/> (which wraps a live
/// <see cref="OpenClawGatewayClient"/>) into the
/// <see cref="IChatDataProvider"/> contract consumed by the native chat components.
/// </summary>
/// <remarks>
/// Maps gateway signals into <see cref="ChatTimelineState"/> events:
/// <list type="bullet">
///   <item><c>SessionsUpdated</c> → rebuild <see cref="ChatThread"/> set.</item>
///   <item><c>chat.history</c> RPC → fold past messages into the timeline
///         (called automatically once per thread on first selection).</item>
///   <item><c>ChatMessageReceived</c> (role=assistant, final) →
///         <see cref="ChatMessageEvent"/> + <see cref="ChatTurnEndEvent"/>.</item>
///   <item><c>ChatMessageReceived</c> (role=assistant, delta) → streaming
///         cumulative <see cref="ChatMessageEvent"/>. This is the only live
///         assistant text source; agent stream=assistant text is ignored.</item>
///   <item><c>ChatMessageReceived</c> (role=user) → ignored (the local
///         <see cref="SendMessageAsync"/> already added the user entry).</item>
///   <item><c>AgentEventReceived</c> stream=reasoning → reasoning entry
///         (<see cref="ChatReasoningEvent"/>/<see cref="ChatReasoningDeltaEvent"/>).</item>
///   <item><c>AgentEventReceived</c> stream=lifecycle phase=start/end/error →
///         <see cref="ChatThinkingEvent"/>/<see cref="ChatTurnEndEvent"/>/<see cref="ChatErrorEvent"/>.</item>
///   <item><c>AgentEventReceived</c> stream=tool/job → tool start/output/error
///         and turn-end timeline events.</item>
/// </list>
/// <para>
/// Active <c>runId</c>s are tracked per thread (set on lifecycle.start,
/// cleared on lifecycle.end) so <see cref="StopResponseAsync"/> can issue
/// a <c>chat.abort</c> RPC. Immutable session IDs returned by
/// <c>chat.history</c> are persisted per thread and forwarded on
/// subsequent <see cref="SendMessageAsync"/> calls.
/// </para>
/// </remarks>
public sealed class OpenClawChatDataProvider : IChatDataProvider, IChatAgentIdentitySource, IChatThroughputSource
{
    internal const int MaxEntryTextBytes = 256 * 1024;
    private readonly IChatGatewayBridge _bridge;
    private readonly ChatTelemetryTracker _telemetry = new();
    private readonly ChatThroughputTracker _throughput;
    private readonly TimeProvider _timeProvider;
    private readonly ChatMetadataStore _metadataStore;
    private readonly ChatStatePersistence _persistence;
    private readonly ChatConversationState _state;
    private readonly ChatHistoryLoader _historyLoader;
    internal ChatQuestionCoordinator? Questions { get; }
    internal ChatTaskSuggestionCoordinator? TaskSuggestions { get; }
    internal ChatSkillUndoTracker SkillUndo { get; }
    private readonly Action<Action>? _post;
    private readonly Func<Func<Task>, Task> _deferredAbortScheduler;
    private readonly Func<Func<Task>, Task> _queueDrainScheduler;
    private readonly object _publishGate = new();
    private readonly Dictionary<int, int> _deliveryDepthByThread = [];
    private readonly ManualResetEventSlim _disposeCompleted = new();
    private readonly List<ChatProviderNotification> _pendingPublishNotifications = [];
    private ChatDataSnapshot? _pendingPublishSnapshot;
    private int _activeDeliveries;
    private bool _publishScheduled;
    private bool _publishDisposed;
    private long _modelCatalogRevision;

    /// <summary>Whether any thread is in an aborted state (suppress TTS/notifications).</summary>
    public bool IsResponseSuppressed => _state.IsResponseSuppressed;

    public string DisplayName => "OpenClaw gateway";
    public IChatPlacementGateway? PlacementGateway => _bridge.PlacementGateway;
    internal IChatGatewayBridge GatewayBridge => _bridge;

    public async Task<ChatAgentIdentity?> LoadAgentIdentityAsync(string agentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        var response = await _bridge.RequestAgentIdentityAsync(agentId).ConfigureAwait(false);
        return ChatWelcomePresentation.ParseAgentIdentity(agentId, response);
    }

    /// <summary>Last-known chat state from a previous session, used for pre-connection UI.</summary>
    internal LastChatState? CachedLastChatState => _state.CachedLastChatState;
    internal long ModelCatalogRevision => Interlocked.Read(ref _modelCatalogRevision);
    internal long ToolDetailsGeneration => _state.HistoryGeneration;

    public event EventHandler<ChatDataChangedEventArgs>? Changed;
    public event EventHandler<ChatProviderNotificationEventArgs>? NotificationRequested;

#if OPENCLAW_TRAY_TESTS
    internal Action<ChatDataSnapshot>? BeforePublishForTests { get; set; }
    internal Action? BeforePublishDrainForTests { get; set; }
    internal void SetPersistenceTestHooks(
        Action? beforeLastStateSave,
        Action? beforeSelectedStateSave) =>
        _persistence.SetTestHooks(
            beforeLastStateSave,
            beforeSelectedStateSave);

    internal bool PublishDisposedForTests
    {
        get
        {
            lock (_publishGate)
                return _publishDisposed;
        }
    }
#endif

    /// <param name="bridge">Adapter wrapping the live gateway client.</param>
    /// <param name="post">
    /// Optional UI-thread marshaling callback. Pass
    /// <c>action =&gt; dispatcherQueue.TryEnqueue(() =&gt; action())</c> from
    /// production code so that <see cref="Changed"/>/<see cref="NotificationRequested"/>
    /// callbacks observed by FunctionalUI components fire on the UI thread.
    /// When <c>null</c>, callbacks fire on whatever thread the gateway raised
    /// the source event on (acceptable in unit tests).
    /// </param>
    public OpenClawChatDataProvider(IChatGatewayBridge bridge, Action<Action>? post = null)
        : this(bridge, post, ChatMetadataStore.DefaultToolMetaCacheFilePath)
    {
    }

    internal OpenClawChatDataProvider(
        IChatGatewayBridge bridge,
        Action<Action>? post,
        string toolMetaCacheFilePath,
        string? attachmentMetaCacheFilePath = null,
        string? lastChatStateFilePath = null,
        TimeSpan? lastChatStateSaveDelay = null,
        Func<TimeSpan, CancellationToken, Func<Task>, Task>? historyRetryScheduler = null,
        Action? historyFailureReservedForTesting = null,
        Func<Func<Task>, Task>? deferredAbortScheduler = null,
        TimeProvider? throughputTimeProvider = null,
        Func<Func<Task>, Task>? queueDrainScheduler = null,
        ChatTaskSuggestionCustody? taskCustody = null, string? taskGatewayId = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        TaskSuggestions = bridge is IChatTaskSuggestionGateway taskGateway ? new ChatTaskSuggestionCoordinator(taskGateway, custody: taskCustody, gatewayId: taskGatewayId) : null;
        Questions = bridge is IChatQuestionGateway questionGateway
            ? new ChatQuestionCoordinator(questionGateway) : null;
        SkillUndo = new ChatSkillUndoTracker(() => bridge.CanUndoSkillChanges, bridge.UndoSkillChangesAsync);
        _post = post;
        _timeProvider = throughputTimeProvider ?? TimeProvider.System;
        _throughput = new ChatThroughputTracker(_timeProvider);
        _deferredAbortScheduler =
            deferredAbortScheduler ?? (work => Task.Run(work));
        // Only the scheduling boundary is injectable; delay, admission and commits retain their owners.
        _queueDrainScheduler = queueDrainScheduler ?? (work => Task.Run(work));
        _metadataStore = new ChatMetadataStore(
            toolMetaCacheFilePath,
            attachmentMetaCacheFilePath);
        _persistence = new ChatStatePersistence(
            lastChatStateFilePath,
            lastChatStateSaveDelay);
        _state = new ChatConversationState(
            bridge.CurrentStatus,
            _persistence.InitialLastChatState,
            bridge.GetCurrentModelsList());
        _historyLoader = new ChatHistoryLoader(
            bridge,
            _state,
            _metadataStore,
            _persistence,
            _telemetry,
            historyRetryScheduler,
            historyFailureReservedForTesting);
        _historyLoader.Completed += OnHistoryLoadCompleted;

        _bridge.StatusChanged += OnStatusChanged;
        _bridge.SessionsUpdated += OnSessionsUpdated;
        _bridge.SessionUsageSnapshotUpdated += OnSessionUsageSnapshotUpdated;
        _bridge.SessionListChanged += OnSessionListChanged;
        _bridge.SessionCommandCompleted += OnSessionCommandCompleted;
        _bridge.ChatMessageReceived += OnChatMessageReceived;
        _bridge.AgentEventReceived += OnAgentEventReceived;
        _bridge.ModelsListUpdated += OnModelsListUpdated;
        _bridge.ModelCatalogInvalidated += OnModelCatalogInvalidated;
        _bridge.PluginCapabilitiesUpdated += OnPluginCapabilitiesUpdated;
        _bridge.ToolDetailsInvalidated += OnToolDetailsInvalidated;

        // Bridge ctor may have been invoked AFTER the gateway client was
        // already Connected, in which case the StatusChanged → Connected
        // edge that would normally trigger the models.list / sessions.list
        // refresh was missed. Now that our handlers are wired, ask the
        // bridge to send those requests proactively so the composer's
        // channel + model dropdowns populate on first paint — without this,
        // the dropdowns sit on a single placeholder until the user sends
        // their first message.
        _bridge.StartProactiveBootstrap();
    }

    public Task<ChatDataSnapshot> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Questions?.Start();
        TaskSuggestions?.Start();
        var sessions = _bridge.GetSessionList() ?? Array.Empty<SessionInfo>();
        return Task.FromResult(_state.Load(sessions, ProjectionContext()));
    }

    internal void RememberSelectedThread(string? threadId)
    {
        if (string.IsNullOrWhiteSpace(threadId))
            return;

        if (_state.RememberSelectedThread(threadId) is { } state)
            _persistence.SaveSelectedState(state);
    }

    internal bool SupportsSessionScopedModelCatalog =>
        _bridge.SupportsSessionScopedModelCatalog;

    internal string? GetSessionId(string threadId) =>
        _state.GetSessionId(threadId);

    internal (string? SessionId, long ReplacementGeneration) GetHistoryNavigationScope(string threadId)
    {
        var token = _state.CaptureHistoryToken(threadId);
        return (token.SessionId, token.ReplacementGeneration);
    }

    internal Task<ModelsListInfo?> RequestSessionModelsListAsync(string sessionKey) =>
        _bridge.RequestSessionModelsListAsync(sessionKey);

    // Explicit interface implementation (no attachments).
    Task IChatDataProvider.SendMessageAsync(string threadId, string message, CancellationToken cancellationToken)
        => SendMessageAsync(threadId, message, cancellationToken, attachments: null);

    public Task SendMessageAsync(string threadId, string message, CancellationToken cancellationToken = default, IReadOnlyList<ChatAttachment>? attachments = null)
        => SendMessageReportingAcceptanceAsync(threadId, message, cancellationToken, attachments);

    internal async Task<bool> SendMessageReportingAcceptanceAsync(
        string threadId,
        string message,
        CancellationToken cancellationToken = default,
        IReadOnlyList<ChatAttachment>? attachments = null,
        string? gatewayIdempotencyKey = null)
    {
        var outcome = await SendMessageCoreAsync(
            threadId,
            message,
            cancellationToken,
            attachments,
            gatewayIdempotencyKey,
            requireGatewayAcceptance: false).ConfigureAwait(true);
        return outcome == ChatSendOutcome.Accepted;
    }

    internal Task<ChatSendOutcome> SendDraftMessageReportingOutcomeAsync(
        string threadId,
        string message,
        string gatewayIdempotencyKey,
        CancellationToken cancellationToken = default,
        IReadOnlyList<ChatAttachment>? attachments = null)
        => SendDraftMessageReportingOutcomeAsync(
            threadId,
            message,
            gatewayIdempotencyKey,
            cancellationToken,
            attachments,
            _state.GetSessionId(threadId));

    internal Task<ChatSendOutcome> SendDraftMessageReportingOutcomeAsync(
        string threadId,
        string message,
        string gatewayIdempotencyKey,
        CancellationToken cancellationToken,
        IReadOnlyList<ChatAttachment>? attachments,
        string? expectedSessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gatewayIdempotencyKey);
        return SendMessageCoreAsync(
            threadId,
            message,
            cancellationToken,
            attachments,
            gatewayIdempotencyKey,
            requireGatewayAcceptance: true,
            expectedSessionId: expectedSessionId,
            validateSessionIdentity: true);
    }

    private async Task<ChatSendOutcome> SendMessageCoreAsync(
        string threadId,
        string message,
        CancellationToken cancellationToken,
        IReadOnlyList<ChatAttachment>? attachments,
        string? gatewayIdempotencyKey,
        bool requireGatewayAcceptance,
        string? expectedSessionId = null,
        bool validateSessionIdentity = false)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var hasAttachments = attachments is { Count: > 0 };
        if (string.IsNullOrWhiteSpace(message) && !hasAttachments)
            throw new ArgumentException("Message or attachment is required.", nameof(message));

        var trimmed = message.Trim();
        var nonce = Guid.NewGuid().ToString("N");
        var attachmentPresentations = GatewayMediaMessageProjection.CreateLocalPresentations(
            attachments,
            static () => Guid.NewGuid().ToString("N"));
        var attachmentCorrelationSignature =
            GatewayMediaMessageProjection.BuildAttachmentCorrelationSignature(attachmentPresentations);

        // Cache image bytes only under collision-resistant keys carried by
        // local structured descriptors.
        if (hasAttachments)
        {
            for (var i = 0; i < Math.Min(attachments!.Count, attachmentPresentations.Count); i++)
            {
                var source = attachments[i];
                var presentation = attachmentPresentations[i];
                if (presentation.CanAccessPreviewCache && !string.IsNullOrEmpty(source.Content))
                {
                    if (!ChatImagePreviewCache.TryStoreBase64(
                            presentation.PreviewCacheKey!,
                            source.Content))
                    {
                        Logger.Debug(
                            $"ChatDataProvider: image attachment preview rejected for '{presentation.DisplayFileName}'");
                    }
                }
            }
        }

        // Build the display text for the user bubble. When attachments are
        // present, append a structured indicator line so the bubble is never
        // blank even if the typed message was empty. Uses a unique prefix
        // ("\u200B📎 " / "\u200B🖼️ ") with a zero-width space to prevent
        // false positives from normal user text.
        var safeUserText = GatewayMediaMessageProjection.NormalizeEchoCorrelationText(trimmed);
        var displayText = safeUserText;
        if (hasAttachments)
        {
            var chips = ChatMetadataStore.BuildAttachmentMarkerLines(attachments!);
            displayText = string.IsNullOrEmpty(safeUserText)
                ? chips
                : $"{safeUserText}\n{chips}";
        }

        var admission = _state.AdmitMessage(
            threadId,
            trimmed,
            displayText,
            nonce,
            attachments,
            DateTimeOffset.UtcNow,
            ProjectionContext(),
            timelineText: safeUserText,
            attachmentPresentations: attachmentPresentations,
            attachmentCorrelationSignature: attachmentCorrelationSignature,
            gatewayIdempotencyKey: gatewayIdempotencyKey,
            requireImmediateDispatch: requireGatewayAcceptance,
            expectedSessionId: expectedSessionId,
            validateSessionIdentity: validateSessionIdentity);
        if (admission is null)
            return _state.HasUncertainDirectAdmission(
                    threadId,
                    gatewayIdempotencyKey)
                ? ChatSendOutcome.Indeterminate
                : ChatSendOutcome.Deferred;

        _telemetry.StartLocalTurn(
            admission.MessageId,
            threadId,
            queued: admission.Queued,
            admission.RuntimeGeneration);
        if (!_state.IsRuntimeGenerationCurrent(
                threadId,
                admission.RuntimeGeneration))
        {
            _telemetry.FinishByMessageId(
                admission.MessageId,
                ChatTelemetryOutcome.Canceled,
                ChatTurnTelemetryReason.Superseded);
        }
        var dispatch = admission.Dispatch;
        var queueCompletion = dispatch is not null &&
                              dispatch.Request.LifecycleCommand is null
            ? _telemetry.PrepareDispatchLocalTurn(
                dispatch.Request.Id,
                dispatch.Request.SendRunId)
            : null;
        Publish(admission.Snapshot);

        if (dispatch is not null)
        {
            var dispatchOutcome = await DispatchQueuedSendAsync(
                dispatch,
                queueCompletion,
                rethrow: true,
                cancellationToken,
                requireGatewayAcceptance).ConfigureAwait(true);
            if (requireGatewayAcceptance)
                return dispatchOutcome;
            return dispatchOutcome is ChatSendOutcome.Accepted or ChatSendOutcome.Deferred
                ? ChatSendOutcome.Accepted
                : ChatSendOutcome.Indeterminate;
        }
        return requireGatewayAcceptance
            ? ChatSendOutcome.Deferred
            : ChatSendOutcome.Accepted;
    }

    internal Task<bool> EnqueueCompactCommandAsync(
        string threadId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(threadId))
            throw new ArgumentException("Thread id is required.", nameof(threadId));

        var snapshot = _state.EnqueueCompact(
            threadId,
            DateTimeOffset.UtcNow,
            ProjectionContext());
        Publish(snapshot);
        _ = TryDispatchNextQueuedSend(threadId);
        return Task.FromResult(true);
    }

    internal async Task<ChatLifecycleCommandResult> ExecuteLifecycleCommandAsync(
        string threadId,
        ChatLifecycleCommandKind command,
        CancellationToken cancellationToken = default,
        Func<ChatLifecycleCommandResult, bool>? claimFailure = null)
    {
        ChatLifecycleCommandResult result;
        try
        {
            result = await new ChatLifecycleCommandDispatcher(_bridge)
                .ExecuteAsync(threadId, command, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            result = new ChatLifecycleCommandResult(
                command,
                Succeeded: false,
                Error: $"The lifecycle command failed: {ex.Message}");
        }

        if (!result.Succeeded)
        {
            // A caller that recovers from this failure owns it; do not report it in the thread.
            if (claimFailure?.Invoke(result) == true)
                return result;
            // For /new timeouts, refresh the session list so the user can see
            // whether a session was created server-side before the response
            // arrived. This /new path does not replay with an idempotency key
            // (only quick chat does), so we cannot reliably auto-select the
            // created session; the error message guides the user to check the list.
            if (command == ChatLifecycleCommandKind.New)
            {
                try { await _bridge.RequestSessionsAsync().ConfigureAwait(false); }
                catch { /* best-effort reconciliation */ }
            }
            ApplyEventAndPublish(
                threadId,
                new ChatErrorEvent(result.Error ?? "The lifecycle command failed."));
            return result;
        }

        if (command == ChatLifecycleCommandKind.New)
        {
            try
            {
                await _bridge.RequestSessionsAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ApplyEventAndPublish(
                    threadId,
                    new ChatStatusEvent($"The new session was created, but the session list could not refresh: {ex.Message}", ChatTone.Warning));
            }
        }
        else if (command == ChatLifecycleCommandKind.Compact)
        {
            _ = LoadHistoryAsync(threadId, force: true, authoritative: true);
        }
        else if (command == ChatLifecycleCommandKind.Reset)
        {
            ApplySuccessfulReset(threadId);
        }

        return result;
    }

    public Task<bool> CancelQueuedMessageAsync(string threadId, string queuedMessageId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(threadId))
            throw new ArgumentException("Thread id is required.", nameof(threadId));
        if (string.IsNullOrEmpty(queuedMessageId))
            throw new ArgumentException("Queued message id is required.", nameof(queuedMessageId));

        var (canceled, snapshot) = _state.CancelQueuedMessage(
            threadId,
            queuedMessageId,
            ProjectionContext());
        var telemetryCompletion = canceled
            ? _telemetry.PrepareFinishByMessageId(
                queuedMessageId,
                ChatTelemetryOutcome.Canceled,
                ChatTurnTelemetryReason.QueuedCanceled)
            : null;
        _telemetry.CompletePreparedTurn(telemetryCompletion);
        if (snapshot is not null)
            Publish(snapshot);

        return Task.FromResult(canceled);
    }

    private async Task<ChatSendOutcome> DispatchQueuedSendAsync(
        ChatQueuedSendDispatch dispatch,
        ChatTelemetryTracker.QueuePhaseCompletion? queueCompletion,
        bool rethrow,
        CancellationToken cancellationToken = default,
        bool requireGatewayAcceptance = false)
    {
        var request = dispatch.Request;
        var requiresExplicitAdmission =
            requireGatewayAcceptance || request.GatewayIdempotencyKey is not null;
        if (request.LifecycleCommand is { } lifecycleCommand)
        {
            await DispatchQueuedLifecycleCommandAsync(
                dispatch,
                lifecycleCommand,
                cancellationToken).ConfigureAwait(false);
            return ChatSendOutcome.Accepted;
        }

        _telemetry.CompleteQueueDispatch(queueCompletion);
        var threadId = request.ThreadId;
        var hasAttachments = request.Attachments is { Count: > 0 };
        ChatTelemetryOperation? sendOperation = null;

        try
        {
            await AwaitPendingSessionOptionPatchAsync(threadId, cancellationToken);
            var preparation = _state.PrepareSendAttempt(
                dispatch,
                ProjectionContext());
            if (!preparation.IsCurrent)
            {
                if (preparation.Snapshot is not null)
                {
                    Publish(preparation.Snapshot);
                    _ = TryDispatchNextQueuedSend(threadId);
                }
                return ChatSendOutcome.Indeterminate;
            }
            sendOperation = _telemetry.StartSendAttempt(request.Id);
            var sendResult = await _bridge.SendChatMessageForRunAsync(
                request.Text,
                threadId,
                dispatch.SessionId,
                request.Attachments,
                idempotencyKey: request.GatewayIdempotencyKey ?? request.SendRunId);
            var admission = requiresExplicitAdmission
                ? ChatSendQueuePolicy.ClassifyDraftAdmission(sendResult)
                : ChatSendQueuePolicy.ClassifyAdmission(sendResult);
            var admissionStatus = ToTelemetryAdmissionStatus(
                admission);
            var admissionOutcome = admissionStatus switch
            {
                ChatAdmissionTelemetryStatus.Canceled => ChatTelemetryOutcome.Canceled,
                ChatAdmissionTelemetryStatus.Other or ChatAdmissionTelemetryStatus.Rejected or
                    ChatAdmissionTelemetryStatus.Exception => ChatTelemetryOutcome.Failure,
                _ when sendResult.IsTerminalFailure => ChatTelemetryOutcome.Failure,
                _ => ChatTelemetryOutcome.Success,
            };
            _telemetry.FinishSendAttempt(
                sendOperation,
                admissionStatus,
                admissionOutcome);
            if (admissionStatus == ChatAdmissionTelemetryStatus.Accepted)
                _telemetry.ObserveAdmissionAccepted(request.Id);
            if (requiresExplicitAdmission &&
                admissionStatus == ChatAdmissionTelemetryStatus.Other)
            {
                var uncertain = _state.FailSend(
                    dispatch,
                    ChatQueueState.SendOutcomeUnknownError,
                    ChatQueueState.SendOutcomeUnknownError,
                    ProjectionContext(),
                    outcomeMayHaveBeenAccepted: true,
                    preserveTurnActiveForGatewayRun:
                        ChatSendQueuePolicy.IsDeferredAdmission(sendResult) &&
                        !string.IsNullOrWhiteSpace(sendResult.RunId));
                if (uncertain.Snapshot is not null)
                    Publish(uncertain.Snapshot);
                return ChatSendOutcome.Indeterminate;
            }
            if (sendResult.IsTerminalFailure &&
                admissionStatus != ChatAdmissionTelemetryStatus.Accepted &&
                admissionStatus != ChatAdmissionTelemetryStatus.Deferred &&
                admissionStatus != ChatAdmissionTelemetryStatus.Canceled)
            {
                var rejectedCompletion = _telemetry.PrepareFinishByMessageId(
                    request.Id,
                    admissionOutcome,
                    ChatTurnTelemetryReason.SendRejected);
                _telemetry.CompletePreparedTurn(rejectedCompletion);
                var failure = !string.IsNullOrWhiteSpace(sendResult.Error)
                    ? sendResult.Error!
                    : string.Format(
                        CultureInfo.CurrentCulture,
                        LocalizationHelper.GetString("Chat_Error_SendReturnedStatusFormat"),
                        sendResult.Status);
                throw new ChatSendRejectedException(failure);
            }

            var acceptedRunId = string.IsNullOrWhiteSpace(sendResult.RunId)
                ? null
                : sendResult.RunId!;
            var acceptedTerminalFailureText = sendResult.IsTerminalFailure &&
                !ChatSendQueuePolicy.IsCanceledAdmissionStatus(sendResult.Status)
                ? string.Format(
                    CultureInfo.CurrentCulture,
                    LocalizationHelper.GetString("Chat_Error_SendReturnedStatusFormat"),
                    !string.IsNullOrWhiteSpace(sendResult.Error)
                        ? sendResult.Error
                        : sendResult.Status ?? "unknown")
                : null;
            var commit = _state.CommitSendResult(
                dispatch,
                sendResult,
                ProjectionContext(),
                acceptedTerminalFailureText);
            if (sendResult.IsTerminalFailure && commit.IsCurrent)
            {
                var terminalCompletion = _telemetry.PrepareFinishByMessageId(
                    request.Id,
                    ChatTelemetryOutcome.Failure,
                    ChatTurnTelemetryReason.LifecycleError);
                _telemetry.CompletePreparedTurn(terminalCompletion);
            }
            else if (commit.BindAcceptedRun && acceptedRunId is not null)
                _telemetry.BindAcceptedRun(request.Id, acceptedRunId);
            if (commit.RequeueRequired)
                _telemetry.RequeueLocalTurn(request.Id);
            HandleOpenedLifecycle(
                threadId,
                commit.OpenedLifecycle,
                commit.RuntimeGeneration);
            ChatTelemetryTracker.PreparedTurnCompletion? staleCompletion = null;
            if (!commit.IsCurrent)
            {
                staleCompletion = _telemetry.PrepareFinishByMessageId(
                    request.Id,
                    ChatTelemetryOutcome.Canceled,
                    ChatTurnTelemetryReason.Superseded);
            }

            if (commit.AcceptedSnapshot is not null)
                Publish(commit.AcceptedSnapshot);
            if (commit.RequeuedSnapshot is not null)
                Publish(commit.RequeuedSnapshot);
            if (commit.ScheduleQueueDrain)
                ScheduleQueuedSendDrain(threadId, commit.DeferredRetryDelay);

            if (commit.StaleRunIdToAbort is not null)
            {
                _telemetry.CompletePreparedTurn(staleCompletion);
                try
                {
                    Logger.Info($"[Reset] Aborting late pre-reset send runId='{commit.StaleRunIdToAbort}' threadId='{threadId}'");
                    await _bridge.SendChatAbortAsync(commit.StaleRunIdToAbort, threadId);
                }
                catch (Exception abortEx)
                {
                    Logger.Warn($"[Reset] Failed to abort late pre-reset send runId='{commit.StaleRunIdToAbort}': {abortEx.Message}");
                }
            }
            if (!commit.IsCurrent && commit.AcceptedSnapshot is not null)
                _ = TryDispatchNextQueuedSend(threadId);

            if (hasAttachments && commit.IsCurrent)
            {
                _metadataStore.CacheAttachments(
                    threadId,
                    dispatch.SessionId,
                    dispatch.ResetVersion,
                    request.Text,
                    request.Attachments!,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }

            var acknowledged = commit.IsCurrent ||
                (commit.IsResetCurrent &&
                 admission is ChatAdmissionOutcome.Accepted or ChatAdmissionOutcome.Deferred);
            if (!acknowledged)
                return ChatSendOutcome.Indeterminate;
            return requiresExplicitAdmission && admission == ChatAdmissionOutcome.Deferred
                ? ChatSendOutcome.Deferred
                : ChatSendOutcome.Accepted;
        }
        catch (Exception ex)
        {
            _telemetry.FinishSendAttempt(
                sendOperation,
                ChatAdmissionTelemetryStatus.Exception,
                ex is OperationCanceledException
                    ? ChatTelemetryOutcome.Canceled
                    : ChatTelemetryOutcome.Failure,
                ex);
            if (ex is OperationCanceledException && sendOperation is not null)
            {
                // The client cancels a dispatched chat.send when its connection ends and only
                // then reports the non-connected status. Whether the gateway accepted the message
                // is unknown, so this is not a send failure: the status transition ends the turn,
                // and on reconnect still-queued messages are marked failed instead of being sent
                // into the dropped connection. Handling it here first would depend on which of the
                // two notifications arrived first.
                Logger.Info($"[Queue] chat.send canceled by connection loss threadId='{threadId}' queuedMessageId='{request.Id}'; outcome unknown");
                if (dispatch.StartedDirectly &&
                    request.GatewayIdempotencyKey is not null)
                {
                    _state.FailSend(
                        dispatch,
                        ChatQueueState.SendOutcomeUnknownError,
                        ChatQueueState.SendOutcomeUnknownError,
                        ProjectionContext(),
                        outcomeMayHaveBeenAccepted: true);
                }
                return ChatSendOutcome.Indeterminate;
            }
            var gatewayRejectedBeforeAdmission =
                GatewayRequestErrors.Code(ex) == "INVALID_REQUEST";
            var definitiveGatewayRejection =
                ex is ChatSendRejectedException || gatewayRejectedBeforeAdmission;
            var outcomeMayHaveBeenAccepted =
                !definitiveGatewayRejection &&
                (request.AdmissionOutcomeUncertain ||
                (dispatch.StartedDirectly &&
                 request.GatewayIdempotencyKey is not null &&
                 ex is TimeoutException) ||
                ex is GatewayRequestNotSentException &&
                request.DeferredAdmissionRetryCount > 0);
            var queueError = outcomeMayHaveBeenAccepted
                ? ChatQueueState.SendOutcomeUnknownError
                : ex.Message;
            var failure = _state.FailSend(
                dispatch,
                queueError,
                string.Format(
                    CultureInfo.CurrentCulture,
                    LocalizationHelper.GetString("Chat_Error_SendFailedFormat"),
                    ex.Message),
                ProjectionContext(),
                outcomeDefinitelyNotSent:
                    (ex is GatewayRequestNotSentException && !outcomeMayHaveBeenAccepted) ||
                    definitiveGatewayRejection,
                outcomeMayHaveBeenAccepted: outcomeMayHaveBeenAccepted);
            if (!failure.IsCurrent)
            {
                if (failure.Snapshot is not null)
                {
                    Publish(failure.Snapshot);
                    _ = TryDispatchNextQueuedSend(threadId);
                }

                // The task completes so a reset does not surface as an error.
                // false tells the composer this send was not accepted.
                return ChatSendOutcome.Indeterminate;
            }

            var rejectedCompletion = _telemetry.PrepareFinishByMessageId(
                request.Id,
                ex is OperationCanceledException
                    ? ChatTelemetryOutcome.Canceled
                    : ChatTelemetryOutcome.Failure,
                ChatTurnTelemetryReason.SendRejected);
            _telemetry.CompletePreparedTurn(rejectedCompletion);
            Logger.Warn($"[Queue] chat.send failed threadId='{threadId}' queuedMessageId='{request.Id}' sendRunId='{request.SendRunId}': {ex.Message}");
            // Surface as an error in the timeline + notification, while the
            // failed queue card keeps the attempted text visible for retry/edit.
            Publish(
                failure.Snapshot!,
                new ChatProviderNotification(
                    ChatProviderNotificationKind.Error,
                    threadId,
                    LocalizationHelper.GetString(
                        "Chat_Notification_SendFailed"),
                    ex.Message));
            _ = TryDispatchNextQueuedSend(threadId);
            if (rethrow)
                throw;
            return ChatSendOutcome.Indeterminate;
        }
    }

    internal void ReportLocalError(string threadId, string message)
    {
        if (string.IsNullOrWhiteSpace(threadId))
            throw new ArgumentException("Thread id is required.", nameof(threadId));
        if (string.IsNullOrWhiteSpace(message))
            throw new ArgumentException("Error message is required.", nameof(message));
        ApplyEventAndPublish(threadId, new ChatErrorEvent(message));
    }

    private async Task DispatchQueuedLifecycleCommandAsync(
        ChatQueuedSendDispatch dispatch,
        ChatLifecycleCommandKind command,
        CancellationToken cancellationToken)
    {
        var request = dispatch.Request;
        var threadId = request.ThreadId;
        if (!_state.IsQueuedDispatchCurrent(dispatch))
            return;

        ChatLifecycleCommandResult result;
        try
        {
            result = await new ChatLifecycleCommandDispatcher(_bridge)
                .ExecuteAsync(threadId, command, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            result = new ChatLifecycleCommandResult(
                command,
                Succeeded: false,
                Error: "The queued lifecycle command was canceled.");
        }
        catch (Exception ex)
        {
            result = new ChatLifecycleCommandResult(
                command,
                Succeeded: false,
                Error: ex.Message);
        }

        var completion = _state.CompleteQueuedLifecycle(
            dispatch,
            result.Succeeded,
            result.Error,
            ProjectionContext());
        if (!completion.Succeeded)
            return;

        if (completion.Snapshot is not null)
            Publish(completion.Snapshot);
        if (result.Succeeded && command == ChatLifecycleCommandKind.Compact)
            _ = LoadHistoryAsync(threadId, force: true, authoritative: true);
        _ = TryDispatchNextQueuedSend(threadId);
    }

    private static ChatAdmissionTelemetryStatus ToTelemetryAdmissionStatus(
        ChatAdmissionOutcome outcome) => outcome switch
    {
        ChatAdmissionOutcome.Accepted => ChatAdmissionTelemetryStatus.Accepted,
        ChatAdmissionOutcome.Deferred => ChatAdmissionTelemetryStatus.Deferred,
        ChatAdmissionOutcome.Rejected => ChatAdmissionTelemetryStatus.Rejected,
        ChatAdmissionOutcome.Canceled => ChatAdmissionTelemetryStatus.Canceled,
        _ => ChatAdmissionTelemetryStatus.Other,
    };

    public async Task StopResponseAsync(string threadId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var abort = _state.BeginAbort(threadId);
        var runId = abort.RunId;
        var hadActiveTurn = abort.HadActiveTurn;
        _telemetry.FinishActiveTurn(
            threadId,
            ChatTelemetryOutcome.Canceled,
            ChatTurnTelemetryReason.AbortRequested);

        Logger.Info($"[ABORT] StopResponseAsync threadId='{threadId}' runId='{runId ?? "(null)"}' hadActiveTurn={hadActiveTurn} deferred={string.IsNullOrEmpty(runId)}");

        if (!string.IsNullOrEmpty(runId))
        {
            try
            {
                Logger.Info($"[ABORT] Sending chat.abort for runId='{runId}'");
                await _bridge.SendChatAbortAsync(runId, threadId);
                Logger.Info($"[ABORT] chat.abort sent successfully");
            }
            catch (Exception ex)
            {
                _state.RollbackAbort(threadId, runId);
                Logger.Warn($"[ABORT] chat.abort failed, cleared suppression: {ex.Message}");
                ApplyEventAndPublish(
                    threadId,
                    new ChatTurnEndEvent(),
                    notification: new ChatProviderNotification(
                        ChatProviderNotificationKind.Error,
                        threadId,
                        LocalizationHelper.GetString(
                            "Chat_Notification_AbortFailed"),
                        ex.Message));
                return;
            }

        }
        else
        {
            Logger.Info($"[ABORT] No runId yet — queued pending abort for threadId='{threadId}'");
        }

        // Persist is handled by the deferred abort path (lifecycle.start or
        // lifecycle.end) which runs after the gateway has recorded the message.

        // If there was a real in-flight turn, mark the partial assistant text
        // as aborted so users can tell it isn't a complete response (per spec
        // Edge Cases — "Aborted runs: Show with abort indicator").
        if (hadActiveTurn)
        {
            ApplyEventAndPublish(threadId, new ChatStatusEvent("Aborted", ChatTone.Warning));
        }

        _state.CompleteAbort(threadId, runId);

        // Always clear local "turn active" state — the gateway will emit a
        // lifecycle.end if the abort succeeds, but we want the UI to reflect
        // the user's intent immediately.
        ApplyEventAndPublish(
            threadId,
            new ChatTurnEndEvent(RetainToolCorrelations: false));
    }

    /// <summary>
    /// Fetch the conversation transcript for <paramref name="threadId"/> from
    /// the gateway (via <c>chat.history</c>) and fold it into the local
    /// timeline. Idempotent — the first successful call per thread populates
    /// the timeline; subsequent calls are no-ops unless <paramref name="force"/>
    /// is true. Safe to call from any thread.
    /// </summary>
    public Task LoadHistoryAsync(
        string threadId,
        bool force = false,
        CancellationToken cancellationToken = default,
        bool authoritative = false) =>
        _historyLoader.LoadAsync(
            threadId,
            force,
            cancellationToken,
            authoritative);

    /// <summary>
    /// User-initiated retry after history retries were exhausted: clears the
    /// visible failure (so the loading state returns) and forces a fresh load.
    /// </summary>
    public Task RetryHistoryAsync(string threadId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        if (_state.ClearHistoryFailure(threadId, ProjectionContext()) is { } snapshot)
            Publish(snapshot);
        return LoadHistoryAsync(threadId, force: true, cancellationToken);
    }

    /// <summary>Prepends a Gateway-issued older page without replacing the active run.</summary>
    public Task LoadOlderHistoryAsync(string threadId) => _historyLoader.LoadOlderAsync(threadId);

    internal Task ReplaceHistoryAfterCheckpointRestoreAsync(
        string threadId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        var transition = _state.BeginHistoryReplacement(
            threadId,
            ProjectionContext());
        if (transition is null)
            return Task.CompletedTask;

        Publish(transition.Snapshot);
        return _historyLoader.LoadReplacementAsync(
            threadId,
            transition.Token,
            cancellationToken);
    }

    private void OnHistoryLoadCompleted(
        object? sender,
        ChatHistoryLoadResult result)
    {
        if (result.RunLease is { } lease && result.TerminalRun is { } terminal)
        {
            var message = new ChatMessageInfo
            {
                SessionKey = result.Token.ThreadId, RunId = terminal.RunId, Role = "assistant",
                State = terminal.State, ErrorMessage = terminal.ErrorMessage ??
                    (terminal.State == "error" ? LocalizationHelper.GetString("Chat_Status_Error") : null),
            };
            if (_state.ReconcileHistoryRun(result.Token, lease, result.SessionId, message,
                    ProjectionContext(), terminal.HasNoQueuedInputs, result.TerminalHistoryRevision) is { } transition)
                PublishAssistantTransition(message, transition);
        }
        void Deliver()
        {
            var snapshot = _state.SnapshotIfHistoryTokenCurrent(
                result.Token,
                ProjectionContext(),
                result.SessionId);
            if (snapshot is null)
                return;
            if (result.PublishSnapshot)
                DeliverPublishBatch(
                    snapshot,
                    result.Notification is null
                        ? []
                        : [result.Notification]);
            else if (result.Notification is not null)
                DeliverPublishBatch(
                    snapshot,
                    [result.Notification],
                    publishSnapshot: false);
        }

        QueueFencedDelivery(Deliver);
        HydrateInFlightRun(result);
    }

    // Mirrors the web client's history-run adoption: a session opened mid-run
    // shows the working state, then replays retained progress through the
    // normal live-event path, then the buffered answer text.
    private void HydrateInFlightRun(ChatHistoryLoadResult result)
    {
        if (result.InFlightRun is not { } run ||
            _state.TryAdoptInFlightRun(result.Token, run.RunId, run.StartedAtMs, ProjectionContext()) is not { } adopted)
        {
            return;
        }
        Publish(adopted);
        foreach (var evt in run.Events)
            OnAgentEventReceived(this, evt);
        if (_state.TryApplyInFlightText(result.Token.ThreadId, run.RunId, run.Text, ProjectionContext()) is { } text)
            Publish(text);
    }

    public Task SetThreadSuspendedAsync(string threadId, bool suspended, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask; // Not supported by gateway — no-op.
    }

    public Task DeleteThreadAsync(string threadId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask; // Not supported by gateway — no-op.
    }

    public async Task SetModelAsync(string threadId, string model, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The gateway's sessions.patch schema treats `model` as a non-empty
        // string; a blank value here is a no-op rather than a clear. Use
        // ClearModelAsync to revert a session to the gateway default.
        if (string.IsNullOrWhiteSpace(model)) return;
        await TrackSessionOptionPatchAsync(threadId, () => _bridge.PatchSessionModelAsync(threadId, model));
    }

    public async Task ClearModelAsync(string threadId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Tri-state clear: removes the session's model override (explicit null)
        // so it tracks the gateway/agent default again.
        await TrackSessionOptionPatchAsync(threadId, () => _bridge.ClearSessionModelAsync(threadId));
    }

    internal async Task PatchDraftOptionsConfirmedAsync(
        string threadId, SessionPatch patch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var epoch = _bridge.ChatMessageReadConnectionEpoch
            ?? throw new InvalidOperationException("The Gateway connection is not ready to confirm draft options.");
        await TrackSessionOptionPatchAsync(threadId,
            () => _bridge.PatchSessionConfirmedAsync(threadId, patch, epoch));
        cancellationToken.ThrowIfCancellationRequested();
    }

    internal object GatewayAuthorityIdentity => _bridge.GatewayAuthorityIdentity;

    internal bool IsAgentsListUnsupported => _bridge.IsAgentsListUnsupported;

    internal Task<SessionCreateResult> CreateDefaultDraftSessionAsync(CancellationToken cancellationToken) =>
        CreateDraftSessionAsync(agentId: null, cancellationToken);

    /// <summary>
    /// Creates the floating claw's independent quick-chat conversation. When the compose
    /// target is a stored session it runs <c>/new</c> from it, keeping the parent link and
    /// command hooks. A fresh Gateway advertises its main key before storing that session
    /// and rejects it as an unknown parent, so an unstored target gets a root session (#2316).
    /// Storage is read only from rows an authoritative Gateway roster returned: snapshot threads
    /// can include a local placeholder, and job or tool events add tracked rows for unstored keys.
    /// A stored parent beyond the roster's row limit gets a root session without hooks, not a failure.
    /// If the Gateway still definitively rejects the parent as unknown (for example after it was
    /// removed), quick chat retries once as a root session; timeouts and other errors do not retry.
    /// A create that may have committed (timeout or lost connection) throws
    /// <see cref="QuickChatCreationUncertainException"/> so the caller keeps the attempt and
    /// resumes it with <see cref="ResumeQuickChatSessionAsync"/> instead of sending a duplicate create.
    /// </summary>
    internal async Task<string> CreateQuickChatSessionAsync(
        ChatDataSnapshot snapshot, CancellationToken cancellationToken)
    {
        var target = snapshot.ComposeTarget;
        var listed = (_bridge.GetSessionList() ?? []).Where(s => s.IsGatewayListed).ToArray();
        var knownKeys = listed.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        if (target.SessionKey is { Length: > 0 } targetKey)
            knownKeys.Add(targetKey);
        var startedAt = _timeProvider.GetUtcNow();
        if (StoredQuickChatParent(listed, target.SessionKey) is { } parentKey)
        {
            // The /new request: a child that keeps the parent's command hooks.
            var parented = new SessionCreateRequest
            {
                ParentSessionKey = parentKey,
                EmitCommandHooks = true,
                SucceedsParent = false,
                IdempotencyKey = NewQuickChatIdempotencyKey(),
            };
            var lifecycle = await _bridge.CreateSessionAsync(parented).ConfigureAwait(false);
            if (lifecycle.OutcomeUncertain)
                throw await QuickChatCreationUncertainAsync(knownKeys, parented, lifecycle, startedAt).ConfigureAwait(false);
            if (CreatedQuickChatKey(lifecycle, parentKey) is { } newSessionKey)
            {
                await RefreshQuickChatSessionsAsync().ConfigureAwait(false);
                return newSessionKey;
            }
            if (!IsUnknownParentRejection(lifecycle))
                throw new InvalidOperationException(lifecycle.Error ?? "The dedicated conversation could not be created.");
        }

        // A null agent lets the Gateway choose its default; the projector's "main" is only a fallback.
        var root = new SessionCreateRequest { EmitCommandHooks = false, IdempotencyKey = NewQuickChatIdempotencyKey() };
        cancellationToken.ThrowIfCancellationRequested();
        var result = await _bridge.CreateSessionAsync(root).ConfigureAwait(false);
        if (result.OutcomeUncertain)
            throw await QuickChatCreationUncertainAsync(knownKeys, root, result, startedAt).ConfigureAwait(false);
        if (!result.IsSupported || !result.Ok || string.IsNullOrWhiteSpace(result.Key))
            throw new InvalidOperationException(result.Error ?? "The dedicated conversation could not be created.");
        await RefreshQuickChatSessionsAsync().ConfigureAwait(false);
        return result.Key.Trim();
    }

    /// <summary>
    /// Resolves an uncertain quick-chat create. A request the Gateway accepted with an idempotency
    /// key is replayed byte-identically, so the Gateway returns the session it created or creates it
    /// once; a concurrent chat from another surface is never adopted. Only a definitive Gateway
    /// answer drops the attempt; an unavailable Gateway or connection keeps it pending. Requests sent
    /// without a key (Gateways that reject it) fall back to <see cref="TryReconcileQuickChatSession"/>.
    /// A keyed attempt past the Gateway's receipt retention is dropped without guessing from the
    /// roster. Rethrows <paramref name="pending"/> while unresolved.
    /// </summary>
    internal async Task<string> ResumeQuickChatSessionAsync(QuickChatCreationUncertainException pending)
    {
        var request = pending.Request;
        if (request.IdempotencyKey is null)
            return TryReconcileQuickChatSession(pending) ?? throw pending;
        if (_timeProvider.GetUtcNow() - pending.AttemptStartedAt >= QuickChatIdempotencyRetention)
            throw new InvalidOperationException(
                "The Gateway could not confirm the earlier quick chat. Open quick chat again to start a new conversation.");

        var replay = await _bridge.CreateSessionAsync(new SessionCreateRequest
        {
            ParentSessionKey = request.ParentSessionKey,
            EmitCommandHooks = request.EmitCommandHooks,
            SucceedsParent = request.SucceedsParent,
            IdempotencyKey = request.IdempotencyKey,
            IsReplay = true,
        }).ConfigureAwait(false);
        if (replay.OutcomeUncertain)
            throw pending;
        if (CreatedQuickChatKey(replay, request.ParentSessionKey) is not { } key)
            throw new InvalidOperationException(replay.Error ?? "The dedicated conversation could not be created.");
        await RefreshQuickChatSessionsAsync().ConfigureAwait(false);
        return key;
    }

    /// <summary>
    /// Gateway <c>SESSION_CREATE_IDEMPOTENCY_RETENTION_MS</c>: after it, a replay may find no receipt.
    /// Measured from the attempt start, before the Gateway could have completed the create.
    /// </summary>
    internal static readonly TimeSpan QuickChatIdempotencyRetention = TimeSpan.FromMinutes(5);

    private static string NewQuickChatIdempotencyKey() => $"quick-chat-{Guid.NewGuid():N}";

    private static string? CreatedQuickChatKey(SessionCreateResult result, string? parentKey) =>
        result is { IsSupported: true, Ok: true } && result.Key?.Trim() is { Length: > 0 } key &&
        !string.Equals(key, parentKey, StringComparison.Ordinal)
            ? key
            : null;

    /// <summary>
    /// Adopts an uncertain quick-chat create once the roster lists exactly one new session with the
    /// parent the request sent and a Gateway creation time inside the attempt window. Otherwise
    /// refreshes the roster and returns null. Under the default DM scope the Gateway stores a
    /// parentless create under the default agent's main session, so a root create matches a row
    /// with no parent or the main parent. A session another surface creates with the same parent
    /// inside the window is indistinguishable, so two candidates adopt neither.
    /// </summary>
    internal string? TryReconcileQuickChatSession(QuickChatCreationUncertainException pending)
    {
        var earliest = (pending.AttemptStartedAt - QuickChatReconcileClockSkew).ToUnixTimeMilliseconds();
        var latest = (pending.AttemptEndedAt + QuickChatReconcileClockSkew).ToUnixTimeMilliseconds();
        var created = (_bridge.GetSessionList() ?? [])
            .Where(s => s.IsGatewayListed && !pending.KnownSessionKeys.Contains(s.Key) &&
                        MatchesQuickChatParent(s.ParentSessionKey, pending.ParentSessionKey) &&
                        s.CreatedAt is { } createdAt && createdAt >= earliest && createdAt <= latest)
            .Select(s => s.Key).Distinct(StringComparer.Ordinal).ToArray();
        if (created.Length == 1)
            return created[0];
        _ = RefreshQuickChatSessionsAsync();
        return null;
    }

    private bool MatchesQuickChatParent(string? rowParent, string? requestedParent)
    {
        if (requestedParent is not null)
            return string.Equals(rowParent, requestedParent, StringComparison.Ordinal);
        if (rowParent is null)
            return true;
        var main = _bridge.MainSessionKey;
        return !string.IsNullOrWhiteSpace(main) &&
               (string.Equals(rowParent, main, StringComparison.Ordinal) ||
                string.Equals(rowParent, _bridge.CanonicalMainSessionKey, StringComparison.Ordinal));
    }

    /// <summary>Tolerated Gateway/client clock difference when matching an uncertain create's row.</summary>
    internal static readonly TimeSpan QuickChatReconcileClockSkew = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The listed session quick chat may run <c>/new</c> from. Legacy handshakes advertise the
    /// <c>main</c> alias while the roster lists the canonical main row, so the alias resolves to it.
    /// </summary>
    private static string? StoredQuickChatParent(IReadOnlyList<SessionInfo> listed, string? targetKey)
    {
        if (string.IsNullOrWhiteSpace(targetKey))
            return null;
        if (listed.Any(s => string.Equals(s.Key, targetKey, StringComparison.Ordinal)))
            return targetKey;
        return targetKey.Contains(':') ? null : listed.FirstOrDefault(s => s.IsMain)?.Key;
    }

    private async Task<QuickChatCreationUncertainException> QuickChatCreationUncertainAsync(
        HashSet<string> knownKeys, SessionCreateRequest request, SessionCreateResult result, DateTimeOffset startedAt)
    {
        if (request.ParentSessionKey is { Length: > 0 } parentKey)
            knownKeys.Add(parentKey);
        var endedAt = _timeProvider.GetUtcNow();
        await RefreshQuickChatSessionsAsync().ConfigureAwait(false);
        // Record only the key the Gateway actually received; without one, the attempt can only reconcile.
        var sent = new SessionCreateRequest
        {
            ParentSessionKey = request.ParentSessionKey,
            EmitCommandHooks = request.EmitCommandHooks,
            SucceedsParent = request.SucceedsParent,
            IdempotencyKey = result.IdempotencyKey,
        };
        return new QuickChatCreationUncertainException(knownKeys, sent, startedAt, endedAt);
    }

    private async Task RefreshQuickChatSessionsAsync()
    {
        try { await _bridge.RequestSessionsAsync().ConfigureAwait(false); }
        catch (Exception ex) { Logger.Warn($"ChatDataProvider: quick chat session list refresh failed: {ex.Message}"); }
    }

    private static bool IsUnknownParentRejection(SessionCreateResult result) =>
        !result.Ok && !result.OutcomeUncertain &&
        result.Error?.Contains("unknown parent session", StringComparison.OrdinalIgnoreCase) == true;

    internal Task<SessionCreateResult> CreateDraftSessionAsync(
        string? agentId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _bridge.CreateSessionAsync(new SessionCreateRequest
        {
            AgentId = agentId,
            EmitCommandHooks = false
        });
    }

    private async Task TrackSessionOptionPatchAsync(string threadId, Func<Task> patchOperation)
    {
        var lease = _state.BeginSessionOptionPatch(threadId);
        Exception? failure = null;
        try
        {
            if (lease.Previous is not null)
            {
                try { await lease.Previous; }
                catch (Exception ex)
                {
                    Logger.Debug($"ChatDataProvider: continuing session option patch after previous patch failed: {ex.Message}");
                }
            }
            await patchOperation();
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            _state.CompleteSessionOptionPatch(lease, failure);
        }
    }

    private async Task AwaitPendingSessionOptionPatchAsync(string threadId, CancellationToken cancellationToken)
    {
        var pending = _state.GetPendingSessionOptionPatch(threadId);
        if (pending is not null)
        {
            try { await pending.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Logger.Debug($"ChatDataProvider: continuing send after session option patch failed: {ex.Message}");
            }
        }
    }

    public async Task SetThinkingLevelAsync(string threadId, string thinkingLevel, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await TrackSessionOptionPatchAsync(
            threadId,
            () => _bridge.PatchSessionThinkingLevelAsync(threadId, thinkingLevel));
    }

    public async Task ClearThinkingLevelAsync(string threadId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await TrackSessionOptionPatchAsync(
            threadId,
            () => _bridge.ClearSessionThinkingLevelAsync(threadId));
    }

    public async Task EnsureCommandCatalogAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!_state.TryBeginCommandCatalogFetch(out var epoch))
            return;

        CommandCatalog catalog;
        try
        {
            // Chat composer slash completion can only insert text-invokable
            // commands. Request the protocol's text scope so native-only
            // commands never surface in the composer catalog.
            catalog = await _bridge.ListCommandsAsync(new CommandCatalogQuery { Scope = "text" }).ConfigureAwait(false)
                      ?? new CommandCatalog { IsSupported = true };
        }
        catch (Exception ex)
        {
            Logger.Warn($"[ChatProvider] EnsureCommandCatalogAsync failed: {ex.Message}");
            if (_state.FailCommandCatalogFetch(epoch))
                PublishCommandCatalogIfFresh(epoch);
            return;
        }

        if (!_state.CompleteCommandCatalogFetch(epoch, catalog))
            return;
        Logger.Info($"[ChatProvider] commands.list: supported={catalog.IsSupported} count={catalog.Commands.Count}");
        // Re-validate freshness at UI-thread delivery time rather than
        // publishing a snapshot captured under the lock above. This closes the
        // window where a disconnect occurring between snapshot build and
        // Publish could let a stale "connected + commands" snapshot arrive after
        // the disconnect snapshot.
        PublishCommandCatalogIfFresh(epoch);
    }

    /// <summary>
    /// Publishes a freshly-built snapshot on the UI thread, but only if the
    /// connection <paramref name="epoch"/> captured for this commands.list fetch
    /// is still current when delivery runs. If a disconnect/reconnect superseded
    /// the fetch in the meantime, the stale publish is dropped (the status
    /// handler's own publish carries the authoritative state).
    /// </summary>
    private void PublishCommandCatalogIfFresh(int epoch)
    {
        void Deliver()
        {
            var snapshot = _state.SnapshotCommandCatalogIfFresh(
                epoch,
                ProjectionContext());
            if (snapshot is not null)
                DeliverPublishBatch(snapshot, []);
        }

        QueueFencedDelivery(Deliver);
    }

    public Task SetPermissionModeAsync(string threadId, bool allowAll, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task RespondToPermissionAsync(string threadId, string requestId, bool allow, CancellationToken cancellationToken = default) =>
        RespondToPermissionAsync(
            threadId,
            requestId,
            allow ? ChatPermissionActionKeys.AllowOnce : ChatPermissionActionKeys.Deny,
            cancellationToken);

    public async Task RespondToPermissionAsync(string threadId, string requestId, string action, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(threadId) || string.IsNullOrEmpty(requestId))
            return;

        var decision = NormalizeApprovalAction(action);
        if (!_state.CanRespondToPermission(threadId, requestId, decision))
        {
            Logger.Warn("[Approval] response blocked: no matching pending approval permits this decision");
            return;
        }
        // Use the operator-approvals gateway RPC (``exec.approval.resolve``)
        // rather than the ``/approve <id> <decision>`` chat slash command.
        //
        // Why: slash commands are processed as ordinary chat input on the
        // agent's main turn — but when an exec approval is pending, the agent
        // is BLOCKED waiting on that approval. The slash command therefore
        // sits in the input queue until the run times out, by which point the
        // approval has already expired and the approve/deny is a no-op. The
        // RPC bypasses the chat queue and resolves the approval immediately.
        Logger.Info($"[Approval] user response requestId={requestId} decision={decision} thread='{threadId}'");

        try
        {
            await _bridge.ResolveExecApprovalAsync(requestId, decision);
        }
        catch (Exception ex)
        {
            // Send failed: leave the Allow/Deny banner up so the user can
            // retry. Clearing it on failure would silently swallow the
            // problem and leave the agent waiting on an approval that the
            // user has no way to re-issue.
            Logger.Warn($"[Approval] response send failed requestId={requestId}: {ex.Message} (banner preserved for retry)");
            return;
        }

        ClearPendingPermissionAndPublish(threadId, expectedRequestId: requestId,
            decision: ChatDecisionForApprovalAction(decision));
    }

    private static string FormatApprovalResult(string decision, string detail, string requestId)
        => string.Format(
            System.Globalization.CultureInfo.CurrentCulture,
            LocalizationHelper.GetString("Chat_Permission_ResultSubmittedFormat"),
            LabelForApprovalAction(decision),
            string.IsNullOrWhiteSpace(detail) ? requestId : detail);

    private static string LabelForApprovalAction(string decision)
    {
        if (string.Equals(decision, ChatPermissionActionKeys.AllowAlways, StringComparison.OrdinalIgnoreCase))
            return LocalizationHelper.GetString("Chat_Permission_AllowAlways");
        if (string.Equals(decision, ChatPermissionActionKeys.AllowOnce, StringComparison.OrdinalIgnoreCase))
            return LocalizationHelper.GetString("Chat_Permission_Allow");
        return LocalizationHelper.GetString("Chat_Permission_Deny");
    }

    private static ChatTone ApprovalToneForDecision(string decision)
        => string.Equals(decision, ChatPermissionActionKeys.Deny, StringComparison.OrdinalIgnoreCase)
            ? ChatTone.Warning
            : ChatTone.Success;

    private string NormalizeApprovalAction(string? action)
    {
        if (string.Equals(action, ChatPermissionActionKeys.AllowAlways, StringComparison.OrdinalIgnoreCase))
            return ChatPermissionActionKeys.AllowAlways;
        if (string.Equals(action, ChatPermissionActionKeys.AllowOnce, StringComparison.OrdinalIgnoreCase))
            return ChatPermissionActionKeys.AllowOnce;
        if (!string.Equals(action, ChatPermissionActionKeys.Deny, StringComparison.OrdinalIgnoreCase))
            Logger.Warn($"[Approval] unknown action '{action ?? "<null>"}'; defaulting to deny");
        return ChatPermissionActionKeys.Deny;
    }

    private static ChatPermissionDecision ChatDecisionForApprovalAction(string action)
        => string.Equals(action, ChatPermissionActionKeys.AllowAlways, StringComparison.OrdinalIgnoreCase)
            ? ChatPermissionDecision.AllowedAlways
            : string.Equals(action, ChatPermissionActionKeys.Deny, StringComparison.OrdinalIgnoreCase)
                ? ChatPermissionDecision.Denied
                : ChatPermissionDecision.Allowed;

    // expectedRequestId: when non-null, the clear is a no-op unless the
    // currently-pending banner's RequestId matches. This protects against
    // the responder-race where a fresh approval arrives between the
    // user's tap and the post-send clear.
    //
    // decision: terminal state to stamp on the matching inline timeline
    // entry. The user's local Allow/Deny click passes Allowed/Denied so
    // the bubble collapses to the correct badge immediately. The
    // backstop path triggered by the gateway echo passes Expired, which
    // only takes effect if the user hasn't already decided locally
    // (ResolvePermission protects already-decided entries).
    private void ClearPendingPermissionAndPublish(string threadId, string? expectedRequestId = null,
        ChatPermissionDecision decision = ChatPermissionDecision.Expired)
    {
        var pendingId = _state.PendingPermissionId(threadId);
        if (pendingId is null)
        {
            Logger.Info($"[Approval] clear requested but no PendingPermission for thread='{threadId}'");
            return;
        }
        if (expectedRequestId is not null &&
            !string.Equals(pendingId, expectedRequestId, StringComparison.Ordinal))
        {
            Logger.Info($"[Approval] clear skipped — pending is '{pendingId}', expected '{expectedRequestId}' (newer approval superseded)");
            return;
        }
        Logger.Info($"[Approval] clearing PendingPermission requestId='{pendingId}' on thread='{threadId}' decision={decision}");
        var snapshot = _state.ClearPendingPermission(
            threadId,
            expectedRequestId,
            decision,
            ProjectionContext());
        Publish(snapshot);
    }

    public ValueTask DisposeAsync()
    {
        var transition = _state.DisposeState();
        if (!transition.IsFirstDispose)
        {
            if (IsDeliveringOnCurrentThread())
                return ValueTask.CompletedTask;
            _disposeCompleted.Wait();
            WaitForInFlightDeliveries();
            return ValueTask.CompletedTask;
        }

        try
        {
            lock (_publishGate)
            {
                _publishDisposed = true;
                _pendingPublishSnapshot = null;
                _pendingPublishNotifications.Clear();
                _publishScheduled = false;
            }
            WaitForInFlightDeliveries();
            _persistence.SaveFinalSnapshot(_state.Snapshot(ProjectionContext()));
            _telemetry.FinishAll(
                ChatTelemetryOutcome.Canceled,
                ChatTurnTelemetryReason.Disposed);
            _historyLoader.Completed -= OnHistoryLoadCompleted;
            _historyLoader.Dispose();
            Questions?.Dispose();
            TaskSuggestions?.Dispose();
            _metadataStore.Dispose();
            _persistence.Dispose();
            _bridge.StatusChanged -= OnStatusChanged;
            _bridge.SessionsUpdated -= OnSessionsUpdated;
            _bridge.SessionUsageSnapshotUpdated -= OnSessionUsageSnapshotUpdated;
            _bridge.SessionListChanged -= OnSessionListChanged;
            _bridge.SessionCommandCompleted -= OnSessionCommandCompleted;
            _bridge.ChatMessageReceived -= OnChatMessageReceived;
            _bridge.AgentEventReceived -= OnAgentEventReceived;
            _bridge.ModelsListUpdated -= OnModelsListUpdated;
            _bridge.ModelCatalogInvalidated -= OnModelCatalogInvalidated;
            _bridge.PluginCapabilitiesUpdated -= OnPluginCapabilitiesUpdated;
            _bridge.ToolDetailsInvalidated -= OnToolDetailsInvalidated;
            _bridge.Dispose();
            return ValueTask.CompletedTask;
        }
        finally
        {
            _disposeCompleted.Set();
        }
    }

    /// <summary>
    /// Snapshot of per-entry metadata for one thread, defensively copied so
    /// callers (typically the renderer) can read it concurrently with future
    /// adapter mutations. Returns an empty dictionary if nothing is tracked.
    /// </summary>
    public IReadOnlyDictionary<string, ChatEntryMetadata> GetEntryMetadata(string threadId)
        => _state.GetEntryMetadata(threadId);

    /// <summary>Tokens-per-second statistics for the thread's recent assistant replies.</summary>
    internal ChatThroughputStats GetThroughput(string threadId) => _throughput.Get(threadId);

    /// <summary>
    /// Raised (on the gateway thread, with the thread id) when <see cref="GetThroughput"/> may have
    /// changed. Thinking and usage events change throughput without publishing a snapshot.
    /// </summary>
    internal event Action<string>? ThroughputChanged
    {
        add => _throughput.Changed += value;
        remove => _throughput.Changed -= value;
    }

    // The composer popover reads throughput through IChatThroughputSource; the internal members
    // above stay the in-assembly surface for tests and existing callers.
    ChatThroughputStats IChatThroughputSource.GetThroughput(string threadId) => _throughput.Get(threadId);

    event Action<string>? IChatThroughputSource.ThroughputChanged
    {
        add => _throughput.Changed += value;
        remove => _throughput.Changed -= value;
    }

    internal Task<AssistantMediaResolutionResult> ResolveAssistantMediaAsync(
        string sessionKey,
        ChatMediaContentInfo media,
        CancellationToken cancellationToken) =>
        _bridge.ResolveAssistantMediaAsync(sessionKey, media, cancellationToken);

    internal long? ToolOutputConnectionEpoch => _bridge.ChatMessageReadConnectionEpoch;
    internal Task<SessionFileList> ListSessionFilesAsync(string sessionKey) => _bridge.ListSessionFilesAsync(sessionKey);
    internal ChatToolDetailsProfileState ToolDetailsProfileState => _bridge.ToolDetailsProfileState;
    internal ChatToolDetailsProfileState ReadToolDetailsProfileState() => ToolDetailsProfileState;
    internal event EventHandler? ToolDetailsInvalidated;

    private void OnToolDetailsInvalidated(object? sender, EventArgs args)
    {
        if (_state.IsDisposed)
            return;
        ToolDetailsInvalidated?.Invoke(this, EventArgs.Empty);
        Publish(_state.Snapshot(ProjectionContext()));
    }

    /// <summary>
    /// Reads a tool row's workspace file once on the current connection. The result is discarded as stale when
    /// the connection changes; there is no automatic retry. Text is secret-redacted and escaped for display.
    /// </summary>
    internal async Task<ChatWorkspaceFileResult> LoadWorkspaceFileAsync(
        ChatWorkspaceFileRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var epoch = _bridge.ChatMessageReadConnectionEpoch;
        bool Current() => !_state.IsDisposed && _bridge.IsConnected && _bridge.ChatMessageReadConnectionEpoch == epoch;
        if (epoch is not { } expectedEpoch || !Current())
            return new(ChatWorkspaceFileStatus.Stale);
        if (request.ArtifactId is { } artifactId)
        {
            // The card already knows the attachment's type and size: binary or oversized files are never fetched.
            if (request.MimeType is { } knownMime && !IsTextMimeType(knownMime) ||
                request.SizeBytes > OpenClawGatewayClient.MaximumAssistantFilePreviewBytes)
                return new(ChatWorkspaceFileStatus.NotPreviewable);
            try
            {
                var resolved = await _bridge.ResolveAssistantMediaAsync(request.SessionKey, new()
                {
                    Kind = ChatMediaContentKind.File,
                    Source = ChatMediaContentSource.Structured,
                    ArtifactId = artifactId,
                    AgentId = request.AgentId,
                }, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return Current() ? ClassifyAssistantFile(resolved) : new(ChatWorkspaceFileStatus.Stale);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Warn($"[ChatProvider] Artifact preview failed: {ex.GetType().Name}");
                return new(Current() ? ChatWorkspaceFileStatus.Unavailable : ChatWorkspaceFileStatus.Stale);
            }
        }
        SessionFileContent file;
        try
        {
            file = await _bridge.GetSessionFileAsync(request.SessionKey, request.Path, expectedEpoch, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Missing, too-large and refused files, timeouts and a pending handshake all allow a manual retry.
            Logger.Warn($"[ChatProvider] sessions.files.get failed: {ex.GetType().Name}");
            return new(Current() ? ChatWorkspaceFileStatus.Unavailable : ChatWorkspaceFileStatus.Stale);
        }
        if (!Current())
            return new(ChatWorkspaceFileStatus.Stale);
        return ClassifyWorkspaceFile(file);
    }

    internal static ChatWorkspaceFileResult ClassifyWorkspaceFile(SessionFileContent file)
    {
        // Only a Gateway that rejected the method is unsupported; anything else may succeed on retry.
        if (!file.IsSupported)
            return new(ChatWorkspaceFileStatus.Unsupported);
        if (file.Reason is { Length: > 0 })
            return new(ChatWorkspaceFileStatus.Unavailable);
        if (file.Missing)
            return new(ChatWorkspaceFileStatus.Missing);
        if (file.Content is not { } content || file.PreviewKind is { } kind && kind != "text" ||
            file.ContentEncoding is { } encoding && encoding != "utf8")
            return new(ChatWorkspaceFileStatus.NotPreviewable);
        return new(ChatWorkspaceFileStatus.Loaded,
            OpenClaw.Shared.ExecApprovals.ExecApprovalCommandDisplaySanitizer.SanitizeDocumentText(content, MaxWorkspaceFileDisplayChars));
    }

    // The File tab shows text in one selectable TextBlock laid out on the UI thread; keep it small enough to stay responsive.
    internal const int MaxWorkspaceFileDisplayChars = 64 * 1024;

    internal static ChatWorkspaceFileResult ClassifyAssistantFile(AssistantMediaResolutionResult result)
    {
        if (result.Status != AssistantMediaResolutionStatus.Ready || result.Data is not { } bytes)
            return new(ChatWorkspaceFileStatus.Unavailable);
        if (result.MimeType is not { } mime || !IsTextMimeType(mime))
            return new(ChatWorkspaceFileStatus.NotPreviewable);
        try
        {
            var text = new System.Text.UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
            if (text.Contains('\0'))
                return new(ChatWorkspaceFileStatus.NotPreviewable);
            return ClassifyWorkspaceFile(new SessionFileContent { Content = text, ContentEncoding = "utf8", PreviewKind = "text" });
        }
        catch (System.Text.DecoderFallbackException)
        {
            return new(ChatWorkspaceFileStatus.NotPreviewable);
        }
    }

    internal static bool IsTextMimeType(string mimeType) =>
        mimeType.Split(';', 2)[0].Trim() is var mime &&
        (mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
         mime.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
         mime.Equals("application/xml", StringComparison.OrdinalIgnoreCase) ||
         mime.Equals("application/javascript", StringComparison.OrdinalIgnoreCase));

    public async Task<ChatToolOutputResult> LoadToolOutputAsync(
        ChatToolOutputRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var token = _state.CaptureHistoryToken(request.SessionKey);
        bool Current() => request.Profile.IsAvailable && _bridge.ToolDetailsProfileState == request.Profile &&
            _bridge.ChatMessageReadConnectionEpoch == request.ConnectionEpoch &&
            _state.IsToolOutputCurrent(request, token);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var observing = true;
        void Invalidate(object? sender, EventArgs args)
        {
            lock (lifetime)
                if (observing && !Current())
                    lifetime.Cancel();
        }
        Changed += Invalidate;
        ToolDetailsInvalidated += Invalidate;
        try
        {
            if (!Current())
                return new(ChatToolOutputStatus.Stale);
            var response = await _bridge.RequestChatMessageAsync(request.SessionKey, request.SessionId,
                request.ResultMessageId, MaxEntryTextBytes, request.ConnectionEpoch, lifetime.Token).ConfigureAwait(false);
            if (!Current() || lifetime.IsCancellationRequested)
                return new(ChatToolOutputStatus.Stale);
            if (response.Status != ChatMessageReadStatus.Available)
                return new(response.Status switch
                {
                    ChatMessageReadStatus.Unsupported => ChatToolOutputStatus.Unsupported,
                    ChatMessageReadStatus.NotFound => ChatToolOutputStatus.NotFound,
                    ChatMessageReadStatus.NotVisible => ChatToolOutputStatus.NotVisible,
                    ChatMessageReadStatus.Oversized => ChatToolOutputStatus.Oversized,
                    _ => throw new InvalidDataException("Unknown message recovery outcome."),
                });
            var message = response.Message;
            if (message is null || message.SessionKey != request.SessionKey ||
                message.OpenClawId != request.ResultMessageId ||
                message.Role.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant() is not ("assistant" or "toolresult" or "tool" or "function") ||
                message.Presentation.RunId is { } run && request.RunId is not null && run != request.RunId)
                return new(ChatToolOutputStatus.Mismatched);
            var results = message.ToolContent.Where(tool => tool.Kind == ChatToolContentKind.Result &&
                tool.CallId == request.ToolCallId && tool.ResultMessageId == request.ResultMessageId).Take(2).ToArray();
            if (results.Length != 1)
                return new(ChatToolOutputStatus.Mismatched);
            var result = results[0];
            if (!Current())
                return new(ChatToolOutputStatus.Stale);
            if (!_state.IsToolOutputCurrent(request, token, result.IsError))
                return new(ChatToolOutputStatus.Mismatched);
            var reference = NativeToolProjector.ProjectResultReference(result, request.SessionId);
            var output = NativeToolProjector.TruncateToolOutput(result.Text ?? "");
            return Current() && !lifetime.IsCancellationRequested
                ? new(reference?.IsTruncated == true ? ChatToolOutputStatus.Limited : ChatToolOutputStatus.Loaded, output)
                : new(ChatToolOutputStatus.Stale);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(ChatToolOutputStatus.Stale);
        }
        finally
        {
            Changed -= Invalidate;
            ToolDetailsInvalidated -= Invalidate;
            lock (lifetime)
                observing = false;
        }
    }

    internal Task<AssistantFileDownloadStatus> DownloadAssistantFileAsync(
        string sessionKey,
        ChatMediaContentInfo media,
        CancellationToken cancellationToken) =>
        _bridge.DownloadAssistantFileAsync(sessionKey, media, cancellationToken);

    // ── Event handlers ──

    private void OnStatusChanged(object? sender, ConnectionStatus status)
    {
        if (_state.IsDisposed)
            return;
        Interlocked.Increment(ref _modelCatalogRevision);
        var transition = _historyLoader.ApplyStatusAndAdvanceGeneration(
            status,
            ProjectionContext());
        if (transition.Reconnected || transition.Disconnected)
        {
            _telemetry.FinishBeforeConnectionGeneration(
                transition.HistoryGeneration,
                ChatTelemetryOutcome.Canceled,
                ChatTurnTelemetryReason.Disconnected);
            _throughput.InvalidateRuns();
        }
        Publish(transition.Snapshot);

        var interruptedMessage = LocalizationHelper.GetString(
            "Chat_Notification_ConnectionInterrupted");
        foreach (var threadId in transition.InterruptedThreads)
        {
            ApplyEventAndPublish(
                threadId,
                new ChatStatusEvent(interruptedMessage, ChatTone.Warning));
            ApplyEventAndPublish(threadId, new ChatTurnEndEvent());
        }
        if (transition.Disconnected)
            _state.ClearToolReplayState();
    }

    private void OnSessionsUpdated(object? sender, SessionInfo[] sessions)
    {
        if (_state.IsDisposed)
            return;
        var transition = _state.ApplySessions(
            sessions ?? [],
            ProjectionContext());
        Publish(transition.Snapshot);

        foreach (var token in transition.CarriedPromptReads)
            _ = _historyLoader.LoadAsync(token.ThreadId, force: true, expectedToken: token);
        foreach (var threadId in transition.QueuedThreadsToDrain)
        {
            _ = TryDispatchNextQueuedSend(threadId);
        }
    }

    private void OnSessionUsageSnapshotUpdated(object? sender, SessionUsageSnapshot usage)
    {
        if (_state.IsDisposed)
            return;
        if (_state.ApplyAuthoritativeSessionUsage(
                usage,
                ProjectionContext()) is { } snapshot)
        {
            Publish(snapshot);
        }
        foreach (var threadId in _state.HistoryRecoveryCandidates(usage.Sessions))
            _ = LoadHistoryAsync(threadId, force: true);
    }

    private void OnSessionListChanged(object? sender, SessionListChange change)
    {
        if (change is { TranscriptInvalidated: true, SessionKey: { Length: > 0 } threadId } &&
            _state.CanRefreshInvalidatedTranscript(threadId, change.SessionId))
            _ = LoadHistoryAsync(threadId, force: true);
    }

    internal static bool ShouldPreserveLiveEntryDuringAuthoritativeReload(
        ChatEntryMetadata? metadata,
        int maxHistorySequence,
        DateTimeOffset historyRequestStartedAt) =>
        ChatConversationState.ShouldPreserveLiveEntryDuringAuthoritativeReload(
            metadata,
            maxHistorySequence,
            historyRequestStartedAt);

    private void OnSessionCommandCompleted(object? sender, SessionCommandResult result)
    {
        if (_state.IsDisposed)
            return;
        if (result is not { Ok: true } || string.IsNullOrWhiteSpace(result.Key))
        {
            return;
        }

        if (string.Equals(result.Method, "sessions.compact", StringComparison.Ordinal))
        {
            _ = LoadHistoryAsync(result.Key, force: true, authoritative: true);
            return;
        }

        if (!string.Equals(result.Method, "sessions.reset", StringComparison.Ordinal))
            return;

        ApplySuccessfulReset(result.Key);
    }

    private void ApplySuccessfulReset(string threadId)
    {
        var transition = _state.ResetThread(
            threadId,
            ProjectionContext());
        _historyLoader.ApplyReset(
            threadId,
            transition.ResetGeneration);
        _telemetry.FinishThreadBeforeResetGeneration(
            threadId,
            transition.ResetGeneration,
            ChatTelemetryOutcome.Canceled,
            ChatTurnTelemetryReason.Reset);
        Publish(transition.Snapshot);
        if (_persistence.ApplyReset(
                transition.ThreadId,
                transition.ResetGeneration))
        {
            _persistence.SaveAbortedIds();
        }
        _metadataStore.EvictReset(
            transition.ThreadId,
            transition.OldSessionId,
            transition.ResetGeneration);
        AbortSubmittedRunsAfterReset(threadId, transition.SubmittedRunIds);
    }

    private void AbortSubmittedRunsAfterReset(string threadId, IReadOnlyList<string> runIds)
    {
        if (runIds.Count == 0)
            return;

        _ = Task.Run(async () =>
        {
            foreach (var runId in runIds)
            {
                if (string.IsNullOrWhiteSpace(runId))
                    continue;

                try
                {
                    Logger.Info($"[Reset] Sending chat.abort for pre-reset submitted runId='{runId}' threadId='{threadId}'");
                    await _bridge.SendChatAbortAsync(runId, threadId).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.Warn($"[Reset] chat.abort failed for pre-reset runId='{runId}' threadId='{threadId}': {ex.Message}");
                }
            }
        });
    }

    private void OnModelsListUpdated(object? sender, ModelsListInfo info)
    {
        if (_state.IsDisposed)
            return;
        var snapshot = _state.ApplyModels(info, ProjectionContext());
        Logger.Info($"[ChatBridge] OnModelsListUpdated: count={snapshot.AvailableModels.Length}");
        Publish(snapshot);
    }

    private void OnModelCatalogInvalidated(object? sender, EventArgs args)
    {
        if (_state.IsDisposed)
            return;
        Interlocked.Increment(ref _modelCatalogRevision);
        Publish(_state.Snapshot(ProjectionContext()));
    }

    private void OnPluginCapabilitiesUpdated(object? sender, EventArgs args)
    {
        if (_state.IsDisposed)
            return;
        Publish(_state.Snapshot(ProjectionContext()));
    }

    private void OnChatMessageReceived(object? sender, ChatMessageInfo message)
    {
        if (message is null || _state.IsDisposed)
        {
            message?.SuppressNotification();
            return;
        }
        if (string.IsNullOrEmpty(message.SessionKey))
        {
            message.SuppressNotification();
            Logger.Warn($"[ChatProvider] Dropping chat message with empty sessionKey (role={message.Role})");
            RaiseKeylessEventDiagnosticOnce();
            return;
        }

        var traceText = message.Text ?? string.Empty;
        Logger.Info(
            $"[ChatTrace] chat.message thread='{message.SessionKey}' role='{message.Role}' " +
            $"final={message.IsFinal} len={traceText.Length} h={ChatContentFormatting.ChatTraceHash(traceText)}");
        var threadId = message.SessionKey;
        var role = message.Role?.ToLowerInvariant() ?? string.Empty;
        var rawText = message.Text ?? string.Empty;
        var projection = role == "user"
            ? GatewayMediaMessageProjection.Project(rawText)
            : null;
        var gate = _state.GateIncomingChatMessage(message, ProjectionContext(), projection);
        HandleOpenedLifecycle(
            threadId,
            gate.OpenedLifecycle,
            gate.RuntimeGeneration);
        if (gate.Suppressed)
        {
            message.SuppressNotification();
            Logger.Debug($"[ChatProvider] Suppressed aborted or stale chat message for threadId='{threadId}' (role={message.Role})");
            return;
        }
        if (gate.Drop)
        {
            message.SuppressNotification();
            if (gate.Snapshot is not null)
                Publish(gate.Snapshot);
            if (gate.RequestRemoteBackfill)
                _ = FetchRemoteUserMessageAsync(threadId, openResetGateOnSuccess: true);
            Logger.Debug($"[Reset] Dropping stale chat message after reset for threadId='{threadId}' role='{role}'");
            return;
        }

        if (role == "assistant" &&
            message.ReplacesStreamText &&
            string.IsNullOrEmpty(message.Text) &&
            !message.IsTranscriptSnapshot &&
            string.Equals(message.State, "delta", StringComparison.OrdinalIgnoreCase) &&
            (message.RunId ?? message.Presentation.RunId) is { Length: > 0 } retiringRunId)
        {
            message.SuppressNotification();
            var snapshot = _state.RetireAssistantStream(
                threadId,
                retiringRunId,
                ProjectionContext(),
                gate.RuntimeGeneration);
            if (snapshot is not null)
                Publish(snapshot);
            return;
        }

        if (role == "system" &&
            string.Equals(message.OpenClawKind, "compaction", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(message.Text))
        {
            ApplyEventAndPublish(
                threadId,
                new ChatStatusEvent(
                    ChatContentFormatting.TruncateForChatEntry(message.Text),
                    ChatTone.Dim),
                _state.BuildLiveMetadata(
                    threadId,
                    message.Ts,
                    message.OpenClawId,
                    message.OpenClawSeq,
                    openClawKind: message.OpenClawKind,
                    compactionTokensBefore: message.CompactionTokensBefore,
                    compactionTokensAfter: message.CompactionTokensAfter));
            return;
        }

        // A terminal chat event still completes its run below; typed notices arrive as transcript rows.
        if (message.IsTranscriptSnapshot || !message.IsTerminal)
        {
            var noticeKind = ChatNoticePresentation.Classify(message.Presentation, rawText);
            if (noticeKind != ChatNoticeKind.None)
            {
                message.SuppressNotification();
                if (noticeKind != ChatNoticeKind.Hidden &&
                    _state.ApplyNotice(message, noticeKind, ProjectionContext()) is { } noticeSnapshot)
                    Publish(noticeSnapshot);
                return;
            }
        }

        if (role == "user")
        {
            if (ChatContentFormatting.LooksLikeApprovalSlashCommand(rawText))
            {
                var echo = _state.ConsumeLocalEcho(
                    message,
                    removeQueuedMessage: true,
                    ProjectionContext(),
                    projection);
                if (echo.Consumed)
                {
                    return;
                }
                ApplyEventAndPublish(
                    threadId,
                    new ChatStatusEvent(rawText.Trim(), ChatTone.Dim),
                    _state.BuildLiveMetadata(threadId, message.Ts));
                return;
            }
            if (NativeToolProjector.LooksLikeSystemControlNote(rawText))
            {
                if (!string.IsNullOrEmpty(message.Text))
                {
                    ApplyEventAndPublish(
                        threadId,
                        new ChatStatusEvent(
                            ChatContentFormatting.TruncateForChatEntry(message.Text),
                            ChatTone.Dim),
                        _state.BuildLiveMetadata(threadId, message.Ts));
                }
                return;
            }

            var localEcho = _state.ConsumeLocalEcho(
                message,
                removeQueuedMessage: false,
                ProjectionContext(),
                projection);
            if (localEcho.Consumed)
            {
                if (localEcho.Snapshot is not null)
                    Publish(localEcho.Snapshot);
                return;
            }
            if (!string.IsNullOrEmpty(message.Text) ||
                (projection?.Attachments.Count ?? 0) > 0)
            {
                var userText = ChatContentFormatting.TruncateForChatEntry(
                    projection is { HasMediaEnvelope: true }
                        ? projection.ReconciliationText
                        : ChatMetadataStore.EscapeUntrustedAttachmentMarkerLines(message.Text));
                var reconciled = _state.ReconcileExistingLocalQueuedUser(
                    message,
                    userText,
                    ProjectionContext(),
                    projection?.Attachments,
                    projection?.AttachmentCorrelationSignature ?? "",
                    projection?.HasMediaEnvelope ?? false);
                if (reconciled.Snapshot is not null)
                    Publish(reconciled.Snapshot);
            }
            return;
        }

        if (role is "toolresult" or "tool_result")
        {
            var (metadata, runId) = _state.BuildMetadataWithRun(message);
            var contentTools = message.ContentParts.Where(part => part.Tool is not null).ToArray();
            if (contentTools.Length > 0)
            {
                _telemetry.ObserveInboundOutput(threadId, runId, ChatResponseOutputKind.Tool);
                foreach (var part in contentTools)
                    foreach (var toolEvent in ChatEventMapper.MapContentTool(
                        part.Tool!, message.Presentation.RunId ?? message.RunId ?? runId,
                        _state.GetSessionId(threadId)))
                        ApplyEventAndPublish(threadId, toolEvent, metadata);
                return;
            }
            if (string.IsNullOrEmpty(message.Text))
                return;
            var capped = ChatContentFormatting.TruncateForChatEntry(message.Text);
            var mapped = ChatEventMapper.MapFlattenedToolOutput(capped, runId);
            _telemetry.ObserveInboundOutput(threadId, runId, ChatResponseOutputKind.Tool);
            ApplyEventAndPublish(threadId, mapped.Start, metadata);
            ApplyEventAndPublish(threadId, mapped.Output, metadata);
            return;
        }

        var assistantContent = role == "assistant"
            ? ChatAssistantContentProjector.Project(message.ContentParts)
            : null;
        if (role != "assistant" ||
            ChatMessageInfo.IsSilentAssistantDirective(role, message.Text) ||
            (!message.IsTerminal && string.IsNullOrEmpty(message.Text) && assistantContent is null &&
                !message.ContentParts.Any(part => part.Kind is ChatMessageContentPartKind.Tool or ChatMessageContentPartKind.Reasoning)))
        {
            message.SuppressNotification();
            return;
        }

        var assistantText = ChatContentFormatting.RepairContentBlockSeams(
            ChatContentFormatting.TruncateForChatEntry(message.Text));
        if (string.Equals(message.State, "error", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(message.ErrorMessage))
            message.ErrorMessage = LocalizationHelper.GetString("Chat_Status_Error");
        var transition = _state.ApplyAssistant(
            message,
            assistantText,
            ProjectionContext(),
            gate.RuntimeGeneration,
            assistantContent);
        PublishAssistantTransition(message, transition);
        if (message.TranscriptIdleHint && _state.CanRecoverIdleSavedReply(message))
            _ = LoadHistoryAsync(threadId, force: true);
    }

    private void PublishAssistantTransition(ChatMessageInfo message, ChatAssistantTransition transition)
    {
        var threadId = message.SessionKey;
        if (transition.SuppressNotification)
            message.SuppressNotification();
        if (!transition.Rendered)
        {
            if (transition.Snapshot is not null)
                Publish(transition.Snapshot);
            return;
        }
        if (transition.TurnComplete)
            _throughput.CompleteAssistant(threadId, message.OutputTokens);
        else if (transition.Snapshot!.Timelines[threadId].TurnActive && !message.IsTranscriptSnapshot)
            _throughput.ObserveCumulativeText(threadId, message.RunId ?? message.Presentation.RunId, message.Text?.Length ?? 0);

        _telemetry.ObserveInboundOutput(
            threadId,
            transition.ActiveRunId,
            ChatResponseOutputKind.Assistant);
        var completion = transition.CompletedRunId is null
            ? null
            : _telemetry.PrepareFinishByRunId(
                transition.CompletedRunId,
                message.State?.ToLowerInvariant() switch
                {
                    "error" => ChatTelemetryOutcome.Failure,
                    "aborted" => ChatTelemetryOutcome.Canceled,
                    _ => ChatTelemetryOutcome.Success,
                },
                ChatTurnTelemetryReason.AssistantFinal);
        _telemetry.CompletePreparedTurn(completion);
        Publish(
            transition.Snapshot!,
            notification: transition.TurnComplete && message.IsFinal && !transition.SuppressNotification
                ? new ChatProviderNotification(
                ChatProviderNotificationKind.TurnComplete,
                threadId,
                LocalizationHelper.GetString(
                    "Chat_Notification_AssistantReplied")) : null);
        if (transition.TurnComplete)
            ScheduleQueuedSendDrain(threadId);
    }

    private void OnAgentEventReceived(object? sender, AgentEventInfo evt)
    {
        if (evt is null || _state.IsDisposed)
            return;
        var threadId = _state.ResolveAgentEventThread(evt);
        if (threadId is null)
        {
            Logger.Warn($"[ChatProvider] Dropping agent event with empty sessionKey (stream={evt.Stream})");
            RaiseKeylessEventDiagnosticOnce();
            return;
        }

        var terminal = ChatEventMapper.IsTerminalRunEvent(evt);
        var transition = _state.ProcessAgentEvent(
            evt,
            threadId,
            ProjectionContext());
        if (!transition.Process)
        {
            if (transition.DroppedTerminalReason is { } droppedReason)
                RecordDroppedTerminalEvent(droppedReason);
            if (transition.ReloadHistory)
                _ = LoadHistoryAsync(threadId, force: true);
            return;
        }

        ObserveThroughput(threadId, evt, transition);

        HandleOpenedLifecycle(
            threadId,
            transition.OpenedLifecycle,
            transition.RuntimeGeneration);
        foreach (var snapshot in transition.Snapshots)
            Publish(snapshot);
        if (ChatEventMapper.IsLifecycleStart(evt))
        {
            _telemetry.ObserveLifecycleStart(
                threadId,
                evt.RunId,
                transition.AllowRemoteTurn,
                transition.RuntimeGeneration);
            if (!_state.IsRuntimeGenerationCurrent(
                    threadId,
                    transition.RuntimeGeneration))
            {
                _telemetry.FinishByRunId(
                    evt.RunId,
                    ChatTelemetryOutcome.Canceled,
                    ChatTurnTelemetryReason.Superseded);
            }
        }
        if (transition.FetchRemoteUser)
            _ = FetchRemoteUserMessageAsync(threadId);

        ChatTelemetryTracker.PreparedTurnCompletion? completion = null;
        if (transition.CompletionPhase is { } phase)
        {
            completion = _telemetry.PrepareFinishByRunId(
                transition.CompletedRunId,
                phase == "error" ? ChatTelemetryOutcome.Failure : ChatTelemetryOutcome.Success,
                phase == "error"
                    ? ChatTurnTelemetryReason.LifecycleError
                    : ChatTurnTelemetryReason.LifecycleEnd);
            if (completion is null && !transition.WasAborted)
            {
                RecordDroppedTerminalEvent(
                    string.IsNullOrWhiteSpace(transition.CompletedRunId)
                        ? ChatTerminalEventDropReason.MissingRunId
                        : ChatTerminalEventDropReason.MismatchedRunId);
            }
        }
        _telemetry.CompletePreparedTurn(completion);

        ScheduleDeferredAbort(
            threadId,
            transition.DeferredAbortRunId,
            transition.DeferredAbortCount,
            transition.RuntimeGeneration);

        if (transition.Suppressed)
        {
            if (terminal)
                ScheduleQueuedSendDrain(threadId);
            return;
        }

        var mapped = transition.MappedEvent;
        if (mapped is null)
        {
            if (terminal)
                ScheduleQueuedSendDrain(threadId);
            return;
        }

        if (ChatEventMapper.ClassifyInboundOutput(evt, mapped) is { } outputKind)
            _telemetry.ObserveInboundOutput(threadId, evt.RunId, outputKind);
        if (transition.ToolMetadata is { } toolMetadata)
            _metadataStore.CacheTool(toolMetadata);
        if (terminal)
            ScheduleQueuedSendDrain(threadId);
    }

    private void ScheduleDeferredAbort(
        string threadId,
        string? runId,
        int pendingCount,
        ChatRuntimeGeneration runtimeGeneration)
    {
        if (runId is null && pendingCount <= 0)
            return;

        _ = _deferredAbortScheduler(async () =>
        {
            if (!_state.IsRuntimeGenerationCurrent(
                    threadId,
                    runtimeGeneration))
            {
                return;
            }
            if (runId is not null)
            {
                try
                {
                    await _bridge.SendChatAbortAsync(runId, threadId);
                }
                catch (Exception ex)
                {
                    var rollbackSnapshot =
                        _state.RollbackAbortAndEndTurnIfCurrent(
                            threadId,
                            runId,
                            runtimeGeneration,
                            ProjectionContext());
                    Logger.Warn($"[ABORT] Deferred chat.abort failed: {ex.Message}");
                    if (rollbackSnapshot is not null)
                    {
                        Publish(
                            rollbackSnapshot,
                            new ChatProviderNotification(
                                ChatProviderNotificationKind.Error,
                                threadId,
                                LocalizationHelper.GetString(
                                    "Chat_Notification_AbortFailed"),
                                ex.Message));
                        ScheduleQueuedSendDrain(threadId);
                    }
                    return;
                }
            }
            if (!_state.IsRuntimeGenerationCurrent(
                    threadId,
                    runtimeGeneration))
            {
                return;
            }
            await PersistAbortedMessageIdsAsync(
                threadId,
                runtimeGeneration.ResetGeneration);
        });
    }

    private void ObserveThroughput(string threadId, AgentEventInfo evt, ChatAgentEventTransition transition)
    {
        if (ChatEventMapper.IsLifecycleStart(evt))
        {
            _throughput.StartRun(threadId);
            return;
        }
        if (ChatEventMapper.IsTerminalRunEvent(evt))
        {
            _throughput.EndRun(threadId);
            return;
        }
        if (transition.Suppressed)
            return;
        // Gateway `thinking` and `usage` streams are not timeline events (no MappedEvent), but
        // they carry the live reasoning text and the per-model-call output token totals.
        if (ChatEventMapper.ThinkingDeltaLength(evt) is { } thinkingCharacters)
        {
            _throughput.ObserveText(threadId, thinkingCharacters);
            return;
        }
        if (ChatEventMapper.RunOutputTokens(evt) is { } runOutputTokens)
        {
            _throughput.ObserveRunUsage(threadId, runOutputTokens);
            return;
        }
        if (transition.MappedEvent is not { } mapped)
            return;

        switch (ChatEventMapper.ClassifyInboundOutput(evt, mapped))
        {
            case ChatResponseOutputKind.Assistant or ChatResponseOutputKind.Reasoning:
                _throughput.ObserveText(threadId, mapped switch
                {
                    ChatReasoningDeltaEvent reasoning => reasoning.Text?.Length ?? 0,
                    _ => 0,
                });
                break;
            case ChatResponseOutputKind.Tool:
                _throughput.ResetSegment(threadId);
                break;
        }
    }

    private void HandleOpenedLifecycle(
        string threadId,
        ChatOpenedLifecycleTransition? opened,
        ChatRuntimeGeneration runtimeGeneration)
    {
        if (opened is null)
            return;

        // Buffered lifecycle starts (reset gate) open here without passing ObserveThroughput.
        _throughput.StartRun(threadId);
        _telemetry.ObserveLifecycleStart(
            threadId,
            opened.Event.RunId,
            opened.AllowRemoteTurn,
            runtimeGeneration);
        if (!_state.IsRuntimeGenerationCurrent(
                threadId,
                runtimeGeneration))
        {
            _telemetry.FinishByRunId(
                opened.Event.RunId,
                ChatTelemetryOutcome.Canceled,
                ChatTurnTelemetryReason.Superseded);
            return;
        }
        ScheduleDeferredAbort(
            threadId,
            opened.DeferredAbortRunId,
            opened.DeferredAbortCount,
            runtimeGeneration);
    }

    private void RaiseKeylessEventDiagnosticOnce()
    {
        if (!_state.TryRaiseKeylessDiagnostic())
            return;

        var threadId = _state.ResolveDefaultThreadId(ProjectionContext());
        var title = LocalizationHelper.GetString("Chat_Notification_KeylessEventDropped");
        var message = LocalizationHelper.GetString("Chat_Notification_KeylessEventDroppedMessage");

        var notification = new ChatProviderNotification(
            ChatProviderNotificationKind.Error,
            threadId ?? string.Empty,
            title,
            message);

        if (!string.IsNullOrWhiteSpace(threadId))
        {
            ApplyEventAndPublish(
                threadId,
                new ChatStatusEvent(message, ChatTone.Warning),
                notification: notification);
        }
        else
        {
            RaiseNotification(notification);
        }
    }

    private void RecordDroppedTerminalEvent(ChatTerminalEventDropReason reason)
    {
        _telemetry.RecordDroppedTerminalEvent(reason);
        Logger.Warn(
            $"[ChatTelemetry] Dropped terminal chat event because safe run correlation was unavailable " +
            $"(reason='{ChatTelemetryTracker.ToTelemetryValue(reason)}').");
    }

    private Task TryDispatchNextQueuedSend(string threadId)
    {
        var start = _state.TryStartNextQueuedSend(
            threadId,
            requireConnected: true,
            ProjectionContext());
        var dispatch = start.Dispatch;
        var queueCompletion = dispatch is not null &&
                              dispatch.Request.LifecycleCommand is null
            ? _telemetry.PrepareDispatchLocalTurn(
                dispatch.Request.Id,
                dispatch.Request.SendRunId)
            : null;

        if (start.Snapshot is not null)
            Publish(start.Snapshot);
        if (dispatch is not null)
            return DispatchQueuedSendAsync(
                dispatch,
                queueCompletion,
                rethrow: false);
        else if (start.DelayedRetry is { } delay)
            ScheduleQueuedSendDrain(threadId, delay);
        return Task.CompletedTask;
    }

    private void ScheduleQueuedSendDrain(string threadId)
        => ScheduleQueuedSendDrain(threadId, ChatSendQueuePolicy.DrainDelay);

    private void ScheduleQueuedSendDrain(string threadId, TimeSpan delay)
    {
        if (!_state.TryScheduleQueueDrain(threadId))
            return;

        _ = _queueDrainScheduler(async () =>
        {
            try
            {
                await Task.Delay(delay).ConfigureAwait(false);
            }
            finally
            {
                _state.CompleteQueueDrainSchedule(threadId);
            }

            try
            {
                await TryDispatchNextQueuedSend(threadId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Queue] Scheduled queued send drain failed for threadId='{threadId}': {ex.Message}");
            }
        });
    }

    private async Task FetchRemoteUserMessageAsync(string threadId, bool openResetGateOnSuccess = false)
    {
        var telemetryReason = openResetGateOnSuccess
            ? ChatBackfillTelemetryReason.ResetReconciliation
            : ChatBackfillTelemetryReason.RemoteTurn;
        var historyOperation = _telemetry.StartHistoryBackfill(telemetryReason);
        var historyOutcome = ChatTelemetryOutcome.Success;
        Exception? historyException = null;
        var historyToken = _state.CaptureHistoryToken(threadId);

        try
        {
            var history = await _bridge.RequestChatHistoryAsync(threadId);
            if (history?.Messages is null || history.Messages.Count == 0) return;

            // Find the last user message in history.
            ChatMessageInfo? lastUser = null;
            for (int i = history.Messages.Count - 1; i >= 0; i--)
            {
                var role = (history.Messages[i].Role ?? "").ToLowerInvariant();
                var hText = history.Messages[i].Text;
                if (role == "user"
                    && !NativeToolProjector.LooksLikeSystemControlNote(hText)
                    && !ChatContentFormatting.LooksLikeApprovalSlashCommand(hText))
                {
                    lastUser = history.Messages[i];
                    break;
                }
            }
            if (lastUser is null) return;
            var projection = GatewayMediaMessageProjection.Project(lastUser.Text);
            if (projection.ReconciliationText.Length == 0 &&
                projection.Attachments.Count == 0)
            {
                return;
            }
            var cachedAttachment = _metadataStore
                .CreateAttachmentMatcher(
                    history.SessionId,
                    threadId,
                    historyToken.ResetGeneration)
                .TryMatch(
                    projection.ReconciliationText,
                    projection.AttachmentCorrelationSignature,
                    lastUser.Ts);
            var projectedAttachments = cachedAttachment is not null
                ? ChatMetadataStore.CreatePersistedLocalPresentations(
                    cachedAttachment.Attachments)
                : projection.Attachments;

            var transition = _state.ApplyRemoteUserBackfill(
                historyToken,
                history.SessionId,
                lastUser,
                projection,
                projectedAttachments,
                openResetGateOnSuccess,
                ProjectionContext());
            if (transition is null)
                return;
#if OPENCLAW_TRAY_TESTS
            BeforePublishForTests?.Invoke(transition.Snapshot);
#endif
            QueueFencedDelivery(() =>
            {
                if (_state.SnapshotIfHistoryTokenCurrent(historyToken, ProjectionContext(), history.SessionId) is not { } snapshot)
                    return;
                HandleOpenedLifecycle(threadId, transition.OpenedLifecycle, transition.RuntimeGeneration);
                DeliverPublishBatch(snapshot, []);
            });
            Logger.Info($"[REMOTE] Injected remote user message for threadId='{threadId}' len={lastUser.Text.Length}");
        }
        catch (Exception ex)
        {
            historyOutcome = ex is OperationCanceledException
                ? ChatTelemetryOutcome.Canceled
                : ChatTelemetryOutcome.Failure;
            historyException = ex;
            Logger.Warn($"[REMOTE] Failed to fetch remote user message for threadId='{threadId}': {ex.Message}");
        }
        finally
        {
            if (openResetGateOnSuccess)
                _state.CompleteRemoteBackfill(historyToken);
            _telemetry.FinishHistoryBackfill(historyOperation, historyOutcome, historyException);
        }
    }

#if OPENCLAW_TRAY_TESTS
    internal Task FetchRemoteUserMessageForTestsAsync(
        string threadId,
        bool openResetGateOnSuccess) =>
        FetchRemoteUserMessageAsync(threadId, openResetGateOnSuccess);
#endif

    private async Task PersistAbortedMessageIdsAsync(
        string threadId,
        long resetGeneration)
    {
        var token = _state.CaptureHistoryToken(threadId);
        if (token.ResetGeneration != resetGeneration)
            return;
        try
        {
            await Task.Delay(500).ConfigureAwait(false);
            var history = await _bridge
                .RequestChatHistoryAsync(threadId)
                .ConfigureAwait(false);
            if (!_state.IsHistoryResponseCurrent(token, history.SessionId))
                return;
            var ids = _persistence.FindAbortedMessageIds(
                threadId,
                history.Messages,
                resetGeneration);
            if (_persistence.TryAddAbortedIds(
                    threadId,
                    resetGeneration,
                    ids))
            {
                _persistence.SaveAbortedIds();
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(
                $"[ABORT-PERSIST] Failed to persist abort for thread {threadId}: {ex.Message}");
        }
    }

    internal static string TruncateForChatEntry(string? text) => ChatContentFormatting.TruncateForChatEntry(text);

    internal static bool LooksLikeSystemControlNote(string text) => NativeToolProjector.LooksLikeSystemControlNote(text);

    internal static string RepairContentBlockSeams(string? text) => ChatContentFormatting.RepairContentBlockSeams(text);

    internal static ChatEvent TruncateChatEvent(ChatEvent evt) => ChatContentFormatting.TruncateChatEvent(evt);

    private void ApplyEventAndPublish(
        string threadId,
        ChatEvent evt,
        ChatEntryMetadata? meta = null,
        ChatProviderNotification? notification = null)
    {
        var snapshot = _state.ApplyEvent(
            threadId,
            evt,
            meta,
            ProjectionContext());
        Publish(snapshot, notification);
    }

    private ChatProjectionContext ProjectionContext() =>
        new(_bridge.MainSessionKey, _bridge.HasHandshakeSnapshot);

    private void Publish(
        ChatDataSnapshot snapshot,
        ChatProviderNotification? notification = null)
    {
#if OPENCLAW_TRAY_TESTS
        BeforePublishForTests?.Invoke(snapshot);
#endif

        if (_post is null)
        {
            Deliver(() =>
                DeliverPublishBatch(
                    snapshot,
                    notification is null
                        ? []
                        : [notification]));
        }
        else
        {
            bool shouldSchedule;
            lock (_publishGate)
            {
                if (_publishDisposed)
                    return;

                _pendingPublishSnapshot = snapshot;
                if (notification is not null)
                    _pendingPublishNotifications.Add(notification);
                shouldSchedule = !_publishScheduled;
                if (shouldSchedule)
                    _publishScheduled = true;
            }

            if (shouldSchedule)
                PostPublishDrain();
        }
    }

    private void PostPublishDrain()
    {
        try
        {
            TryPostFenced(DrainPendingPublish);
        }
        catch
        {
            lock (_publishGate)
                _publishScheduled = false;
            throw;
        }
    }

    private void DrainPendingPublish()
    {
        ChatDataSnapshot? snapshot;
        ChatProviderNotification[] notifications;
        lock (_publishGate)
        {
            if (_publishDisposed)
            {
                _pendingPublishSnapshot = null;
                _pendingPublishNotifications.Clear();
                _publishScheduled = false;
                return;
            }

            snapshot = _pendingPublishSnapshot;
            _pendingPublishSnapshot = null;
            notifications = _pendingPublishNotifications.ToArray();
            _pendingPublishNotifications.Clear();
            if (snapshot is null)
            {
                _publishScheduled = false;
                return;
            }
        }

        try
        {
            Deliver(() =>
            {
#if OPENCLAW_TRAY_TESTS
                BeforePublishDrainForTests?.Invoke();
#endif
                // Coalescing follows authoritative state order, not caller arrival.
                var authoritativeSnapshot =
                    _state.Snapshot(ProjectionContext());
                DeliverPublishBatch(
                    authoritativeSnapshot,
                    notifications);
            });
        }
        finally
        {
            bool shouldSchedule;
            lock (_publishGate)
            {
                if (_publishDisposed)
                {
                    _pendingPublishSnapshot = null;
                    _pendingPublishNotifications.Clear();
                    _publishScheduled = false;
                    shouldSchedule = false;
                }
                else
                {
                    shouldSchedule = _pendingPublishSnapshot is not null;
                    if (!shouldSchedule)
                        _publishScheduled = false;
                }
            }

            if (shouldSchedule)
                PostPublishDrain();
        }
    }

    private void DebounceSnapshot(ChatDataSnapshot snapshot)
    {
        if (snapshot.Threads.Length > 0 || snapshot.AvailableModels.Length > 0)
            _persistence.DebounceSnapshot(snapshot);
    }

    private void DeliverSnapshot(ChatDataSnapshot snapshot)
    {
        Deliver(
            () =>
            {
                var failure = InvokeChangedSubscribers(snapshot);
                try
                {
                    DebounceSnapshot(snapshot);
                }
                catch (Exception ex)
                {
                    failure ??= ExceptionDispatchInfo.Capture(ex);
                }
                failure?.Throw();
            });
    }

    private void DeliverPublishBatch(
        ChatDataSnapshot snapshot,
        IReadOnlyList<ChatProviderNotification> notifications,
        bool publishSnapshot = true)
    {
        ExceptionDispatchInfo? failure = null;
        if (publishSnapshot)
        {
            failure = InvokeChangedSubscribers(snapshot);
            try
            {
                DebounceSnapshot(snapshot);
            }
            catch (Exception ex)
            {
                failure ??= ExceptionDispatchInfo.Capture(ex);
            }
        }

        foreach (var notification in notifications)
        {
            if (IsPublishDisposed())
                break;
            var notificationFailure =
                InvokeNotificationSubscribers(notification);
            failure ??= notificationFailure;
        }

        failure?.Throw();
    }

    private ExceptionDispatchInfo? InvokeChangedSubscribers(
        ChatDataSnapshot snapshot)
    {
        var handlers = Changed;
        if (handlers is null)
            return null;
        var args = new ChatDataChangedEventArgs(snapshot);
        foreach (EventHandler<ChatDataChangedEventArgs> handler in
                 handlers.GetInvocationList())
        {
            if (IsPublishDisposed())
                break;
            try
            {
                handler(this, args);
            }
            catch (Exception ex)
            {
                return ExceptionDispatchInfo.Capture(ex);
            }
        }
        return null;
    }

    private ExceptionDispatchInfo? InvokeNotificationSubscribers(
        ChatProviderNotification notification)
    {
        var handlers = NotificationRequested;
        if (handlers is null)
            return null;
        var args = new ChatProviderNotificationEventArgs(notification);
        foreach (EventHandler<ChatProviderNotificationEventArgs> handler in
                 handlers.GetInvocationList())
        {
            if (IsPublishDisposed())
                break;
            try
            {
                handler(this, args);
            }
            catch (Exception ex)
            {
                return ExceptionDispatchInfo.Capture(ex);
            }
        }
        return null;
    }

    private bool IsPublishDisposed()
    {
        lock (_publishGate)
            return _publishDisposed;
    }

    private void DeliverNotification(ChatProviderNotification notification) =>
        Deliver(
            () => InvokeNotificationSubscribers(notification)?.Throw());

    private void QueueFencedDelivery(Action callback)
    {
        if (_post is null)
        {
            Deliver(callback);
            return;
        }

        TryPostFenced(() => Deliver(callback));
    }

    private bool TryPostFenced(Action callback)
    {
        if (!TryBeginDelivery(out var threadId))
            return false;

        try
        {
            _post!(callback);
            return true;
        }
        finally
        {
            EndDelivery(threadId);
        }
    }

    private void Deliver(Action callback)
    {
        if (!TryBeginDelivery(out var threadId))
            return;

        try
        {
            callback();
        }
        finally
        {
            EndDelivery(threadId);
        }
    }

    private bool TryBeginDelivery(out int threadId)
    {
        threadId = Environment.CurrentManagedThreadId;
        lock (_publishGate)
        {
            if (_publishDisposed)
                return false;
            _activeDeliveries++;
            _deliveryDepthByThread[threadId] =
                _deliveryDepthByThread.GetValueOrDefault(threadId) + 1;
            return true;
        }
    }

    private void EndDelivery(int threadId)
    {
        lock (_publishGate)
        {
            _activeDeliveries--;
            var depth = _deliveryDepthByThread[threadId] - 1;
            if (depth == 0)
                _deliveryDepthByThread.Remove(threadId);
            else
                _deliveryDepthByThread[threadId] = depth;
            Monitor.PulseAll(_publishGate);
        }
    }

    private bool IsDeliveringOnCurrentThread()
    {
        lock (_publishGate)
            return _deliveryDepthByThread.ContainsKey(Environment.CurrentManagedThreadId);
    }

    private void WaitForInFlightDeliveries()
    {
        lock (_publishGate)
        {
            var threadId = Environment.CurrentManagedThreadId;
            var ownCallbackDepth = _deliveryDepthByThread.GetValueOrDefault(threadId);
            while (_activeDeliveries > ownCallbackDepth)
            {
                Monitor.Wait(_publishGate);
                ownCallbackDepth = _deliveryDepthByThread.GetValueOrDefault(threadId);
            }
        }
    }

    // ── Last-chat-state cache ──────────────────────────────────────────
    // Persists the last-known thread title, model, and available models so
    // the UI can show them while reconnecting instead of generic placeholders.

    internal sealed class LastChatState
    {
        public string? DefaultThreadId { get; set; }
        public string? ThreadTitle { get; set; }
        public string? Model { get; set; }
        public string? ModelProvider { get; set; }
        public string[]? AvailableModels { get; set; }
    }

    internal static LastChatState? LoadLastChatState(string? pathOverride = null) =>
        ChatStatePersistence.LoadLastChatState(pathOverride);

    private void RaiseNotification(ChatProviderNotification notification)
    {
        if (_post is null)
        {
            DeliverNotification(notification);
            return;
        }

        lock (_publishGate)
        {
            if (_publishDisposed)
                return;
            if (_pendingPublishSnapshot is not null)
            {
                _pendingPublishNotifications.Add(notification);
                return;
            }
        }
        QueueFencedDelivery(() =>
            InvokeNotificationSubscribers(notification)?.Throw());
    }

}

/// <summary>A quick-chat create may have committed; reconcile it from the roster before creating another.</summary>
internal sealed class QuickChatCreationUncertainException(
    IReadOnlySet<string> knownSessionKeys, SessionCreateRequest request,
    DateTimeOffset attemptStartedAt, DateTimeOffset attemptEndedAt)
    : InvalidOperationException("The Gateway may have created the quick chat before the request failed.")
{
    internal IReadOnlySet<string> KnownSessionKeys { get; } = knownSessionKeys;
    /// <summary>The request as sent; its idempotency key is null when the Gateway did not receive one.</summary>
    internal SessionCreateRequest Request { get; } = request;
    /// <summary>The parent the request sent; null for a root create.</summary>
    internal string? ParentSessionKey => Request.ParentSessionKey;
    internal DateTimeOffset AttemptStartedAt { get; } = attemptStartedAt;
    internal DateTimeOffset AttemptEndedAt { get; } = attemptEndedAt;
}
