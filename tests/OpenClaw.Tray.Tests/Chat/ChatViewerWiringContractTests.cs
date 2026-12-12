namespace OpenClaw.Tray.Tests.Chat;

/// <summary>
/// Source guard for the WinUI-only adapters (the Workspace window, its chat page and the desktop companion's
/// quick chat) that feed <c>ChatSessionViewers</c> and <c>ChatNewChatSignal</c>;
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
        // Activation re-checks visibility first; then an activated (not deactivated) window reports that the user
        // focused the chat it shows, which the signals send only for an owner that shows one.
        var activated = Body(workspace, "private void OnActivatedForChatViewers(");
        var synced = activated.IndexOf("SyncChatViewers();", StringComparison.Ordinal);
        var deactivated = activated.IndexOf(
            "if (args.WindowActivationState == WindowActivationState.Deactivated) return;", StringComparison.Ordinal);
        Assert.InRange(synced, 0, deactivated);
        Assert.True(activated.IndexOf("CurrentApp.ChatSessionViewers?.Focus(this);", deactivated, StringComparison.Ordinal) > deactivated);
        Assert.True(activated.IndexOf("CurrentApp.ChatNewChatSignal?.Focus(this);", deactivated, StringComparison.Ordinal) > deactivated);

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

    private const string CurrentProviderLists =
        @"private bool IsListedByCurrentChatProvider\(string sessionKey\) =>\s+" +
        @"CurrentApp\.ChatProvider\?\.GatewayBridge\.GetSessionList\(\)\?\.Any\(session => session\.Key == sessionKey\) == true;";

    [Theory]
    [InlineData("internal void NavigateBack()")]
    [InlineData("private void NavigateForward()")]
    public void Workspace_RestoresHistoryChats_ThroughTheCurrentGatewaysSessionList(string signature)
    {
        // ChatGatewaySwitchDeclarationTests drives this order with the production tracker and history.
        var workspace = Source("Windows", "WorkspaceWindow.xaml.cs");
        var history = Body(workspace, signature);
        Assert.Contains("RenderRestoredDestination();", history);
        Assert.DoesNotContain("RenderDestination();", history);
        var restored = Body(workspace, "private void RenderRestoredDestination()");
        var check = restored.IndexOf(
            "_chat.RestoreSession(sessionKey, IsListedByCurrentChatProvider(sessionKey));", StringComparison.Ordinal);
        Assert.InRange(check, 0, restored.IndexOf("RenderDestination();", StringComparison.Ordinal));
        Assert.Matches(CurrentProviderLists, workspace);
        Assert.Contains("_shownConversation.Restored(sessionKey, listed, _reactorHost?.CurrentThreadId);",
            Body(Source("Pages", "ChatPage.xaml.cs"), "internal void RestoreSession("));
    }

    [Fact]
    public void Workspace_SelectsARetainedSidebarRow_ThroughTheCurrentGatewaysSessionList()
    {
        var workspace = Source("Windows", "WorkspaceWindow.xaml.cs");
        Assert.Matches(
            @"internal void SelectSession\(string sessionKey\) =>\s+Navigate\(new\(WorkspacePageId\.Home, sessionKey\)\);", workspace);
        var render = Body(workspace, "private void RenderDestination()");
        Assert.Matches(
            @"if \(_state\.Sessions\.Any\(session => session\.Key == sessionKey\) && !IsListedByCurrentChatProvider\(sessionKey\)\)\s+" +
            @"_chat\.RestoreSession\(sessionKey, listed: false\);[\s\S]*_chat\.QueueSession\(sessionKey\);",
            render);
        Assert.Matches(CurrentProviderLists, workspace);
    }

    [Fact]
    public void DesktopCompanionQuickChat_DeclaresItsShownConversation_UntilHiddenOrClosed_AndReportsItsFocus()
    {
        var host = Source("Windows", "DesktopCompanionChatHost.cs");

        Assert.Contains(
            "private void ReportShownChat() => _app?.ChatSessionViewers?.Show(this, _shownChat?.ViewedChat);", host);
        var open = Body(host, "public async Task OpenAsync(");
        Assert.Contains("onViewedChatChanged: _ => ReportShownChat(),", open);
        Assert.Contains("onDeclarationChanged: ReportShownChat);", open);
        // The first projection can run inside the mount, before the mount is shown, so showing it reports again.
        var shown = open.IndexOf("_shownChat = mounted;", StringComparison.Ordinal);
        Assert.True(shown > open.IndexOf("mounted.SetHostVisible(true);", StringComparison.Ordinal));
        Assert.True(open.IndexOf("ReportShownChat();", shown, StringComparison.Ordinal) > shown);
        // Hide clears it: a dismissed bubble, a hidden window, a provider change, and Dispose when the window closes.
        var hide = Body(host, "public void Hide()");
        var cleared = hide.IndexOf("_shownChat = null;", StringComparison.Ordinal);
        Assert.True(cleared >= 0 && hide.IndexOf("ReportShownChat();", cleared, StringComparison.Ordinal) > cleared);
        Assert.Contains("Hide();", Body(host, "private void OnProviderChanged("));
        Assert.Contains("Hide();", Body(host, "public void Dispose()"));
        var window = Source("Windows", "DesktopCompanionWindow.cs");
        Assert.Contains("_chat.Dispose();", Body(window, "private void OnClosed("));
        Assert.Contains("_chat.Hide();", Body(window, "void IDesktopCompanionView.Hide()"));

        // Activating the companion window reports its quick chat as focused; ChatSessionViewers sends nothing
        // while the bubble shows no chat.
        Assert.Contains("public void ReportFocused() => _app?.ChatSessionViewers?.Focus(this);", host);
        Assert.Contains("Activated += OnActivated;", window);
        Assert.Contains("Activated -= OnActivated;", Body(window, "private void OnClosed("));
        var activated = Body(window, "private void OnActivated(");
        Assert.Contains("if (!_closed && args.WindowActivationState != WindowActivationState.Deactivated)", activated);
        Assert.Contains("_chat.ReportFocused();", activated);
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
