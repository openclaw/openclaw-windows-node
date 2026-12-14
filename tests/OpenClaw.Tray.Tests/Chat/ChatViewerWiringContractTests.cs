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
