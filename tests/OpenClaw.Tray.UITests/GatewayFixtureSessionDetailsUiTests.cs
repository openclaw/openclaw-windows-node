using System.Runtime.InteropServices;
using System.Windows.Automation;
using OpenClaw.GatewayFixtureHost;
using OpenClaw.TestSupport.Gateway;

namespace OpenClaw.Tray.UITests;

/// <summary>
/// Exercises the Session details card against synthetic Gateway data: the title-bar toggle, the
/// docked card beside a wide conversation, the floating card over a narrow one, outside-press and
/// Escape dismissal, compressed subagent rows, and progress-card actions. Screenshots are saved when
/// OPENCLAW_GATEWAY_FIXTURE_SCREENSHOTS=1, which scripts\test-gateway-fixture.ps1 -Screenshots sets.
/// </summary>
public sealed partial class GatewayFixtureUiTests
{
    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task SessionDetails_TitleBarToggleDocksWideFloatsNarrowAndDismisses()
    {
        var scenario = GatewayScenario.CreateSessionDetails(additionalChildren: 105);
        await WithAppAsync(async run =>
        {
            const string ToggleId = "WorkspaceSessionDetailsToggle";
            const string PaneId = "ChatSessionDetailsPane";
            await run.InvokeAsync("app.navigate", new { page = "chat" });
            var window = await WaitForHubAsync(run, "workspace window");
            var scale = await RestoreWorkspaceAsync(run, window);

            async Task<AutomationElement> VisibleAsync(string id, string description)
            {
                AutomationElement? element = null;
                await WaitUiAsync(run, () => (element = FindById(run, id)) is { Current.IsOffscreen: false }, description);
                return element!;
            }

            Task ResizeAsync(int width, int height) => ResizeWorkspaceAsync(run, window, scale, width, height);

            static bool IsOn(AutomationElement element) =>
                element.TryGetCurrentPattern(TogglePattern.Pattern, out var pattern) &&
                ((TogglePattern)pattern).Current.ToggleState == ToggleState.On;

            // The title-bar toggle stays visible and mirrors whether the card is shown.
            Task OpenedAsync(bool opened, string description) => WaitUiAsync(run, () =>
                FindById(run, ToggleId) is { Current.IsOffscreen: false } toggle && IsOn(toggle) == opened &&
                (FindById(run, PaneId) is { Current.IsOffscreen: false }) == opened, description);

            async Task OpenCardAsync(Func<Task> activate, string description)
            {
                await activate();
                await OpenedAsync(true, description);
            }

            async Task CloseCardAsync(Func<Task> deactivate, string description)
            {
                await deactivate();
                await OpenedAsync(false, description);
            }

            // Native pointer input: UIA Toggle would skip the title-bar hit target and the outside-press handler.
            async Task ClickAsync(string id, string description) =>
                await ClickOwnedElementAsync(run, window, await VisibleAsync(id, description));

            System.Windows.Rect Bounds(AutomationElement element) =>
                OwnedWindowCapture.WithPhysicalCoordinates(() => element.Current.BoundingRectangle);

            // Each screenshot is of the held workspace window and asserts the visible controls it proves.
            async Task CaptureAsync(string name, params string[] assertedIds)
            {
                if (Environment.GetEnvironmentVariable("OPENCLAW_GATEWAY_FIXTURE_SCREENSHOTS") != "1") return;
                await WaitUiAsync(run, () =>
                {
                    var asserted = assertedIds.Select(id => FindById(run, id)).OfType<AutomationElement>()
                        .Where(element => !element.Current.IsOffscreen).ToArray();
                    if (asserted.Length != assertedIds.Length) return false;
                    Marshal.ThrowExceptionForHR(DwmFlush());
                    OwnedWindowCapture.Save(run, window, name, asserted);
                    return true;
                }, $"capture {name}");
            }

            // Like the web chat footer, the footer is the composer and the Subagents pill stacked above it.
            System.Windows.Rect Footer(AutomationElement composer) =>
                FindById(run, "ChatSubagentsPill") is { Current.IsOffscreen: false } pill
                    ? System.Windows.Rect.Union(Bounds(composer), Bounds(pill)) : Bounds(composer);

            // Placement is read from two identical consecutive samples, after the card's motion settles.
            async Task PlacedAsync(bool docked, string description)
            {
                (System.Windows.Rect Pane, System.Windows.Rect Footer, System.Windows.Rect Toggle)? previous = null;
                await WaitUiAsync(run, () =>
                {
                    (System.Windows.Rect Pane, System.Windows.Rect Footer, System.Windows.Rect Toggle)? sample =
                        FindById(run, PaneId) is { Current.IsOffscreen: false } pane &&
                        FindById(run, "ChatComposerArea") is { Current.IsOffscreen: false } composer &&
                        FindById(run, ToggleId) is { Current.IsOffscreen: false } toggle
                            ? (Bounds(pane), Footer(composer), Bounds(toggle)) : null;
                    var settled = sample is { } s && previous == s && (docked
                        // Docked: the card has its own column beside the footer.
                        ? s.Footer.Right <= s.Pane.Left + 2 && s.Pane.Bottom > s.Footer.Top
                        // Floating: the card overlaps the conversation and stays above the whole footer.
                        : s.Footer.Right > s.Pane.Left && s.Pane.Bottom <= s.Footer.Top + 2);
                    previous = sample;
                    return settled;
                }, description);
                // Like the web card below its pane header, the card starts below the title-bar toggle.
                var placed = previous!.Value;
                Assert.True(placed.Pane.Top >= placed.Toggle.Bottom - 1,
                    $"{description}: card top {placed.Pane.Top} overlaps the toggle ending at {placed.Toggle.Bottom}.");
            }

            int DiffReads() => run.Gateway.Requests.Count(request => request.Method == "sessions.diff");

            await ResizeAsync(1600, 900);
            await SelectSessionAsync(run, GatewayScenario.MainTitle, GatewayScenario.MainSessionKey);
            await OpenedAsync(true, "Session details shown by default beside a wide conversation");

            // Like the web, a failed diff read leaves Environment without counts, an error or a retry.
            await WaitUiAsync(run, () => DiffReads() == 1 && FindText(run, "feature/session-details") is not null,
                "environment after the synthetic diff failure");
            Assert.Null(FindById(run, "ChatSessionDetailsDiffSummary"));
            Assert.Null(FindText(run, "Couldn't load this information."));
            Assert.Null(FindById(run, "ChatSessionDetailsDiffRetry"));

            await CloseCardAsync(() => ClickAsync(ToggleId, "Session details title-bar toggle"),
                "docked card toggled off from the title bar");
            await CaptureAsync("session-details-toggled-off.png", ToggleId, "ChatComposerInput");
            // Reopening reads again, and the diff is polled while the Gateway still computes it.
            await OpenCardAsync(() => ClickAsync(ToggleId, "Session details title-bar toggle"),
                "docked card toggled back on");
            await VisibleAsync("ChatSessionDetailsDiffSummary", "diff summary after computing polls");
            Assert.Equal(4, DiffReads());
            await PlacedAsync(docked: true, "card docked beside a wide conversation");
            await CaptureAsync("session-details-docked.png", ToggleId, PaneId, "ChatSessionDetailsDiffSummary");

            await WaitUiAsync(run, () =>
            {
                var summaryElement = FindById(run, "ChatSessionDetailsAllSubagents");
                return summaryElement is { } summary &&
                    FindText(run, "feature/session-details") is not null &&
                    FindText(run, "…\\fixture\\openclaw") is not null &&
                    // The fixture reports an execNode, but like the web the card never shows one.
                    FindText(run, "Fixture Windows node") is null &&
                    summary.Current.Name.Contains("2 Working", StringComparison.Ordinal) &&
                    summary.Current.Name.Contains("2 Queued", StringComparison.Ordinal) &&
                    !summary.Current.Name.Contains("3 Done", StringComparison.Ordinal);
            }, "environment and compressed subagent details");
            // The web stack is four 20px avatars overlapping by 6px with 2px end padding, then the
            // 8px row gap (chat-details-subagents.css). A narrower slot clips the avatar stack.
            const double WebSummaryCountInset = 4 * 20 - 3 * 6 + 2 + 8;
            (System.Windows.Rect Row, System.Windows.Rect Lead)? previousSummary = null;
            await WaitUiAsync(run, () =>
            {
                (System.Windows.Rect Row, System.Windows.Rect Lead)? sample =
                    FindById(run, "ChatSessionDetailsAllSubagents") is { Current.IsOffscreen: false } summary &&
                    summary.FindFirst(TreeScope.Descendants, new AndCondition(TextCondition,
                        new PropertyCondition(AutomationElement.NameProperty, "2 Working"))) is { } lead
                        ? (Bounds(summary), Bounds(lead)) : null;
                var settled = sample is { } s && previousSummary == s &&
                    (s.Lead.Left - s.Row.Left) / scale >= WebSummaryCountInset;
                previousSummary = sample;
                return settled;
            }, "lead subagent count placed after the whole avatar stack");
            AutomationElement? progressToggle = null;
            await WaitUiAsync(run, () =>
                (progressToggle = FindById(run, "ChatSessionDetailsProgressToggle")) is { } toggle &&
                !toggle.Current.IsOffscreen && toggle.Current.Name.StartsWith("Show ", StringComparison.Ordinal),
                "collapsed task progress section");
            Assert.Null(FindById(run, "ChatSessionDetailsProgressRefresh"));
            await InvokeWhenEnabledAsync(run, "ChatSessionDetailsProgressToggle", "expand task progress section");
            await VisibleAsync("ChatSessionDetailsProgressRefresh", "authorized progress refresh action");
            await VisibleAsync("ChatSessionDetailsProgressClear", "revision-guarded progress clear action");
            await CaptureAsync("session-details-progress.png", ToggleId, PaneId, "ChatSessionDetailsProgressToggle",
                "ChatSessionDetailsProgressRefresh", "ChatSessionDetailsAllSubagents");
            await InvokeWhenEnabledAsync(run, "ChatSessionDetailsProgressRefresh", "progress refresh action");
            // The request log records arrival; RefreshCalls counts only after the refresh is pending.
            // A disabled Refresh shows the Refreshing render, so Clear is next enabled only after completion.
            await WaitUiAsync(run, () => scenario.Boards!.RefreshCalls == 1 &&
                FindById(run, "ChatSessionDetailsProgressRefresh") is { } refresh && !refresh.Current.IsEnabled,
                "accepted progress refresh request");
            Assert.Equal(1, run.Gateway.Requests.Count(request => request.Method == "progressCard.refresh"));
            await run.Gateway.CompleteProgressRefreshAsync(GatewayScenario.MainSessionKey);
            await InvokeWhenEnabledAsync(run, "ChatSessionDetailsProgressClear", "progress clear action");
            await WaitUiAsync(run, () => FindById(run, "ChatSessionDetailsProgressToggle") is null,
                "progress section cleared after its revision-guarded request");
            Assert.Equal(1, run.Gateway.Requests.Count(request => request.Method == "progressCard.put"));
            await InvokeWhenEnabledAsync(run, "ChatSessionDetailsPeopleToggle", "People section toggle");
            await WaitUiAsync(run, () => FindText(run, "Fixture Owner") is not null &&
                FindText(run, "Fixture Research") is not null, "expanded people roster");
            await WaitUiAsync(run, () => FindText(run, "Gateway worker") is not null &&
                FindById(run, "ChatSessionDetailsAutomation-0") is not null, "running process and session automation");
            Assert.Null(FindText(run, "Workspace indexer"));
            Assert.Null(FindText(run, "Unrelated session brief"));
            var content = await WaitForElementByIdAsync(run, "ChatSessionDetailsContent", "Session details scroll viewer");
            if (content.TryGetCurrentPattern(ScrollPattern.Pattern, out var scrollPattern) &&
                ((ScrollPattern)scrollPattern).Current.VerticallyScrollable)
                ((ScrollPattern)scrollPattern).SetScrollPercent(ScrollPattern.NoScroll, 100);
            await VisibleAsync("ChatSessionDetailsAutomation-0", "session automation scrolled into view");
            await CaptureAsync("session-details-lower.png", ToggleId, PaneId, "ChatSessionDetailsAutomation-0");

            await ResizeAsync(1000, 900);
            await OpenedAsync(true, "opened card kept on a narrow conversation");
            await PlacedAsync(docked: false, "card floating over a narrow conversation");
            await CaptureAsync("session-details-floating.png", ToggleId, PaneId, "ChatComposerInput");
            await CloseCardAsync(() => ClickAsync("ChatComposerInput", "composer outside the floating card"),
                "floating card dismissed by a press outside it");

            await ClickAsync(ToggleId, "Session details title-bar toggle");
            await PlacedAsync(docked: false, "floating card reopened from the title bar");
            var environment = await VisibleAsync("ChatSessionDetailsEnvironmentToggle", "Environment section toggle");
            if (!SetForegroundWindow(new IntPtr(window.Current.NativeWindowHandle)) && !ForegroundBelongsTo(run.AppProcessId))
                throw new InvalidOperationException("Cannot activate the isolated Workspace for Session details keyboard proof.");
            environment.SetFocus();
            await WaitUiAsync(run, () => environment.Current.HasKeyboardFocus, "keyboard focus inside the floating card");
            await CloseCardAsync(() =>
            {
                Send(run, window, "{ESC}");
                return Task.CompletedTask;
            }, "floating card dismissed with Escape");
            await WaitUiAsync(run, () => FindById(run, ToggleId) is { Current.HasKeyboardFocus: true },
                "focus returned to the title-bar toggle");

            await ClickAsync(ToggleId, "Session details title-bar toggle");
            await OpenedAsync(true, "floating card reopened for its outputs");
            await InvokeWhenEnabledAsync(run, "ChatSessionDetailsOutputsToggle", "Outputs section toggle");
            await WaitForElementByIdAsync(run, "ChatSessionDetailsOutput-1", "expanded output list");
            // The expanded card is taller than the transcript row, so it scrolls instead of covering the pill.
            await PlacedAsync(docked: false, "tall floating card kept above the Subagents pill");
            await InvokeWhenEnabledAsync(run, "ChatSessionDetailsOutput-0", "session artifact");
            await WaitUiAsync(run, () => FindText(run, "Synthetic session notes from the fixture.") is not null,
                "session-bound artifact preview");
            Assert.Contains(run.Gateway.Requests, request => request.Method == "artifacts.download");
            await CaptureAsync("session-details-artifact-preview.png", ToggleId, "ChatWorkspaceFilePane");
            // As in the web chat header, the toggle stays over the conversation, not over the open side panel,
            // and its moved title-bar hit target still takes a native click.
            System.Windows.Rect? previousToggle = null;
            await WaitUiAsync(run, () =>
            {
                System.Windows.Rect? sample = FindById(run, ToggleId) is { Current.IsOffscreen: false } toggle &&
                    FindById(run, "ChatWorkspaceFilePane") is { Current.IsOffscreen: false } panel &&
                    Bounds(toggle).Right <= Bounds(panel).Left ? Bounds(toggle) : null;
                var settled = sample is not null && previousToggle == sample;
                previousToggle = sample;
                return settled;
            }, "Details toggle kept over the conversation beside the open side panel");
            await CloseCardAsync(() => ClickAsync(ToggleId, "Session details toggle beside the side panel"),
                "card toggled off while the side panel is open");
            await OpenCardAsync(() => ClickAsync(ToggleId, "Session details toggle beside the side panel"),
                "card toggled back on while the side panel is open");

            await ClickAsync("ChatSessionDetailsAllSubagents", "All subagents summary");
            await VisibleAsync("ChatSubagentsPane", "paged Subagents tab");
            const string LastPagedChild = "ChatSubagent_agent:main:fixture-extra-104";
            await WaitUiAsync(run, () =>
            {
                if (FindById(run, LastPagedChild) is { Current.IsOffscreen: false } row)
                    return row.Current.Name.Contains("Additional child 104", StringComparison.Ordinal);
                // The list virtualizes its rows, so keep scrolling the current list until the oldest row realizes.
                if (FindById(run, "ChatSubagentsList") is { } list &&
                    list.TryGetCurrentPattern(ScrollPattern.Pattern, out var scroll) &&
                    ((ScrollPattern)scroll).Current.VerticallyScrollable)
                    ((ScrollPattern)scroll).SetScrollPercent(ScrollPattern.NoScroll, 100);
                return false;
            }, "last child from the second Gateway page");
            await CaptureAsync("session-details-all-subagents.png", ToggleId, "ChatSubagentsPane", LastPagedChild);
        }, scenario: scenario);
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task SessionDetails_PagedOnlySubagentRowOpensItsHistory()
    {
        await WithAppAsync(async run =>
        {
            const string RowId = "ChatSessionDetailsSubagent-0";
            await run.InvokeAsync("app.navigate", new { page = "chat" });
            var window = await WaitForHubAsync(run, "workspace window");
            var scale = await RestoreWorkspaceAsync(run, window);
            await ResizeWorkspaceAsync(run, window, scale, 1600, 900);
            await SelectSessionAsync(run, GatewayScenario.MainTitle, GatewayScenario.MainSessionKey);

            // The child is absent from the live session list, so only its spawned-session page can open it.
            await WaitUiAsync(run, () => FindById(run, RowId) is { Current.IsOffscreen: false } row &&
                row.Current.Name.Contains(GatewayScenario.SessionDetailsPagedOnlyChildTitle, StringComparison.Ordinal),
                "paged-only subagent row");
            await InvokeWhenEnabledAsync(run, RowId, "paged-only subagent row");
            const string ChildHistory = "Synthetic child session.";
            await WaitUiAsync(run, () =>
                run.Gateway.Requests.Any(request => request.Method == "chat.history" &&
                    request.SessionKey == GatewayScenario.SessionDetailsPagedOnlyChildKey) &&
                FindText(run, ChildHistory) is not null,
                "paged-only subagent history");
            // The title bar names the child although the session list never paged it in.
            await WaitUiAsync(run, () => FindById(run, "WorkspaceSessionTitle") is { Current.IsOffscreen: false } title &&
                title.Current.Name == GatewayScenario.SessionDetailsPagedOnlyChildTitle,
                "paged-only subagent title");
            if (Environment.GetEnvironmentVariable("OPENCLAW_GATEWAY_FIXTURE_SCREENSHOTS") == "1")
                await WaitUiAsync(run, () =>
                {
                    if (FindText(run, ChildHistory) is not { Current.IsOffscreen: false } history) return false;
                    Marshal.ThrowExceptionForHR(DwmFlush());
                    OwnedWindowCapture.Save(run, window, "session-details-paged-subagent.png", history);
                    return true;
                }, "capture paged-only subagent history");
        }, scenario: GatewayScenario.CreateSessionDetailsWithPagedOnlySubagent());
    }

    private static async Task<double> RestoreWorkspaceAsync(GatewayFixtureRun run, AutomationElement window)
    {
        var windowPattern = (WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern);
        windowPattern.SetWindowVisualState(WindowVisualState.Normal);
        await WaitUiAsync(run, () => windowPattern.Current.WindowVisualState == WindowVisualState.Normal,
            "normal workspace window");
        return OwnedWindowCapture.OwnedDpiScale(run, window);
    }

    private static async Task ResizeWorkspaceAsync(
        GatewayFixtureRun run, AutomationElement window, double scale, int width, int height)
    {
        var handle = new IntPtr(window.Current.NativeWindowHandle);
        var work = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
            Microsoft.UI.Win32Interop.GetWindowIdFromWindow(handle),
            Microsoft.UI.Windowing.DisplayAreaFallback.Nearest).WorkArea;
        // Anchor at the work-area origin so the right-edge title-bar toggle stays on screen.
        Assert.True(SetWindowPos(handle, IntPtr.Zero, work.X, work.Y, (int)Math.Round(width * scale),
            Math.Min(work.Height, (int)Math.Round(height * scale)), SetWindowPosNoZOrder | SetWindowPosNoActivate));
        await WaitUiAsync(run, () => Math.Abs(OwnedWindowCapture.ReadOwnedBounds(run, window).Width / scale - width) <= 2,
            $"{width} DIP workspace window");
    }
}
