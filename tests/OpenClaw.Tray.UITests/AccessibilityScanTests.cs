using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows.Automation;
using Axe.Windows.Core.Enums;
using Xunit;

namespace OpenClaw.Tray.UITests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AccessibilityCollection : ICollectionFixture<AccessibilityAppFixture>
{
    public const string Name = "Accessibility app";
}

/// <summary>
/// Scans every native Hub page in the real OpenClaw process. The test process
/// remains separate because Axe.Windows drives the target through UI Automation.
/// </summary>
[Collection(AccessibilityCollection.Name)]
public sealed class AccessibilityScanTests
{
    private readonly AccessibilityAppFixture _app;

    public AccessibilityScanTests(AccessibilityAppFixture app)
    {
        _app = app;
    }

    private static readonly IReadOnlyDictionary<string, RuleId[]> PageRuleExclusions =
        new Dictionary<string, RuleId[]>
        {
            // The public GridSplitter has an app-supplied localized name/type. Its
            // CommunityToolkit SizerBase child peer still reports both types as
            // "custom" and cannot be configured by the consuming XAML page.
            ["ConfigPage"] = [RuleId.LocalizedControlTypeNotCustom],
        };

    public static IEnumerable<object[]> PageTestData()
    {
        yield return ["ChatPage", "chat", "ChatComposerInput"];
        yield return ["ConfigPage", "config", "ConfigPageMarker"];
        yield return ["ConnectionPage", "connection", "ConnectionPageMarker"];
        yield return ["CronPage", "cron", "CronPageMarker"];
        yield return ["DashboardsPage", "dashboards", "DashboardsOpenConnection"];
        yield return ["DebugPage", "debug", "DebugPageMarker"];
        yield return ["SystemsPage", "systems", "SystemsPageMarker"];
        yield return ["AboutPage", "about", "AboutPageMarker"];
        yield return ["NotificationsPage", "notifications", "NotificationsPageMarker"];
        yield return ["PermissionsPage", "permissions", "PermissionsPageMarker"];
        yield return ["SandboxPage", "sandbox", "SandboxPageMarker"];
        yield return ["SessionsPage", "sessions", "SessionsPageMarker"];
        yield return ["SettingsPage", "settings", "SettingsPageMarker"];
        yield return ["UsagePage", "usage", "UsagePageMarker"];
        yield return ["VoiceSettingsPage", "voice", "VoiceSettingsPageMarker"];
        yield return ["ChatPage", "workspace", "ChatComposerInput"];
        yield return ["WorkspacePage", "agent:main:workspace", "WorkspacePageMarker"];
    }

    [Theory]
    [Trait("Category", "Accessibility")]
    [MemberData(nameof(PageTestData))]
    public async Task Page_PassesAccessibilityScan(
        string pageName,
        string pageTag,
        string pageMarkerAutomationId)
    {
        await _app.NavigateAsync(
            pageTag,
            pageName,
            pageMarkerAutomationId);
        PageRuleExclusions.TryGetValue(pageName, out var exclusions);
        AxeHelper.AssertNoAccessibilityErrors(
            _app.HubWindowHandle,
            exclusions,
            context: pageName);
    }

    [Theory]
    [Trait("Category", "Accessibility")]
    [InlineData("sandbox", "SandboxPage", "SandboxPageMarker", "ScopeExpander", "SandboxPage_WhatGetsContained/Header")]
    [InlineData("settings", "SettingsPage", "SettingsPageMarker", "GeneralNotificationsCard", "SettingsRow_Notifications_Header/Header")]
    public async Task SettingsExpanders_ExposeNamesWhenExpandedAndCollapsed(
        string pageTag,
        string pageName,
        string pageMarkerAutomationId,
        string automationId,
        string headerPath)
    {
        // Resolve the expected header from the compiled resources instead of hard-coding
        // English. The fixture launches Companion with OPENCLAW_LANGUAGE=en-US, so this host
        // must resolve the oracle in that same language: an unqualified context follows the
        // test host's display language and returns e.g. Korean when this test runs on its own
        // on a Korean-display Windows host.
        var resources = new Microsoft.Windows.ApplicationModel.Resources.ResourceManager(
            Path.Combine(AppContext.BaseDirectory, "OpenClaw.Tray.WinUI.pri"));
        var expectedNameContext = resources.CreateResourceContext();
        expectedNameContext.QualifierValues["Language"] = AccessibilityAppFixture.LaunchLanguage;
        var expectedName = resources.MainResourceMap.GetValue(
            "Resources/" + headerPath, expectedNameContext).ValueAsString;
        Assert.False(string.IsNullOrWhiteSpace(expectedName));
        await _app.NavigateAsync(pageTag, pageName, pageMarkerAutomationId);
        var hub = AutomationElement.FromHandle(_app.HubWindowHandle);
        var group = hub.FindFirst(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
        Assert.NotNull(group);

        // The Toolkit expander names its focusable disclosure from a string Header only.
        var disclosure = Assert.Single(group.FindAll(
            TreeScope.Descendants,
            new PropertyCondition(AutomationElement.IsExpandCollapsePatternAvailableProperty, true))
            .Cast<AutomationElement>());
        var pattern = (ExpandCollapsePattern)disclosure.GetCurrentPattern(
            ExpandCollapsePattern.Pattern);
        var originalState = pattern.Current.ExpandCollapseState;
        try
        {
            pattern.Collapse();
            Assert.Equal(expectedName, disclosure.Current.Name);
            pattern.Expand();
            Assert.Equal(expectedName, disclosure.Current.Name);
        }
        finally
        {
            if (originalState == ExpandCollapseState.Collapsed)
                pattern.Collapse();
            else
                pattern.Expand();
        }
    }

    [Fact]
    [Trait("Category", "Accessibility")]
    public async Task ChatComposerControls_ExposeOnscreenLayoutThroughUia()
    {
        await _app.NavigateAsync(
            "chat",
            "ChatPage",
            "ChatComposerInput");
        var hub = AutomationElement.FromHandle(_app.HubWindowHandle);
        foreach (var automationId in new[]
        {
            "ChatComposerInput",
            "ChatComposerAttach",
            "ChatComposerModelPicker",
            "ChatComposerVoice",
            "ChatComposerPrimaryAction",
        })
        {
            var element = await WaitForOnscreenLayoutAsync(hub, automationId);
            Assert.False(element.Current.IsOffscreen);
            Assert.True(element.Current.BoundingRectangle.Width > 0);
            Assert.True(element.Current.BoundingRectangle.Height > 0);
        }
        Assert.Null(hub.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "ChatComposerSessionPicker")));
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    [Trait("Category", "Accessibility")]
    public async Task AutomationsDisconnected_PassesAccessibilityInBothThemes(string theme)
    {
        using var fixture = new AccessibilityAppFixture(initializeAxe: false, theme: theme, initialRoute: "cron");
        await fixture.NavigateAsync("cron", "CronPage", "CronPageMarker");
        var hub = AutomationElement.FromHandle(fixture.HubWindowHandle);
        Assert.NotNull(hub.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "AutomationsOpenConnection")));
        AxeHelper.AssertNoAccessibilityErrors(hub.Current.ProcessId, fixture.HubWindowHandle,
            context: $"Disconnected Automations {theme}");
    }

    private static async Task<AutomationElement> WaitForOnscreenLayoutAsync(
        AutomationElement hub,
        string automationId)
    {
        var timeout = Stopwatch.StartNew();
        while (timeout.Elapsed < TimeSpan.FromSeconds(5))
        {
            var element = hub.FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(
                    AutomationElement.AutomationIdProperty,
                    automationId));
            if (element is not null)
            {
                var bounds = element.Current.BoundingRectangle;
                if (!element.Current.IsOffscreen
                    && bounds.Width > 0
                    && bounds.Height > 0)
                {
                    return element;
                }
            }

            await Task.Delay(50);
        }

        throw new TimeoutException(
            $"Composer control '{automationId}' did not expose onscreen nonzero UIA bounds.");
    }
}
