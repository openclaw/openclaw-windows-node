using System.Text.Json;
using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests;

public sealed class ChatStreamingParityTests
{
    [Fact]
    public void RequestUsage_SumsOnlyConfirmedYieldChainWithAnObservedRequestBoundary()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatUserMessageEvent("Inspect tests"), Start);
        var requestId = state.Entries[0].Id;
        state = ChatTimelineReducer.Apply(state, new ChatThinkingEvent("", "first"), Start);
        state = ChatTimelineReducer.Apply(state, new ChatRunUsageEvent("first", 100, 1));
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("Yield", "sessions_yield", ToolCallId: "yield", RunId: "first",
            HandoffInput: new("sessions_yield", false)));
        state = ChatTimelineReducer.Apply(state, new ChatToolOutputEvent("yielded", "yield", "first", new("sessions_yield", null)));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent(), Start.AddSeconds(5));
        state = ChatTimelineReducer.Apply(state, new ChatThinkingEvent("", "second"), Start.AddSeconds(10));
        state = ChatTimelineReducer.Apply(state, new ChatRunUsageEvent("second", 30, 1));
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("Read", "read", ToolCallId: "read", RunId: "second"));
        var metadata = new Dictionary<string, ChatEntryMetadata> { [requestId] = new(Start, null) };
        Assert.Equal(130, ChatRunProgressProjection.Project(state, metadata: metadata)!.OutputTokens);
        Assert.Equal(Start, ChatRunProgressProjection.Project(state, metadata: metadata)!.StartedAt);
        Assert.Equal(30, ChatRunProgressProjection.Project(state)!.OutputTokens);
        var systemBoundary = new ChatTimelineItem("system-boundary", ChatTimelineItemKind.Status,
            "A new system request", StartsTurn: true);
        var afterSystemBoundary = state with { Entries = state.Entries.Insert(state.Entries.Count - 1, systemBoundary) };
        Assert.Equal(30, ChatRunProgressProjection.Project(afterSystemBoundary, metadata: metadata)!.OutputTokens);
        var unavailableCurrent = ChatTimelineReducer.Apply(state, new ChatRunUsageEvent("second", null, 2));
        Assert.Equal(100, ChatRunProgressProjection.Project(unavailableCurrent, metadata: metadata)!.OutputTokens);
        var missingPrior = state with { ObservedRunUsage = state.ObservedRunUsage!.RemoveAll(item => item.RunId == "first") };
        Assert.Null(ChatRunProgressProjection.Project(missingPrior, metadata: metadata)!.OutputTokens);
        var foreign = new ChatTimelineItem("foreign", ChatTimelineItemKind.Assistant, "Independent progress",
            Presentation: new(RunId: "unexplained"));
        Assert.Equal(30, ChatRunProgressProjection.Project(state with { Entries = state.Entries.Add(foreign) }, metadata: metadata)!.OutputTokens);
    }

    [Fact]
    public void WorkingPhrase_UsesWebDelayAndCyclesDeterministicallyOnlyWithoutTokens()
    {
        var progress = new ChatRunProgressPresentation(Start, null, "Working", true, false, RunId: "run");
        Assert.Null(ChatRunProgressProjection.WorkingPhraseKey(progress, "session", Start.AddSeconds(29)));
        Assert.Equal("pearling", ChatRunProgressProjection.WorkingPhraseKey(progress, "session", Start.AddSeconds(30)));
        Assert.Equal("reefing", ChatRunProgressProjection.WorkingPhraseKey(progress, "session", Start.AddSeconds(75)));
        Assert.Null(ChatRunProgressProjection.WorkingPhraseKey(progress with { OutputTokens = 0 }, "session", Start.AddSeconds(75)));
    }

    [Fact]
    public void RequestUsage_RetentionIsBoundedAndDuplicateEventsDoNotCreateStateChanges()
    {
        var state = ChatTimelineState.Initial();
        for (var index = 0; index < 70; index++)
        {
            var run = "run-" + index;
            state = ChatTimelineReducer.Apply(state, new ChatThinkingEvent("", run));
            state = ChatTimelineReducer.Apply(state, new ChatRunUsageEvent(run, index, 1));
        }
        Assert.Equal(64, state.ObservedRunUsage!.Count);
        Assert.Same(state, ChatTimelineReducer.Apply(state, new ChatRunUsageEvent("run-69", 69, 1)));
        Assert.Same(state, ChatTimelineReducer.Apply(state, new ChatRunUsageEvent("foreign", 999, 99)));
    }

    [Theory]
    [InlineData("Working", false, false)]
    [InlineData("Thinking", false, false)]
    [InlineData("Responding", false, false)]
    [InlineData("Running exec", false, false)]
    [InlineData("Waiting for approval", true, true)]
    [InlineData("Retrying the model request", false, true)]
    [InlineData("Compacting context", false, false)]
    [InlineData("Waiting for your answer", true, false)]
    [InlineData("Waiting for subagents", true, false)]
    public void RunProgress_ClawReplacesOrdinaryStatusButKeepsExceptionalStatus(string label, bool waiting, bool expected)
    {
        var progress = new ChatRunProgressPresentation(Start, null, label, true, waiting);
        Assert.Equal(expected, ChatRunProgressProjection.ShowStatus(progress));
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(1, "1")]
    [InlineData(999, "999")]
    [InlineData(1000, "1k")]
    [InlineData(5371, "5.4k")]
    [InlineData(12345, "12.3k")]
    [InlineData(1000000, "1M")]
    [InlineData(1150, "1.1k")]
    [InlineData(5350, "5.3k")]
    [InlineData(999950, "1M")]
    [InlineData(1000000000, "1B")]
    public void RunProgress_UsesWebCompactTokenCounts(long tokens, string expected) =>
        Assert.Equal(expected, ChatRunProgressProjection.CompactTokens(tokens));

    [Theory]
    [InlineData("[[reply_to_current]]\nChecking.", "Checking.")]
    [InlineData("[[ audio_as_voice ]] **no_reply**", "")]
    [InlineData("** _ ` no_reply ` _ **", "")]
    [InlineData("Use `[[reply_to_current]]` literally.", "Use `[[reply_to_current]]` literally.")]
    [InlineData("```\n[[reply_to: example]]\n```", "```\n[[reply_to: example]]\n```")]
    [InlineData("    [[reply_to_current]]", "    [[reply_to_current]]")]
    public void Preamble_NormalizesOnlyPublicDeliveryText(string text, string expected)
    {
        var mapped = Assert.IsType<ChatPreambleEvent>(ChatEventMapper.Map(Event("item",
            JsonSerializer.Serialize(new { kind = "preamble", phase = "end", itemId = "p", progressText = text }))).Event);
        Assert.Equal(expected, mapped.Text);
    }

    [Fact]
    public void HistoryMergePreservesLiveTurnGeneration()
    {
        var prior = ChatTimelineReducer.AddLocalUser(
            ChatTimelineState.Initial() with { TurnGeneration = 4 },
            "Live prompt",
            "live-prompt");
        var plan = new ChatHistoryRebuildPlan(
            null,
            ChatTimelineState.Initial(),
            new Dictionary<string, ChatEntryMetadata>(),
            0);

        var (merged, _) = ChatHistoryState.MergeWithLiveEntries(
            plan,
            prior,
            new Dictionary<string, ChatEntryMetadata>(),
            Start,
            authoritative: true);

        Assert.Equal(5, merged.TurnGeneration);
    }

    [Theory]
    [InlineData("r", 1)]
    [InlineData("other", 2)]
    public void Preamble_HistoryUsesRunAndItemIdentityNotTextOrTiming(string savedRun, int expectedCount)
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatThinkingEvent("", "r"));
        state = ChatTimelineReducer.Apply(state, new ChatPreambleEvent("r", "p", "Live progress", 3, true));
        var live = Assert.Single(state.Entries);
        var saved = live with { Id = "saved", Text = "Durable progress",
            Presentation = new(Phase: "commentary", RunId: savedRun, MessageId: "m", StreamItemId: "p") };
        var plan = new ChatHistoryRebuildPlan(null, ChatTimelineState.Initial() with { Entries = [saved] },
            new Dictionary<string, ChatEntryMetadata> { ["saved"] = new(Start.AddHours(-1), null, GatewayMessageId: "m") }, 0);
        var (merged, _) = ChatHistoryState.MergeWithLiveEntries(plan, state,
            new Dictionary<string, ChatEntryMetadata> { [live.Id] = new(Start, null) }, Start, authoritative: true);
        Assert.Equal(expectedCount, merged.Entries.Count);
        Assert.Equal("Durable progress", merged.Entries[0].Text);
        merged = ChatTimelineReducer.Apply(merged, new ChatPreambleEvent("r", "p", "Older replay", 2, true));
        Assert.DoesNotContain(merged.Entries, entry => entry.Text == "Older replay");
    }

    [Fact]
    public void Preamble_UnkeyedEmptyEventFencesOlderReplayWithoutErasingAnotherItem()
    {
        ChatEvent Map(string text, int sequence) => ChatEventMapper.Map(Event("item",
            JsonSerializer.Serialize(new { kind = "preamble", phase = "end", progressText = text }), sequence)).Event!;
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), Map("First progress", 1));
        state = ChatTimelineReducer.Apply(state, Map("", 3));
        state = ChatTimelineReducer.Apply(state, Map("Stale progress", 2));
        Assert.Equal("First progress", Assert.Single(state.Entries).Text);
        state = ChatTimelineReducer.Apply(state, Map("Next progress", 4));
        state = ChatTimelineReducer.Apply(state, Map("Next progress", 4));
        Assert.Equal(["First progress", "Next progress"], state.Entries.Select(entry => entry.Text));
    }

    [Theory]
    [InlineData(1, true, false)]
    [InlineData(1, true, true)]
    [InlineData(1, false, false)]
    [InlineData(1, false, true)]
    [InlineData(2, true, false)]
    [InlineData(2, true, true)]
    [InlineData(2, false, false)]
    [InlineData(2, false, true)]
    public void Preamble_HistoryPreservesProgressOrderAcrossToolsAndNewerTurns(
        int progressCount, bool followingTool, bool newerTurn)
    {
        var state = ChatTimelineReducer.AddLocalUser(ChatTimelineState.Initial(), "Question", "q");
        var user = Assert.Single(state.Entries);
        var startTool = new ChatToolStartEvent("Read", "read", ToolCallId: "t", RunId: "r");
        if (!followingTool)
            state = ChatTimelineReducer.Apply(state, startTool);
        for (var index = 1; index <= progressCount; index++)
            state = ChatTimelineReducer.Apply(state, new ChatPreambleEvent("r", $"p{index}", $"Progress {index}", index, true));
        if (followingTool)
            state = ChatTimelineReducer.Apply(state, startTool);
        var tool = Assert.Single(state.Entries, entry => entry.Kind == ChatTimelineItemKind.ToolCall)
            with { Id = "saved-tool", ToolResult = ChatToolCallStatus.Success };
        var answer = new ChatTimelineItem("saved-answer", ChatTimelineItemKind.Assistant, "Answer",
            Presentation: new(RunId: "r", MessageId: "answer", Phase: "final_answer"));
        var saved = ChatTimelineState.Initial() with { Entries = [user with { Id = "saved-user" }, tool, answer] };
        var liveMetadata = new Dictionary<string, ChatEntryMetadata> { [user.Id] = new(Start, null, GatewayMessageId: "user") };
        var savedMetadata = new Dictionary<string, ChatEntryMetadata> { ["saved-user"] = liveMetadata[user.Id] };
        if (newerTurn)
        {
            state = ChatTimelineReducer.AddLocalUser(state, "Next question", "next");
            var next = state.Entries[^1];
            saved = saved with { Entries = saved.Entries.Add(next with { Id = "saved-next" }) };
            liveMetadata[next.Id] = new(Start, null, GatewayMessageId: "next");
            savedMetadata["saved-next"] = liveMetadata[next.Id];
        }
        var plan = new ChatHistoryRebuildPlan(null, saved, savedMetadata, 0);
        var (merged, _) = ChatHistoryState.MergeWithLiveEntries(plan, state,
            liveMetadata, Start, authoritative: true);
        var expected = new List<string> { "Question" };
        if (!followingTool)
            expected.Add("Read");
        expected.Add("Progress 1");
        if (progressCount == 2)
            expected.Add("Progress 2");
        if (followingTool)
            expected.Add("Read");
        expected.Add("Answer");
        if (newerTurn)
            expected.Add("Next question");
        Assert.Equal(expected, merged.Entries.Select(entry => entry.Text));
    }

    [Fact]
    public void Preamble_RemainsInCompletedWorkWhenTheAnswerStreamIsRetired()
    {
        var mapped = ChatEventMapper.Map(Event("item", """
            {"kind":"preamble","phase":"end","itemId":"p","progressText":"Checking the digit equation."}
            """, 3)).Event;
        Assert.NotNull(mapped);
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatThinkingEvent("", "r"));
        state = ChatTimelineReducer.Apply(state, mapped);
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Answer preview", IsStreaming: true,
            Presentation: new(RunId: "r")));
        state = ChatTimelineReducer.Apply(state, new ChatAssistantStreamRetireEvent("r"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("12, 24, 36, 48",
            Presentation: new(RunId: "r", MessageId: "answer", Phase: "final_answer")));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());

        var rows = ChatToolActivityPresentation.Project(state.Entries, "agent:a:dashboard:d", 0);
        Assert.Equal("Checking the digit equation.", Assert.Single(rows[0].Work!).Text);
        Assert.Equal("12, 24, 36, 48", rows[1].Entry!.Text);
        Assert.DoesNotContain(state.Entries, entry => entry.IsStreaming);
        Assert.DoesNotContain(state.Entries, entry => entry.Text == "Answer preview");
    }

    [Fact]
    public void Preamble_UsesSequenceAndRetirementWithoutExposingPartialDrafts()
    {
        ChatEvent Map(string phase, string text, int seq) => ChatEventMapper.Map(Event("item",
            JsonSerializer.Serialize(new { kind = "preamble", phase, itemId = "p", progressText = text }), seq)).Event!;
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatThinkingEvent("", "r"));
        state = ChatTimelineReducer.Apply(state, Map("start", "Checking", 1));
        Assert.Empty(state.Entries);
        state = ChatTimelineReducer.Apply(state, Map("end", "Checking the equation.", 3));
        var id = Assert.Single(state.Entries).Id;
        state = ChatTimelineReducer.Apply(state, Map("update", "Stale draft", 2));
        Assert.Equal("Checking the equation.", Assert.Single(state.Entries).Text);
        state = ChatTimelineReducer.Apply(state, Map("end", "Checking valid digits.", 4));
        Assert.Equal(id, Assert.Single(state.Entries).Id);
        state = ChatTimelineReducer.Apply(state, Map("update", "", 5));
        state = ChatTimelineReducer.Apply(state, Map("end", "Late old text", 4));
        Assert.Empty(state.Entries);
        Assert.True(state.TurnActive);
    }

    [Fact]
    public void Preamble_DurableItemReplacesLiveCopyAcrossToolsAndIgnoresLaterLiveEdits()
    {
        var mapped = ChatEventMapper.Map(Event("item", """
            {"kind":"preamble","phase":"end","itemId":"p","progressText":"Live progress"}
            """, 1)).Event;
        Assert.NotNull(mapped);
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatThinkingEvent("", "r"));
        state = ChatTimelineReducer.Apply(state, mapped);
        var id = Assert.Single(state.Entries).Id;
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("read", "read", ToolCallId: "t", RunId: "r"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Saved progress",
            Presentation: new(Phase: "commentary", RunId: "r", MessageId: "m",
                BlockId: "content:0", StreamItemId: "p"), IsContentPart: true, ActivatesTurn: false));
        state = ChatTimelineReducer.Apply(state, ChatEventMapper.Map(Event("item", """
            {"kind":"preamble","phase":"end","itemId":"p","progressText":"Obsolete live progress"}
            """, 2)).Event!);
        state = ChatTimelineReducer.Apply(state, new ChatAssistantStreamRetireEvent("r"));

        var saved = Assert.Single(state.Entries, entry => entry.Kind == ChatTimelineItemKind.Assistant);
        Assert.Equal(id, saved.Id);
        Assert.Equal("Saved progress", saved.Text);
        Assert.Equal("m", saved.Presentation!.MessageId);
    }

    [Fact]
    public void InputPreparation_UpdatesOneCorrelatedRowAndStopsAtTerminal()
    {
        ChatEvent Map(string data, int seq) => ChatEventMapper.Map(Event("tool", data, seq)).Event!;
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), Map("""
            {"phase":"input_delta","name":"edit","toolCallId":"c","diff":{"added":3,"removed":1},
             "inputDelta":"{\"password\":\"DO NOT RENDER"}
            """, 1));
        var id = Assert.Single(state.Entries).Id;
        Assert.True(state.Entries[0].ToolInputPreparing);
        Assert.Equal(new ChatToolDiffStat(3, 1), state.Entries[0].ToolLiveDiff);
        Assert.DoesNotContain("DO NOT RENDER", state.Entries[0].ToString());
        state = ChatTimelineReducer.Apply(state, Map("""
            {"phase":"review","name":"edit","toolCallId":"c",
             "review":{"id":"g","label":"Guardian","status":"in_progress"}}
            """, 2));
        Assert.True(state.Entries[0].ToolInputPreparing);
        state = ChatTimelineReducer.Apply(state, Map("""
            {"phase":"start","name":"edit","toolCallId":"c","args":{"path":"file.cs"}}
            """, 3));
        Assert.Equal(id, Assert.Single(state.Entries).Id);
        Assert.False(state.Entries[0].ToolInputPreparing);
        state = ChatTimelineReducer.Apply(state, Map("""
            {"phase":"result","toolCallId":"c","result":"Saved"}
            """, 4));
        Assert.Null(state.Entries[0].ToolLiveDiff);
        var terminal = state;
        state = ChatTimelineReducer.Apply(state, Map("""
            {"phase":"input_delta","name":"edit","toolCallId":"c","diff":{"added":99,"removed":99}}
            """, 5));
        Assert.Same(terminal, state);
    }

    [Theory]
    [InlineData("""{"added":"3","removed":1}""")]
    [InlineData("""{"added":-1,"removed":1}""")]
    [InlineData("""{"added":1.5,"removed":1}""")]
    public void InputPreparation_MalformedCountsDoNotThrowOrInventDiff(string diff)
    {
        var mapped = Assert.IsType<ChatToolStartEvent>(ChatEventMapper.Map(Event("tool",
            """{"phase":"input_delta","name":"edit","toolCallId":"c","diff":""" + diff + "}")).Event);
        Assert.Null(mapped.Feedback!.Diff);
    }

    [Fact]
    public void Review_SequenceAndRunFencesPreserveDenialWithoutGrantingPermission()
    {
        ChatEvent Review(string status, int seq) => ChatEventMapper.Map(Event("tool", $$$"""
            {"phase":"review","name":"exec","toolCallId":"c",
             "review":{"id":"g","label":"Guardian","status":"{{{status}}}","rationale":"Supplied reason"}}
            """, seq)).Event!;
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), Review("denied", 5));
        state = ChatTimelineReducer.Apply(state, Review("in_progress", 4));
        state = ChatTimelineReducer.Apply(state, Review("approved", 6));
        Assert.Equal("denied", Assert.Single(state.Entries[0].ToolReviews!).Status);
        Assert.Null(state.PendingPermission);
        Assert.Null(ChatEventMapper.Map(Event("tool", """
            {"phase":"review","toolCallId":"c","review":{"id":"g","label":"G","status":"inProgress"}}
            """)).Event);
        Assert.Null(ChatEventMapper.Map(Event("codex_app_server.guardian", """
            {"phase":"started","status":"inProgress","targetItemId":"c"}
            """)).Event);
        Assert.IsType<ChatStatusEvent>(ChatEventMapper.Map(Event("codex_app_server.guardian", """
            {"phase":"strict_review_required","message":"Review before continuing"}
            """)).Event);
    }

    [Fact]
    public void ExplicitChildWaitRemainsVisibleAfterParentStopsWorking()
    {
        var state = ChatTimelineState.Initial();
        var progress = ChatRunProgressProjection.Project(state, awaitingSubagents: true)!;
        Assert.True(progress.Waiting);
        Assert.False(progress.Active);
        Assert.Equal("Waiting for subagents", progress.Label);
        Assert.NotEqual(
            ChatWorkingClawMotion.At(0, progress.IsInProgress, reducedMotion: false),
            ChatWorkingClawMotion.At(.24, progress.IsInProgress, reducedMotion: false));
        Assert.Null(ChatRunProgressProjection.Project(state));
    }

    [Fact]
    public void ChildWaitKeepsElapsedSeparateFromAggregatedParentRequestUsage()
    {
        var ended = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
        var requested = ended.AddMinutes(-6);
        var state = ChatTimelineState.Initial() with
        {
            TurnStartedAt = ended.AddMinutes(-4),
            TurnEndedAt = ended,
            RunUsage = new("parent-run", 4729),
            ObservedRunUsage = [new("earlier-run", 100)],
            Entries =
            [
                new("request", ChatTimelineItemKind.User, "Inspect tests"),
                new("earlier-yield", ChatTimelineItemKind.ToolCall, "", ToolName: "sessions_yield",
                    ToolCallId: "earlier-yield", ToolRunId: "earlier-run", ToolResult: ChatToolCallStatus.Success,
                    HandoffInput: new("sessions_yield", false), HandoffReceipt: new("sessions_yield", null)),
            ],
        };
        var metadata = new Dictionary<string, ChatEntryMetadata> { ["request"] = new(requested, null) };

        var wait = new ChatSubagentWaitPresentation(
            "parent-run", ended.AddMinutes(-1).ToUnixTimeMilliseconds(), ended, []);
        var waiting = ChatRunProgressProjection.Project(
            state, awaitingSubagents: true, metadata: metadata, subagentWait: wait)!;

        Assert.Null(waiting.OutputTokens);
        Assert.Equal(ended, waiting.StartedAt);
        Assert.Equal("10m 0s", ChatRunProgressProjection.Elapsed(waiting.StartedAt, ended.AddMinutes(10)));
        var working = ChatRunProgressProjection.Project(state with { TurnActive = true, TurnEndedAt = null },
            awaitingSubagents: true, metadata: metadata)!;
        Assert.False(working.Waiting);
        Assert.Equal("Working", working.Label);
        Assert.Equal(4829, working.OutputTokens);
        Assert.Equal(requested, working.StartedAt);
        Assert.Equal("parent-run", working.RunId);
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("item")]
    public void ExecutionStartPreservesActivityFactsAlongsideHandoffTiming(string stream)
    {
        var start = Assert.IsType<ChatToolStartEvent>(ChatEventMapper.Map(Event(stream, """
            {"kind":"tool","phase":"start","itemId":"yield","toolCallId":"yield","name":"sessions_yield",
             "title":"Wait for child","status":"running","hideFromChannelProgress":true,"args":{}}
            """)).Event);

        Assert.True(start.IsExecutionStart);
        Assert.Equal(100000, start.ProducerStartedAtMs);
        Assert.Equal("Wait for child", start.ActivityFacts?.Title);
        Assert.True(start.ActivityFacts?.HideFromChannelProgress);
    }

    [Fact]
    public void StatusSwapContinuesOnlyWhileAnEarlierSwapIsMoving()
    {
        var now = Environment.TickCount64;
        // The first phase change after mount must animate, not continue a swap that never started.
        Assert.False(ChatRunProgressProjection.IsStatusSwapInFlight(null, now));
        Assert.True(ChatRunProgressProjection.IsStatusSwapInFlight(now - 100, now));
        Assert.False(ChatRunProgressProjection.IsStatusSwapInFlight(now - 220, now));
    }

    [Theory]
    [InlineData("""{"delta":"not cumulative","itemId":"i"}""")]
    [InlineData("""{"text":"missing identity"}""")]
    [InlineData("""{"phase":"persisted","itemId":"i","messageId":"m"}""")]
    public void ThinkingStream_RejectsMissingSourceFacts(string data) =>
        Assert.Null(ChatEventMapper.Map(Event("thinking", data)).Event);

    [Fact]
    public void ThinkingStream_CumulativeAndEmptyTailDoNotResurrectEarlierOccurrence()
    {
        var state = ChatTimelineState.Initial();
        foreach (var data in new[] {
            """{"itemId":"one","text":"First"}""", """{"itemId":"one","text":"First complete"}""",
            """{"itemId":"two","text":"Second"}""", """{"itemId":"two","text":""}""" })
            state = ChatTimelineReducer.Apply(state, ChatEventMapper.Map(Event("thinking", data)).Event!);
        Assert.Equal(["First complete", ""], state.ReasoningStream!.Items.Select(item => item.Text));
        Assert.Empty(state.Entries);
        Assert.Single(ChatReasoningPresentation.Project(state.Entries, state.ReasoningStream, true, true));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
        Assert.Null(state.ReasoningStream);
    }

    [Theory]
    [InlineData("r", "m", false, true)]
    [InlineData("other", "m", false, false)]
    [InlineData("r", "other", false, false)]
    [InlineData("r", "m", true, false)]
    public void ThinkingReceipt_OnlyExactNativePublicationHandsOffPreview(
        string savedRun, string savedMessage, bool imported, bool persisted)
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatReasoningStreamEvent("r", "i", "Thought", 1));
        state = ChatTimelineReducer.Apply(state, new ChatReasoningReceiptEvent("r", "i", "r", "m"));
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Answer",
            Presentation: new(RunId: savedRun, MessageId: savedMessage, SourceRole: "assistant", IsImported: imported)));
        state = ChatReasoningPresentation.Reconcile(state, null);
        Assert.Equal(persisted, state.ReasoningStream!.Items[0].Receipt!.Persisted);
        var on = ChatReasoningPresentation.Project(state.Entries, state.ReasoningStream, true, true);
        Assert.Equal(persisted ? 1 : 2, on.Count);
        var stream = ChatReasoningPresentation.Project(state.Entries, state.ReasoningStream, false, true);
        Assert.Equal(2, stream.Count);
        if (persisted)
        {
            Assert.Equal(["Thought", "Answer"], stream.Select(entry => entry.Text));
            Assert.Empty(ChatReasoningPresentation.Project([], state.ReasoningStream, true, true));
        }
        Assert.Single(ChatReasoningPresentation.Project(state.Entries, state.ReasoningStream, false, false));
    }

    [Fact]
    public void ThinkingReceipt_UnknownOccurrenceAndOpposingRunCannotAcknowledgeCurrentThought()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatReasoningStreamEvent("r", "i", "Thought", 1));
        state = ChatTimelineReducer.Apply(state, new ChatReasoningReceiptEvent("other", "i", "r", "m"));
        state = ChatTimelineReducer.Apply(state, new ChatReasoningReceiptEvent("r", "unknown", "r", "m"));
        Assert.Null(state.ReasoningStream!.Items[0].Receipt);
        state = ChatTimelineReducer.AddLocalUser(state, "Next", "nonce");
        Assert.Null(state.ReasoningStream);
    }

    [Fact]
    public void ThinkingHistoryPrepend_RemapsItsAnchorInsteadOfUsingARecycledLocalEntryId()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(),
            new ChatToolStartEvent("Current", "read", RunId: "r", ToolCallId: "current"));
        var original = Assert.Single(state.Entries);
        state = ChatTimelineReducer.Apply(state, new ChatReasoningStreamEvent("r", "i", "Thought", 1));
        state = ChatTimelineReducer.Apply(state, new ChatReasoningStreamEvent("r", "empty-tail", "", 2));
        var metadata = new ChatEntryMetadata(null, null, GatewayMessageId: "current-message");
        var rebuilt = ChatTimelineState.Initial() with
        {
            Entries = [original with { Text = "Older", ToolCallId = "older" }, original with { Id = "saved-current" }],
        };
        var plan = new ChatHistoryRebuildPlan(null, rebuilt,
            new Dictionary<string, ChatEntryMetadata> { ["saved-current"] = metadata }, 0);
        var (merged, _) = ChatHistoryState.MergeWithLiveEntries(plan, state,
            new Dictionary<string, ChatEntryMetadata> { [original.Id] = metadata }, Start, authoritative: true);
        Assert.Equal("saved-current", merged.ReasoningStream!.Items[0].AfterEntryId);
        var rows = ChatReasoningPresentation.Project(merged.Entries, merged.ReasoningStream, true, true);
        Assert.Equal(["Older", "Current", "Thought"], rows.Select(entry => entry.Text));
    }

    [Fact]
    public void HandoffReceipt_LiveMappingRetainsOnlyPublicFactsBeforeTruncation()
    {
        var start = ChatEventMapper.Map(Event("tool", """
            {"phase":"start","name":"sessions_yield","toolCallId":"yield",
             "args":{"waitFor":"message","context":"private continuation"}}
            """)).Event!;
        var result = ChatEventMapper.Map(Event("tool", """
            {"phase":"result","name":"sessions_yield","toolCallId":"yield",
             "result":{"details":{"status":"yielded","acknowledgment":"Waiting for results"}}}
            """)).Event!;
        var state = ChatTimelineReducer.Apply(ChatTimelineReducer.Apply(ChatTimelineState.Initial(), start), result);
        var entry = Assert.Single(state.Entries);
        Assert.Equal("Waiting for results", entry.ConfirmedHandoff!.Acknowledgment);
        Assert.Null(entry.ToolArgs);
        var projected = ChatToolActivityPresentation.Project(state.Entries, "agent:a:dashboard:d", 0);
        Assert.Equal("Waiting for results", Assert.Single(projected).Entry!.Text);
    }

    [Fact]
    public void HandoffHistoryMergePreservesLiveProducerProvenanceOnExactCallRunMatch()
    {
        var liveEntry = new ChatTimelineItem("live-yield", ChatTimelineItemKind.ToolCall, "",
            ToolName: "sessions_yield", ToolCallId: "yield", ToolRunId: "run",
            ToolResult: ChatToolCallStatus.Success, HandoffInput: new("sessions_yield", false),
            HandoffReceipt: new("sessions_yield", "Waiting"));
        var live = ChatTimelineState.Initial() with { Entries = [liveEntry] };
        var savedEntry = liveEntry with { Id = "saved-yield", ToolResult = ChatToolCallStatus.Interrupted };
        var historyMetadata = new ChatEntryMetadata(Start.AddMinutes(-1), null)
        {
            HandoffStartTimestampMs = 100_000,
        };
        var liveMetadata = new ChatEntryMetadata(Start, null)
        {
            HandoffStartTimestampMs = 123_456,
            HandoffStartFromProducer = true,
        };
        var plan = new ChatHistoryRebuildPlan(null,
            ChatTimelineState.Initial() with { Entries = [savedEntry] },
            new Dictionary<string, ChatEntryMetadata> { ["saved-yield"] = historyMetadata }, 0);

        var (merged, metadata) = ChatHistoryState.MergeWithLiveEntries(plan, live,
            new Dictionary<string, ChatEntryMetadata> { [liveEntry.Id] = liveMetadata },
            Start, authoritative: true);

        Assert.Equal("saved-yield", Assert.Single(merged.Entries).Id);
        Assert.Equal(123_456, metadata["saved-yield"].HandoffStartTimestampMs);
        Assert.True(metadata["saved-yield"].HandoffStartFromProducer);
        Assert.Equal(historyMetadata.Timestamp, metadata["saved-yield"].Timestamp);
    }

    [Theory]
    [InlineData("msg-2", 2, 2)]
    [InlineData("msg-2", null, 2)]
    [InlineData(null, 2, 2)]
    [InlineData(null, null, 1)]
    public void HistoryMergeKeepsRepeatedMessageOnlyWhenItsIdentityDiffers(
        string? liveMessageId, int? liveSequence, int expectedCount)
    {
        var liveEntry = new ChatTimelineItem("live-ok", ChatTimelineItemKind.User, "ok");
        var live = ChatTimelineState.Initial() with { Entries = [liveEntry] };
        var plan = new ChatHistoryRebuildPlan(null,
            ChatTimelineState.Initial() with
            {
                Entries = [new ChatTimelineItem("saved-ok", ChatTimelineItemKind.User, "ok")],
            },
            new Dictionary<string, ChatEntryMetadata>
            {
                ["saved-ok"] = new(Start, null, GatewayMessageId: "msg-1", OpenClawSeq: 1),
            }, 1);

        var (merged, metadata) = ChatHistoryState.MergeWithLiveEntries(plan, live,
            new Dictionary<string, ChatEntryMetadata>
            {
                [liveEntry.Id] = new(Start.AddSeconds(1), null,
                    GatewayMessageId: liveMessageId, OpenClawSeq: liveSequence),
            },
            Start, authoritative: false);

        Assert.Equal(expectedCount, merged.Entries.Count);
        Assert.Equal("saved-ok", merged.Entries[0].Id);
        if (liveMessageId is not null)
            Assert.Contains(metadata.Values, value => value.GatewayMessageId == liveMessageId);
    }

    [Theory]
    [InlineData("msg-2", 2, 2)]
    [InlineData("msg-2", null, 2)]
    [InlineData(null, 2, 2)]
    [InlineData(null, null, 1)]
    [InlineData("msg-1", 2, 1)]
    public void OlderPageKeepsRepeatedMessageOnlyWhenItsIdentityDiffers(
        string? olderMessageId, int? olderSequence, int expectedCount)
    {
        var visible = new ChatTimelineItem("live-ok", ChatTimelineItemKind.User, "ok");
        var older = new ChatTimelineItem("older-ok", ChatTimelineItemKind.User, "ok");
        var plan = new ChatHistoryRebuildPlan(null,
            ChatTimelineState.Initial() with { Entries = [older] },
            new Dictionary<string, ChatEntryMetadata>
            {
                ["older-ok"] = new(Start, null, GatewayMessageId: olderMessageId, OpenClawSeq: olderSequence),
            }, 0);

        var (merged, metadata) = ChatHistoryState.PrependOlderPage(
            plan,
            ChatTimelineState.Initial() with { Entries = [visible] },
            new Dictionary<string, ChatEntryMetadata>
            {
                ["live-ok"] = new(Start, null, GatewayMessageId: "msg-1", OpenClawSeq: 1),
            });

        Assert.Equal(expectedCount, merged.Entries.Count);
        Assert.Equal("live-ok", merged.Entries[^1].Id);
        Assert.Equal("msg-1", metadata["live-ok"].GatewayMessageId);
        Assert.Equal(1, metadata["live-ok"].OpenClawSeq);
        if (expectedCount != 2)
            return;

        var olderId = merged.Entries[0].Id;
        Assert.NotEqual("live-ok", olderId);
        Assert.Equal(olderMessageId, metadata[olderId].GatewayMessageId);
        Assert.Equal(olderSequence, metadata[olderId].OpenClawSeq);
    }

    // A streamed reply knows its transcript id only on its presentation, and its saved time differs. Same text from
    // another run or without an id, and another kind of part from the same message, are separate rows.
    [Theory]
    [InlineData(ChatTimelineItemKind.Assistant, "m-1", 1)]
    [InlineData(ChatTimelineItemKind.Assistant, "m-2", 2)]
    [InlineData(ChatTimelineItemKind.Assistant, null, 2)]
    [InlineData(ChatTimelineItemKind.ToolCall, "m-1", 2)]
    [InlineData(ChatTimelineItemKind.Assistant, "m-1", 2, "daily", 18)]
    [InlineData(ChatTimelineItemKind.Assistant, "m-1", 2, "rewritten", 17)]
    [InlineData(ChatTimelineItemKind.Assistant, "m-1", 2, null, 17)]
    public void OlderPageMatchesStreamedReplyOnlyByItsPresentedId(
        ChatTimelineItemKind olderKind, string? olderMessageId, int expectedCount,
        string? shownSource = "daily", long shownRawSeq = 17)
    {
        // A shown reply's saved place must match too; with no place on either side both rows stay.
        var streamed = new ChatTimelineItem("live-ok", ChatTimelineItemKind.Assistant, "ok",
            Presentation: new ChatMessagePresentation(RunId: "run-1", MessageId: "m-1",
                TranscriptPosition: shownSource is null ? null : new(shownSource, shownRawSeq)));
        var plan = new ChatHistoryRebuildPlan(null,
            ChatTimelineState.Initial() with { Entries = [new("older-ok", olderKind, "ok")] },
            new Dictionary<string, ChatEntryMetadata>
            {
                ["older-ok"] = new(Start.AddSeconds(-30), null, GatewayMessageId: olderMessageId)
                {
                    Presentation = new ChatMessagePresentation(TranscriptPosition: new("daily", 17)),
                },
            }, 0);

        var (merged, _) = ChatHistoryState.PrependOlderPage(plan,
            ChatTimelineState.Initial() with { Entries = [streamed], NextId = 1 },
            new Dictionary<string, ChatEntryMetadata> { ["live-ok"] = new(Start, null) });

        Assert.Equal(expectedCount, merged.Entries.Count);
        Assert.Contains(merged.Entries, entry => entry.Id == "live-ok");
    }

    // The kept streamed reply stays where it is, and the page's copy still marks where the rest of the page belongs.
    [Theory]
    [InlineData("unpositioned neighbour", new[] { "Question", "Reply", "Unseen", "Latest" })]
    [InlineData("unpositioned question", new[] { "Question", "Reply", "Latest" })]
    [InlineData("two parts", new[] { "Question", "Reply", "More", "Latest" })]
    public void OlderPageKeepsStreamedReplyInPlaceAndAnchorsItsPage(string shape, string[] expected)
    {
        var reply = new ChatTimelineItem("live-reply", ChatTimelineItemKind.Assistant, "Reply");
        var more = new ChatTimelineItem("live-more", ChatTimelineItemKind.Assistant, "More");
        ChatTimelineItem[] fetched = shape switch
        {
            "unpositioned neighbour" => [reply with { Id = "h1" }, new("h2", ChatTimelineItemKind.Assistant, "Unseen")],
            "two parts" => [reply with { Id = "h1" }, more with { Id = "h3" }],
            _ => [reply with { Id = "h1" }],
        };
        var plan = new ChatHistoryRebuildPlan(null,
            ChatTimelineState.Initial() with { Entries = [.. fetched] },
            new Dictionary<string, ChatEntryMetadata>
            {
                ["h1"] = Positioned("m-1", "daily", 17),
                ["h2"] = new(Start, null, GatewayMessageId: "m-2"),
                ["h3"] = Positioned("m-1", "daily", 17),
            }, 0);
        ChatEntryMetadata Streamed() => new(Start.AddSeconds(30), null)
        {
            Presentation = new ChatMessagePresentation(MessageId: "m-1", TranscriptPosition: new("daily", 17)),
        };

        var (merged, _) = ChatHistoryState.PrependOlderPage(plan,
            ChatTimelineState.Initial() with
            {
                Entries = shape == "two parts"
                    ? [new("e1", ChatTimelineItemKind.User, "Question"), reply, more, new("e2", ChatTimelineItemKind.User, "Latest")]
                    : [new("e1", ChatTimelineItemKind.User, "Question"), reply, new("e2", ChatTimelineItemKind.User, "Latest")],
                NextId = 3,
            },
            new Dictionary<string, ChatEntryMetadata>
            {
                ["e1"] = shape == "unpositioned question"
                    ? new(Start, null, GatewayMessageId: "q-15") : Positioned("q-15", "daily", 15),
                ["live-reply"] = Streamed(),
                ["live-more"] = Streamed(),
                ["e2"] = Positioned("t-20", "daily", 20),
            });

        Assert.Equal(expected, merged.Entries.Select(entry => entry.Text));
    }

    private const string SavedAudio = "https://media.example/reply.mp3";

    // The Gateway merges saved speech into the reply's message after it streamed, so Load earlier can be first to
    // bring it. Live, the speech arrives as its own message after the reply, so only media the reply's turn already
    // shows, by the same reference or Gateway artifact, is left out. Another turn's copy, including one in a turn an
    // automation started, is a separate showing.
    [Theory]
    [InlineData("reply", null, null, null, null, new[] { "Question", "Reply", "", "Latest" })]
    [InlineData("reply", null, null, SavedAudio, null, new[] { "Question", "Reply", "Latest" })]
    [InlineData("reply", null, null, "https://media.example/other.mp3", null, new[] { "Question", "Reply", "", "Latest" })]
    [InlineData("reply", "artifact-1", "artifact-1", SavedAudio + "?signature=1", null, new[] { "Question", "Reply", "Latest" })]
    [InlineData("reply", "artifact-1", "artifact-2", SavedAudio, null, new[] { "Question", "Reply", "", "Latest" })]
    [InlineData("reply", "artifact-1", "artifact-1", SavedAudio + "?signature=1", "helper", new[] { "Question", "Reply", "", "Latest" })]
    [InlineData("speech", null, null, SavedAudio, null, new[] { "Question", "Reply", "Audio reply", "Latest" })]
    [InlineData("earlier turn", null, null, SavedAudio, null, new[] { "Earlier", "Audio reply", "Question", "Reply", "", "Latest" })]
    [InlineData("automation turn", null, null, SavedAudio, null, new[] { "Question", "Reply", "", "Automation", "Audio reply", "Latest" })]
    public void OlderPageAddsSavedMediaTheStreamedReplyDidNotShow(string shownOn,
        string? savedArtifact, string? shownArtifact, string? shownUrl, string? shownAgent, string[] expected)
    {
        var reply = new ChatTimelineItem("live-reply", ChatTimelineItemKind.Assistant, "Reply");
        var speech = new ChatTimelineItem("live-speech", ChatTimelineItemKind.Assistant, "Audio reply");
        var question = new ChatTimelineItem("e1", ChatTimelineItemKind.User, "Question");
        var latest = new ChatTimelineItem("e2", ChatTimelineItemKind.User, "Latest");
        var plan = new ChatHistoryRebuildPlan(null,
            ChatTimelineState.Initial() with
            {
                Entries = [reply with { Id = "h1" }, new("h2", ChatTimelineItemKind.Assistant, "")],
            },
            new Dictionary<string, ChatEntryMetadata>
            {
                ["h1"] = Positioned("m-1", "daily", 17),
                ["h2"] = Positioned("m-1", "daily", 17) with { AssistantContent = Audio(savedArtifact, SavedAudio, null) },
            }, 0);
        var shown = Audio(shownArtifact, shownUrl, shownAgent);
        ChatTimelineItem[] loaded = shownOn switch
        {
            "speech" => [question, reply, speech, latest],
            "automation turn" =>
                [question, reply, new("live-automation", ChatTimelineItemKind.Status, "Automation", StartsTurn: true), speech, latest],
            "earlier turn" => [new("e0", ChatTimelineItemKind.User, "Earlier"), speech, question, reply, latest],
            _ => [question, reply, latest],
        };

        var (merged, metadata) = ChatHistoryState.PrependOlderPage(plan,
            ChatTimelineState.Initial() with { Entries = [.. loaded], NextId = 3 },
            new Dictionary<string, ChatEntryMetadata>
            {
                ["e0"] = Positioned("q-5", "daily", 5),
                ["e1"] = Positioned("q-15", "daily", 15),
                ["live-reply"] = new(Start.AddSeconds(30), null, AssistantContent: shownOn == "reply" ? shown : null)
                {
                    Presentation = new ChatMessagePresentation(MessageId: "m-1", TranscriptPosition: new("daily", 17)),
                },
                ["live-speech"] = Positioned("s-1", "daily", shownOn switch { "speech" => 18, "automation turn" => 19, _ => 6 })
                    with { AssistantContent = shown },
                ["live-automation"] = Positioned("a-1", "daily", 18),
                ["e2"] = Positioned("t-20", "daily", 20),
            });

        Assert.Equal(expected, merged.Entries.Select(entry => entry.Text));
        Assert.Equal((shown is null ? 0 : 1) + expected.Count(text => text.Length == 0),
            merged.Entries.Sum(entry => metadata.GetValueOrDefault(entry.Id)?.AssistantContent?.Media.Count ?? 0));
    }

    // Saved speech can add a caption to the reply's message. A caption is an input_text block between the reply's own
    // text and the speech audio, so the reply's saved text is matched by its id and place and never compared with
    // what streamed. The caption is left out only when a row of the turn showing the same audio shows it as a line,
    // even when the reply streamed with the same words and the time it was saved.
    [Theory]
    [InlineData("same", "caption", null, false, new[] { "Question", "same", "caption", "", "Latest" })]
    [InlineData("same", "caption", "caption", true, new[] { "Question", "same", "caption", "Latest" })]
    [InlineData("same", "caption", "Audio reply\ncaption", true, new[] { "Question", "same", "Audio reply\ncaption", "Latest" })]
    [InlineData("same", "caption", "Audio reply", true, new[] { "Question", "same", "caption", "Audio reply", "Latest" })]
    [InlineData("same", "caption", "caption", false, new[] { "Question", "same", "caption", "", "caption", "Latest" })]
    [InlineData("same", "same", null, false, new[] { "Question", "same", "same", "", "Latest" })]
    [InlineData("same", "same", null, false, new[] { "Question", "same", "same", "", "Latest" }, true)]
    [InlineData("same", "same", "same", true, new[] { "Question", "same", "same", "Latest" }, true)]
    [InlineData("sa\n...(truncated)...", null, null, false, new[] { "Question", "same", "", "Latest" })]
    public void OlderPageAddsSavedCaptionTheStreamedReplyDidNotShow(
        string savedReply, string? savedCaption, string? shownText, bool shownAudio, string[] expected,
        bool streamedAtSavedTime = false)
    {
        var question = new ChatTimelineItem("e1", ChatTimelineItemKind.User, "Question");
        var reply = new ChatTimelineItem("live-reply", ChatTimelineItemKind.Assistant, "same");
        var latest = new ChatTimelineItem("e2", ChatTimelineItemKind.User, "Latest");
        ChatTimelineItem[] fetched = savedCaption is null
            ? [new("h1", ChatTimelineItemKind.Assistant, savedReply), new("h3", ChatTimelineItemKind.Assistant, "")]
            : [new("h1", ChatTimelineItemKind.Assistant, savedReply), new("h2", ChatTimelineItemKind.Assistant, savedCaption),
                new("h3", ChatTimelineItemKind.Assistant, "")];
        var plan = new ChatHistoryRebuildPlan(null,
            ChatTimelineState.Initial() with { Entries = [.. fetched] },
            new Dictionary<string, ChatEntryMetadata>
            {
                ["h1"] = Positioned("m-1", "daily", 17),
                ["h2"] = Positioned("m-1", "daily", 17) with { IsSpeechCaption = true },
                ["h3"] = Positioned("m-1", "daily", 17) with { AssistantContent = Audio(null, SavedAudio, null) },
            }, 0);

        var (merged, metadata) = ChatHistoryState.PrependOlderPage(plan,
            ChatTimelineState.Initial() with
            {
                Entries = shownText is null
                    ? [question, reply, latest]
                    : [question, reply, new("live-shown", ChatTimelineItemKind.Assistant, shownText), latest],
                NextId = 3,
            },
            new Dictionary<string, ChatEntryMetadata>
            {
                ["e1"] = Positioned("q-15", "daily", 15),
                ["live-reply"] = new(streamedAtSavedTime ? Start : Start.AddSeconds(30), null)
                {
                    Presentation = new ChatMessagePresentation(MessageId: "m-1", TranscriptPosition: new("daily", 17)),
                },
                ["live-shown"] = Positioned(shownAudio ? "s-1" : "o-1", "daily", 18)
                    with { AssistantContent = shownAudio ? Audio(null, SavedAudio, null) : null },
                ["e2"] = Positioned("t-20", "daily", 20),
            });
        // The page's rows are known now, so loading it again adds nothing.
        var (again, againMetadata) = ChatHistoryState.PrependOlderPage(plan, merged, metadata);

        Assert.Equal(expected, merged.Entries.Select(entry => entry.Text));
        Assert.Equal(expected, again.Entries.Select(entry => entry.Text));
        Assert.Equal(1, again.Entries.Sum(entry => againMetadata.GetValueOrDefault(entry.Id)?.AssistantContent?.Media.Count ?? 0));
    }

    private static ChatAssistantContentPresentation? Audio(string? artifactId, string? url, string? agentId) =>
        url is null ? null : ChatAssistantContentProjector.Project(
        [
            new ChatMessageContentPartInfo
            {
                Kind = ChatMessageContentPartKind.Media,
                Media = new ChatMediaContentInfo
                {
                    Kind = ChatMediaContentKind.Audio, Source = ChatMediaContentSource.Structured, Type = "attachment",
                    MimeType = "audio/mpeg", FileName = "reply.mp3", ArtifactId = artifactId, AgentId = agentId, Url = url,
                },
            },
        ]);

    [Theory]
    [InlineData(false, 99_000, false)]
    [InlineData(true, 123_456, true)]
    public void OlderHandoffPageReunionAddsHistoryTimingWithoutOverwritingLiveProducer(
        bool hasLiveProducerTiming, long expectedTimestamp, bool expectedFromProducer)
    {
        var liveEntry = new ChatTimelineItem("live-yield", ChatTimelineItemKind.ToolCall, "",
            ToolName: "sessions_yield", ToolCallId: "yield", ToolRunId: "run",
            ToolResult: ChatToolCallStatus.Success, HandoffInput: new("sessions_yield", false),
            HandoffReceipt: new("sessions_yield", "Waiting"));
        var liveMetadata = new ChatEntryMetadata(Start, null)
        {
            HandoffStartTimestampMs = hasLiveProducerTiming ? 123_456 : null,
            HandoffStartFromProducer = hasLiveProducerTiming,
        };
        var olderEntry = liveEntry with { Id = "older-yield" };
        var olderMetadata = new ChatEntryMetadata(Start.AddSeconds(-1), null)
        {
            HandoffStartTimestampMs = 99_000,
        };
        var plan = new ChatHistoryRebuildPlan(null,
            ChatTimelineState.Initial() with { Entries = [olderEntry] },
            new Dictionary<string, ChatEntryMetadata> { ["older-yield"] = olderMetadata }, 0);

        var (merged, metadata) = ChatHistoryState.PrependOlderPage(
            plan, ChatTimelineState.Initial() with { Entries = [liveEntry] },
            new Dictionary<string, ChatEntryMetadata> { ["live-yield"] = liveMetadata });

        Assert.Equal("live-yield", Assert.Single(merged.Entries).Id);
        Assert.Equal(expectedTimestamp, metadata["live-yield"].HandoffStartTimestampMs);
        Assert.Equal(expectedFromProducer, metadata["live-yield"].HandoffStartFromProducer);
    }

    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(100);

    private static ChatEntryMetadata Positioned(string id, string? source, long rawSeq) =>
        new(Start, null, GatewayMessageId: id)
        {
            Presentation = source is null ? null : new ChatMessagePresentation(TranscriptPosition: new(source, rawSeq)),
        };

    // Only a loaded row from the fetched row's transcript source proves it is earlier than that row.
    [Theory]
    [InlineData("daily", "daily", new[] { "Yesterday", "Unseen", "Latest" })]
    [InlineData("rewritten", "daily", new[] { "Unseen", "Yesterday", "Latest" })]
    [InlineData(null, "daily", new[] { "Unseen", "Yesterday", "Latest" })]
    [InlineData("daily", null, new[] { "Unseen", "Yesterday", "Latest" })]
    public void OlderPageFollowsRetainedRowsOnlyWithSameSourcePosition(
        string? retainedSource, string? fetchedSource, string[] expected)
    {
        var plan = new ChatHistoryRebuildPlan(null,
            ChatTimelineState.Initial() with { Entries = [new("h1", ChatTimelineItemKind.Assistant, "Unseen")] },
            new Dictionary<string, ChatEntryMetadata> { ["h1"] = Positioned("t-104", fetchedSource, 104) }, 0);

        var (merged, _) = ChatHistoryState.PrependOlderPage(plan,
            ChatTimelineState.Initial() with
            {
                Entries = [new("e1", ChatTimelineItemKind.User, "Yesterday"), new("e2", ChatTimelineItemKind.User, "Latest")],
                NextId = 3,
            },
            new Dictionary<string, ChatEntryMetadata>
            {
                ["e1"] = Positioned("y-90", retainedSource, 90),
                ["e2"] = Positioned("t-110", "daily", 110),
            });

        Assert.Equal(expected, merged.Entries.Select(entry => entry.Text));
    }

    [Fact]
    public void OlderPageReunitesLiveToolAndKeepsUnpositionedNeighbourAtPagePosition()
    {
        var liveTool = new ChatTimelineItem("live-tool", ChatTimelineItemKind.ToolCall, "Exec dir archive",
            ToolName: "exec", ToolCallId: "archive-check", ToolRunId: "run", ToolResult: ChatToolCallStatus.Success);
        var plan = new ChatHistoryRebuildPlan(null,
            ChatTimelineState.Initial() with
            {
                Entries = [liveTool with { Id = "h1" }, new("h2", ChatTimelineItemKind.Assistant, "Unseen reply")],
            },
            new Dictionary<string, ChatEntryMetadata>
            {
                ["h1"] = Positioned("t-104", "daily", 104),
                ["h2"] = new(Start, null, GatewayMessageId: "t-106"),
            }, 0);

        var (merged, _) = ChatHistoryState.PrependOlderPage(plan,
            ChatTimelineState.Initial() with
            {
                Entries = [new("e1", ChatTimelineItemKind.User, "Yesterday"), liveTool,
                    new("e2", ChatTimelineItemKind.User, "Latest")],
                NextId = 3,
            },
            new Dictionary<string, ChatEntryMetadata>
            {
                ["e1"] = Positioned("y-90", "daily", 90),
                ["e2"] = Positioned("t-110", "daily", 110),
            });

        Assert.Equal(["e1", "live-tool", "e3", "e2"], merged.Entries.Select(entry => entry.Id));
        Assert.Equal("Unseen reply", merged.Entries[2].Text);
    }

    [Fact]
    public void OlderPageResultLeavesSavedToolCardAtItsInvocationAndAnchorsFollowingRow()
    {
        var saved = new ChatTimelineItem("saved-tool", ChatTimelineItemKind.ToolCall, "Exec dir archive",
            ToolName: "exec", ToolCallId: "archive-check", ToolRunId: "run");
        var plan = new ChatHistoryRebuildPlan(null,
            ChatTimelineState.Initial() with
            {
                Entries = [saved with { Id = "h1", ToolResult = ChatToolCallStatus.Success },
                    new("h2", ChatTimelineItemKind.Assistant, "Archive checked")],
            },
            new Dictionary<string, ChatEntryMetadata>
            {
                ["h1"] = Positioned("t-104", "daily", 104),
                ["h2"] = new(Start, null, GatewayMessageId: "t-105"),
            }, 0);

        var (merged, _) = ChatHistoryState.PrependOlderPage(plan,
            ChatTimelineState.Initial() with
            {
                Entries = [new("e1", ChatTimelineItemKind.User, "Yesterday"), saved,
                    new("e2", ChatTimelineItemKind.Assistant, "Follow-up"), new("e3", ChatTimelineItemKind.User, "Latest")],
                NextId = 4,
            },
            new Dictionary<string, ChatEntryMetadata>
            {
                ["e1"] = Positioned("y-85", "daily", 85),
                ["saved-tool"] = Positioned("y-90", "daily", 90),
                ["e2"] = Positioned("y-95", "daily", 95),
                ["e3"] = Positioned("t-110", "daily", 110),
            });

        Assert.Equal(["e1", "saved-tool", "e2", "e4", "e3"], merged.Entries.Select(entry => entry.Id));
    }

    [Fact]
    public void OlderPageMovesResultPlaceholderUpToFetchedInvocation()
    {
        var placeholder = new ChatTimelineItem("placeholder", ChatTimelineItemKind.ToolCall, "exec",
            ToolName: "exec", ToolCallId: "archive-check", ToolRunId: "run", ToolResult: ChatToolCallStatus.Success);
        var plan = new ChatHistoryRebuildPlan(null,
            ChatTimelineState.Initial() with
            {
                Entries = [placeholder with { Id = "h1", Text = "Exec dir archive" },
                    new("h2", ChatTimelineItemKind.Assistant, "Checking the archive")],
            },
            new Dictionary<string, ChatEntryMetadata>
            {
                ["h1"] = Positioned("t-90", "daily", 90),
                ["h2"] = Positioned("t-95", "daily", 95),
            }, 0);

        var (merged, _) = ChatHistoryState.PrependOlderPage(plan,
            ChatTimelineState.Initial() with { Entries = [placeholder, new("e1", ChatTimelineItemKind.User, "Latest")], NextId = 2 },
            new Dictionary<string, ChatEntryMetadata>
            {
                ["placeholder"] = Positioned("t-110", "daily", 110),
                ["e1"] = Positioned("t-111", "daily", 111),
            });

        Assert.Equal(["placeholder", "e2", "e1"], merged.Entries.Select(entry => entry.Id));
    }

    [Fact]
    public void RunUsage_AcceptsCorrectionsAndLateFinalCounts_WithoutReopeningOrResettingClock()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatThinkingEvent("", "r"), Start);
        state = ChatTimelineReducer.Apply(state, Assert.IsType<ChatRunUsageEvent>(
            ChatEventMapper.Map(Event("usage", """{"outputTokens":120}""", 8)).Event));
        state = ChatTimelineReducer.Apply(state, new ChatRunUsageEvent("r", 115, 9));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent(), Start.AddSeconds(5));
        state = ChatTimelineReducer.Apply(state, new ChatToolReplayResetEvent());
        state = ChatTimelineReducer.Apply(state, new ChatRunUsageEvent("r", 150, 7));
        Assert.Equal(115, state.RunUsage!.OutputTokens);
        Assert.Null(ChatRunProgressProjection.Project(state));
        state = ChatTimelineReducer.Apply(state, new ChatRunUsageEvent("r", 125, 10));
        Assert.Equal(125, state.RunUsage!.OutputTokens);
        Assert.Null(ChatRunProgressProjection.Project(state));
        Assert.Equal(Start, state.TurnStartedAt);
        Assert.Equal(Start.AddSeconds(5), state.TurnEndedAt);
        Assert.False(state.TurnActive);
        Assert.Empty(state.Entries);
    }

    [Fact]
    public void RunUsage_CannotCarryOverToLocalOrRemoteTurns()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatThinkingEvent("", "r"), Start);
        state = ChatTimelineReducer.Apply(state, new ChatRunUsageEvent("r", 120, 8));
        state = ChatTimelineReducer.AddLocalUser(state, "next", "new-turn", Start.AddSeconds(5));
        state = ChatTimelineReducer.Apply(state, new ChatRunUsageEvent("r", 200, 9));
        Assert.Null(ChatRunProgressProjection.Project(state)!.OutputTokens);
        state = ChatTimelineReducer.Apply(state, new ChatThinkingEvent("", "new-run"));
        state = ChatTimelineReducer.Apply(state, new ChatRunUsageEvent("new-run", 0, 1));
        Assert.Equal(0, ChatRunProgressProjection.Project(state)!.OutputTokens);
        state = ChatTimelineReducer.Apply(state, new ChatRunUsageEvent("foreign", 999, 10));
        Assert.Equal(0, ChatRunProgressProjection.Project(state)!.OutputTokens);
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
        state = ChatTimelineReducer.Apply(state, new ChatThinkingEvent("", "remote-run"));
        Assert.Null(ChatRunProgressProjection.Project(state)!.OutputTokens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistoryMerge_PreservesRunUsageEvenBeforeFirstTranscriptEntry(bool hasEntry)
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatThinkingEvent("", "r"), Start);
        if (hasEntry)
            state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("Working on it"));
        state = ChatTimelineReducer.Apply(state, new ChatRunUsageEvent("r", 120, 8));
        state = ChatTimelineReducer.Apply(state, new ChatReasoningStreamEvent("r", "i", "Current thought", 100));
        var plan = new ChatHistoryRebuildPlan(null, ChatTimelineState.Initial() with { HistoryLoaded = true },
            new Dictionary<string, ChatEntryMetadata>(), 0);
        var (merged, _) = ChatHistoryState.MergeWithLiveEntries(plan, state,
            new Dictionary<string, ChatEntryMetadata>(), Start, authoritative: true);
        Assert.Equal(state.RunUsage, merged.RunUsage);
        Assert.Equal(state.ReasoningStream!.RunId, merged.ReasoningStream!.RunId);
        Assert.Equal(state.ReasoningStream.Items, merged.ReasoningStream.Items);
        Assert.True(merged.TurnActive);
        Assert.Equal(Start, merged.TurnStartedAt);
        merged = ChatTimelineReducer.Apply(merged, new ChatRunUsageEvent("r", 99, 7));
        Assert.Equal(120, merged.RunUsage!.OutputTokens);
    }

    [Theory]
    [InlineData("""{"outputTokens":-1}""")]
    [InlineData("""{"outputTokens":1.5}""")]
    [InlineData("""{"outputTokens":"123"}""")]
    [InlineData("""{"outputTokens":null}""")]
    [InlineData("""{"inputTokens":99}""")]
    public void RunUsage_DoesNotInventCountsFromMalformedOrSessionTotals(string data)
    {
        Assert.Null(ChatEventMapper.Map(Event("usage", data)).Event);
    }

    [Fact]
    public void Progress_SurvivesAssistantPreambleAndToolWork_WithoutResettingClock()
    {
        var state = ChatTimelineReducer.AddLocalUser(ChatTimelineState.Initial(), "hello", "nonce", Start);
        state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("I will investigate"), Start.AddSeconds(3));
        Assert.True(ChatRunProgressProjection.Project(state)!.Active);
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("search", "search", ToolCallId: "tool"), Start.AddSeconds(5));
        var progress = ChatRunProgressProjection.Project(state)!;
        Assert.Equal(Start, progress.StartedAt);
        Assert.Equal("Running search", progress.Label);
        Assert.Equal("1m 5s", ChatRunProgressProjection.Elapsed(progress.StartedAt, Start.AddSeconds(65)));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent(), Start.AddSeconds(70));
        Assert.Null(ChatRunProgressProjection.Project(state));
        Assert.False(state.TurnActive);
        Assert.Equal(Start.AddSeconds(70), state.TurnEndedAt);
    }

    [Theory]
    [InlineData("lifecycle", """{"phase":"end"}""")]
    [InlineData("lifecycle", """{"phase":"error","message":"Run failed"}""")]
    [InlineData("job", """{"state":"done"}""")]
    public void TerminalEvents_DismissProgressWithoutDiscardingRunMetadata(string stream, string data)
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatThinkingEvent("", "r"), Start);
        state = ChatTimelineReducer.Apply(state, new ChatRunUsageEvent("r", 120, 1));
        Assert.NotNull(ChatRunProgressProjection.Project(state));
        var terminal = ChatEventMapper.Map(Event(stream, data, 2)).Event;
        Assert.NotNull(terminal);
        state = ChatTimelineReducer.Apply(state, terminal, Start.AddSeconds(2));
        Assert.Null(ChatRunProgressProjection.Project(state));
        Assert.False(state.TurnActive);
        Assert.Equal(Start, state.TurnStartedAt);
        Assert.Equal(Start.AddSeconds(2), state.TurnEndedAt);
        Assert.Equal(120, state.RunUsage!.OutputTokens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingInput_KeepsProgressVisibleAfterTurnEndUntilResolved(bool awaitingQuestion)
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatThinkingEvent("", "r"), Start);
        if (!awaitingQuestion)
            state = ChatTimelineReducer.Apply(state,
                new ChatPermissionRequestEvent("approval", "exec", "shell", "Allow the command?"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent(), Start.AddSeconds(2));
        var progress = ChatRunProgressProjection.Project(state, awaitingQuestion);
        Assert.NotNull(progress);
        Assert.True(progress.Waiting);
        Assert.False(progress.Active);
        Assert.Equal(awaitingQuestion ? "Waiting for your answer" : "Waiting for approval", progress.Label);
        Assert.Equal(Start, progress.StartedAt);
        Assert.Equal(Start.AddSeconds(2), progress.EndedAt);
        Assert.Null(ChatRunProgressProjection.Project(state with { PendingPermission = null }));
    }

    [Fact]
    public void HistoryReplay_DoesNotInventRunDuration()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatMessageEvent("history"));
        state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
        Assert.Null(ChatRunProgressProjection.Project(state));
    }

    [Fact]
    public void PendingQuestion_ReplacesWorkingLabelWithoutDiscardingRunClock()
    {
        var state = ChatTimelineReducer.AddLocalUser(ChatTimelineState.Initial(), "hello", "nonce", Start);
        var progress = ChatRunProgressProjection.Project(state, awaitingQuestion: true)!;
        Assert.True(progress.Waiting);
        Assert.Equal("Waiting for your answer", progress.Label);
        Assert.Equal(Start, progress.StartedAt);
    }

    [Fact]
    public void ToolStart_KeepsRecordedParentCallAndFillsItFromALaterStart()
    {
        var start = Assert.IsType<ChatToolStartEvent>(ChatEventMapper.Map(Event("tool",
            """{"phase":"start","name":"read","toolCallId":"child","parentToolCallId":"wrapper"}""")).Event);
        Assert.Equal("wrapper", start.ParentCallId);
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), start, Start);
        Assert.Equal("wrapper", Assert.Single(state.Entries).ToolParentCallId);

        state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(),
            new ChatToolStartEvent("Read", "read", ToolCallId: "child", RunId: "r"), Start);
        Assert.Null(state.Entries[0].ToolParentCallId);
        state = ChatTimelineReducer.Apply(state,
            new ChatToolStartEvent("Read", "read", ToolCallId: "child", RunId: "r", ParentCallId: "wrapper"), Start);
        Assert.Equal("wrapper", Assert.Single(state.Entries).ToolParentCallId);
    }

    [Fact]
    public void ToolPartialResult_RemainsRunning_AndStaleUpdatesCannotOverwriteFinal()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(),
            new ChatToolStartEvent("Read", "read", ToolCallId: "t", RunId: "r"), Start);
        var mapping = ChatEventMapper.Map(Event("tool", """{"phase":"update","toolCallId":"t","partialResult":{"content":[{"type":"text","text":"first chunk"}]}}""", 2));
        state = ChatTimelineReducer.Apply(state, Assert.IsType<ChatToolProgressEvent>(mapping.Event));
        Assert.Equal(ChatToolCallStatus.InProgress, state.Entries[0].ToolResult);
        Assert.Equal("first chunk", state.Entries[0].ToolOutput);
        state = ChatTimelineReducer.Apply(state, new ChatToolProgressEvent("", "t", "r", 3));
        Assert.Equal("first chunk", state.Entries[0].ToolOutput);
        state = ChatTimelineReducer.Apply(state, new ChatToolProgressEvent("older", "t", "r", 1));
        Assert.Equal("first chunk", state.Entries[0].ToolOutput);
        state = ChatTimelineReducer.Apply(state, new ChatToolOutputEvent("final", "t", "r"));
        state = ChatTimelineReducer.Apply(state, new ChatToolProgressEvent("late", "t", "r", 3));
        Assert.Equal("final", state.Entries[0].ToolOutput);
        Assert.Equal(ChatToolCallStatus.Success, state.Entries[0].ToolResult);
    }

    [Fact]
    public void PartialResult_IsRunScoped()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(),
            new ChatToolStartEvent("Read", "read", ToolCallId: "t", RunId: "r"));
        state = ChatTimelineReducer.Apply(state, new ChatToolProgressEvent("wrong run", "t", "other", 2));
        Assert.Null(state.Entries[0].ToolOutput);
    }

    [Theory]
    [InlineData("compaction", """{"phase":"start"}""", "Compacting context")]
    [InlineData("compaction", """{"phase":"end","willRetry":true}""", "Retrying after context compaction")]
    [InlineData("run_status", """{"phase":"retrying"}""", "Retrying the model request")]
    [InlineData("lifecycle", """{"phase":"waiting-approval"}""", "Waiting for approval")]
    [InlineData("lifecycle", """{"phase":"approval-resolved"}""", "Working")]
    public void StatusStreams_AreVisibleWithoutTerminatingTheTurn(string stream, string data, string expected)
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatThinkingEvent(""), Start);
        var evt = Assert.IsType<ChatProgressEvent>(ChatEventMapper.Map(Event(stream, data)).Event);
        state = ChatTimelineReducer.Apply(state, evt, Start.AddSeconds(1));
        Assert.True(state.TurnActive);
        Assert.Equal(expected, ChatRunProgressProjection.Project(state)!.Label);
    }

    [Fact]
    public void RunClock_OnlyTicksForChangingElapsedTimeOrRetryCountdown()
    {
        var active = new ChatRunProgressPresentation(null, null, "Working", Active: true, Waiting: false);
        Assert.False(ChatRunProgressProjection.NeedsClock(active, Start));
        Assert.True(ChatRunProgressProjection.NeedsClock(active with { StartedAt = Start }, Start));

        var yielded = active with { Active = false, Waiting = true, StartedAt = Start, EndedAt = Start.AddSeconds(1) };
        Assert.True(ChatRunProgressProjection.NeedsClock(yielded, Start.AddSeconds(2)));
        Assert.False(ChatRunProgressProjection.NeedsClock(yielded with { Waiting = false }, Start.AddSeconds(2)));

        var retrying = active with { Label = ChatRunProgressProjection.RetryLabel, RetryAt = Start.AddSeconds(1) };
        Assert.True(ChatRunProgressProjection.NeedsClock(retrying, Start));
        Assert.False(ChatRunProgressProjection.NeedsClock(retrying, Start.AddSeconds(1)));
    }

    [Fact]
    public void RetryStatus_CountsDownToSuppliedRetryAt_AndClearsWhenWorkResumes()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatThinkingEvent(""), Start);
        var retryAt = Start.AddSeconds(30).ToUnixTimeMilliseconds();
        var evt = Assert.IsType<ChatProgressEvent>(ChatEventMapper.Map(
            Event("run_status", $$"""{"phase":"retrying","retryAt":{{retryAt}}}""")).Event);
        state = ChatTimelineReducer.Apply(state, evt, Start);
        var progress = ChatRunProgressProjection.Project(state)!;
        string Localize(string key, string fallback) => fallback;

        Assert.Equal(retryAt, progress.RetryAt?.ToUnixTimeMilliseconds());
        Assert.Equal("Retrying in 5s", ChatRunProgressProjection.RetryLabelText(progress, Start.AddSeconds(25), Localize));
        Assert.Equal("Retrying\u2026",
            ChatRunProgressProjection.RetryLabelText(progress, Start.AddSeconds(31), Localize));

        state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("back"), Start.AddSeconds(31));
        Assert.Null(state.ProgressRetryAtMs);
        Assert.Null(ChatRunProgressProjection.Project(state)!.RetryAt);
    }

    [Theory]
    [InlineData("""{"phase":"retrying","retryAt":"soon"}""")]
    [InlineData("""{"phase":"retrying","retryAt":-1}""")]
    [InlineData("""{"phase":"retrying","retryAt":1e300}""")]
    public void RetryStatus_IgnoresInvalidRetryAt(string data) =>
        Assert.Null(Assert.IsType<ChatProgressEvent>(ChatEventMapper.Map(Event("run_status", data)).Event).RetryAtMs);

    [Fact]
    public void ThinkingStreamWithoutAnswer_LabelsRunThinking()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatThinkingEvent("", "r"), Start);
        Assert.Equal("Working", ChatRunProgressProjection.Project(state)!.Label);
        state = ChatTimelineReducer.Apply(state,
            ChatEventMapper.Map(Event("thinking", """{"itemId":"i","text":"Planning"}""")).Event!, Start);

        Assert.Equal("Thinking", ChatRunProgressProjection.Project(state)!.Label);
        state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("Answer"), Start);
        Assert.Equal("Responding", ChatRunProgressProjection.Project(state)!.Label);
    }

    [Fact]
    public void RunLabel_TracksTheCurrentPhaseAcrossThinkingToolsAndReply()
    {
        var state = ChatTimelineReducer.AddLocalUser(ChatTimelineState.Initial(), "Question", "nonce", Start);
        state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("I will check"));
        state = ChatTimelineReducer.Apply(state, new ChatReasoningStreamEvent("r", "first", "Planning", 1));
        Assert.Equal("Thinking", ChatRunProgressProjection.Project(state)!.Label);

        // A replayed snapshot of unchanged reply text does not end the thought.
        state = ChatTimelineReducer.Apply(state,
            new ChatMessageEvent("I will check", ReconcilePrevious: true, IsStreaming: true));
        Assert.Equal("Thinking", ChatRunProgressProjection.Project(state)!.Label);

        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("Read file", "read", ToolCallId: "tool", RunId: "r"));
        Assert.Equal("Running read", ChatRunProgressProjection.Project(state)!.Label);
        // Neither the finished thought nor the earlier preamble names the phase between tools.
        state = ChatTimelineReducer.Apply(state, new ChatToolOutputEvent("Done", "tool", "r"));
        Assert.Equal("Working", ChatRunProgressProjection.Project(state)!.Label);

        state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent("Here is what I found."));
        Assert.Equal("Responding", ChatRunProgressProjection.Project(state)!.Label);
        state = ChatTimelineReducer.Apply(state, new ChatReasoningStreamEvent("r", "second", "Rechecking", 2));
        Assert.Equal("Thinking", ChatRunProgressProjection.Project(state)!.Label);
    }

    [Fact]
    public void RunLabel_GatewayReasoningEndStopsTheLiveThought()
    {
        var state = ChatTimelineReducer.AddLocalUser(ChatTimelineState.Initial(), "Question", "nonce", Start);
        state = ChatTimelineReducer.Apply(state, new ChatReasoningStreamEvent("r", "i", "Planning", 1));
        Assert.Equal("Thinking", ChatRunProgressProjection.Project(state)!.Label);
        // The pause before the next tool call or reply is not thinking.
        state = ChatTimelineReducer.Apply(state, new ChatReasoningEndEvent());
        Assert.Null(state.ReasoningStream!.ActiveItemId);
        Assert.Equal("Working", ChatRunProgressProjection.Project(state)!.Label);
    }

    [Fact]
    public void SavedThought_StopsBeingActiveWhenAToolStartsWhileTheTurnRuns()
    {
        var state = ChatTimelineReducer.AddLocalUser(ChatTimelineState.Initial(), "Question", "nonce", Start);
        state = ChatTimelineReducer.Apply(state, new ChatReasoningDeltaEvent("Planning"));
        var thought = state.Entries.Single(entry => entry.Kind == ChatTimelineItemKind.Reasoning);
        Assert.True(ChatReasoningPresentation.IsActive(thought, state.ReasoningStream, state.ActiveReasoningId));
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("Read file", "read", ToolCallId: "tool", RunId: "r"));
        thought = state.Entries.Single(entry => entry.Id == thought.Id);
        // Saved thoughts stay streaming until the turn ends, but this one is no longer being written.
        Assert.True(thought.IsStreaming);
        Assert.False(ChatReasoningPresentation.IsActive(thought, state.ReasoningStream, state.ActiveReasoningId));
    }

    [Fact]
    public void RunLabel_ChangedTextOnAnEarlierReplyEndsTheThought()
    {
        var reply = new ChatMessagePresentation(RunId: "r", MessageId: "m", SourceRole: "assistant");
        var state = ChatTimelineReducer.AddLocalUser(ChatTimelineState.Initial(), "Question", "nonce", Start);
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("I will check",
            ReconcilePrevious: true, IsStreaming: true, Presentation: reply, ActivatesTurn: true));
        var replyId = state.Entries.Last().Id;
        state = ChatTimelineReducer.Apply(state, new ChatToolStartEvent("Read file", "read", ToolCallId: "tool", RunId: "r"));
        state = ChatTimelineReducer.Apply(state, new ChatToolOutputEvent("Done", "tool", "r"));
        state = ChatTimelineReducer.Apply(state, new ChatReasoningStreamEvent("r", "i", "Rechecking", 1));
        Assert.Equal("Thinking", ChatRunProgressProjection.Project(state)!.Label);
        // A snapshot updates the reply that sits behind the finished tool row.
        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("I will check the file",
            ReconcilePrevious: true, IsStreaming: true, Presentation: reply, ActivatesTurn: true));
        Assert.Equal("I will check the file", state.Entries.Single(entry => entry.Id == replyId).Text);
        Assert.NotEqual(ChatTimelineItemKind.Assistant, state.Entries.Last().Kind);
        Assert.Null(state.ReasoningStream!.ActiveItemId);
        Assert.NotEqual("Thinking", ChatRunProgressProjection.Project(state)!.Label);
    }

    [Fact]
    public void FallbackAndRecoveryNotices_UseNativeResources_AndPreserveUnknownGatewayNotices()
    {
        var resources = new Dictionary<string, string>
        {
            ["Chat_Status_PrimaryRestored"] = "Restored (localized)",
            ["Chat_Status_FallbackSwitching"] = "Switching (localized)",
            ["Chat_Status_FallbackModel"] = "Fallback (localized): {0}",
            ["Chat_Status_StreamIncomplete"] = "Reload (localized)",
        };
        string Text(string stream, string data) => Assert.IsType<ChatStatusEvent>(
            ChatEventMapper.Map(Event(stream, data), key => resources[key]).Event).Text;
        Assert.Equal("Restored (localized)", Text("fallback", """{"phase":"fallback_cleared"}"""));
        Assert.Equal("Restored (localized)", Text("lifecycle", """{"phase":"fallback_cleared"}"""));
        Assert.Equal("Switching (localized)", Text("fallback", "{}"));
        Assert.Equal("Fallback (localized): provider/model", Text("fallback", """{"activeModel":"provider/model"}"""));
        Assert.Equal("Reload (localized)", Text("notice", """{"reason":"chat_stream_incomplete","message":"English fallback"}"""));
        Assert.Equal("Gateway message", Text("notice", """{"message":"Gateway message"}"""));
        Assert.Equal("Using fallback model: provider/model", Assert.IsType<ChatStatusEvent>(
            ChatEventMapper.Map(Event("fallback", """{"toModel":"provider/model"}"""), key => key).Event).Text);
    }

    [Theory]
    [InlineData(9, "Chat_Run_ElapsedSeconds", "9 sec")]
    [InlineData(65, "Chat_Run_ElapsedMinutes", "1 min 5 sec")]
    [InlineData(3661, "Chat_Run_ElapsedHours", "1 hr 1 min 1 sec")]
    public void Elapsed_UsesLocalizedUnits(int seconds, string expectedKey, string expected)
    {
        string Lookup(string key)
        {
            Assert.Equal(expectedKey, key);
            return key switch
            {
                "Chat_Run_ElapsedHours" => "{0} hr {1} min {2} sec",
                "Chat_Run_ElapsedMinutes" => "{1} min {2} sec",
                _ => "{2} sec",
            };
        }
        Assert.Equal(expected, ChatRunProgressProjection.Elapsed(Start, Start.AddSeconds(seconds), Lookup));
    }

    [Fact]
    public void ClockSkew_ClampsNegativeElapsedTime()
    {
        Assert.Equal("0s", ChatRunProgressProjection.Elapsed(Start, Start.AddSeconds(-10)));
        Assert.Equal("1h 1m 1s", ChatRunProgressProjection.Elapsed(Start, Start.AddSeconds(3661)));
    }

    [Fact]
    public void ResultDetails_CarryDiffFactsToTheSucceededRowOnly()
    {
        ChatEvent Map(string data, int seq) => ChatEventMapper.Map(Event("tool", data, seq)).Event!;
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), Map("""
            {"phase":"start","name":"write","toolCallId":"w","args":{"path":"a.txt","content":"x\ny"}}
            """, 1));
        state = ChatTimelineReducer.Apply(state, Map("""
            {"phase":"result","toolCallId":"w","result":{"content":[{"type":"text","text":"Wrote"}],
             "details":{"created":false,"diff":"-1 old\n+1 new\n+2 more"}}}
            """, 2));
        Assert.Equal(new ChatToolResultDiffFacts(2, 1, false, false, null), state.Entries[0].ToolResultDiffFacts);
        Assert.Equal(new ChatToolDiffStat(2, 1), ChatToolDiffStats.Resolve(state.Entries[0]));

        var failed = ChatTimelineReducer.Apply(ChatTimelineReducer.Apply(ChatTimelineState.Initial(), Map("""
            {"phase":"start","name":"edit","toolCallId":"e","args":{"path":"a.txt","oldText":"a","newText":"b"}}
            """, 1)), Map("""
            {"phase":"result","toolCallId":"e","isError":true,"result":{"details":{"diff":"+1 b"}}}
            """, 2));
        Assert.Null(failed.Entries[0].ToolResultDiffFacts);
        Assert.Null(ChatToolDiffStats.Resolve(failed.Entries[0]));

        // Results that arrive before their start keep the first success's details.
        var early = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), Map("""
            {"phase":"result","toolCallId":"p","result":{"details":{"diff":"-1 a\n+1 b\n+2 c"}}}
            """, 1));
        early = ChatTimelineReducer.Apply(early, Map("""{"phase":"result","toolCallId":"p","result":"Saved"}""", 2));
        early = ChatTimelineReducer.Apply(early, Map("""
            {"phase":"start","name":"edit","toolCallId":"p","args":{"path":"a.txt","oldText":"a","newText":"b\nc"}}
            """, 3));
        Assert.Equal(new ChatToolResultDiffFacts(2, 1), early.Entries[0].ToolResultDiffFacts);
    }

    private static AgentEventInfo Event(string stream, string data, int seq = 1) =>
        new() { SessionKey = "session", RunId = "r", Seq = seq, Stream = stream, Ts = 100000,
            Data = JsonDocument.Parse(data).RootElement.Clone() };
    [Fact]
    public void RunUsage_UnavailableClearsOnlyTheCurrentSequenceFencedCounter()
    {
        var state = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatThinkingEvent("", "r"), Start);
        state = ChatTimelineReducer.Apply(state, new ChatRunUsageEvent("r", 120, 8));
        var unavailable = ChatEventMapper.Map(Event("usage", """{"usageReport":{"state":"unavailable"}}""", 9)).Event;
        Assert.NotNull(unavailable);
        state = ChatTimelineReducer.Apply(state, unavailable);
        Assert.Null(state.RunUsage!.OutputTokens);
        state = ChatTimelineReducer.Apply(state, new ChatRunUsageEvent("r", 999, 8));
        Assert.Null(state.RunUsage!.OutputTokens);
    }


}
