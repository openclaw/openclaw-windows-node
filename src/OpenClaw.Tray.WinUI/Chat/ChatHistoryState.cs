using OpenClaw.Shared;
using OpenClaw.Chat;
using System.Collections.Immutable;

namespace OpenClawTray.Chat;

/// <summary>
/// Owns session identity, transcript freshness/revisions, and the single
/// connection-generation activation/commit-token state. The root supplies
/// reset generations and serializes every operation under its sole lock.
/// </summary>
internal sealed class ChatHistoryState
{
    private readonly Dictionary<string, string> _sessionIds = new();
    private readonly HashSet<string> _loadedThreads = new();
    private readonly HashSet<string> _failedThreads = new();
    private readonly Dictionary<string, long> _revisions = new();
    private readonly Dictionary<string, ChatHistoryPageRequest> _olderPages = new();
    private readonly Dictionary<string, string> _resetClearedSessionIds = new();
    private readonly Dictionary<string, long> _replacementGenerations = new();

    private long _connectionGeneration;
    private bool _generationReady = true;
    private TaskCompletionSource _generationActivation =
        CompletedActivation();

    internal long ConnectionGeneration => _connectionGeneration;

    internal long Revision(string threadId) => _revisions.GetValueOrDefault(threadId);
    internal bool HasCurrentHistory(string threadId) => _loadedThreads.Contains(threadId);

    internal string? ResolveSessionId(string threadId) =>
        _sessionIds.TryGetValue(threadId, out var sessionId)
            ? sessionId
            : null;

    internal IReadOnlyDictionary<string, long> SnapshotRevisions() =>
        new Dictionary<string, long>(_revisions);

    internal IReadOnlySet<string> SnapshotCurrentHistoryThreads() =>
        _loadedThreads.ToImmutableHashSet(StringComparer.Ordinal);

    internal IReadOnlySet<string> SnapshotFailedHistoryThreads() =>
        _failedThreads.ToImmutableHashSet(StringComparer.Ordinal);

    internal IReadOnlySet<string> SnapshotOlderHistoryThreads() =>
        _olderPages.Keys.Where(key => OlderPage(key) is not null).ToImmutableHashSet(StringComparer.Ordinal);

    internal ChatHistoryPageRequest? OlderPage(string threadId) =>
        _loadedThreads.Contains(threadId) && !_failedThreads.Contains(threadId) &&
            _olderPages.TryGetValue(threadId, out var page)
            && ResolveSessionId(threadId) == page.SessionId ? page : null;

    /// <summary>Records that history retries for the thread are exhausted until the next commit or retry.</summary>
    internal void MarkFailed(string threadId) => _failedThreads.Add(threadId);

    internal bool ClearFailed(string threadId) => _failedThreads.Remove(threadId);

    internal ChatHistoryCommitToken CreateCommitToken(
        string threadId,
        long resetGeneration) =>
        new(
            threadId,
            _connectionGeneration,
            resetGeneration,
            GetReplacementGeneration(threadId),
            ResolveSessionId(threadId));

    internal ChatHistoryCommitToken BeginReplacement(
        string threadId,
        long resetGeneration)
    {
        InvalidateHistory(threadId);
        return CreateCommitToken(threadId, resetGeneration);
    }

    private void InvalidateHistory(string threadId)
    {
        _replacementGenerations[threadId] =
            GetReplacementGeneration(threadId) + 1;
        _loadedThreads.Remove(threadId);
        _failedThreads.Remove(threadId);
        _olderPages.Remove(threadId);
    }

    internal bool TryBegin(
        string threadId,
        bool force,
        ChatHistoryCommitToken? expectedToken,
        long resetGeneration,
        ConnectionStatus status,
        bool disposed,
        out ChatHistoryCommitToken token,
        out Task? generationActivation)
    {
        token = CreateCommitToken(threadId, resetGeneration);
        generationActivation = null;
        if (disposed || !force && (_loadedThreads.Contains(threadId) || _failedThreads.Contains(threadId)))
            return false;

        if (!_generationReady)
        {
            generationActivation = _generationActivation.Task;
            return false;
        }

        return expectedToken is not { } expected ||
               expected.ConnectionGeneration == _connectionGeneration &&
               expected.ResetGeneration == resetGeneration &&
               expected.ReplacementGeneration ==
                   GetReplacementGeneration(threadId) &&
               (force || status == ConnectionStatus.Connected);
    }

    internal bool IsCurrent(
        ChatHistoryCommitToken token,
        long resetGeneration,
        bool disposed) =>
        !disposed &&
        token.ConnectionGeneration == _connectionGeneration &&
        token.ResetGeneration == resetGeneration &&
        token.ReplacementGeneration ==
            GetReplacementGeneration(token.ThreadId);

    internal bool CanRetry(
        ChatHistoryCommitToken token,
        long resetGeneration,
        ConnectionStatus status,
        bool authoritative,
        bool disposed) =>
        IsCurrent(token, resetGeneration, disposed) &&
        status == ConnectionStatus.Connected &&
        (authoritative || !_loadedThreads.Contains(token.ThreadId));

    internal void MarkCommitted(
        ChatHistoryCommitToken token,
        string? sessionId, string? olderCursor = null, bool olderPage = false, string? olderMessageId = null)
    {
        if (!string.IsNullOrEmpty(sessionId))
            _sessionIds[token.ThreadId] = sessionId;
        if (!olderPage)
            _revisions[token.ThreadId] =
                (_revisions.TryGetValue(token.ThreadId, out var revision) ? revision : 0) + 1;
        if (!string.IsNullOrEmpty(sessionId) &&
            (!string.IsNullOrEmpty(olderCursor) || !string.IsNullOrEmpty(olderMessageId)))
            _olderPages[token.ThreadId] = new(olderCursor, sessionId, olderMessageId);
        else
            _olderPages.Remove(token.ThreadId);
        _loadedThreads.Add(token.ThreadId);
        _failedThreads.Remove(token.ThreadId);
    }

    internal long AdvanceConnectionGeneration(bool clearLoaded)
    {
        _connectionGeneration++;
        _generationActivation.TrySetResult();
        _generationReady = false;
        _generationActivation = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _failedThreads.Clear();
        _olderPages.Clear();
        if (clearLoaded)
            _loadedThreads.Clear();
        return _connectionGeneration;
    }

    internal void ActivateConnectionGeneration(
        long generation,
        bool disposed)
    {
        if (disposed ||
            generation != _connectionGeneration ||
            _generationReady)
        {
            return;
        }
        _generationReady = true;
        _generationActivation.TrySetResult();
    }

    internal string? ClearSessionForReset(string threadId)
    {
        var oldSessionId = ResolveSessionId(threadId);
        if (!string.IsNullOrEmpty(oldSessionId))
            _resetClearedSessionIds[threadId] = oldSessionId;
        else
            _resetClearedSessionIds.Remove(threadId);
        _sessionIds.Remove(threadId);
        _olderPages.Remove(threadId);
        _loadedThreads.Add(threadId);
        return oldSessionId;
    }

    internal IReadOnlyList<(string ThreadId, string PreviousSessionId, string SessionId)> SeedSessionIds(IEnumerable<SessionInfo> sessions)
    {
        List<(string ThreadId, string PreviousSessionId, string SessionId)>? replaced = null;
        foreach (var session in sessions)
        {
            if (string.IsNullOrWhiteSpace(session.Key) ||
                string.IsNullOrWhiteSpace(session.SessionId))
            {
                continue;
            }

            if (_resetClearedSessionIds.TryGetValue(
                    session.Key,
                    out var clearedSessionId) &&
                string.Equals(
                    clearedSessionId,
                    session.SessionId,
                    StringComparison.Ordinal))
            {
                continue;
            }
            // Invalidate outstanding reads at acknowledgment, even when no run is tracked.
            if (_sessionIds.TryGetValue(session.Key, out var previous) && previous != session.SessionId)
            {
                InvalidateHistory(session.Key);
                (replaced ??= []).Add((session.Key, previous, session.SessionId));
            }
            _sessionIds[session.Key] = session.SessionId;
            _resetClearedSessionIds.Remove(session.Key);
        }
        return replaced ?? [];
    }

    private long GetReplacementGeneration(string threadId) =>
        _replacementGenerations.TryGetValue(threadId, out var generation)
            ? generation
            : 0;

    /// <summary>
    /// The same successful call seen live and in history keeps whichever copy carried result details,
    /// so a reload never turns exact line counts into argument-derived ones.
    /// </summary>
    internal static ChatTimelineItem KeepToolResultFacts(ChatTimelineItem target, ChatTimelineItem source)
    {
        if (target.Kind != ChatTimelineItemKind.ToolCall || source.Kind != ChatTimelineItemKind.ToolCall ||
            target.ToolCallId is not { Length: > 0 } callId || callId != source.ToolCallId ||
            target.ToolRunId is { } targetRun && source.ToolRunId is { } sourceRun && targetRun != sourceRun)
            return target;
        // Callers already matched the history row by its message/sequence/timestamp identity.
        // Older history may omit a run, but activity still requires exact run correlation.
        if (target.ToolRunId == source.ToolRunId)
        {
            var activity = ChatToolActivityFacts.Merge(source.ToolActivityFacts, target.ToolActivityFacts);
            if (activity != target.ToolActivityFacts)
                target = target with { ToolActivityFacts = activity };
        }
        return target.ToolResult == ChatToolCallStatus.Success && target.ToolResultDiffFacts is null &&
            source is { ToolResult: ChatToolCallStatus.Success, ToolResultDiffFacts: { } facts }
                ? target with { ToolResultDiffFacts = facts } : target;
    }

    // A repeated message with its own Gateway identity is distinct, even with the same text and time.
    private static bool HasConflictingMessageIdentity(ChatEntryMetadata? live, ChatEntryMetadata? history) =>
        (live?.GatewayMessageId is { Length: > 0 } liveId &&
         history?.GatewayMessageId is { Length: > 0 } historyId &&
         !string.Equals(liveId, historyId, StringComparison.Ordinal)) ||
        (live?.OpenClawSeq is { } liveSeq &&
         history?.OpenClawSeq is { } historySeq &&
         liveSeq != historySeq);

    // A Gateway artifact keeps its id when its reference is sanitized differently, as a managed URL's query can be.
    private static bool IsSameMedia(ChatMediaContentInfo shown, ChatMediaContentInfo fetched) =>
        shown.HasSameContent(fetched) ||
        shown.ArtifactId is { Length: > 0 } artifactId &&
        string.Equals(artifactId, fetched.ArtifactId, StringComparison.Ordinal) &&
        string.Equals(shown.AgentId, fetched.AgentId, StringComparison.Ordinal);

    internal static (ChatTimelineState Timeline, Dictionary<string, ChatEntryMetadata> Metadata)
        PrependOlderPage(ChatHistoryRebuildPlan plan, ChatTimelineState prior,
            IReadOnlyDictionary<string, ChatEntryMetadata> priorMetadata)
    {
        var known = priorMetadata.Values.Where(value => !string.IsNullOrEmpty(value.GatewayMessageId))
            .Select(value => value.GatewayMessageId!).ToHashSet(StringComparer.Ordinal);
        static IEnumerable<ChatMediaContentInfo> MediaOf(
            IReadOnlyDictionary<string, ChatEntryMetadata> source, ChatTimelineItem row) =>
            source.GetValueOrDefault(row.Id)?.AssistantContent?.Media.Select(media => media.Reference) ?? [];
        // A caption arrives live on the speech message, so it shows as a line of a row showing the same saved media.
        bool ShowsCaption(ChatTimelineItem[] turn, string caption, string messageId, ChatTranscriptPosition position)
        {
            var savedMedia = plan.Timeline.Entries.Where(saved =>
                    plan.Metadata.GetValueOrDefault(saved.Id) is { } savedDetail &&
                    savedDetail.GatewayMessageId == messageId && TranscriptPosition(saved, savedDetail) == position)
                .SelectMany(saved => MediaOf(plan.Metadata, saved)).ToList();
            return turn.Any(row => row.Kind == ChatTimelineItemKind.Assistant &&
                ("\n" + row.Text + "\n").Contains("\n" + caption + "\n", StringComparison.Ordinal) &&
                MediaOf(priorMetadata, row).Any(shown => savedMedia.Any(media => IsSameMedia(shown, media))));
        }
        // A streamed reply learns its transcript id only on its presentation, and its saved time differs. Saved speech
        // and its caption are merged into the reply's message in history but arrive live as their own message, so what
        // its turn already shows runs from the reply's first row to the next prompt or turn-starting notice.
        var presented = new Dictionary<(string MessageId, ChatTranscriptPosition Position), ChatTimelineItem[]>();
        for (var index = 0; index < prior.Entries.Count; index++)
        {
            var loadedEntry = prior.Entries[index];
            var loadedMetadata = priorMetadata.GetValueOrDefault(loadedEntry.Id);
            if (loadedEntry.Kind != ChatTimelineItemKind.Assistant ||
                (loadedMetadata?.Presentation?.MessageId ?? loadedEntry.Presentation?.MessageId) is not { Length: > 0 } presentedId ||
                TranscriptPosition(loadedEntry, loadedMetadata) is not { } presentedAt ||
                presented.ContainsKey((presentedId, presentedAt)))
                continue;
            presented[(presentedId, presentedAt)] = prior.Entries.Skip(index)
                .TakeWhile(entry => entry.Kind != ChatTimelineItemKind.User && !entry.StartsTurn).ToArray();
        }
        var page = new List<(ChatTimelineItem? Entry, ChatTranscriptPosition? Position)>();
        var metadata = new Dictionary<string, ChatEntryMetadata>(priorMetadata);
        var reunitedTools = new HashSet<string>(StringComparer.Ordinal);
        var updatedTools = new Dictionary<string, ChatTimelineItem>(StringComparer.Ordinal);
        var nextId = prior.NextId;
        foreach (var entry in plan.Timeline.Entries)
        {
            plan.Metadata.TryGetValue(entry.Id, out var detail);
            if (detail?.GatewayMessageId is { Length: > 0 } messageId && known.Contains(messageId))
                continue;
            if (entry.Kind == ChatTimelineItemKind.ToolCall && entry.ToolName is { } toolName &&
                entry.ToolRunId is { Length: > 0 } runId && entry.ToolCallId is { Length: > 0 } callId &&
                prior.Entries.FirstOrDefault(existing => existing.Kind == ChatTimelineItemKind.ToolCall &&
                    existing.ToolRunId == runId && existing.ToolCallId == callId) is { } current)
            {
                var enriched = ChatTimelineReducer.Apply(
                    ChatTimelineState.Initial() with { Entries = ImmutableList.Create(current) },
                    new ChatToolStartEvent(entry.Text, toolName, entry.ToolArgs, callId,
                        IdentityStrength: entry.ToolIdentityStrength, RunId: runId,
                        HandoffInput: entry.HandoffInput, InputDetails: entry.ToolInputDetails,
                        ParentCallId: entry.ToolParentCallId, ActivityFacts: entry.ToolActivityFacts));
                var reunited = KeepToolResultFacts(enriched.Entries.Single(), entry);
                // A card belongs at its invocation: the earlier of its saved and fetched same-source positions.
                var savedAt = TranscriptPosition(current, priorMetadata.GetValueOrDefault(current.Id));
                var fetchedAt = TranscriptPosition(entry, detail);
                if (savedAt is not null && fetchedAt is not null && savedAt.Source == fetchedAt.Source &&
                    savedAt.RawSeq <= fetchedAt.RawSeq)
                {
                    updatedTools[current.Id] = reunited;
                    page.Add((null, fetchedAt));
                }
                else
                {
                    page.Add((reunited, fetchedAt));
                    reunitedTools.Add(current.Id);
                }
                if (detail is not null &&
                    (detail.HandoffStartTimestampMs is not null || detail.HandoffStartFromProducer))
                {
                    var liveMetadata = metadata.GetValueOrDefault(current.Id) ?? new(null, null);
                    metadata[current.Id] = liveMetadata.MergeHandoffTimingFrom(detail);
                }
                continue;
            }
            // The loaded reply stays where it is; its fetched copy only marks where the rest of the page belongs.
            // Speech saved into the message after it streamed is still added unless its turn shows it: its media
            // anywhere in the turn, and its caption on a row showing that media.
            var unseenCaption = false;
            if (entry.Kind == ChatTimelineItemKind.Assistant && detail?.GatewayMessageId is { Length: > 0 } fetchedId &&
                TranscriptPosition(entry, detail) is { } fetchedPosition &&
                presented.TryGetValue((fetchedId, fetchedPosition), out var turn))
            {
                // The same saved blocks can mean a mixed reply plus audio or a reply plus a new caption.
                // Match whole occurrences on the identified stream, not a line that could occur twice.
                var caption = detail.IsSpeechCaption;
                if (detail.TextBeforeSpeechInput is { } before && turn is [var streamed] &&
                    (streamed.Presentation ?? priorMetadata.GetValueOrDefault(streamed.Id)?.Presentation)
                        is { Phase: null, BlockId: null })
                {
                    if (streamed.Text == before)
                        caption = true;
                    else if (streamed.Text == before + "\n" + entry.Text)
                        caption = false;
                }
                if (MediaOf(plan.Metadata, entry).All(media =>
                        turn.SelectMany(row => MediaOf(priorMetadata, row)).Any(shown => IsSameMedia(shown, media))) &&
                    (!caption || ShowsCaption(turn, entry.Text, fetchedId, fetchedPosition)))
                {
                    page.Add((null, fetchedPosition));
                    continue;
                }
                // A caption the reply's turn does not show is new, even when the streamed reply has its words and time.
                unseenCaption = caption;
            }
            if (!unseenCaption && detail?.Timestamp is { } timestamp && prior.Entries.Any(existing =>
                existing.Kind == entry.Kind && existing.Text == entry.Text &&
                priorMetadata.TryGetValue(existing.Id, out var existingDetail) &&
                existingDetail.Timestamp == timestamp &&
                !HasConflictingMessageIdentity(existingDetail, detail)))
                continue;
            var id = $"e{nextId++}";
            page.Add((entry with { Id = id }, TranscriptPosition(entry, detail)));
            if (detail is not null)
                metadata[id] = detail;
        }
        var loaded = prior.Entries.Where(entry => !reunitedTools.Contains(entry.Id))
            .Select(entry => (Entry: updatedTools.GetValueOrDefault(entry.Id, entry),
                Position: TranscriptPosition(entry, priorMetadata.GetValueOrDefault(entry.Id)))).ToList();
        // A page is historical only. Preserve every active-run identity and live receipt.
        return (prior with { Entries = InsertOlderPageRows(loaded, page), NextId = nextId }, metadata);
    }

    // An older page normally precedes every loaded row, but rows retained across a same-session reset
    // can be earlier in the transcript. Each fetched row follows loaded rows from the same source with a
    // lower rawSeq; rows without a position stay with their page neighbours, or at the top as before.
    // A page row without an entry marks where a card or reply that stayed in place was fetched; it only anchors.
    private static ImmutableList<ChatTimelineItem> InsertOlderPageRows(
        List<(ChatTimelineItem Entry, ChatTranscriptPosition? Position)> loaded,
        List<(ChatTimelineItem? Entry, ChatTranscriptPosition? Position)> page)
    {
        var merged = ImmutableList.CreateBuilder<ChatTimelineItem>();
        var leading = new List<ChatTimelineItem>();
        var emitted = 0;
        var scanned = 0;
        string? scannedSource = null;
        var anchored = false;
        foreach (var (entry, position) in page)
        {
            if (position is not null)
            {
                // Rows an earlier scan skipped for this source have no position from it, so resume there.
                if (position.Source != scannedSource)
                    (scanned, scannedSource) = (emitted, position.Source);
                var insertAt = emitted;
                for (scanned = Math.Max(scanned, emitted); scanned < loaded.Count; scanned++)
                {
                    if (loaded[scanned].Position is not { } other || other.Source != position.Source)
                        continue;
                    if (other.RawSeq > position.RawSeq)
                        break;
                    insertAt = scanned + 1;
                }
                while (emitted < insertAt)
                    merged.Add(loaded[emitted++].Entry);
                merged.AddRange(leading);
                leading.Clear();
                anchored = true;
            }
            else if (!anchored)
            {
                leading.Add(entry!);
                continue;
            }
            if (entry is not null)
                merged.Add(entry);
        }
        merged.AddRange(leading);
        while (emitted < loaded.Count)
            merged.Add(loaded[emitted++].Entry);
        return merged.ToImmutable();
    }

    internal static (
        ChatTimelineState Timeline,
        Dictionary<string, ChatEntryMetadata> Metadata)
        MergeWithLiveEntries(
            ChatHistoryRebuildPlan plan,
            ChatTimelineState prior,
            IReadOnlyDictionary<string, ChatEntryMetadata> priorMetadata,
            DateTimeOffset requestStartedAt,
            bool authoritative)
    {
        var rebuilt = plan.Timeline;
        var rebuiltMetadata = new Dictionary<string, ChatEntryMetadata>(
            plan.Metadata,
            StringComparer.Ordinal);
        if (prior.Entries.Count == 0 && !prior.TurnActive && prior.TurnStartedAt is null && prior.RunUsage is null)
            return (rebuilt, rebuiltMetadata);
        var hasEarlierHistory = plan.OlderCursor is not null || plan.OlderMessageId is not null;
        if (hasEarlierHistory && prior.Entries.Count > 0)
            (rebuilt, rebuiltMetadata) = PreserveWindowEntryIds(rebuilt, rebuiltMetadata, prior, priorMetadata);

        static string ContentKey(ChatTimelineItemKind kind, string text) =>
            $"{kind}|{text}";
        static string SequenceKey(ChatTimelineItemKind kind, int sequence) =>
            $"{kind}|{sequence}";
        static bool HasConflictingToolIdentity(ChatTimelineItem left, ChatTimelineItem right) =>
            left.Kind == ChatTimelineItemKind.ToolCall &&
            right.Kind == ChatTimelineItemKind.ToolCall &&
            left.ToolCallId is { Length: > 0 } leftCallId &&
            left.ToolRunId is { Length: > 0 } leftRunId &&
            right.ToolCallId is { Length: > 0 } rightCallId &&
            right.ToolRunId is { Length: > 0 } rightRunId &&
            (leftCallId != rightCallId || leftRunId != rightRunId);

        var contentTimestamps = new Dictionary<string, List<(long Timestamp, ChatTimelineItem Entry)>>(
            StringComparer.Ordinal);
        var messageIds = new Dictionary<string, ChatTimelineItem>(StringComparer.Ordinal);
        var sequenceEntries = new Dictionary<string, (ChatTimelineItem FinalEntry, int Count)>(StringComparer.Ordinal);
        foreach (var entry in rebuilt.Entries)
        {
            rebuiltMetadata.TryGetValue(entry.Id, out var metadata);
            if (!string.IsNullOrEmpty(metadata?.GatewayMessageId))
            {
                if (entry.Kind == ChatTimelineItemKind.Assistant ||
                    !messageIds.ContainsKey(metadata.GatewayMessageId))
                    messageIds[metadata.GatewayMessageId] = entry;
            }
            if (metadata?.OpenClawSeq is { } sequence)
                RecordSequenceEntry(sequenceEntries, SequenceKey(entry.Kind, sequence), entry);
            if (metadata?.Timestamp is { } timestamp && timestamp != default)
            {
                var key = ContentKey(entry.Kind, entry.Text);
                if (!contentTimestamps.TryGetValue(key, out var timestamps))
                {
                    timestamps = [];
                    contentTimestamps[key] = timestamps;
                }
                timestamps.Add((timestamp.ToUnixTimeSeconds(), entry));
            }
        }

        void PreserveMatchedUsage(ChatTimelineItem historyEntry, ChatTimelineItemKind kind, ChatEntryMetadata? liveMetadata)
        {
            if (kind != ChatTimelineItemKind.Assistant ||
                historyEntry.Kind != ChatTimelineItemKind.Assistant ||
                liveMetadata?.UsageSnapshotTimestamp is not { } latest ||
                !rebuiltMetadata.TryGetValue(historyEntry.Id, out var historyMetadata) ||
                (historyMetadata.UsageSnapshotTimestamp > latest ||
                 historyMetadata.UsageSnapshotTimestamp == latest && !liveMetadata.UsageSnapshotIsAuthoritative))
            {
                return;
            }
            // A usage-free final advances freshness without erasing known history usage.
            var hasLiveUsage = liveMetadata.UsageContributionTokens is > 0 ||
                               liveMetadata.UsageSnapshotIsAuthoritative;
            var useLiveUsage = hasLiveUsage && liveMetadata.UsageMeasurementTimestamp is { } measured &&
                (historyMetadata.UsageMeasurementTimestamp is not { } historyMeasured ||
                 measured > historyMeasured ||
                 measured == historyMeasured && liveMetadata.UsageSnapshotIsAuthoritative);
            var usage = useLiveUsage ? liveMetadata : historyMetadata;
            rebuiltMetadata[historyEntry.Id] = historyMetadata with
            {
                InputTokens = usage.InputTokens,
                OutputTokens = usage.OutputTokens,
                ResponseTokens = usage.ResponseTokens,
                ContextPercent = usage.ContextPercent,
                ContextTokens = usage.ContextTokens,
                UsageContributionTokens = usage.UsageContributionTokens,
                UsageMeasurementTimestamp = usage.UsageMeasurementTimestamp,
                UsageSnapshotTimestamp = latest,
                UsageSnapshotIsAuthoritative = usage.UsageSnapshotIsAuthoritative,
            };
        }

        void PreserveTranscriptRun(ChatTimelineItem historyEntry, ChatEntryMetadata? liveMetadata)
        {
            if (historyEntry.Kind == ChatTimelineItemKind.Assistant &&
                liveMetadata is { TranscriptSessionId: { } sessionId, TranscriptRunId: { } runId, OpenClawSeq: { } sequence } &&
                plan.SessionId == sessionId &&
                rebuiltMetadata.TryGetValue(historyEntry.Id, out var historyMetadata) &&
                historyMetadata.OpenClawSeq == sequence &&
                (historyMetadata.Presentation?.RunId is null || historyMetadata.Presentation.RunId == runId))
                rebuiltMetadata[historyEntry.Id] = historyMetadata with
                {
                    TranscriptSessionId = sessionId,
                    TranscriptRunId = runId,
                };
        }

        var existingIds = rebuilt.Entries
            .Select(entry => entry.Id)
            .ToHashSet(StringComparer.Ordinal);
        var maxSuffix = rebuilt.Entries
            .Select(entry =>
                entry.Id.Length > 1 &&
                entry.Id[0] == 'e' &&
                int.TryParse(entry.Id.AsSpan(1), out var suffix)
                    ? suffix
                    : 0)
            .DefaultIfEmpty()
            .Max();
        var nextId = Math.Max(rebuilt.NextId, maxSuffix + 1);
        var entries = rebuilt.Entries.ToBuilder();
        var oldestHistorySequence = rebuiltMetadata.Values.Select(metadata => metadata.OpenClawSeq)
            .Where(sequence => sequence > 0).Min();
        var windowStart = WindowStartPosition(rebuilt, rebuiltMetadata);
        var retainedOlderRows = new List<ChatTimelineItem>();
        var remappedEntryIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var retainedPreambles = new HashSet<string>(StringComparer.Ordinal);
        var rebuiltTools = new Dictionary<(string CallId, string RunId), int>();
        var rebuiltPreambles = rebuilt.Entries.Where(entry => entry.Kind == ChatTimelineItemKind.Assistant &&
                entry.Presentation is { RunId: not null, StreamItemId: not null, IsImported: false })
            .GroupBy(entry => (entry.Presentation!.RunId!, entry.Presentation.StreamItemId!))
            .ToDictionary(group => group.Key, group => group.First());
        for (var index = 0; index < rebuilt.Entries.Count; index++)
        {
            if (rebuilt.Entries[index] is
                {
                    Kind: ChatTimelineItemKind.ToolCall,
                    ToolCallId: { Length: > 0 } callId,
                    ToolRunId: { Length: > 0 } runId,
                })
            {
                rebuiltTools.TryAdd((callId, runId), index);
            }
        }
        void PreserveToolResultFacts(ChatTimelineItem historyEntry, ChatTimelineItem liveEntry)
        {
            if (KeepToolResultFacts(historyEntry, liveEntry) is { } merged && !ReferenceEquals(merged, historyEntry) &&
                entries.FindIndex(candidate => candidate.Id == historyEntry.Id) is >= 0 and var index)
                entries[index] = merged;
        }
        ChatTimelineItem ReserveEntry(ChatTimelineItem entry, ChatEntryMetadata? metadata)
        {
            var retained = entry;
            if (existingIds.Contains(entry.Id))
                retained = entry with { Id = $"e{nextId++}" };
            else if (entry.Id.Length > 1 && entry.Id[0] == 'e' &&
                     int.TryParse(entry.Id.AsSpan(1), out var suffix) && suffix >= nextId)
                nextId = suffix + 1;
            remappedEntryIds[entry.Id] = retained.Id;
            existingIds.Add(retained.Id);
            if (metadata is not null)
                rebuiltMetadata[retained.Id] = metadata;
            return retained;
        }
        void PreserveHandoffTiming(string historyEntryId, ChatEntryMetadata? liveMetadata)
        {
            if (liveMetadata is null ||
                liveMetadata.HandoffStartTimestampMs is null && !liveMetadata.HandoffStartFromProducer)
                return;

            var historyMetadata = rebuiltMetadata.GetValueOrDefault(historyEntryId) ?? new(null, null);
            rebuiltMetadata[historyEntryId] = historyMetadata.MergeHandoffTimingFrom(liveMetadata);
        }
        foreach (var entry in prior.Entries)
        {
            priorMetadata.TryGetValue(entry.Id, out var metadata);
            // A newest-window refresh cannot replace rows before its first persisted sequence.
            if ((!authoritative || hasEarlierHistory) && metadata?.OpenClawSeq is > 0 and var seq && seq < oldestHistorySequence)
            {
                retainedOlderRows.Add(ReserveEntry(entry, metadata));
                continue;
            }
            if (entry.Kind == ChatTimelineItemKind.Assistant &&
                entry.Presentation is { RunId: not null, StreamItemId: not null, MessageId: null, IsImported: false } progress &&
                metadata?.GatewayMessageId is null && metadata?.OpenClawSeq is null &&
                rebuiltPreambles.TryGetValue((progress.RunId, progress.StreamItemId), out var savedProgress))
            {
                remappedEntryIds[entry.Id] = savedProgress.Id;
                if (savedProgress.Presentation?.MessageId is null &&
                    rebuiltMetadata.GetValueOrDefault(savedProgress.Id)?.OpenClawSeq is null)
                    entries[entries.FindIndex(candidate => candidate.Id == savedProgress.Id)] = entry with { Id = savedProgress.Id };
                continue;
            }
            // A live tool row and its persisted call share a call ID within one run; IDs can
            // repeat across runs. Match these first so a still-running call keeps its live
            // state after it takes the persisted row's identity.
            if (entry is
                {
                    Kind: ChatTimelineItemKind.ToolCall,
                    ToolCallId: { Length: > 0 } callId,
                    ToolRunId: { Length: > 0 } runId,
                } &&
                rebuiltTools.TryGetValue((callId, runId), out var toolIndex))
            {
                var persisted = rebuilt.Entries[toolIndex];
                remappedEntryIds[entry.Id] = persisted.Id;
                // History marks a call without a saved result Interrupted; a persisted outcome is canonical.
                if (persisted.ToolResult == ChatToolCallStatus.Interrupted &&
                    entry.ToolResult != ChatToolCallStatus.Interrupted)
                {
                    entries[toolIndex] = KeepToolResultFacts(entry with { Id = persisted.Id }, persisted);
                }
                else
                {
                    entries[toolIndex] = KeepToolResultFacts(entries[toolIndex], entry);
                }
                if (entry.ToolName == "sessions_yield")
                    PreserveHandoffTiming(persisted.Id, metadata);
                // Live tool rows carry timestamps, so a same-label sibling must not content-match this row.
                if (contentTimestamps.TryGetValue(ContentKey(persisted.Kind, persisted.Text), out var persistedTimes))
                    persistedTimes.RemoveAll(value => value.Entry.Id == persisted.Id);
                continue;
            }
            if (!string.IsNullOrEmpty(metadata?.GatewayMessageId) &&
                messageIds.TryGetValue(metadata.GatewayMessageId, out var matchingId))
            {
                remappedEntryIds[entry.Id] = matchingId.Id;
                PreserveMatchedUsage(matchingId, entry.Kind, metadata);
                PreserveTranscriptRun(matchingId, metadata);
                PreserveToolResultFacts(matchingId, entry);
                ConsumeAnyTimestamp(
                    contentTimestamps,
                    ContentKey(entry.Kind, entry.Text));
                continue;
            }
            // `seq` restarts after a reset row, so an earlier interval's row can reuse a current sequence.
            if (windowStart is { } start && TranscriptPosition(entry, metadata) is { } position &&
                position.Source == start.Source && position.RawSeq < start.RawSeq)
            {
                // A streamed reply learns its transcript id only on its presentation; the kept tail can repeat it.
                if ((metadata?.Presentation?.MessageId ?? entry.Presentation?.MessageId) is { Length: > 0 } presentedId &&
                    messageIds.TryGetValue(presentedId, out var presented) && presented.Kind == entry.Kind)
                {
                    remappedEntryIds[entry.Id] = presented.Id;
                    PreserveMatchedUsage(presented, entry.Kind, metadata);
                    PreserveTranscriptRun(presented, metadata);
                    PreserveToolResultFacts(presented, entry);
                    ConsumeAnyTimestamp(
                        contentTimestamps,
                        ContentKey(entry.Kind, entry.Text));
                    continue;
                }
                if (!authoritative || hasEarlierHistory)
                    retainedOlderRows.Add(ReserveEntry(entry, metadata));
                continue;
            }
            if (metadata?.OpenClawSeq is { } sequence &&
                TryConsumeEntry(
                    sequenceEntries,
                    SequenceKey(entry.Kind, sequence),
                    out var sequenceEntryId))
            {
                remappedEntryIds[entry.Id] = sequenceEntryId.Id;
                PreserveMatchedUsage(sequenceEntryId, entry.Kind, metadata);
                PreserveTranscriptRun(sequenceEntryId, metadata);
                PreserveToolResultFacts(sequenceEntryId, entry);
                ConsumeAnyTimestamp(
                    contentTimestamps,
                    ContentKey(entry.Kind, entry.Text));
                continue;
            }
            if (authoritative &&
                !ShouldPreserveLiveEntryDuringAuthoritativeReload(
                    metadata,
                    plan.MaxHistorySequence,
                    requestStartedAt))
            {
                continue;
            }
            if (entry.Presentation?.StreamItemId is null &&
                metadata?.Timestamp is { } timestamp &&
                timestamp != default &&
                contentTimestamps.TryGetValue(
                    ContentKey(entry.Kind, entry.Text),
                    out var rebuiltTimes))
            {
                var priorSeconds = timestamp.ToUnixTimeSeconds();
                var match = rebuiltTimes.FindIndex(value =>
                    Math.Abs(value.Timestamp - priorSeconds) <= 2 &&
                    value.Entry.Presentation?.StreamItemId is null &&
                    !HasConflictingToolIdentity(entry, value.Entry) &&
                    !HasConflictingMessageIdentity(
                        metadata,
                        rebuiltMetadata.GetValueOrDefault(value.Entry.Id)));
                if (match >= 0)
                {
                    remappedEntryIds[entry.Id] = rebuiltTimes[match].Entry.Id;
                    PreserveMatchedUsage(rebuiltTimes[match].Entry, entry.Kind, metadata);
                    PreserveToolResultFacts(rebuiltTimes[match].Entry, entry);
                    rebuiltTimes.RemoveAt(match);
                    continue;
                }
            }

            var entryToAdd = ReserveEntry(entry, metadata);
            entries.Add(entryToAdd);
            if (entry.Kind == ChatTimelineItemKind.Assistant &&
                entry.Presentation is { StreamItemId: not null, MessageId: null } &&
                metadata?.OpenClawSeq is null)
                retainedPreambles.Add(entry.Id);
            if (metadata?.Timestamp is { } addedTimestamp &&
                addedTimestamp != default)
            {
                var key = ContentKey(entryToAdd.Kind, entryToAdd.Text);
                if (!contentTimestamps.TryGetValue(key, out var timestamps))
                {
                    timestamps = [];
                    contentTimestamps[key] = timestamps;
                }
                timestamps.Add((addedTimestamp.ToUnixTimeSeconds(), entryToAdd));
            }
            if (!string.IsNullOrEmpty(metadata?.GatewayMessageId))
                messageIds.TryAdd(metadata.GatewayMessageId, entryToAdd);
            if (metadata?.OpenClawSeq is { } addedSequence)
            {
                RecordSequenceEntry(
                    sequenceEntries,
                    SequenceKey(entryToAdd.Kind, addedSequence),
                    entryToAdd);
            }
        }

        entries.InsertRange(0, retainedOlderRows);

        // Unsaved commentary keeps its observed place between surviving rows,
        // rather than moving below a final answer introduced by history.
        for (var index = 0; index < prior.Entries.Count; index++)
        {
            if (!retainedPreambles.Contains(prior.Entries[index].Id))
                continue;
            var id = remappedEntryIds[prior.Entries[index].Id];
            var current = entries.FindIndex(entry => entry.Id == id);
            // Later retained items are not stable anchors, and a newer turn cannot
            // anchor this turn's progress behind a history-supplied answer.
            var following = prior.Entries.Skip(index + 1)
                .TakeWhile(entry => entry.Kind != ChatTimelineItemKind.User && !entry.IsBackgroundFinal &&
                    entry.Presentation is not { TurnBoundary: true } and not { IsIndependent: true })
                .Where(entry => !retainedPreambles.Contains(entry.Id))
                .Select(entry => remappedEntryIds.GetValueOrDefault(entry.Id))
                .FirstOrDefault(candidate => candidate is not null);
            var preceding = prior.Entries.Take(index).Select(entry => remappedEntryIds.GetValueOrDefault(entry.Id))
                .LastOrDefault(candidate => candidate is not null);
            var target = following is not null ? entries.FindIndex(entry => entry.Id == following)
                : preceding is not null ? entries.FindIndex(entry => entry.Id == preceding) + 1 : current;
            if (target >= 0 && current > target)
            {
                var entry = entries[current];
                entries.RemoveAt(current);
                entries.Insert(target, entry);
            }
        }

        var merged = rebuilt with
            {
                Entries = entries.ToImmutable(),
                NextId = nextId,
                TurnActive = prior.TurnActive,
                TurnGeneration = prior.TurnGeneration,
                TurnStartedAt = prior.TurnStartedAt,
                TurnEndedAt = prior.TurnEndedAt,
                ProgressText = prior.ProgressText,
                ProgressRetryAtMs = prior.ProgressRetryAtMs,
                ReconcilableAssistantId = prior.ReconcilableAssistantId is { } pending
                    ? remappedEntryIds.TryGetValue(pending, out var mapped) ? mapped
                        : entries.Any(entry => entry.Id == pending) ? pending : null
                    : null,
                RunUsage = prior.RunUsage,
                ObservedRunUsage = prior.ObservedRunUsage,
                PreambleSequences = prior.PreambleSequences,
                ReasoningStream = prior.TurnActive && prior.ReasoningStream is { } reasoning
                    ? reasoning with
                    {
                        Items = reasoning.Items.ConvertAll(item => item with
                        {
                            AfterEntryId = item.AfterEntryId is { } anchor
                                ? remappedEntryIds.GetValueOrDefault(anchor) : null,
                        }),
                    } : null,
                PendingToolPresentations = prior.PendingToolPresentations,
                PendingToolOutcomes = prior.PendingToolOutcomes,
                TerminalToolCorrelations =
                    prior.TerminalToolCorrelations,
                NextToolOutcomeSequence =
                    prior.NextToolOutcomeSequence,
                NextToolCorrelationSequence =
                    prior.NextToolCorrelationSequence,
                ToolLegacyTurn = prior.ToolLegacyTurn,
            };
        merged = ChatTimelineReducer.RebuildActiveToolTracking(merged);
        merged = ChatReasoningPresentation.Reconcile(merged, rebuiltMetadata);
        return (merged, rebuiltMetadata);
    }

    // Reactor's keyed ItemsView and native scroll anchor must still identify the same message
    // after a latest-page refresh changes the temporary IDs assigned by the history reducer.
    private static (ChatTimelineState Timeline, Dictionary<string, ChatEntryMetadata> Metadata) PreserveWindowEntryIds(
        ChatTimelineState rebuilt,
        IReadOnlyDictionary<string, ChatEntryMetadata> metadata,
        ChatTimelineState prior,
        IReadOnlyDictionary<string, ChatEntryMetadata> priorMetadata)
    {
        static IEnumerable<IGrouping<(string Id, int? Sequence, ChatTimelineItemKind Kind, string? Part), ChatTimelineItem>> PersistedRows(
            ChatTimelineState timeline, IReadOnlyDictionary<string, ChatEntryMetadata> details) =>
            timeline.Entries
                .Where(entry => details.GetValueOrDefault(entry.Id)?.GatewayMessageId is { Length: > 0 })
                .GroupBy(entry => (details[entry.Id].GatewayMessageId!, details[entry.Id].OpenClawSeq, entry.Kind,
                    entry.ToolCallId ?? entry.Presentation?.BlockId ?? entry.Presentation?.StreamItemId));

        var oldRows = PersistedRows(prior, priorMetadata).ToDictionary(group => group.Key, group => group.ToArray());
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in PersistedRows(rebuilt, metadata))
        {
            if (!oldRows.TryGetValue(group.Key, out var previous))
                continue;
            var current = group.ToArray();
            if (previous.Length != current.Length)
                continue;
            for (var i = 0; i < current.Length; i++)
                ids.Add(current[i].Id, previous[i].Id);
        }

        // Never give a different row a key that a mounted reader could still be anchoring.
        var reserved = prior.Entries.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
        var entries = rebuilt.Entries.ToBuilder();
        var nextId = Math.Max(prior.NextId, rebuilt.NextId);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (!ids.TryGetValue(entry.Id, out var id))
            {
                id = entry.Id;
                while (!reserved.Add(id))
                    id = $"e{nextId++}";
                ids.Add(entry.Id, id);
            }
            if (id != entry.Id)
                entries[i] = entry with { Id = id };
        }

        string? Remap(string? id) => id is null ? null : ids.GetValueOrDefault(id, id);
        return (rebuilt with
        {
            Entries = entries.ToImmutable(),
            NextId = nextId,
            ActiveAssistantId = Remap(rebuilt.ActiveAssistantId),
            ActiveReasoningId = Remap(rebuilt.ActiveReasoningId),
            ActiveToolCallId = Remap(rebuilt.ActiveToolCallId),
            ReconcilableAssistantId = Remap(rebuilt.ReconcilableAssistantId),
        }, metadata.Where(pair => ids.ContainsKey(pair.Key))
            .ToDictionary(pair => ids[pair.Key], pair => pair.Value, StringComparer.Ordinal));
    }

    private static ChatTranscriptPosition? TranscriptPosition(ChatTimelineItem entry, ChatEntryMetadata? metadata) =>
        metadata?.Presentation?.TranscriptPosition ?? entry.Presentation?.TranscriptPosition;

    // Gateway history pages begin with the kept tail before their reset row. Rows earlier in the
    // transcript than that reset row (or, without one, the page's first row) are older history.
    private static ChatTranscriptPosition? WindowStartPosition(
        ChatTimelineState window,
        IReadOnlyDictionary<string, ChatEntryMetadata> metadata)
    {
        ChatTranscriptPosition? reset = null;
        ChatTranscriptPosition? first = null;
        foreach (var entry in window.Entries)
        {
            metadata.TryGetValue(entry.Id, out var detail);
            if (TranscriptPosition(entry, detail) is not { } position)
                continue;
            if (string.Equals(detail?.OpenClawKind, "reset", StringComparison.Ordinal) &&
                (reset is null || position.Source == reset.Source && position.RawSeq > reset.RawSeq))
                reset = position;
            if (first is null || position.Source == first.Source && position.RawSeq < first.RawSeq)
                first = position;
        }
        return reset ?? first;
    }

    internal static bool ShouldPreserveLiveEntryDuringAuthoritativeReload(
        ChatEntryMetadata? metadata,
        int maxHistorySequence,
        DateTimeOffset requestStartedAt) =>
        metadata is null ||
        metadata.OpenClawSeq is null ||
        metadata.OpenClawSeq is { } sequence && sequence > maxHistorySequence ||
        metadata.Timestamp is { } timestamp && timestamp >= requestStartedAt ||
        metadata.IsLocalQueuedSend;

    private static void RecordSequenceEntry(
        Dictionary<string, (ChatTimelineItem FinalEntry, int Count)> entries,
        string key,
        ChatTimelineItem entry)
    {
        entries.TryGetValue(key, out var existing);
        entries[key] = (entry, existing.Count + 1);
    }

    private static bool TryConsumeEntry(
        Dictionary<string, (ChatTimelineItem FinalEntry, int Count)> entries,
        string key,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ChatTimelineItem? entry)
    {
        entry = null;
        if (!entries.TryGetValue(key, out var existing))
            return false;
        // Each matching part preserves freshness on the final assistant usage owner.
        entry = existing.FinalEntry;
        if (existing.Count == 1)
            entries.Remove(key);
        else
            entries[key] = (existing.FinalEntry, existing.Count - 1);
        return true;
    }

    private static void ConsumeAnyTimestamp(
        Dictionary<string, List<(long Timestamp, ChatTimelineItem Entry)>> timestamps,
        string key)
    {
        if (timestamps.TryGetValue(key, out var values) && values.Count > 0)
            values.RemoveAt(0);
    }

    private static TaskCompletionSource CompletedActivation()
    {
        var activation = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        activation.TrySetResult();
        return activation;
    }
}
