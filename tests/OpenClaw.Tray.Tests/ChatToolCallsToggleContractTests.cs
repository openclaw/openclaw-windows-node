namespace OpenClaw.Tray.Tests;

public sealed class ChatToolCallsToggleContractTests
{
    [Fact]
    public void ProductionTimeline_HonorsSettingsToolCallVisibilityToggle()
    {
        var root = Read("src", "OpenClaw.Tray.WinUI", "Chat", "OpenClawReactorChatRoot.cs");
        var timeline = Read("src", "OpenClaw.Tray.WinUI", "Chat", "ReactorChatTimeline.cs");
        var renderer = Read("src", "OpenClaw.Tray.WinUI", "Chat", "ToolCallCardRenderer.cs");
        var app = Read("src", "OpenClaw.Tray.WinUI", "App.xaml.cs");
        var settingsVm = Read("src", "OpenClaw.Tray.WinUI", "Presentation", "SettingsPageViewModel.cs");

        // Root still owns the shared tool-call visibility state and feeds it to
        // the timeline (independent of the composer).
        Assert.Contains("showToolCalls", root);
        Assert.Contains("toolCallsCollapseVersion", root);
        Assert.Contains("UseState(s_showToolCalls", root);
        Assert.Contains("UseState(s_toolCallsCollapseVersion", root);
        Assert.Contains("ToolCallsVisibilityChanged", root);

        // The single writer now lives on the root as a public static, invoked by
        // Settings and by startup seeding — no longer a composer callback.
        Assert.Contains("public static void SetToolCallsVisible(bool", root);
        Assert.Contains("s_showToolCalls = visible", root);
        Assert.DoesNotContain("OnShowToolCallsChanged", root);

        // Settings persists the preference and App applies every settings save to the
        // live timeline through the static writer.
        Assert.Contains("ShowChatToolCalls", settingsVm);
        Assert.Contains("OpenClawTray.Chat.OpenClawReactorChatRoot.SetToolCallsVisible", app);

        // Startup seeds visibility from the persisted setting.
        Assert.Contains("SetToolCallsVisible(_settings.ShowChatToolCalls)", app);

        // Timeline still consumes the props from the root.
        Assert.Contains("props.Timeline.ShowToolCalls", timeline);
        Assert.Contains("ToolCallsCollapseVersion", renderer);
        Assert.Contains("ChatToolActivityPresentation.Project(", timeline);
        Assert.Contains("props.Timeline.ShowToolCalls);", timeline);
        Assert.Contains("ChatToolActivityExpansionState", timeline);
    }

    [Fact]
    public void WorkspaceChatPage_MountsReactorRoot()
    {
        var page = Read("src", "OpenClaw.Tray.WinUI", "Pages", "ChatPage.xaml.cs");
        var host = Read("src", "OpenClaw.Tray.WinUI", "Chat", "ReactorChatHostExtensions.cs");

        Assert.Contains(".MountReactorChat(", page);
        Assert.Contains("var host = new ReactorHostControl();", host);
        Assert.Contains(
            "Component<OpenClawReactorChatRoot, OpenClawReactorChatRootProps>(props)",
            host);
        Assert.Contains("target.Child = host;", host);
    }

    [Fact]
    public void ShowThinkingSetting_GatesSuppliedReasoningButNotRunStatus()
    {
        var root = Read("src", "OpenClaw.Tray.WinUI", "Chat", "OpenClawReactorChatRoot.cs");
        var app = Read("src", "OpenClaw.Tray.WinUI", "App.xaml.cs");
        var coordinator = Read("src", "OpenClaw.Tray.WinUI", "App.SettingsChangeCoordinator.cs");
        var page = Read("src", "OpenClaw.Tray.WinUI", "Pages", "SettingsPage.xaml");

        Assert.Contains("public static void SetThinkingVisible(bool", root);
        Assert.Contains("UseState(s_showChatThinking", root);
        Assert.Contains("ShowReasoning: showChatThinking &&", root);
        Assert.Contains("ShowReasoningPreview: showChatThinking &&", root);
        Assert.Contains("ReasoningStream: showChatThinking && timeline.TurnActive", root);
        Assert.DoesNotContain("showChatThinking", root[root.IndexOf("ChatRunProgressProjection.Project(", StringComparison.Ordinal)..root.IndexOf("ShowReasoning:", StringComparison.Ordinal)]);
        Assert.Contains("SetThinkingVisible(_settings.ShowChatThinking)", app);
        Assert.Contains("SetThinkingVisible(settings.ShowChatThinking)", coordinator);
        Assert.Contains("AutomationProperties.AutomationId=\"SettingsPageShowThinking\"", page);
    }

    [Fact]
    public void ChatLinkSettingsToggles_BindAccessibleNamesToNamedCards()
    {
        var page = Read("src", "OpenClaw.Tray.WinUI", "Pages", "SettingsPage.xaml");

        Assert.Contains("x:Name=\"SettingsRow_ChatLinksExternally\"", page);
        Assert.Contains(
            "AutomationProperties.Name=\"{Binding Header, ElementName=SettingsRow_ChatLinksExternally}\"",
            page);
        Assert.Contains("x:Name=\"SettingsRow_ChatLinkPreviews\"", page);
        Assert.Contains(
            "AutomationProperties.Name=\"{Binding Header, ElementName=SettingsRow_ChatLinkPreviews}\"",
            page);
    }

    [Fact]
    public void HistoryLoadingAndFailureStates_HaveStableAutomationIds()
    {
        var timeline = Read("src", "OpenClaw.Tray.WinUI", "Chat", "ReactorChatTimeline.cs");
        var root = Read("src", "OpenClaw.Tray.WinUI", "Chat", "OpenClawReactorChatRoot.cs");

        foreach (var id in new[] { "ChatTimelineLoadingSkeleton", "ChatHistoryUnavailable", "ChatHistoryFailedStatus", "ChatHistoryRetry" })
            Assert.Contains($"\"{id}\"", timeline);
        Assert.Contains("nativeProvider.RetryHistoryAsync(", root);
    }

    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { TestRepositoryPaths.GetRepositoryRoot() }.Concat(parts).ToArray()));
}
