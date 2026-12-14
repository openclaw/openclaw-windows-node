using System.Reflection;
using System.Runtime.CompilerServices;
using OpenClaw.Shared;
using OpenClaw.TestSupport;
using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests.Chat;

/// <summary>
/// Timing of the <c>sessions.newChat.shown</c> report. Expected behavior mirrors the web Control UI
/// (openclaw/openclaw ui/src/pages/new-session/new-chat-preload.test.ts): report a shown new chat once while
/// it stays the same, again when its agent or model changes, again when it is shown after being hidden and
/// on a new connection; nothing while hidden or disconnected, nothing to a Gateway that does not advertise
/// the method, and no retry after a failure. A report still on its way is withdrawn as soon as its new chat
/// is hidden or replaced, before the next dispatcher turn. Activating its window reports it again (the user
/// returned to it), and a new chat on the Gateway's default agent names the default of the connection's hello-ok.
/// </summary>
public sealed class ChatNewChatSignalTests
{
    private static readonly NewChatTarget Main = NewChatTarget.Create("main")!;
    private static readonly NewChatTarget MainOnQwen = NewChatTarget.Create("main", "llama-cpp/qwen3")!;
    private static readonly NewChatTarget WorkOnQwen = NewChatTarget.Create("work", "llama-cpp/qwen3")!;

    [Fact]
    public void ShownNewChat_IsReportedOnceWhileItStaysTheSame()
    {
        using var harness = new Harness();

        harness.Signal.Show(harness.Window, MainOnQwen);
        harness.Drain();
        harness.Signal.Show(harness.Window, MainOnQwen);
        Assert.Equal(0, harness.PendingPosts);
        // A status event on the same connection synchronizes again without reporting again.
        harness.Wire.RaiseStatus(ConnectionStatus.Connected);
        harness.Drain();

        Assert.Equal(new[] { MainOnQwen }, harness.Wire.Targets);
        Assert.Equal(1, harness.Wire.Calls[0].Epoch);
    }

    [Fact]
    public void PickingAModelOrAnotherAgent_ReportsAgain()
    {
        using var harness = new Harness();

        harness.Signal.Show(harness.Window, Main);
        harness.Drain();
        harness.Signal.Show(harness.Window, MainOnQwen);
        harness.Drain();
        harness.Signal.Show(harness.Window, WorkOnQwen);
        harness.Drain();

        Assert.Equal(new[] { Main, MainOnQwen, WorkOnQwen }, harness.Wire.Targets);
    }

    [Fact]
    public void ActivatedWindow_ReportsItsNewChatAgain_OnTheSameConnection()
    {
        // The user returned to the new chat: the Gateway loads its model again if it was unloaded meanwhile.
        using var harness = new Harness();
        harness.Signal.Show(harness.Window, MainOnQwen);
        harness.Drain();

        harness.Signal.Focus(harness.Window);
        harness.Signal.Focus(harness.Window);
        Assert.Equal(1, harness.PendingPosts);
        harness.Drain();
        harness.Wire.RaiseStatus(ConnectionStatus.Connected);
        harness.Drain();

        Assert.Equal(new[] { MainOnQwen, MainOnQwen }, harness.Wire.Targets);
    }

    [Fact]
    public void ActivatedWindowWithoutANewChat_ReportsNothing()
    {
        using var harness = new Harness();
        // The new client's first synchronization; the activation below must not queue another.
        harness.Drain();

        harness.Signal.Focus(harness.Window);
        Assert.Equal(0, harness.PendingPosts);
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();
        harness.Signal.Show(harness.Window, null);
        harness.Drain();

        harness.Signal.Focus(harness.Window);

        Assert.Equal(0, harness.PendingPosts);
        Assert.Equal(new[] { Main }, harness.Wire.Targets);
    }

    [Fact]
    public void ChangesInOneDispatcherTurn_AreReportedOnce()
    {
        using var harness = new Harness();

        harness.Signal.Show(harness.Window, Main);
        harness.Signal.Show(harness.Window, MainOnQwen);

        Assert.Equal(1, harness.PendingPosts);
        harness.Drain();
        Assert.Equal(new[] { MainOnQwen }, harness.Wire.Targets);
    }

    [Fact]
    public void HiddenNewChat_SendsNothing_AndIsReportedAgainWhenShownAgain()
    {
        using var harness = new Harness();
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        harness.Signal.Show(harness.Window, null);
        harness.Drain();
        harness.Signal.Show(harness.Window, null);
        Assert.Equal(0, harness.PendingPosts);
        Assert.Single(harness.Wire.Calls);

        harness.Signal.Show(harness.Window, Main);
        harness.Drain();
        Assert.Equal(new[] { Main, Main }, harness.Wire.Targets);
    }

    // A Gateway that accepted a report may queue its model load behind another; it starts unless told the page is gone.
    [Theory]
    [InlineData(true, true, 1)]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    public void HiddenNewChat_IsWithdrawnOnce_OnlyAfterTheGatewayAcceptedItsReport(bool advertised, bool accepted, int withdrawals)
    {
        using var harness = new Harness();
        if (!advertised) harness.Wire.Methods = [SessionViewerPresence.Method];
        if (!accepted) harness.Wire.Reply = _ => new TaskCompletionSource().Task;
        harness.Signal.Show(harness.Window, MainOnQwen);
        harness.Drain();

        harness.Signal.Show(harness.Window, null);
        harness.Drain();
        harness.Signal.Show(harness.Window, null);
        harness.Wire.RaiseStatus(ConnectionStatus.Connected);
        harness.Drain();

        Assert.Equal(withdrawals, harness.Wire.Hidden.Count);
        Assert.All(harness.Wire.Hidden, call => Assert.Equal((MainOnQwen, 1L), (call.Target, call.Epoch)));
    }

    // A report can wait behind another frame on the socket and be written before the next dispatcher turn.
    [Fact]
    public void ReportOnItsWay_IsWithdrawnBeforeTheNextTurn_WhenItsNewChatIsHidden()
    {
        using var harness = new Harness();
        harness.Wire.Reply = _ => new TaskCompletionSource().Task;
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        harness.Signal.Show(harness.Window, null);
        Assert.True(harness.Wire.Calls[0].Cancellation.IsCancellationRequested);
        harness.Drain();

        Assert.Single(harness.Wire.Calls);
    }

    [Fact]
    public void ReportOnItsWay_IsWithdrawnBeforeTheNextTurn_WhenAnotherNewChatReplacesIt()
    {
        using var harness = new Harness();
        harness.Wire.Reply = _ => new TaskCompletionSource().Task;
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        harness.Signal.Show(harness.Window, WorkOnQwen);
        Assert.True(harness.Wire.Calls[0].Cancellation.IsCancellationRequested);
        harness.Drain();

        Assert.Equal(new[] { Main, WorkOnQwen }, harness.Wire.Targets);
        Assert.False(harness.Wire.Calls[1].Cancellation.IsCancellationRequested);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SameNewChatShownAgainInTheTurnItsReportWasWithdrawn_IsReportedAgain(bool hiddenBetween)
    {
        // The withdrawn report may never have been sent.
        using var harness = new Harness();
        harness.Wire.Reply = _ => new TaskCompletionSource().Task;
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        harness.Signal.Show(harness.Window, hiddenBetween ? null : MainOnQwen);
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        Assert.Equal(new[] { Main, Main }, harness.Wire.Targets);
        Assert.True(harness.Wire.Calls[0].Cancellation.IsCancellationRequested);
        Assert.False(harness.Wire.Calls[1].Cancellation.IsCancellationRequested);
    }

    [Fact]
    public void SameNewChatShownAgainInOneTurn_AfterItsReportEnded_IsNotReportedAgain()
    {
        // As in the web page, a change that is undone before the next turn sends nothing.
        using var harness = new Harness();
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        harness.Signal.Show(harness.Window, MainOnQwen);
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        Assert.Equal(new[] { Main }, harness.Wire.Targets);
    }

    [Fact]
    public void ClientSwitch_WithdrawsTheReportsStillOnTheirWayToTheOldClient()
    {
        using var harness = new Harness();
        harness.Wire.Reply = _ => new TaskCompletionSource().Task;
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();
        var (replacement, _) = NewChatGatewayProxy.Create();

        harness.Signal.SetClient(replacement);

        Assert.True(harness.Wire.Calls[0].Cancellation.IsCancellationRequested);
    }

    [Fact]
    public void NewConnection_WithdrawsTheReportStillOnItsWayOnThePreviousOne()
    {
        using var harness = new Harness();
        harness.Wire.Reply = _ => new TaskCompletionSource().Task;
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();

        Assert.Equal(new long[] { 1, 2 }, harness.Wire.Calls.Select(call => call.Epoch));
        Assert.True(harness.Wire.Calls[0].Cancellation.IsCancellationRequested);
        Assert.False(harness.Wire.Calls[1].Cancellation.IsCancellationRequested);
    }

    [Fact]
    public async Task ReportThatEndsAfterTheNextConnectionsReport_LeavesThatOneToBeWithdrawn()
    {
        using var harness = new Harness();
        var replies = new List<TaskCompletionSource>();
        harness.Wire.Reply = _ =>
        {
            var reply = new TaskCompletionSource();
            replies.Add(reply);
            return reply.Task;
        };
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();

        // The first connection's report ends only after the second connection's report replaced it.
        await CompleteOffTheTestThread(() => replies[0].SetResult());
        harness.Signal.Show(harness.Window, null);

        Assert.True(harness.Wire.Calls[1].Cancellation.IsCancellationRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithdrawnReport_EndsWithoutALogLine(bool writeStarted)
    {
        var logger = new CapturingLogger();
        using var harness = new Harness(logger);
        harness.Wire.Reply = call =>
        {
            // The client ends a withdrawn report as not sent, or as unknown once its frame was being written.
            var reply = new TaskCompletionSource();
            Exception ending = writeStarted
                ? new GatewayRequestOutcomeUnknownException(NewChatShown.Method, GatewayRequestOutcomeUnknownReason.Cancelled)
                : new GatewayRequestNotSentException($"{NewChatShown.Method} was cancelled before it could be sent.");
            call.Cancellation.Register(() => reply.TrySetException(ending));
            return reply.Task;
        };
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        await CompleteOffTheTestThread(() => harness.Signal.Show(harness.Window, null));

        Assert.True(harness.Wire.Calls[0].Cancellation.IsCancellationRequested);
        Assert.Empty(logger.Debugs);
        Assert.Empty(logger.Infos);
    }

    [Fact]
    public void NewConnection_IsToldAgain_WhileADroppedOneGetsNothing()
    {
        using var harness = new Harness();
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        harness.Wire.Disconnect();
        harness.Drain();
        harness.Signal.Show(harness.Window, MainOnQwen);
        harness.Drain();
        Assert.Single(harness.Wire.Calls);

        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();
        Assert.Equal(new[] { Main, MainOnQwen }, harness.Wire.Targets);
        Assert.Equal(2, harness.Wire.Calls[^1].Epoch);
    }

    [Fact]
    public void NewConnection_IsToldAgain_EvenWhenNoTurnSawTheDrop()
    {
        // Connection events coalesce into one dispatcher turn, so the first turn can already see the new one.
        using var harness = new Harness();
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();

        Assert.Equal(new[] { Main, Main }, harness.Wire.Targets);
        Assert.Equal(new long[] { 1, 2 }, harness.Wire.Calls.Select(call => call.Epoch));
    }

    [Fact]
    public void SettingTheSameClientAgain_ReportsNothingNew_AndKeepsTheShownNewChat()
    {
        using var harness = new Harness();
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        harness.Signal.SetClient(harness.Client);
        harness.Drain();
        Assert.Single(harness.Wire.Calls);
        Assert.Equal(2, harness.Wire.Subscribers);

        // The same Gateway: the new chat is still on screen, so its next connection hears about it.
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();
        Assert.Equal(new[] { Main, Main }, harness.Wire.Targets);
    }

    [Fact]
    public void NewChatOnTheGatewaysDefaultAgent_IsReportedWithTheConnectionsDefault_Once()
    {
        using var harness = new Harness();
        harness.Wire.DefaultAgentId = "main";

        harness.Signal.Show(harness.Window, NewChatTarget.ForGatewayDefaultAgent("llama-cpp/qwen3"));
        harness.Drain();
        // The same chat on the same connection, also once the page names the agent the Gateway gave it.
        harness.Wire.RaiseStatus(ConnectionStatus.Connected);
        harness.Drain();
        harness.Signal.Show(harness.Window, MainOnQwen);
        harness.Drain();

        Assert.Equal(new[] { MainOnQwen }, harness.Wire.Targets);
    }

    [Fact]
    public void NewChatOnTheGatewaysDefaultAgent_IsNotReported_UntilAConnectionNamesTheDefault()
    {
        // A Gateway that requires each new chat to name its agent (selectionRequired) gives no default to report.
        using var harness = new Harness();
        harness.Wire.DefaultAgentId = null;

        harness.Signal.Show(harness.Window, NewChatTarget.ForGatewayDefaultAgent("llama-cpp/qwen3"));
        harness.Drain();
        Assert.Empty(harness.Wire.Calls);

        harness.Wire.DefaultAgentId = "work";
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();
        Assert.Equal(new[] { WorkOnQwen }, harness.Wire.Targets);
        Assert.Equal(2, harness.Wire.Calls[0].Epoch);
    }

    [Fact]
    public void GatewayWithoutTheMethod_NeverReceivesAReport()
    {
        // Gateways before 2026.12, upstream main included, advertise sessions.viewers.set but not this method.
        using var harness = new Harness();
        harness.Wire.Methods = [SessionViewerPresence.Method, "chat.send"];

        harness.Signal.Show(harness.Window, Main);
        harness.Drain();
        harness.Signal.Show(harness.Window, MainOnQwen);
        harness.Drain();
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();

        Assert.Empty(harness.Wire.Calls);
    }

    [Fact]
    public void FailedReport_IsLoggedWithoutTheModel_AndNotRetried_UntilTheNewChatChanges()
    {
        var logger = new CapturingLogger();
        using var harness = new Harness(logger);
        harness.Wire.Reply = _ => Task.FromException(new InvalidOperationException("UNAVAILABLE"));
        harness.Signal.Show(harness.Window, MainOnQwen);
        harness.Drain();
        harness.Wire.RaiseStatus(ConnectionStatus.Connected);
        harness.Drain();
        Assert.Single(harness.Wire.Calls);
        var line = Assert.Single(logger.Debugs);
        Assert.Contains(nameof(InvalidOperationException), line, StringComparison.Ordinal);
        Assert.DoesNotContain("qwen3", line, StringComparison.Ordinal);

        harness.Wire.Reply = _ => Task.CompletedTask;
        harness.Signal.Show(harness.Window, WorkOnQwen);
        harness.Drain();
        Assert.Equal(new[] { MainOnQwen, WorkOnQwen }, harness.Wire.Targets);
    }

    [Fact]
    public void UnknownMethodReply_StopsReportsUntilTheNextConnection()
    {
        using var harness = new Harness();
        harness.Wire.Reply = _ => Task.FromException(new NotSupportedException("unknown method"));
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        harness.Signal.Show(harness.Window, MainOnQwen);
        harness.Drain();
        harness.Signal.Show(harness.Window, null);
        harness.Drain();
        harness.Signal.Show(harness.Window, MainOnQwen);
        harness.Drain();
        Assert.Single(harness.Wire.Calls);

        harness.Wire.Reply = _ => Task.CompletedTask;
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();
        Assert.Equal(new[] { Main, MainOnQwen }, harness.Wire.Targets);
        Assert.Equal(2, harness.Wire.Calls[^1].Epoch);
    }

    [Fact]
    public void UnknownMethodReply_IsLoggedOncePerConnection_WithoutTheModel()
    {
        var logger = new CapturingLogger();
        using var harness = new Harness(logger);
        harness.Wire.Reply = _ => Task.FromException(new NotSupportedException("unknown method"));

        harness.Signal.Show(harness.Window, MainOnQwen);
        harness.Signal.Show(harness.SecondWindow, WorkOnQwen);
        harness.Drain();

        Assert.Equal(2, harness.Wire.Calls.Count);
        var line = Assert.Single(logger.Infos);
        Assert.DoesNotContain("qwen3", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LateUnknownMethodReplyFromAnOldConnection_DoesNotStopTheNewOne()
    {
        using var harness = new Harness();
        var firstConnection = new TaskCompletionSource();
        harness.Wire.Reply = call => call.Epoch == 1 ? firstConnection.Task : Task.CompletedTask;
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();

        await CompleteOffTheTestThread(() => firstConnection.SetException(new NotSupportedException("unknown method")));
        harness.Signal.Show(harness.Window, MainOnQwen);
        harness.Drain();

        Assert.Equal(new[] { Main, Main, MainOnQwen }, harness.Wire.Targets);
        Assert.Equal(2, harness.Wire.Calls[^1].Epoch);
    }

    [Fact]
    public void ReplacedClient_IsToldNothingShownForTheOldOne_UntilShownAgain_AndTheOldClientIsReleased()
    {
        // A switch to another saved Gateway: the new chat on screen was the previous Gateway's.
        using var harness = new Harness();
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();
        var (replacement, replacementWire) = NewChatGatewayProxy.Create();

        harness.Signal.SetClient(replacement);
        harness.Drain();
        harness.Wire.Reconnect(epoch: 7);
        harness.Drain();
        Assert.Empty(replacementWire.Calls);
        // The chat page shows the new Gateway's conversation and the window shows its new chat again.
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        Assert.Single(harness.Wire.Calls);
        Assert.Equal(new[] { Main }, replacementWire.Targets);
        Assert.Equal(0, harness.Wire.Subscribers);
        Assert.Equal(2, replacementWire.Subscribers);
    }

    [Fact]
    public void NewChatShownInTheTurnOfAClientSwitch_IsReportedToTheNewClient()
    {
        // The new client's first connection has the same epoch as the old client's.
        using var harness = new Harness();
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();
        var (replacement, replacementWire) = NewChatGatewayProxy.Create();

        harness.Signal.SetClient(replacement);
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        Assert.Equal(new[] { Main }, replacementWire.Targets);
        Assert.Equal(harness.Wire.Calls[0].Epoch, replacementWire.Calls[0].Epoch);
    }

    [Fact]
    public async Task LateUnknownMethodReplyFromAReplacedClient_DoesNotStopTheNewClient()
    {
        // Each client numbers its connections from the start, so the old client's reply carries the new epoch.
        using var harness = new Harness();
        var oldReply = new TaskCompletionSource();
        harness.Wire.Reply = _ => oldReply.Task;
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();
        var (replacement, replacementWire) = NewChatGatewayProxy.Create();
        harness.Signal.SetClient(replacement);
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        await CompleteOffTheTestThread(() => oldReply.SetException(new NotSupportedException("unknown method")));
        harness.Signal.Show(harness.Window, MainOnQwen);
        harness.Drain();

        Assert.Equal(new[] { Main, MainOnQwen }, replacementWire.Targets);
        Assert.All(replacementWire.Calls, call => Assert.Equal(1, call.Epoch));
        Assert.Equal(1, harness.Wire.Calls[0].Epoch);
    }

    [Fact]
    public void UnknownMethodOnTheOldClientsConnection_DoesNotStopTheNewClient()
    {
        // The old client's connection answered "unknown method" before the switch. The new client's first
        // connection has the same epoch, and the new chat shown for it is reported.
        using var harness = new Harness();
        harness.Wire.Reply = _ => Task.FromException(new NotSupportedException("unknown method"));
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();
        var (replacement, replacementWire) = NewChatGatewayProxy.Create();

        harness.Signal.SetClient(replacement);
        harness.Drain();
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        Assert.Single(harness.Wire.Calls);
        Assert.Equal(new[] { Main }, replacementWire.Targets);
        Assert.Equal(harness.Wire.Calls[0].Epoch, replacementWire.Calls[0].Epoch);
    }

    [Fact]
    public void WindowThatClosesAfterTheClientIsRemoved_IsNotKeptAlive()
    {
        // No saved Gateway is selected any more (no operator client) when the window that reported a new chat
        // closes; nothing may keep it alive until another client connects.
        using var harness = new Harness();
        var window = ReportThenRemoveTheClientAndClose(harness);

        for (var pass = 0; pass < CollectionPassBudget && window.IsAlive; pass++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(window.IsAlive);
    }

    [Fact]
    public void WindowThatClosesAfterAnUnknownMethodReply_IsNotKeptAlive()
    {
        // The connection answered "unknown method", so nothing more is reported on it; the window that reported a
        // new chat closes on that same connection, and nothing may keep it alive until the next connection.
        using var harness = new Harness();
        var window = ReportUnsupportedThenClose(harness);

        for (var pass = 0; pass < CollectionPassBudget && window.IsAlive; pass++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(window.IsAlive);
    }

    private const int CollectionPassBudget = 100;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ReportThenRemoveTheClientAndClose(Harness harness)
    {
        var window = new object();
        harness.Signal.Show(window, Main);
        harness.Drain();
        Assert.Equal(new[] { Main }, harness.Wire.Targets);
        harness.Signal.SetClient(null);
        harness.Drain();
        harness.Signal.Show(window, null);
        harness.Drain();
        return new WeakReference(window);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ReportUnsupportedThenClose(Harness harness)
    {
        var window = new object();
        harness.Wire.Reply = _ => Task.FromException(new NotSupportedException("unknown method"));
        harness.Signal.Show(window, Main);
        harness.Drain();
        Assert.Equal(new[] { Main }, harness.Wire.Targets);
        harness.Signal.Show(window, null);
        harness.Drain();
        return new WeakReference(window);
    }

    [Fact]
    public async Task Dispose_CancelsAPendingReport_Silently_AndStopsListening()
    {
        var logger = new CapturingLogger();
        var harness = new Harness(logger);
        harness.Wire.Reply = call =>
        {
            var reply = new TaskCompletionSource();
            call.Cancellation.Register(() => reply.TrySetCanceled(call.Cancellation));
            return reply.Task;
        };
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        await CompleteOffTheTestThread(harness.Dispose);
        harness.Signal.Show(harness.Window, MainOnQwen);
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();

        Assert.Single(harness.Wire.Calls);
        Assert.True(harness.Wire.Calls[0].Cancellation.IsCancellationRequested);
        Assert.Equal(0, harness.Wire.Subscribers);
        Assert.Empty(logger.Infos);
        Assert.Empty(logger.Debugs);
    }

    [Fact]
    public async Task UnknownMethodReplyAfterDispose_IsNotLogged()
    {
        var logger = new CapturingLogger();
        var harness = new Harness(logger);
        var pending = new TaskCompletionSource();
        harness.Wire.Reply = _ => pending.Task;
        harness.Signal.Show(harness.Window, Main);
        harness.Drain();

        harness.Dispose();
        await CompleteOffTheTestThread(() => pending.SetException(new NotSupportedException("unknown method")));

        Assert.Single(harness.Wire.Calls);
        Assert.Empty(logger.Infos);
    }

    // Completes a pending reply on a thread-pool thread, where the report's continuation runs inline before this
    // returns. On the test thread, the test framework's synchronization context makes .NET queue that continuation
    // instead, so the assertions would race it.
    private static Task CompleteOffTheTestThread(Action complete) => Task.Run(complete);

    private sealed class Harness : IDisposable
    {
        private readonly Queue<Action> _posted = new();

        public Harness(IOpenClawLogger? logger = null)
        {
            (Client, Wire) = NewChatGatewayProxy.Create();
            Signal = new ChatNewChatSignal(logger ?? NullLogger.Instance, _posted.Enqueue);
            Signal.SetClient(Client);
        }

        public object Window { get; } = new();
        public object SecondWindow { get; } = new();
        public IOperatorGatewayClient Client { get; }
        public NewChatGatewayProxy Wire { get; }
        public ChatNewChatSignal Signal { get; }
        public int PendingPosts => _posted.Count;

        /// <summary>Runs the dispatcher turns queued so far and any they queue.</summary>
        public void Drain()
        {
            while (_posted.TryDequeue(out var action))
                action();
        }

        public void Dispose() => Signal.Dispose();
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
}

public sealed record NewChatCall(NewChatTarget Target, long Epoch, CancellationToken Cancellation);

/// <summary>Operator client double: records new-chat reports and raises connection events; owns no timing policy.</summary>
public class NewChatGatewayProxy : DispatchProxy
{
    private IOperatorGatewayClient _client = null!;
    private EventHandler<ConnectionStatus>? _status;
    private EventHandler? _handshake;

    public bool Connected { get; set; } = true;
    public long Epoch { get; set; } = 1;
    /// <summary>The default agent the current connection's hello-ok gives a chat created without one.</summary>
    public string? DefaultAgentId { get; set; } = "main";
    public IReadOnlyList<string> Methods { get; set; } = [SessionViewerPresence.Method, NewChatShown.Method];
    public Func<NewChatCall, Task> Reply { get; set; } = _ => Task.CompletedTask;
    public List<NewChatCall> Calls { get; } = [];
    /// <summary>The <c>shown: false</c> requests, which always succeed.</summary>
    public List<NewChatCall> Hidden { get; } = [];
    public IEnumerable<NewChatTarget> Targets => Calls.Select(call => call.Target);
    public int Subscribers => (_status?.GetInvocationList().Length ?? 0) + (_handshake?.GetInvocationList().Length ?? 0);

    public static (IOperatorGatewayClient Client, NewChatGatewayProxy Wire) Create()
    {
        var client = DispatchProxy.Create<IOperatorGatewayClient, NewChatGatewayProxy>();
        var proxy = (NewChatGatewayProxy)(object)client;
        proxy._client = client;
        return (client, proxy);
    }

    public void Disconnect()
    {
        Connected = false;
        _status?.Invoke(_client, ConnectionStatus.Disconnected);
    }

    public void Reconnect(long epoch)
    {
        Epoch = epoch;
        Connected = true;
        _handshake?.Invoke(_client, EventArgs.Empty);
        _status?.Invoke(_client, ConnectionStatus.Connected);
    }

    /// <summary>A status event that leaves the connection as it is.</summary>
    public void RaiseStatus(ConnectionStatus status) => _status?.Invoke(_client, status);

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method!.Name)
        {
            case "get_IsConnectedToGateway": return Connected;
            case "get_SessionMutationConnectionEpoch": return Connected ? (long?)Epoch : null;
            case "get_DefaultAgentId": return DefaultAgentId;
            case "get_AdvertisedServerMethods": return Methods;
            case "add_StatusChanged": _status += (EventHandler<ConnectionStatus>)args![0]!; return null;
            case "remove_StatusChanged": _status -= (EventHandler<ConnectionStatus>)args![0]!; return null;
            case "add_HandshakeSucceeded": _handshake += (EventHandler)args![0]!; return null;
            case "remove_HandshakeSucceeded": _handshake -= (EventHandler)args![0]!; return null;
            case "ReportNewChatShownAsync":
                var call = new NewChatCall((NewChatTarget)args![0]!, (long)args[1]!, (CancellationToken)args[2]!);
                Calls.Add(call);
                return Reply(call);
            case "ReportNewChatHiddenAsync":
                Hidden.Add(new NewChatCall((NewChatTarget)args![0]!, (long)args[1]!, (CancellationToken)args[2]!));
                return Task.CompletedTask;
            default: throw new NotSupportedException(method.Name);
        }
    }
}
