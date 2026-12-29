using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests;

public sealed class ChatSubagentPresentationTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);

    private static ChatThread Child(string id, ChatActivity activity = ChatActivity.Idle, string? runStatus = null,
        bool waitingForSubagents = false, DateTimeOffset? started = null, DateTimeOffset? updated = null,
        double? runtimeMs = null, long? endedAt = null, string? subagentRunState = null,
        int? backgroundProcessCount = null) => new()
    {
        Id = id, Title = id, ParentSessionKey = "parent", IsSubagent = true,
        Activity = activity, RunStatus = runStatus, WaitingForSubagents = waitingForSubagents,
        CreatedAt = started, UpdatedAt = updated, RuntimeMs = runtimeMs, EndedAt = endedAt,
        SubagentRunState = subagentRunState, BackgroundProcessCount = backgroundProcessCount,
    };

    [Fact]
    public void MergeChildren_KeepsRosterOrderSwapsInLiveRowsAndAddsLiveOnlyChildren()
    {
        var current = Child("same") with { Title = "Current" };
        var liveOnly = Child("live-only");
        var result = ChatSubagentPresentation.MergeChildren("parent",
        [
            Child("same") with { Title = "Paged" },
            Child("paged-only"),
            Child("same") with { Title = "Repeated page row" },
            Child("archived") with { IsArchived = true },
            Child("other-parent") with { ParentSessionKey = "other" },
        ], [liveOnly, current]);

        Assert.Equal(["same", "paged-only", "live-only"], result.Select(child => child.Id));
        Assert.Same(current, result[0]);
        Assert.Same(liveOnly, result[2]);
    }

    [Fact]
    public void RosterIsIncompleteOnlyWhenTheReadConfirmsMissingRows()
    {
        var incomplete = new ChatSessionDetailsChildren([], IsComplete: false);
        var complete = new ChatSessionDetailsChildren([], IsComplete: true);

        Assert.False(ChatSubagentPresentation.IsRosterIncomplete(ChatSessionDetailsReadState.Loading, null));
        Assert.False(ChatSubagentPresentation.IsRosterIncomplete(ChatSessionDetailsReadState.Unavailable, null));
        Assert.True(ChatSubagentPresentation.IsRosterIncomplete(ChatSessionDetailsReadState.Partial, incomplete));
        Assert.True(ChatSubagentPresentation.IsRosterIncomplete(ChatSessionDetailsReadState.Available, incomplete));
        Assert.False(ChatSubagentPresentation.IsRosterIncomplete(ChatSessionDetailsReadState.Available, complete));
    }

    [Fact]
    public void SelectionKeepsLiveDetailsAndOnlyTheMatchingPagedChildsListing()
    {
        var current = Child("child") with { Title = "Latest event" };
        var listed = Child("child") with { Title = "Paged child", IsGatewayListed = true };

        Assert.Same(current, ChatLifecycleSelectionPolicy.ResolveSelectedThread("child", [current], null));
        Assert.Same(current, ChatLifecycleSelectionPolicy.ResolveSelectedThread("child", [current], listed with { Id = "other" }));
        Assert.Equal(current with { IsGatewayListed = true },
            ChatLifecycleSelectionPolicy.ResolveSelectedThread("child", [current], listed));
    }

    [Fact]
    public void SelectionUsesPagedChildUntilTheCurrentSnapshotMaterializesIt()
    {
        var paged = Child("child") with { Title = "Paged child" };
        var current = Child("child") with { Title = "Current child" };

        Assert.Same(paged, ChatLifecycleSelectionPolicy.ResolveSelectedThread("child", [], paged));
        Assert.Same(current, ChatLifecycleSelectionPolicy.ResolveSelectedThread("child", [current], paged));
        Assert.Null(ChatLifecycleSelectionPolicy.ResolveSelectedThread("other", [], paged));
    }

    [Theory]
    [InlineData(ChatActivity.Working, false, "failed", "Working")]
    [InlineData(ChatActivity.AwaitingPermission, false, null, "AwaitingApproval")]
    [InlineData(ChatActivity.AwaitingInput, false, null, "AwaitingAnswer")]
    [InlineData(ChatActivity.Idle, true, "completed", "AwaitingSubagents")]
    [InlineData(ChatActivity.Idle, false, "queued", "Queued")]
    [InlineData(ChatActivity.Idle, false, "timeout", "Failed")]
    [InlineData(ChatActivity.Error, false, null, "Failed")]
    [InlineData(ChatActivity.Idle, false, "killed", "Stopped")]
    [InlineData(ChatActivity.Idle, false, "completed", "Done")]
    [InlineData(ChatActivity.Idle, false, null, "Ended")]
    [InlineData(ChatActivity.Idle, false, "unknown", "Ended")]
    [InlineData(ChatActivity.Idle, false, "running", "Ended")]
    public void LiveActivityOutranksTheLatestRecordedOutcome(
        ChatActivity activity, bool waitingForSubagents, string? runStatus, string expected)
    {
        var status = ChatSubagentPresentation.Classify(Child("child", activity, runStatus, waitingForSubagents));

        Assert.Equal(expected, status.ToString());
    }

    [Theory]
    [InlineData("completed", null, "Paused")]
    [InlineData("completed", 1, "Background")]
    [InlineData("failed", null, "Paused")]
    [InlineData("killed", null, "Paused")]
    [InlineData("failed", 1, "Background")]
    public void PausedAndBackgroundStatesStaySpecificToTheInlineHandoff(
        string runStatus, int? backgroundCount, string expected)
    {
        var child = Child("yielded", runStatus: runStatus, subagentRunState: "paused",
            backgroundProcessCount: backgroundCount);
        Assert.Equal(expected, ChatSubagentPresentation.ClassifyHandoffChild(child).ToString());
        Assert.Empty(ChatSubagentPresentation.Project([child], Now).Running);
    }

    [Fact]
    public void PendingAnswerAndPausedChildKeepTheWaitClockRunning()
    {
        var (parent, timeline, metadata) = Handoff();
        var liveChild = Child("answer", ChatActivity.Working) with { AgentId = "worker-agent" };
        var pausedChild = Child("paused", runStatus: "completed", subagentRunState: "paused");
        var request = new GatewayQuestionRequest("question", liveChild.Id, liveChild.AgentId, "old-run",
            Now.ToUnixTimeMilliseconds(), Now.AddMinutes(5).ToUnixTimeMilliseconds(), "pending", []);
        var questions = new ChatQuestionSnapshot([new(request)], true, null);

        var wait = ChatSubagentPresentation.ProjectWait(
            parent, timeline, [liveChild, pausedChild], metadata, questions)!;
        var progress = ChatRunProgressProjection.Project(timeline, awaitingSubagents: true, subagentWait: wait)!;

        Assert.Equal(ChatSubagentStatus.AwaitingAnswer,
            ChatSubagentPresentation.Classify(wait.Sessions.Single(child => child.Id == liveChild.Id)));
        Assert.True(ChatRunProgressProjection.NeedsClock(progress, Now));
    }

    [Fact]
    public void PendingChildApprovalOverridesTheSessionOutcomeInTheHandoffRoster()
    {
        var (parent, timeline, metadata) = Handoff();
        var child = Child("approval", runStatus: "failed", subagentRunState: "paused");
        var childTimelines = new Dictionary<string, ChatTimelineState>
        {
            [child.Id] = ChatTimelineState.Initial() with
            {
                PendingPermission = new("approval", "exec", "system.run", "echo"),
            },
        };

        var wait = ChatSubagentPresentation.ProjectWait(
            parent, timeline, [child], metadata, childTimelines: childTimelines)!;

        Assert.Equal(ChatSubagentStatus.AwaitingApproval,
            ChatSubagentPresentation.ClassifyHandoffChild(Assert.Single(wait.Sessions)));
    }

    [Fact]
    public void PendingQuestionAndApprovalDoNotPullOlderChildrenIntoTheCurrentHandoff()
    {
        var (parent, timeline, metadata) = Handoff();
        var oldQuestion = Child("old-question", runStatus: "completed",
            endedAt: Now.AddMinutes(-4).ToUnixTimeMilliseconds()) with { AgentId = "question-agent" };
        var oldApproval = Child("old-approval", runStatus: "completed",
            endedAt: Now.AddMinutes(-4).ToUnixTimeMilliseconds());
        var request = new GatewayQuestionRequest("question", oldQuestion.Id, oldQuestion.AgentId, "old-run",
            Now.ToUnixTimeMilliseconds(), Now.AddMinutes(5).ToUnixTimeMilliseconds(), "pending", []);
        var questions = new ChatQuestionSnapshot([new(request)], true, null);
        var childTimelines = new Dictionary<string, ChatTimelineState>
        {
            [oldApproval.Id] = ChatTimelineState.Initial() with
            {
                PendingPermission = new("approval", "exec", "system.run", "echo"),
            },
        };

        var wait = Assert.IsType<ChatSubagentWaitPresentation>(ChatSubagentPresentation.ProjectWait(
            parent, timeline, [oldQuestion, oldApproval], metadata, questions, childTimelines));

        Assert.Empty(wait.Sessions);
    }

    [Fact]
    public void PendingQuestionOverlayDoesNotErasePausedOrBackgroundWaitEvidence()
    {
        var (parent, timeline, metadata) = Handoff();
        parent = parent with { WaitingForSubagents = false };
        var paused = Child("paused", runStatus: "completed",
            endedAt: Now.AddMinutes(-4).ToUnixTimeMilliseconds(), subagentRunState: "paused") with
        {
            AgentId = "paused-agent",
        };
        var background = Child("background", runStatus: "failed",
            endedAt: Now.AddMinutes(-4).ToUnixTimeMilliseconds(), subagentRunState: "paused",
            backgroundProcessCount: 1) with
        {
            AgentId = "background-agent",
        };
        GatewayQuestionRequest Question(ChatThread child) => new(
            $"question-{child.Id}", child.Id, child.AgentId, $"{child.Id}-run",
            Now.ToUnixTimeMilliseconds(), Now.AddMinutes(5).ToUnixTimeMilliseconds(), "pending", []);
        var questions = new ChatQuestionSnapshot(
            [new(Question(paused)), new(Question(background))], true, null);

        var wait = Assert.IsType<ChatSubagentWaitPresentation>(
            ChatSubagentPresentation.ProjectWait(parent, timeline, [paused, background], metadata, questions));

        Assert.Equal(["background", "paused"], wait.Sessions.Select(child => child.Id));
        Assert.All(wait.Sessions, child =>
            Assert.Equal(ChatSubagentStatus.AwaitingAnswer, ChatSubagentPresentation.Classify(child)));
    }

    [Fact]
    public void PendingApprovalOverlayDoesNotErasePausedWaitEvidence()
    {
        var (parent, timeline, metadata) = Handoff();
        parent = parent with { WaitingForSubagents = false };
        var child = Child("approval", runStatus: "failed",
            endedAt: Now.AddMinutes(-4).ToUnixTimeMilliseconds(), subagentRunState: "paused");
        var childTimelines = new Dictionary<string, ChatTimelineState>
        {
            [child.Id] = ChatTimelineState.Initial() with
            {
                PendingPermission = new("approval", "exec", "system.run", "echo"),
            },
        };

        var wait = Assert.IsType<ChatSubagentWaitPresentation>(ChatSubagentPresentation.ProjectWait(
            parent, timeline, [child], metadata, childTimelines: childTimelines));

        Assert.Equal(ChatSubagentStatus.AwaitingApproval,
            ChatSubagentPresentation.Classify(Assert.Single(wait.Sessions)));
    }

    [Fact]
    public void ConfirmedYieldUsesProducerOutcomeRatherThanRequestedMessageWaitMode()
    {
        var (parent, timeline, metadata) = Handoff();
        var requestedMessageWait = timeline.Entries[0] with
        {
            HandoffInput = new("sessions_yield", true),
        };

        var wait = ChatSubagentPresentation.ProjectWait(
            parent, timeline with { Entries = [requestedMessageWait] },
            [Child("running", ChatActivity.Working)], metadata);

        Assert.NotNull(wait);
    }

    [Fact]
    public void GroupsRunningBeforeFinishedWithNewestWorkFirst()
    {
        var summary = ChatSubagentPresentation.Project([
            Child("old-running", ChatActivity.Working, started: Now.AddMinutes(-10)),
            Child("done-early", runStatus: "completed", updated: Now.AddMinutes(-9)),
            Child("waiting", waitingForSubagents: true, started: Now.AddMinutes(-2)),
            Child("failed-late", runStatus: "failed", updated: Now.AddMinutes(-1)),
            Child("queued", runStatus: "queued"),
        ], Now);

        Assert.Equal(["waiting", "old-running", "queued"], summary.Running.Select(row => row.Thread.Id));
        Assert.Equal(["failed-late", "done-early"], summary.Finished.Select(row => row.Thread.Id));
        Assert.Equal(3, summary.RunningCount);
        Assert.Equal(5, summary.Total);
    }

    [Fact]
    public void ElapsedCountsFromStartWhileLiveAndUsesTheRecordedRuntimeOnceFinished()
    {
        var started = Now.AddMinutes(-3);
        var summary = ChatSubagentPresentation.Project([
            Child("live", ChatActivity.Working, started: started, runtimeMs: 1_000),
            Child("queued", runStatus: "queued", started: started),
            Child("background", runStatus: "completed", started: started,
                subagentRunState: "paused", backgroundProcessCount: 1),
            Child("runtime", runStatus: "completed", started: started, runtimeMs: 42_000),
            Child("ended", runStatus: "failed", started: started,
                endedAt: started.AddSeconds(75).ToUnixTimeMilliseconds()),
            Child("unknown", runStatus: "completed", started: started),
        ], Now);
        TimeSpan? Elapsed(string id) => summary.Running.Concat(summary.Finished)
            .Single(row => row.Thread.Id == id).Elapsed;

        Assert.Equal(TimeSpan.FromMinutes(3), Elapsed("live"));
        Assert.Null(Elapsed("background"));
        Assert.Null(Elapsed("queued"));
        Assert.Equal(TimeSpan.FromSeconds(42), Elapsed("runtime"));
        Assert.Equal(TimeSpan.FromSeconds(75), Elapsed("ended"));
        Assert.Null(Elapsed("unknown"));
    }

    [Fact]
    public void HandoffWaitIncludesCurrentChildrenAndRecentCompletionsButNotHistoricalChildren()
    {
        var (parent, timeline, metadata) = Handoff();
        var children = new[]
        {
            Child("crabbox", ChatActivity.Working, started: Now.AddMinutes(-4)),
            Child("ordinary", ChatActivity.Working, started: Now.AddMinutes(-5)) with { IsSubagent = false },
            Child("design", runStatus: "completed", started: Now.AddMinutes(-2),
                endedAt: Now.AddMinutes(-1).ToUnixTimeMilliseconds()),
            Child("review", runStatus: "completed", started: Now.AddMinutes(-3),
                endedAt: Now.ToUnixTimeMilliseconds()),
            Child("launched-after-parent-ended", ChatActivity.Working, started: Now.AddMinutes(1)),
            Child("finished-before-handoff", runStatus: "completed",
                endedAt: Now.AddMinutes(-3).AddSeconds(-1).ToUnixTimeMilliseconds()),
            Child("older-one", runStatus: "completed", endedAt: Now.AddMinutes(-10).ToUnixTimeMilliseconds()),
            Child("older-two", runStatus: "completed", endedAt: Now.AddMinutes(-10).ToUnixTimeMilliseconds()),
            Child("foreign", ChatActivity.Working) with { ParentSessionKey = "other" },
            Child("archived", ChatActivity.Working) with { IsArchived = true },
        };

        var wait = Assert.IsType<ChatSubagentWaitPresentation>(
            ChatSubagentPresentation.ProjectWait(parent, timeline, children, metadata));

        Assert.Equal(["ordinary", "crabbox", "launched-after-parent-ended", "review", "design"],
            wait.Sessions.Select(child => child.Id));
        Assert.Equal(Now.AddMinutes(-3).ToUnixTimeMilliseconds(), wait.HandoffStartTimestampMs);
        Assert.Equal(Now.AddMinutes(-2), wait.WaitStartedAt);
        Assert.Equal("parent-run", wait.RunId);
        var progress = ChatRunProgressProjection.Project(timeline, awaitingSubagents: true, subagentWait: wait)!;
        Assert.Same(wait, progress.SubagentWait);
        Assert.Equal(wait.WaitStartedAt, progress.StartedAt);
        Assert.Null(progress.OutputTokens);
    }

    [Fact]
    public void HandoffElapsedUsesParentEndAndIncompletePausedRosterKeepsTheClockRunning()
    {
        var (parent, timeline, metadata) = Handoff();
        var paused = Child("paused", runStatus: "completed",
            endedAt: Now.AddDays(-1).ToUnixTimeMilliseconds(), subagentRunState: "paused");
        var completed = Child("completed", runStatus: "completed",
            endedAt: Now.ToUnixTimeMilliseconds());
        var pausedWait = ChatSubagentPresentation.ProjectWait(parent, timeline, [paused, completed], metadata)!;
        var pausedProgress = ChatRunProgressProjection.Project(
            timeline, awaitingSubagents: true, subagentWait: pausedWait)!;

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(parent.EndedAt!.Value), pausedWait.WaitStartedAt);
        Assert.Equal(pausedWait.WaitStartedAt, pausedProgress.StartedAt);
        Assert.True(ChatRunProgressProjection.NeedsClock(pausedProgress, Now));

        var background = paused with { Id = "background", BackgroundProcessCount = 1 };
        var backgroundWait = ChatSubagentPresentation.ProjectWait(parent, timeline, [background], metadata)!;
        var backgroundProgress = ChatRunProgressProjection.Project(
            timeline, awaitingSubagents: true, subagentWait: backgroundWait)!;

        Assert.True(ChatRunProgressProjection.NeedsClock(backgroundProgress, Now));
    }

    [Fact]
    public void WaitSortsByWebAttentionPriorityThenLaunchTimeAndLeavesUnknownOutcomesUnclassified()
    {
        var (parent, timeline, metadata) = Handoff();
        var wait = ChatSubagentPresentation.ProjectWait(parent, timeline, [
            Child("running", ChatActivity.Working, started: Now.AddMinutes(-5)),
            Child("answer", ChatActivity.AwaitingInput, started: Now.AddMinutes(-4)),
            Child("failed", runStatus: "failed", started: Now.AddMinutes(-3),
                endedAt: Now.ToUnixTimeMilliseconds()),
            Child("unknown", started: Now.AddMinutes(-3), endedAt: Now.ToUnixTimeMilliseconds()),
            Child("approval", ChatActivity.AwaitingPermission, started: Now.AddMinutes(-2).AddSeconds(-1)),
            Child("paused", runStatus: "completed", started: Now.AddMinutes(-2),
                endedAt: Now.AddMinutes(-10).ToUnixTimeMilliseconds(), subagentRunState: "paused"),
            Child("background", runStatus: "failed", started: Now.AddMinutes(-1).AddSeconds(-30),
                endedAt: Now.ToUnixTimeMilliseconds(), subagentRunState: "paused", backgroundProcessCount: 1),
            Child("stopped", runStatus: "completed", started: Now.AddMinutes(-1).AddSeconds(-15),
                endedAt: Now.ToUnixTimeMilliseconds()) with { LastRunStopped = true },
            Child("done", runStatus: "completed", started: Now.AddMinutes(-1),
                endedAt: Now.ToUnixTimeMilliseconds()),
            Child("queued", runStatus: "queued", started: Now.AddMinutes(-2).AddSeconds(-30)),
            Child("unplaced", ChatActivity.Working),
        ], metadata)!;

        Assert.Equal([
            "answer", "approval", "paused", "failed", "unplaced", "running", "queued",
            "background", "stopped", "unknown", "done",
        ],
            wait.Sessions.Select(child => child.Id));
        Assert.Equal(ChatSubagentStatus.Ended,
            ChatSubagentPresentation.Classify(wait.Sessions.Single(child => child.Id == "unknown")));
    }

    [Fact]
    public void PendingChildQuestionUsesItsSessionAndAgentIdentityAcrossTurns()
    {
        var (parent, timeline, metadata) = Handoff();
        var child = Child("worker", ChatActivity.Working) with
        {
            AgentId = "worker-agent",
        };
        var terminalChild = child with { LastRunId = "worker-run" };
        GatewayQuestionRequest Request(string id, string? sessionKey, string? runId,
            string status = "pending", string? agentId = "worker-agent") =>
            new(id, sessionKey, agentId, runId, Now.ToUnixTimeMilliseconds(),
                Now.AddMinutes(5).ToUnixTimeMilliseconds(), status, []);
        ChatSubagentStatus Project(GatewayQuestionRequest request, ChatThread? session = null)
        {
            var questions = new ChatQuestionSnapshot([new(request)], true, null);
            var wait = ChatSubagentPresentation.ProjectWait(parent, timeline, [session ?? child], metadata, questions)!;
            return ChatSubagentPresentation.Classify(Assert.Single(wait.Sessions));
        }

        Assert.Equal(ChatSubagentStatus.AwaitingAnswer, Project(Request("matching", "worker", "worker-run")));
        Assert.Equal(ChatSubagentStatus.Working, Project(Request("other-session", "other", "worker-run")));
        Assert.Equal(ChatSubagentStatus.Working,
            Project(Request("other-agent", "worker", "worker-run", agentId: "other-agent")));
        Assert.Equal(ChatSubagentStatus.AwaitingAnswer,
            Project(Request("other-run", "worker", "old-run"), terminalChild with
            {
                Activity = ChatActivity.Idle,
                RunStatus = "completed",
                SubagentRunState = "paused",
            }));
        Assert.Equal(ChatSubagentStatus.Working, Project(Request("terminal", "worker", "worker-run", "answered")));
        Assert.Equal(ChatSubagentStatus.Working, Project(Request("unscoped", null, "worker-run")));
    }

    [Fact]
    public void WaitOrdersByStableSessionCreationBeforeRunStart()
    {
        var (parent, timeline, metadata) = Handoff();
        var wait = ChatSubagentPresentation.ProjectWait(parent, timeline, [
            Child("created-first", ChatActivity.AwaitingInput, started: Now.AddMinutes(-3)) with
                { SessionCreatedAtMs = Now.AddDays(-2).ToUnixTimeMilliseconds() },
            Child("created-second", ChatActivity.AwaitingInput, started: Now.AddMinutes(-4)) with
                { SessionCreatedAtMs = Now.AddDays(-1).ToUnixTimeMilliseconds() },
        ], metadata)!;

        Assert.Equal(["created-first", "created-second"], wait.Sessions.Select(child => child.Id));
    }

    [Fact]
    public void WaitRequiresConfirmedCurrentRunAndProducerTiming()
    {
        var (parent, timeline, metadata) = Handoff();
        ChatThread[] children = [Child("running", ChatActivity.Working)];
        Assert.Null(ChatSubagentPresentation.ProjectWait(parent, timeline, children, null));
        Assert.Null(ChatSubagentPresentation.ProjectWait(parent with { EndedAt = null }, timeline, children, metadata));
        Assert.Null(ChatSubagentPresentation.ProjectWait(parent with
        {
            CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(metadata["yield"].HandoffStartTimestampMs!.Value),
        }, timeline, children, metadata));
        Assert.NotNull(ChatSubagentPresentation.ProjectWait(
            parent with { LastRunId = "gateway-client-run-id" }, timeline, children, metadata));
        var activeSameRun = timeline with { TurnActive = true };
        var activeWait = ChatSubagentPresentation.ProjectWait(parent, activeSameRun, children, metadata);
        Assert.NotNull(activeWait);
        var activeProgress = ChatRunProgressProjection.Project(
            activeSameRun, awaitingSubagents: true, subagentWait: activeWait);
        Assert.Equal("Waiting for subagents", activeProgress?.Label);
        Assert.True(activeProgress?.Active);
        Assert.Same(activeWait, activeProgress?.SubagentWait);
        Assert.Null(ChatSubagentPresentation.ProjectWait(parent,
            timeline with { TurnActive = true, RunUsage = null }, children, metadata));
        Assert.NotNull(ChatSubagentPresentation.ProjectWait(parent,
            timeline with { RunUsage = new("new-run") }, children, metadata));
        Assert.Null(ChatSubagentPresentation.ProjectWait(parent,
            timeline with { TurnActive = true, RunUsage = new("new-run") }, children, metadata));
        var resumedProgress = ChatRunProgressProjection.Project(
            timeline with { TurnActive = true, RunUsage = new("new-run") }, awaitingSubagents: true);
        Assert.Equal("Working", resumedProgress?.Label);
        Assert.False(resumedProgress?.Waiting);
        Assert.Null(ChatSubagentPresentation.ProjectWait(parent, timeline, children,
            new Dictionary<string, ChatEntryMetadata>
            {
                ["yield"] = metadata["yield"] with
                {
                    HandoffStartTimestampMs = null,
                    HandoffStartFromProducer = false,
                },
            }));
        Assert.Null(ChatSubagentPresentation.ProjectWait(parent, timeline, children,
            new Dictionary<string, ChatEntryMetadata> { ["yield"] = new(Now.AddMinutes(-10), null) }));
        Assert.Null(ChatSubagentPresentation.ProjectWait(parent, timeline, children,
            new Dictionary<string, ChatEntryMetadata> { ["yield"] = new(Now, null) }));
        foreach (var unconfirmed in new[]
        {
            timeline.Entries[0] with { ToolResult = ChatToolCallStatus.Error },
            timeline.Entries[0] with { HandoffReceipt = null },
        })
            Assert.Null(ChatSubagentPresentation.ProjectWait(parent,
                timeline with { Entries = [unconfirmed] }, children, metadata));
    }

    [Fact]
    public void WaitRowsFollowCompletionAndLeaveWhenTheParentResumes()
    {
        var (parent, timeline, metadata) = Handoff();
        var child = Child("work", ChatActivity.Working);
        var active = ChatSubagentPresentation.ProjectWait(parent, timeline, [child], metadata)!;
        Assert.Equal(ChatSubagentStatus.Working,
            ChatSubagentPresentation.ClassifyHandoffChild(Assert.Single(active.Sessions)));
        var done = ChatSubagentPresentation.ProjectWait(parent, timeline,
            [child with { Activity = ChatActivity.Idle, RunStatus = "done", EndedAt = Now.ToUnixTimeMilliseconds() }],
            metadata)!;
        Assert.Equal(ChatSubagentStatus.Done,
            ChatSubagentPresentation.ClassifyHandoffChild(Assert.Single(done.Sessions)));
        Assert.Null(ChatSubagentPresentation.ProjectWait(parent with { WaitingForSubagents = false },
            timeline, [child], metadata));
        Assert.NotNull(ChatSubagentPresentation.ProjectWait(parent with { WaitingForSubagents = false },
            timeline, [child with
            {
                Activity = ChatActivity.Idle,
                RunStatus = "failed",
                SubagentRunState = "paused",
            }], metadata));
        Assert.Null(ChatSubagentPresentation.ProjectWait(parent with
        {
            WaitingForSubagents = false,
            Activity = ChatActivity.Working,
        }, timeline, [child], metadata));
        Assert.Null(ChatSubagentPresentation.ProjectWait(null, timeline, [child], metadata));
        Assert.Null(ChatRunProgressProjection.Project(timeline, awaitingSubagents: true,
            awaitingQuestion: true, subagentWait: active)!.SubagentWait);
        Assert.Equal("Waiting for subagents",
            ChatRunProgressProjection.Project(timeline, subagentWait: active)?.Label);
    }

    [Theory]
    [InlineData(ChatTimelineItemKind.User)]
    [InlineData(ChatTimelineItemKind.Assistant)]
    public void LaterTranscriptActivityInvalidatesAStaleHandoff(ChatTimelineItemKind kind)
    {
        var (parent, timeline, metadata) = Handoff();
        var continued = new ChatTimelineItem("continued", kind, "The conversation continued.");

        Assert.Null(ChatSubagentPresentation.ProjectWait(
            parent,
            timeline with { Entries = timeline.Entries.Add(continued) },
            [Child("working", ChatActivity.Working)],
            metadata));
    }

    [Fact]
    public void ParentFlagFalseRequiresYieldedChildEvidence()
    {
        var (parent, timeline, metadata) = Handoff();
        parent = parent with { WaitingForSubagents = false };

        Assert.Null(ChatSubagentPresentation.ProjectWait(
            parent, timeline, [Child("working", ChatActivity.Working)], metadata));
        Assert.Null(ChatSubagentPresentation.ProjectWait(
            parent, timeline, [Child("queued", runStatus: "queued")], metadata));
        Assert.NotNull(ChatSubagentPresentation.ProjectWait(
            parent, timeline, [Child("paused", runStatus: "failed", subagentRunState: "paused")], metadata));
    }

    [Fact]
    public void MissingWaitProjectionKeepsTheParentTurnStartForElapsedTime()
    {
        var timeline = ChatTimelineState.Initial() with { TurnStartedAt = Now.AddMinutes(-2) };
        var progress = ChatRunProgressProjection.Project(timeline, awaitingSubagents: true);

        Assert.Equal(timeline.TurnStartedAt, progress?.StartedAt);
    }

    private static (ChatThread Parent, ChatTimelineState Timeline,
        IReadOnlyDictionary<string, ChatEntryMetadata> Metadata) Handoff()
    {
        var parent = new ChatThread
        {
            Id = "parent", Title = "Parent", WaitingForSubagents = true, LastRunId = "parent-run",
            CreatedAt = Now.AddMinutes(-5), EndedAt = Now.AddMinutes(-2).ToUnixTimeMilliseconds(),
        };
        var timeline = ChatTimelineState.Initial() with
        {
            HistoryLoaded = true,
            Entries = [new("yield", ChatTimelineItemKind.ToolCall, "", ToolName: "sessions_yield",
                ToolCallId: "yield-call", ToolRunId: "parent-run", ToolResult: ChatToolCallStatus.Success,
                HandoffInput: new("sessions_yield", false), HandoffReceipt: new("sessions_yield", "Waiting."))],
            RunUsage = new("parent-run", 4729),
        };
        return (parent, timeline, new Dictionary<string, ChatEntryMetadata>
        {
            ["yield"] = new(Now.AddMinutes(-4), null)
            {
                HandoffStartTimestampMs = Now.AddMinutes(-3).ToUnixTimeMilliseconds(),
            },
        });
    }
}
