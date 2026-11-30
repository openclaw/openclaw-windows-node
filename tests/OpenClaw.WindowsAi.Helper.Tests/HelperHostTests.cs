using System.Text.Json.Nodes;
using OpenClaw.WindowsAi.Helper.Protocol;

namespace OpenClaw.WindowsAi.Helper.Tests;

public sealed class HelperHostTests
{
    [Fact]
    public async Task Hello_ThenStatusAndDisabledGenerate_NeverInvokeGeneration()
    {
        var harness = HelperHarness.Start(generationEnabled: false);

        var hello = await harness.NextAsync();
        Assert.Equal("hello", (string?)hello["type"]);
        Assert.Equal(1, (int?)hello["protocol"]);
        Assert.Equal(harness.Host.BootId.ToString("D"), (string?)hello["bootId"]);
        Assert.Equal("1.1.1", (string?)hello["sdk"]!["version"]);
        Assert.False((bool?)hello["generationEnabled"]);

        harness.Send("""{"v":1,"id":"s1","op":"status"}""");
        var status = await harness.NextAsync();
        Assert.Equal("s1", (string?)status["id"]);
        Assert.Equal("ok", (string?)status["outcome"]);
        Assert.Equal("present", (string?)status["framework"]!["windowsAppRuntime"]!["state"]);
        Assert.Equal("missing", (string?)status["framework"]!["aionInstructPreview"]!["state"]);
        Assert.Equal("0x80670016", (string?)status["framework"]!["aionInstructPreview"]!["hresult"]);
        Assert.Equal(HelperProtocol.GateExecutionProviderAcquisitionUngated, (string?)status["generation"]!["gate"]);
        Assert.Equal("unknown", (string?)status["npuReadiness"]);
        Assert.False((bool?)status["busy"]);

        harness.Send("""{"v":1,"id":"g1","op":"generate","prompt":"hi"}""");
        var generate = await harness.NextAsync();
        Assert.Equal("g1", (string?)generate["id"]);
        Assert.Equal("generation_disabled", (string?)generate["outcome"]);
        Assert.Equal(HelperProtocol.GateExecutionProviderAcquisitionUngated, (string?)generate["detail"]);

        Assert.Equal(0, await harness.CloseAsync());
        Assert.Equal(0, harness.Engine.GenerateCalls);
    }

    [Theory]
    [InlineData("not json", null, "invalid_request", "malformed_json")]
    [InlineData("[1]", null, "invalid_request", "request_not_object")]
    [InlineData("""{"v":1,"op":"status"}""", null, "invalid_request", "invalid_id")]
    [InlineData("""{"v":1,"id":7,"op":"status"}""", null, "invalid_request", "invalid_id")]
    [InlineData("""{"v":2,"id":"a","op":"status"}""", "a", "unsupported_version", "expected_v1")]
    [InlineData("""{"v":1,"id":"b","op":"chat"}""", "b", "unknown_op", "unknown_op")]
    [InlineData("""{"v":1,"id":"c","op":"generate"}""", "c", "invalid_request", "prompt_required")]
    [InlineData("""{"v":1,"id":"d","op":"generate","prompt":""}""", "d", "invalid_request", "prompt_required")]
    [InlineData("""{"v":1,"id":"e","op":"generate","prompt":"x","system":3}""", "e", "invalid_request", "invalid_system")]
    [InlineData("""{"v":1,"id":"f","op":"generate","prompt":"x","temperature":-0.1}""", "f", "invalid_request", "invalid_temperature")]
    [InlineData("""{"v":1,"id":"g","op":"generate","prompt":"x","topP":1.5}""", "g", "invalid_request", "invalid_top_p")]
    [InlineData("""{"v":1,"id":"h","op":"generate","prompt":"x","topK":0}""", "h", "invalid_request", "invalid_top_k")]
    [InlineData("""{"v":1,"id":"i","op":"generate","prompt":"x","deadlineMs":0}""", "i", "invalid_request", "deadline_out_of_range")]
    [InlineData("""{"v":1,"id":"j","op":"generate","prompt":"x","deadlineMs":1800001}""", "j", "invalid_request", "deadline_out_of_range")]
    public async Task InvalidRequests_AreRejectedBeforeDispatch_WithCorrelatedId(string line, string? id, string outcome, string detail)
    {
        var harness = await HelperHarness.StartPastHelloAsync();

        harness.Send(line);
        var reply = await harness.NextAsync();

        Assert.Equal(id, (string?)reply["id"]);
        Assert.Equal(outcome, (string?)reply["outcome"]);
        Assert.Equal(detail, (string?)reply["detail"]);
        Assert.Equal(0, await harness.CloseAsync());
        Assert.Equal(0, harness.Engine.GenerateCalls);
    }

    [Fact]
    public async Task PromptBound_CountsUtf8BytesNotCharacters()
    {
        var harness = await HelperHarness.StartPastHelloAsync(limits: HelperLimits.Default with { MaxPromptUtf8Bytes = 4 });

        harness.Send("""{"v":1,"id":"big","op":"generate","prompt":"aa\u20ac"}""");
        Assert.Equal("prompt_too_large", (string?)(await harness.NextAsync())["detail"]);

        harness.Send("""{"v":1,"id":"fits","op":"generate","prompt":"a\u20ac","system":"aa\u20ac"}""");
        Assert.Equal("system_too_large", (string?)(await harness.NextAsync())["detail"]);

        harness.Send("""{"v":1,"id":"ok","op":"generate","prompt":"a\u20ac","temperature":0.2,"topP":0.5,"topK":7}""");
        var generation = await harness.Engine.NextStartedAsync();
        Assert.Equal(new GenerationRequest("a\u20ac", null, 0.2f, 0.5f, 7), generation.Request);
        generation.Completion.SetResult(new EngineGenerationResult(HelperOutcome.Ok, "done"));

        var reply = await harness.NextAsync();
        Assert.Equal("ok", (string?)reply["id"]);
        Assert.Equal("done", (string?)reply["text"]);
        Assert.Equal(0, await harness.CloseAsync());
    }

    [Theory]
    [InlineData("""{"v":1,"id":"\ud800","op":"status"}""", null, "invalid_utf16")]
    [InlineData("""{"v":1,"id":"op","op":"\ud800"}""", "op", "invalid_utf16")]
    [InlineData("""{"v":1,"id":"prompt","op":"generate","prompt":"\ud800"}""", "prompt", "invalid_utf16")]
    [InlineData("""{"v":1,"id":"system","op":"generate","prompt":"x","system":"\ud800"}""", "system", "invalid_utf16")]
    [InlineData("""{"v":1,"id":"budget","op":"generate","prompt":"x","maxTokens":1}""", "budget", "unsupported_field")]
    public void MalformedTextAndUnsupportedFields_ReturnCorrelatedValidationErrors(string line, string? id, string detail)
    {
        var parsed = HelperProtocol.Parse(line, HelperLimits.Default);

        Assert.Equal(id, parsed.Id);
        Assert.Equal(("invalid_request", detail), parsed.Error);
        Assert.Null(parsed.Generation);
    }

    [Fact]
    public async Task OversizedLine_IsReportedOnce_AndFollowingRequestStillParses()
    {
        var harness = await HelperHarness.StartPastHelloAsync(limits: HelperLimits.Default with { MaxRequestChars = 64 });

        harness.Input.Write(new string('x', 50));
        harness.Input.Write(new string('y', 50) + "\n" + """{"v":1,"id":"after","op":"status"}""" + "\r\n");

        var tooLarge = await harness.NextAsync();
        Assert.Null((string?)tooLarge["id"]);
        Assert.Equal("request_too_large", (string?)tooLarge["detail"]);
        var status = await harness.NextAsync();
        Assert.Equal("after", (string?)status["id"]);
        Assert.Equal("ok", (string?)status["outcome"]);
        Assert.Equal(0, await harness.CloseAsync());
    }

    [Fact]
    public async Task SecondGeneration_IsBusy_WhileStatusStillAnswers()
    {
        var harness = await HelperHarness.StartPastHelloAsync();

        harness.Send("""{"v":1,"id":"g1","op":"generate","prompt":"one"}""");
        var first = await harness.Engine.NextStartedAsync();

        harness.Send("""{"v":1,"id":"s","op":"status"}""");
        Assert.True((bool?)(await harness.NextAsync())["busy"]);
        harness.Send("""{"v":1,"id":"g2","op":"generate","prompt":"two"}""");
        var busy = await harness.NextAsync();
        Assert.Equal(("g2", "busy"), ((string?)busy["id"], (string?)busy["outcome"]));
        harness.Send("""{"v":1,"id":"g1","op":"generate","prompt":"again"}""");
        Assert.Equal("duplicate_in_flight_id", (string?)(await harness.NextAsync())["detail"]);

        first.Completion.SetResult(new EngineGenerationResult(HelperOutcome.Ok, "first"));
        var result = await harness.NextAsync();
        Assert.Equal(("g1", "ok", "first"), ((string?)result["id"], (string?)result["outcome"], (string?)result["text"]));
        await harness.Host.WhenGenerationSettledAsync().WaitAsync(HelperHarness.HangGuard);

        harness.Send("""{"v":1,"id":"g3","op":"generate","prompt":"three"}""");
        var third = await harness.Engine.NextStartedAsync();
        Assert.Equal("three", third.Request.Prompt);
        third.Completion.SetResult(new EngineGenerationResult(HelperOutcome.Ok, "third"));
        Assert.Equal("g3", (string?)(await harness.NextAsync())["id"]);
        Assert.Equal(0, await harness.CloseAsync());
    }

    [Fact]
    public async Task Deadline_ReportsUnsettledTimeout_AndHoldsGateUntilIgnoredWorkSettles()
    {
        var harness = await HelperHarness.StartPastHelloAsync();
        var timerScheduled = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Clock.TimerScheduled += due => timerScheduled.TrySetResult(due);

        harness.Send("""{"v":1,"id":"slow","op":"generate","prompt":"x","deadlineMs":1000}""");
        var slow = await harness.Engine.NextStartedAsync();
        Assert.Equal(TimeSpan.FromMilliseconds(1000), await timerScheduled.Task.WaitAsync(HelperHarness.HangGuard));

        harness.Clock.Advance(TimeSpan.FromMilliseconds(999));
        harness.Send("""{"v":1,"id":"s","op":"status"}""");
        Assert.Equal("s", (string?)(await harness.NextAsync())["id"]);
        Assert.False(slow.Token.IsCancellationRequested);

        harness.Clock.Advance(TimeSpan.FromMilliseconds(1));
        var timeout = await harness.NextAsync();
        Assert.Equal(("slow", "timeout"), ((string?)timeout["id"], (string?)timeout["outcome"]));
        Assert.True((bool?)timeout["cancellationRequested"]);
        Assert.False((bool?)timeout["settled"]);
        Assert.True(slow.Token.IsCancellationRequested);

        harness.Send("""{"v":1,"id":"early","op":"generate","prompt":"x"}""");
        Assert.Equal("busy", (string?)(await harness.NextAsync())["outcome"]);

        slow.Completion.SetResult(new EngineGenerationResult(HelperOutcome.Ok, "late"));
        await harness.Host.WhenGenerationSettledAsync().WaitAsync(HelperHarness.HangGuard);

        harness.Send("""{"v":1,"id":"next","op":"generate","prompt":"y"}""");
        var next = await harness.Engine.NextStartedAsync();
        next.Completion.SetResult(new EngineGenerationResult(HelperOutcome.Ok, "fresh"));
        var reply = await harness.NextAsync();
        Assert.Equal(("next", "fresh"), ((string?)reply["id"], (string?)reply["text"]));
        Assert.Equal(0, await harness.CloseAsync());
    }

    [Fact]
    public async Task Deadline_FiresWhileEngineDispatchBlocksSynchronously_AndGateWaitsForRelease()
    {
        var harness = await HelperHarness.StartPastHelloAsync();
        harness.Engine.BlockSynchronously = true;
        var timerScheduled = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Clock.TimerScheduled += due => timerScheduled.TrySetResult(due);

        harness.Send("""{"v":1,"id":"stuck","op":"generate","prompt":"x","deadlineMs":1000}""");
        var stuck = await harness.Engine.NextStartedAsync();
        Assert.Equal(TimeSpan.FromMilliseconds(1000), await timerScheduled.Task.WaitAsync(HelperHarness.HangGuard));

        harness.Clock.Advance(TimeSpan.FromMilliseconds(1000));
        var timeout = await harness.NextAsync();
        Assert.Equal(("stuck", "timeout"), ((string?)timeout["id"], (string?)timeout["outcome"]));
        Assert.False((bool?)timeout["settled"]);
        Assert.True(stuck.Token.IsCancellationRequested);

        harness.Send("""{"v":1,"id":"s","op":"status"}""");
        var status = await harness.NextAsync();
        Assert.Equal(("s", true), ((string?)status["id"], (bool?)status["busy"]));
        harness.Send("""{"v":1,"id":"other","op":"generate","prompt":"y"}""");
        var busy = await harness.NextAsync();
        Assert.Equal(("other", "busy"), ((string?)busy["id"], (string?)busy["outcome"]));
        Assert.Equal(1, harness.Engine.GenerateCalls);
        Assert.False(harness.Host.WhenGenerationSettledAsync().IsCompleted);

        stuck.Completion.SetResult(new EngineGenerationResult(HelperOutcome.Ok, "late"));
        stuck.Unblocked.Set();
        await harness.Host.WhenGenerationSettledAsync().WaitAsync(HelperHarness.HangGuard);

        harness.Engine.BlockSynchronously = false;
        harness.Send("""{"v":1,"id":"next","op":"generate","prompt":"z"}""");
        (await harness.Engine.NextStartedAsync()).Completion.SetResult(new EngineGenerationResult(HelperOutcome.Ok, "fresh"));
        var reply = await harness.NextAsync();
        Assert.Equal(("next", "fresh"), ((string?)reply["id"], (string?)reply["text"]));
        Assert.Equal(0, await harness.CloseAsync());
    }

    [Fact]
    public async Task EngineOutcomes_PassThrough_AndExceptionsReportOnlyHResult()
    {
        var harness = await HelperHarness.StartPastHelloAsync();

        harness.Send("""{"v":1,"id":"blocked","op":"generate","prompt":"x"}""");
        (await harness.Engine.NextStartedAsync()).Completion.SetResult(
            new EngineGenerationResult(HelperOutcome.PromptBlocked, HResult: unchecked((int)0x8A1F0202), Detail: "system_prompt"));
        var blocked = await harness.NextAsync();
        Assert.Equal(("prompt_blocked", "0x8A1F0202", "system_prompt"),
            ((string?)blocked["outcome"], (string?)blocked["hresult"], (string?)blocked["detail"]));
        Assert.Null(blocked["text"]);
        await harness.Host.WhenGenerationSettledAsync().WaitAsync(HelperHarness.HangGuard);

        harness.Send("""{"v":1,"id":"thrown","op":"generate","prompt":"x"}""");
        (await harness.Engine.NextStartedAsync()).Completion.SetException(
            new InvalidOperationException("rejected secret content") { HResult = unchecked((int)0x80004005) });
        var failed = await harness.NextAsync();
        Assert.Equal(("failed", "0x80004005", "engine_exception"),
            ((string?)failed["outcome"], (string?)failed["hresult"], (string?)failed["detail"]));
        Assert.DoesNotContain("secret", failed.ToJsonString());
        Assert.Equal(0, await harness.CloseAsync());
    }

    [Fact]
    public async Task InputClosed_CancelsCooperativeWork_AndReportsShuttingDown()
    {
        var harness = await HelperHarness.StartPastHelloAsync();
        harness.Engine.HonorCancellation = true;

        harness.Send("""{"v":1,"id":"g","op":"generate","prompt":"x"}""");
        await harness.Engine.NextStartedAsync();
        harness.Input.Complete();

        var reply = await harness.NextAsync();
        Assert.Equal(("g", "shutting_down"), ((string?)reply["id"], (string?)reply["outcome"]));
        Assert.Equal(0, await harness.Run.WaitAsync(HelperHarness.HangGuard));
    }

    [Fact]
    public async Task InputClosed_ExitsAfterBoundedDrain_WhenWorkIgnoresCancellation()
    {
        var harness = await HelperHarness.StartPastHelloAsync(
            limits: HelperLimits.Default with { ShutdownDrain = TimeSpan.FromMilliseconds(500) });
        var drainScheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.Send("""{"v":1,"id":"g","op":"generate","prompt":"x"}""");
        var stuck = await harness.Engine.NextStartedAsync();
        harness.Clock.TimerScheduled += due =>
        {
            if (due == TimeSpan.FromMilliseconds(500))
                drainScheduled.TrySetResult();
        };
        harness.Input.Complete();

        await drainScheduled.Task.WaitAsync(HelperHarness.HangGuard);
        await stuck.CancellationObserved.Task.WaitAsync(HelperHarness.HangGuard);
        Assert.False(harness.Run.IsCompleted);
        harness.Clock.Advance(TimeSpan.FromMilliseconds(500));

        Assert.Equal(0, await harness.Run.WaitAsync(HelperHarness.HangGuard));
        Assert.False(harness.Output.Lines.TryRead(out _));
    }

    [Fact]
    public async Task Deadline_PublishesTimeout_WhileCancellationCallbackBlocks_AndGateWaitsForIt()
    {
        var harness = await HelperHarness.StartPastHelloAsync();
        harness.Engine.BlockCancellationCallback = true;
        var timerScheduled = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Clock.TimerScheduled += due => timerScheduled.TrySetResult(due);

        harness.Send("""{"v":1,"id":"stuck","op":"generate","prompt":"x","deadlineMs":1000}""");
        var stuck = await harness.Engine.NextStartedAsync();
        Assert.Equal(TimeSpan.FromMilliseconds(1000), await timerScheduled.Task.WaitAsync(HelperHarness.HangGuard));

        harness.Clock.Advance(TimeSpan.FromMilliseconds(1000));
        var timeout = await harness.NextAsync();
        Assert.Equal(("stuck", "timeout"), ((string?)timeout["id"], (string?)timeout["outcome"]));
        Assert.False((bool?)timeout["settled"]);
        await stuck.CancellationCallbackEntered.Task.WaitAsync(HelperHarness.HangGuard);

        harness.Send("""{"v":1,"id":"other","op":"generate","prompt":"y"}""");
        var busy = await harness.NextAsync();
        Assert.Equal(("other", "busy"), ((string?)busy["id"], (string?)busy["outcome"]));
        stuck.Completion.SetResult(new EngineGenerationResult(HelperOutcome.Ok, "late"));
        harness.Send("""{"v":1,"id":"s","op":"status"}""");
        var status = await harness.NextAsync();
        Assert.Equal(("s", true), ((string?)status["id"], (bool?)status["busy"]));
        Assert.Equal(1, harness.Engine.GenerateCalls);

        stuck.CancellationCallbackReleased.Set();
        await harness.Host.WhenGenerationSettledAsync().WaitAsync(HelperHarness.HangGuard);

        harness.Engine.BlockCancellationCallback = false;
        harness.Send("""{"v":1,"id":"next","op":"generate","prompt":"z"}""");
        (await harness.Engine.NextStartedAsync()).Completion.SetResult(new EngineGenerationResult(HelperOutcome.Ok, "fresh"));
        var reply = await harness.NextAsync();
        Assert.Equal(("next", "fresh"), ((string?)reply["id"], (string?)reply["text"]));
        Assert.Equal(0, await harness.CloseAsync());
    }

    [Fact]
    public async Task InputClosed_DrainStaysBounded_WhileCancellationCallbackBlocks()
    {
        var harness = await HelperHarness.StartPastHelloAsync(
            limits: HelperLimits.Default with { ShutdownDrain = TimeSpan.FromMilliseconds(500) });
        harness.Engine.BlockCancellationCallback = true;
        var drainScheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.Send("""{"v":1,"id":"g","op":"generate","prompt":"x"}""");
        var stuck = await harness.Engine.NextStartedAsync();
        harness.Clock.TimerScheduled += due =>
        {
            if (due == TimeSpan.FromMilliseconds(500))
                drainScheduled.TrySetResult();
        };
        harness.Input.Complete();

        await drainScheduled.Task.WaitAsync(HelperHarness.HangGuard);
        await stuck.CancellationCallbackEntered.Task.WaitAsync(HelperHarness.HangGuard);
        Assert.False(harness.Run.IsCompleted);
        harness.Clock.Advance(TimeSpan.FromMilliseconds(500));

        Assert.Equal(0, await harness.Run.WaitAsync(HelperHarness.HangGuard));
        Assert.False(harness.Output.Lines.TryRead(out _));
        stuck.CancellationCallbackReleased.Set();
    }

    [Fact]
    public async Task ClosedOutput_StopsBeforeReadingRequests()
    {
        var harness = HelperHarness.Start(output: new ThrowingWriter());

        Assert.Equal(HelperHost.ExitOutputClosed, await harness.Run.WaitAsync(HelperHarness.HangGuard));
    }

    [Theory]
    [InlineData(null, null, 600_000, 1_800_000)]
    [InlineData("5000", "60000", 5_000, 60_000)]
    [InlineData("90000", "60000", 60_000, 60_000)]
    [InlineData("-1", "abc", 600_000, 1_800_000)]
    public void Limits_FromEnvironment_ClampDefaultToMax_AndIgnoreInvalidValues(
        string? defaultMs, string? maxMs, int expectedDefaultMs, int expectedMaxMs)
    {
        var values = new Dictionary<string, string?>
        {
            [HelperLimits.DefaultDeadlineEnv] = defaultMs,
            [HelperLimits.MaxDeadlineEnv] = maxMs,
        };

        var limits = HelperLimits.FromEnvironment(name => values.GetValueOrDefault(name));

        Assert.Equal(TimeSpan.FromMilliseconds(expectedDefaultMs), limits.DefaultDeadline);
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMaxMs), limits.MaxDeadline);
    }
}
