using System.Reflection;
using OpenClaw.Shared;
using OpenClaw.TestSupport;
using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests.Chat;

/// <summary>
/// Timing of the <c>sessions.viewers.set</c> declaration. Expected behavior mirrors the web Control UI
/// (openclaw/openclaw ui/src/lib/session-viewer-presence.test.ts at fe958cb7): declare changes once per
/// turn, clear when nothing is shown, retry failures at 30 s doubling to 5 minutes, and declare again
/// on a new connection. A window's activation declares nothing new for the chat it already shows; it
/// reports that chat as focused (<c>sessions.viewers.focused</c>) once, after the set, without retry.
/// </summary>
public sealed class ChatSessionViewersTests
{
    private const string StepTimeoutVariable = "OPENCLAW_TRAY_TEST_SESSION_VIEWERS_TIMEOUT_SECONDS";
    // Hang guard for a failure handled on the thread pool (the test thread has a synchronization context), which
    // a loaded runner can starve for seconds; it never gates behavior.
    private static readonly TimeSpan StepTimeout =
        int.TryParse(Environment.GetEnvironmentVariable(StepTimeoutVariable), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(30);
    private static readonly ViewedChat MainChat = new("agent:main:main", "main");
    private static readonly ViewedChat OtherChat = new("agent:main:other", "main");
    private static readonly ViewedChat ThirdChat = new("agent:main:third", "main");

    [Fact]
    public void OpeningSwitchingAndHidingTheChat_DeclaresEachChangeAndOneNotViewedUpdate()
    {
        using var harness = new Harness();

        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Viewers.Show(harness.Window, OtherChat);
        harness.Drain();
        harness.Viewers.Show(harness.Window, null);
        harness.Drain();
        harness.Viewers.Show(harness.Window, null);
        harness.Drain();

        Assert.Equal(new[] { "agent:main:main", "agent:main:other", "" }, harness.Wire.DeclaredKeys);
        var cleared = harness.Wire.Calls[^1];
        Assert.Empty(cleared.Declaration.SessionKeys);
        Assert.Null(cleared.Declaration.AgentId);
        Assert.All(harness.Wire.Calls, call => Assert.Equal(1, call.Epoch));
    }

    [Fact]
    public void ChangesInOneDispatcherTurn_AreDeclaredOnce()
    {
        using var harness = new Harness();

        harness.Viewers.Show(harness.Window, MainChat);
        harness.Viewers.Show(harness.Window, OtherChat);
        harness.Viewers.Show(harness.Window, null);
        harness.Viewers.Show(harness.Window, OtherChat);

        Assert.Equal(1, harness.PendingPosts);
        harness.Drain();
        Assert.Equal(new[] { "agent:main:other" }, harness.Wire.DeclaredKeys);
    }

    [Fact]
    public void SameChatAgain_OrHidingNothing_PostsNoSynchronization()
    {
        // The window reports its chat on every activation and render. Only a change costs a dispatcher turn:
        // the same chat again, or hiding an owner that shows nothing, posts nothing.
        using var harness = new Harness();
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();

        harness.Viewers.Show(harness.Window, MainChat);
        Assert.Equal(0, harness.PendingPosts);

        harness.Viewers.Show(harness.Window, null);
        harness.Drain();
        harness.Viewers.Show(harness.Window, null);
        harness.Viewers.Show(new object(), null);
        Assert.Equal(0, harness.PendingPosts);
        Assert.Equal(new[] { "agent:main:main", "" }, harness.Wire.DeclaredKeys);
    }

    [Fact]
    public void RestoreFromMinimized_DeclaresTheChatAgain_WhileTheSameChatAgainDeclaresNothing()
    {
        // The Gateway loads a chat's model when its key is added to the set, and ignores an unchanged
        // set, so showing the chat again after hiding it is declared; a window that keeps showing the same
        // chat reports it again and declares nothing (its activation is reported as a focus instead).
        using var harness = new Harness();
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        Assert.Single(harness.Wire.Calls);

        harness.Viewers.Show(harness.Window, null);
        harness.Drain();
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();

        Assert.Equal(new[] { "agent:main:main", "", "agent:main:main" }, harness.Wire.DeclaredKeys);
    }

    [Fact]
    public void GatewayWithoutTheMethod_NeverReceivesADeclarationOrARetry()
    {
        using var harness = new Harness();
        harness.Wire.Methods = ["sessions.subscribe", "chat.send"];

        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Viewers.Show(harness.Window, OtherChat);
        harness.Drain();
        harness.Viewers.Show(harness.Window, null);
        harness.Drain();
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Clock.Advance(TimeSpan.FromMinutes(10));
        harness.Drain();

        Assert.Empty(harness.Wire.Calls);
        Assert.Empty(harness.ScheduledRetries);
    }

    [Fact]
    public void UnknownMethodReply_StopsDeclarationsUntilTheNextConnection()
    {
        using var harness = new Harness();
        harness.Wire.Reply = _ => Task.FromException(new NotSupportedException("unknown method"));
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();

        harness.Viewers.Show(harness.Window, OtherChat);
        harness.Drain();
        harness.Clock.Advance(TimeSpan.FromMinutes(10));
        harness.Drain();
        Assert.Single(harness.Wire.Calls);
        Assert.Empty(harness.ScheduledRetries);

        harness.Wire.Reply = _ => Task.CompletedTask;
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();
        Assert.Equal(new[] { "agent:main:main", "agent:main:other" }, harness.Wire.DeclaredKeys);
        Assert.Equal(2, harness.Wire.Calls[^1].Epoch);
    }

    // The next tests run on the thread pool, where a late reply is handled inside SetException. The test
    // thread's synchronization context would queue that handling, and the test would assert before it.
    [Fact]
    public Task UnknownMethodReplyToARetiredRequest_StillStopsDeclarationsOnThatConnection() => Task.Run(() =>
    {
        using var harness = new Harness();
        var retired = new TaskCompletionSource();
        harness.Wire.Reply = _ => retired.Task;
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        var inFlight = new TaskCompletionSource();
        harness.Wire.Reply = _ => inFlight.Task;
        harness.Viewers.Show(harness.Window, OtherChat);
        harness.Drain();
        Assert.True(harness.Wire.Calls[0].Cancellation.IsCancellationRequested);

        retired.SetException(new NotSupportedException("unknown method"));
        harness.Wire.Reply = _ => Task.CompletedTask;
        harness.Viewers.Show(harness.Window, ThirdChat);
        harness.Drain();
        harness.Clock.Advance(TimeSpan.FromMinutes(10));
        harness.Drain();
        Assert.Equal(new[] { "agent:main:main", "agent:main:other" }, harness.Wire.DeclaredKeys);

        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();
        Assert.Equal(new[] { "agent:main:main", "agent:main:other", "agent:main:third" }, harness.Wire.DeclaredKeys);
        Assert.Equal(2, harness.Wire.Calls[^1].Epoch);
        inFlight.SetResult();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UnknownMethodReplyFromAnEarlierConnection_LeavesTheCurrentOneDeclared(bool anotherClient) => Task.Run(() =>
    {
        using var harness = new Harness();
        var late = new TaskCompletionSource();
        harness.Wire.Reply = _ => late.Task;
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        var current = harness.Wire;
        if (anotherClient)
        {
            // Another saved Gateway, whose connection has the same epoch number.
            var (client, wire) = ViewersGatewayProxy.Create();
            current = wire;
            harness.Viewers.SetClient(client);
            harness.Viewers.Show(harness.Window, MainChat);
        }
        else
        {
            harness.Wire.Reply = _ => Task.CompletedTask;
            harness.Wire.Reconnect(epoch: 2);
        }
        harness.Drain();

        late.SetException(new NotSupportedException("unknown method"));
        harness.Viewers.Show(harness.Window, OtherChat);
        harness.Drain();

        Assert.True(harness.Wire.Calls[0].Cancellation.IsCancellationRequested);
        Assert.Equal(new[] { "agent:main:main", "agent:main:other" }, current.DeclaredKeys.TakeLast(2));
        Assert.Equal(current.Epoch, current.Calls[^1].Epoch);
    });

    [Fact]
    public void RetiredRetryTimerFiringLate_DoesNotSendTheNewRetryEarly()
    {
        // A one-shot timer's callback can already be queued when the timer is disposed, so it may run once
        // after a newer retry was scheduled. That newer retry keeps its own time.
        var clock = new CallbackRecordingClock();
        var (client, wire) = ViewersGatewayProxy.Create();
        wire.Reply = _ => Task.FromException(new InvalidOperationException("UNAVAILABLE"));
        using var viewers = new ChatSessionViewers(NullLogger.Instance, null, clock, TimeSpan.FromSeconds(30));
        viewers.SetClient(client);
        viewers.Show(this, MainChat);
        viewers.Show(this, OtherChat);
        Assert.Equal(2, clock.Callbacks.Count);

        clock.Callbacks[0]();
        Assert.Equal(2, wire.Calls.Count);

        wire.Reply = _ => Task.CompletedTask;
        clock.Callbacks[1]();
        Assert.Equal(new[] { "agent:main:main", "agent:main:other", "agent:main:other" }, wire.DeclaredKeys);
    }

    [Fact]
    public void FailedDeclaration_RetriesTheSameSetWithWebUiBackoff_AndSuccessResetsIt()
    {
        using var harness = new Harness();
        harness.Wire.Reply = _ => Task.FromException(new InvalidOperationException("UNAVAILABLE"));
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();

        var expected = new[] { 30, 60, 120, 240, 300, 300 };
        foreach (var seconds in expected)
        {
            var calls = harness.Wire.Calls.Count;
            harness.Clock.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
            harness.Drain();
            Assert.Equal(calls, harness.Wire.Calls.Count);
            harness.Clock.Advance(TimeSpan.FromMilliseconds(1));
            harness.Drain();
            Assert.Equal(calls + 1, harness.Wire.Calls.Count);
        }
        Assert.Equal(expected.Concat([300]).Select(s => TimeSpan.FromSeconds(s)), harness.ScheduledRetries);
        Assert.All(harness.Wire.DeclaredKeys, keys => Assert.Equal("agent:main:main", keys));

        harness.Wire.Reply = _ => Task.CompletedTask;
        harness.Clock.Advance(TimeSpan.FromSeconds(300));
        harness.Drain();
        var retriesBeforeSuccess = harness.ScheduledRetries.Count;
        harness.Clock.Advance(TimeSpan.FromMinutes(10));
        harness.Drain();
        Assert.Equal(retriesBeforeSuccess, harness.ScheduledRetries.Count);

        harness.Wire.Reply = _ => Task.FromException(new InvalidOperationException("UNAVAILABLE"));
        harness.Viewers.Show(harness.Window, OtherChat);
        harness.Drain();
        Assert.Equal(TimeSpan.FromSeconds(30), harness.ScheduledRetries[^1]);
    }

    [Fact]
    public void ChangeDuringBackoff_DeclaresAtOnceAndRestartsTheBackoff()
    {
        using var harness = new Harness();
        harness.Wire.Reply = _ => Task.FromException(new InvalidOperationException("UNAVAILABLE"));
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Clock.Advance(TimeSpan.FromSeconds(30));
        harness.Drain();
        Assert.Equal(TimeSpan.FromSeconds(60), harness.ScheduledRetries[^1]);

        harness.Viewers.Show(harness.Window, OtherChat);
        harness.Drain();

        Assert.Equal(new[] { "agent:main:main", "agent:main:main", "agent:main:other" }, harness.Wire.DeclaredKeys);
        Assert.Equal(TimeSpan.FromSeconds(30), harness.ScheduledRetries[^1]);
    }

    [Fact]
    public void ConnectionEventDuringBackoff_LeavesTheFailedDeclarationToItsRetry()
    {
        // The client raises HandshakeSucceeded, then StatusChanged(Connected), for one connection. A dispatcher
        // turn can run between them; when its declaration fails before the next turn, that turn sends nothing.
        using var harness = new Harness();
        harness.Wire.Reply = _ => Task.FromException(new InvalidOperationException("UNAVAILABLE"));
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();

        harness.Wire.RaiseStatus(ConnectionStatus.Connected);
        harness.Drain();
        harness.Clock.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromMilliseconds(1));
        harness.Drain();
        Assert.Single(harness.Wire.Calls);

        harness.Clock.Advance(TimeSpan.FromMilliseconds(1));
        harness.Drain();
        Assert.Equal(new[] { "agent:main:main", "agent:main:main" }, harness.Wire.DeclaredKeys);
        Assert.Equal(new[] { TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60) }, harness.ScheduledRetries);
    }

    [Fact]
    public void NoChangeDuringBackoff_LeavesTheRetryAlone()
    {
        // An activation reports the chat already shown, and a surface that shows nothing reports none again:
        // neither is a change, so neither restarts the backoff nor sends before the retry.
        using var harness = new Harness();
        var companion = new object();
        harness.Wire.Reply = _ => Task.FromException(new InvalidOperationException("UNAVAILABLE"));
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();

        harness.Viewers.Show(harness.Window, MainChat);
        harness.Viewers.Show(companion, null);
        harness.Drain();
        harness.Clock.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromMilliseconds(1));
        harness.Drain();
        Assert.Single(harness.Wire.Calls);

        harness.Clock.Advance(TimeSpan.FromMilliseconds(1));
        harness.Drain();
        Assert.Equal(2, harness.Wire.Calls.Count);
        Assert.Equal(new[] { TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60) }, harness.ScheduledRetries);
    }

    [Fact]
    public void SameSetReportedWithOtherDetailsDuringBackoff_LeavesTheRetryAlone()
    {
        // The Workspace reports a requested chat with the selected agent, then the rendered chat with the chat's own
        // agent. A key with the agent: prefix declares the same set either way, so the failed set keeps its retry
        // time and its backoff.
        using var harness = new Harness();
        harness.Wire.Reply = _ => Task.FromException(new InvalidOperationException("UNAVAILABLE"));
        harness.Viewers.Show(harness.Window, new ViewedChat("agent:main:main"));
        harness.Drain();

        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Clock.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromMilliseconds(1));
        harness.Drain();
        Assert.Single(harness.Wire.Calls);

        harness.Clock.Advance(TimeSpan.FromMilliseconds(1));
        harness.Drain();
        Assert.Equal(2, harness.Wire.Calls.Count);
        Assert.Equal(new[] { TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60) }, harness.ScheduledRetries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetChangedWhileTheFailingOneIsInFlight_IsDeclaredAtOnce_AndTheOldRetryIsDropped(bool hide)
    {
        // The Gateway holds MainChat. OtherChat is in flight when the user opens a third chat (or hides the window),
        // and OtherChat fails before the next dispatcher turn. The newer set must not wait for OtherChat's retry:
        // meanwhile the Gateway would keep MainChat as viewed and not notify about it.
        using var harness = new Harness();
        var retryScheduled = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Clock.TimerScheduled += due => retryScheduled.TrySetResult(due);
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        var pending = new TaskCompletionSource();
        harness.Wire.Reply = _ => pending.Task;
        harness.Viewers.Show(harness.Window, OtherChat);
        harness.Drain();

        harness.Wire.Reply = _ => Task.CompletedTask;
        harness.Viewers.Show(harness.Window, hide ? null : ThirdChat);
        // The test thread has a synchronization context, so the failure is handled on the thread pool.
        pending.SetException(new InvalidOperationException("UNAVAILABLE"));
        Assert.Equal(TimeSpan.FromSeconds(30), await retryScheduled.Task.WaitAsync(StepTimeout));
        Assert.Equal(1, harness.PendingPosts);
        harness.Drain();

        Assert.Equal(new[] { "agent:main:main", "agent:main:other", hide ? "" : "agent:main:third" },
            harness.Wire.DeclaredKeys);
        harness.Clock.Advance(TimeSpan.FromMinutes(10));
        harness.Drain();
        Assert.Equal(3, harness.Wire.Calls.Count);
        Assert.Single(harness.ScheduledRetries);
    }

    [Fact]
    public void NewConnectionDuringBackoff_IsToldAtOnce()
    {
        using var harness = new Harness();
        harness.Wire.Reply = _ => Task.FromException(new InvalidOperationException("UNAVAILABLE"));
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();

        harness.Wire.Reply = _ => Task.CompletedTask;
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();
        Assert.Equal(new long[] { 1, 2 }, harness.Wire.Calls.Select(call => call.Epoch));

        harness.Clock.Advance(TimeSpan.FromMinutes(10));
        harness.Drain();
        Assert.Equal(2, harness.Wire.Calls.Count);
    }

    [Fact]
    public void NewerDeclaration_RetiresThePendingOne_AndIgnoresItsLateFailure()
    {
        using var harness = new Harness();
        var first = new TaskCompletionSource();
        harness.Wire.Reply = _ => first.Task;
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();

        harness.Wire.Reply = _ => Task.CompletedTask;
        harness.Viewers.Show(harness.Window, OtherChat);
        harness.Drain();
        Assert.True(harness.Wire.Calls[0].Cancellation.IsCancellationRequested);
        Assert.False(harness.Wire.Calls[1].Cancellation.IsCancellationRequested);

        first.SetException(new InvalidOperationException("late"));
        harness.Drain();
        harness.Clock.Advance(TimeSpan.FromMinutes(10));
        harness.Drain();

        Assert.Equal(new[] { "agent:main:main", "agent:main:other" }, harness.Wire.DeclaredKeys);
        Assert.Empty(harness.ScheduledRetries);
    }

    [Fact]
    public void RetiredRequestFinishingInsideItsCancellation_IsIgnored()
    {
        // Covers a retired request completing inline during Cancel(). The cross-thread case (a late
        // completion disposing the source before the retirer cancels it) is prevented by construction:
        // only the retirer disposes a retired attempt's source. No test pins that interleaving.
        using var harness = new Harness();
        harness.Wire.Reply = call =>
        {
            // A request that honors cancellation completes synchronously inside Cancel().
            var completion = new TaskCompletionSource();
            call.Cancellation.Register(() => completion.TrySetException(new OperationCanceledException()));
            return completion.Task;
        };
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Wire.Reply = _ => Task.CompletedTask;

        harness.Viewers.Show(harness.Window, OtherChat);
        var error = Record.Exception(harness.Drain);
        harness.Clock.Advance(TimeSpan.FromMinutes(10));
        harness.Drain();

        Assert.Null(error);
        Assert.Equal(new[] { "agent:main:main", "agent:main:other" }, harness.Wire.DeclaredKeys);
        Assert.True(harness.Wire.Calls[0].Cancellation.IsCancellationRequested);
        Assert.Empty(harness.ScheduledRetries);
    }

    [Fact]
    public void SameSetWhileItIsInFlight_IsNotSentAgain()
    {
        using var harness = new Harness();
        var pending = new TaskCompletionSource();
        harness.Wire.Reply = _ => pending.Task;
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();

        harness.Viewers.Show(harness.Window, OtherChat);
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();

        Assert.Single(harness.Wire.Calls);
        Assert.False(harness.Wire.Calls[0].Cancellation.IsCancellationRequested);
        pending.SetResult();
    }

    [Fact]
    public void NewConnection_IsToldAgain_WhileADroppedOneGetsNothing()
    {
        using var harness = new Harness();
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();

        harness.Wire.Disconnect();
        harness.Drain();
        Assert.Single(harness.Wire.Calls);

        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();
        Assert.Equal(new[] { "agent:main:main", "agent:main:main" }, harness.Wire.DeclaredKeys);
        Assert.Equal(2, harness.Wire.Calls[^1].Epoch);
    }

    [Fact]
    public void FreshConnectionWithNothingShown_SendsNothing()
    {
        using var harness = new Harness();
        harness.Drain();
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Viewers.Show(harness.Window, null);
        harness.Drain();
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();

        Assert.Empty(harness.Wire.Calls);
    }

    [Fact]
    public void SettingTheSameClientAgain_DeclaresNothingNew_AndKeepsTheShownChat()
    {
        using var harness = new Harness();
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();

        harness.Viewers.SetClient(harness.Client);
        harness.Drain();
        Assert.Single(harness.Wire.Calls);
        Assert.Equal(2, harness.Wire.Subscribers);

        // The same Gateway: the chat is still on screen, so its next connection is told again.
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();
        Assert.Equal(new[] { "agent:main:main", "agent:main:main" }, harness.Wire.DeclaredKeys);
    }

    [Fact]
    public void ReplacedClient_IsToldNoChatShownForTheOldOne_UntilShownAgain_AndTheOldClientIsReleased()
    {
        // A switch to another saved Gateway: the chat on screen was the previous Gateway's.
        using var harness = new Harness();
        harness.Viewers.Show(harness.Window, OtherChat);
        harness.Drain();
        var (replacement, replacementWire) = ViewersGatewayProxy.Create();

        harness.Viewers.SetClient(replacement);
        harness.Drain();
        harness.Wire.Reconnect(epoch: 7);
        harness.Drain();
        Assert.Empty(replacementWire.Calls);
        // The chat page shows the new Gateway's conversation and the window shows it again.
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();

        Assert.Single(harness.Wire.Calls);
        Assert.Equal(new[] { "agent:main:main" }, replacementWire.DeclaredKeys);
        Assert.Equal(0, harness.Wire.Subscribers);
        Assert.Equal(2, replacementWire.Subscribers);
    }

    [Fact]
    public void ShownChatsOfSeveralSurfaces_AreDeclaredTogether_WithTheAgentOfABareKey()
    {
        using var harness = new Harness();
        var companion = new object();

        harness.Viewers.Show(harness.Window, new ViewedChat("agent:main:main", "main"));
        harness.Viewers.Show(companion, new ViewedChat("global", "work"));
        harness.Drain();
        harness.Viewers.Show(companion, null);
        harness.Drain();

        var both = harness.Wire.Calls[0].Declaration;
        Assert.Equal(new[] { "agent:main:main", "global" }, both.SessionKeys);
        Assert.Equal("work", both.AgentId);
        Assert.Equal(new[] { "agent:main:main" }, harness.Wire.Calls[1].Declaration.SessionKeys);
        Assert.Null(harness.Wire.Calls[1].Declaration.AgentId);
    }

    [Fact]
    public void Dispose_CancelsPendingWork_AndStopsListening()
    {
        var harness = new Harness();
        var pending = new TaskCompletionSource();
        harness.Wire.Reply = _ => pending.Task;
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();

        harness.Dispose();
        harness.Viewers.Show(harness.Window, OtherChat);
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();
        pending.SetException(new InvalidOperationException("late"));
        harness.Clock.Advance(TimeSpan.FromMinutes(10));
        harness.Drain();

        Assert.Single(harness.Wire.Calls);
        Assert.True(harness.Wire.Calls[0].Cancellation.IsCancellationRequested);
        Assert.Equal(0, harness.Wire.Subscribers);
        Assert.Empty(harness.ScheduledRetries);
    }

    private static readonly string[] FocusMethods = [SessionViewerPresence.Method, SessionViewerFocus.Method];

    [Fact]
    public void ActivatedWindow_ReportsItsChatAsFocused_ThoughTheSetDidNotChange()
    {
        // The Gateway ignores an unchanged set, so the user's return to the chat is a report of its own.
        using var harness = new Harness();
        harness.Wire.Methods = FocusMethods;
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();

        harness.Viewers.Show(harness.Window, MainChat);
        harness.Viewers.Focus(harness.Window);
        harness.Viewers.Focus(harness.Window);
        Assert.Equal(1, harness.PendingPosts);
        harness.Drain();
        harness.Viewers.Focus(harness.Window);
        harness.Drain();
        harness.Wire.RaiseStatus(ConnectionStatus.Connected);
        harness.Drain();

        Assert.Equal(new[] { "agent:main:main" }, harness.Wire.DeclaredKeys);
        Assert.Equal(new[] { "agent:main:main", "agent:main:main" }, harness.Wire.FocusedKeys);
        Assert.All(harness.Wire.FocusCalls, call => Assert.Equal(1, call.Epoch));
    }

    [Fact]
    public void RestoredAndActivatedWindow_DeclaresItsChatBeforeReportingItFocused()
    {
        // The Gateway ignores a focused key that its connection does not show.
        using var harness = new Harness();
        harness.Wire.Methods = FocusMethods;
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Viewers.Show(harness.Window, null);
        harness.Drain();

        harness.Viewers.Show(harness.Window, MainChat);
        harness.Viewers.Focus(harness.Window);
        harness.Drain();

        Assert.Equal(
            new[] { "set agent:main:main", "set ", "set agent:main:main", "focused agent:main:main" }, harness.Wire.Sent);
    }

    [Fact]
    public void Focus_ReportsOnlyTheActivatedWindowsChat_AndNothingForAWindowShowingNone()
    {
        using var harness = new Harness();
        harness.Wire.Methods = FocusMethods;
        var bubble = new object();
        // As in the set, a key without the agent: prefix goes with its agent, and the bare main alias is the
        // hello-ok main session.
        harness.Viewers.Show(harness.Window, new ViewedChat("global", "work"));
        harness.Viewers.Show(bubble, new ViewedChat("main", "main"));
        harness.Drain();

        harness.Viewers.Focus(bubble);
        harness.Drain();
        harness.Viewers.Focus(harness.Window);
        harness.Drain();
        harness.Viewers.Focus(new object());
        Assert.Equal(0, harness.PendingPosts);
        harness.Viewers.Show(harness.Window, null);
        harness.Drain();
        harness.Viewers.Focus(harness.Window);
        Assert.Equal(0, harness.PendingPosts);

        Assert.Equal("work", harness.Wire.Calls[0].Declaration.AgentId);
        Assert.Equal(new[] { "agent:main:main", "global" }, harness.Wire.FocusedKeys);
        Assert.Equal(new string?[] { null, "work" }, harness.Wire.FocusCalls.Select(call => call.Declaration.AgentId));
    }

    [Fact]
    public void WindowHiddenInTheTurnItWasActivated_OrChatWithoutAUsableKey_ReportsNoFocus()
    {
        using var harness = new Harness();
        harness.Wire.Methods = FocusMethods;
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Viewers.Focus(harness.Window);
        harness.Viewers.Show(harness.Window, null);
        harness.Drain();

        // The Gateway rejects a key over the protocol's limit, so the set leaves it out too.
        harness.Viewers.Show(harness.Window, new ViewedChat(new string('k', SessionViewerPresence.MaxSessionKeyLength + 1)));
        harness.Viewers.Focus(harness.Window);
        harness.Drain();

        Assert.Empty(harness.Wire.FocusCalls);
    }

    [Fact]
    public void FocusWithoutAReadyConnection_IsNotReportedOnTheNextOne()
    {
        // A focus is a moment. The next connection is told the set again, which loads the shown chat's model.
        using var harness = new Harness();
        harness.Wire.Methods = FocusMethods;
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Wire.Disconnect();
        harness.Drain();

        harness.Viewers.Focus(harness.Window);
        harness.Drain();
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();

        Assert.Empty(harness.Wire.FocusCalls);
        Assert.Equal(new[] { "agent:main:main", "agent:main:main" }, harness.Wire.DeclaredKeys);
    }

    [Fact]
    public void GatewayWithoutTheFocusMethod_NeverReceivesAFocusReport()
    {
        // Gateways that only know sessions.viewers.set, upstream main included, do not advertise it.
        using var harness = new Harness();
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Viewers.Focus(harness.Window);
        harness.Drain();
        harness.Viewers.Focus(harness.Window);
        harness.Drain();

        Assert.Single(harness.Wire.Calls);
        Assert.Empty(harness.Wire.FocusCalls);
    }

    [Fact]
    public void FocusUnknownMethodReply_StopsFocusReportsUntilTheNextConnection_AndIsLoggedOnce()
    {
        var logger = new CapturingLogger();
        using var harness = new Harness(logger: logger);
        harness.Wire.Methods = FocusMethods;
        harness.Wire.FocusReply = _ => Task.FromException(new NotSupportedException("unknown method"));
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Viewers.Focus(harness.Window);
        harness.Drain();

        harness.Viewers.Focus(harness.Window);
        harness.Drain();
        Assert.Single(harness.Wire.FocusCalls);
        // Declarations go on.
        harness.Viewers.Show(harness.Window, OtherChat);
        harness.Drain();
        Assert.Equal(2, harness.Wire.Calls.Count);

        harness.Wire.FocusReply = _ => Task.CompletedTask;
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();
        harness.Viewers.Focus(harness.Window);
        harness.Drain();
        Assert.Equal(new long[] { 1, 2 }, harness.Wire.FocusCalls.Select(call => call.Epoch));
        var line = Assert.Single(logger.Infos);
        Assert.Contains(SessionViewerFocus.Method, line, StringComparison.Ordinal);
        Assert.Empty(logger.Debugs);
    }

    [Fact]
    public async Task UnknownMethodRepliesToTwoFocusReports_AreLoggedOnce()
    {
        var logger = new CapturingLogger();
        using var harness = new Harness(logger: logger);
        harness.Wire.Methods = FocusMethods;
        var replies = new List<TaskCompletionSource>();
        harness.Wire.FocusReply = _ =>
        {
            var reply = new TaskCompletionSource();
            replies.Add(reply);
            return reply.Task;
        };
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Viewers.Focus(harness.Window);
        harness.Drain();
        harness.Viewers.Focus(harness.Window);
        harness.Drain();

        await CompleteOffTheTestThread(() =>
        {
            foreach (var reply in replies)
                reply.SetException(new NotSupportedException("unknown method"));
        });

        Assert.Equal(2, harness.Wire.FocusCalls.Count);
        Assert.Single(logger.Infos);
    }

    [Fact]
    public async Task LateUnknownMethodReplyToAFocusFromAnOldConnection_DoesNotStopTheNewOne()
    {
        using var harness = new Harness();
        harness.Wire.Methods = FocusMethods;
        var firstConnection = new TaskCompletionSource();
        harness.Wire.FocusReply = call => call.Epoch == 1 ? firstConnection.Task : Task.CompletedTask;
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Viewers.Focus(harness.Window);
        harness.Drain();
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();

        await CompleteOffTheTestThread(() => firstConnection.SetException(new NotSupportedException("unknown method")));
        harness.Viewers.Focus(harness.Window);
        harness.Drain();

        Assert.Equal(new long[] { 1, 2 }, harness.Wire.FocusCalls.Select(call => call.Epoch));
    }

    [Fact]
    public async Task LateUnknownMethodReplyToAFocusFromAReplacedClient_DoesNotStopTheNewClient()
    {
        // Each client numbers its connections from the start, so the old client's reply carries the new epoch.
        using var harness = new Harness();
        harness.Wire.Methods = FocusMethods;
        var oldReply = new TaskCompletionSource();
        harness.Wire.FocusReply = _ => oldReply.Task;
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Viewers.Focus(harness.Window);
        harness.Drain();
        var (replacement, replacementWire) = ViewersGatewayProxy.Create();
        replacementWire.Methods = FocusMethods;
        harness.Viewers.SetClient(replacement);
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();

        await CompleteOffTheTestThread(() => oldReply.SetException(new NotSupportedException("unknown method")));
        harness.Viewers.Focus(harness.Window);
        harness.Drain();

        var focus = Assert.Single(replacementWire.FocusCalls);
        Assert.Equal(harness.Wire.FocusCalls[0].Epoch, focus.Epoch);
    }

    [Fact]
    public void FailedFocusReport_IsLoggedWithoutTheKeys_AndNotRetried()
    {
        var logger = new CapturingLogger();
        using var harness = new Harness(logger: logger);
        harness.Wire.Methods = FocusMethods;
        harness.Wire.FocusReply = _ => Task.FromException(new InvalidOperationException("UNAVAILABLE"));
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Viewers.Focus(harness.Window);
        harness.Drain();
        harness.Clock.Advance(TimeSpan.FromMinutes(10));
        harness.Wire.RaiseStatus(ConnectionStatus.Connected);
        harness.Drain();

        Assert.Single(harness.Wire.FocusCalls);
        Assert.Empty(harness.ScheduledRetries);
        var line = Assert.Single(logger.Debugs);
        Assert.Contains(nameof(InvalidOperationException), line, StringComparison.Ordinal);
        Assert.DoesNotContain("agent:main", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ClientSwitchAndDispose_EndTheFocusReportsOnTheirWay()
    {
        using var harness = new Harness();
        harness.Wire.Methods = FocusMethods;
        harness.Wire.FocusReply = _ => new TaskCompletionSource().Task;
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Viewers.Focus(harness.Window);
        harness.Drain();
        var (replacement, replacementWire) = ViewersGatewayProxy.Create();
        replacementWire.Methods = FocusMethods;
        replacementWire.FocusReply = _ => new TaskCompletionSource().Task;

        harness.Viewers.SetClient(replacement);
        Assert.True(harness.Wire.FocusCalls[0].Cancellation.IsCancellationRequested);
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Viewers.Focus(harness.Window);
        harness.Drain();
        Assert.False(replacementWire.FocusCalls[0].Cancellation.IsCancellationRequested);

        harness.Dispose();
        Assert.True(replacementWire.FocusCalls[0].Cancellation.IsCancellationRequested);
        harness.Viewers.Focus(harness.Window);
        Assert.Equal(0, harness.PendingPosts);
    }

    [Fact]
    public async Task FocusReportEndedByAClientSwitch_EndsWithoutALogLine()
    {
        var logger = new CapturingLogger();
        using var harness = new Harness(logger: logger);
        harness.Wire.Methods = FocusMethods;
        harness.Wire.FocusReply = call =>
        {
            // The client ends a cancelled request as not sent, or as unknown once its frame was being written.
            var reply = new TaskCompletionSource();
            call.Cancellation.Register(() => reply.TrySetException(
                new GatewayRequestNotSentException($"{SessionViewerFocus.Method} was cancelled before it could be sent.")));
            return reply.Task;
        };
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Viewers.Focus(harness.Window);
        harness.Drain();

        await CompleteOffTheTestThread(() => harness.Viewers.SetClient(null));

        Assert.True(harness.Wire.FocusCalls[0].Cancellation.IsCancellationRequested);
        Assert.Empty(logger.Debugs);
        Assert.Empty(logger.Infos);
    }

    // Completes a pending reply on a thread-pool thread, where the report's continuation runs inline before this
    // returns. On the test thread, the test framework's synchronization context makes .NET queue that continuation
    // instead, so the assertions would race it.
    private static Task CompleteOffTheTestThread(Action complete) => Task.Run(complete);

    [Theory]
    [InlineData(null, 30_000)]
    [InlineData("", 30_000)]
    [InlineData("soon", 30_000)]
    [InlineData("5000", 5_000)]
    [InlineData("10", 1_000)]
    [InlineData("-5", 1_000)]
    [InlineData("999999999", 300_000)]
    public void RetryDelaySetting_IsMillisecondsBetweenOneSecondAndFiveMinutes(string? value, int expectedMs) =>
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), ChatSessionViewers.ParseRetryDelay(value));

    [Fact]
    public void FirstRetryDelay_IsTheOneTheOwnerIsGiven()
    {
        // The harness passes the web UI's 30 s, so OPENCLAW_SESSION_VIEWERS_RETRY_MS set where the tests run
        // cannot change the other tests' backoff.
        using var harness = new Harness(initialRetryDelay: TimeSpan.FromSeconds(5));
        harness.Wire.Reply = _ => Task.FromException(new InvalidOperationException("UNAVAILABLE"));
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Clock.Advance(TimeSpan.FromSeconds(5));
        harness.Drain();

        Assert.Equal(2, harness.Wire.Calls.Count);
        Assert.Equal(new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10) }, harness.ScheduledRetries);
    }

    private sealed class Harness : IDisposable
    {
        private readonly Queue<Action> _posted = new();

        // gateway-retry.ts GATEWAY_RETRY_INITIAL_DELAY_MS, passed explicitly so the environment cannot change it.
        public Harness(TimeSpan? initialRetryDelay = null, IOpenClawLogger? logger = null)
        {
            Clock.TimerScheduled += ScheduledRetries.Add;
            (Client, Wire) = ViewersGatewayProxy.Create();
            Viewers = new ChatSessionViewers(logger ?? NullLogger.Instance, _posted.Enqueue, Clock,
                initialRetryDelay ?? TimeSpan.FromSeconds(30));
            Viewers.SetClient(Client);
        }

        public object Window { get; } = new();
        public ManualTimeProvider Clock { get; } = new();
        public List<TimeSpan> ScheduledRetries { get; } = [];
        public IOperatorGatewayClient Client { get; }
        public ViewersGatewayProxy Wire { get; }
        public ChatSessionViewers Viewers { get; }
        public int PendingPosts => _posted.Count;

        /// <summary>Runs the dispatcher turns queued so far and any they queue.</summary>
        public void Drain()
        {
            while (_posted.TryDequeue(out var action))
                action();
        }

        public void Dispose() => Viewers.Dispose();
    }

    private sealed class CapturingLogger : IOpenClawLogger
    {
        public List<string> Infos { get; } = [];
        public List<string> Debugs { get; } = [];
        public void Info(string message) => Infos.Add(message);
        public void Debug(string message) => Debugs.Add(message);
        public void Warn(string message) { }
        public void Error(string message, Exception? ex = null) { }
    }

    /// <summary>A clock whose timer callbacks the test can run by hand, also after their timer was disposed.</summary>
    private sealed class CallbackRecordingClock : TimeProvider
    {
        private readonly ManualTimeProvider _timers = new();

        public List<Action> Callbacks { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Callbacks.Add(() => callback(state));
            return _timers.CreateTimer(callback, state, dueTime, period);
        }
    }
}

public sealed record ViewersCall(SessionViewerDeclaration Declaration, long Epoch, CancellationToken Cancellation);

/// <summary>Operator client double: records declarations and raises connection events; owns no viewer policy.</summary>
public class ViewersGatewayProxy : DispatchProxy
{
    private IOperatorGatewayClient _client = null!;
    private EventHandler<ConnectionStatus>? _status;
    private EventHandler? _handshake;

    public bool Connected { get; set; } = true;
    public long Epoch { get; set; } = 1;
    public IReadOnlyList<string> Methods { get; set; } = [SessionViewerPresence.Method];
    public Func<ViewersCall, Task> Reply { get; set; } = _ => Task.CompletedTask;
    public List<ViewersCall> Calls { get; } = [];
    public IEnumerable<string> DeclaredKeys => Calls.Select(call => string.Join(",", call.Declaration.SessionKeys));
    public Func<ViewersCall, Task> FocusReply { get; set; } = _ => Task.CompletedTask;
    /// <summary><c>sessions.viewers.focused</c> reports; <see cref="Sent"/> orders them with the declarations.</summary>
    public List<ViewersCall> FocusCalls { get; } = [];
    public IEnumerable<string> FocusedKeys => FocusCalls.Select(call => string.Join(",", call.Declaration.SessionKeys));
    public List<string> Sent { get; } = [];
    public int Subscribers => (_status?.GetInvocationList().Length ?? 0) + (_handshake?.GetInvocationList().Length ?? 0);

    public static (IOperatorGatewayClient Client, ViewersGatewayProxy Wire) Create()
    {
        var client = DispatchProxy.Create<IOperatorGatewayClient, ViewersGatewayProxy>();
        var proxy = (ViewersGatewayProxy)(object)client;
        proxy._client = client;
        return (client, proxy);
    }

    public void Disconnect()
    {
        Connected = false;
        _status?.Invoke(_client, ConnectionStatus.Disconnected);
    }

    public void RaiseStatus(ConnectionStatus status) => _status?.Invoke(_client, status);

    public void Reconnect(long epoch)
    {
        Epoch = epoch;
        Connected = true;
        _handshake?.Invoke(_client, EventArgs.Empty);
        _status?.Invoke(_client, ConnectionStatus.Connected);
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method!.Name)
        {
            case "get_IsConnectedToGateway": return Connected;
            case "get_SessionMutationConnectionEpoch": return Connected ? (long?)Epoch : null;
            case "get_AdvertisedServerMethods": return Methods;
            case "get_MainSessionKey": return "agent:main:main";
            case "add_StatusChanged": _status += (EventHandler<ConnectionStatus>)args![0]!; return null;
            case "remove_StatusChanged": _status -= (EventHandler<ConnectionStatus>)args![0]!; return null;
            case "add_HandshakeSucceeded": _handshake += (EventHandler)args![0]!; return null;
            case "remove_HandshakeSucceeded": _handshake -= (EventHandler)args![0]!; return null;
            case "DeclareSessionViewersAsync":
                var call = new ViewersCall((SessionViewerDeclaration)args![0]!, (long)args[1]!, (CancellationToken)args[2]!);
                Calls.Add(call);
                Sent.Add($"set {string.Join(",", call.Declaration.SessionKeys)}");
                return Reply(call);
            case "ReportSessionViewersFocusedAsync":
                var focus = new ViewersCall((SessionViewerDeclaration)args![0]!, (long)args[1]!, (CancellationToken)args[2]!);
                FocusCalls.Add(focus);
                Sent.Add($"focused {string.Join(",", focus.Declaration.SessionKeys)}");
                return FocusReply(focus);
            default: throw new NotSupportedException(method.Name);
        }
    }
}
