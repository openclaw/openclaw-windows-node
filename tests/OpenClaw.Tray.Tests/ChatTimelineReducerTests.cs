using System.Linq;
using OpenClaw.Chat;

namespace OpenClaw.Tray.Tests;

public class ChatTimelineReducerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HandoffReceipt_RequiresActualCallInputAndExactRunAndSuccessfulOutcome(bool outcomeFirst)
    {
        var start = new ChatToolStartEvent("sessions_yield", "sessions_yield", ToolCallId: "t", RunId: "r",
            HandoffInput: new("sessions_yield", false));
        var output = new ChatToolOutputEvent("receipt", "t", "r", new("sessions_yield", "Waiting"));
        var state = ChatTimelineState.Initial();
        state = ChatTimelineReducer.Apply(state, outcomeFirst ? output : start);
        state = ChatTimelineReducer.Apply(state, outcomeFirst ? start : output);
        Assert.Equal("Waiting", Assert.Single(state.Entries).ConfirmedHandoff!.Acknowledgment);

        var wrongRun = ChatTimelineReducer.Apply(ChatTimelineReducer.Apply(ChatTimelineState.Initial(), start),
            output with { RunId = "other" });
        Assert.Null(Assert.Single(wrongRun.Entries).ConfirmedHandoff);
        var missingInput = ChatTimelineReducer.Apply(ChatTimelineReducer.Apply(ChatTimelineState.Initial(),
            start with { HandoffInput = null }), output);
        Assert.Null(Assert.Single(missingInput.Entries).ConfirmedHandoff);
        var lookalike = ChatTimelineReducer.Apply(ChatTimelineReducer.Apply(ChatTimelineState.Initial(),
            start with { ToolName = "custom.sessions_yield" }), output);
        Assert.Null(Assert.Single(lookalike.Entries).ConfirmedHandoff);
        var unkeyed = ChatTimelineReducer.Apply(ChatTimelineReducer.Apply(ChatTimelineState.Initial(),
            start with { ToolCallId = null }), output with { ToolCallId = null });
        Assert.Null(Assert.Single(unkeyed.Entries).ConfirmedHandoff);
        var failed = ChatTimelineReducer.Apply(state, new ChatToolErrorEvent("failed", "t", "r"));
        Assert.Null(Assert.Single(failed.Entries).ConfirmedHandoff);
    }

    [Fact]
    public void UnidentifiedMixedPhasePrefixGrowthUpdatesExistingStreamWithoutInventingIdentity()
    {
        var state = ChatTimelineState.Initial();
        foreach (var commentary in new[] { "Checking", "Checking files" })
        {
            state = ChatTimelineReducer.Apply(state, new ChatMessageEvent(commentary,
                IsStreaming: true, Presentation: new(Phase: "commentary", RunId: "r"), IsContentPart: true));
            state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Answer",
                IsStreaming: true, Presentation: new(Phase: "final_answer", RunId: "r"), IsContentPart: true));
        }
        Assert.Equal(["Checking files", "Answer"], state.Entries.Select(entry => entry.Text));
        Assert.All(state.Entries, entry => Assert.Null(entry.Presentation!.BlockId));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Replacement",
            IsStreaming: true, Presentation: new(RunId: "r"), ReplacesStreamText: true));
        var replacement = Assert.Single(state.Entries);
        Assert.Equal("Replacement", replacement.Text);
        Assert.Null(replacement.Presentation!.Phase);
    }

    [Fact]
    public void UnsignedReplacementCannotEraseOtherRunsOrCrossUserBoundary()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(),
            new ChatMessageEvent("Other run", IsStreaming: true, Presentation: new(RunId: "other")));
        state = ChatTimelineReducer.Apply(state, new ChatUserMessageEvent("next"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Current", IsStreaming: true,
            Presentation: new(RunId: "r")));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("New", IsStreaming: true,
            Presentation: new(RunId: "r"), ReplacesStreamText: true));
        Assert.Equal(["Other run", "next", "New"], state.Entries.Select(entry => entry.Text));
    }

    [Fact]
    public void CumulativeStrip_KeepsReplyThatRepeatsAnotherRunInCurrentTurn()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatUserMessageEvent("status?"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("All services are healthy.", Presentation: new(RunId: "queued")));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("All services are healthy. Backups finished.", Presentation: new(RunId: "r")));
        Assert.Equal(["status?", "All services are healthy.", "All services are healthy. Backups finished."],
            state.Entries.Select(entry => entry.Text));
    }

    [Fact]
    public void CumulativeStrip_LaterTurnAfterToolDoesNotRepeatPreamble()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatUserMessageEvent("first"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("Earlier reply.", Presentation: new(RunId: "previous")));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
        state = ChatTimelineReducer.Apply(state, new ChatUserMessageEvent("second"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("Let me check.", ReconcilePrevious: true, Presentation: new(RunId: "current")));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("read", "read", ToolCallId: "current-tool", RunId: "current"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("fixture-only", ToolCallId: "current-tool", RunId: "current"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("Let me check.\n\nThe result is ready.", ReconcilePrevious: true,
                Presentation: new(RunId: "current")));

        Assert.Equal(["Earlier reply.", "Let me check.", "The result is ready."],
            state.Entries.Where(entry => entry.Kind == ChatTimelineItemKind.Assistant).Select(entry => entry.Text));
    }

    [Theory]
    [InlineData("Checking configuration.\n\nDone", true, "Done")]
    [InlineData("Checking configuration.\n\nDone", false, "Done")]
    [InlineData("Done.", false, "Done.")]
    public void WholeRunText_UpdatesShortSavedReplyInsteadOfRepeatingIt(string text, bool streaming, string expected)
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatUserMessageEvent("check"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Checking configuration.",
            Presentation: new(RunId: "r", MessageId: "saved-progress")));
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("read", "read", ToolCallId: "t", RunId: "r"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Done",
            Presentation: new(RunId: "r", MessageId: "saved-final")));

        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent(text, ReconcilePrevious: true,
            IsStreaming: streaming, Presentation: new(RunId: "r")));

        Assert.Equal(["Checking configuration.", expected],
            state.Entries.Where(entry => entry.Kind == ChatTimelineItemKind.Assistant).Select(entry => entry.Text));
    }

    [Fact]
    public void SavedFinalAnswer_DoesNotTakeOverCommentaryWithTheSameText()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatMessageEvent("All good now.",
            IsStreaming: true, Presentation: new(Phase: "commentary", RunId: "r")));
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("read", "read", ToolCallId: "t", RunId: "r"));

        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("All good now.",
            Presentation: new(Phase: "final_answer", RunId: "r", MessageId: "saved-final")));

        Assert.Equal(["commentary", null, "final_answer"], state.Entries.Select(entry => entry.Presentation?.Phase));
    }

    [Fact]
    public void StreamRetirement_RemovesUnpersistedPreviewAcrossToolButKeepsSavedRow()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(),
            new ChatMessageEvent("Three dem", IsStreaming: true, Presentation: new(RunId: "r")));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("yield", "sessions_yield", ToolCallId: "t", RunId: "r"));
        // Saved rows carry the agent run id, which differs from the chat run for queued and announce runs.
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("Three demos are complete.", IsStreaming: true,
                Presentation: new(Phase: "final_answer", RunId: "agent-r", MessageId: "m")));
        var savedId = state.ActiveAssistantId;

        var retired = ChatTimelineReducer.Apply(state, new ChatAssistantStreamRetireEvent("r"));

        Assert.DoesNotContain(retired.Entries, entry => entry.Text == "Three dem");
        Assert.Contains(retired.Entries, entry => entry.Text == "Three demos are complete." &&
            entry.Presentation?.MessageId == "m");
        Assert.Contains(retired.Entries, entry => entry.Kind == ChatTimelineItemKind.ToolCall);
        Assert.Equal(savedId, retired.ActiveAssistantId);
        Assert.True(retired.TurnActive);
    }

    [Fact]
    public void StreamRetirement_StaysInCurrentTurnAndClearsRetiredActiveId()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(),
            new ChatMessageEvent("old reply", IsStreaming: false, Presentation: new(RunId: "old")));
        state = ChatTimelineReducer.Apply(state, new ChatUserMessageEvent("next turn"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("current", IsStreaming: true, Presentation: new(RunId: "current")));

        Assert.Same(state, ChatTimelineReducer.Apply(state, new ChatAssistantStreamRetireEvent("old")));

        var retired = ChatTimelineReducer.Apply(state, new ChatAssistantStreamRetireEvent("current"));

        Assert.Equal(["old reply", "next turn"], retired.Entries.Select(entry => entry.Text));
        Assert.Null(retired.ActiveAssistantId);
        Assert.True(retired.TurnActive);
    }

    [Fact]
    public void StreamRetirement_CrossesHeartbeatRunsOwnTurnBoundaryRow()
    {
        // The first visible row after a hidden heartbeat prompt opens the turn, even for the streaming run.
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(),
            new ChatMessageEvent("All systems", IsStreaming: true, Presentation: new(RunId: "r")));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("All systems normal.", IsStreaming: true,
            Presentation: new(Phase: "final_answer", RunId: "r", MessageId: "m", TurnBoundary: true)));
        Assert.Equal(2, state.Entries.Count);

        var retired = ChatTimelineReducer.Apply(state, new ChatAssistantStreamRetireEvent("r"));

        Assert.Equal("m", Assert.Single(retired.Entries).Presentation?.MessageId);
    }

    [Fact]
    public void StreamRetirement_CrossesCronCompletionDeliveredMidRun()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(),
            new ChatMessageEvent("All systems", IsStreaming: true, Presentation: new(RunId: "r")));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Backup finished.",
            Presentation: new(RunId: "cron-run", MessageId: "c", AutomationKind: "cron",
                AutomationJobId: "backup", AutomationRunId: "cron-run")));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("All systems normal.", IsStreaming: true,
            Presentation: new(Phase: "final_answer", RunId: "r", MessageId: "m")));

        var retired = ChatTimelineReducer.Apply(state, new ChatAssistantStreamRetireEvent("r"));

        Assert.Equal(["c", "m"], retired.Entries.Select(entry => entry.Presentation?.MessageId));
    }

    [Fact]
    public void UnidentifiedCumulativePartConsumesOrderedPrefixesWithoutDuplicatingEarlierSegments()
    {
        var commentary = new OpenClaw.Shared.ChatMessagePresentation(Phase: "commentary", RunId: "r");
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(),
            new ChatMessageEvent("Checking", IsStreaming: true, Presentation: commentary, IsContentPart: true));
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("read", "read", ToolCallId: "t", RunId: "r"));
        state = ChatTimelineReducer.Apply(state, new ChatToolOutputEvent("ok", "t", "r"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("files", IsStreaming: true, Presentation: commentary, IsContentPart: true));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("Answer", IsStreaming: true,
                Presentation: new(Phase: "final_answer", RunId: "r"), IsContentPart: true));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("Checking files now", IsStreaming: true, Presentation: commentary, IsContentPart: true));
        Assert.Equal(["Checking", "read", "files now", "Answer"], state.Entries.Select(entry => entry.Text));
    }

    [Fact]
    public void PhasedSnapshots_DoNotStripAnotherPhaseOrMergeDifferentRunReplies()
    {
        var state = ChatTimelineState.Initial();
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Shared prefix",
            Presentation: new(Phase: "commentary", RunId: "r")));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Shared prefix answer",
            Presentation: new(Phase: "final_answer", RunId: "r")));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Shared prefix answer",
            Presentation: new(Phase: "final_answer", RunId: "other")));
        Assert.Equal(["Shared prefix", "Shared prefix answer", "Shared prefix answer"],
            state.Entries.Select(entry => entry.Text));
    }

    [Fact]
    public void PhasedSnapshots_RepeatEarlierUnidentifiedPhaseWithoutDuplicatingOrInventingMetadata()
    {
        var state = ChatTimelineState.Initial();
        foreach (var answer in new[] { "Ans", "Answer" })
        {
            state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Checking",
                IsStreaming: true, Presentation: new(Phase: "commentary", RunId: "r"), IsContentPart: true));
            state = ChatTimelineReducer.Apply(state, new ChatMessageEvent(answer,
                IsStreaming: true, Presentation: new(Phase: "final_answer", RunId: "r"), IsContentPart: true));
        }
        Assert.Equal(["Checking", "Answer"], state.Entries.Select(entry => entry.Text));
        Assert.All(state.Entries, entry => Assert.Null(entry.Presentation!.BlockId));
    }

    [Fact]
    public void PhasedSnapshots_AgentPreviewAdoptsSuppliedBlockIdentityAndLaterPhaseCorrection()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(),
            new ChatMessageDeltaEvent("Checking", new(Phase: "commentary", RunId: "r")));
        var id = state.Entries[0].Id;
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Checking complete",
            Presentation: new(Phase: "commentary", RunId: "r", MessageId: "m", BlockId: "b")));
        Assert.Equal(id, Assert.Single(state.Entries).Id);
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Answer",
            Presentation: new(Phase: "final_answer", RunId: "r", MessageId: "m", BlockId: "b")));
        Assert.Equal("final_answer", Assert.Single(state.Entries).Presentation!.Phase);
        Assert.Equal(id, state.Entries[0].Id);
        state = ChatTimelineReducer.Apply(state, new ChatUserMessageEvent("next"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("New answer",
            Presentation: new(Phase: "final_answer", RunId: "r", MessageId: "m", BlockId: "b")));
        Assert.Equal(3, state.Entries.Count);
        Assert.Equal("Answer", state.Entries[0].Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BackgroundFinal_PreservesActiveTurnAndCannotReconcileIntoItsAnswer(bool hasStream)
    {
        var state = ChatTimelineReducer.AddLocalUser(ChatTimelineState.Initial(), "New question", "nonce");
        if (hasStream)
            state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("Shared opening"));
        var updated = ChatTimelineReducer.Apply(state, new ChatBackgroundFinalEvent("Shared opening"));
        Assert.Equal(state with { Entries = updated.Entries, NextId = updated.NextId }, updated);
        var background = Assert.Single(updated.Entries, entry => entry.IsBackgroundFinal);
        Assert.False(background.IsStreaming);
        Assert.Equal("Shared opening", background.Text);
        if (hasStream)
        {
            updated = ChatTimelineReducer.Apply(updated, new ChatMessageDeltaEvent(" continues"));
            Assert.Contains(updated.Entries, entry => entry.Id == state.ActiveAssistantId &&
                entry.Text == "Shared opening continues" && entry.IsStreaming);
        }
        updated = ChatTimelineReducer.Apply(updated,
            new ChatMessageEvent("Shared opening finished", ReconcilePrevious: true));
        Assert.Contains(updated.Entries, entry => !entry.IsBackgroundFinal && entry.Text == "Shared opening finished");
        Assert.Contains(background, updated.Entries);
        Assert.True(updated.TurnActive);
    }

    [Fact]
    public void ChatPermissionDecision_ExistingNumericValuesRemainStable()
    {
        Assert.Equal(0, (int)ChatPermissionDecision.Pending);
        Assert.Equal(1, (int)ChatPermissionDecision.Allowed);
        Assert.Equal(2, (int)ChatPermissionDecision.Denied);
        Assert.Equal(3, (int)ChatPermissionDecision.Expired);
        Assert.Equal(4, (int)ChatPermissionDecision.AllowedAlways);
    }

    [Fact]
    public void NormalizeActions_FallsBackToDefaults_WhenProvidedActionsAreBlank()
    {
        var actions = ChatPermissionActionKeys.NormalizeActions(["", "   "]);

        Assert.Equal(ChatPermissionActionKeys.ExecApprovalDefaults, actions);
    }

    [Fact]
    public void ToolStart_BeginsTurnWhenLifecycleStartWasMissed()
    {
        var state = ChatTimelineState.Initial();

        var updated = ChatTimelineReducer.Apply(
            state,
            new ChatToolStartEvent("powershell", "powershell"));

        Assert.True(updated.TurnActive);
        Assert.Single(updated.Entries);
        Assert.Equal(ChatTimelineItemKind.ToolCall, updated.Entries[0].Kind);
    }

    [Fact]
    public void Error_EndsActiveTurn()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatThinkingEvent(string.Empty));

        var updated = ChatTimelineReducer.Apply(
            state,
            new ChatErrorEvent("Agent error"));

        Assert.False(updated.TurnActive);
        Assert.Null(updated.ActiveAssistantId);
        Assert.Null(updated.ActiveReasoningId);
        Assert.Null(updated.ActiveToolCallId);
        Assert.Null(updated.PendingPermission);
        Assert.Single(updated.Entries);
        Assert.Equal(ChatTimelineItemKind.Status, updated.Entries[0].Kind);
        Assert.Equal(ChatTone.Error, updated.Entries[0].Tone);
    }

    [Fact]
    public void NewTurnFinalAssistant_DoesNotOverwriteFinalizedPreviousAssistant()
    {
        // Regression: a system.run approval-denied scenario produces a turn
        // shape like:
        //   1. user prompt
        //   2. assistant finalised reply ("I'll check by running ...")
        //   3. tool call + tool output
        //   4. status entries (approval submitted, denied, etc.)
        //   5. NEW turn: final assistant reply ("I can't run that.")
        //
        // OpenClawChatDataProvider always tags chat.message events with
        // ReconcilePrevious=true. Before the fix the reducer scanned
        // backwards past the tool / status entries, found the previous
        // turn's finalised assistant entry, and silently OVERWROTE its text
        // in place — making the new reply invisible and corrupting the
        // earlier bubble. After the fix, reconcile only collapses into a
        // still-streaming assistant entry, so a finalised assistant from a
        // completed turn is left alone and the new reply appears as its
        // own bubble.
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("Identify which version of Node, Python, and git are installed."));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("I'll check by running a small command.", ReconcilePrevious: true));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("system.run", "system.run"));
        state = ChatTimelineReducer.Apply(state, new ChatToolOutputEvent("denied: no matching rule"));

        var updated = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("I can't run that command — it was denied.", ReconcilePrevious: true));

        var assistantEntries = updated.Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToList();
        Assert.Equal(2, assistantEntries.Count);
        Assert.Equal("I'll check by running a small command.", assistantEntries[0].Text);
        Assert.Equal("I can't run that command — it was denied.", assistantEntries[1].Text);
        Assert.False(assistantEntries[1].IsStreaming);
    }

    [Fact]
    public void FinalAssistant_UpdatesStreamingAssistantAfterTurnEnd()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatMessageDeltaEvent("partial"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        var updated = ChatTimelineReducer.Apply(state, new ChatMessageEvent("final", ReconcilePrevious: true));

        Assert.Single(updated.Entries);
        Assert.Equal("final", updated.Entries[0].Text);
        Assert.False(updated.Entries[0].IsStreaming);
    }

    [Fact]
    public void CompletedAssistant_ReconciliationPreservesInactiveTurnAndTiming()
    {
        var started = DateTimeOffset.UtcNow;
        var ended = started.AddSeconds(1);
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(),
            new ChatMessageDeltaEvent("partial"), started);
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent(), ended);

        var updated = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("complete", ReconcilePrevious: true, ActivatesTurn: false),
            ended.AddSeconds(1));

        Assert.False(updated.TurnActive);
        Assert.Equal(started, updated.TurnStartedAt);
        Assert.Equal(ended, updated.TurnEndedAt);
        Assert.Equal("complete", Assert.Single(updated.Entries).Text);
        Assert.False(updated.Entries[0].IsStreaming);
    }

    [Fact]
    public void InterruptedLiveLegacyToolCannotRecoverWithoutRunIdentity()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(),
            new ChatToolStartEvent("read", "read", ToolCallId: "read-1"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
        var updated = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("late output", ToolCallId: "read-1"));

        Assert.False(updated.TurnActive);
        Assert.Equal(ChatToolCallStatus.Interrupted, Assert.Single(updated.Entries).ToolResult);
        Assert.Equal("late output", updated.Entries[0].ToolOutput);
    }

    [Fact]
    public void StaleStreamingPreview_DoesNotMergeAcrossUserBoundary()
    {
        // Regression for the cross-turn stale-preview class identified by
        // both reviewers: a streaming preview that never received its terminal
        // frame (network drop / aborted turn) must not be silently overwritten
        // by a NEXT turn's reconcile-flagged final once the user sends a new
        // prompt. The user message acts as a hard turn boundary that clears
        // both ActiveAssistantId and stale IsStreaming on prior entries.
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("first prompt"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("partial preview"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        // No final ever arrived for turn 1 — preview is orphaned.
        // Now turn 2 begins with a fresh user message and final reply.
        state = ChatTimelineReducer.Apply(state, new ChatUserMessageEvent("second prompt"));
        var updated = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("turn 2 final", ReconcilePrevious: true));

        var assistantEntries = updated.Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToList();
        Assert.Equal(2, assistantEntries.Count);
        Assert.Equal("partial preview", assistantEntries[0].Text);
        Assert.False(assistantEntries[0].IsStreaming);
        Assert.Equal("turn 2 final", assistantEntries[1].Text);
    }

    [Fact]
    public void UserMessage_AsTurnBoundary_PreventsCrossTurnOverwrite()
    {
        // Regression for the dropped-ChatTurnEndEvent edge case: if the
        // gateway omits chat.turn.end before the next user prompt, the
        // reducer must still treat ChatUserMessageEvent as a hard turn
        // boundary by clearing ActiveAssistantId. Otherwise the fast-path
        // overwrite branch in UpsertAssistant would silently replace the
        // previous turn's assistant reply in place.
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("first"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("first reply"));
        // Note: NO ChatTurnEndEvent before the next user message.
        Assert.NotNull(state.ActiveAssistantId);

        state = ChatTimelineReducer.Apply(state, new ChatUserMessageEvent("second"));
        Assert.Null(state.ActiveAssistantId);

        var updated = ChatTimelineReducer.Apply(state, new ChatMessageEvent("second reply"));

        var assistantEntries = updated.Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToList();
        Assert.Equal(2, assistantEntries.Count);
        Assert.Equal("first reply", assistantEntries[0].Text);
        Assert.Equal("second reply", assistantEntries[1].Text);
    }

    [Fact]
    public void TurnStartingStatus_RetiresPreviousStreamingAndToolStateWithoutAdmittingRun()
    {
        var notice = new ChatStatusEvent("Run routine again", ChatTone.Dim, StartsTurn: true);
        Assert.False(ChatTimelineReducer.Apply(ChatTimelineState.Initial(), notice).TurnActive);

        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatMessageDeltaEvent("Previous reply"));
        state = ChatTimelineReducer.Apply(state, new ChatReasoningDeltaEvent("Previous reasoning"));
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("read", "read", ToolCallId: "old-call"));
        state = ChatTimelineReducer.Apply(state, notice);

        Assert.DoesNotContain(state.Entries, entry => entry.IsStreaming);
        Assert.Equal(ChatToolCallStatus.Interrupted,
            Assert.Single(state.Entries, entry => entry.Kind == ChatTimelineItemKind.ToolCall).ToolResult);
        Assert.Empty(state.ActiveToolCalls);
        Assert.Null(state.ActiveAssistantId);
        Assert.Null(state.ReconcilableAssistantId);
        Assert.Null(state.ActiveReasoningId);

        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Next reply", ReconcilePrevious: true));
        Assert.Equal(["Previous reply", "Next reply"],
            state.Entries.Where(entry => entry.Kind == ChatTimelineItemKind.Assistant).Select(entry => entry.Text));
    }

    [Fact]
    public void AddLocalUser_AsTurnBoundary_PreventsCrossTurnOverwrite()
    {
        // Same regression as above but exercises the PRODUCTION typed-message
        // path (AddLocalUser) rather than gateway-injected ChatUserMessageEvent.
        // The tray's text-input box calls AddLocalUser; SSE echoes are usually
        // suppressed before they reach ApplyUserMessage. So the cross-turn
        // boundary cleanup MUST also live in AddLocalUser.
        var state = ChatTimelineReducer.AddLocalUser(
            ChatTimelineState.Initial(),
            "first",
            "nonce-1");
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("first reply"));
        // Note: NO ChatTurnEndEvent before the next typed message.
        Assert.NotNull(state.ActiveAssistantId);

        state = ChatTimelineReducer.AddLocalUser(state, "second", "nonce-2");
        Assert.Null(state.ActiveAssistantId);

        var updated = ChatTimelineReducer.Apply(state, new ChatMessageEvent("second reply"));

        var assistantEntries = updated.Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToList();
        Assert.Equal(2, assistantEntries.Count);
        Assert.Equal("first reply", assistantEntries[0].Text);
        Assert.Equal("second reply", assistantEntries[1].Text);
    }

    [Fact]
    public void AddLocalUser_ClearsStaleStreamingPreviewAcrossTurns()
    {
        // Stale-streaming regression via the production typed-message path.
        // A streaming preview that never received its terminal frame must not
        // be silently overwritten when the user types their next prompt.
        var state = ChatTimelineReducer.AddLocalUser(
            ChatTimelineState.Initial(),
            "first prompt",
            "nonce-1");
        state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("partial preview"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        // No final ever arrived for turn 1 — preview is orphaned but still IsStreaming=true.
        state = ChatTimelineReducer.AddLocalUser(state, "second prompt", "nonce-2");
        var updated = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("turn 2 final", ReconcilePrevious: true));

        var assistantEntries = updated.Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToList();
        Assert.Equal(2, assistantEntries.Count);
        Assert.Equal("partial preview", assistantEntries[0].Text);
        Assert.False(assistantEntries[0].IsStreaming);
        Assert.Equal("turn 2 final", assistantEntries[1].Text);
    }

    [Fact]
    public void DuplicateFinalAssistant_DoesNotCreateSecondEntry()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatMessageEvent("final"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        var updated = ChatTimelineReducer.Apply(state, new ChatMessageEvent("final", ReconcilePrevious: true));

        Assert.Single(updated.Entries);
        Assert.Equal("final", updated.Entries[0].Text);
    }

    [Fact]
    public void DuplicateFinalAssistant_IdenticalText_DedupesWithoutReconcileFlag()
    {
        // Reproduces the duplicate-bubble screenshot bug: gateway re-emits
        // the exact same final message after a turn end without setting the
        // ReconcilePrevious flag. The reducer must collapse identical-text
        // duplicates as a safety net so the UI doesn't render the same
        // assistant text twice in a row.
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatMessageEvent("I don't see a pending approval."));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
        Assert.False(state.TurnActive);

        var updated = ChatTimelineReducer.Apply(
            state,
            new ChatMessageEvent("I don't see a pending approval."));

        Assert.Single(updated.Entries);
        Assert.Equal("I don't see a pending approval.", updated.Entries[0].Text);
    }

    [Fact]
    public void DuplicateFinalAssistant_DoesNotReactivatePreviousAssistant()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatMessageEvent("previous"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("previous"));
        state = ChatTimelineReducer.Apply(state, new ChatUserMessageEvent("next request"));

        var updated = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("next response"));

        Assert.Equal(3, updated.Entries.Count);
        Assert.Equal("previous", updated.Entries[0].Text);
        Assert.Equal(ChatTimelineItemKind.User, updated.Entries[1].Kind);
        Assert.Equal("next response", updated.Entries[2].Text);
    }

    [Fact]
    public void SubsequentAssistant_DifferentText_AfterTurnEnd_CreatesNewEntry()
    {
        // Guard against over-aggressive dedupe: a genuinely new assistant
        // message in a later turn (different text, no reconcile flag, turn
        // already ended) must NOT be merged into the previous entry.
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatMessageEvent("first"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        var updated = ChatTimelineReducer.Apply(state, new ChatMessageEvent("second"));

        Assert.Equal(2, updated.Entries.Count);
        Assert.Equal("first", updated.Entries[0].Text);
        Assert.Equal("second", updated.Entries[1].Text);
    }

    [Fact]
    public void AddLocalUser_CapsTrackedNonces()
    {
        var state = ChatTimelineState.Initial();
        for (var i = 0; i < 300; i++)
        {
            state = ChatTimelineReducer.AddLocalUser(state, $"message {i}", $"nonce-{i}");
        }

        Assert.Equal(256, state.LocalNonces.Count);
        Assert.Contains("nonce-299", state.LocalNonces);
    }

    // ── ToolCallId matching ──

    [Fact]
    public void ToolOutput_WithToolCallId_MatchesCorrectToolEntry()
    {
        var state = ChatTimelineState.Initial();

        // Start two tools with different ToolCallIds
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("grep foo", "grep", ToolCallId: "call-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("ls dir", "ls", ToolCallId: "call-2"));

        Assert.Equal(2, state.Entries.Count);
        Assert.Equal(ChatToolCallStatus.InProgress, state.Entries[0].ToolResult);
        Assert.Equal(ChatToolCallStatus.InProgress, state.Entries[1].ToolResult);

        // Complete the first tool by ToolCallId (out of order)
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("found 3 matches", ToolCallId: "call-1"));

        Assert.Equal(ChatToolCallStatus.Success, state.Entries[0].ToolResult);
        Assert.Equal("found 3 matches", state.Entries[0].ToolOutput);
        // Second tool still in progress
        Assert.Equal(ChatToolCallStatus.InProgress, state.Entries[1].ToolResult);
    }

    [Fact]
    public void ToolError_WithToolCallId_MatchesCorrectToolEntry()
    {
        var state = ChatTimelineState.Initial();

        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("run script", "bash", ToolCallId: "call-A"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("read file", "cat", ToolCallId: "call-B"));

        // Error the second tool
        state = ChatTimelineReducer.Apply(state,
            new ChatToolErrorEvent("file not found", ToolCallId: "call-B"));

        // First tool still in progress
        Assert.Equal(ChatToolCallStatus.InProgress, state.Entries[0].ToolResult);
        // Second tool errored
        Assert.Equal(ChatToolCallStatus.Error, state.Entries[1].ToolResult);
        Assert.Equal("file not found", state.Entries[1].ToolOutput);
    }

    [Fact]
    public void ToolOutput_WithoutToolCallId_FallsBackToActiveToolCallId()
    {
        var state = ChatTimelineState.Initial();

        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("powershell", "powershell"));

        // Output without ToolCallId should use ActiveToolCallId fallback
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("output text"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.Single(state.Entries);
        Assert.Equal(ChatToolCallStatus.Success, state.Entries[0].ToolResult);
        Assert.Equal("output text", state.Entries[0].ToolOutput);
        Assert.False(state.TurnActive);
    }

    [Fact]
    public void ToolStart_StoresToolCallIdOnEntry()
    {
        var state = ChatTimelineState.Initial();

        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("grep foo", "grep", ToolCallId: "tc-42"));

        Assert.Single(state.Entries);
        Assert.Equal("tc-42", state.Entries[0].ToolCallId);
    }

    [Fact]
    public void ToolPresentation_ChildBeforeParent_UpgradesIdentityAndCorrelatesOutput()
    {
        var args = new System.Text.Json.Nodes.JsonObject { ["command"] = "Get-ChildItem" };
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolPresentationEvent(
                "parent-1",
                "Bash",
                ChatToolIdentityStrength.Specific,
                args,
                "child-1"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolOutputEvent("ready", ToolCallId: "child-1"));

        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolStartEvent(
                "Tool",
                "Tool",
                ToolCallId: "parent-1",
                IdentityStrength: ChatToolIdentityStrength.Fallback));

        var entry = Assert.Single(state.Entries);
        Assert.Equal("Bash", entry.ToolName);
        Assert.Equal("Get-ChildItem", entry.ToolArgs!["command"]!.GetValue<string>());
        Assert.Equal("ready", entry.ToolOutput);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
        Assert.Contains("child-1", entry.ToolCorrelationIds!);
    }

    [Fact]
    public void ToolPresentation_WeakerIdentityNeverOverwritesExplicitParent()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent(
                "run",
                "system.run",
                ToolCallId: "parent-1",
                IdentityStrength: ChatToolIdentityStrength.Explicit));

        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolPresentationEvent(
                "parent-1",
                "Bash",
                ChatToolIdentityStrength.Specific,
                ChildToolCallId: "child-1"));

        Assert.Equal("system.run", Assert.Single(state.Entries).ToolName);
    }

    [Fact]
    public void ToolStart_LegacyIdReuseAfterTerminalTurnCreatesNewRow()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent("Tool", "Tool", ToolCallId: "parent-1",
                IdentityStrength: ChatToolIdentityStrength.Fallback));
        state = ChatTimelineReducer.Apply(state, new ChatToolOutputEvent("done", "parent-1"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolStartEvent("replayed", "Bash", ToolCallId: "parent-1",
                IdentityStrength: ChatToolIdentityStrength.Specific));

        Assert.Equal(2, state.Entries.Count);
        Assert.Equal("Tool", state.Entries[0].ToolName);
        Assert.Equal("done", state.Entries[0].ToolOutput);
        Assert.Equal("Bash", state.Entries[1].ToolName);
        Assert.Equal(ChatToolCallStatus.InProgress, state.Entries[1].ToolResult);
        Assert.True(state.TurnActive);
    }

    [Fact]
    public void ToolOutcome_ChildErrorCannotBeOverwrittenByParentSuccessReplay()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent("Tool", "Tool", ToolCallId: "parent-1",
                IdentityStrength: ChatToolIdentityStrength.Fallback));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolPresentationEvent(
                "parent-1",
                "Bash",
                ChatToolIdentityStrength.Specific,
                ChildToolCallId: "child-1"));

        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolErrorEvent("access denied", "child-1"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolOutputEvent(string.Empty, "parent-1"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolOutputEvent("duplicate success", "parent-1"));

        var entry = Assert.Single(state.Entries);
        Assert.Equal(ChatToolCallStatus.Error, entry.ToolResult);
        Assert.Equal("access denied", entry.ToolOutput);
    }

    [Fact]
    public void ToolOutcome_ParentSuccessThenChildError_UpgradesToError()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent(
                "Tool",
                "Tool",
                ToolCallId: "parent-1",
                IdentityStrength: ChatToolIdentityStrength.Fallback));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolPresentationEvent(
                "parent-1",
                "Bash",
                ChatToolIdentityStrength.Specific,
                ChildToolCallId: "child-1"));

        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolOutputEvent(string.Empty, "parent-1"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolErrorEvent("late failure", "child-1"));

        var entry = Assert.Single(state.Entries);
        Assert.Equal(ChatToolCallStatus.Error, entry.ToolResult);
        Assert.Equal("late failure", entry.ToolOutput);
    }

    [Fact]
    public void PendingToolOutcomes_UseSequenceNotCorrelationSetOrder()
    {
        static ChatTimelineItem Build(bool reversePresentationOrder)
        {
            var state = ChatTimelineState.Initial();
            var children = reversePresentationOrder
                ? new[] { "child-2", "child-1" }
                : new[] { "child-1", "child-2" };
            foreach (var child in children)
            {
                state = ChatTimelineReducer.Apply(
                    state,
                    new ChatToolPresentationEvent(
                        "parent-1",
                        "Bash",
                        ChatToolIdentityStrength.Specific,
                        ChildToolCallId: child));
            }

            state = ChatTimelineReducer.Apply(
                state,
                new ChatToolOutputEvent("earlier", "child-2"));
            state = ChatTimelineReducer.Apply(
                state,
                new ChatToolOutputEvent("later", "child-1"));
            state = ChatTimelineReducer.Apply(
                state,
                new ChatToolStartEvent("Tool", "Tool", ToolCallId: "parent-1"));
            return Assert.Single(state.Entries);
        }

        Assert.Equal("later", Build(reversePresentationOrder: false).ToolOutput);
        Assert.Equal("later", Build(reversePresentationOrder: true).ToolOutput);
    }

    [Fact]
    public void PendingToolOutcomes_PreserveErrorPrecedenceAndLatestErrorText()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolPresentationEvent(
                "parent-1",
                "Bash",
                ChatToolIdentityStrength.Specific,
                ChildToolCallId: "child-error"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolPresentationEvent(
                "parent-1",
                "Bash",
                ChatToolIdentityStrength.Specific,
                ChildToolCallId: "child-success"));

        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolErrorEvent("first failure", "child-error"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolOutputEvent("later success", "child-success"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolErrorEvent("latest failure", "child-error"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolStartEvent("Tool", "Tool", ToolCallId: "parent-1"));

        var entry = Assert.Single(state.Entries);
        Assert.Equal(ChatToolCallStatus.Error, entry.ToolResult);
        Assert.Equal("latest failure", entry.ToolOutput);
    }

    [Fact]
    public void PendingToolOutcomes_PreserveSafeSummaryAcrossLaterUnspecifiedError()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolPresentationEvent(
                "parent-1",
                "Bash",
                ChatToolIdentityStrength.Specific,
                ChildToolCallId: "child-1"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolErrorEvent(
                "Safe validation failure",
                "child-1",
                ErrorTextQuality: ChatToolErrorTextQuality.SafeSummary));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolErrorEvent("raw validator details", "child-1"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolStartEvent("Tool", "Tool", ToolCallId: "parent-1"));

        var entry = Assert.Single(state.Entries);
        Assert.Equal(ChatToolCallStatus.Error, entry.ToolResult);
        Assert.Equal("Safe validation failure", entry.ToolOutput);
        Assert.Equal(ChatToolErrorTextQuality.SafeSummary, entry.ToolErrorTextQuality);
    }

    [Fact]
    public void ToolPresentation_LegacyUpdateAfterTurnEndDoesNotRewriteTerminalRow()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent(
                "Tool",
                "Tool",
                ToolCallId: "parent-1",
                IdentityStrength: ChatToolIdentityStrength.Fallback));
        state = ChatTimelineReducer.Apply(state, new ChatToolOutputEvent("done", "parent-1"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolPresentationEvent(
                "parent-1",
                "Bash",
                ChatToolIdentityStrength.Specific,
                new System.Text.Json.Nodes.JsonObject { ["path"] = "src" },
                "child-1",
                ActivatesTurn: false));

        var entry = Assert.Single(state.Entries);
        Assert.False(state.TurnActive);
        Assert.Empty(state.ActiveToolCalls);
        Assert.Single(state.PendingToolPresentations!);
        Assert.Equal("Tool", entry.ToolName);
        Assert.Null(entry.ToolArgs);
    }

    [Fact]
    public void ToolCorrelationState_IsBoundedAndRetainsOnlyUnresolvedAtTurnEnd()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent(
                "Tool",
                "Tool",
                ToolCallId: "parent-1",
                IdentityStrength: ChatToolIdentityStrength.Fallback));
        for (var i = 0; i < 300; i++)
        {
            state = ChatTimelineReducer.Apply(
                state,
                new ChatToolPresentationEvent(
                    "parent-1",
                    "Bash",
                    ChatToolIdentityStrength.Specific,
                    ChildToolCallId: $"child-{i}"));
            state = ChatTimelineReducer.Apply(
                state,
                new ChatToolOutputEvent($"pending-{i}", $"unknown-{i}"));
        }

        Assert.InRange(Assert.Single(state.Entries).ToolCorrelationIds!.Count, 1, 128);
        Assert.InRange(state.ActiveToolCalls.Count, 1, 128);
        Assert.InRange(state.PendingToolOutcomes!.Count, 1, 256);

        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.Empty(state.ActiveToolCalls);
        Assert.Empty(state.PendingToolPresentations!);
        Assert.InRange(state.PendingToolOutcomes!.Count, 1, 256);
    }

    [Fact]
    public void ToolCorrelationCap_TurnEndInterruptsEvictedInProgressRows()
    {
        var state = ChatTimelineState.Initial();
        for (var i = 0; i < 129; i++)
        {
            state = ChatTimelineReducer.Apply(
                state,
                new ChatToolStartEvent(
                    $"tool {i}",
                    "Tool",
                    ToolCallId: $"tool-{i}",
                    RunId: "run-1"));
        }

        Assert.Equal(129, state.Entries.Count);
        Assert.Equal(128, state.ActiveToolCalls.Count);

        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.All(
            state.Entries,
            entry => Assert.Equal(ChatToolCallStatus.Interrupted, entry.ToolResult));
        Assert.Empty(state.ActiveToolCalls);
        Assert.False(state.TurnActive);
    }

    [Fact]
    public void ToolCalls_SameIdAcrossRunsCreateDistinctRowsAndSameRunReplayDedupes()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent("first", "Bash", ToolCallId: "tool-1", RunId: "run-1"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolOutputEvent("first output", "tool-1", "run-1"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolStartEvent("second", "Apply Patch", ToolCallId: "tool-1", RunId: "run-2"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolOutputEvent("second output", "tool-1", "run-2"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolStartEvent(
                "replayed second",
                "Apply Patch",
                ToolCallId: "tool-1",
                RunId: "run-2"));

        Assert.Collection(
            state.Entries,
            first =>
            {
                Assert.Equal("Bash", first.ToolName);
                Assert.Equal("first output", first.ToolOutput);
                Assert.Equal("run-1", first.ToolRunId);
            },
            second =>
            {
                Assert.Equal("Apply Patch", second.ToolName);
                Assert.Equal("second output", second.ToolOutput);
                Assert.Equal("run-2", second.ToolRunId);
            });
    }

    [Fact]
    public void RebuildActiveToolTracking_PreservesRunScopedCorrelationKeys()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent("first", "Bash", ToolCallId: "tool-1", RunId: "run-1"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolStartEvent("second", "Apply Patch", ToolCallId: "tool-1", RunId: "run-2"));
        state = state with
        {
            ActiveToolCallId = null,
            ActiveToolCalls =
                System.Collections.Immutable.ImmutableDictionary<ChatToolCorrelationKey, string>.Empty,
        };

        var rebuilt = ChatTimelineReducer.RebuildActiveToolTracking(state);

        Assert.Equal(state.Entries[1].Id, rebuilt.ActiveToolCallId);
        Assert.Equal(state.Entries[0].Id, rebuilt.ActiveToolCalls[new("run-1", 0, "tool-1")]);
        Assert.Equal(state.Entries[1].Id, rebuilt.ActiveToolCalls[new("run-2", 0, "tool-1")]);
    }

    [Fact]
    public void ToolCalls_LegacyActiveReplayDedupesButTerminalReuseDoesNot()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent(
                "first",
                "Tool",
                ToolCallId: "tool-1",
                IdentityStrength: ChatToolIdentityStrength.Fallback));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolStartEvent(
                "active replay",
                "Bash",
                ToolCallId: "tool-1",
                IdentityStrength: ChatToolIdentityStrength.Specific));

        Assert.Single(state.Entries);
        Assert.Equal("Bash", state.Entries[0].ToolName);

        state = ChatTimelineReducer.Apply(state, new ChatToolOutputEvent("done", "tool-1"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolStartEvent("later turn", "Apply Patch", ToolCallId: "tool-1"));

        Assert.Equal(2, state.Entries.Count);
        Assert.Equal("done", state.Entries[0].ToolOutput);
        Assert.Equal("Apply Patch", state.Entries[1].ToolName);
    }

    [Fact]
    public void ToolPresentation_ChildStateSurvivesTurnEndUntilLateParent()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolPresentationEvent(
                "parent-1",
                "Bash",
                ChatToolIdentityStrength.Specific,
                new System.Text.Json.Nodes.JsonObject { ["command"] = "Get-ChildItem" },
                "child-1",
                RunId: "run-1"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolPresentationEvent(
                "parent-1",
                "Bash",
                ChatToolIdentityStrength.Specific,
                new System.Text.Json.Nodes.JsonObject { ["path"] = "src" },
                "child-1",
                ActivatesTurn: false,
                RunId: "run-1"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolOutputEvent("ready", "child-1", "run-1"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.False(state.TurnActive);
        Assert.Single(state.PendingToolPresentations!);
        Assert.Single(state.PendingToolOutcomes!);

        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolStartEvent(
                "Tool",
                "Tool",
                ToolCallId: "parent-1",
                IdentityStrength: ChatToolIdentityStrength.Fallback,
                RunId: "run-1"));

        var entry = Assert.Single(state.Entries);
        Assert.False(state.TurnActive);
        Assert.Equal("Bash", entry.ToolName);
        Assert.Equal("Get-ChildItem", entry.ToolArgs!["command"]!.GetValue<string>());
        Assert.Equal("src", entry.ToolArgs["path"]!.GetValue<string>());
        Assert.Equal("ready", entry.ToolOutput);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
    }

    [Fact]
    public void ToolReplayRetention_EvictsOldestAndKeepsNewestUnresolvedState()
    {
        var state = ChatTimelineState.Initial();
        for (var i = 0; i < 300; i++)
        {
            state = ChatTimelineReducer.Apply(
                state,
                new ChatToolPresentationEvent(
                    $"parent-{i}",
                    "Bash",
                    ChatToolIdentityStrength.Specific,
                    ChildToolCallId: $"child-{i}",
                    RunId: $"run-{i}"));
        }
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.Equal(256, state.PendingToolPresentations!.Count);
        Assert.DoesNotContain(state.PendingToolPresentations.Keys, key => key.ToolCallId == "parent-0");
        Assert.Contains(state.PendingToolPresentations.Keys, key => key.ToolCallId == "parent-299");

        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.Empty(state.PendingToolPresentations!);
        Assert.Empty(state.PendingToolOutcomes!);
        Assert.Empty(state.TerminalToolCorrelations!);
    }

    [Fact]
    public void ToolReplayRetention_DoesNotOverrideReusedIdInActiveLegacyTurn()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolPresentationEvent(
                "tool-1",
                "Bash",
                ChatToolIdentityStrength.Specific,
                ChildToolCallId: "child-old"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
        state = ChatTimelineReducer.Apply(state, new ChatUserMessageEvent("next turn"));

        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolStartEvent(
                "new call",
                "Apply Patch",
                ToolCallId: "tool-1",
                IdentityStrength: ChatToolIdentityStrength.Specific));

        var tool = Assert.Single(
            state.Entries,
            entry => entry.Kind == ChatTimelineItemKind.ToolCall);
        Assert.Equal("Apply Patch", tool.ToolName);
        Assert.Equal(2, tool.ToolLegacyTurn);
        Assert.True(state.TurnActive);
        Assert.Contains(
            state.PendingToolPresentations!.Keys,
            key => key.ToolCallId == "tool-1" && key.LegacyTurn == 1);
    }

    [Fact]
    public void HardUserBoundaries_CloseLegacyToolGenerationBeforeIdReuse()
    {
        static void AssertBoundary(Func<ChatTimelineState, ChatTimelineState> applyBoundary)
        {
            var state = ChatTimelineReducer.Apply(
                ChatTimelineState.Initial(),
                new ChatToolStartEvent("old", "Bash", ToolCallId: "tool-1"));

            state = applyBoundary(state);
            state = ChatTimelineReducer.Apply(
                state,
                new ChatToolStartEvent("new", "Apply Patch", ToolCallId: "tool-1"));

            var tools = state.Entries
                .Where(entry => entry.Kind == ChatTimelineItemKind.ToolCall)
                .ToArray();
            Assert.Equal(2, tools.Length);
            Assert.Equal(ChatToolCallStatus.Interrupted, tools[0].ToolResult);
            Assert.Equal(1, tools[0].ToolLegacyTurn);
            Assert.Equal(ChatToolCallStatus.InProgress, tools[1].ToolResult);
            Assert.Equal(2, tools[1].ToolLegacyTurn);
        }

        AssertBoundary(state => ChatTimelineReducer.AddLocalUser(state, "local", "nonce-1"));
        AssertBoundary(ChatTimelineReducer.BeginLocalUserTurn);
        AssertBoundary(state => ChatTimelineReducer.Apply(state, new ChatUserMessageEvent("remote")));
    }

    [Fact]
    public void ToolReplayRetention_LateChildOutputUpdatesMaterializedLegacyParent()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolPresentationEvent(
                "parent-1",
                "Bash",
                ChatToolIdentityStrength.Specific,
                ChildToolCallId: "child-1"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolStartEvent(
                "Tool",
                "Tool",
                ToolCallId: "parent-1",
                IdentityStrength: ChatToolIdentityStrength.Fallback));

        Assert.Equal(ChatToolCallStatus.Interrupted, Assert.Single(state.Entries).ToolResult);
        Assert.False(state.TurnActive);

        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolOutputEvent("late output", "child-1"));

        var entry = Assert.Single(state.Entries);
        Assert.Equal(ChatToolCallStatus.Interrupted, entry.ToolResult);
        Assert.Equal("late output", entry.ToolOutput);
        Assert.False(state.TurnActive);
        Assert.Empty(state.PendingToolOutcomes!);
    }

    [Fact]
    public void ToolReplayRetention_SameRunLateSuccessReplacesInterrupted()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent(
                "Tool",
                "Tool",
                ToolCallId: "tool-1",
                RunId: "run-1"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.Equal(ChatToolCallStatus.Interrupted, Assert.Single(state.Entries).ToolResult);

        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolOutputEvent("late output", "tool-1", RunId: "run-1"));

        var entry = Assert.Single(state.Entries);
        Assert.Equal(ChatToolCallStatus.Success, entry.ToolResult);
        Assert.Equal("late output", entry.ToolOutput);
    }

    [Fact]
    public void ToolReplayRetention_AbortedTurnLateSuccessDoesNotReplaceInterrupted()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent(
                "Tool",
                "Tool",
                ToolCallId: "tool-1",
                RunId: "run-1"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatTurnEndEvent(RetainToolCorrelations: false));

        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolOutputEvent(string.Empty, "tool-1", RunId: "run-1"));

        Assert.Equal(ChatToolCallStatus.Interrupted, Assert.Single(state.Entries).ToolResult);
    }

    [Fact]
    public void ToolReplayRetention_AbortPreservesPriorLegacyPendingCorrelation()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolPresentationEvent(
                "parent-1",
                "Bash",
                ChatToolIdentityStrength.Specific,
                ChildToolCallId: "child-1",
                ActivatesTurn: false));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolStartEvent(
                "current",
                "Read",
                ToolCallId: "current"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatTurnEndEvent(RetainToolCorrelations: false));

        Assert.Contains(
            state.PendingToolPresentations!,
            pair => pair.Key.ToolCallId == "parent-1");

        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolStartEvent(
                "Tool",
                "Tool",
                ToolCallId: "parent-1",
                IdentityStrength: ChatToolIdentityStrength.Fallback));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolOutputEvent("late output", "child-1"));

        var parent = Assert.Single(
            state.Entries,
            entry => entry.ToolCallId == "parent-1");
        Assert.Equal("Bash", parent.ToolName);
        Assert.Equal(ChatToolCallStatus.Interrupted, parent.ToolResult);
        Assert.Equal("late output", parent.ToolOutput);
        Assert.False(state.TurnActive);
    }

    [Fact]
    public void ToolReplayReset_SameRunLateSuccessDoesNotReplaceInterrupted()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent(
                "Tool",
                "Tool",
                ToolCallId: "tool-1",
                RunId: "run-1"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
        state = ChatTimelineReducer.Apply(state, new ChatToolReplayResetEvent());

        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolOutputEvent(string.Empty, "tool-1", RunId: "run-1"));

        Assert.Equal(ChatToolCallStatus.Interrupted, Assert.Single(state.Entries).ToolResult);
        Assert.Empty(state.TerminalToolCorrelations!);
    }

    [Fact]
    public void ToolError_RemainsCorrelatedUntilUserBoundaryAdvancesLegacyGeneration()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent("old", "Bash", ToolCallId: "tool-1"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolErrorEvent("failed", "tool-1"));
        state = ChatTimelineReducer.Apply(state, new ChatUserMessageEvent("next"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolStartEvent("new", "Apply Patch", ToolCallId: "tool-1"));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolOutputEvent("stale success", "tool-1", RunId: null));

        var tools = state.Entries
            .Where(entry => entry.Kind == ChatTimelineItemKind.ToolCall)
            .ToArray();
        Assert.Equal(2, tools.Length);
        Assert.Equal(ChatToolCallStatus.Error, tools[0].ToolResult);
        Assert.Equal("failed", tools[0].ToolOutput);
        Assert.Equal(1, tools[0].ToolLegacyTurn);
        Assert.Equal(ChatToolCallStatus.Success, tools[1].ToolResult);
        Assert.Equal("stale success", tools[1].ToolOutput);
        Assert.Equal(2, tools[1].ToolLegacyTurn);
    }

    [Fact]
    public void TerminalLateMetadata_DoesNotPoisonReusedIdAfterUserBoundary()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent(
                "old",
                "Tool",
                ToolCallId: "tool-1",
                IdentityStrength: ChatToolIdentityStrength.Fallback));
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolOutputEvent("old output", "tool-1"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolPresentationEvent(
                "tool-1",
                "Bash",
                ChatToolIdentityStrength.Specific,
                ChildToolCallId: "child-old",
                ActivatesTurn: false));
        state = ChatTimelineReducer.Apply(state, new ChatUserMessageEvent("next turn"));

        state = ChatTimelineReducer.Apply(
            state,
            new ChatToolStartEvent(
                "new",
                "Apply Patch",
                ToolCallId: "tool-1",
                IdentityStrength: ChatToolIdentityStrength.Specific));

        var tools = state.Entries
            .Where(entry => entry.Kind == ChatTimelineItemKind.ToolCall)
            .ToArray();
        Assert.Equal(2, tools.Length);
        Assert.Equal("Tool", tools[0].ToolName);
        Assert.Equal(ChatToolCallStatus.Success, tools[0].ToolResult);
        Assert.Equal("Apply Patch", tools[1].ToolName);
        Assert.Equal(ChatToolCallStatus.InProgress, tools[1].ToolResult);
        Assert.True(tools[1].ToolLegacyTurn > tools[0].ToolLegacyTurn);
        Assert.True(state.TurnActive);
    }

    [Fact]
    public void ToolOutput_WithUnknownToolCallId_DoesNotCorruptActiveEntry()
    {
        var state = ChatTimelineState.Initial();

        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("grep foo", "grep", ToolCallId: "call-1"));

        // Output with an unknown ToolCallId should NOT fall back to active
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("stale output", ToolCallId: "call-unknown"));

        // Active tool should remain InProgress — not corrupted
        Assert.Equal(ChatToolCallStatus.InProgress, state.Entries[0].ToolResult);
        Assert.Null(state.Entries[0].ToolOutput);
    }

    [Fact]
    public void TurnEnd_ClearsActiveToolCallId()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent("powershell", "powershell"));

        Assert.NotNull(state.ActiveToolCallId);

        var updated = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.Null(updated.ActiveToolCallId);
    }

    [Fact]
    public void TurnEnd_MarksInProgressToolAsInterrupted()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent("powershell", "powershell"));

        var updated = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.Single(updated.Entries);
        Assert.Equal(ChatToolCallStatus.Interrupted, updated.Entries[0].ToolResult);
    }

    // ── Failed tool followed by final assistant response (regression coverage for issue #672) ──
    // When a tool call fails and the assistant then sends a final reply, both
    // entries should be present in state, the turn should end cleanly, and the
    // ToolCall entry should precede the Assistant entry in insertion and display order.

    [Fact]
    public void ToolError_ThenFinalAssistant_ProducesToolAndAssistantEntries()
    {
        var state = ChatTimelineState.Initial();
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("run nodes", "openclaw", ToolCallId: "tc1"));
        state = ChatTimelineReducer.Apply(state, new ChatToolErrorEvent("tool failed", ToolCallId: "tc1"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("I'm sorry, the tool failed.", ReconcilePrevious: true));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.Equal(2, state.Entries.Count);
        Assert.Contains(state.Entries, e => e.Kind == ChatTimelineItemKind.ToolCall && e.ToolResult == ChatToolCallStatus.Error);
        Assert.Contains(state.Entries, e => e.Kind == ChatTimelineItemKind.Assistant && !e.IsStreaming);
    }

    [Fact]
    public void ToolError_ThenFinalAssistant_AssistantHasFinalText()
    {
        var state = ChatTimelineState.Initial();
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("run nodes", "openclaw", ToolCallId: "tc1"));
        state = ChatTimelineReducer.Apply(state, new ChatToolErrorEvent("timeout", ToolCallId: "tc1"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Here is my fallback answer.", ReconcilePrevious: true));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        var assistant = Assert.Single(state.Entries, e => e.Kind == ChatTimelineItemKind.Assistant);
        Assert.Equal("Here is my fallback answer.", assistant.Text);
        Assert.False(assistant.IsStreaming);
    }

    [Fact]
    public void ToolError_ThenFinalAssistant_TurnIsEnded()
    {
        var state = ChatTimelineState.Initial();
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("run nodes", "openclaw", ToolCallId: "tc1"));
        state = ChatTimelineReducer.Apply(state, new ChatToolErrorEvent("timeout", ToolCallId: "tc1"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Fallback response.", ReconcilePrevious: true));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.False(state.TurnActive);
        Assert.Null(state.ActiveAssistantId);
        Assert.Null(state.ActiveToolCallId);
    }

    [Fact]
    public void ToolError_ThenFinalAssistant_ToolEntryPrecedesAssistantInState()
    {
        // Pins the state insertion order that the Reactor timeline now presents directly:
        // ToolCall is added first, then Assistant.
        var state = ChatTimelineState.Initial();
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("run nodes", "openclaw", ToolCallId: "tc1"));
        state = ChatTimelineReducer.Apply(state, new ChatToolErrorEvent("failed", ToolCallId: "tc1"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Recovery response.", ReconcilePrevious: true));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.Equal(2, state.Entries.Count);
        Assert.Equal(ChatTimelineItemKind.ToolCall, state.Entries[0].Kind);
        Assert.Equal(ChatTimelineItemKind.Assistant, state.Entries[1].Kind);
    }

    [Fact]
    public void ToolError_ThenFinalAssistant_ToolOutputContainsErrorText()
    {
        var state = ChatTimelineState.Initial();
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("run nodes", "openclaw", ToolCallId: "tc1"));
        state = ChatTimelineReducer.Apply(state, new ChatToolErrorEvent("connection refused", ToolCallId: "tc1"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Unable to list nodes.", ReconcilePrevious: true));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        var tool = Assert.Single(state.Entries, e => e.Kind == ChatTimelineItemKind.ToolCall);
        Assert.Equal("connection refused", tool.ToolOutput);
        Assert.Equal(ChatToolCallStatus.Error, tool.ToolResult);
    }

    [Fact]
    public void TurnEnd_WithNoActiveTool_IsNoOpForToolState()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatThinkingEvent(string.Empty));

        var updated = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.False(updated.TurnActive);
        Assert.Null(updated.ActiveToolCallId);
    }

    [Fact]
    public void TurnEnd_MarksMultipleParallelToolsAsInterrupted()
    {
        var state = ChatTimelineState.Initial();
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("read", "read", ToolCallId: "tc1"));
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("grep", "grep", ToolCallId: "tc2"));

        var updated = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.Equal(2, updated.Entries.Count);
        Assert.Equal(ChatToolCallStatus.Interrupted, updated.Entries[0].ToolResult);
        Assert.Equal(ChatToolCallStatus.Interrupted, updated.Entries[1].ToolResult);
        Assert.Null(updated.ActiveToolCallId);
        Assert.Empty(updated.ActiveToolCalls);
    }

    [Fact]
    public void ToolOutput_WithToolCallId_MatchesCorrectTool()
    {
        var state = ChatTimelineState.Initial();
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("read foo", "read", ToolCallId: "tc1"));
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("grep bar", "grep", ToolCallId: "tc2"));

        // Output for tc1 arrives (even though tc2 started later)
        var updated = ChatTimelineReducer.Apply(state, new ChatToolOutputEvent("file contents", ToolCallId: "tc1"));

        Assert.Equal(ChatToolCallStatus.Success, updated.Entries[0].ToolResult);
        Assert.Equal("file contents", updated.Entries[0].ToolOutput);
        // tc2 still in progress
        Assert.Equal(ChatToolCallStatus.InProgress, updated.Entries[1].ToolResult);
    }

    [Fact]
    public void ToolOutput_WithToolCallId_PreservesOutputWhenEndEventIsEmpty()
    {
        var state = ChatTimelineState.Initial();
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("exec command", "exec", ToolCallId: "tc1"));
        state = ChatTimelineReducer.Apply(state, new ChatToolOutputEvent("command output", ToolCallId: "tc1"));

        var updated = ChatTimelineReducer.Apply(state, new ChatToolOutputEvent(string.Empty, ToolCallId: "tc1"));

        Assert.Equal(ChatToolCallStatus.Success, updated.Entries[0].ToolResult);
        Assert.Equal("command output", updated.Entries[0].ToolOutput);
    }

    [Fact]
    public void ToolError_WithToolCallId_MatchesCorrectTool()
    {
        var state = ChatTimelineState.Initial();
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("read foo", "read", ToolCallId: "tc1"));
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("grep bar", "grep", ToolCallId: "tc2"));

        var updated = ChatTimelineReducer.Apply(state, new ChatToolErrorEvent("not found", ToolCallId: "tc2"));

        // tc1 still in progress
        Assert.Equal(ChatToolCallStatus.InProgress, updated.Entries[0].ToolResult);
        // tc2 errored
        Assert.Equal(ChatToolCallStatus.Error, updated.Entries[1].ToolResult);
        Assert.Equal("not found", updated.Entries[1].ToolOutput);
    }

    [Fact]
    public void ToolOutput_WithoutToolCallId_FallsBackToLastStarted()
    {
        // Legacy events without ToolCallId use positional fallback
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent("powershell", "powershell"));

        var updated = ChatTimelineReducer.Apply(state, new ChatToolOutputEvent("output text"));

        Assert.Equal(ChatToolCallStatus.Success, updated.Entries[0].ToolResult);
        Assert.Null(updated.ActiveToolCallId);
    }

    [Fact]
    public void Error_MarksActiveToolAsInterrupted()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatToolStartEvent("powershell", "powershell"));

        var updated = ChatTimelineReducer.Apply(state, new ChatErrorEvent("Something broke"));

        // Tool should be marked Interrupted (not Success — it never completed)
        Assert.Equal(ChatToolCallStatus.Interrupted, updated.Entries[0].ToolResult);
        Assert.Null(updated.ActiveToolCallId);
        Assert.False(updated.TurnActive);
    }

    // ── Reasoning events ──

    [Fact]
    public void Reasoning_CreatesReasoningEntry()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatReasoningEvent("thinking..."));

        Assert.Single(state.Entries);
        Assert.Equal(ChatTimelineItemKind.Reasoning, state.Entries[0].Kind);
        Assert.Equal("thinking...", state.Entries[0].Text);
        Assert.NotNull(state.ActiveReasoningId);
    }

    [Fact]
    public void ReasoningDelta_AppendsToExistingReasoningEntry()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatReasoningEvent("first"));
        var updated = ChatTimelineReducer.Apply(state, new ChatReasoningDeltaEvent(" second"));

        Assert.Single(updated.Entries);
        Assert.Equal("first second", updated.Entries[0].Text);
    }

    [Fact]
    public void Reasoning_ReplacesTextOnFullEvent()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatReasoningDeltaEvent("partial"));
        var updated = ChatTimelineReducer.Apply(state, new ChatReasoningEvent("final"));

        Assert.Single(updated.Entries);
        Assert.Equal("final", updated.Entries[0].Text);
    }

    [Fact]
    public void TurnEnd_ClearsActiveReasoningId()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatReasoningEvent("thinking"));

        Assert.NotNull(state.ActiveReasoningId);

        var updated = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.Null(updated.ActiveReasoningId);
    }

    [Fact]
    public void ReasoningEnd_ClearsActiveReasoningIdWithoutEndingTurn()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatReasoningEvent("first pass"));

        Assert.NotNull(state.ActiveReasoningId);
        Assert.True(state.TurnActive);

        var updated = ChatTimelineReducer.Apply(state, new ChatReasoningEndEvent());

        Assert.Null(updated.ActiveReasoningId);
        Assert.True(updated.TurnActive);
        // The original reasoning entry is preserved (not deleted).
        Assert.Single(updated.Entries);
        Assert.Equal("first pass", updated.Entries[0].Text);
    }

    [Fact]
    public void ReasoningEnd_NextReasoningChunkStartsFreshEntry()
    {
        var s1 = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatReasoningDeltaEvent("thinking about A"));
        var s2 = ChatTimelineReducer.Apply(s1, new ChatReasoningEndEvent());
        var s3 = ChatTimelineReducer.Apply(s2, new ChatReasoningDeltaEvent("thinking about B"));

        Assert.Equal(2, s3.Entries.Count);
        Assert.Equal("thinking about A", s3.Entries[0].Text);
        Assert.Equal("thinking about B", s3.Entries[1].Text);
        Assert.Equal(ChatTimelineItemKind.Reasoning, s3.Entries[0].Kind);
        Assert.Equal(ChatTimelineItemKind.Reasoning, s3.Entries[1].Kind);
    }

    [Fact]
    public void ReasoningEnd_NoActiveReasoning_IsNoOp()
    {
        var initial = ChatTimelineState.Initial();
        var updated = ChatTimelineReducer.Apply(initial, new ChatReasoningEndEvent());

        Assert.Equal(initial, updated);
    }

    // ── Intent events ──

    [Fact]
    public void Intent_SetsCurrentIntent()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatIntentEvent("searching files"));

        Assert.Equal("searching files", state.CurrentIntent);
        Assert.Empty(state.Entries); // no timeline entry
    }

    [Fact]
    public void Intent_OverwritesPreviousIntent()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatIntentEvent("first"));
        var updated = ChatTimelineReducer.Apply(state, new ChatIntentEvent("second"));

        Assert.Equal("second", updated.CurrentIntent);
    }

    // ── Permission request events ──

    [Fact]
    public void PermissionRequest_SetsPendingPermissionAndPushesEntry()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatPermissionRequestEvent("req-1", "shell.exec", "bash", "run script.sh"));

        Assert.NotNull(state.PendingPermission);
        Assert.Equal("req-1", state.PendingPermission!.RequestId);
        Assert.Equal("shell.exec", state.PendingPermission.PermissionKind);
        Assert.Equal("bash", state.PendingPermission.ToolName);
        Assert.Equal("run script.sh", state.PendingPermission.Detail);

        // Inline timeline entry — the in-bubble approval lives in the
        // conversation now (composer banner removed).
        var entry = Assert.Single(state.Entries);
        Assert.Equal(ChatTimelineItemKind.PermissionRequest, entry.Kind);
        Assert.Equal("req-1", entry.PermissionRequestId);
        Assert.Equal(ChatPermissionDecision.Pending, entry.PermissionDecision);
        Assert.Equal("run script.sh", entry.Text);
        Assert.Equal("bash", entry.ToolName);
        Assert.Equal("shell.exec", entry.IntentSummary);
    }

    [Fact]
    public void ClearPermission_RemovesPendingPermissionAndMarksEntryExpired()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatPermissionRequestEvent("req-1", "shell.exec", "bash", "run script.sh"));

        Assert.NotNull(state.PendingPermission);

        var updated = ChatTimelineReducer.ClearPermission(state);

        Assert.Null(updated.PendingPermission);
        var entry = Assert.Single(updated.Entries);
        Assert.Equal(ChatPermissionDecision.Expired, entry.PermissionDecision);
    }

    [Fact]
    public void ResolvePermission_Allowed_StampsEntryAndClearsPending()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatPermissionRequestEvent("req-1", "shell.exec", "bash", "run script.sh"));

        var updated = ChatTimelineReducer.ResolvePermission(state, "req-1", ChatPermissionDecision.Allowed);

        Assert.Null(updated.PendingPermission);
        var entry = Assert.Single(updated.Entries);
        Assert.Equal(ChatPermissionDecision.Allowed, entry.PermissionDecision);
    }

    [Fact]
    public void ApplyPermissionRequest_EmptyRequestId_DroppedToAvoidOrphanedEntry()
    {
        var initial = ChatTimelineState.Initial();
        var afterEmpty = ChatTimelineReducer.Apply(
            initial,
            new ChatPermissionRequestEvent("", "shell.exec", "bash", "run script.sh"));
        var afterWhitespace = ChatTimelineReducer.Apply(
            initial,
            new ChatPermissionRequestEvent("   ", "shell.exec", "bash", "run script.sh"));

        Assert.Empty(afterEmpty.Entries);
        Assert.Null(afterEmpty.PendingPermission);
        Assert.Empty(afterWhitespace.Entries);
        Assert.Null(afterWhitespace.PendingPermission);
    }

    [Fact]
    public void ResolvePermission_Denied_StampsEntry()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatPermissionRequestEvent("req-1", "shell.exec", "bash", "run script.sh"));

        var updated = ChatTimelineReducer.ResolvePermission(state, "req-1", ChatPermissionDecision.Denied);

        Assert.Null(updated.PendingPermission);
        var entry = Assert.Single(updated.Entries);
        Assert.Equal(ChatPermissionDecision.Denied, entry.PermissionDecision);
    }

    [Fact]
    public void ResolvePermission_DoesNotDowngradeAlreadyDecidedEntry()
    {
        // Local Allow click stamped the entry Allowed; a subsequent
        // gateway backstop event with decision=Expired must not overwrite
        // the user's choice.
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatPermissionRequestEvent("req-1", "shell.exec", "bash", "run script.sh"));
        var allowed = ChatTimelineReducer.ResolvePermission(state, "req-1", ChatPermissionDecision.Allowed);

        var backstop = ChatTimelineReducer.ResolvePermission(allowed, "req-1", ChatPermissionDecision.Expired);

        var entry = Assert.Single(backstop.Entries);
        Assert.Equal(ChatPermissionDecision.Allowed, entry.PermissionDecision);
    }

    [Fact]
    public void ResolvePermission_MismatchedRequestId_NoOp()
    {
        // A late terminal event for a stale request must not clobber the
        // current live entry. ResolvePermission walks Entries looking for
        // the matching PermissionRequestId; finding none is a no-op for
        // both entries and PendingPermission (so the user can still act
        // on the live request).
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatPermissionRequestEvent("req-1", "shell.exec", "bash", "run script.sh"));

        var updated = ChatTimelineReducer.ResolvePermission(state, "req-unknown", ChatPermissionDecision.Allowed);

        Assert.NotNull(updated.PendingPermission);
        Assert.Equal("req-1", updated.PendingPermission!.RequestId);
        var entry = Assert.Single(updated.Entries);
        Assert.Equal(ChatPermissionDecision.Pending, entry.PermissionDecision);
    }

    [Fact]
    public void TurnEnd_PreservesPendingPermission()
    {
        // Exec approvals can outlive the originating turn: the gateway emits
        // ``exec.approval.resolved`` after the user clicks Allow/Deny in the
        // dashboard or tray, and that resolution is what should clear the
        // banner — not turn-end. See OpenClawChatDataProvider's approval
        // flow and ChatTimelineReducer.ApplyTurnEnd for the rationale.
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatPermissionRequestEvent("req-1", "shell.exec", "bash", "run script.sh"));

        var updated = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.NotNull(updated.PendingPermission);
        Assert.Equal("req-1", updated.PendingPermission!.RequestId);
    }

    [Fact]
    public void ToolOutput_PreservesPendingPermission()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatPermissionRequestEvent("req-1", "shell.exec", "bash", "run script.sh"));

        var updated = ChatTimelineReducer.Apply(state, new ChatToolOutputEvent("ok", ToolCallId: null));

        Assert.NotNull(updated.PendingPermission);
    }

    [Fact]
    public void ToolError_PreservesPendingPermission()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatPermissionRequestEvent("req-1", "shell.exec", "bash", "run script.sh"));

        var updated = ChatTimelineReducer.Apply(state, new ChatToolErrorEvent("boom", ToolCallId: null));

        Assert.NotNull(updated.PendingPermission);
    }

    [Fact]
    public void SecondPermissionRequest_ReplacesPriorPendingAndMarksFirstEntryExpired()
    {
        // A second exec-approval can arrive before the first is resolved
        // (the gateway is free to issue them in sequence). The reducer
        // must surface the newest request so the user is responding to
        // the live one — and mark the prior inline bubble as Expired so
        // the timeline never shows two live Allow/Deny prompts at once.
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatPermissionRequestEvent("req-1", "shell.exec", "bash", "run script.sh"));

        Assert.Equal("req-1", state.PendingPermission!.RequestId);

        var updated = ChatTimelineReducer.Apply(
            state,
            new ChatPermissionRequestEvent("req-2", "shell.exec", "bash", "rm -rf /tmp/x"));

        Assert.NotNull(updated.PendingPermission);
        Assert.Equal("req-2", updated.PendingPermission!.RequestId);
        Assert.Equal("rm -rf /tmp/x", updated.PendingPermission.Detail);

        Assert.Equal(2, updated.Entries.Count);
        Assert.Equal(ChatPermissionDecision.Expired, updated.Entries[0].PermissionDecision);
        Assert.Equal("req-1", updated.Entries[0].PermissionRequestId);
        Assert.Equal(ChatPermissionDecision.Pending, updated.Entries[1].PermissionDecision);
        Assert.Equal("req-2", updated.Entries[1].PermissionRequestId);
    }

    // ── Status and system events ──

    [Fact]
    public void Status_AddsStatusEntry()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatStatusEvent("Connected", ChatTone.Success));

        Assert.Single(state.Entries);
        Assert.Equal(ChatTimelineItemKind.Status, state.Entries[0].Kind);
        Assert.Equal("Connected", state.Entries[0].Text);
        Assert.Equal(ChatTone.Success, state.Entries[0].Tone);
    }

    [Fact]
    public void AddSystem_AddsStatusEntry()
    {
        var state = ChatTimelineReducer.AddSystem(ChatTimelineState.Initial(), "system note");

        Assert.Single(state.Entries);
        Assert.Equal(ChatTimelineItemKind.Status, state.Entries[0].Kind);
        Assert.Equal("system note", state.Entries[0].Text);
        Assert.Equal(ChatTone.Info, state.Entries[0].Tone);
    }

    [Fact]
    public void AddSystem_WithExplicitTone_UsesTone()
    {
        var state = ChatTimelineReducer.AddSystem(ChatTimelineState.Initial(), "warning!", ChatTone.Warning);

        Assert.Equal(ChatTone.Warning, state.Entries[0].Tone);
    }

    [Fact]
    public void Restored_AddsInfoStatusEntry()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatRestoredEvent("History restored"));

        Assert.Single(state.Entries);
        Assert.Equal(ChatTimelineItemKind.Status, state.Entries[0].Kind);
        Assert.Equal("History restored", state.Entries[0].Text);
        Assert.Equal(ChatTone.Info, state.Entries[0].Tone);
    }

    [Fact]
    public void ModelChanged_AddsSuccessStatusEntry()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatModelChangedEvent("gpt-4o"));

        Assert.Single(state.Entries);
        Assert.Equal(ChatTimelineItemKind.Status, state.Entries[0].Kind);
        Assert.Contains("gpt-4o", state.Entries[0].Text);
        Assert.Equal(ChatTone.Success, state.Entries[0].Tone);
    }

    // ── Raw events ──

    [Fact]
    public void Raw_WithText_AddsRawEntry()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatRawEvent("unknown.event", "raw payload"));

        Assert.Single(state.Entries);
        Assert.Equal(ChatTimelineItemKind.Raw, state.Entries[0].Kind);
        Assert.Equal("raw payload", state.Entries[0].Text);
    }

    [Fact]
    public void Raw_WithNullText_IsNoOp()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatRawEvent("unknown.event", null));

        Assert.Empty(state.Entries);
    }

    [Fact]
    public void Raw_WithEmptyText_IsNoOp()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatRawEvent("unknown.event", ""));

        Assert.Empty(state.Entries);
    }

    // ── ContextChanged ──

    [Fact]
    public void ContextChanged_IsNoOp()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatContextChangedEvent("/home/user/project", "main"));

        Assert.Empty(state.Entries);
        Assert.False(state.TurnActive);
    }

    // ── Unknown event type ──

    [Fact]
    public void UnknownEvent_IsNoOp()
    {
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new UnknownTestEvent());

        Assert.Empty(state.Entries);
        Assert.False(state.TurnActive);
    }

    // ── Bubble-splitting across intra-turn tool calls ──

    [Fact]
    public void IntraTurnAssistantAfterTool_CreatesSeparateBubble()
    {
        // Scenario observed in real chats: within a single turn the model
        // produces a preamble, calls a tool, then continues speaking with a
        // distinct message. The reducer must keep the preamble bubble and
        // append a second assistant bubble after the tool chip — the HTML
        // dashboard renders this correctly; native used to collapse both
        // into a single bubble because UpsertAssistant's ActiveAssistantId
        // fast-path merged the second message into the first entry even
        // though a ToolCall had been appended between them.
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("What files are in this directory?"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("Let me list them for you.", ReconcilePrevious: true));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("ls", "ls", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("a.txt\nb.txt", ToolCallId: "tc-1"));

        var updated = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("Two files: a.txt and b.txt.", ReconcilePrevious: true));

        var assistants = updated.Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToList();
        Assert.Equal(2, assistants.Count);
        Assert.Equal("Let me list them for you.", assistants[0].Text);
        Assert.Equal("Two files: a.txt and b.txt.", assistants[1].Text);
        // Ordering: [User, Assistant₁, ToolCall, Assistant₂].
        Assert.Equal(ChatTimelineItemKind.User, updated.Entries[0].Kind);
        Assert.Equal(ChatTimelineItemKind.Assistant, updated.Entries[1].Kind);
        Assert.Equal(ChatTimelineItemKind.ToolCall, updated.Entries[2].Kind);
        Assert.Equal(ChatTimelineItemKind.Assistant, updated.Entries[3].Kind);
    }

    [Fact]
    public void IntraTurnDeltaThenToolThenDelta_CreatesSeparateBubble()
    {
        // Post-tool deltas must NOT merge back into the pre-tool streaming
        // preview. The active assistant is no longer the timeline frontier
        // (a tool entry is), so the fast-path is bypassed; the scan-back
        // block is gated on `replace`, so delta events (replace=false)
        // fall through to create a fresh bubble — which is the desired
        // behavior matching the HTML dashboard.
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("Continue after the tool."));
        state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("Looking"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent(" up..."));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("lookup", "lookup", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("done", ToolCallId: "tc-1"));

        var updated = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("The answer "));
        updated = ChatTimelineReducer.Apply(updated, new ChatMessageDeltaEvent("is 42."));

        var assistants = updated.Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToList();
        Assert.Equal(2, assistants.Count);
        Assert.Equal("Looking up...", assistants[0].Text);
        Assert.Equal("The answer is 42.", assistants[1].Text);
        // Second delta after the new bubble must merge into it (fast-path
        // re-engages because the new bubble is now the frontier).
        Assert.True(assistants[1].IsStreaming);
    }

    [Fact]
    public void IntraTurnFinalAfterTool_CreatesNewBubbleNotReconcile()
    {
        // Contract (matches HTML dashboard): when a final ChatMessage with
        // REFINED text arrives after a tool round-trip, the reducer must
        // create a NEW bubble for the post-tool segment — NOT reconcile it
        // into the pre-tool streaming preview. The reconcile-into-streaming
        // path must not cross non-Assistant entries; otherwise the
        // text₁ → tool → text₂ split visible in the HTML UI silently
        // collapses into a single bubble carrying only the post-tool text
        // (the bug that motivated PR #676).
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("List the files."));
        state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("Looking"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("..."));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("ls", "ls", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("a.txt\nb.txt", ToolCallId: "tc-1"));

        var updated = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("Found 2 files: a.txt and b.txt.",
                ReconcilePrevious: true, IsStreaming: false));

        var assistants = updated.Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToList();
        Assert.Equal(2, assistants.Count);
        Assert.Equal("Looking...", assistants[0].Text);
        Assert.Equal("Found 2 files: a.txt and b.txt.", assistants[1].Text);
        Assert.False(assistants[1].IsStreaming);
    }

    [Fact]
    public void DeltaAfterFinal_WithRedundantTail_DoesNotDuplicate()
    {
        // Repro for the in-bubble tail-duplication bug:
        // chat.message (replace=true, cumulative) commits the full sentence
        // into the bubble, then an agent.message.delta (replace=false)
        // arrives carrying just the tail of that sentence. Without overlap-
        // aware append the fast-path's `existing.Text + text` would produce
        // "...mounted here. D: is mounted here.".
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("Investigate."));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(
                "The WSL path didn't resolve. Let me check how D: is mounted here.",
                ReconcilePrevious: true,
                IsStreaming: true));
        // Gateway re-emits the tail as a delta — must be deduplicated.
        var updated = ChatTimelineReducer.Apply(state,
            new ChatMessageDeltaEvent(" D: is mounted here."));

        var assistant = Assert.Single(updated.Entries, e => e.Kind == ChatTimelineItemKind.Assistant);
        Assert.Equal(
            "The WSL path didn't resolve. Let me check how D: is mounted here.",
            assistant.Text);
    }

    [Fact]
    public void DeltaWithShortNaturalBoundary_DoesNotAccidentallyDedup()
    {
        // Negative guard: streaming token deltas often share 1-2 character
        // boundaries by coincidence ("Hel" + "lo " shares 'l'). The overlap
        // threshold must NOT collapse these — that would lose characters
        // from the bubble.
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("Continue."));
        state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("Hel"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("lo "));
        var updated = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("world"));

        var assistant = Assert.Single(updated.Entries, e => e.Kind == ChatTimelineItemKind.Assistant);
        Assert.Equal("Hello world", assistant.Text);
    }

    [Fact]
    public void ApplyTurnEnd_DemotesAbandonedStreamingAssistant()
    {
        // Every segment stops streaming; only the frontier remains eligible for a late final.
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("Do work."));
        state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("Hello"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("tool", "tool", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("done", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("World"));

        var updated = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        var assistants = updated.Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToList();
        Assert.Equal(2, assistants.Count);
        Assert.False(assistants[0].IsStreaming);
        Assert.False(assistants[1].IsStreaming);
        var repaired = ChatTimelineReducer.Apply(updated,
            new ChatMessageEvent("World complete", ReconcilePrevious: true));
        Assert.Equal(["Hello", "World complete"],
            repaired.Entries.Where(entry => entry.Kind == ChatTimelineItemKind.Assistant).Select(entry => entry.Text));
    }

    [Fact]
    public void IntraTurnFinalAfterThreeSegments_StripsAllPriorAssistantsFromCumulative()
    {
        // Regression for the live-app bug: when a turn produces 3+
        // assistant segments (A1 → Tool → A2 → Tool → A3), the gateway
        // emits cumulative-for-turn text containing A1+sep+A2+sep+A3.
        // The reducer must strip BOTH prior assistants (chronologically
        // A1 first, then A2) so the third bubble displays only A3.
        const string a1 = "Hmm — /mnt/d exists as a mount point but is empty.";
        const string a2 = "The WSL environment does not have Windows drives mounted.";
        const string a3 = "Here's what I've determined so far.";
        const string sep = "\n\n";

        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("Investigate the repo."));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(a1, ReconcilePrevious: true, IsStreaming: false));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("ls", "ls", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(a1 + sep + a2, ReconcilePrevious: true, IsStreaming: false));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("ls2", "ls2", ToolCallId: "tc-2"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("", ToolCallId: "tc-2"));
        var updated = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(a1 + sep + a2 + sep + a3,
                ReconcilePrevious: true, IsStreaming: false));

        var assistants = updated.Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToList();
        Assert.Equal(3, assistants.Count);
        Assert.Equal(a1, assistants[0].Text);
        Assert.Equal(a2, assistants[1].Text);
        Assert.Equal(a3, assistants[2].Text);
    }

    [Fact]
    public void IntraTurnLateReconcile_AfterTurnEnd_DoesNotPrependPriorSegments()
    {
        // Regression for the live-app duplicate-bubble bug whose smoking
        // gun was a final UpsertA call with aid=null (cleared by
        // ApplyTurnEnd) that bypassed the fast-path strip and fell into
        // the scan-back reconcile. With reconcilePrevious=true and the
        // last assistant still eligible for reconciliation, the raw
        // cumulative text (A1 + A2 + A3) was being written verbatim
        // into A3 — visible to users as A3 mutating, AFTER initially
        // rendering correctly, to repeat all prior segments.
        // The scan-back reconcile must now apply
        // StripCumulativeTurnPrefix on the merge target so the bubble
        // retains only its segment tail.
        const string a1 = "I'll check the mount layout first.";
        const string a2 = "The /mnt/d entry exists but is empty.";
        const string a3 = "Here's a summary of what I found about the workspace.";
        const string sep = "\n\n";

        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("Investigate."));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(a1, ReconcilePrevious: true, IsStreaming: false));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("ls", "ls", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(a1 + sep + a2, ReconcilePrevious: true, IsStreaming: false));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("ls2", "ls2", ToolCallId: "tc-2"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("", ToolCallId: "tc-2"));
        // A3 arrives as a streaming preview to model the live-app state
        // where the post-tool final hadn't yet flipped to IsStreaming=false.
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(a1 + sep + a2 + sep + a3,
                ReconcilePrevious: true, IsStreaming: true));
        // Turn ends. A3 stops streaming but remains eligible for late reconciliation.
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.Null(state.ActiveAssistantId);
        var preEnd = state.Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToList();
        Assert.Equal(3, preEnd.Count);
        Assert.Equal(a3, preEnd[2].Text);
        Assert.False(preEnd[2].IsStreaming);
        var a3IdBeforeReconcile = preEnd[2].Id;

        // A late cumulative chat.message arrives with reconcilePrevious=true
        // (the bug-producing event in the live repro). Before the fix
        // the scan-back reconcile branch overwrote A3 with the raw
        // cumulative; after the fix it strips the A1+A2 prefix first.
        var updated = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(a1 + sep + a2 + sep + a3,
                ReconcilePrevious: true, IsStreaming: false));

        var assistants = updated.Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToList();
        Assert.Equal(3, assistants.Count);
        Assert.Equal(a1, assistants[0].Text);
        Assert.Equal(a2, assistants[1].Text);
        Assert.Equal(a3, assistants[2].Text);
        Assert.False(assistants[2].IsStreaming);
        // Lock the test to the in-place scan-back-merge path: A3's id must
        // be unchanged, proving no new bubble was created. (If a future
        // refactor of ApplyTurnEnd.preserveIdx demotes A3.IsStreaming the
        // scan-back merge would fail shouldMerge and fall through to the
        // new-bubble path → strip-to-empty → no-op guard, which would still
        // produce 3 assistants with the right text but a *different* code
        // path than the in-place reconcile merge this test targets.
        // The id assertion makes the path explicit.)
        Assert.Equal(a3IdBeforeReconcile, assistants[2].Id);
    }

    [Fact]
    public void IntraTurnLateReconcile_RegressionCumulative_DoesNotBlankCandidate()
    {
        // Defensive regression: on a gateway regression / duplicate
        // cumulative frame that's fully consumed by OTHER priors in
        // the turn (i.e. carries no new content for the streaming
        // candidate), the scan-back reconcile merge path used to
        // overwrite the candidate's text with the empty string
        // returned by StripCumulativeTurnPrefix. The guard mirrors
        // the symmetric no-op on the new-bubble path and leaves the
        // candidate's text intact.
        const string a1 = "Investigating the workspace layout in detail now.";
        const string a2Tail = "Here's the partial finding so far for A2.";

        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("Look at the repo."));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(a1, ReconcilePrevious: true, IsStreaming: false));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("ls", "ls", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("", ToolCallId: "tc-1"));
        // A2 arrives as a streaming preview carrying its OWN tail (the
        // strip already peeled A1 when it was created via the new-bubble
        // path). It is the timeline tail, so scan-back-reconcile is the
        // path under test.
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(a1 + "\n\n" + a2Tail, ReconcilePrevious: true, IsStreaming: true));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        var preEnd = state.Entries.Where(e => e.Kind == ChatTimelineItemKind.Assistant).ToList();
        Assert.Equal(2, preEnd.Count);
        Assert.Equal(a2Tail, preEnd[1].Text);
        Assert.False(preEnd[1].IsStreaming);
        var a2Id = preEnd[1].Id;

        // Gateway re-emits a stale cumulative frame containing ONLY A1's
        // content (no A2 tail). Without the guard, strip(excludeIndex=A2)
        // would peel A1 fully → mergedText="" → A2.Text would be blanked.
        var updated = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(a1, ReconcilePrevious: true, IsStreaming: false));

        var assistants = updated.Entries.Where(e => e.Kind == ChatTimelineItemKind.Assistant).ToList();
        Assert.Equal(2, assistants.Count);
        Assert.Equal(a1, assistants[0].Text);
        // The candidate must NOT have been blanked.
        Assert.Equal(a2Tail, assistants[1].Text);
        Assert.Equal(a2Id, assistants[1].Id);
    }

    [Fact]
    public void IntraTurnFastPath_RegressionCumulative_DoesNotBlankActiveBubble()
    {
        // The active assistant is still the timeline tail, so the replace
        // takes the fast path. A stale cumulative frame that contains only
        // the earlier bubble strips to empty. That must not wipe the tail.
        const string a1 = "Investigating the workspace layout in detail now.";
        const string a2Tail = "Here's the partial finding so far for A2.";
        const string a2Next = "Here's the partial finding so far for A2. More arrived.";

        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("Look at the repo."));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(a1, ReconcilePrevious: true, IsStreaming: false));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("ls", "ls", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(a1 + "\n\n" + a2Tail, ReconcilePrevious: true, IsStreaming: true));

        var before = state.Entries.Where(e => e.Kind == ChatTimelineItemKind.Assistant).ToList();
        Assert.Equal(2, before.Count);
        Assert.Equal(a2Tail, before[1].Text);
        var a2Id = before[1].Id;
        Assert.Equal(a2Id, state.ActiveAssistantId);

        var stale = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(a1, ReconcilePrevious: true, IsStreaming: true));
        var afterStale = stale.Entries.Where(e => e.Kind == ChatTimelineItemKind.Assistant).ToList();
        Assert.Equal(2, afterStale.Count);
        Assert.Equal(a1, afterStale[0].Text);
        Assert.Equal(a2Tail, afterStale[1].Text);
        Assert.Equal(a2Id, afterStale[1].Id);

        var continued = ChatTimelineReducer.Apply(stale,
            new ChatMessageEvent(a1 + "\n\n" + a2Next, ReconcilePrevious: true, IsStreaming: true));
        var afterContinue = continued.Entries.Where(e => e.Kind == ChatTimelineItemKind.Assistant).ToList();
        Assert.Equal(a2Next, afterContinue[1].Text);
        Assert.Equal(a2Id, afterContinue[1].Id);
    }

    [Fact]
    public void IndependentReply_KeepsASharedOpening()
    {
        const string earlier = "Checking.";
        const string reply = "Checking the gateway status now.";

        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("What is the gateway doing?"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(earlier, ReconcilePrevious: true, IsStreaming: false));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("status", "status", ToolCallId: "tc-status"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("", ToolCallId: "tc-status"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(reply, ReconcilePrevious: true, IsStreaming: false));

        var assistants = state.Entries.Where(e => e.Kind == ChatTimelineItemKind.Assistant).ToList();
        Assert.Equal(2, assistants.Count);
        Assert.Equal(earlier, assistants[0].Text);
        Assert.Equal(reply, assistants[1].Text);
    }

    [Fact]
    public void IndependentReply_KeepsASharedOpeningBeforeANewline()
    {
        const string earlier = "Checking.";
        const string reply = "Checking\nThe gateway status now.";

        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("What is the gateway doing?"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(earlier, ReconcilePrevious: true, IsStreaming: false));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("status", "status", ToolCallId: "tc-status"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("", ToolCallId: "tc-status"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(reply, ReconcilePrevious: true, IsStreaming: false));

        var assistants = state.Entries.Where(e => e.Kind == ChatTimelineItemKind.Assistant).ToList();
        Assert.Equal(2, assistants.Count);
        Assert.Equal(earlier, assistants[0].Text);
        Assert.Equal(reply, assistants[1].Text);
    }

    [Fact]
    public void IndependentReply_KeepsASharedOpeningWhileStreaming()
    {
        const string earlier = "Checking.";
        const string reply = "Checking the gateway status now.";

        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("What is the gateway doing?"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(earlier, ReconcilePrevious: true, IsStreaming: false));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("status", "status", ToolCallId: "tc-status"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("", ToolCallId: "tc-status"));
        // The first partial frame creates the bubble; later frames replace it in place.
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("Checking the", ReconcilePrevious: true, IsStreaming: true));
        var partial = state.Entries.Where(e => e.Kind == ChatTimelineItemKind.Assistant).ToList();
        Assert.Equal(2, partial.Count);
        Assert.Equal("Checking the", partial[1].Text);
        Assert.Equal(partial[1].Id, state.ActiveAssistantId);

        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("Checking the gateway", ReconcilePrevious: true, IsStreaming: true));
        var growing = state.Entries.Where(e => e.Kind == ChatTimelineItemKind.Assistant).ToList();
        Assert.Equal(2, growing.Count);
        Assert.Equal("Checking the gateway", growing[1].Text);
        Assert.Equal(partial[1].Id, growing[1].Id);
        Assert.True(growing[1].IsStreaming);

        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(reply, ReconcilePrevious: true, IsStreaming: false));

        var assistants = state.Entries.Where(e => e.Kind == ChatTimelineItemKind.Assistant).ToList();
        Assert.Equal(2, assistants.Count);
        Assert.Equal(earlier, assistants[0].Text);
        Assert.Equal(reply, assistants[1].Text);
        Assert.Equal(partial[1].Id, assistants[1].Id);
        Assert.False(assistants[1].IsStreaming);
    }

    [Fact]
    public void IndependentReply_KeepsASharedOpeningWhenReconciledAfterTurnEnd()
    {
        const string earlier = "Checking.";
        const string reply = "Checking the gateway status now.";

        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("What is the gateway doing?"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(earlier, ReconcilePrevious: true, IsStreaming: false));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("status", "status", ToolCallId: "tc-status"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("", ToolCallId: "tc-status"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("Checking the gateway", ReconcilePrevious: true, IsStreaming: true));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        Assert.Null(state.ActiveAssistantId);
        var beforeFinal = state.Entries.Where(e => e.Kind == ChatTimelineItemKind.Assistant).ToList();
        Assert.Equal(2, beforeFinal.Count);
        Assert.Equal("Checking the gateway", beforeFinal[1].Text);

        // The late final goes through the scan-back reconcile, not the fast path.
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(reply, ReconcilePrevious: true, IsStreaming: false));

        var assistants = state.Entries.Where(e => e.Kind == ChatTimelineItemKind.Assistant).ToList();
        Assert.Equal(2, assistants.Count);
        Assert.Equal(earlier, assistants[0].Text);
        Assert.Equal(reply, assistants[1].Text);
        Assert.Equal(beforeFinal[1].Id, assistants[1].Id);
    }

    [Fact]
    public void IntraTurnFinalResend_AfterTools_IsTreatedAsNoop()
    {
        // Regression for the live-app duplicate-bubble bug: after a
        // multi-segment turn rendered as
        //   [User, A1, Tool, ToolOut, A2, Tool, ToolOut, A3]
        // the gateway sometimes re-emits the FINAL cumulative
        // chat.message a second time (same text as last time). The
        // scan-back byte-equal merge is intentionally blocked by the
        // !hasInterveningEntries gate (Tool entries follow A3),
        // so before this fix UpsertAssistant fell through to the
        // new-bubble path and created a duplicate A3 — visible to users
        // as the last bubble repeating word-for-word right below itself.
        // StripCumulativeTurnPrefix now peels every prior in the turn
        // including the last assistant; an empty result signals a
        // duplicate resend and UpsertAssistant must leave the timeline
        // unchanged.
        const string a1 = "Hmm — /mnt/d exists as a mount point but is empty.";
        const string a2 = "The WSL environment does not have Windows drives mounted.";
        const string a3 = "Here's what I've determined about the workspace layout.";
        const string sep = "\n\n";

        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("Investigate the repo."));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(a1, ReconcilePrevious: true, IsStreaming: false));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("ls", "ls", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(a1 + sep + a2, ReconcilePrevious: true, IsStreaming: false));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("ls2", "ls2", ToolCallId: "tc-2"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("", ToolCallId: "tc-2"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(a1 + sep + a2 + sep + a3,
                ReconcilePrevious: true, IsStreaming: false));
        // Now another tool runs and finishes — these append entries AFTER
        // A3, so any subsequent assistant event will be blocked from
        // merging into A3 by the !hasInterveningEntries gate.
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("ls3", "ls3", ToolCallId: "tc-3"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("", ToolCallId: "tc-3"));
        // The gateway re-emits the IDENTICAL final cumulative.
        var updated = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(a1 + sep + a2 + sep + a3,
                ReconcilePrevious: true, IsStreaming: false));

        var assistants = updated.Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToList();
        Assert.Equal(3, assistants.Count);
        Assert.Equal(a1, assistants[0].Text);
        Assert.Equal(a2, assistants[1].Text);
        Assert.Equal(a3, assistants[2].Text);
    }

    [Fact]
    public void ApplyTurnEnd_DemotesLastAssistantWhenToolFollowsIt()
    {
        // Regression for orphaned post-tool typing indicators: if a turn ends as
        // [Assistant(streaming), Tool] (no post-tool final arrived), the
        // last Assistant is NOT the timeline tail and the scan-back's
        // hasInterveningEntries gate will block any late-reconcile merge.
        // Preserving IsStreaming on that orphaned bubble would leave a
        // stranded typing indicator with no possible recovery.
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("Do work."));
        state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("Working..."));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("tool", "tool", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("done", ToolCallId: "tc-1"));

        var updated = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        var assistant = Assert.Single(updated.Entries, e => e.Kind == ChatTimelineItemKind.Assistant);
        Assert.False(assistant.IsStreaming);
    }

    [Fact]
    public void IntraTurnFinalAfterTool_PreservesLegitimateIndentation()
    {
        // Regression for indentation-eating strip: post-strip TrimStart must
        // NOT eat legitimate leading spaces/tabs — only the boundary
        // newline introduced by cumulative framing. A code-block bubble
        // starting with 4-space indentation must keep its indentation.
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("Show me a code block."));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(
                "First I'll explain the approach in detail here.",
                ReconcilePrevious: true,
                IsStreaming: false));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("tool", "tool", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("done", ToolCallId: "tc-1"));
        // Cumulative: prior text + boundary newline + indented code block.
        var updated = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(
                "First I'll explain the approach in detail here.\n    indented line one\n    indented line two",
                ReconcilePrevious: true,
                IsStreaming: false));

        var assistants = updated.Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToList();
        Assert.Equal(2, assistants.Count);
        Assert.Equal("    indented line one\n    indented line two", assistants[1].Text);
    }

    [Fact]
    public void IntraTurnFinalAfterTool_IdenticalShortReplies_DoNotCollapseAcrossTool()
    {
        // Regression for over-eager duplicate collapse: the byte-equal duplicate
        // safety net used to run unconditionally, which meant two
        // legitimately distinct assistant turns with identical short text
        // ("Done.", "OK.") would collapse back into one bubble across a
        // tool — reintroducing the symptom this PR fixes for the
        // exact-match case.
        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("Run twice."));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("Done.", ReconcilePrevious: true, IsStreaming: false));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("tool", "tool", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("ok", ToolCallId: "tc-1"));
        var updated = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("Done.", ReconcilePrevious: true, IsStreaming: false));

        var assistants = updated.Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToList();
        Assert.Equal(2, assistants.Count);
        Assert.Equal("Done.", assistants[0].Text);
        Assert.Equal("Done.", assistants[1].Text);
    }

    [Fact]
    public void IntraTurnFinalAfterTool_StripsCumulativePrefixFromPriorBubble()
    {
        // Regression: live ChatMessageEvent text is CUMULATIVE for the entire
        // turn (see OpenClawChatDataProvider.OnChatMessageReceived's comment
        // about block-streamed content). When a new bubble is created
        // post-tool due to the frontier-gate, naïvely persisting that
        // cumulative text would visibly duplicate the previous bubble's
        // content as a prefix on the second bubble. UpsertAssistant must
        // strip the prior assistant entry's text prefix (and the separating
        // whitespace the gateway inserts between blocks) so the new bubble
        // only shows its own segment.
        const string preamble = "Let me check the directory.";
        const string follow = "The directory is empty.";

        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("What's in the directory?"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(preamble, ReconcilePrevious: true, IsStreaming: false));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("ls", "ls", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("", ToolCallId: "tc-1"));

        // Gateway sends cumulative-for-turn text (preamble + separator + follow).
        var cumulative = preamble + "\n\n" + follow;
        var updated = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(cumulative, ReconcilePrevious: true, IsStreaming: false));

        var assistants = updated.Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToList();
        Assert.Equal(2, assistants.Count);
        Assert.Equal(preamble, assistants[0].Text);
        // The second bubble must contain ONLY the new segment, not the
        // duplicated preamble prefix.
        Assert.Equal(follow, assistants[1].Text);
    }

    [Fact]
    public void IntraTurnFinalAfterTool_StripsPrefixEvenWhenPriorBubbleMutatedByLateDelta()
    {
        // Regression: a late `agent.message.delta` append can mutate the
        // PRIOR assistant bubble's text AFTER we have transitioned to a new
        // bubble in the same turn. In that case the prior bubble's stored
        // text is no longer a clean prefix of the cumulative-for-turn text
        // sent by the gateway. UpsertAssistant must still strip the common
        // portion using longest-common-prefix so the new bubble does not
        // visibly duplicate the original prior content.
        const string originalPreamble = "Let me check the directory thoroughly first.";
        const string lateAppendTail = " extra duplicated tail content";
        const string follow = "The directory is empty.";

        var state = ChatTimelineReducer.Apply(
            ChatTimelineState.Initial(),
            new ChatUserMessageEvent("What's in the directory?"));
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(originalPreamble, ReconcilePrevious: true, IsStreaming: false));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("ls", "ls", ToolCallId: "tc-1"));
        state = ChatTimelineReducer.Apply(state,
            new ChatToolOutputEvent("", ToolCallId: "tc-1"));

        // Simulate the production symptom: bubble1's stored text has been
        // mutated to have a divergent tail (e.g. via a late append that
        // landed on it before the new turn segment was created). We mutate
        // the immutable state directly to focus this test on the LCP
        // behavior of UpsertAssistant.
        var bubble1Index = state.Entries.FindIndex(e =>
            e.Kind == ChatTimelineItemKind.Assistant);
        Assert.True(bubble1Index >= 0);
        var bubble1 = state.Entries[bubble1Index];
        state = state with
        {
            Entries = state.Entries.SetItem(bubble1Index,
                bubble1 with { Text = originalPreamble + lateAppendTail })
        };

        // Gateway then sends cumulative-for-turn text. Note this does NOT
        // include the late-appended tail because that came from a different
        // event stream — the cumulative reflects the original turn shape.
        var cumulative = originalPreamble + "\n\n" + follow;
        var updated = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent(cumulative, ReconcilePrevious: true, IsStreaming: false));

        var assistants = updated.Entries
            .Where(e => e.Kind == ChatTimelineItemKind.Assistant)
            .ToList();
        Assert.Equal(2, assistants.Count);
        // First bubble keeps its mutated text (the late-append issue is
        // out of scope for this fix).
        Assert.Equal(originalPreamble + lateAppendTail, assistants[0].Text);
        // Second bubble must not visibly duplicate the original preamble.
        Assert.Equal(follow, assistants[1].Text);
    }

    private sealed record UnknownTestEvent : ChatEvent;
}
