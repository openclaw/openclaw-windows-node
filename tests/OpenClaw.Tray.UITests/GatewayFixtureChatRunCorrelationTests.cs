using System.Text.Json;
using System.Windows.Automation;
using OpenClaw.GatewayFixtureHost;
using OpenClaw.TestSupport.Gateway;

namespace OpenClaw.Tray.UITests;

public sealed class GatewayFixtureUiTheoryAttribute : TheoryAttribute
{
    public GatewayFixtureUiTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("OPENCLAW_RUN_GATEWAY_FIXTURE_UI") != "1")
            Skip = "Opt in with scripts\\test-gateway-fixture.ps1. This test launches a real isolated Windows app.";
    }
}

public sealed partial class GatewayFixtureUiTests
{
    [GatewayFixtureUiTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "GatewayFixture")]
    public async Task DisplayRetirementAndMessageLessTerminalsKeepNativeConversationUsable(bool dashboard)
    {
        await WithAppAsync(async run =>
        {
            var sessionKey = dashboard ? GatewayScenario.ProgressSessionKey : GatewayScenario.MainSessionKey;
            await run.InvokeAsync("app.navigate", new { page = "chat" });
            await SelectSessionAsync(run, dashboard ? GatewayScenario.ProgressSessionTitle : GatewayScenario.MainTitle, sessionKey);
            var number = 0;
            foreach (var state in new[] { "final", "error", "aborted" })
            {
                var runId = $"fixture-chat-{++number}";
                await run.InvokeAsync("app.chat.send", new { threadId = sessionKey, message = $"Fixture terminal question {number}." });
                await run.Gateway.PublishChatRunEventAsync(sessionKey, runId, "lifecycle", new { phase = "start" });
                if (state == "final")
                {
                    await run.Gateway.PublishChatRunEventAsync(sessionKey, runId, "item",
                        new { kind = "preamble", phase = "end", itemId = "progress", progressText = "Checking the digit equation." });
                    await WaitUiAsync(run, () => IsVisibleInTimeline(run, "Checking the digit equation."),
                        "public progress while running");
                }
                var preview = $"Fixture preview {number}.";
                await run.Gateway.PublishChatContentAsync(sessionKey, runId, [new { type = "text", text = preview }], isFinal: false);
                await WaitUiAsync(run, () => IsVisibleInTimeline(run, preview), "live preview");
                await WaitPrimaryActionAsync(run, "Stop");
                if (state == "final")
                {
                    await run.Gateway.PublishPersistedAssistantAsync(sessionKey, runId,
                        "saved-reply", 2, "Fixture saved answer.");
                    await WaitUiAsync(run, () => IsVisibleInTimeline(run, "Fixture saved answer."),
                        "saved answer before terminal display retirement");
                }
                await run.Gateway.PublishChatTerminalAsync(sessionKey, runId, state,
                    text: state == "final" ? preview : null, displayContent: state == "final" ? [] : null);
                await WaitPrimaryActionAsync(run, "Send");
                var timeline = (await run.InvokeAsync("app.chat.snapshot", new { threadId = sessionKey }))
                    .GetProperty("selectedTimeline");
                Assert.False(timeline.GetProperty("turnActive").GetBoolean());
                Assert.DoesNotContain(timeline.GetProperty("entries").EnumerateArray(),
                    entry => entry.GetProperty("IsStreaming").GetBoolean());
                if (state == "final")
                {
                    Assert.Single(timeline.GetProperty("entries").EnumerateArray(),
                        entry => entry.GetProperty("Text").GetString() == "Fixture saved answer.");
                    Assert.DoesNotContain(timeline.GetProperty("entries").EnumerateArray(),
                        entry => entry.GetProperty("Text").GetString() == preview);
                    await WaitUiAsync(run, () => !IsVisibleInTimeline(run, preview), "retired preview removed");
                    if (dashboard)
                    {
                        AutomationElement? worked = null;
                        await WaitUiAsync(run, () =>
                            (worked = FindTimeline(run)?.FindAll(TreeScope.Descendants,
                                new PropertyCondition(AutomationElement.IsExpandCollapsePatternAvailableProperty, true))
                                .Cast<AutomationElement>().FirstOrDefault(element =>
                                    element.Current.Name.StartsWith("Activity: Worked", StringComparison.Ordinal))) is not null,
                            "completed Worked disclosure");
                        ((ExpandCollapsePattern)worked!.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
                    }
                    await WaitUiAsync(run, () => IsVisibleInTimeline(run, "Checking the digit equation."),
                        "public progress retained in the completed conversation");
                }
                Assert.Null(FindById(run, "ChatRunProgress"));
                await CaptureIfRequestedAsync(run, $"terminal-{state}-composer-ready.png");
            }
            Assert.Equal(3, run.Gateway.Requests.Count(request => request.Method == "chat.send"));
        }, scenario: GatewayScenario.CreateChatProgress());
    }

    [GatewayFixtureUiTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "GatewayFixture")]
    public async Task CompletedRunLateSnapshotLeavesNativeComposerReadyAndQueueDraining(bool includeRunId)
    {
        await WithAppAsync(async run =>
        {
            await OpenCorrelationChatAsync(run);
            await SendCorrelationPromptAsync(run, "Fixture first question.");
            await PublishLifecycleAsync(run, "fixture-chat-1", "start");
            await PublishChatDeltaAsync(run, "fixture-chat-1", "Fixture partial answer.");
            await WaitPrimaryActionAsync(run, "Stop");
            await PublishLifecycleAsync(run, "fixture-chat-1", "end");
            await WaitPrimaryActionAsync(run, "Send");

            await run.Gateway.PublishChatSnapshotAsync(GatewayScenario.MainSessionKey, "fixture-chat-1",
                "Fixture completed answer.", includeRunId);
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "Fixture completed answer."),
                "delayed persisted answer after completion");
            await WaitPrimaryActionAsync(run, "Send");
            Assert.False((await CorrelationTimelineAsync(run)).GetProperty("turnActive").GetBoolean());
            await CompleteCorrelationRunAsync(run, "fixture-chat-1", "Fixture completed answer.");
            Assert.Null(FindById(run, "ChatRunProgress"));
            await CaptureIfRequestedAsync(run, "completed-run-late-snapshot-ready.png");

            await SendCorrelationPromptAsync(run, "Fixture second question.");
            await PublishLifecycleAsync(run, "fixture-chat-2", "start");
            await SendCorrelationPromptAsync(run, "Fixture queued third question.");
            var queued = await run.InvokeAsync("app.chat.queue.list", new { threadId = GatewayScenario.MainSessionKey });
            Assert.Equal(1, queued.GetProperty("totalCount").GetInt32());
            Assert.Equal(2, run.Gateway.Requests.Count(request => request.Method == "chat.send"));
            await PublishLifecycleAsync(run, "fixture-chat-2", "end");
            await run.WaitForAsync(() => Task.FromResult(
                run.Gateway.Requests.Count(request => request.Method == "chat.send") == 3),
                "queued follow-up dispatched once");
            await PublishLifecycleAsync(run, "fixture-chat-3", "start");
            await CompleteCorrelationRunAsync(run, "fixture-chat-3", "Fixture queued response complete.");
            Assert.Equal(3, run.Gateway.Requests.Count(request => request.Method == "chat.send"));
            queued = await run.InvokeAsync("app.chat.queue.list", new { threadId = GatewayScenario.MainSessionKey });
            Assert.Equal(0, queued.GetProperty("totalCount").GetInt32());
            await CaptureIfRequestedAsync(run, "completed-run-queue-drained.png");
        }, scenario: GatewayScenario.CreateBrowse(allowChatSend: true));
    }

    [GatewayFixtureUiTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "GatewayFixture")]
    public async Task CancelledRunLateFinalCannotEndNewerNativeTurn(bool terminalBeforeNewRun)
    {
        await WithAppAsync(async run =>
        {
            await OpenCorrelationChatAsync(run);
            await SendCorrelationPromptAsync(run, "Fixture question A.");
            await PublishLifecycleAsync(run, "fixture-chat-1", "start");
            await PublishChatDeltaAsync(run, "fixture-chat-1", "Fixture A partial.");
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "Fixture A partial."), "first stream");
            await WaitPrimaryActionAsync(run, "Stop");
            Invoke(FindById(run, "ChatComposerPrimaryAction")!);
            await run.Gateway.WaitForCompletedRequestAsync("chat.abort", GatewayScenario.MainSessionKey);
            await WaitPrimaryActionAsync(run, "Send");
            if (terminalBeforeNewRun)
                await PublishLifecycleAsync(run, "fixture-chat-1", "end");

            await SendCorrelationPromptAsync(run, "Fixture question B.");
            await PublishLifecycleAsync(run, "fixture-chat-2", "start");
            await PublishChatDeltaAsync(run, "fixture-chat-2", "Fixture B is streaming");
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "Fixture B is streaming"), "newer stream");
            if (!terminalBeforeNewRun)
                await PublishLifecycleAsync(run, "fixture-chat-1", "end");
            await run.Gateway.PublishChatFinalAsync(GatewayScenario.MainSessionKey, "fixture-chat-1",
                "STALE CANCELLED FINAL MUST NOT APPEAR");
            // The subsequent visible delta also acknowledges processing the preceding stale wire frames.
            await PublishChatDeltaAsync(run, "fixture-chat-2", "Fixture B is streaming after stale A.");
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "Fixture B is streaming after stale A."),
                "continued newer stream after cancelled final");
            await AssertStreamingAsync(run, "Fixture B is streaming after stale A.");
            var timeline = await CorrelationTimelineAsync(run);
            Assert.DoesNotContain("STALE CANCELLED FINAL", timeline.GetRawText(), StringComparison.Ordinal);
            Assert.Null(FindText(run, "STALE CANCELLED FINAL"));
            await CaptureIfRequestedAsync(run, "cancelled-a-newer-b-streaming.png");
            await CompleteCorrelationRunAsync(run, "fixture-chat-2", "Fixture B complete.");
            await CaptureIfRequestedAsync(run, "cancelled-a-newer-b-complete.png");
        }, scenario: GatewayScenario.CreateBrowse(allowChatSend: true));
    }

    [GatewayFixtureUiTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("Category", "GatewayFixture")]
    public async Task DeferredAbortFailureAfterTerminalRestoresNativeFinal(bool startNewerRun, bool finalWhileNewerRunActive)
    {
        await WithAppAsync(async run =>
        {
            await OpenCorrelationChatAsync(run);
            run.Gateway.HoldChatSends();
            run.Gateway.HoldChatAborts();
            var send = SendCorrelationPromptAsync(run, "Fixture question awaiting run identity.");
            await run.Gateway.WaitForRequestAsync("chat.send", GatewayScenario.MainSessionKey);
            await WaitPrimaryActionAsync(run, "Stop");
            Invoke(FindById(run, "ChatComposerPrimaryAction")!);
            await WaitPrimaryActionAsync(run, "Send");
            Assert.DoesNotContain(run.Gateway.Requests, request => request.Method == "chat.abort");
            await PublishLifecycleAsync(run, "fixture-chat-1", "start");
            await run.Gateway.WaitForRequestAsync("chat.abort", GatewayScenario.MainSessionKey);
            await PublishLifecycleAsync(run, "fixture-chat-1", "end");
            // The send acknowledgement follows lifecycle.end on the same socket.
            run.Gateway.ReleaseChatSends();
            await send;
            if (startNewerRun)
            {
                await SendCorrelationPromptAsync(run, "Fixture newer question.");
                await PublishLifecycleAsync(run, "fixture-chat-2", "start");
                await PublishChatDeltaAsync(run, "fixture-chat-2", "Fixture newer stream");
                await WaitUiAsync(run, () => IsVisibleInTimeline(run, "Fixture newer stream"), "newer stream");
            }

            run.Gateway.ReleaseChatAborts(fail: true);
            // The existing warning is emitted after guarded rollback, not merely after the RPC response.
            await run.WaitForAsync(async () =>
            {
                var path = Path.Combine(run.Profile.DataDirectory, "openclaw-tray.log");
                if (!File.Exists(path)) return false;
                using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(file);
                return (await reader.ReadToEndAsync()).Contains(
                    "[ABORT] Deferred chat.abort failed:", StringComparison.Ordinal);
            }, "deferred abort failure processed by provider");
            if (startNewerRun)
            {
                await AssertStreamingAsync(run, "Fixture newer stream");
                if (finalWhileNewerRunActive)
                {
                    await run.Gateway.PublishChatFinalAsync(GatewayScenario.MainSessionKey, "fixture-chat-1",
                        "Fixture legitimate trailing answer restored.");
                    await WaitUiAsync(run, () => IsVisibleInTimeline(run, "Fixture legitimate trailing answer restored."),
                        "restored final while newer turn is still streaming");
                    await AssertStreamingAsync(run, "Fixture newer stream");
                    await CaptureIfRequestedAsync(run, "restored-final-newer-still-streaming.png");
                    await PublishLifecycleAsync(run, "fixture-chat-1", "start");
                    await PublishChatDeltaAsync(run, "fixture-chat-1", "STALE RESUMED OUTPUT MUST NOT APPEAR");
                }
                await PublishChatDeltaAsync(run, "fixture-chat-2", "Fixture newer stream after abort failure.");
                await WaitUiAsync(run, () => IsVisibleInTimeline(run, "Fixture newer stream after abort failure."),
                    "newer stream survives failed abort");
                await AssertStreamingAsync(run, "Fixture newer stream after abort failure.");
                Assert.DoesNotContain("STALE RESUMED OUTPUT", (await CorrelationTimelineAsync(run)).GetRawText(),
                    StringComparison.Ordinal);
                await CaptureIfRequestedAsync(run, "failed-abort-newer-streaming.png");
                await CompleteCorrelationRunAsync(run, "fixture-chat-2", "Fixture newer answer complete.");
            }
            if (!finalWhileNewerRunActive)
                await CompleteCorrelationRunAsync(run, "fixture-chat-1", "Fixture legitimate trailing answer restored.");
            else
                Assert.Contains("Fixture legitimate trailing answer restored.", (await CorrelationTimelineAsync(run)).GetRawText(),
                    StringComparison.Ordinal);
            await CaptureIfRequestedAsync(run, "failed-abort-restored-final.png");
        }, scenario: GatewayScenario.CreateBrowse(allowChatSend: true));
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task BackgroundMediaRetransmitAndRetainedToolOutcomePreserveNewerNativeTurn()
    {
        await WithAppAsync(async run =>
        {
            await OpenCorrelationChatAsync(run);
            await SendCorrelationPromptAsync(run, "Fixture old question.");
            await PublishLifecycleAsync(run, "fixture-chat-1", "start");
            await run.Gateway.PublishChatRunEventAsync(GatewayScenario.MainSessionKey, "fixture-chat-1",
                "tool", new { phase = "start", name = "system.run", toolCallId = "shared-tool" });
            await PublishLifecycleAsync(run, "fixture-chat-1", "end");
            await WaitPrimaryActionAsync(run, "Send");
            await SendCorrelationPromptAsync(run, "Fixture newer question.");
            await PublishLifecycleAsync(run, "fixture-chat-2", "start");
            await run.Gateway.PublishChatRunEventAsync(GatewayScenario.MainSessionKey, "fixture-chat-2",
                "tool", new { phase = "start", name = "system.run", toolCallId = "shared-tool" });
            await run.Gateway.PublishChatContentAsync(GatewayScenario.MainSessionKey, "fixture-chat-2",
                [new { type = "text", text = "Fixture newer stream" },
                 new { type = "audio", artifactId = "fixture-b", fileName = "fixture-b.wav" }], isFinal: false);
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "Fixture newer stream")
                && IsVisibleInTimeline(run, "fixture-b.wav"), "newer stream with its own media");
            var before = await CorrelationTimelineAsync(run);
            var tools = before.GetProperty("entries").EnumerateArray()
                .Where(entry => entry.GetProperty("ToolCallId").GetString() == "shared-tool").ToArray();
            Assert.Equal(2, tools.Length);
            Assert.Equal("Interrupted", tools[0].GetProperty("toolResult").GetString());
            Assert.Equal("InProgress", tools[1].GetProperty("toolResult").GetString());
            var oldToolId = tools[0].GetProperty("Id").GetString();
            var newToolId = tools[1].GetProperty("Id").GetString();

            await run.Gateway.PublishChatRunEventAsync(GatewayScenario.MainSessionKey, "fixture-chat-1",
                "tool", new { phase = "result", toolCallId = "shared-tool", result = "Fixture old result." });
            for (var repeat = 0; repeat < 2; repeat++)
            {
                await run.Gateway.PublishChatContentAsync(GatewayScenario.MainSessionKey, "fixture-chat-1",
                    [new { type = "text", text = "Fixture restored final." },
                     new { type = "audio", artifactId = "fixture-a", fileName = "fixture-a.wav" }], isFinal: true);
            }
            await run.Gateway.PublishChatContentAsync(GatewayScenario.MainSessionKey, "fixture-chat-2",
                [new { type = "text", text = "Fixture newer stream continues." },
                 new { type = "audio", artifactId = "fixture-b", fileName = "fixture-b.wav" }], isFinal: false);
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "Fixture newer stream continues.")
                && IsVisibleInTimeline(run, "Fixture restored final.")
                && IsVisibleInTimeline(run, "fixture-a.wav")
                && IsVisibleInTimeline(run, "fixture-b.wav"), "distinct background and streaming media");
            await AssertStreamingAsync(run, "Fixture newer stream continues.");
            var after = await CorrelationTimelineAsync(run);
            var entries = after.GetProperty("entries").EnumerateArray().ToArray();
            Assert.Single(entries, entry => entry.GetProperty("Text").GetString() == "Fixture restored final.");
            Assert.Equal("Success", entries.Single(entry => entry.GetProperty("Id").GetString() == oldToolId)
                .GetProperty("toolResult").GetString());
            Assert.Equal("InProgress", entries.Single(entry => entry.GetProperty("Id").GetString() == newToolId)
                .GetProperty("toolResult").GetString());
            var textNodes = FindTimelineTexts(run);
            Assert.Single(textNodes, element => element.Cached.Name == "fixture-a.wav");
            Assert.Single(textNodes, element => element.Cached.Name == "fixture-b.wav");
            await CaptureIfRequestedAsync(run, "background-media-tool-newer-streaming.png");
            await CompleteCorrelationRunAsync(run, "fixture-chat-2", "Fixture newer answer complete.");
            await CaptureIfRequestedAsync(run, "background-media-tool-newer-complete.png");
        }, scenario: GatewayScenario.CreateBrowse(allowChatSend: true));
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task ResetEndBeforeEchoSettlesComposerAndSendsQueuedFollowUp()
    {
        var scenario = GatewayScenario.CreateBrowse(allowChatSend: true, allowSessionMutations: true);
        await WithAppAsync(async run =>
        {
            await OpenCorrelationChatAsync(run);
            var sessionKey = GatewayScenario.MainSessionKey;
            var reset = await run.InvokeAsync("app.chat.reset", new { threadId = sessionKey });
            Assert.True(reset.GetProperty("reset").GetBoolean(), reset.ToString());

            run.Gateway.HoldChatSends();
            var hello = SendCorrelationPromptAsync(run, "hello");
            await run.Gateway.WaitForRequestAsync("chat.send", sessionKey);
            await WaitPrimaryActionAsync(run, "Stop");
            run.Gateway.ReleaseChatSends();
            await hello;
            var runId = Assert.Single(run.Gateway.ChatRunIds(sessionKey));

            await PublishLifecycleAsync(run, runId, "end");
            await run.Gateway.PublishChatUserAsync(sessionKey, "hello");
            await PublishLifecycleAsync(run, runId, "start");
            await WaitPrimaryActionAsync(run, "Send");
            var settled = await CorrelationTimelineAsync(run);
            Assert.False(settled.GetProperty("turnActive").GetBoolean());
            await CaptureIfRequestedAsync(run, "reset-end-before-echo-composer-send.png");

            var staleDrops = CountStaleRunDrops(run);
            await PublishLifecycleAsync(run, runId, "start");
            await run.WaitForAsync(
                () => Task.FromResult(CountStaleRunDrops(run) > staleDrops),
                "client dropped the repeated start");
            await WaitPrimaryActionAsync(run, "Send");
            var replay = await CorrelationTimelineAsync(run);
            Assert.False(replay.GetProperty("turnActive").GetBoolean());
            await CaptureIfRequestedAsync(run, "reset-replay-composer-send.png");
            await WriteCorrelationTraceAsync(run, "reset-replay-after-start.json", replay);

            var secondReset = await run.InvokeAsync("app.chat.reset", new { threadId = sessionKey });
            Assert.True(secondReset.GetProperty("reset").GetBoolean(), secondReset.ToString());
            run.Gateway.HoldChatSends();
            var queuedHello = SendCorrelationPromptAsync(run, "hello");
            await run.Gateway.WaitForRequestAsync("chat.send", sessionKey, occurrence: 2);
            await run.InvokeAsync("app.chat.send", new { threadId = sessionKey, message = "next" });
            await run.WaitForAsync(async () =>
            {
                var listed = await run.InvokeAsync("app.chat.queue.list", new { threadId = sessionKey });
                return listed.GetProperty("selectedThread").GetProperty("messages").EnumerateArray()
                    .Any(message => message.GetProperty("text").GetString() == "next"
                        && message.GetProperty("sendState").GetString() == "Queued");
            }, "queued follow-up before the echo");
            await WaitPrimaryActionAsync(run, "Stop");
            await CaptureIfRequestedAsync(run, "reset-queued-follow-up.png");
            var sendsBeforeDispatch = run.Gateway.Requests.Count(request => request.Method == "chat.send");
            run.Gateway.ReleaseChatSends();
            await queuedHello;
            var followUpRunId = run.Gateway.ChatRunIds(sessionKey).Last();
            await PublishLifecycleAsync(run, followUpRunId, "end");
            await run.Gateway.PublishChatUserAsync(sessionKey, "hello");
            await PublishLifecycleAsync(run, followUpRunId, "start");
            await run.Gateway.WaitForRequestAsync("chat.send", sessionKey, occurrence: sendsBeforeDispatch + 1);
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "next"), "follow-up visible in the transcript");
            await CaptureIfRequestedAsync(run, "reset-follow-up-dispatched.png");
            await WriteCorrelationTraceAsync(run, "reset-follow-up-dispatched.json", await CorrelationTimelineAsync(run));
        }, allowSessionMutations: true, scenario: scenario);
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task ResetRunlessSkewedFinalLeavesQueuedFollowUpActive()
    {
        var scenario = GatewayScenario.CreateBrowse(allowChatSend: true, allowSessionMutations: true);
        await WithAppAsync(async run =>
        {
            await OpenCorrelationChatAsync(run);
            var sessionKey = GatewayScenario.MainSessionKey;
            var reset = await run.InvokeAsync("app.chat.reset", new { threadId = sessionKey });
            Assert.True(reset.GetProperty("reset").GetBoolean(), reset.ToString());
            var skewed = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();

            run.Gateway.HoldChatSends();
            var hello = SendCorrelationPromptAsync(run, "hello");
            await run.Gateway.WaitForRequestAsync("chat.send", sessionKey);
            await run.InvokeAsync("app.chat.send", new { threadId = sessionKey, message = "next" });
            await run.WaitForAsync(async () =>
            {
                var listed = await run.InvokeAsync("app.chat.queue.list", new { threadId = sessionKey });
                return listed.GetProperty("selectedThread").GetProperty("messages").EnumerateArray()
                    .Any(message => message.GetProperty("text").GetString() == "next"
                        && message.GetProperty("sendState").GetString() == "Queued");
            }, "queued follow-up before the skewed echo");
            await WaitPrimaryActionAsync(run, "Stop");
            run.Gateway.ReleaseChatSends();
            await hello;

            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "skewed-hello", "lifecycle",
                new { phase = "start" }, skewed);
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "skewed-hello", "lifecycle",
                new { phase = "end" }, skewed + 1);
            await run.Gateway.PublishTimestampedChatAsync(sessionKey, "user", "hello", "final", skewed + 2);
            await run.Gateway.WaitForRequestAsync("chat.send", sessionKey, occurrence: 2);
            await WaitPrimaryActionAsync(run, "Stop");
            var followUp = await CorrelationTimelineAsync(run);
            Assert.True(followUp.GetProperty("turnActive").GetBoolean());

            await run.Gateway.PublishTimestampedChatAsync(sessionKey, "assistant", "skewed hello reply", "final", skewed + 3);
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "skewed hello reply"), "skewed reply kept as transcript");
            await WaitPrimaryActionAsync(run, "Stop");
            var afterFinal = await CorrelationTimelineAsync(run);
            Assert.True(afterFinal.GetProperty("turnActive").GetBoolean());
            Assert.Contains(afterFinal.GetProperty("entries").EnumerateArray(),
                entry => entry.GetProperty("Text").GetString() == "skewed hello reply");
            await CaptureIfRequestedAsync(run, "reset-runless-skewed-final-follow-up-active.png");
            await WriteCorrelationTraceAsync(run, "reset-runless-skewed-final.json", afterFinal);
        }, allowSessionMutations: true, scenario: scenario);
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task ResetRunlessSkewedDeltaDoesNotStreamOnTheFollowUp()
    {
        var scenario = GatewayScenario.CreateBrowse(allowChatSend: true, allowSessionMutations: true);
        await WithAppAsync(async run =>
        {
            await OpenCorrelationChatAsync(run);
            var sessionKey = GatewayScenario.MainSessionKey;
            var reset = await run.InvokeAsync("app.chat.reset", new { threadId = sessionKey });
            Assert.True(reset.GetProperty("reset").GetBoolean(), reset.ToString());
            var skewed = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();

            run.Gateway.HoldChatSends();
            var hello = SendCorrelationPromptAsync(run, "hello");
            await run.Gateway.WaitForRequestAsync("chat.send", sessionKey);
            await run.InvokeAsync("app.chat.send", new { threadId = sessionKey, message = "next" });
            await run.WaitForAsync(async () =>
            {
                var listed = await run.InvokeAsync("app.chat.queue.list", new { threadId = sessionKey });
                return listed.GetProperty("selectedThread").GetProperty("messages").EnumerateArray()
                    .Any(message => message.GetProperty("text").GetString() == "next"
                        && message.GetProperty("sendState").GetString() == "Queued");
            }, "queued follow-up before the skewed delta");
            run.Gateway.ReleaseChatSends();
            await hello;
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "skewed-hello", "lifecycle",
                new { phase = "start" }, skewed);
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "skewed-hello", "lifecycle",
                new { phase = "end" }, skewed + 1);
            await run.Gateway.PublishTimestampedChatAsync(sessionKey, "user", "hello", "final", skewed + 2);
            await run.Gateway.WaitForRequestAsync("chat.send", sessionKey, occurrence: 2);
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "next"), "follow-up visible before the old delta");
            await WaitPrimaryActionAsync(run, "Stop");

            await run.Gateway.PublishTimestampedChatAsync(sessionKey, "assistant", "old hello stream", "delta", skewed + 3);
            await run.Gateway.PublishTimestampedChatAsync(sessionKey, "assistant", "skewed hello reply", "final", skewed + 4);
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "skewed hello reply"), "late final kept after the dropped delta");
            await WaitPrimaryActionAsync(run, "Stop");
            Assert.False(IsVisibleInTimeline(run, "old hello stream"));
            var timeline = await CorrelationTimelineAsync(run);
            Assert.True(timeline.GetProperty("turnActive").GetBoolean());
            Assert.DoesNotContain(timeline.GetProperty("entries").EnumerateArray(),
                entry => entry.GetProperty("Text").GetString() == "old hello stream");
            await CaptureIfRequestedAsync(run, "reset-runless-skewed-delta-follow-up-active.png");
            await WriteCorrelationTraceAsync(run, "reset-runless-skewed-delta.json", timeline);
        }, allowSessionMutations: true, scenario: scenario);
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task ResetRemotePromptWithoutRunIdStaysActive()
    {
        var scenario = GatewayScenario.CreateBrowse(allowChatSend: true, allowSessionMutations: true);
        await WithAppAsync(async run =>
        {
            await OpenCorrelationChatAsync(run);
            var sessionKey = GatewayScenario.MainSessionKey;
            var reset = await run.InvokeAsync("app.chat.reset", new { threadId = sessionKey });
            Assert.True(reset.GetProperty("reset").GetBoolean(), reset.ToString());
            var fresh = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();

            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "run-a", "lifecycle",
                new { phase = "start" }, fresh);
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "run-a", "lifecycle",
                new { phase = "end" }, fresh + 1);
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "run-b", "lifecycle",
                new { phase = "start" }, fresh + 2);
            await run.Gateway.PublishTimestampedChatAsync(sessionKey, "user", "remote user for run b", "final", fresh + 3);

            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "remote user for run b"), "newer remote prompt");
            await WaitPrimaryActionAsync(run, "Stop");
            var timeline = await CorrelationTimelineAsync(run);
            Assert.True(timeline.GetProperty("turnActive").GetBoolean());
            Assert.Contains(timeline.GetProperty("entries").EnumerateArray(),
                entry => entry.GetProperty("Text").GetString() == "remote user for run b");
            await CaptureIfRequestedAsync(run, "reset-remote-prompt-without-run-id.png");
            await WriteCorrelationTraceAsync(run, "reset-remote-prompt-without-run-id.json", timeline);
        }, allowSessionMutations: true, scenario: scenario);
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task ResetSavedFinalForSettledRunLeavesFollowUpActive()
    {
        var scenario = GatewayScenario.CreateBrowse(allowChatSend: true, allowSessionMutations: true);
        await WithAppAsync(async run =>
        {
            await OpenCorrelationChatAsync(run);
            var sessionKey = GatewayScenario.MainSessionKey;
            var reset = await run.InvokeAsync("app.chat.reset", new { threadId = sessionKey });
            Assert.True(reset.GetProperty("reset").GetBoolean(), reset.ToString());
            var skewed = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();

            run.Gateway.HoldChatSends();
            var hello = SendCorrelationPromptAsync(run, "hello");
            await run.Gateway.WaitForRequestAsync("chat.send", sessionKey);
            await run.InvokeAsync("app.chat.send", new { threadId = sessionKey, message = "next" });
            run.Gateway.ReleaseChatSends();
            await hello;
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "skewed-hello", "lifecycle",
                new { phase = "start" }, skewed);
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "skewed-hello", "lifecycle",
                new { phase = "end" }, skewed + 1);
            await run.Gateway.PublishTimestampedChatAsync(sessionKey, "user", "hello", "final", skewed + 2);
            await run.Gateway.WaitForRequestAsync("chat.send", sessionKey, occurrence: 2);
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "next"), "follow-up visible before the saved final");
            await WaitPrimaryActionAsync(run, "Stop");

            await run.Gateway.PublishTimestampedTranscriptAsync(sessionKey, "assistant", "saved hello reply",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "skewed-hello", "fixture-main");
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "saved hello reply"), "saved reply kept on the follow-up");
            await WaitPrimaryActionAsync(run, "Stop");
            var timeline = await CorrelationTimelineAsync(run);
            Assert.True(timeline.GetProperty("turnActive").GetBoolean());
            Assert.Contains(timeline.GetProperty("entries").EnumerateArray(),
                entry => entry.GetProperty("Text").GetString() == "saved hello reply");
            await CaptureIfRequestedAsync(run, "reset-saved-final-follow-up-active.png");
            await WriteCorrelationTraceAsync(run, "reset-saved-final.json", timeline);
        }, allowSessionMutations: true, scenario: scenario);
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task ResetRemoteUserWithSavedRunIdReturnsToSend()
    {
        var scenario = GatewayScenario.CreateBrowse(allowChatSend: true, allowSessionMutations: true);
        await WithAppAsync(async run =>
        {
            await OpenCorrelationChatAsync(run);
            var sessionKey = GatewayScenario.MainSessionKey;
            var reset = await run.InvokeAsync("app.chat.reset", new { threadId = sessionKey });
            Assert.True(reset.GetProperty("reset").GetBoolean(), reset.ToString());
            var fresh = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();

            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "run-a", "lifecycle",
                new { phase = "start" }, fresh);
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "run-a", "lifecycle",
                new { phase = "end" }, fresh + 1);
            await run.Gateway.PublishTimestampedTranscriptAsync(sessionKey, "user", "saved remote user",
                fresh + 2, "run-a", "fixture-main");

            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "saved remote user"), "saved remote user");
            await WaitPrimaryActionAsync(run, "Send");
            var timeline = await CorrelationTimelineAsync(run);
            Assert.False(timeline.GetProperty("turnActive").GetBoolean());
            await CaptureIfRequestedAsync(run, "reset-saved-remote-user-send.png");
            await WriteCorrelationTraceAsync(run, "reset-saved-remote-user.json", timeline);
        }, allowSessionMutations: true, scenario: scenario);
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task ResetSavedFinalBeforeCutoffStaysVisibleAfterFollowUpStarts()
    {
        var scenario = GatewayScenario.CreateBrowse(allowChatSend: true, allowSessionMutations: true);
        await WithAppAsync(async run =>
        {
            await OpenCorrelationChatAsync(run);
            var sessionKey = GatewayScenario.MainSessionKey;
            var reset = await run.InvokeAsync("app.chat.reset", new { threadId = sessionKey });
            Assert.True(reset.GetProperty("reset").GetBoolean(), reset.ToString());
            var skewed = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();

            run.Gateway.HoldChatSends();
            var hello = SendCorrelationPromptAsync(run, "hello");
            await run.Gateway.WaitForRequestAsync("chat.send", sessionKey);
            await run.InvokeAsync("app.chat.send", new { threadId = sessionKey, message = "next" });
            run.Gateway.ReleaseChatSends();
            await hello;
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "skewed-hello", "lifecycle",
                new { phase = "start" }, skewed);
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "skewed-hello", "lifecycle",
                new { phase = "end" }, skewed + 1);
            await run.Gateway.PublishTimestampedChatAsync(sessionKey, "user", "hello", "final", skewed + 2);
            await run.Gateway.WaitForRequestAsync("chat.send", sessionKey, occurrence: 2);
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "next"), "follow-up visible before its start");
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "next-run", "lifecycle",
                new { phase = "start" }, DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds());
            await WaitPrimaryActionAsync(run, "Stop");

            await run.Gateway.PublishTimestampedTranscriptAsync(sessionKey, "assistant", "saved hello reply",
                skewed + 3, "skewed-hello", "fixture-main", "saved-hello-1", 4);
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "saved hello reply"), "pre-reset saved reply stayed visible");
            var appliedBeforeLiveFinal = CountAppliedChatMessages(run);
            await run.Gateway.PublishTimestampedChatAsync(sessionKey, "assistant", "saved hello reply", "final",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "skewed-hello");
            await run.WaitForAsync(
                () => Task.FromResult(CountAppliedChatMessages(run) > appliedBeforeLiveFinal),
                "client applied the live final");
            await WaitPrimaryActionAsync(run, "Stop");
            var timeline = await CorrelationTimelineAsync(run);
            Assert.True(timeline.GetProperty("turnActive").GetBoolean());
            Assert.Equal(1, timeline.GetProperty("entries").EnumerateArray()
                .Count(entry => entry.GetProperty("Text").GetString() == "saved hello reply"));
            await CaptureIfRequestedAsync(run, "reset-saved-final-before-cutoff.png");
            await WriteCorrelationTraceAsync(run, "reset-saved-final-before-cutoff.json", timeline);
        }, allowSessionMutations: true, scenario: scenario);
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task ResetLateRunlessFinalLeavesTheFollowUpActive()
    {
        var scenario = GatewayScenario.CreateBrowse(allowChatSend: true, allowSessionMutations: true);
        await WithAppAsync(async run =>
        {
            await OpenCorrelationChatAsync(run);
            var sessionKey = GatewayScenario.MainSessionKey;
            var reset = await run.InvokeAsync("app.chat.reset", new { threadId = sessionKey });
            Assert.True(reset.GetProperty("reset").GetBoolean(), reset.ToString());
            var skewed = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();

            run.Gateway.HoldChatSends();
            var hello = SendCorrelationPromptAsync(run, "hello");
            await run.Gateway.WaitForRequestAsync("chat.send", sessionKey);
            await run.InvokeAsync("app.chat.send", new { threadId = sessionKey, message = "next" });
            run.Gateway.ReleaseChatSends();
            await hello;
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "skewed-hello", "lifecycle",
                new { phase = "start" }, skewed);
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "skewed-hello", "lifecycle",
                new { phase = "end" }, skewed + 1);
            await run.Gateway.PublishTimestampedChatAsync(sessionKey, "user", "hello", "final", skewed + 2);
            await run.Gateway.WaitForRequestAsync("chat.send", sessionKey, occurrence: 2);
            var nextStartedAt = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "next-run", "lifecycle",
                new { phase = "start" }, nextStartedAt);
            await WaitPrimaryActionAsync(run, "Stop");

            await run.Gateway.PublishTimestampedChatAsync(sessionKey, "assistant", "late hello", "final",
                nextStartedAt - 500);
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "late hello"), "late hello final stayed visible");
            await WaitPrimaryActionAsync(run, "Stop");
            var timeline = await CorrelationTimelineAsync(run);
            Assert.True(timeline.GetProperty("turnActive").GetBoolean());
            await CaptureIfRequestedAsync(run, "reset-late-runless-final.png");
            await WriteCorrelationTraceAsync(run, "reset-late-runless-final.json", timeline);
        }, allowSessionMutations: true, scenario: scenario);
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task ResetCurrentRunlessFinalEndsTheFollowUp()
    {
        var scenario = GatewayScenario.CreateBrowse(allowChatSend: true, allowSessionMutations: true);
        await WithAppAsync(async run =>
        {
            await OpenCorrelationChatAsync(run);
            var sessionKey = GatewayScenario.MainSessionKey;
            var reset = await run.InvokeAsync("app.chat.reset", new { threadId = sessionKey });
            Assert.True(reset.GetProperty("reset").GetBoolean(), reset.ToString());
            var skewed = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();

            run.Gateway.HoldChatSends();
            var hello = SendCorrelationPromptAsync(run, "hello");
            await run.Gateway.WaitForRequestAsync("chat.send", sessionKey);
            await run.InvokeAsync("app.chat.send", new { threadId = sessionKey, message = "next" });
            run.Gateway.ReleaseChatSends();
            await hello;
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "skewed-hello", "lifecycle",
                new { phase = "start" }, skewed);
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "skewed-hello", "lifecycle",
                new { phase = "end" }, skewed + 1);
            await run.Gateway.PublishTimestampedChatAsync(sessionKey, "user", "hello", "final", skewed + 2);
            await run.Gateway.WaitForRequestAsync("chat.send", sessionKey, occurrence: 2);
            var nextStartedAt = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "next-run", "lifecycle",
                new { phase = "start" }, nextStartedAt);
            await WaitPrimaryActionAsync(run, "Stop");

            await run.Gateway.PublishTimestampedChatAsync(sessionKey, "assistant", "current answer", "final",
                nextStartedAt + 500);
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "current answer"), "current final settled");
            await WaitPrimaryActionAsync(run, "Send");
            var timeline = await CorrelationTimelineAsync(run);
            Assert.False(timeline.GetProperty("turnActive").GetBoolean());
            await CaptureIfRequestedAsync(run, "reset-current-runless-final.png");
            await WriteCorrelationTraceAsync(run, "reset-current-runless-final.json", timeline);
        }, allowSessionMutations: true, scenario: scenario);
    }

    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task ResetRetiredRunFallbackLeavesTheFollowUpQueued()
    {
        var scenario = GatewayScenario.CreateBrowse(allowChatSend: true, allowSessionMutations: true);
        await WithAppAsync(async run =>
        {
            await OpenCorrelationChatAsync(run);
            var sessionKey = GatewayScenario.MainSessionKey;
            var before = DateTimeOffset.UtcNow.AddSeconds(-5).ToUnixTimeMilliseconds();
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "old-run", "lifecycle",
                new { phase = "start" }, before);
            var reset = await run.InvokeAsync("app.chat.reset", new { threadId = sessionKey });
            Assert.True(reset.GetProperty("reset").GetBoolean(), reset.ToString());

            run.Gateway.HoldChatSends();
            var hello = SendCorrelationPromptAsync(run, "hello");
            await run.Gateway.WaitForRequestAsync("chat.send", sessionKey);
            await run.InvokeAsync("app.chat.send", new { threadId = sessionKey, message = "next" });
            await run.WaitForAsync(async () =>
            {
                var listed = await run.InvokeAsync("app.chat.queue.list", new { threadId = sessionKey });
                return listed.GetProperty("selectedThread").GetProperty("messages").EnumerateArray()
                    .Any(message => message.GetProperty("text").GetString() == "next"
                        && message.GetProperty("sendState").GetString() == "Queued");
            }, "next queued behind hello");

            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "old-run", "lifecycle",
                new { phase = "end" }, before + 1);
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "old-run", "lifecycle",
                new { phase = "end" }, before + 2);
            await run.Gateway.PublishTimestampedChatAsync(sessionKey, "user", "hello", "final", before + 3);
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, "old-run", "lifecycle",
                new { phase = "fallback_step" }, DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds());
            await WaitPrimaryActionAsync(run, "Stop");
            await run.WaitForAsync(async () =>
            {
                var listed = await run.InvokeAsync("app.chat.queue.list", new { threadId = sessionKey });
                return listed.GetProperty("selectedThread").GetProperty("messages").EnumerateArray()
                    .Any(message => message.GetProperty("text").GetString() == "next"
                        && message.GetProperty("sendState").GetString() == "Queued");
            }, "retired fallback left next queued");
            Assert.Equal(1, run.Gateway.Requests.Count(request => request.Method == "chat.send"));
            run.Gateway.ReleaseChatSends();
            await hello;
            var helloRunId = Assert.Single(run.Gateway.ChatRunIds(sessionKey));
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, helloRunId, "lifecycle",
                new { phase = "start" }, before + 4);
            await run.Gateway.PublishTimestampedAgentAsync(sessionKey, helloRunId, "lifecycle",
                new { phase = "end" }, before + 5);
            await run.Gateway.WaitForRequestAsync("chat.send", sessionKey, occurrence: 2);
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "next"), "replacement completion sent next");
            Assert.Equal(2, run.Gateway.Requests.Count(request => request.Method == "chat.send"));
            var timeline = await CorrelationTimelineAsync(run);
            await CaptureIfRequestedAsync(run, "reset-retired-fallback-follow-up-sent.png");
            await WriteCorrelationTraceAsync(run, "reset-retired-fallback.json", timeline);
        }, allowSessionMutations: true, scenario: scenario);
    }

    // 160x96 orange PNG with a teal diagonal band, so captures show a real decoded picture.
    private const string InlineImagePngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAKAAAABgCAIAAAAVRe7OAAABeUlEQVR42u3bQQrCUBQEwX9uz+CdFcETZGGwpyCC61f0rJJzns8Lz+txPH/xnGvAmCeAMU8AM+4DY54AxjwBzLgPjHkCGPMEMOM+MOY7gT+/Xxljvgf4+49xG1jKfWDME8AWewJYyn1gzBPAFnsCWMp9YMwTwBZ7AljKfWDME8AWewJYyn1gzBPAFnsCWMp9YMwTwBZ7AljKfWDME8AWewJYyn1gzBPAFnsCWMp9YMwTwBZ7AljKfWDME8AWewJYyn1gzBPAFnsCWMp9YMwTwBZ7AljKfWDME8AWewJYyn1gzBPAFnsCWMp9YMxLbydNGo+9gbaX8uSbpEvMw6/8bxhvf9YxkLLPs+LMgOOLjTaeMtc4M9H4YrOMpwwyzowwvtjw4imTizMziy82rXjKqOLMkOKLjSeeMps4M5X4YvOIpwwjzowhvtgA4im7fpzZ3eOL7eLxlJ27zuzQcWYnjhu7b5zZZePMbho3dtA4s1PGmR0xbuyCbeY3ESaX3SzCCWEAAAAASUVORK5CYII=";
    private const double InlineImageAspectRatio = 160.0 / 96.0;
    private const string InlineImageButtonName = "Open image Image";

    // The Gateway sends inline images as input_image blocks carrying a data URL; native chat must
    // decode them locally and show the picture rather than drop the block or show an unavailable card.
    [GatewayFixtureUiFact]
    [Trait("Category", "GatewayFixture")]
    public async Task ChatInlineInputImageRendersVisibleNativeImage()
    {
        await WithAppAsync(async run =>
        {
            await OpenCorrelationChatAsync(run);
            await SendCorrelationPromptAsync(run, "Fixture image question.");
            await PublishLifecycleAsync(run, "fixture-chat-1", "start");
            object[] content =
            [
                new { type = "text", text = "Fixture inline image answer." },
                new { type = "input_image", image_url = $"data:image/png;base64,{InlineImagePngBase64}" },
            ];
            await run.Gateway.PublishChatContentAsync(GatewayScenario.MainSessionKey, "fixture-chat-1", content, isFinal: false);
            await WaitUiAsync(run, () => IsVisibleInTimeline(run, "Fixture inline image answer.")
                && FindVisibleTimelineButton(run, InlineImageButtonName) is not null, "streamed inline image");

            await run.Gateway.PublishChatContentAsync(GatewayScenario.MainSessionKey, "fixture-chat-1", content, isFinal: true);
            await WaitPrimaryActionAsync(run, "Send");
            AutomationElement? image = null;
            await WaitUiAsync(run, () => (image = FindVisibleTimelineButton(run, InlineImageButtonName)) is not null,
                "final inline image");
            var bounds = image!.Cached.BoundingRectangle;
            Assert.InRange(bounds.Width / bounds.Height, InlineImageAspectRatio - 0.08, InlineImageAspectRatio + 0.08);
            Assert.Null(FindText(run, "Media unavailable"));
            Assert.Null(FindText(run, "Preparing media"));
            await CaptureIfRequestedAsync(run, "inline-input-image.png");
        }, scenario: GatewayScenario.CreateBrowse(allowChatSend: true));
    }

    private static AutomationElement? FindVisibleTimelineButton(GatewayFixtureRun run, string name) => ObserveComplete(() =>
    {
        var (timeline, timelineComplete) = ObserveTimeline(run);
        if (timeline is null) return (null, timelineComplete);
        var (buttons, buttonsComplete) = ReadSnapshot(timeline, TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, name)));
        return (buttons.FirstOrDefault(button => IsVisibleInTimeline(timeline, button)), buttonsComplete);
    }, button => button is not null);

    private static async Task OpenCorrelationChatAsync(GatewayFixtureRun run)
    {
        await run.InvokeAsync("app.navigate", new { page = "chat" });
        await SelectSessionAsync(run, GatewayScenario.MainTitle, GatewayScenario.MainSessionKey);
    }

    private static Task<JsonElement> SendCorrelationPromptAsync(GatewayFixtureRun run, string message) =>
        run.InvokeAsync("app.chat.send", new { threadId = GatewayScenario.MainSessionKey, message });

    // Live reply text arrives as cumulative chat frames; agent assistant text is not rendered.
    private static Task PublishChatDeltaAsync(GatewayFixtureRun run, string runId, string text) =>
        run.Gateway.PublishChatContentAsync(GatewayScenario.MainSessionKey, runId, [new { type = "text", text }], isFinal: false);

    private static Task PublishLifecycleAsync(GatewayFixtureRun run, string runId, string phase) =>
        run.Gateway.PublishChatRunEventAsync(GatewayScenario.MainSessionKey, runId, "lifecycle", new { phase });

    private static Task WaitPrimaryActionAsync(GatewayFixtureRun run, string name) =>
        WaitUiAsync(run, () => FindById(run, "ChatComposerPrimaryAction")?.Current.Name == name,
            $"composer {name} action");

    private static int CountStaleRunDrops(GatewayFixtureRun run)
    {
        var path = Path.Combine(run.Profile.DataDirectory, "openclaw-tray.log");
        if (!File.Exists(path))
            return 0;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd();
        return text.Split("Dropping stale-run agent event").Length - 1;
    }

    private static int CountAppliedChatMessages(GatewayFixtureRun run)
    {
        var path = Path.Combine(run.Profile.DataDirectory, "openclaw-tray.log");
        if (!File.Exists(path))
            return 0;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split("chat.message.applied").Length - 1;
    }

    private static async Task<JsonElement> CorrelationTimelineAsync(GatewayFixtureRun run) =>
        (await run.InvokeAsync("app.chat.snapshot", new { threadId = GatewayScenario.MainSessionKey }))
            .GetProperty("selectedTimeline");

    private static async Task WriteCorrelationTraceAsync(GatewayFixtureRun run, string name, JsonElement timeline)
    {
        var composer = FindById(run, "ChatComposerPrimaryAction")?.Current.Name;
        var trace = JsonSerializer.Serialize(new
        {
            endpoint = run.Gateway.Endpoint.ToString(),
            composer,
            chatSends = run.Gateway.Requests.Count(request => request.Method == "chat.send" && request.Outcome == "ok"),
            turnActive = timeline.GetProperty("turnActive").GetBoolean(),
            timeline = JsonSerializer.Deserialize<JsonElement>(timeline.GetRawText())
        });
        await File.WriteAllTextAsync(Path.Combine(run.ArtifactsDirectory, name), trace);
    }

    private static async Task AssertStreamingAsync(GatewayFixtureRun run, string text)
    {
        var timeline = await CorrelationTimelineAsync(run);
        Assert.True(timeline.GetProperty("turnActive").GetBoolean());
        Assert.Contains(timeline.GetProperty("entries").EnumerateArray(),
            entry => entry.GetProperty("Text").GetString() == text && entry.GetProperty("IsStreaming").GetBoolean());
        await WaitPrimaryActionAsync(run, "Stop");
        await File.WriteAllTextAsync(Path.Combine(run.ArtifactsDirectory, "streaming-state.json"), timeline.GetRawText());
    }

    private static async Task CompleteCorrelationRunAsync(GatewayFixtureRun run, string runId, string text)
    {
        await run.Gateway.PublishChatFinalAsync(GatewayScenario.MainSessionKey, runId, text);
        await WaitUiAsync(run, () => IsVisibleInTimeline(run, text), "visible completed answer");
        await WaitPrimaryActionAsync(run, "Send");
        var timeline = await CorrelationTimelineAsync(run);
        Assert.False(timeline.GetProperty("turnActive").GetBoolean());
        var final = Assert.Single(timeline.GetProperty("entries").EnumerateArray(),
            entry => entry.GetProperty("Text").GetString() == text);
        Assert.False(final.GetProperty("IsStreaming").GetBoolean());
        await File.WriteAllTextAsync(Path.Combine(run.ArtifactsDirectory, "completed-state.json"), timeline.GetRawText());
    }
}
