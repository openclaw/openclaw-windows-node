using OpenClawTray.Presentation;
using OpenClawTray.Services;
using System.Text.Json;

namespace OpenClaw.Tray.Tests.Presentation;

public sealed class WorkspaceHomeTabsTests
{
    private const string MainKey = "agent:main:main";

    [Fact]
    public void Strip_ShowsForMainChatAndHelperOnly()
    {
        Assert.Equal(WorkspaceHomeTab.Home,
            WorkspaceHomeTabs.SelectedTab(new(WorkspacePageId.Home, MainKey), MainKey, helperAvailable: true));
        Assert.Equal(WorkspaceHomeTab.Home,
            WorkspaceHomeTabs.SelectedTab(new(WorkspacePageId.Home), MainKey, helperAvailable: true));
        Assert.Null(WorkspaceHomeTabs.SelectedTab(new(WorkspacePageId.Home, "agent:main:other"), MainKey, helperAvailable: true));
        Assert.Null(WorkspaceHomeTabs.SelectedTab(new(WorkspacePageId.Notifications), MainKey, helperAvailable: true));
        Assert.Null(WorkspaceHomeTabs.SelectedTab(WorkspaceDestination.Settings("usage", embedded: true), MainKey, helperAvailable: true));
    }

    [Fact]
    public void Strip_HidesOnOlderGateways_ButKeepsAShownHelperDuringReconnect()
    {
        Assert.Null(WorkspaceHomeTabs.SelectedTab(new(WorkspacePageId.Home, MainKey), MainKey, helperAvailable: false));
        Assert.Equal(WorkspaceHomeTab.AskOpenClaw,
            WorkspaceHomeTabs.SelectedTab(new(WorkspacePageId.AskOpenClaw), MainKey, helperAvailable: false));
        Assert.False(WorkspaceHomeTabs.ShouldPruneHelper(connected: false, helperAvailable: false));
        Assert.True(WorkspaceHomeTabs.ShouldPruneHelper(connected: true, helperAvailable: false));
        Assert.False(WorkspaceHomeTabs.ShouldPruneHelper(connected: true, helperAvailable: true));
    }

    [Fact]
    public void ResolveHome_OpensRememberedTabOnlyWhenTheHelperIsOffered()
    {
        Assert.Equal(new WorkspaceDestination(WorkspacePageId.Home, MainKey),
            WorkspaceHomeTabs.ResolveHome(WorkspaceHomeTab.Home, helperAvailable: true, MainKey));
        Assert.Equal(new WorkspaceDestination(WorkspacePageId.AskOpenClaw),
            WorkspaceHomeTabs.ResolveHome(WorkspaceHomeTab.AskOpenClaw, helperAvailable: true, MainKey));
        Assert.Equal(new WorkspaceDestination(WorkspacePageId.Home, MainKey),
            WorkspaceHomeTabs.ResolveHome(WorkspaceHomeTab.AskOpenClaw, helperAvailable: false, MainKey));
    }

    [Theory]
    [InlineData(null, WorkspaceHomeTab.Home)]
    [InlineData("", WorkspaceHomeTab.Home)]
    [InlineData("home", WorkspaceHomeTab.Home)]
    [InlineData("ask-openclaw", WorkspaceHomeTab.AskOpenClaw)]
    [InlineData(" ask-openclaw ", WorkspaceHomeTab.AskOpenClaw)]
    [InlineData("Ask-OpenClaw", WorkspaceHomeTab.Home)]
    [InlineData("custodian", WorkspaceHomeTab.Home)]
    public void Parse_TreatsUnknownTagsAsHome(string? stored, WorkspaceHomeTab expected) =>
        Assert.Equal(expected, WorkspaceHomeTabs.Parse(stored));

    [Fact]
    public void RememberedTab_IsPerGatewayAndSurvivesRestart()
    {
        using var temp = new TempDir();
        using (var store = new SettingsStore(new SettingsManager(temp.Path), new RecordingUiDispatcher()))
        {
            Assert.Equal(WorkspaceHomeTab.Home, store.Current.HomeTabFor("gw-a"));
            store.Update(null, editor => editor.SetHomeTab("gw-a", WorkspaceHomeTab.AskOpenClaw));
            store.Update(null, editor => editor.SetHomeTab(null, WorkspaceHomeTab.Home));
            Assert.Equal(WorkspaceHomeTab.AskOpenClaw, store.Current.HomeTabFor("gw-a"));
            Assert.Equal(WorkspaceHomeTab.Home, store.Current.HomeTabFor("gw-b"));
        }

        using var reloaded = new SettingsStore(new SettingsManager(temp.Path), new RecordingUiDispatcher());
        Assert.Equal(WorkspaceHomeTab.AskOpenClaw, reloaded.Current.HomeTabFor(" gw-a "));
        Assert.Equal(WorkspaceHomeTab.Home, reloaded.Current.HomeTabFor(null));
        using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(temp.Path, "settings.json")));
        var tabs = saved.RootElement.GetProperty("HomeTabByGateway");
        Assert.Equal("ask-openclaw", tabs.GetProperty("gw-a").GetString());
        Assert.Equal("home", tabs.GetProperty(PinnedPages.UnconfiguredScope).GetString());
    }

    [Fact]
    public void RememberedTab_UnknownStoredValuesReadAsHome()
    {
        using var temp = new TempDir();
        File.WriteAllText(Path.Combine(temp.Path, "settings.json"),
            """{"HomeTabByGateway":{"gw-a":"future-tab","":"ask-openclaw","gw-b":"ask-openclaw"}}""");
        using var store = new SettingsStore(new SettingsManager(temp.Path), new RecordingUiDispatcher());
        Assert.Equal(WorkspaceHomeTab.Home, store.Current.HomeTabFor("gw-a"));
        Assert.Equal(WorkspaceHomeTab.AskOpenClaw, store.Current.HomeTabFor("gw-b"));
    }

    [Fact]
    public void ExistingSettingsWithoutHomeTabByGateway_LoadAndAcceptRememberedTab()
    {
        using var temp = new TempDir();
        File.WriteAllText(Path.Combine(temp.Path, "settings.json"), """{"PreferredGatewayId":"gw-a"}""");

        using (var store = new SettingsStore(new SettingsManager(temp.Path), new RecordingUiDispatcher()))
        {
            Assert.Equal(WorkspaceHomeTab.Home, store.Current.HomeTabFor("gw-a"));
            store.Update(null, editor => editor.SetHomeTab("gw-a", WorkspaceHomeTab.AskOpenClaw));
        }

        using var reloaded = new SettingsStore(new SettingsManager(temp.Path), new RecordingUiDispatcher());
        Assert.Equal(WorkspaceHomeTab.AskOpenClaw, reloaded.Current.HomeTabFor("gw-a"));
    }
}
