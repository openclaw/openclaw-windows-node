namespace OpenClaw.Tray.Tests.Chat;

/// <summary>
/// Source guard for the WinUI-only adapters that feed <c>ChatSessionViewers</c> and <c>ChatNewChatSignal</c>;
/// their timing rules and <c>ChatVisibilityPolicy</c> are covered behaviorally by
/// <see cref="ChatSessionViewersTests"/>, <see cref="ChatNewChatSignalTests"/> and <c>ChatVisibilityPolicyTests</c>.
/// retirement_condition: replace with a native Workspace test that observes <c>sessions.viewers.set</c>
/// through the Gateway fixture once the fixture advertises the method and Tray UI tests run in the
/// required local closeout.
/// </summary>
public sealed class ChatViewerWiringContractTests
{
    private static string Source(params string[] path) =>
        File.ReadAllText(Path.Combine([TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI", .. path]));

    private static string Body(string source, string signature)
    {
        var body = source[source.IndexOf(signature, StringComparison.Ordinal)..];
        return body[..body.IndexOf("\n    }", StringComparison.Ordinal)];
    }

    [Fact]
    public void Workspace_DeclaresOnlyItsVisibleChat_AndForwardsWindowLifecycle()
    {
        var workspace = Source("Windows", "WorkspaceWindow.xaml.cs");

        // IsChatVisible is the visible, not minimized, not closed Home page (ChatVisibilityPolicy).
        var sync = Body(workspace, "private void SyncChatViewers()");
        Assert.Contains("CurrentApp.ChatSessionViewers?.Show(this, IsChatVisible", sync);
        Assert.Contains("ChatVisibilityPolicy.DeclaredChat(_chat.ShowsNativeConversation, _chat.RequestedSessionKey,", sync);
        Assert.Contains("_chat.ComposerChat, _chat.FindDraft, SelectedAgentId)", sync);
        Assert.Contains("CurrentApp.ChatNewChatSignal?.Show(this, IsChatVisible", sync);
        Assert.Contains("ChatVisibilityPolicy.ReportedNewChat(_chat.ShowsNativeConversation, _chat.RequestedSessionKey,", sync);
        Assert.Contains("_chat.ViewedChatChanged += SyncChatViewers;", workspace);
        Assert.Contains("AppWindow.Changed += OnAppWindowChangedForChatViewers;", workspace);
        Assert.Contains("Activated += OnActivatedForChatViewers;", workspace);
        // Activation only re-checks visibility: focus alone declares nothing, as in the web UI.
        var activated = Body(workspace, "private void OnActivatedForChatViewers(");
        Assert.Contains("SyncChatViewers();", activated);
        Assert.DoesNotContain("ChatSessionViewers", activated);

        var closed = Body(workspace, "private void OnClosed(");
        var cleared = closed.IndexOf("SyncChatViewers();", StringComparison.Ordinal);
        Assert.InRange(cleared, 0, closed.IndexOf("_chat.CloseSurface();", StringComparison.Ordinal));
        Assert.True(closed.IndexOf("IsClosed = true;", StringComparison.Ordinal) < cleared);
    }

    [Fact]
    public void Workspace_DeclaresTheDestinationAsSoonAsNavigationCommitsIt()
    {
        var workspace = Source("Windows", "WorkspaceWindow.xaml.cs");

        var render = Body(workspace, "private void RenderDestination()");
        Assert.Matches(@"_chat\.QueueSession\(sessionKey\);\s*(//[^\n]*\n\s*)*SyncChatViewers\(\);", render);
        Assert.Contains("SyncChatViewers();", Body(workspace, "private void OnChatSessionSelected("));
        Assert.Contains("SyncChatViewers();", Body(workspace, "private void OnChatSessionPromoted("));
    }

    [Fact]
    public void ChatPage_ShowsOnlyTheNativeConversation_AndReportsSurfaceChanges()
    {
        var page = Source("Pages", "ChatPage.xaml.cs");

        // The WebView2 fallback hosts the web client, which declares its own chats.
        Assert.Contains(
            "_pageActive && !_webViewMode && !_sessionRemoved && ChatHost.Visibility == Visibility.Visible",
            page);
        // Drafts queued by navigation and drafts the composer opened itself; the policy reads their Gateway key.
        Assert.Contains("_pendingDrafts.GetValueOrDefault(sessionKey) ?? _reactorHost?.FindDraft(sessionKey)", page);
        Assert.Contains("onViewedChatChanged: _ =>", page);
        Assert.Contains("internal ShownNewChat? ComposerNewChat => _reactorHost?.NewChat;", page);
        // A declaration change without a render only re-syncs; it does not end a navigation request.
        Assert.Matches(@"onDeclarationChanged: \(\) =>\s*\{\s*if \(!ReferenceEquals\(_reactorHost, mountedHost\)\) return;\s*_shownConversation\.ComposerShows\(_reactorHost\?\.ShowsListedChat == true\);\s*ViewedChatChanged\?\.Invoke\(\);\s*\}\);", page);
        foreach (var owner in new[] { "internal void SuspendSurface()", "internal void Initialize(Window ownerWindow)" })
            Assert.Contains("ViewedChatChanged?.Invoke();", Body(page, owner));
        // After a switch to another saved Gateway, the previous Gateway's conversation is not the new one's
        // until the page remounts it, and the remount reports the change so the window shows it again.
        var shows = page[page.IndexOf("internal bool ShowsNativeConversation =>", StringComparison.Ordinal)..];
        shows = shows[..shows.IndexOf(';')];
        Assert.Contains("ChatVisibilityPolicy.IsCurrentGatewayConversation(_mountedProvider, CurrentApp.ChatProvider)", shows);
        var surface = Body(page, "private void ShowReactorSurface()");
        var mounted = surface.IndexOf("_mountedProvider = provider;", StringComparison.Ordinal);
        Assert.True(mounted >= 0 && surface.IndexOf("ViewedChatChanged?.Invoke();", mounted, StringComparison.Ordinal) > mounted);
    }

    [Fact]
    public void ChatPage_WaitsForAListedChat_AfterMountingFromAnotherProvider()
    {
        // ChatGatewaySwitchDeclarationTests drives these calls in this order with the production types.
        var page = Source("Pages", "ChatPage.xaml.cs");

        var shows = page[page.IndexOf("internal bool ShowsNativeConversation =>", StringComparison.Ordinal)..];
        shows = shows[..shows.IndexOf(';')];
        Assert.Contains("!_shownConversation.AwaitingListedChat", shows);
        var surface = Body(page, "private void ShowReactorSurface()");
        var mounting = surface.IndexOf("_shownConversation.Mounting(provider);", StringComparison.Ordinal);
        Assert.InRange(mounting, 0, surface.IndexOf("ownerWindow.MountReactorChat(", StringComparison.Ordinal));
        Assert.True(mounting > surface.IndexOf("_pendingSessionKey = threadIdToMount;", StringComparison.Ordinal));
        var rendered = surface[surface.IndexOf("onViewedChatChanged: _ =>", StringComparison.Ordinal)..];
        rendered = rendered[..rendered.IndexOf("onDeclarationChanged:", StringComparison.Ordinal)];
        var end = rendered.IndexOf("_shownConversation.ComposerRendered();", StringComparison.Ordinal);
        Assert.True(end >= 0 && rendered.IndexOf(
            "_shownConversation.ComposerShows(_reactorHost?.ShowsListedChat == true);", end, StringComparison.Ordinal) > end);
        // The first projection may run inside the mount, before the host is current.
        var mounted = surface.IndexOf("_mountedProvider = provider;", StringComparison.Ordinal);
        var firstProjection = surface.IndexOf("_shownConversation.ComposerShows(mountedHost.ShowsListedChat);", StringComparison.Ordinal);
        Assert.True(firstProjection > mounted && mounted >= 0);
        Assert.True(surface.IndexOf("ViewedChatChanged?.Invoke();", firstProjection, StringComparison.Ordinal) > firstProjection);
    }

    [Fact]
    public void ChatPage_RequestsTheNavigatedChat_UntilTheComposerRendersIt()
    {
        var page = Source("Pages", "ChatPage.xaml.cs");

        Assert.Contains("_shownConversation.Request(sessionKey);", Body(page, "internal void QueueSession("));
        Assert.Contains("_shownConversation.Clear();", Body(page, "internal void ClearRemovedSession("));
        var promoted = Body(page, "private void OnComposerSessionPromoted(");
        Assert.True(promoted.IndexOf("_shownConversation.Request(sessionKey);", StringComparison.Ordinal)
            is var request and >= 0 && request < promoted.IndexOf("SessionPromoted?.Invoke(", StringComparison.Ordinal));
        var surface = Body(page, "private void ShowReactorSurface()");
        Assert.Contains("_shownConversation.HandedOff(pendingSessionKey!);", surface);
        Assert.Contains("_shownConversation.HandedOff(pendingSessionKey);", surface);
        Assert.Contains("_shownConversation.ComposerRendered();", surface);
        Assert.Contains("_shownConversation.EndUnhandedRequest();", surface);
        // The WebView2 fallback takes the queued session without handing it to the native composer.
        Assert.Contains("_shownConversation.EndUnhandedRequest();",
            Body(page, "private void ShowWebViewSurface("));
    }

    [Fact]
    public void ChatPage_ShowsTheComposersSelection_FromTheMomentItIsCommitted()
    {
        // ChatGatewaySwitchDeclarationTests drives this order with the production types: the window syncs inside
        // SessionSelected, before the chat view renders the selection.
        var selected = Body(Source("Pages", "ChatPage.xaml.cs"), "internal void OnComposerSessionSelected(");
        var handedOff = selected.IndexOf("_shownConversation.HandedOff(sessionKey);", StringComparison.Ordinal);
        var raised = selected.IndexOf("SessionSelected?.Invoke(sessionKey, previousSessionKey);", StringComparison.Ordinal);
        Assert.InRange(handedOff, 0, raised);
        Assert.True(selected.IndexOf("ViewedChatChanged?.Invoke();", raised, StringComparison.Ordinal) > raised);
    }

    [Fact]
    public void Workspace_RestoresHistoryChats_ThroughTheCurrentGatewaysSessionList()
    {
        // ChatGatewaySwitchDeclarationTests drives this order with the production tracker and history.
        var workspace = Source("Windows", "WorkspaceWindow.xaml.cs");
        foreach (var signature in new[] { "internal void NavigateBack()", "private void NavigateForward()" })
        {
            var history = Body(workspace, signature);
            Assert.Contains("RenderRestoredDestination();", history);
            Assert.DoesNotContain("RenderDestination();", history);
        }
        var restored = Body(workspace, "private void RenderRestoredDestination()");
        var check = restored.IndexOf(
            "_chat.RestoreSession(sessionKey, _state.Sessions.Any(session => session.Key == sessionKey));",
            StringComparison.Ordinal);
        Assert.InRange(check, 0, restored.IndexOf("RenderDestination();", StringComparison.Ordinal));
        Assert.Contains("_shownConversation.Restored(sessionKey, listed, _reactorHost?.CurrentThreadId);",
            Body(Source("Pages", "ChatPage.xaml.cs"), "internal void RestoreSession("));
    }

    [Fact]
    public void Coordinator_DeclaresOnTheCurrentOperatorClient()
    {
        var coordinator = Source("Chat", "OpenClawChatCoordinator.cs");

        Assert.Contains("SessionViewers.SetClient(client);", coordinator);
        Assert.Contains("SessionViewers.Dispose();", coordinator);
        Assert.Contains("NewChatSignal.SetClient(client);", coordinator);
        Assert.Contains("NewChatSignal.Dispose();", coordinator);
    }
}
