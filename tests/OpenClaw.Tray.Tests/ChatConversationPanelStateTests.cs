using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClaw.Shared.Dashboards;
using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests;

public sealed class ChatConversationPanelStateTests
{
    private readonly object _provider = new();
    private static ChatTimelineItem Tool(string id, string output = "output") =>
        new(id, ChatTimelineItemKind.ToolCall, "", ToolName: "read_file",
            ToolCallId: $"call-{id}", ToolRunId: "run", ToolOutput: output);
    private static ChatToolDetailRequest Request(string id) =>
        new("session", 2, id, "run", 3, $"call-{id}", "read_file");
    private void Bind(ChatConversationPanelState state, params ChatTimelineItem[] entries) =>
        state.Bind(_provider, "session", 1, 2, 3, entries, () => true);

    [Fact]
    public void Capture_PreservesSourceIdentityWithoutRetainingPayload()
    {
        Assert.Equal(new ChatToolDetailRequest("session", 2, "first", "run", 3, "call-first", "read_file"),
            ChatToolDetailRequest.Capture("session", 2, 3, Tool("first", "private output")));
    }

    [Fact]
    public void OpenAnotherTool_ReusesTheDetailsSlotAndReplacesOnlyItsIdentity()
    {
        var state = new ChatConversationPanelState();
        Bind(state, Tool("first"), Tool("second"));
        Assert.True(state.Open(Request("first"), state.Revision));
        Assert.True(state.Open(Request("first"), state.Revision));
        Assert.True(state.Open(Request("second"), state.Revision));
        Assert.Equal(["details"], state.Tabs);
        Assert.Equal("details", state.Selected);
        Assert.Equal(Request("second"), state.Details);
        state.Close("details");
        Assert.Empty(state.Tabs);
        Assert.Null(state.Selected);
        Assert.Null(state.Details);
        Assert.True(state.Open(Request("first"), state.Revision));
        Assert.Single(state.Tabs);
    }

    [Fact]
    public void FileTab_OpensOnlyForTheCurrentConnectedSessionAndClosesWithIt()
    {
        var state = new ChatConversationPanelState();
        var connected = true;
        state.Bind(_provider, "session", 1, 2, 3, [Tool("first")], () => true, subagentsCurrent: () => connected);
        var revision = state.Revision;
        Assert.False(state.OpenFile(new("other-session", "a.md"), revision));
        Assert.True(state.OpenFile(new("session", "a.md"), revision));
        Assert.True(state.OpenFile(new("session", "docs/b.md"), revision));
        Assert.Equal(["file"], state.Tabs);
        Assert.Equal(new ChatWorkspaceFileRequest("session", "docs/b.md"), state.File);
        Assert.Equal("b.md", state.File!.Name);
        state.Close("file");
        Assert.Null(state.File);
        Assert.True(state.OpenFile(new("session", "a.md"), revision));
        connected = false;
        state.Bind(_provider, "session", 1, 2, 3, [Tool("first")], () => true, subagentsCurrent: () => connected);
        Assert.Empty(state.Tabs);
        Assert.Null(state.File);
        Assert.False(state.OpenFile(new("session", "a.md"), state.Revision));
        connected = true;
        state.Bind(_provider, "next-session", 1, 2, 3, [], () => true, subagentsCurrent: () => connected);
        Assert.False(state.OpenFile(new("next-session", "a.md"), revision));
    }

    [Fact]
    public void FileTab_SurvivesAHistoryReloadButNotANewConnection()
    {
        var state = new ChatConversationPanelState();
        state.Bind(_provider, "session", 1, 2, 3, [Tool("first")], () => true, subagentsCurrent: () => true);
        Assert.True(state.OpenFile(new("session", "a.md"), state.Revision));
        state.Bind(_provider, "session", 1, 2, 4, [Tool("first")], () => true, subagentsCurrent: () => true);
        Assert.Equal(["file"], state.Tabs);
        Assert.Equal(new ChatWorkspaceFileRequest("session", "a.md"), state.File);
        state.Bind(_provider, "session", 2, 2, 4, [Tool("first")], () => true, subagentsCurrent: () => true);
        Assert.Empty(state.Tabs);
        Assert.Null(state.File);
    }

    [Fact]
    public void FileTab_ReopeningTheSameFileRemountsItsBodyForAFreshRead()
    {
        var state = new ChatConversationPanelState();
        state.Bind(_provider, "session", 1, 2, 3, [Tool("first")], () => true, subagentsCurrent: () => true);
        Assert.Null(state.FileBodyKey);
        Assert.True(state.OpenFile(new("session", "a.md"), state.Revision));
        var first = state.FileBodyKey;
        Assert.True(state.OpenSubagents(state.Revision));
        Assert.Equal(first, state.FileBodyKey);
        Assert.True(state.OpenFile(new("session", "a.md"), state.Revision));
        Assert.NotEqual(first, state.FileBodyKey);
    }

    [Fact]
    public void FilesListAndFilePreviewKeepDistinctHistoryAndConnectionLifetimes()
    {
        var state = new ChatConversationPanelState();
        var connected = true;
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, subagentsCurrent: () => connected);
        Assert.True(state.OpenFiles(state.Revision));
        Assert.True(state.OpenFile(new("session", "a.md"), state.Revision));
        Assert.Equal(["files", "file"], state.Tabs);
        var body = state.FileBodyKey;

        state.Bind(_provider, "session", 1, 2, 4, [], () => true, subagentsCurrent: () => connected);
        Assert.Equal(["file"], state.Tabs);
        Assert.Equal(body, state.FileBodyKey);
        Assert.True(state.OpenFiles(state.Revision));

        connected = false;
        state.Bind(_provider, "session", 1, 2, 4, [], () => true, subagentsCurrent: () => connected);
        Assert.Empty(state.Tabs);
        Assert.Null(state.File);
    }

    [Fact]
    public void Reorder_AdoptsOnlyAPermutationOfOpenTabsAndKeepsSelection()
    {
        var state = new ChatConversationPanelState();
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, subagentsCurrent: () => true);
        Assert.True(state.OpenFiles(state.Revision));
        Assert.True(state.OpenFile(new("session", "a.md"), state.Revision));
        var revision = state.Revision;
        var changes = 0;
        state.Changed += () => changes++;

        Assert.False(state.Reorder(["file"]));
        Assert.False(state.Reorder(["file", "details"]));
        Assert.False(state.Reorder(["files", "file"]));
        Assert.Equal(0, changes);

        Assert.True(state.Reorder(["file", "files"]));
        Assert.Equal(["file", "files"], state.Tabs);
        Assert.Equal("file", state.Selected);
        Assert.Equal(revision, state.Revision);
        Assert.Equal(1, changes);
        state.Close("file");
        Assert.Equal(["files"], state.Tabs);
        Assert.Equal("files", state.Selected);
    }

    [Fact]
    public void SubagentsSharesTheTabStripWithoutReplacingToolDetails()
    {
        var state = new ChatConversationPanelState();
        state.Bind(_provider, "session", 1, 2, 3, [Tool("first")], () => true,
            subagentsCurrent: () => true);
        Assert.True(state.Open(Request("first"), state.Revision));
        Assert.True(state.OpenSubagents(state.Revision));
        Assert.True(state.OpenSubagents(state.Revision));
        Assert.Equal(["details", "subagents"], state.Tabs);
        Assert.Equal("subagents", state.Selected);
        Assert.Equal(Request("first"), state.Details);
        state.Select("details");
        Assert.Equal("details", state.Selected);
        state.Close("details");
        Assert.Equal(["subagents"], state.Tabs);
        Assert.Equal("subagents", state.Selected);
        Assert.Null(state.Details);
        state.Close("subagents");
        Assert.Empty(state.Tabs);
    }

    [Fact]
    public void PhysicalSessionChange_RetiresSessionTabsButKeepsAFileOnTheSameConnection()
    {
        var state = new ChatConversationPanelState();
        void BindSession(string sessionId, long resetGeneration) =>
            state.Bind(_provider, "session", 1, 2, 3, [Tool("first")], () => true,
                subagentsCurrent: () => true, sessionId: sessionId, resetGeneration: resetGeneration);

        BindSession("physical-session", 1);
        Assert.True(state.Open(Request("first"), state.Revision));
        Assert.True(state.OpenSubagents(state.Revision));
        Assert.True(state.OpenFiles(state.Revision));
        Assert.True(state.OpenFile(new("session", "a.md"), state.Revision));
        var revision = state.Revision;

        BindSession("physical-session", 1);
        Assert.Equal(["details", "subagents", "files", "file"], state.Tabs);
        Assert.Equal(revision, state.Revision);

        BindSession("physical-session", 2);
        Assert.Equal(["file"], state.Tabs);
        Assert.Null(state.Details);
        Assert.False(state.Open(Request("first"), revision));

        revision = state.Revision;
        Assert.True(state.OpenSubagents(revision));
        BindSession("replacement-session", 2);
        Assert.Equal(["file"], state.Tabs);
        Assert.False(state.OpenSubagents(revision));
    }

    [Fact]
    public void SubagentsUsesCurrentConnectionAdmissionWithoutWeakeningToolProfileAdmission()
    {
        var state = new ChatConversationPanelState();
        var connected = true;
        state.Bind(_provider, "session", 1, 2, 3, [Tool("first")], () => false,
            subagentsCurrent: () => connected);
        var revision = state.Revision;
        Assert.True(state.OpenSubagents(revision));
        Assert.False(state.Open(Request("first"), revision));
        connected = false;
        Assert.False(state.OpenSubagents(revision));
        state.Bind(_provider, "session", 1, 2, 3, [Tool("first")], () => false,
            subagentsCurrent: () => connected);
        Assert.Empty(state.Tabs);
        Assert.Null(state.Selected);
        state.Invalidate();
        connected = true;
        state.Bind(_provider, "session", 1, 2, 3, [Tool("first")], () => true,
            subagentsCurrent: () => connected);
        Assert.False(state.OpenSubagents(revision));
    }

    [Fact]
    public void FilesSharesTheConnectionAdmissionAndRetiresWithIt()
    {
        var state = new ChatConversationPanelState();
        var connected = true;
        state.Bind(_provider, "session", 1, 2, 3, [Tool("first")], () => false,
            subagentsCurrent: () => connected);
        var revision = state.Revision;
        Assert.True(state.OpenSubagents(revision));
        Assert.True(state.OpenFiles(revision));
        Assert.Equal(["subagents", "files"], state.Tabs);
        Assert.Equal("files", state.Selected);
        connected = false;
        Assert.False(state.OpenFiles(revision));
        state.Bind(_provider, "session", 1, 2, 3, [Tool("first")], () => false,
            subagentsCurrent: () => connected);
        Assert.Empty(state.Tabs);
        Assert.Null(state.Selected);
    }

    private static SessionFileList FileList(params string[] paths) => new()
    {
        Key = "session",
        Root = @"C:\repo",
        Files = paths.Select(path => new SessionFileEntry { Path = path, Kind = "modified" }).ToArray(),
    };

    private static Func<string, Task<SessionFileList>> Reads(List<(string Session, TaskCompletionSource<SessionFileList> Result)> reads) =>
        session =>
        {
            var result = new TaskCompletionSource<SessionFileList>();
            reads.Add((session, result));
            return result.Task;
        };

    [Fact]
    public Task SessionFiles_DiscardsTheResultOfAReplacedSession() => Task.Run(() =>
    {
        var files = new ChatSessionFilesState();
        var reads = new List<(string Session, TaskCompletionSource<SessionFileList> Result)>();
        var load = Reads(reads);
        files.Bind("a", 1, 1, 1, false, load);
        files.Bind("b", 1, 1, 1, false, load);
        Assert.Equal(["a", "b"], reads.Select(read => read.Session));
        reads[0].Result.SetResult(FileList("old.cs"));
        Assert.Equal(ChatSessionFilesStatus.Loading, files.Status);
        Assert.Equal(0, files.FileCount);
        reads[1].Result.SetResult(FileList("src/new.cs"));
        Assert.Equal(ChatSessionFilesStatus.Loaded, files.Status);
        Assert.Equal("src/new.cs", Assert.Single(files.Rows).RelativePath);
        // A reset keeps the key but starts a new timeline, so its pre-reset read is stale.
        files.Bind("b", 1, 2, 1, false, load);
        Assert.Equal(0, files.FileCount);
        files.Bind("b", 1, 3, 1, false, load);
        reads[2].Result.SetResult(FileList("pre-reset.cs"));
        Assert.Equal(0, files.FileCount);
        reads[3].Result.SetResult(FileList("kept.cs"));
        Assert.Equal(1, files.FileCount);
        // A checkpoint restore replaces history under the same key, connection and timeline.
        files.Bind("b", 1, 3, 2, false, load);
        Assert.Equal(0, files.FileCount);
        Assert.Equal(5, reads.Count);
        reads[4].Result.SetResult(FileList("restored.cs"));
        Assert.Equal("restored.cs", Assert.Single(files.Rows).RelativePath);
        files.Bind(null, 1, 1, 1, false, null);
        Assert.Equal(0, files.FileCount);
    });

    [Fact]
    public Task SessionFiles_ReloadsOnceWhenARunEndsAndKeepsTheListOnFailure() => Task.Run(() =>
    {
        var files = new ChatSessionFilesState();
        var reads = new List<(string Session, TaskCompletionSource<SessionFileList> Result)>();
        var load = Reads(reads);
        files.Bind("session", 1, 1, 1, true, load);
        reads[0].Result.SetResult(FileList("a.cs"));
        files.Bind("session", 1, 1, 1, true, load);
        Assert.Single(reads);
        files.Bind("session", 1, 1, 1, false, load);
        Assert.Equal(2, reads.Count);
        files.Refresh();
        files.Refresh();
        Assert.Equal(2, reads.Count);
        reads[1].Result.SetException(new InvalidOperationException("closed"));
        Assert.Equal(3, reads.Count);
        Assert.Equal(1, files.FileCount);
        reads[2].Result.SetResult(FileList("a.cs", "b.cs"));
        Assert.Equal(ChatSessionFilesStatus.Loaded, files.Status);
        Assert.Equal(2, files.FileCount);
    });

    [Fact]
    public void SessionFiles_CountsOnlySessionFilesNotTheWorkspaceRootListing()
    {
        var files = new ChatSessionFilesState();
        var list = FileList("src/Parser.cs");
        // sessions.files.list also lists the workspace root when no path is requested.
        list.Browser = new SessionFileBrowser
        {
            Path = "",
            Entries =
            [
                new SessionFileBrowserEntry { Path = "README.md", Name = "README.md", SessionKind = "read" },
                new SessionFileBrowserEntry { Path = "package.json", Name = "package.json" },
                new SessionFileBrowserEntry { Path = "src", Name = "src", Kind = "directory" },
            ],
        };
        files.Bind("session", 1, 1, 1, false, _ => Task.FromResult(list));
        Assert.Equal(["README.md", "src/Parser.cs"], files.Rows.Select(row => row.RelativePath).Order(StringComparer.Ordinal));
        Assert.Equal(2, files.FileCount);
    }

    [Fact]
    public void SessionFiles_SynchronousResultUpdatesDuringBindWithoutRaisingChanged()
    {
        var files = new ChatSessionFilesState();
        var changes = 0;
        files.Changed += () => changes++;
        var before = files.Version;
        files.Bind("session", 1, 1, 1, false, _ => Task.FromResult(FileList("a.cs")));
        Assert.Equal(ChatSessionFilesStatus.Loaded, files.Status);
        Assert.Equal(1, files.FileCount);
        Assert.Equal(0, changes);
        // The version is the render-time signal that redraws the pill and tab.
        Assert.True(files.Version > before);
        files.Refresh();
        Assert.Equal(2, changes);
    }

    [Fact]
    public Task SessionFiles_QueuedAutomaticReadStopsAfterUnsupportedButQueuedRefreshRuns() => Task.Run(() =>
    {
        var files = new ChatSessionFilesState();
        var reads = new List<(string Session, TaskCompletionSource<SessionFileList> Result)>();
        var load = Reads(reads);
        files.Bind("session", 1, 1, 1, true, load);
        files.Bind("session", 1, 1, 1, false, load);
        Assert.Single(reads);
        reads[0].Result.SetResult(new SessionFileList { Key = "session", IsSupported = false });
        Assert.Single(reads);
        Assert.Equal(ChatSessionFilesStatus.Unsupported, files.Status);
        files.Refresh();
        files.Refresh();
        Assert.Equal(2, reads.Count);
        reads[1].Result.SetResult(new SessionFileList { Key = "session", IsSupported = false });
        Assert.Equal(3, reads.Count);
    });

    [Fact]
    public void SessionFiles_UnsupportedGatewayIsNotAskedAgainOnTheSameConnection()
    {
        var files = new ChatSessionFilesState();
        var reads = 0;
        Func<string, Task<SessionFileList>> load = session =>
        {
            reads++;
            return Task.FromResult(new SessionFileList { Key = session, IsSupported = false });
        };
        files.Bind("a", 1, 1, 1, true, load);
        files.Bind("a", 1, 1, 1, false, load);
        files.Bind("b", 1, 1, 1, false, load);
        Assert.Equal(1, reads);
        Assert.Equal(ChatSessionFilesStatus.Unsupported, files.Status);
        files.Refresh();
        Assert.Equal(2, reads);
        files.Bind("b", 2, 1, 1, false, load);
        Assert.Equal(3, reads);
    }

    [Fact]
    public void StreamingUpdate_ResolvesLatestOutputWithoutChangingSelection()
    {
        var state = new ChatConversationPanelState();
        Bind(state, Tool("first", "partial"));
        state.Open(Request("first"), state.Revision);
        Bind(state, Tool("first", "complete"));
        Assert.Equal("details", state.Selected);
        Assert.Equal("complete", state.Resolve(state.Details!)!.ToolOutput);
        Bind(state, Tool("second"));
        Assert.Null(state.Resolve(state.Details!));
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("session")]
    [InlineData("connection")]
    [InlineData("timeline")]
    [InlineData("history")]
    public void RebindingInvalidatesTabsAndRejectsCapturedCallbacks(string boundary)
    {
        var state = new ChatConversationPanelState();
        Bind(state, Tool("first"));
        var revision = state.Revision;
        state.Open(Request("first"), revision);
        state.Bind(boundary == "provider" ? new object() : _provider,
            boundary == "session" ? "other" : "session",
            boundary == "connection" ? 9 : 1,
            boundary == "timeline" ? 9 : 2,
            boundary == "history" ? 9 : 3, [Tool("first")], () => true);
        Assert.Empty(state.Tabs);
        Assert.Null(state.Details);
        Assert.False(state.Open(Request("first"), revision));
    }

    [Fact]
    public void RetiredSource_HidesContentAndRejectsOpenBeforeNextRender()
    {
        var state = new ChatConversationPanelState();
        var current = true;
        state.Bind(_provider, "session", 1, 2, 3, [Tool("first")], () => current);
        state.Open(Request("first"), state.Revision);
        current = false;
        Assert.Null(state.Resolve(state.Details!));
        Assert.False(state.Open(Request("first"), state.Revision));
        Assert.Equal(["details"], state.Tabs);
        state.Close("details");
        Assert.Empty(state.Tabs);
    }

    [Fact]
    public void SameProfileRevalidation_RetiresOldCallbacksWithoutClosingTheTab()
    {
        var state = new ChatConversationPanelState();
        state.Bind(_provider, "session", 1, 2, 3, [Tool("first")], () => true, profileRevision: 10);
        var capturedRevision = state.Revision;
        Assert.True(state.Open(Request("first"), capturedRevision));
        state.Bind(_provider, "session", 1, 2, 3, [Tool("first")], () => false, profileRevision: 11);
        Assert.False(state.Open(Request("first"), capturedRevision));
        state.Bind(_provider, "session", 1, 2, 3, [Tool("first", "current")], () => true, profileRevision: 11);
        Assert.Equal(["details"], state.Tabs);
        Assert.False(state.Open(Request("first"), capturedRevision));
        Assert.True(state.Open(Request("first"), state.Revision));
        Assert.Equal("current", state.Resolve(state.Details!)!.ToolOutput);
    }

    [Fact]
    public void RootAdmission_UsesLiveProfileSnapshotAsWellAsBindingRevision()
    {
        var root = File.ReadAllText(Path.Combine(TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "OpenClawReactorChatRoot.cs"));
        Assert.Contains("nativeProvider.ToolDetailsProfileState == panelProfile", root);
        Assert.Contains("entries, PanelSourceCurrent, panelProfile.Revision", root);
    }

    [Fact]
    public void NavigationAwayAndBack_DoesNotAdmitOldCallback()
    {
        var state = new ChatConversationPanelState();
        Bind(state, Tool("first"));
        var revision = state.Revision;
        state.Invalidate();
        Bind(state, Tool("first"));
        Assert.False(state.Open(Request("first"), revision));
    }

    private static readonly BoardSessionTarget Board = new("session", "main");

    [Theory]
    [InlineData("connection")]
    [InlineData("timeline")]
    [InlineData("history")]
    public void HistoryRebind_KeepsTheSessionDashboardButDropsToolDetails(string boundary)
    {
        var state = new ChatConversationPanelState();
        Bind(state, Tool("first"));
        state.Open(Request("first"), state.Revision);
        Assert.True(state.OpenDashboard(Board));
        state.Select("details");
        state.Bind(_provider, "session",
            boundary == "connection" ? 9 : 1,
            boundary == "timeline" ? 9 : 2,
            boundary == "history" ? 9 : 3, [Tool("first")], () => true);
        Assert.Equal(["dashboard"], state.Tabs);
        Assert.Equal("dashboard", state.Selected);
        Assert.True(state.Passive);
        Assert.Equal(Board, state.Dashboard);
        Assert.Null(state.Details);
        state.Bind(_provider, "other", 1, 2, 3, [], () => true);
        Assert.Empty(state.Tabs);
        Assert.Null(state.Dashboard);
    }

    [Fact]
    public void AutomaticReveal_IsPassiveAndNeverReplacesTheCurrentSelection()
    {
        var state = new ChatConversationPanelState();
        Bind(state);
        var openVersion = state.OpenVersion;
        Assert.False(state.RevealDashboard(Board with { SessionKey = "other" }));
        Assert.True(state.RevealDashboard(Board));
        Assert.Equal("dashboard", state.Selected);
        Assert.True(state.Passive);
        Assert.Equal(openVersion, state.OpenVersion);
        Assert.False(state.RevealDashboard(Board));
        state.Engage();
        Assert.False(state.Passive);

        var busy = new ChatConversationPanelState();
        Bind(busy, Tool("first"));
        busy.Open(Request("first"), busy.Revision);
        Assert.True(busy.RevealDashboard(Board));
        Assert.Equal(["details", "dashboard"], busy.Tabs);
        Assert.Equal("details", busy.Selected);
        Assert.False(busy.Passive);
    }

    [Fact]
    public void ClosingTheDashboard_SuppressesRevealUntilExplicitlyOpened()
    {
        var state = new ChatConversationPanelState();
        Bind(state);
        state.RevealDashboard(Board);
        state.Close("dashboard");
        Assert.Empty(state.Tabs);
        Assert.Null(state.Dashboard);
        Assert.False(state.Passive);
        Assert.False(state.CanRevealDashboard(Board.SessionKey));
        Assert.False(state.RevealDashboard(Board));
        state.Invalidate();
        Bind(state);
        Assert.False(state.RevealDashboard(Board));

        var openVersion = state.OpenVersion;
        Assert.True(state.OpenDashboard(Board));
        Assert.Equal("dashboard", state.Selected);
        Assert.False(state.Passive);
        Assert.True(state.OpenVersion > openVersion);
        Assert.False(state.OpenDashboard(Board with { SessionKey = "other" }));
    }

    [Fact]
    public void ClosingAnotherTab_FallsBackPassivelyOnlyOntoAnUnopenedDashboard()
    {
        var state = new ChatConversationPanelState();
        Bind(state, Tool("first"));
        state.Open(Request("first"), state.Revision);
        state.RevealDashboard(Board);
        state.Select("dashboard");
        state.Select("dashboard");
        Assert.False(state.Passive);
        state.Select("details");
        state.Close("details");
        Assert.Equal("dashboard", state.Selected);
        Assert.False(state.Passive);

        var unseen = new ChatConversationPanelState();
        Bind(unseen, Tool("first"));
        unseen.Open(Request("first"), unseen.Revision);
        unseen.RevealDashboard(Board);
        unseen.Close("details");
        Assert.Equal("dashboard", unseen.Selected);
        Assert.True(unseen.Passive);
    }

    [Fact]
    public void ReselectingAPassiveDashboard_KeepsItPassiveUntilEngaged()
    {
        var state = new ChatConversationPanelState();
        Bind(state);
        state.RevealDashboard(Board);
        state.Select("dashboard");
        Assert.True(state.Passive);
        state.Engage();
        Assert.False(state.Passive);
    }

    [Fact]
    public void SidePanelToggle_OpensTheLauncherWithoutTabsAndMinimizesWhileKeepingTabs()
    {
        var state = new ChatConversationPanelState();
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, subagentsCurrent: () => true);
        Assert.False(state.IsOpen);
        var openVersion = state.OpenVersion;
        state.ToggleOpen();
        Assert.True(state.IsOpen);
        Assert.True(state.LauncherOpen);
        Assert.True(state.OpenVersion > openVersion);

        Assert.True(state.OpenFiles(state.Revision));
        Assert.False(state.LauncherOpen);
        state.SetPresentation(presented: true, narrow: false);
        state.ToggleOpen();
        Assert.True(state.Hidden);
        Assert.False(state.IsOpen);
        Assert.Equal(["files"], state.Tabs);

        // An automatic reveal respects the minimized panel; an explicit open shows it again.
        state.SetPresentation(presented: false, narrow: false);
        Assert.True(state.RevealDashboard(Board));
        Assert.False(state.IsOpen);
        Assert.True(state.OpenSubagents(state.Revision));
        Assert.True(state.IsOpen);
        Assert.False(state.Hidden);
    }

    [Fact]
    public void SidePanelExpand_FillsOnlyBesideAWideConversationAndTheToggleRestoresTheSplit()
    {
        var state = new ChatConversationPanelState();
        Bind(state, Tool("first"));
        state.ToggleExpanded();
        Assert.False(state.Expanded);
        state.Open(Request("first"), state.Revision);
        state.SetPresentation(presented: true, narrow: false);
        state.ToggleExpanded();
        Assert.True(state.IsExpanded);
        state.SetPresentation(presented: true, narrow: true);
        Assert.False(state.CanExpand);
        Assert.False(state.IsExpanded);
        state.SetPresentation(presented: true, narrow: false);
        Assert.True(state.IsExpanded);

        state.ToggleOpen();
        Assert.False(state.Expanded);
        Assert.True(state.IsOpen);
        state.ToggleExpanded();
        state.Close("details");
        Assert.False(state.Expanded);
    }

    [Fact]
    public void SidePanelThatCoversTheConversation_WithdrawsTheDetailsCardUntilTheSplitReturns()
    {
        var state = new ChatConversationPanelState();
        var details = state.SessionDetails;
        Bind(state, Tool("first"));
        details.SetTriggerAttached(true);
        details.Sync("session", 1200, known: true, hasContent: false);
        state.Open(Request("first"), state.Revision);
        state.SetPresentation(presented: true, narrow: false);
        Assert.True(details.Docked);

        state.ToggleExpanded();
        Assert.False(details.ShowsTrigger);
        state.ToggleExpanded();
        Assert.True(details.Docked);

        state.SetPresentation(presented: true, narrow: true);
        Assert.False(details.ShowsTrigger);
        state.SetPresentation(presented: false, narrow: true);
        Assert.True(details.Docked);
    }

    [Fact]
    public void TitleRow_IsOfferedOnlyWhenTabsKeepUsableWidthBesideTheWindowControls()
    {
        var state = new ChatConversationPanelState();
        Assert.False(state.CanJoinTitleRow(800));
        state.SetTitleRow(48, 140);
        Assert.True(state.CanJoinTitleRow(140 + ChatConversationPanelState.MinimumTitleRowTabsWidth));
        Assert.False(state.CanJoinTitleRow(ChatConversationPanelState.MinimumPanelWidth));

        // A panel that fills the area also leaves the leading window controls clear.
        state.SetTitleRow(56, 140, startInset: 48, captionHeight: 48);
        Assert.Equal(48, state.TitleRowCaptionHeight);
        var exact = 140 + ChatConversationPanelState.MinimumTitleRowTabsWidth;
        Assert.True(state.CanJoinTitleRow(exact));
        Assert.False(state.CanJoinTitleRow(exact, fillsArea: true));
        Assert.True(state.CanJoinTitleRow(exact + 48, fillsArea: true));

        // Hosts withdraw the row (Settings, hidden chat, a banner above chat) with a zero height.
        state.SetTitleRow(0, 140);
        Assert.False(state.CanJoinTitleRow(800));

        var changes = 0;
        state.Changed += () => changes++;
        state.SetTitleRow(48, 140);
        state.SetTitleRow(48.2, 140.3);
        state.SetTitleRow(double.NaN, 140);
        Assert.Equal(1, changes);
    }

    [Fact]
    public void TitleRow_KeepsTheDetailsCardOneGapBelowIt()
    {
        var state = new ChatConversationPanelState();
        var details = state.SessionDetails;
        var moves = 0;
        details.Changed += () => moves++;

        // The workspace's 56px title row extends over a conversation that starts 32px below the window top.
        state.SetTitleRow(56, 140);
        Assert.Equal(1, moves);
        Assert.Equal(56 + ChatSessionDetailsState.CardGap, 32 + details.TopFor(32));
        // A banner that pushes the conversation below the row leaves only the plain gap.
        Assert.Equal(ChatSessionDetailsState.CardGap, details.TopFor(200));

        // Other caption-row changes do not move the card; withdrawing the row does.
        state.SetTitleRow(56, 200);
        Assert.Equal(1, moves);
        state.SetTitleRow(0, 200);
        Assert.Equal(2, moves);
        Assert.Equal(ChatSessionDetailsState.CardGap, details.TopFor(32));
    }

    [Theory]
    [InlineData("run")]
    [InlineData("call")]
    [InlineData("kind")]
    [InlineData("duplicate")]
    public void ReusedOrAmbiguousEntryIdentity_IsUnavailable(string mismatch)
    {
        var original = Tool("first");
        var candidate = mismatch switch
        {
            "run" => original with { ToolRunId = "new-run" },
            "call" => original with { ToolCallId = "new-call" },
            "kind" => original with { Kind = ChatTimelineItemKind.Assistant },
            _ => original
        };
        ChatTimelineItem[] entries = mismatch == "duplicate" ? [candidate, candidate] : [candidate];
        Assert.Null(Request("first").Resolve("session", 2, 3, entries));
    }

    [Fact]
    public void PresentationNameUpgrade_KeepsTheSameScopedEntry()
    {
        var entry = Tool("first") with { ToolName = "Tool", ToolIdentityStrength = ChatToolIdentityStrength.Fallback };
        var request = ChatToolDetailRequest.Capture("session", 2, 3, entry);
        var upgraded = entry with { ToolName = "powershell", ToolIdentityStrength = ChatToolIdentityStrength.Explicit };
        Assert.Same(upgraded, request.Resolve("session", 2, 3, [upgraded]));
        Assert.Null(request.Resolve("session", 2, 4, [upgraded]));
    }

    [Fact]
    public void SameCallOnAnotherEntry_DoesNotReplaceTheSelectedEntry()
    {
        var entry = Tool("first");
        var other = entry with { Id = "another", ToolRunId = "another-run" };
        Assert.Same(entry, Request("first").Resolve("session", 2, 3, [other, entry]));
        Assert.Null(Request("first").Resolve("session", 2, 3, [other]));
    }

    [Fact]
    public void ViewportClampedWidth_IsTheStartingPointForResizeDeltas()
    {
        var state = new ChatConversationPanelState();
        Assert.Equal(328, state.EffectiveWidth(700));
        state.Resize(state.EffectiveWidth(700) - 30, ChatConversationPanelState.MaximumWidthForViewport(700));
        Assert.Equal(298, state.EffectiveWidth(700));
        state.Resize(800, ChatConversationPanelState.MaximumWidthForViewport(700));
        Assert.Equal(328, state.Width);
        state.Resize(state.EffectiveWidth(700) - 16, ChatConversationPanelState.MaximumWidthForViewport(700));
        Assert.Equal(312, state.EffectiveWidth(700));
    }

    [Fact]
    public void PointerDivider_ObservesButtonHandledEventsAndRemovesItsHandlers()
    {
        var host = File.ReadAllText(Path.Combine(TestRepositoryPaths.GetRepositoryRoot(),
            "src", "OpenClaw.Tray.WinUI", "Chat", "ReactorConversationPanelHost.cs"));
        Assert.Contains("button.AddHandler(UIElement.PointerPressedEvent, _pressed, true)", host);
        Assert.Contains("button.RemoveHandler(UIElement.PointerPressedEvent, binding._pressed)", host);
        Assert.Contains("button.AddHandler(UIElement.PointerCanceledEvent, _released, true)", host);
        Assert.Contains("button.RemoveHandler(UIElement.PointerCanceledEvent, binding._released)", host);
        Assert.DoesNotContain("button.PointerPressed +=", host);
    }

    [Fact]
    public void Resize_ClampsWidthWithoutChangingSelectedContent()
    {
        var state = new ChatConversationPanelState();
        Bind(state, Tool("first"));
        state.Open(Request("first"), state.Revision);
        state.Resize(1);
        Assert.Equal(280, state.Width);
        state.Resize(5000);
        Assert.Equal(800, state.Width);
        Assert.Equal(Request("first"), state.Details);
        Assert.Throws<ArgumentOutOfRangeException>(() => state.Resize(double.NaN));
    }

    [Fact]
    public void LinkReaderTab_DeduplicatesItsResourceWithoutCollidingWithBrowserTab()
    {
        var state = new ChatConversationPanelState();
        var uri = new Uri("https://github.com/openclaw/openclaw/issues/42#discussion");
        var reader = Reader();
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway");

        var first = state.OpenLinkReader(reader, uri, state.Revision);
        Assert.NotNull(first);
        Assert.True(first!.ShouldLoad);
        Assert.Equal(ChatConversationPanelState.ReaderSlot(first.Tab.Id), state.Selected);
        Assert.True(state.OpenBrowser(uri, newTab: true, state.Revision));
        var browserTabId = state.SelectedBrowserTabId;
        Assert.NotEqual(first.Tab.Id, browserTabId);
        Assert.Equal(ChatConversationPanelState.BrowserSlot(browserTabId!), state.Selected);

        var duplicate = state.OpenLinkReader(reader, new Uri("https://github.com/openclaw/openclaw/issues/42#other"), state.Revision);
        Assert.NotNull(duplicate);
        Assert.False(duplicate!.ShouldLoad);
        Assert.Equal(first.Tab.Id, duplicate.Tab.Id);
        Assert.Equal(ChatConversationPanelState.ReaderSlot(first.Tab.Id), state.Selected);
        Assert.Equal(browserTabId, state.SelectedBrowserTabId);
        Assert.Contains(state.BrowserTabs, tab => tab.Id == browserTabId && tab.Reader is null);
        Assert.Equal(2, state.BrowserTabs.Count);
        Assert.Contains(ChatConversationPanelState.BrowserSlot(browserTabId!), state.Tabs);
        Assert.Contains(ChatConversationPanelState.ReaderSlot(first.Tab.Id), state.Tabs);

        state.Close(ChatConversationPanelState.ReaderSlot(first.Tab.Id));
        Assert.Equal([ChatConversationPanelState.BrowserSlot(browserTabId!)], state.Tabs);
        Assert.Single(state.BrowserTabs);
    }

    [Fact]
    public void LinkReaderRequest_CancelsWhenReaderClosesAndRetiresOnConnectionOrProfileChange()
    {
        var state = new ChatConversationPanelState();
        var uri = new Uri("https://github.com/openclaw/openclaw/issues/42");
        var reader = Reader();
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway");

        var first = state.OpenLinkReader(reader, uri, state.Revision)!;
        var firstRequest = state.BeginLinkReaderRequest(first.Tab.Id)!;
        state.Close(ChatConversationPanelState.ReaderSlot(first.Tab.Id));
        Assert.True(firstRequest.IsCancellationRequested);
        state.CompleteLinkReaderRequest(first.Tab.Id, firstRequest);

        var second = state.OpenLinkReader(reader, uri, state.Revision)!;
        var secondRequest = state.BeginLinkReaderRequest(second.Tab.Id)!;
        state.Bind(_provider, "session", 2, 2, 3, [], () => true, browserProfileId: "gateway");

        Assert.True(secondRequest.IsCancellationRequested);
        Assert.Contains(state.BrowserTabs, tab => tab.Id == second.Tab.Id && tab.Reader is not null && !tab.ReaderLoading);
        Assert.False(state.UpdateLinkReaderTab(second.Tab.Id, secondRequest, null, "late"));
        state.CompleteLinkReaderRequest(second.Tab.Id, secondRequest);

        var third = state.OpenLinkReader(reader, uri, state.Revision)!;
        var thirdRequest = state.BeginLinkReaderRequest(third.Tab.Id)!;
        state.Bind(_provider, "session", 2, 2, 3, [], () => true, browserProfileId: "replacement-gateway");

        Assert.True(thirdRequest.IsCancellationRequested);
        Assert.Empty(state.BrowserTabs);
        Assert.False(state.UpdateLinkReaderTab(third.Tab.Id, thirdRequest, null, "late"));
        state.CompleteLinkReaderRequest(third.Tab.Id, thirdRequest);
    }

    [Fact]
    public void LinkReaderCatalogRemoval_ClosesTabAndCancelsInFlightRequest()
    {
        var state = new ChatConversationPanelState();
        var reader = Reader();
        var uri = new Uri("https://github.com/openclaw/openclaw/issues/42");
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway");

        var opened = state.OpenLinkReader(reader, uri, state.Revision)!;
        var request = state.BeginLinkReaderRequest(opened.Tab.Id)!;

        Assert.True(state.ReconcileLinkReaders([], isAuthoritative: true));

        Assert.True(request.IsCancellationRequested);
        Assert.Empty(state.BrowserTabs);
        Assert.DoesNotContain(ChatConversationPanelState.ReaderSlot(opened.Tab.Id), state.Tabs);
        Assert.False(state.UpdateLinkReaderTab(opened.Tab.Id, request, null, "late"));
        state.CompleteLinkReaderRequest(opened.Tab.Id, request);
    }

    [Fact]
    public void LinkReaderCatalogReplacement_ClosesTabAndCancelsOldMethodRequest()
    {
        var state = new ChatConversationPanelState();
        var reader = Reader();
        var uri = new Uri("https://github.com/openclaw/openclaw/issues/42");
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway");

        var opened = state.OpenLinkReader(reader, uri, state.Revision)!;
        var request = state.BeginLinkReaderRequest(opened.Tab.Id)!;

        Assert.True(state.ReconcileLinkReaders(
            [reader with { DetailMethod = "plugins.github.issue.v2" }], isAuthoritative: true));

        Assert.True(request.IsCancellationRequested);
        Assert.Empty(state.BrowserTabs);
        Assert.False(state.UpdateLinkReaderTab(opened.Tab.Id, request, null, "late"));
        state.CompleteLinkReaderRequest(opened.Tab.Id, request);
    }

    [Fact]
    public void LinkReaderCatalogGapDuringDisconnectRetainsCachedTabUntilReconnectCatalogArrives()
    {
        var state = new ChatConversationPanelState();
        var reader = Reader();
        var uri = new Uri("https://github.com/openclaw/openclaw/issues/42");
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway");

        var opened = state.OpenLinkReader(reader, uri, state.Revision)!;
        var request = state.BeginLinkReaderRequest(opened.Tab.Id)!;
        var document = new ChatLinkReaderDocument("Issue 42", null, null, null, "Cached body", false);
        Assert.True(state.UpdateLinkReaderTab(opened.Tab.Id, request, document, null));
        state.CompleteLinkReaderRequest(opened.Tab.Id, request);

        state.Bind(_provider, "session", 2, 2, 3, [], () => true, browserProfileId: "gateway");

        Assert.False(state.ReconcileLinkReaders([], isAuthoritative: false));
        var disconnectedTab = Assert.Single(state.BrowserTabs);
        Assert.Equal("Cached body", disconnectedTab.ReaderDocument!.Body);
        Assert.True(disconnectedTab.ReaderDocument.Stale);

        Assert.False(state.ReconcileLinkReaders([reader], isAuthoritative: true));
        var reconnectedTab = Assert.Single(state.BrowserTabs);
        Assert.Equal("Cached body", reconnectedTab.ReaderDocument!.Body);
        Assert.True(reconnectedTab.ReaderDocument.Stale);
    }

    [Fact]
    public void LinkReaderRequest_RetiresWhenProfileBecomesUnverifiedWithHistoryChange()
    {
        var state = new ChatConversationPanelState();
        var reader = Reader();
        var uri = new Uri("https://github.com/openclaw/openclaw/issues/42");
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway");
        var opened = state.OpenLinkReader(reader, uri, state.Revision)!;
        var request = state.BeginLinkReaderRequest(opened.Tab.Id)!;

        state.Bind(_provider, "session", 1, 2, 4, [], () => true);

        Assert.True(request.IsCancellationRequested);
        Assert.False(state.BrowserTabs.Single().ReaderLoading);
        state.CompleteLinkReaderRequest(opened.Tab.Id, request);
    }

    [Fact]
    public void LinkReaderRequest_DroppedResultClearsLoadingAndLeavesCachedDocumentStale()
    {
        var state = new ChatConversationPanelState();
        var reader = Reader();
        var uri = new Uri("https://github.com/openclaw/openclaw/issues/42");
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway");
        var opened = state.OpenLinkReader(reader, uri, state.Revision)!;
        var request = state.BeginLinkReaderRequest(opened.Tab.Id)!;
        var document = new ChatLinkReaderDocument("Issue 42", null, null, null, "Body", false);
        Assert.True(state.UpdateLinkReaderTab(opened.Tab.Id, request, document, null));
        state.CompleteLinkReaderRequest(opened.Tab.Id, request);
        state.Bind(_provider, "session", 2, 2, 3, [], () => true, browserProfileId: "gateway");

        var refresh = state.OpenLinkReader(reader, uri, state.Revision)!;
        var refreshRequest = state.BeginLinkReaderRequest(refresh.Tab.Id)!;
        Assert.True(state.RetireLinkReaderRequest(refresh.Tab.Id, refreshRequest));
        Assert.False(state.BrowserTabs.Single().ReaderLoading);
        Assert.True(state.BrowserTabs.Single().ReaderDocument!.Stale);
        state.CompleteLinkReaderRequest(refresh.Tab.Id, refreshRequest);
        Assert.False(state.UpdateLinkReaderTab(refresh.Tab.Id, refreshRequest, document, null));

        Assert.True(state.OpenLinkReader(reader, uri, state.Revision)!.ShouldLoad);
    }

    [Fact]
    public void LinkReaderResultSurvivesHistoryRevisionButRequiresTheOriginalRequest()
    {
        var state = new ChatConversationPanelState();
        var reader = Reader();
        var uri = new Uri("https://github.com/openclaw/openclaw/issues/42");
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway");
        var opened = state.OpenLinkReader(reader, uri, state.Revision)!;
        var request = state.BeginLinkReaderRequest(opened.Tab.Id)!;

        state.Bind(_provider, "session", 1, 2, 4, [], () => true, browserProfileId: "gateway");
        var document = new ChatLinkReaderDocument("Issue 42", null, null, null, "Body", false);
        using var wrongRequest = new CancellationTokenSource();

        Assert.True(state.UpdateLinkReaderTab(opened.Tab.Id, request, document, null));
        Assert.False(state.UpdateLinkReaderTab(opened.Tab.Id, wrongRequest, null, "wrong request"));
        Assert.False(state.BrowserTabs.Single().ReaderLoading);
        Assert.Equal(document, state.BrowserTabs.Single().ReaderDocument);
        state.CompleteLinkReaderRequest(opened.Tab.Id, request);
    }

    [Fact]
    public void LinkReader_StaleDocumentCanBeRefreshedWithoutDiscardingItsCachedContent()
    {
        var state = new ChatConversationPanelState();
        var reader = Reader();
        var uri = new Uri("https://github.com/openclaw/openclaw/issues/42");
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway");

        var opened = state.OpenLinkReader(reader, uri, state.Revision)!;
        var request = state.BeginLinkReaderRequest(opened.Tab.Id)!;
        var staleDocument = new ChatLinkReaderDocument("Issue 42", null, null, null, "Cached body", true);
        Assert.True(state.UpdateLinkReaderTab(opened.Tab.Id, request, staleDocument, null));
        state.CompleteLinkReaderRequest(opened.Tab.Id, request);

        var refreshed = state.OpenLinkReader(reader, uri, state.Revision)!;

        Assert.True(refreshed.ShouldLoad);
        Assert.True(refreshed.Tab.ReaderLoading);
        Assert.Equal(staleDocument, refreshed.Tab.ReaderDocument);
    }

    [Fact]
    public void LinkReader_FailedRefreshKeepsCachedDocumentStaleAndExposesError()
    {
        var state = new ChatConversationPanelState();
        var reader = Reader();
        var uri = new Uri("https://github.com/openclaw/openclaw/issues/42");
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway");

        var opened = state.OpenLinkReader(reader, uri, state.Revision)!;
        var initialRequest = state.BeginLinkReaderRequest(opened.Tab.Id)!;
        var document = new ChatLinkReaderDocument("Issue 42", null, null, null, "Cached body", false);
        Assert.True(state.UpdateLinkReaderTab(opened.Tab.Id, initialRequest, document, null));
        state.CompleteLinkReaderRequest(opened.Tab.Id, initialRequest);

        state.Bind(_provider, "session", 2, 2, 3, [], () => true, browserProfileId: "gateway");
        var refreshed = state.OpenLinkReader(reader, uri, state.Revision)!;
        var refreshRequest = state.BeginLinkReaderRequest(refreshed.Tab.Id)!;

        Assert.True(state.UpdateLinkReaderTab(refreshed.Tab.Id, refreshRequest, null, "Refresh failed"));

        var tab = Assert.Single(state.BrowserTabs);
        Assert.Equal("Cached body", tab.ReaderDocument!.Body);
        Assert.True(tab.ReaderDocument.Stale);
        Assert.Equal("Refresh failed", tab.ReaderError);
        Assert.False(tab.ReaderLoading);
        state.CompleteLinkReaderRequest(refreshed.Tab.Id, refreshRequest);
    }

    [Fact]
    public void LinkReader_AccessDeniedRefreshClearsCachedDocument()
    {
        var state = new ChatConversationPanelState();
        var reader = Reader();
        var uri = new Uri("https://github.com/openclaw/openclaw/issues/42");
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway");

        var opened = state.OpenLinkReader(reader, uri, state.Revision)!;
        var initialRequest = state.BeginLinkReaderRequest(opened.Tab.Id)!;
        var document = new ChatLinkReaderDocument("Issue 42", null, null, null, "Private cached body", false);
        Assert.True(state.UpdateLinkReaderTab(opened.Tab.Id, initialRequest, document, null));
        state.CompleteLinkReaderRequest(opened.Tab.Id, initialRequest);

        state.Bind(_provider, "session", 2, 2, 3, [], () => true, browserProfileId: "gateway");
        var refreshed = state.OpenLinkReader(reader, uri, state.Revision)!;
        var refreshRequest = state.BeginLinkReaderRequest(refreshed.Tab.Id)!;

        Assert.True(state.UpdateLinkReaderTab(
            refreshed.Tab.Id, refreshRequest, null, "This preview is unavailable", clearCachedDocument: true));

        var tab = Assert.Single(state.BrowserTabs);
        Assert.Null(tab.ReaderDocument);
        Assert.Equal(reader.Label, tab.Title);
        Assert.Equal("This preview is unavailable", tab.ReaderError);
        Assert.False(tab.ReaderLoading);
        state.CompleteLinkReaderRequest(refreshed.Tab.Id, refreshRequest);
    }

    [Fact]
    public void BrowserTabs_EachOwnAPanelSlotAndClosingTheActiveOneSelectsItsNeighbor()
    {
        var state = new ChatConversationPanelState();
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway");
        Assert.True(state.OpenBrowser(new Uri("https://example.com/a"), newTab: true, state.Revision));
        var first = state.SelectedBrowserTabId!;
        Assert.True(state.OpenBrowser(new Uri("https://example.com/b"), newTab: true, state.Revision));
        var second = state.SelectedBrowserTabId!;

        Assert.Equal(
            [ChatConversationPanelState.BrowserSlot(first), ChatConversationPanelState.BrowserSlot(second)],
            state.Tabs);
        state.Select(ChatConversationPanelState.BrowserSlot(first));
        Assert.Equal(first, state.SelectedBrowserTabId);

        state.Close(ChatConversationPanelState.BrowserSlot(first));
        Assert.Equal(ChatConversationPanelState.BrowserSlot(second), state.Selected);
        Assert.Equal(second, state.SelectedBrowserTabId);
        Assert.Equal(second, Assert.Single(state.BrowserTabs).Id);
    }

    [Fact]
    public void BrowserTab_OpenRequestDeduplicatesFragmentsButNavigatesToTheLatestFragment()
    {
        var state = new ChatConversationPanelState();
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway");
        var firstUri = new Uri("https://example.com/article?q=1#first");
        var secondUri = new Uri("https://example.com/article?q=1#second");

        Assert.True(state.OpenBrowser(firstUri, newTab: true, state.Revision));
        var id = state.SelectedBrowserTabId;
        Assert.True(state.OpenBrowser(secondUri, newTab: true, state.Revision));

        Assert.Single(state.BrowserTabs);
        Assert.Equal(id, state.SelectedBrowserTabId);
        Assert.Equal(secondUri.AbsoluteUri, state.SelectedBrowserTab!.Uri.AbsoluteUri);
    }

    [Fact]
    public void BrowserTabs_AreCappedAtTenAndDuplicateUrlsStillReuseExistingTabs()
    {
        var state = new ChatConversationPanelState();
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway");

        for (var index = 0; index < ChatConversationPanelState.MaximumBrowserTabs; index++)
            Assert.True(state.OpenBrowser(new Uri($"https://example.com/page/{index}"), newTab: true, state.Revision));

        var firstTabId = state.BrowserTabs[0].Id;
        var duplicate = new Uri("https://example.com/page/0#section");
        Assert.True(state.OpenBrowser(duplicate, newTab: true, state.Revision));
        Assert.Equal(firstTabId, state.SelectedBrowserTabId);
        Assert.Equal(duplicate.AbsoluteUri, state.SelectedBrowserTab!.Uri.AbsoluteUri);
        Assert.NotNull(state.OpenLinkReader(
            Reader(), new Uri("https://github.com/openclaw/openclaw/issues/42"), state.Revision));
        Assert.False(state.OpenBrowser(new Uri("https://example.com/overflow"), newTab: true, state.Revision));
        Assert.Equal(ChatConversationPanelState.MaximumBrowserTabs + 1, state.BrowserTabs.Count);
        Assert.Equal(ChatConversationPanelState.MaximumBrowserTabs,
            state.BrowserTabs.Count(tab => tab.Reader is null));
    }

    [Fact]
    public void PopupTabs_AreAlwaysFreshAndShareTheBrowserTabLimit()
    {
        var state = new ChatConversationPanelState();
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway");
        var uri = new Uri("https://example.com/popup");

        var first = state.OpenBrowserPopup(uri, state.Revision);
        var second = state.OpenBrowserPopup(uri, state.Revision);

        Assert.NotNull(first.Tab);
        Assert.NotNull(second.Tab);
        Assert.NotEqual(first.Tab!.Id, second.Tab!.Id);
        Assert.True(first.Tab.OpenedByPopup);
        Assert.True(second.Tab.OpenedByPopup);

        for (var index = 2; index < ChatConversationPanelState.MaximumBrowserTabs; index++)
            Assert.NotNull(state.OpenBrowserPopup(new Uri($"https://example.com/popup/{index}"), state.Revision).Tab);

        var overflow = state.OpenBrowserPopup(new Uri("https://example.com/popup/overflow"), state.Revision);

        Assert.Null(overflow.Tab);
        Assert.True(overflow.TabLimitReached);
        Assert.Equal(ChatConversationPanelState.MaximumBrowserTabs,
            state.BrowserTabs.Count(tab => tab.Reader is null));
    }

    [Fact]
    public void PopupAssignment_ClearsTransientProvenanceForBrowserHostRestoration()
    {
        var state = new ChatConversationPanelState();
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway");
        var uri = new Uri("https://example.com/popup");
        var popup = state.OpenBrowserPopup(uri, state.Revision).Tab!;

        Assert.True(popup.OpenedByPopup);
        Assert.True(state.CompleteBrowserPopupAssignment(popup.Id));

        var restored = Assert.Single(state.BrowserTabs);
        Assert.False(restored.OpenedByPopup);
        Assert.Equal(uri, restored.Uri);
        Assert.False(state.CompleteBrowserPopupAssignment(popup.Id));
    }

    [Fact]
    public void ReaderTabs_AreCappedAtTenAndDuplicateResourcesStillReuseExistingTabs()
    {
        var state = new ChatConversationPanelState();
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway");
        var reader = Reader();
        var firstUri = new Uri("https://github.com/openclaw/openclaw/issues/1");
        var first = state.OpenLinkReader(reader, firstUri, state.Revision)!;

        for (var index = 2; index <= ChatConversationPanelState.MaximumReaderTabs; index++)
            Assert.NotNull(state.OpenLinkReader(
                reader, new Uri($"https://github.com/openclaw/openclaw/issues/{index}"), state.Revision));

        var duplicate = state.OpenLinkReader(
            reader, new Uri("https://github.com/openclaw/openclaw/issues/1#discussion"), state.Revision);

        Assert.NotNull(duplicate);
        Assert.Equal(first.Tab.Id, duplicate.Tab.Id);
        Assert.Null(state.OpenLinkReader(
            reader,
            new Uri($"https://github.com/openclaw/openclaw/issues/{ChatConversationPanelState.MaximumReaderTabs + 1}"),
            state.Revision));
        Assert.Equal(ChatConversationPanelState.MaximumReaderTabs,
            state.BrowserTabs.Count(tab => tab.Reader is not null));
    }

    [Fact]
    public void BrowserTabsSurviveUnverifiedProfileGapsAndClearOnVerifiedIdentityChange()
    {
        var state = new ChatConversationPanelState();
        var reader = Reader();
        var uri = new Uri("https://github.com/openclaw/openclaw/issues/42");
        state.Bind(_provider, "session", 1, 2, 3, [], () => true, browserProfileId: "gateway:first-user");
        Assert.True(state.OpenBrowser(new Uri("https://example.com"), newTab: true, state.Revision));
        var opened = state.OpenLinkReader(reader, uri, state.Revision)!;
        var request = state.BeginLinkReaderRequest(opened.Tab.Id)!;
        var originalTabs = state.BrowserTabs.ToArray();

        state.Bind(_provider, "session", 2, 2, 3, [], () => true);

        Assert.False(state.BrowserProfileVerified);
        Assert.Equal("gateway:first-user", state.BrowserProfileId);
        Assert.Equal(originalTabs.Select(tab => tab.Id), state.BrowserTabs.Select(tab => tab.Id));
        Assert.True(request.IsCancellationRequested);
        Assert.False(state.BrowserTabs.Single(tab => tab.Id == opened.Tab.Id).ReaderLoading);
        Assert.False(state.OpenBrowser(new Uri("https://example.org"), newTab: true, state.Revision));
        state.CompleteLinkReaderRequest(opened.Tab.Id, request);

        state.Bind(_provider, "session", 2, 2, 3, [], () => true, browserProfileId: "gateway:first-user");
        Assert.True(state.BrowserProfileVerified);
        Assert.Equal(originalTabs.Select(tab => tab.Id), state.BrowserTabs.Select(tab => tab.Id));

        state.Bind(_provider, "session", 2, 2, 3, [], () => true, browserProfileId: "gateway:second-user");
        Assert.Empty(state.BrowserTabs);
        Assert.Empty(state.Tabs);
    }

    [Fact]
    public void BrowserOpenDuringProfileRevalidation_WaitsForTheSameVerifiedProfile()
    {
        var state = new ChatConversationPanelState();
        var uri = new Uri("https://example.com/article");
        state.Bind(_provider, "session", 1, 2, 3, [], () => true,
            profileRevision: 1, browserProfileId: "gateway:first-user");
        Assert.True(state.DeferBrowserOpen(uri, state.Revision, 2, 1));
        state.Bind(_provider, "session", 1, 2, 3, [], () => true,
            profileRevision: 2, browserProfileIsRefreshing: true);

        Assert.Empty(state.BrowserTabs);

        state.Bind(_provider, "session", 1, 2, 3, [], () => true,
            profileRevision: 2, browserProfileId: "gateway:first-user");

        Assert.Empty(state.BrowserTabs);
        Assert.Equal(uri, state.TakeDeferredBrowserOpen());
        Assert.Null(state.TakeDeferredBrowserOpen());
        Assert.True(state.BrowserProfileVerified);
    }

    [Fact]
    public void BrowserOpenDuringProfileRevalidation_DoesNotReplaceAnEarlierPendingClick()
    {
        var state = new ChatConversationPanelState();
        var firstUri = new Uri("https://example.com/first");
        var secondUri = new Uri("https://example.com/second");
        state.Bind(_provider, "session", 1, 2, 3, [], () => true,
            profileRevision: 1, browserProfileId: "gateway:first-user");
        state.Bind(_provider, "session", 1, 2, 3, [], () => true,
            profileRevision: 2, browserProfileIsRefreshing: true);

        Assert.True(state.DeferBrowserOpen(firstUri, state.Revision, 2, 1));
        Assert.False(state.DeferBrowserOpen(secondUri, state.Revision, 2, 1));

        state.Bind(_provider, "session", 1, 2, 3, [], () => true,
            profileRevision: 2, browserProfileId: "gateway:first-user");
        Assert.Equal(firstUri, state.TakeDeferredBrowserOpen());
    }

    [Fact]
    public void DeferredBrowserOpen_IsClearedWhenTheConversationSessionChanges()
    {
        var state = new ChatConversationPanelState();
        var uri = new Uri("https://example.com/article");
        state.Bind(_provider, "session", 1, 2, 3, [], () => true,
            profileRevision: 1, browserProfileId: "gateway:first-user");
        state.Bind(_provider, "session", 1, 2, 3, [], () => true,
            profileRevision: 2, browserProfileIsRefreshing: true);
        Assert.True(state.DeferBrowserOpen(uri, state.Revision, 2, 1));

        state.Bind(_provider, "replacement-session", 1, 2, 3, [], () => true,
            profileRevision: 2, browserProfileId: "gateway:first-user");

        Assert.Null(state.TakeDeferredBrowserOpen());
        Assert.Null(state.TakeDiscardedBrowserOpen());
    }

    [Fact]
    public void BrowserOpenDuringInitialProfileRefresh_IsDeferredUntilVerified()
    {
        var state = new ChatConversationPanelState();
        var uri = new Uri("https://example.com/article");
        state.Bind(_provider, "session", 1, 2, 3, [], () => true,
            profileRevision: 2, browserProfileIsRefreshing: true);

        Assert.True(state.DeferBrowserOpen(uri, state.Revision, 2, 1));
        state.Bind(_provider, "session", 1, 2, 3, [], () => true,
            profileRevision: 2, browserProfileId: "gateway:first-user");

        Assert.Equal(uri, state.TakeDeferredBrowserOpen());
    }

    [Fact]
    public void DeferredBrowserOpen_IsDiscardedWhenRevalidationChangesTheProfile()
    {
        var state = new ChatConversationPanelState();
        state.Bind(_provider, "session", 1, 2, 3, [], () => true,
            profileRevision: 1, browserProfileId: "gateway:first-user");
        state.Bind(_provider, "session", 1, 2, 3, [], () => true,
            profileRevision: 2, browserProfileIsRefreshing: true);
        Assert.True(state.DeferBrowserOpen(
            new Uri("https://example.com/article"), state.Revision, 2, 1));

        state.Bind(_provider, "session", 1, 2, 3, [], () => true,
            profileRevision: 2, browserProfileId: "gateway:replacement-user");

        Assert.Empty(state.BrowserTabs);
        Assert.True(state.BrowserProfileVerified);
        Assert.Null(state.TakeDeferredBrowserOpen());
        Assert.Equal(new Uri("https://example.com/article"), state.TakeDiscardedBrowserOpen());
        Assert.Null(state.TakeDiscardedBrowserOpen());
    }

    [Fact]
    public void RetiredProfile_ClearsBrowserAndReaderTabs()
    {
        var state = new ChatConversationPanelState();
        state.Bind(_provider, "session", 1, 2, 3, [], () => true,
            profileRevision: 1, browserProfileId: "gateway:first-user");
        Assert.True(state.OpenBrowser(new Uri("https://example.com"), newTab: true, state.Revision));
        Assert.NotNull(state.OpenLinkReader(
            Reader(), new Uri("https://github.com/openclaw/openclaw/issues/42"), state.Revision));

        state.Bind(_provider, "session", 1, 2, 3, [], () => true,
            profileRevision: 2, browserProfileIsRetired: true);

        Assert.Empty(state.BrowserTabs);
        Assert.Empty(state.Tabs);
        Assert.Null(state.BrowserProfileId);
        Assert.False(state.BrowserProfileVerified);
    }

    private static ControlUiLinkReaderDescriptor Reader() =>
        new("github", "issue", "GitHub issue", null, ["github.com"],
            "^/[^/]+/[^/]+/issues/[1-9][0-9]*$", "plugins.github.issue", null, null, false, false);
}
