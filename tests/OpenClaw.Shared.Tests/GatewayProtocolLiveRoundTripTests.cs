using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared;
using OpenClaw.TestSupport.Gateway;
using Xunit;
using Xunit.Abstractions;

namespace OpenClaw.Shared.Tests;

/// <summary>
/// Real WebSocket round-trip proof for the gateway protocol client APIs.
/// Unlike <see cref="GatewayProtocolModelsTests"/> (which exercise
/// the parsers against crafted <see cref="JsonElement"/> payloads), these tests
/// connect the <b>real</b> <see cref="OpenClawGatewayClient"/> over a <b>real</b>
/// loopback WebSocket to a stub gateway, invoke each new typed method, and:
///   1. capture the exact JSON request frame the client serialized onto the wire
///      (proving it matches the upstream openclaw/openclaw schema — param names,
///      method names, and the tri-state sessions.patch null/value encoding), and
///   2. feed back schema-shaped responses and assert the typed DTOs parse.
///
/// This exercises the full method → SerializeRequest → socket send → server
/// receive → response → parse → typed-DTO stack end-to-end. The captured frames
/// are written to test output so they can serve as redacted behavior proof.
/// </summary>
public sealed class GatewayProtocolLiveRoundTripTests : IDisposable
{
    private const string TransitionTimeoutVariable = "OPENCLAW_TEST_GATEWAY_TRANSITION_TIMEOUT_SECONDS";
    // Ceiling for observing a connection transition the test triggered; loaded runners
    // can delay delivery well past the client's ~1 s reconnect backoff.
    private static readonly TimeSpan TransitionTimeout =
        int.TryParse(Environment.GetEnvironmentVariable(TransitionTimeoutVariable), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(15);

    private readonly ITestOutputHelper _output;
    private readonly string _identityDir;

    public GatewayProtocolLiveRoundTripTests(ITestOutputHelper output)
    {
        _output = output;
        _identityDir = Path.Combine(Path.GetTempPath(), "openclaw-rt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_identityDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_identityDir, recursive: true); } catch { /* best effort */ }
    }

    [Theory]
    [InlineData("repo", @"C:\valid-repository")]
    [InlineData(".", @"\\server\share\repository")]
    [InlineData("~/x", "/valid-repository")]
    public async Task TaskSuggestions_RelativeCorrectionsNeverDispatchAndValidRemoteSyntaxIsPreserved(string invalid, string valid)
    {
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        server.OnMethod("connect", _ => new { type = "hello-ok", protocol = 4,
            auth = new { scopes = new[] { "operator.admin" } },
            features = new { methods = new[] { "taskSuggestions.accept" }, capabilities = new[] { "taskSuggestions.acceptModes" } } });
        server.OnMethod("taskSuggestions.accept", _ => new { taskId = "task_1", key = "new-session" });
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server, configureHandshake: false);
        var epoch = client.SessionMutationConnectionEpoch!.Value;
        await Assert.ThrowsAsync<ArgumentException>(() => client.AcceptTaskSuggestionAsync(new("task_1", "worktree", Cwd: invalid), epoch));
        Assert.False(server.HasFrame("taskSuggestions.accept"));
        Assert.Equal("new-session", await client.AcceptTaskSuggestionAsync(new("task_1", "worktree", Cwd: valid), epoch));
        using var frame = JsonDocument.Parse(server.FrameFor("taskSuggestions.accept"));
        Assert.Equal(valid, frame.RootElement.GetProperty("params").GetProperty("cwd").GetString());
    }

    [Fact]
    public async Task TaskSuggestions_NoGrantedReadScopeDoesNotProbeOrClaimReadSupport()
    {
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        server.OnMethod("connect", _ => new { type = "hello-ok", protocol = 4,
            auth = new { scopes = Array.Empty<string>() },
            features = new { methods = new[] { "taskSuggestions.list" } } });
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server, configureHandshake: false);
        Assert.False(client.SupportsTaskSuggestions);
        Assert.False((await client.ListTaskSuggestionsAsync(client.SessionMutationConnectionEpoch!.Value)).IsSupported);
        Assert.False(server.HasFrame("taskSuggestions.list"));
    }

    [Fact]
    public async Task SessionViewers_DeclarationsUseTheWebUiWireShapeOnTheCapturedConnection()
    {
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        server.OnMethod("connect", _ => new { type = "hello-ok", protocol = 4,
            auth = new { scopes = new[] { "operator.read" } },
            features = new { methods = new[] { "sessions.viewers.set" } } });
        server.OnMethod("sessions.viewers.set", _ => new { sessionKeys = Array.Empty<string>() });
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server, configureHandshake: false);
        var epoch = client.SessionMutationConnectionEpoch!.Value;

        await client.DeclareSessionViewersAsync(
            SessionViewerDeclaration.Create([new("global", "work"), new("agent:main:main", "main")]), epoch);
        await client.DeclareSessionViewersAsync(SessionViewerDeclaration.None, epoch);
        await Assert.ThrowsAsync<GatewayRequestNotSentException>(
            () => client.DeclareSessionViewersAsync(SessionViewerDeclaration.None, epoch + 1));

        PrintProof(server);
        Assert.Equal(2, server.FrameCount("sessions.viewers.set"));
        using var shown = JsonDocument.Parse(server.FrameFor("sessions.viewers.set"));
        Assert.Equal("""{"sessionKeys":["agent:main:main","global"],"agentId":"work"}""",
            shown.RootElement.GetProperty("params").GetRawText());
        using var cleared = JsonDocument.Parse(server.FrameFor("sessions.viewers.set", occurrence: 1));
        Assert.Equal("""{"sessionKeys":[]}""", cleared.RootElement.GetProperty("params").GetRawText());
    }

    [Fact]
    public async Task SessionViewers_GatewayThatDoesNotAdvertiseTheMethodReceivesNothing()
    {
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        server.OnMethod("connect", _ => new { type = "hello-ok", protocol = 4,
            auth = new { scopes = new[] { "operator.read" } },
            features = new { methods = new[] { "sessions.subscribe", "chat.send" } } });
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server, configureHandshake: false);

        Assert.False(SessionViewerPresence.IsAdvertised(client));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.DeclareSessionViewersAsync(
            SessionViewerDeclaration.Create([new("agent:main:main", "main")]), client.SessionMutationConnectionEpoch!.Value));
        Assert.False(server.HasFrame("sessions.viewers.set"));
    }

    [Fact]
    public async Task SessionViewers_UnknownMethodReplyIsReportedAsUnsupported()
    {
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        server.OnMethod("connect", _ => new { type = "hello-ok", protocol = 4,
            auth = new { scopes = new[] { "operator.read" } },
            features = new { methods = new[] { "sessions.viewers.set" } } });
        server.OnMethod("sessions.viewers.set",
            _ => LoopbackResponse.Reject("INVALID_REQUEST", "unknown method: sessions.viewers.set"));
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server, configureHandshake: false);

        await Assert.ThrowsAsync<NotSupportedException>(() => client.DeclareSessionViewersAsync(
            SessionViewerDeclaration.Create([new("agent:main:main", "main")]), client.SessionMutationConnectionEpoch!.Value));
        Assert.Equal(1, server.FrameCount("sessions.viewers.set"));
        Assert.True(client.IsConnectedToGateway);
    }

    [Fact]
    public async Task SessionViewersFocused_ReportsUseTheViewerSetsParametersOnTheCapturedConnection()
    {
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        server.OnMethod("connect", _ => new { type = "hello-ok", protocol = 4,
            auth = new { scopes = new[] { "operator.read" } },
            features = new { methods = new[] { "sessions.viewers.set", "sessions.viewers.focused" } } });
        server.OnMethod("sessions.viewers.focused", _ => new { });
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server, configureHandshake: false);
        var epoch = client.SessionMutationConnectionEpoch!.Value;

        Assert.True(SessionViewerFocus.IsAdvertised(client));
        await client.ReportSessionViewersFocusedAsync(
            SessionViewerDeclaration.Create([new("global", "work"), new("agent:main:main", "main")]), epoch);
        await client.ReportSessionViewersFocusedAsync(
            SessionViewerDeclaration.Create([new("agent:main:main", "main")]), epoch);
        await Assert.ThrowsAsync<GatewayRequestNotSentException>(() => client.ReportSessionViewersFocusedAsync(
            SessionViewerDeclaration.Create([new("agent:main:main", "main")]), epoch + 1));

        PrintProof(server);
        Assert.Equal(2, server.FrameCount("sessions.viewers.focused"));
        // The agent goes only with a key that lacks the agent: prefix, as in sessions.viewers.set.
        using var bare = JsonDocument.Parse(server.FrameFor("sessions.viewers.focused"));
        Assert.Equal("""{"sessionKeys":["agent:main:main","global"],"agentId":"work"}""",
            bare.RootElement.GetProperty("params").GetRawText());
        using var scoped = JsonDocument.Parse(server.FrameFor("sessions.viewers.focused", occurrence: 1));
        Assert.Equal("""{"sessionKeys":["agent:main:main"]}""", scoped.RootElement.GetProperty("params").GetRawText());
    }

    [Fact]
    public async Task SessionViewersFocused_GatewayThatDoesNotAdvertiseTheMethodReceivesNothing()
    {
        // Gateways that only know sessions.viewers.set (upstream main included) do not advertise it.
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        server.OnMethod("connect", _ => new { type = "hello-ok", protocol = 4,
            auth = new { scopes = new[] { "operator.read" } },
            features = new { methods = new[] { "sessions.viewers.set", "sessions.newChat.shown" } } });
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server, configureHandshake: false);

        Assert.False(SessionViewerFocus.IsAdvertised(client));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.ReportSessionViewersFocusedAsync(
            SessionViewerDeclaration.Create([new("agent:main:main", "main")]), client.SessionMutationConnectionEpoch!.Value));
        Assert.False(server.HasFrame("sessions.viewers.focused"));
    }

    [Fact]
    public async Task SessionViewersFocused_UnknownMethodReplyIsReportedAsUnsupported()
    {
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        server.OnMethod("connect", _ => new { type = "hello-ok", protocol = 4,
            auth = new { scopes = new[] { "operator.read" } },
            features = new { methods = new[] { "sessions.viewers.focused" } } });
        server.OnMethod("sessions.viewers.focused",
            _ => LoopbackResponse.Reject("INVALID_REQUEST", "unknown method: sessions.viewers.focused"));
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server, configureHandshake: false);

        await Assert.ThrowsAsync<NotSupportedException>(() => client.ReportSessionViewersFocusedAsync(
            SessionViewerDeclaration.Create([new("agent:main:main", "main")]), client.SessionMutationConnectionEpoch!.Value));
        Assert.Equal(1, server.FrameCount("sessions.viewers.focused"));
        Assert.True(client.IsConnectedToGateway);
    }

    [Fact]
    public async Task NewChatShown_ReportsUseTheWebUiWireShapeOnTheCapturedConnection()
    {
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        server.OnMethod("connect", _ => new { type = "hello-ok", protocol = 4,
            auth = new { scopes = new[] { "operator.write" } },
            features = new { methods = new[] { "sessions.viewers.set", "sessions.newChat.shown" } } });
        server.OnMethod("sessions.newChat.shown", _ => new { });
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server, configureHandshake: false);
        var epoch = client.SessionMutationConnectionEpoch!.Value;

        await client.ReportNewChatShownAsync(NewChatTarget.Create("main", "llama-cpp/qwen3")!, epoch);
        await client.ReportNewChatShownAsync(NewChatTarget.Create("work")!, epoch);
        await Assert.ThrowsAsync<GatewayRequestNotSentException>(
            () => client.ReportNewChatShownAsync(NewChatTarget.Create("main")!, epoch + 1));

        PrintProof(server);
        Assert.Equal(2, server.FrameCount("sessions.newChat.shown"));
        using var picked = JsonDocument.Parse(server.FrameFor("sessions.newChat.shown"));
        Assert.Equal("""{"agentId":"main","model":"llama-cpp/qwen3"}""",
            picked.RootElement.GetProperty("params").GetRawText());
        using var agentDefault = JsonDocument.Parse(server.FrameFor("sessions.newChat.shown", occurrence: 1));
        Assert.Equal("""{"agentId":"work"}""", agentDefault.RootElement.GetProperty("params").GetRawText());
    }

    [Theory]
    [InlineData(null, "work")]
    [InlineData(false, "work")]
    [InlineData(true, null)]
    public async Task NewChatShown_GatewayDefaultChatsNameTheDefaultAgentOfHelloOk(bool? selectionRequired, string? expected)
    {
        // With selectionRequired the Gateway creates no chat without an agent, and its defaultAgentId is a placeholder.
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        object sessionDefaults = selectionRequired is { } required
            ? new { defaultAgentId = "work", mainKey = "main", mainSessionKey = "agent:work:main", selectionRequired = required }
            : new { defaultAgentId = "work", mainKey = "main", mainSessionKey = "agent:work:main" };
        server.OnMethod("connect", _ => new { type = "hello-ok", protocol = 4,
            auth = new { scopes = new[] { "operator.write" } },
            snapshot = new { sessionDefaults },
            features = new { methods = new[] { "sessions.newChat.shown" } } });
        server.OnMethod("sessions.newChat.shown", _ => new { });
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server, configureHandshake: false);
        var epoch = client.SessionMutationConnectionEpoch!.Value;

        Assert.Equal(expected, client.DefaultAgentId);
        var gatewayDefault = NewChatTarget.ForGatewayDefaultAgent("llama-cpp/qwen3");
        await Assert.ThrowsAsync<ArgumentException>(() => client.ReportNewChatShownAsync(gatewayDefault, epoch));
        Assert.False(server.HasFrame("sessions.newChat.shown"));
        if (gatewayDefault.WithDefaultAgent(client.DefaultAgentId) is { } named)
            await client.ReportNewChatShownAsync(named, epoch);

        PrintProof(server);
        Assert.Equal(expected is null ? 0 : 1, server.FrameCount("sessions.newChat.shown"));
        if (expected is not null)
        {
            using var frame = JsonDocument.Parse(server.FrameFor("sessions.newChat.shown"));
            Assert.Equal("""{"agentId":"work","model":"llama-cpp/qwen3"}""", frame.RootElement.GetProperty("params").GetRawText());
        }
    }

    [Fact]
    public async Task NewChatShown_GatewayThatDoesNotAdvertiseTheMethodReceivesNothing()
    {
        // Gateways before 2026.12 advertise sessions.viewers.set but not sessions.newChat.shown.
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        server.OnMethod("connect", _ => new { type = "hello-ok", protocol = 4,
            auth = new { scopes = new[] { "operator.write" } },
            features = new { methods = new[] { "sessions.viewers.set", "chat.send" } } });
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server, configureHandshake: false);

        Assert.False(NewChatShown.IsAdvertised(client));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.ReportNewChatShownAsync(
            NewChatTarget.Create("main")!, client.SessionMutationConnectionEpoch!.Value));
        Assert.False(server.HasFrame("sessions.newChat.shown"));
    }

    [Fact]
    public async Task NewChatShown_UnknownMethodReplyIsReportedAsUnsupported()
    {
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        server.OnMethod("connect", _ => new { type = "hello-ok", protocol = 4,
            auth = new { scopes = new[] { "operator.write" } },
            features = new { methods = new[] { "sessions.newChat.shown" } } });
        server.OnMethod("sessions.newChat.shown",
            _ => LoopbackResponse.Reject("INVALID_REQUEST", "unknown method: sessions.newChat.shown"));
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server, configureHandshake: false);

        await Assert.ThrowsAsync<NotSupportedException>(() => client.ReportNewChatShownAsync(
            NewChatTarget.Create("main")!, client.SessionMutationConnectionEpoch!.Value));
        Assert.Equal(1, server.FrameCount("sessions.newChat.shown"));
        Assert.True(client.IsConnectedToGateway);
    }

    [Theory]
    [InlineData("operator.read", false)]
    [InlineData("operator.write", true)]
    [InlineData("operator.admin", true)]
    public async Task TaskSuggestions_RequireGrantedAdminBeforeAnyAcceptPreflight(string scope, bool canDismiss)
    {
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        server.OnMethod("connect", _ => new
        {
            type = "hello-ok", protocol = 4,
            auth = new { scopes = new[] { scope } },
            features = new { methods = new[] { "taskSuggestions.list", "taskSuggestions.accept", "taskSuggestions.dismiss", "environments.list" },
                capabilities = new[] { "taskSuggestions.acceptModes" } }
        });
        server.OnMethod("taskSuggestions.accept", _ => new { taskId = "task_1", key = "new-session" });
        server.OnMethod("taskSuggestions.dismiss", _ => new { taskId = "task_1", dismissed = true });
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server, configureHandshake: false);
        var epoch = client.SessionMutationConnectionEpoch!.Value;
        Assert.Equal(scope == "operator.admin", client.CanAcceptTaskSuggestions);
        Assert.Equal(canDismiss, client.CanDismissTaskSuggestions);
        if (scope != "operator.admin")
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client.AcceptTaskSuggestionAsync(new("task_1", "cloud", "profile"), epoch));
            Assert.False(server.HasFrame("taskSuggestions.accept"));
            Assert.False(server.HasFrame("environments.list"));
        }
        if (canDismiss) Assert.True(await client.DismissTaskSuggestionAsync("task_1", epoch));
        else
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client.DismissTaskSuggestionAsync("task_1", epoch));
            Assert.False(server.HasFrame("taskSuggestions.dismiss"));
        }
    }

    [Theory]
    [InlineData("local")]
    [InlineData("worktree")]
    [InlineData("session")]
    [InlineData("cloud")]
    public async Task TaskSuggestions_UseSharedAcceptProtocolAndPreserveOptions(string mode)
    {
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        server.OnMethod("connect", _ => new
        {
            type = "hello-ok", protocol = 4,
            auth = new { scopes = new[] { "operator.admin" } },
            features = new { methods = new[] { "taskSuggestions.list", "taskSuggestions.accept", "taskSuggestions.dismiss", "environments.list" },
                capabilities = new[] { "taskSuggestions.acceptModes" } }
        });
        server.OnMethod("taskSuggestions.list", _ => new { suggestions = new[] { new
        {
            id = "task_1", title = "Repair tests", prompt = "Run regression tests.", tldr = "Restore coverage.",
            cwd = "/repo", sessionKey = "agent:main:main", agentId = "main", createdAt = 17
        } } });
        server.OnMethod("environments.list", _ => new { profiles = new[] { new { id = "worker-profile" } } });
        server.OnMethod("taskSuggestions.accept", _ => new { taskId = "task_1", key = "agent:main:dashboard:new" });
        server.OnMethod("taskSuggestions.dismiss", _ => new { taskId = "task_1", dismissed = false });
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server, configureHandshake: false);
        var epoch = client.SessionMutationConnectionEpoch!.Value;
        Assert.Equal("task_1", Assert.Single((await client.ListTaskSuggestionsAsync(epoch)).Suggestions).Id);
        var key = await client.AcceptTaskSuggestionAsync(new("task_1", mode,
            mode == "cloud" ? "worker-profile" : null, mode == "worktree" ? "/corrected-repo" : null), epoch);
        Assert.Equal("agent:main:dashboard:new", key);
        using var frame = JsonDocument.Parse(server.FrameFor("taskSuggestions.accept"));
        var parameters = frame.RootElement.GetProperty("params");
        Assert.Equal("task_1", parameters.GetProperty("taskId").GetString());
        Assert.Equal(mode, parameters.GetProperty("mode").GetString());
        Assert.Equal(mode == "cloud", parameters.TryGetProperty("cloudProfileId", out _));
        Assert.Equal(mode == "worktree", parameters.TryGetProperty("cwd", out _));
        if (mode == "cloud") Assert.Equal("worker-profile", parameters.GetProperty("cloudProfileId").GetString());
        if (mode == "worktree") Assert.Equal("/corrected-repo", parameters.GetProperty("cwd").GetString());
        Assert.False(await client.DismissTaskSuggestionAsync("task_1", epoch));
        Assert.False(server.HasFrame("chat.send"));
        Assert.False(server.HasFrame("sessions.create"));
        await Assert.ThrowsAsync<GatewayRequestNotSentException>(() => client.AcceptTaskSuggestionAsync(new("task_1", "local"), epoch + 1));
        Assert.False(server.HasFrame("taskSuggestions.accept") && server.AllFrames.Count(frame => frame.Contains("taskSuggestions.accept", StringComparison.Ordinal)) > 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TaskSuggestions_UnsupportedGatewayOrCloudProfileNeverDispatchesAcceptance(bool advertise)
    {
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        server.OnMethod("connect", _ => new
        {
            type = "hello-ok", protocol = 4,
            auth = new { scopes = new[] { "operator.admin" } },
            features = new { methods = advertise ? new[] { "taskSuggestions.list", "taskSuggestions.accept", "environments.list" } : Array.Empty<string>(),
                capabilities = advertise ? new[] { "taskSuggestions.acceptModes" } : Array.Empty<string>() }
        });
        server.OnMethod("environments.list", _ => new { profiles = new[] { new { id = "valid-profile" } } });
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server, configureHandshake: false);
        Assert.Equal(advertise, client.SupportsTaskSuggestionCloud);
        var epoch = client.SessionMutationConnectionEpoch!.Value;
        if (advertise)
            await Assert.ThrowsAsync<GatewayTaskCloudProfileException>(() => client.AcceptTaskSuggestionAsync(new("task_1", "cloud", "typo"), epoch));
        else
        {
            Assert.False((await client.ListTaskSuggestionsAsync(epoch)).IsSupported);
            await Assert.ThrowsAsync<NotSupportedException>(() => client.AcceptTaskSuggestionAsync(new("task_1", "local"), epoch));
            Assert.False(server.HasFrame("taskSuggestions.list"));
        }
        Assert.False(server.HasFrame("taskSuggestions.accept"));
        Assert.False(server.HasFrame("chat.send"));
        Assert.False(server.HasFrame("sessions.create"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TaskSuggestions_CloudPreflightReadFailureAllowsCorrectionWithoutDispatch(bool malformedProfile)
    {
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        server.OnMethod("connect", _ => new
        {
            type = "hello-ok", protocol = 4,
            auth = new { scopes = new[] { "operator.admin" } },
            features = new { methods = new[] { "taskSuggestions.accept", "environments.list" },
                capabilities = new[] { "taskSuggestions.acceptModes" } }
        });
        var failRead = true;
        server.OnMethod("environments.list", _ =>
        {
            if (!failRead) return new { profiles = new[] { new { id = "valid-profile" } } };
            if (malformedProfile) return new { profiles = new[] { new { id = 42 } } };
            return LoopbackResponse.Reject("UNAVAILABLE", "Synthetic profile catalog failure.");
        });
        server.OnMethod("taskSuggestions.accept", _ => new { taskId = "task_1", key = "new-session" });
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server, configureHandshake: false);
        var epoch = client.SessionMutationConnectionEpoch!.Value;

        var error = await Record.ExceptionAsync(
            () => client.AcceptTaskSuggestionAsync(new("task_1", "cloud", "typo"), epoch));
        Assert.False(server.HasFrame("taskSuggestions.accept"));
        Assert.NotNull(Assert.IsType<GatewayTaskCloudProfileException>(error).InnerException);

        failRead = false;
        Assert.Equal("new-session", await client.AcceptTaskSuggestionAsync(new("task_1", "cloud", "valid-profile"), epoch));
        Assert.Equal(2, server.FrameCount("environments.list"));
        Assert.Equal(1, server.FrameCount("taskSuggestions.accept"));
        using var frame = JsonDocument.Parse(server.FrameFor("taskSuggestions.accept"));
        Assert.Equal("valid-profile", frame.RootElement.GetProperty("params").GetProperty("cloudProfileId").GetString());
    }

    [Fact]
    public async Task TaskSuggestions_CloudAcceptanceFailureIsNotAPreflightRejection()
    {
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        server.OnMethod("connect", _ => new
        {
            type = "hello-ok", protocol = 4,
            auth = new { scopes = new[] { "operator.admin" } },
            features = new { methods = new[] { "taskSuggestions.accept", "environments.list" },
                capabilities = new[] { "taskSuggestions.acceptModes" } }
        });
        server.OnMethod("environments.list", _ => new { profiles = new[] { new { id = "valid-profile" } } });
        server.OnMethod("taskSuggestions.accept", _ => LoopbackResponse.Reject("UNAVAILABLE", "Synthetic accept failure."));
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server, configureHandshake: false);

        var error = await Record.ExceptionAsync(() => client.AcceptTaskSuggestionAsync(
            new("task_1", "cloud", "valid-profile"), client.SessionMutationConnectionEpoch!.Value));
        Assert.NotNull(error);
        Assert.IsNotType<GatewayTaskCloudProfileException>(error);
        Assert.Equal("UNAVAILABLE", GatewayRequestErrors.Code(error));
        Assert.Equal(1, server.FrameCount("taskSuggestions.accept"));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("research", false)]
    [InlineData(null, true)]
    public async Task SessionLists_RequestDerivedTitlesForUnlabeledDirectConversations(string? agentId, bool archived)
    {
        const string key = "agent:research:direct:example-peer";
        const string title = "Investigating media server memory usage";
        using var server = new LoopbackGatewayServer();
        var request = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnMethod("sessions.list", parameters =>
        {
            var isObject = parameters.ValueKind == JsonValueKind.Object;
            var requestedArchive = isObject && parameters.TryGetProperty("archived", out var archive) && archive.ValueKind == JsonValueKind.True;
            var requestedAgent = isObject && parameters.TryGetProperty("agentId", out var agent) ? agent.GetString() : null;
            if (requestedArchive == archived && requestedAgent == agentId)
                request.TrySetResult(isObject ? parameters.Clone() : JsonSerializer.SerializeToElement(new { }));
            var includeTitles = isObject && parameters.TryGetProperty("includeDerivedTitles", out var include) && include.ValueKind == JsonValueKind.True;
            return new
            {
                sessions = new[]
                {
                    new
                    {
                        key, classification = "direct", agentId = "research", displayName = "+15555550123",
                        derivedTitle = includeTitles ? title : null, archived = requestedArchive,
                    }
                }
            };
        });
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server);
        SessionInfo session;
        if (archived)
        {
            session = Assert.Single((await client.ListSessionsPageAsync(new OpenClaw.Shared.Sessions.SessionListQuery { Archive = OpenClaw.Shared.Sessions.SessionArchiveFilter.Archived })).Sessions);
        }
        else
        {
            var updated = new TaskCompletionSource<SessionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.SessionsUpdated += (_, sessions) =>
            {
                if (sessions.SingleOrDefault(row => row.Key == key) is { } row)
                    updated.TrySetResult(row);
            };
            await client.RequestSessionsAsync(agentId);
            session = await updated.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        var sent = await request.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _output.WriteLine(sent.GetRawText());
        Assert.True(sent.TryGetProperty("includeDerivedTitles", out var enrichment) && enrichment.ValueKind == JsonValueKind.True,
            "Session lists must request generated conversation titles from the Gateway.");
        Assert.Equal(key, session.Key);
        Assert.Equal(archived, session.Archived);
        Assert.Equal(title, SessionDisplayResolver.Resolve(session).Title);
        await client.DisconnectAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OlderHistory_UsesOpaqueCursorOrCanonicalBoundaryOnWire(bool boundary)
    {
        using var server = new LoopbackGatewayServer();
        var request = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnMethod("chat.history", parameters =>
        {
            request.TrySetResult(parameters.Clone());
            return new { sessionId = "instance", messages = Array.Empty<object>() };
        });
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "test-token", identityPath: _identityDir);
        await ConnectAndWaitAsync(client, server);
        var page = boundary ? new ChatHistoryPageRequest(null, "instance", "first-message")
            : new ChatHistoryPageRequest("opaque:older", "instance");
        await client.RequestChatHistoryAsync("agent:main:main", page: page);
        var sent = await request.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("agent:main:main", sent.GetProperty("sessionKey").GetString());
        Assert.Equal(3 * 1024 * 1024, sent.GetProperty("maxBytes").GetInt32());
        Assert.Equal(boundary ? 1 : 1000, sent.GetProperty("limit").GetInt32());
        Assert.Equal(!boundary, sent.TryGetProperty("cursor", out var cursor));
        if (boundary)
        {
            Assert.Equal("first-message", sent.GetProperty("messageId").GetString());
            Assert.Equal("instance", sent.GetProperty("sessionId").GetString());
        }
        else
        {
            Assert.Equal("opaque:older", cursor.GetString());
            Assert.False(sent.TryGetProperty("messageId", out _));
        }
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task ApplicationRpc_BeforeHelloOk_DoesNotReachWire()
    {
        using var server = new LoopbackGatewayServer(sendHandshakeChallenge: false);
        var logger = new TestLogger();
        var client = new OpenClawGatewayClient(
            server.WebSocketUrl, "test-token", logger,
            tokenIsBootstrapToken: false, bootstrapPairAsNode: false,
            identityPath: _identityDir);

        try
        {
            await client.ConnectAsync();
            Assert.False(client.IsConnectedToGateway);

            await client.RequestNodesAsync();
            await Task.Delay(250);
            Assert.False(server.HasFrame("node.list"));

            var status = await client.GetUpdateStatusAsync(timeoutMs: 1_000);
            Assert.Null(status);
            Assert.False(server.HasFrame("update.status"));

            var exception = await Assert.ThrowsAsync<GatewayRequestNotSentException>(
                () => client.SendWizardRequestAsync("update.status", new { }, timeoutMs: 1_000));
            Assert.Contains("Gateway handshake has not completed", exception.Message);
            Assert.False(server.HasFrame("update.status"));
        }
        finally
        {
            await client.DisconnectAsync();
        }
    }

    [Theory]
    [InlineData("commands.list")]
    [InlineData("sessions.files.list")]
    [InlineData("sessions.files.get")]
    [InlineData("sessions.compaction.list")]
    [InlineData("sessions.compaction.get")]
    public async Task PayloadReader_HelloOkPending_ReturnsUnavailableThenSucceeds(string method)
    {
        using var server = new LoopbackGatewayServer();
        server.SilenceMethod("connect");
        ConfigureResponders(server);
        using var client = new OpenClawGatewayClient(
            server.WebSocketUrl, "test-token", identityPath: _identityDir);

        const string key = "agent:main:main";
        const int timeoutMs = 20_000;
        Func<Task<bool>> read = method switch
        {
            "commands.list" => async () => (await client.ListCommandsAsync(timeoutMs: timeoutMs)).IsSupported,
            "sessions.files.list" => async () => (await client.ListSessionFilesAsync(key, timeoutMs: timeoutMs)).IsSupported,
            "sessions.files.get" => async () => (await client.GetSessionFileAsync(key, "src/a.cs", timeoutMs)).IsSupported,
            "sessions.compaction.list" => async () => (await client.ListCompactionCheckpointsAsync(key, timeoutMs)).IsSupported,
            "sessions.compaction.get" => async () => (await client.GetCompactionCheckpointAsync(key, "cp1", timeoutMs)).IsSupported,
            _ => throw new ArgumentOutOfRangeException(nameof(method))
        };

        await client.ConnectAsync();
        using var connect = JsonDocument.Parse(
            await server.WaitFrameAsync("connect", occurrence: 0, timeoutMs: timeoutMs));
        Assert.False(client.IsConnectedToGateway);
        Assert.False(await read());
        Assert.Single(server.AllFrames);
        Assert.False(server.HasFrame(method));
        _output.WriteLine($"[trace] {method}: connect captured, hello-ok withheld; IsSupported=false; no application frame");

        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.StatusChanged += (_, status) =>
        {
            if (status == ConnectionStatus.Connected)
                connected.TrySetResult();
        };
        await server.SendTextToCurrentSocketAsync(JsonSerializer.Serialize(new
        {
            type = "res",
            id = connect.RootElement.GetProperty("id").GetString(),
            ok = true,
            payload = new { type = "hello-ok", protocol = GatewayProtocolContract.CurrentVersion }
        }));
        await connected.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
        Assert.True(client.IsConnectedToGateway);
        Assert.True(await read());
        Assert.True(server.HasFrame(method));
        Assert.Throws<InvalidOperationException>(() => server.FrameFor(method, occurrence: 1));
        _output.WriteLine($"[trace] {method}: hello-ok accepted on same socket; IsSupported=true; exactly one request/response completed");

        await client.DisconnectAsync();
        var exception = await Assert.ThrowsAsync<GatewayRequestNotSentException>(() => read());
        Assert.Equal("Gateway connection is not open", exception.Message);
        _output.WriteLine($"[trace] {method}: disconnected read still throws; only handshake-pending reads return unavailable");
    }

    [Fact]
    public async Task NewProtocolMethods_RealWebSocketRoundTrip_SendCorrectWireFramesAndParseResponses()
    {
        using var server = new LoopbackGatewayServer();
        ConfigureResponders(server);

        var logger = new TestLogger();
        var client = new OpenClawGatewayClient(
            server.WebSocketUrl, "test-token", logger,
            tokenIsBootstrapToken: false, bootstrapPairAsNode: false,
            identityPath: _identityDir);

        try
        {
            await ConnectAndWaitAsync(client, server);

            const string key = "agent:main:main";
            // Generous timeout: the happy path resolves as soon as the response
            // arrives, but a large ceiling prevents load-induced flakiness on
            // shared CI runners (the loopback server can be scheduling-starved
            // when many test classes run in parallel).
            const int rpc = 20000;

            // ── 1. update.status (authoritative effective update channel) ──
            var updateStatus = await client.GetUpdateStatusAsync(timeoutMs: rpc);
            Assert.Equal("extended-stable", updateStatus?.EffectiveChannel);
            Assert.Contains("\"method\":\"update.status\"", server.FrameFor("update.status"));

            // ── 2. commands.list (typed catalog read) ──
            var catalog = await client.ListCommandsAsync(timeoutMs: rpc);
            Assert.True(catalog.IsSupported);
            var cmd = Assert.Single(catalog.Commands);
            Assert.Equal("model", cmd.Name);
            var arg = Assert.Single(cmd.Args);
            Assert.Equal("gpt-5", Assert.Single(arg.Choices).Value);

            // ── 3. sessions.files.get (read; param must be sessionKey, response nested under "file") ──
            var file = await client.GetSessionFileAsync(key, "src/a.cs", timeoutMs: rpc);
            Assert.True(file.Found);
            Assert.Equal("hello world", file.Content);
            Assert.Contains("\"sessionKey\"", server.FrameFor("sessions.files.get"));

            // ── 4. chat.history (real client transcript export path) ──
            var history = await client.RequestChatHistoryAsync(key, timeoutMs: rpc);
            Assert.Equal("sid-1", history.SessionId);
            var message = Assert.Single(history.Messages);
            Assert.Equal("assistant", message.Role);
            Assert.Equal("done", message.Text);
            Assert.Contains("\"sessionKey\"", server.FrameFor("chat.history"));

            // ── 5. sessions.compaction.list + branch (param key/checkpointId; branch returns sourceKey + new key) ──
            var checkpoints = await client.ListCompactionCheckpointsAsync(key, timeoutMs: rpc);
            Assert.True(checkpoints.IsSupported);
            Assert.Equal("cp1", Assert.Single(checkpoints.Checkpoints).Id);

            var branch = await client.BranchCompactionCheckpointAsync(key, "cp1", timeoutMs: rpc);
            Assert.True(branch.Ok);
            Assert.Equal("agent:main:main", branch.SourceKey);
            Assert.Equal("agent:main:branch-1", branch.ResultSessionKey);
            Assert.Contains("\"checkpointId\"", server.FrameFor("sessions.compaction.branch"));

            // ── 6. sessions.patch SET then CLEAR (the tri-state proof) ──
            // PatchSessionAsync is fire-and-tracked (returns on send, not on
            // response), so wait for the captured frame to arrive on the server.
            var setOk = await client.PatchSessionAsync(key, new SessionPatch { Model = "gpt-5", FastMode = SessionFastMode.Auto });
            Assert.True(setOk);
            var setFrame = await server.WaitFrameAsync("sessions.patch", occurrence: 0, timeoutMs: rpc);
            Assert.Contains("\"model\":\"gpt-5\"", setFrame);
            Assert.Contains("\"fastMode\":\"auto\"", setFrame);

            var clearOk = await client.PatchSessionAsync(key, new SessionPatch { Model = SessionPatch.Clear });
            Assert.True(clearOk);
            var clearFrame = await server.WaitFrameAsync("sessions.patch", occurrence: 1, timeoutMs: rpc);
            Assert.Contains("\"model\":null", clearFrame);

            PrintProof(server);
        }
        finally
        {
            await client.DisconnectAsync();
        }
    }

    [Fact]
    public async Task UpdateStatus_GatewayError_PropagatesForCallerFailOpen()
    {
        using var server = new LoopbackGatewayServer(sendHandshakeChallenge: false);
        server.OnMethod(
            "update.status",
            _ => LoopbackResponse.Fail("unauthorized update.status"));
        var client = new OpenClawGatewayClient(
            server.WebSocketUrl,
            "test-token",
            new TestLogger(),
            tokenIsBootstrapToken: false,
            bootstrapPairAsNode: false,
            identityPath: _identityDir);

        try
        {
            await ConnectAndWaitAsync(client, server);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => client.GetUpdateStatusAsync(timeoutMs: 20_000));

            Assert.Contains("unauthorized update.status", exception.Message);
            Assert.Contains("\"method\":\"update.status\"", server.FrameFor("update.status"));
        }
        finally
        {
            await client.DisconnectAsync();
        }
    }

    [Fact]
    public async Task CronRunDetailed_FallsBackToLegacyIdPayload_WhenJobIdPayloadIsRejected()
    {
        using var server = new LoopbackGatewayServer(sendHandshakeChallenge: false);
        var requestCount = 0;
        var observedParameters = new ConcurrentQueue<JsonElement>();
        server.OnMethod("cron.run", parameters =>
        {
            requestCount++;
            observedParameters.Enqueue(parameters.Clone());
            if (requestCount == 1)
                return LoopbackResponse.Fail("invalid cron.run params: unexpected property jobId");

            return new { ok = true, enqueued = true, runId = "manual:job-legacy:1" };
        });

        var logger = new TestLogger();
        var client = new OpenClawGatewayClient(
            server.WebSocketUrl, "test-token", logger,
            tokenIsBootstrapToken: false, bootstrapPairAsNode: false,
            identityPath: _identityDir);

        try
        {
            await ConnectAndWaitAsync(client, server);

            var result = await client.RunCronJobDetailedAsync("job-legacy", timeoutMs: 20000);

            Assert.True(result.Accepted);
            Assert.True(result.Enqueued);
            Assert.Equal("manual:job-legacy:1", result.RunId);
            Assert.Equal(2, requestCount);
            await server.WaitFrameAsync("cron.run", occurrence: 1, timeoutMs: 20000);

            var payloads = observedParameters.ToArray();
            Assert.Equal(2, payloads.Length);
            Assert.True(payloads[0].TryGetProperty("jobId", out var jobId));
            Assert.Equal("job-legacy", jobId.GetString());
            Assert.False(payloads[0].TryGetProperty("id", out _));
            Assert.True(payloads[1].TryGetProperty("id", out var id));
            Assert.Equal("job-legacy", id.GetString());
            Assert.True(payloads[1].TryGetProperty("force", out var force));
            Assert.True(force.GetBoolean());
            Assert.False(payloads[1].TryGetProperty("jobId", out _));
        }
        finally
        {
            await client.DisconnectAsync();
        }
    }

    private const string LegacySessionGuardRejection =
        "invalid sessions.patch params: at root: unexpected property 'expectedSessionId'";

    [Fact]
    public async Task PatchSessionConfirmed_RetriesOnceWithoutTheGuard_WhenGatewayRejectsItAsAnUnknownProperty()
    {
        const string key = "agent:main:direct:legacy";
        using var server = new LoopbackGatewayServer(sendHandshakeChallenge: false);
        server.OnMethod("sessions.patch", parameters =>
        {
            if (parameters.TryGetProperty("expectedSessionId", out _))
                return LoopbackResponse.Reject("INVALID_REQUEST", LegacySessionGuardRejection);

            return new { ok = true, key };
        });

        var client = new OpenClawGatewayClient(
            server.WebSocketUrl, "test-token", new TestLogger(),
            tokenIsBootstrapToken: false, bootstrapPairAsNode: false,
            identityPath: _identityDir);

        try
        {
            await ConnectAndWaitAsync(client, server);
            var epoch = client.SessionMutationConnectionEpoch!.Value;

            await client.PatchSessionConfirmedAsync(
                key, new SessionPatch { Archived = true, ExpectedSessionId = "sess-1" }, epoch);
            await client.PatchSessionConfirmedAsync(
                key, new SessionPatch { Archived = false, ExpectedSessionId = "sess-1" }, epoch);

            // Every patch offers the guard first, so nothing needs resetting when the Gateway is upgraded.
            Assert.Equal(4, server.FrameCount("sessions.patch"));
            Assert.Contains("\"expectedSessionId\":\"sess-1\"", server.FrameFor("sessions.patch", 0));
            var archived = server.FrameFor("sessions.patch", 1);
            Assert.DoesNotContain("expectedSessionId", archived);
            Assert.Contains("\"archived\":true", archived);
            Assert.Contains("\"expectedSessionId\":\"sess-1\"", server.FrameFor("sessions.patch", 2));
            var unarchived = server.FrameFor("sessions.patch", 3);
            Assert.DoesNotContain("expectedSessionId", unarchived);
            Assert.Contains("\"archived\":false", unarchived);
        }
        finally
        {
            await client.DisconnectAsync();
        }
    }

    [Theory]
    [InlineData("Session agent:main:direct:x changed before patch. Retry.", true)]
    [InlineData("expectedSessionId required for session lifecycle patch: agent:main:direct:x", true)]
    [InlineData("invalid sessions.patch params: at root: unexpected property 'foo'", true)]
    [InlineData("invalid sessions.patch params: at root: must have required property 'expectedSessionId'", true)]
    // A session key is echoed into the stale error, so a crafted key must not read as a schema rejection.
    [InlineData("Session invalid sessions.patch params: unexpected property 'expectedSessionId' changed before patch. Retry.", true)]
    // Without a guard in the request there is nothing to drop, so an identical retry would be pointless.
    [InlineData(LegacySessionGuardRejection, false)]
    public async Task PatchSessionConfirmed_DoesNotRetry_UnlessTheGuardWasRejectedAsAnUnknownProperty(
        string rejection, bool sendGuard)
    {
        const string key = "agent:main:direct:x";
        using var server = new LoopbackGatewayServer(sendHandshakeChallenge: false);
        server.OnMethod("sessions.patch", _ => LoopbackResponse.Reject("INVALID_REQUEST", rejection));

        var client = new OpenClawGatewayClient(
            server.WebSocketUrl, "test-token", new TestLogger(),
            tokenIsBootstrapToken: false, bootstrapPairAsNode: false,
            identityPath: _identityDir);

        try
        {
            await ConnectAndWaitAsync(client, server);
            var epoch = client.SessionMutationConnectionEpoch!.Value;
            var patch = new SessionPatch { Archived = true, ExpectedSessionId = sendGuard ? "sess-1" : null };

            var rejected = await Assert.ThrowsAsync<InvalidOperationException>(
                () => client.PatchSessionConfirmedAsync(key, patch, epoch));

            Assert.Equal(rejection, rejected.Message);
            Assert.Equal(1, server.FrameCount("sessions.patch"));
        }
        finally
        {
            await client.DisconnectAsync();
        }
    }

    [Fact]
    public async Task ChatSend_UsesCallerProvidedIdempotencyKeyOnWire()
    {
        using var server = new LoopbackGatewayServer();
        server.OnMethod("chat.send", parameters =>
        {
            Assert.Equal("agent:main:main", parameters.GetProperty("sessionKey").GetString());
            Assert.Equal("Hello", parameters.GetProperty("message").GetString());
            Assert.Equal("send-run-123", parameters.GetProperty("idempotencyKey").GetString());
            return new { runId = "send-run-123", sessionKey = "agent:main:main", status = "started" };
        });

        var logger = new TestLogger();
        var client = new OpenClawGatewayClient(
            server.WebSocketUrl, "test-token", logger,
            tokenIsBootstrapToken: false, bootstrapPairAsNode: false,
            identityPath: _identityDir);

        try
        {
            await ConnectAndWaitAsync(client, server);

            var result = await client.SendChatMessageForRunAsync(
                "Hello",
                sessionKey: "agent:main:main",
                idempotencyKey: "send-run-123");

            Assert.Equal("send-run-123", result.RunId);
            Assert.Equal("started", result.Status);
            var frame = await server.WaitFrameAsync("chat.send", occurrence: 0, timeoutMs: 20000);
            Assert.Contains("\"idempotencyKey\":\"send-run-123\"", frame);
        }
        finally
        {
            await client.DisconnectAsync();
        }
    }

    private static void ConfigureResponders(LoopbackGatewayServer server)
    {
        // NOTE: no per-test connect responder is registered here —
        // ConnectAndWaitAsync installs the challenge/connect/hello-ok handshake
        // (required since #1418 made the readiness gate handshake-aware). The
        // handshake's post-hello-ok auto-request burst (health/sessions.list/
        // subscribe/usage/nodes/agents) answers with the default {} payload,
        // which is inert for every parser; per-method frame assertions filter
        // it out.

        server.OnMethod("update.status", parameters =>
        {
            Assert.Equal(JsonValueKind.Object, parameters.ValueKind);
            Assert.Empty(parameters.EnumerateObject());
            return new
            {
                updateAvailable = (object?)null,
                effectiveChannel = "extended-stable"
            };
        });

        server.OnMethod("commands.list", _ => new
        {
            commands = new object[]
            {
                new
                {
                    name = "model",
                    description = "Change the active model",
                    source = "native",
                    scope = "both",
                    acceptsArgs = true,
                    args = new object[]
                    {
                        new
                        {
                            name = "id",
                            description = "Model id",
                            type = "string",
                            choices = new object[] { new { value = "gpt-5", label = "GPT-5" } }
                        }
                    }
                }
            }
        });

        server.OnMethod("sessions.files.list", _ => new
        {
            sessionKey = "agent:main:main",
            root = "/work/repo",
            files = new[] { new { path = "src/a.cs", name = "a.cs", kind = "modified" } }
        });

        server.OnMethod("sessions.files.get", _ => new
        {
            sessionKey = "agent:main:main",
            root = "/work/repo",
            file = new
            {
                path = "src/a.cs",
                name = "a.cs",
                kind = "modified",
                missing = false,
                size = 11,
                updatedAtMs = 1700000000000L,
                content = "hello world"
            }
        });

        server.OnMethod("chat.history", _ => new
        {
            sessionId = "sid-1",
            messages = new object[]
            {
                new
                {
                    role = "assistant",
                    content = "done",
                    timestamp = 1700000000001L
                }
            }
        });

        server.OnMethod("sessions.compaction.list", _ => new
        {
            ok = true,
            key = "agent:main:main",
            checkpoints = new object[]
            {
                new { checkpointId = "cp1", sessionKey = "agent:main:main", sessionId = "sid-1", createdAt = 1700000000000L, reason = "manual" }
            }
        });

        server.OnMethod("sessions.compaction.get", _ => new
        {
            ok = true,
            key = "agent:main:main",
            checkpoint = new { checkpointId = "cp1", sessionKey = "agent:main:main", sessionId = "sid-1", createdAt = 1700000000000L, reason = "manual" }
        });

        server.OnMethod("sessions.compaction.branch", _ => new
        {
            ok = true,
            sourceKey = "agent:main:main",
            key = "agent:main:branch-1",
            sessionId = "sid-branch",
            checkpoint = new { checkpointId = "cp1" }
        });

        // sessions.patch is a tracked (non-wizard) request; an ok response with a
        // key payload completes it.
        server.OnMethod("sessions.patch", _ => new { key = "agent:main:main" });
    }

        /// <summary>
        /// PR 1425 review proof (P2): a session mutation submitted while
        /// hello-ok is still pending must report not-sent (false) — a boolean
        /// "success" would tell the tray the mutation was accepted when no
        /// frame ever reached the gateway. Asserts the wire stayed silent.
        /// </summary>
        [Fact]
        public async Task HandshakeGate_SuppressedMutation_ReportsNotSentNotSuccess()
        {
            using var server = new LoopbackGatewayServer();
            server.SilenceMethod("connect");
            server.SendGreetingOnAccept(LoopbackGatewayServer.ChallengeFrame);
            using var client = new OpenClawGatewayClient(
                server.WebSocketUrl,
                "test-token",
                identityPath: _identityDir);

            await client.ConnectAsync();
            var connect = await server.WaitFrameAsync("connect", occurrence: 0, timeoutMs: 5_000);
            _output.WriteLine("[trace] socket open; challenge delivered; connect request captured (unanswered): " + connect);
            Assert.False(client.IsConnectedToGateway);

            var submitted = await client.ResetSessionAsync("agent:main:main");
            _output.WriteLine("[trace] ResetSessionAsync while handshake pending returned: " + submitted);
            Assert.False(submitted);
            Assert.Throws<InvalidOperationException>(() => server.FrameFor("sessions.reset"));
            _output.WriteLine("[trace] no sessions.reset frame observed on the wire");
        }

        /// <summary>
        /// PR 1425 review proof (needs-proof): captured transport trace of the
        /// withheld-then-completes path, including a real server-initiated
        /// disconnect and auto-reconnect — early mutation suppressed before the
        /// handshake, challenge/connect/hello-ok completes, the same mutation
        /// goes out and returns true, the socket is closed by the gateway, the
        /// gate reopens on the fresh socket, and the mutation succeeds again.
        /// The fresh socket comes from the client's real auto-reconnect path
        /// (receive-loop exit -> ReconnectWithBackoffAsync). Frame log lines
        /// via ITestOutputHelper are the redacted captured trace.
        /// </summary>
        [Fact]
        public async Task HandshakeGate_Reconnect_SuppressesEarlyMutationThenSendsAfterHelloOk()
        {
            using var server = new LoopbackGatewayServer(sendHandshakeChallenge: false);
            using var client = new OpenClawGatewayClient(
                server.WebSocketUrl,
                "test-token",
                identityPath: _identityDir);

            await client.ConnectAsync();
            Assert.False(client.IsConnectedToGateway);
            var suppressed = await client.ResetSessionAsync("agent:main:main");
            Assert.False(suppressed);
            Assert.Throws<InvalidOperationException>(() => server.FrameFor("sessions.reset"));
            Assert.Throws<InvalidOperationException>(() => server.FrameFor("connect"));
            _output.WriteLine("[trace] socket #1 open, challenge withheld: sessions.reset suppressed (submission=false); no frame reached the wire");

            server.EnableHandshake();
            await server.SendTextToCurrentSocketAsync(LoopbackGatewayServer.ChallengeFrame);
            var connect1 = await server.WaitFrameAsync("connect", occurrence: 0, timeoutMs: 5_000);
            _output.WriteLine("[trace] challenge delivered; connect captured (unanswered): " + connect1);
            for (var i = 0; i < 200 && !client.IsConnectedToGateway; i++)
                await Task.Delay(50);
            Assert.True(client.IsConnectedToGateway);

            Assert.True(await client.ResetSessionAsync("agent:main:main"));
            var reset1 = await server.WaitFrameAsync("sessions.reset", occurrence: 0, timeoutMs: 5_000);
            _output.WriteLine("[trace] hello-ok processed; sessions.reset on the wire: " + reset1);

            // Real server-initiated drop, mirroring a gateway restart: a
            // one-way Close frame. The gate must hold from drop observation
            // onward. The reconnect socket is accepted without a challenge so
            // the disconnected window stays open until the test delivers it.
            var socket2Accepted = server.WaitForNextSocketAsync();
            server.WithholdGreetingOnAccept();
            var disconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnDropStatus(object? _, ConnectionStatus status)
            {
                if (status == ConnectionStatus.Disconnected) disconnected.TrySetResult(true);
            }
            client.StatusChanged += OnDropStatus;
            try
            {
                await server.CloseOutputOnCurrentSocketAsync("gateway restart");
                _output.WriteLine("[trace] server sent one-way Close frame on socket #1; client drop observation begins");
                await disconnected.Task.WaitAsync(TransitionTimeout);
                Assert.False(client.IsConnectedToGateway);
                _output.WriteLine("[trace] client observed drop: handshake snapshot cleared, readiness false");

                // The same mutation submitted during the disconnected window must
                // also report not-sent, with nothing reaching the wire.
                Assert.False(await client.ResetSessionAsync("agent:main:main"));
                Assert.Throws<InvalidOperationException>(() => server.FrameFor("sessions.reset", occurrence: 1));
                _output.WriteLine("[trace] sessions.reset during disconnected window: withheld (submission=false)");
            }
            finally
            {
                client.StatusChanged -= OnDropStatus;
            }

            // The client's real auto-reconnect path (receive-loop exit ->
            // ReconnectWithBackoffAsync, 1s+ backoff) must re-run the dance on
            // a fresh socket, and the gate reopens only after the fresh hello-ok.
            await socket2Accepted.WaitAsync(TransitionTimeout);
            await server.SendTextToCurrentSocketAsync(LoopbackGatewayServer.ChallengeFrame);
            var connect2 = await server.WaitFrameAsync("connect", occurrence: 1, timeoutMs: 15_000);
            _output.WriteLine("[trace] socket #2 accepted; challenge delivered; connect captured: " + connect2);
            for (var i = 0; i < 200 && !client.IsConnectedToGateway; i++)
                await Task.Delay(50);
            Assert.True(client.IsConnectedToGateway);

            Assert.True(await client.ResetSessionAsync("agent:main:main"));
            var reset2 = await server.WaitFrameAsync("sessions.reset", occurrence: 1, timeoutMs: 5_000);
            _output.WriteLine("[trace] gate reopened after reconnect; sessions.reset on the wire: " + reset2);
            Assert.Contains("sessions.reset", reset2);
        }

    [Fact]
    public async Task HandshakeObservations_SuccessReportsOnlySafeOrderedPhaseTimings()
    {
        using var server = new LoopbackGatewayServer();
        server.EnableHandshake();
        server.SendGreetingOnAccept("""
            {"type":"event","event":"connect.challenge","payload":{"nonce":"sensitive-nonce-sentinel","ts":1}}
            """);
        using var client = new OpenClawGatewayClient(server.WebSocketUrl,
            "sensitive-token-sentinel", NullLogger.Instance, identityPath: _identityDir);
        var observations = new ConcurrentQueue<GatewayHandshakeObservation>();
        client.HandshakeObserved += (_, _) => throw new InvalidOperationException("sensitive-subscriber-sentinel");
        client.HandshakeObserved += (_, observation) => observations.Enqueue(observation);
        client.HandshakeAuthorizationAsync = _ => Task.FromResult(ReconnectAuthorizationResult.AllowedResult);

        await ConnectAndWaitAsync(client, server, configureHandshake: false);

        var phases = observations.ToArray();
        Assert.Equal(new[]
        {
            GatewayHandshakePhase.TransportConnecting, GatewayHandshakePhase.TransportConnected,
            GatewayHandshakePhase.ChallengeReceived, GatewayHandshakePhase.AuthorizationStarted,
            GatewayHandshakePhase.AuthorizationSucceeded, GatewayHandshakePhase.ConnectSending,
            GatewayHandshakePhase.ConnectAccepted
        }, phases.Select(item => item.Phase));
        Assert.All(phases, item =>
        {
            Assert.Equal(1, item.TransportGeneration);
            Assert.Null(item.FailureKind);
            Assert.Null(item.RetryAfterMs);
            Assert.InRange(item.PhaseElapsedMs, 0, item.ElapsedMs);
        });
        for (var index = 1; index < phases.Length; index++)
        {
            Assert.True(phases[index].ElapsedMs >= phases[index - 1].ElapsedMs);
            Assert.Equal(phases[index].ElapsedMs - phases[index - 1].ElapsedMs,
                phases[index].PhaseElapsedMs, precision: 6);
        }
        Assert.DoesNotContain("sensitive-", JsonSerializer.Serialize(phases));
        await client.DisconnectAsync();
    }

    [Theory]
    [InlineData("AUTH_DEVICE_TOKEN_MISMATCH", false, GatewayHandshakePhase.ConnectRejected, GatewayErrorKind.DeviceTokenMismatch)]
    [InlineData("AUTH_TOKEN_MISMATCH", false, GatewayHandshakePhase.ConnectRejected, GatewayErrorKind.Auth)]
    [InlineData("PROTOCOL_MISMATCH", false, GatewayHandshakePhase.ConnectRejected, GatewayErrorKind.ProtocolMismatch)]
    [InlineData("PAIRING_REQUIRED", false, GatewayHandshakePhase.PairingRequired, GatewayErrorKind.PairingRequired)]
    [InlineData("UNAVAILABLE", false, GatewayHandshakePhase.ConnectRejected, GatewayErrorKind.Unknown)]
    [InlineData("UNAVAILABLE", true, GatewayHandshakePhase.StartupUnavailable, null)]
    public async Task HandshakeObservations_ConnectResultsAreCorrelatedAndSanitized(
        string code, bool startup, GatewayHandshakePhase phase, GatewayErrorKind? failure)
    {
        using var server = new LoopbackGatewayServer();
        server.SilenceMethod("connect");
        using var client = new OpenClawGatewayClient(server.WebSocketUrl,
            "sensitive-token-sentinel", NullLogger.Instance, identityPath: _identityDir);
        client.HandshakeAuthorizationAsync = _ => Task.FromResult(ReconnectAuthorizationResult.AllowedResult);
        var result = new TaskCompletionSource<GatewayHandshakeObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observations = new ConcurrentQueue<GatewayHandshakeObservation>();
        client.HandshakeObserved += (_, observation) =>
        {
            observations.Enqueue(observation);
            if (observation.Phase == phase) result.TrySetResult(observation);
        };
        await client.ConnectAsync();
        using var connect = JsonDocument.Parse(await server.WaitFrameAsync("connect", 0, 20_000));
        var id = connect.RootElement.GetProperty("id").GetString();
        string Response(string? requestId) => JsonSerializer.Serialize(new
        {
            type = "res", id = requestId, ok = false,
            error = new
            {
                code, message = "sensitive-error-sentinel", retryable = startup,
                retryAfterMs = int.MaxValue,
                details = new
                {
                    reason = "startup-sidecars", requestId = "sensitive-identity-sentinel",
                    code = code == "PAIRING_REQUIRED" ? code : null
                }
            }
        });
        // Same payload without the pending connect ID is not a handshake result.
        await server.SendTextToCurrentSocketAsync(Response("untracked"));
        await server.SendTextToCurrentSocketAsync(Response(id));
        var emitted = await result.Task.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(1, emitted.TransportGeneration);
        Assert.Equal(failure, emitted.FailureKind);
        Assert.Equal(startup ? 2000 : (int?)null, emitted.RetryAfterMs);
        Assert.Single(observations, item => item.Phase == phase);
        Assert.DoesNotContain("sensitive-", JsonSerializer.Serialize(observations));
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task HandshakeObservations_ReconnectAuthorizationExceptionHasNoRawDetails()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateBrowse(), "test-token");
        server.StartupRejectionsRemaining = 1;
        using var client = new OpenClawGatewayClient(server.Endpoint.ToString(),
            "test-token", NullLogger.Instance, identityPath: _identityDir);
        client.HandshakeAuthorizationAsync = _ => Task.FromResult(ReconnectAuthorizationResult.AllowedResult);
        client.ReconnectAuthorizationAsync = _ => throw new InvalidOperationException("sensitive-provenance-sentinel");
        var denied = new TaskCompletionSource<GatewayHandshakeObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HandshakeObserved += (_, observation) =>
        {
            if (observation.Phase == GatewayHandshakePhase.ReconnectAuthorizationDenied)
                denied.TrySetResult(observation);
        };

        await client.ConnectAsync();
        var emitted = await denied.Task.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(1, emitted.TransportGeneration);
        Assert.Equal(GatewayErrorKind.Unknown, emitted.FailureKind);
        Assert.DoesNotContain("sensitive-", JsonSerializer.Serialize(emitted));
        Assert.Equal(1, server.ConnectionCount);
    }

    [Fact]
    public async Task StartupUnavailable_RetriesFreshAuthorizedSocketsWithoutAuthOrPairingFailure()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateBrowse(), "test-token");
        server.StartupRejectionsRemaining = 3;
        var logger = new TestLogger();
        using var client = new OpenClawGatewayClient(
            server.Endpoint.ToString(), "test-token", logger, identityPath: _identityDir);
        var startups = new ConcurrentQueue<GatewayStartupUnavailable>();
        var observations = new ConcurrentQueue<GatewayHandshakeObservation>();
        client.HandshakeObserved += (_, observation) => observations.Enqueue(observation);
        var failures = new ConcurrentQueue<GatewayErrorKind>();
        var authFailures = new ConcurrentQueue<string>();
        var pairings = new ConcurrentQueue<string?>();
        var statuses = new ConcurrentQueue<ConnectionStatus>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnectChecks = 0;
        var handshakeChecks = 0;
        client.ReconnectAuthorizationAsync = _ =>
        {
            Interlocked.Increment(ref reconnectChecks);
            return Task.FromResult(ReconnectAuthorizationResult.AllowedResult);
        };
        client.HandshakeAuthorizationAsync = _ =>
        {
            Interlocked.Increment(ref handshakeChecks);
            return Task.FromResult(ReconnectAuthorizationResult.AllowedResult);
        };
        client.StartupUnavailableReceived += (_, startup) => startups.Enqueue(startup);
        client.ConnectionFailure += (_, failure) => failures.Enqueue(failure);
        client.AuthenticationFailed += (_, failure) => authFailures.Enqueue(failure);
        client.PairingRequired += (_, id) => pairings.Enqueue(id);
        client.StatusChanged += (_, status) =>
        {
            statuses.Enqueue(status);
            if (status == ConnectionStatus.Connected) ready.TrySetResult();
        };

        await client.ConnectAsync();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(client.IsConnectedToGateway);
        Assert.Null(client.StartupUnavailable);
        Assert.Equal(4, server.ConnectionCount);
        Assert.Equal(3, startups.Count);
        Assert.All(startups, startup => Assert.Equal(100, startup.RetryAfterMs));
        Assert.Equal(3, reconnectChecks);
        Assert.Equal(4, handshakeChecks);
        Assert.Equal(new long[] { 1, 2, 3 },
            observations.Where(item => item.Phase == GatewayHandshakePhase.StartupUnavailable)
                .Select(item => item.TransportGeneration));
        Assert.Equal(4, Assert.Single(observations, item =>
            item.Phase == GatewayHandshakePhase.ConnectAccepted).TransportGeneration);
        Assert.Equal(new long[] { 1, 2, 3 },
            observations.Where(item => item.Phase == GatewayHandshakePhase.Disconnected)
                .Select(item => item.TransportGeneration));
        Assert.Equal(new long[] { 1, 2, 3 },
            observations.Where(item => item.Phase == GatewayHandshakePhase.ReconnectAuthorizationStarted)
                .Select(item => item.TransportGeneration));
        Assert.Equal(new long[] { 1, 2, 3 },
            observations.Where(item => item.Phase == GatewayHandshakePhase.ReconnectAuthorizationSucceeded)
                .Select(item => item.TransportGeneration));
        Assert.Empty(failures);
        Assert.Empty(authFailures);
        Assert.Empty(pairings);
        Assert.DoesNotContain(ConnectionStatus.Error, statuses);
        for (var attempt = 1; attempt <= 3; attempt++)
            Assert.Contains(logger.Logs, entry => entry.Contains($"reconnecting in 100ms (attempt {attempt})"));
        _output.WriteLine("Three startup-sidecars / 1013 rejections retried at 100ms on fresh authorized sockets; hello-ok connected. No auth, pairing or Error events.");
    }

    private static async Task ConnectAndWaitAsync(OpenClawGatewayClient client, LoopbackGatewayServer server,
        bool configureHandshake = true)
    {
        // #1418: the readiness gate (IsConnectedToGateway) now requires the
        // hello-ok handshake, so the loopback gateway performs the real
        // challenge → connect → hello-ok dance. The handshake also arms the
        // post-handshake auto-request burst (health/sessions/usage/nodes/
        // agents); FrameFor/WaitFrameAsync filter by method, so those extra
        // frames never collide with a test's own method assertions.
        if (configureHandshake)
            server.EnableHandshake();
        var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStatus(object? _, ConnectionStatus s)
        {
            if (s == ConnectionStatus.Connected) connected.TrySetResult(true);
        }
        client.StatusChanged += OnStatus;
        try
        {
            await client.ConnectAsync();
            // Poll readiness with a generous ceiling so a load-starved runner
            // doesn't cause a false failure; the loop exits as soon as the
            // challenge → connect → hello-ok dance completes.
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!client.IsConnectedToGateway && DateTime.UtcNow < deadline)
            {
                var completed = await Task.WhenAny(connected.Task, Task.Delay(100));
                if (completed == connected.Task) break;
            }
            // Give the socket a final moment to flip to Open if the event fired.
            for (var i = 0; i < 100 && !client.IsConnectedToGateway; i++)
                await Task.Delay(50);
            Assert.True(client.IsConnectedToGateway, "client did not reach connected state within timeout");
        }
        finally
        {
            client.StatusChanged -= OnStatus;
        }
    }

    private void PrintProof(LoopbackGatewayServer server)
    {
        _output.WriteLine("===== Gateway protocol live round-trip: captured request frames =====");
        foreach (var frame in server.AllFrames)
        {
            _output.WriteLine(frame);
            Console.WriteLine("[gateway-rx] " + frame);
        }
        _output.WriteLine("====================================================================");
    }

    /// <summary>
    /// Minimal real loopback WebSocket "gateway": accepts the client connection,
    /// records every request frame, and replies with a per-method payload. Uses
    /// the same HttpListener-on-127.0.0.1 pattern as the repo's other loopback
    /// test servers (no admin/urlacl needed for an explicit loopback prefix).
    /// </summary>
    private sealed class LoopbackGatewayServer : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly Dictionary<string, Func<JsonElement, object>> _responders = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<(string Method, string Frame)> _frames = new();
        private volatile string? _greeting;
        private WebSocket? _currentSocket;
        private TaskCompletionSource<WebSocket>? _socketAcceptedAwaiter;
        private readonly HashSet<string> _silentMethods = new(StringComparer.Ordinal);

        public int Port { get; }
        public string WebSocketUrl => $"ws://127.0.0.1:{Port}/";

        private readonly bool _sendHandshakeChallenge;

        public LoopbackGatewayServer(bool sendHandshakeChallenge = true)
        {
            _sendHandshakeChallenge = sendHandshakeChallenge;
            _responders["connect"] = _ => new
            {
                type = "hello-ok",
                protocol = GatewayProtocolContract.CurrentVersion,
                sessionDefaults = new
                {
                    mainKey = "main",
                    mainSessionKey = "agent:main:main"
                },
                auth = new
                {
                    deviceId = "operator-test",
                    scopes = new[] { "operator.read", "operator.write" }
                }
            };

            // FindFreePort + HttpListener.Start has a TOCTOU race: another process
            // can grab the port between probe and bind, especially when many test
            // classes run in parallel. Retry on a fresh port a few times.
            Exception? last = null;
            for (var attempt = 0; attempt < 10; attempt++)
            {
                var candidate = FindFreePort();
                var listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{candidate}/");
                try
                {
                    listener.Start();
                    _listener = listener;
                    Port = candidate;
                    _loop = Task.Run(AcceptLoopAsync);
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    try { listener.Close(); } catch { /* ignore */ }
                }
            }
            throw new InvalidOperationException("Could not bind a loopback HttpListener after multiple attempts", last);
        }

        public void OnMethod(string method, Func<JsonElement, object> responder) => _responders[method] = responder;

        /// <summary>Sends a raw server frame immediately after the WebSocket is
        /// accepted, before reading anything from the client. Used for the
        /// connect.challenge event that gates the client's connect request.</summary>
        public void SendGreetingOnAccept(string frame) => _greeting = frame;

        /// <summary>Accept later sockets without the challenge, holding the
        /// handshake until the test sends it.</summary>
        public void WithholdGreetingOnAccept() => _greeting = null;

        /// <summary>Resolves when the next client WebSocket is accepted.
        /// Register before triggering the reconnect.</summary>
        public Task WaitForNextSocketAsync()
        {
            var awaiter = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _socketAcceptedAwaiter, awaiter);
            return awaiter.Task;
        }

        /// <summary>Challenge frame sent on accept in the handshake; also sent
        /// manually mid-connection by the withheld-handshake trace tests.</summary>
        public const string ChallengeFrame =
            "{\"type\":\"event\",\"event\":\"connect.challenge\",\"payload\":{\"nonce\":\"trace-challenge\",\"ts\":1785824000000}}";

        /// <summary>Makes the server capture requests for a method but send no
        /// response, so the client's pending request stays open. Used to
        /// withhold hello-ok deterministically instead of an unregistered
        /// responder's auto-{} reply (whose client-side handling is untested).</summary>
        public void SilenceMethod(string method) => _silentMethods.Add(method);

        /// <summary>Sends a raw server frame on the current client socket
        /// (used to deliver the challenge and hello-ok mid-connection).</summary>
        public async Task SendTextToCurrentSocketAsync(string frame)
        {
            var socket = Volatile.Read(ref _currentSocket);
            if (socket is null || socket.State != WebSocketState.Open)
                throw new InvalidOperationException("No open client socket to send on.");
            var bytes = Encoding.UTF8.GetBytes(frame);
            await socket.SendAsync(
                new ArraySegment<byte>(bytes),
                WebSocketMessageType.Text,
                endOfMessage: true,
                CancellationToken.None);
        }

        /// <summary>Server-initiated abort of the current client socket,
        /// mirroring a hard network drop. Abort (not a graceful close): a
        /// close handshake would race the client's own close handling on the
        /// same socket.</summary>
        public void AbortCurrentSocket()
        {
            var socket = Volatile.Read(ref _currentSocket);
            socket?.Abort();
        }

        /// <summary>Server-initiated one-way Close frame on the current
        /// client socket (mirrors a gateway-restart disconnect). Half-close
        /// only: CloseOutputAsync sends the Close frame without waiting for
        /// the client's ack, so the client observes a deterministic in-band
        /// drop and its real auto-reconnect path takes over.</summary>
        public async Task CloseOutputOnCurrentSocketAsync(string reason)
        {
            var socket = Volatile.Read(ref _currentSocket);
            if (socket is null || socket.State != WebSocketState.Open)
                throw new InvalidOperationException("No open client socket to close.");
            await socket.CloseOutputAsync(
                WebSocketCloseStatus.EndpointUnavailable,
                reason,
                CancellationToken.None);
        }

        /// <summary>
        /// Installs the #1418 handshake: sends connect.challenge on accept and
        /// answers the client's connect request with a minimal valid hello-ok
        /// (protocol 4). Required because the operator readiness gate now
        /// demands a completed handshake before application RPCs.
        /// </summary>
        public void EnableHandshake()
        {
            // Same wire shape as the challenge frames used by
            // OpenClawGatewayClientTests. Serialized as a literal because
            // `event` is a C# keyword and cannot be an anonymous-type member;
            // the loopback responder never validates timestamp freshness, so a
            // fixed ts keeps the frame deterministic.
            SendGreetingOnAccept(
                """
                {"type":"event","event":"connect.challenge","payload":{"nonce":"rt-challenge","ts":1785824000000}}
                """);
            OnMethod("connect", _ => new { type = "hello-ok", protocol = 4 });
        }

        public IEnumerable<string> AllFrames
        {
            get
            {
                foreach (var f in _frames) yield return f.Frame;
            }
        }

        /// <summary>Returns the captured request frame for the Nth occurrence of a method.</summary>
        public string FrameFor(string method, int occurrence = 0)
        {
            if (TryGetFrame(method, occurrence, out var frame))
                return frame;
            throw new InvalidOperationException($"No captured frame for method '{method}' occurrence {occurrence}");
        }

        /// <summary>Waits for the Nth occurrence of a method's request frame to arrive.</summary>
        public async Task<string> WaitFrameAsync(string method, int occurrence, int timeoutMs)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (TryGetFrame(method, occurrence, out var frame))
                    return frame;
                await Task.Delay(25);
            }
            throw new InvalidOperationException($"Timed out waiting for method '{method}' occurrence {occurrence}");
        }

        public bool HasFrame(string method) => TryGetFrame(method, occurrence: 0, out _);

        public int FrameCount(string method)
        {
            var count = 0;
            foreach (var f in _frames)
            {
                if (f.Method == method) count++;
            }
            return count;
        }

        private bool TryGetFrame(string method, int occurrence, out string frame)
        {
            var seen = 0;
            foreach (var f in _frames)
            {
                if (f.Method != method) continue;
                if (seen == occurrence) { frame = f.Frame; return true; }
                seen++;
            }
            frame = "";
            return false;
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested && _listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { return; }

                if (!ctx.Request.IsWebSocketRequest)
                {
                    ctx.Response.StatusCode = 400;
                    ctx.Response.Close();
                    continue;
                }

                _ = Task.Run(() => ServeAsync(ctx));
            }
        }

        private async Task ServeAsync(HttpListenerContext ctx)
        {
            WebSocketContext wsCtx;
            try { wsCtx = await ctx.AcceptWebSocketAsync(subProtocol: null); }
            catch { return; }

            var socket = wsCtx.WebSocket;
            Volatile.Write(ref _currentSocket, socket);
            Interlocked.Exchange(ref _socketAcceptedAwaiter, null)?.TrySetResult(socket);
            var greeting = _greeting;
            if (!string.IsNullOrEmpty(greeting))
            {
                var greetingBytes = Encoding.UTF8.GetBytes(greeting);
                await socket.SendAsync(
                    new ArraySegment<byte>(greetingBytes),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    CancellationToken.None);
            }
            var buffer = new byte[16 * 1024];
            var sb = new StringBuilder();

            try
            {
                if (_sendHandshakeChallenge)
                    await SendHandshakeChallengeAsync(socket);

                while (socket.State == WebSocketState.Open && !_cts.IsCancellationRequested)
                {
                    sb.Clear();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), _cts.Token);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                            return;
                        }
                        sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                    }
                    while (!result.EndOfMessage);

                    await HandleFrameAsync(socket, sb.ToString());
                }
            }
            catch (OperationCanceledException) { /* shutting down */ }
            catch { /* client closed */ }
        }

        private async Task HandleFrameAsync(WebSocket socket, string frame)
        {
            string? id = null, method = null;
            JsonElement parameters = default;
            try
            {
                using var doc = JsonDocument.Parse(frame);
                var root = doc.RootElement;
                if (root.TryGetProperty("type", out var t) && t.GetString() != "req") return;
                id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                method = root.TryGetProperty("method", out var mEl) ? mEl.GetString() : null;
                if (root.TryGetProperty("params", out var p)) parameters = p.Clone();
            }
            catch { return; }

            if (method is null || id is null) return;

            _frames.Enqueue((method, frame));

            if (_silentMethods.Contains(method)) return;

            object payload = _responders.TryGetValue(method, out var responder)
                ? responder(parameters)
                : new { };

            var response = payload is LoopbackResponse loopbackResponse
                ? loopbackResponse.Ok
                    ? JsonSerializer.Serialize(new { type = "res", id, ok = true, payload = loopbackResponse.Payload })
                    : JsonSerializer.Serialize(new { type = "res", id, ok = false, error = loopbackResponse.Error })
                : JsonSerializer.Serialize(new { type = "res", id, ok = true, payload });
            var bytes = Encoding.UTF8.GetBytes(response);
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        }

        private static async Task SendHandshakeChallengeAsync(WebSocket socket)
        {
            var challenge = JsonSerializer.Serialize(new
            {
                type = "event",
                @event = "connect.challenge",
                payload = new
                {
                    nonce = "test-nonce",
                    ts = 1700000000000L
                }
            });
            var bytes = Encoding.UTF8.GetBytes(challenge);
            await socket.SendAsync(
                new ArraySegment<byte>(bytes),
                WebSocketMessageType.Text,
                endOfMessage: true,
                CancellationToken.None);
        }

        private static int FindFreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }

    private sealed record LoopbackResponse(bool Ok, object? Payload = null, object? Error = null)
    {
        public static LoopbackResponse Fail(string error) => new(false, Error: error);

        /// <summary>A structured rejection, the shape a real Gateway sends: <c>error: { code, message }</c>.</summary>
        public static LoopbackResponse Reject(string code, string message) => new(false, Error: new { code, message });
    }
}
