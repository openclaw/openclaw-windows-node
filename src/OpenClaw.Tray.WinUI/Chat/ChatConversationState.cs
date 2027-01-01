using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClawTray.Services;

namespace OpenClawTray.Chat;

/// <summary>
/// Single lock root for atomic conversation, queue, reset, connection, and
/// history commit state. All exposed operations are closed domain transitions.
/// </summary>
internal sealed class ChatConversationState
{
    private static readonly TimeSpan LocalEchoSuppressionWindow = TimeSpan.FromSeconds(30);
    private readonly object _gate = new();
    private readonly ChatApprovalState _approval = new();
    private readonly ChatHistoryState _history = new();
    private readonly ChatPresentationState _presentation;
    private readonly ChatQueueState _queue = new();
    private readonly ChatLifecycleState _lifecycle = new();
    private readonly ChatResetState _reset = new();
    private readonly Dictionary<string, ChatTimelineState> _timelines = new();
    private readonly Dictionary<string, Dictionary<string, ChatEntryMetadata>> _entryMeta = new();
    private ConnectionStatus _status;
    private bool _disposed;

    internal ChatConversationState(
        ConnectionStatus status,
        OpenClawChatDataProvider.LastChatState? lastChatState,
        ModelsListInfo? seedModels)
    {
        _status = status;
        _presentation = new ChatPresentationState(lastChatState, seedModels);
        _reset.IsRunRetired = runId => _lifecycle.IsRetiredCancelledRun(runId);
    }

    internal bool IsResponseSuppressed
    {
        get
        {
            lock (_gate)
                return _lifecycle.IsResponseSuppressed;
        }
    }

    internal bool IsDisposed
    {
        get
        {
            lock (_gate)
                return _disposed;
        }
    }

    internal ConnectionStatus Status
    {
        get
        {
            lock (_gate)
                return _status;
        }
    }

    internal long HistoryGeneration
    {
        get
        {
            lock (_gate)
                return _history.ConnectionGeneration;
        }
    }

    internal OpenClawChatDataProvider.LastChatState? CachedLastChatState
    {
        get
        {
            lock (_gate)
                return _presentation.CachedLastChatState;
        }
    }

    internal ChatDataSnapshot Load(
        SessionInfo[] sessions,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _presentation.ReplaceSessions(
                sessions,
                receivedFromGateway: false);
            EnsureTimelinesForSessionsLocked();
            _presentation.RememberLastSessionState(context);
            return BuildSnapshotLocked(context);
        }
    }

    internal IReadOnlyDictionary<string, ChatEntryMetadata> GetEntryMetadata(string threadId)
    {
        lock (_gate)
        {
            return _entryMeta.TryGetValue(threadId, out var metadata)
                ? new Dictionary<string, ChatEntryMetadata>(metadata)
                : new Dictionary<string, ChatEntryMetadata>();
        }
    }

    internal OpenClawChatDataProvider.LastChatState? RememberSelectedThread(string threadId)
    {
        lock (_gate)
        {
            if (_disposed)
                return null;
            return _presentation.RememberSelectedThread(threadId);
        }
    }

    internal ChatDataSnapshot Snapshot(ChatProjectionContext context)
    {
        lock (_gate)
            return BuildSnapshotLocked(context);
    }

    internal string? ResolveDefaultThreadId(ChatProjectionContext context)
    {
        lock (_gate)
        {
            return ChatSnapshotProjector.ResolveDefaultThreadId(
                CaptureProjectionInputLocked(context));
        }
    }

    internal (string CacheKey, long ResetGeneration) ResolveMetadataKey(string threadId)
    {
        lock (_gate)
        {
            var key = _history.ResolveSessionId(threadId) ?? threadId;
            return (key, GetResetVersionLocked(threadId));
        }
    }

    internal long GetResetGeneration(string threadId)
    {
        lock (_gate)
            return GetResetVersionLocked(threadId);
    }

    internal string? GetSessionId(string threadId)
    {
        lock (_gate)
            return _history.ResolveSessionId(threadId);
    }

    internal bool IsToolOutputCurrent(ChatToolOutputRequest request, ChatHistoryCommitToken token, bool? resultIsError = null)
    {
        lock (_gate)
        {
            if (_status != ConnectionStatus.Connected ||
                !_history.HasCurrentHistory(request.SessionKey) ||
                !_history.IsCurrent(token, GetResetVersionLocked(request.SessionKey), _disposed) ||
                GetResetVersionLocked(request.SessionKey) != request.TimelineGeneration ||
                _history.Revision(request.SessionKey) != request.HistoryRevision ||
                _history.ResolveSessionId(request.SessionKey) != request.SessionId ||
                !_timelines.TryGetValue(request.SessionKey, out var timeline))
                return false;
            var entry = timeline.Entries.FirstOrDefault(entry => entry.Id == request.EntryId);
            return entry is { Kind: ChatTimelineItemKind.ToolCall, ToolResult: ChatToolCallStatus.Success or ChatToolCallStatus.Error } &&
                (entry.ToolCallId == request.ToolCallId || entry.ToolCorrelationIds?.Contains(request.ToolCallId) == true) &&
                entry.ToolRunId == request.RunId &&
                (!resultIsError.HasValue || (entry.ToolResult == ChatToolCallStatus.Error) == resultIsError.Value) &&
                entry.ToolResultReference is { IsTruncated: true } reference &&
                reference.MessageId == request.ResultMessageId && reference.SessionId == request.SessionId &&
                reference.CallId == request.ToolCallId;
        }
    }

    internal ChatHistoryCommitToken CaptureHistoryToken(string threadId)
    {
        lock (_gate)
        {
            return _history.CreateCommitToken(
                threadId,
                GetResetVersionLocked(threadId));
        }
    }

    internal ChatHistoryReplacementTransition? BeginHistoryReplacement(
        string threadId,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            if (_disposed)
                return null;

            var token = _history.BeginReplacement(
                threadId,
                GetResetVersionLocked(threadId));
            ClearReplacedTranscriptLocked(threadId);
            _reset.CompleteRemoteBackfill(threadId);
            return new(BuildSnapshotLocked(context), token);
        }
    }

    private void ClearReplacedTranscriptLocked(string threadId)
    {
        _timelines[threadId] = ChatTimelineState.Initial();
        _entryMeta.Remove(threadId);
    }

    private bool ApplyPhysicalSessionReplacementLocked(string threadId, string previousSessionId, string replacementSessionId)
    {
        var prior = GetOrCreateTimelineLocked(threadId);
        var priorMetadata = _entryMeta.GetValueOrDefault(threadId);
        ClearReplacedTranscriptLocked(threadId);
        _reset.CompleteRemoteBackfill(threadId);
        var oldRunActive = _lifecycle.ActiveRunSessionId(threadId) == previousSessionId;
        if (oldRunActive && _lifecycle.TryGetActiveRun(threadId, out var runId) && runId is not null)
        {
            _lifecycle.RemoveActiveRun(threadId);
            _lifecycle.RetireResetRun(runId);
            _reset.CompleteRun(threadId, runId);
            _queue.RemoveRunMappingByRunId(threadId, runId);
        }
        bool BelongsToReplacement(ChatTimelineItem entry) =>
            priorMetadata?.GetValueOrDefault(entry.Id)?.TranscriptSessionId == replacementSessionId;
        var queueSending = _queue.TryGetSingleSendingMessage(threadId, out var sending);
        var lastUser = prior.Entries.FindLast(entry => entry.Kind == ChatTimelineItemKind.User);
        var activeBoundary = prior.Entries.FindLast(entry => entry.Kind == ChatTimelineItemKind.User || entry.StartsTurn);
        var carriedObservedPrompt = prior.TurnActive && activeBoundary is not null && BelongsToReplacement(activeBoundary);
        var entries = prior.Entries.FindAll(entry => BelongsToReplacement(entry) ||
            entry.Kind == ChatTimelineItemKind.User &&
            priorMetadata?.GetValueOrDefault(entry.Id) is { LocalQueuedMessageId: { } id } metadata &&
            !HasGatewayIdentity(metadata) && (id == sending?.Id ||
                (!oldRunActive && prior.TurnActive && entry == lastUser && _queue.IsAwaitingLocalEcho(threadId, id))));
        if (queueSending || !entries.IsEmpty)
        {
            var keepTurn = carriedObservedPrompt || prior.TurnActive &&
                (queueSending || lastUser is not null && lastUser == activeBoundary && entries.Contains(lastUser));
            _timelines[threadId] = _timelines[threadId] with
            {
                Entries = entries,
                NextId = prior.NextId,
                LocalNonces = prior.LocalNonces,
                TurnActive = keepTurn,
                TurnGeneration = prior.TurnGeneration,
                TurnStartedAt = keepTurn ? prior.TurnStartedAt : null,
                ActiveAssistantId = keepTurn && entries.Any(entry => entry.Id == prior.ActiveAssistantId)
                    ? prior.ActiveAssistantId : null,
                ReconcilableAssistantId = keepTurn && entries.Any(entry => entry.Id == prior.ReconcilableAssistantId)
                    ? prior.ReconcilableAssistantId : null,
            };
            foreach (var entry in entries)
                GetOrCreateThreadMetaLocked(threadId)[entry.Id] = priorMetadata![entry.Id];
        }
        ClearLocallyInitiatedIfIdleLocked(threadId);
        return carriedObservedPrompt;
    }

    internal bool TryBeginHistory(
        string threadId,
        bool force,
        ChatHistoryCommitToken? expectedToken,
        out ChatHistoryCommitToken token,
        out string? model,
        out Task? generationActivation)
    {
        lock (_gate)
        {
            var canBegin = _history.TryBegin(
                threadId,
                force,
                expectedToken,
                GetResetVersionLocked(threadId),
                _status,
                _disposed,
                out token,
                out generationActivation);
            model = _presentation.ModelForThread(threadId);
            return canBegin;
        }
    }

    internal bool IsHistoryRequestCurrent(ChatHistoryCommitToken token)
    {
        lock (_gate)
            return _history.IsCurrent(
                token,
                GetResetVersionLocked(token.ThreadId),
                _disposed);
    }

    internal bool IsHistoryResponseCurrent(ChatHistoryCommitToken token, string? sessionId)
    {
        lock (_gate)
            return IsHistoryResponseCurrentLocked(token, sessionId);
    }

    private bool IsHistoryResponseCurrentLocked(ChatHistoryCommitToken token, string? sessionId) =>
        _history.IsCurrent(token, GetResetVersionLocked(token.ThreadId), _disposed) &&
        (PendingPromptSessionIdLocked(token.ThreadId) is not { } pending || pending == sessionId) &&
        (sessionId is null || _history.ResolveSessionId(token.ThreadId) is not { } current || current == sessionId);

    private string? PendingPromptSessionIdLocked(string threadId)
    {
        if (_timelines.GetValueOrDefault(threadId) is { TurnActive: true } timeline &&
            timeline.Entries.FindLast(entry => entry.Kind == ChatTimelineItemKind.User || entry.StartsTurn) is { } prompt &&
            _entryMeta.GetValueOrDefault(threadId)?.GetValueOrDefault(prompt.Id)?.TranscriptSessionId is { } sessionId &&
            sessionId != _history.ResolveSessionId(threadId))
            return sessionId;
        return null;
    }

    internal bool CanRetryHistory(
        ChatHistoryCommitToken token,
        bool authoritative)
    {
        lock (_gate)
            return _history.CanRetry(
                token,
                GetResetVersionLocked(token.ThreadId),
                _status,
                authoritative,
                _disposed);
    }

    internal bool CommitHistory(
        ChatHistoryCommitToken token,
        ChatHistoryRebuildPlan plan,
        DateTimeOffset requestStartedAt,
        bool authoritative,
        ChatHistoryRunLease? runLease = null)
    {
        lock (_gate)
        {
            if (!_history.IsCurrent(
                    token,
                    GetResetVersionLocked(token.ThreadId),
                    _disposed))
            {
                return false;
            }
            if (plan.OlderPage is { } older &&
                (_history.OlderPage(token.ThreadId) != older || plan.SessionId != older.SessionId))
                return false;
            var currentSessionId = _history.ResolveSessionId(token.ThreadId);
            // A transcript can arrive before the roster. Until it acknowledges the new
            // incarnation, neither an old read nor an early new read may replace its turn.
            if (currentSessionId is not null && PendingPromptSessionIdLocked(token.ThreadId) is not null)
                return false;
            var differentIncarnation = currentSessionId is not null && plan.SessionId is not null && currentSessionId != plan.SessionId;
            if (differentIncarnation && token.SessionId != currentSessionId)
                return false;
            if (runLease is not null && (currentSessionId != runLease.SessionId ||
                runLease.TranscriptTurnGeneration is not null && (plan.SessionId is not null || runLease.RunId is not null) &&
                plan.SessionId != runLease.SessionId))
                return false;

            var prior = differentIncarnation ? ChatTimelineState.Initial() : GetOrCreateTimelineLocked(token.ThreadId);
            var priorMetadata = !differentIncarnation && _entryMeta.TryGetValue(
                token.ThreadId,
                out var metadata)
                ? metadata
                : new Dictionary<string, ChatEntryMetadata>();
            var merged = plan.OlderPage is not null
                ? ChatHistoryState.PrependOlderPage(plan, prior, priorMetadata)
                : ChatHistoryState.MergeWithLiveEntries(
                plan,
                prior,
                priorMetadata,
                requestStartedAt,
                authoritative);
            _timelines[token.ThreadId] = merged.Timeline;
            _entryMeta[token.ThreadId] = merged.Metadata;
            _history.MarkCommitted(token, plan.SessionId, plan.OlderCursor, plan.OlderPage is not null, plan.OlderMessageId);
            return true;
        }
    }

    internal (ChatHistoryCommitToken Token, ChatHistoryPageRequest Page)? CaptureOlderHistory(string threadId)
    {
        lock (_gate)
            return _disposed || _status != ConnectionStatus.Connected || _history.OlderPage(threadId) is not { } page
                ? null : (_history.CreateCommitToken(threadId, GetResetVersionLocked(threadId)), page);
    }

    internal ChatDataSnapshot? SnapshotIfHistoryTokenCurrent(
        ChatHistoryCommitToken token,
        ChatProjectionContext context,
        string? sessionId = null)
    {
        lock (_gate)
            return IsHistoryResponseCurrentLocked(token, sessionId) ? BuildSnapshotLocked(context) : null;
    }

    internal ChatHistoryRunLease? CaptureHistoryRun(string threadId)
    {
        lock (_gate)
            return !_disposed && _status == ConnectionStatus.Connected
                ? CaptureHistoryRunLocked(threadId, allowUnidentifiedTurn: true) : null;
    }

    private ChatHistoryRunLease? CaptureHistoryRunLocked(string threadId, bool allowUnidentifiedTurn = false)
    {
        if (_history.ResolveSessionId(threadId) is not { Length: > 0 } sessionId ||
            PendingPromptSessionIdLocked(threadId) is not null)
            return null;
        if (_lifecycle.TryGetActiveRun(threadId, out var activeRunId))
            return activeRunId is not null && _lifecycle.ActiveRunSessionId(threadId) == sessionId
                ? new(activeRunId, sessionId, _lifecycle.LifecycleStartSequence) : null;

        // A read begun before the assistant row arrives can establish its durable identity,
        // but it can only complete the turn captured before that read.
        if (_queue.IsLocallyInitiated(threadId) || _queue.HasSendingMessages(threadId) ||
            _lifecycle.HasPendingAbort(threadId) || _lifecycle.IsThreadSuppressed(threadId) ||
            _reset.IsAwaitingUserMessage(threadId) ||
            !_timelines.TryGetValue(threadId, out var timeline) || !timeline.TurnActive ||
            !_entryMeta.TryGetValue(threadId, out var metadata))
            return null;

        if (timeline.Entries.LastOrDefault(entry => entry.Kind == ChatTimelineItemKind.User || entry.StartsTurn) is not { } boundary ||
            metadata.GetValueOrDefault(boundary.Id) is not { OpenClawSeq: { } userSeq } prompt)
            return null;

        string? runId = null;
        if (timeline.Entries.LastOrDefault(entry => entry.Kind is ChatTimelineItemKind.User or ChatTimelineItemKind.Assistant
                || entry.StartsTurn) is { Kind: ChatTimelineItemKind.Assistant, IsBackgroundFinal: false } reply &&
            metadata.GetValueOrDefault(reply.Id) is { TranscriptRunId: { Length: > 0 } savedRun, OpenClawSeq: { } replySeq } saved &&
            saved.TranscriptSessionId == sessionId && replySeq > userSeq && !_lifecycle.IsTerminalRun(threadId, savedRun))
            runId = savedRun;
        return runId is not null || allowUnidentifiedTurn
            ? new(runId, sessionId, StartSequence: null, TranscriptTurnGeneration: timeline.TurnGeneration,
                TranscriptBoundarySequence: userSeq, TranscriptBoundaryMessageId: prompt.GatewayMessageId) : null;
    }

    internal bool CanRefreshInvalidatedTranscript(string threadId, string? sessionId)
    {
        lock (_gate)
            return !_disposed && _status == ConnectionStatus.Connected &&
                (sessionId is null || _history.ResolveSessionId(threadId) == sessionId) &&
                (_history.HasCurrentHistory(threadId) || _timelines.GetValueOrDefault(threadId)?.TurnActive == true);
    }

    internal bool CanRecoverIdleSavedReply(ChatMessageInfo message)
    {
        lock (_gate)
            return !_disposed && _status == ConnectionStatus.Connected &&
                SavedReplyRunId(message) is { } runId &&
                CaptureHistoryRunLocked(message.SessionKey) is { } lease &&
                lease.SessionId == message.TranscriptSessionId && lease.RunId == runId;
    }

    private static string? SavedReplyRunId(ChatMessageInfo message) =>
        !message.IsTranscriptSnapshot || message.PersistedRunId is { } saved &&
            message.RunId is { } envelope && envelope != saved
            ? null : message.PersistedRunId ?? message.RunId;

    internal string[] HistoryRecoveryCandidates(SessionInfo[] sessions)
    {
        lock (_gate)
            return _disposed || _status != ConnectionStatus.Connected ? [] : sessions
                .Where(session => session.HasActiveRun == false &&
                    session.Status is "done" or "failed" or "timeout" or "killed" &&
                    session.Key is { } key && session.SessionId is { Length: > 0 } sessionId &&
                    CaptureHistoryRunLocked(key) is { } lease && lease.SessionId == sessionId && lease.RunId == session.LastRunId)
                .Select(session => session.Key!).ToArray();
    }

    internal long? CaptureLegacyHistoryQueueRevision(ChatHistoryCommitToken token, ChatHistoryRunLease lease, string runId)
    {
        lock (_gate)
            return _history.IsCurrent(token, GetResetVersionLocked(token.ThreadId), _disposed) &&
                MatchesTranscriptHistoryRunLocked(token.ThreadId, lease, runId)
                ? _history.Revision(token.ThreadId) : null;
    }

    private bool MatchesTranscriptHistoryRunLocked(string threadId, ChatHistoryRunLease lease, string runId) =>
        CaptureHistoryRunLocked(threadId) is { } current &&
        current == (lease with { RunId = runId,
            TranscriptBoundaryMessageId = lease.TranscriptBoundaryMessageId ?? current.TranscriptBoundaryMessageId });

    internal ChatAssistantTransition? ReconcileHistoryRun(
        ChatHistoryCommitToken token, ChatHistoryRunLease lease, string? sessionId,
        ChatMessageInfo terminal, ChatProjectionContext context, bool hasNoQueuedInputs = false,
        long? terminalHistoryRevision = null)
    {
        lock (_gate)
        {
            var threadId = token.ThreadId;
            if (!_history.IsCurrent(token, GetResetVersionLocked(threadId), _disposed) ||
                terminalHistoryRevision is { } revision && _history.Revision(threadId) != revision ||
                PendingPromptSessionIdLocked(threadId) is not null ||
                sessionId != lease.SessionId || _history.ResolveSessionId(threadId) != lease.SessionId ||
                terminal.SessionKey != threadId || terminal.RunId is not { Length: > 0 } terminalRunId ||
                lease.RunId is not null && terminalRunId != lease.RunId ||
                (lease.StartSequence is { } start
                    ? !_lifecycle.TryGetActiveRun(threadId, out var activeRun) || activeRun != lease.RunId ||
                      _lifecycle.HasRunStartedAfter(threadId, terminalRunId, start)
                    : !hasNoQueuedInputs || !MatchesTranscriptHistoryRunLocked(threadId, lease, terminalRunId)))
                return null;
            return ApplyAssistant(terminal, "", context, CurrentRuntimeGenerationLocked(threadId));
        }
    }

    internal bool MarkHistoryFailed(ChatHistoryCommitToken token)
    {
        lock (_gate)
        {
            if (!_history.IsCurrent(
                    token,
                    GetResetVersionLocked(token.ThreadId),
                    _disposed))
            {
                return false;
            }
            _history.MarkFailed(token.ThreadId);
            return true;
        }
    }

    /// <summary>Clears a terminal history failure before a user retry; returns the snapshot to publish when it changed.</summary>
    internal ChatDataSnapshot? ClearHistoryFailure(string threadId, ChatProjectionContext context)
    {
        lock (_gate)
            return !_disposed && _history.ClearFailed(threadId)
                ? BuildSnapshotLocked(context)
                : null;
    }

    /// <summary>
    /// Adopts a run that <c>chat.history</c> reported still streaming, so a
    /// session opened mid-run shows its working state. Refuses when the token
    /// is stale or this client already tracks a run, turn, abort, or reset for
    /// the thread; live events then remain authoritative.
    /// </summary>
    internal ChatDataSnapshot? TryAdoptInFlightRun(
        ChatHistoryCommitToken token,
        string runId,
        long? startedAtMs,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            var threadId = token.ThreadId;
            if (string.IsNullOrWhiteSpace(runId) ||
                !_history.IsCurrent(token, GetResetVersionLocked(threadId), _disposed) ||
                _lifecycle.HasActiveRun(threadId) ||
                _lifecycle.IsTerminalRun(threadId, runId) ||
                _lifecycle.IsCancelledRun(runId) ||
                _lifecycle.IsThreadSuppressed(threadId) ||
                _lifecycle.HasPendingAbort(threadId) ||
                _reset.IsAwaitingUserMessage(threadId) ||
                GetOrCreateTimelineLocked(threadId).TurnActive)
            {
                return null;
            }

            _lifecycle.StartRun(threadId, runId, _history.ResolveSessionId(threadId), startedAtMs ?? 0);
            ApplyEventLocked(threadId, new ChatThinkingEvent("", runId), BuildLiveMetaLocked(threadId, startedAtMs));
            if (startedAtMs is > 0 and <= 253402300799999)
            {
                _timelines[threadId] = _timelines[threadId] with
                {
                    TurnStartedAt = DateTimeOffset.FromUnixTimeMilliseconds(startedAtMs.Value),
                };
            }
            return BuildSnapshotLocked(context);
        }
    }

    /// <summary>
    /// Shows the in-flight run's buffered answer text after its progress
    /// replay, unless the run ended or live streaming already started.
    /// </summary>
    internal ChatDataSnapshot? TryApplyInFlightText(
        string threadId,
        string runId,
        string text,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            if (_disposed || string.IsNullOrWhiteSpace(text) ||
                !_lifecycle.TryGetActiveRun(threadId, out var activeRunId) ||
                !string.Equals(activeRunId, runId, StringComparison.Ordinal) ||
                GetOrCreateTimelineLocked(threadId) is not { TurnActive: true, ActiveAssistantId: null })
            {
                return null;
            }
            ApplyEventLocked(
                threadId,
                ChatContentFormatting.TruncateChatEvent(new ChatMessageEvent(
                    text,
                    ReconcilePrevious: true,
                    IsStreaming: true,
                    Presentation: new ChatMessagePresentation(RunId: runId))),
                BuildLiveMetaLocked(threadId));
            return BuildSnapshotLocked(context);
        }
    }

    internal ChatStatusTransition ApplyStatus(
        ConnectionStatus status,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return new(
                    BuildSnapshotLocked(context),
                    false,
                    false,
                    [],
                    _history.ConnectionGeneration);
            }

            var reconnected = status == ConnectionStatus.Connected &&
                              _status != ConnectionStatus.Connected;
            var disconnected = status != ConnectionStatus.Connected &&
                               _status == ConnectionStatus.Connected;
            _status = status;
            if (status != ConnectionStatus.Connected)
                _presentation.LeaveConnected();
            if (disconnected)
                _approval.Reset();

            string[] interruptedThreads = [];
            if (reconnected)
            {
                _history.AdvanceConnectionGeneration(clearLoaded: true);
                _queue.ClearForReconnect();
                _reset.ClearSubmittedEchoesForReconnect();
                _lifecycle.ClearForReconnect();
                _presentation.ResetKeylessDiagnostic();
                foreach (var threadId in _timelines.Keys.ToArray())
                {
                    _timelines[threadId] = ChatTimelineReducer.Apply(
                        _timelines[threadId],
                        new ChatToolReplayResetEvent());
                }
            }
            if (disconnected)
            {
                _history.AdvanceConnectionGeneration(clearLoaded: false);
                _reset.ClearSubmittedEchoesForReconnect();
                interruptedThreads = _timelines
                    .Where(pair => pair.Value.TurnActive)
                    .Select(pair => pair.Key)
                    .ToArray();
                _lifecycle.ClearActiveRuns(interruptedThreads);
            }
            return new(
                BuildSnapshotLocked(context),
                reconnected,
                disconnected,
                interruptedThreads,
                _history.ConnectionGeneration);
        }
    }

    internal void ClearToolReplayState()
    {
        lock (_gate)
        {
            foreach (var threadId in _timelines.Keys.ToArray())
            {
                _timelines[threadId] = ChatTimelineReducer.Apply(
                    _timelines[threadId],
                    new ChatToolReplayResetEvent());
            }
        }
    }

    internal ChatSessionsTransition ApplySessions(
        SessionInfo[] sessions,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            if (_disposed)
                return new(BuildSnapshotLocked(context), [], []);
            // A roster snapshot holds only rows the current connection listed (possibly none);
            // a job or tool event republish adds unlisted rows and must not count as a roster.
            _presentation.ReplaceSessions(
                sessions,
                receivedFromGateway: sessions.All(session => session.IsGatewayListed));
            var currentSessions = _presentation.SessionSnapshot();
            List<ChatHistoryCommitToken>? carriedPromptReads = null;
            foreach (var (threadId, previousSessionId, sessionId) in _history.SeedSessionIds(currentSessions))
                if (ApplyPhysicalSessionReplacementLocked(threadId, previousSessionId, sessionId))
                    (carriedPromptReads ??= []).Add(_history.CreateCommitToken(threadId, GetResetVersionLocked(threadId)));
            EnsureTimelinesForSessionsLocked();
            _presentation.RememberLastSessionState(context);
            return new(
                BuildSnapshotLocked(context),
                _status == ConnectionStatus.Connected
                    ? _queue.ThreadsWithMessages()
                    : [],
                carriedPromptReads?.ToArray() ?? []);
        }
    }

    internal ChatDataSnapshot? ApplyAuthoritativeSessionUsage(
        SessionUsageSnapshot usage,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            if (_disposed)
                return null;
            var changed = false;
            foreach (var session in usage.Sessions)
            {
                if (string.IsNullOrEmpty(session.Key))
                    continue;
                changed |= SnapshotLatestAssistantUsageLocked(
                    session,
                    _presentation.ResolveTimelineKey(session, _timelines),
                    authoritative: true,
                    snapshotTimestamp: usage.Timestamp);
            }
            return changed ? BuildSnapshotLocked(context) : null;
        }
    }

    internal ChatDataSnapshot ApplyModels(
        ModelsListInfo models,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            if (_disposed)
                return BuildSnapshotLocked(context);
            _presentation.ApplyModels(models);
            return BuildSnapshotLocked(context);
        }
    }

    internal ChatSessionOptionPatchLease BeginSessionOptionPatch(string threadId)
    {
        lock (_gate)
            return _presentation.BeginSessionOptionPatch(threadId);
    }

    internal void CompleteSessionOptionPatch(ChatSessionOptionPatchLease lease, Exception? error)
    {
        lock (_gate)
            _presentation.CompleteSessionOptionPatch(lease, error);
    }

    internal Task? GetPendingSessionOptionPatch(string threadId)
    {
        lock (_gate)
            return _presentation.GetPendingSessionOptionPatch(threadId);
    }

    internal bool TryBeginCommandCatalogFetch(out int epoch)
    {
        lock (_gate)
            return _presentation.TryBeginCommandCatalogFetch(_status, out epoch);
    }

    internal bool CompleteCommandCatalogFetch(int epoch, CommandCatalog catalog)
    {
        lock (_gate)
            return _presentation.CompleteCommandCatalogFetch(
                epoch,
                _status,
                catalog);
    }

    internal bool FailCommandCatalogFetch(int epoch)
    {
        lock (_gate)
            return _presentation.FailCommandCatalogFetch(epoch, _status);
    }

    internal ChatDataSnapshot? SnapshotCommandCatalogIfFresh(
        int epoch,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            return !_disposed &&
                   _presentation.IsCommandCatalogEpochCurrent(epoch)
                ? BuildSnapshotLocked(context)
                : null;
        }
    }

    internal ChatDisposeTransition DisposeState()
    {
        lock (_gate)
        {
            if (_disposed)
                return new(
                    _history.ConnectionGeneration,
                    IsFirstDispose: false);
            _disposed = true;
            _history.AdvanceConnectionGeneration(clearLoaded: false);
            _queue.ClearForDispose();
            _lifecycle.ClearForDispose();
            _reset.ClearSubmittedEchoesForReconnect();
            return new(
                _history.ConnectionGeneration,
                IsFirstDispose: true);
        }
    }

    internal bool TryRaiseKeylessDiagnostic()
    {
        lock (_gate)
            return _presentation.TryRaiseKeylessDiagnostic();
    }

    internal string? PendingPermissionId(string threadId)
    {
        lock (_gate)
            return GetOrCreateTimelineLocked(threadId).PendingPermission?.RequestId;
    }

    internal bool CanRespondToPermission(string threadId, string requestId, string action)
    {
        lock (_gate)
        {
            var pending = GetOrCreateTimelineLocked(threadId).PendingPermission;
            return pending is not null
                && string.Equals(pending.RequestId, requestId, StringComparison.Ordinal)
                && ChatPermissionActionKeys.NormalizeActions(pending.Actions)
                    .Contains(action, StringComparer.OrdinalIgnoreCase);
        }
    }

    internal void ActivateHistoryGeneration(long generation)
    {
        lock (_gate)
            _history.ActivateConnectionGeneration(generation, _disposed);
    }

    private bool SnapshotLatestAssistantUsageLocked(
        SessionInfo session,
        string threadId,
        bool authoritative,
        long? snapshotTimestamp = null)
    {
        if (string.IsNullOrEmpty(session.Key))
            return false;
        var usedTokens = session.TotalTokens;
        // Billing counters may omit cached context; only cached seeding may use this fallback.
        if (usedTokens <= 0 && !authoritative)
            usedTokens = session.InputTokens + session.OutputTokens;
        if (usedTokens <= 0 ||
            string.IsNullOrEmpty(threadId) ||
            !_timelines.TryGetValue(threadId, out var timeline))
        {
            return false;
        }
        for (var i = timeline.Entries.Count - 1; i >= 0; i--)
        {
            if (timeline.Entries[i].Kind != ChatTimelineItemKind.Assistant)
                continue;
            var metadata = GetOrCreateThreadMetaLocked(threadId);
            metadata.TryGetValue(timeline.Entries[i].Id, out var existing);
            if (authoritative && existing?.UsageSnapshotTimestamp is { } latest &&
                (snapshotTimestamp is null || snapshotTimestamp < latest))
                return false;
            if (!authoritative && existing?.UsageSnapshotIsAuthoritative == true)
                return false;
            if (!authoritative &&
                existing?.UsageContributionTokens is > 0)
            {
                var contributionContextTokens = session.ContextTokens > 0
                    ? session.ContextTokens
                    : existing.ContextTokens;
                if (existing.ContextTokens == contributionContextTokens)
                    return false;
                metadata[timeline.Entries[i].Id] = existing with
                {
                    ContextTokens = contributionContextTokens,
                    ContextPercent = null,
                };
                return true;
            }
            var usageSnapshot = authoritative
                ? usedTokens
                : Math.Max(usedTokens, existing?.ResponseTokens ?? 0);
            var usageTokens = ToIntIfPositive(usageSnapshot);
            var contextTokens = session.ContextTokens > 0
                ? session.ContextTokens
                : existing?.ContextTokens;
            var contextPercent = existing?.ContextPercent;
            if (authoritative ||
                existing?.ResponseTokens != usageTokens ||
                existing?.ContextTokens != contextTokens)
            {
                contextPercent = null;
            }
            var usageContributionTokens = existing?.UsageContributionTokens;
            var measurementTimestamp = authoritative
                ? snapshotTimestamp
                : existing?.ResponseTokens == usageTokens ? existing?.UsageMeasurementTimestamp : null;
            if (existing is not null &&
                existing.ResponseTokens == usageTokens &&
                existing.ContextTokens == contextTokens &&
                existing.ContextPercent == contextPercent &&
                existing.UsageContributionTokens == usageContributionTokens &&
                existing.UsageMeasurementTimestamp == measurementTimestamp &&
                existing.UsageSnapshotTimestamp == (snapshotTimestamp ?? existing.UsageSnapshotTimestamp) &&
                existing.UsageSnapshotIsAuthoritative == (authoritative || existing.UsageSnapshotIsAuthoritative))
            {
                return false;
            }
            metadata[timeline.Entries[i].Id] =
                (existing ?? BuildLiveMetaLocked(threadId)) with
            {
                InputTokens = ToIntIfPositive(session.InputTokens),
                OutputTokens = ToIntIfPositive(session.OutputTokens),
                ResponseTokens = usageTokens,
                ContextTokens = contextTokens,
                ContextPercent = contextPercent,
                UsageContributionTokens = usageContributionTokens,
                UsageMeasurementTimestamp = measurementTimestamp,
                UsageSnapshotTimestamp = snapshotTimestamp ?? existing?.UsageSnapshotTimestamp,
                UsageSnapshotIsAuthoritative = authoritative || existing?.UsageSnapshotIsAuthoritative == true,
            };
            return true;
        }
        return false;
    }

    private static int? ToIntIfPositive(long value) =>
        value > 0 && value <= int.MaxValue ? (int)value : null;

    internal static bool ShouldPreserveLiveEntryDuringAuthoritativeReload(
        ChatEntryMetadata? metadata,
        int maxHistorySequence,
        DateTimeOffset requestStartedAt) =>
        ChatHistoryState.ShouldPreserveLiveEntryDuringAuthoritativeReload(
            metadata,
            maxHistorySequence,
            requestStartedAt);

    internal ChatQueuedAdmission? AdmitMessage(
        string threadId,
        string text,
        string displayText,
        string nonce,
        IReadOnlyList<ChatAttachment>? attachments,
        DateTimeOffset createdAt,
        ChatProjectionContext context,
        string? timelineText = null,
        IReadOnlyList<ChatAttachmentPresentation>? attachmentPresentations = null,
        string attachmentCorrelationSignature = "",
        string? gatewayIdempotencyKey = null,
        bool requireImmediateDispatch = false,
        string? expectedSessionId = null,
        bool validateSessionIdentity = false)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var currentSessionId = _history.ResolveSessionId(threadId);
            foreach (var staleRequest in _queue.FindUncertainDirectRequests(threadId))
            {
                if (staleRequest.AdmissionUncertainSessionId is { } uncertainSessionId &&
                    currentSessionId is { } resolvedSessionId &&
                    !string.Equals(
                        uncertainSessionId,
                        resolvedSessionId,
                        StringComparison.Ordinal))
                {
                    RemoveStaleUncertainRequestLocked(threadId, staleRequest.Id);
                }
            }

            // A null expectation means the caller captured the thread before its Gateway identity
            // was observed (or after a reset cleared it). A just-materialized session gets that
            // identity from a sessions.list that can land before admission; only a known identity
            // that changed means the target moved.
            if (validateSessionIdentity &&
                expectedSessionId is not null &&
                !string.Equals(
                    currentSessionId,
                    expectedSessionId,
                    StringComparison.Ordinal))
            {
                return null;
            }

            var uncertainRequest = _queue.FindUncertainDirectRequest(
                threadId,
                gatewayIdempotencyKey);
            if (uncertainRequest is not null)
            {
                if (!requireImmediateDispatch ||
                    !MatchesUncertainDraftPayload(uncertainRequest, text, attachments) ||
                    !string.Equals(
                        uncertainRequest.GatewayIdempotencyKey,
                        gatewayIdempotencyKey,
                        StringComparison.Ordinal))
                {
                    return null;
                }

                if (string.IsNullOrWhiteSpace(
                        uncertainRequest.AdmissionUncertainSessionId) ||
                    string.IsNullOrWhiteSpace(currentSessionId))
                {
                    return null;
                }

                var timeline = GetOrCreateTimelineLocked(threadId);
                var retryTurnGeneration = uncertainRequest.AdmissionUncertainTurnGeneration
                    ?? timeline.TurnGeneration;
                if (!timeline.TurnActive)
                {
                    timeline = ChatTimelineReducer.BeginLocalUserTurn(
                        timeline,
                        DateTimeOffset.UtcNow);
                    _timelines[threadId] = timeline;
                    retryTurnGeneration = timeline.TurnGeneration;
                }

                var retryRequest = uncertainRequest with
                {
                    AdmissionUncertainTurnGeneration = retryTurnGeneration,
                };
                _queue.AddRequest(retryRequest);
                var retry = _queue.StartDirect(
                    retryRequest,
                    _history.ResolveSessionId(threadId),
                    _history.ConnectionGeneration,
                    GetResetVersionLocked(threadId),
                    _reset.LifecycleStartSequence,
                    _lifecycle.LifecycleStartSequence) with
                {
                    StartedTurnGeneration = retryTurnGeneration,
                };
                RegisterResetSubmissionLocked(retry);
                return new(
                    uncertainRequest.Id,
                    Queued: false,
                    retry,
                    BuildSnapshotLocked(context),
                    CurrentRuntimeGenerationLocked(threadId));
            }

            if (requireImmediateDispatch && !CanSendDirectlyLocked(threadId))
                return null;

            var messageId = _queue.NextMessageId();
            if (CanClearAssistantFallbackPromotionLocked(threadId))
                _queue.ClearAssistantFallbackPromotion(threadId);

            _lifecycle.ClearThreadSuppression(threadId);
            _lifecycle.TakePendingAbortCount(threadId);
            var request = new ChatQueuedSendRequest(
                messageId,
                Guid.NewGuid().ToString(),
                threadId,
                text,
                displayText,
                nonce,
                attachments?.ToArray(),
                TimelineText: timelineText ?? displayText,
                AttachmentPresentations: attachmentPresentations,
                AttachmentCorrelationSignature: attachmentCorrelationSignature,
                GatewayIdempotencyKey: gatewayIdempotencyKey);

            var sendDirectly = CanSendDirectlyLocked(threadId);
            ChatQueuedSendDispatch? dispatch;
            if (sendDirectly)
            {
                dispatch = StartDirectSendLocked(request);
            }
            else
            {
                _queue.AddMessage(threadId, new ChatQueuedMessage(
                    messageId,
                    displayText,
                    createdAt,
                    nonce));
                _queue.AddRequest(request);
                dispatch = TryStartNextQueuedSendLocked(
                    threadId,
                    requireConnected: false,
                    out _);
            }

            return new ChatQueuedAdmission(
                messageId,
                Queued: !sendDirectly,
                dispatch,
                BuildSnapshotLocked(context),
                CurrentRuntimeGenerationLocked(threadId));
        }
    }

    internal ChatDataSnapshot EnqueueCompact(
        string threadId,
        DateTimeOffset createdAt,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var messageId = _queue.NextMessageId();
            var request = new ChatQueuedSendRequest(
                messageId,
                Guid.NewGuid().ToString(),
                threadId,
                "/compact",
                "/compact",
                Guid.NewGuid().ToString(),
                Attachments: null,
                LifecycleCommand: ChatLifecycleCommandKind.Compact);
            _queue.AddMessage(threadId, new ChatQueuedMessage(
                messageId,
                request.DisplayText,
                createdAt,
                request.LocalNonce));
            _queue.AddRequest(request);
            return BuildSnapshotLocked(context);
        }
    }

    internal (bool Canceled, ChatDataSnapshot? Snapshot) CancelQueuedMessage(
        string threadId,
        string messageId,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var canceled = _queue.CancelMessage(threadId, messageId);
            if (canceled)
            {
                _queue.ClearLocallyInitiatedIfIdle(
                    threadId,
                    _lifecycle.HasActiveRun(threadId),
                    _timelines.TryGetValue(threadId, out var timeline) &&
                    timeline.TurnActive);
            }
            return (
                canceled,
                canceled ? BuildSnapshotLocked(context) : null);
        }
    }

    internal ChatQueueStart TryStartNextQueuedSend(
        string threadId,
        bool requireConnected,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            if (_disposed)
                return new(null, null, null);
            var dispatch = TryStartNextQueuedSendLocked(
                threadId,
                requireConnected,
                out var delayedRetry);
            return new ChatQueueStart(
                dispatch,
                delayedRetry,
                dispatch is null ? null : BuildSnapshotLocked(context));
        }
    }

    internal bool TryScheduleQueueDrain(string threadId)
    {
        lock (_gate)
        {
            return !_disposed && _queue.TryScheduleDrain(threadId);
        }
    }

    internal void CompleteQueueDrainSchedule(string threadId)
    {
        lock (_gate)
            _queue.CompleteDrainSchedule(threadId);
    }

    internal ChatSendPreparation PrepareSendAttempt(
        ChatQueuedSendDispatch dispatch,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            if (!IsDispatchResetCurrentLocked(dispatch))
            {
                return new(
                    false,
                    CleanupStaleDispatchTurnLocked(dispatch, context));
            }
            if (_history.ConnectionGeneration != dispatch.ConnectionGeneration)
            {
                var mayHaveBeenAccepted =
                    dispatch.Request.AdmissionOutcomeUncertain ||
                    dispatch.Request.DeferredAdmissionRetryCount > 0;
                var connectionError = mayHaveBeenAccepted
                    ? ChatQueueState.SendOutcomeUnknownError
                    : ChatQueueState.ConnectionDroppedBeforeAcceptError;
                if (mayHaveBeenAccepted)
                {
                    if (dispatch.StartedDirectly &&
                        dispatch.Request.GatewayIdempotencyKey is not null)
                    {
                        _queue.AddRequest(dispatch.Request with
                        {
                            AdmissionOutcomeUncertain = true,
                            AdmissionUncertainSessionId =
                                dispatch.SessionId ??
                                dispatch.Request.AdmissionUncertainSessionId,
                            AdmissionUncertainTurnGeneration =
                                dispatch.Request.AdmissionUncertainTurnGeneration ??
                                dispatch.StartedTurnGeneration,
                        });
                    }
                    else
                    {
                        _queue.MarkFailed(
                            dispatch.Request.ThreadId,
                            dispatch.Request.Id,
                            connectionError);
                    }
                }
                else
                {
                    _queue.RemovePendingLocalEcho(
                        dispatch.Request.ThreadId,
                        dispatch.Request.Id);
                    _queue.MarkDefinitelyNotSent(dispatch.Request, connectionError);
                    _queue.RemoveRequest(
                        dispatch.Request.ThreadId,
                        dispatch.Request.Id);
                    _queue.RemoveRunMappingByMessageId(
                        dispatch.Request.ThreadId,
                        dispatch.Request.Id);
                }
                return new(
                    false,
                    (mayHaveBeenAccepted &&
                     dispatch.StartedDirectly &&
                     dispatch.Request.GatewayIdempotencyKey is not null
                    ? EndUnconfirmedDirectTurnLocked(dispatch, context)
                    : CleanupStaleDispatchTurnLocked(dispatch, context))
                    ?? BuildSnapshotLocked(context));
            }
            if (!dispatch.StartedDirectly &&
                _queue.FindRequest(
                    dispatch.Request.ThreadId,
                    dispatch.Request.Id) is null)
            {
                return new(false, CleanupStaleDispatchTurnLocked(dispatch, context));
            }
            _queue.TrackRun(
                dispatch.Request.ThreadId,
                dispatch.Request.SendRunId,
                dispatch.Request.Id);
            if (dispatch.Request.GatewayIdempotencyKey is { Length: > 0 } idempotencyKey &&
                !string.Equals(
                    idempotencyKey,
                    dispatch.Request.SendRunId,
                    StringComparison.Ordinal))
            {
                _queue.TrackRun(
                    dispatch.Request.ThreadId,
                    idempotencyKey,
                    dispatch.Request.Id);
            }
            return new(true, null);
        }
    }

    internal ChatSendCommit CommitSendResult(
        ChatQueuedSendDispatch dispatch,
        ChatSendResult sendResult,
        ChatProjectionContext context,
        string? acceptedTerminalFailureText = null)
    {
        var request = dispatch.Request;
        var threadId = request.ThreadId;
        var acceptedRunId = string.IsNullOrWhiteSpace(sendResult.RunId)
            ? null
            : sendResult.RunId;
        lock (_gate)
        {
            if (!IsDispatchResetCurrentLocked(dispatch))
            {
                _reset.RemovePendingLocalSubmission(
                    threadId,
                    request.Id,
                    dispatch.ResetVersion);
                var staleRunId = acceptedRunId ?? request.SendRunId;
                _reset.AddIgnoredRun(threadId, staleRunId);
                return new(
                    IsCurrent: false,
                    IsResetCurrent: false,
                    AcceptedSnapshot:
                        CleanupStaleDispatchTurnLocked(dispatch, context),
                    RequeuedSnapshot: null,
                    StaleRunIdToAbort: staleRunId,
                    BindAcceptedRun: false,
                    RequeueRequired: false,
                    ScheduleQueueDrain: false,
                    DeferredRetryDelay: ChatSendQueuePolicy.DrainDelay,
                    OpenedLifecycle: null,
                    CurrentRuntimeGenerationLocked(threadId));
            }

            if (!IsDispatchGenerationCurrentLocked(dispatch))
            {
                _reset.RemovePendingLocalSubmission(
                    threadId,
                    request.Id,
                    dispatch.ResetVersion);
                if (ChatSendQueuePolicy.IsDeferredAdmission(sendResult))
                {
                    return new(
                        IsCurrent: false,
                        IsResetCurrent: true,
                        AcceptedSnapshot: CleanupStaleDispatchTurnLocked(dispatch, context),
                        RequeuedSnapshot: null,
                        StaleRunIdToAbort: null,
                        BindAcceptedRun: false,
                        RequeueRequired: false,
                        ScheduleQueueDrain: false,
                        DeferredRetryDelay: ChatSendQueuePolicy.DrainDelay,
                        OpenedLifecycle: null,
                        CurrentRuntimeGenerationLocked(threadId));
                }

                // This acknowledgment belongs to an older connection generation.
                // Let the next history snapshot reconcile it instead of inserting a
                // local turn boundary into the current conversation.
                _queue.RemoveMessage(threadId, request.Id);
                var acceptedDraftAdmission =
                    request.GatewayIdempotencyKey is not null &&
                    ChatSendQueuePolicy.ClassifyDraftAdmission(sendResult) ==
                    ChatAdmissionOutcome.Accepted;
                if (acceptedDraftAdmission)
                {
                    _queue.MarkLocallyInitiated(threadId);
                    _queue.RestorePendingLocalEcho(request);
                    if (request.AdmissionOutcomeUncertain)
                        _queue.RemoveRequest(threadId, request.Id);
                    _queue.RemoveRunMappingByMessageId(threadId, request.Id);
                }
                else
                {
                    _queue.RemovePendingLocalEcho(threadId, request.Id);
                }
                var hasActiveRun = _lifecycle.HasActiveRun(threadId);
                var hasNewerTurn = IsNewerTurnActiveLocked(threadId, dispatch);
                if (acceptedDraftAdmission && !hasActiveRun && !hasNewerTurn)
                {
                    var timeline = GetOrCreateTimelineLocked(threadId);
                    if (!timeline.TurnActive)
                    {
                        _timelines[threadId] = ChatTimelineReducer.BeginLocalUserTurn(
                            timeline,
                            DateTimeOffset.UtcNow);
                    }
                    _queue.MarkLocallyInitiated(threadId);
                }
                if (!acceptedDraftAdmission &&
                    !hasActiveRun && !hasNewerTurn &&
                    !_queue.IsLocallyInitiated(threadId))
                {
                    if (_timelines.TryGetValue(threadId, out var timeline) && timeline.TurnActive)
                    {
                        _timelines[threadId] = ChatTimelineReducer.Apply(
                            timeline,
                            new ChatTurnEndEvent(),
                            DateTimeOffset.UtcNow);
                    }
                }
                var staleScheduleQueueDrain = !hasActiveRun && !hasNewerTurn
                    && !_queue.IsLocallyInitiated(threadId)
                    && _queue.HasPendingMessages(threadId);
                return new(
                    IsCurrent: false,
                    IsResetCurrent: true,
                    AcceptedSnapshot: BuildSnapshotLocked(context),
                    RequeuedSnapshot: null,
                    StaleRunIdToAbort: null,
                    BindAcceptedRun: false,
                    RequeueRequired: false,
                    ScheduleQueueDrain: staleScheduleQueueDrain,
                    DeferredRetryDelay: ChatSendQueuePolicy.DrainDelay,
                    OpenedLifecycle: null,
                    CurrentRuntimeGenerationLocked(threadId));
            }

            var cachedTerminalSuccess = sendResult.Cached &&
                string.Equals(sendResult.Status, "ok", StringComparison.OrdinalIgnoreCase) &&
                acceptedRunId is not null;
            if (cachedTerminalSuccess && acceptedRunId is not null)
            {
                var differentRunIsActive =
                    IsDifferentRunActiveLocked(threadId, acceptedRunId) ||
                    IsNewerTurnActiveLocked(threadId, dispatch);
                if (_lifecycle.TryGetActiveRun(threadId, out var activeRunId) &&
                    string.Equals(activeRunId, acceptedRunId, StringComparison.Ordinal))
                {
                    _lifecycle.CompleteChatTerminal(threadId, acceptedRunId, "end");
                }
                else
                {
                    _lifecycle.RecordLifecycleOutcome(threadId, acceptedRunId, "end");
                }
                if (!differentRunIsActive)
                    ApplyEventLocked(threadId, new ChatTurnEndEvent(), metadata: null);
            }

            if (sendResult.IsTerminalFailure && acceptedRunId is not null)
            {
                    var terminalState = ChatSendQueuePolicy.IsCanceledAdmissionStatus(sendResult.Status)
                        ? "aborted"
                        : "error";
                    if (_lifecycle.TryGetActiveRun(threadId, out var activeRunId) &&
                        string.Equals(activeRunId, acceptedRunId, StringComparison.Ordinal))
                    {
                        _lifecycle.CompleteChatTerminal(threadId, acceptedRunId, terminalState);
                    }
                    else
                    {
                        _lifecycle.RecordLifecycleOutcome(threadId, acceptedRunId, terminalState);
                    }
            }

            ChatDataSnapshot? acceptedSnapshot = null;
            ChatDataSnapshot? requeuedSnapshot = null;
            ChatOpenedLifecycleTransition? openedLifecycle = null;
            var bindAcceptedRun = false;
            var requeueRequired = false;
            var scheduleQueueDrain = false;
            var deferredRetryDelay = ChatSendQueuePolicy.DrainDelay;
            if (ChatSendQueuePolicy.IsDeferredAdmission(sendResult))
            {
                _reset.RemovePendingLocalSubmission(
                    threadId,
                    request.Id,
                    dispatch.ResetVersion);
                var runAlreadyStarted = !string.IsNullOrEmpty(acceptedRunId)
                    && _lifecycle.HasRunStartedAfter(
                        threadId,
                        acceptedRunId,
                        dispatch.StartedRunStartSequence);
                if (runAlreadyStarted)
                {
                    bindAcceptedRun = true;
                    _queue.TrackRun(threadId, acceptedRunId!, request.Id);
                    AddResetAcceptedRunIdLocked(threadId, acceptedRunId!, context);
                    if (PromoteQueuedMessageLocked(threadId, request.Id))
                        acceptedSnapshot = BuildSnapshotLocked(context);
                    else
                        _queue.RemoveRunMappingByMessageId(threadId, request.Id);
                }
                else if (_queue.RequeueDeferredAdmission(
                             threadId,
                             request.Id,
                             _lifecycle.HasActiveRun(threadId)) is
                         { Requeued: true } retry)
                {
                    deferredRetryDelay = retry.Delay;
                    if (retry.ShouldEndTurn)
                    {
                        _timelines[threadId] = ChatTimelineReducer.Apply(
                            GetOrCreateTimelineLocked(threadId),
                            new ChatTurnEndEvent(), DateTimeOffset.UtcNow);
                    }
                    requeueRequired = true;
                    if (!string.IsNullOrEmpty(acceptedRunId))
                    {
                        _queue.TrackRun(threadId, acceptedRunId, request.Id);
                        openedLifecycle =
                            AddResetAcceptedRunIdLocked(
                                threadId,
                                acceptedRunId,
                                context);
                    }
                    requeuedSnapshot = BuildSnapshotLocked(context);
                    scheduleQueueDrain = true;
                }
                else if (dispatch.StartedDirectly)
                {
                    throw new InvalidOperationException(
                        $"Gateway returned chat.send status {sendResult.Status} before admitting the direct send.");
                }
            }
            else if (!string.IsNullOrEmpty(acceptedRunId))
            {
                bindAcceptedRun = true;
                _queue.TrackRun(threadId, acceptedRunId, request.Id);
                openedLifecycle =
                    AddResetAcceptedRunIdLocked(
                        threadId,
                        acceptedRunId,
                        context);
                var runAlreadyStarted =
                    _lifecycle.HasRunStartedAfter(
                        threadId,
                        acceptedRunId,
                        dispatch.StartedRunStartSequence);
                var completedRunId = _lifecycle.IsTerminalRun(threadId, acceptedRunId)
                    ? acceptedRunId : null;
                var promoted = PromoteQueuedMessageLocked(
                    threadId, request.Id, completedRunId: completedRunId);
                if (completedRunId is not null)
                {
                    _queue.RemoveRunMappingByMessageId(threadId, request.Id);
                    ClearLocallyInitiatedIfIdleLocked(threadId);
                    scheduleQueueDrain = true;
                }
                else if (!promoted && runAlreadyStarted)
                    _queue.RemoveRunMappingByMessageId(threadId, request.Id);
                if (promoted)
                    acceptedSnapshot = BuildSnapshotLocked(context);
            }
            else if (_reset.IsAwaitingUserMessage(threadId))
            {
                _queue.RemoveRunMappingByRunId(threadId, request.SendRunId);
                openedLifecycle =
                    ApplyBufferedLifecycleOpenLocked(
                        threadId,
                        _reset.RecordLocalSendWithoutRun(
                            threadId,
                            dispatch.ResetVersion,
                            dispatch.StartedLifecycleSequence,
                            request.Id),
                        allowRemoteTurn: false,
                        context);
                var completedRunId = openedLifecycle?.CompletedRunId;
                if (PromoteQueuedMessageLocked(threadId, request.Id, completedRunId: completedRunId))
                    acceptedSnapshot = BuildSnapshotLocked(context);
                if (completedRunId is not null)
                    scheduleQueueDrain = true;
            }
            else if (PromoteQueuedMessageLocked(threadId, request.Id))
            {
                _queue.RemoveRunMappingByRunId(threadId, request.SendRunId);
                acceptedSnapshot = BuildSnapshotLocked(context);
            }

            if (sendResult.IsTerminalFailure)
            {
                var differentRunIsActive =
                    IsDifferentRunActiveLocked(threadId, acceptedRunId) ||
                    IsNewerTurnActiveLocked(threadId, dispatch);
                if (!string.IsNullOrWhiteSpace(acceptedTerminalFailureText))
                {
                    ApplyEventLocked(
                        threadId,
                        differentRunIsActive
                            ? new ChatStatusEvent(acceptedTerminalFailureText, ChatTone.Error)
                            : new ChatErrorEvent(acceptedTerminalFailureText),
                        metadata: null);
                }
                else if (!differentRunIsActive)
                {
                    ApplyEventLocked(threadId, new ChatTurnEndEvent(), metadata: null);
                }

                if (acceptedRunId is not null)
                    _queue.RemoveRunMappingByMessageId(threadId, request.Id);
                ClearLocallyInitiatedIfIdleLocked(threadId);
                scheduleQueueDrain |= !differentRunIsActive;
                acceptedSnapshot = BuildSnapshotLocked(context);
            }

            if (cachedTerminalSuccess && acceptedSnapshot is null)
                acceptedSnapshot = BuildSnapshotLocked(context);
            if (request.AdmissionOutcomeUncertain)
                _queue.RemoveRequest(threadId, request.Id);

            return new(
                IsCurrent: true,
                IsResetCurrent: true,
                acceptedSnapshot,
                requeuedSnapshot,
                StaleRunIdToAbort: null,
                bindAcceptedRun,
                requeueRequired,
                scheduleQueueDrain,
                deferredRetryDelay,
                openedLifecycle,
                CurrentRuntimeGenerationLocked(threadId));
        }
    }

    internal ChatSendFailure FailSend(
        ChatQueuedSendDispatch dispatch,
        string queueError,
        string timelineError,
        ChatProjectionContext context,
        bool outcomeDefinitelyNotSent = false,
        bool outcomeMayHaveBeenAccepted = false,
        bool preserveTurnActiveForGatewayRun = false)
    {
        var request = dispatch.Request;
        lock (_gate)
        {
            _reset.RemovePendingLocalSubmission(
                request.ThreadId,
                request.Id,
                dispatch.ResetVersion);
            if (!IsDispatchResetCurrentLocked(dispatch))
            {
                return new(
                    false,
                    CleanupStaleDispatchTurnLocked(dispatch, context));
            }

            if (outcomeMayHaveBeenAccepted)
            {
                if (dispatch.StartedDirectly &&
                    request.GatewayIdempotencyKey is not null)
                {
                    _queue.AddRequest(request with
                    {
                        AdmissionOutcomeUncertain = true,
                        AdmissionUncertainSessionId =
                            dispatch.SessionId ?? request.AdmissionUncertainSessionId,
                        AdmissionUncertainTurnGeneration =
                            request.AdmissionUncertainTurnGeneration ??
                            dispatch.StartedTurnGeneration,
                    });
                }
                _queue.MarkFailed(request.ThreadId, request.Id, queueError);
                return new(
                    false,
                    (dispatch.StartedDirectly &&
                     request.GatewayIdempotencyKey is not null &&
                     !preserveTurnActiveForGatewayRun
                        ? EndUnconfirmedDirectTurnLocked(dispatch, context)
                        : null)
                    ?? BuildSnapshotLocked(context));
            }

            if (!IsDispatchGenerationCurrentLocked(dispatch))
            {
                if (outcomeDefinitelyNotSent)
                {
                    _queue.RemovePendingLocalEcho(request.ThreadId, request.Id);
                    _queue.MarkDefinitelyNotSent(request, queueError);
                    _queue.RemoveRequest(request.ThreadId, request.Id);
                    _queue.RemoveRunMappingByMessageId(request.ThreadId, request.Id);
                    return new(
                        false,
                        CleanupStaleDispatchTurnLocked(dispatch, context)
                        ?? BuildSnapshotLocked(context));
                }
                return new(false, CleanupStaleDispatchTurnLocked(dispatch, context));
            }

            _queue.RemovePendingLocalEcho(request.ThreadId, request.Id);
            _queue.MarkFailed(request.ThreadId, request.Id, queueError);
            _queue.RemoveRequest(request.ThreadId, request.Id);
            _queue.RemoveRunMappingByMessageId(request.ThreadId, request.Id);
            if (outcomeDefinitelyNotSent &&
                request.AdmissionOutcomeUncertain &&
                request.GatewayIdempotencyKey is not null)
            {
                RemoveLocalQueuedBubbleLocked(request.ThreadId, request.Id);
            }
            if (!_queue.HasSendingMessages(request.ThreadId))
                _queue.ClearLocallyInitiated(request.ThreadId);
            ApplyEventLocked(
                request.ThreadId,
                ChatContentFormatting.TruncateChatEvent(
                    new ChatErrorEvent(timelineError)),
                metadata: null);
            ApplyEventLocked(request.ThreadId, new ChatTurnEndEvent(), metadata: null);
            return new(true, BuildSnapshotLocked(context));
        }
    }

    internal bool IsQueuedDispatchCurrent(ChatQueuedSendDispatch dispatch)
    {
        lock (_gate)
        {
            return IsDispatchGenerationCurrentLocked(dispatch)
                && _queue.FindRequest(
                    dispatch.Request.ThreadId,
                    dispatch.Request.Id) is not null;
        }
    }

    internal (bool Succeeded, ChatDataSnapshot? Snapshot) CompleteQueuedLifecycle(
        ChatQueuedSendDispatch dispatch,
        bool succeeded,
        string? error,
        ChatProjectionContext context)
    {
        var request = dispatch.Request;
        lock (_gate)
        {
            if (!IsDispatchGenerationCurrentLocked(dispatch) ||
                _queue.FindRequest(request.ThreadId, request.Id) is null)
            {
                return (false, null);
            }

            if (succeeded)
            {
                var removed = _queue.RemoveMessage(request.ThreadId, request.Id);
                return (true, removed ? BuildSnapshotLocked(context) : null);
            }

            ApplyEventLocked(
                request.ThreadId,
                new ChatErrorEvent(error ?? "The lifecycle command failed."),
                metadata: null);
            _queue.MarkFailed(
                request.ThreadId,
                request.Id,
                error ?? "The lifecycle command failed.");
            _queue.RemoveRequest(request.ThreadId, request.Id);
            return (true, BuildSnapshotLocked(context));
        }
    }

    private bool IsDispatchGenerationCurrentLocked(
        ChatQueuedSendDispatch dispatch) =>
        !_disposed &&
        _history.ConnectionGeneration == dispatch.ConnectionGeneration &&
        IsDispatchResetCurrentLocked(dispatch);

    private bool IsDispatchResetCurrentLocked(
        ChatQueuedSendDispatch dispatch) =>
        !_disposed &&
        GetResetVersionLocked(dispatch.Request.ThreadId) == dispatch.ResetVersion;

    private ChatDataSnapshot? CleanupStaleDispatchTurnLocked(
        ChatQueuedSendDispatch dispatch,
        ChatProjectionContext context)
    {
        var threadId = dispatch.Request.ThreadId;
        if (_disposed ||
            _lifecycle.HasActiveRun(threadId) ||
            _queue.IsLocallyInitiated(threadId) ||
            !_timelines.TryGetValue(threadId, out var timeline) ||
            !timeline.TurnActive)
        {
            return null;
        }
        _timelines[threadId] = ChatTimelineReducer.Apply(
            timeline,
            new ChatTurnEndEvent(), DateTimeOffset.UtcNow);
        return BuildSnapshotLocked(context);
    }

    private bool CanSendDirectlyLocked(string threadId) =>
        _queue.CanSendDirectly(
            threadId,
            _lifecycle.HasActiveRun(threadId),
            _timelines.TryGetValue(threadId, out var timeline) && timeline.TurnActive);

    internal bool HasUncertainDirectAdmission(
        string threadId,
        string? gatewayIdempotencyKey)
    {
        lock (_gate)
            return _queue.FindUncertainDirectRequest(
                threadId,
                gatewayIdempotencyKey) is not null;
    }

    private ChatDataSnapshot? EndUnconfirmedDirectTurnLocked(
        ChatQueuedSendDispatch dispatch,
        ChatProjectionContext context)
    {
        var threadId = dispatch.Request.ThreadId;
        if (_lifecycle.HasActiveRun(threadId) ||
            IsNewerTurnActiveLocked(threadId, dispatch) ||
            !_timelines.TryGetValue(threadId, out var timeline) ||
            !timeline.TurnActive)
        {
            return null;
        }

        _timelines[threadId] = ChatTimelineReducer.Apply(
            timeline,
            new ChatTurnEndEvent(),
            DateTimeOffset.UtcNow);
        ClearLocallyInitiatedIfIdleLocked(threadId);
        return BuildSnapshotLocked(context);
    }

    private static bool MatchesUncertainDraftPayload(
        ChatQueuedSendRequest request,
        string text,
        IReadOnlyList<ChatAttachment>? attachments)
    {
        if (!string.Equals(request.Text, text, StringComparison.Ordinal))
            return false;
        var existingAttachments = request.Attachments ?? [];
        var currentAttachments = attachments ?? [];
        if (existingAttachments.Count != currentAttachments.Count)
            return false;
        for (var index = 0; index < currentAttachments.Count; index++)
        {
            if (!ReferenceEquals(existingAttachments[index], currentAttachments[index]))
                return false;
        }
        return true;
    }

    private bool IsDifferentRunActiveLocked(string threadId, string? acceptedRunId) =>
        _lifecycle.TryGetActiveRun(threadId, out var activeRunId) &&
        !string.Equals(activeRunId, acceptedRunId, StringComparison.Ordinal);

    private bool IsNewerTurnActiveLocked(
        string threadId,
        ChatQueuedSendDispatch dispatch) =>
        _timelines.TryGetValue(threadId, out var timeline) &&
        timeline.TurnActive &&
        timeline.TurnGeneration != dispatch.StartedTurnGeneration;

    private bool CanClearAssistantFallbackPromotionLocked(string threadId) =>
        _queue.CanClearAssistantFallback(
            threadId,
            _lifecycle.HasActiveRun(threadId),
            _timelines.TryGetValue(threadId, out var timeline) &&
            timeline.TurnActive);

    private ChatQueuedSendDispatch StartDirectSendLocked(
        ChatQueuedSendRequest request)
    {
        var threadId = request.ThreadId;
        var resetVersion = GetResetVersionLocked(threadId);
        var current = GetOrCreateTimelineLocked(threadId);
        var entryId = $"e{current.NextId}";
        _timelines[threadId] = ChatTimelineReducer.AddLocalUser(
            current,
            request.EffectiveTimelineText,
            request.LocalNonce,
            DateTimeOffset.UtcNow);
        GetOrCreateThreadMetaLocked(threadId)[entryId] = BuildLiveMetaLocked(
            threadId,
            isLocalQueuedSend: true,
            localQueuedMessageId: request.Id,
            attachments: request.AttachmentPresentations);
        var dispatch = _queue.StartDirect(
            request,
            _history.ResolveSessionId(threadId),
            _history.ConnectionGeneration,
            resetVersion,
            _reset.LifecycleStartSequence,
            _lifecycle.LifecycleStartSequence);
        dispatch = dispatch with { StartedTurnGeneration = _timelines[threadId].TurnGeneration };
        RegisterResetSubmissionLocked(dispatch);
        return dispatch;
    }

    private ChatQueuedSendDispatch? TryStartNextQueuedSendLocked(
        string threadId,
        bool requireConnected,
        out TimeSpan? delayedRetry)
    {
        var turnActive = _timelines.TryGetValue(threadId, out var timeline) &&
                         timeline.TurnActive;
        var dispatch = _queue.TryStartNext(
            threadId,
            requireConnected,
            _status,
            _lifecycle.HasActiveRun(threadId),
            turnActive,
            _history.ResolveSessionId(threadId),
            _history.ConnectionGeneration,
            GetResetVersionLocked(threadId),
            _reset.LifecycleStartSequence,
            _lifecycle.LifecycleStartSequence,
            out delayedRetry);
        if (dispatch?.Request.LifecycleCommand is null && dispatch is not null)
        {
            RegisterResetSubmissionLocked(dispatch);
            _timelines[threadId] = ChatTimelineReducer.BeginLocalUserTurn(
                GetOrCreateTimelineLocked(threadId), DateTimeOffset.UtcNow);
            dispatch = dispatch with
            {
                StartedTurnGeneration = _timelines[threadId].TurnGeneration,
            };
        }
        return dispatch;
    }

    private void RegisterResetSubmissionLocked(
        ChatQueuedSendDispatch dispatch)
    {
        _reset.RegisterPendingLocalSubmission(
            dispatch.Request.ThreadId,
            dispatch.Request.Id,
            dispatch.Request.Text,
            dispatch.ResetVersion,
            dispatch.StartedLifecycleSequence,
            DateTimeOffset.UtcNow,
            requiresEcho:
                !string.IsNullOrWhiteSpace(
                    dispatch.Request.Text));
    }

    private bool RemoveQueuedMessageLocked(string threadId, string messageId)
    {
        var removed = _queue.RemoveMessage(threadId, messageId);
        if (removed)
            ClearLocallyInitiatedIfIdleLocked(threadId);
        return removed;
    }

    private bool CancelQueuedMessageLocked(string threadId, string messageId)
    {
        var canceled = _queue.CancelMessage(threadId, messageId);
        if (canceled)
            ClearLocallyInitiatedIfIdleLocked(threadId);
        return canceled;
    }

    private bool PromoteQueuedMessageLocked(
        string threadId,
        string messageId,
        ChatEntryMetadata? confirmedMeta = null,
        string? completedRunId = null)
    {
        var request = _queue.FindRequest(threadId, messageId);
        if (!_queue.TryTakeForPromotion(threadId, messageId, out var queued))
            return false;

        var current = GetOrCreateTimelineLocked(threadId);
        var metadata = GetOrCreateThreadMetaLocked(threadId);
        var existingEntry = current.Entries.FirstOrDefault(entry =>
            entry.Kind == ChatTimelineItemKind.User &&
            metadata.TryGetValue(entry.Id, out var existingMeta) &&
            string.Equals(
                existingMeta.LocalQueuedMessageId,
                messageId,
                StringComparison.Ordinal));
        if (existingEntry is not null)
        {
            var existingMeta = metadata[existingEntry.Id];
            metadata[existingEntry.Id] =
                confirmedMeta is not null && HasGatewayIdentity(confirmedMeta)
                    ? confirmedMeta with
                    {
                        IsLocalQueuedSend = false,
                        LocalQueuedMessageId = messageId,
                        Attachments = request?.AttachmentPresentations ?? existingMeta.Attachments,
                    }
                    : existingMeta with
                    {
                        Attachments = request?.AttachmentPresentations ?? existingMeta.Attachments,
                    };
            return true;
        }

        var entryId = $"e{current.NextId}";
        var promoted = ChatTimelineReducer.AddLocalUser(
            current,
            request?.EffectiveTimelineText ?? queued.Text,
            queued.LocalNonce,
            current.TurnStartedAt ?? DateTimeOffset.UtcNow);
        if (completedRunId is not null)
        {
            var index = current.Entries.Count;
            for (var i = 0; i < current.Entries.Count; i++)
            {
                var entry = current.Entries[i];
                if (entry.ToolRunId == completedRunId ||
                    metadata.TryGetValue(entry.Id, out var existing) && existing.LiveRunId == completedRunId)
                {
                    index = i;
                    break;
                }
            }
            // A late admission adds the local echo, not a new turn or a boundary in a newer run.
            promoted = current with
            {
                Entries = current.Entries.Insert(index, promoted.Entries[^1]),
                NextId = promoted.NextId,
                LocalNonces = promoted.LocalNonces,
            };
        }
        _timelines[threadId] = promoted;
        var meta = confirmedMeta is not null && HasGatewayIdentity(confirmedMeta)
            ? confirmedMeta with
            {
                IsLocalQueuedSend = false,
                LocalQueuedMessageId = messageId,
                Attachments = request?.AttachmentPresentations ?? confirmedMeta.Attachments,
            }
            : BuildLiveMetaLocked(
                threadId,
                isLocalQueuedSend: true,
                localQueuedMessageId: messageId,
                attachments: request?.AttachmentPresentations);
        GetOrCreateThreadMetaLocked(threadId)[entryId] = meta;
        return true;
    }

    private void RemoveStaleUncertainRequestLocked(string threadId, string messageId)
    {
        var staleRequest = _queue.FindRequest(threadId, messageId);
        _queue.RemoveMessage(threadId, messageId);
        _queue.RemoveRequest(threadId, messageId);
        _queue.RemoveRunMappingByMessageId(threadId, messageId);
        _queue.RemovePendingLocalEcho(threadId, messageId);

        RemoveLocalQueuedBubbleLocked(threadId, messageId);
        if (staleRequest?.AdmissionUncertainTurnGeneration is { } turnGeneration &&
            _timelines.TryGetValue(threadId, out var timeline) &&
            timeline.TurnActive &&
            timeline.TurnGeneration == turnGeneration &&
            !_lifecycle.HasActiveRun(threadId))
        {
            _timelines[threadId] = ChatTimelineReducer.Apply(
                timeline,
                new ChatTurnEndEvent(),
                DateTimeOffset.UtcNow);
            ClearLocallyInitiatedIfIdleLocked(threadId);
        }
    }

    private void RemoveLocalQueuedBubbleLocked(string threadId, string messageId)
    {
        if (!_timelines.TryGetValue(threadId, out var timeline) ||
            !_entryMeta.TryGetValue(threadId, out var metadata))
        {
            return;
        }

        var staleEntryIds = metadata
            .Where(pair => string.Equals(
                pair.Value.LocalQueuedMessageId,
                messageId,
                StringComparison.Ordinal))
            .Select(pair => pair.Key)
            .ToHashSet(StringComparer.Ordinal);
        if (staleEntryIds.Count == 0)
            return;

        _timelines[threadId] = timeline with
        {
            Entries = timeline.Entries.RemoveAll(entry => staleEntryIds.Contains(entry.Id)),
        };
        foreach (var entryId in staleEntryIds)
            metadata.Remove(entryId);
    }

    private void ClearLocallyInitiatedIfIdleLocked(string threadId)
    {
        _queue.ClearLocallyInitiatedIfIdle(
            threadId,
            _lifecycle.HasActiveRun(threadId),
            _timelines.TryGetValue(threadId, out var timeline) &&
            timeline.TurnActive);
    }

    private static bool HasGatewayIdentity(ChatEntryMetadata metadata) =>
        !string.IsNullOrEmpty(metadata.GatewayMessageId) ||
        metadata.OpenClawSeq is not null;

    internal ChatDataSnapshot ApplyEvent(
        string threadId,
        ChatEvent evt,
        ChatEntryMetadata? metadata,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            ApplyEventLocked(
                threadId,
                ChatContentFormatting.TruncateChatEvent(evt),
                metadata);
            return BuildSnapshotLocked(context);
        }
    }

    /// <summary>
    /// Adds one typed Gateway notice as a status row, at most once per Gateway identity or notice fact.
    /// A run-failure notice supersedes the live error row that the same run's chat terminal produced.
    /// Returns null when the notice is already present.
    /// </summary>
    internal ChatDataSnapshot? ApplyNotice(
        ChatMessageInfo message,
        ChatNoticeKind kind,
        ChatProjectionContext context)
    {
        var threadId = message.SessionKey!;
        lock (_gate)
        {
            var metadata = BuildLiveMetaLocked(
                threadId,
                message.Ts,
                message.OpenClawId,
                message.OpenClawSeq) with { Presentation = message.Presentation };
            var timeline = GetOrCreateTimelineLocked(threadId);
            var threadMeta = GetOrCreateThreadMetaLocked(threadId);
            foreach (var entry in timeline.Entries)
            {
                if (ChatNoticePresentation.KindOf(entry, threadMeta) != ChatNoticeKind.None &&
                    threadMeta.TryGetValue(entry.Id, out var existing) &&
                    (HasMatchingGatewayIdentity(existing, metadata) || SameNoticeFact(existing.Presentation, message.Presentation)))
                    return null;
            }
            if (message.Presentation.RunFailure is { } failure)
                timeline = RemoveRunErrorRow(timeline, threadMeta, failure.RunId);
            _timelines[threadId] = timeline;
            ApplyEventLocked(
                threadId,
                new ChatStatusEvent(
                    ChatContentFormatting.TruncateForChatEntry(
                        ChatNoticePresentation.EntryText(kind, message.Presentation, message.Text)),
                    ChatTone.Dim,
                    StartsTurn: ChatNoticePresentation.StartsTurn(message.Presentation)),
                metadata);
            return BuildSnapshotLocked(context);
        }
    }

    private static bool SameNoticeFact(ChatMessagePresentation? existing, ChatMessagePresentation incoming) =>
        existing is not null &&
        (incoming.RunFailure is not null && Equals(existing.RunFailure, incoming.RunFailure) ||
         incoming.SkillChanges is not null && Equals(existing.SkillChanges, incoming.SkillChanges) ||
         incoming.ModelFallback is not null && Equals(existing.ModelFallback, incoming.ModelFallback));

    private static ChatTimelineState RemoveRunErrorRow(
        ChatTimelineState timeline,
        Dictionary<string, ChatEntryMetadata> threadMeta,
        string runId)
    {
        for (var index = timeline.Entries.Count - 1; index >= 0; index--)
        {
            var entry = timeline.Entries[index];
            if (entry is { Kind: ChatTimelineItemKind.Status, Tone: ChatTone.Error } &&
                threadMeta.TryGetValue(entry.Id, out var metadata) && metadata.LiveRunId == runId)
            {
                threadMeta.Remove(entry.Id);
                return timeline with { Entries = timeline.Entries.RemoveAt(index) };
            }
        }
        return timeline;
    }

    internal ChatDataSnapshot ClearPendingPermission(
        string threadId,
        string? expectedRequestId,
        ChatPermissionDecision decision,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            var timeline = GetOrCreateTimelineLocked(threadId);
            if (expectedRequestId is not null &&
                !string.Equals(
                    timeline.PendingPermission?.RequestId,
                    expectedRequestId,
                    StringComparison.Ordinal))
            {
                return BuildSnapshotLocked(context);
            }
            _timelines[threadId] = ChatTimelineReducer.ResolvePermission(
                timeline,
                expectedRequestId,
                decision);
            return BuildSnapshotLocked(context);
        }
    }

    internal ChatEntryMetadata BuildLiveMetadata(
        string threadId,
        long? tsMs = null,
        string? gatewayMessageId = null,
        int? openClawSeq = null,
        bool isLocalQueuedSend = false,
        string? localQueuedMessageId = null,
        string? openClawKind = null,
        long? compactionTokensBefore = null,
        long? compactionTokensAfter = null,
        IReadOnlyList<ChatAttachmentPresentation>? attachments = null,
        ChatAssistantContentPresentation? assistantContent = null)
    {
        lock (_gate)
        {
            return BuildLiveMetaLocked(
                threadId,
                tsMs,
                gatewayMessageId,
                openClawSeq,
                isLocalQueuedSend,
                localQueuedMessageId,
                openClawKind,
                compactionTokensBefore,
                compactionTokensAfter,
                attachments,
                assistantContent);
        }
    }

    internal bool IsLateNonFinalAssistantFrame(string threadId)
    {
        lock (_gate)
        {
            if (!_timelines.TryGetValue(threadId, out var timeline) ||
                timeline.TurnActive)
            {
                return false;
            }
            for (var i = timeline.Entries.Count - 1; i >= 0; i--)
            {
                var entry = timeline.Entries[i];
                if (entry.Kind == ChatTimelineItemKind.User)
                    return false;
                if (entry.Kind == ChatTimelineItemKind.Assistant)
                    return !entry.IsStreaming && entry.Id != timeline.ReconcilableAssistantId;
            }
            return false;
        }
    }

    internal ChatAbortStart BeginAbort(string threadId)
    {
        lock (_gate)
        {
            var hadActiveTurn = _timelines.TryGetValue(threadId, out var timeline) &&
                                timeline.TurnActive;
            return _lifecycle.BeginAbort(threadId, hadActiveTurn);
        }
    }

    internal void RollbackAbort(string threadId, string runId)
    {
        lock (_gate)
        {
            _lifecycle.RollbackAbort(threadId, runId);
            if (!_queue.HasSendingMessages(threadId))
                _queue.ClearLocallyInitiated(threadId);
        }
    }

    internal ChatDataSnapshot? RollbackAbortAndEndTurnIfCurrent(
        string threadId,
        string runId,
        ChatRuntimeGeneration expectedGeneration,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            if (_disposed ||
                CurrentRuntimeGenerationLocked(threadId) != expectedGeneration)
            {
                return null;
            }
            if (!_lifecycle.TryGetActiveRun(threadId, out var activeRunId) ||
                !string.Equals(activeRunId, runId, StringComparison.Ordinal))
            {
                _lifecycle.ReleaseFailedAbort(runId);
                return null;
            }

            _lifecycle.RollbackAbort(threadId, runId);
            if (!_queue.HasSendingMessages(threadId))
                _queue.ClearLocallyInitiated(threadId);
            ApplyEventLocked(
                threadId,
                new ChatTurnEndEvent(),
                metadata: null);
            return BuildSnapshotLocked(context);
        }
    }

    internal void CompleteAbort(string threadId, string? runId)
    {
        lock (_gate)
        {
            _lifecycle.CompleteAbort(threadId, runId);
            if (!_queue.HasSendingMessages(threadId))
                _queue.ClearLocallyInitiated(threadId);
        }
    }

    internal bool ShouldSuppressChatMessage(string threadId)
    {
        lock (_gate)
            return _lifecycle.IsThreadSuppressed(threadId);
    }

    internal ChatResetTransition ResetThread(
        string threadId,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            var oldSessionId = _history.ClearSessionForReset(threadId);

            var submittedRunIds = new HashSet<string>(StringComparer.Ordinal);
            if (_lifecycle.ActiveRunForReset(threadId) is { Length: > 0 } activeRunId)
            {
                submittedRunIds.Add(activeRunId);
            }

            foreach (var runId in _queue.RunIdsForThread(threadId))
                submittedRunIds.Add(runId);
            foreach (var localEcho in _queue.SnapshotLocalEchoes(threadId))
            {
                _reset.AddSubmittedLocalEcho(
                    threadId,
                    localEcho.Text,
                    localEcho.SentAt);
            }

            var generation = _reset.BeginReset(
                threadId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            _timelines[threadId] = ChatTimelineState.Initial() with
            {
                HistoryLoaded = true,
            };
            _entryMeta.Remove(threadId);
            _lifecycle.ClearThreadForReset(threadId);
            _queue.ClearThreadForReset(threadId);
            foreach (var runId in submittedRunIds)
                _reset.AddIgnoredRun(threadId, runId);

            return new(
                BuildSnapshotLocked(context),
                oldSessionId,
                generation,
                threadId,
                submittedRunIds.ToArray());
        }
    }

    internal ChatIncomingMessageGate GateIncomingChatMessage(
        ChatMessageInfo message,
        ChatProjectionContext context,
        GatewayMediaMessageProjectionResult? projection = null)
    {
        var threadId = message.SessionKey!;
        var role = message.Role?.ToLowerInvariant() ?? string.Empty;
        var text = projection?.ReconciliationText ?? message.Text ?? string.Empty;
        var attachmentCorrelationSignature = projection?.AttachmentCorrelationSignature ?? "";
        var hasMediaEnvelope = projection?.HasMediaEnvelope ?? false;
        lock (_gate)
        {
            if (role is "assistant" or "toolresult" or "tool_result" &&
                _lifecycle.IsCancelledRun(message.RunId))
            {
                if (message.IsTerminal)
                    _lifecycle.RemoveAbortedRun(message.RunId);
                return new(
                    Drop: false,
                    Suppressed: true,
                    RequestRemoteBackfill: false,
                    Snapshot: null,
                    OpenedLifecycle: null,
                    CurrentRuntimeGenerationLocked(threadId));
            }
            _lifecycle.TryGetActiveRun(
                threadId,
                out var activeRunId);
            var savedReplyRunId = role == "assistant"
                ? SavedReplyForCurrentSessionLocked(threadId, message)
                : null;
            var admissionRunId = message.RunId is { Length: > 0 }
                ? message.RunId
                : savedReplyRunId;
            if (role == "assistant" && !message.IsTerminal &&
                (IsTerminalRunDuringNewerTurnLocked(threadId, message.RunId) ||
                 !message.IsTranscriptSnapshot && _lifecycle.HasChatTerminal(threadId, message.RunId)))
            {
                return new(false, true, false, null, null, CurrentRuntimeGenerationLocked(threadId));
            }
            var resetGate = _reset.EvaluateChatMessage(
                    threadId,
                    role,
                    text,
                    message.Ts,
                    _queue.HasPendingLocalEchoText(
                        threadId,
                        text,
                        attachmentCorrelationSignature,
                        hasMediaEnvelope),
                    activeRunId,
                    admissionRunId,
                    useSettledFloor: role == "assistant" &&
                        (message.IsFinal || savedReplyRunId is not null));
            var openedLifecycle =
                ApplyBufferedLifecycleOpenLocked(
                    threadId,
                    resetGate.OpenedLifecycleStart,
                    allowRemoteTurn:
                        resetGate.ConsumeEchoText is null,
                    context);
            if (resetGate.Drop)
            {
                ChatDataSnapshot? snapshot = null;
                if (resetGate.ConsumeEchoText is not null &&
                    _queue.TryConsumeLocalEcho(
                        threadId,
                        resetGate.ConsumeEchoText,
                        attachmentCorrelationSignature,
                        hasMediaEnvelope,
                        out var queuedMessageId))
                {
                    var confirmed = BuildLiveMetaLocked(
                        threadId,
                        message.Ts,
                        message.OpenClawId,
                        message.OpenClawSeq) with
                        {
                            Presentation = message.Presentation,
                            TranscriptSessionId = message.TranscriptSessionId,
                        };
                    if (ReconcileQueuedMessageEchoLocked(
                            threadId,
                            queuedMessageId,
                            confirmed,
                            openedLifecycle?.CompletedRunId))
                    {
                        snapshot = BuildSnapshotLocked(context);
                    }
                }
                return new(
                    true,
                    false,
                    resetGate.RequestRemoteBackfill,
                    snapshot,
                    openedLifecycle,
                    CurrentRuntimeGenerationLocked(threadId));
            }
            return new(
                Drop: false,
                Suppressed: _lifecycle.IsThreadSuppressed(threadId),
                RequestRemoteBackfill: false,
                Snapshot: null,
                openedLifecycle,
                CurrentRuntimeGenerationLocked(threadId));
        }
    }

    internal ChatLocalEchoTransition ConsumeLocalEcho(
        ChatMessageInfo message,
        bool removeQueuedMessage,
        ChatProjectionContext context,
        GatewayMediaMessageProjectionResult? projection = null)
    {
        var threadId = message.SessionKey!;
        var text = projection?.ReconciliationText ??
            (message.Text ?? string.Empty).Trim();
        var attachmentCorrelationSignature = projection?.AttachmentCorrelationSignature ?? "";
        var hasMediaEnvelope = projection?.HasMediaEnvelope ?? false;
        lock (_gate)
        {
            if (!_queue.TryConsumeLocalEcho(
                    threadId,
                    text,
                    attachmentCorrelationSignature,
                    hasMediaEnvelope,
                    out var queuedMessageId))
            {
                return new(false, null);
            }
            if (removeQueuedMessage)
                RemoveQueuedMessageLocked(threadId, queuedMessageId);
            var confirmed = BuildLiveMetaLocked(
                threadId,
                message.Ts,
                message.OpenClawId,
                message.OpenClawSeq) with
                {
                    Presentation = message.Presentation,
                    TranscriptSessionId = message.TranscriptSessionId,
                };
            return new(
                true,
                !removeQueuedMessage &&
                ReconcileQueuedMessageEchoLocked(
                    threadId,
                    queuedMessageId,
                    confirmed)
                    ? BuildSnapshotLocked(context)
                    : null);
        }
    }

    internal ChatLocalEchoTransition ReconcileExistingLocalQueuedUser(
        ChatMessageInfo message,
        string userText,
        ChatProjectionContext context,
        IReadOnlyList<ChatAttachmentPresentation>? attachments = null,
        string attachmentCorrelationSignature = "",
        bool hasMediaEnvelope = false,
        string? settledRunId = null)
    {
        var threadId = message.SessionKey!;
        lock (_gate)
        {
            var metadata = BuildLiveMetaLocked(
                threadId,
                message.Ts,
                message.OpenClawId,
                message.OpenClawSeq,
                attachments: attachments) with
                {
                    Presentation = message.Presentation,
                    TranscriptSessionId = message.TranscriptSessionId,
                };
            if (TryReconcileExistingLocalQueuedUserEchoLocked(
                    threadId,
                    userText,
                    attachmentCorrelationSignature,
                    hasMediaEnvelope,
                    metadata))
            {
                return new(true, BuildSnapshotLocked(context));
            }

            var turnWasActive = GetOrCreateTimelineLocked(threadId).TurnActive;
            var remoteSnapshot = ApplyProjectedRemoteUserMessageLocked(
                threadId,
                userText,
                attachmentCorrelationSignature,
                metadata,
                context);
            if (EndTurnReopenedBySettledRemoteUserLocked(
                    threadId,
                    turnWasActive,
                    settledRunId,
                    ProducerRunId(message)))
            {
                remoteSnapshot = BuildSnapshotLocked(context);
            }
            return new(false, remoteSnapshot);
        }
    }

    private static string? ProducerRunId(ChatMessageInfo message) =>
        message.RunId is { Length: > 0 } runId ? runId : message.Presentation?.RunId;

    private string? SavedReplyForCurrentSessionLocked(string threadId, ChatMessageInfo message)
    {
        if (SavedReplyRunId(message) is not { Length: > 0 } runId)
            return null;
        var currentSessionId = _history.ResolveSessionId(threadId);
        if (message.TranscriptSessionId is { Length: > 0 } sessionId)
        {
            if (currentSessionId is { Length: > 0 } &&
                !string.Equals(sessionId, currentSessionId, StringComparison.Ordinal))
            {
                return null;
            }
        }
        else if (currentSessionId is { Length: > 0 })
        {
            return null;
        }
        return runId;
    }

    // A remote user row can arrive after the reset gate already settled its run.
    // Close that reopened turn only when the row names the settled run. A missing
    // id can belong to a newer prompt, and a lifecycle end for the old run must
    // not finish that newer turn.
    private bool EndTurnReopenedBySettledRemoteUserLocked(
        string threadId,
        bool turnWasActive,
        string? settledRunId,
        string? userRunId)
    {
        if (string.IsNullOrEmpty(settledRunId) ||
            string.IsNullOrEmpty(userRunId) ||
            !string.Equals(userRunId, settledRunId, StringComparison.Ordinal) ||
            turnWasActive ||
            _lifecycle.HasActiveRun(threadId) ||
            !GetOrCreateTimelineLocked(threadId).TurnActive)
        {
            return false;
        }
        ApplyEventLocked(threadId, new ChatTurnEndEvent(), metadata: null);
        return true;
    }

    // Applies an incoming user message from another client (not a local
    // echo). Gateway retransmits of the same message (e.g. once with a
    // partial media resolve, once final) are merged into the existing
    // timeline row instead of appended as a duplicate, matched first by
    // gateway identity and — for identity-less rows — by same trailing-entry
    // text + attachment signature.
    private ChatDataSnapshot? ApplyProjectedRemoteUserMessageLocked(
        string threadId,
        string projectedText,
        string attachmentCorrelationSignature,
        ChatEntryMetadata incomingMeta,
        ChatProjectionContext context)
    {
        var timeline = GetOrCreateTimelineLocked(threadId);
        var threadMeta = GetOrCreateThreadMetaLocked(threadId);
        ChatTimelineItem? matched = null;
        ChatEntryMetadata? existingMeta = null;

        if (HasGatewayIdentity(incomingMeta))
        {
            for (var i = timeline.Entries.Count - 1; i >= 0; i--)
            {
                var candidate = timeline.Entries[i];
                if (candidate.Kind != ChatTimelineItemKind.User ||
                    !threadMeta.TryGetValue(candidate.Id, out var candidateMeta) ||
                    candidateMeta.IsLocalQueuedSend ||
                    !HasMatchingGatewayIdentity(candidateMeta, incomingMeta))
                {
                    continue;
                }

                matched = candidate;
                existingMeta = candidateMeta;
                break;
            }
        }

        // Identity-less history/live twins are only safe to correlate
        // against the current trailing user row. Crossing an
        // assistant/status boundary would collapse a legitimate later turn
        // that repeats the same prose.
        if (matched is null &&
            timeline.Entries.Count > 0 &&
            timeline.Entries[^1] is { Kind: ChatTimelineItemKind.User } latestUser &&
            string.Equals(latestUser.Text, projectedText, StringComparison.Ordinal) &&
            threadMeta.TryGetValue(latestUser.Id, out var latestMeta) &&
            !latestMeta.IsLocalQueuedSend &&
            !HasConflictingGatewayIdentity(latestMeta, incomingMeta) &&
            string.Equals(
                GatewayMediaMessageProjection.BuildAttachmentCorrelationSignature(
                    latestMeta.Attachments),
                attachmentCorrelationSignature,
                StringComparison.Ordinal))
        {
            matched = latestUser;
            existingMeta = latestMeta;
        }

        if (matched is null || existingMeta is null)
        {
            ApplyEventLocked(
                threadId,
                new ChatUserMessageEvent(projectedText),
                incomingMeta);
            return BuildSnapshotLocked(context);
        }

        var mergedMeta = MergeProjectedUserMetadata(existingMeta, incomingMeta);
        if (mergedMeta == existingMeta)
            return null;

        threadMeta[matched.Id] = mergedMeta;
        return HasRendererVisibleUserMetadataChange(existingMeta, mergedMeta)
            ? BuildSnapshotLocked(context)
            : null;
    }

    private static bool HasMatchingGatewayIdentity(
        ChatEntryMetadata existing,
        ChatEntryMetadata incoming) =>
        !HasConflictingPhysicalSession(existing, incoming) &&
        // Sequence numbers restart after a reset, so they only identify rows that lack a message ID.
        (!string.IsNullOrEmpty(incoming.GatewayMessageId) && !string.IsNullOrEmpty(existing.GatewayMessageId)
            ? incoming.GatewayMessageId == existing.GatewayMessageId
            : incoming.OpenClawSeq is not null && existing.OpenClawSeq == incoming.OpenClawSeq);

    private static bool HasConflictingPhysicalSession(ChatEntryMetadata existing, ChatEntryMetadata incoming) =>
        existing.TranscriptSessionId is { } session && incoming.TranscriptSessionId is { } other && session != other;

    private static bool HasConflictingGatewayIdentity(
        ChatEntryMetadata existing,
        ChatEntryMetadata incoming) =>
        HasConflictingPhysicalSession(existing, incoming) ||
        (!string.IsNullOrEmpty(existing.GatewayMessageId) &&
         !string.IsNullOrEmpty(incoming.GatewayMessageId) &&
         !string.Equals(
             existing.GatewayMessageId,
             incoming.GatewayMessageId,
             StringComparison.Ordinal)) ||
        (existing.OpenClawSeq is not null &&
         incoming.OpenClawSeq is not null &&
         existing.OpenClawSeq != incoming.OpenClawSeq);

    private static ChatEntryMetadata MergeProjectedUserMetadata(
        ChatEntryMetadata existing,
        ChatEntryMetadata incoming)
    {
        var mergedAttachments = existing.Attachments is { Count: > 0 }
            ? existing.Attachments
            : incoming.Attachments;
        return existing with
        {
            Timestamp = existing.Timestamp ?? incoming.Timestamp,
            Model = existing.Model ?? incoming.Model,
            GatewayMessageId = string.IsNullOrEmpty(existing.GatewayMessageId)
                ? incoming.GatewayMessageId
                : existing.GatewayMessageId,
            OpenClawSeq = existing.OpenClawSeq ?? incoming.OpenClawSeq,
            TranscriptSessionId = existing.TranscriptSessionId ?? incoming.TranscriptSessionId,
            Attachments = mergedAttachments,
            Presentation = incoming.Presentation ?? existing.Presentation,
        };
    }

    private static bool HasRendererVisibleUserMetadataChange(
        ChatEntryMetadata existing,
        ChatEntryMetadata merged) =>
        existing.Timestamp != merged.Timestamp ||
        existing.Presentation != merged.Presentation ||
        !AttachmentPresentationsEqual(existing.Attachments, merged.Attachments);

    private static bool AttachmentPresentationsEqual(
        IReadOnlyList<ChatAttachmentPresentation>? left,
        IReadOnlyList<ChatAttachmentPresentation>? right)
    {
        var leftCount = left?.Count ?? 0;
        var rightCount = right?.Count ?? 0;
        if (leftCount != rightCount)
            return false;
        if (leftCount == 0)
            return true;

        for (var i = 0; i < leftCount; i++)
        {
            if (left![i] != right![i])
                return false;
        }
        return true;
    }

    internal (ChatEntryMetadata Metadata, string? ActiveRunId) BuildMetadataWithRun(
        ChatMessageInfo message)
    {
        lock (_gate)
        {
            var metadata = BuildLiveMetaLocked(
                message.SessionKey!,
                message.Ts,
                message.OpenClawId,
                message.OpenClawSeq);
            _lifecycle.TryGetActiveRun(message.SessionKey!, out var runId);
            return (metadata, runId);
        }
    }

    private string? GetActiveReasoningForFinal(string threadId, string? runId)
    {
        lock (_gate)
        {
            if (_disposed || runId is null || !_timelines.TryGetValue(threadId, out var timeline) ||
                timeline.ReasoningStream is not { } stream || stream.RunId != runId)
                return null;
            return stream.Items.LastOrDefault() is { Receipt: null, Text: { Length: > 0 } } item
                ? item.Text : null;
        }
    }

    internal ChatDataSnapshot? RetireAssistantStream(
        string threadId,
        string runId,
        ChatProjectionContext context,
        ChatRuntimeGeneration generation)
    {
        lock (_gate)
        {
            if (_disposed ||
                !IsRuntimeGenerationCurrent(threadId, generation) ||
                _lifecycle.IsThreadSuppressed(threadId) ||
                !_timelines.TryGetValue(threadId, out var current))
                return null;

            ApplyEventLocked(threadId, new ChatAssistantStreamRetireEvent(runId), null);
            return ReferenceEquals(current, _timelines[threadId]) ? null : BuildSnapshotLocked(context);
        }
    }

    internal ChatAssistantTransition ApplyAssistant(
        ChatMessageInfo message,
        string assistantText,
        ChatProjectionContext context,
        ChatRuntimeGeneration generation,
        ChatAssistantContentPresentation? assistantContent = null)
    {
        var threadId = message.SessionKey!;
        lock (_gate)
        {
            if (!IsRuntimeGenerationCurrent(threadId, generation) ||
                _lifecycle.IsCancelledRun(message.RunId) ||
                _lifecycle.IsThreadSuppressed(threadId) ||
                !message.IsTerminal && IsTerminalRunDuringNewerTurnLocked(threadId, message.RunId) ||
                message.IsFinal && _lifecycle.HasUnsuccessfulTerminal(threadId, message.RunId))
            {
                return new(false, true, null, null, null, false);
            }
            _lifecycle.TryGetActiveRun(threadId, out var activeRunId);
            var isTerminal = message.IsTerminal;
            var hasContent = assistantText.Length > 0 || assistantContent is not null ||
                message.ContentParts.Any(part => part.Kind is ChatMessageContentPartKind.Tool or ChatMessageContentPartKind.Reasoning);
            var pendingRunIds = _queue.RunIdsForThread(threadId);
            if (isTerminal && !hasContent &&
                (string.IsNullOrWhiteSpace(message.RunId) ||
                 activeRunId is null && pendingRunIds.Length > 0 &&
                 !pendingRunIds.Contains(message.RunId, StringComparer.Ordinal)))
            {
                Logger.Warn("[ChatProvider] Dropping unowned content-free terminal.");
                return new(false, true, null, activeRunId, null, false);
            }
            var terminalState = message.Yielded ? "yielded" : message.State?.ToLowerInvariant();
            var previousTerminal = _lifecycle.ChatTerminalState(threadId, message.RunId);
            if (isTerminal && previousTerminal is not null &&
                previousTerminal != terminalState)
                return new(false, true, null, activeRunId, null, false);
            var completesTurn = isTerminal && previousTerminal is null;
            var attributedRunId = message.RunId is { Length: > 0 } envelopeRunId
                ? envelopeRunId
                : SavedReplyForCurrentSessionLocked(threadId, message);
            var backgroundFinal = isTerminal && !string.IsNullOrWhiteSpace(attributedRunId) &&
                (activeRunId is not null && !string.Equals(activeRunId, attributedRunId, StringComparison.Ordinal) ||
                 IsTerminalRunDuringNewerTurnLocked(threadId, attributedRunId));
            // A hello final can arrive after the queued follow-up starts. Its timestamp
            // is still before that run, so it must not clear the follow-up.
            if (!backgroundFinal &&
                isTerminal &&
                string.IsNullOrWhiteSpace(attributedRunId) &&
                activeRunId is not null &&
                GetOrCreateTimelineLocked(threadId).TurnActive &&
                message.Ts is long lateTimestamp &&
                _lifecycle.ActiveRunStartedAfter(threadId, lateTimestamp) &&
                _reset.SettledFloorRunId(threadId) is { Length: > 0 } settledRun &&
                !string.Equals(settledRun, activeRunId, StringComparison.Ordinal) &&
                _lifecycle.IsTerminalRun(threadId, settledRun))
            {
                backgroundFinal = true;
                attributedRunId = settledRun;
            }
            // A trailing reply with no run id can still name the settled run by its
            // timestamp floor. It must not settle a newer turn that has no lifecycle
            // start yet. Keep the text and leave that turn active.
            if (!backgroundFinal &&
                isTerminal &&
                string.IsNullOrWhiteSpace(message.RunId) &&
                activeRunId is null &&
                GetOrCreateTimelineLocked(threadId) is { TurnActive: true } openTurn &&
                message.Ts is long finalTimestamp &&
                _reset.SettledFloorRunId(threadId) is { Length: > 0 } settledBeforeStart &&
                _lifecycle.IsTerminalRun(threadId, settledBeforeStart) &&
                (_reset.IsPreResetTimestamp(threadId, finalTimestamp) ||
                 openTurn.TurnStartedAt is { } followUpStarted &&
                 finalTimestamp < followUpStarted.ToUnixTimeMilliseconds()))
            {
                backgroundFinal = true;
                attributedRunId = settledBeforeStart;
            }
            if (!backgroundFinal &&
                message.IsTranscriptSnapshot &&
                !message.IsFinal &&
                attributedRunId is { Length: > 0 } savedRun &&
                IsTerminalRunDuringNewerTurnLocked(threadId, savedRun) &&
                (assistantText.Length > 0 || assistantContent is not null ||
                 message.ContentParts.Any(part => part.Kind is ChatMessageContentPartKind.Tool or ChatMessageContentPartKind.Reasoning)))
            {
                backgroundFinal = true;
            }
            if (isTerminal && !string.IsNullOrWhiteSpace(attributedRunId) &&
                IsTerminalAssistantRetransmitLocked(message, assistantText, assistantContent,
                    attributedRunId,
                    includeCompleted: previousTerminal is not null))
                return new(false, true, null, activeRunId, null, false);
            // Identityless media-only frames bypass text classification after
            // background retransmissions have been checked against run and media.
            var disposition = assistantText.Length == 0 &&
                (assistantContent is not null || message.IsTerminal) &&
                string.IsNullOrEmpty(message.OpenClawId) &&
                message.OpenClawSeq is null
                ? AssistantQueueFrameDisposition.Render
                : ClassifyAssistantQueueFrameLocked(
                    message,
                    assistantText,
                    allowSnapshotRefinement: message.IsFinal && IsCurrentSnapshotRefinementLocked(message));
            var ownsTerminal = isTerminal && !string.IsNullOrWhiteSpace(message.RunId) &&
                (activeRunId == message.RunId || pendingRunIds.Contains(message.RunId, StringComparer.Ordinal));
            if (disposition != AssistantQueueFrameDisposition.Render && !ownsTerminal)
                return new(false, backgroundFinal, null, activeRunId, null, false);
            if (!isTerminal && !message.IsTranscriptSnapshot && IsLateNonFinalAssistantFrame(threadId))
            {
                Logger.Warn($"[ChatProvider] Dropping late non-final assistant frame after completed turn for threadId='{threadId}' len={assistantText.Length}");
                return new(false, true, null, activeRunId, null, false);
            }
            if (!backgroundFinal &&
                (!message.IsTranscriptSnapshot || isTerminal) &&
                _queue.IsLocallyInitiated(threadId) &&
                _queue.TryGetSingleSendingMessage(threadId, out var queued) &&
                !_lifecycle.HasActiveRun(threadId) &&
                !_queue.IsAssistantFallbackPromoted(threadId))
            {
                PromoteQueuedMessageLocked(threadId, queued.Id);
            }

            var metadata = BuildLiveMetaLocked(
                threadId,
                message.Ts,
                message.OpenClawId,
                message.OpenClawSeq,
                assistantContent: assistantContent) with
                {
                    Presentation = message.Presentation,
                    LiveRunId = message.RunId ?? activeRunId,
                    TranscriptSessionId = message.TranscriptSessionId,
                    TranscriptRunId = SavedReplyRunId(message),
                };
            var hasUsage = message.InputTokens is not null ||
                           message.OutputTokens is not null ||
                           message.ResponseTokens is not null ||
                           message.ContextPercent is not null;
            if (hasUsage)
            {
                var contextTokens = _presentation.ContextTokensForThread(threadId);
                metadata = metadata with
                {
                    InputTokens = message.InputTokens ?? metadata.InputTokens,
                    OutputTokens = message.OutputTokens ?? metadata.OutputTokens,
                    ResponseTokens = message.ResponseTokens ?? metadata.ResponseTokens,
                    ContextPercent = message.ContextPercent ?? metadata.ContextPercent,
                    ContextTokens = contextTokens is > 0
                        ? contextTokens
                        : metadata.ContextTokens,
                };
            }
            if (backgroundFinal)
            {
                if (assistantText.Length == 0 && assistantContent is null)
                    return new(false, true, null, activeRunId, null, false);
                if (!message.IsFinal && !message.IsTranscriptSnapshot)
                    return new(false, true, null, activeRunId, null, false);
                if (assistantText.Length > 0 &&
                    TranscriptReplyAlreadyVisibleLocked(
                        threadId, attributedRunId, assistantText, assistantContent, message))
                    return new(false, true, BuildSnapshotLocked(context), activeRunId, null, false);
                metadata = metadata with { BackgroundFinalRunId = attributedRunId };
                if (message.ContentParts.Any(part =>
                        part.Kind is ChatMessageContentPartKind.Tool or ChatMessageContentPartKind.Reasoning))
                {
                    ApplySettledRowsBeforeFrontierLocked(threadId, () =>
                    {
                        if (assistantText.Length > 0)
                            ApplyEventLocked(threadId, new ChatBackgroundFinalEvent(assistantText), metadata);
                        ApplySettledTranscriptRowsLocked(message, metadata);
                    });
                }
                else
                {
                    ApplyEventLocked(threadId, new ChatBackgroundFinalEvent(assistantText), metadata);
                }
                return new(false, true, BuildSnapshotLocked(context), activeRunId, null, false);
            }

            var timeline = GetOrCreateTimelineLocked(threadId);
            // End preserves a streaming frontier for late-final merging. That
            // presentation flag must not grant a snapshot a new execution turn.
            var reconcileCompleted = !timeline.TurnActive && activeRunId is null &&
                (timeline.TurnEndedAt is not null ||
                 _lifecycle.IsTerminalRun(threadId, message.RunId) ||
                 timeline.Entries.LastOrDefault() is { Kind: ChatTimelineItemKind.Assistant });
            if (message.HasDisplayContentOverride && message.RunId is { Length: > 0 } retiringRun &&
                (previousTerminal is null || assistantText.Length == 0 && assistantContent is null))
                ApplyEventLocked(threadId, new ChatAssistantStreamRetireEvent(retiringRun), null);
            if (hasContent && disposition == AssistantQueueFrameDisposition.Render)
                ApplyAssistantContentLocked(message, assistantText, metadata,
                    activatesTurn: !message.IsTranscriptSnapshot && !reconcileCompleted);
            SnapshotAssistantUsageFrameLocked(threadId, metadata);
            string? completedRunId = null;
            if (completesTurn)
            {
                completedRunId = _lifecycle.CompleteChatTerminal(threadId, message.RunId,
                    terminalState!);
                _reset.CompleteRun(threadId, completedRunId);
                if (!_queue.HasSendingMessages(threadId))
                    _queue.ClearLocallyInitiated(threadId);
                var session = _presentation.ResolveSessionForThread(threadId, context.MainSessionKey);
                if (session is not null)
                    SnapshotLatestAssistantUsageLocked(session, threadId, authoritative: false);
                ApplyEventLocked(threadId, new ChatTurnEndEvent(), metadata: null);
                if (hasContent || !message.IsFinal || message.HasDisplayContentOverride)
                    _timelines[threadId] = _timelines[threadId] with { ReconcilableAssistantId = null };
                if (string.Equals(message.State, "error", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(message.ErrorMessage) &&
                    !_timelines[threadId].Entries.Any(entry =>
                        entry.Kind == ChatTimelineItemKind.Status &&
                        GetOrCreateThreadMetaLocked(threadId).GetValueOrDefault(entry.Id)?
                            .Presentation?.RunFailure?.RunId == message.RunId) &&
                    !HasRunErrorStatusLocked(threadId, message.RunId, message.ErrorMessage))
                    ApplyEventLocked(threadId, new ChatErrorEvent(
                        NativeToolProjector.SanitizeToolDisplayValue(message.ErrorMessage) ?? ""),
                        BuildLiveMetaLocked(threadId, message.Ts) with { LiveRunId = message.RunId });
            }
            return new(true, !hasContent || !message.IsFinal || message.Yielded ||
                message.IsTranscriptSnapshot && !isTerminal,
                BuildSnapshotLocked(context), activeRunId, completedRunId, completesTurn);
        }
    }

    /// <summary>
    /// True when this run's lifecycle or job failure already put the same Gateway explanation on the timeline,
    /// so the terminal chat frame that repeats it must not add a second status.
    /// </summary>
    private bool HasRunErrorStatusLocked(string threadId, string? runId, string errorMessage)
    {
        if (string.IsNullOrEmpty(runId))
            return false;
        var shown = ChatContentFormatting.TruncateForChatEntry(
            ChatEventMapper.SanitizeGatewayErrorText(errorMessage));
        var metadata = GetOrCreateThreadMetaLocked(threadId);
        return _timelines[threadId].Entries.Any(entry =>
            entry.Kind == ChatTimelineItemKind.Status &&
            entry.Tone == ChatTone.Error &&
            string.Equals(entry.Text, shown, StringComparison.Ordinal) &&
            metadata.GetValueOrDefault(entry.Id)?.LiveRunId == runId);
    }

    private void ApplySettledRowsBeforeFrontierLocked(string threadId, Action apply)
    {
        var before = GetOrCreateTimelineLocked(threadId);
        var knownIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in before.Entries)
            knownIds.Add(entry.Id);
        _timelines[threadId] = before with { ActiveAssistantId = null };
        apply();
        var after = GetOrCreateTimelineLocked(threadId);
        var kept = after.Entries.RemoveAll(entry => !knownIds.Contains(entry.Id));
        var added = after.Entries.RemoveAll(entry => knownIds.Contains(entry.Id));
        var insertAt = before.ActiveAssistantId is { } parkedId
            ? kept.FindIndex(entry => entry.Id == parkedId)
            : -1;
        _timelines[threadId] = after with
        {
            Entries = insertAt >= 0 ? kept.InsertRange(insertAt, added) : after.Entries,
            ActiveAssistantId = before.ActiveAssistantId,
            ActiveReasoningId = before.ActiveReasoningId,
            ReasoningStream = before.ReasoningStream,
            ActiveToolCallId = before.ActiveToolCallId,
            ActiveToolCalls = before.ActiveToolCalls,
            PendingToolPresentations = before.PendingToolPresentations,
            PendingToolOutcomes = before.PendingToolOutcomes,
            TerminalToolCorrelations = before.TerminalToolCorrelations,
            ToolLegacyTurn = before.ToolLegacyTurn,
            TurnActive = before.TurnActive,
            TurnStartedAt = before.TurnStartedAt,
            TurnEndedAt = before.TurnEndedAt,
            TurnGeneration = before.TurnGeneration,
            ReconcilableAssistantId = before.ReconcilableAssistantId,
            ProgressText = before.ProgressText,
            ProgressRetryAtMs = before.ProgressRetryAtMs,
            RunUsage = before.RunUsage,
        };
    }

    private void ApplySettledTranscriptRowsLocked(ChatMessageInfo message, ChatEntryMetadata metadata)
    {
        var threadId = message.SessionKey;
        foreach (var part in ChatHistoryReplayProjection.Project([message]).OrderBy(part => part.IsReasoning))
        {
            if (part.IsReasoning && part.Text.Length > 0)
            {
                ApplyEventLocked(threadId,
                    new ChatReasoningEvent(
                        ChatContentFormatting.TruncateForChatEntry(part.Text),
                        part.Presentation,
                        AttachToAssistant: true,
                        ActivatesTurn: false),
                    metadata with { Presentation = part.Presentation });
                ApplyEventLocked(threadId, new ChatReasoningEndEvent(), null);
                continue;
            }
            foreach (var tool in part.ToolContent)
            {
                foreach (var toolEvent in ChatEventMapper.MapContentTool(
                    tool,
                    message.Presentation.RunId ?? message.RunId ?? metadata.TranscriptRunId,
                    _history.ResolveSessionId(threadId)))
                {
                    ApplyEventLocked(
                        threadId,
                        ChatContentFormatting.TruncateChatEvent(toolEvent),
                        metadata with { Presentation = part.Presentation });
                }
            }
        }
    }

    private void ApplyAssistantContentLocked(
        ChatMessageInfo message,
        string assistantText,
        ChatEntryMetadata metadata,
        bool activatesTurn)
    {
        var threadId = message.SessionKey;
        var activeReasoning = message.IsTerminal &&
            !message.ContentParts.Any(part => part.Kind == ChatMessageContentPartKind.Reasoning)
                ? GetActiveReasoningForFinal(threadId, message.RunId) : null;
        if (message.ContentParts.Any(part => part.Phase is not null || part.TextSignatureId is not null ||
                part.Kind is ChatMessageContentPartKind.Tool or ChatMessageContentPartKind.Reasoning))
        {
            foreach (var part in ChatHistoryReplayProjection.Project([message]).OrderBy(part => part.IsReasoning))
            {
                var partMetadata = metadata with
                {
                    Presentation = part.Presentation,
                    AssistantContent = ChatAssistantContentProjector.Project(part.AssistantContentParts),
                };
                if (part.IsReasoning)
                {
                    if (message.IsTerminal)
                    {
                        ApplyEventLocked(threadId,
                            new ChatReasoningEvent(ChatContentFormatting.TruncateForChatEntry(part.Text),
                                part.Presentation, AttachToAssistant: true, ActivatesTurn: activatesTurn),
                            partMetadata);
                        ApplyEventLocked(threadId, new ChatReasoningEndEvent(), null);
                    }
                    continue;
                }
                if (!ChatMessageInfo.IsSilentAssistantDirective(message.Role, part.Text) &&
                    (part.Text.Length > 0 || partMetadata.AssistantContent is not null))
                {
                    ApplyEventLocked(threadId,
                        new ChatMessageEvent(
                            ChatContentFormatting.RepairContentBlockSeams(
                                ChatContentFormatting.TruncateForChatEntry(part.Text)),
                            ReconcilePrevious: true,
                            IsStreaming: !message.IsTerminal && activatesTurn,
                            Presentation: part.Presentation, IsContentPart: true,
                            ReplacesStreamText: message.ReplacesStreamText && part.IsFirstPart,
                            ActivatesTurn: activatesTurn),
                        partMetadata);
                }
                foreach (var tool in part.ToolContent)
                {
                    foreach (var toolEvent in ChatEventMapper.MapContentTool(tool,
                        message.Presentation.RunId ?? message.RunId, _history.ResolveSessionId(threadId)))
                    {
                        var mapped = toolEvent is ChatToolStartEvent start
                            ? start with { ActivatesTurn = activatesTurn }
                            : toolEvent;
                        var toolMetadata = toolEvent is ChatToolStartEvent { ToolName: "sessions_yield" } &&
                            message.Ts > 0
                                ? partMetadata with
                                {
                                    HandoffStartTimestampMs = message.Ts,
                                    HandoffStartFromProducer = !message.IsTranscriptSnapshot,
                                    HandoffStartFromTranscript = message.IsTranscriptSnapshot,
                                }
                                : partMetadata;
                        ApplyEventLocked(threadId, ChatContentFormatting.TruncateChatEvent(mapped), toolMetadata);
                    }
                }
            }
        }
        else
        {
            ApplyEventLocked(threadId,
                new ChatMessageEvent(assistantText, ReconcilePrevious: true,
                    IsStreaming: !message.IsTerminal && activatesTurn,
                    Presentation: message.Presentation, ReplacesStreamText: message.ReplacesStreamText,
                    ActivatesTurn: activatesTurn),
                metadata);
        }
        if (activeReasoning is not null)
        {
            ApplyEventLocked(threadId,
                new ChatReasoningEvent(activeReasoning, message.Presentation with { Phase = null },
                    AttachToAssistant: true, ActivatesTurn: activatesTurn),
                metadata);
            ApplyEventLocked(threadId, new ChatReasoningEndEvent(), null);
        }
    }

    private bool TranscriptReplyAlreadyVisibleLocked(
        string threadId,
        string? runId,
        string text,
        ChatAssistantContentPresentation? content,
        ChatMessageInfo message)
    {
        if (string.IsNullOrEmpty(runId) ||
            !_timelines.TryGetValue(threadId, out var timeline) ||
            !_entryMeta.TryGetValue(threadId, out var metadata))
            return false;
        foreach (var entry in timeline.Entries)
        {
            if (entry.Kind != ChatTimelineItemKind.Assistant ||
                entry.Text != text ||
                !metadata.TryGetValue(entry.Id, out var existing) ||
                (existing.TranscriptRunId != runId && existing.BackgroundFinalRunId != runId) ||
                !SameReplyIdentity(existing, message) ||
                !ChatAssistantContentProjector.HasSameMedia(existing.AssistantContent, content))
            {
                continue;
            }
            if (string.IsNullOrEmpty(existing.GatewayMessageId) &&
                message.OpenClawId is { Length: > 0 } savedId)
            {
                metadata[entry.Id] = existing with
                {
                    GatewayMessageId = savedId,
                    OpenClawSeq = message.OpenClawSeq ?? existing.OpenClawSeq,
                };
            }
            else if (existing.OpenClawSeq is null && message.OpenClawSeq is { } savedSeq)
            {
                metadata[entry.Id] = existing with { OpenClawSeq = savedSeq };
            }
            return true;
        }
        return false;
    }

    private static bool SameReplyIdentity(ChatEntryMetadata existing, ChatMessageInfo incoming)
    {
        if (incoming.OpenClawId is { Length: > 0 } incomingId &&
            existing.GatewayMessageId is { Length: > 0 } existingId &&
            !string.Equals(incomingId, existingId, StringComparison.Ordinal))
            return false;
        return incoming.OpenClawSeq is not { } incomingSeq ||
            existing.OpenClawSeq is not { } existingSeq ||
            incomingSeq == existingSeq;
    }

    private bool IsTerminalAssistantRetransmitLocked(
        ChatMessageInfo message,
        string text,
        ChatAssistantContentPresentation? content,
        string runId,
        bool includeCompleted)
    {
        if (!string.IsNullOrEmpty(message.OpenClawId) || message.OpenClawSeq is not null ||
            !_timelines.TryGetValue(message.SessionKey!, out var timeline) ||
            !_entryMeta.TryGetValue(message.SessionKey!, out var metadata))
            return false;

        return timeline.Entries.Any(entry =>
            entry.Kind == ChatTimelineItemKind.Assistant && entry.Text == text &&
            metadata.TryGetValue(entry.Id, out var existing) &&
            (entry.IsBackgroundFinal && existing.BackgroundFinalRunId == runId ||
             includeCompleted && existing.LiveRunId == runId &&
                 (entry.Presentation ?? existing.Presentation) is not { Phase: "commentary" } and not { StopReason: "toolUse" }) &&
            ChatAssistantContentProjector.HasSameMedia(existing.AssistantContent, content));
    }

    private bool IsTerminalRunDuringNewerTurnLocked(string threadId, string? runId) =>
        _lifecycle.IsTerminalRun(threadId, runId) &&
        _timelines.TryGetValue(threadId, out var timeline) && timeline.TurnActive &&
        (!_lifecycle.TryGetActiveRun(threadId, out var activeRunId) ||
         !string.Equals(activeRunId, runId, StringComparison.Ordinal));

    internal string? ResolveAgentEventThread(AgentEventInfo evt)
    {
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(evt.SessionKey))
                return evt.SessionKey;
            return string.Equals(evt.Stream, "usage", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(evt.RunId)
                    ? _lifecycle.ThreadForActiveRun(evt.RunId) : null;
        }
    }

    internal ChatAgentEventTransition ProcessAgentEvent(
        AgentEventInfo evt,
        string threadId,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            var gate = GateAgentEventLocked(evt, threadId, context);
            if (!gate.Process)
            {
                // A rejected opening start must not leave its retained terminal for a later run.
                _reset.TakeOpenedTerminal(threadId, runId: null);
                return new(
                    Process: false,
                    gate.ReloadHistory,
                    gate.DroppedTerminalReason,
                    DeferredAbortRunId: null,
                    DeferredAbortCount: 0,
                    CompletedRunId: null,
                    CompletionPhase: null,
                    FetchRemoteUser: false,
                    AllowRemoteTurn: false,
                    WasAborted: false,
                    Suppressed: false,
                    MappedEvent: null,
                    ToolMetadata: null,
                    Snapshots: [],
                    gate.OpenedLifecycle,
                    CurrentRuntimeGenerationLocked(threadId));
            }

            var run = UpdateRunTrackingLocked(evt, threadId, context);
            var snapshots = new List<ChatDataSnapshot>();
            if (run.Snapshot is not null)
                snapshots.Add(run.Snapshot);

            var suppressed = _lifecycle.ShouldSuppress(threadId, evt.RunId);
            ChatEvent? mapped = null;
            ChatToolMetadataWrite? toolMetadata = null;
            if (!suppressed)
            {
                var mapping = ChatEventMapper.Map(evt);
                mapped = mapping.Event;
                if (mapped is ChatPreambleEvent preamble)
                {
                    var active = _lifecycle.TryGetActiveRun(threadId, out var activeRun) ? activeRun : null;
                    var pendingRuns = _queue.RunIdsForThread(threadId);
                    if (active is not null && active != preamble.RunId ||
                        active is null && pendingRuns.Length > 0 && !pendingRuns.Contains(preamble.RunId))
                        mapped = null;
                    else if (preamble.ItemId is not null &&
                        GetOrCreateTimelineLocked(threadId).Entries.Any(entry =>
                            entry.Presentation?.RunId == preamble.RunId && entry.Presentation.StreamItemId == preamble.ItemId &&
                            GetOrCreateThreadMetaLocked(threadId).GetValueOrDefault(entry.Id)?.OpenClawSeq is not null))
                        mapped = null;
                    else if (preamble.Complete && preamble.Text.Length > 0)
                        TryPromoteQueuedMessageOnLocalTurnStartLocked(evt, threadId);
                }
                if (mapping.Approval is { } approval &&
                    !_approval.MarkSeen(approval.RequestId, approval.AlternateId))
                {
                    mapped = null;
                }

                if (mapped is not null)
                {
                    var timestampMs = ChatEventMapper.ProducerTimestampMs(evt.Ts) ?? 0;
                    var metadata = BuildLiveMetaLocked(threadId, timestampMs) with { LiveRunId = evt.RunId };
                    if (mapped is ChatToolStartEvent
                        {
                            ToolName: "sessions_yield",
                            IsExecutionStart: true,
                        } handoffStart)
                    {
                        metadata = metadata with
                        {
                            HandoffStartTimestampMs = handoffStart.ProducerStartedAtMs,
                            HandoffStartFromProducer = handoffStart.ProducerStartedAtMs is > 0,
                        };
                    }
                    ApplyEventLocked(
                        threadId,
                        ChatContentFormatting.TruncateChatEvent(mapped),
                        metadata);
                    toolMetadata = BuildToolMetadataWriteLocked(
                        threadId,
                        mapped,
                        timestampMs);
                    snapshots.Add(BuildSnapshotLocked(context));
                }
                else if (TryResolveTerminalApprovalLocked(evt, threadId))
                {
                    snapshots.Add(BuildSnapshotLocked(context));
                }
            }

            var retained = ApplyOpenedResetTerminalLocked(threadId, evt.RunId, context);
            if (retained?.Snapshot is { } settledSnapshot)
                snapshots.Add(settledSnapshot);
            return new(
                Process: true,
                ReloadHistory: false,
                run.DroppedTerminalReason,
                run.DeferredAbortRunId,
                run.DeferredAbortCount,
                retained?.CompletedRunId ?? run.CompletedRunId,
                retained?.CompletionPhase ?? run.CompletionPhase,
                run.FetchRemoteUser,
                run.AllowRemoteTurn,
                retained?.WasAborted ?? run.WasAborted,
                suppressed,
                mapped,
                toolMetadata,
                snapshots.ToArray(),
                gate.OpenedLifecycle,
                CurrentRuntimeGenerationLocked(threadId));
        }
    }

    private ChatToolMetadataWrite? BuildToolMetadataWriteLocked(
        string threadId,
        ChatEvent mapped,
        long timestampMs)
    {
        string toolName;
        string label;
        string? toolCallId;
        System.Text.Json.Nodes.JsonObject? toolArgs;
        ChatToolIdentityStrength identityStrength;
        string? runId;
        switch (mapped)
        {
            case ChatToolStartEvent start
                when !string.IsNullOrWhiteSpace(start.ToolName):
                toolName = start.ToolName;
                label = start.Text;
                toolCallId = start.ToolCallId;
                toolArgs = start.ToolArgs;
                identityStrength = start.IdentityStrength;
                runId = start.RunId;
                break;
            case ChatToolPresentationEvent presentation:
                toolName = presentation.ToolName;
                label = NativeToolProjector.FirstToolDisplayValue(
                    presentation.ToolArgs);
                toolCallId = presentation.ParentToolCallId;
                toolArgs = presentation.ToolArgs;
                identityStrength = presentation.IdentityStrength;
                runId = presentation.RunId;
                break;
            default:
                return null;
        }

        var legacyTurn = ResolveToolCacheLegacyTurnLocked(
            threadId,
            mapped,
            runId,
            toolCallId);
        return new ChatToolMetadataWrite(
            threadId,
            _history.ResolveSessionId(threadId) ?? threadId,
            GetResetVersionLocked(threadId),
            timestampMs,
            toolName,
            label,
            toolCallId,
            toolArgs,
            identityStrength,
            runId,
            legacyTurn);
    }

    private long ResolveToolCacheLegacyTurnLocked(
        string threadId,
        ChatEvent mapped,
        string? runId,
        string? toolCallId)
    {
        if (!string.IsNullOrWhiteSpace(runId))
            return 0;
        if (!_timelines.TryGetValue(threadId, out var timeline))
            return ChatTimelineState.Initial().ToolLegacyTurn;
        if (string.IsNullOrWhiteSpace(toolCallId))
            return timeline.ToolLegacyTurn;

        if (mapped is ChatToolPresentationEvent)
        {
            var pendingKey = timeline.PendingToolPresentations?.Keys
                .Where(key => key.RunId is null &&
                    string.Equals(
                        key.ToolCallId,
                        toolCallId,
                        StringComparison.Ordinal))
                .OrderByDescending(key => key.LegacyTurn)
                .FirstOrDefault();
            if (pendingKey is { ToolCallId.Length: > 0 })
                return pendingKey.Value.LegacyTurn;
        }

        for (var i = timeline.Entries.Count - 1; i >= 0; i--)
        {
            var entry = timeline.Entries[i];
            if (entry.Kind != ChatTimelineItemKind.ToolCall ||
                entry.ToolRunId is not null)
            {
                continue;
            }
            if (string.Equals(
                    entry.ToolCallId,
                    toolCallId,
                    StringComparison.Ordinal) ||
                entry.ToolCorrelationIds?.Contains(toolCallId) == true)
            {
                return entry.ToolLegacyTurn;
            }
        }
        return timeline.ToolLegacyTurn;
    }

    private ChatAgentEventGate GateAgentEventLocked(
        AgentEventInfo evt,
        string threadId,
        ChatProjectionContext context)
    {
        var resetGate = _reset.EvaluateAgentEvent(evt, threadId);
        ChatOpenedLifecycleTransition? openedLifecycle = null;
        if (resetGate.OpenedLifecycleStart is { } openedStart &&
            ChatEventMapper.IsLifecycleStart(openedStart))
        {
            ApplyOpenedResetLifecycleStartLocked(
                threadId,
                openedStart);
        }
        else
        {
            openedLifecycle = ApplyBufferedLifecycleOpenLocked(
                threadId,
                resetGate.OpenedLifecycleStart,
                allowRemoteTurn: false,
                context);
        }
        if (resetGate.Drop)
        {
            // Reset consumes the ignored run's terminal to reload history. Keep
            // fencing that run's chat frames, which can arrive after the terminal.
            if (resetGate.ReloadHistory && !string.IsNullOrWhiteSpace(evt.RunId))
                _lifecycle.RetireResetRun(evt.RunId);
            return new(
                false,
                resetGate.ReloadHistory,
                null,
                openedLifecycle);
        }
        // A retired run's terminal was already handled, and a replayed start for
        // an aborted run must not replace the current run. A retired run may only
        // close the permission it left pending; it cannot add requests or output.
        // Normally completed runs may still repair retained, identity-matched tools.
        if ((_lifecycle.IsRetiredCancelledRun(evt.RunId) ||
             _lifecycle.IsTerminalRun(threadId, evt.RunId) &&
             !CanApplyTerminalUpdateLocked(evt, threadId)) &&
            !IsPendingTerminalApprovalLocked(evt, threadId, out _) ||
            ChatEventMapper.IsLifecycleStart(evt) && _lifecycle.IsRunAborted(evt.RunId))
        {
            Logger.Debug($"[ChatProvider] Dropping stale-run agent event for threadId='{threadId}' stream='{evt.Stream}'");
            return new(false, false, null, openedLifecycle);
        }
        if (ShouldDropTerminalAgentEventLocked(
                evt,
                threadId,
                out var droppedReason))
        {
            return new(
                false,
                false,
                droppedReason,
                openedLifecycle);
        }
        return new(
            true,
            false,
            null,
            openedLifecycle);
    }

    private bool CanApplyTerminalUpdateLocked(AgentEventInfo evt, string threadId)
    {
        if (_lifecycle.IsCancelledRun(evt.RunId) ||
            !_timelines.TryGetValue(threadId, out var timeline))
            return false;
        var mapped = ChatEventMapper.Map(evt).Event;
        return ChatTimelineReducer.CanApplyRetainedToolEvent(timeline, mapped) ||
            !timeline.TurnActive && mapped is ChatRunUsageEvent usage &&
            timeline.RunUsage?.RunId == usage.RunId;
    }

    private ChatRunTransition UpdateRunTrackingLocked(
        AgentEventInfo evt,
        string threadId,
        ChatProjectionContext context,
        bool keepResetRunFloor = false)
    {
        string? deferredAbortRunId = null;
        var deferredAbortCount = 0;
        ChatTerminalEventDropReason? droppedReason = null;
        string? completionPhase = null;
        var fetchRemoteUser = false;
        var allowRemoteTurn = false;
        var wasAborted = false;
        ChatDataSnapshot? snapshot = null;

        if (string.Equals(
                    evt.Stream,
                    "lifecycle",
                    StringComparison.OrdinalIgnoreCase) &&
                evt.Data.ValueKind == System.Text.Json.JsonValueKind.Object &&
                evt.Data.TryGetProperty("phase", out var phaseProperty))
            {
                var phase = phaseProperty.GetString()?.ToLowerInvariant();
                if (phase == "start")
                {
                    allowRemoteTurn =
                        !_queue.IsLocallyInitiated(threadId) &&
                        !_lifecycle.IsThreadSuppressed(threadId) &&
                        !_lifecycle.HasPendingAbort(threadId);
                    if (!string.IsNullOrEmpty(evt.RunId))
                    {
                        _lifecycle.StartRun(
                            threadId,
                            evt.RunId,
                            _history.ResolveSessionId(threadId),
                            ChatEventMapper.ProducerTimestampMs(evt.Ts) ?? 0);
                        fetchRemoteUser = !_queue.IsLocallyInitiated(threadId);
                        var pendingCount =
                            _lifecycle.TakePendingAbortCount(threadId);
                        if (pendingCount > 0)
                        {
                            _lifecycle.MarkDeferredAbort(
                                threadId,
                                evt.RunId);
                            deferredAbortRunId = evt.RunId;
                            deferredAbortCount = pendingCount;
                        }
                    }
                    if (TryPromoteQueuedMessageOnLocalTurnStartLocked(evt, threadId))
                        snapshot = BuildSnapshotLocked(context);
                }
                else if (phase is "end" or "error")
                {
                    _lifecycle.RecordLifecycleOutcome(threadId, evt.RunId, phase);
                    completionPhase = phase;
                    wasAborted = _lifecycle.IsRunAborted(evt.RunId);
                    _reset.CompleteRun(threadId, evt.RunId, keepResetRunFloor);
                    _lifecycle.RemoveAbortedRun(evt.RunId);
                    _lifecycle.RemoveActiveRun(threadId);
                    _lifecycle.ClearThreadSuppression(threadId);
                    _queue.RemoveRunMappingByRunId(threadId, evt.RunId);
                    if (!_queue.HasPendingMessages(threadId))
                        _queue.ClearLocallyInitiated(threadId);
                    var pendingCount =
                        _lifecycle.TakePendingAbortCount(threadId);
                    if (pendingCount > 0)
                    {
                        deferredAbortRunId = evt.RunId;
                        deferredAbortCount = pendingCount;
                    }
                }
            }
            else if (string.Equals(
                         evt.Stream,
                         "job",
                         StringComparison.OrdinalIgnoreCase) &&
                     evt.Data.ValueKind == System.Text.Json.JsonValueKind.Object &&
                     evt.Data.TryGetProperty("state", out var stateProperty))
            {
                var phase = stateProperty.GetString()?.ToLowerInvariant();
                if (phase is "done" or "error")
                {
                    _lifecycle.RecordLifecycleOutcome(threadId, evt.RunId, phase == "error" ? "error" : "end");
                    completionPhase = phase == "done" ? "end" : "error";
                    wasAborted = _lifecycle.IsRunAborted(evt.RunId);
                    _reset.CompleteRun(threadId, evt.RunId, keepResetRunFloor);
                    if (!string.IsNullOrWhiteSpace(evt.RunId))
                    {
                        _lifecycle.RemoveAbortedRun(evt.RunId);
                        _queue.RemoveRunMappingByRunId(threadId, evt.RunId);
                    }
                    _lifecycle.RemoveActiveRun(threadId);
                }
            }

        return new(
            deferredAbortRunId,
            deferredAbortCount,
            droppedReason,
            evt.RunId,
            completionPhase,
            fetchRemoteUser,
            allowRemoteTurn,
            wasAborted,
            snapshot);
    }

    private bool TryResolveTerminalApprovalLocked(
        AgentEventInfo evt,
        string threadId)
    {
        if (!IsPendingTerminalApprovalLocked(evt, threadId, out var terminal))
            return false;
        var timeline = GetOrCreateTimelineLocked(threadId);
        var pendingId = timeline.PendingPermission!.RequestId;
        _timelines[threadId] = ChatTimelineReducer.ResolvePermission(
            timeline,
            pendingId,
            ChatEventMapper.MapTerminalApprovalDecision(
                terminal!.Phase,
                terminal.Decision));
        return true;
    }

    private bool IsPendingTerminalApprovalLocked(
        AgentEventInfo evt,
        string threadId,
        out ChatTerminalApprovalMapping? terminal)
    {
        terminal = ChatEventMapper.MapTerminalApproval(evt);
        return terminal is not null &&
               _timelines.TryGetValue(threadId, out var timeline) &&
               timeline.PendingPermission?.RequestId is { } pendingId &&
               _approval.Matches(
                   pendingId,
                   terminal.ApprovalSlug,
                   terminal.ApprovalId);
    }

    internal void CompleteRemoteBackfill(ChatHistoryCommitToken token)
    {
        lock (_gate)
            if (_history.IsCurrent(token, GetResetVersionLocked(token.ThreadId), _disposed))
                _reset.CompleteRemoteBackfill(token.ThreadId);
    }

    internal ChatRemoteUserBackfillTransition? ApplyRemoteUserBackfill(
        ChatHistoryCommitToken token,
        string? sessionId,
        ChatMessageInfo message,
        GatewayMediaMessageProjectionResult projection,
        IReadOnlyList<ChatAttachmentPresentation> attachments,
        bool openResetGate,
        ChatProjectionContext context,
        string? settledRunId = null)
    {
        lock (_gate)
        {
            var threadId = token.ThreadId;
            if (!IsHistoryResponseCurrentLocked(token, sessionId) ||
                _reset.IsPreResetTimestamp(threadId, message.Ts))
            {
                return null;
            }
            var openedLifecycle = openResetGate
                ? ApplyBufferedLifecycleOpenLocked(
                    threadId,
                    _reset.RecordRemoteUser(threadId),
                    allowRemoteTurn: true,
                    context)
                : null;
            var metadata = BuildLiveMetaLocked(
                threadId,
                message.Ts,
                message.OpenClawId,
                message.OpenClawSeq,
                attachments: attachments);
            var turnWasActive = GetOrCreateTimelineLocked(threadId).TurnActive;
            var snapshot = ApplyProjectedRemoteUserMessageLocked(
                threadId,
                ChatContentFormatting.TruncateForChatEntry(
                    projection.HasMediaEnvelope
                        ? projection.ReconciliationText
                        : ChatMetadataStore.EscapeUntrustedAttachmentMarkerLines(
                            message.Text)),
                GatewayMediaMessageProjection.BuildAttachmentCorrelationSignature(
                    attachments),
                metadata,
                context);
            if (EndTurnReopenedBySettledRemoteUserLocked(
                    threadId,
                    turnWasActive,
                    openedLifecycle?.CompletionPhase is not null
                        ? openedLifecycle.CompletedRunId
                        : settledRunId,
                    ProducerRunId(message)))
            {
                snapshot = BuildSnapshotLocked(context);
            }
            if (snapshot is null && openedLifecycle is null)
                return null;
            return new(
                snapshot ?? BuildSnapshotLocked(context),
                openedLifecycle,
                CurrentRuntimeGenerationLocked(threadId));
        }
    }

    private bool TryPromoteQueuedMessageOnLocalTurnStartLocked(
        AgentEventInfo evt,
        string threadId)
    {
        if (!_queue.IsLocallyInitiated(threadId))
            return false;
        if (!string.IsNullOrEmpty(evt.RunId) &&
            _queue.TryResolveMessageForRun(
                threadId,
                evt.RunId,
                out var messageId))
        {
            return PromoteQueuedMessageLocked(threadId, messageId);
        }
        return string.IsNullOrEmpty(evt.RunId) &&
               _queue.TryGetSingleSendingMessage(threadId, out var queued) &&
               PromoteQueuedMessageLocked(threadId, queued.Id);
    }

    private bool ShouldDropTerminalAgentEventLocked(
        AgentEventInfo evt,
        string threadId,
        out ChatTerminalEventDropReason? droppedReason)
    {
        droppedReason = null;
        if (!TryGetTerminalAgentRunId(evt, out var runId))
            return false;
        if (string.IsNullOrWhiteSpace(runId))
        {
            droppedReason = ChatTerminalEventDropReason.MissingRunId;
            return true;
        }
        return _lifecycle.ShouldDropTerminal(
            threadId,
            runId,
            _queue.RunIdsForThread(threadId),
            _timelines.TryGetValue(threadId, out var timeline) &&
            timeline.TurnActive,
            out droppedReason);
    }

    private static bool TryGetTerminalAgentRunId(
        AgentEventInfo evt,
        out string runId)
    {
        runId = evt.RunId ?? string.Empty;
        if (evt.Data.ValueKind != System.Text.Json.JsonValueKind.Object)
            return false;
        if (string.Equals(evt.Stream, "lifecycle", StringComparison.OrdinalIgnoreCase) &&
            evt.Data.TryGetProperty("phase", out var phase))
        {
            var value = phase.GetString();
            return string.Equals(value, "end", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(value, "error", StringComparison.OrdinalIgnoreCase);
        }
        if (string.Equals(evt.Stream, "job", StringComparison.OrdinalIgnoreCase) &&
            evt.Data.TryGetProperty("state", out var state))
        {
            var value = state.GetString();
            return string.Equals(value, "done", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(value, "error", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    internal ChatDataSnapshot? SnapshotAssistantUsageFrame(
        string threadId,
        ChatEntryMetadata metadata,
        ChatProjectionContext context)
    {
        lock (_gate)
        {
            return SnapshotAssistantUsageFrameLocked(threadId, metadata)
                ? BuildSnapshotLocked(context)
                : null;
        }
    }

    private bool SnapshotAssistantUsageFrameLocked(
        string threadId,
        ChatEntryMetadata metadata)
    {
        var currentUsage = UsageValue(metadata);
        if (!_timelines.TryGetValue(threadId, out var timeline))
        {
            return false;
        }
        var contextTokens = metadata.ContextTokens;
        if (contextTokens is null || contextTokens <= 0)
            contextTokens = _presentation.ContextTokensForThread(threadId);
        for (var i = timeline.Entries.Count - 1; i >= 0; i--)
        {
            var entry = timeline.Entries[i];
            if (entry.Kind != ChatTimelineItemKind.Assistant)
                continue;
            var threadMetadata = GetOrCreateThreadMetaLocked(threadId);
            threadMetadata.TryGetValue(entry.Id, out var existing);
            var usageTimestamp = metadata.UsageSnapshotTimestamp;
            if (currentUsage is null || currentUsage <= 0)
            {
                // Final frames may only finish streamed text. Their server time
                // still fences listings prepared before the reconciled final.
                if (usageTimestamp is not { } frameTimestamp ||
                    existing?.UsageSnapshotTimestamp >= frameTimestamp)
                    return false;
                threadMetadata[entry.Id] = (existing ?? metadata) with
                {
                    UsageSnapshotTimestamp = frameTimestamp,
                };
                return true;
            }
            if (existing?.UsageSnapshotIsAuthoritative == true &&
                usageTimestamp is null &&
                existing.UsageContributionTokens == currentUsage)
                return false;
            if (existing?.UsageSnapshotTimestamp is { } latest &&
                (usageTimestamp < latest ||
                 (existing.UsageSnapshotIsAuthoritative &&
                  (usageTimestamp is null || usageTimestamp == latest))))
                return false;
            var usageSnapshot = currentUsage.Value;
            contextTokens ??= existing?.ContextTokens;
            var contextPercent = metadata.ContextPercent;
            if (contextPercent is null &&
                existing?.ResponseTokens == usageSnapshot &&
                existing.ContextTokens == contextTokens)
            {
                contextPercent = existing.ContextPercent;
            }
            var inputTokens = metadata.InputTokens ?? existing?.InputTokens;
            var outputTokens = metadata.OutputTokens ?? existing?.OutputTokens;
            var hasSameUsage = existing?.ResponseTokens == usageSnapshot &&
                existing.InputTokens == inputTokens &&
                existing.OutputTokens == outputTokens &&
                existing.UsageContributionTokens == currentUsage &&
                existing.ContextTokens == contextTokens &&
                existing.ContextPercent == contextPercent;
            // An undated duplicate preserves known measurement time, not just the freshness fence.
            var measurementTimestamp = usageTimestamp ??
                (hasSameUsage ? existing?.UsageMeasurementTimestamp : null);
            var snapshotTimestamp = usageTimestamp ?? existing?.UsageSnapshotTimestamp;
            if (hasSameUsage &&
                existing?.UsageSnapshotTimestamp == snapshotTimestamp &&
                existing?.UsageMeasurementTimestamp == measurementTimestamp)
            {
                return false;
            }
            threadMetadata[entry.Id] = (existing ?? BuildLiveMetaLocked(threadId)) with
            {
                InputTokens = inputTokens,
                OutputTokens = outputTokens,
                ResponseTokens = usageSnapshot,
                ContextPercent = contextPercent,
                ContextTokens = contextTokens,
                UsageContributionTokens = currentUsage,
                UsageMeasurementTimestamp = measurementTimestamp,
                UsageSnapshotTimestamp = snapshotTimestamp,
                UsageSnapshotIsAuthoritative = false,
            };
            return true;
        }
        return false;
    }

    private static int? UsageValue(ChatEntryMetadata metadata) =>
        metadata.ResponseTokens ??
        (metadata.InputTokens is { } input &&
         metadata.OutputTokens is { } output
            ? input + output
            : null);

    private bool TryReconcileExistingLocalQueuedUserEchoLocked(
        string threadId,
        string text,
        string attachmentCorrelationSignature,
        bool hasMediaEnvelope,
        ChatEntryMetadata confirmed)
    {
        if (!HasGatewayIdentity(confirmed) ||
            !_timelines.TryGetValue(threadId, out var timeline) ||
            !_entryMeta.TryGetValue(threadId, out var metadata))
        {
            return false;
        }

        var candidates = new List<ChatTimelineItem>();
        var echoCandidates = new List<ChatPendingEchoCandidate>();
        for (var i = timeline.Entries.Count - 1; i >= 0; i--)
        {
            var entry = timeline.Entries[i];
            if (entry.Kind != ChatTimelineItemKind.User ||
                !metadata.TryGetValue(entry.Id, out var existing) ||
                !existing.IsLocalQueuedSend ||
                !IsFreshLocalQueuedPromotion(existing, confirmed))
            {
                continue;
            }
            candidates.Add(entry);
            echoCandidates.Add(new ChatPendingEchoCandidate(
                entry.Id,
                entry.Text,
                GatewayMediaMessageProjection.BuildAttachmentCorrelationSignature(
                    existing.Attachments)));
        }

        var matchedMessageId = ChatAttachmentEchoCorrelation.SelectMatchingMessageId(
            echoCandidates,
            text,
            attachmentCorrelationSignature,
            hasMediaEnvelope);
        if (matchedMessageId is null)
            return false;

        var matched = candidates.First(candidate =>
            string.Equals(candidate.Id, matchedMessageId, StringComparison.Ordinal));
        var matchedMeta = metadata[matched.Id];
        metadata[matched.Id] = confirmed with
        {
            IsLocalQueuedSend = false,
            LocalQueuedMessageId = matchedMeta.LocalQueuedMessageId,
            Attachments = matchedMeta.Attachments,
        };
        return true;
    }

    private static bool IsFreshLocalQueuedPromotion(
        ChatEntryMetadata existing,
        ChatEntryMetadata confirmed)
    {
        if (existing.Timestamp is not { } existingTimestamp)
            return false;
        return confirmed.Timestamp is { } confirmedTimestamp
            ? (confirmedTimestamp - existingTimestamp).Duration() <=
              LocalEchoSuppressionWindow
            : DateTimeOffset.Now - existingTimestamp <= LocalEchoSuppressionWindow;
    }

    private bool ReconcileQueuedMessageEchoLocked(
        string threadId,
        string messageId,
        ChatEntryMetadata confirmed,
        string? completedRunId = null)
    {
        if (PromoteQueuedMessageLocked(threadId, messageId, confirmed, completedRunId))
            return true;
        if (!HasGatewayIdentity(confirmed) ||
            !_entryMeta.TryGetValue(threadId, out var metadata))
        {
            return false;
        }
        var match = metadata.FirstOrDefault(pair =>
            string.Equals(
                pair.Value.LocalQueuedMessageId,
                messageId,
                StringComparison.Ordinal));
        if (string.IsNullOrEmpty(match.Key))
            return false;
        metadata[match.Key] = confirmed with
        {
            IsLocalQueuedSend = false,
            LocalQueuedMessageId = messageId,
            Attachments = match.Value.Attachments,
        };
        return true;
    }

    private AssistantQueueFrameDisposition ClassifyAssistantQueueFrameLocked(
        ChatMessageInfo message,
        string assistantText,
        bool allowSnapshotRefinement = false)
    {
        var threadId = message.SessionKey;
        var gatewayMessageId = message.OpenClawId;
        var openClawSeq = message.OpenClawSeq;
        if (!allowSnapshotRefinement &&
            (!string.IsNullOrEmpty(gatewayMessageId) || openClawSeq is not null) &&
            ReconcileIdentifiedAssistantDuplicateLocked(message, assistantText))
        {
            return AssistantQueueFrameDisposition.Drop;
        }
        if (string.IsNullOrEmpty(gatewayMessageId) &&
            openClawSeq is null &&
            IsIdentitylessAssistantRetransmitAcrossLocalUserBoundaryLocked(
                threadId,
                assistantText))
        {
            return AssistantQueueFrameDisposition.Drop;
        }
        if (!_queue.IsLocallyInitiated(threadId) ||
            !_queue.TryGetSingleSendingMessage(threadId, out _) ||
            _lifecycle.HasActiveRun(threadId) ||
            _queue.IsAssistantFallbackPromoted(threadId) ||
            !_timelines.TryGetValue(threadId, out var timeline))
        {
            return AssistantQueueFrameDisposition.Render;
        }

        for (var i = timeline.Entries.Count - 1; i >= 0; i--)
        {
            var entry = timeline.Entries[i];
            if (entry.Kind != ChatTimelineItemKind.Assistant)
                continue;
            if (entry.IsStreaming ||
                !string.Equals(entry.Text, assistantText, StringComparison.Ordinal))
            {
                return AssistantQueueFrameDisposition.Render;
            }
            if (string.IsNullOrEmpty(gatewayMessageId) && openClawSeq is null)
                return AssistantQueueFrameDisposition.Drop;
            if (!_entryMeta.TryGetValue(threadId, out var metadata) ||
                !metadata.TryGetValue(entry.Id, out var existing))
            {
                return AssistantQueueFrameDisposition.Render;
            }
            var sameIdentity =
                !string.IsNullOrEmpty(gatewayMessageId) &&
                string.Equals(
                    existing.GatewayMessageId,
                    gatewayMessageId,
                    StringComparison.Ordinal) ||
                openClawSeq is not null && existing.OpenClawSeq == openClawSeq;
            return sameIdentity
                ? AssistantQueueFrameDisposition.Drop
                : AssistantQueueFrameDisposition.Render;
        }
        return AssistantQueueFrameDisposition.Render;
    }

    private bool IsCurrentSnapshotRefinementLocked(ChatMessageInfo message)
    {
        if (message.Presentation.MessageId is not { } messageId ||
            !_timelines.TryGetValue(message.SessionKey, out var timeline))
            return false;
        var current = timeline.Entries.Reverse()
            .TakeWhile(entry => entry.Kind != ChatTimelineItemKind.User)
            .Where(entry => !entry.IsBackgroundFinal &&
                entry.Presentation?.MessageId == messageId &&
                entry.Presentation?.RunId == message.Presentation.RunId)
            .ToArray();
        if (current.Length == 0)
            return false;
        return ChatHistoryReplayProjection.Project([message])
            .Where(part => part.Text.Length > 0)
            .Any(part => part.Presentation?.BlockId is { } block &&
                !current.Any(entry => entry.Presentation?.BlockId == block &&
                    entry.Text == part.Text && entry.Presentation.Phase == part.Presentation.Phase));
    }

    private bool IsIdentitylessAssistantRetransmitAcrossLocalUserBoundaryLocked(
        string threadId,
        string assistantText)
    {
        if (!_queue.IsLocallyInitiated(threadId) ||
            _lifecycle.HasActiveRun(threadId) ||
            !_timelines.TryGetValue(threadId, out var timeline) ||
            !_entryMeta.TryGetValue(threadId, out var metadata))
        {
            return false;
        }
        var sawBoundary = false;
        for (var i = timeline.Entries.Count - 1; i >= 0; i--)
        {
            var entry = timeline.Entries[i];
            if (!sawBoundary)
            {
                if (entry.Kind == ChatTimelineItemKind.Assistant)
                    return false;
                if (entry.Kind == ChatTimelineItemKind.User &&
                    metadata.TryGetValue(entry.Id, out var entryMetadata) &&
                    entryMetadata.IsLocalQueuedSend)
                {
                    sawBoundary = true;
                }
                continue;
            }
            if (entry.Kind == ChatTimelineItemKind.Assistant)
            {
                return !entry.IsStreaming &&
                       string.Equals(
                           entry.Text,
                           assistantText,
                           StringComparison.Ordinal);
            }
            if (entry.Kind == ChatTimelineItemKind.User)
                return false;
        }
        return false;
    }

    private bool ReconcileIdentifiedAssistantDuplicateLocked(ChatMessageInfo message, string assistantText)
    {
        var threadId = message.SessionKey;
        var gatewayMessageId = message.OpenClawId;
        var openClawSeq = message.OpenClawSeq;
        if (!_timelines.TryGetValue(threadId, out var timeline) ||
            !_entryMeta.TryGetValue(threadId, out var metadata))
        {
            return false;
        }
        for (var i = timeline.Entries.Count - 1; i >= 0; i--)
        {
            var entry = timeline.Entries[i];
            if (entry.Kind != ChatTimelineItemKind.Assistant ||
                entry.IsStreaming ||
                !metadata.TryGetValue(entry.Id, out var existing))
            {
                continue;
            }
            var bothHaveIds = !string.IsNullOrEmpty(gatewayMessageId) &&
                              !string.IsNullOrEmpty(existing.GatewayMessageId);
            if (bothHaveIds ? existing.GatewayMessageId != gatewayMessageId :
                openClawSeq is null || existing.OpenClawSeq != openClawSeq || entry.Text != assistantText)
                continue;

            if (!bothHaveIds && !string.IsNullOrEmpty(gatewayMessageId))
                existing = existing with { GatewayMessageId = gatewayMessageId };

            // History may have painted the row first. Retain wire provenance without rendering it twice.
            if (message.TranscriptSessionId is { Length: > 0 } sessionId &&
                SavedReplyRunId(message) is { Length: > 0 } runId && sessionId == _history.ResolveSessionId(threadId) &&
                openClawSeq is not null && existing.OpenClawSeq == openClawSeq &&
                (existing.TranscriptRunId is null || existing.TranscriptRunId == runId) &&
                (existing.Presentation?.RunId is null || existing.Presentation.RunId == runId))
            {
                existing = existing with { TranscriptRunId = runId, TranscriptSessionId = sessionId };
            }
            metadata[entry.Id] = existing;
            return true;
        }
        return false;
    }

    private void ApplyEventLocked(
        string threadId,
        ChatEvent evt,
        ChatEntryMetadata? metadata)
    {
        var current = GetOrCreateTimelineLocked(threadId);
        var beforeIds = current.Entries.Select(entry => entry.Id)
            .ToHashSet(StringComparer.Ordinal);
        var next = ChatTimelineReducer.Apply(current, evt, DateTimeOffset.UtcNow);
        _timelines[threadId] = next;
        if (metadata is null)
        {
            _timelines[threadId] = ChatReasoningPresentation.Reconcile(next, _entryMeta.GetValueOrDefault(threadId));
            return;
        }
        var threadMetadata = GetOrCreateThreadMetaLocked(threadId);
        var liveAssistantId = metadata.LiveRunId is null ? null :
            next.Entries.LastOrDefault(entry => entry.Kind == ChatTimelineItemKind.Assistant)?.Id;
        foreach (var entry in next.Entries)
        {
            if (!beforeIds.Contains(entry.Id) && !threadMetadata.ContainsKey(entry.Id))
                threadMetadata[entry.Id] = metadata;
            else if (evt is ChatMessageEvent { Presentation: { StreamItemId: not null } progress } &&
                entry.Kind == ChatTimelineItemKind.Assistant &&
                entry.Presentation is { } entryPresentation &&
                entryPresentation.RunId == progress.RunId && entryPresentation.StreamItemId == progress.StreamItemId &&
                entryPresentation.MessageId == progress.MessageId &&
                threadMetadata.TryGetValue(entry.Id, out var existingProgress))
                threadMetadata[entry.Id] = existingProgress with
                {
                    GatewayMessageId = metadata.GatewayMessageId ?? existingProgress.GatewayMessageId,
                    OpenClawSeq = metadata.OpenClawSeq ?? existingProgress.OpenClawSeq,
                    Presentation = entry.Presentation,
                };
            else if (evt is ChatToolStartEvent { ToolCallId: not null } tool &&
                entry.Kind == ChatTimelineItemKind.ToolCall &&
                entry.ToolRunId == tool.RunId &&
                (entry.ToolCallId == tool.ToolCallId || entry.ToolCorrelationIds?.Contains(tool.ToolCallId) == true) &&
                threadMetadata.TryGetValue(entry.Id, out var existing) &&
                (metadata.Presentation is not null ||
                    tool.IsExecutionStart && tool.ToolName == "sessions_yield" ||
                    tool.ToolName == "sessions_yield" &&
                    (metadata.HandoffStartFromProducer || metadata.HandoffStartFromTranscript)))
            {
                var isHandoffStart = tool.IsExecutionStart && tool.ToolName == "sessions_yield";
                var hasProducerHandoffTime = tool.ToolName == "sessions_yield" &&
                    metadata.HandoffStartFromProducer;
                var hasTranscriptHandoffTime = tool.ToolName == "sessions_yield" &&
                    metadata.HandoffStartFromTranscript;
                var handoffTiming = isHandoffStart || hasProducerHandoffTime || hasTranscriptHandoffTime
                    ? existing.MergeHandoffTimingFrom(metadata)
                    : existing;
                threadMetadata[entry.Id] = existing with
                {
                    Presentation = metadata.Presentation ?? existing.Presentation,
                    HandoffStartTimestampMs = handoffTiming.HandoffStartTimestampMs,
                    HandoffStartFromProducer = handoffTiming.HandoffStartFromProducer,
                    HandoffStartFromTranscript = handoffTiming.HandoffStartFromTranscript,
                };
            }
            else if (metadata.LiveRunId is not null &&
                entry.Id == liveAssistantId &&
                !Equals(current.Entries.FirstOrDefault(previous => previous.Id == entry.Id), entry) &&
                threadMetadata.TryGetValue(entry.Id, out var existingAssistant))
                threadMetadata[entry.Id] = existingAssistant with { LiveRunId = metadata.LiveRunId };
        }

        // Streaming assistant frames reconcile into the SAME entry id
        // (see ChatTimelineReducer.UpsertAssistant), so the new-entry-only
        // assignment above never touches it again after creation. Assistant
        // structured media content can still refine across frames (e.g. a
        // legacy directive resolved to a structured reference on a later
        // frame), so merge it into the already-existing reconciled entry's
        // metadata explicitly.
        if (metadata.AssistantContent is not null && evt is not ChatBackgroundFinalEvent)
        {
            for (var i = next.Entries.Count - 1; i >= 0; i--)
            {
                var entry = next.Entries[i];
                if (entry.Kind == ChatTimelineItemKind.User)
                    break;
                if (entry.Kind != ChatTimelineItemKind.Assistant)
                    continue;

                if (beforeIds.Contains(entry.Id) &&
                    threadMetadata.TryGetValue(entry.Id, out var existingEntryMeta))
                {
                    var mergedContent = ChatAssistantContentProjector.MergeLiveUpdate(
                        existingEntryMeta.AssistantContent,
                        metadata.AssistantContent);
                    if (!ReferenceEquals(mergedContent, existingEntryMeta.AssistantContent))
                    {
                        threadMetadata[entry.Id] = existingEntryMeta with
                        {
                            AssistantContent = mergedContent,
                        };
                    }
                }
                break;
            }
        }
        _timelines[threadId] = ChatReasoningPresentation.Reconcile(next, threadMetadata);
    }

    private Dictionary<string, ChatEntryMetadata> GetOrCreateThreadMetaLocked(
        string threadId)
    {
        if (!_entryMeta.TryGetValue(threadId, out var metadata))
        {
            metadata = new Dictionary<string, ChatEntryMetadata>(StringComparer.Ordinal);
            _entryMeta[threadId] = metadata;
        }
        return metadata;
    }

    private ChatEntryMetadata BuildLiveMetaLocked(
        string threadId,
        long? tsMs = null,
        string? gatewayMessageId = null,
        int? openClawSeq = null,
        bool isLocalQueuedSend = false,
        string? localQueuedMessageId = null,
        string? openClawKind = null,
        long? compactionTokensBefore = null,
        long? compactionTokensAfter = null,
        IReadOnlyList<ChatAttachmentPresentation>? attachments = null,
        ChatAssistantContentPresentation? assistantContent = null)
    {
        var timestamp = tsMs is { } value && value > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(value).ToLocalTime()
            : DateTimeOffset.Now;
        return new ChatEntryMetadata(
            timestamp,
            _presentation.ModelForThread(threadId),
            GatewayMessageId: gatewayMessageId,
            OpenClawSeq: openClawSeq,
            OpenClawKind: openClawKind,
            CompactionTokensBefore: compactionTokensBefore,
            CompactionTokensAfter: compactionTokensAfter,
            IsLocalQueuedSend: isLocalQueuedSend,
            LocalQueuedMessageId: localQueuedMessageId,
            Attachments: attachments,
            AssistantContent: assistantContent)
        {
            UsageSnapshotTimestamp = tsMs is > 0 ? tsMs : null,
        };
    }

    private ChatOpenedLifecycleTransition? AddResetAcceptedRunIdLocked(
        string threadId,
        string runId,
        ChatProjectionContext context)
    {
        return ApplyBufferedLifecycleOpenLocked(
            threadId,
            _reset.AddAcceptedRun(threadId, runId),
            allowRemoteTurn: false,
            context);
    }

    private ChatOpenedLifecycleTransition? ApplyBufferedLifecycleOpenLocked(
        string threadId,
        AgentEventInfo? lifecycleStart,
        bool allowRemoteTurn,
        ChatProjectionContext context)
    {
        if (string.IsNullOrEmpty(lifecycleStart?.RunId))
            return null;
        if (_lifecycle.IsRetiredCancelledRun(lifecycleStart.RunId))
        {
            _reset.TakeOpenedTerminal(threadId, lifecycleStart.RunId);
            return null;
        }

        _lifecycle.StartRun(
            threadId,
            lifecycleStart.RunId,
            _history.ResolveSessionId(threadId),
            ChatEventMapper.ProducerTimestampMs(lifecycleStart.Ts) ?? 0);
        var deferredAbortCount =
            _lifecycle.TakePendingAbortCount(threadId);
        string? deferredAbortRunId = null;
        if (deferredAbortCount > 0)
        {
            deferredAbortRunId = lifecycleStart.RunId;
            _lifecycle.MarkDeferredAbort(
                threadId,
                deferredAbortRunId);
        }
        var retained = ApplyOpenedResetTerminalLocked(threadId, lifecycleStart.RunId, context);
        return new(
            lifecycleStart,
            allowRemoteTurn && deferredAbortCount == 0,
            deferredAbortRunId,
            deferredAbortCount,
            retained?.CompletedRunId,
            retained?.CompletionPhase,
            retained?.Snapshot);
    }

    private void ApplyOpenedResetLifecycleStartLocked(
        string threadId,
        AgentEventInfo? lifecycleStart)
    {
        if (!string.IsNullOrEmpty(lifecycleStart?.RunId))
            _lifecycle.StartRun(
                threadId,
                lifecycleStart.RunId,
                _history.ResolveSessionId(threadId),
                ChatEventMapper.ProducerTimestampMs(lifecycleStart.Ts) ?? 0);
    }

    private ChatRunTransition? ApplyOpenedResetTerminalLocked(
        string threadId,
        string? runId,
        ChatProjectionContext context)
    {
        var terminal = _reset.TakeOpenedTerminal(threadId, runId);
        if (terminal is null || !ChatEventMapper.IsTerminalRunEvent(terminal))
            return null;

        // The run settles before its trailing chat frames arrive, so keep its reset floor.
        var settled = UpdateRunTrackingLocked(terminal, threadId, context, keepResetRunFloor: true);
        var mapped = ChatEventMapper.Map(terminal).Event;
        if (mapped is not null)
        {
            var timestampMs = ChatEventMapper.ProducerTimestampMs(terminal.Ts) ?? 0;
            ApplyEventLocked(
                threadId,
                ChatContentFormatting.TruncateChatEvent(mapped),
                BuildLiveMetaLocked(threadId, timestampMs) with { LiveRunId = terminal.RunId });
        }
        return settled with { Snapshot = BuildSnapshotLocked(context) };
    }

    private ChatDataSnapshot BuildSnapshotLocked(ChatProjectionContext context) =>
        ChatSnapshotProjector.Project(CaptureProjectionInputLocked(context));

    private ChatSnapshotProjectionInput CaptureProjectionInputLocked(
        ChatProjectionContext context) =>
        _presentation.CaptureProjectionInput(
            timelines: new Dictionary<string, ChatTimelineState>(_timelines),
            timelineGenerations: _reset.SnapshotVersions(),
            historyRevisions: _history.SnapshotRevisions(),
            queuedMessages: _queue.SnapshotMessages(),
            status: _status,
            context) with
        {
            CurrentHistoryThreads = _history.SnapshotCurrentHistoryThreads(),
            FailedHistoryThreads = _history.SnapshotFailedHistoryThreads(),
            OlderHistoryThreads = _history.SnapshotOlderHistoryThreads(),
        };

    private ChatTimelineState GetOrCreateTimelineLocked(string threadId)
    {
        if (!_timelines.TryGetValue(threadId, out var current))
        {
            current = ChatTimelineState.Initial();
            _timelines[threadId] = current;
        }
        return current;
    }

    private void EnsureTimelinesForSessionsLocked()
    {
        foreach (var session in _presentation.SessionSnapshot())
        {
            if (!string.IsNullOrEmpty(session.Key) &&
                !_timelines.ContainsKey(session.Key))
            {
                _timelines[session.Key] = ChatTimelineState.Initial();
            }
        }
    }

    private long GetResetVersionLocked(string threadId) =>
        _reset.GetVersion(threadId);

    internal bool IsRuntimeGenerationCurrent(
        string threadId,
        ChatRuntimeGeneration generation)
    {
        lock (_gate)
        {
            return !_disposed &&
                   _history.ConnectionGeneration == generation.ConnectionGeneration &&
                   GetResetVersionLocked(threadId) == generation.ResetGeneration;
        }
    }

    private ChatRuntimeGeneration CurrentRuntimeGenerationLocked(string threadId) =>
        new(
            _history.ConnectionGeneration,
            GetResetVersionLocked(threadId));
}
