using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClaw.Shared.Sessions;
using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests;

public sealed class ChatPlacementHistoryProjectionTests
{
    [Fact]
    public void ChildActivityRequiresLiveFactsAndKeepsExactParentIdentity()
    {
        var input = Input(ConnectionStatus.Connected) with
        {
            Sessions =
            [
                new() { Key = "parent", HasActiveRun = false, HasActiveSubagentRun = true },
                new() { Key = "child", ParentSessionKey = "parent", HasActiveRun = true, CurrentActivity = "Checking results" },
                new() { Key = "old", ParentSessionKey = "PARENT", HasActiveRun = false, CurrentActivity = "Stale activity" },
            ],
        };
        var threads = ChatSnapshotProjector.Project(input).Threads;
        Assert.True(threads[0].WaitingForSubagents);
        Assert.Equal("parent", threads[1].ParentSessionKey);
        Assert.Equal("Checking results", threads[1].CurrentActivity);
        Assert.Null(threads[2].CurrentActivity);
    }

    [Fact]
    public void Project_CopiesOnlyTheReportedWorktreeAsKnownDetails()
    {
        var snapshot = ChatSnapshotProjector.Project(Input(ConnectionStatus.Connected) with
        {
            Sessions =
            [
                new()
                {
                    Key = "main",
                    Worktree = new SessionWorktreeInfo
                    {
                        RepoRoot = @"D:\projects\repo",
                        Branch = "feature/session-details",
                    },
                    ExecNode = "runner-7",
                },
                new() { Key = "node-only", ExecNode = "runner-7" },
            ],
        });

        var main = snapshot.Threads.Single(thread => thread.Id == "main");
        Assert.Equal(@"D:\projects\repo", main.Repository);
        Assert.Equal("feature/session-details", main.Branch);
        Assert.Null(main.HostName);
        Assert.True(ChatSessionDetailsPresentation.HasEnvironment(main));
        // Like the web, an execution node alone cannot tell the Gateway host from another computer.
        Assert.False(ChatSessionDetailsPresentation.HasEnvironment(snapshot.Threads.Single(thread => thread.Id == "node-only")));
    }

    [Theory]
    [InlineData(null, "Paused")]
    [InlineData(1, "Background")]
    public void ConfirmedHandoffProjectsYieldedChildrenWithoutActiveSubagentFlag(
        int? backgroundProcessCount, string expectedStatus)
    {
        var started = DateTimeOffset.FromUnixTimeSeconds(100);
        var yielded = started.AddMinutes(1);
        var ended = started.AddMinutes(2);
        var snapshot = ChatSnapshotProjector.Project(Input(ConnectionStatus.Connected) with
        {
            Sessions =
            [
                new SessionInfo
                {
                    Key = "main", IsMain = true, HasActiveRun = false, HasActiveSubagentRun = false,
                    Status = "done", StartedAt = started.UtcDateTime, EndedAt = ended.ToUnixTimeMilliseconds(),
                },
                new SessionInfo
                {
                    Key = "child", ParentSessionKey = "main", Classification = "subagent",
                    HasActiveRun = false, Status = "done", SubagentRunState = "paused",
                    BackgroundProcessCount = backgroundProcessCount,
                    StartedAt = started.AddSeconds(30).UtcDateTime,
                    EndedAt = ended.AddSeconds(-30).ToUnixTimeMilliseconds(),
                },
            ],
        });
        var parent = snapshot.Threads.Single(thread => thread.Id == "main");
        Assert.False(parent.WaitingForSubagents);

        var timeline = ChatTimelineState.Initial() with
        {
            Entries =
            [
                new("yield", ChatTimelineItemKind.ToolCall, "", ToolName: "sessions_yield",
                    ToolCallId: "yield-call", ToolRunId: "parent-run", ToolResult: ChatToolCallStatus.Success,
                    HandoffInput: new("sessions_yield", false),
                    HandoffReceipt: new("sessions_yield", "Waiting.")),
            ],
            RunUsage = new("parent-run"),
        };
        var metadata = new Dictionary<string, ChatEntryMetadata>
        {
            ["yield"] = new(yielded, null) { HandoffStartTimestampMs = yielded.ToUnixTimeMilliseconds() },
        };

        var wait = Assert.IsType<ChatSubagentWaitPresentation>(
            ChatSubagentPresentation.ProjectWait(parent, timeline, snapshot.Threads, metadata));

        Assert.Equal(expectedStatus,
            ChatSubagentPresentation.ClassifyHandoffChild(Assert.Single(wait.Sessions)).ToString());
    }

    [Theory]
    [InlineData("agent:main:subagent:child", null, true)]
    [InlineData("agent:research:worker", "subagent", true)]
    [InlineData("agent:main:cron:job", "cron", false)]
    [InlineData("agent:main:fork", "custom", false)]
    public void ChildPanelDistinguishesSubagentsFromOtherParentLinkedSessions(
        string key, string? classification, bool isSubagent)
    {
        var snapshot = ChatSnapshotProjector.Project(Input(ConnectionStatus.Connected) with
        {
            Sessions = [new() { Key = key, ParentSessionKey = "parent", Classification = classification }],
        });
        Assert.Equal(isSubagent, Assert.Single(snapshot.Threads).IsSubagent);
    }

    [Theory]
    [InlineData("done", true, "Stopped")]
    [InlineData("done", false, "Done")]
    [InlineData("unknown", false, "Ended")]
    public void SubagentOutcomeKeepsAbortedRunsOutOfSuccess(string status, bool aborted, string expected)
    {
        var snapshot = ChatSnapshotProjector.Project(Input(ConnectionStatus.Connected) with
        {
            Sessions = [new() { Key = "agent:main:subagent:child", ParentSessionKey = "parent",
                HasActiveRun = false, Status = status, AbortedLastRun = aborted }],
        });
        Assert.Equal(expected, ChatSubagentPresentation.Classify(Assert.Single(snapshot.Threads)).ToString());
    }

    [Fact]
    public void OlderHistoryPreservesActiveRowsAndRevisionWhileRetiringResetCursor()
    {
        var history = new ChatHistoryState();
        var token = history.CreateCommitToken("main", 0);
        history.MarkCommitted(token, "instance", "older-1");
        Assert.Equal(new ChatHistoryPageRequest("older-1", "instance"), history.OlderPage("main"));
        var revision = history.Revision("main");
        history.MarkCommitted(token, "instance", "older-2", olderPage: true);
        Assert.Equal(revision, history.Revision("main"));
        history.ClearSessionForReset("main");
        Assert.Null(history.OlderPage("main"));
        Assert.Empty(history.SnapshotOlderHistoryThreads());

        var prior = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatMessageDeltaEvent("Active answer"));
        var active = Assert.Single(prior.Entries);
        var earlier = ChatTimelineReducer.Apply(ChatTimelineState.Initial(), new ChatUserMessageEvent("Older question"));
        var (merged, _) = ChatHistoryState.PrependOlderPage(new("instance", earlier,
            new Dictionary<string, ChatEntryMetadata>(), 0), prior, new Dictionary<string, ChatEntryMetadata>());
        Assert.Equal(["Older question", "Active answer"], merged.Entries.Select(entry => entry.Text));
        Assert.Same(active, merged.Entries[1]);
        Assert.Equal(prior.ActiveAssistantId, merged.ActiveAssistantId);
        Assert.True(merged.TurnActive);
        Assert.Equal(2, merged.Entries.Select(entry => entry.Id).Distinct().Count());
    }

    [Fact]
    public void HistoryState_SnapshotDoesNotExposeMutableLoadedThreads()
    {
        var history = new ChatHistoryState();
        history.MarkCommitted(history.CreateCommitToken("main", 0), sessionId: null);
        var committed = history.SnapshotCurrentHistoryThreads();

        history.AdvanceConnectionGeneration(clearLoaded: true);

        Assert.Contains("main", committed);
        Assert.Empty(history.SnapshotCurrentHistoryThreads());
    }

    [Fact]
    public void Project_CopiesCurrentHistoryThreadsWithExactSessionKeys()
    {
        var currentHistory = new HashSet<string> { "main" };
        var snapshot = ChatSnapshotProjector.Project(Input(ConnectionStatus.Connected, currentHistory));

        currentHistory.Clear();
        currentHistory.Add("other");

        Assert.Equal("main", Assert.Single(snapshot.CurrentHistoryThreads!));
        Assert.False(snapshot.CurrentHistoryThreads!.Contains("MAIN"));
    }

    [Theory]
    [InlineData(ConnectionStatus.Disconnected)]
    [InlineData(ConnectionStatus.Connecting)]
    [InlineData(ConnectionStatus.Error)]
    public void Project_NonconnectedStateDoesNotExposeHistoryAuthority(ConnectionStatus status)
    {
        var snapshot = ChatSnapshotProjector.Project(Input(status, new HashSet<string> { "main" }));

        Assert.Empty(snapshot.CurrentHistoryThreads!);
        Assert.True(snapshot.Timelines["main"].HistoryLoaded);
        Assert.Empty(snapshot.Timelines["main"].Entries);
    }

    [Fact]
    public void Project_MissingHistoryAuthorityDoesNotTrustCachedEmptyHistory()
    {
        var snapshot = ChatSnapshotProjector.Project(Input(ConnectionStatus.Connected));

        Assert.Empty(snapshot.CurrentHistoryThreads!);
        Assert.True(snapshot.Timelines["main"].HistoryLoaded);
        Assert.Empty(snapshot.Timelines["main"].Entries);
    }

    [Fact]
    public void ComposerInputs_FreshnessAndNewTargetParticipateInProjectionIdentity()
    {
        var inputs = new ChatComposerInputs(
            "connected", false, new ChatThread { Id = "main", Title = "Main" },
            [], null, false, [], null, false);

        Assert.False(inputs.PlacementHistoryReady);
        Assert.False(inputs.PlacementTargetIsNew);
        Assert.True(inputs.HasSameProjection(inputs with { }));
        Assert.False(inputs.HasSameProjection(inputs with { PlacementHistoryReady = true }));
        Assert.False(inputs.HasSameProjection(inputs with { PlacementTargetIsNew = true }));
    }

    [Fact]
    public void Root_RequiresExplicitHistoryAuthoritySeparateFromVisibleEmptiness()
    {
        // retirement_condition: replace this guard when root projection is executable without WinUI.
        var root = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "OpenClawReactorChatRoot.cs"));
        var start = root.IndexOf("var placementHistoryReady =", StringComparison.Ordinal);
        var end = root.IndexOf("var welcomeEligible =", start, StringComparison.Ordinal);
        var readiness = root[start..end];

        Assert.Contains("isGatewayConnected", readiness);
        Assert.Contains("isComposeOnly", readiness);
        Assert.Contains("snapshot.ComposeTarget.IsReady", readiness);
        Assert.Contains("string.Equals(snapshot.ComposeTarget.SessionKey, effectiveThread?.Id, StringComparison.Ordinal)", readiness);
        Assert.Contains("snapshot.CurrentHistoryThreads?.Contains(effectiveThread.Id) == true", readiness);
        Assert.DoesNotContain("HistoryLoaded", readiness);
        Assert.Contains("ShowPlacementPickers = !props.Compact && placementHistoryReady", root);
        Assert.Contains("&& mode == ReactorChatTimelineMode.Empty", root);
        Assert.Contains("PlacementHistoryReady = placementHistoryReady", root);
        Assert.Contains("PlacementTargetIsEmpty = isEmptyConversation", root);
        Assert.Contains("PlacementTargetIsNew = isComposeOnly", root);
    }

    private static ChatSnapshotProjectionInput Input(
        ConnectionStatus status,
        IReadOnlySet<string>? currentHistoryThreads = null) =>
        new(
            Sessions: [new SessionInfo { Key = "main", IsMain = true }],
            Timelines: new Dictionary<string, ChatTimelineState>
            {
                ["main"] = ChatTimelineState.Initial() with { HistoryLoaded = true }
            },
            TimelineGenerations: new Dictionary<string, long>(),
            HistoryRevisions: new Dictionary<string, long>(),
            QueuedMessages: new Dictionary<string, IReadOnlyList<ChatQueuedMessage>>(),
            SessionsListReceived: true,
            AvailableModels: [],
            ModelChoices: [],
            CommandCatalog: null,
            Status: status,
            MainSessionKey: "main",
            HasHandshakeSnapshot: true,
            RememberedDefaultThreadId: null,
            RememberedThreadTitle: null,
            RememberedModel: null,
            RememberedModelProvider: null,
            CurrentHistoryThreads: currentHistoryThreads);
}
