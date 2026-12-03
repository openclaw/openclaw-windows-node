namespace OpenClaw.Tray.Tests.Chat;

/// <summary>
/// Source guard for the WinUI-only adapters that feed <c>ChatSessionViewers</c>; its timing rules are
/// covered behaviorally by <see cref="ChatSessionViewersTests"/>.
/// retirement_condition: replace with a native Workspace test that observes <c>sessions.viewers.set</c>
/// through the Gateway fixture once the fixture advertises the method and Tray UI tests run in the
/// required local closeout.
/// </summary>
public sealed class ChatViewerWiringContractTests
{
    private static string Source(params string[] path) =>
        File.ReadAllText(Path.Combine([TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI", .. path]));

    [Fact]
    public void Workspace_DeclaresOnlyItsVisibleChat_AndForwardsWindowLifecycle()
    {
        var workspace = Source("Windows", "WorkspaceWindow.xaml.cs");

        // IsChatVisible is the visible, not minimized, not closed Home page (ChatVisibilityPolicy).
        Assert.Contains("CurrentApp.ChatSessionViewers?.Show(this, IsChatVisible ? _chat.ViewedChat : null)", workspace);
        Assert.Contains("_chat.ViewedChatChanged += SyncChatViewers;", workspace);
        Assert.Contains("AppWindow.Changed += OnAppWindowChangedForChatViewers;", workspace);
        Assert.Contains("Activated += OnActivatedForChatViewers;", workspace);
        Assert.Contains(
            "CurrentApp.ChatSessionViewers?.FocusChanged(args.WindowActivationState != WindowActivationState.Deactivated)",
            workspace);

        var closed = workspace[workspace.IndexOf("private void OnClosed(", StringComparison.Ordinal)..];
        var cleared = closed.IndexOf("SyncChatViewers();", StringComparison.Ordinal);
        Assert.InRange(cleared, 0, closed.IndexOf("_chat.CloseSurface();", StringComparison.Ordinal));
        Assert.True(closed.IndexOf("IsClosed = true;", StringComparison.Ordinal) < cleared);
    }

    [Fact]
    public void ChatPage_DeclaresTheNativeConversationOnly_AndReportsSurfaceChanges()
    {
        var page = Source("Pages", "ChatPage.xaml.cs");

        // The WebView2 fallback hosts the web client, which declares its own chats.
        Assert.Contains(
            "_pageActive && !_webViewMode && !_sessionRemoved && ChatHost.Visibility == Visibility.Visible",
            page);
        Assert.Contains("? _reactorHost?.ViewedChat", page);
        Assert.Contains("onViewedChatChanged: _ =>", page);
        foreach (var owner in new[] { "internal void SuspendSurface()", "internal void Initialize(Window ownerWindow)" })
        {
            var body = page[page.IndexOf(owner, StringComparison.Ordinal)..];
            body = body[..body.IndexOf("\n    }", StringComparison.Ordinal)];
            Assert.Contains("ViewedChatChanged?.Invoke();", body);
        }
    }

    [Fact]
    public void Coordinator_DeclaresOnTheCurrentOperatorClient()
    {
        var coordinator = Source("Chat", "OpenClawChatCoordinator.cs");

        Assert.Contains("SessionViewers.SetClient(client);", coordinator);
        Assert.Contains("SessionViewers.Dispose();", coordinator);
    }
}
