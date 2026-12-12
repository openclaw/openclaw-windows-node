using System.Windows.Automation;
using System.Diagnostics;
using System.Text.Json;
using OpenClaw.Connection;
using OpenClaw.GatewayFixtureHost;
using OpenClaw.SetupEngine;
using OpenClaw.Shared;
using OpenClaw.TestSupport.Gateway;

namespace OpenClaw.Tray.UITests;

public sealed partial class GatewayFixtureUiTests
{
    [GatewayFixtureUiTheory]
    [InlineData(null, false)]
    [InlineData(SetupNativeDestination.Chat, false)]
    [InlineData(SetupNativeDestination.Chat, true)]
    [Trait("Category", "GatewayFixture")]
    public async Task SharedRootDialog_DefersNavigationAndRejectsNativeBinding(
        SetupNativeDestination? destination, bool settingsOrigin)
    {
        var scenario = GatewayScenario.CreateNativeSetup((method, _) => method == "openclaw.setup.verify"
            ? new { ok = true, modelRef = "fixture/browse", latencyMs = 1 }
            : throw new InvalidOperationException($"Unexpected setup operation: {method}"));
        await WithAppAsync(async run =>
        {
            await run.InvokeAsync("app.navigate", new { page = "chat" });
            await WaitVerifiedChatAsync(run);
            if (destination == SetupNativeDestination.Chat)
                await SelectSessionAsync(run, GatewayScenario.OtherSessionTitle, GatewayScenario.OtherSessionKey);
            var window = await WaitForHubAsync(run, "Workspace window with the chat composer");
            var hwnd = window.Current.NativeWindowHandle;
            var composer = await WaitForElementByIdAsync(run, "ChatComposerInput", "chat composer");
            var identity = composer.GetRuntimeId();
            const string draft = "Keep this draft behind the shared-root dialog";
            ((ValuePattern)composer.GetCurrentPattern(ValuePattern.Pattern)).SetValue(draft);
            // Native text can update before the controlled composer accepts the draft.
            await WaitUiAsync(run, () =>
                FindById(run, "ChatComposerInput") is { Current.IsOffscreen: false } input
                && input.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
                && ((ValuePattern)pattern).Current.Value == draft
                && FindById(run, "ChatComposerPrimaryAction") is
                    { Current.Name: "Send", Current.IsEnabled: true },
                "composer draft accepted before modal navigation");
            if (settingsOrigin)
            {
                await run.InvokeAsync("app.navigate", new { page = "sessions" });
                await OpenSessionsResetDialogAsync(run, "Settings-origin ContentDialog");
            }
            else
            {
                if (destination is null)
                {
                    var toggled = false;
                    await WaitUiAsync(run, () =>
                    {
                        if (window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty,
                            "WorkspaceReopenPane")) is { Current.IsOffscreen: false })
                            return true;
                        if (!toggled && window.FindFirst(TreeScope.Descendants, new PropertyCondition(
                            AutomationElement.AutomationIdProperty, "WorkspaceTogglePane")) is { Current.IsOffscreen: false } toggle)
                        {
                            toggled = true;
                            Invoke(toggle);
                        }
                        return false;
                    }, "collapsed pane before assistant selection");
                }
                var selector = await WaitForModalAssistantSelectorAsync(run, window);
                ((ExpandCollapsePattern)selector.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
                Invoke(await WaitForElementByIdAsync(run, "WorkspaceNewAgent", "new assistant action"));
                await WaitUiAsync(run, () => FindById(run, "AgentCreationDialog") is not null, "chat-origin ContentDialog");
            }
            // The dialog element can appear before its buttons join the UIA tree.
            var dialogIdentity = (await WaitForButtonAsync(run, "Cancel", "dialog Cancel button")).GetRuntimeId();
            var route = destination == SetupNativeDestination.Chat ? "chat" : "settings";
            var marker = destination switch
            {
                SetupNativeDestination.Chat => "ChatComposerInput",
                _ => "SettingsPageMarker"
            };
            if (destination is { } target)
            {
                var start = run.Profile.CreateStartInfo(
                    Environment.GetEnvironmentVariable("OPENCLAW_GATEWAY_FIXTURE_APP")!, run.McpPort,
                    IssueSyntheticHandoff(run.Profile, target));
                using var sender = Process.Start(start) ?? throw new InvalidOperationException("Handoff forwarding failed.");
                await File.WriteAllTextAsync(Path.Combine(run.ArtifactsDirectory, "handoff-sender.json"),
                    JsonSerializer.Serialize(new { pid = sender.Id, startedUtc = sender.StartTime.ToUniversalTime(),
                        executable = start.FileName, run.Profile.DataDirectory, run.McpPort }));
                try
                {
                    await sender.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                    Assert.Equal(0, sender.ExitCode);
                }
                finally
                {
                    if (!sender.HasExited)
                    {
                        sender.Kill(entireProcessTree: true);
                        await sender.WaitForExitAsync();
                    }
                }
                var receiptPath = Path.Combine(run.Profile.DataDirectory, "setup-dashboard-handoff", "pending.json");
                await run.WaitForAsync(() => Task.FromResult(!File.Exists(receiptPath)),
                    description: "native request consumed", timeout: HandoffSettleTimeout);
                Assert.Contains(run.Gateway.Requests,
                    request => request.Method == "openclaw.setup.verify" && request.Outcome == "ok");
                var registry = new GatewayRegistry(run.Profile.DataDirectory);
                var identityPath = registry.GetIdentityDirectory(run.Profile.GatewayId);
                File.Delete(Path.Combine(identityPath, "device-key-ed25519.json"));
                new DeviceIdentity(identityPath).Initialize();
            }
            else
                await run.InvokeAsync("app.navigate", new { page = route });

            if (destination != SetupNativeDestination.Chat)
                Assert.Null(FindById(run, marker));
            Assert.Null(FindById(run, "ConnectionPageMarker"));
            Assert.Equal(dialogIdentity, (await WaitForButtonAsync(run, "Cancel", "retained dialog Cancel button")).GetRuntimeId());
            if (settingsOrigin)
            {
                Assert.False((await WaitForElementByIdAsync(run, "SessionsPageMarker", "Sessions page behind the dialog")).Current.IsOffscreen);
                Assert.True(FindById(run, "ChatComposerInput") is null or { Current.IsOffscreen: true });
            }
            else
            {
                var retainedComposer = await WaitForElementByIdAsync(run, "ChatComposerInput", "retained chat composer");
                Assert.Equal(identity, retainedComposer.GetRuntimeId());
                Assert.Equal(draft, ((ValuePattern)retainedComposer.GetCurrentPattern(ValuePattern.Pattern)).Current.Value);
                if (destination == SetupNativeDestination.Chat)
                    await AssertSessionSelectedAsync(run, GatewayScenario.OtherSessionTitle);
            }
            Assert.Null(FindById(run, "ChatNativeSetupError"));
            var cancel = await WaitForButtonAsync(run, "Cancel", "dialog Cancel button before closing");
            OwnedWindowCapture.Save(run, window, "shared-root-dialog-retains-origin.png", cancel);
            Invoke(cancel);
            var afterDialogMarker = destination is null ? marker : "ConnectionPageMarker";
            var destinationWindow = await WaitForAppWindowAsync(run, candidate => candidate.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, afterDialogMarker)) is { Current.IsOffscreen: false },
                "deferred ordinary Settings or native-failure recovery destination");
            Assert.Equal(hwnd, destinationWindow.Current.NativeWindowHandle);
            await run.InvokeAsync("app.navigate", new { page = route });
            await WaitUiAsync(run, () => FindById(run, marker) is { Current.IsOffscreen: false }, "unbound ordinary destination");
            Assert.Null(FindText(run, "The verified Gateway or agent changed. Return to the original Gateway and reopen AI setup. No other account was opened."));
            Assert.Null(FindById(run, "ChatNativeSetupError"));
            await run.InvokeAsync("app.navigate", new { page = "chat" });
            AutomationElement? retainedChat = null;
            await WaitUiAsync(run, () => (retainedChat = FindById(run, "ChatComposerInput")) is { Current.IsOffscreen: false },
                "retained chat");
            Assert.Equal(identity, retainedChat!.GetRuntimeId());
            var draftWatch = Stopwatch.StartNew();
            await WaitUiAsync(run, () => FindById(run, "ChatComposerInput") is { } input
                && ((ValuePattern)input.GetCurrentPattern(ValuePattern.Pattern)).Current.Value == draft,
                "retained chat draft after the Settings round trip");
            output.WriteLine($"Retained draft observed after {draftWatch.ElapsedMilliseconds} ms.");
            if (destination == SetupNativeDestination.Chat)
                await AssertSessionSelectedAsync(run, GatewayScenario.OtherSessionTitle);
            await run.InvokeAsync("app.navigate", new { page = route });
            await WaitUiAsync(run, () => FindById(run, marker) is { Current.IsOffscreen: false }, "later ordinary destination visit");
            Assert.Null(FindText(run, "The verified Gateway or agent changed. Return to the original Gateway and reopen AI setup. No other account was opened."));
            Assert.Null(FindById(run, "ChatNativeSetupError"));
            OwnedWindowCapture.Save(run, destinationWindow, "shared-root-dialog-later-unbound-destination.png",
                await WaitForElementByIdAsync(run, marker, "later ordinary destination marker"));
            Assert.DoesNotContain(run.Gateway.Requests, request => request.Method == "agents.create");
            Assert.DoesNotContain(run.Gateway.Requests, request => request.Method == "sessions.reset");
        }, scenario: scenario);
    }

    private static async Task<AutomationElement> WaitForModalAssistantSelectorAsync(
        GatewayFixtureRun run, AutomationElement window)
    {
        var reopenInvoked = false;
        AutomationElement? selector = null;
        await WaitUiAsync(run, () =>
        {
            // A ready composer does not establish that its NavigationView pane is open.
            var reopen = window.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "WorkspaceReopenPane"));
            if (reopen is { Current.IsOffscreen: false })
            {
                if (!reopenInvoked && reopen.Current.IsEnabled)
                {
                    reopenInvoked = true;
                    Invoke(reopen);
                }
                return false;
            }

            selector = window.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, SessionAgentSelectorId));
            return selector is { Current.IsOffscreen: false, Current.IsEnabled: true };
        }, "open pane and live assistant selector in the retained Workspace window");
        return selector!;
    }

    [GatewayFixtureUiTheory]
    [InlineData(null, "ConnectionPageMarker")]
    [InlineData("connection", "ConnectionPageMarker")]
    [InlineData("permissions", "PermissionsPageMarker")]
    [Trait("Category", "GatewayFixture")]
    public async Task SettingsDisconnectPruning_WaitsForRealDialogBeforeRenderingFallbackOrLatestIntent(
        string? queuedRoute, string expectedMarker)
    {
        await WithAppAsync(async run =>
        {
            await run.InvokeAsync("app.navigate", new { page = "sessions" });
            await WaitUiAsync(run, () => FindText(run, GatewayScenario.MainTitle) is not null,
                "populated Sessions page");
            Assert.False((await WaitForElementByIdAsync(run, "NavSessions", "Sessions navigation item")).Current.IsOffscreen);
            var window = await WaitForAppWindowAsync(run, candidate =>
                candidate.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "SessionsPageMarker")) is not null,
                "Settings window with the Sessions page");
            var hwnd = window.Current.NativeWindowHandle;
            await OpenSessionsResetDialogAsync(run, "real Settings ContentDialog");
            var cancel = await WaitForButtonAsync(run, "Cancel", "dialog Cancel button");
            var dialogIdentity = cancel.GetRuntimeId();
            OwnedWindowCapture.Save(run, window, "01-settings-dialog-before-disconnect.png",
                await WaitForElementByIdAsync(run, SessionsDialogBodyId, "dialog body"), cancel);

            // Stop only this run's synthetic server so reconnect cannot hide the prune transition.
            await run.Gateway.DisposeAsync();
            await run.WaitForAsync(async () =>
                (await run.InvokeAsync("app.status")).GetProperty("operatorState").GetString() != "Connected",
                "fixture operator disconnect");
            await WaitUiAsync(run, () => FindById(run, "NavSessions") is null or { Current.IsOffscreen: true },
                "Gateway navigation pruned after disconnect");
            if (queuedRoute is not null)
                await run.InvokeAsync("app.navigate", new { page = queuedRoute });

            await WaitForElementByIdAsync(run, "SessionsPageMarker", "retained Sessions page");
            Assert.Null(FindById(run, "ConnectionPageMarker"));
            Assert.Null(FindById(run, "PermissionsPageMarker"));
            cancel = await WaitForButtonAsync(run, "Cancel", "retained dialog Cancel button");
            Assert.Equal(dialogIdentity, cancel.GetRuntimeId());
            OwnedWindowCapture.Save(run, window, "02-settings-dialog-retains-pruned-page.png",
                await WaitForElementByIdAsync(run, SessionsDialogBodyId, "retained dialog body"), cancel);

            Invoke(cancel);
            await WaitUiAsync(run, () => FindById(run, expectedMarker) is { Current.IsOffscreen: false },
                "required fallback or latest intent after dialog closes");
            Assert.Null(FindById(run, SessionsDialogBodyId));
            Assert.Null(FindById(run, "SessionsPageMarker"));
            var destinationWindow = await WaitForAppWindowAsync(run, candidate =>
                !candidate.Current.IsOffscreen && candidate.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, expectedMarker))
                    is { Current.IsOffscreen: false }, "visible destination window");
            Assert.Equal(hwnd, destinationWindow.Current.NativeWindowHandle);
            var mainWindow = await WaitForAppWindowAsync(run, candidate =>
                !candidate.Current.IsOffscreen && candidate.FindFirst(TreeScope.Descendants,
                    new OrCondition(
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "WorkspaceTitleBar"),
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "SettingsNavigationToolbar"))) is not null,
                "visible main window");
            Assert.Equal(hwnd, mainWindow.Current.NativeWindowHandle);
            Assert.DoesNotContain(run.Gateway.Requests, request => request.Method == "sessions.reset");
            AutomationElement? destinationMarker = null;
            await WaitUiAsync(run, () => (destinationMarker = destinationWindow.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, expectedMarker))) is not null, "destination marker");
            OwnedWindowCapture.Save(run, destinationWindow, "03-settings-dialog-closed-destination.png", destinationMarker!);
        }, allowSessionMutations: true);
    }

    /// <summary>Opens the Sessions page's Reset confirmation for the main session (admin scope required).</summary>
    private static async Task OpenSessionsResetDialogAsync(GatewayFixtureRun run, string description)
    {
        await OpenSessionsRowMenuAsync(run, GatewayScenario.MainSessionKey);
        var reset = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
            new PropertyCondition(AutomationElement.NameProperty, "Reset session…"));
        AutomationElement? item = null;
        await WaitUiAsync(run, () => (item = FindInApp(run, reset)) is { Current.IsEnabled: true }, "session action menu");
        Invoke(item!);
        await WaitUiAsync(run, () => FindById(run, SessionsDialogBodyId) is { Current.IsOffscreen: false }
            && FindButton(run, "Cancel") is not null, description);
    }

    private static async Task OpenSessionsRowMenuAsync(GatewayFixtureRun run, string key)
    {
        var rowId = "SessionsHubRow:" + key;
        await WaitUiAsync(run, () => FindById(run, rowId) is not null, "session row");
        ScrollIntoView(run, rowId);
        if (!(await WaitForElementByIdAsync(run, rowId, "session row in view")).TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expand))
            throw new InvalidOperationException("The session row has no ExpandCollapsePattern.");
        ((ExpandCollapsePattern)expand).Expand();
        await WaitUiAsync(run, () => FindById(run, "SessionsHubCommandMore") is { Current.IsEnabled: true },
            "expanded session actions");
        ScrollIntoView(run, "SessionsHubCommandMore");
        Invoke(await WaitForElementByIdAsync(run, "SessionsHubCommandMore", "session actions button in view"));
    }

    // Keep the successful poll's element instead of racing a second tree lookup.
    private static async Task<AutomationElement> WaitForButtonAsync(GatewayFixtureRun run, string name, string description)
    {
        AutomationElement? button = null;
        await WaitUiAsync(run, () => (button = FindButton(run, name)) is not null, description);
        return button!;
    }

    // Retries only an unreadable row; a readable row that is not selected fails at once.
    private static async Task AssertSessionSelectedAsync(GatewayFixtureRun run, string title)
    {
        bool? selected = null;
        await WaitUiAsync(run, () => FindInApp(run, new AndCondition(
                new PropertyCondition(AutomationElement.NameProperty, title),
                new PropertyCondition(AutomationElement.IsSelectionItemPatternAvailableProperty, true))) is { } item
            && (selected = ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected) is not null,
            $"readable {title} session row");
        Assert.True(selected, $"{title} lost its selection.");
    }

    // SingleOrDefault still fails at once when more than one window matches.
    private static async Task<AutomationElement> WaitForAppWindowAsync(
        GatewayFixtureRun run, Func<AutomationElement, bool> match, string description)
    {
        AutomationElement? window = null;
        await WaitUiAsync(run, () => (window = AppWindows(run).SingleOrDefault(match)) is not null, description);
        return window!;
    }
}
