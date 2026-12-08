using OpenClaw.Shared;
using OpenClawTray.Chat;
using OpenClawTray.Presentation;

namespace OpenClaw.Tray.Tests.Presentation;

public sealed class ChatVisibilityPolicyTests
{
    private static readonly ViewedChat RenderedA = new("agent:main:a", "main");
    private static readonly Func<string, ChatDraft?> NoDraft = _ => null;

    private static Func<string, ChatDraft?> Drafts(ChatDraft draft) => key => key == draft.Key ? draft : null;

    [Fact]
    public void DeclaredChat_IsTheRequestedChat_EvenBeforeTheComposerRendersIt()
    {
        // Opening chat B from a toast while A is still rendered must never declare A.
        Assert.Equal(new ViewedChat("agent:work:b", "work"),
            ChatVisibilityPolicy.DeclaredChat(true, "agent:work:b", RenderedA, NoDraft, "work"));
        Assert.Equal(new ViewedChat("agent:main:a", "main"),
            ChatVisibilityPolicy.DeclaredChat(true, "agent:main:a", RenderedA, NoDraft, null));
    }

    [Fact]
    public void DeclaredChat_IsTheRenderedChat_WhenNothingIsRequested()
    {
        // After the composer answered (including its fallback when a chat disappeared elsewhere).
        Assert.Equal(RenderedA, ChatVisibilityPolicy.DeclaredChat(true, null, RenderedA, NoDraft, "work"));
        Assert.Null(ChatVisibilityPolicy.DeclaredChat(true, " ", null, NoDraft, "work"));
    }

    [Fact]
    public void DeclaredChat_ScopesABareKeyWithTheChatsOwnAgent_ElseTheSelectedOne()
    {
        // The same while navigation is pending and once the composer has rendered the chat, so the scope does not
        // change when the request ends.
        var renderedGlobal = new ViewedChat("global", "work");
        var renderedGlobalWithoutAgent = new ViewedChat("global");

        Assert.Equal(new ViewedChat("global", "work"),
            ChatVisibilityPolicy.DeclaredChat(true, "global", renderedGlobal, NoDraft, "main"));
        Assert.Equal(new ViewedChat("global", "ops"),
            ChatVisibilityPolicy.DeclaredChat(true, "global", RenderedA, NoDraft, "ops"));
        Assert.Equal(new ViewedChat("global", "ops"),
            ChatVisibilityPolicy.DeclaredChat(true, "global", renderedGlobalWithoutAgent, NoDraft, "ops"));
        Assert.Equal(new ViewedChat("global", "ops"),
            ChatVisibilityPolicy.DeclaredChat(true, null, renderedGlobalWithoutAgent, NoDraft, "ops"));
        Assert.Equal(renderedGlobal, ChatVisibilityPolicy.DeclaredChat(true, null, renderedGlobal, NoDraft, "ops"));
    }

    [Fact]
    public void DeclaredChat_IsNothing_ForAnUncreatedDraftOrAHiddenConversation()
    {
        var draft = ChatDraft.Create("main");

        Assert.Null(ChatVisibilityPolicy.DeclaredChat(true, draft.Key, RenderedA, Drafts(draft), "main"));
        Assert.Null(ChatVisibilityPolicy.DeclaredChat(false, "agent:main:a", RenderedA, NoDraft, "main"));
        Assert.Null(ChatVisibilityPolicy.DeclaredChat(false, null, RenderedA, NoDraft, "main"));
    }

    [Fact]
    public void DeclaredChat_IsTheGatewaySessionOfARequestedDraft_OnceTheGatewayCreatedIt()
    {
        // sessions.create succeeded but the first message was refused, so the draft is not promoted and navigation
        // can still ask for it by its local key; that must declare the session the composer shows, not clear it.
        var draft = ChatDraft.Create("work");
        draft.RememberGatewaySessionKey("agent:work:created");
        var renderedCreated = new ViewedChat("agent:work:created", "work");

        Assert.Equal(renderedCreated,
            ChatVisibilityPolicy.DeclaredChat(true, draft.Key, renderedCreated, Drafts(draft), "main"));
        // Navigating back to it while another chat is still rendered.
        Assert.Equal(new ViewedChat("agent:work:created", "main"),
            ChatVisibilityPolicy.DeclaredChat(true, draft.Key, RenderedA, Drafts(draft), "main"));
        Assert.Null(ChatVisibilityPolicy.DeclaredChat(false, draft.Key, renderedCreated, Drafts(draft), "main"));
    }

    [Fact]
    public void ReportedNewChat_IsTheShownDraft_UnlessNavigationIsLeavingIt()
    {
        var draft = new ShownNewChat("agent:main:draft-1", NewChatTarget.Create("main", "llama-cpp/qwen3")!);

        Assert.Equal(draft.Target, ChatVisibilityPolicy.ReportedNewChat(true, null, draft));
        Assert.Equal(draft.Target, ChatVisibilityPolicy.ReportedNewChat(true, "agent:main:draft-1", draft));
        // Opening chat B from the sidebar while the draft is still rendered reports nothing for the draft.
        Assert.Null(ChatVisibilityPolicy.ReportedNewChat(true, "agent:work:b", draft));
        Assert.Null(ChatVisibilityPolicy.ReportedNewChat(false, null, draft));
        Assert.Null(ChatVisibilityPolicy.ReportedNewChat(true, null, null));
    }

    [Fact]
    public void CurrentGatewayConversation_IsOneMountedFromTheCurrentProvider()
    {
        var current = new object();
        var previous = new object();

        Assert.True(ChatVisibilityPolicy.IsCurrentGatewayConversation(current, current));
        // After a switch to another saved Gateway, until the page remounts the conversation.
        Assert.False(ChatVisibilityPolicy.IsCurrentGatewayConversation(previous, current));
        Assert.False(ChatVisibilityPolicy.IsCurrentGatewayConversation(null, current));
        Assert.False(ChatVisibilityPolicy.IsCurrentGatewayConversation(null, null));
        Assert.False(ChatVisibilityPolicy.IsCurrentGatewayConversation(previous, null));
    }

    [Theory]
    [InlineData(false, true, false, true, false, true)] // Visible Workspace chat
    [InlineData(false, true, true, true, false, false)] // Minimized Workspace
    [InlineData(false, false, false, true, false, false)] // Hidden Workspace
    [InlineData(true, true, false, true, false, false)] // Closed Workspace
    [InlineData(false, true, false, false, false, false)] // Notifications, not chat
    [InlineData(false, true, false, true, true, false)] // Shutdown
    [InlineData(true, false, false, false, false, false)] // Settings companion only
    public void OnlyVisibleWorkspaceChatSuppressesNotifications(
        bool closed, bool visible, bool minimized, bool home,
        bool shuttingDown, bool expected)
    {
        var workspaceVisible = ChatVisibilityPolicy.IsWorkspaceChatVisible(
            closed, visible, minimized, home ? WorkspacePageId.Home : WorkspacePageId.Notifications);
        Assert.Equal(expected, ChatVisibilityPolicy.IsChatVisible(shuttingDown, workspaceVisible));
    }

    [Fact]
    public void NativeAdapters_UseCurrentWindowVisibilityAndKeepNotificationToggles()
    {
        // retirement_condition: replace with native notification tests when WinUI can run in Tray.Tests.
        var root = Path.Combine(TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI");
        var workspace = File.ReadAllText(Path.Combine(root, "Windows", "WorkspaceWindow.xaml.cs"));
        Assert.Contains("ChatVisibilityPolicy.IsWorkspaceChatVisible(", workspace);
        Assert.Contains("AppWindow.IsVisible", workspace);
        Assert.Contains("Microsoft.UI.Windowing.OverlappedPresenterState.Minimized", workspace);
        Assert.Contains("Destination.Page", workspace);
        var manager = File.ReadAllText(Path.Combine(root, "Services", "WindowManager.cs"));
        Assert.Contains("_workspaceWindow is { IsChatVisible: true }", manager);
        Assert.DoesNotContain("_chatWindow", manager);
        var app = File.ReadAllText(Path.Combine(root, "App.xaml.cs"));
        var method = app[app.IndexOf("private bool ShouldShowNotification(", StringComparison.Ordinal)..];
        method = method[..method.IndexOf("#endregion", StringComparison.Ordinal)];
        Assert.DoesNotContain("IsHubOpen", method);
        Assert.Contains("notification.IsChat && !_settings.NotifyChatResponses", method);
        Assert.Contains("if (notification.IsChat)", method);
        Assert.Contains("_windowManager?.IsChatVisible == true", method);
        Assert.Contains("s_notifTypeMap.TryGetValue", method);
    }
}
