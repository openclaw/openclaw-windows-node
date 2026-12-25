using OpenClaw.GatewayFixtureHost;
using OpenClaw.TestSupport.Gateway;

namespace OpenClaw.Tray.UITests;

public sealed partial class GatewayFixtureUiTests
{
    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task InteractiveWork_DoesNotFadeCompletedMessagePixels()
    {
        await WithAppAsync(async run =>
        {
            await run.InvokeAsync("app.navigate", new { page = "chat" });
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, GatewayScenario.MainSentinel), "visible initial answer");
            var baselineInk = new Dictionary<string, int>(StringComparer.Ordinal);
            async Task AssertStableInkAsync(string stage, string message)
            {
                await WaitUiAsync(run, () => IsVisibleInTimeline(run, message), $"{stage} message visible");
                for (var frame = 0; frame < 12; frame++)
                {
                    var file = $"{stage}-ink-{frame:00}.png";
                    await WaitUiAsync(run, () =>
                    {
                        if (!IsVisibleInTimeline(run, message)) return false;
                        var window = AppWindows(run).FirstOrDefault(IsHubWindow);
                        var target = FindText(run, message);
                        if (window is null || target is null) return false;
                        OwnedWindowCapture.Save(run, window, file, target);
                        return true;
                    }, $"{stage} frame {frame} capture");
                    var path = Path.Combine(run.ArtifactsDirectory, file);
                    using var metadata = System.Text.Json.JsonDocument.Parse(
                        File.ReadAllText(Path.ChangeExtension(path, ".json")));
                    var bounds = metadata.RootElement.GetProperty("assertions")[0];
                    using var image = new System.Drawing.Bitmap(path);
                    var left = (int)Math.Ceiling(bounds.GetProperty("left").GetDouble());
                    var top = (int)Math.Ceiling(bounds.GetProperty("top").GetDouble());
                    var right = Math.Min(image.Width, left + (int)bounds.GetProperty("Width").GetDouble());
                    var bottom = Math.Min(image.Height, top + (int)bounds.GetProperty("Height").GetDouble());
                    var readablePixels = CountReadableInk(image,
                        System.Drawing.Rectangle.FromLTRB(left, top, right, bottom));
                    Assert.True(readablePixels >= 40,
                        $"{stage} frame {frame}: completed text lost its readable ink ({readablePixels} pixels). Capture: {path}");
                    if (baselineInk.TryGetValue(message, out var baseline))
                        Assert.True(readablePixels >= baseline * 0.9,
                            $"{stage} frame {frame}: completed ink faded from {baseline} to {readablePixels} pixels. Capture: {path}");
                    else
                        baselineInk.Add(message, readablePixels);
                    // Cover the complete two-second skeleton and 2.4-second shine cycles.
                    await Task.Delay(250);
                }
            }

            await AssertStableInkAsync("initial", GatewayScenario.MainSentinel);
            var playback = run.Gateway.Interactive!.Playback;
            playback.Select("tools");
            playback.Pause();
            await run.InvokeAsync("app.chat.send", new { message = "Inspect the synthetic file while earlier text stays readable." });
            for (var step = 0; step < 3; step++)
                playback.Step();
            await WaitUiAsync(run, () => FindById(run, "ChatRunProgress") is not null &&
                FindText(run, "fixture.txt") is not null, "running tool and clock");
            await AssertStableInkAsync("running", GatewayScenario.MainSentinel);
            playback.Resume();
            await WaitUiAsync(run, () => FindById(run, "ChatRunProgress") is null &&
                IsVisibleInTimeline(run, "FIXTURE INTERACTIVE COMPLETE"), "settled answer");
            await AssertStableInkAsync("settled", "FIXTURE INTERACTIVE COMPLETE");
        }, scenario: GatewayScenario.CreateInteractive());
    }

    [Theory]
    [InlineData(249, 26, 40)]
    [InlineData(249, 95, 40)]
    [InlineData(249, 160, 0)]
    [InlineData(32, 211, 40)]
    [InlineData(32, 90, 0)]
    [InlineData(249, 249, 0)]
    public void ReadableInk_AcceptsPrimaryAndSecondaryTextButRejectsFadedOrMissingText(
        int background, int foreground, int expected)
    {
        using var image = new System.Drawing.Bitmap(40, 21);
        using (var graphics = System.Drawing.Graphics.FromImage(image))
            graphics.Clear(System.Drawing.Color.FromArgb(background, background, background));
        for (var x = 0; x < 40; x++)
            image.SetPixel(x, 10, System.Drawing.Color.FromArgb(foreground, foreground, foreground));
        Assert.Equal(expected, CountReadableInk(image, new(0, 0, image.Width, image.Height)));
    }

    private static int CountReadableInk(System.Drawing.Bitmap image, System.Drawing.Rectangle bounds)
    {
        var colors = new Dictionary<int, int>();
        for (var y = bounds.Top; y < bounds.Bottom; y++)
            for (var x = bounds.Left; x < bounds.Right; x++)
            {
                var color = image.GetPixel(x, y).ToArgb();
                colors[color] = colors.GetValueOrDefault(color) + 1;
            }
        Assert.NotEmpty(colors);
        static double Luminance(int argb)
        {
            var color = System.Drawing.Color.FromArgb(argb);
            return ReactorChatLayoutProofTests.Luminance(
                global::Windows.UI.Color.FromArgb(255, color.R, color.G, color.B));
        }
        // The text crop's dominant color is its actual background, independent of the app palette.
        var background = Luminance(colors.MaxBy(pair => pair.Value).Key);
        return colors.Sum(pair =>
        {
            var ink = Luminance(pair.Key);
            var contrast = (Math.Max(ink, background) + 0.05) / (Math.Min(ink, background) + 0.05);
            return contrast >= 4.5 ? pair.Value : 0;
        });
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task InteractiveQuestionKeepsComposerAndAcknowledgesNativeAnswer()
    {
        await WithAppAsync(async run =>
        {
            await run.InvokeAsync("app.navigate", new { page = "chat" });
            await SelectSessionAsync(run, GatewayScenario.EmptyTitle, GatewayScenario.EmptySessionKey);
            await WaitUiAsync(run, () =>
            {
                var input = FindById(run, "ChatComposerInput");
                if (input is null || string.IsNullOrEmpty(input.Current.ItemStatus)
                    || FindById(run, "ChatWelcomeAgent") is null)
                    return false;
                using var render = System.Text.Json.JsonDocument.Parse(input.Current.ItemStatus);
                return render.RootElement.GetProperty("selectedThreadId").GetString() == GatewayScenario.EmptySessionKey
                    && RenderConsumedHistory(run, GatewayScenario.EmptySessionKey);
            }, "mounted empty-session composer after navigation and history delivery");
            var composerId = FindById(run, "ChatComposerInput")!.GetRuntimeId();
            ((System.Windows.Automation.ValuePattern)FindById(run, "ChatComposerInput")!.GetCurrentPattern(
                System.Windows.Automation.ValuePattern.Pattern)).SetValue("Keep this unsent draft.");
            await WaitUiAsync(run, () =>
            {
                var input = FindById(run, "ChatComposerInput");
                var send = FindById(run, "ChatComposerPrimaryAction");
                return input is not null && send is { Current.IsEnabled: true }
                    && send.Current.Name == "Send"
                    && ((System.Windows.Automation.ValuePattern)input.GetCurrentPattern(
                        System.Windows.Automation.ValuePattern.Pattern)).Current.Value == "Keep this unsent draft.";
            }, "unsent draft accepted by the mounted composer before question delivery");
            run.Gateway.Interactive!.Playback.Select("question-choice");
            await run.InvokeAsync("app.chat.send", new
            {
                threadId = GatewayScenario.EmptySessionKey,
                message = "Synthetic native question proof.",
            });
            await WaitUiAsync(run, () => FindById(run, "ChatQuestionOption_fixture_choice_0") is not null,
                "native question option");
            await WaitUiAsync(run, () => FindById(run, "ChatRunProgress")?.Current.Name
                .Contains("Waiting for your answer", StringComparison.Ordinal) == true,
                "visible waiting-for-answer progress");
            await WaitUiAsync(run, () => FindById(run, $"WorkspaceSession:{GatewayScenario.EmptySessionKey}")
                ?.Current.ItemStatus.Contains("Waiting for your answer", StringComparison.Ordinal) == true,
                "sidebar session exposes pending-answer status");
            var option = FindById(run, "ChatQuestionOption_fixture_choice_0")!;
            Assert.False(option.Current.IsOffscreen);
            Assert.True(FindById(run, "ChatComposerInput") is null or { Current.IsOffscreen: true });
            Invoke(FindButton(run, "Collapse question")!);
            await WaitUiAsync(run, () => FindById(run, "ChatComposerInput") is { Current.IsOffscreen: false },
                "retained composer revealed by collapsing the question");
            Assert.Equal(composerId, FindById(run, "ChatComposerInput")!.GetRuntimeId());
            Assert.Equal("Keep this unsent draft.", ((System.Windows.Automation.ValuePattern)FindById(run, "ChatComposerInput")!
                .GetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern)).Current.Value);
            Invoke(FindButton(run, "Expand question")!);
            await WaitUiAsync(run, () => FindById(run, "ChatQuestionOption_fixture_choice_0") is { Current.IsOffscreen: false },
                "expanded native question");
            option = FindById(run, "ChatQuestionOption_fixture_choice_0")!;
            Invoke(option);
            await WaitUiAsync(run, () => FindButton(run, "Submit answer")?.Current.IsEnabled == true,
                "enabled native answer submission");
            await CaptureIfRequestedAsync(run, "interactive-native-question.png");
            Invoke(FindButton(run, "Submit answer")!);
            await run.Gateway.WaitForCompletedRequestAsync("question.resolve");
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "Your answer was accepted."),
                "continued answer after native submission");
            await WaitUiAsync(run, () => FindById(run, "ChatRunProgress") is null,
                "completed native run indicator dismissed");
            await WaitUiAsync(run, () => FindById(run, "ChatQuestionPanel") is null
                && FindById(run, "ChatComposerInput") is { Current.IsOffscreen: false },
                "answered question dismissed and retained composer revealed");
            await WaitUiAsync(run, () =>
            {
                var row = FindById(run, $"WorkspaceSession:{GatewayScenario.EmptySessionKey}");
                return row is not null &&
                    !row.Current.ItemStatus.Contains("Waiting for your answer", StringComparison.Ordinal);
            }, "sidebar pending-answer status clears after resolution");
            Assert.Null(FindText(run, "Question answered"));
            Assert.Equal(composerId, FindById(run, "ChatComposerInput")!.GetRuntimeId());
            Assert.Equal("Keep this unsent draft.", ((System.Windows.Automation.ValuePattern)FindById(run, "ChatComposerInput")!
                .GetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern)).Current.Value);
            await CaptureIfRequestedAsync(run, "interactive-native-question-answered.png");
        }, scenario: GatewayScenario.CreateInteractive());
    }

    // The Gateway's question deadline. It starts when the question is created, so rendering and answering
    // must fit inside it. The answer lands well before it, so only the app's local deadline passes,
    // during the outage.
    private static readonly TimeSpan OutageQuestionExpiry = TimeSpan.FromSeconds(30);
    // Covers that local deadline, or reconnect after release, on a loaded runner.
    private static readonly TimeSpan OutageRecoveryTimeout = OutageQuestionExpiry + TimeSpan.FromSeconds(30);
    // Session selection and answer waits at their 20 s defaults, with slack, plus the three outage waits,
    // so a named wait's failure is reported before the body deadline.
    private static readonly TimeSpan OutageTestBudget =
        TimeSpan.FromSeconds(120) + OutageQuestionExpiry + OutageRecoveryTimeout + OutageRecoveryTimeout;

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task InteractiveQuestionAnsweredDuringOutageShowsGatewayOutcomeAfterReconnect()
    {
        Action? releaseHandshake = null;
        void ReleaseHandshake()
        {
            var release = releaseHandshake;
            releaseHandshake = null;
            release?.Invoke();
        }
        await WithAppAsync(async run =>
        {
            await run.InvokeAsync("app.navigate", new { page = "chat" });
            await SelectSessionAsync(run, GatewayScenario.EmptyTitle, GatewayScenario.EmptySessionKey);
            run.Gateway.Interactive!.Playback.Select("question-choice");
            await run.InvokeAsync("app.chat.send", new
            {
                threadId = GatewayScenario.EmptySessionKey,
                message = "Synthetic question outage proof.",
            });
            Invoke(await WaitForElementByIdAsync(run, "ChatQuestionOption_fixture_choice_0", "native question option"));
            await WaitUiAsync(run, () => FindButton(run, "Submit answer")?.Current.IsEnabled == true,
                "enabled native answer submission");
            await CaptureIfRequestedAsync(run, "question-outage-pending.png");

            // The Gateway accepts this answer, but the app loses both its reply and the resolved event.
            var intercepted = run.Gateway.InterceptNextRequest("question.resolve");
            await InvokeWhenEnabledAsync(run, () => FindButton(run, "Submit answer"), "native answer submission");
            // The app cannot send after the deadline, so a late submission fails here instead of hanging.
            var answer = await intercepted.WaitAsync(OutageQuestionExpiry);
            run.Gateway.HoldConnectionHandshakes();
            releaseHandshake = run.Gateway.ReleaseConnectionHandshakes;
            await run.Gateway.CloseConnectionsAsync();
            await run.Gateway.Interactive.ResolveQuestionExternallyAsync(answer);

            var resultId = "ChatQuestionResult_" + answer.GetProperty("id").GetString();
            await WaitUiAsync(run, () => FindById(run, resultId) is not null,
                "local deadline passed while disconnected", OutageRecoveryTimeout);
            await CaptureIfRequestedAsync(run, "question-outage-local-expiry.png");

            ReleaseHandshake();
            // question.list omits answered questions, so only a direct read replaces the local expiry.
            // The fixture records a reply's outcome after sending it, so check the read inside the wait.
            await WaitUiAsync(run, () => run.Gateway.Requests.Any(r => r.Method == "question.get" && r.Outcome == "ok")
                && FindById(run, "ChatQuestionPanel") is null
                && FindById(run, "ChatComposerInput") is { Current.IsOffscreen: false },
                "Gateway answer replaced the local expiry after reconnect", OutageRecoveryTimeout);
            // Recovery only reads, so the answer is never sent twice.
            Assert.Equal(1, run.Gateway.Requests.Count(r => r.Method == "question.resolve"));
            run.Gateway.Interactive.ThrowIfFaulted();
            await CaptureIfRequestedAsync(run, "question-outage-reconnected.png");
        }, scenario: GatewayScenario.CreateInteractive(), releasePendingResponses: ReleaseHandshake,
            testTimeout: OutageTestBudget, interactionTimeout: OutageQuestionExpiry);
    }

    private const string QuestionReadNotice = "An agent question could not be read. Open web chat to respond.";
    private const string QuestionCheckingNotice = "The answer was not confirmed. Checking its status.";
    private const string QuestionExpiredSummary = "Question expired";
    private const string QuestionCancelPrefix = "ChatQuestionCancel_";
    // A reconnect after the fixture closes the app's socket, on a loaded runner.
    private static readonly TimeSpan RefusalReconnectTimeout = TimeSpan.FromSeconds(45);
    // The unread question's deadline ends the refused connection's idle period, after several retry
    // intervals of the normal schedule. It leaves room for the reconnect before it.
    private static readonly TimeSpan UnreadRefusalQuestionExpiry = TimeSpan.FromSeconds(60);
    // Session setup waits at their 20 s defaults with slack, then the refused reconnect, the deadline
    // and the recovery reconnect. App startup and cleanup still fit in the soak's 300 s hang limit.
    private static readonly TimeSpan UnreadRefusalTestBudget =
        TimeSpan.FromSeconds(90) + UnreadRefusalQuestionExpiry + 2 * RefusalReconnectTimeout;
    // The client's 15-second reply deadline and the one-second status check after it, with slack.
    private static readonly TimeSpan LostAnswerTimeout = TimeSpan.FromSeconds(60);
    // Outlasts the lost-answer test, so only the Gateway's resolution settles that question.
    private static readonly TimeSpan LostAnswerQuestionExpiry = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LostAnswerTestBudget =
        TimeSpan.FromSeconds(120) + LostAnswerTimeout + RefusalReconnectTimeout;

    // The refusal leaves the question visible but blocked. Skip ignores answer validity, so a disabled
    // Skip shows the interaction guard itself.
    private static bool ShowsBlockedQuestion(GatewayFixtureRun run, string notice) =>
        FindText(run, notice) is { Cached.IsOffscreen: false }
        && FindButton(run, "Submit answer") is { Current.IsEnabled: false }
        && FindButton(run, "Cancel question") is { Current.IsEnabled: false };

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task InteractiveQuestionReadRefusalShowsNoticeAndPausesReadsThroughExpiryUntilReconnect()
    {
        await WithAppAsync(async run =>
        {
            await run.InvokeAsync("app.navigate", new { page = "chat" });
            await SelectSessionAsync(run, GatewayScenario.EmptyTitle, GatewayScenario.EmptySessionKey);
            run.Gateway.Interactive!.Playback.Select("question-choice");
            await run.InvokeAsync("app.chat.send", new
            {
                threadId = GatewayScenario.EmptySessionKey,
                message = "Synthetic unread question refusal proof.",
            });
            // A chosen answer makes Submit valid, so only the refusal can disable it.
            Invoke(await WaitForElementByIdAsync(run, "ChatQuestionOption_fixture_choice_0", "native question option"));
            var cancelId = "";
            await WaitUiAsync(run, () => FindButton(run, "Submit answer")?.Current.IsEnabled == true
                && (cancelId = FindButton(run, "Cancel question")?.Current.AutomationId ?? "")
                    .StartsWith(QuestionCancelPrefix, StringComparison.Ordinal),
                "enabled native answer submission");
            var resultId = "ChatQuestionResult_" + cancelId[QuestionCancelPrefix.Length..];
            int Lists(string? outcome = null) => run.Gateway.Requests.Count(r => r.Method == "question.list"
                && (outcome is null || r.Outcome == outcome));

            // One refusal shows the read notice at once; an ordinary failed read needs three.
            run.Gateway.ForbidQuestionList();
            var listsBefore = Lists();
            await run.Gateway.CloseConnectionsAsync();
            await WaitUiAsync(run, () => Lists("error:FORBIDDEN") == 1 && ShowsBlockedQuestion(run, QuestionReadNotice),
                "refused reconnect read blocks the unread question with the read notice", RefusalReconnectTimeout);
            var idle = System.Diagnostics.Stopwatch.StartNew();
            await CaptureIfRequestedAsync(run, "question-read-refused-unread.png");

            // The deadline replaces the card with this question's summary, not nothing. The app's local
            // expiry keeps the notice; the Gateway's expiry event, usually first, names the outcome.
            // No read follows on this connection either way.
            var summary = "";
            await WaitUiAsync(run, () => (summary = FindById(run, resultId)?.Current.Name ?? "")
                    is QuestionReadNotice or QuestionExpiredSummary
                && FindButton(run, "Submit answer") is null && FindButton(run, "Cancel question") is null,
                "question deadline replaces the refused card with its summary", UnreadRefusalQuestionExpiry);
            output.WriteLine($"Refused connection stayed idle {idle.Elapsed.TotalSeconds:F0} s through the question deadline " +
                $"with {Lists() - listsBefore} question.list read(s) since the reconnect; first summary: " +
                (summary == QuestionReadNotice ? "local expiry with the read notice." : "Gateway expiry event."));
            Assert.Equal(listsBefore + 1, Lists());
            await CaptureIfRequestedAsync(run, "question-read-refused-expired.png");

            // A new connection reads again. The summary keeps the Gateway's expiry without the notice.
            run.Gateway.AllowQuestionList();
            var reads = Lists("ok");
            await run.Gateway.CloseConnectionsAsync();
            await WaitUiAsync(run, () => Lists("ok") > reads
                && FindById(run, resultId)?.Current.Name == QuestionExpiredSummary
                && FindText(run, QuestionReadNotice) is null,
                "Gateway expiry shown after the reconnect read", RefusalReconnectTimeout);
            Assert.Equal(0, run.Gateway.Requests.Count(r => r.Method == "question.resolve"));
            run.Gateway.Interactive.ThrowIfFaulted();
            await CaptureIfRequestedAsync(run, "question-read-refused-reconnected.png");
        }, scenario: GatewayScenario.CreateInteractive(), testTimeout: UnreadRefusalTestBudget,
            interactionTimeout: UnreadRefusalQuestionExpiry);
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task InteractiveQuestionLostAnswerStaysBlockedWhileReadsAreRefusedAndAfterReconnect()
    {
        await WithAppAsync(async run =>
        {
            await run.InvokeAsync("app.navigate", new { page = "chat" });
            await SelectSessionAsync(run, GatewayScenario.EmptyTitle, GatewayScenario.EmptySessionKey);
            run.Gateway.Interactive!.Playback.Select("question-choice");
            await run.InvokeAsync("app.chat.send", new
            {
                threadId = GatewayScenario.EmptySessionKey,
                message = "Synthetic lost answer refusal proof.",
            });
            Invoke(await WaitForElementByIdAsync(run, "ChatQuestionOption_fixture_choice_0", "native question option"));
            await WaitUiAsync(run, () => FindButton(run, "Submit answer")?.Current.IsEnabled == true,
                "enabled native answer submission");
            int Lists(string? outcome = null) => run.Gateway.Requests.Count(r => r.Method == "question.list"
                && (outcome is null || r.Outcome == outcome));

            // The Gateway receives the answer, but its reply never arrives on this open connection.
            // Nothing needs a read yet, so the refusal applies only once the answer is unconfirmed.
            run.Gateway.ForbidQuestionList();
            var listsBefore = Lists();
            var intercepted = run.Gateway.InterceptNextRequest("question.resolve");
            await InvokeWhenEnabledAsync(run, () => FindButton(run, "Submit answer"), "native answer submission");
            var answer = await intercepted.WaitAsync(LostAnswerTimeout);
            // After the client's reply deadline, the unconfirmed answer's first status check is refused.
            await WaitUiAsync(run, () => Lists("error:FORBIDDEN") == 1 && ShowsBlockedQuestion(run, QuestionReadNotice)
                && FindText(run, QuestionCheckingNotice) is null,
                "refused status check keeps the unconfirmed answer blocked with the read notice", LostAnswerTimeout);
            Assert.Equal(listsBefore + 1, Lists());
            await CaptureIfRequestedAsync(run, "question-lost-answer-refused.png");
            Assert.Equal(listsBefore + 1, Lists());

            // A successful read would make an unread question answerable again. This answer may have landed,
            // so it keeps checking and stays blocked.
            run.Gateway.AllowQuestionList();
            var reads = Lists("ok");
            await run.Gateway.CloseConnectionsAsync();
            await WaitUiAsync(run, () => Lists("ok") > reads && ShowsBlockedQuestion(run, QuestionCheckingNotice)
                && FindText(run, QuestionReadNotice) is null,
                "successful read keeps the unconfirmed answer checking and blocked", RefusalReconnectTimeout);
            await CaptureIfRequestedAsync(run, "question-lost-answer-checking.png");

            // The Gateway applies the held answer, and its event settles the question with one answer sent.
            await run.Gateway.Interactive.ResolveQuestionExternallyAsync(answer);
            await WaitUiAsync(run, () => FindById(run, "ChatQuestionPanel") is null
                && FindById(run, "ChatComposerInput") is { Current.IsOffscreen: false },
                "Gateway answer settles the unconfirmed question");
            Assert.Equal(1, run.Gateway.Requests.Count(r => r.Method == "question.resolve"));
            run.Gateway.Interactive.ThrowIfFaulted();
        }, scenario: GatewayScenario.CreateInteractive(), testTimeout: LostAnswerTestBudget,
            interactionTimeout: LostAnswerQuestionExpiry);
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task InteractiveActiveSessionForkShowsOnlyCompletedHistory()
    {
        await WithAppAsync(async run =>
        {
            await run.InvokeAsync("app.navigate", new { page = "chat" });
            var key = GatewayScenario.OtherSessionKey;
            await SelectSessionAsync(run, GatewayScenario.OtherTitle, key);
            run.Gateway.Interactive!.Playback.Pause();
            const string pending = "Unfinished interactive fork proof";
            await run.InvokeAsync("app.chat.send", new { threadId = key, message = pending });
            run.Gateway.Interactive.Playback.Step();
            // The fork reads the listed run state, so wait until the app has applied it, not just requested it.
            await WaitUiAsync(run, () => FindById(run, $"WorkspaceSession:{key}")
                ?.Current.ItemStatus.Contains("Working", StringComparison.Ordinal) == true,
                "sidebar parent reports its active run");
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, pending), "active parent turn");
            await OpenSessionMenuAsync(run, key);
            Invoke(FindById(run, "WorkspaceSessionMenuFork")!);
            await run.Gateway.WaitForCompletedRequestAsync("sessions.create");
            await WaitUiAsync(run, () => SessionSelected(run, "Fixture: new conversation"), "selected fork");
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, GatewayScenario.OtherSentinel), "completed history in fork");
            Assert.Null(FindText(run, pending));
            await CaptureIfRequestedAsync(run, "interactive-active-fork.png");
        }, scenario: GatewayScenario.CreateInteractive());
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task InteractiveChatLinkOpensInConversationSidePanel()
    {
        await WithAppAsync(async run =>
        {
            await run.InvokeAsync("app.navigate", new { page = "chat" });
            await SelectSessionAsync(run, GatewayScenario.EmptyTitle, GatewayScenario.EmptySessionKey);
            run.Gateway.Interactive!.Playback.Select("nested-tools");
            await run.InvokeAsync("app.chat.send", new { threadId = GatewayScenario.EmptySessionKey, message = "Synthetic chat link proof." });
            // The final event can rebuild the message, so resolve the link only after the run settles.
            await WaitUiAsync(run, () => FindById(run, "ChatRunProgress") is null &&
                IsVisibleInTimeline(run, "FIXTURE INTERACTIVE COMPLETE"), "settled answer with links");
            var linkCondition = new System.Windows.Automation.PropertyCondition(
                System.Windows.Automation.AutomationElement.ControlTypeProperty,
                System.Windows.Automation.ControlType.Hyperlink);
            Assert.Null(FindById(run, "ConversationPanelTabs"));
            // Find and invoke together so a link replaced mid-render is found again, not invoked stale.
            await WaitUiAsync(run, () =>
            {
                if (FindFirstSnapshotMatch(run, linkCondition, element => element.Cached.Name == "CI attempt 2") is not { } link)
                    return false;
                Invoke(link);
                return true;
            }, "rendered chat link invoked");
            await WaitUiAsync(run, () => FindById(run, "ConversationPanelTabs") is { } tabs &&
                tabs.FindFirst(System.Windows.Automation.TreeScope.Descendants, new System.Windows.Automation.PropertyCondition(
                    System.Windows.Automation.SelectionItemPattern.IsSelectedProperty, true)) is { } selected &&
                selected.Current.Name is { Length: > 0 } name && name is not ("Files" or "Subagents" or "Dashboard"),
                "link opened as the selected side-panel tab");
            // The panel's address field, not just any tab, must carry the clicked link's target.
            var editCondition = new System.Windows.Automation.PropertyCondition(
                System.Windows.Automation.AutomationElement.ControlTypeProperty,
                System.Windows.Automation.ControlType.Edit);
            await WaitUiAsync(run, () => FindFirstSnapshotMatch(run, editCondition, element =>
                    element.TryGetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern, out var pattern) &&
                    ((System.Windows.Automation.ValuePattern)pattern).Current.Value.StartsWith(
                        "https://github.com/openclaw/openclaw-windows-node/actions", StringComparison.Ordinal)) is not null,
                "side-panel browser address shows the clicked link");
            // The page needs layout room too; a top-aligned host once collapsed it to an empty rectangle.
            await WaitUiAsync(run, () => FindFirstSnapshotMatch(run, new System.Windows.Automation.PropertyCondition(
                    System.Windows.Automation.AutomationElement.ClassNameProperty, "Microsoft.UI.Xaml.Controls.WebView2"),
                    element => !element.Current.IsOffscreen &&
                        element.Current.BoundingRectangle is { IsEmpty: false, Width: > 0, Height: > 0 }) is not null,
                "side-panel page has a visible area");
            await CaptureIfRequestedAsync(run, "interactive-chat-link-side-panel.png");
        }, scenario: GatewayScenario.CreateInteractive());
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task InteractiveChatShowsStreamedAnswerAndGatewayApproval()
    {
        await WithAppAsync(async run =>
        {
            await run.InvokeAsync("app.navigate", new { page = "chat" });
            await SelectSessionAsync(run, GatewayScenario.EmptyTitle, GatewayScenario.EmptySessionKey);
            await run.InvokeAsync("app.chat.send", new { threadId = GatewayScenario.EmptySessionKey, message = "Synthetic interactive UI proof." });
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "FIXTURE INTERACTIVE COMPLETE"), "interactive streamed final answer");
            await CaptureIfRequestedAsync(run, "interactive-chat-final.png");
            run.Gateway.Interactive!.Playback.Select("approval");
            await run.InvokeAsync("app.chat.send", new { threadId = GatewayScenario.EmptySessionKey, message = "Synthetic approval UI proof." });
            await WaitUiAsync(run, () => FindButton(run, "Allow once") is not null, "interactive approval prompt");
            await CaptureIfRequestedAsync(run, "interactive-chat-approval.png");
            Invoke(FindButton(run, "Allow once")!);
            await run.Gateway.WaitForCompletedRequestAsync("exec.approval.resolve");
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "Approval decision: allow-once."), "answer after approval");
            await CaptureIfRequestedAsync(run, "interactive-chat-after-approval.png");
        }, scenario: GatewayScenario.CreateInteractive());
    }
}
