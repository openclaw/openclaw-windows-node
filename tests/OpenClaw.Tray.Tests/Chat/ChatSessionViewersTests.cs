using System.Reflection;
using OpenClaw.Shared;
using OpenClaw.TestSupport;
using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests.Chat;

/// <summary>
/// Timing of the <c>sessions.viewers.set</c> declaration. Expected behavior mirrors the web Control UI
/// (openclaw/openclaw ui/src/lib/session-viewer-presence.test.ts at fe958cb7): declare changes once per
/// turn, clear when nothing is shown, retry failures at 30 s doubling to 5 minutes, and declare again
/// on a new connection. The focus cases cover the Windows "re-declare when the window gets focus" rule.
/// </summary>
public sealed class ChatSessionViewersTests
{
    private static readonly ViewedChat MainChat = new("agent:main:main", "main");
    private static readonly ViewedChat OtherChat = new("agent:main:other", "main");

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
        harness.Viewers.FocusChanged(harness.Window, false);
        harness.Viewers.FocusChanged(harness.Window, true);

        Assert.Equal(1, harness.PendingPosts);
        harness.Drain();
        Assert.Equal(new[] { "agent:main:other" }, harness.Wire.DeclaredKeys);
    }

    [Fact]
    public void EachFocusGain_RedeclaresTheShownChat_WhileBlurAndRepeatedActivationSendNothing()
    {
        using var harness = new Harness();
        // A new window is usually activated before its chat renders: nothing is shown yet.
        harness.Viewers.FocusChanged(harness.Window, true);
        harness.Drain();
        Assert.Empty(harness.Wire.Calls);
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        Assert.Single(harness.Wire.Calls);

        harness.Viewers.FocusChanged(harness.Window, true);
        harness.Drain();
        harness.Viewers.FocusChanged(harness.Window, false);
        harness.Drain();
        Assert.Single(harness.Wire.Calls);

        harness.Viewers.FocusChanged(harness.Window, true);
        harness.Drain();
        harness.Viewers.FocusChanged(harness.Window, true);
        harness.Drain();
        Assert.Equal(new[] { "agent:main:main", "agent:main:main" }, harness.Wire.DeclaredKeys);

        harness.Viewers.FocusChanged(harness.Window, false);
        harness.Viewers.FocusChanged(harness.Window, true);
        harness.Drain();
        Assert.Equal(3, harness.Wire.Calls.Count);
    }

    [Fact]
    public void FocusGain_AfterADeclarationMadeWhileUnfocused_DeclaresAgainAtOnce()
    {
        using var harness = new Harness();
        harness.Viewers.FocusChanged(harness.Window, true);
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Viewers.FocusChanged(harness.Window, false);

        // While the window is in the background the connection comes back and the declaration fails.
        harness.Wire.Reply = _ => Task.FromException(new InvalidOperationException("UNAVAILABLE"));
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();
        Assert.Equal(TimeSpan.FromSeconds(30), harness.ScheduledRetries[^1]);

        harness.Wire.Reply = _ => Task.CompletedTask;
        harness.Viewers.FocusChanged(harness.Window, true);
        harness.Drain();
        Assert.Equal(new[] { "agent:main:main", "agent:main:main", "agent:main:main" }, harness.Wire.DeclaredKeys);
        Assert.Equal(2, harness.Wire.Calls[^1].Epoch);

        // The success cancelled the pending retry: nothing more is sent when its deadline passes.
        harness.Clock.Advance(TimeSpan.FromMinutes(10));
        harness.Drain();
        Assert.Equal(3, harness.Wire.Calls.Count);
    }

    [Theory]
    [InlineData("same-turn", 3)]
    [InlineData("activated-first", 3)]
    [InlineData("restored-first", 4)]
    public void RestoreFromMinimized_DeclaresTheChatAgain_PlusAFocusRedeclareWhenActivationComesLater(
        string order, int expectedCalls)
    {
        using var harness = new Harness();
        harness.Viewers.FocusChanged(harness.Window, true);
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Viewers.FocusChanged(harness.Window, false);
        harness.Viewers.Show(harness.Window, null);
        harness.Drain();

        switch (order)
        {
            case "same-turn":
                harness.Viewers.Show(harness.Window, MainChat);
                harness.Viewers.FocusChanged(harness.Window, true);
                harness.Drain();
                break;
            case "activated-first":
                // Activated while still minimized: nothing is shown, so the focus gain waits for the chat.
                harness.Viewers.FocusChanged(harness.Window, true);
                harness.Drain();
                harness.Viewers.Show(harness.Window, MainChat);
                harness.Drain();
                break;
            default:
                // The window change is processed in an earlier turn than the activation (no debounce).
                harness.Viewers.Show(harness.Window, MainChat);
                harness.Drain();
                harness.Viewers.FocusChanged(harness.Window, true);
                harness.Drain();
                break;
        }

        Assert.Equal(expectedCalls, harness.Wire.Calls.Count);
        Assert.Equal(new[] { "agent:main:main", "" }, harness.Wire.DeclaredKeys.Take(2));
        Assert.All(harness.Wire.DeclaredKeys.Skip(2), keys => Assert.Equal("agent:main:main", keys));
    }

    [Fact]
    public void GatewayWithoutTheMethod_NeverReceivesADeclarationOrARetry()
    {
        using var harness = new Harness();
        harness.Wire.Methods = ["sessions.subscribe", "chat.send"];

        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Viewers.FocusChanged(harness.Window, false);
        harness.Viewers.FocusChanged(harness.Window, true);
        harness.Drain();
        harness.Viewers.Show(harness.Window, OtherChat);
        harness.Drain();
        harness.Viewers.Show(harness.Window, null);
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
        harness.Viewers.FocusChanged(harness.Window, false);
        harness.Viewers.FocusChanged(harness.Window, true);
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
    public void ReplacedClient_GetsTheShownChats_AndTheOldClientIsReleased()
    {
        using var harness = new Harness();
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        var (replacement, replacementWire) = ViewersGatewayProxy.Create();

        harness.Viewers.SetClient(replacement);
        harness.Drain();
        harness.Wire.Reconnect(epoch: 7);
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

    private sealed class Harness : IDisposable
    {
        private readonly Queue<Action> _posted = new();

        public Harness()
        {
            Clock.TimerScheduled += ScheduledRetries.Add;
            (Client, Wire) = ViewersGatewayProxy.Create();
            Viewers = new ChatSessionViewers(NullLogger.Instance, _posted.Enqueue, Clock);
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
                return Reply(call);
            default: throw new NotSupportedException(method.Name);
        }
    }
}
