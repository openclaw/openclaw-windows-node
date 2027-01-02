using System.Collections.Immutable;

namespace OpenClaw.Chat;

public static class ChatTimelineReducer
{
    private const int MaxLocalNonces = 256;
    private const int MaxToolCorrelationIds = 128;
    private const int MaxPendingToolRecords = 256;
    private const int MaxTerminalToolCorrelations = 768;
    private const int MaxRetainedToolTurns = 2;
    private const int MaxObservedRunUsage = 64;

    public static bool CanApplyRetainedToolEvent(ChatTimelineState state, ChatEvent? evt)
    {
        if (!state.TurnActive && evt is ChatToolStartEvent { RunId.Length: > 0, ToolCallId.Length: > 0 } start)
        {
            var parentKey = ResolvePendingParentKey(state, start.RunId, start.ToolCallId);
            return state.TerminalToolCorrelations?.ContainsKey(parentKey) == true &&
                (state.PendingToolPresentations?.ContainsKey(parentKey) == true ||
                 state.PendingToolOutcomes?.ContainsKey(parentKey) == true ||
                 start.Feedback is { PreparingInput: false, Review: not null } &&
                 FindToolEntryIndex(state, parentKey, allowTerminalLegacy: false) >= 0);
        }
        var (runId, toolCallId) = evt switch
        {
            ChatToolOutputEvent output => (output.RunId, output.ToolCallId),
            ChatToolErrorEvent error => (error.RunId, error.ToolCallId),
            _ => (null, null),
        };
        if (string.IsNullOrWhiteSpace(runId) || string.IsNullOrWhiteSpace(toolCallId))
            return false;
        var key = ResolveBufferedCorrelationKey(state, runId, toolCallId);
        return state.TerminalToolCorrelations?.ContainsKey(key) == true &&
            (FindToolEntryIndex(state, key, allowTerminalLegacy: false) >= 0 ||
             !state.TurnActive &&
             (state.PendingToolPresentations?.ContainsKey(key) == true ||
              state.PendingToolOutcomes?.ContainsKey(key) == true));
    }

    public static ChatTimelineState RebuildActiveToolTracking(ChatTimelineState state)
    {
        var activeToolCallId = default(string);
        var activeToolCalls =
            System.Collections.Immutable.ImmutableDictionary<ChatToolCorrelationKey, string>.Empty;

        foreach (var entry in state.Entries)
        {
            if (entry.Kind != ChatTimelineItemKind.ToolCall
                || entry.ToolResult is not (null or ChatToolCallStatus.InProgress))
            {
                continue;
            }

            activeToolCallId = entry.Id;
            var correlationIds = entry.ToolCorrelationIds
                ?? System.Collections.Immutable.ImmutableHashSet<string>.Empty;
            if (!string.IsNullOrWhiteSpace(entry.ToolCallId))
                correlationIds = correlationIds.Add(entry.ToolCallId);
            foreach (var correlationId in correlationIds)
            {
                activeToolCalls = activeToolCalls.SetItem(
                    CorrelationKey(entry.ToolRunId, entry.ToolLegacyTurn, correlationId),
                    entry.Id);
            }
        }

        return state with
        {
            ActiveToolCallId = activeToolCallId,
            ActiveToolCalls = activeToolCalls,
        };
    }

    public static ChatTimelineState Apply(ChatTimelineState state, ChatEvent evt, DateTimeOffset? timestamp = null)
    {
        var next = evt switch
        {
            ChatUserMessageEvent e => ApplyUserMessage(state, e),
            ChatThinkingEvent e => state with
            {
                TurnActive = true,
                RunUsage = string.IsNullOrWhiteSpace(e.RunId) ? state.RunUsage
                    : state.RunUsage?.RunId == e.RunId ? state.RunUsage : new(e.RunId),
            },
            ChatProgressEvent e => state with { ProgressText = e.Text, ProgressRetryAtMs = e.RetryAtMs },
            ChatRunUsageEvent e => ApplyRunUsage(state, e),
            ChatReasoningEvent e => UpsertReasoning(e.ActivatesTurn ? BeginTurn(state) : state, e.Text, replace: true, e.Presentation, e.IsStreaming, e.AttachToAssistant),
            ChatReasoningDeltaEvent e => UpsertReasoning(BeginTurn(state), e.Text, replace: false, e.Presentation, streaming: true),
            ChatReasoningStreamEvent e => ApplyReasoningStream(state, e),
            ChatReasoningReceiptEvent e => ApplyReasoningReceipt(state, e),
            ChatReasoningEndEvent => state.ActiveReasoningId is null && state.ReasoningStream?.ActiveItemId is null
                ? state
                : state with { ActiveReasoningId = null, ReasoningStream = EndReasoningStream(state.ReasoningStream) },
            ChatMessageDeltaEvent e => UpsertAssistant(BeginTurn(state), e.Text, replace: false, streaming: true, presentation: e.Presentation),
            ChatMessageEvent e => UpsertAssistant(e.ActivatesTurn ? BeginTurn(state) : state, e.Text, replace: true, streaming: e.IsStreaming, e.ReconcilePrevious, e.Presentation, e.IsContentPart, e.ReplacesStreamText),
            ChatAssistantStreamRetireEvent e => RetireAssistantStreamPreview(state, e.RunId),
            ChatPreambleEvent e => ApplyPreamble(state, e),
            ChatBackgroundFinalEvent e => ApplyBackgroundFinal(state, e.Text),
            ChatTurnEndEvent e => ApplyTurnEnd(state, e.RetainToolCorrelations),
            ChatIntentEvent e => state with { CurrentIntent = e.Intent },
            ChatToolStartEvent e => ApplyToolStart(state, e),
            ChatToolPresentationEvent e => ApplyToolPresentation(state, e),
            ChatToolOutputEvent e => ApplyToolOutput(state, e),
            ChatToolProgressEvent e => ApplyToolProgress(state, e),
            ChatToolErrorEvent e => ApplyToolError(state, e),
            ChatToolReplayResetEvent => ClearToolReplayState(state),
            ChatErrorEvent e => PushEntry(ApplyTurnEnd(state), ChatTimelineItemKind.Status, e.Text, ChatTone.Error),
            ChatStatusEvent e => PushEntry(e.StartsTurn ? ClearStreamingAtTurnBoundary(state) : state,
                ChatTimelineItemKind.Status, e.Text, e.Tone, startsTurn: e.StartsTurn),
            ChatRestoredEvent e => PushEntry(state, ChatTimelineItemKind.Status, e.Text, ChatTone.Info),
            ChatContextChangedEvent => state,
            ChatModelChangedEvent e => PushEntry(state, ChatTimelineItemKind.Status, $"Model -> {e.Model}", ChatTone.Success),
            ChatPermissionRequestEvent e => ApplyPermissionRequest(state, e),
            ChatRawEvent e => e.Text is { Length: > 0 } t ? PushEntry(state, ChatTimelineItemKind.Raw, t) : state,
            _ => state
        };
        if (!state.TurnActive && next.TurnActive)
        {
            next = next with { TurnGeneration = state.TurnGeneration + 1 };
            if (timestamp is not null)
                next = next with { TurnStartedAt = timestamp, TurnEndedAt = null };
            if (evt is not ChatThinkingEvent started || string.IsNullOrWhiteSpace(started.RunId))
                next = next with { RunUsage = null };
        }
        if (state.TurnActive && !next.TurnActive)
            next = next with { TurnEndedAt = timestamp, ProgressText = null, ProgressRetryAtMs = null };
        if ((evt is ChatMessageDeltaEvent or ChatMessageEvent { ActivatesTurn: true }) &&
            AssistantTextChanged(state.Entries, next.Entries))
        {
            var runId = evt switch
            {
                ChatMessageDeltaEvent delta => delta.Presentation?.RunId,
                ChatMessageEvent message => message.Presentation?.RunId,
                _ => null,
            };
            if (runId is null || next.ReasoningStream is null || next.ReasoningStream.RunId == runId)
                next = next with
                {
                    ActiveReasoningId = null,
                    ReasoningStream = EndReasoningStream(next.ReasoningStream),
                };
        }
        if (!ReferenceEquals(state, next) && evt is ChatMessageDeltaEvent or ChatMessageEvent
            or ChatReasoningDeltaEvent or ChatReasoningStreamEvent or ChatToolStartEvent or ChatToolProgressEvent)
            next = next with { ProgressText = null, ProgressRetryAtMs = null };
        if (next.RunUsage is { } currentUsage)
        {
            var observed = next.ObservedRunUsage ?? ImmutableList<ChatRunUsage>.Empty;
            var index = observed.FindIndex(usage => usage.RunId == currentUsage.RunId);
            if (index < 0 || currentUsage.Sequence >= observed[index].Sequence && observed[index] != currentUsage)
            {
                if (index >= 0) observed = observed.RemoveAt(index);
                observed = observed.Add(currentUsage);
                if (observed.Count > MaxObservedRunUsage) observed = observed.RemoveAt(0);
                next = next with { ObservedRunUsage = observed };
            }
        }
        return next;
    }

    private static ChatReasoningStream? EndReasoningStream(ChatReasoningStream? stream) =>
        stream is { ActiveItemId: not null } ? stream with { ActiveItemId = null } : stream;

    /// <summary>
    /// True when any nonempty reply row gained or changed text, wherever it sits: a snapshot can
    /// update an earlier reply behind later tool rows. Unchanged rows keep their record identity.
    /// </summary>
    private static bool AssistantTextChanged(
        System.Collections.Immutable.ImmutableList<ChatTimelineItem> before,
        System.Collections.Immutable.ImmutableList<ChatTimelineItem> after)
    {
        if (ReferenceEquals(before, after))
            return false;
        Dictionary<string, string>? previousText = null;
        var index = 0;
        foreach (var entry in after)
        {
            var unchanged = index < before.Count && ReferenceEquals(before[index], entry);
            index++;
            if (unchanged || entry is not { Kind: ChatTimelineItemKind.Assistant, Text.Length: > 0 })
                continue;
            previousText ??= before.Where(item => item.Kind == ChatTimelineItemKind.Assistant)
                .GroupBy(item => item.Id, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last().Text, StringComparer.Ordinal);
            if (!previousText.TryGetValue(entry.Id, out var text) ||
                !string.Equals(text, entry.Text, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static ChatTimelineState ApplyRunUsage(ChatTimelineState state, ChatRunUsageEvent evt) =>
        state.RunUsage is { } usage && usage.RunId == evt.RunId
        && (evt.OutputTokens is null or >= 0) && evt.Sequence > usage.Sequence
            ? state with { RunUsage = usage with { OutputTokens = evt.OutputTokens, Sequence = evt.Sequence } }
            : state;

    private static ChatTimelineState ApplyPreamble(ChatTimelineState state, ChatPreambleEvent evt)
    {
        var sequences = state.PreambleSequences ?? ImmutableDictionary<(string RunId, string ItemId), int>.Empty;
        var key = (evt.RunId, evt.ItemId ?? "latest");
        if (sequences.TryGetValue(key, out var previous) && evt.Sequence <= previous)
            return state;
        state = state with { PreambleSequences = sequences.SetItem(key, evt.Sequence) };
        if (!evt.Complete)
            return state;

        // The web uses this display-only key for legacy events without an item ID.
        var itemId = evt.ItemId ?? System.Text.Json.JsonSerializer.Serialize(
            new object[] { "openclaw-ui-preamble", evt.RunId, evt.Sequence });
        var index = state.Entries.FindIndex(entry => entry.Kind == ChatTimelineItemKind.Assistant &&
            entry.Presentation is { IsImported: false } p && p.RunId == evt.RunId && p.StreamItemId == itemId);
        if (index >= 0)
        {
            var existing = state.Entries[index];
            if (existing.Presentation?.MessageId is not null)
                return state;
            return state with
            {
                Entries = evt.Text.Length == 0 ? state.Entries.RemoveAt(index)
                    : state.Entries.SetItem(index, existing with { Text = evt.Text }),
            };
        }
        return evt.Text.Length == 0 ? state : state with
        {
            Entries = state.Entries.Add(new($"e{state.NextId}", ChatTimelineItemKind.Assistant, evt.Text,
                Presentation: new(Phase: "commentary", RunId: evt.RunId, StreamItemId: itemId, SourceRole: "assistant"))),
            NextId = state.NextId + 1,
        };
    }

    private static ChatTimelineState ApplyReasoningStream(ChatTimelineState state, ChatReasoningStreamEvent evt)
    {
        if (string.IsNullOrWhiteSpace(evt.RunId) || string.IsNullOrWhiteSpace(evt.ItemId))
            return state;
        var items = state.ReasoningStream?.RunId == evt.RunId
            ? state.ReasoningStream.Items : ImmutableList<ChatReasoningStreamItem>.Empty;
        var index = items.FindIndex(item => item.ItemId == evt.ItemId);
        items = index >= 0
            ? items.SetItem(index, items[index] with { Text = evt.Text })
            : items.Add(new(evt.ItemId, evt.Text, evt.StartedAtMs, state.Entries.LastOrDefault()?.Id));
        return BeginTurn(state) with { ReasoningStream = new(evt.RunId, items, evt.ItemId) };
    }

    private static ChatTimelineState ApplyReasoningReceipt(ChatTimelineState state, ChatReasoningReceiptEvent evt)
    {
        if (state.ReasoningStream is not { } stream || stream.RunId != evt.RunId ||
            string.IsNullOrWhiteSpace(evt.MessageRunId) || string.IsNullOrWhiteSpace(evt.MessageId))
            return state;
        var index = stream.Items.FindIndex(item => item.ItemId == evt.ItemId);
        return index < 0 ? state : state with
        {
            ReasoningStream = stream with
            {
                Items = stream.Items.SetItem(index, stream.Items[index] with
                {
                    Receipt = new(evt.MessageRunId, evt.MessageId),
                }),
            },
        };
    }

    public static ChatTimelineState AddLocalUser(ChatTimelineState state, string text, string nonce, DateTimeOffset? timestamp = null)
    {
        // User message = hard turn boundary. Must apply BEFORE appending the
        // new user entry so a future reconcile-flagged final can't fast-path-
        // overwrite the prior turn's assistant reply.
        var turnGeneration = state.TurnGeneration + (state.TurnActive ? 0 : 1);
        state = ClearStreamingAtTurnBoundary(state);

        var id = $"e{state.NextId}";
        var localNonces = state.LocalNonces;
        if (localNonces.Count >= MaxLocalNonces)
        {
            foreach (var nonceToDrop in localNonces)
            {
                localNonces = localNonces.Remove(nonceToDrop);
                break;
            }
        }

        return state with
        {
            Entries = state.Entries.Add(new(id, ChatTimelineItemKind.User, text)),
            LocalNonces = localNonces.Add(nonce),
            NextId = state.NextId + 1,
            TurnActive = true,
            TurnGeneration = turnGeneration,
            TurnStartedAt = timestamp,
            TurnEndedAt = null,
            ProgressText = null,
            ProgressRetryAtMs = null
        };
    }

    public static ChatTimelineState BeginLocalUserTurn(ChatTimelineState state) =>
        BeginLocalUserTurn(state, null);

    public static ChatTimelineState BeginLocalUserTurn(ChatTimelineState state, DateTimeOffset? timestamp)
    {
        state = ClearStreamingAtTurnBoundary(state);
        return state with
        {
            TurnActive = true,
            TurnGeneration = state.TurnGeneration + 1,
            TurnStartedAt = timestamp,
            TurnEndedAt = null,
            ProgressText = null,
            ProgressRetryAtMs = null
        };
    }

    private static bool IsUserTurnBoundary(ChatTimelineItem entry) =>
        entry.Kind == ChatTimelineItemKind.User || entry is { Kind: ChatTimelineItemKind.Status, StartsTurn: true };

    // Hard turn boundary cleanup shared by user messages and turn-starting
    // system notices. Clears ActiveAssistantId/ActiveReasoningId and demotes any
    // still-streaming assistant entry so the next reconcile-flagged final
    // cannot silently overwrite the prior turn's reply when ChatTurnEndEvent
    // is dropped or delayed by the gateway.
    static ChatTimelineState ClearStreamingAtTurnBoundary(ChatTimelineState state)
    {
        var preambleSequences = state.PreambleSequences;
        var terminalCorrelations = state.TerminalToolCorrelations
            ?? ImmutableDictionary<ChatToolCorrelationKey, long>.Empty;
        var hasOpenToolState =
            state.ActiveToolCallId is not null
            || state.ActiveToolCalls.Count > 0
            || state.PendingToolPresentations?.Keys.Any(key => !terminalCorrelations.ContainsKey(key)) == true
            || state.PendingToolOutcomes?.Keys.Any(key => !terminalCorrelations.ContainsKey(key)) == true;
        if (hasOpenToolState)
            state = ApplyTurnEnd(state);
        else if (state.PendingToolPresentations?.Keys.Any(key =>
                     key.RunId is null
                     && key.LegacyTurn == state.ToolLegacyTurn
                     && terminalCorrelations.ContainsKey(key)) == true
                 || state.PendingToolOutcomes?.Keys.Any(key =>
                     key.RunId is null
                     && key.LegacyTurn == state.ToolLegacyTurn
                     && terminalCorrelations.ContainsKey(key)) == true)
        {
            state = state with { ToolLegacyTurn = state.ToolLegacyTurn + 1 };
        }

        var entries = state.Entries;
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Kind is ChatTimelineItemKind.Assistant or ChatTimelineItemKind.Reasoning && entries[i].IsStreaming)
            {
                entries = entries.SetItem(i, entries[i] with { IsStreaming = false });
            }
        }

        return state with
        {
            Entries = entries,
            ActiveAssistantId = null,
            ReconcilableAssistantId = null,
            ActiveReasoningId = null,
            RunUsage = null,
            ReasoningStream = null,
            PreambleSequences = preambleSequences,
        };
    }

    // The Gateway's empty replacement means the run's live text is now saved as
    // transcript rows, so drop this turn's unsaved assistant text for that run.
    // Only the user turn bounds the search: the run's own saved row can open a
    // heartbeat turn, and a cron completion can land mid-run. Saved rows may carry
    // another run id (queued or announce runs) and must not hide the earlier
    // preview from retirement.
    private static ChatTimelineState RetireAssistantStreamPreview(ChatTimelineState state, string runId)
    {
        if (string.IsNullOrWhiteSpace(runId))
            return state;
        var start = state.Entries.FindLastIndex(IsUserTurnBoundary) + 1;
        var retiredIds = state.Entries.Skip(start)
            .Where(entry => entry.Kind == ChatTimelineItemKind.Assistant &&
                entry.Presentation is { MessageId: null, StreamItemId: null } presentation && presentation.RunId == runId)
            .Select(entry => entry.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (retiredIds.Count == 0)
            return state;
        return state with
        {
            Entries = state.Entries.Where(entry => !retiredIds.Contains(entry.Id)).ToImmutableList(),
            ActiveAssistantId = state.ActiveAssistantId is { } activeId && retiredIds.Contains(activeId)
                ? null : state.ActiveAssistantId,
            ReconcilableAssistantId = state.ReconcilableAssistantId is { } pendingId && retiredIds.Contains(pendingId)
                ? null : state.ReconcilableAssistantId,
        };
    }

    public static ChatTimelineState AddSystem(ChatTimelineState state, string text, ChatTone tone = ChatTone.Info)
        => PushEntry(state, ChatTimelineItemKind.Status, text, tone);

    public static ChatTimelineState ClearPermission(ChatTimelineState state)
        => ResolvePermission(state, requestId: state.PendingPermission?.RequestId, decision: ChatPermissionDecision.Expired);

    /// <summary>
    /// Marks the timeline entry for <paramref name="requestId"/> with a
    /// terminal <paramref name="decision"/> and (if it is the live one)
    /// clears <see cref="ChatTimelineState.PendingPermission"/>.
    /// </summary>
    /// <remarks>
    /// <para>This is the source of truth for "the inline approval bubble
    /// is now decided". UI callers route Allow/Deny clicks here with
    /// <see cref="ChatPermissionDecision.Allowed"/> / <see cref="ChatPermissionDecision.Denied"/>
    /// so the bubble collapses to its decided badge immediately, without
    /// waiting for the gateway round-trip.</para>
    /// <para>Gateway-side terminal events (the legacy ClearPermission
    /// path) call this with <see cref="ChatPermissionDecision.Expired"/>
    /// as a backstop in case the user never clicked — visually
    /// distinguishes "decided by user" from "decided elsewhere or timed
    /// out".</para>
    /// <para>If <paramref name="requestId"/> is null or no matching entry
    /// exists, the entry list is left untouched and only
    /// <see cref="ChatTimelineState.PendingPermission"/> is cleared (mirrors
    /// the prior ClearPermission contract).</para>
    /// <para>Entries whose <see cref="ChatTimelineItem.PermissionDecision"/>
    /// is already non-Pending are not overwritten — once the user has made
    /// a choice locally, a later gateway "Expired" event won't downgrade it.</para>
    /// </remarks>
    public static ChatTimelineState ResolvePermission(ChatTimelineState state, string? requestId, ChatPermissionDecision decision)
    {
        var entries = state.Entries;
        if (!string.IsNullOrEmpty(requestId))
        {
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                var entry = entries[i];
                if (entry.Kind != ChatTimelineItemKind.PermissionRequest) continue;
                if (!string.Equals(entry.PermissionRequestId, requestId, StringComparison.Ordinal)) continue;
                if (entry.PermissionDecision != ChatPermissionDecision.Pending) break;
                entries = entries.SetItem(i, entry with { PermissionDecision = decision });
                break;
            }
        }

        var clearedPending = state.PendingPermission is null
            || (requestId is null)
            || string.Equals(state.PendingPermission.RequestId, requestId, StringComparison.Ordinal)
                ? null
                : state.PendingPermission;

        return state with { Entries = entries, PendingPermission = clearedPending };
    }

    static ChatTimelineState ApplyPermissionRequest(ChatTimelineState state, ChatPermissionRequestEvent e)
    {
        // A second exec-approval can arrive before the first is resolved.
        // Mark any still-Pending prior approval entry as Expired so the
        // timeline doesn't show two live Allow/Deny prompts at once — the
        // gateway has implicitly superseded the earlier one by issuing a
        // new approval. This mirrors the prior single-slot PendingPermission
        // behavior, which silently replaced the older request.
        var entries = state.Entries;
        for (int i = entries.Count - 1; i >= 0; i--)
        {
            var existing = entries[i];
            if (existing.Kind != ChatTimelineItemKind.PermissionRequest) continue;
            if (existing.PermissionDecision != ChatPermissionDecision.Pending) continue;
            entries = entries.SetItem(i, existing with { PermissionDecision = ChatPermissionDecision.Expired });
        }

        var detail = e.Detail;
        // Defensive: an empty/whitespace RequestId in the gateway event
        // would otherwise be committed to state. ResolvePermission's
        // entry-scan guard skips on IsNullOrEmpty, so PendingPermission
        // would be cleared by ClearPermission while the Pending entry
        // stays stuck with disabled buttons. Drop such malformed events.
        if (string.IsNullOrWhiteSpace(e.RequestId))
        {
            return state;
        }

        var id = $"e{state.NextId}";
        var entry = new ChatTimelineItem(
            id,
            ChatTimelineItemKind.PermissionRequest,
            detail,
            ToolName: e.ToolName,
            IntentSummary: e.PermissionKind,
            PermissionRequestId: e.RequestId,
            PermissionDecision: ChatPermissionDecision.Pending,
            PermissionActions: e.Actions);

        return state with
        {
            Entries = entries.Add(entry),
            NextId = state.NextId + 1,
            PendingPermission = new ChatPermissionRequest(e.RequestId, e.PermissionKind, e.ToolName, detail, e.Actions)
        };
    }

    static ChatTimelineState ApplyUserMessage(ChatTimelineState state, ChatUserMessageEvent e)
    {
        if (e.Nonce is { } nonce && state.LocalNonces.Contains(nonce))
        {
            return state with { LocalNonces = state.LocalNonces.Remove(nonce) };
        }

        var turnGeneration = state.TurnGeneration + (state.TurnActive ? 1 : 0);
        // User message = hard turn boundary (see ClearStreamingAtTurnBoundary).
        state = ClearStreamingAtTurnBoundary(state);

        var id = $"e{state.NextId}";
        return state with
        {
            Entries = state.Entries.Add(new(id, ChatTimelineItemKind.User, e.Text)),
            NextId = state.NextId + 1,
            TurnActive = true,
            TurnGeneration = turnGeneration
        };
    }

    static ChatTimelineState ApplyToolStart(ChatTimelineState state, ChatToolStartEvent e)
    {
        if (state.TurnActive
            && string.IsNullOrWhiteSpace(e.RunId)
            && e.ToolCallId is { Length: > 0 } activeToolCallId)
        {
            var currentKey = CurrentCorrelationKey(state, runId: null, activeToolCallId);
            var collidesWithTerminalPending =
                state.TerminalToolCorrelations?.ContainsKey(currentKey) == true
                && (state.PendingToolPresentations?.ContainsKey(currentKey) == true
                    || state.PendingToolOutcomes?.ContainsKey(currentKey) == true);
            if (collidesWithTerminalPending)
                state = state with { ToolLegacyTurn = state.ToolLegacyTurn + 1 };
        }

        ChatToolCorrelationKey? correlationKey = null;
        var isTerminalReplay = !e.ActivatesTurn && !state.TurnActive;
        if (e.ToolCallId is { } toolCallId)
        {
            var key = ResolvePendingParentKey(state, e.RunId, toolCallId);
            correlationKey = key;
            isTerminalReplay |= state.TerminalToolCorrelations?.ContainsKey(key) == true;
            var existingIndex = FindToolEntryIndex(
                state,
                key,
                allowTerminalLegacy: !string.IsNullOrWhiteSpace(e.RunId));
            if (existingIndex >= 0)
            {
                if (e.Feedback is { } feedback && (feedback.Sequence <= state.Entries[existingIndex].ToolFeedbackSequence
                    || feedback.PreparingInput && state.Entries[existingIndex].ToolResult != ChatToolCallStatus.InProgress))
                    return state;
                var presentation = new ChatToolPresentationEvent(
                    toolCallId,
                    e.ToolName,
                    e.IdentityStrength,
                    e.ToolArgs,
                    ActivatesTurn: state.TurnActive,
                    RunId: e.RunId,
                    InputDetails: e.InputDetails,
                    ActivityFacts: e.ActivityFacts);
                var updated = ApplyToolPresentation(state, presentation);
                if (e.ParentCallId is { Length: > 0 } && updated.Entries[existingIndex].ToolParentCallId is null)
                    updated = updated with
                    {
                        Entries = updated.Entries.SetItem(existingIndex,
                            updated.Entries[existingIndex] with { ToolParentCallId = e.ParentCallId }),
                    };
                if (e.HandoffInput is not null && e.ToolName == updated.Entries[existingIndex].ToolName)
                    updated = updated with
                    {
                        Entries = updated.Entries.SetItem(existingIndex,
                            updated.Entries[existingIndex] with { HandoffInput = e.HandoffInput }),
                    };
                return updated with { Entries = updated.Entries.SetItem(existingIndex,
                    ApplyToolFeedback(updated.Entries[existingIndex], e.Feedback)) };
            }
        }

        var id = $"e{state.NextId}";
        var activeToolCalls = state.ActiveToolCalls;
        var pendingPresentations = state.PendingToolPresentations
            ?? System.Collections.Immutable.ImmutableDictionary<ChatToolCorrelationKey, ChatPendingToolPresentation>.Empty;
        var pendingOutcomes = state.PendingToolOutcomes
            ?? System.Collections.Immutable.ImmutableDictionary<ChatToolCorrelationKey, ChatPendingToolOutcome>.Empty;
        var terminalCorrelations = state.TerminalToolCorrelations
            ?? System.Collections.Immutable.ImmutableDictionary<ChatToolCorrelationKey, long>.Empty;
        var toolName = e.ToolName;
        var identityStrength = e.IdentityStrength;
        var toolArgs = CloneToolArgs(e.ToolArgs);
        var inputDetails = e.InputDetails;
        var activityFacts = e.ActivityFacts;
        var correlationIds = System.Collections.Immutable.ImmutableHashSet<string>.Empty;

        if (e.ToolCallId is { } tcId && correlationKey is { } parentKey)
        {
            correlationIds = AddToolCorrelationId(correlationIds, tcId);
            if (!isTerminalReplay)
                activeToolCalls = SetActiveToolCall(activeToolCalls, parentKey, id);
            if (pendingPresentations.TryGetValue(parentKey, out var pending))
            {
                if (pending.IdentityStrength > identityStrength)
                {
                    toolName = pending.ToolName;
                    identityStrength = pending.IdentityStrength;
                    inputDetails = pending.InputDetails ?? inputDetails;
                }
                inputDetails ??= pending.InputDetails;
                activityFacts = OpenClaw.Shared.ChatToolActivityFacts.Merge(pending.ActivityFacts, activityFacts);
                toolArgs = MergeToolArgs(toolArgs, pending.ToolArgs);
                correlationIds = MergeToolCorrelationIds(correlationIds, pending.CorrelationIds);
                foreach (var correlationId in pending.CorrelationIds)
                {
                    var childKey = CorrelationKey(parentKey.RunId, parentKey.LegacyTurn, correlationId);
                    if (!isTerminalReplay)
                        activeToolCalls = SetActiveToolCall(activeToolCalls, childKey, id);
                }
                pendingPresentations = pendingPresentations.Remove(parentKey);
            }
        }

        var entry = new ChatTimelineItem(
            id,
            ChatTimelineItemKind.ToolCall,
            e.Text,
            ToolName: toolName,
            ToolResult: ChatToolCallStatus.InProgress,
            IntentSummary: e.Text,
            ToolArgs: toolArgs,
            ToolCallId: e.ToolCallId,
            ToolIdentityStrength: identityStrength,
            ToolCorrelationIds: correlationIds,
            ToolRunId: correlationKey?.RunId,
            ToolLegacyTurn: correlationKey?.LegacyTurn ?? state.ToolLegacyTurn,
            HandoffInput: e.ToolCallId is { Length: > 0 } ? e.HandoffInput : null,
            ToolInputDetails: inputDetails,
            ToolActivityFacts: activityFacts,
            ToolParentCallId: e.ToolCallId is { Length: > 0 } && e.ParentCallId is { Length: > 0 } ? e.ParentCallId : null);
        entry = ApplyToolFeedback(entry, e.Feedback);
        if (correlationKey is { } outcomeParentKey)
        {
            foreach (var correlationId in correlationIds)
            {
                var outcomeKey = CorrelationKey(
                    outcomeParentKey.RunId,
                    outcomeParentKey.LegacyTurn,
                    correlationId);
                if (!pendingOutcomes.TryGetValue(outcomeKey, out var outcome))
                    continue;
                entry = ApplyToolOutcome(
                    entry,
                    outcome,
                    state.TerminalToolCorrelations?.ContainsKey(outcomeKey) == true
                        ? outcomeKey.RunId
                        : null);
                pendingOutcomes = pendingOutcomes.Remove(outcomeKey);
                if (!isTerminalReplay)
                    terminalCorrelations = terminalCorrelations.Remove(outcomeKey);
            }
            if (isTerminalReplay)
            {
                var closedAt = terminalCorrelations.TryGetValue(outcomeParentKey, out var retainedAt)
                    ? retainedAt
                    : state.ToolLegacyTurn;
                var protectedKeys = new HashSet<ChatToolCorrelationKey> { outcomeParentKey };
                foreach (var correlationId in correlationIds)
                {
                    var retainedKey = CorrelationKey(
                        outcomeParentKey.RunId,
                        outcomeParentKey.LegacyTurn,
                        correlationId);
                    protectedKeys.Add(retainedKey);
                    terminalCorrelations = terminalCorrelations.SetItem(retainedKey, closedAt);
                }
                terminalCorrelations = TrimTerminalCorrelations(
                    terminalCorrelations,
                    protectedKeys);
            }
            else
            {
                terminalCorrelations = terminalCorrelations.Remove(outcomeParentKey);
            }
        }
        if (isTerminalReplay && entry.ToolResult == ChatToolCallStatus.InProgress)
        {
            entry = entry with { ToolResult = ChatToolCallStatus.Interrupted };
        }

        return state with
        {
            Entries = state.Entries.Add(entry),
            NextId = state.NextId + 1,
            // Only update legacy positional slot for events without a correlation ID.
            ActiveToolCallId = e.ToolCallId is null ? id : state.ActiveToolCallId,
            ActiveToolCalls = activeToolCalls,
            PendingToolPresentations = pendingPresentations,
            PendingToolOutcomes = pendingOutcomes,
            TerminalToolCorrelations = terminalCorrelations,
            ActiveReasoningId = entry.ToolResult == ChatToolCallStatus.InProgress
                ? null
                : state.ActiveReasoningId,
            ReasoningStream = entry.ToolResult == ChatToolCallStatus.InProgress
                ? EndReasoningStream(state.ReasoningStream)
                : state.ReasoningStream,
            TurnActive = state.TurnActive || !isTerminalReplay
        };
    }

    private static ChatTimelineItem ApplyToolFeedback(ChatTimelineItem entry, ChatToolFeedback? feedback)
    {
        if (feedback is null)
            return entry with { ToolInputPreparing = false };
        var reviews = entry.ToolReviews ?? ImmutableList<ChatToolReview>.Empty;
        if (feedback.Review is { } review)
        {
            var index = reviews.FindIndex(item => item.Id == review.Id);
            // A denial is an outcome, not a transient phase that a later start can erase.
            if (index >= 0 && reviews[index].Status == "denied")
                review = reviews[index];
            reviews = index >= 0 ? reviews.SetItem(index, review) : reviews.Add(review);
            if (reviews.Count > 16)
                reviews = reviews.RemoveAt(0);
        }
        return entry with
        {
            ToolFeedbackSequence = feedback.Sequence,
            ToolInputPreparing = entry.ToolResult == ChatToolCallStatus.InProgress &&
                (feedback.PreparingInput || entry.ToolInputPreparing),
            ToolLiveDiff = entry.ToolResult == ChatToolCallStatus.InProgress
                ? feedback.Diff ?? entry.ToolLiveDiff : null,
            ToolReviews = reviews,
        };
    }

    static ChatTimelineState ApplyToolPresentation(ChatTimelineState state, ChatToolPresentationEvent e)
    {
        if (string.IsNullOrWhiteSpace(e.ParentToolCallId))
            return state;

        var parentKey = ResolvePendingParentKey(state, e.RunId, e.ParentToolCallId);
        var correlationIds = AddToolCorrelationId(
            System.Collections.Immutable.ImmutableHashSet<string>.Empty,
            e.ParentToolCallId);
        if (!string.IsNullOrWhiteSpace(e.ChildToolCallId))
            correlationIds = AddToolCorrelationId(correlationIds, e.ChildToolCallId);

        var entryIndex = FindToolEntryIndex(
            state,
            parentKey,
            allowTerminalLegacy: !string.IsNullOrWhiteSpace(e.RunId));
        if (entryIndex < 0)
        {
            var pending = state.PendingToolPresentations
                ?? System.Collections.Immutable.ImmutableDictionary<ChatToolCorrelationKey, ChatPendingToolPresentation>.Empty;
            var addedPending = false;
            if (pending.TryGetValue(parentKey, out var existing))
            {
                var toolName = e.IdentityStrength > existing.IdentityStrength
                    ? e.ToolName
                    : existing.ToolName;
                var strength = e.IdentityStrength > existing.IdentityStrength
                    ? e.IdentityStrength
                    : existing.IdentityStrength;
                pending = pending.SetItem(
                    parentKey,
                    existing with
                    {
                        ToolName = toolName,
                        IdentityStrength = strength,
                        ToolArgs = MergeToolArgs(existing.ToolArgs, e.ToolArgs),
                        ActivityFacts = OpenClaw.Shared.ChatToolActivityFacts.Merge(existing.ActivityFacts, e.ActivityFacts),
                        InputDetails = e.ToolName == toolName && e.IdentityStrength >= existing.IdentityStrength
                            ? e.InputDetails ?? existing.InputDetails : existing.InputDetails,
                        CorrelationIds = MergeToolCorrelationIds(existing.CorrelationIds, correlationIds)
                    });
            }
            else
            {
                addedPending = true;
                pending = MakeRoomForPendingRecord(
                    pending,
                    parentKey,
                    state.TerminalToolCorrelations);
                pending = pending.SetItem(
                    parentKey,
                    new ChatPendingToolPresentation(
                        e.ToolName,
                        e.IdentityStrength,
                        CloneToolArgs(e.ToolArgs),
                        correlationIds,
                        state.NextToolCorrelationSequence,
                        e.InputDetails, e.ActivityFacts));
            }

            var terminalCorrelations = state.TerminalToolCorrelations
                ?? System.Collections.Immutable.ImmutableDictionary<ChatToolCorrelationKey, long>.Empty;
            if (!e.ActivatesTurn && !state.TurnActive)
            {
                terminalCorrelations = terminalCorrelations.SetItem(parentKey, state.ToolLegacyTurn);
            }
            return state with
            {
                PendingToolPresentations = pending,
                TerminalToolCorrelations = terminalCorrelations,
                NextToolCorrelationSequence = addedPending
                    ? state.NextToolCorrelationSequence + 1
                    : state.NextToolCorrelationSequence,
                TurnActive = state.TurnActive || e.ActivatesTurn
            };
        }

        var entries = state.Entries;
        var entry = entries[entryIndex];
        var activatesExistingTurn =
            e.ActivatesTurn && entry.ToolResult == ChatToolCallStatus.InProgress;
        var identityIsStronger = e.IdentityStrength > entry.ToolIdentityStrength;
        var mergedCorrelationIds = MergeToolCorrelationIds(
            entry.ToolCorrelationIds
                ?? System.Collections.Immutable.ImmutableHashSet<string>.Empty,
            correlationIds);
        entry = entry with
        {
            ToolName = identityIsStronger ? e.ToolName : entry.ToolName,
            ToolIdentityStrength = identityIsStronger ? e.IdentityStrength : entry.ToolIdentityStrength,
            ToolArgs = MergeToolArgs(entry.ToolArgs, e.ToolArgs),
            ToolActivityFacts = OpenClaw.Shared.ChatToolActivityFacts.Merge(entry.ToolActivityFacts, e.ActivityFacts),
            ToolInputDetails = identityIsStronger || e.ToolName == entry.ToolName
                ? e.InputDetails ?? entry.ToolInputDetails : entry.ToolInputDetails,
            ToolCorrelationIds = mergedCorrelationIds
        };

        var activeToolCalls = state.ActiveToolCalls;
        if (state.TurnActive || activatesExistingTurn)
        {
            foreach (var correlationId in mergedCorrelationIds)
            {
                activeToolCalls = SetActiveToolCall(
                    activeToolCalls,
                    CorrelationKey(entry.ToolRunId, entry.ToolLegacyTurn, correlationId),
                    entry.Id);
            }
        }

        var pendingOutcomes = state.PendingToolOutcomes
            ?? System.Collections.Immutable.ImmutableDictionary<ChatToolCorrelationKey, ChatPendingToolOutcome>.Empty;
        foreach (var correlationId in mergedCorrelationIds)
        {
            var outcomeKey = CorrelationKey(entry.ToolRunId, entry.ToolLegacyTurn, correlationId);
            if (!pendingOutcomes.TryGetValue(outcomeKey, out var outcome))
                continue;
            entry = ApplyToolOutcome(
                entry,
                outcome,
                state.TerminalToolCorrelations?.ContainsKey(outcomeKey) == true
                    ? outcomeKey.RunId
                    : null);
            pendingOutcomes = pendingOutcomes.Remove(outcomeKey);
        }

        entries = entries.SetItem(entryIndex, entry);
        return state with
        {
            Entries = entries,
            ActiveToolCalls = activeToolCalls,
            PendingToolOutcomes = pendingOutcomes,
            TurnActive = state.TurnActive || activatesExistingTurn
        };
    }

    static ChatTimelineState ApplyToolOutput(ChatTimelineState state, ChatToolOutputEvent e) =>
        ApplyToolOutcome(state, e.Text, e.ToolCallId, e.RunId, ChatToolCallStatus.Success,
            handoffReceipt: e.ToolCallId is { Length: > 0 } ? e.HandoffReceipt : null,
            resultReference: e.ResultReference, diffFacts: e.DiffFacts, activityFacts: e.ActivityFacts);

    static ChatTimelineState ApplyToolProgress(ChatTimelineState state, ChatToolProgressEvent e)
    {
        if (string.IsNullOrWhiteSpace(e.ToolCallId) || string.IsNullOrEmpty(e.Text))
            return state;
        var key = ResolveBufferedCorrelationKey(state, e.RunId, e.ToolCallId);
        var (entries, id) = ResolveToolEntry(state, key);
        var index = id is null ? -1 : entries.FindIndex(entry => entry.Id == id);
        if (index < 0 || entries[index].ToolResult != ChatToolCallStatus.InProgress
            || (e.Sequence > 0 && e.Sequence <= entries[index].ToolProgressSequence))
            return state;
        var entry = entries[index];
        var output = e.Append ? (entry.ToolOutput ?? "") + e.Text : e.Text;
        // Streaming output is a bounded preview; terminal results own the final text.
        if (output.Length > 64 * 1024)
            output = output[..(64 * 1024)] + "\n[Output truncated]";
        return state with
        {
            Entries = entries.SetItem(index, entry with
            {
                ToolOutput = output,
                ToolProgressSequence = Math.Max(entry.ToolProgressSequence, e.Sequence),
            }),
        };
    }

    static ChatTimelineState ApplyToolError(ChatTimelineState state, ChatToolErrorEvent e) =>
        ApplyToolOutcome(
            state, e.Text, e.ToolCallId, e.RunId, ChatToolCallStatus.Error, e.ErrorTextQuality,
            resultReference: e.ResultReference, activityFacts: e.ActivityFacts);

    static ChatTimelineState ApplyToolOutcome(
        ChatTimelineState state,
        string text,
        string? toolCallId,
        string? runId,
        ChatToolCallStatus status,
        ChatToolErrorTextQuality errorTextQuality = ChatToolErrorTextQuality.Unspecified,
        OpenClaw.Shared.ChatToolHandoffReceipt? handoffReceipt = null,
        ChatToolResultReference? resultReference = null,
        OpenClaw.Shared.ChatToolResultDiffFacts? diffFacts = null,
        OpenClaw.Shared.ChatToolActivityFacts? activityFacts = null)
    {
        var sequence = state.NextToolOutcomeSequence;
        var incoming = new ChatPendingToolOutcome(text, status, sequence, errorTextQuality, handoffReceipt, resultReference, diffFacts, activityFacts);
        var key = toolCallId is { Length: > 0 }
            ? ResolveBufferedCorrelationKey(state, runId, toolCallId)
            : default(ChatToolCorrelationKey?);
        var recoveryRunId = key is { } recoveryKey
            && state.TerminalToolCorrelations?.ContainsKey(recoveryKey) == true
                ? runId
                : null;
        var (entries, entryId) = ResolveToolEntry(state, key);
        if (entryId is { } tid)
        {
            var idx = entries.FindIndex(en => en.Id == tid);
            if (idx >= 0)
            {
                var entry = entries[idx];
                // Ending a live turn advances the legacy epoch. Only a replay
                // created in this still-idle epoch may recover without a run ID.
                var recoverLegacyReplay = !state.TurnActive && entry.ToolRunId is null &&
                    entry.ToolLegacyTurn == state.ToolLegacyTurn &&
                    (key is null || state.TerminalToolCorrelations?.ContainsKey(key.Value) == true);
                entries = entries.SetItem(idx,
                    ApplyToolOutcome(entry, incoming, recoveryRunId, recoverLegacyReplay));
            }
        }

        var pendingOutcomes = state.PendingToolOutcomes
            ?? System.Collections.Immutable.ImmutableDictionary<ChatToolCorrelationKey, ChatPendingToolOutcome>.Empty;
        if (entryId is null
            && key is { } pendingKey)
        {
            pendingOutcomes = MakeRoomForPendingRecord(
                pendingOutcomes,
                pendingKey,
                state.TerminalToolCorrelations);
            pendingOutcomes = pendingOutcomes.SetItem(
                pendingKey,
                pendingOutcomes.TryGetValue(pendingKey, out var existing)
                    ? SelectToolOutcome(existing, incoming)
                    : incoming);
        }

        return state with
        {
            Entries = entries,
            PendingToolOutcomes = pendingOutcomes,
            NextToolOutcomeSequence = sequence + 1,
            // Don't remove from ActiveToolCalls here: multiple output events can arrive
            // for the same tool (command_output + item end). Mapping is cleared at turn end.
            ActiveToolCallId = (entryId == state.ActiveToolCallId) ? null : state.ActiveToolCallId,
            ActiveToolCalls = state.ActiveToolCalls,
            // NOTE: PendingPermission intentionally preserved. Exec-approval
            // events interleave with tool item events (chip start → approval
            // → tool output), so wiping the banner on tool output would race
            // it off-screen. Callers clear via ClearPermission on user click
            // or on phase=resolved.
        };
    }

    static ChatTimelineItem ApplyToolOutcome(
        ChatTimelineItem entry,
        ChatPendingToolOutcome incoming,
        string? incomingRunId = null,
        bool recoverLegacyReplay = false)
    {
        if (incoming.ActivityFacts is not null && incoming.Sequence >= entry.ToolOutcomeSequence)
            entry = entry with { ToolActivityFacts = OpenClaw.Shared.ChatToolActivityFacts.Merge(entry.ToolActivityFacts, incoming.ActivityFacts) };
        var currentStatus = entry.ToolResult ?? ChatToolCallStatus.InProgress;
        var currentPrecedence = ToolOutcomePrecedence(currentStatus);
        var incomingPrecedence = ToolOutcomePrecedence(incoming.Status);
        var currentErrorQuality = currentStatus == ChatToolCallStatus.Error
            ? entry.ToolErrorTextQuality
            : ChatToolErrorTextQuality.Unspecified;
        var incomingErrorQuality = incoming.Status == ChatToolCallStatus.Error
            ? incoming.ErrorTextQuality
            : ChatToolErrorTextQuality.Unspecified;
        if (incomingPrecedence < currentPrecedence
            || (incomingPrecedence == currentPrecedence
                && (incomingErrorQuality < currentErrorQuality
                    || (incomingErrorQuality == currentErrorQuality
                        && incoming.Sequence < entry.ToolOutcomeSequence))))
        {
            if (currentStatus == ChatToolCallStatus.Interrupted
                && incoming.Status == ChatToolCallStatus.Success
                && (recoverLegacyReplay ||
                    !string.IsNullOrWhiteSpace(incomingRunId) &&
                    string.Equals(incomingRunId, entry.ToolRunId, StringComparison.Ordinal))
                && incoming.Sequence >= entry.ToolOutcomeSequence)
            {
                return entry with
                {
                    ToolResult = ChatToolCallStatus.Success,
                    ToolOutput = string.IsNullOrEmpty(incoming.Text) && entry.ToolOutput is not null
                        ? entry.ToolOutput
                        : incoming.Text,
                    ToolOutcomeSequence = incoming.Sequence,
                    ToolErrorTextQuality = incomingErrorQuality,
                    HandoffReceipt = incoming.HandoffReceipt,
                    ToolResultReference = incoming.ResultReference,
                    ToolResultDiffFacts = incoming.DiffFacts,
                };
            }

            if (currentStatus == ChatToolCallStatus.Interrupted
                && incoming.Sequence >= entry.ToolOutcomeSequence
                && !string.IsNullOrEmpty(incoming.Text))
            {
                return entry with
                {
                    ToolOutput = incoming.Text,
                    ToolOutcomeSequence = incoming.Sequence,
                    ToolResultReference = incoming.ResultReference,
                };
            }
            return entry;
        }

        return entry with
        {
            ToolResult = incoming.Status,
            ToolInputPreparing = false,
            ToolLiveDiff = null,
            ToolOutput = string.IsNullOrEmpty(incoming.Text) && entry.ToolOutput is not null
                ? entry.ToolOutput
                : incoming.Text,
            ToolOutcomeSequence = incoming.Sequence,
            ToolErrorTextQuality = incomingErrorQuality,
            HandoffReceipt = incoming.Status == ChatToolCallStatus.Success
                ? incoming.HandoffReceipt ?? entry.HandoffReceipt : null,
            ToolResultDiffFacts = incoming.Status == ChatToolCallStatus.Success
                ? incoming.DiffFacts ?? entry.ToolResultDiffFacts : null,
            ToolResultReference = incoming.ResultReference ??
                (incoming.Status == currentStatus && string.IsNullOrEmpty(incoming.Text) ? entry.ToolResultReference : null),
        };
    }

    static ChatPendingToolOutcome SelectToolOutcome(
        ChatPendingToolOutcome existing,
        ChatPendingToolOutcome incoming)
    {
        var selected = SelectPendingOutcome(existing, incoming);
        selected = selected with { ActivityFacts = OpenClaw.Shared.ChatToolActivityFacts.Merge(
            existing.Sequence <= incoming.Sequence ? existing.ActivityFacts : incoming.ActivityFacts,
            existing.Sequence <= incoming.Sequence ? incoming.ActivityFacts : existing.ActivityFacts) };
        var other = selected.Sequence == incoming.Sequence ? existing : incoming;
        // A later duplicate success without result details must not discard earlier diff facts.
        return selected is { Status: ChatToolCallStatus.Success, DiffFacts: null } &&
            other is { Status: ChatToolCallStatus.Success, DiffFacts: { } facts }
                ? selected with { DiffFacts = facts }
                : selected;
    }

    static ChatPendingToolOutcome SelectPendingOutcome(
        ChatPendingToolOutcome existing,
        ChatPendingToolOutcome incoming)
    {
        var existingPrecedence = ToolOutcomePrecedence(existing.Status);
        var incomingPrecedence = ToolOutcomePrecedence(incoming.Status);
        if (incomingPrecedence != existingPrecedence)
            return incomingPrecedence > existingPrecedence ? incoming : existing;
        if (incoming.Status == ChatToolCallStatus.Error
            && incoming.ErrorTextQuality != existing.ErrorTextQuality)
            return incoming.ErrorTextQuality > existing.ErrorTextQuality ? incoming : existing;
        return incoming.Sequence >= existing.Sequence ? incoming : existing;
    }

    static int ToolOutcomePrecedence(ChatToolCallStatus status) => status switch
    {
        ChatToolCallStatus.Error => 3,
        ChatToolCallStatus.Interrupted => 2,
        ChatToolCallStatus.Success => 1,
        _ => 0
    };

    static System.Collections.Immutable.ImmutableHashSet<string> AddToolCorrelationId(
        System.Collections.Immutable.ImmutableHashSet<string> correlationIds,
        string correlationId)
    {
        if (string.IsNullOrWhiteSpace(correlationId)
            || correlationIds.Contains(correlationId)
            || correlationIds.Count >= MaxToolCorrelationIds)
        {
            return correlationIds;
        }
        return correlationIds.Add(correlationId);
    }

    static System.Collections.Immutable.ImmutableHashSet<string> MergeToolCorrelationIds(
        System.Collections.Immutable.ImmutableHashSet<string> existing,
        IEnumerable<string> incoming)
    {
        var merged = existing;
        foreach (var correlationId in incoming)
            merged = AddToolCorrelationId(merged, correlationId);
        return merged;
    }

    /// <summary>
    /// Resolve which timeline entry a tool output/error belongs to.
    /// Prefers ID-based lookup (parallel-safe); falls back to ActiveToolCallId only for legacy events (no ID).
    /// </summary>
    static (System.Collections.Immutable.ImmutableList<ChatTimelineItem> Entries, string? EntryId) ResolveToolEntry(
        ChatTimelineState state,
        ChatToolCorrelationKey? key)
    {
        if (key is { } correlationKey)
        {
            if (state.ActiveToolCalls.TryGetValue(correlationKey, out var entryId))
                return (state.Entries, entryId);

            if (correlationKey.RunId is null
                && state.TerminalToolCorrelations?.ContainsKey(correlationKey) != true)
            {
                return (state.Entries, null);
            }

            var existingIndex = FindToolEntryIndex(
                state,
                correlationKey,
                allowTerminalLegacy: true);
            return existingIndex >= 0
                ? (state.Entries, state.Entries[existingIndex].Id)
                : (state.Entries, null);
        }

        // No ID: legacy positional fallback.
        return (state.Entries, state.ActiveToolCallId);
    }

    static int FindToolEntryIndex(
        ChatTimelineState state,
        ChatToolCorrelationKey key,
        bool allowTerminalLegacy)
    {
        for (var i = state.Entries.Count - 1; i >= 0; i--)
        {
            var entry = state.Entries[i];
            if (entry.Kind != ChatTimelineItemKind.ToolCall)
                continue;
            if (!string.Equals(entry.ToolRunId, key.RunId, StringComparison.Ordinal)
                || entry.ToolLegacyTurn != key.LegacyTurn)
            {
                continue;
            }
            if (!allowTerminalLegacy
                && key.RunId is null
                && entry.ToolResult != ChatToolCallStatus.InProgress)
            {
                continue;
            }
            if (string.Equals(entry.ToolCallId, key.ToolCallId, StringComparison.Ordinal)
                || entry.ToolCorrelationIds?.Contains(key.ToolCallId) == true)
            {
                return i;
            }
        }
        return -1;
    }

    static ChatToolCorrelationKey ResolvePendingParentKey(
        ChatTimelineState state,
        string? runId,
        string toolCallId)
    {
        var current = CurrentCorrelationKey(state, runId, toolCallId);
        if (state.PendingToolPresentations?.ContainsKey(current) == true)
            return current;
        if (!string.IsNullOrWhiteSpace(runId) || state.TurnActive)
            return current;

        return state.PendingToolPresentations?.Keys
            .Where(key => key.RunId is null
                && string.Equals(key.ToolCallId, toolCallId, StringComparison.Ordinal)
                && state.TerminalToolCorrelations?.ContainsKey(key) == true)
            .OrderByDescending(key => key.LegacyTurn)
            .FirstOrDefault() is { ToolCallId.Length: > 0 } retained
                ? retained
                : current;
    }

    static ChatToolCorrelationKey ResolveBufferedCorrelationKey(
        ChatTimelineState state,
        string? runId,
        string toolCallId)
    {
        var current = CurrentCorrelationKey(state, runId, toolCallId);
        if (state.ActiveToolCalls.ContainsKey(current)
            || state.PendingToolOutcomes?.ContainsKey(current) == true)
        {
            return current;
        }

        var pendingParent = state.PendingToolPresentations?
            .Where(pair =>
                string.Equals(pair.Key.RunId, current.RunId, StringComparison.Ordinal)
                && (pair.Key.RunId is not null || pair.Key.LegacyTurn == current.LegacyTurn)
                && pair.Value.CorrelationIds.Contains(toolCallId))
            .Select(pair => pair.Key)
            .FirstOrDefault();
        if (pendingParent is { ToolCallId.Length: > 0 })
        {
            return CorrelationKey(
                pendingParent.Value.RunId,
                pendingParent.Value.LegacyTurn,
                toolCallId);
        }

        if (runId is null && !state.TurnActive)
        {
            var retainedEntryKey = state.TerminalToolCorrelations?.Keys
                .Where(key => key.RunId is null
                    && string.Equals(key.ToolCallId, toolCallId, StringComparison.Ordinal))
                .OrderByDescending(key => key.LegacyTurn)
                .FirstOrDefault();
            if (retainedEntryKey is { ToolCallId.Length: > 0 })
                return retainedEntryKey.Value;

            var retainedParent = state.PendingToolPresentations?
                .Where(pair => pair.Key.RunId is null
                    && pair.Value.CorrelationIds.Contains(toolCallId)
                    && state.TerminalToolCorrelations?.ContainsKey(pair.Key) == true)
                .OrderByDescending(pair => pair.Key.LegacyTurn)
                .Select(pair => pair.Key)
                .FirstOrDefault();
            if (retainedParent is { ToolCallId.Length: > 0 })
            {
                return CorrelationKey(
                    retainedParent.Value.RunId,
                    retainedParent.Value.LegacyTurn,
                    toolCallId);
            }
        }
        return current;
    }

    static ChatToolCorrelationKey CurrentCorrelationKey(
        ChatTimelineState state,
        string? runId,
        string toolCallId) =>
        CorrelationKey(
            string.IsNullOrWhiteSpace(runId) ? null : runId,
            string.IsNullOrWhiteSpace(runId) ? state.ToolLegacyTurn : 0,
            toolCallId);

    static ChatToolCorrelationKey CorrelationKey(
        string? runId,
        long legacyTurn,
        string toolCallId) =>
        new(runId, runId is null ? legacyTurn : 0, toolCallId);

    static ImmutableDictionary<ChatToolCorrelationKey, TValue> MakeRoomForPendingRecord<TValue>(
        ImmutableDictionary<ChatToolCorrelationKey, TValue> pending,
        ChatToolCorrelationKey incomingKey,
        ImmutableDictionary<ChatToolCorrelationKey, long>? terminalCorrelations)
    {
        if (pending.ContainsKey(incomingKey) || pending.Count < MaxPendingToolRecords)
            return pending;

        var keyToRemove = pending
            .OrderBy(pair => terminalCorrelations?.TryGetValue(pair.Key, out var closedAt) == true
                ? closedAt
                : long.MaxValue)
            .ThenBy(pair => pair.Value switch
            {
                ChatPendingToolPresentation presentation => presentation.Sequence,
                ChatPendingToolOutcome outcome => outcome.Sequence,
                _ => long.MaxValue
            })
            .ThenBy(pair => pair.Key.LegacyTurn)
            .ThenBy(pair => pair.Key.RunId, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.ToolCallId, StringComparer.Ordinal)
            .First()
            .Key;
        return pending.Remove(keyToRemove);
    }

    static ImmutableDictionary<ChatToolCorrelationKey, string> SetActiveToolCall(
        ImmutableDictionary<ChatToolCorrelationKey, string> active,
        ChatToolCorrelationKey key,
        string entryId)
    {
        if (!active.ContainsKey(key) && active.Count >= MaxToolCorrelationIds)
            active = active.Remove(active.Keys.First());
        return active.SetItem(key, entryId);
    }

    static ImmutableDictionary<ChatToolCorrelationKey, long> TrimTerminalCorrelations(
        ImmutableDictionary<ChatToolCorrelationKey, long> terminal,
        IReadOnlySet<ChatToolCorrelationKey> protectedKeys)
    {
        if (terminal.Count <= MaxTerminalToolCorrelations)
            return terminal;

        foreach (var key in terminal
            .Where(pair => !protectedKeys.Contains(pair.Key))
            .OrderBy(pair => pair.Value)
            .ThenBy(pair => pair.Key.LegacyTurn)
            .ThenBy(pair => pair.Key.RunId, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.ToolCallId, StringComparer.Ordinal)
            .Select(pair => pair.Key)
            .Take(terminal.Count - MaxTerminalToolCorrelations))
        {
            terminal = terminal.Remove(key);
        }
        return terminal;
    }

    static JsonObject? CloneToolArgs(JsonObject? args)
    {
        if (args is null || args.Count == 0)
            return null;

        var clone = new JsonObject();
        foreach (var (key, value) in args)
        {
            if (value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var text))
                clone[key] = text;
        }
        return clone.Count == 0 ? null : clone;
    }

    static JsonObject? MergeToolArgs(JsonObject? existing, JsonObject? incoming)
    {
        var merged = CloneToolArgs(existing) ?? new JsonObject();
        if (incoming is not null)
        {
            foreach (var (key, value) in incoming)
            {
                if (value is not JsonValue jsonValue || !jsonValue.TryGetValue<string>(out var incomingText))
                    continue;

                if (merged[key] is JsonValue existingValue
                    && existingValue.TryGetValue<string>(out var existingText)
                    && !string.IsNullOrEmpty(existingText)
                    && !string.Equals(existingText, incomingText, StringComparison.Ordinal))
                {
                    var combined = existingText + "\n" + incomingText;
                    merged[key] = combined.Length > 512 ? combined[..509] + "..." : combined;
                }
                else
                {
                    merged[key] = incomingText;
                }
            }
        }
        return merged.Count == 0 ? null : merged;
    }

    static ChatTimelineState ApplyBackgroundFinal(ChatTimelineState state, string text)
    {
        var activeIndex = state.Entries.FindIndex(entry => entry.Id == state.ActiveAssistantId);
        var entry = new ChatTimelineItem($"e{state.NextId}", ChatTimelineItemKind.Assistant,
            text, IsBackgroundFinal: true);
        // Keep the current assistant at the frontier so its next delta still
        // extends the same entry rather than creating a new segment.
        return state with
        {
            Entries = state.Entries.Insert(activeIndex >= 0 ? activeIndex : state.Entries.Count, entry),
            NextId = state.NextId + 1
        };
    }

    static ChatTimelineState UpsertAssistant(ChatTimelineState state, string text, bool replace, bool streaming, bool reconcilePrevious = false,
        OpenClaw.Shared.ChatMessagePresentation? presentation = null, bool isContentPart = false,
        bool replacesStreamText = false)
    {
        text ??= string.Empty;
        if (replacesStreamText && presentation?.RunId is { } replacementRun)
        {
            var start = state.Entries.FindLastIndex(entry => IsUserTurnBoundary(entry) ||
                entry.Presentation is { TurnBoundary: true } or { IsIndependent: true } ||
                (entry.Presentation?.RunId ?? entry.ToolRunId) is { } run && run != replacementRun) + 1;
            var replaced = state.Entries.Skip(start).Where(entry =>
                entry.Kind == ChatTimelineItemKind.Assistant && entry.IsStreaming &&
                entry.Presentation?.RunId == replacementRun &&
                (entry.Presentation.MessageId is null || presentation.MessageId is null ||
                    entry.Presentation.MessageId == presentation.MessageId)).ToArray();
            if (replaced.Length > 0)
            {
                var ids = replaced.Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
                var first = replaced[0] with { Text = text, IsStreaming = streaming, Presentation = presentation };
                return state with
                {
                    Entries = state.Entries.Where(entry => entry.Id == first.Id || !ids.Contains(entry.Id))
                        .Select(entry => entry.Id == first.Id ? first : entry).ToImmutableList(),
                    ActiveAssistantId = first.Id,
                };
            }
        }
        // Unsigned parts use the web's ordered persisted-prefix fallback, within
        // the current causal interval. Unrelated text is never a replacement.
        if (isContentPart && presentation is { Phase: not null, RunId: not null, BlockId: null } &&
            state.Entries.LastOrDefault(entry => entry.Kind == ChatTimelineItemKind.Assistant)?.Presentation?.Phase
                is { } lastPhase && lastPhase != presentation.Phase)
        {
            var start = state.Entries.FindLastIndex(entry => IsUserTurnBoundary(entry) ||
                entry.Presentation is { TurnBoundary: true } or { IsIndependent: true } ||
                (entry.Presentation?.RunId ?? entry.ToolRunId) is { } run && run != presentation.RunId) + 1;
            var incomingText = text.Trim();
            var cursor = 0;
            var lastMatch = -1;
            var lastStart = 0;
            for (var index = start; index < state.Entries.Count; index++)
            {
                var candidate = state.Entries[index];
                if (candidate.Kind == ChatTimelineItemKind.Assistant &&
                    SameAssistantSegment(candidate.Presentation, presentation) &&
                    candidate.Presentation is { BlockId: null } &&
                    candidate.Presentation.RunId == presentation.RunId)
                {
                    var existingText = candidate.Text.Trim();
                    if (existingText.Length == 0 || incomingText.Length == 0)
                        continue;
                    while (cursor > 0 && cursor < incomingText.Length && char.IsWhiteSpace(incomingText[cursor]))
                        cursor++;
                    var remaining = incomingText[cursor..];
                    if (existingText.StartsWith(remaining, StringComparison.Ordinal))
                        return state with
                        {
                            Entries = state.Entries.SetItem(index, candidate with
                            {
                                IsStreaming = streaming,
                            }),
                        };
                    if (remaining.StartsWith(existingText, StringComparison.Ordinal))
                    {
                        lastMatch = index;
                        lastStart = cursor;
                        cursor += existingText.Length;
                    }
                    else if (cursor > 0)
                        break;
                }
            }
            if (lastMatch >= 0 && state.Entries[lastMatch].IsStreaming)
                return state with
                {
                    Entries = state.Entries.SetItem(lastMatch, state.Entries[lastMatch] with
                    {
                        Text = incomingText[lastStart..], IsStreaming = streaming,
                    }),
                };
        }
        // A supplied message/block identity can reconcile a cumulative snapshot in
        // place across tool rows. Run IDs alone never identify a transcript row.
        if (replace && presentation is { } incoming &&
            (incoming.MessageId is not null || incoming.BlockId is not null || incoming.StreamItemId is not null))
        {
            for (var index = state.Entries.Count - 1; index >= 0; index--)
            {
                var candidate = state.Entries[index];
                if (IsUserTurnBoundary(candidate))
                    break;
                var adoptsPreamble = candidate.Presentation is
                    { MessageId: null, StreamItemId: not null, RunId: not null, IsImported: false } live &&
                    !incoming.IsImported && live.RunId == incoming.RunId && live.StreamItemId == incoming.StreamItemId;
                // A saved row takes over the live reply it repeats exactly, or as the Gateway's cut copy.
                const string cutMarker = "\n...(truncated)...";
                var adoptsReply = incoming.MessageId is not null &&
                    candidate.Presentation is { MessageId: null, StreamItemId: null, RunId: { } liveRun } &&
                    liveRun == incoming.RunId && (candidate.Presentation.Phase ?? incoming.Phase) == incoming.Phase &&
                    (candidate.Text.TrimEnd() == text.TrimEnd() || text.Length > cutMarker.Length && text.EndsWith(cutMarker, StringComparison.Ordinal) &&
                        candidate.Text.StartsWith(text[..^cutMarker.Length], StringComparison.Ordinal));
                if (candidate.Kind == ChatTimelineItemKind.Assistant &&
                    SameAssistantSegment(candidate.Presentation, incoming, ignorePhase: true) &&
                    (adoptsPreamble || adoptsReply || (incoming.MessageId is null || candidate.Presentation?.MessageId == incoming.MessageId) &&
                        candidate.Presentation?.BlockId == incoming.BlockId) &&
                    candidate.Presentation?.StreamItemId == incoming.StreamItemId)
                {
                    return state with
                    {
                        Entries = state.Entries.SetItem(index, candidate with
                        {
                            Text = adoptsReply ? candidate.Text : text, IsStreaming = streaming,
                            Presentation = incoming with { Phase = incoming.Phase ?? candidate.Presentation?.Phase },
                        }),
                    };
                }
                if (candidate.Presentation is { TurnBoundary: true } or { IsIndependent: true })
                    break;
            }
        }
        if (state.ActiveAssistantId is { } aid)
        {
            var idx = state.Entries.FindIndex(e => e.Id == aid);
            // Only take the fast-path when the active assistant entry is still
            // the timeline frontier (the last entry). If a tool call (or any
            // other entry kind) has been appended after it, the active
            // assistant belongs to a closed intra-turn segment — merging into
            // it would silently overwrite the prior segment's bubble when the
            // model resumes speaking after a tool call (assistant₁ → tool →
            // assistant₂ within a single turn). Fall through to the scan-back
            // logic instead; its reconcile/byte-equal guards still collapse
            // the deltas-then-final case correctly because the streaming
            // preview remains marked IsStreaming=true.
            if (idx >= 0 && idx == state.Entries.Count - 1 &&
                !(replace && streaming && StartsReplyAfterSavedRow(state.Entries, idx, presentation, text)) &&
                (SameAssistantSegment(state.Entries[idx].Presentation, presentation) ||
                 CanRefineUnphasedStream(state.Entries[idx], presentation, text)))
            {
                var existing = state.Entries[idx];
                // Even on the fast-path, if the incoming text is cumulative-
                // for-turn (replace=true) it may carry an EARLIER assistant
                // bubble's text as a prefix — the bubble whose final arrived
                // AFTER a tool call within the same turn. Stripping the LCP of
                // that earlier bubble keeps the post-tool segment alone in
                // this bubble. Without this, the second cumulative chat.message
                // for the same post-tool segment would re-introduce the
                // previous bubble's text as a prefix.
                //
                // For delta appends (replace=false), use an overlap-aware
                // concatenation: if the existing bubble already ends with
                // (any prefix of) the incoming delta, only append the
                // non-overlapping suffix. This collapses the gateway's
                // redundant tail-emissions — e.g. a final chat.message
                // carrying "...mounted here." followed by an
                // agent.message.delta carrying " D: is mounted here." that
                // would otherwise produce "...mounted here. D: is mounted here.".
                var fastPathText = replace
                    ? StripAssistantPrefix(state.Entries, text, idx, presentation)
                    : AppendWithOverlap(existing.Text, text);
                // A cumulative frame that strips to empty has no new text for
                // this bubble. The reconcile and new-bubble paths already
                // leave the timeline alone. Do the same here.
                if (replace && !string.IsNullOrEmpty(text) && string.IsNullOrEmpty(fastPathText))
                    return state;
                return state with
                {
                    Entries = state.Entries.SetItem(idx, existing with
                    {
                        Text = fastPathText,
                        IsStreaming = streaming,
                        Presentation = KeepSavedId(existing, presentation, fastPathText),
                    })
                };
            }
        }

        // A final ChatMessageEvent that arrives without an ActiveAssistantId
        // must, in certain cases, reconcile into the most recent Assistant
        // entry instead of creating a duplicate bubble:
        //
        //  • `reconcilePrevious` flag: explicit opt-in from the provider,
        //    used when the gateway emits the final message AFTER tool entries
        //    have been appended (text → tool → tool output → final text). The
        //    flag lets the reducer collapse the streaming preview into the
        //    final text even though the immediate last entry is a ToolCall.
        //
        //  • Identical-text safety net: if the most recent Assistant entry
        //    (within the same turn — i.e. before any User boundary) has
        //    byte-equal text to the incoming message, collapse them
        //    regardless of any flag. This catches duplicate ChatMessageEvent
        //    emissions from the gateway (see the duplicate-bubble screenshot
        //    bug where the same final text was rendered twice in a row).
        if (replace && state.Entries.Count > 0)
        {
            // Scan backward for the most recent Assistant entry — not just
            // the very last one (see reasons above).
            for (var li = state.Entries.Count - 1; li >= 0; li--)
            {
                var candidate = state.Entries[li];
                if (candidate.IsBackgroundFinal)
                    continue;
                if (candidate.Kind == ChatTimelineItemKind.Assistant)
                {
                    // A late final may repair the retired frontier. Neither it nor a
                    // byte-equal replay may merge distinct segments across tool rows.
                    var hasInterveningEntries = (li < state.Entries.Count - 1);
                    var shouldMerge = !hasInterveningEntries &&
                        (SameAssistantSegment(candidate.Presentation, presentation) ||
                         CanRefineUnphasedStream(candidate, presentation, text,
                             candidate.Id == state.ReconcilableAssistantId)) &&
                        (string.Equals(candidate.Text, text, StringComparison.Ordinal)
                         || (reconcilePrevious && (candidate.IsStreaming ||
                             candidate.Id == state.ReconcilableAssistantId)));
                    if (!shouldMerge)
                        break;

                    // The incoming text may be CUMULATIVE-for-the-turn (gateway
                    // re-emits all-blocks-so-far in each chat.message frame).
                    // When reconciling into a still-streaming assistant bubble
                    // whose stored text is already the STRIPPED tail (because
                    // earlier fast-path SetItems stripped prior segments), we
                    // must apply the same strip here — otherwise we silently
                    // overwrite the bubble with the full cumulative, re-
                    // introducing every earlier intra-turn segment as a prefix
                    // on this bubble (live repro: B3 appears correctly
                    // initially, then later cumulative frames that arrive
                    // after ActiveAssistantId has been cleared by
                    // ApplyTurnEnd come through this reconcile path and
                    // prepend B1+B2's content to B3 — see the
                    // IntraTurnLateReconcile_AfterTurnEnd_DoesNotPrependPriorSegments
                    // test).
                    var mergedText = string.Equals(candidate.Text, text, StringComparison.Ordinal)
                        ? text
                        : StripAssistantPrefix(state.Entries, text, li, presentation);

                    // Duplicate-resend / gateway-regression guard: if the
                    // incoming cumulative is fully consumed by the OTHER
                    // priors in this turn (strip returned ""), the frame
                    // carries no new content for the candidate — treat as
                    // no-op rather than blanking the bubble. Mirrors the
                    // symmetric guard on the new-bubble path below.
                    if (!string.IsNullOrEmpty(text) && string.IsNullOrEmpty(mergedText))
                        return state;

                    return state with
                    {
                        Entries = state.Entries.SetItem(li, candidate with
                        {
                            Text = mergedText,
                            IsStreaming = streaming,
                            Presentation = KeepSavedId(candidate, presentation, mergedText),
                        })
                    };
                }
                // A user row or turn-starting notice separates the previous reply.
                if (IsUserTurnBoundary(candidate) ||
                    candidate.Presentation is { TurnBoundary: true } or { IsIndependent: true })
                    break;
            }
        }

        // The text we received may be CUMULATIVE-for-the-turn (the gateway's
        // chat.message events carry block-streamed content where every frame
        // includes all prior blocks in this turn — see the comment in
        // OpenClawChatDataProvider.OnChatMessageReceived). When we fall
        // through to "create a new bubble" because a tool call was appended
        // mid-turn, naïvely persisting the cumulative text would duplicate
        // the previous assistant bubble's content as a prefix on the new
        // bubble. Strip that prefix so the new bubble shows only the new
        // segment.
        var effectiveText = replace
            ? StripAssistantPrefix(state.Entries, text, -1, presentation)
            : text;

        // DUPLICATE-RESEND: when the gateway re-emits a final chat.message
        // whose cumulative text is identical to (or fully consumed by) the
        // already-rendered prior bubbles, StripCumulativeTurnPrefix returns
        // an empty string. The !hasInterveningEntries guard above
        // intentionally blocks the scan-back byte-equal merge from
        // collapsing it in place; rather than appending an empty new
        // bubble, treat the event as a no-op resend of an existing
        // bubble and leave the timeline unchanged.
        if (replace && !string.IsNullOrEmpty(text) && string.IsNullOrEmpty(effectiveText))
        {
            return state;
        }

        var id = $"e{state.NextId}";
        return state with
        {
            Entries = state.Entries.Add(new(id, ChatTimelineItemKind.Assistant, effectiveText, IsStreaming: streaming,
                Presentation: presentation)),
            NextId = state.NextId + 1,
            // INVARIANT: ActiveAssistantId is only ever assigned here — it is
            // always the id of the most recently *created* Assistant entry.
            // Do NOT reassign it from the scan-back merge target above; the
            // frontier gate at the top of this method relies on this invariant
            // to detect when the active assistant is no longer the timeline
            // frontier.
            ActiveAssistantId = id
        };
    }

    private static bool SameAssistantSegment(
        OpenClaw.Shared.ChatMessagePresentation? left,
        OpenClaw.Shared.ChatMessagePresentation? right,
        bool ignorePhase = false,
        bool ignoreBlockId = false) =>
        (ignorePhase || left?.Phase == right?.Phase) &&
        (left?.RunId is null || right?.RunId is null || left.RunId == right.RunId) &&
        (left?.MessageId is null || right?.MessageId is null || left.MessageId == right.MessageId) &&
        (ignoreBlockId || left?.BlockId is null || right?.BlockId is null || left.BlockId == right.BlockId) &&
        left?.StreamItemId == right?.StreamItemId &&
        left?.ProvenanceKind == right?.ProvenanceKind && left?.SourceSessionKey == right?.SourceSessionKey &&
        left?.SourceTool == right?.SourceTool && left?.SenderSession == right?.SenderSession &&
        left?.SenderAgentId == right?.SenderAgentId &&
        left?.AutomationRunId == right?.AutomationRunId &&
        (right?.TurnBoundary != true || left?.MessageId is not null && left.MessageId == right.MessageId);

    // The final live frame repeats a saved reply without its ID; a reload still needs that ID to match the row.
    private static OpenClaw.Shared.ChatMessagePresentation? KeepSavedId(
        ChatTimelineItem entry, OpenClaw.Shared.ChatMessagePresentation? incoming, string text) =>
        incoming is { MessageId: null } && entry.Presentation?.MessageId is { } savedId && entry.Text == text
            ? incoming with { MessageId = savedId } : incoming ?? entry.Presentation;

    // Live text has no message ID. Unless it still begins with the saved row's text, it is the next
    // reply and must not overwrite that row.
    private static bool StartsReplyAfterSavedRow(
        System.Collections.Immutable.ImmutableList<ChatTimelineItem> entries, int savedIndex,
        OpenClaw.Shared.ChatMessagePresentation? incoming, string text) =>
        entries[savedIndex].Presentation?.MessageId is not null && incoming?.MessageId is null &&
        !StripAssistantPrefix(entries, text, savedIndex, incoming)
            .StartsWith(entries[savedIndex].Text, StringComparison.Ordinal);

    private static bool CanRefineUnphasedStream(
        ChatTimelineItem entry, OpenClaw.Shared.ChatMessagePresentation? incoming, string text,
        bool reconcilable = false) =>
        (entry.IsStreaming || reconcilable) && entry.Text.Length > 0 && text.Length > 0 &&
        entry.Presentation is { Phase: null, RunId: not null } previous &&
        incoming is { Phase: not null, RunId: not null } && previous.RunId == incoming.RunId &&
        SameAssistantSegment(previous, incoming, ignorePhase: true) &&
        (text.StartsWith(entry.Text, StringComparison.Ordinal) || entry.Text.StartsWith(text, StringComparison.Ordinal));

    private static string StripAssistantPrefix(
        System.Collections.Immutable.ImmutableList<ChatTimelineItem> entries,
        string text, int excludeIndex, OpenClaw.Shared.ChatMessagePresentation? presentation)
    {
        // Explicit segments carry their own text, not the legacy flattened turn.
        // Stripping another phase/run's prefix would silently remove authored text.
        if (presentation is { Phase: not null } or { BlockId: not null } or { StreamItemId: not null } or { MessageId: not null } ||
            presentation?.TurnBoundary == true || presentation?.IsIndependent == true)
            return text;
        // Only the current turn can be peeled. Earlier turns' runs must not disable
        // the duplicate-resend no-op for this turn's own saved reply.
        if (presentation?.RunId is not null &&
            entries.Skip(entries.FindLastIndex(IsUserTurnBoundary) + 1)
                .Any(entry => entry.Kind == ChatTimelineItemKind.Assistant &&
                    entry.Presentation?.RunId is { } run && run != presentation.RunId))
            return text;
        return StripCumulativeTurnPrefix(entries, text, excludeIndex);
    }

    /// <summary>
    /// Concatenates <paramref name="delta"/> onto <paramref name="existing"/>
    /// after stripping the largest leading portion of the delta that is
    /// already present as a suffix of the existing text. This collapses
    /// duplicate-tail emissions where the gateway sends an
    /// agent.message.delta carrying content the prior chat.message already
    /// committed — e.g. existing = "...mounted here.", delta =
    /// " D: is mounted here." — without the dedup the bubble would render
    /// "...mounted here. D: is mounted here.".
    ///
    /// A minimum overlap of <see cref="MinOverlapForDedup"/> characters is
    /// required, OR the entire delta must be present as a suffix. This
    /// avoids collapsing natural single-character boundaries between
    /// adjacent streaming tokens ("Hel" + "lo " must not become "Helo ").
    /// </summary>
    const int MinOverlapForDedup = 8;

    static string AppendWithOverlap(string existing, string delta)
    {
        if (string.IsNullOrEmpty(delta)) return existing;
        if (string.IsNullOrEmpty(existing)) return delta;
        var max = Math.Min(existing.Length, delta.Length);
        for (var k = max; k > 0; k--)
        {
            // Only consider overlaps that are either substantial (>= 8 chars)
            // or fully consume the delta (delta is entirely redundant).
            if (k < MinOverlapForDedup && k < delta.Length)
                break;
            var match = true;
            for (var i = 0; i < k; i++)
            {
                if (existing[existing.Length - k + i] != delta[i])
                {
                    match = false;
                    break;
                }
            }
            if (match)
                return existing + delta.Substring(k);
        }
        return existing + delta;
    }

    /// <summary>
    /// Walks the assistant entries in the current turn, oldest first, skipping
    /// <paramref name="excludeIndex"/> when it is non-negative. A user row or
    /// turn boundary stops the walk.
    /// If found, strips a repeated earlier bubble from
    /// <paramref name="cumulativeText"/>. A match has to cover at least 8
    /// characters and at least half of that bubble, and it has to be the
    /// whole bubble, the whole incoming frame, or a shared prefix that ends
    /// at a newline while the stored bubble's unmatched tail starts with
    /// whitespace. Otherwise a later reply that only shares an opening with an
    /// earlier bubble keeps that opening. Text alone cannot always tell a new
    /// reply from a repeated segment, so a reply that starts with the whole
    /// earlier bubble is still peeled. Returns the original text when
    /// no prior assistant is found in the turn or when the overlap is too
    /// small to be a repeated segment.
    ///
    /// Used by the fast-path replace, scan-back reconcile and new-bubble
    /// create paths so the same rule applies regardless of which branch
    /// UpsertAssistant takes. The newline case is a compatibility heuristic
    /// for a stored bubble that no longer matches the start of the frame,
    /// for example one that grew a tail from a ChatMessageDeltaEvent. Live
    /// assistant reply text currently arrives only as chat frames
    /// (ChatEventMapper ignores agent assistant streams); commentary rows
    /// from ChatPreambleEvent are separate assistant entries in the walk.
    ///
    /// CALLER CONTRACT — <paramref name="excludeIndex"/>: when this strip is
    /// applied to compute the merged text for an EXISTING assistant entry
    /// (the scan-back-reconcile merge target), the caller MUST pass that
    /// entry's index as excludeIndex. The candidate's stored text is the
    /// already-stripped tail of its own segment; including it in the peel
    /// walk would self-strip the candidate's content out of the cumulative
    /// and return an empty string for a genuine streaming continuation.
    /// Pass -1 for the new-bubble create path where no candidate yet exists.
    /// </summary>
    static string StripCumulativeTurnPrefix(System.Collections.Immutable.ImmutableList<ChatTimelineItem> entries, string cumulativeText, int excludeIndex)
    {
        // The gateway emits cumulative text spanning the ENTIRE current
        // turn — including ALL prior post-tool assistant segments:
        //   cumulative = A1.Text + sep + A2.Text + sep + ... + An.Text + sep + new
        // The original implementation only stripped against the
        // most-recent prior assistant, which left a 3+ segment turn
        // displaying duplicated content (bubble₃ would show
        // A1.Text + A2.Text + A3.Text instead of just A3.Text).
        //
        // Iterate prior assistants in chronological order (oldest-first)
        // within the current turn and peel each in sequence. A user row or
        // turn-starting system notice marks the start of the turn.
        //
        // DUPLICATE-RESEND DETECTION: when the gateway re-emits an
        // unchanged final chat.message after appending more tool calls,
        // the scan-back byte-equal merge is blocked by
        // !hasInterveningEntries, and the new-bubble path lands here
        // with cumulative equal to (A1.Text + sep + ... + An.Text)
        // exactly. The walk peels every prior, including the last one,
        // and returns the empty string. The caller treats a non-empty
        // input that strips to empty as "duplicate of a prior bubble"
        // and skips creating a new bubble.
        var turnStart = 0;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (IsUserTurnBoundary(entries[i]))
            {
                turnStart = i + 1;
                break;
            }
        }

        var remaining = cumulativeText;
        var anyStripped = false;
        for (var i = turnStart; i < entries.Count; i++)
        {
            if (i == excludeIndex) continue;
            var prior = entries[i];
            if (prior.Kind != ChatTimelineItemKind.Assistant || prior.IsBackgroundFinal) continue;
            if (string.IsNullOrEmpty(prior.Text)) continue;

            var lcp = 0;
            var max = Math.Min(remaining.Length, prior.Text.Length);
            while (lcp < max && remaining[lcp] == prior.Text[lcp]) lcp++;

            // Require the common prefix to cover at least half of the
            // prior bubble and be substantial in absolute terms. That bar
            // avoids false positives on short shared openings (e.g. "Let me ").
            // Peel only when this frame repeats the whole bubble, when this
            // frame is contained in that bubble (the duplicate resend above),
            // or when a cumulative segment follows the shared prefix and the
            // stored bubble's unmatched tail starts with whitespace (the
            // compatibility case described above). A shared opening that
            // stops on a punctuation mark, or that continues on the same
            // line, is treated as a new reply.
            var repeatsWholePrior = lcp == prior.Text.Length;
            var incomingIsInsidePrior = lcp == remaining.Length;
            var cumulativeSegmentFollows = lcp < remaining.Length &&
                lcp < prior.Text.Length &&
                char.IsWhiteSpace(prior.Text[lcp]) &&
                (remaining[lcp] == '\n' || remaining[lcp] == '\r');
            if (lcp >= 8 && lcp * 2 >= prior.Text.Length &&
                (repeatsWholePrior || incomingIsInsidePrior || cumulativeSegmentFollows))
            {
                // Strip the prior text and the boundary newline(s)
                // introduced by cumulative framing — but NOT
                // spaces/tabs, which may be legitimate indentation in
                // the post-tool segment (code blocks, nested lists,
                // ASCII art).
                remaining = remaining.Substring(lcp);
                var trimAt = 0;
                while (trimAt < remaining.Length &&
                       (remaining[trimAt] == '\r' || remaining[trimAt] == '\n'))
                {
                    trimAt++;
                }
                if (trimAt > 0) remaining = remaining.Substring(trimAt);
                anyStripped = true;
                continue;
            }

            // This prior didn't match at the front of remaining. If
            // we've already stripped at least one ancestor the cumulative
            // prefix is exhausted — stop. Otherwise this assistant may
            // simply not have been included in the cumulative (or was
            // mutated post-strip); skip and try the next chronological
            // assistant in the turn.
            if (anyStripped) break;
        }
        return remaining;
    }

    static ChatTimelineState UpsertReasoning(ChatTimelineState state, string text, bool replace,
        OpenClaw.Shared.ChatMessagePresentation? presentation = null, bool streaming = false, bool attachToAssistant = false)
    {
        if (state.ActiveReasoningId is { } rid)
        {
            var idx = state.Entries.FindIndex(e => e.Id == rid);
            if (idx >= 0 && idx == state.Entries.Count - 1 &&
                SameAssistantSegment(state.Entries[idx].Presentation, presentation))
            {
                var existing = state.Entries[idx];
                return state with
                {
                    Entries = state.Entries.SetItem(idx, existing with
                    {
                        Text = replace ? text : existing.Text + text,
                        Presentation = presentation ?? existing.Presentation,
                        IsStreaming = streaming,
                    })
                };
            }
        }

        var id = $"e{state.NextId}";
        var beforeAssistant = attachToAssistant && presentation?.RunId is not null
            ? state.Entries.FindIndex(entry => entry.Kind == ChatTimelineItemKind.Assistant &&
                entry.Presentation?.RunId == presentation.RunId &&
                (presentation.MessageId is not null
                    ? entry.Presentation.MessageId == presentation.MessageId
                    : entry.Id == state.ActiveAssistantId) &&
                SameAssistantSegment(entry.Presentation, presentation, ignorePhase: true, ignoreBlockId: true))
            : -1;
        return state with
        {
            Entries = state.Entries.Insert(beforeAssistant >= 0 ? beforeAssistant : state.Entries.Count,
                new(id, ChatTimelineItemKind.Reasoning, text,
                IsStreaming: streaming, Presentation: presentation)),
            NextId = state.NextId + 1,
            ActiveReasoningId = id
        };
    }

    static ChatTimelineState PushEntry(ChatTimelineState state, ChatTimelineItemKind kind, string text,
        ChatTone? tone = null, bool startsTurn = false)
    {
        var id = $"e{state.NextId}";
        return state with
        {
            Entries = state.Entries.Add(new(id, kind, text, Tone: tone, StartsTurn: startsTurn)),
            NextId = state.NextId + 1
        };
    }

    static ChatTimelineState ApplyTurnEnd(
        ChatTimelineState state,
        bool retainToolCorrelations = true)
    {
        var entries = state.Entries;

        // Collect all entry IDs that are still tracked as active.
        var activeEntryIds = new System.Collections.Generic.HashSet<string>();
        if (state.ActiveToolCallId is { } fallbackId)
            activeEntryIds.Add(fallbackId);
        foreach (var kvp in state.ActiveToolCalls)
            activeEntryIds.Add(kvp.Value);

        // Mark all remaining in-progress tools as Interrupted (reality: they never completed).
        foreach (var entryId in activeEntryIds)
        {
            var idx = entries.FindIndex(en => en.Id == entryId);
            if (idx >= 0 && entries[idx].ToolResult == ChatToolCallStatus.InProgress)
            {
                entries = entries.SetItem(idx, entries[idx] with
                {
                    ToolResult = ChatToolCallStatus.Interrupted
                });
            }
        }
        // Correlation maps are deliberately capped. Any in-progress row evicted
        // from those maps still belongs to an unfinished turn and must not remain
        // visually stuck in Running after the boundary.
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Kind == ChatTimelineItemKind.ToolCall
                && entries[i].ToolResult == ChatToolCallStatus.InProgress)
            {
                entries = entries.SetItem(
                    i,
                    entries[i] with { ToolResult = ChatToolCallStatus.Interrupted });
            }
        }

        // A late final can repair the frontier without keeping it visibly streaming.
        var lastAssistantIdx = -1;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (entries[i].Kind == ChatTimelineItemKind.Assistant)
            {
                lastAssistantIdx = i;
                break;
            }
        }
        var frontier = lastAssistantIdx >= 0 && lastAssistantIdx == entries.Count - 1
            ? entries[lastAssistantIdx] : null;
        var reconcilableId = frontier is not null &&
            (frontier.IsStreaming || frontier.Id == state.ReconcilableAssistantId) ? frontier.Id : null;
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Kind is ChatTimelineItemKind.Assistant or ChatTimelineItemKind.Reasoning && entries[i].IsStreaming)
            {
                entries = entries.SetItem(i, entries[i] with { IsStreaming = false });
            }
        }

        var terminalCorrelations = state.TerminalToolCorrelations
            ?? System.Collections.Immutable.ImmutableDictionary<ChatToolCorrelationKey, long>.Empty;

        var pendingPresentations = state.PendingToolPresentations
            ?? System.Collections.Immutable.ImmutableDictionary<ChatToolCorrelationKey, ChatPendingToolPresentation>.Empty;
        var pendingOutcomes = state.PendingToolOutcomes
            ?? System.Collections.Immutable.ImmutableDictionary<ChatToolCorrelationKey, ChatPendingToolOutcome>.Empty;
        if (retainToolCorrelations)
        {
            foreach (var key in state.ActiveToolCalls.Keys)
                terminalCorrelations = terminalCorrelations.SetItem(key, state.ToolLegacyTurn);
            foreach (var pair in pendingPresentations)
            {
                if (!terminalCorrelations.ContainsKey(pair.Key))
                    terminalCorrelations = terminalCorrelations.Add(pair.Key, state.ToolLegacyTurn);
            }
            foreach (var key in pendingOutcomes.Keys)
            {
                if (!terminalCorrelations.ContainsKey(key))
                    terminalCorrelations = terminalCorrelations.Add(key, state.ToolLegacyTurn);
            }
        }
        else
        {
            foreach (var key in state.ActiveToolCalls.Keys)
                terminalCorrelations = terminalCorrelations.Remove(key);
        }

        var oldestRetainedTurn = Math.Max(0, state.ToolLegacyTurn - MaxRetainedToolTurns + 1);
        terminalCorrelations = terminalCorrelations
            .Where(pair => pair.Value >= oldestRetainedTurn)
            .OrderByDescending(pair => pair.Value)
            .Take(MaxTerminalToolCorrelations)
            .ToImmutableDictionary();
        pendingPresentations = pendingPresentations
            .Where(pair => terminalCorrelations.ContainsKey(pair.Key))
            .Take(MaxPendingToolRecords)
            .ToImmutableDictionary();
        pendingOutcomes = pendingOutcomes
            .Where(pair => terminalCorrelations.ContainsKey(pair.Key))
            .Take(MaxPendingToolRecords)
            .ToImmutableDictionary();

        return state with
        {
            Entries = entries,
            TurnActive = false,
            ReasoningStream = null,
            PreambleSequences = null,
            ActiveAssistantId = null,
            ReconcilableAssistantId = reconcilableId,
            ActiveReasoningId = null,
            ActiveToolCallId = null,
            ActiveToolCalls = System.Collections.Immutable.ImmutableDictionary<ChatToolCorrelationKey, string>.Empty,
            PendingToolPresentations = pendingPresentations,
            PendingToolOutcomes = pendingOutcomes,
            TerminalToolCorrelations = terminalCorrelations,
            ToolLegacyTurn = state.ToolLegacyTurn + 1,
            // PendingPermission preserved — exec approvals may outlive their
            // originating turn (gateway emits phase=resolved to clear).
        };
    }

    static ChatTimelineState ClearToolReplayState(ChatTimelineState state) =>
        state with
        {
            ActiveToolCallId = null,
            ActiveToolCalls = System.Collections.Immutable.ImmutableDictionary<ChatToolCorrelationKey, string>.Empty,
            PendingToolPresentations = System.Collections.Immutable.ImmutableDictionary<ChatToolCorrelationKey, ChatPendingToolPresentation>.Empty,
            PendingToolOutcomes = System.Collections.Immutable.ImmutableDictionary<ChatToolCorrelationKey, ChatPendingToolOutcome>.Empty,
            TerminalToolCorrelations = System.Collections.Immutable.ImmutableDictionary<ChatToolCorrelationKey, long>.Empty,
            ToolLegacyTurn = state.ToolLegacyTurn + 1
        };


    static ChatTimelineState BeginTurn(ChatTimelineState state) =>
        state.TurnActive ? state : state with { TurnActive = true };
}
