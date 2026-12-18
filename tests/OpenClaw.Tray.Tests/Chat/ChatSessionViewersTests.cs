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

    private static readonly string[] FocusMethods = [SessionViewerPresence.Method, SessionViewerFocus.Method];

    [Fact]
    public void QueuedFocus_DoesNotCarryOverToAReplacementConnection()
    {
        using var harness = new Harness();
        harness.Wire.Methods = FocusMethods;
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Viewers.Focus(harness.Window);
        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();
        Assert.Empty(harness.Wire.FocusCalls);
        Assert.Equal(new long[] { 1, 2 }, harness.Wire.Calls.Select(call => call.Epoch));
    }

    [Theory]
    [InlineData("INVALID_REQUEST", null)]
    [InlineData("FORBIDDEN", "MISSING_SCOPE")]
    public void RejectedSet_WaitsForAChangeOrNewConnection(string code, string? detail)
    {
        using var harness = new Harness();
        harness.Wire.Reply = _ => Task.FromException(GatewayRequestErrors.Create("rejected", code, detail));
        harness.Viewers.Show(harness.Window, MainChat);
        harness.Drain();
        harness.Clock.Advance(TimeSpan.FromMinutes(10));
        harness.Wire.RaiseStatus(ConnectionStatus.Connected);
        harness.Drain();
        Assert.Single(harness.Wire.Calls);
        Assert.Empty(harness.ScheduledRetries);

        harness.Wire.Reconnect(epoch: 2);
        harness.Drain();
        harness.Viewers.Show(harness.Window, OtherChat);
        harness.Drain();
        harness.Viewers.Show(harness.Window, null);
        harness.Drain();
        Assert.Equal(new[] { "agent:main:main", "agent:main:main", "agent:main:other", "" }, harness.Wire.DeclaredKeys);
    }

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
