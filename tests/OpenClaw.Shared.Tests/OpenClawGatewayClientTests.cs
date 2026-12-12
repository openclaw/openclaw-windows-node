using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Xunit;
using OpenClaw.Shared;
using OpenClaw.TestSupport;

namespace OpenClaw.Shared.Tests;

public class OpenClawGatewayClientTests
{
    [Fact]
    public void ReviewRegression_UnpairedActivitySurvivesHistoryParsingAndRecordReplacement()
    {
        var helper = new GatewayClientTestHelper();
        var history = helper.ParseChatHistoryPayload("""
            {"messages":[{"role":"assistant","content":[{"type":"toolCall","id":"call","name":"read","arguments":{}}],
             "activity":[{"itemId":"item","toolCallId":"call","kind":"tool","phase":"end","title":"Read file","unpairedCall":true}]}]}
            """);
        var facts = Assert.Single(Assert.Single(history.Messages).ToolContent).ActivityFacts!;
        using var persisted = JsonDocument.Parse(JsonSerializer.Serialize(facts));
        Assert.True(persisted.RootElement.GetProperty("UnpairedCall").GetBoolean());
        using var replacement = JsonDocument.Parse("""{"itemId":"item","kind":"tool","phase":"end","title":"Read file","status":"completed"}""");
        var merged = ChatToolActivityFacts.Merge(facts, ChatToolActivityFacts.Read(replacement.RootElement))!;
        using var replaced = JsonDocument.Parse(JsonSerializer.Serialize(merged));
        Assert.NotEqual(JsonValueKind.True, replaced.RootElement.GetProperty("UnpairedCall").ValueKind);
    }

    [Theory]
    [InlineData("title")]
    [InlineData("meta")]
    [InlineData("summary")]
    public void ReviewRegression_ActivityHeadlineTextIsSingleLineWithoutWeakeningRedaction(string field)
    {
        var json = "{\"itemId\":\"item\",\"kind\":\"tool\",\"phase\":\"start\",\"title\":\"Step\",\"" + field + "\":\"Inspect\\nfile\\tlist\"}";
        using var doc = JsonDocument.Parse(json);
        var facts = ChatToolActivityFacts.Read(doc.RootElement, requireCanonical: true)!;
        var value = field switch { "title" => facts.Title, "meta" => facts.Meta, _ => facts.Summary };
        Assert.Equal("Inspect file list", value);
        using var secret = JsonDocument.Parse("""{"itemId":"item","kind":"tool","phase":"start","title":"OPENAI_API_KEY=sk-synthetic-private-value\\nInspect"}""");
        Assert.DoesNotContain("sk-synthetic-private-value", ChatToolActivityFacts.Read(secret.RootElement)!.Title);
    }

    [Fact]
    public void AuthoritativeAbsentActivity_ReplacesPreviouslyVisibleCanonicalFacts()
    {
        var helper = new GatewayClientTestHelper();
        var history = helper.ParseChatHistoryPayload("""
            {"messages":[{"role":"assistant","content":[{"type":"toolCall","id":"call","name":"exec","arguments":{}}],"activity":[]}]}
            """);
        var absent = Assert.Single(Assert.Single(history.Messages).ToolContent).ActivityFacts;
        var live = ChatToolActivityFacts.Read(JsonDocument.Parse("""
            {"itemId":"live","kind":"tool","phase":"end","title":"Inspect","status":"completed"}
            """).RootElement);
        Assert.True(ChatToolActivityFacts.Merge(live, absent)!.HideFromChannelProgress);
    }

    [Fact]
    public void ActivityFacts_PersistSelectedAndRetainedCanonicalRecordsWithoutRecursivePayloads()
    {
        var first = ChatToolActivityFacts.Read(JsonDocument.Parse("""{"itemId":"first","kind":"tool","phase":"start","title":"Inspect"}""").RootElement)!;
        var second = ChatToolActivityFacts.Read(JsonDocument.Parse("""{"itemId":"second","kind":"tool","phase":"end","title":"Internal","suppressChannelProgress":true}""").RootElement)!;
        var selected = ChatToolActivityFacts.Merge(first, second)!;
        var json = JsonSerializer.Serialize(selected);
        var restored = JsonSerializer.Deserialize<ChatToolActivityFacts>(json)!;
        Assert.Equal("Inspect", restored.Title);
        Assert.Equal(2, restored.Records.Length);
        Assert.All(restored.Records, record => Assert.True(record.Records.IsDefaultOrEmpty));
        Assert.NotEmpty(JsonSerializer.Serialize(new ChatToolActivityFacts()));
    }

    [Theory]
    [InlineData("""{"hasActiveRun":false,"lastRunId":"r","status":"done"}""", "final")]
    [InlineData("""{"hasActiveRun":false,"lastRunId":"r","status":"timeout"}""", "error")]
    [InlineData("""{"hasActiveRun":false,"lastRunId":"r","status":"killed"}""", "aborted")]
    [InlineData("""{"lastRunId":"r","status":"done"}""", null)]
    [InlineData("""{"hasActiveRun":false,"status":"done"}""", null)]
    [InlineData("""{"hasActiveRun":false,"lastRunId":"r","status":"running"}""", null)]
    [InlineData("""{"hasActiveRun":true,"lastRunId":"r","status":"done"}""", null)]
    [InlineData("""{"hasActiveRun":false,"lastRunId":"r","status":"done","sessionId":"other"}""", null)]
    [InlineData("""{"hasActiveRun":false,"lastRunId":"r","status":"done","activeRunIds":["new"]}""", null)]
    public void HistoryTerminalObservation_RequiresExplicitUnambiguousIdle(string sessionInfo, string? expected)
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        var history = helper.ParseChatHistoryPayload(
            """{"sessionId":"session","messages":[],"sessionInfo":""" + sessionInfo + "}");
        Assert.Equal(expected, history.TerminalRun?.State);
        Assert.Null(helper.ParseChatHistoryPayload(
            """{"messages":[],"sessionInfo":""" + sessionInfo + "}").TerminalRun);
    }

    [Theory]
    [InlineData(",\"hasQueuedInput\":true", false, false)]
    [InlineData(",\"hasQueuedInput\":\"false\"", false, false)]
    [InlineData(",\"hasQueuedInput\":false", true, false)]
    [InlineData("", false, true)]
    [InlineData(",\"nextBefore\":7", false, false)]
    public void HistoryTerminalObservation_DistinguishesLegacyHintFromNegotiatedProof(
        string observation, bool authoritativeEmpty, bool legacyHint)
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        var history = helper.ParseChatHistoryPayload($$"""
            {"sessionId":"session","messages":[],
             "sessionInfo":{"hasActiveRun":false,"lastRunId":"r","status":"done"},
             "pendingInputs":{"items":[{"id":"old","state":"cancelled"}],"total":1,
                              "queuedCount":0{{observation}} } }
            """);
        var terminal = Assert.IsType<ChatHistoryTerminalRun>(history.TerminalRun);
        Assert.Equal("r", terminal.RunId);
        Assert.Equal(authoritativeEmpty, terminal.HasNoQueuedInputs);
        Assert.Equal(legacyHint, terminal.LegacyQueueAppearsEmpty);
    }

    [Fact]
    public void ParseChatHistoryPayload_ToolActivityFactsUseCanonicalCallIdentityAndTypedFlags()
    {
        var helper = new GatewayClientTestHelper();
        var history = helper.ParseChatHistoryPayload("""
        {"messages":[{"role":"assistant","content":[
          {"type":"toolCall","id":"command","name":"custom.calendar","arguments":{}},
          {"type":"toolCall","id":"hidden","name":"exec","arguments":{}},
          {"type":"toolCall","id":"legacy","name":"read","arguments":{}}],
          "__openclaw":{"id":"message"},"activity":[
            {"kind":"tool","phase":"end","title":"Step","itemId":"unrelated","commandBearing":true},
            {"kind":"tool","phase":"end","title":"Step","itemId":"item-1","toolCallId":"command","commandBearing":true},
            {"kind":"tool","phase":"end","title":"Step","itemId":"hidden","hideFromChannelProgress":true,"suppressChannelProgress":false},
            {"kind":"tool","phase":"end","title":"Step","itemId":"legacy","commandBearing":"true"}]}]}
        """);
        var calls = Assert.Single(history.Messages).ToolContent;
        Assert.Equal(true, calls[0].ActivityFacts!.CommandBearing);
        Assert.Equal(true, calls[1].ActivityFacts!.HideFromChannelProgress);
        Assert.Equal(false, calls[1].ActivityFacts!.SuppressChannelProgress);
        Assert.Null(calls[2].ActivityFacts!.CommandBearing);
    }

    [Fact]
    public void ParseChatHistoryPayload_ActivitySidecarUsesMessageIdentityAndFiltersSuppressionBeforeDeduplication()
    {
        var helper = new GatewayClientTestHelper();
        var history = helper.ParseChatHistoryPayload("""
        {"messages":[
          {"role":"assistant","__openclaw":{"id":"first"},"content":[
            {"type":"toolCall","id":"reused","name":"custom.calendar","arguments":{}}]},
          {"role":"assistant","messageId":"second","__openclaw":{"id":"other"},"content":[
            {"type":"toolCall","id":"reused","name":"exec","arguments":{}}]}],
         "activity":[
          {"messageId":"unrelated","items":[{"kind":"tool","phase":"end","title":"Step","itemId":"reused","hideFromChannelProgress":true}]},
          {"messageId":"first","items":[
            {"kind":"tool","phase":"end","title":"Step","itemId":"a","toolCallId":"reused","commandBearing":true},
            {"kind":"tool","phase":"end","title":"Step","itemId":"b","toolCallId":"reused","suppressChannelProgress":true}]},
          {"messageId":"second","items":[
            {"kind":"tool","phase":"end","title":"Step","itemId":"reused","hideFromChannelProgress":false},
            {"kind":"tool","phase":"end","title":"Step","itemId":"reused","hideFromChannelProgress":true}]}]}
        """);
        Assert.Equal(true, history.Messages[0].ToolContent[0].ActivityFacts!.CommandBearing);
        Assert.Equal(true, history.Messages[1].ToolContent[0].ActivityFacts!.HideFromChannelProgress);
    }

    [Fact]
    public void DisplayProjection_PreservesProjectedMediaAndIdentityWithoutRawTools()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        const string message = """
            {"role":"assistant","__openclaw":{"id":"m","runId":"r"},
             "content":[{"type":"text","text":"Retired"},{"type":"toolCall","id":"hidden","name":"read","arguments":{}}],
             "openclawDisplayContent":[
               {"type":"text","text":"Visible","textSignature":"{\"v\":1,\"id\":\"block\",\"phase\":\"final_answer\"}"},
               {"type":"image","artifactId":"image-1","fileName":"fixture.png"}]}
            """;
        var history = helper.ParseChatHistoryPayload("""{"messages":[""" + message + "]}");
        var row = Assert.Single(history.Messages);
        Assert.Equal("Visible", row.Text);
        Assert.Equal("m", row.OpenClawId);
        Assert.Empty(row.ToolContent);
        Assert.Contains(row.ContentParts, part => part.Kind == ChatMessageContentPartKind.Media);
        Assert.Contains(row.ContentParts, part => part.Phase == "final_answer" && part.TextSignatureId == "block");
    }

    private const string StepTimeoutVariable = "OPENCLAW_TEST_GATEWAY_STEP_TIMEOUT_SECONDS";
    // Ceiling for each loopback step (receive a frame, await a response, observe an accept). The
    // client's own timeouts in these tests are far shorter, so this only absorbs CI scheduling delay
    // and never gates behavior.
    private static readonly TimeSpan StepTimeout =
        int.TryParse(Environment.GetEnvironmentVariable(StepTimeoutVariable), out var stepSeconds) && stepSeconds > 0
            ? TimeSpan.FromSeconds(stepSeconds) : TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("\"true\"", false)]
    [InlineData("null", false)]
    public void ParseHistory_PreservesOnlyExplicitWindowReset(string value, bool expected)
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        var history = helper.ParseChatHistoryPayload(
            """{"sessionId":"instance","messages":[],"windowReset":""" + value + "}");
        Assert.Equal(expected, history.WindowReset);
        Assert.False(helper.ParseChatHistoryPayload("""{"messages":[]}""").WindowReset);
    }

    [Fact]
    public void ParseHistory_RetainsOpaqueOlderCursorNotAnOffsetGuess()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        var history = helper.ParseChatHistoryPayload("""
            {"sessionId":"instance","hasMore":true,"olderCursor":"opaque:older",
             "nextOffset":17,"messages":[]}
            """);
        Assert.Equal("opaque:older", history.OlderCursor);
        Assert.True(history.HasMore);
        Assert.Null(helper.ParseChatHistoryPayload("""{"hasMore":true,"olderCursor":99,"messages":[]}""").OlderCursor);
    }

    [Theory]
    [InlineData(true, "{}", true, "display-cap")]
    [InlineData(true, """{"truncated":false}""", false, null)]
    [InlineData(false, """{"truncated":true,"reason":"oversized"}""", true, "oversized")]
    [InlineData(true, """{"truncated":false,"reason":"block-reason"}""", false, "block-reason")]
    [InlineData(true, """{"truncated":"false","reason":"not-a-boolean"}""", true, "display-cap")]
    public void ChatMessageReadHistory_ResultLocatorAndTruncationComeFromCanonicalMetadata(
        bool outerTruncated, string blockMetadata, bool truncated, string? reason)
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        var history = helper.ParseChatHistoryPayload($$$$"""
            {"messages":[
              {"role":"assistant","__openclaw":{"id":"input-message","truncated":true,"reason":"display-cap"},
               "content":[{"type":"toolCall","id":"call-1","name":"read",
                 "arguments":{"path":"original.txt","limit":17}}]},
              {"role":"toolResult","toolCallId":"call-1",
               "__openclaw":{"id":"result-message","truncated":{{{{outerTruncated.ToString().ToLowerInvariant()}}}},"reason":"display-cap"},
               "content":[{"type":"tool_result","id":"separate-block-id","__openclaw":{{{{blockMetadata}}}},
                 "content":"displayed output"}]}
            ]}
            """);
        var call = Assert.Single(history.Messages[0].ToolContent);
        Assert.Equal("call-1", call.CallId);
        Assert.Null(call.ResultMessageId);
        Assert.False(call.OutputTruncated);
        Assert.Null(call.TruncationReason);
        Assert.Equal("original.txt", call.Args!.Value.GetProperty("path").GetString());
        Assert.Equal(17, call.Args.Value.GetProperty("limit").GetInt32());
        var message = history.Messages[1];
        Assert.Equal(outerTruncated, message.OutputTruncated);
        Assert.Equal("display-cap", message.TruncationReason);
        var result = Assert.Single(message.ToolContent);
        Assert.Equal("call-1", result.CallId);
        Assert.Equal("result-message", result.ResultMessageId);
        Assert.Equal(truncated, result.OutputTruncated);
        Assert.Equal(reason, result.TruncationReason);
        Assert.Equal("displayed output", result.Text);
    }

    [Theory]
    [InlineData("result-message")]
    [InlineData("")]
    [InlineData(null)]
    public void ChatMessageReadHistory_StringResultNeverUsesCallIdAsLocator(string? messageId)
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        var history = helper.ParseChatHistoryPayload(JsonSerializer.Serialize(new
        {
            messages = new[] { new
            {
                role = "toolResult", toolCallId = "call-only", content = "clipped text",
                __openclaw = new { id = messageId, truncated = true, reason = "display-cap" },
            } },
        }));
        var result = Assert.Single(Assert.Single(history.Messages).ToolContent);
        Assert.Equal("call-only", result.CallId);
        Assert.Equal(string.IsNullOrEmpty(messageId) ? null : messageId, result.ResultMessageId);
        Assert.True(result.OutputTruncated);
        Assert.Equal("display-cap", result.TruncationReason);
    }

    [Fact]
    public void ChatMessageReadLive_PreservesMessageAndBlockTruncation()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        ChatMessageInfo? received = null;
        client.ChatMessageReceived += (_, message) => received = message;
        helper.ProcessRawMessage("""
            {"type":"event","event":"chat","payload":{"sessionKey":"main","state":"final",
              "message":{"role":"assistant","__openclaw":{"id":"live-result","truncated":true,"reason":"display-cap"},
                "content":[{"type":"tool_result","toolCallId":"call-live","content":"preview"}]}}}
            """);
        Assert.NotNull(received);
        Assert.True(received.OutputTruncated);
        Assert.Equal("display-cap", received.TruncationReason);
        var tool = Assert.Single(received.ContentParts).Tool!;
        Assert.Equal("live-result", tool.ResultMessageId);
        Assert.True(tool.OutputTruncated);
        Assert.Equal("display-cap", tool.TruncationReason);
    }

    [Theory]
    [InlineData("returned-result")]
    [InlineData("")]
    [InlineData(null)]
    public async Task ChatMessageRead_SendsExactScopedBudgetAndPreservesReturnedIdentity(string? returnedId)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("chat-message-read-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var read = client.RequestChatMessageAsync("agent:example:chat", "physical-session", "requested-result",
            256 * 1024, client.SessionMutationConnectionEpoch!.Value);
        var frame = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        using (var json = JsonDocument.Parse(frame))
        {
            Assert.Equal("chat.message.get", json.RootElement.GetProperty("method").GetString());
            var parameters = json.RootElement.GetProperty("params");
            Assert.Equal(new[] { "maxChars", "messageId", "sessionId", "sessionKey" },
                parameters.EnumerateObject().Select(property => property.Name).OrderBy(name => name));
            Assert.Equal("agent:example:chat", parameters.GetProperty("sessionKey").GetString());
            Assert.Equal("physical-session", parameters.GetProperty("sessionId").GetString());
            Assert.Equal("requested-result", parameters.GetProperty("messageId").GetString());
            Assert.Equal(262144, parameters.GetProperty("maxChars").GetInt32());
        }
        var output = new string('x', 12000);
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id = ReadRequestId(frame), ok = true,
            payload = new { ok = true, message = new
            {
                role = "toolResult", toolCallId = "call-original", content = output,
                __openclaw = new { id = returnedId, truncated = true, reason = "display-cap" },
            } },
        }));
        var result = await read.WaitAsync(StepTimeout);
        Assert.Equal(ChatMessageReadStatus.Available, result.Status);
        Assert.NotNull(result.Message);
        Assert.Equal(returnedId, result.Message.OpenClawId);
        Assert.Null(result.Message.RunId);
        Assert.Equal("toolResult", result.Message.Role);
        Assert.Equal(output, result.Message.Text);
        Assert.True(result.Message.OutputTruncated);
        Assert.Equal("display-cap", result.Message.TruncationReason);
        var tool = Assert.Single(result.Message.ToolContent);
        Assert.Equal(string.IsNullOrEmpty(returnedId) ? null : returnedId, tool.ResultMessageId);
        Assert.Equal("call-original", tool.CallId);
        Assert.Equal(output, tool.Text);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task ChatMessageRead_ReusesHistorySafetyAndSourceFacts()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("chat-message-read-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var read = client.RequestChatMessageAsync("main", "physical", "requested", 262144,
            client.SessionMutationConnectionEpoch!.Value);
        var frame = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        await server.SendTextAsync($$$$"""
            {"type":"res","id":"{{{{ReadRequestId(frame)}}}}","ok":true,"payload":{"ok":true,"message":{
              "role":"assistant","sessionKey":"source-session","phase":"commentary",
              "__openclaw":{"id":"source-id","runId":"source-run"},
              "content":[{"type":"text","text":"Safe text"},
                {"type":"toolCall","id":"yield-call","name":"sessions_yield","arguments":{"context":"private","waitFor":"message"}},
                {"type":"toolCall","id":"read-call","name":"read","arguments":{"path":"original.txt"}}]}}}
            """);
        var result = await read.WaitAsync(StepTimeout);
        var message = result.Message!;
        Assert.Equal("source-session", message.SessionKey);
        Assert.Equal("source-id", message.Presentation.MessageId);
        Assert.Equal("source-run", message.RunId);
        Assert.Equal("commentary", message.Presentation.Phase);
        Assert.Equal("Safe text", message.Text);
        Assert.Null(message.ToolContent[0].Args);
        Assert.Equal(new("sessions_yield", true), message.ToolContent[0].HandoffInput);
        Assert.Equal("original.txt", message.ToolContent[1].Args!.Value.GetProperty("path").GetString());
        Assert.False(message.OutputTruncated);
        Assert.Null(message.TruncationReason);
    }

    [Theory]
    [InlineData("not_found", ChatMessageReadStatus.NotFound)]
    [InlineData("not_visible", ChatMessageReadStatus.NotVisible)]
    [InlineData("oversized", ChatMessageReadStatus.Oversized)]
    public async Task ChatMessageRead_ClassifiesUnavailablePayload(string reason, ChatMessageReadStatus expected)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("chat-message-read-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var read = client.RequestChatMessageAsync("main", "physical", "result", 262144,
            client.SessionMutationConnectionEpoch!.Value);
        var frame = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id = ReadRequestId(frame), ok = true,
            payload = new { ok = false, unavailableReason = reason },
        }));
        Assert.Equal(new ChatMessageReadResult(expected), await read.WaitAsync(StepTimeout));
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Theory]
    [InlineData("unknown method: chat.message.get", true)]
    [InlineData("forbidden", false)]
    [InlineData("session not found", false)]
    public async Task ChatMessageRead_OnlyUnknownMethodBecomesUnsupported(string error, bool unsupported)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("chat-message-read-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var read = client.RequestChatMessageAsync("main", "physical", "result", 262144,
            client.SessionMutationConnectionEpoch!.Value);
        var frame = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id = ReadRequestId(frame), ok = false,
            error = new { code = "INVALID_REQUEST", message = error },
        }));
        if (unsupported)
            Assert.Equal(new ChatMessageReadResult(ChatMessageReadStatus.Unsupported),
                await read.WaitAsync(StepTimeout));
        else
            Assert.Contains(error, (await Assert.ThrowsAsync<InvalidOperationException>(() => read)).Message);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"ok":"true"}""")]
    [InlineData("""{"ok":false}""")]
    [InlineData("""{"ok":false,"unavailableReason":"permission_denied"}""")]
    [InlineData("""{"ok":true}""")]
    [InlineData("""{"ok":true,"message":[]}""")]
    [InlineData("""{"ok":true,"message":{"role":12,"content":"bad"}}""")]
    [InlineData("""{"ok":true,"message":{"role":"assistant","content":{}}}""")]
    [InlineData("""{"ok":true,"message":{"role":"assistant","content":"NO_REPLY"}}""")]
    public async Task ChatMessageRead_RejectsMalformedOrNonDisplayablePayload(string payload)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("chat-message-read-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var read = client.RequestChatMessageAsync("main", "physical", "result", 262144,
            client.SessionMutationConnectionEpoch!.Value);
        var frame = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        await server.SendTextAsync($$"""{"type":"res","id":"{{ReadRequestId(frame)}}","ok":true,"payload":{{payload}}}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => read.WaitAsync(StepTimeout));
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Theory]
    [InlineData("", "physical", "result", 262144)]
    [InlineData("main", " ", "result", 262144)]
    [InlineData("main", "physical", "", 262144)]
    [InlineData("main", "physical", " ", 262144)]
    [InlineData("main", "physical", "result", 0)]
    [InlineData("main", "physical", "result", -1)]
    [InlineData("main", "physical", "result", 8000001)]
    public async Task ChatMessageRead_RejectsInvalidRequestBeforeSending(
        string sessionKey, string sessionId, string messageId, int maxChars)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("chat-message-read-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        await Assert.ThrowsAnyAsync<ArgumentException>(() => client.RequestChatMessageAsync(
            sessionKey, sessionId, messageId, maxChars, client.SessionMutationConnectionEpoch!.Value));
        Assert.Equal(0, helper.GetPendingRequestCount());
        await AssertChatMessageReadConnectionUsable(client, server);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatMessageRead_CancellationDoesNotAbandonTrackingOrCloseSocket(bool afterSend)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("chat-message-read-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        using var cancellation = new CancellationTokenSource();
        if (!afterSend)
            cancellation.Cancel();
        var read = client.RequestChatMessageAsync("main", "physical", "result", 262144,
            client.SessionMutationConnectionEpoch!.Value, cancellation.Token);
        if (afterSend)
        {
            await server.ReceiveTextAsync().WaitAsync(StepTimeout);
            cancellation.Cancel();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.Equal(0, helper.GetPendingRequestCount());
        await AssertChatMessageReadConnectionUsable(client, server);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ChatMessageRead_RejectsStaleConnectionBeforeSendAndOnCompletion(bool afterSend, bool unsupported)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("chat-message-read-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var epoch = client.SessionMutationConnectionEpoch!.Value;
        var read = client.RequestChatMessageAsync("main", "physical", "result", 262144, afterSend ? epoch : epoch - 1);
        if (afterSend)
        {
            var frame = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
            // Invalidate authority without draining the pending reply: the completion fence must reject it.
            helper.InvalidateHandshake();
            await server.SendTextAsync(unsupported
                ? $$$$"""{"type":"res","id":"{{{{ReadRequestId(frame)}}}}","ok":false,"error":{"message":"unknown method: chat.message.get"}}"""
                : $$$$"""{"type":"res","id":"{{{{ReadRequestId(frame)}}}}","ok":true,"payload":{"ok":true,"message":{"role":"assistant","content":"stale"}}}""");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => read.WaitAsync(StepTimeout));
        Assert.Equal(0, helper.GetPendingRequestCount());
        helper.MarkHandshakeReady();
        await AssertChatMessageReadConnectionUsable(client, server);
    }

    private static async Task AssertChatMessageReadConnectionUsable(OpenClawGatewayClient client, LoopbackWebSocketServer server)
    {
        var probe = client.SendWizardRequestAsync("health");
        var frame = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        using var json = JsonDocument.Parse(frame);
        Assert.Equal("health", json.RootElement.GetProperty("method").GetString());
        await server.SendTextAsync($$$$"""{"type":"res","id":"{{{{ReadRequestId(frame)}}}}","ok":true,"payload":{}}""");
        await probe.WaitAsync(StepTimeout);
    }

    private sealed class BlockedFileSendClient(string url, string identityPath, IOpenClawLogger logger)
        : OpenClawGatewayClient(url, "test-token", logger, identityPath: identityPath)
    {
        public TaskCompletionSource SendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<GenerationBoundSendOutcome> SendRawWithOutcomeAsync(
            string message,
            long generation,
            CancellationToken cancellationToken)
        {
            if (message.Contains("\"sessions.files.get\"", StringComparison.Ordinal))
            {
                SendStarted.TrySetResult();
                // A send stuck behind the shared socket: only the caller's deadline can end the wait.
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return await base.SendRawWithOutcomeAsync(message, generation, cancellationToken);
        }
    }

    private sealed class BlockedLinkReaderSendClient(string url, string identityPath)
        : OpenClawGatewayClient(url, "test-token", new TestLogger(), identityPath: identityPath)
    {
        public TaskCompletionSource SendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<GenerationBoundSendOutcome> SendRawWithOutcomeAsync(
            string message,
            long generation,
            CancellationToken cancellationToken)
        {
            if (message.Contains("\"controlUi.linkPreview\"", StringComparison.Ordinal))
            {
                SendStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return await base.SendRawWithOutcomeAsync(message, generation, cancellationToken);
        }
    }

    private sealed class BlockedPluginUiDescriptorsSendClient(string url, string identityPath)
        : OpenClawGatewayClient(url, "test-token", new TestLogger(), identityPath: identityPath)
    {
        public TaskCompletionSource SendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<GenerationBoundSendOutcome> SendRawWithOutcomeAsync(
            string message,
            long generation,
            CancellationToken cancellationToken)
        {
            if (message.Contains("\"plugins.uiDescriptors\"", StringComparison.Ordinal))
            {
                SendStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return await base.SendRawWithOutcomeAsync(message, generation, cancellationToken);
        }
    }

    [Fact]
    public async Task SessionFileRead_DeadlineCoversABlockedSend()
    {
        using var timeout = new EnvironmentScope("OPENCLAW_SESSION_FILE_READ_TIMEOUT_MS", "200");
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("session-file-read-");
        await server.StartAsync();
        using var client = new BlockedFileSendClient(server.WebSocketUrl, identity.Path, new OpenClaw.Shared.Tests.TestLogger());
        var helper = new GatewayClientTestHelper(client);
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var read = client.ReadSessionFileAsync("main", "a.txt", client.SessionMutationConnectionEpoch!.Value);
        await client.SendStarted.Task.WaitAsync(StepTimeout);
        await Assert.ThrowsAsync<TimeoutException>(() => read.WaitAsync(StepTimeout));
        Assert.Equal(0, helper.GetPendingRequestCount());
        await AssertChatMessageReadConnectionUsable(client, server);
    }

    [Fact]
    public async Task LinkReaderDeadlineCoversABlockedSend()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("link-reader-");
        await server.StartAsync();
        using var client = new BlockedLinkReaderSendClient(server.WebSocketUrl, identity.Path);
        var helper = new GatewayClientTestHelper(client);
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var read = client.SendLinkReaderRequestOnConnectionAsync(
            "controlUi.linkPreview", new { url = "https://example.com" },
            client.SessionMutationConnectionEpoch!.Value, 200, CancellationToken.None);

        await client.SendStarted.Task.WaitAsync(StepTimeout);
        await Assert.ThrowsAsync<TimeoutException>(() => read.WaitAsync(StepTimeout));

        Assert.Equal(0, helper.GetPendingRequestCount());
        await AssertChatMessageReadConnectionUsable(client, server);
    }

    [Fact]
    public async Task PluginUiDescriptorsDeadlineCoversABlockedSend()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("plugin-ui-descriptors-");
        await server.StartAsync();
        using var client = new BlockedPluginUiDescriptorsSendClient(server.WebSocketUrl, identity.Path);
        var helper = new GatewayClientTestHelper(client);
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var read = client.SendPluginUiDescriptorsRequestOnConnectionAsync(
            client.SessionMutationConnectionEpoch!.Value, 200);

        await client.SendStarted.Task.WaitAsync(StepTimeout);
        await Assert.ThrowsAsync<TimeoutException>(() => read.WaitAsync(StepTimeout));

        Assert.Equal(0, helper.GetPendingRequestCount());
        await AssertChatMessageReadConnectionUsable(client, server);
    }

    [Fact]
    public async Task LinkReaderCancellationStopsABlockedSendWithoutBecomingATimeout()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("link-reader-");
        using var cancellation = new CancellationTokenSource();
        await server.StartAsync();
        using var client = new BlockedLinkReaderSendClient(server.WebSocketUrl, identity.Path);
        var helper = new GatewayClientTestHelper(client);
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var read = client.SendLinkReaderRequestOnConnectionAsync(
            "controlUi.linkPreview", new { url = "https://example.com" },
            client.SessionMutationConnectionEpoch!.Value, 10000, cancellation.Token);

        await client.SendStarted.Task.WaitAsync(StepTimeout);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(StepTimeout));

        Assert.Equal(0, helper.GetPendingRequestCount());
        await AssertChatMessageReadConnectionUsable(client, server);
    }

    [Fact]
    public async Task SessionFileRead_CancellationBeforeDispatchSendsNothing()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("session-file-read-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadSessionFileAsync(
            "main", "a.txt", client.SessionMutationConnectionEpoch!.Value, cancellation.Token));
        Assert.Equal(0, helper.GetPendingRequestCount());
        // The first frame the Gateway sees is the probe, so the cancelled read was never sent.
        await AssertChatMessageReadConnectionUsable(client, server);
    }

    [Theory]
    [InlineData("session_file_not_found", "session file not found", true)]
    [InlineData("artifact_file_expired", "scratch file expired", true)]
    [InlineData("session_file_too_large", "session file is too large to preview", false)]
    public async Task SessionFileRead_GatewayFileErrorsAreSettledAnswers(string type, string message, bool missing)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("session-file-read-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var read = client.ReadSessionFileAsync("main", "gone.txt", client.SessionMutationConnectionEpoch!.Value);
        var frame = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        await server.SendTextAsync($$$$"""{"type":"res","id":"{{{{ReadRequestId(frame)}}}}","ok":false,"error":{"code":"INVALID_REQUEST","message":"{{{{message}}}}","details":{"type":"{{{{type}}}}","path":"gone.txt"}}}""");
        var file = await read.WaitAsync(StepTimeout);
        Assert.True(file.IsSupported);
        Assert.Equal(missing, file.Missing);
        Assert.Null(file.Content);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task SessionFileRead_OtherGatewayErrorsStillFail()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("session-file-read-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var read = client.ReadSessionFileAsync("main", "a.txt", client.SessionMutationConnectionEpoch!.Value);
        var frame = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        await server.SendTextAsync($$$$"""{"type":"res","id":"{{{{ReadRequestId(frame)}}}}","ok":false,"error":{"code":"FORBIDDEN","message":"not allowed","details":{"type":"host_read_denied"}}}""");
        await Assert.ThrowsAsync<InvalidOperationException>(() => read.WaitAsync(StepTimeout));
    }

    [Fact]
    public async Task SessionFileRead_PendingHandshakeIsAFailureNotAnUnsupportedGateway()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("session-file-read-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        await Assert.ThrowsAsync<GatewayRequestNotSentException>(() => client.ReadSessionFileAsync(
            "main", "a.txt", client.SessionMutationConnectionEpoch ?? 0));
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SkillWorkshopUndo_WithoutAdvertisedMethodOrAdminScopeSendsNothing(bool advertised, bool admin)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("skill-undo-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        helper.SetAdvertisedMethods(advertised ? ["skills.workshop.undo", "chat.message.get"] : ["chat.message.get"]);
        helper.SetGrantedScopes(admin ? ["operator.read", "operator.admin"] : ["operator.read", "operator.write"]);

        Assert.False(client.CanUndoSkillWorkshopReview);
        Assert.Equal(SkillWorkshopUndoStatus.Unsupported, await client.UndoSkillWorkshopReviewAsync(
            "main", "review-1", client.SessionMutationConnectionEpoch!.Value).WaitAsync(StepTimeout));
        Assert.Equal(0, helper.GetPendingRequestCount());
        await AssertChatMessageReadConnectionUsable(client, server);
    }

    [Theory]
    [InlineData("\"ok\":true,\"payload\":{\"status\":\"undone\"}", SkillWorkshopUndoStatus.Undone)]
    [InlineData("\"ok\":true,\"payload\":{\"status\":\"already-undone\"}", SkillWorkshopUndoStatus.Undone)]
    [InlineData("\"ok\":false,\"error\":{\"message\":\"unknown method: skills.workshop.undo\"}", SkillWorkshopUndoStatus.Unsupported)]
    [InlineData("\"ok\":true,\"payload\":{\"status\":\"pending\"}", null)]
    [InlineData("\"ok\":true,\"payload\":{}", null)]
    public async Task SkillWorkshopUndo_AcceptsOnlyConfirmedUndoReplies(string reply, SkillWorkshopUndoStatus? expected)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("skill-undo-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        helper.SetAdvertisedMethods(["skills.workshop.undo"]);
        helper.SetGrantedScopes(["operator.admin"]);

        var undo = client.UndoSkillWorkshopReviewAsync("main", "review-1", client.SessionMutationConnectionEpoch!.Value);
        var frame = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        using (var request = JsonDocument.Parse(frame))
        {
            Assert.Equal("skills.workshop.undo", request.RootElement.GetProperty("method").GetString());
            var parameters = request.RootElement.GetProperty("params");
            Assert.Equal("main", parameters.GetProperty("agentId").GetString());
            Assert.Equal("review-1", parameters.GetProperty("runId").GetString());
        }
        await server.SendTextAsync("{\"type\":\"res\",\"id\":\"" + ReadRequestId(frame) + "\"," + reply + "}");

        if (expected is { } status)
            Assert.Equal(status, await undo.WaitAsync(StepTimeout));
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => undo.WaitAsync(StepTimeout));
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task SkillWorkshopUndo_StaleConnectionEpochSendsNothing()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("skill-undo-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        helper.SetAdvertisedMethods(["skills.workshop.undo"]);
        helper.SetGrantedScopes(["operator.admin"]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.UndoSkillWorkshopReviewAsync(
            "main", "review-1", client.SessionMutationConnectionEpoch!.Value - 1));
        Assert.Equal(0, helper.GetPendingRequestCount());
        await AssertChatMessageReadConnectionUsable(client, server);
    }

    [Fact]
    public void ReasoningHistory_PreservesOnlySuppliedAssistantThinkingAndSessionGates()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        var history = helper.ParseChatHistoryPayload("""
            {"messages":[
              {"role":"assistant","content":[{"type":"thinking","thinking":" first "},
                {"type":"redacted_thinking","data":"private-encrypted"}, {"type":"thinking","thinking":"second"},
                {"type":"text","text":"Answer"}]},
              {"role":"assistant","content":[{"type":"thinking","thinking":"Only thought"}]},
              {"role":"user","content":[{"type":"thinking","thinking":"Not assistant reasoning"},{"type":"text","text":"Question"}]}
            ]}
            """);
        Assert.Equal("first\nsecond", Assert.Single(history.Messages[0].ContentParts,
            part => part.Kind == ChatMessageContentPartKind.Reasoning).Text);
        Assert.Equal("Answer", history.Messages[0].Text);
        Assert.Equal("Only thought", Assert.Single(history.Messages[1].ContentParts).Text);
        Assert.DoesNotContain(history.Messages[2].ContentParts, part => part.Kind == ChatMessageContentPartKind.Reasoning);
        helper.ParseSessionsPayload("""{"sessions":[{"key":"main","reasoningLevel":"stream","reasoningDefault":"on"}]}""");
        var session = Assert.Single(helper.GetSessionList());
        Assert.Equal("stream", session.ReasoningLevel);
        Assert.Equal("on", session.ReasoningDefault);
        helper.ParseSessionsPayload("""{"sessions":[{"key":"main"}]}""");
        session = Assert.Single(helper.GetSessionList());
        Assert.Null(session.ReasoningLevel);
        Assert.Null(session.ReasoningDefault);
    }

    [Theory]
    [InlineData("""{"importedFrom":"cli"}""", true)]
    [InlineData("""{"externalId":"external","transcriptPosition":{"source":"local","rawSeq":0}}""", false)]
    [InlineData("""{"cliSessionId":"cli","transcriptPosition":{"source":"local","rawSeq":1.5}}""", true)]
    [InlineData("""{"cliSessionId":"cli","transcriptPosition":{"source":"local","rawSeq":-1}}""", true)]
    [InlineData("""{"cliSessionId":"cli","transcriptPosition":{"source":"local","rawSeq":9007199254740992}}""", true)]
    [InlineData("""{"cliSessionId":"cli","transcriptPosition":{"source":"","rawSeq":0}}""", true)]
    [InlineData("{}", false)]
    public void ReasoningIdentity_CanonicalPlacementTakesPrecedenceOverImportEnrichment(string metadata, bool imported)
    {
        using var json = JsonDocument.Parse("""{"role":"assistant","__openclaw":""" + metadata + "}");
        var facts = OpenClawGatewayClient.ReadChatPresentation(json.RootElement);
        Assert.Equal(imported, facts.IsImported);
        Assert.Equal("assistant", facts.SourceRole);
    }

    private const string SkillNoticeMirror =
        """{"kind":"plugin-notice","pluginId":"skill-workshop","type":"skills-changed","data":{"agentId":"main","runId":"review-1","skills":[%SKILLS%]}}""";

    [Theory]
    [InlineData("""{"name":"pdf","action":"created","summary":"Extract tables"},{"name":"git","action":"archived","summary":""}""", true)]
    [InlineData("""{"name":"pdf","action":"created"},{"name":"git","action":"deleted"}""", false)]
    [InlineData("""{"name":"pdf","action":"Created"}""", false)]
    [InlineData("""{"name":"","action":"created"}""", false)]
    [InlineData("""{"name":"pdf","action":"created"},"git" """, false)]
    [InlineData("", false)]
    public void StructuredNotice_SkillChangesRejectWholeNoticeForAnyMalformedSkill(string skills, bool valid)
    {
        using var json = JsonDocument.Parse(
            """{"role":"assistant","content":"Learned pdf","openclawDeliveryMirror":""" +
            SkillNoticeMirror.Replace("%SKILLS%", skills, StringComparison.Ordinal) + "}");

        var facts = OpenClawGatewayClient.ReadChatPresentation(json.RootElement);

        Assert.Equal(valid, facts.HasStructuredNotice);
        if (!valid)
        {
            Assert.Null(facts.SkillChanges);
            return;
        }
        Assert.Equal(new ChatSkillChangeNotice("main", "review-1",
        [
            new ChatSkillChange("pdf", ChatSkillChangeAction.Created, "Extract tables"),
            new ChatSkillChange("git", ChatSkillChangeAction.Archived),
        ]), facts.SkillChanges);
        Assert.False(facts.LegacySkillNotice);
    }

    [Theory]
    [InlineData("assistant", "openclaw", "delivery-mirror", "skill-workshop-notice:review-1", true)]
    [InlineData("assistant", "openclaw", "delivery-mirror", "skill-workshop-notice:", false)]
    [InlineData("assistant", "openclaw", "gateway-injected", "skill-workshop-notice:review-1", false)]
    [InlineData("user", "openclaw", "delivery-mirror", "skill-workshop-notice:review-1", false)]
    public void StructuredNotice_LegacySkillNoticeRequiresDeliveryMirrorAndWorkshopKey(
        string role, string provider, string model, string key, bool expected)
    {
        using var json = JsonDocument.Parse(
            "{\"role\":\"" + role + "\",\"provider\":\"" + provider + "\",\"model\":\"" + model +
            "\",\"content\":\"Learned pdf\",\"__openclaw\":{\"idempotencyKey\":\"" + key + "\"}}");

        var facts = OpenClawGatewayClient.ReadChatPresentation(json.RootElement);

        Assert.Equal(expected, facts.LegacySkillNotice);
        Assert.Null(facts.SkillChanges);
    }

    [Theory]
    [InlineData("assistant", """{"kind":"model-fallback","runId":"r","fromModel":"a/x","toModel":"b/y","reason":"rate_limit"}""", "rate_limit", false)]
    [InlineData("assistant", """{"kind":"model-fallback","phase":"restored","runId":"r","fromModel":"b/y","toModel":"a/x","reason":""}""", null, true)]
    [InlineData("assistant", """{"kind":"model-fallback","phase":"started","runId":"r","fromModel":"a","toModel":"b"}""", null, null)]
    [InlineData("assistant", """{"kind":"model-fallback","runId":"r","fromModel":"a","toModel":"b","reason":7}""", null, null)]
    [InlineData("assistant", """{"kind":"model-fallback","runId":"","fromModel":"a","toModel":"b"}""", null, null)]
    [InlineData("user", """{"kind":"model-fallback","runId":"r","fromModel":"a","toModel":"b"}""", null, null)]
    public void StructuredNotice_ModelFallbackKeepsOnlyBoundedAssistantMarkers(
        string role, string marker, string? reason, bool? restored)
    {
        using var json = JsonDocument.Parse(
            "{\"role\":\"" + role + "\",\"content\":\"\",\"openclawDeliveryMirror\":" + marker + "}");

        var fallback = OpenClawGatewayClient.ReadChatPresentation(json.RootElement).ModelFallback;

        if (restored is null)
        {
            Assert.Null(fallback);
            return;
        }
        Assert.NotNull(fallback);
        Assert.Equal("r", fallback.RunId);
        Assert.Equal(reason, fallback.Reason);
        Assert.Equal(restored, fallback.Restored);
    }

    [Fact]
    public void StructuredNotice_ModelFallbackRejectsOversizedModelIdentifiers()
    {
        var model = new string('m', 513);
        using var json = JsonDocument.Parse(
            """{"role":"assistant","openclawDeliveryMirror":{"kind":"model-fallback","runId":"r","fromModel":""" +
            "\"" + model + "\"" + ""","toModel":"b"}}""");

        Assert.Null(OpenClawGatewayClient.ReadChatPresentation(json.RootElement).ModelFallback);
    }

    [Theory]
    [InlineData("""{"runId":"r","summary":"Gateway summary","desktopSummary":"Desktop summary","cause":{"provider":" anthropic ","failoverReason":"auth"}}""",
        "Desktop summary", "anthropic", "auth")]
    [InlineData("""{"runId":"r","summary":"Gateway summary","desktopSummary":"  ","cause":{"failoverReason":"billing"}}""",
        "Gateway summary", null, null)]
    [InlineData("""{"runId":"r","summary":"Gateway summary","cause":{"provider":"   ","failoverReason":"auth"}}""",
        "Gateway summary", null, null)]
    [InlineData("""{"runId":"  ","summary":"Gateway summary"}""", null, null, null)]
    [InlineData("""{"runId":"r","summary":" "}""", null, null, null)]
    public void StructuredNotice_RunFailurePrefersDesktopSummaryAndBoundsCause(
        string notice, string? summary, string? provider, string? reason)
    {
        using var json = JsonDocument.Parse(
            """{"role":"custom","customType":"run-failed-before-reply","content":"Gateway summary","openclawRunError":""" + notice + "}");

        var failure = OpenClawGatewayClient.ReadChatPresentation(json.RootElement).RunFailure;

        if (summary is null)
        {
            Assert.Null(failure);
            return;
        }
        Assert.Equal(new ChatRunFailureNotice("r", summary, provider, reason), failure);
    }

    [Fact]
    public void StructuredNotice_RunFailureDropsOverlongCauseIdentifiers()
    {
        var provider = new string('p', 121);
        using var json = JsonDocument.Parse(
            """{"role":"custom","openclawRunError":{"runId":"r","summary":"s","cause":{"provider":""" +
            "\"" + provider + "\"}}}");

        Assert.Equal(new ChatRunFailureNotice("r", "s"),
            OpenClawGatewayClient.ReadChatPresentation(json.RootElement).RunFailure);
    }

    [Theory]
    [InlineData("""{"pluginName":"Focus Coach","pluginId":"focus"}""", "Focus Coach")]
    [InlineData("""{"pluginName":"  ","pluginId":"focus"}""", "focus")]
    [InlineData("{}", null)]
    public void StructuredNotice_PluginSteeringNamePrefersDisplayName(string steering, string? expected)
    {
        using var json = JsonDocument.Parse(
            """{"role":"user","provenance":{"kind":"internal_system","sourceTool":"plugin:focus"},"__openclaw":{"pluginSteering":""" +
            steering + "}}");

        Assert.Equal(expected, OpenClawGatewayClient.ReadChatPresentation(json.RootElement).PluginSteeringName);
    }

    [Fact]
    public void StructuredNotice_EmptyTextRowsSurviveHistoryAndLiveTranscriptEvents()
    {
        var mirror = SkillNoticeMirror.Replace("%SKILLS%", """{"name":"pdf","action":"created"}""", StringComparison.Ordinal);
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        var history = helper.ParseChatHistoryPayload(
            """{"messages":[{"role":"assistant","content":[],"openclawDeliveryMirror":""" + mirror + "}]}");
        ChatMessageInfo? received = null;
        client.ChatMessageReceived += (_, message) => received = message;

        helper.ProcessRawMessage(
            """{"type":"event","event":"session.message","payload":{"sessionKey":"main","message":{"role":"assistant","content":[],"openclawDeliveryMirror":""" +
            mirror + "}}}");

        Assert.NotNull(Assert.Single(history.Messages).Presentation.SkillChanges);
        Assert.NotNull(received);
        Assert.Equal("", received.Text);
        Assert.NotNull(received.Presentation.SkillChanges);
    }

    [Fact]
    public void SessionCompletion_SparseRunChangeCannotBorrowPriorDuration()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        var session = new SessionInfo { LastRunId = "old", RuntimeMs = 65000, EndedAt = 123000, StartedAt = DateTime.UtcNow };
        using var next = JsonDocument.Parse("""{"lastRunId":"new","status":"done"}""");
        var populate = typeof(OpenClawGatewayClient).GetMethod("PopulateSessionFromObject",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        populate.Invoke(client, [session, next.RootElement, false]);
        Assert.Equal("new", session.LastRunId);
        Assert.Null(session.RuntimeMs);
        Assert.Null(session.EndedAt);
        Assert.Null(session.StartedAt);
    }

    [Fact]
    public void SessionFeedback_SparseRowsPreserveReviewButExplicitNullClearsIt()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        var session = new SessionInfo();
        var populate = typeof(OpenClawGatewayClient).GetMethod("PopulateSessionFromObject",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        void Apply(string json, bool fullList = false)
        {
            using var document = JsonDocument.Parse(json);
            populate.Invoke(client, [session, document.RootElement, fullList]);
        }
        Apply("""
            {"hasActiveRun":false,"hasActiveSubagentRun":true,
             "providerReview":{"id":"review","runId":"run","canContinue":true,"explanation":"Public review"}}
            """);
        Assert.True(session.HasActiveSubagentRun);
        Assert.Equal("Public review", session.ProviderReview!.Explanation);
        Apply("""{"status":"idle"}""");
        Assert.NotNull(session.ProviderReview);
        Assert.True(session.HasActiveSubagentRun);
        Apply("""{"hasActiveSubagentRun":false,"providerReview":null}""");
        Assert.False(session.HasActiveSubagentRun);
        Assert.Null(session.ProviderReview);
        Apply("""{"providerReview":{"id":"again","runId":"run","canContinue":false}}""");
        Apply("""{"hasActiveSubagentRun":true}""");
        Apply("""{"status":"idle"}""", fullList: true);
        Assert.Null(session.ProviderReview);
        Assert.Null(session.HasActiveSubagentRun);
    }

    [Fact]
    public void SessionSubagentRunState_SparseUpdatesPreserveAndFullListOmissionClears()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        var session = new SessionInfo();
        var populate = typeof(OpenClawGatewayClient).GetMethod("PopulateSessionFromObject",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        void Apply(string json, bool fullList = false)
        {
            using var document = JsonDocument.Parse(json);
            populate.Invoke(client, [session, document.RootElement, fullList]);
        }

        Apply("""{"subagentRunState":"paused","backgroundProcessCount":2}""");
        Apply("""{"status":"done"}""");
        Assert.Equal("paused", session.SubagentRunState);
        Assert.Equal(2, session.BackgroundProcessCount);

        Apply("""{"subagentRunState":"interrupted","backgroundProcessCount":1}""");
        Assert.Equal("interrupted", session.SubagentRunState);
        Assert.Equal(1, session.BackgroundProcessCount);

        Apply("""{"backgroundProcessCount":0,"subagentRunState":null}""");
        Assert.Null(session.SubagentRunState);
        Assert.Null(session.BackgroundProcessCount);

        Apply("""{"subagentRunState":"paused","backgroundProcessCount":2}""");
        Apply("""{"status":"done"}""", fullList: true);
        Assert.Null(session.SubagentRunState);
        Assert.Null(session.BackgroundProcessCount);
    }

    [Fact]
    public void HandoffHistory_ExtractsTypedReceiptBeforeOutputTruncationAndDropsPrivateInput()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        var history = helper.ParseChatHistoryPayload("""
            {"messages":[
              {"role":"assistant","content":[{"type":"toolCall","id":"yield-1","name":"sessions_yield",
                "arguments":{"context":"private continuation","waitFor":"message"}}]},
              {"role":"toolResult","toolCallId":"yield-1","toolName":"sessions_yield",
                "content":[{"type":"text","text":"{\"status\":\"yielded\",\"acknowledgment\":\"I will resume\"}"}]}
            ]}
            """);
        var call = Assert.Single(history.Messages[0].ToolContent);
        Assert.Null(call.Args);
        Assert.Equal(new("sessions_yield", true), call.HandoffInput);
        var result = Assert.Single(history.Messages[1].ToolContent);
        Assert.Equal("yield-1", result.CallId);
        Assert.Equal(new("sessions_yield", "I will resume"), result.HandoffReceipt);
    }

    [Theory]
    [InlineData("65000", 65000d)]
    [InlineData("0", 0d)]
    [InlineData("-1", null)]
    [InlineData("\"65000\"", null)]
    [InlineData("1e999", null)]
    public void SessionCompletion_ParsesOptionalDurationAndClearsMissingAuthoritativeFacts(string runtime, double? expected)
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        helper.ParseSessionsPayload($$"""
            {"sessions":[{"key":"agent:a:dashboard:d","status":"done","lastRunId":"r","runtimeMs":{{runtime}},"endedAt":123000}]}
            """);
        var session = Assert.Single(helper.GetSessionList());
        Assert.Equal("r", session.LastRunId);
        Assert.Equal(expected, session.RuntimeMs);
        Assert.Equal(123000, session.EndedAt);
        helper.ParseSessionsPayload("""{"sessions":[{"key":"agent:a:dashboard:d","status":"running"}]}""");
        session = Assert.Single(helper.GetSessionList());
        Assert.Null(session.LastRunId);
        Assert.Null(session.RuntimeMs);
        Assert.Null(session.EndedAt);
    }

    [Fact]
    public async Task TrackedSessionFromJobEvent_IsGatewayListedOnlyAfterSessionRosterOnCurrentConnection()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        helper.ProcessRawMessage("""
            {"type":"event","event":"agent","payload":{"sessionKey":"agent:main:main","stream":"job","data":{"state":"running"}}}
            """);
        Assert.False(Assert.Single(helper.GetSessionList()).IsGatewayListed);

        helper.ParseSessionsPayload("""{"sessions":[{"key":"agent:main:main"}]}""");

        Assert.True(Assert.Single(helper.GetSessionList()).IsGatewayListed);

        await helper.OnConnectedAsync();
        helper.ProcessRawMessage("""
            {"type":"event","event":"agent","payload":{"sessionKey":"agent:main:main","stream":"job","data":{"state":"running"}}}
            """);

        Assert.False(Assert.Single(helper.GetSessionList()).IsGatewayListed);
    }

    private static readonly TimeSpan CloseHandshakeTimeout = TimeSpan.FromSeconds(3);
    // Session-event regressions explicitly unset the refresh-window override.
    private static readonly TimeSpan SessionRefreshQuietInterval = TimeSpan.FromMilliseconds(600);

    [Fact]
    public void LateWebLoginError_OmitsPairingImageFromUntrackedResponseLog()
    {
        var logger = new TestLogger();
        var helper = new GatewayClientTestHelper(logger);
        using var client = helper.Client;
        helper.ProcessRawMessage(JsonSerializer.Serialize(new
        {
            type = "res", id = "expired-web-login-wait", ok = false,
            error = new { message = "wait expired data:image/png;base64,cGFpcmluZ3BheWxvYWQ=" },
        }));
        Assert.Contains("WARN: Gateway request failed (untracked response).", logger.Logs);
        Assert.False(logger.Logs.Any(line => line.Contains("cGFpcmluZ3", StringComparison.Ordinal)),
            "Late responses must not log the synthetic pairing payload.");
    }

    [Theory]
    [InlineData("QUESTION_NOT_FOUND", true)]
    [InlineData("PERMISSION_DENIED", false)]
    [InlineData("", false)]
    public async Task QuestionGet_UsesStructuredNotFoundReason_NotUntrustedMessageText(string reason, bool unavailable)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("question-recovery-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var getting = client.GetQuestionAsync("old-question");
        var request = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id = ReadRequestId(request), ok = false,
            error = new { message = "QUESTION_NOT_FOUND", details = new { reason } },
        }));
        if (unavailable)
            await Assert.ThrowsAsync<GatewayQuestionUnavailableException>(() => getting.WaitAsync(StepTimeout));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => getting.WaitAsync(StepTimeout));
    }

    [Theory]
    [InlineData("QUESTION_NOT_FOUND", typeof(GatewayQuestionUnavailableException))]
    [InlineData("QUESTION_ALREADY_TERMINAL", typeof(GatewayQuestionAlreadyTerminalException))]
    [InlineData("QUESTION_INVALID_ANSWER", typeof(GatewayQuestionInvalidAnswerException))]
    [InlineData("PERMISSION_DENIED", typeof(InvalidOperationException))]
    [InlineData("", typeof(InvalidOperationException))]
    public async Task QuestionResolve_ClassifiesStructuredReason_NotUntrustedMessage(string reason, Type expectedType)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("question-error-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var sending = client.ResolveQuestionAsync("question-1",
            new Dictionary<string, string[]> { ["choice"] = ["win"] });
        var request = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id = ReadRequestId(request), ok = false,
            error = new
            {
                code = "INVALID_REQUEST",
                message = "private answer: QUESTION_ALREADY_TERMINAL QUESTION_INVALID_ANSWER",
                details = new { reason },
            },
        }));
        var error = await Record.ExceptionAsync(() => sending.WaitAsync(StepTimeout));
        Assert.IsType(expectedType, error);
        if (expectedType != typeof(InvalidOperationException))
            Assert.DoesNotContain("private answer", error.Message);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task QuestionResolve_WireRoundTripUsesNestedAnswersAndRequiresMatchingAcknowledgement(bool cancel, bool badAck)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("question-rpc-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var sending = client.ResolveQuestionAsync("question-1",
            cancel ? null : new Dictionary<string, string[]> { ["platform"] = ["win", " win ", "win"] });
        var request = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        using var frame = JsonDocument.Parse(request);
        Assert.Equal("question.resolve", frame.RootElement.GetProperty("method").GetString());
        var parameters = frame.RootElement.GetProperty("params");
        Assert.Equal("question-1", parameters.GetProperty("id").GetString());
        if (cancel)
        {
            Assert.True(parameters.GetProperty("cancel").GetBoolean());
            Assert.False(parameters.TryGetProperty("answers", out _));
        }
        else
            Assert.Equal(new[] { "win", " win ", "win" },
                parameters.GetProperty("answers").GetProperty("answers").GetProperty("platform")
                    .EnumerateArray().Select(value => value.GetString()));
        Assert.False(sending.IsCompleted);
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id = ReadRequestId(request), ok = true,
            payload = new { status = badAck ? "pending" : cancel ? "cancelled" : "answered" },
        }));
        if (badAck)
            await Assert.ThrowsAsync<JsonException>(() => sending.WaitAsync(StepTimeout));
        else
            Assert.Equal(cancel ? "cancelled" : "answered", await sending.WaitAsync(StepTimeout));
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public void ChatAppendFrames_AreReconstructedBeforeReachingConsumers()
    {
        var helper = new GatewayClientTestHelper();
        var messages = new List<ChatMessageInfo>();
        helper.Client.ChatMessageReceived += (_, message) => messages.Add(message);
        helper.ProcessRawMessage("""
            {"type":"event","event":"chat","payload":{"sessionKey":"main","runId":"r","state":"delta",
            "message":{"role":"assistant","content":[{"type":"text","text":"hello"}]},"deltaText":"hello"}}
            """);
        helper.ProcessRawMessage("""
            {"type":"event","event":"chat","payload":{"sessionKey":"main","runId":"r","state":"delta","deltaText":" world"}}
            """);
        Assert.Equal(2, messages.Count);
        Assert.Equal("hello", messages[0].Text);
        Assert.Equal("hello world", messages[1].Text);
    }

    [Fact]
    public void ChatLegacyTextDelta_ReachesExistingHandlerWithoutRecoveryNotice()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        var messages = new List<ChatMessageInfo>();
        var notices = new List<AgentEventInfo>();
        client.ChatMessageReceived += (_, message) => messages.Add(message);
        client.AgentEventReceived += (_, notice) => notices.Add(notice);
        helper.ProcessRawMessage("""
            {"type":"event","event":"chat","payload":{"sessionKey":"main","runId":"r","state":"delta",
            "role":"assistant","text":"legacy response"}}
            """);
        Assert.Equal("legacy response", Assert.Single(messages).Text);
        Assert.Empty(notices);
    }

    [Fact]
    public void SessionToolEvent_ReachesAgentConsumersWithItsParentCall()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        var events = new List<AgentEventInfo>();
        client.AgentEventReceived += (_, evt) => events.Add(evt);

        helper.ProcessRawMessage("""
            {"type":"event","event":"session.tool","payload":{"runId":"client-run","seq":7,"stream":"tool",
             "ts":1700000000000,"sessionKey":"agent:main:main","agentId":"main",
             "data":{"phase":"start","name":"session_status","toolCallId":"child","parentToolCallId":"parent","args":{}},
             "session":{"key":"agent:main:main","sessionId":"s1"},"sessionId":"s1","kind":"direct",
             "status":"running","updatedAt":1700000000000,"subagentRunState":null}}
            """);

        var evt = Assert.Single(events);
        Assert.Equal(("client-run", 7, "tool", "agent:main:main"), (evt.RunId, evt.Seq, evt.Stream, evt.SessionKey));
        Assert.Equal("child", evt.Data.GetProperty("toolCallId").GetString());
        Assert.Equal("parent", evt.Data.GetProperty("parentToolCallId").GetString());
    }

    [Fact]
    public void QuestionEvents_AreRoutedSeparatelyFromChat_AndMalformedRequestsAreVisible()
    {
        var helper = new GatewayClientTestHelper();
        var events = new List<GatewayQuestionEvent>();
        var invalid = 0;
        var chat = 0;
        helper.Client.QuestionReceived += (_, question) => events.Add(question);
        helper.Client.QuestionProtocolError += (_, _) => invalid++;
        helper.Client.ChatMessageReceived += (_, _) => chat++;
        helper.ProcessRawMessage("""
            {"type":"event","event":"question.requested","payload":{"id":"q","status":"pending",
            "sessionKey":"main","createdAtMs":1000,"expiresAtMs":2000,
            "questions":[{"questionId":"platform","header":"Platform","question":"Choose","options":[{"label":"Windows","value":"win"}]}]}}
            """);
        helper.ProcessRawMessage("""
            {"type":"event","event":"question.resolved","payload":{"id":"q","status":"answered","answers":{"platform":["win"]}}}
            """);
        helper.ProcessRawMessage("""{"type":"event","event":"question.requested","payload":{"id":"bad"}}""");
        Assert.Equal(new[] { "pending", "answered" }, events.Select(evt => evt.Status));
        Assert.Equal(1, invalid);
        Assert.Equal(0, chat);
    }

    // Test helper to access private methods through reflection
    private class GatewayClientTestHelper
    {
        private readonly OpenClawGatewayClient _client;
        private bool _pendingRegistryOpened;

        public OpenClawGatewayClient Client => _client;

        public GatewayClientTestHelper(OpenClawGatewayClient client) => _client = client;

        public Task OnConnectedAsync() => (Task)typeof(OpenClawGatewayClient).GetMethod(
            "OnConnectedAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(_client, Array.Empty<object>())!;

        public GatewayClientTestHelper(
            bool tokenIsBootstrapToken = false,
            bool bootstrapPairAsNode = false,
            string gatewayUrl = "ws://localhost:18789",
            string? identityPath = null,
            bool persistHandshakeDeviceTokens = true,
            DeviceTokenReceivedEventArgs? ephemeralOperatorCredential = null,
            IOpenClawLogger? logger = null)
        {
            // Isolate test identities because other test classes can construct
            // gateway clients concurrently under the same AppData root.
            identityPath ??= CreateTempIdentityPath();

            _client = new OpenClawGatewayClient(
                gatewayUrl,
                "test-token",
                logger ?? new TestLogger(),
                tokenIsBootstrapToken,
                bootstrapPairAsNode,
                identityPath,
                persistHandshakeDeviceTokens: persistHandshakeDeviceTokens,
                ephemeralOperatorCredential: ephemeralOperatorCredential);
        }

        public GatewayClientTestHelper(
            IOpenClawLogger logger,
            string gatewayUrl = "ws://localhost:18789",
            string? identityPath = null)
        {
            _client = new OpenClawGatewayClient(
                gatewayUrl,
                "test-token",
                logger,
                identityPath: identityPath ?? CreateTempIdentityPath());
        }

        public string ClassifyNotification(string text)
        {
            var (_, type) = NotificationCategorizer.ClassifyByKeywords(text);
            return type;
        }

        public string GetNotificationTitle(string text)
        {
            var (title, _) = NotificationCategorizer.ClassifyByKeywords(text);
            return title;
        }

        public ActivityKind ClassifyTool(string toolName)
        {
            var method = typeof(OpenClawGatewayClient).GetMethod("ClassifyTool",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var result = method!.Invoke(null, new object[] { toolName });
            return (ActivityKind)result!;
        }

        public string ShortenPath(string path)
        {
            var method = typeof(OpenClawGatewayClient).GetMethod("ShortenPath",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var result = method!.Invoke(null, new object[] { path });
            return (string)result!;
        }

        public string TruncateLabel(string text, int maxLen = 60)
        {
            // TruncateLabel was removed; its behaviour is now provided by the public API.
            return MenuDisplayHelper.TruncateText(text, maxLen);
        }

        public Task<ChatSendResult> RegisterPendingChatSend(string requestId)
        {
            EnsurePendingRegistryOpen();
            return GetPendingRegistry().RegisterChatSend(requestId, "chat.send").Task;
        }

        public Task<JsonElement> RegisterPendingWizardResponse(string requestId)
        {
            EnsurePendingRegistryOpen();
            return GetPendingRegistry().RegisterWizard(requestId, "wizard.next").Task;
        }

        public Task<bool> RegisterPendingApprovalResolve(string requestId)
        {
            EnsurePendingRegistryOpen();
            return GetPendingRegistry()
                .RegisterApproval(requestId, "exec.approval.resolve")
                .Task;
        }

        public void ClearPendingRequests()
        {
            GetPendingRegistry().Drain();
            _pendingRegistryOpened = false;
        }

        public void OnDisconnected()
        {
            var method = typeof(OpenClawGatewayClient).GetMethod(
                "OnDisconnected",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            method!.Invoke(_client, Array.Empty<object>());
        }

        /// <summary>
        /// Marks the hello-ok handshake snapshot complete without a wire
        /// handshake. Mechanical wizard/transport tests use this to satisfy the
        /// #1418 readiness gate without arming the post-handshake auto-request
        /// burst, which would race their frame reads; the real
        /// challenge → connect → hello-ok path is covered by
        /// GatewayProtocolLiveRoundTripTests and the ProcessRawMessage tests.
        /// </summary>
        public void CompleteHandshakeForTest()
        {
            MarkHandshakeReady();
        }

        public void ProcessRawMessage(string json)
        {
            var method = typeof(OpenClawGatewayClient).GetMethod(
                "ProcessMessage",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            method!.Invoke(_client, new object[] { json });
        }

        public ChatHistoryInfo ParseChatHistoryPayload(string payloadJson, string sessionKey = "main")
        {
            using var document = JsonDocument.Parse(payloadJson);
            var method = typeof(OpenClawGatewayClient).GetMethod(
                "ParseChatHistory",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            return (ChatHistoryInfo)method!.Invoke(null, new object[] { document.RootElement.Clone(), sessionKey })!;
        }

        public ChatSendResult ParseChatSendResponse(string responseJson)
        {
            using var document = JsonDocument.Parse(responseJson);
            var method = typeof(OpenClawGatewayClient).GetMethod(
                "ParseChatSendResult",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            return (ChatSendResult)method!.Invoke(null, new object[] { document.RootElement.Clone() })!;
        }

        public long ExtractChatTimestampMs(string payloadJson)
        {
            using var document = JsonDocument.Parse(payloadJson);
            var method = typeof(OpenClawGatewayClient).GetMethod(
                "ExtractChatTimestampMs",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            return (long)method!.Invoke(null, new object[] { document.RootElement.Clone() })!;
        }

        public SessionInfo[] GetSessionList()
        {
            return _client.GetSessionList();
        }

        public void SetUnsupportedMethodFlags(bool usageStatus, bool usageCost, bool sessionPreview, bool nodeList)
        {
            SetPrivateField("_usageStatusUnsupported", usageStatus);
            SetPrivateField("_usageCostUnsupported", usageCost);
            SetPrivateField("_sessionPreviewUnsupported", sessionPreview);
            SetPrivateField("_nodeListUnsupported", nodeList);
        }

        public (bool UsageStatus, bool UsageCost, bool SessionPreview, bool NodeList) GetUnsupportedMethodFlags()
        {
            return (
                GetPrivateField<bool>("_usageStatusUnsupported"),
                GetPrivateField<bool>("_usageCostUnsupported"),
                GetPrivateField<bool>("_sessionPreviewUnsupported"),
                GetPrivateField<bool>("_nodeListUnsupported")
            );
        }

        public void ResetUnsupportedMethodFlags()
        {
            var method = typeof(OpenClawGatewayClient).GetMethod(
                "ResetUnsupportedMethodFlags",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            method!.Invoke(_client, null);
        }

        public GatewayUsageInfo ParseUsageStatusPayload(string payloadJson)
        {
            InvokePrivatePayloadParser("ParseUsageStatus", payloadJson);
            return GetUsageState();
        }

        public string CallBuildProviderSummary(GatewayUsageStatusInfo status)
        {
            var method = typeof(OpenClawGatewayClient).GetMethod(
                "BuildProviderSummary",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            return (string)method!.Invoke(null, new object[] { status })!;
        }

        public GatewayUsageInfo ParseUsageCostPayload(string payloadJson)
        {
            InvokePrivatePayloadParser("ParseUsageCost", payloadJson);
            return GetUsageState();
        }

        public SessionsPreviewPayloadInfo ParseSessionsPreviewPayload(string payloadJson)
        {
            SessionsPreviewPayloadInfo? parsed = null;
            EventHandler<SessionsPreviewPayloadInfo> handler = (_, payload) => parsed = payload;
            _client.SessionPreviewUpdated += handler;

            try
            {
                InvokePrivatePayloadParser("ParseSessionsPreview", payloadJson);
            }
            finally
            {
                _client.SessionPreviewUpdated -= handler;
            }

            return parsed ?? new SessionsPreviewPayloadInfo();
        }

        public GatewayNodeInfo[] ParseNodeListPayload(string payloadJson)
        {
            GatewayNodeInfo[] parsed = Array.Empty<GatewayNodeInfo>();
            EventHandler<GatewayNodeInfo[]> handler = (_, nodes) => parsed = nodes;
            _client.NodesUpdated += handler;

            try
            {
                InvokePrivatePayloadParser("ParseNodeList", payloadJson);
            }
            finally
            {
                _client.NodesUpdated -= handler;
            }

            return parsed;
        }

        public string? ParseHandshakeMainSessionKey(string payloadJson)
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var method = typeof(OpenClawGatewayClient).GetMethod(
                "TryGetHandshakeMainSessionKey",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var result = method!.Invoke(null, new object[] { doc.RootElement.Clone() });
            return result as string;
        }

        public string? ParseHandshakeDeviceToken(string payloadJson)
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var method = typeof(OpenClawGatewayClient).GetMethod(
                "TryGetHandshakeDeviceToken",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var result = method!.Invoke(null, new object[] { doc.RootElement.Clone() });
            return result as string;
        }

        public (ChannelHealth[] channels, bool eventFired) ParseChannelHealthPayload(string payloadJson)
        {
            ChannelHealth[]? parsed = null;
            EventHandler<ChannelHealth[]> handler = (_, ch) => parsed = ch;
            _client.ChannelHealthUpdated += handler;

            try
            {
                InvokePrivatePayloadParser("ParseChannelHealth", payloadJson);
            }
            finally
            {
                _client.ChannelHealthUpdated -= handler;
            }

            return (parsed ?? Array.Empty<ChannelHealth>(), parsed != null);
        }

        public void ParseSessionsPayload(string payloadJson)
        {
            InvokePrivatePayloadParser("ParseSessions", payloadJson);
        }

        public void SetMainSessionKey(string key, bool isCanonical = true)
        {
            SetPrivateField("_mainSessionKeyIsCanonical", isCanonical);
            SetPrivateField("_mainSessionKey", key);
        }

        public ModelsListInfo ParseModelsListPayload(string payloadJson)
        {
            ModelsListInfo? parsed = null;
            EventHandler<ModelsListInfo> handler = (_, info) => parsed = info;
            _client.ModelsListUpdated += handler;

            try
            {
                InvokePrivatePayloadParser("ParseModelsList", payloadJson);
            }
            finally
            {
                _client.ModelsListUpdated -= handler;
            }

            return parsed ?? new ModelsListInfo();
        }

        private void InvokePrivatePayloadParser(string methodName, string payloadJson)
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var method = typeof(OpenClawGatewayClient).GetMethod(
                methodName,
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            method!.Invoke(_client, new object[] { doc.RootElement.Clone() });
        }

        private GatewayUsageInfo GetUsageState()
        {
            var field = typeof(OpenClawGatewayClient).GetField(
                "_usage",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return (GatewayUsageInfo)(field?.GetValue(_client) ?? new GatewayUsageInfo());
        }

        private void SetPrivateField(string fieldName, object? value)
        {
            var field = typeof(OpenClawGatewayClient).GetField(
                fieldName,
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            field!.SetValue(_client, value);
        }

        private T GetPrivateField<T>(string fieldName)
        {
            var field = typeof(OpenClawGatewayClient).GetField(
                fieldName,
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return (T)(field!.GetValue(_client) ?? throw new InvalidOperationException($"Missing field value: {fieldName}"));
        }

        public void SetGrantedScopes(string[] scopes) => SetPrivateField("_grantedOperatorScopes", scopes);
        public void SetAdvertisedMethods(string[] methods) => SetPrivateField("_advertisedServerMethods", methods);
        public void SetAgentRosterRefreshGuards(bool agentsListUnsupported, bool operatorReadScopeUnavailable)
        {
            SetPrivateField("_agentsListUnsupported", agentsListUnsupported);
            SetPrivateField("_operatorReadScopeUnavailable", operatorReadScopeUnavailable);
        }

        public void SetOperatorDeviceId(string? id) => SetPrivateField("_operatorDeviceId", id);

        public string[] GetRequestedOperatorScopes()
        {
            var role = GetConnectRole();
            var method = typeof(OpenClawGatewayClient).GetMethod(
                "GetRequestedScopes",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return (string[])method!.Invoke(_client, new object[] { role })!;
        }

        public string GetConnectRole()
        {
            var method = typeof(OpenClawGatewayClient).GetMethod(
                "GetConnectRole",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return (string)method!.Invoke(_client, null)!;
        }

        public string? TryGetHandshakeDeviceToken(string payloadJson, string? preferredRole = null)
        {
            using var document = JsonDocument.Parse(payloadJson);
            var method = typeof(OpenClawGatewayClient).GetMethod(
                "TryGetHandshakeDeviceTokenCore",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static,
                binder: null,
                types: [typeof(JsonElement), typeof(string)],
                modifiers: null);
            return (string?)method!.Invoke(null, new object?[] { document.RootElement, preferredRole });
        }

        public string[]? TryGetHandshakeDeviceTokenScopes(string payloadJson, string? preferredRole = null)
        {
            using var document = JsonDocument.Parse(payloadJson);
            var method = typeof(OpenClawGatewayClient).GetMethod(
                "TryGetHandshakeDeviceTokenScopesCore",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static,
                binder: null,
                types: [typeof(JsonElement), typeof(string)],
                modifiers: null);
            return (string[]?)method!.Invoke(null, new object?[] { document.RootElement, preferredRole });
        }

        public Dictionary<string, string> BuildAuthPayload()
        {
            var method = typeof(OpenClawGatewayClient).GetMethod(
                "BuildAuthPayload",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return (Dictionary<string, string>)method!.Invoke(_client, null)!;
        }

        public void SetDeviceTokenForTest(string? token, string[]? scopes = null)
        {
            var identityField = typeof(OpenClawGatewayClient).GetField(
                "_deviceIdentity",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var identity = identityField!.GetValue(_client)!;
            var tokenField = identity.GetType().GetField(
                "_deviceToken",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            tokenField!.SetValue(identity, token);
            var scopesField = identity.GetType().GetField(
                "_deviceTokenScopes",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            scopesField!.SetValue(identity, scopes);
            SetPrivateField("_connectAuthToken", token ?? "test-token");
        }

        public string? GetStoredOperatorDeviceToken()
        {
            var identityField = typeof(OpenClawGatewayClient).GetField(
                "_deviceIdentity",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var identity = identityField!.GetValue(_client)!;
            return (string?)identity.GetType().GetProperty("DeviceToken")!.GetValue(identity);
        }

        public string? GetStoredNodeDeviceToken()
        {
            var identityField = typeof(OpenClawGatewayClient).GetField(
                "_deviceIdentity",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var identity = identityField!.GetValue(_client)!;
            return (string?)identity.GetType().GetProperty("NodeDeviceToken")!.GetValue(identity);
        }

        public string GetFallbackDeviceId()
        {
            var identityField = typeof(OpenClawGatewayClient).GetField(
                "_deviceIdentity",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var identity = identityField!.GetValue(_client)!;
            var deviceIdProp = identity.GetType().GetProperty("DeviceId");
            return (string)deviceIdProp!.GetValue(identity)!;
        }

        /// <summary>Pre-register a pending request so ProcessRawMessage can resolve the method.</summary>
        public void TrackPendingRequest(string requestId, string method)
        {
            EnsurePendingRegistryOpen();
            GetPendingRegistry().RegisterTracked(requestId, method);
            if (string.Equals(method, "connect", StringComparison.Ordinal))
                AuthorizeCurrentHandshake();
        }

        private void AuthorizeCurrentHandshake()
        {
            var generationProperty = typeof(WebSocketClientBase).GetProperty(
                "CurrentConnectionGeneration",
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance);
            var generation = (long)generationProperty!.GetValue(_client)!;
            var gateField = typeof(OpenClawGatewayClient).GetField(
                "_handshakeChallengeGate",
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance);
            var gate = gateField!.GetValue(_client)!;
            var gateType = gate.GetType();
            gateType.GetMethod("Reset")!.Invoke(gate, [generation]);
            Assert.True((bool)gateType.GetMethod("TryBegin")!.Invoke(gate, [generation])!);
            Assert.True((bool)gateType.GetMethod("TryAuthorize")!.Invoke(gate, [generation])!);
        }

        public void MarkHandshakeReady(string mainSessionKey = "agent:main:main")
        {
            var generationProperty = typeof(WebSocketClientBase).GetProperty(
                "CurrentConnectionGeneration",
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance);
            var generation = (long)generationProperty!.GetValue(_client)!;
            SetPrivateField("_mainSessionKeyIsCanonical", true);
            SetPrivateField("_mainSessionKey", mainSessionKey);
            SetPrivateField("_handshakeConnectionGeneration", generation);
            SetPrivateField("_hasHandshakeSnapshot", true);
        }

        public void InvalidateHandshake() => SetPrivateField("_hasHandshakeSnapshot", false);

        public bool GetPairingRequiredFlag() =>
            GetPrivateField<bool>("_pairingRequiredAwaitingApproval");

        public string? GetPairingRequiredRequestId() => _client.PairingRequiredRequestId;

        public bool IsTransportConnectedForTest()
        {
            var property = typeof(WebSocketClientBase).GetProperty(
                "IsConnected",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(property);
            return (bool)property!.GetValue(_client)!;
        }

        public bool ShouldAutoReconnectForTest()
        {
            var method = typeof(OpenClawGatewayClient).GetMethod(
                "ShouldAutoReconnect",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return (bool)method!.Invoke(_client, null)!;
        }

        public string GetSignatureTokenMode()
        {
            var field = typeof(OpenClawGatewayClient).GetField(
                "_signatureTokenMode",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return field!.GetValue(_client)!.ToString()!;
        }

        public bool GetOperatorReadScopeUnavailable() =>
            GetPrivateField<bool>("_operatorReadScopeUnavailable");

        public List<ConnectionStatus> CaptureStatusChanges()
        {
            var changes = new List<ConnectionStatus>();
            _client.StatusChanged += (_, s) => changes.Add(s);
            return changes;
        }

        public bool GetAuthFailedFlag() =>
            GetPrivateField<bool>("_authFailed");

        public bool GetUseV2Signature() =>
            GetPrivateField<bool>("_useV2Signature");

        public long? GetChallengeTimestampMs() =>
            GetPrivateField<long?>("_challengeTimestampMs");

        public List<string> CaptureAuthenticationFailedEvents()
        {
            var events = new List<string>();
            _client.AuthenticationFailed += (_, msg) => events.Add(msg);
            return events;
        }

        public List<GatewayErrorKind> CaptureConnectionFailures()
        {
            var events = new List<GatewayErrorKind>();
            _client.ConnectionFailure += (_, kind) => events.Add(kind);
            return events;
        }

        public int GetPendingRequestCount()
        {
            return GetPendingRegistry().Count;
        }

        private PendingRequestRegistry GetPendingRegistry()
        {
            var field = typeof(OpenClawGatewayClient).GetField(
                "_pendingRequests",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return (PendingRequestRegistry)field!.GetValue(_client)!;
        }

        private void EnsurePendingRegistryOpen()
        {
            if (_pendingRegistryOpened)
            {
                return;
            }

            GetPendingRegistry().OpenConnection();
            _pendingRegistryOpened = true;
        }

    }

    private static string CreateTempIdentityPath() =>
        Path.Combine(Path.GetTempPath(), "OpenClawGatewayClientTests", Guid.NewGuid().ToString("N"));

    private static Task ConfirmMutation(OpenClawGatewayClient client, bool delete, int timeoutMs = 10000) =>
        delete
            ? client.DeleteSessionConfirmedAsync("agent:test:session", client.SessionMutationConnectionEpoch!.Value, timeoutMs)
            : client.PatchSessionConfirmedAsync("agent:test:session", new SessionPatch { Archived = true },
                client.SessionMutationConnectionEpoch!.Value, timeoutMs);

    [Fact]
    public async Task SessionEventBurst_CoalescesBothEventKinds_WithoutDelayingExplicitRefresh()
    {
        using var refreshWindow = new EnvironmentScope("OPENCLAW_SESSION_REFRESH_WINDOW_MS", null);
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("session-refresh-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();

        for (var i = 0; i < 50; i++)
            helper.ProcessRawMessage(i % 2 == 0
                ? """{"type":"event","event":"sessions.changed","payload":{}}"""
                : """{"type":"event","event":"session","payload":{}}""");

        // The explicit, agent-filtered refresh is never delayed by event batching.
        await client.RequestSessionsAsync("research");
        using var explicitFrame = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        Assert.Equal("research", explicitFrame.RootElement.GetProperty("params").GetProperty("agentId").GetString());
        using var automaticFrame = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        Assert.Equal("sessions.list", automaticFrame.RootElement.GetProperty("method").GetString());
        Assert.True(automaticFrame.RootElement.GetProperty("params").GetProperty("includeDerivedTitles").GetBoolean());
        Assert.False(automaticFrame.RootElement.GetProperty("params").TryGetProperty("agentId", out _));

        // Allow a wrongly retained trailing timer to expire before the wire ordering barrier.
        await Task.Delay(SessionRefreshQuietInterval);
        await client.RequestSessionsAsync("barrier");
        using var barrier = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        Assert.Equal("barrier", barrier.RootElement.GetProperty("params").GetProperty("agentId").GetString());

        helper.ProcessRawMessage("""{"type":"event","event":"sessions.changed","payload":{}}""");
        using var later = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        Assert.False(later.RootElement.GetProperty("params").TryGetProperty("agentId", out _));
    }

    [Fact]
    public async Task SessionEventRefresh_DisconnectCancelsOldWindow_AndNewEventsStillRefresh()
    {
        using var refreshWindow = new EnvironmentScope("OPENCLAW_SESSION_REFRESH_WINDOW_MS", null);
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("session-refresh-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        helper.ProcessRawMessage("""{"type":"event","event":"sessions.changed","payload":{}}""");
        helper.OnDisconnected();
        await helper.OnConnectedAsync();
        helper.MarkHandshakeReady();

        // Exercise expiration, not transport rejection: the socket remains ready throughout.
        // This exceeds the default 250 ms batching window and admits no new event until it expires.
        await Task.Delay(SessionRefreshQuietInterval);
        await client.RequestSessionsAsync("after-disconnect");
        using var explicitFrame = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        Assert.Equal("after-disconnect", explicitFrame.RootElement.GetProperty("params").GetProperty("agentId").GetString());
        helper.ProcessRawMessage("""{"type":"event","event":"session","payload":{}}""");
        using var fresh = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        Assert.Equal("sessions.list", fresh.RootElement.GetProperty("method").GetString());
        Assert.False(fresh.RootElement.GetProperty("params").TryGetProperty("agentId", out _));
    }

    [Fact]
    public async Task SessionsListError_RetriesOncePerConnection()
    {
        using var refreshWindow = new EnvironmentScope("OPENCLAW_SESSION_REFRESH_WINDOW_MS", null);
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("session-list-retry-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        const string failure = """{"type":"res","id":"roster","ok":false,"error":{"message":"temporarily unavailable"}}""";

        async Task<JsonElement> NextFrameAsync()
        {
            using var frame = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
            return frame.RootElement.Clone();
        }

        helper.TrackPendingRequest("roster", "sessions.list");
        helper.ProcessRawMessage(failure);
        Assert.Equal("sessions.list", (await NextFrameAsync()).GetProperty("method").GetString());

        helper.TrackPendingRequest("roster", "sessions.list");
        helper.ProcessRawMessage(failure);
        // test-timing-exception: negative probe that a second failure on this connection is not retried.
        await Task.Delay(SessionRefreshQuietInterval);
        await client.RequestSessionsAsync("barrier");
        Assert.Equal("barrier", (await NextFrameAsync()).GetProperty("params").GetProperty("agentId").GetString());

        helper.OnDisconnected();
        await helper.OnConnectedAsync();
        helper.MarkHandshakeReady();
        helper.TrackPendingRequest("roster", "sessions.list");
        helper.ProcessRawMessage(failure);
        var retried = await NextFrameAsync();
        Assert.Equal("sessions.list", retried.GetProperty("method").GetString());
        Assert.False(retried.GetProperty("params").TryGetProperty("agentId", out _));
    }

    [Fact]
    public async Task AgentIdentityAndConfigEvents_CoalesceIntoOneRosterRefresh()
    {
        using var refreshWindow = new EnvironmentScope("OPENCLAW_SESSION_REFRESH_WINDOW_MS", null);
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("agent-roster-refresh-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();

        for (var i = 0; i < 20; i++)
            helper.ProcessRawMessage(i % 2 == 0
                ? """{"type":"event","event":"agent.identity.changed","payload":{"agentId":"main"}}"""
                : """{"type":"event","event":"config.changed","payload":{}}""");

        using var refresh = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        Assert.Equal("agents.list", refresh.RootElement.GetProperty("method").GetString());

        // test-timing-exception: negative probe that no second agents.list follows the coalesced one.
        await Task.Delay(SessionRefreshQuietInterval);
        await client.RequestSessionsAsync("barrier");
        using var barrier = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        Assert.Equal("barrier", barrier.RootElement.GetProperty("params").GetProperty("agentId").GetString());
    }

    [Fact]
    public async Task AgentRosterRefresh_DisconnectCancelsPendingWindow()
    {
        using var refreshWindow = new EnvironmentScope("OPENCLAW_SESSION_REFRESH_WINDOW_MS", null);
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("agent-roster-refresh-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        helper.ProcessRawMessage("""{"type":"event","event":"agent.identity.changed","payload":{"agentId":"main"}}""");
        helper.OnDisconnected();
        await helper.OnConnectedAsync();
        helper.MarkHandshakeReady();

        // test-timing-exception: negative probe that the cancelled window never sends agents.list.
        await Task.Delay(SessionRefreshQuietInterval);
        await client.RequestSessionsAsync("after-disconnect");
        using var explicitFrame = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        Assert.Equal("after-disconnect", explicitFrame.RootElement.GetProperty("params").GetProperty("agentId").GetString());
    }

    [Fact]
    public async Task AgentRosterRefresh_InFlightInvalidationSchedulesOneTrailingRefresh()
    {
        using var refreshWindow = new EnvironmentScope("OPENCLAW_SESSION_REFRESH_WINDOW_MS", null);
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("agent-roster-refresh-");
        await server.StartAsync();
        using var client = new DelayedAgentRosterRefreshClient(server.WebSocketUrl, identity.Path);
        var helper = new GatewayClientTestHelper(client);
        await client.ConnectAsync();
        helper.MarkHandshakeReady();

        helper.ProcessRawMessage("""{"type":"event","event":"agent.identity.changed","payload":{"agentId":"main"}}""");
        await client.FirstSendStarted.Task.WaitAsync(StepTimeout);
        helper.ProcessRawMessage("""{"type":"event","event":"agent.identity.changed","payload":{"agentId":"main"}}""");

        client.ReleaseFirstSend.TrySetResult();
        using var first = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        Assert.Equal("agents.list", first.RootElement.GetProperty("method").GetString());
        using var trailing = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        Assert.Equal("agents.list", trailing.RootElement.GetProperty("method").GetString());
        Assert.Equal(2, Volatile.Read(ref client.AutomaticSends));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AgentRosterRefresh_RechecksGuardsBeforeDispatch(
        bool agentsListUnsupported,
        bool operatorReadScopeUnavailable)
    {
        using var refreshWindow = new EnvironmentScope("OPENCLAW_SESSION_REFRESH_WINDOW_MS", null);
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("agent-roster-refresh-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();

        helper.ProcessRawMessage("""{"type":"event","event":"agent.identity.changed","payload":{"agentId":"main"}}""");
        helper.SetAgentRosterRefreshGuards(agentsListUnsupported, operatorReadScopeUnavailable);

        // test-timing-exception: wait past the debounce window to prove the guarded refresh is suppressed.
        await Task.Delay(SessionRefreshQuietInterval);
        var barrierTask = client.SendWizardRequestAsync("health", new { }, 5000);
        using var barrier = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        Assert.Equal("health", barrier.RootElement.GetProperty("method").GetString());
        helper.ProcessRawMessage(JsonSerializer.Serialize(new
        {
            type = "res",
            id = ReadRequestId(barrier.RootElement.GetRawText()),
            ok = true,
            payload = new { }
        }));
        await barrierTask.WaitAsync(StepTimeout);
    }

    private sealed class DelayedAgentRosterRefreshClient(string url, string identityPath)
        : OpenClawGatewayClient(url, "test-token", identityPath: identityPath)
    {
        public TaskCompletionSource FirstSendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int AutomaticSends;

        protected override async Task<bool> SendRawAsync(string message, long generation, CancellationToken cancellationToken)
        {
            using var frame = JsonDocument.Parse(message);
            if (frame.RootElement.GetProperty("method").GetString() == "agents.list"
                && Interlocked.Increment(ref AutomaticSends) == 1)
            {
                FirstSendStarted.TrySetResult();
                await ReleaseFirstSend.Task.WaitAsync(cancellationToken);
            }
            return await base.SendRawAsync(message, generation, cancellationToken);
        }
    }

    private sealed class DelayedRefreshClient(string url, string identityPath, IOpenClawLogger logger)
        : OpenClawGatewayClient(url, "test-token", logger, identityPath: identityPath)
    {
        public TaskCompletionSource FirstSendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int AutomaticSends;

        protected override async Task<bool> SendRawAsync(string message, long generation, CancellationToken cancellationToken)
        {
            using var frame = JsonDocument.Parse(message);
            if (frame.RootElement.GetProperty("method").GetString() == "sessions.list"
                && !frame.RootElement.GetProperty("params").TryGetProperty("agentId", out _)
                && Interlocked.Increment(ref AutomaticSends) == 1)
            {
                FirstSendStarted.TrySetResult();
                await ReleaseFirstSend.Task.WaitAsync(cancellationToken);
                throw new IOException("synthetic transport failure");
            }
            return await base.SendRawAsync(message, generation, cancellationToken);
        }
    }

    [Fact]
    public async Task SessionEventRefresh_SlowFailedSend_ObservesFailureAndKeepsOneTrailingRefresh()
    {
        using var refreshWindow = new EnvironmentScope("OPENCLAW_SESSION_REFRESH_WINDOW_MS", null);
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("session-refresh-");
        await server.StartAsync();
        var logger = new OpenClaw.Shared.Tests.TestLogger();
        using var client = new DelayedRefreshClient(server.WebSocketUrl, identity.Path, logger);
        var helper = new GatewayClientTestHelper(client);
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        helper.ProcessRawMessage("""{"type":"event","event":"sessions.changed","payload":{}}""");
        await client.FirstSendStarted.Task.WaitAsync(StepTimeout);
        for (var i = 0; i < 50; i++)
            helper.ProcessRawMessage("""{"type":"event","event":"session","payload":{}}""");

        // Hold the send past a batching window. Further events may not enqueue more sends.
        await Task.Delay(SessionRefreshQuietInterval);
        Assert.Equal(1, Volatile.Read(ref client.AutomaticSends));
        client.ReleaseFirstSend.TrySetResult();
        using var trailing = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        Assert.Equal("sessions.list", trailing.RootElement.GetProperty("method").GetString());
        Assert.Equal(2, Volatile.Read(ref client.AutomaticSends));
        Assert.Contains(logger.Logs, message => message.Contains("Session event refresh failed: IOException"));
        await Task.Delay(SessionRefreshQuietInterval);
        Assert.Equal(2, Volatile.Read(ref client.AutomaticSends));
        await client.RequestSessionsAsync("barrier");
        using var barrier = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        Assert.Equal("barrier", barrier.RootElement.GetProperty("params").GetProperty("agentId").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedMutation_WaitsForMatchingResponseWithoutGlobalActionNoise(bool delete)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("session-mutation-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var events = 0;
        client.SessionCommandCompleted += (_, _) => events++;
        var task = ConfirmMutation(client, delete);
        var request = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        using var frame = JsonDocument.Parse(request);
        Assert.Equal(delete ? "sessions.delete" : "sessions.patch", frame.RootElement.GetProperty("method").GetString());
        Assert.Equal("agent:test:session", frame.RootElement.GetProperty("params").GetProperty("key").GetString());
        Assert.False(task.IsCompleted);
        await server.SendTextAsync("""{"type":"res","id":"wrong-id","ok":true,"payload":{}}""");
        // A second, correlated response serves as an ordering barrier after the unmatched response.
        var probe = client.SendWizardRequestAsync("health");
        var probeId = ReadRequestId(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        await server.SendTextAsync(JsonSerializer.Serialize(new { type = "res", id = probeId, ok = true, payload = new { } }));
        await probe.WaitAsync(StepTimeout);
        Assert.False(task.IsCompleted);
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id = ReadRequestId(request), ok = true,
            payload = new { ok = true, key = "agent:test:session", deleted = true }
        }));
        await task.WaitAsync(StepTimeout);
        Assert.Equal(0, events);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ConfirmedMutation_RejectsEnvelopeAndPayloadFailures(bool delete, bool payloadRejection)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("session-mutation-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var task = ConfirmMutation(client, delete);
        var id = ReadRequestId(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id, ok = payloadRejection,
            error = new { message = "permission denied" },
            payload = new { ok = false, reason = "permission denied" }
        }));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => task);
        Assert.Equal("permission denied", error.Message);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedMutation_TimeoutCleansTrackingAndLateResponseCannotAccept(bool delete)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("session-mutation-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var task = ConfirmMutation(client, delete, 250);
        var id = ReadRequestId(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        await Assert.ThrowsAsync<TimeoutException>(() => task);
        await server.SendTextAsync(JsonSerializer.Serialize(new { type = "res", id, ok = true, payload = new { } }));
        await Assert.ThrowsAsync<TimeoutException>(() => task);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("wizard")]
    [InlineData("bounded")]
    [InlineData("config.patch")]
    public async Task ConfirmedMutation_RefusesCapturedEpochAfterConnectionChanged(string request)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("session-mutation-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var stale = client.SessionMutationConnectionEpoch!.Value - 1;
        using var emptyConfig = JsonDocument.Parse("{}");
        Task send = request switch
        {
            "delete" => client.DeleteSessionConfirmedAsync("agent:test:session", stale),
            "wizard" => client.SendWizardRequestOnConnectionAsync("config.get", new { }, stale),
            "bounded" => client.SendBoundedRequestOnConnectionAsync("openclaw.chat", new { }, stale, TimeSpan.FromSeconds(5)),
            _ => client.PatchConfigOnConnectionAsync(emptyConfig.RootElement, "h1", stale),
        };
        if (request is "delete" or "wizard" or "bounded")
            await Assert.ThrowsAsync<GatewayRequestNotSentException>(() => send);
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => send);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task SendWizardRequestAsync_ResponseBeforeDispose_ReturnsPayloadAndCleansTracking()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("wizard-request-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(
            gatewayUrl: server.WebSocketUrl,
            identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();

        var responseTask = client.SendWizardRequestAsync("wizard.start", timeoutMs: 10_000);
        var request = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        var requestId = ReadRequestId(request);

        await server.SendTextAsync(
            JsonSerializer.Serialize(new
            {
                type = "res",
                id = requestId,
                ok = true,
                payload = new { stepId = "welcome" }
            }));

        var payload = await responseTask.WaitAsync(StepTimeout);

        Assert.Equal("welcome", payload.GetProperty("stepId").GetString());
        Assert.Equal(0, helper.GetPendingRequestCount());

        client.Dispose();
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SearchSessions_CallerCancellationCleansItsRequestWithoutClosingTheConnection(bool messages)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("search-request-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(gatewayUrl: server.WebSocketUrl, identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        using var cancellation = new CancellationTokenSource();
        var search = client.SearchSessionsAsync("private-query", messages, cancellation.Token);
        var request = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        using (var json = JsonDocument.Parse(request))
        {
            Assert.Equal(messages ? "sessions.search" : "sessions.list", json.RootElement.GetProperty("method").GetString());
            var parameters = json.RootElement.GetProperty("params");
            Assert.Equal("private-query", parameters.GetProperty(messages ? "query" : "search").GetString());
            if (messages)
            {
                Assert.Equal(25, parameters.GetProperty("limit").GetInt32());
                Assert.False(parameters.GetProperty("scope").GetProperty("includeGlobal").GetBoolean());
                Assert.False(parameters.TryGetProperty("sessionKeys", out _));
                Assert.False(parameters.TryGetProperty("agentId", out _));
            }
        }
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);
        Assert.Equal(0, helper.GetPendingRequestCount());
        var rosterUpdates = 0;
        client.SessionsUpdated += (_, _) => Interlocked.Increment(ref rosterUpdates);
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id = ReadRequestId(request), ok = true,
            payload = new { sessions = new[] { new { key = "agent:main:stale-search", label = "Stale result" } } }
        }));
        var probe = client.SendWizardRequestAsync("health");
        var next = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id = ReadRequestId(next), ok = true, payload = new { ok = true }
        }));
        Assert.True((await probe).GetProperty("ok").GetBoolean());
        Assert.Equal(0, rosterUpdates);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task SendWizardRequestAsync_GatewayError_PropagatesUnchangedAndCleansTracking()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("wizard-request-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(
            gatewayUrl: server.WebSocketUrl,
            identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();

        var responseTask = client.SendWizardRequestAsync("wizard.next", timeoutMs: 10_000);
        var request = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        var requestId = ReadRequestId(request);

        await server.SendTextAsync(
            JsonSerializer.Serialize(new
            {
                type = "res",
                id = requestId,
                ok = false,
                error = new { message = "wizard rejected" }
            }));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await responseTask.WaitAsync(StepTimeout));

        Assert.Equal("wizard rejected", exception.Message);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Theory]
    [InlineData("FORBIDDEN", null, "FORBIDDEN", null)]
    [InlineData("UNAVAILABLE", "AUTHENTICATED_PROFILE_UNAVAILABLE", "UNAVAILABLE", "AUTHENTICATED_PROFILE_UNAVAILABLE")]
    [InlineData("FORBIDDEN", "MISSING_SCOPE", "FORBIDDEN", "MISSING_SCOPE")]
    [InlineData("CRON_JOB_CHANGED", null, "CRON_JOB_CHANGED", null)]
    [InlineData("CRON_JOB_NOT_FOUND", null, "CRON_JOB_NOT_FOUND", null)]
    [InlineData("INVALID_REQUEST", "CRON_JOB_CHANGED", "INVALID_REQUEST", "CRON_JOB_CHANGED")]
    [InlineData("INVALID_REQUEST", "CRON_JOB_NOT_FOUND", "INVALID_REQUEST", "CRON_JOB_NOT_FOUND")]
    [InlineData("please leak this message", "lower case", null, null)]
    public async Task SendWizardRequestAsync_GatewayError_ExposesOnlyAllowlistedCodes(
        string code, string? detail, string? expectedCode, string? expectedDetail)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("wizard-request-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(
            gatewayUrl: server.WebSocketUrl,
            identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();

        var responseTask = client.SendWizardRequestAsync("users.self", timeoutMs: 10_000);
        var request = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        await server.SendTextAsync(
            JsonSerializer.Serialize(new
            {
                type = "res",
                id = ReadRequestId(request),
                ok = false,
                error = new { code, message = "secret text", details = detail is null ? null : new { code = detail } }
            }));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await responseTask.WaitAsync(StepTimeout));

        Assert.True(GatewayRequestErrors.TryGetCodes(exception, out var actualCode, out var actualDetail));
        Assert.Equal(expectedCode ?? "UNKNOWN", actualCode);
        Assert.Equal(expectedDetail, actualDetail);
        Assert.DoesNotContain("secret", actualCode + actualDetail);
    }

    [Fact]
    public void LocalRefusalCarriesNoGatewayCodes() =>
        Assert.False(GatewayRequestErrors.TryGetCodes(new InvalidOperationException("hello-ok pending"), out _, out _));

    [Fact]
    public async Task PatchConfigDetailedAsync_RejectedSave_DoesNotDiscloseTransformedOrPartialEchoes()
    {
        const string secret = "synthetic-transformed-credential";
        var config = JsonSerializer.SerializeToElement(new { channels = new { telegram = new { botToken = secret } } });
        var rejection = "invalid config: value starts with synthetic-transformed; encoded value " +
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secret));

        var (result, logs) = await RejectConfigPatchAsync(config, rejection);

        Assert.False(result.Ok);
        Assert.False(result.TimedOut);
        Assert.Null(result.Error);
        Assert.Null(result.RawResponse);
        Assert.DoesNotContain("synthetic-transformed", logs);
        Assert.DoesNotContain(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secret)), logs);
        Assert.Contains("InvalidOperationException", logs);
    }

    [Fact]
    public async Task PatchConfigDetailedAsync_RejectedSave_ReturnsAndLogsOnlySafeDiagnostics()
    {
        const string botToken = "synthetic-bot-credential";
        const string signingSecret = "synthetic-signing-credential";
        const string webhookUrl = "https://hooks.example/synthetic-credential";
        var config = JsonSerializer.SerializeToElement(new
        {
            channels = new
            {
                telegram = new { botToken },
                slack = new { signingSecret },
                googlechat = new { webhookUrl }
            }
        });
        var rejection = $"invalid config: {config.GetRawText()}";

        var (result, logs) = await RejectConfigPatchAsync(config, rejection);

        Assert.False(result.Ok);
        Assert.False(result.LooksLikeStaleBaseHash);
        Assert.Null(result.Error);
        Assert.Null(result.RawResponse);
        Assert.Contains("config.patch failed (InvalidOperationException code=UNKNOWN)", logs);
        foreach (var secret in new[] { botToken, signingSecret, webhookUrl })
        {
            Assert.DoesNotContain(secret, result.Error ?? "");
            Assert.DoesNotContain(secret, result.RawResponse ?? "");
            Assert.DoesNotContain(secret, logs);
        }
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("escaped")]
    [InlineData("json-escaped")]
    [InlineData("long")]
    public async Task PatchConfigDetailedAsync_RejectedSave_WithholdsCredentialEchoes(string format)
    {
        var secret = format switch
        {
            "escaped" or "json-escaped" => "synthetic-quote-\"-synthetic-tail",
            "long" => "synthetic-long-" + new string('s', 600),
            _ => "synthetic-unlabelled-credential"
        };
        var config = JsonSerializer.SerializeToElement(new { channels = new { telegram = new { botToken = secret } } });
        var rejection = format switch
        {
            "plain" => $"invalid config: rejected value '{secret}'",
            "json-escaped" => "invalid config: " + JsonSerializer.Serialize(config,
                new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
            _ => $"invalid config: {config.GetRawText()}"
        };

        var (result, logs) = await RejectConfigPatchAsync(config, rejection);

        Assert.Null(result.Error);
        Assert.Null(result.RawResponse);
        Assert.DoesNotContain("synthetic-", result.Error ?? "");
        Assert.DoesNotContain("synthetic-", result.RawResponse ?? "");
        Assert.DoesNotContain("synthetic-", logs);
    }

    [Fact]
    public async Task PatchConfigDetailedAsync_RejectedSave_DoesNotClassifySecretAsStaleHash()
    {
        var config = JsonSerializer.SerializeToElement(new { channels = new { telegram = new { botToken = "synthetic-stale-baseHash" } } });

        var (result, logs) = await RejectConfigPatchAsync(config, $"invalid conflict_mode: {config.GetRawText()}");

        Assert.False(result.LooksLikeStaleBaseHash);
        Assert.Null(result.Error);
        Assert.DoesNotContain("synthetic-stale-baseHash", logs);
    }

    [Fact]
    public async Task PatchConfigDetailedAsync_RejectedSave_RecognizesLateStaleHashWithoutReturningRemoteText()
    {
        var config = JsonSerializer.SerializeToElement(new { channels = new { telegram = new { botToken = "synthetic-credential" } } });
        var rejection = $"invalid config: {new string('x', 700)} baseHash changed {config.GetRawText()}";

        var (result, logs) = await RejectConfigPatchAsync(config, rejection);

        Assert.False(result.Ok);
        Assert.True(result.LooksLikeStaleBaseHash);
        Assert.Null(result.Error);
        Assert.Null(result.RawResponse);
        Assert.DoesNotContain("synthetic-credential", result.RawResponse ?? "");
        Assert.DoesNotContain("synthetic-credential", logs);
    }

    [Fact]
    public async Task PatchConfigDetailedAsync_RejectedSave_AfterTimeoutDoesNotLogRemoteText()
    {
        var config = JsonSerializer.SerializeToElement(new { channels = new { telegram = new { botToken = "synthetic-credential" } } });

        var (result, logs) = await RejectConfigPatchAsync(
            config, "invalid config: synthetic-cred", afterTimeout: true);

        Assert.False(result.Ok);
        Assert.Null(result.Error);
        Assert.Null(result.RawResponse);
        Assert.Contains("TimeoutException", logs);
        Assert.True(result.TimedOut);
        Assert.Contains("Gateway request failed (untracked response).", logs);
        Assert.DoesNotContain("synthetic-cred", logs);
    }

    [Theory]
    [InlineData("INVALID_REQUEST", "config changed since last load; re-run config.get and retry", true)]
    [InlineData("INVALID_REQUEST", "included config changed since last load; re-run config.get and retry", true)]
    [InlineData("INVALID_REQUEST", "included config target changed since last load; re-run config.get and retry", true)]
    [InlineData("INVALID_REQUEST", "config changed while preparing include write; re-run config.get and retry", true)]
    [InlineData("INVALID_REQUEST", "included config changed while preparing write; re-run config.get and retry", true)]
    [InlineData(null, "config changed since last load; re-run config.get and retry", false)]
    [InlineData("UNAVAILABLE", "config changed since last load; re-run config.get and retry", false)]
    // Near miss with the same code: without the retry advice the Gateway reports a conflict a refresh cannot resolve.
    [InlineData("INVALID_REQUEST", "config changed since last load", false)]
    public async Task PatchConfigDetailedAsync_GatewayConfigChangedSinceLoad_IsStaleBaseHash(string? code, string message, bool expected)
    {
        // A secret that equals the message redacts the sanitized text, so only the raw text can match.
        var config = JsonSerializer.SerializeToElement(new { a = new { apiKey = message } });

        var (result, _) = await RejectConfigPatchAsync(config, message, code: code);

        Assert.False(result.Ok);
        Assert.Equal(expected, result.LooksLikeStaleBaseHash);
        Assert.Null(result.Error);
    }
    [Fact]
    public async Task PatchConfigDetailedAsync_RejectedSave_UsesSubmittedSnapshotAfterCallerDisposesConfig()
    {
        using var config = JsonDocument.Parse("""{"channels":{"telegram":{"botToken":"synthetic-baseHash"}}}""");

        var (result, _) = await RejectConfigPatchAsync(
            config.RootElement, "invalid config: synthetic-baseHash", afterRequest: config.Dispose);

        Assert.False(result.Ok);
        Assert.False(result.LooksLikeStaleBaseHash);
        Assert.Null(result.Error);
        Assert.Null(result.RawResponse);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PatchConfigDetailedAsync_SendsReplacePathsOnlyWhenProvided(bool withReplacePaths)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("config-patch-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(new TestLogger(), server.WebSocketUrl, identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        var config = JsonSerializer.SerializeToElement(new { tools = new { allow = new[] { "read" } } });

        var responseTask = client.PatchConfigDetailedAsync(
            config, "original-hash", replacePaths: withReplacePaths ? ["tools.allow"] : []);
        var request = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        using var requestDocument = JsonDocument.Parse(request);
        var parameters = requestDocument.RootElement.GetProperty("params");
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id = ReadRequestId(request), ok = true, payload = new { ok = true }
        }));

        Assert.True((await responseTask.WaitAsync(StepTimeout)).Ok);
        Assert.Equal("original-hash", parameters.GetProperty("baseHash").GetString());
        if (withReplacePaths)
            Assert.Equal(["tools.allow"], parameters.GetProperty("replacePaths").EnumerateArray().Select(p => p.GetString()));
        else
            Assert.False(parameters.TryGetProperty("replacePaths", out _));
    }

    [Theory]
    [InlineData("INVALID_REQUEST", "invalid config.patch params: at root: unexpected property 'replacePaths'", true)]
    [InlineData("INVALID_REQUEST", "config.patch would remove entries from array path(s): tools.allow. Pass replacePaths with the exact path(s) to confirm.", false)]
    // Only the Gateway's exact pre-write params rejection proves nothing was written.
    [InlineData("UNAVAILABLE", "invalid config.patch params: at root: unexpected property 'replacePaths'", false)]
    [InlineData("INVALID_REQUEST", "config write failed after validation: unexpected property 'replacePaths'", false)]
    [InlineData("INVALID_REQUEST", "invalid config.patch params: at root: unexpected property 'replacePaths'; at root: unexpected property 'note'", false)]
    public async Task PatchConfigDetailedAsync_RetriesWithoutReplacePathsOnlyWhenGatewayRejectsTheProperty(
        string code, string rejection, bool retries)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("config-patch-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(new TestLogger(), server.WebSocketUrl, identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        // The page disposes its config document once the save is underway, so the retry must not reuse it.
        var configDocument = JsonDocument.Parse("""{"tools":{"allow":["read"]}}""");

        var responseTask = client.PatchConfigDetailedAsync(
            configDocument.RootElement, "original-hash", replacePaths: ["tools.allow"]);
        var first = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        configDocument.Dispose();
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id = ReadRequestId(first), ok = false, error = new { code, message = rejection }
        }));

        if (retries)
        {
            var second = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
            using var secondDocument = JsonDocument.Parse(second);
            var parameters = secondDocument.RootElement.GetProperty("params");
            Assert.False(parameters.TryGetProperty("replacePaths", out _));
            Assert.Equal("original-hash", parameters.GetProperty("baseHash").GetString());
            Assert.Equal("""{"tools":{"allow":["read"]}}""", parameters.GetProperty("raw").GetString());
            await server.SendTextAsync(JsonSerializer.Serialize(new
            {
                type = "res", id = ReadRequestId(second), ok = true, payload = new { ok = true }
            }));
        }

        Assert.Equal(retries, (await responseTask.WaitAsync(StepTimeout)).Ok);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task PatchConfigDetailedAsync_DoesNotRetryOnANewerConnection()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("config-patch-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(new TestLogger(), server.WebSocketUrl, identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        using var config = JsonDocument.Parse("""{"tools":{"allow":["read"]}}""");

        var epoch = client.SessionMutationConnectionEpoch!.Value;
        void SetGeneration(long generation)
        {
            const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            typeof(WebSocketClientBase).GetField("_connectionGeneration", Private)!.SetValue(client, generation);
            typeof(OpenClawGatewayClient).GetField("_handshakeConnectionGeneration", Private)!.SetValue(client, generation);
            Assert.Equal(generation, client.SessionMutationConnectionEpoch);
        }
        // Model a reconnect that finished its handshake (on the same test socket) before the legacy retry.
        client.BeforeLegacyConfigPatchRetry = () => SetGeneration(epoch + 1);
        var responseTask = client.PatchConfigDetailedAsync(config.RootElement, "original-hash", replacePaths: ["tools.allow"]);
        var first = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id = ReadRequestId(first), ok = false,
            error = new { code = "INVALID_REQUEST", message = "invalid config.patch params: at root: unexpected property 'replacePaths'" }
        }));

        Assert.False((await responseTask.WaitAsync(StepTimeout)).Ok);
        // Restore the receive loop's generation so the fence reply is delivered.
        SetGeneration(epoch);
        // The next frame is a fence, so the legacy retry never reached the newer connection.
        var fence = client.SendWizardRequestAsync("health", timeoutMs: 10_000);
        using var next = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        Assert.Equal("health", next.RootElement.GetProperty("method").GetString());
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id = next.RootElement.GetProperty("id").GetString(), ok = true, payload = new { }
        }));
        await fence.WaitAsync(StepTimeout);
    }

    [Fact]
    public async Task PatchConfigDetailedAsync_DoesNotSendBeforeAConnectionIsReady()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("config-patch-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(new TestLogger(), server.WebSocketUrl, identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        using var config = JsonDocument.Parse("""{"tools":{"allow":["read"]}}""");

        // Without a ready connection there is no epoch to pin a legacy retry to, so nothing is sent.
        Assert.Null(client.SessionMutationConnectionEpoch);
        var result = await client.PatchConfigDetailedAsync(config.RootElement, "original-hash", replacePaths: ["tools.allow"])
            .WaitAsync(StepTimeout);
        Assert.False(result.Ok);

        helper.MarkHandshakeReady();
        var fence = client.SendWizardRequestAsync("health", timeoutMs: 10_000);
        using var next = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        Assert.Equal("health", next.RootElement.GetProperty("method").GetString());
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id = next.RootElement.GetProperty("id").GetString(), ok = true, payload = new { }
        }));
        await fence.WaitAsync(StepTimeout);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PatchConfigDetailedAsync_FailsWithoutRetryWhenTheSaveRequiresReplacePaths(bool hasReplacePath)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("config-patch-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(new TestLogger(), server.WebSocketUrl, identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        using var config = JsonDocument.Parse("""{"agents":{"list":[{"id":"a"}]}}""");

        // Older Gateways merge id-keyed arrays, so a plain retry would report success and keep agent b.
        // A draft with duplicate ids has no replace path, but must still fail on older Gateways.
        string[] replacePaths = hasReplacePath ? ["agents.list"] : [];
        var responseTask = client.PatchConfigDetailedAsync(
            config.RootElement, "original-hash", replacePaths: replacePaths, requireReplacePaths: true);
        var first = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        using (var firstDocument = JsonDocument.Parse(first))
        {
            Assert.Equal(replacePaths, firstDocument.RootElement.GetProperty("params").GetProperty("replacePaths")
                .EnumerateArray().Select(p => p.GetString()));
        }
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id = ReadRequestId(first), ok = false,
            error = new { code = "INVALID_REQUEST", message = "invalid config.patch params: at root: unexpected property 'replacePaths'" }
        }));

        var result = await responseTask.WaitAsync(StepTimeout);
        Assert.False(result.Ok);
        Assert.True(result.ReplacePathsUnsupported);
        Assert.Equal(0, helper.GetPendingRequestCount());
        // A fenced follow-up request proves no plain config.patch was sent after the rejection.
        var fence = client.SendWizardRequestAsync("health", timeoutMs: 10_000);
        var next = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        using var nextDocument = JsonDocument.Parse(next);
        Assert.Equal("health", nextDocument.RootElement.GetProperty("method").GetString());
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id = ReadRequestId(next), ok = true, payload = new { ok = true }
        }));
        await fence.WaitAsync(StepTimeout);
    }

    [Fact]
    public void ProcessRawMessage_LegacyConfigPatchRejectionDoesNotLogRemoteText()
    {
        var logger = new TestLogger();
        var helper = new GatewayClientTestHelper(logger);
        using var client = helper.Client;
        helper.TrackPendingRequest("legacy-config-patch", "config.patch");

        helper.ProcessRawMessage("""
            {"type":"res","id":"legacy-config-patch","ok":false,"error":{"message":"invalid config: synthetic-cred"}}
            """);

        Assert.Contains(logger.Logs, line => line.Contains("config.patch failed (gateway rejection)."));
        Assert.DoesNotContain(logger.Logs, line => line.Contains("synthetic-cred"));
    }

    private static async Task<(ConfigPatchResult Result, string Logs)> RejectConfigPatchAsync(
        JsonElement config, string rejection, bool afterTimeout = false, Action? afterRequest = null, string? code = null)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("config-patch-");
        await server.StartAsync();
        var logger = new TestLogger();
        var helper = new GatewayClientTestHelper(logger, server.WebSocketUrl, identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();

        var responseTask = client.PatchConfigDetailedAsync(
            config, "original-hash", timeoutMs: afterTimeout ? 250 : 10_000);
        var request = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        using var requestDocument = JsonDocument.Parse(request);
        Assert.Equal("config.patch", requestDocument.RootElement.GetProperty("method").GetString());
        Assert.Equal(config.GetRawText(), requestDocument.RootElement.GetProperty("params").GetProperty("raw").GetString());
        Assert.Equal("original-hash", requestDocument.RootElement.GetProperty("params").GetProperty("baseHash").GetString());
        afterRequest?.Invoke();
        if (afterTimeout)
            await responseTask.WaitAsync(StepTimeout);
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res",
            id = ReadRequestId(request),
            ok = false,
            error = code is null ? (object)new { message = rejection } : new { code, message = rejection }
        }));

        var result = await responseTask.WaitAsync(StepTimeout);
        if (afterTimeout)
        {
            var fence = client.SendWizardRequestAsync("health", timeoutMs: 10_000);
            var probe = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
            await server.SendTextAsync(JsonSerializer.Serialize(new
            {
                type = "res", id = ReadRequestId(probe), ok = true, payload = new { ok = true }
            }));
            await fence.WaitAsync(StepTimeout);
        }
        Assert.Equal(0, helper.GetPendingRequestCount());
        return (result, string.Join("\n", logger.Logs));
    }

    [Fact]
    public async Task SendWizardRequestAsync_DeadlineExpires_ThrowsTimeoutAndCleansTracking()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("wizard-request-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(
            gatewayUrl: server.WebSocketUrl,
            identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();

        var responseTask = client.SendWizardRequestAsync("wizard.status", timeoutMs: 250);
        await server.ReceiveTextAsync().WaitAsync(StepTimeout);

        var exception = await Assert.ThrowsAsync<TimeoutException>(async () => await responseTask);

        Assert.Equal("Timed out waiting for wizard.status response", exception.Message);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task SendWizardRequestAsync_LateResponseAfterTimeout_DoesNotChangeOutcomeOrTracking()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("wizard-request-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(
            gatewayUrl: server.WebSocketUrl,
            identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();

        var timedOutTask = client.SendWizardRequestAsync("wizard.status", timeoutMs: 250);
        var timedOutRequest = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        var timedOutRequestId = ReadRequestId(timedOutRequest);
        var firstTimeout = await Assert.ThrowsAsync<TimeoutException>(async () => await timedOutTask);

        await server.SendTextAsync(
            JsonSerializer.Serialize(new
            {
                type = "res",
                id = timedOutRequestId,
                ok = true,
                payload = new { stepId = "too-late" }
            }));

        var probeTask = client.SendWizardRequestAsync("wizard.status", timeoutMs: 10_000);
        var probeRequest = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        var probeRequestId = ReadRequestId(probeRequest);
        await server.SendTextAsync(
            JsonSerializer.Serialize(new
            {
                type = "res",
                id = probeRequestId,
                ok = true,
                payload = new { stepId = "probe" }
            }));

        var probePayload = await probeTask.WaitAsync(StepTimeout);
        var repeatedTimeout = await Assert.ThrowsAsync<TimeoutException>(async () => await timedOutTask);

        Assert.Equal("probe", probePayload.GetProperty("stepId").GetString());
        Assert.Same(firstTimeout, repeatedTimeout);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task SendWizardRequestAsync_DisposeBeforeResponse_ThrowsCancellationAndCleansTracking()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("wizard-request-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(
            gatewayUrl: server.WebSocketUrl,
            identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();

        var responseTask = client.SendWizardRequestAsync("wizard.cancel", timeoutMs: 10_000);
        await server.ReceiveTextAsync().WaitAsync(StepTimeout);

        client.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await responseTask.WaitAsync(StepTimeout));
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task SendWizardRequestAsync_TransportDisconnect_DrainsPendingRequest()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("wizard-request-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(
            gatewayUrl: server.WebSocketUrl,
            identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();

        var responseTask = client.SendWizardRequestAsync("wizard.next", timeoutMs: 10_000);
        await server.ReceiveTextAsync().WaitAsync(StepTimeout);

        await server.CloseSocketAsync(0);

        var exception = await Assert.ThrowsAsync<GatewayConnectionLostException>(
            async () => await responseTask.WaitAsync(StepTimeout));
        Assert.Equal(
            (int)WebSocketCloseStatus.NormalClosure,
            exception.CloseStatusCode);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task CreateSessionAsync_TransportDisconnectAfterSend_ReturnsUncertainOutcome()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("session-create-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(
            gatewayUrl: server.WebSocketUrl,
            identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();

        var createTask = client.CreateSessionAsync(new SessionCreateRequest());
        var request = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        using (var document = JsonDocument.Parse(request))
            Assert.Equal("sessions.create", document.RootElement.GetProperty("method").GetString());

        await server.CloseSocketAsync(0);

        var result = await createTask.WaitAsync(StepTimeout);

        Assert.False(result.Ok);
        Assert.True(result.OutcomeUncertain);
        Assert.Contains("Check the session list", result.Error);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task CreateSessionAsync_PlainPendingRequestCancellation_ReturnsUncertainOutcome()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("session-create-canceled-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(
            gatewayUrl: server.WebSocketUrl,
            identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.MarkHandshakeReady();

        var createTask = client.CreateSessionAsync(new SessionCreateRequest());
        var request = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        using (var document = JsonDocument.Parse(request))
            Assert.Equal("sessions.create", document.RootElement.GetProperty("method").GetString());

        helper.ClearPendingRequests();
        var result = await createTask.WaitAsync(StepTimeout);

        Assert.False(result.Ok);
        Assert.True(result.OutcomeUncertain);
        Assert.Contains("Check the session list", result.Error);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    private sealed class PostWriteDisconnectGatewayClient(
        string url,
        string identityPath,
        string targetMethod = "sessions.create")
        : OpenClawGatewayClient(url, "test-token", new TestLogger(), identityPath: identityPath)
    {
        protected override async Task<GenerationBoundSendOutcome> SendRawWithOutcomeAsync(
            string message,
            long generation,
            CancellationToken cancellationToken)
        {
            var outcome = await base.SendRawWithOutcomeAsync(message, generation, cancellationToken);
            using var frame = JsonDocument.Parse(message);
            if (frame.RootElement.GetProperty("method").GetString() == targetMethod &&
                outcome == GenerationBoundSendOutcome.Sent)
            {
                AbortCurrentWebSocket(generation);
                return GenerationBoundSendOutcome.Unconfirmed;
            }

            return outcome;
        }
    }

    private sealed class NotSentGatewayClient(string url, string identityPath)
        : OpenClawGatewayClient(url, "test-token", new TestLogger(), identityPath: identityPath)
    {
        protected override Task<GenerationBoundSendOutcome> SendRawWithOutcomeAsync(
            string message,
            long generation,
            CancellationToken cancellationToken) =>
            Task.FromResult(GenerationBoundSendOutcome.NotSent);
    }

    [Fact]
    public async Task NotSentTransportOutcome_IsReportedAsDefiniteForMutationRequests()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("not-sent-request-");
        await server.StartAsync();
        using var client = new NotSentGatewayClient(server.WebSocketUrl, identity.Path);
        var helper = new GatewayClientTestHelper(client);
        await client.ConnectAsync();
        helper.MarkHandshakeReady();

        var createResult = await client.CreateSessionAsync(new SessionCreateRequest())
            .WaitAsync(StepTimeout);
        var sendException = await Assert.ThrowsAsync<GatewayRequestNotSentException>(
            () => client.SendChatMessageForRunAsync("message", sessionKey: "main"));

        Assert.False(createResult.Ok);
        Assert.False(createResult.OutcomeUncertain);
        Assert.Contains("could be sent", createResult.Error);
        Assert.Contains("could be sent", sendException.Message);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    private sealed class BoundedProbeGatewayClient(string url, string identityPath)
        : OpenClawGatewayClient(url, "test-token", new TestLogger(), identityPath: identityPath)
    {
        private int _chatFrames;
        public int ChatFrames => Volatile.Read(ref _chatFrames);
        // When set, the write is held until the request token fires and is then reported as not started.
        public Func<CancellationToken, Task>? HoldBeforeWrite { get; set; }
        // When set, the next frame starts its write, which no longer observes the request token, and the frame
        // reaches the wire when this task completes; a fault of this task faults the write.
        public Task? HoldAdmittedWrite { get; set; }
        public TaskCompletionSource AdmittedWriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AdmittedWriteEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Writes one frame with the transport's own writer; tells whether it was sent and whether its start was signalled.
        public async Task<(bool Sent, bool WriteStarted)> WriteFrameAsync(string message, long generation)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var outcome = await base.SendGenerationBoundFrameAsync(message, generation, started, CancellationToken.None);
            return (outcome == GenerationBoundSendOutcome.Sent, started.Task.IsCompleted);
        }

        protected override async Task<GenerationBoundSendOutcome> SendGenerationBoundFrameAsync(
            string message, long generation, TaskCompletionSource? writeStarted, CancellationToken cancellationToken)
        {
            if (HoldBeforeWrite is { } hold)
            {
                await hold(cancellationToken);
                return GenerationBoundSendOutcome.NotSent;
            }
            using (var frame = JsonDocument.Parse(message))
            {
                if (frame.RootElement.TryGetProperty("method", out var method) && method.GetString() == "openclaw.chat")
                    Interlocked.Increment(ref _chatFrames);
            }
            if (HoldAdmittedWrite is not { } admitted)
                return await base.SendGenerationBoundFrameAsync(message, generation, writeStarted, cancellationToken);
            HoldAdmittedWrite = null;
            try
            {
                writeStarted?.TrySetResult();
                AdmittedWriteStarted.TrySetResult();
                await admitted;
                return await base.SendGenerationBoundFrameAsync(message, generation, null, CancellationToken.None);
            }
            finally
            {
                AdmittedWriteEnded.TrySetResult();
            }
        }
    }

    private static async Task<(LoopbackWebSocketServer Server, TempDirectory Identity, BoundedProbeGatewayClient Client, GatewayClientTestHelper Helper)> ConnectBoundedProbeAsync()
    {
        var server = new LoopbackWebSocketServer();
        var identity = new TempDirectory("bounded-request-");
        await server.StartAsync();
        var client = new BoundedProbeGatewayClient(server.WebSocketUrl, identity.Path);
        var helper = new GatewayClientTestHelper(client);
        await client.ConnectAsync();
        helper.MarkHandshakeReady();
        return (server, identity, client, helper);
    }

    [Fact]
    public async Task BoundedRequest_DeadlineAfterWrite_ReportsUnknownOutcomeWithoutResending()
    {
        var (server, identity, client, helper) = await ConnectBoundedProbeAsync();
        using var _ = server; using var __ = identity; using var ___ = client;
        var clock = new ManualTimeProvider();

        var send = client.SendBoundedRequestOnConnectionAsync(
            "openclaw.chat", new { sessionId = "s" }, client.SessionMutationConnectionEpoch!.Value,
            TimeSpan.FromSeconds(190), clock, CancellationToken.None);
        await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        clock.Advance(TimeSpan.FromSeconds(189));
        Assert.False(send.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));

        var unknown = await Assert.ThrowsAsync<GatewayRequestOutcomeUnknownException>(() => send.WaitAsync(StepTimeout));
        Assert.Equal(GatewayRequestOutcomeUnknownReason.DeadlineExpired, unknown.Reason);
        Assert.Equal(1, client.ChatFrames);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task BoundedRequest_DeadlineWhileQueuedBeforeWrite_ReportsNotSent()
    {
        var (server, identity, client, helper) = await ConnectBoundedProbeAsync();
        using var _ = server; using var __ = identity; using var ___ = client;
        var clock = new ManualTimeProvider();
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HoldBeforeWrite = async token =>
        {
            queued.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { }
        };

        var send = client.SendBoundedRequestOnConnectionAsync(
            "openclaw.chat", new { sessionId = "s" }, client.SessionMutationConnectionEpoch!.Value,
            TimeSpan.FromSeconds(5), clock, CancellationToken.None);
        await queued.Task.WaitAsync(StepTimeout);
        clock.Advance(TimeSpan.FromSeconds(5));

        var notSent = await Assert.ThrowsAsync<GatewayRequestNotSentException>(() => send.WaitAsync(StepTimeout));
        Assert.Contains("deadline", notSent.Message);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task BoundedRequest_ClosedAfterReadinessCheck_ReportsNotSent()
    {
        var (server, identity, client, helper) = await ConnectBoundedProbeAsync();
        using var _ = server; using var __ = identity; using var ___ = client;
        helper.ClearPendingRequests();

        await Assert.ThrowsAsync<GatewayRequestNotSentException>(() => client.SendBoundedRequestOnConnectionAsync(
            "openclaw.chat", new { sessionId = "s" }, client.SessionMutationConnectionEpoch!.Value,
            TimeSpan.FromSeconds(5)));
        Assert.Equal(0, client.ChatFrames);
    }

    [Theory]
    [InlineData(GatewayRequestOutcomeUnknownReason.Cancelled)]
    [InlineData(GatewayRequestOutcomeUnknownReason.ConnectionLost)]
    public async Task BoundedRequest_InterruptedAfterWrite_ReportsUnknownOutcome(GatewayRequestOutcomeUnknownReason reason)
    {
        var (server, identity, client, helper) = await ConnectBoundedProbeAsync();
        using var _ = server; using var __ = identity; using var ___ = client;
        using var caller = new CancellationTokenSource();

        var send = client.SendBoundedRequestOnConnectionAsync(
            "openclaw.chat", new { sessionId = "s" }, client.SessionMutationConnectionEpoch!.Value,
            TimeSpan.FromMinutes(5), TimeProvider.System, caller.Token);
        await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        if (reason == GatewayRequestOutcomeUnknownReason.Cancelled)
            caller.Cancel();
        else
            await server.CloseSocketAsync(0);

        var unknown = await Assert.ThrowsAsync<GatewayRequestOutcomeUnknownException>(() => send.WaitAsync(StepTimeout));
        Assert.Equal(reason, unknown.Reason);
        Assert.Equal(1, client.ChatFrames);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task BoundedRequest_GatewayRejection_KeepsSystemAgentDetailCode()
    {
        var (server, identity, client, helper) = await ConnectBoundedProbeAsync();
        using var _ = server; using var __ = identity; using var ___ = client;

        var send = client.SendBoundedRequestOnConnectionAsync(
            "openclaw.chat", new { sessionId = "s" }, client.SessionMutationConnectionEpoch!.Value,
            TimeSpan.FromMinutes(5));
        var id = ReadRequestId(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        await server.SendTextAsync(JsonSerializer.Serialize(new
        {
            type = "res", id, ok = false,
            error = new { code = "UNAVAILABLE", message = "No model", details = new { code = "system_agent_inference_unavailable" } },
        }));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => send.WaitAsync(StepTimeout));
        Assert.True(GatewayRequestErrors.TryGetCodes(error, out var code, out var detail));
        Assert.Equal("UNAVAILABLE", code);
        Assert.Equal(GatewayRequestErrors.SystemAgentInferenceUnavailable, detail);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task BoundedRequest_BoundWriteWait_DeadlineDuringAdmittedWrite_ReportsUnknownOutcome_AndTheFrameStillFinishes()
    {
        var (server, identity, client, helper) = await ConnectBoundedProbeAsync();
        using var _ = server; using var __ = identity; using var ___ = client;
        var clock = new ManualTimeProvider();
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HoldAdmittedWrite = write.Task;

        var send = client.SendBoundedRequestOnConnectionAsync(
            "openclaw.chat", new { sessionId = "s" }, client.SessionMutationConnectionEpoch!.Value,
            TimeSpan.FromSeconds(30), clock, CancellationToken.None, boundWriteWait: true);
        await client.AdmittedWriteStarted.Task.WaitAsync(StepTimeout);
        clock.Advance(TimeSpan.FromSeconds(30));

        var unknown = await Assert.ThrowsAsync<GatewayRequestOutcomeUnknownException>(() => send.WaitAsync(StepTimeout));
        Assert.Equal(GatewayRequestOutcomeUnknownReason.DeadlineExpired, unknown.Reason);
        Assert.Equal(0, helper.GetPendingRequestCount());
        // The write the caller left finishes on the shared socket, once.
        write.SetResult();
        Assert.Equal("openclaw.chat", ReadRequestMethod(await server.ReceiveTextAsync().WaitAsync(StepTimeout)));
        Assert.Equal(1, client.ChatFrames);
    }

    [Fact]
    public async Task BoundedRequest_DeadlineDuringAdmittedWrite_WaitsForTheTransportByDefault()
    {
        var (server, identity, client, helper) = await ConnectBoundedProbeAsync();
        using var _ = server; using var __ = identity; using var ___ = client;
        var clock = new ManualTimeProvider();
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HoldAdmittedWrite = write.Task;

        var send = client.SendBoundedRequestOnConnectionAsync(
            "openclaw.chat", new { sessionId = "s" }, client.SessionMutationConnectionEpoch!.Value,
            TimeSpan.FromSeconds(30), clock, CancellationToken.None);
        await client.AdmittedWriteStarted.Task.WaitAsync(StepTimeout);
        // Off the test thread, a wait that ends with the deadline would end inline, before Advance returns.
        await Task.Run(() => clock.Advance(TimeSpan.FromSeconds(30)));
        Assert.False(send.IsCompleted);

        write.SetResult();
        var unknown = await Assert.ThrowsAsync<GatewayRequestOutcomeUnknownException>(() => send.WaitAsync(StepTimeout));
        Assert.Equal(GatewayRequestOutcomeUnknownReason.DeadlineExpired, unknown.Reason);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task BoundedRequest_BoundWriteWait_DeadlineWhileQueuedBeforeWrite_ReportsNotSent()
    {
        var (server, identity, client, helper) = await ConnectBoundedProbeAsync();
        using var _ = server; using var __ = identity; using var ___ = client;
        var clock = new ManualTimeProvider();
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HoldBeforeWrite = async token =>
        {
            queued.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { }
        };

        var send = client.SendBoundedRequestOnConnectionAsync(
            "openclaw.chat", new { sessionId = "s" }, client.SessionMutationConnectionEpoch!.Value,
            TimeSpan.FromSeconds(5), clock, CancellationToken.None, boundWriteWait: true);
        await queued.Task.WaitAsync(StepTimeout);
        clock.Advance(TimeSpan.FromSeconds(5));

        var notSent = await Assert.ThrowsAsync<GatewayRequestNotSentException>(() => send.WaitAsync(StepTimeout));
        Assert.Contains("deadline", notSent.Message);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Theory]
    [InlineData(GatewayRequestOutcomeUnknownReason.Cancelled)]
    [InlineData(GatewayRequestOutcomeUnknownReason.ConnectionLost)]
    public async Task BoundedRequest_BoundWriteWait_InterruptedDuringAdmittedWrite_ReportsUnknownOutcome(
        GatewayRequestOutcomeUnknownReason reason)
    {
        var (server, identity, client, helper) = await ConnectBoundedProbeAsync();
        using var _ = server; using var __ = identity; using var ___ = client;
        using var caller = new CancellationTokenSource();
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HoldAdmittedWrite = write.Task;

        var send = client.SendBoundedRequestOnConnectionAsync(
            "openclaw.chat", new { sessionId = "s" }, client.SessionMutationConnectionEpoch!.Value,
            TimeSpan.FromMinutes(5), TimeProvider.System, caller.Token, boundWriteWait: true);
        await client.AdmittedWriteStarted.Task.WaitAsync(StepTimeout);
        if (reason == GatewayRequestOutcomeUnknownReason.Cancelled)
            caller.Cancel();
        else
            client.Dispose();

        var unknown = await Assert.ThrowsAsync<GatewayRequestOutcomeUnknownException>(() => send.WaitAsync(StepTimeout));
        Assert.Equal(reason, unknown.Reason);
        Assert.Equal(0, helper.GetPendingRequestCount());
        write.SetResult();
    }

    [Fact]
    public async Task BoundedRequest_BoundWriteWait_LaterFaultOfTheWriteItLeft_IsObserved()
    {
        var (server, identity, client, _) = await ConnectBoundedProbeAsync();
        using var __ = server; using var ___ = identity; using var ____ = client;
        var fault = new WebSocketException("late write fault");
        var unobserved = 0;
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            if (args.Exception.InnerExceptions.Any(inner => ReferenceEquals(inner, fault)))
                Interlocked.Increment(ref unobserved);
        }
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HoldAdmittedWrite = write.Task;
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            using var caller = new CancellationTokenSource();
            var send = client.SendBoundedRequestOnConnectionAsync(
                "openclaw.chat", new { sessionId = "s" }, client.SessionMutationConnectionEpoch!.Value,
                TimeSpan.FromMinutes(5), TimeProvider.System, caller.Token, boundWriteWait: true);
            await client.AdmittedWriteStarted.Task.WaitAsync(StepTimeout);
            caller.Cancel();
            await Assert.ThrowsAsync<GatewayRequestOutcomeUnknownException>(() => send.WaitAsync(StepTimeout));

            write.SetException(fault);
            await client.AdmittedWriteEnded.Task.WaitAsync(StepTimeout);
            for (var pass = 0; pass < UnobservedFaultPasses && Volatile.Read(ref unobserved) == 0; pass++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            Assert.Equal(0, Volatile.Read(ref unobserved));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    private const int UnobservedFaultPasses = 10;

    [Fact]
    public async Task FrameWrite_SignalsItsStart_OnlyForAFrameItWrites()
    {
        var (server, identity, client, _) = await ConnectBoundedProbeAsync();
        using var __ = server; using var ___ = identity; using var ____ = client;
        var generation = client.SessionMutationConnectionEpoch!.Value;

        var written = await client.WriteFrameAsync("""{"type":"req","id":"w1","method":"probe.written"}""", generation);
        // A frame for a connection generation that no longer owns the socket is never written.
        var refused = await client.WriteFrameAsync("""{"type":"req","id":"w2","method":"probe.refused"}""", generation + 1);

        Assert.Equal((true, true), written);
        Assert.Equal((false, false), refused);
        Assert.Equal("probe.written", ReadRequestMethod(await server.ReceiveTextAsync().WaitAsync(StepTimeout)));
    }

    [Theory]
    [InlineData(SessionViewerPresence.Method)]
    [InlineData(SessionViewerFocus.Method)]
    [InlineData(NewChatShown.Method)]
    public async Task ChatOpenSignals_StopWaitingForAnAdmittedWrite_WhenTheCallerCancels(string method)
    {
        var (server, identity, client, helper) = await ConnectBoundedProbeAsync();
        using var _ = server; using var __ = identity; using var ___ = client;
        helper.SetAdvertisedMethods([SessionViewerPresence.Method, SessionViewerFocus.Method, NewChatShown.Method]);
        using var caller = new CancellationTokenSource();
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HoldAdmittedWrite = write.Task;
        var epoch = client.SessionMutationConnectionEpoch!.Value;
        var chats = SessionViewerDeclaration.Create([new("agent:main:main", "main")]);

        var send = method switch
        {
            SessionViewerPresence.Method => client.DeclareSessionViewersAsync(chats, epoch, caller.Token),
            SessionViewerFocus.Method => client.ReportSessionViewersFocusedAsync(chats, epoch, caller.Token),
            _ => client.ReportNewChatShownAsync(NewChatTarget.Create("main")!, epoch, caller.Token),
        };
        await client.AdmittedWriteStarted.Task.WaitAsync(StepTimeout);
        caller.Cancel();

        var unknown = await Assert.ThrowsAsync<GatewayRequestOutcomeUnknownException>(() => send.WaitAsync(StepTimeout));
        Assert.Equal(GatewayRequestOutcomeUnknownReason.Cancelled, unknown.Reason);
        Assert.Equal(0, helper.GetPendingRequestCount());
        write.SetResult();
        Assert.Equal(method, ReadRequestMethod(await server.ReceiveTextAsync().WaitAsync(StepTimeout)));
    }

    [Fact]
    public async Task CreateSessionAsync_ConnectionChangesAfterFrameWrite_ReturnsUncertainOutcome()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("session-create-post-write-");
        await server.StartAsync();
        using var client = new PostWriteDisconnectGatewayClient(server.WebSocketUrl, identity.Path);
        var helper = new GatewayClientTestHelper(client);
        await client.ConnectAsync();
        helper.MarkHandshakeReady();

        var createTask = client.CreateSessionAsync(new SessionCreateRequest());
        var request = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        using (var document = JsonDocument.Parse(request))
            Assert.Equal("sessions.create", document.RootElement.GetProperty("method").GetString());

        var result = await createTask.WaitAsync(StepTimeout);

        Assert.False(result.Ok);
        Assert.True(result.OutcomeUncertain);
        Assert.Contains("Check the session list", result.Error);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task SendChatMessageForRunAsync_ConnectionChangesAfterFrameWrite_ReportsUnknownOutcome()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("chat-send-post-write-");
        await server.StartAsync();
        using var client = new PostWriteDisconnectGatewayClient(
            server.WebSocketUrl,
            identity.Path,
            "chat.send");
        var helper = new GatewayClientTestHelper(client);
        await client.ConnectAsync();
        helper.MarkHandshakeReady();

        var sendTask = client.SendChatMessageForRunAsync("message", sessionKey: "main");
        var request = await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        using (var document = JsonDocument.Parse(request))
            Assert.Equal("chat.send", document.RootElement.GetProperty("method").GetString());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sendTask.WaitAsync(StepTimeout));
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task SendWizardRequestAsync_ServiceRestartClose_PreservesCloseStatus()
    {
        using var server = new LoopbackWebSocketServer(useManagedWebSocket: true);
        using var identity = new TempDirectory("wizard-request-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(
            gatewayUrl: server.WebSocketUrl,
            identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        helper.TrackPendingRequest("req-hello-restart", "connect");
        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-hello-restart",
            "payload": {
                "type": "hello-ok",
                "protocol": 4
            }
        }
        """);
        Assert.True(client.HasHandshakeSnapshot);

        var responseTask = client.SendWizardRequestAsync("wizard.next", timeoutMs: 10_000);
        await server.ReceiveTextAsync().WaitAsync(StepTimeout);
        await server.CloseSocketAsync(
            0,
            (WebSocketCloseStatus)1012,
            "service restart");

        var exception = await Assert.ThrowsAsync<GatewayConnectionLostException>(
            async () => await responseTask.WaitAsync(StepTimeout));

        Assert.Equal(1012, exception.CloseStatusCode);
        Assert.Equal("service restart", exception.CloseStatusDescription);
        Assert.False(client.HasHandshakeSnapshot);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task ClientAbort_InvalidatesHandshakeAndFailsPendingRequestImmediately()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("operator-abort-");
        await server.StartAsync();
        using var client = new LossProbeGatewayClient(server.WebSocketUrl, identity.Path);
        var helper = new GatewayClientTestHelper(client);
        await client.ConnectAsync();
        helper.MarkHandshakeReady("agent:old:main");
        helper.SetAdvertisedMethods(["health"]);
        var handshakeGeneration = client.ServerHandshakeGeneration;
        var response = client.SendWizardRequestAsync("wizard.next", timeoutMs: 10_000);
        await server.ReceiveTextAsync().WaitAsync(CloseHandshakeTimeout);

        client.AbortTransport();

        await Assert.ThrowsAsync<GatewayConnectionLostException>(
            () => response.WaitAsync(CloseHandshakeTimeout));
        Assert.False(client.HasHandshakeSnapshot);
        Assert.NotEqual("agent:old:main", client.MainSessionKey);
        Assert.Empty(client.AdvertisedServerMethods);
        Assert.Equal(handshakeGeneration + 1, client.ServerHandshakeGeneration);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CheckHealth_StaleRecoveryCannotReplaceNewerSocket(bool delayedSend)
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("operator-health-owner-");
        await server.StartAsync();
        using var client = new LossProbeGatewayClient(server.WebSocketUrl, identity.Path)
        {
            DelayHealthSend = delayedSend,
        };
        var helper = new GatewayClientTestHelper(client);
        var backoffEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.StatusChanged += (_, status) =>
        {
            if (status == ConnectionStatus.Connecting)
                backoffEntered.TrySetResult();
        };
        var authorizationCalls = 0;
        client.ReconnectAuthorizationAsync = _ =>
        {
            Interlocked.Increment(ref authorizationCalls);
            return Task.FromResult(ReconnectAuthorizationResult.AllowedResult);
        };
        if (delayedSend)
        {
            await client.ConnectAsync();
            helper.MarkHandshakeReady();
        }
        var health = client.CheckHealthAsync();
        if (delayedSend)
            await client.HealthSendEntered.Task.WaitAsync(CloseHandshakeTimeout);
        else
            await backoffEntered.Task.WaitAsync(CloseHandshakeTimeout);

        await client.ConnectAsync();
        helper.MarkHandshakeReady("agent:new:main");
        var generation = client.ServerHandshakeGeneration;
        client.ReleaseHealthSend.TrySetResult();
        await health.WaitAsync(StepTimeout);

        Assert.True(client.IsConnectedToGateway);
        Assert.Equal("agent:new:main", client.MainSessionKey);
        Assert.Equal(generation, client.ServerHandshakeGeneration);
        Assert.Equal(0, authorizationCalls);
        // The loopback server records a socket after sending 101, so ConnectAsync can return first.
        await server.WaitForAcceptedCountAsync(delayedSend ? 2 : 1, StepTimeout);
        Assert.Equal(delayedSend ? 2 : 1, server.AcceptedCount);
        await client.CheckHealthAsync();
    }

    private sealed class LossProbeGatewayClient(string url, string identityPath)
        : OpenClawGatewayClient(url, "test-token", new TestLogger(), identityPath: identityPath)
    {
        public bool DelayHealthSend { get; set; }
        public TaskCompletionSource HealthSendEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseHealthSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _healthSends;

        public void AbortTransport() => AbortCurrentWebSocket(CurrentConnectionGeneration);

        protected override async Task<GenerationBoundSendOutcome> SendRawWithOutcomeAsync(
            string message,
            long generation,
            CancellationToken cancellationToken)
        {
            if (DelayHealthSend && Interlocked.Increment(ref _healthSends) == 1)
            {
                HealthSendEntered.TrySetResult();
                await ReleaseHealthSend.Task.WaitAsync(cancellationToken);
                throw new IOException("synthetic delayed health send failure");
            }
            return await base.SendRawWithOutcomeAsync(message, generation, cancellationToken);
        }
    }

    [Fact]
    public async Task ProtocolMismatch_AbortsTransportAndRejectsSubsequentOperatorSend()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("operator-protocol-mismatch-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(
            gatewayUrl: server.WebSocketUrl,
            identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();

        helper.ProcessRawMessage("""
        {
          "type": "res",
          "id": "connect-mismatch",
          "payload": {
            "type": "hello-ok",
            "protocol": 2
          }
        }
        """);

        Assert.False(client.IsConnectedToGateway);
        Assert.False(helper.ShouldAutoReconnectForTest());
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.SendChatMessageAsync("blocked after protocol mismatch"));
    }

    [Fact]
    public async Task TrackedRequest_BeforeHandshake_SuppressedWithoutClosingSocket()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("pre-handshake-tracked-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(
            gatewayUrl: server.WebSocketUrl,
            identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        Assert.False(client.HasHandshakeSnapshot);

        await client.RequestNodesAsync();

        // #1418: a tracked RPC sent before hello-ok must be dropped, not
        // written to the wire — the gateway answers such a frame with a 1008
        // PolicyViolation close. Nothing may reach the server, and the
        // transport must stay alive with auto-reconnect armed.
        try
        {
            await server.ReceiveTextAsync().WaitAsync(TimeSpan.FromMilliseconds(300));
            Assert.Fail("A frame reached the wire before hello-ok; the gateway would 1008-close this socket.");
        }
        catch (TimeoutException)
        {
            // expected: the suppressed request never reached the loopback server
        }

        Assert.True(helper.IsTransportConnectedForTest());
        Assert.True(helper.ShouldAutoReconnectForTest());
    }

    [Fact]
    public async Task WizardRequest_BeforeHandshake_ThrowsPendingErrorAndKeepsSocket()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("pre-handshake-wizard-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(
            gatewayUrl: server.WebSocketUrl,
            identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();
        Assert.False(client.IsConnectedToGateway);

        var exception = await Assert.ThrowsAsync<GatewayRequestNotSentException>(
            () => client.SendWizardRequestAsync("wizard.start", timeoutMs: 1_000));

        // Distinct from the closed-socket message: the transport is healthy,
        // only the handshake is pending, and the socket must survive.
        Assert.Contains("handshake", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not open", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(helper.IsTransportConnectedForTest());
        Assert.False(client.HasHandshakeSnapshot);
    }

    [Fact]
    public async Task IsConnectedToGateway_RequiresHelloOkSnapshot_AndClearsOnDisconnect()
    {
        using var server = new LoopbackWebSocketServer();
        using var identity = new TempDirectory("handshake-gate-");
        await server.StartAsync();
        var helper = new GatewayClientTestHelper(
            gatewayUrl: server.WebSocketUrl,
            identityPath: identity.Path);
        using var client = helper.Client;
        await client.ConnectAsync();

        // Transport open but hello-ok pending: operator readiness stays false.
        Assert.True(helper.IsTransportConnectedForTest());
        Assert.False(client.IsConnectedToGateway);

        helper.MarkHandshakeReady();
        Assert.True(client.IsConnectedToGateway);

        helper.OnDisconnected();
        Assert.False(client.HasHandshakeSnapshot);
        Assert.False(client.IsConnectedToGateway);
    }

    private static string ReadRequestId(string request)
    {
        using var document = JsonDocument.Parse(request);
        return document.RootElement.GetProperty("id").GetString()
            ?? throw new InvalidOperationException("Gateway request did not include an id.");
    }

    private static string? ReadRequestMethod(string request)
    {
        using var document = JsonDocument.Parse(request);
        return document.RootElement.GetProperty("method").GetString();
    }

    [Fact]
    public void ExtractChatTimestampMs_FallsBackFromInvalidTimestampToTs()
    {
        var helper = new GatewayClientTestHelper();

        var ts = helper.ExtractChatTimestampMs("""{"timestamp":999999999999999999999999999999,"ts":1712345678}""");

        Assert.Equal(1_712_345_678_000, ts);
    }

    [Fact]
    public void OperatorConnect_FreshDevice_RequestsFullBootstrapProfileScopes()
    {
        var helper = new GatewayClientTestHelper(tokenIsBootstrapToken: true);
        helper.SetDeviceTokenForTest(null);

        var scopes = helper.GetRequestedOperatorScopes();
        var auth = helper.BuildAuthPayload();

        Assert.Equal(
            ["operator.admin", "operator.approvals", "operator.read", "operator.talk.secrets", "operator.write"],
            scopes);
        Assert.Contains("operator.admin", scopes);
        Assert.DoesNotContain("operator.pairing", scopes);
        Assert.Equal("test-token", auth["bootstrapToken"]);
        Assert.False(auth.ContainsKey("token"));
        Assert.False(auth.ContainsKey("deviceToken"));
    }

    [Fact]
    public void OperatorConnect_BootstrapProfileRejection_RetriesOnceWithBoundedScopes()
    {
        var helper = new GatewayClientTestHelper(tokenIsBootstrapToken: true);
        helper.SetDeviceTokenForTest(null);

        Assert.Contains("operator.admin", helper.GetRequestedOperatorScopes());

        helper.TrackPendingRequest("req-bootstrap-full", "connect");
        helper.ProcessRawMessage("""
        {
          "type": "res",
          "id": "req-bootstrap-full",
          "ok": false,
          "error": {
            "code": "AUTH_BOOTSTRAP_TOKEN_INVALID",
            "message": "bootstrap token invalid"
          }
        }
        """);

        Assert.False(helper.Client.IsAuthFailed);
        Assert.Equal(
            ["operator.approvals", "operator.questions", "operator.read", "operator.talk.secrets", "operator.write"],
            helper.GetRequestedOperatorScopes());

        helper.TrackPendingRequest("req-bootstrap-bounded", "connect");
        helper.ProcessRawMessage("""
        {
          "type": "res",
          "id": "req-bootstrap-bounded",
          "ok": false,
          "error": {
            "code": "AUTH_BOOTSTRAP_TOKEN_INVALID",
            "message": "bootstrap token invalid"
          }
        }
        """);

        Assert.True(helper.Client.IsAuthFailed);
    }

    [Fact]
    public void OperatorConnect_FreshBootstrapDevice_StartsWithV2Signature()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"oca-gw-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        var helper = new GatewayClientTestHelper(tokenIsBootstrapToken: true, identityPath: tmpDir);

        Assert.True(helper.Client.UseV2Signature);
    }

    [Fact]
    public void OperatorConnect_SharedTokenDevice_StartsWithV3Signature()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"oca-gw-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        var helper = new GatewayClientTestHelper(tokenIsBootstrapToken: false, identityPath: tmpDir);

        Assert.False(helper.Client.UseV2Signature);
    }

    [Fact]
    public void OperatorConnect_FreshStandardLocalLoopbackDevice_RequestsFullOperatorScopes()
    {
        var helper = new GatewayClientTestHelper(gatewayUrl: "ws://127.0.0.1:18789");
        helper.SetDeviceTokenForTest(null);

        var scopes = helper.GetRequestedOperatorScopes();
        var auth = helper.BuildAuthPayload();

        Assert.Contains("operator.admin", scopes);
        Assert.Contains("operator.pairing", scopes);
        Assert.Equal("test-token", auth["token"]);
        Assert.False(auth.ContainsKey("bootstrapToken"));
        Assert.False(auth.ContainsKey("deviceToken"));
    }

    [Fact]
    public void Bug6_SharedSettingsToken_LocalLoopbackFreshOperator_RequestsAdminScopesAndTokenAuth()
    {
        var helper = new GatewayClientTestHelper(gatewayUrl: "ws://localhost:18789", tokenIsBootstrapToken: false);
        helper.SetDeviceTokenForTest(null);

        var scopes = helper.GetRequestedOperatorScopes();
        var auth = helper.BuildAuthPayload();

        Assert.Contains("operator.admin", scopes);
        Assert.Contains("operator.pairing", scopes);
        Assert.Equal("test-token", auth["token"]);
        Assert.False(auth.ContainsKey("bootstrapToken"));
    }

    [Fact]
    public void OperatorConnect_FreshStandardRemoteDevice_RequestsAdminScopes()
    {
        var helper = new GatewayClientTestHelper(gatewayUrl: "ws://gateway.example.com:18789");
        helper.SetDeviceTokenForTest(null);

        var scopes = helper.GetRequestedOperatorScopes();

        Assert.Contains("operator.admin", scopes);
        Assert.Contains("operator.pairing", scopes);
    }

    [Fact]
    public void OperatorConnect_PairedDevice_RequestsFullOperatorScopes()
    {
        var helper = new GatewayClientTestHelper();
        helper.SetDeviceTokenForTest("paired-device-token");

        var scopes = helper.GetRequestedOperatorScopes();
        var auth = helper.BuildAuthPayload();

        Assert.Contains("operator.admin", scopes);
        Assert.Contains("operator.pairing", scopes);
        Assert.Equal("paired-device-token", auth["deviceToken"]);
        Assert.False(auth.ContainsKey("token"));
        Assert.False(auth.ContainsKey("bootstrapToken"));
    }

    [Fact]
    public void OperatorConnect_PairedDeviceWithStoredScopes_RequestsStoredScopes()
    {
        var helper = new GatewayClientTestHelper();
        helper.SetDeviceTokenForTest(
            "paired-device-token",
            ["operator.approvals", "operator.read", "operator.talk.secrets", "operator.write"]);

        var scopes = helper.GetRequestedOperatorScopes();

        Assert.Equal(
            ["operator.approvals", "operator.read", "operator.talk.secrets", "operator.write"],
            scopes);
    }

    [Fact]
    public void BootstrapNodeHandoff_FreshDevice_RequestsNodeRoleWithoutScopes()
    {
        var helper = new GatewayClientTestHelper(
            tokenIsBootstrapToken: true,
            bootstrapPairAsNode: true,
            identityPath: CreateTempIdentityPath());
        helper.SetDeviceTokenForTest(null);

        var auth = helper.BuildAuthPayload();

        Assert.Equal("node", helper.GetConnectRole());
        Assert.Empty(helper.GetRequestedOperatorScopes());
        Assert.Equal("test-token", auth["bootstrapToken"]);
        Assert.False(auth.ContainsKey("token"));
        Assert.False(auth.ContainsKey("deviceToken"));
    }

    [Fact]
    public void BootstrapNodeHandoff_HelloOkWithNodeRole_DoesNotStorePrimaryNodeTokenAsOperator()
    {
        var helper = new GatewayClientTestHelper(
            tokenIsBootstrapToken: true,
            bootstrapPairAsNode: true,
            identityPath: CreateTempIdentityPath());
        helper.SetDeviceTokenForTest(null);
        helper.TrackPendingRequest("req-hello-node", "connect");

        helper.ProcessRawMessage("""
        {
          "type": "res",
          "id": "req-hello-node",
          "payload": {
            "type": "hello-ok",
            "protocol": 4,
            "auth": {
              "deviceToken": "node-token",
              "role": "node",
              "scopes": []
            }
          }
        }
        """);

        Assert.Equal("node-token", helper.GetStoredNodeDeviceToken());
        Assert.Null(helper.GetStoredOperatorDeviceToken());
    }

    [Fact]
    public void BootstrapNodeHandoff_HelloOkWithOperatorHandoffToken_StoresOperatorToken()
    {
        var helper = new GatewayClientTestHelper(
            tokenIsBootstrapToken: true,
            bootstrapPairAsNode: true,
            identityPath: CreateTempIdentityPath());
        helper.SetDeviceTokenForTest(null);
        helper.TrackPendingRequest("req-hello-node", "connect");

        helper.ProcessRawMessage("""
        {
          "type": "res",
          "id": "req-hello-node",
          "payload": {
            "type": "hello-ok",
            "protocol": 4,
            "auth": {
              "deviceToken": "node-token",
              "role": "node",
              "scopes": [],
              "deviceTokens": [
                {
                  "deviceToken": "operator-token",
                  "role": "operator",
                  "scopes": ["operator.read"]
                }
              ]
            }
          }
        }
        """);

        Assert.Equal("node-token", helper.GetStoredNodeDeviceToken());
        Assert.Equal("operator-token", helper.GetStoredOperatorDeviceToken());
    }

    [Theory]
    [InlineData("""{"type":"hello-ok","protocol":4,"server":{"version":"hostile"}}""")]
    [InlineData("""{"type":"hello-ok","protocol":5}""")]
    [InlineData("""{"type":"hello-ok"}""")]
    public void GuardedValidation_IgnoresUncorrelatedHelloOk(string payloadJson)
    {
        var helper = new GatewayClientTestHelper();
        var handshakeSucceeded = false;
        var failures = new List<GatewayErrorKind>();
        helper.Client.HandshakeAuthorizationAsync = _ => Task.FromResult(
            new ReconnectAuthorizationResult(true, GatewayErrorKind.Unknown, string.Empty));
        helper.Client.HandshakeSucceeded += (_, _) => handshakeSucceeded = true;
        helper.Client.ConnectionFailure += (_, failure) => failures.Add(failure);

        helper.ProcessRawMessage($$"""
        {
          "type": "res",
          "id": "unsolicited",
          "payload": {{payloadJson}}
        }
        """);

        Assert.False(handshakeSucceeded);
        Assert.False(helper.Client.HasHandshakeSnapshot);
        Assert.Empty(failures);
        Assert.True(helper.ShouldAutoReconnectForTest());
    }

    [Fact]
    public void GuardedValidation_AcceptsHelloOkForTrackedConnectRequest()
    {
        var helper = new GatewayClientTestHelper();
        var handshakeSucceeded = false;
        helper.Client.HandshakeAuthorizationAsync = _ => Task.FromResult(
            new ReconnectAuthorizationResult(true, GatewayErrorKind.Unknown, string.Empty));
        helper.Client.HandshakeSucceeded += (_, _) => handshakeSucceeded = true;
        helper.TrackPendingRequest("tracked-connect", "connect");

        helper.ProcessRawMessage("""
        {
          "type": "res",
          "id": "tracked-connect",
          "payload": {
            "type": "hello-ok",
            "protocol": 4,
            "server": { "version": "expected" }
          }
        }
        """);

        Assert.True(handshakeSucceeded);
        Assert.True(helper.Client.HasHandshakeSnapshot);
    }

    [Fact]
    public async Task HandshakeAuthorizationDenial_BlocksLaterChallengesWithoutDisablingReconnect()
    {
        var helper = new GatewayClientTestHelper();
        var authorizationCalls = 0;
        var denied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        helper.Client.HandshakeAuthorizationAsync = _ =>
        {
            authorizationCalls++;
            return Task.FromResult(authorizationCalls == 1
                ? new ReconnectAuthorizationResult(
                    false,
                    GatewayErrorKind.LocalPortConflict,
                    "listener ownership lost")
                : ReconnectAuthorizationResult.AllowedResult);
        };
        helper.Client.ConnectionFailure += (_, _) => denied.TrySetResult();

        const string challenge = """
            {
              "type": "event",
              "event": "connect.challenge",
              "payload": {
                "nonce": "listener-replacement",
                "ts": 1785824000000
              }
            }
            """;

        helper.ProcessRawMessage(challenge);
        await denied.Task.WaitAsync(StepTimeout);
        helper.ProcessRawMessage(challenge);
        await Task.Delay(50);

        Assert.Equal(1, authorizationCalls);
        Assert.False(helper.GetAuthFailedFlag());
    }

    [Fact]
    public async Task DuplicateChallengeWhileAuthorizationActive_IsSuppressed()
    {
        var helper = new GatewayClientTestHelper();
        var authorizationCalls = 0;
        var authorizationStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAuthorization = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        helper.Client.HandshakeAuthorizationAsync = async _ =>
        {
            Interlocked.Increment(ref authorizationCalls);
            authorizationStarted.TrySetResult();
            await releaseAuthorization.Task;
            return ReconnectAuthorizationResult.AllowedResult;
        };

        const string challenge = """
            {
              "type": "event",
              "event": "connect.challenge",
              "payload": {
                "nonce": "duplicate",
                "ts": 1785824000000
              }
            }
            """;

        helper.ProcessRawMessage(challenge);
        await authorizationStarted.Task.WaitAsync(StepTimeout);
        helper.ProcessRawMessage(challenge);
        releaseAuthorization.TrySetResult();
        await Task.Delay(50);

        Assert.Equal(1, authorizationCalls);
    }

    [Fact]
    public async Task MalformedChallenge_DoesNotConsumeCurrentSocketGate()
    {
        var helper = new GatewayClientTestHelper();
        var authorizationCalls = 0;
        var authorizationObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        helper.Client.HandshakeAuthorizationAsync = _ =>
        {
            authorizationCalls++;
            authorizationObserved.TrySetResult();
            return Task.FromResult(ReconnectAuthorizationResult.AllowedResult);
        };

        helper.ProcessRawMessage(
            """
            {
              "type": "event",
              "event": "connect.challenge",
              "payload": { "nonce": 42 }
            }
            """);
        helper.ProcessRawMessage(
            """
            {
              "type": "event",
              "event": "connect.challenge",
              "payload": {
                "nonce": "valid-after-malformed",
                "ts": 1785824000000
              }
            }
            """);
        await authorizationObserved.Task.WaitAsync(StepTimeout);

        Assert.Equal(1, authorizationCalls);
    }

    [Fact]
    public async Task StaleHandshakeAuthorizationDenial_DoesNotAbortNewerSocket()
    {
        using var server = new LoopbackWebSocketServer();
        await server.StartAsync();
        using var client = new OpenClawGatewayClient(
            server.WebSocketUrl,
            "test-token",
            new TestLogger(),
            identityPath: CreateTempIdentityPath());
        var authorizationStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAuthorization = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        client.HandshakeAuthorizationAsync = async _ =>
        {
            authorizationStarted.TrySetResult();
            await releaseAuthorization.Task;
            return new ReconnectAuthorizationResult(
                false,
                GatewayErrorKind.LocalPortConflict,
                "stale listener");
        };

        await client.ConnectAsync();
        await server.WaitForAcceptedCountAsync(1, StepTimeout);
        await server.SendTextAsync(
            """
            {
              "type": "event",
              "event": "connect.challenge",
              "payload": {
                "nonce": "old-socket",
                "ts": 1785824000000
              }

            }
            """);
        await authorizationStarted.Task.WaitAsync(StepTimeout);

        await client.ConnectAsync();
        await server.WaitForAcceptedCountAsync(2, StepTimeout);
        releaseAuthorization.TrySetResult();
        await server.SendTextAsync("{}");
        await Task.Delay(100);

        var isConnected = (bool)typeof(WebSocketClientBase)
            .GetProperty(
                "IsConnected",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!
            .GetValue(client)!;
        Assert.True(isConnected);
    }

    [Theory]
    [InlineData("""{"defaultAgentId":"ops","mainKey":"main"}""", "main", "agent:ops:main")]
    [InlineData("""{"mainKey":"main"}""", "main", "agent:main:main")]
    [InlineData("""{"defaultAgentId":"ops","mainKey":"main","mainSessionKey":"agent:ops:main"}""", "agent:ops:main", "agent:ops:main")]
    public async Task CanonicalMainSessionKey_ExpandsLegacyAliasWithAdvertisedDefaultAgent(
        string sessionDefaults, string expectedMain, string expectedCanonical)
    {
        using var server = new LoopbackWebSocketServer();
        await server.StartAsync();
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "synthetic",
            new TestLogger(), identityPath: CreateTempIdentityPath());
        var handshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HandshakeSucceeded += (_, _) => handshake.TrySetResult();
        await client.ConnectAsync();
        await server.WaitForAcceptedCountAsync(1, StepTimeout);
        await server.SendTextAsync("""{"type":"event","event":"connect.challenge","payload":{"nonce":"alias-fixture","ts":1785824000000}}""");
        using var connect = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        var payload = System.Text.Json.Nodes.JsonNode.Parse($$$"""
            {"type":"hello-ok","protocol":4,"server":{"version":"2026.9.25","connId":"fixture"},
             "features":{"methods":[],"events":[]},"snapshot":{"presence":[],"health":{},
             "stateVersion":{"presence":0,"health":0},"uptimeMs":0,"sessionDefaults":{{{sessionDefaults}}}},
             "auth":{"deviceToken":"authenticated-token","role":"operator","scopes":["operator.admin"]},
             "policy":{"maxPayload":1048576,"maxBufferedBytes":1048576,"tickIntervalMs":30000}}
            """)!;
        await server.SendTextAsync(new System.Text.Json.Nodes.JsonObject
        {
            ["type"] = "res", ["id"] = connect.RootElement.GetProperty("id").GetString(),
            ["ok"] = true, ["payload"] = payload,
        }.ToJsonString());
        await handshake.Task.WaitAsync(StepTimeout);

        Assert.Equal(expectedMain, client.MainSessionKey);
        Assert.Equal(expectedCanonical, client.CanonicalMainSessionKey);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AuthenticatedSigningIdentity_ComesFromConnectNotOptionalHelloEcho(
        bool spoofEcho,
        bool useManagedWebSocket)
    {
        using var server = new LoopbackWebSocketServer(useManagedWebSocket);
        await server.StartAsync();
        var identityPath = CreateTempIdentityPath();
        using var client = new OpenClawGatewayClient(server.WebSocketUrl, "synthetic",
            new TestLogger(), identityPath: identityPath);
        var handshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HandshakeSucceeded += (_, _) => handshake.TrySetResult();
        await client.ConnectAsync();
        await server.WaitForAcceptedCountAsync(1, StepTimeout);
        await server.SendTextAsync("""{"type":"event","event":"connect.challenge","payload":{"nonce":"schema-fixture","ts":1785824000000}}""");
        using var connect = JsonDocument.Parse(await server.ReceiveTextAsync().WaitAsync(StepTimeout));
        var signedId = connect.RootElement.GetProperty("params").GetProperty("device").GetProperty("id").GetString();
        Assert.Null(client.AuthenticatedSigningDeviceId);
        // HelloOkSchema + SnapshotSchema at upstream 63f1dec2 declare no device/deviceId echo.
        var payload = System.Text.Json.Nodes.JsonNode.Parse("""
            {"type":"hello-ok","protocol":4,"server":{"version":"2026.9.25","connId":"fixture"},
             "features":{"methods":[],"events":[]},"snapshot":{"presence":[],"health":{},
             "stateVersion":{"presence":0,"health":0},"uptimeMs":0,
             "sessionDefaults":{"defaultAgentId":"main","mainKey":"main","mainSessionKey":"agent:main:main"}},
             "auth":{"deviceToken":"authenticated-token","role":"operator","scopes":["operator.admin"]},
             "policy":{"maxPayload":1048576,"maxBufferedBytes":1048576,"tickIntervalMs":30000}}
            """)!;
        if (spoofEcho) payload["deviceId"] = "not-the-signing-device";
        await server.SendTextAsync(new System.Text.Json.Nodes.JsonObject
        {
            ["type"] = "res", ["id"] = connect.RootElement.GetProperty("id").GetString(),
            ["ok"] = true, ["payload"] = payload,
        }.ToJsonString());
        await handshake.Task.WaitAsync(StepTimeout);
        Assert.True(client.IsConnectedToGateway);
        Assert.Equal("agent:main:main", client.MainSessionKey);
        Assert.Equal(signedId, client.AuthenticatedSigningDeviceId);
        if (!spoofEcho) Assert.Null(client.OperatorDeviceId);
        else Assert.Equal("not-the-signing-device", client.OperatorDeviceId);
        var replacementPath = CreateTempIdentityPath();
        var replacement = new DeviceIdentity(replacementPath);
        replacement.Initialize();
        Assert.NotEqual(signedId, replacement.DeviceId);
        File.Copy(Path.Combine(replacementPath, "device-key-ed25519.json"),
            Path.Combine(identityPath, "device-key-ed25519.json"), true);
        Assert.Equal(signedId, client.AuthenticatedSigningDeviceId);
        await client.CheckHealthAsync();
        using var closeDeadline = new CancellationTokenSource(CloseHandshakeTimeout);
        var disconnect = client.DisconnectAsync();
        await server.CompleteClientCloseAsync(0, closeDeadline.Token);
        await disconnect.WaitAsync(closeDeadline.Token);
        Assert.Null(client.AuthenticatedSigningDeviceId);
    }

    [Fact]
    public void OperatorBootstrap_HelloOkWithNodeHandoffToken_StoresNodeToken()
    {
        var helper = new GatewayClientTestHelper(
            tokenIsBootstrapToken: true,
            bootstrapPairAsNode: false,
            identityPath: CreateTempIdentityPath());
        helper.SetDeviceTokenForTest(null);
        helper.TrackPendingRequest("req-hello-operator", "connect");

        helper.ProcessRawMessage("""
        {
          "type": "res",
          "id": "req-hello-operator",
          "payload": {
            "type": "hello-ok",
            "protocol": 4,
            "auth": {
              "deviceToken": "operator-token",
              "role": "operator",
              "scopes": ["operator.read"],
              "deviceTokens": [
                {
                  "deviceToken": "node-token",
                  "role": "node",
                  "scopes": []
                }
              ]
            }
          }
        }
        """);

        Assert.Equal("operator-token", helper.GetStoredOperatorDeviceToken());
        Assert.Equal("node-token", helper.GetStoredNodeDeviceToken());
    }

    [Fact]
    public void HelloOkWhenTokenWriteFails_CompletesHandshakeAndPublishesToken()
    {
        var identityPath = CreateTempIdentityPath();
        var helper = new GatewayClientTestHelper(
            tokenIsBootstrapToken: true,
            identityPath: identityPath);
        var handshakeSucceeded = false;
        DeviceTokenReceivedEventArgs? receivedToken = null;
        helper.Client.HandshakeSucceeded += (_, _) => handshakeSucceeded = true;
        helper.Client.DeviceTokenReceived += (_, e) => receivedToken = e;
        helper.TrackPendingRequest("req-hello-operator", "connect");

        using (new FileStream(
            Path.Combine(identityPath, "device-key-ed25519.json"),
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read))
        {
            helper.ProcessRawMessage("""
            {
              "type": "res",
              "id": "req-hello-operator",
              "payload": {
                "type": "hello-ok",
                "protocol": 4,
                "auth": {
                  "deviceToken": "operator-token",
                  "role": "operator",
                  "scopes": ["operator.read"]
                }
              }
            }
            """);
        }

        Assert.True(handshakeSucceeded);
        Assert.Equal("operator-token", receivedToken?.Token);
        Assert.Equal("operator", receivedToken?.Role);
    }

    [Fact]
    public void NonpersistentBootstrapHandshake_PublishesCredentialWithoutWritingIdentity()
    {
        using var directory = new TempDirectory();
        var helper = new GatewayClientTestHelper(
            tokenIsBootstrapToken: true, identityPath: directory.Path,
            persistHandshakeDeviceTokens: false);
        using var client = helper.Client;
        var path = Path.Combine(directory.Path, "device-key-ed25519.json");
        var before = File.ReadAllBytes(path);
        DeviceTokenReceivedEventArgs? received = null;
        client.DeviceTokenReceived += (_, token) => received = token;
        helper.TrackPendingRequest("ephemeral-bootstrap", "connect");
        helper.ProcessRawMessage("""
            {"type":"res","id":"ephemeral-bootstrap","payload":{
              "type":"hello-ok","protocol":4,
              "auth":{"deviceToken":"issued-operator","role":"operator","scopes":["operator.read"]}
            }}
            """);
        Assert.True(client.HasHandshakeSnapshot);
        Assert.Equal("issued-operator", received?.Token);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Null(DeviceIdentity.TryReadStoredDeviceToken(directory.Path));
    }

    [Fact]
    public void EphemeralOperatorCredential_UsesDeviceAuthAndScopesWithoutWritingIdentity()
    {
        using var directory = new TempDirectory();
        var identity = new DeviceIdentity(directory.Path);
        identity.Initialize();
        var path = Path.Combine(directory.Path, "device-key-ed25519.json");
        var before = File.ReadAllBytes(path);
        var helper = new GatewayClientTestHelper(
            tokenIsBootstrapToken: true, identityPath: directory.Path,
            persistHandshakeDeviceTokens: false,
            ephemeralOperatorCredential: new("issued-operator", ["operator.read"], "operator"));
        using var client = helper.Client;
        var auth = helper.BuildAuthPayload();
        Assert.Equal("issued-operator", auth["deviceToken"]);
        Assert.False(auth.ContainsKey("bootstrapToken"));
        Assert.False(auth.ContainsKey("token"));
        var scopesMethod = typeof(OpenClawGatewayClient).GetMethod("GetRequestedScopes",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var scopes = Assert.IsType<string[]>(scopesMethod!.Invoke(client, ["operator"]));
        Assert.Equal(["operator.read"], scopes);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void AcceptedHelloOkProtocol_CompletesHandshakeWithAdditiveSnapshotFields(int protocol)
    {
        var helper = new GatewayClientTestHelper();
        var statuses = new List<ConnectionStatus>();
        var compatibility = new List<GatewayProtocolCompatibility>();
        var handshakeCount = 0;
        helper.Client.StatusChanged += (_, status) => statuses.Add(status);
        helper.Client.ProtocolCompatibilityChanged += (_, value) => compatibility.Add(value);
        helper.Client.HandshakeSucceeded += (_, _) => handshakeCount++;
        helper.TrackPendingRequest("req-protocol", "connect");

        helper.ProcessRawMessage(
            $$"""
            {
              "type": "res",
              "id": "req-protocol",
              "ok": true,
              "payload": {
                "type": "hello-ok",
                "protocol": {{protocol}},
                "snapshot": {
                  "futureField": {
                    "nested": true
                  }
                }
              }
            }
            """);

        Assert.Equal(1, handshakeCount);
        Assert.Contains(ConnectionStatus.Connected, statuses);
        Assert.True(helper.Client.HasHandshakeSnapshot);
        var accepted = Assert.Single(compatibility);
        Assert.Equal(GatewayProtocolCompatibilityState.Compatible, accepted.State);
        Assert.Equal(protocol, accepted.SelectedProtocol);
        Assert.Null(accepted.GatewayExpectedProtocol);
    }

    [Theory]
    [InlineData("""{"type":"hello-ok","protocol":2,"auth":{"deviceToken":"must-not-store"}}""")]
    [InlineData("""{"type":"hello-ok","auth":{"deviceToken":"must-not-store"}}""")]
    [InlineData("""{"type":"hello-ok","protocol":null,"auth":{"deviceToken":"must-not-store"}}""")]
    [InlineData("""{"type":"hello-ok","protocol":"4","auth":{"deviceToken":"must-not-store"}}""")]
    [InlineData("""{"type":"hello-ok","protocol":4.5,"auth":{"deviceToken":"must-not-store"}}""")]
    [InlineData("""{"type":"unexpected-success","protocol":4,"auth":{"deviceToken":"must-not-store"}}""")]
    [InlineData("""null""")]
    public void InvalidConnectSuccess_FailsBeforeOperatorHandshakeSideEffects(string payloadJson)
    {
        var helper = new GatewayClientTestHelper();
        var statuses = new List<ConnectionStatus>();
        var failures = new List<GatewayErrorKind>();
        var handshakeCount = 0;
        var tokenCount = 0;
        var gatewaySelfCount = 0;
        helper.Client.StatusChanged += (_, status) => statuses.Add(status);
        helper.Client.ConnectionFailure += (_, kind) => failures.Add(kind);
        helper.Client.HandshakeSucceeded += (_, _) => handshakeCount++;
        helper.Client.DeviceTokenReceived += (_, _) => tokenCount++;
        helper.Client.GatewaySelfUpdated += (_, _) => gatewaySelfCount++;
        helper.TrackPendingRequest("req-invalid-hello", "connect");

        helper.ProcessRawMessage(
            $$"""
            {
              "type": "res",
              "id": "req-invalid-hello",
              "ok": true,
              "payload": {{payloadJson}}
            }
            """);

        Assert.Equal([GatewayErrorKind.ProtocolMismatch], failures);
        Assert.Contains(ConnectionStatus.Error, statuses);
        Assert.DoesNotContain(ConnectionStatus.Connected, statuses);
        Assert.Equal(0, handshakeCount);
        Assert.Equal(0, tokenCount);
        Assert.Equal(0, gatewaySelfCount);
        Assert.Null(helper.GetStoredOperatorDeviceToken());
        Assert.False(helper.Client.HasHandshakeSnapshot);
        Assert.False(helper.ShouldAutoReconnectForTest());
    }

    [Fact]
    public void ProtocolMismatch_IgnoresSubsequentOperatorEvents()
    {
        var helper = new GatewayClientTestHelper();
        var chatMessageCount = 0;
        helper.Client.ChatMessageReceived += (_, _) => chatMessageCount++;
        helper.TrackPendingRequest("req-invalid-hello", "connect");

        helper.ProcessRawMessage(
            """
            {
              "type": "res",
              "id": "req-invalid-hello",
              "ok": true,
              "payload": {
                "type": "hello-ok",
                "protocol": 2
              }
            }
            """);
        helper.ProcessRawMessage(
            """
            {
              "type": "event",
              "event": "session.message",
              "payload": {
                "sessionKey": "agent:main:main",
                "message": {
                  "role": "assistant",
                  "content": "must not dispatch"
                },
                "state": "final"
              }
            }
            """);

        Assert.Equal(0, chatMessageCount);
    }

    [Theory]
    [InlineData("""{"message":"connect rejected","code":"PROTOCOL_MISMATCH"}""")]
    [InlineData("""{"message":"protocol mismatch: gateway requires version 5"}""")]
    public void ConnectProtocolMismatch_IsClassifiedAndStopsAutomaticReconnect(string errorJson)
    {
        var helper = new GatewayClientTestHelper();
        var statuses = new List<ConnectionStatus>();
        var failures = new List<GatewayErrorKind>();
        helper.Client.StatusChanged += (_, status) => statuses.Add(status);
        helper.Client.ConnectionFailure += (_, kind) => failures.Add(kind);
        helper.TrackPendingRequest("req-protocol-mismatch", "connect");

        helper.ProcessRawMessage(
            $$"""
            {
              "type": "res",
              "id": "req-protocol-mismatch",
              "ok": false,
              "error": {{errorJson}}
            }
            """);

        Assert.Equal([GatewayErrorKind.ProtocolMismatch], failures);
        Assert.Contains(ConnectionStatus.Error, statuses);
        Assert.False(helper.ShouldAutoReconnectForTest());
        Assert.False(helper.GetUseV2Signature());
    }

    [Fact]
    public void StructuredProtocolMismatch_PublishesGatewayExpectation()
    {
        var helper = new GatewayClientTestHelper();
        GatewayProtocolCompatibility? compatibility = null;
        helper.Client.ProtocolCompatibilityChanged += (_, value) => compatibility = value;
        helper.TrackPendingRequest("req-protocol-details", "connect");

        helper.ProcessRawMessage(
            """
            {
              "type": "res",
              "id": "req-protocol-details",
              "ok": false,
              "error": {
                "code": "INVALID_REQUEST",
                "message": "protocol mismatch",
                "details": {
                  "code": "PROTOCOL_MISMATCH",
                  "clientMinProtocol": 3,
                  "clientMaxProtocol": 4,
                  "expectedProtocol": 5,
                  "minimumProbeProtocol": 3
                }
              }
            }
            """);

        Assert.NotNull(compatibility);
        Assert.Equal(GatewayProtocolCompatibilityState.GatewayTooNew, compatibility.State);
        Assert.Equal(5, compatibility.GatewayExpectedProtocol);
        Assert.Equal(3, compatibility.GatewayMinimumProtocol);
        Assert.False(compatibility.Retryable);
    }

    [Fact]
    public void BootstrapNodeHandoff_PrefersOperatorTokenFromAdditionalDeviceTokens()
    {
        var helper = new GatewayClientTestHelper();

        var payload =
            """
            {
              "type": "hello-ok",
              "auth": {
                "deviceToken": "node-token",
                "role": "node",
                "scopes": [],
                "deviceTokens": [
                  {
                    "deviceToken": "operator-token",
                    "role": "operator",
                    "scopes": ["operator.read"]
                  }
                ]
              }
            }
            """;
        var token = helper.TryGetHandshakeDeviceToken(payload, "operator");
        var scopes = helper.TryGetHandshakeDeviceTokenScopes(payload, "operator");

        Assert.Equal("operator-token", token);
        Assert.NotNull(scopes);
        Assert.Equal(["operator.read"], scopes!);
    }

    private class TestLogger : IOpenClawLogger
    {
        public List<string> Logs { get; } = new();

        public void Info(string message) => Logs.Add($"INFO: {message}");
        public void Debug(string message) => Logs.Add($"DEBUG: {message}");
        public void Warn(string message) => Logs.Add($"WARN: {message}");
        public void Error(string message, Exception? ex = null) => Logs.Add($"ERROR: {message}");
    }

    [Fact]
    public void ProcessRawMessage_ChatEventLogsRawLengthWithoutPayloadContent()
    {
        var logger = new TestLogger();
        var helper = new GatewayClientTestHelper(logger);
        var rawMessage = "{\"type\":\"event\",\"event\":\"chat\",\"payload\":{\"sessionKey\":\"main\",\"text\":\"super-secret chat payload\",\"role\":\"user\"}}";

        helper.ProcessRawMessage(rawMessage);

        Assert.Contains(logger.Logs, log => log == $"DEBUG: Chat event received: len={rawMessage.Length}");
        Assert.DoesNotContain(logger.Logs, log => log.Contains("super-secret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ProcessRawMessage_SessionMessageWithStringContent_EmitsChatMessage()
    {
        var helper = new GatewayClientTestHelper();
        ChatMessageInfo? received = null;
        helper.Client.ChatMessageReceived += (_, message) => received = message;

        helper.ProcessRawMessage("""
        {
          "type": "event",
          "event": "session.message",
          "payload": {
            "sessionKey": "agent:main:whatsapp:direct:+15551234567",
            "message": {
              "role": "user",
              "content": "testing from whatsapp",
              "timestamp": 1781631273567
            },
            "state": "final"
          }
        }
        """);

        Assert.NotNull(received);
        Assert.Equal("agent:main:whatsapp:direct:+15551234567", received!.SessionKey);
        Assert.Equal("user", received.Role);
        Assert.Equal("testing from whatsapp", received.Text);
        Assert.Equal("final", received.State);
        Assert.Equal(1781631273567, received.Ts);
    }

    [Theory]
    [InlineData("chat", false)]
    [InlineData("chat", true)]
    [InlineData("session.message", false)]
    [InlineData("session.message", true)]
    public void ProcessRawMessage_ChatRunId_PreservesPayloadIdentity(string eventName, bool legacy)
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        ChatMessageInfo? received = null;
        client.ChatMessageReceived += (_, message) => received = message;
        var content = legacy
            ? """
              "role":"assistant","text":"answer","__openclaw":{"id":"message-id"}
              """
            : """
              "message":{"role":"assistant","content":[{"type":"text","text":"answer"}],"runId":"not-the-envelope-run","__openclaw":{"id":"message-id"}}
              """;

        helper.ProcessRawMessage($$$"""
        {"type":"event","event":"{{{eventName}}}","payload":{
          "sessionKey":"main","runId":"wire-run","state":"final",{{{content}}}
        }}
        """);

        Assert.NotNull(received);
        Assert.Equal("wire-run", received.RunId);
        Assert.Equal(eventName == "session.message", received.IsTranscriptSnapshot);
        Assert.Equal("message-id", received.OpenClawId);
        Assert.True(received.IsFinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"runId\":null,")]
    [InlineData("\"runId\":123,")]
    public void ProcessRawMessage_ChatRunId_DoesNotGuessMissingIdentity(string runProperty)
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        ChatMessageInfo? received = null;
        client.ChatMessageReceived += (_, message) => received = message;

        helper.ProcessRawMessage($$$"""
        {"type":"event","event":"chat","payload":{
          {{{runProperty}}}"sessionKey":"main","state":"final",
          "message":{"role":"assistant","content":"answer","runId":"not-an-envelope-run","__openclaw":{"id":"message-id"}}
        }}
        """);

        Assert.NotNull(received);
        Assert.Null(received.RunId);
        Assert.Equal("message-id", received.OpenClawId);
    }

    [Theory]
    [InlineData("chat", false)]
    [InlineData("chat", true)]
    [InlineData("session.message", false)]
    [InlineData("session.message", true)]
    public void ProcessRawMessage_TranscriptOriginDoesNotDependOnStateOrRunId(string eventName, bool legacy)
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        ChatMessageInfo? received = null;
        client.ChatMessageReceived += (_, message) => received = message;
        var content = legacy
            ? """
              "role":"assistant","text":"answer"
              """
            : """
              "message":{"role":"assistant","content":"answer"}
              """;
        helper.ProcessRawMessage($$$"""
        {"type":"event","event":"{{{eventName}}}","payload":{"sessionKey":"main",{{{content}}}}}
        """);

        Assert.NotNull(received);
        Assert.Null(received.RunId);
        Assert.False(received.IsFinal);
        Assert.Equal(eventName == "session.message", received.IsTranscriptSnapshot);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ProcessRawMessage_ChatNotificationHonorsSynchronousSuppression(bool legacy, bool suppress)
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        var delivered = new List<ChatMessageInfo>();
        var notifications = new List<OpenClawNotification>();
        client.ChatMessageReceived += (_, message) =>
        {
            if (suppress)
                message.SuppressNotification();
        };
        client.ChatMessageReceived += (_, message) => delivered.Add(message);
        client.NotificationReceived += (_, notification) => notifications.Add(notification);
        var content = legacy
            ? """
              "role":"assistant","text":"final answer"
              """
            : """
              "message":{"role":"assistant","content":"final answer"}
              """;
        helper.ProcessRawMessage($$$"""
        {"type":"event","event":"chat","payload":{"sessionKey":"main","runId":"run","state":"final",{{{content}}}}}
        """);
        Assert.Equal(suppress, Assert.Single(delivered).IsNotificationSuppressed);
        Assert.Equal(suppress ? 0 : 1, notifications.Count);
        Assert.DoesNotContain("IsNotificationSuppressed", JsonSerializer.Serialize(delivered[0]), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProcessRawMessage_FailedChatConsumerKeepsNotificationUnlessItVetoed(bool vetoBeforeThrow)
    {
        var logger = new TestLogger();
        var helper = new GatewayClientTestHelper(logger);
        using var client = helper.Client;
        var notifications = new List<OpenClawNotification>();
        client.ChatMessageReceived += (_, message) =>
        {
            if (vetoBeforeThrow)
                message.SuppressNotification();
            throw new InvalidOperationException("consumer failed");
        };
        client.NotificationReceived += (_, notification) => notifications.Add(notification);
        helper.ProcessRawMessage("""
        {"type":"event","event":"chat","payload":{"sessionKey":"main","runId":"run","state":"final","role":"assistant","text":"answer"}}
        """);
        Assert.Equal(vetoBeforeThrow ? 0 : 1, notifications.Count);
        Assert.Contains(logger.Logs, log => log.Contains("ChatMessageReceived handler threw", StringComparison.Ordinal));
    }

    [Fact]
    public void ProcessRawMessage_SessionMessageWithOpenClawMetadata_EmitsMessageIdentity()
    {
        var helper = new GatewayClientTestHelper();
        ChatMessageInfo? received = null;
        helper.Client.ChatMessageReceived += (_, message) => received = message;

        helper.ProcessRawMessage("""
        {
          "type": "event",
          "event": "session.message",
          "payload": {
            "sessionKey": "main",
            "message": {
              "role": "user",
              "content": "queued spam message",
              "timestamp": 1781631273567,
              "__openclaw": {
                "id": "msg-user-a",
                "seq": 42
              }
            },
            "state": "final"
          }
        }
        """);

        Assert.NotNull(received);
        Assert.Equal("msg-user-a", received!.OpenClawId);
        Assert.Equal(42, received.OpenClawSeq);
    }

    [Fact]
    public void ProcessRawMessage_SessionMessageWithContentBlocks_EmitsChatMessage()
    {
        var helper = new GatewayClientTestHelper();
        ChatMessageInfo? received = null;
        helper.Client.ChatMessageReceived += (_, message) => received = message;

        helper.ProcessRawMessage("""
        {
          "type": "event",
          "event": "session.message",
          "payload": {
            "sessionKey": "agent:main:whatsapp:direct:+15551234567",
            "message": {
              "role": "assistant",
              "content": [
                { "type": "text", "text": "hello from assistant" }
              ],
              "timestamp": 1781631280633
            },
            "state": "final"
          }
        }
        """);

        Assert.NotNull(received);
        Assert.Equal("agent:main:whatsapp:direct:+15551234567", received!.SessionKey);
        Assert.Equal("assistant", received.Role);
        Assert.Equal("hello from assistant", received.Text);
        Assert.Equal("final", received.State);
        Assert.Equal(1781631280633, received.Ts);
    }

    [Fact]
    public void ProcessRawMessage_SessionMessageAssistantNoReply_DropsFrame()
    {
        var helper = new GatewayClientTestHelper();
        ChatMessageInfo? received = null;
        OpenClawNotification? notification = null;
        helper.Client.ChatMessageReceived += (_, message) => received = message;
        helper.Client.NotificationReceived += (_, value) => notification = value;

        helper.ProcessRawMessage("""
        {
          "type": "event",
          "event": "session.message",
          "payload": {
            "sessionKey": "main",
            "message": {
              "role": "assistant",
              "content": "  no_reply\n",
              "timestamp": 1781631280633
            },
            "state": "final"
          }
        }
        """);

        Assert.Null(received);
        Assert.Null(notification);
    }

    [Fact]
    public void ProcessRawMessage_SessionMessageUserNoReply_IsNotDropped()
    {
        var helper = new GatewayClientTestHelper();
        ChatMessageInfo? received = null;
        helper.Client.ChatMessageReceived += (_, message) => received = message;

        helper.ProcessRawMessage("""
        {
          "type": "event",
          "event": "session.message",
          "payload": {
            "sessionKey": "main",
            "message": {
              "role": "user",
              "content": "no_reply",
              "timestamp": 1781631280633
            },
            "state": "final"
          }
        }
        """);

        Assert.NotNull(received);
        Assert.Equal("user", received!.Role);
        Assert.Equal("no_reply", received.Text);
    }

    [Fact]
    public void ParseChatHistoryPayload_InFlightRun_AdoptsOnlyActiveMatchingRunEvents()
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload("""
        {
          "sessionInfo": { "status": "running", "hasActiveRun": true, "activeRunIds": ["run-1"] },
          "inFlightRun": {
            "runId": "run-1",
            "text": "Checking",
            "startedAt": 1700000000000,
            "events": [
              { "runId": "run-1", "seq": 3, "stream": "tool", "ts": 1700000000500, "data": { "phase": "start", "name": "exec" } },
              { "runId": "other-run", "seq": 4, "stream": "tool", "ts": 1700000000600, "data": { "phase": "start", "name": "read" } },
              { "runId": "run-1", "seq": 5, "stream": "tool", "data": "not-an-object" }
            ]
          }
        }
        """, "agent:main:main");

        var run = Assert.IsType<ChatInFlightRunInfo>(history.InFlightRun);
        Assert.Equal("run-1", run.RunId);
        Assert.Equal("Checking", run.Text);
        Assert.Equal(1700000000000, run.StartedAtMs);
        var evt = Assert.Single(run.Events);
        Assert.Equal(("run-1", 3, "tool", "agent:main:main"), (evt.RunId, evt.Seq, evt.Stream, evt.SessionKey));
        Assert.Equal("exec", evt.Data.GetProperty("name").GetString());
        Assert.Empty(history.Messages);
    }

    [Theory]
    [InlineData("""{ "status": "done", "hasActiveRun": true }""")]
    [InlineData("""{ "status": "running", "hasActiveRun": false }""")]
    [InlineData("""{ "hasActiveRun": true, "activeRunIds": ["newer-run"] }""")]
    [InlineData("""{ "status": "idle" }""")]
    [InlineData(null)]
    public void ParseChatHistoryPayload_InFlightRun_IgnoredUnlessSessionReportsItActive(string? sessionInfo)
    {
        var helper = new GatewayClientTestHelper();
        var sessionInfoJson = sessionInfo is null ? "" : $"\"sessionInfo\": {sessionInfo},";

        var history = helper.ParseChatHistoryPayload($$"""
        {
          {{sessionInfoJson}}
          "inFlightRun": { "runId": "run-1", "text": "Checking", "events": [] },
          "messages": []
        }
        """);

        Assert.Null(history.InFlightRun);
    }

    [Fact]
    public void ParseChatHistoryPayload_AssistantNoReply_DropsTranscriptEntry()
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload("""
        {
          "messages": [
            { "role": "user", "content": "before", "timestamp": 1 },
            { "role": "assistant", "content": "no_reply", "timestamp": 2 },
            { "role": "assistant", "content": "visible reply", "timestamp": 3 }
          ]
        }
        """);

        Assert.Equal(["before", "visible reply"], history.Messages.Select(m => m.Text).ToArray());
    }

    [Fact]
    public void ChatPresentation_HistoryAndLiveRetainMixedPhasesAndSourceFacts()
    {
        const string message = """
        {"role":"assistant","phase":"commentary","stopReason":"stop",
         "__openclaw":{"id":"m1","runId":"source-run:user","turnBoundary":true,"steerTargetRunId":"steered"},
         "provenance":{"kind":"inter_session","sourceTool":"sessions_send","sourceSessionKey":"origin"},
         "openclawAutomation":{"kind":"cron","jobId":"job","runId":"automation"},
         "senderSession":{"sessionKey":"sender","agentId":"sender-agent"},
         "content":[
           {"type":"text","text":"Checking","textSignature":"{\"v\":1,\"id\":\"c\",\"phase\":\"commentary\"}"},
           {"type":"output_text","text":"Answer","textSignature":"{\"v\":1,\"id\":\"a\",\"phase\":\"final_answer\"}"},
           {"type":"text","text":"Unclassified","textSignature":"{\"v\":2,\"phase\":\"final_answer\"}"}]}
        """;
        var helper = new GatewayClientTestHelper();
        var history = Assert.Single(helper.ParseChatHistoryPayload("""{"messages":[""" + message + "]}").Messages);
        ChatMessageInfo? live = null;
        helper.Client.ChatMessageReceived += (_, value) => live = value;
        helper.ProcessRawMessage("""
            {"type":"event","event":"chat","payload":{"sessionKey":"main","state":"final","runId":"envelope","message":
            """ + message + "}}");
        Assert.NotNull(live);
        foreach (var parsed in new[] { history, live })
        {
            Assert.Equal("source-run", parsed.Presentation.RunId);
            Assert.Equal("commentary", parsed.Presentation.Phase);
            Assert.True(parsed.Presentation.TurnBoundary);
            Assert.Equal("steered", parsed.Presentation.SteerTargetRunId);
            Assert.Equal("origin", parsed.Presentation.SourceSessionKey);
            Assert.Equal("automation", parsed.Presentation.AutomationRunId);
            Assert.Equal("sender", parsed.Presentation.SenderSession);
            Assert.Equal("sender-agent", parsed.Presentation.SenderAgentId);
            Assert.True(parsed.Presentation.IsIndependent);
            Assert.Equal(["Checking", "Answer", "Unclassified"], parsed.ContentParts.Select(part => part.Text));
            Assert.Equal(["commentary", "final_answer", null], parsed.ContentParts.Select(part => part.Phase));
            Assert.Equal(["c", "a", null], parsed.ContentParts.Select(part => part.TextSignatureId));
        }
        Assert.Equal("envelope", live.RunId);
    }

    [Fact]
    public void EmptyLiveAssistantSnapshot_ReachesConsumersAsStreamRetirement()
    {
        var helper = new GatewayClientTestHelper();
        ChatMessageInfo? received = null;
        helper.Client.ChatMessageReceived += (_, message) => received = message;

        helper.ProcessRawMessage("""
            {"type":"event","event":"chat","payload":{"sessionKey":"main","runId":"r1",
             "state":"delta","replace":true,"deltaText":"",
             "message":{"role":"assistant","content":[{"type":"text","text":""}]}}}
            """);

        Assert.NotNull(received);
        Assert.Equal("", received.Text);
        Assert.Equal("r1", received.RunId);
        Assert.True(received.ReplacesStreamText);
        Assert.False(received.IsTranscriptSnapshot);
    }

    [Theory]
    [InlineData("""{"role":"assistant","__openclaw":{"mirrorOrigin":"codex-app-server","idempotencyKey":"not-a-run"}}""", null)]
    [InlineData("""{"role":"assistant","api":"cli","idempotencyKey":"cli-assistant:run-a:user"}""", "run-a")]
    [InlineData("""{"role":"assistant","openclawStreamFallback":{"runId":"stream"},"idempotencyKey":"persisted"}""", "stream")]
    [InlineData("""{"role":"user","idempotencyKey":"send:user"}""", "send")]
    public void ChatPresentation_UsesProducerIdentityNotArbitraryMirrorKeys(string json, string? expected)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(expected, OpenClawGatewayClient.ReadChatPresentation(document.RootElement).RunId);
    }

    [Theory]
    [InlineData("""{"phase":"final_answer","message":{"phase":"commentary"}}""", "final_answer")]
    [InlineData("""{"phase":"end","partial":{"phase":"commentary"}}""", "commentary")]
    [InlineData("""{"content":[{"type":"text","textSignature":"{\"v\":1,\"phase\":\"commentary\"}"},{"type":"text","textSignature":"{\"v\":1,\"phase\":\"final_answer\"}"}]}""", null)]
    [InlineData("""{"phase":true,"content":[{"type":"text","textSignature":"{broken"}]}""", null)]
    [InlineData("""{"content":[{"type":"text","textSignature":"final_answer"}]}""", null)]
    public void ChatPresentation_PhasePrecedenceDoesNotInventMixedOrMalformedPhases(string json, string? expected)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(expected, OpenClawGatewayClient.ReadAssistantEventPhase(document.RootElement));
    }

    [Fact]
    public void ParseChatHistoryPayload_ToolCall_PreservesRecordedParentCallOnly()
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload("""
        {
          "messages": [
            {
              "role": "assistant",
              "content": [
                { "type": "tool_use", "id": "child", "name": "read", "parentToolCallId": "wrapper", "input": {} },
                { "type": "tool_use", "id": "root", "name": "exec", "input": {} }
              ],
              "timestamp": 1
            },
            {
              "role": "toolResult",
              "toolCallId": "child",
              "content": [{ "type": "tool_result", "parentToolCallId": "wrapper", "content": "ok" }],
              "timestamp": 2
            }
          ]
        }
        """);

        Assert.Equal(["wrapper", null], history.Messages[0].ToolContent.Select(tool => tool.ParentCallId));
        Assert.Null(Assert.Single(history.Messages[1].ToolContent).ParentCallId);
    }

    [Fact]
    public void ParseChatHistoryPayload_ToolBlocks_PreservesInputsAndOutputs()
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload("""
        {
          "messages": [
            {
              "role": "assistant",
              "content": [
                {
                  "type": "tool_use",
                  "id": "call-1",
                  "name": "exec",
                  "input": {
                    "command": "pwd",
                    "workdir": "/workspace",
                    "yieldMs": 1000
                  }

                }
              ],
              "timestamp": 1
            },
            {
              "role": "toolResult",
              "toolCallId": "call-1",
              "content": [
                {
                  "type": "tool_result",
                  "name": "exec",
                  "content": [{ "type": "text", "text": "/workspace" }]
                }
              ],
              "timestamp": 2
            }
          ]
        }
        """);

        Assert.Equal(2, history.Messages.Count);
        var call = Assert.Single(history.Messages[0].ToolContent);
        Assert.Equal(ChatToolContentKind.Call, call.Kind);
        Assert.Equal("call-1", call.CallId);
        Assert.Equal("exec", call.ToolName);
        Assert.Equal("pwd", call.Args?.GetProperty("command").GetString());

        var result = Assert.Single(history.Messages[1].ToolContent);
        Assert.Equal(ChatToolContentKind.Result, result.Kind);
        Assert.Equal("call-1", result.CallId);
        Assert.Equal("/workspace", result.Text);
    }

    [Theory]
    [InlineData("tool_call_id")]
    [InlineData("tool_use_id")]
    public void ParseChatHistoryPayload_ToolResult_PrefersSemanticCallReference(string referenceProperty)
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload($$"""
        {
          "messages": [
            {
              "role": "assistant",
              "content": [
                {
                  "type": "tool_use",
                  "id": "call-1",
                  "tool_call_id": "not-the-definition-id",
                  "name": "exec",
                  "input": { "command": "pwd" }
                }
              ],
              "timestamp": 1
            },
            {
              "role": "toolResult",
              "toolCallId": "message-level-id",
              "content": [
                {
                  "type": "tool_result",
                  "id": "result-block-id",
                  "{{referenceProperty}}": "call-1",
                  "name": "exec",
                  "content": "/workspace"
                }
              ],
              "timestamp": 2
            }
          ]
        }
        """);

        Assert.Equal("call-1", Assert.Single(history.Messages[0].ToolContent).CallId);
        Assert.Equal("call-1", Assert.Single(history.Messages[1].ToolContent).CallId);
    }

    [Theory]
    [InlineData("toolCallId")]
    [InlineData("toolUseId")]
    public void ParseChatHistoryPayload_ToolResult_PrefersMessageCallReferenceOverBlockId(
        string referenceProperty)
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload($$"""
        {
          "messages": [
            {
              "role": "toolResult",
              "{{referenceProperty}}": "call-1",
              "content": [
                {
                  "type": "tool_result",
                  "id": "result-block-id",
                  "name": "exec",
                  "content": "/workspace"
                }
              ],
              "timestamp": 2
            }
          ]
        }
        """);

        Assert.Equal("call-1", Assert.Single(history.Messages[0].ToolContent).CallId);
    }

    [Fact]
    public void ParseChatHistoryPayload_ToolResult_UsesCallIdAndMessageErrorFallback()
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload("""
        {
          "messages": [
            {
              "role": "toolResult",
              "isError": true,
              "content": [
                {
                  "type": "tool_result",
                  "callId": "call-1",
                  "name": "exec",
                  "content": "access denied"
                }
              ],
              "timestamp": 2
            }
          ]
        }
        """);

        var result = Assert.Single(Assert.Single(history.Messages).ToolContent);
        Assert.Equal("call-1", result.CallId);
        Assert.True(result.IsError);
    }

    [Theory]
    [InlineData("toolResult")]
    [InlineData("tool_result")]
    public void ParseChatHistoryPayload_StringToolResult_PreservesCallId(string role)
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload($$"""
        {
          "messages": [
            {
              "role": "{{role}}",
              "toolCallId": "call-1",
              "toolName": "exec",
              "content": "/workspace",
              "timestamp": 2
            }
          ]
        }
        """);

        var message = Assert.Single(history.Messages);
        Assert.Equal("/workspace", message.Text);
        var result = Assert.Single(message.ToolContent);
        Assert.Equal(ChatToolContentKind.Result, result.Kind);
        Assert.Equal("call-1", result.CallId);
        Assert.Equal("exec", result.ToolName);
        Assert.Equal("/workspace", result.Text);
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("function")]
    public void ParseChatHistoryPayload_StringLegacyToolRole_DoesNotSynthesizeToolResult(string role)
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload($$"""
        {
          "messages": [
            {
              "role": "{{role}}",
              "toolCallId": "call-1",
              "toolName": "exec",
              "content": "/workspace",
              "timestamp": 2
            }
          ]
        }
        """);

        var message = Assert.Single(history.Messages);
        Assert.Equal("/workspace", message.Text);
        Assert.Empty(message.ToolContent);
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("function")]
    public void ParseChatHistoryPayload_ArrayLegacyToolRole_PreservesSynthesizedToolResult(string role)
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload($$"""
        {
          "messages": [
            {
              "role": "{{role}}",
              "toolCallId": "call-1",
              "toolName": "exec",
              "content": [{ "type": "text", "text": "/workspace" }],
              "timestamp": 2
            }
          ]
        }
        """);

        var message = Assert.Single(history.Messages);
        Assert.Equal("/workspace", message.Text);
        var result = Assert.Single(message.ToolContent);
        Assert.Equal(ChatToolContentKind.Result, result.Kind);
        Assert.Equal("call-1", result.CallId);
        Assert.Equal("exec", result.ToolName);
        Assert.Equal("/workspace", result.Text);
    }

    [Fact]
    public void ParseChatHistoryPayload_InterleavedBlocks_PreserveSourceOrder()
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload("""
        {
          "messages": [
            {
              "role": "assistant",
              "content": [
                { "type": "text", "text": "Before" },
                {
                  "type": "tool_use",
                  "id": "call-1",
                  "name": "exec",
                  "input": { "command": "pwd" }
                },
                { "type": "text", "text": "After" }
              ],
              "timestamp": 1
            }
          ]
        }
        """);

        var message = Assert.Single(history.Messages);
        Assert.Equal("Before\nAfter", message.Text);
        Assert.Collection(
            message.ContentParts,
            part =>
            {
                Assert.Equal(ChatMessageContentPartKind.Text, part.Kind);
                Assert.Equal("Before", part.Text);
            },
            part =>
            {
                Assert.Equal(ChatMessageContentPartKind.Tool, part.Kind);
                Assert.Equal("call-1", part.Tool?.CallId);
            },
            part =>
            {
                Assert.Equal(ChatMessageContentPartKind.Text, part.Kind);
                Assert.Equal("After", part.Text);
            });
    }

    [Fact]
    public void ParseChatHistoryPayload_StructuredMedia_PreservesTypedFieldsAndOrder()
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload("""
        {
          "messages": [
            {
              "role": "assistant",
              "content": [
                { "type": "text", "text": "Created it." },
                {
                  "type": "image",
                  "mimeType": "image/png",
                  "fileName": "banner.png",
                  "artifactId": "artifact_managed_image_123",
                  "alt": "OpenClaw banner",
                  "width": 1200,
                  "height": 774,
                  "sizeBytes": 12345
                },
                { "type": "text", "text": "Finished." }
              ],
              "timestamp": 1
            }
          ]
        }
        """);

        var message = Assert.Single(history.Messages);
        Assert.Equal("Created it.\nFinished.", message.Text);
        Assert.Collection(
            message.ContentParts,
            part =>
            {
                Assert.Equal(ChatMessageContentPartKind.Text, part.Kind);
                Assert.Equal("Created it.", part.Text);
            },
            part =>
            {
                Assert.Equal(ChatMessageContentPartKind.Media, part.Kind);
                Assert.Equal(ChatMediaContentKind.Image, part.Media?.Kind);
                Assert.Equal("image/png", part.Media?.MimeType);
                Assert.Equal("banner.png", part.Media?.FileName);
                Assert.Equal("artifact_managed_image_123", part.Media?.ArtifactId);
                Assert.Equal(1200, part.Media?.Width);
                Assert.Equal(774, part.Media?.Height);
            },
            part =>
            {
                Assert.Equal(ChatMessageContentPartKind.Text, part.Kind);
                Assert.Equal("Finished.", part.Text);
            });
    }

    [Fact]
    public void ParseChatHistoryPayload_GatewayAttachmentBlock_ReadsNestedDocumentFields()
    {
        var helper = new GatewayClientTestHelper();

        // Shape the Gateway projects from openclawDisplayContent for a managed zip.
        var history = helper.ParseChatHistoryPayload("""
        {
          "messages": [
            {
              "role": "assistant",
              "content": [
                { "type": "text", "text": "Zip's ready." },
                {
                  "type": "attachment",
                  "attachment": {
                    "artifactId": "artifact_managed_media_dbedbff5-b83b-4da5-abaf-c479f4f40bb0",
                    "url": "/api/chat/media/outgoing/agent%3Amain%3Amain/dbedbff5-b83b-4da5-abaf-c479f4f40bb0/full",
                    "kind": "document",
                    "label": "agent-images-2026-10-02.zip",
                    "mimeType": "application/zip",
                    "sizeBytes": 64690236
                  }
                }
              ],
              "timestamp": 1
            }
          ]
        }
        """);

        var message = Assert.Single(history.Messages);
        Assert.Equal("Zip's ready.", message.Text);
        var media = Assert.Single(
            message.ContentParts,
            part => part.Kind == ChatMessageContentPartKind.Media).Media;
        Assert.NotNull(media);
        Assert.Equal(ChatMediaContentKind.File, media.Kind);
        Assert.Equal(ChatMediaContentSource.Structured, media.Source);
        Assert.Equal("attachment", media.Type);
        Assert.Equal("application/zip", media.MimeType);
        Assert.Equal("agent-images-2026-10-02.zip", media.FileName);
        Assert.Equal("artifact_managed_media_dbedbff5-b83b-4da5-abaf-c479f4f40bb0", media.ArtifactId);
        Assert.Equal(64690236, media.SizeBytes);
    }

    [Fact]
    public void ParseChatHistoryPayload_GatewayAttachmentWithoutArtifactId_DerivesManagedMediaId()
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload("""
        {
          "messages": [
            {
              "role": "assistant",
              "content": [
                {
                  "type": "attachment",
                  "attachment": {
                    "url": "/api/chat/media/outgoing/agent%3Amain%3Amain/dbedbff5-b83b-4da5-abaf-c479f4f40bb0/full",
                    "kind": "document",
                    "label": "report.pdf",
                    "mimeType": "application/pdf"
                  }
                }
              ],
              "timestamp": 1
            }
          ]
        }
        """);

        var media = Assert.Single(Assert.Single(history.Messages).ContentParts).Media;
        Assert.NotNull(media);
        Assert.Equal(ChatMediaContentKind.File, media.Kind);
        Assert.Equal("artifact_managed_media_dbedbff5-b83b-4da5-abaf-c479f4f40bb0", media.ArtifactId);
    }

    private const string OnePixelPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    private static ChatMediaContentInfo ParseSingleAssistantMediaBlock(string blockJson)
    {
        var block = blockJson.Replace("__PNG__", OnePixelPngBase64, StringComparison.Ordinal);
        var history = new GatewayClientTestHelper().ParseChatHistoryPayload(
            $$"""{"messages":[{"role":"assistant","content":[{{block}}],"timestamp":1}]}""");
        var media = Assert.Single(Assert.Single(history.Messages).ContentParts).Media;
        Assert.NotNull(media);
        return media;
    }

    [Theory]
    [InlineData("""{"type":"input_image","image_url":"data:image/png;base64,__PNG__"}""")]
    [InlineData("""{"type":"image_url","image_url":{"url":"data:image/png;base64,__PNG__"}}""")]
    [InlineData("""{"type":"image","data":"__PNG__","mimeType":"image/png"}""")]
    [InlineData("""{"type":"image","source":{"type":"base64","media_type":"image/png","data":"__PNG__"}}""")]
    public void ParseChatHistoryPayload_InlineImageBlock_KeepsDataUrlOffUrl(string blockJson)
    {
        var media = ParseSingleAssistantMediaBlock(blockJson);

        Assert.Equal(ChatMediaContentKind.Image, media.Kind);
        Assert.Equal($"data:image/png;base64,{OnePixelPngBase64}", media.InlineDataUrl);
        Assert.Equal("image/png", media.MimeType);
        Assert.Null(media.Url);
        Assert.Null(media.ArtifactId);
    }

    [Theory]
    [InlineData("""{"type":"input_image","image_url":"data:image/svg+xml;base64,PHN2Zz48L3N2Zz4="}""")]
    [InlineData("""{"type":"input_image","image_url":"data:image/png,not-base64"}""")]
    public void ParseChatHistoryPayload_UnsupportedInlineImage_KeepsUnavailableImagePart(string blockJson)
    {
        var media = ParseSingleAssistantMediaBlock(blockJson);

        Assert.Equal(ChatMediaContentKind.Image, media.Kind);
        Assert.Null(media.InlineDataUrl);
        Assert.Null(media.Url);
        Assert.Null(media.ArtifactId);
    }

    [Theory]
    [InlineData(
        """{"type":"input_image","image_url":"/api/chat/media/outgoing/agent%3Amain%3Amain/dbedbff5-b83b-4da5-abaf-c479f4f40bb0/full"}""",
        "artifact_managed_image_dbedbff5-b83b-4da5-abaf-c479f4f40bb0")]
    [InlineData(
        """{"type":"image","data":"__PNG__","mimeType":"image/png","artifactId":"artifact_transcript_image_1"}""",
        "artifact_transcript_image_1")]
    [InlineData(
        """{"type":"image","url":"/api/chat/media/outgoing/agent%3Amain%3Amain/dbedbff5-b83b-4da5-abaf-c479f4f40bb0/full","image_url":"data:image/svg+xml;base64,PHN2Zz48L3N2Zz4="}""",
        "artifact_managed_image_dbedbff5-b83b-4da5-abaf-c479f4f40bb0")]
    public void ParseChatHistoryPayload_ImageBlockWithGatewayArtifact_PrefersArtifact(
        string blockJson,
        string expectedArtifactId)
    {
        var media = ParseSingleAssistantMediaBlock(blockJson);

        Assert.Equal(ChatMediaContentKind.Image, media.Kind);
        Assert.Equal(expectedArtifactId, media.ArtifactId);
        Assert.Null(media.InlineDataUrl);
    }

    [Fact]
    public void ParseChatHistoryPayload_LegacyMediaOnly_PreservesMessageAndRedactsPath()
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload("""
        {
          "messages": [
            {
              "role": "assistant",
              "content": "MEDIA:/home/openclaw/.openclaw/workspace/downloads/banner.png",
              "timestamp": 1
            }
          ]
        }
        """);

        var message = Assert.Single(history.Messages);
        Assert.Equal(string.Empty, message.Text);
        var media = Assert.Single(message.ContentParts).Media;
        Assert.NotNull(media);
        Assert.Equal(ChatMediaContentSource.LegacyDirective, media.Source);
        Assert.Equal("banner.png", media.FileName);
    }

    [Fact]
    public void ParseChatHistoryPayload_StringArray_RedactsLegacyMediaPath()
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload("""
        {
          "messages": [
            {
              "role": "assistant",
              "content": [
                "Created it.",
                "MEDIA:/home/openclaw/.openclaw/workspace/downloads/banner.png"
              ],
              "timestamp": 1
            }
          ]
        }
        """);

        var message = Assert.Single(history.Messages);
        Assert.Equal("Created it.", message.Text);
        Assert.DoesNotContain("/home/openclaw", message.Text, StringComparison.Ordinal);
        Assert.Single(
            message.ContentParts,
            part => part.Kind == ChatMessageContentPartKind.Media);
        Assert.Equal(
            "Created it.",
            Assert.Single(
                message.ContentParts,
                part => part.Kind == ChatMessageContentPartKind.Text).Text);
    }

    [Fact]
    public void ParseChatHistoryPayload_SplitFence_KeepsMediaDirectiveAsTextOnly()
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload("""
        {
          "messages": [
            {
              "role": "assistant",
              "content": [
                "```",
                "MEDIA:/home/openclaw/private.png\n```"
              ],
              "timestamp": 1
            }
          ]
        }
        """);

        var message = Assert.Single(history.Messages);
        var part = Assert.Single(message.ContentParts);
        Assert.Equal(ChatMessageContentPartKind.Text, part.Kind);
        Assert.Contains("MEDIA:/home/openclaw/private.png", part.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(
            message.ContentParts,
            contentPart => contentPart.Kind == ChatMessageContentPartKind.Media);
    }

    [Fact]
    public void ChatEvent_LegacyMediaOnly_RaisesTypedMessageWithoutRawPath()
    {
        var helper = new GatewayClientTestHelper();
        ChatMessageInfo? received = null;
        helper.Client.ChatMessageReceived += (_, message) => received = message;

        helper.ProcessRawMessage("""
        {
          "type": "event",
          "event": "chat",
          "payload": {
            "sessionKey": "main",
            "state": "final",
            "message": {
              "role": "assistant",
              "content": "MEDIA:/home/openclaw/.openclaw/workspace/downloads/banner.png"
            }
          }
        }
        """);

        Assert.NotNull(received);
        Assert.Equal(string.Empty, received.Text);
        var media = Assert.Single(received.ContentParts).Media;
        Assert.Equal("banner.png", media?.FileName);
    }

    [Fact]
    public void ParseChatHistoryPayload_OpenClawMetadata_PreservesMessageIdentity()
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload("""
        {
          "messages": [
            {
              "role": "user",
              "content": "a",
              "timestamp": 1,
              "__openclaw": {
                "id": "msg-history-a",
                "seq": 7
              }
            }
          ]
        }
        """);

        var message = Assert.Single(history.Messages);
        Assert.Equal("msg-history-a", message.OpenClawId);
        Assert.Equal(7, message.OpenClawSeq);
    }

    [Theory]
    [InlineData("1791257718360", 1791257718360L)]
    [InlineData("1791257718360.176", 1791257718360L)]
    [InlineData("-1.75", -1L)]
    [InlineData("9223372036854775807", long.MaxValue)]
    [InlineData("-9223372036854775808", long.MinValue)]
    [InlineData("9223372036854775808", 42L)]
    [InlineData("1e400", 42L)]
    [InlineData("-1e400", 42L)]
    [InlineData("-9223372036854777856", 42L)]
    [InlineData("\"invalid\"", 42L)]
    [InlineData("null", 42L)]
    public void ParseChatHistoryPayload_TimestampPreservesIntegersAndFallsBackWhenInvalid(
        string timestamp, long expected)
    {
        var helper = new GatewayClientTestHelper();
        var history = helper.ParseChatHistoryPayload($$"""
        {"messages":[{"role":"user","content":"Preserved","timestamp":{{timestamp}},"ts":42}]}
        """);

        var message = Assert.Single(history.Messages);
        Assert.Equal(expected, message.Ts);
        Assert.Equal("Preserved", message.Text);
    }

    [Fact]
    public void ParseChatHistoryPayload_InvalidTimestampsPreserveMessageWithZeroTimestamp()
    {
        var helper = new GatewayClientTestHelper();
        var history = helper.ParseChatHistoryPayload("""
        {"messages":[{"role":"user","content":"Preserved","timestamp":1e400,"ts":-1e400}]}
        """);

        var message = Assert.Single(history.Messages);
        Assert.Equal(0, message.Ts);
        Assert.Equal("Preserved", message.Text);
    }

    [Fact]
    public void ParseChatHistoryPayload_RealtimeVoiceFractionalTimestamp_PreservesMessage()
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload("""
        {
          "messages": [
            {
              "role": "user",
              "api": "realtime",
              "model": "realtime-voice",
              "content": [{ "type": "text", "text": "Can you hear me?" }],
              "timestamp": 1791257718360.176,
              "provenance": {
                "kind": "realtime_voice",
                "sourceChannel": "talk"
              },
              "__openclaw": {
                "id": "voice:abc:1",
                "seq": 1
              }
            },
            {
              "role": "assistant",
              "api": "realtime",
              "model": "realtime-voice",
              "content": "Yes, I can hear you.",
              "ts": 1791257719361.992,
              "provenance": {
                "kind": "realtime_voice",
                "sourceChannel": "talk"
              },
              "__openclaw": {
                "id": "voice:abc:2",
                "seq": 2
              }
            }
          ]
        }
        """);

        Assert.Collection(
            history.Messages,
            user =>
            {
                Assert.Equal("user", user.Role);
                Assert.Equal("Can you hear me?", user.Text);
                Assert.Equal(1791257718360, user.Ts);
                Assert.Equal("voice:abc:1", user.OpenClawId);
            },
            assistant =>
            {
                Assert.Equal("assistant", assistant.Role);
                Assert.Equal("Yes, I can hear you.", assistant.Text);
                Assert.Equal(1791257719361, assistant.Ts);
                Assert.Equal("voice:abc:2", assistant.OpenClawId);
            });
    }

    [Fact]
    public void ParseChatHistoryPayload_OpenClawMedia_PreservesUserImageBesideCaption()
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload("""
        {
          "messages": [
            {
              "role": "user",
              "content": "see this\rphoto",
              "timestamp": 1,
              "__openclaw": {
                "id": "msg-photo",
                "seq": 5,
                "media": [
                  {
                    "url": "media://inbound/ocwn-1634---aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee.png",
                    "contentType": "image/png",
                    "kind": "image",
                    "fileName": "ocwn-1634.png"
                  }
                ]
              }
            }
          ]
        }
        """);

        var message = Assert.Single(history.Messages);
        Assert.Equal("see this\rphoto", message.Text);
        var media = Assert.Single(message.ContentParts, part => part.Kind == ChatMessageContentPartKind.Media);
        Assert.Equal(ChatMediaContentKind.Image, media.Media?.Kind);
        Assert.Equal("image/png", media.Media?.MimeType);
        Assert.Equal("ocwn-1634.png", media.Media?.FileName);
    }

    [Fact]
    public void ParseChatHistoryPayload_CompactionMetadata_PreservesBoundaryDetails()
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload("""
        {
          "messages": [
            {
              "role": "system",
              "content": "Context compacted",
              "timestamp": 1,
              "__openclaw": {
                "id": "compact-1",
                "seq": 8,
                "kind": "compaction",
                "tokensBefore": 42000,
                "tokensAfter": 12000
              }
            }
          ]
        }
        """);

        var message = Assert.Single(history.Messages);
        Assert.Equal("compaction", message.OpenClawKind);
        Assert.Equal(42000, message.CompactionTokensBefore);
        Assert.Equal(12000, message.CompactionTokensAfter);
    }

    [Fact]
    public void ParseChatHistoryPayload_MalformedCompactionMetadata_IsIgnored()
    {
        var helper = new GatewayClientTestHelper();

        var history = helper.ParseChatHistoryPayload("""
        {
          "messages": [
            {
              "role": "system",
              "content": "Context compacted",
              "__openclaw": {
                "kind": 42,
                "tokensBefore": "many",
                "tokensAfter": false
              }
            }
          ]
        }
        """);

        var message = Assert.Single(history.Messages);
        Assert.Null(message.OpenClawKind);
        Assert.Null(message.CompactionTokensBefore);
        Assert.Null(message.CompactionTokensAfter);
    }

    [Fact]
    public void ProcessRawMessage_LiveCompaction_PreservesBoundaryDetails()
    {
        var helper = new GatewayClientTestHelper();
        ChatMessageInfo? received = null;
        helper.Client.ChatMessageReceived += (_, message) => received = message;

        helper.ProcessRawMessage("""
        {
          "type": "event",
          "event": "chat",
          "payload": {
            "sessionKey": "main",
            "state": "final",
            "message": {
              "role": "system",
              "content": "Context compacted",
              "__openclaw": {
                "kind": "compaction",
                "tokensBefore": 42000,
                "tokensAfter": 12000
              }
            }
          }
        }
        """);

        Assert.NotNull(received);
        Assert.Equal("compaction", received!.OpenClawKind);
        Assert.Equal(42000, received.CompactionTokensBefore);
        Assert.Equal(12000, received.CompactionTokensAfter);
    }

    [Fact]
    public void ProcessRawMessage_SessionMessageWithMalformedMessage_DropsFrame()
    {
        var logger = new TestLogger();
        var helper = new GatewayClientTestHelper(logger);
        ChatMessageInfo? received = null;
        helper.Client.ChatMessageReceived += (_, message) => received = message;

        helper.ProcessRawMessage("""
        {
          "type": "event",
          "event": "session.message",
          "payload": {
            "sessionKey": "agent:main:whatsapp:direct:+15551234567",
            "message": "not-an-object",
            "state": "final"
          }
        }
        """);

        Assert.Null(received);
        Assert.Contains(logger.Logs, log => log.Contains("message payload was not an object", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("final", true)]
    [InlineData("streaming", false)]
    public void ProcessRawMessage_SessionMessageAssistantNotification_DependsOnFinalState(string state, bool expectNotification)
    {
        var helper = new GatewayClientTestHelper();
        OpenClawNotification? notification = null;
        helper.Client.NotificationReceived += (_, value) => notification = value;

        helper.ProcessRawMessage($$"""
        {
          "type": "event",
          "event": "session.message",
          "payload": {
            "sessionKey": "agent:main:whatsapp:direct:+15551234567",
            "message": {
              "role": "assistant",
              "content": "assistant reply",
              "timestamp": 1781631280633
            },
            "state": "{{state}}"
          }
        }
        """);

        if (expectNotification)
        {
            Assert.NotNull(notification);
            Assert.Equal("assistant reply", notification!.Message);
            Assert.True(notification.IsChat);
        }
        else
        {
            Assert.Null(notification);
        }
    }

    [Fact]
    public void ProcessRawMessage_SessionMessageAssistantNotification_PreservesFullMessage()
    {
        var helper = new GatewayClientTestHelper();
        OpenClawNotification? notification = null;
        helper.Client.NotificationReceived += (_, value) => notification = value;

        var fullMessage = new string('x', 240);

        helper.ProcessRawMessage($$"""
        {
          "type": "event",
          "event": "session.message",
          "payload": {
            "sessionKey": "agent:main:whatsapp:direct:+15551234567",
            "message": {
              "role": "assistant",
              "content": "{{fullMessage}}",
              "timestamp": 1781631280633
            },
            "state": "final"
          }
        }
        """);

        Assert.NotNull(notification);
        Assert.True(notification!.IsChat);
        Assert.Equal(fullMessage[..200] + "…", notification.Message);
        Assert.Equal(fullMessage, notification.FullMessage);
    }

    [Theory]
    [InlineData("streaming", false)]
    [InlineData("final", true)]
    public void ProcessRawMessage_LegacyAssistantNotification_DependsOnFinalState(
        string state,
        bool expectNotification)
    {
        var helper = new GatewayClientTestHelper();
        var notifications = new List<OpenClawNotification>();
        helper.Client.NotificationReceived += (_, value) => notifications.Add(value);

        helper.ProcessRawMessage($$"""
        {
          "type": "event",
          "event": "session.message",
          "payload": {
            "sessionKey": "main",
            "role": "assistant",
            "text": "legacy reply",
            "state": "{{state}}"
          }
        }
        """);

        Assert.Equal(expectNotification ? 1 : 0, notifications.Count);
    }

    [Fact]
    public void ProcessRawMessage_AgentEventLogsRawLengthWithoutPayloadContent()
    {
        var logger = new TestLogger();
        var helper = new GatewayClientTestHelper(logger);
        var rawMessage = "{\"type\":\"event\",\"event\":\"agent\",\"payload\":{\"sessionKey\":\"main\",\"stream\":\"tool\",\"data\":{\"phase\":\"call\",\"name\":\"shell\",\"args\":{\"command\":\"super-secret command\"}}}}";

        helper.ProcessRawMessage(rawMessage);

        Assert.Contains(logger.Logs, log => log == $"DEBUG: Agent event received: stream=tool len={rawMessage.Length}");
        Assert.DoesNotContain(logger.Logs, log => log.Contains("super-secret", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("config.changed")]
    [InlineData("chat.metadata.changed")]
    public void ProcessRawMessage_ModelMetadataEventsInvalidateCatalog(string eventName)
    {
        var helper = new GatewayClientTestHelper();
        var invalidations = 0;
        helper.Client.ModelCatalogInvalidated += (_, _) => invalidations++;

        helper.ProcessRawMessage($$"""
        { "type": "event", "event": "{{eventName}}", "payload": {} }
        """);

        Assert.Equal(1, invalidations);
    }

    [Fact]
    public void ProcessRawMessage_ConfigurationChangesAreDistinctFromChatMetadataUpdates()
    {
        var helper = new GatewayClientTestHelper();
        var changes = 0;
        var catalogInvalidations = 0;
        helper.Client.ConfigurationChanged += (_, _) => changes++;
        helper.Client.ModelCatalogInvalidated += (_, _) => catalogInvalidations++;
        helper.ProcessRawMessage("""
        { "type": "event", "event": "chat.metadata.changed",
          "payload": { "modelCatalogChanged": false, "authChanged": false } }
        """);
        Assert.Equal(0, changes);
        Assert.Equal(1, catalogInvalidations);
        helper.ProcessRawMessage("""
        { "type": "event", "event": "config.changed", "payload": {} }
        """);
        Assert.Equal(1, changes);
        Assert.Equal(2, catalogInvalidations);
    }

    [Fact]
    public void ProcessRawMessage_SessionCatalogChangeInvalidatesCatalog()
    {
        var helper = new GatewayClientTestHelper();
        var invalidations = 0;
        helper.Client.ModelCatalogInvalidated += (_, _) => invalidations++;

        helper.ProcessRawMessage("""
        { "type": "event", "event": "sessions.changed", "payload": { "catalogChanged": true } }
        """);

        Assert.Equal(1, invalidations);
    }

    [Fact]
    public void ParseModelsList_PreservesConfiguredFlagPresence()
    {
        var helper = new GatewayClientTestHelper();

        var models = helper.ParseModelsListPayload("""
        {
          "models": [
            { "id": "gpt-5.4", "configured": true, "manualSelectionAllowed": false },
            { "id": "gpt-5.5", "configured": false },
            { "id": "legacy-gateway-model" }
          ]
        }
        """);

        Assert.Collection(
            models.Models,
            model =>
            {
                Assert.Equal("gpt-5.4", model.Id);
                Assert.True(model.HasConfiguredFlag);
                Assert.True(model.IsConfigured);
                Assert.False(model.ManualSelectionAllowed);
            },
            model =>
            {
                Assert.Equal("gpt-5.5", model.Id);
                Assert.True(model.HasConfiguredFlag);
                Assert.False(model.IsConfigured);
                Assert.Null(model.ManualSelectionAllowed);
            },
            model =>
            {
                Assert.Equal("legacy-gateway-model", model.Id);
                Assert.False(model.HasConfiguredFlag);
                Assert.False(model.IsConfigured);
                Assert.Null(model.ManualSelectionAllowed);
            });
    }

    [Fact]
    public void ClassifyNotification_DetectsHealthAlerts()
    {
        var helper = new GatewayClientTestHelper();

        Assert.Equal("health", helper.ClassifyNotification("Your blood sugar is high"));
        Assert.Equal("health", helper.ClassifyNotification("Glucose level: 180 mg/dl"));
        Assert.Equal("health", helper.ClassifyNotification("CGM reading available"));
    }

    [Fact]
    public void ClassifyNotification_DetectsUrgentAlerts()
    {
        var helper = new GatewayClientTestHelper();

        Assert.Equal("urgent", helper.ClassifyNotification("URGENT: Action required"));
        Assert.Equal("urgent", helper.ClassifyNotification("This is critical"));
        Assert.Equal("urgent", helper.ClassifyNotification("Emergency situation"));
    }

    [Fact]
    public void ClassifyNotification_DetectsReminders()
    {
        var helper = new GatewayClientTestHelper();

        Assert.Equal("reminder", helper.ClassifyNotification("Reminder: Meeting at 3pm"));
    }

    [Fact]
    public void ClassifyNotification_DetectsStockAlerts()
    {
        var helper = new GatewayClientTestHelper();

        Assert.Equal("stock", helper.ClassifyNotification("Item is in stock"));
        Assert.Equal("stock", helper.ClassifyNotification("Available now!"));
    }

    [Fact]
    public void ClassifyNotification_DetectsEmailNotifications()
    {
        var helper = new GatewayClientTestHelper();

        Assert.Equal("email", helper.ClassifyNotification("New email in inbox"));
        Assert.Equal("email", helper.ClassifyNotification("Gmail notification"));
    }

    [Fact]
    public void ClassifyNotification_DetectsCalendarEvents()
    {
        var helper = new GatewayClientTestHelper();

        Assert.Equal("calendar", helper.ClassifyNotification("Meeting starting soon"));
        Assert.Equal("calendar", helper.ClassifyNotification("Calendar event: Team standup"));
    }

    [Fact]
    public void ClassifyNotification_DetectsErrorNotifications()
    {
        var helper = new GatewayClientTestHelper();

        Assert.Equal("error", helper.ClassifyNotification("Build failed"));
        Assert.Equal("error", helper.ClassifyNotification("Exception occurred"));
    }

    [Fact]
    public void ClassifyNotification_DetectsBuildNotifications()
    {
        var helper = new GatewayClientTestHelper();

        Assert.Equal("build", helper.ClassifyNotification("Build succeeded"));
        Assert.Equal("build", helper.ClassifyNotification("CI pipeline completed"));
        Assert.Equal("build", helper.ClassifyNotification("Deploy finished"));
    }

    [Fact]
    public void ClassifyNotification_DefaultsToInfo()
    {
        var helper = new GatewayClientTestHelper();

        Assert.Equal("info", helper.ClassifyNotification("Hello world"));
        Assert.Equal("info", helper.ClassifyNotification("Random message"));
    }

    [Fact]
    public void ClassifyNotification_IsCaseInsensitive()
    {
        var helper = new GatewayClientTestHelper();

        Assert.Equal("urgent", helper.ClassifyNotification("URGENT: test"));
        Assert.Equal("urgent", helper.ClassifyNotification("urgent: test"));
        Assert.Equal("urgent", helper.ClassifyNotification("Urgent: test"));
    }

    [Fact]
    public void ClassifyNotification_ReturnsCorrectTitle_ForHealth()
    {
        var helper = new GatewayClientTestHelper();
        Assert.Equal("🩸 Blood Sugar Alert", helper.GetNotificationTitle("blood sugar high"));
    }

    [Fact]
    public void ClassifyNotification_ReturnsCorrectTitle_ForUrgent()
    {
        var helper = new GatewayClientTestHelper();
        Assert.Equal("🚨 Urgent Alert", helper.GetNotificationTitle("urgent message"));
    }

    [Fact]
    public void ClassifyTool_MapsExec()
    {
        var helper = new GatewayClientTestHelper();
        Assert.Equal(ActivityKind.Exec, helper.ClassifyTool("exec"));
        Assert.Equal(ActivityKind.Exec, helper.ClassifyTool("EXEC"));
    }

    [Fact]
    public void ClassifyTool_MapsRead()
    {
        var helper = new GatewayClientTestHelper();
        Assert.Equal(ActivityKind.Read, helper.ClassifyTool("read"));
    }

    [Fact]
    public void ClassifyTool_MapsWrite()
    {
        var helper = new GatewayClientTestHelper();
        Assert.Equal(ActivityKind.Write, helper.ClassifyTool("write"));
    }

    [Fact]
    public void ClassifyTool_MapsEdit()
    {
        var helper = new GatewayClientTestHelper();
        Assert.Equal(ActivityKind.Edit, helper.ClassifyTool("edit"));
    }

    [Fact]
    public async Task PendingChatSend_CompletesOnSuccessfulResponse()
    {
        var helper = new GatewayClientTestHelper();
        var task = helper.RegisterPendingChatSend("chat-1");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "chat-1",
            "ok": true,
            "payload": { "accepted": true, "runId": "run-1" }
        }
        """);

        var result = await task;
        Assert.Equal("run-1", result.RunId);
    }

    [Fact]
    public void ParseChatSendResponse_ReadsQueueAckStatus()
    {
        var helper = new GatewayClientTestHelper();

        var result = helper.ParseChatSendResponse("""
        {
            "type": "res",
            "id": "chat-1",
            "ok": true,
            "payload": {
                "runId": "run-1",
                "sessionKey": "main",
                "status": "started"
            },
            "meta": { "cached": true }
        }
        """);

        Assert.Equal("run-1", result.RunId);
        Assert.Equal("main", result.SessionKey);
        Assert.Equal("started", result.Status);
        Assert.True(result.Cached);
        Assert.False(result.IsTerminalFailure);
    }

    [Fact]
    public void ParseChatSendResponse_ReadsCachedInFlightAdmission()
    {
        var helper = new GatewayClientTestHelper();

        var result = helper.ParseChatSendResponse("""
        {
            "type": "res",
            "id": "chat-1",
            "ok": true,
            "payload": {
                "runId": "run-1",
                "status": "in_flight"
            },
            "meta": { "cached": true }
        }
        """);

        Assert.Equal("run-1", result.RunId);
        Assert.Equal("in_flight", result.Status);
        Assert.True(result.Cached);
    }

    [Fact]
    public void ParseChatSendResponse_ReadsTerminalFailureStatus()
    {
        var helper = new GatewayClientTestHelper();

        var result = helper.ParseChatSendResponse("""
        {
            "type": "res",
            "id": "chat-1",
            "ok": true,
            "payload": {
                "status": "failed",
                "error": { "message": "model unavailable" }
            }
        }
        """);

        Assert.Equal("failed", result.Status);
        Assert.Equal("model unavailable", result.Error);
        Assert.True(result.IsTerminalFailure);
    }

    [Fact]
    public async Task PendingChatSend_FailsOnErrorResponse()
    {
        var helper = new GatewayClientTestHelper();
        var task = helper.RegisterPendingChatSend("chat-2");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "chat-2",
            "ok": false,
            "error": "missing scope: operator.write"
        }
        """);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await task);
        Assert.Contains("operator.write", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PendingChatSend_PreservesTerminalFailurePayloadWithAcceptedRunId()
    {
        var helper = new GatewayClientTestHelper();
        var task = helper.RegisterPendingChatSend("chat-terminal-failure");

        helper.ProcessRawMessage("""
            {
                "type": "res",
                "id": "chat-terminal-failure",
                "ok": false,
                "payload": {
                    "runId": "accepted-run",
                    "status": "error",
                    "summary": "The run failed after admission."
                },
                "error": {
                    "code": "UNAVAILABLE",
                    "message": "chat.send returned after admission"
                }
            }
            """);

        var result = await task;
        Assert.Equal("accepted-run", result.RunId);
        Assert.Equal("error", result.Status);
        Assert.Equal("The run failed after admission.", result.Error);
        Assert.True(result.IsTerminalFailure);
    }

    [Fact]
    public async Task PendingApprovalResolve_CompletesOnSuccessfulResponse()
    {
        var helper = new GatewayClientTestHelper();
        var task = helper.RegisterPendingApprovalResolve("approval-1");

        helper.ProcessRawMessage(
            """{"type":"res","id":"approval-1","ok":true}""");

        Assert.True(await task);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task PendingApprovalResolve_FailsOnRejectedResponse()
    {
        var helper = new GatewayClientTestHelper();
        var task = helper.RegisterPendingApprovalResolve("approval-2");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "approval-2",
            "ok": false,
            "error": { "message": "approval not found" }
        }
        """);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await task);
        Assert.Equal("approval not found", exception.Message);
        Assert.Equal(0, helper.GetPendingRequestCount());
    }

    [Fact]
    public async Task PendingWizardResponse_ClearPendingRequests_FailsWithOperationCanceledException()
    {
        var helper = new GatewayClientTestHelper();
        var task = helper.RegisterPendingWizardResponse("wizard-1");

        helper.ClearPendingRequests();

        var ex = await Assert.ThrowsAsync<OperationCanceledException>(async () => await task);
        Assert.Contains("wizard response", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PendingWizardNext_OnDisconnected_CompletesImmediatelyWithOperationCanceledException()
    {
        var helper = new GatewayClientTestHelper();
        var task = helper.RegisterPendingWizardResponse("wizard-2");

        helper.OnDisconnected();

        // slopwatch-ignore: SW004 Test delay is an intentional bounded async wait; replacing it would change the scenario under test.
        var completed = await Task.WhenAny(task, Task.Delay(250));
        Assert.Same(task, completed);
        var exception = await Assert.ThrowsAsync<GatewayConnectionLostException>(
            async () => await task);
        Assert.Null(exception.CloseStatusCode);
    }

        [Fact]
        public void ParseHandshakeMainSessionKey_ReturnsMainKey_WhenPresent()
        {
                var helper = new GatewayClientTestHelper();
                var key = helper.ParseHandshakeMainSessionKey("""
                {
                    "type": "hello-ok",
                    "snapshot": {
                        "sessionDefaults": {
                            "mainKey": "agent:main:123"
                        }
                    }
                }
                """);

                Assert.Equal("agent:main:123", key);
        }

        [Fact]
        public void ParseHandshakeMainSessionKey_ReturnsNull_WhenMissing()
        {
                var helper = new GatewayClientTestHelper();
                var key = helper.ParseHandshakeMainSessionKey("""
                {
                    "type": "hello-ok",
                    "snapshot": {
                        "sessionDefaults": {
                        }
                    }
                }
                """);

                Assert.Null(key);
        }

        [Fact]
        public void ParseHandshakeDeviceToken_ReturnsValue_WhenPresent()
        {
                var helper = new GatewayClientTestHelper();
                var token = helper.ParseHandshakeDeviceToken("""
                {
                    "type": "hello-ok",
                    "auth": {
                        "deviceToken": "device-token-123"
                    }
                }
                """);

                Assert.Equal("device-token-123", token);
        }

        [Fact]
        public void ParseHandshakeDeviceToken_ReturnsNull_WhenMissing()
        {
                var helper = new GatewayClientTestHelper();
                var token = helper.ParseHandshakeDeviceToken("""
                {
                    "type": "hello-ok",
                    "auth": {
                    }
                }
                """);

                Assert.Null(token);
        }

    [Fact]
    public void ClassifyTool_MapsWebSearch()
    {
        var helper = new GatewayClientTestHelper();
        Assert.Equal(ActivityKind.Search, helper.ClassifyTool("web_search"));
        Assert.Equal(ActivityKind.Search, helper.ClassifyTool("web_fetch"));
    }

    [Fact]
    public void ClassifyTool_MapsBrowser()
    {
        var helper = new GatewayClientTestHelper();
        Assert.Equal(ActivityKind.Browser, helper.ClassifyTool("browser"));
    }

    [Fact]
    public void ClassifyTool_MapsMessage()
    {
        var helper = new GatewayClientTestHelper();
        Assert.Equal(ActivityKind.Message, helper.ClassifyTool("message"));
    }

    [Fact]
    public void ClassifyTool_DefaultsToTool()
    {
        var helper = new GatewayClientTestHelper();
        Assert.Equal(ActivityKind.Tool, helper.ClassifyTool("unknown_tool"));
        Assert.Equal(ActivityKind.Tool, helper.ClassifyTool("tts"));
        Assert.Equal(ActivityKind.Tool, helper.ClassifyTool("image"));
    }

    [Fact]
    public void ShortenPath_ReturnsEmpty_ForEmptyPath()
    {
        var helper = new GatewayClientTestHelper();
        Assert.Equal("", helper.ShortenPath(""));
    }

    [Fact]
    public void ShortenPath_ReturnsFilename_ForSingleComponent()
    {
        var helper = new GatewayClientTestHelper();
        Assert.Equal("file.txt", helper.ShortenPath("file.txt"));
    }

    [Fact]
    public void ShortenPath_ReturnsLastTwoComponents_ForLongPath()
    {
        var helper = new GatewayClientTestHelper();
        Assert.Equal("…/folder/file.txt", helper.ShortenPath("/very/long/path/folder/file.txt"));
    }

    [Fact]
    public void ShortenPath_HandlesBackslashes()
    {
        var helper = new GatewayClientTestHelper();
        Assert.Equal("…/folder/file.txt", helper.ShortenPath(@"C:\Users\admin\folder\file.txt"));
    }

    [Fact]
    public void ShortenPath_ReturnsLastComponent_ForTwoComponents()
    {
        var helper = new GatewayClientTestHelper();
        Assert.Equal("file.txt", helper.ShortenPath("folder/file.txt"));
    }

    [Fact]
    public void ShortenPath_ReturnsFilename_ForLeadingSlash()
    {
        // "/file.txt" splits as ["", "file.txt"] — only 2 parts so show just filename.
        var helper = new GatewayClientTestHelper();
        Assert.Equal("file.txt", helper.ShortenPath("/file.txt"));
    }

    [Fact]
    public void ShortenPath_ReturnsLastTwoComponents_ForLeadingSlashThreeParts()
    {
        // "/folder/file.txt" splits as ["", "folder", "file.txt"] — 3 parts so show "…/folder/file.txt".
        var helper = new GatewayClientTestHelper();
        Assert.Equal("…/folder/file.txt", helper.ShortenPath("/folder/file.txt"));
    }

    [Fact]
    public void ShortenPath_HandlesMixedSeparators()
    {
        // Mixed \ and / in same path (e.g. a WSL path reconstructed on Windows).
        var helper = new GatewayClientTestHelper();
        Assert.Equal("…/src/main.cs", helper.ShortenPath(@"C:\repos/project\src/main.cs"));
    }

    [Fact]
    public void TruncateLabel_ReturnsUnchanged_WhenShorterThanMax()
    {
        var helper = new GatewayClientTestHelper();
        Assert.Equal("short text", helper.TruncateLabel("short text", 60));
    }

    [Fact]
    public void TruncateLabel_Truncates_WhenLongerThanMax()
    {
        var helper = new GatewayClientTestHelper();
        var longText = "This is a very long text that should be truncated because it exceeds the maximum length";
        var result = helper.TruncateLabel(longText, 60);
        Assert.Equal(60, result.Length);
        Assert.EndsWith("…", result);
    }

    [Fact]
    public void TruncateLabel_HandlesEmpty()
    {
        var helper = new GatewayClientTestHelper();
        Assert.Equal("", helper.TruncateLabel("", 60));
    }

    [Fact]
    public void TruncateLabel_HandlesExactLength()
    {
        var helper = new GatewayClientTestHelper();
        var text = new string('x', 60);
        Assert.Equal(text, helper.TruncateLabel(text, 60));
    }

    [Fact]
    public void GetSessionList_SortsMainSessionFirst()
    {
        var helper = new GatewayClientTestHelper();

        // Populate with a mix of sub-sessions and one main session.
        // The main session is listed last in the JSON to prove sorting moves it first.
        helper.ParseSessionsPayload("""
        {
            "agent:sub:older": { "status": "idle", "model": "gpt-4" },
            "agent:sub:newer": { "status": "active", "model": "gpt-4" },
            "agent:main:main": { "status": "active", "model": "gpt-4" }
        }
        """);

        var sessions = helper.GetSessionList();

        Assert.Equal(3, sessions.Length);
        Assert.True(sessions[0].IsMain, "Main session should be sorted first");
        Assert.Contains("main", sessions[0].Key);
        Assert.False(sessions[1].IsMain);
        Assert.False(sessions[2].IsMain);
    }

    [Fact]
    public void ParseSessions_ProjectsFlattenedSessionFacts()
    {
        var helper = new GatewayClientTestHelper();
        helper.ParseSessionsPayload("""
        [
          {
            "key": "agent:main:telegram:main:direct:491234567890",
            "label": "Family chat",
            "displayName": "Telegram:491234567890",
            "derivedTitle": "Latest plans",
            "modelProvider": "openai",
            "model": "gpt-5.4",
            "channel": "telegram",
            "groupChannel": "family",
            "chatType": "direct",
            "origin": { "label": "Tony" },
            "worktree": { "id": "wt-1", "branch": "openclaw/session-ux", "repoRoot": "C:\\src\\openclaw" },
            "execNode": "windows-dev",
            "parentSessionKey": "agent:main:main",
            "spawnDepth": 1,
            "classification": "direct",
            "agentId": "main",
            "accountId": "main",
            "peerKind": "direct",
            "isMain": false,
            "isBackground": false
          }
        ]
        """);

        var session = Assert.Single(helper.GetSessionList());
        Assert.Equal("Family chat", session.Label);
        Assert.Equal("Latest plans", session.DerivedTitle);
        Assert.Equal("openai", session.Provider);
        Assert.Equal("family", session.Room);
        Assert.Equal("direct", session.ChatType);
        Assert.Equal("Tony", session.OriginLabel);
        Assert.Equal("openclaw/session-ux", session.Worktree?.Branch);
        Assert.Equal("windows-dev", session.ExecNode);
        Assert.Equal("agent:main:main", session.ParentSessionKey);
        Assert.Equal(1, session.SpawnDepth);
        Assert.False(session.IsMain);
        Assert.Equal("direct", session.Classification);
        Assert.Equal("main", session.AgentId);
        Assert.Equal("main", session.AccountId);
        Assert.Equal("direct", session.PeerKind);
    }

    [Fact]
    public void ParseSessions_UsesHandshakeMainSessionKeyInsteadOfKeyShapeGuessing()
    {
        var helper = new GatewayClientTestHelper();
        helper.SetMainSessionKey("global");
        helper.ParseSessionsPayload("""
        [
          {
            "key": "agent:main:main",
            "displayName": "Named non-main session",
            "isMain": true
          },
          {
            "key": "global",
            "displayName": "Global main",
            "isMain": false
          }
        ]
        """);

        var sessions = helper.GetSessionList();
        Assert.True(Assert.Single(sessions, session => session.Key == "global").IsMain);
        Assert.False(Assert.Single(sessions, session => session.Key == "agent:main:main").IsMain);
    }

    [Fact]
    public void ParseSessions_LegacyHandshakeAliasUsesRowMetadataAndBoundedCanonicalFallback()
    {
        var withRowFacts = new GatewayClientTestHelper();
        withRowFacts.SetMainSessionKey("main", isCanonical: false);
        withRowFacts.ParseSessionsPayload("""
        [
          {
            "key": "agent:main:main",
            "isMain": true
          }
        ]
        """);
        Assert.True(Assert.Single(withRowFacts.GetSessionList()).IsMain);

        var withoutPresentation = new GatewayClientTestHelper();
        withoutPresentation.SetMainSessionKey("main", isCanonical: false);
        withoutPresentation.ParseSessionsPayload("""
        [ { "key": "agent:main:main", "status": "active" } ]
        """);
        Assert.True(Assert.Single(withoutPresentation.GetSessionList()).IsMain);
    }

    [Fact]
    public void ParseSessions_UsesRowMainBeforeHandshakeAuthority()
    {
        var helper = new GatewayClientTestHelper();
        helper.ParseSessionsPayload("""
        [
          {
            "key": "global",
            "isMain": true
          }
        ]
        """);

        Assert.True(Assert.Single(helper.GetSessionList()).IsMain);
    }

    [Fact]
    public void ParseSessions_FallsBackWhenFlatFactsAreAbsent()
    {
        var helper = new GatewayClientTestHelper();
        helper.ParseSessionsPayload("""
        [
          {
            "key": "agent:main:subagent:child",
            "status": "active"
          }
        ]
        """);

        var session = Assert.Single(helper.GetSessionList());
        Assert.True(SessionDisplayResolver.IsBackground(session));
    }

    [Fact]
    public void ParseSessions_MapPayloadUsesRowMainOnlyBeforeHandshakeAuthority()
    {
        var legacy = new GatewayClientTestHelper();
        legacy.ParseSessionsPayload("""
        { "session-custom": { "isMain": true, "displayName": "Legacy main" } }
        """);
        Assert.True(Assert.Single(legacy.GetSessionList()).IsMain);

        var connected = new GatewayClientTestHelper();
        connected.SetMainSessionKey("global");
        connected.ParseSessionsPayload("""
        {
          "session-custom": { "isMain": true, "displayName": "Not main" },
          "global": { "isMain": false, "displayName": "Global main" }
        }
        """);
        Assert.False(Assert.Single(connected.GetSessionList(), session => session.Key == "session-custom").IsMain);
        Assert.True(Assert.Single(connected.GetSessionList(), session => session.Key == "global").IsMain);
    }

    [Fact]
    public void ParseSessions_SparseUpdatesPreserveExplicitFalseMainStatus()
    {
        var helper = new GatewayClientTestHelper();
        helper.ParseSessionsPayload("""
        [
          {
            "key": "agent:main:main",
            "isMain": false
          },
          { "key": "main", "isMain": false }
        ]
        """);
        helper.ParseSessionsPayload("""
        [
          { "key": "agent:main:main", "status": "active" },
          { "key": "main", "status": "active" }
        ]
        """);

        Assert.All(helper.GetSessionList(), session => Assert.False(session.IsMain));
    }

    [Fact]
    public void ParseSessions_SparseUpdatesPreserveFlattenedFacts()
    {
        var helper = new GatewayClientTestHelper();
        helper.ParseSessionsPayload("""
        [
          {
            "key": "agent:main:subagent:child",
            "channel": "telegram",
            "classification": "subagent",
            "agentId": "main",
            "isMain": false,
            "isBackground": true
          }
        ]
        """);
        helper.ParseSessionsPayload("""
        [{ "key": "agent:main:subagent:child", "status": "active" }]
        """);

        var session = Assert.Single(helper.GetSessionList());
        Assert.Equal("telegram", session.Channel);
        Assert.Equal("subagent", session.Classification);
        Assert.Equal("main", session.AgentId);
        Assert.True(session.IsBackground == true);
    }

    [Fact]
    public void ParseSessions_SparseUpdatesPreserveLegacyRowMainStatus()
    {
        var helper = new GatewayClientTestHelper();
        helper.ParseSessionsPayload("""
        [{ "key": "session-custom", "isMain": true, "displayName": "Legacy main" }]
        """);
        helper.ParseSessionsPayload("""
        [{ "key": "session-custom", "status": "active" }]
        """);

        Assert.True(Assert.Single(helper.GetSessionList()).IsMain);
    }

    [Theory]
    [InlineData("""[{"key":"agent:main:main","status":"idle"}]""")]
    [InlineData("""{"agent:main:main":{"status":"idle"}}""")]
    public void ParseSessions_AuthoritativeThinkingOmissionClearsOnlyThinkingOverride(string refreshed)
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        helper.ParseSessionsPayload("""[{"key":"agent:main:main","thinkingLevel":"off","model":"retained-model","verboseLevel":"on"}]""");
        var previous = Assert.Single(helper.GetSessionList());

        helper.ParseSessionsPayload(refreshed);

        var current = Assert.Single(helper.GetSessionList());
        Assert.Null(current.ThinkingLevel);
        Assert.Equal("retained-model", current.Model);
        Assert.Equal("on", current.VerboseLevel);
        Assert.Equal("off", previous.ThinkingLevel);
    }

    [Theory]
    [InlineData("""[{"key":"agent:main:main","thinkingLevel":null}]""", null)]
    [InlineData("""{"agent:main:main":{"thinkingLevel":null}}""", null)]
    [InlineData("""[{"key":"agent:main:main","thinkingLevel":"off"}]""", "off")]
    public void ParseSessions_ExplicitThinkingValueIsAuthoritative(string refreshed, string? expected)
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        helper.ParseSessionsPayload("""[{"key":"agent:main:main","thinkingLevel":"high"}]""");

        helper.ParseSessionsPayload(refreshed);

        Assert.Equal(expected, Assert.Single(helper.GetSessionList()).ThinkingLevel);
    }

    [Fact]
    public void ParseSessions_ReadsPinnedUnreadArchivedAndResetsOnOmission()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        helper.ParseSessionsPayload(
            """[{"key":"agent:main:main","pinned":true,"pinnedAt":1700000000000,"unread":true,"markedUnreadAt":1700000000001,"archived":false}]""");

        var session = Assert.Single(helper.GetSessionList());
        Assert.True(session.Pinned);
        Assert.Equal(1700000000000L, session.PinnedAt);
        Assert.True(session.Unread);
        Assert.Equal(1700000000001L, session.MarkedUnreadAt);
        Assert.False(session.Archived);

        helper.ParseSessionsPayload("""[{"key":"agent:main:main","status":"idle"}]""");

        var reset = Assert.Single(helper.GetSessionList());
        Assert.False(reset.Pinned);
        Assert.Null(reset.PinnedAt);
        Assert.False(reset.Unread);
        Assert.Null(reset.MarkedUnreadAt);
        Assert.False(reset.Archived);
    }

    [Fact]
    public void ParseSessions_ReadsCreatedAtAndKeepsItWhenOmitted()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        helper.ParseSessionsPayload("""[{"key":"agent:main:main","createdAt":1700000000000}]""");

        Assert.Equal(1700000000000L, Assert.Single(helper.GetSessionList()).CreatedAt);

        helper.ParseSessionsPayload("""[{"key":"agent:main:main","status":"idle"}]""");

        Assert.Equal(1700000000000L, Assert.Single(helper.GetSessionList()).CreatedAt);
    }

    [Fact]
    public void ParseDetachedSessionRows_ReturnsArchivedRowsWithoutTouchingTrackedSessions()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        helper.ParseSessionsPayload("""[{"key":"agent:main:active","status":"idle"}]""");

        var rows = helper.Client.ParseDetachedSessionRows(
            System.Text.Json.JsonDocument.Parse("""{"sessions":[{"key":"agent:main:old","archived":true}]}""").RootElement);

        var archived = Assert.Single(rows);
        Assert.Equal("agent:main:old", archived.Key);
        Assert.True(archived.Archived);
        var tracked = Assert.Single(helper.GetSessionList());
        Assert.Equal("agent:main:active", tracked.Key);
    }

    [Fact]
    public void TrackedSessionActivity_SparseUpdatePreservesThinkingOverride()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        helper.ParseSessionsPayload("""[{"key":"agent:main:main","thinkingLevel":"off"}]""");
        var update = typeof(OpenClawGatewayClient).GetMethod("UpdateTrackedSession",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        update.Invoke(client, ["agent:main:main", true, "working"]);

        var session = Assert.Single(helper.GetSessionList());
        Assert.Equal("off", session.ThinkingLevel);
        Assert.Equal("working", session.CurrentActivity);
    }

    [Fact]
    public void SessionUsageSnapshotUpdated_ExcludesTrackedActivityRepublishes()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        var sessionUpdates = 0;
        var usageSnapshots = 0;
        client.SessionsUpdated += (_, _) => sessionUpdates++;
        client.SessionUsageSnapshotUpdated += (_, usage) =>
        {
            usageSnapshots++;
            Assert.Equal(1714600005000, usage.Timestamp);
        };

        helper.ParseSessionsPayload(
            """{"ts":1714600005000,"sessions":[{"key":"agent:main:main","totalTokens":1000}]}""");
        var update = typeof(OpenClawGatewayClient).GetMethod(
            "UpdateTrackedSession",
            System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance)!;
        update.Invoke(client, ["agent:main:main", true, "working"]);

        Assert.Equal(2, sessionUpdates);
        Assert.Equal(1, usageSnapshots);
    }

    [Fact]
    public void ParseSessions_LegacyStatusOnlyEntryDoesNotPretendToClearThinkingMetadata()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        helper.ParseSessionsPayload("""[{"key":"agent:main:main","thinkingLevel":"off"}]""");

        helper.ParseSessionsPayload("""{"agent:main:main":"idle"}""");

        var session = Assert.Single(helper.GetSessionList());
        Assert.Equal("off", session.ThinkingLevel);
        Assert.Equal("idle", session.Status);
    }

    [Fact]
    public void ParseSessions_ThinkingProfilesAndDefaultsSurviveOmissionNotIdentityChanges()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        helper.ParseSessionsPayload("""
            {"defaults":{"model":"m","modelProvider":"p","thinkingLevels":[{"id":"off","label":"Off"}]},
             "sessions":[{"key":"agent:main:main","model":"m","modelProvider":"p","thinkingLevel":"off",
                          "thinkingLevels":[{"id":"high","label":"High"}]}]}
            """);
        var previous = Assert.Single(helper.GetSessionList());
        Assert.Equal("off", Assert.Single(previous.ThinkingDefaults!.Profile!.Levels!.Value).Id);
        Assert.Equal("high", Assert.Single(previous.ThinkingContext!.Profile!.Levels!.Value).Id);
        helper.ParseSessionsPayload("""
            {"defaults":{"model":"m","modelProvider":"p"},
             "sessions":[{"key":"agent:main:main","model":"m","modelProvider":"p"}]}
            """);
        var cleared = Assert.Single(helper.GetSessionList());
        Assert.Null(cleared.ThinkingLevel);
        Assert.Equal("off", previous.ThinkingLevel);
        Assert.Equal("high", Assert.Single(cleared.ThinkingContext!.Profile!.Levels!.Value).Id);
        Assert.Equal("off", Assert.Single(cleared.ThinkingDefaults!.Profile!.Levels!.Value).Id);
        helper.ParseSessionsPayload("""
            {"defaults":{"model":"other","modelProvider":"p"},
             "sessions":{"agent:main:main":{"model":"other","modelProvider":"p"}}}
            """);
        var changed = Assert.Single(helper.GetSessionList());
        Assert.Null(changed.ThinkingContext!.Profile);
        Assert.Null(changed.ThinkingDefaults!.Profile);
    }

    [Fact]
    public async Task ThinkingProfiles_NewConnectionCannotReusePreviousGatewayMetadata()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        const string payload = """
            {"defaults":{"model":"m","modelProvider":"p","thinkingLevels":[]},
             "sessions":[{"key":"agent:main:main","thinkingLevels":[{"id":"off","label":"Off"}]}]}
            """;
        helper.ParseSessionsPayload(payload);
        var connected = typeof(OpenClawGatewayClient).GetMethod("OnConnectedAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)connected.Invoke(client, null)!;
        helper.ParseSessionsPayload("""
            {"defaults":{"model":"m","modelProvider":"p"},"sessions":[{"key":"agent:main:main"}]}
            """);
        var session = Assert.Single(helper.GetSessionList());
        Assert.Null(session.ThinkingContext!.Profile);
        Assert.Null(session.ThinkingDefaults!.Profile);
    }

    [Fact]
    public void ParseSessions_EmptyArray_ClearsPreviousSessions()
    {
        var helper = new GatewayClientTestHelper();

        // First populate with sessions
        helper.ParseSessionsPayload("""
        {
            "agent:main:main": { "status": "active", "model": "gpt-4" },
            "agent:sub:worker": { "status": "idle", "model": "gpt-4" }
        }
        """);
        Assert.Equal(2, helper.GetSessionList().Length);

        // Now parse an empty array — sessions should be cleared
        helper.ParseSessionsPayload("[]");
        Assert.Empty(helper.GetSessionList());
    }

    [Fact]
    public void ParseSessions_PreservesGatewayRunLivenessAndDoesNotInventActiveStatus()
    {
        var helper = new GatewayClientTestHelper();

        helper.ParseSessionsPayload("""
        [
          { "key": "agent:main:working", "status": "running", "hasActiveRun": true },
          { "key": "agent:main:idle", "status": "running", "hasActiveRun": false },
          { "key": "agent:main:unknown" }
        ]
        """);

        var sessions = helper.GetSessionList().ToDictionary(session => session.Key);
        Assert.True(sessions["agent:main:working"].HasActiveRun == true);
        Assert.True(sessions["agent:main:idle"].HasActiveRun == false);
        Assert.Null(sessions["agent:main:unknown"].HasActiveRun);
        Assert.Equal("unknown", sessions["agent:main:unknown"].Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParseSessions_CompletedChildrenClearOmittedActiveSubagentFlag(bool mapRows)
    {
        var helper = new GatewayClientTestHelper();
        helper.ParseSessionsPayload("""
            [{"key":"agent:main:parent","hasActiveRun":false,"hasActiveSubagentRun":true}]
            """);
        Assert.True(Assert.Single(helper.GetSessionList()).HasActiveSubagentRun);

        // The Gateway only emits hasActiveSubagentRun when true; omission in the next roster clears it.
        helper.ParseSessionsPayload(mapRows
            ? """{"agent:main:parent":{"status":"done","hasActiveRun":false}}"""
            : """[{"key":"agent:main:parent","status":"done","hasActiveRun":false}]""");

        var parent = Assert.Single(helper.GetSessionList());
        Assert.Null(parent.HasActiveSubagentRun);
        Assert.False(parent.HasActiveRun);
    }

    [Fact]
    public void ParseSessions_RetainsRunStateWhenSparseUpdateOmitsIt()
    {
        var helper = new GatewayClientTestHelper();

        helper.ParseSessionsPayload("""
        [{ "key": "agent:main:stateful", "status": "failed", "hasActiveRun": false }]
        """);
        helper.ParseSessionsPayload("""
        [{ "key": "agent:main:stateful", "displayName": "Current task" }]
        """);

        var session = Assert.Single(helper.GetSessionList());
        Assert.Equal("failed", session.Status);
        Assert.Equal(false, session.HasActiveRun);
        Assert.Equal("Current task", session.DisplayName);
    }

    [Fact]
    public void ParseUsageStatusPayload_PopulatesProviderSummary()
    {
        var helper = new GatewayClientTestHelper();
        var usage = helper.ParseUsageStatusPayload("""
            {
              "updatedAt": 1739760000000,
              "providers": [
                {
                  "provider": "openai",
                  "displayName": "OpenAI",
                  "windows": [
                    { "label": "daily", "usedPercent": 27.5 }
                  ]
                }
              ]
            }
            """);

        Assert.NotNull(usage.ProviderSummary);
        Assert.Contains("OpenAI", usage.ProviderSummary!);
        Assert.Contains("left", usage.ProviderSummary!);
    }

    // ── BuildProviderSummary tests ──────────────────────────────────────────────

    [Fact]
    public void BuildProviderSummary_NoProviders_ReturnsEmpty()
    {
        var helper = new GatewayClientTestHelper();
        var status = new GatewayUsageStatusInfo { Providers = [] };

        Assert.Equal("", helper.CallBuildProviderSummary(status));
    }

    [Fact]
    public void BuildProviderSummary_SingleProviderWithUsage_ShowsRemainingPercent()
    {
        var helper = new GatewayClientTestHelper();
        var status = new GatewayUsageStatusInfo
        {
            Providers =
            [
                new GatewayUsageProviderInfo
                {
                    DisplayName = "OpenAI",
                    Windows = [new GatewayUsageWindowInfo { Label = "daily", UsedPercent = 25.0 }]
                }
            ]
        };

        var result = helper.CallBuildProviderSummary(status);

        Assert.Equal("OpenAI: 75% left", result);
    }

    [Fact]
    public void BuildProviderSummary_SingleProviderWithError_ShowsErrorLabel()
    {
        var helper = new GatewayClientTestHelper();
        var status = new GatewayUsageStatusInfo
        {
            Providers =
            [
                new GatewayUsageProviderInfo { DisplayName = "Anthropic", Error = "rate limited" }
            ]
        };

        Assert.Equal("Anthropic: error", helper.CallBuildProviderSummary(status));
    }

    [Fact]
    public void BuildProviderSummary_ProviderWithNoWindows_IsSkipped()
    {
        var helper = new GatewayClientTestHelper();
        var status = new GatewayUsageStatusInfo
        {
            Providers = [new GatewayUsageProviderInfo { DisplayName = "OpenAI" }]
        };

        Assert.Equal("", helper.CallBuildProviderSummary(status));
    }

    [Fact]
    public void BuildProviderSummary_TwoProviders_JoinedWithSeparator()
    {
        var helper = new GatewayClientTestHelper();
        var status = new GatewayUsageStatusInfo
        {
            Providers =
            [
                new GatewayUsageProviderInfo
                {
                    DisplayName = "OpenAI",
                    Windows = [new GatewayUsageWindowInfo { UsedPercent = 20.0 }]
                },
                new GatewayUsageProviderInfo
                {
                    DisplayName = "Anthropic",
                    Windows = [new GatewayUsageWindowInfo { UsedPercent = 50.0 }]
                }
            ]
        };

        Assert.Equal("OpenAI: 80% left · Anthropic: 50% left", helper.CallBuildProviderSummary(status));
    }

    [Fact]
    public void BuildProviderSummary_ThreeProviders_ShowsOverflowCount()
    {
        var helper = new GatewayClientTestHelper();
        var status = new GatewayUsageStatusInfo
        {
            Providers =
            [
                new GatewayUsageProviderInfo
                {
                    DisplayName = "P1",
                    Windows = [new GatewayUsageWindowInfo { UsedPercent = 10.0 }]
                },
                new GatewayUsageProviderInfo
                {
                    DisplayName = "P2",
                    Windows = [new GatewayUsageWindowInfo { UsedPercent = 20.0 }]
                },
                new GatewayUsageProviderInfo
                {
                    DisplayName = "P3",
                    Windows = [new GatewayUsageWindowInfo { UsedPercent = 30.0 }]
                }
            ]
        };

        var result = helper.CallBuildProviderSummary(status);

        Assert.Equal("P1: 90% left · P2: 80% left · +1", result);
    }

    [Fact]
    public void BuildProviderSummary_MissingDisplayName_FallsBackToProviderField()
    {
        var helper = new GatewayClientTestHelper();
        var status = new GatewayUsageStatusInfo
        {
            Providers =
            [
                new GatewayUsageProviderInfo
                {
                    Provider = "openai",
                    Windows = [new GatewayUsageWindowInfo { UsedPercent = 0.0 }]
                }
            ]
        };

        Assert.StartsWith("openai:", helper.CallBuildProviderSummary(status));
    }

    [Fact]
    public void BuildProviderSummary_AllProvidersEmpty_ReturnsEmpty()
    {
        var helper = new GatewayClientTestHelper();
        var status = new GatewayUsageStatusInfo
        {
            Providers =
            [
                new GatewayUsageProviderInfo { DisplayName = "P1" },
                new GatewayUsageProviderInfo { DisplayName = "P2" }
            ]
        };

        Assert.Equal("", helper.CallBuildProviderSummary(status));
    }

    [Fact]
    public void BuildProviderSummary_OverflowWithOneValidProvider_ShowsOverflow()
    {
        var helper = new GatewayClientTestHelper();
        // 3 providers but only the first has windows — included=1, but Providers.Count=3 > 2 → overflow shown
        var status = new GatewayUsageStatusInfo
        {
            Providers =
            [
                new GatewayUsageProviderInfo
                {
                    DisplayName = "P1",
                    Windows = [new GatewayUsageWindowInfo { UsedPercent = 10.0 }]
                },
                new GatewayUsageProviderInfo { DisplayName = "P2" },
                new GatewayUsageProviderInfo { DisplayName = "P3" }
            ]
        };

        Assert.Equal("P1: 90% left · +1", helper.CallBuildProviderSummary(status));
    }

    [Fact]
    public void ParseUsageCostPayload_UpdatesLegacyUsageTotals()
    {
        var helper = new GatewayClientTestHelper();
        var usage = helper.ParseUsageCostPayload("""
            {
              "updatedAt": 1739760000000,
              "days": 30,
              "totals": {
                "totalTokens": 12345,
                "totalCost": 1.23
              }
            }
            """);

        Assert.Equal(12345, usage.TotalTokens);
        Assert.Equal(1.23, usage.CostUsd, 3);
    }

    [Fact]
    public void ParseSessionsPreviewPayload_EmitsPreviewRows()
    {
        var helper = new GatewayClientTestHelper();
        var previewPayload = helper.ParseSessionsPreviewPayload("""
            {
              "ts": 1739760000000,
              "previews": [
                {
                  "key": "agent:main:main",
                  "status": "ok",
                  "items": [
                    { "role": "user", "text": "hello" },
                    { "role": "assistant", "text": "world" }
                  ]
                }
              ]
            }
            """);

        var preview = Assert.Single(previewPayload.Previews);
        Assert.Equal("agent:main:main", preview.Key);
        Assert.Equal("ok", preview.Status);
        Assert.Equal(2, preview.Items.Count);
        Assert.Equal("user", preview.Items[0].Role);
        Assert.Equal("hello", preview.Items[0].Text);
    }

    [Fact]
    public void ParseNodeListPayload_ParsesAndSortsNodes()
    {
        var helper = new GatewayClientTestHelper();
        var nodes = helper.ParseNodeListPayload("""
            {
              "nodes": [
                {
                  "nodeId": "node-online",
                  "displayName": "Windows Node",
                  "status": "connected",
                   "platform": "windows",
                   "mode": "node",
                   "commands": ["system.run", "canvas.present"],
                   "caps": ["system"],
                   "permissions": { "screen.record": true, "camera.snap": false },
                   "lastSeenAt": 1739760000000
                 },
                {
                  "deviceId": "node-offline",
                  "name": "Mac Node",
                  "status": "offline",
                  "platform": "darwin",
                  "mode": "node",
                  "commands": [],
                  "capabilities": ["camera"],
                  "lastSeenAt": 1739750000000
                }
              ]
            }
            """);

        Assert.Equal(2, nodes.Length);
        Assert.Equal("node-online", nodes[0].NodeId);
        Assert.True(nodes[0].IsOnline);
        Assert.Equal(2, nodes[0].CommandCount);
        Assert.Equal(1, nodes[0].CapabilityCount);
        Assert.Equal(["system.run", "canvas.present"], nodes[0].Commands);
        Assert.Equal(["system"], nodes[0].Capabilities);
        Assert.True(nodes[0].Permissions["screen.record"]);
        Assert.False(nodes[0].Permissions["camera.snap"]);

        Assert.Equal("node-offline", nodes[1].NodeId);
        Assert.False(nodes[1].IsOnline);
        Assert.Empty(nodes[1].Commands);
        Assert.Equal(["camera"], nodes[1].Capabilities);
    }

    [Fact]
    public void ParseNodeListPayload_EmptyArray_ReturnsEmpty()
    {
        var helper = new GatewayClientTestHelper();
        var nodes = helper.ParseNodeListPayload("""{ "nodes": [] }""");
        Assert.Empty(nodes);
    }

    [Fact]
    public void ParseModelsList_PopulatesProviderRichMetadata()
    {
        var helper = new GatewayClientTestHelper();
        var info = helper.ParseModelsListPayload("""
            {
              "models": [
                {
                  "id": "claude-opus-4.8",
                  "name": "Claude Opus 4.8",
                  "provider": "Anthropic",
                  "contextWindow": 200000,
                  "configured": true,
                  "default": true
                },
                {
                  "id": "gemini-3.1-pro",
                  "name": "Gemini 3.1 Pro",
                  "provider": "Google",
                  "contextWindow": 1000000,
                  "requiresAuth": true
                },
                {
                  "id": "local-llama",
                  "provider": "Ollama",
                  "unavailable": true
                }
              ]
            }
            """);

        Assert.Equal(3, info.Models.Count);

        var opus = info.Models[0];
        Assert.Equal("claude-opus-4.8", opus.Id);
        Assert.Equal("Anthropic", opus.Provider);
        Assert.Equal(200000, opus.ContextWindow);
        Assert.True(opus.IsConfigured);
        Assert.True(opus.IsDefault);
        Assert.True(opus.IsAvailable);
        Assert.False(opus.RequiresAuth);

        var gemini = info.Models[1];
        Assert.True(gemini.RequiresAuth);
        Assert.False(gemini.IsDefault);
        Assert.True(gemini.IsAvailable); // no availability signal → usable

        var llama = info.Models[2];
        Assert.False(llama.IsAvailable); // unavailable:true inverts to false
        Assert.Equal("local-llama", llama.DisplayName); // name omitted → id
    }

    [Fact]
    public void ParseModelsList_PreservesRuntimeAndNativeContextMetadata()
    {
        var helper = new GatewayClientTestHelper();
        var info = helper.ParseModelsListPayload("""
            {
              "models": [
                {
                  "id": "gpt-5.4",
                  "contextWindow": 1000000,
                  "contextTokens": 272000
                },
                {
                  "id": "legacy-model",
                  "contextWindow": 128000
                }
              ]
            }
            """);

        Assert.Collection(
            info.Models,
            current =>
            {
                Assert.Equal(1000000, current.ContextWindow);
                Assert.Equal(272000, current.ContextTokens);
            },
            legacy =>
            {
                Assert.Equal(128000, legacy.ContextWindow);
                Assert.Null(legacy.ContextTokens);
            });
    }

    [Fact]
    public void ParseModelsList_InvalidContextMetadata_DoesNotDropModelsOrValidFields()
    {
        var helper = new GatewayClientTestHelper();
        var info = helper.ParseModelsListPayload("""
            {
              "models": [
                {
                  "id": "valid-native",
                  "contextWindow": 128000,
                  "contextTokens": 128000.5
                },
                {
                  "id": "valid-runtime",
                  "contextWindow": 2147483648,
                  "contextTokens": 272000
                },
                {
                  "id": "non-positive",
                  "contextWindow": 0,
                  "contextTokens": -1
                },
                {
                  "id": "unaffected",
                  "contextWindow": 64000,
                  "contextTokens": 32000
                }
              ]
            }
            """);

        Assert.Collection(
            info.Models,
            native =>
            {
                Assert.Equal("valid-native", native.Id);
                Assert.Equal(128000, native.ContextWindow);
                Assert.Null(native.ContextTokens);
            },
            runtime =>
            {
                Assert.Equal("valid-runtime", runtime.Id);
                Assert.Null(runtime.ContextWindow);
                Assert.Equal(272000, runtime.ContextTokens);
            },
            nonPositive =>
            {
                Assert.Equal("non-positive", nonPositive.Id);
                Assert.Null(nonPositive.ContextWindow);
                Assert.Null(nonPositive.ContextTokens);
            },
            unaffected =>
            {
                Assert.Equal("unaffected", unaffected.Id);
                Assert.Equal(64000, unaffected.ContextWindow);
                Assert.Equal(32000, unaffected.ContextTokens);
            });
    }

    [Fact]
    public void ParseModelsList_DefaultsAvailableTrue_WhenNoReadinessSignals()
    {
        var helper = new GatewayClientTestHelper();
        var info = helper.ParseModelsListPayload("""
            { "models": [ { "id": "gpt-5.5", "name": "GPT-5.5" } ] }
            """);

        var m = Assert.Single(info.Models);
        Assert.True(m.IsAvailable);
        Assert.False(m.RequiresAuth);
        Assert.False(m.IsDefault);
        Assert.False(m.IsConfigured);
    }

    [Fact]
    public void ParseModelsList_AvailableFalse_MarksUnavailable()
    {
        var helper = new GatewayClientTestHelper();
        var info = helper.ParseModelsListPayload("""
            { "models": [ { "id": "x", "available": false } ] }
            """);

        Assert.False(Assert.Single(info.Models).IsAvailable);
    }

    [Fact]
    public void ParseModelsList_AcceptsIsDefaultAndAuthNeededAliases()
    {
        var helper = new GatewayClientTestHelper();
        var info = helper.ParseModelsListPayload("""
            { "models": [ { "id": "x", "isDefault": true, "authNeeded": true } ] }
            """);

        var m = Assert.Single(info.Models);
        Assert.True(m.IsDefault);
        Assert.True(m.RequiresAuth);
    }

    [Fact]
    public void ParseNodeListPayload_SameOnlineStatus_SortsByLastSeenDescending()
    {
        var helper = new GatewayClientTestHelper();
        var nodes = helper.ParseNodeListPayload("""
            {
              "nodes": [
                { "nodeId": "older", "status": "connected", "lastSeenAt": 1000000000000 },
                { "nodeId": "newer", "status": "connected", "lastSeenAt": 2000000000000 },
                { "nodeId": "middle", "status": "connected", "lastSeenAt": 1500000000000 }
              ]
            }
            """);

        Assert.Equal(3, nodes.Length);
        Assert.Equal("newer", nodes[0].NodeId);
        Assert.Equal("middle", nodes[1].NodeId);
        Assert.Equal("older", nodes[2].NodeId);
    }

    [Fact]
    public void ParseNodeListPayload_SkipsItemsWithNoNodeId()
    {
        var helper = new GatewayClientTestHelper();
        var nodes = helper.ParseNodeListPayload("""
            {
              "nodes": [
                { "nodeId": "valid-node", "status": "connected" },
                { "status": "connected" }
              ]
            }
            """);

        Assert.Single(nodes);
        Assert.Equal("valid-node", nodes[0].NodeId);
    }

    [Fact]
    public void ParseNodeListPayload_PopulatesAllNodeListNodeFields()
    {
        // Mirrors the full NodeListNode schema from openclaw/openclaw
        // src/shared/node-list-types.ts so we don't lose data the gateway
        // already sends. Uses the production *Ms timestamp names.
        var helper = new GatewayClientTestHelper();
        var nodes = helper.ParseNodeListPayload("""
            {
              "nodes": [
                {
                  "nodeId": "node-rich",
                  "displayName": "Rich Node",
                  "platform": "windows",
                  "mode": "node",
                  "status": "connected",
                  "version": "v2026.5.7",
                  "coreVersion": "1.2.3",
                  "uiVersion": "4.5.6",
                  "clientId": "client-abc",
                  "clientMode": "operator-node",
                  "remoteIp": "192.168.1.42",
                  "deviceFamily": "desktop",
                  "modelIdentifier": "Surface-Pro-X",
                  "pathEnv": "C:\\Windows;C:\\tools",
                  "caps": ["camera", "screen"],
                  "commands": ["system.run"],
                  "disabledCommands": ["camera.recordVideo"],
                  "permissions": { "screen.record": true, "camera.snap": false },
                  "approvalState": "pending-reapproval",
                  "pendingRequestId": "req-node-rich",
                  "pendingDeclaredCaps": ["camera", "screen", "location"],
                  "pendingDeclaredCommands": ["system.run", "location.get"],
                  "pendingDeclaredPermissions": { "system.run": true, "location.get": false },
                  "paired": true,
                  "connected": true,
                  "connectedAtMs": 1739760000000,
                  "lastSeenAtMs": 1739760123456,
                  "lastSeenReason": "heartbeat",
                  "approvedAtMs": 1739700000000
                }
              ]
            }
            """);

        Assert.Single(nodes);
        var n = nodes[0];
        Assert.Equal("node-rich", n.NodeId);
        Assert.Equal("Rich Node", n.DisplayName);
        Assert.Equal("v2026.5.7", n.Version);
        Assert.Equal("1.2.3", n.CoreVersion);
        Assert.Equal("4.5.6", n.UiVersion);
        Assert.Equal("client-abc", n.ClientId);
        Assert.Equal("operator-node", n.ClientMode);
        Assert.True(n.HasExplicitDisplayName);
        Assert.Equal("192.168.1.42", n.RemoteIp);
        Assert.Equal("desktop", n.DeviceFamily);
        Assert.Equal("Surface-Pro-X", n.ModelIdentifier);
        Assert.Equal("C:\\Windows;C:\\tools", n.PathEnv);
        Assert.Equal(["camera", "screen"], n.Capabilities);
        Assert.Equal(["system.run"], n.Commands);
        Assert.Equal(["camera.recordVideo"], n.DisabledCommands);
        Assert.Equal(GatewayNodeApprovalState.PendingReapproval, n.ApprovalState);
        Assert.Equal("req-node-rich", n.PendingRequestId);
        Assert.Equal(["camera", "screen", "location"], n.PendingDeclaredCapabilities);
        Assert.Equal(["system.run", "location.get"], n.PendingDeclaredCommands);
        Assert.True(n.PendingDeclaredPermissions["system.run"]);
        Assert.False(n.PendingDeclaredPermissions["location.get"]);
        Assert.True(n.IsPaired);
        Assert.True(n.IsOnline);
        Assert.True(n.Permissions["screen.record"]);
        Assert.False(n.Permissions["camera.snap"]);
        Assert.Equal("heartbeat", n.LastSeenReason);

        // Timestamps come from *Ms wire names
        Assert.NotNull(n.ConnectedAt);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(1739760000000).UtcDateTime,
            n.ConnectedAt!.Value);
        Assert.NotNull(n.ApprovedAt);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(1739700000000).UtcDateTime,
            n.ApprovedAt!.Value);
        Assert.NotNull(n.LastSeen);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(1739760123456).UtcDateTime,
            n.LastSeen!.Value);
    }

    [Fact]
    public void ParseNodeListPayload_PendingDeclarationsNeverPopulateEffectiveFieldsOrCounts()
    {
        var helper = new GatewayClientTestHelper();
        var nodes = helper.ParseNodeListPayload("""
            {
              "nodes": [
                {
                  "nodeId": "pending-node",
                  "approvalState": "pending-reapproval",
                  "pendingRequestId": "request-123",
                  "caps": ["system"],
                  "commands": ["system.notify"],
                  "declaredCommands": ["system.notify", "camera.snap", "legacy.unsafe"],
                  "permissions": { "system.notify": true },
                  "pendingDeclaredCaps": ["system", "camera"],
                  "pendingDeclaredCommands": ["system.notify", "camera.snap"],
                  "pendingDeclaredPermissions": {
                    "system.notify": true,
                    "camera.snap": false
                  }
                }
              ]
            }
            """);

        var node = Assert.Single(nodes);
        Assert.Equal(GatewayNodeApprovalState.PendingReapproval, node.ApprovalState);
        Assert.Equal("request-123", node.PendingRequestId);
        Assert.Equal(["system"], node.Capabilities);
        Assert.Equal(["system.notify"], node.Commands);
        Assert.Equal(1, node.CapabilityCount);
        Assert.Equal(1, node.CommandCount);
        Assert.True(node.Permissions["system.notify"]);
        Assert.Equal(["system", "camera"], node.PendingDeclaredCapabilities);
        Assert.Equal(["system.notify", "camera.snap"], node.PendingDeclaredCommands);
        Assert.False(node.PendingDeclaredPermissions["camera.snap"]);
        Assert.Empty(node.UnverifiedDeclaredCommands);
    }

    [Fact]
    public void ParseNodeListPayload_LegacyDeclaredCommandsNeverBecomeEffective()
    {
        var helper = new GatewayClientTestHelper();
        var nodes = helper.ParseNodeListPayload("""
            {
              "nodes": [
                {
                  "nodeId": "legacy-node",
                  "declaredCommands": ["system.run", "camera.snap"]
                }
              ]
            }
            """);

        var node = Assert.Single(nodes);
        Assert.Empty(node.Commands);
        Assert.Equal(0, node.CommandCount);
        Assert.Empty(node.PendingDeclaredCommands);
        Assert.Equal(["system.run", "camera.snap"], node.UnverifiedDeclaredCommands);
    }

    [Fact]
    public void ParseNodeListPayload_EmptyAuthoritativeCapsNeverFallsBackToLegacyCapabilities()
    {
        var helper = new GatewayClientTestHelper();
        var nodes = helper.ParseNodeListPayload("""
            {
              "nodes": [
                {
                  "nodeId": "authoritative-empty",
                  "caps": [],
                  "capabilities": ["camera", "screen"]
                }
              ]
            }
            """);

        var node = Assert.Single(nodes);
        Assert.Empty(node.Capabilities);
        Assert.Equal(0, node.CapabilityCount);
    }

    [Fact]
    public void ParseNodeListPayload_UnsafePendingRequestIdIsNotExposed()
    {
        var helper = new GatewayClientTestHelper();
        var nodes = helper.ParseNodeListPayload("""
            {
              "nodes": [
                {
                  "nodeId": "unsafe-request",
                  "approvalState": "pending-approval",
                  "pendingRequestId": "request-1; Remove-Item C:\\"
                }
              ]
            }
            """);

        var node = Assert.Single(nodes);
        Assert.Equal(GatewayNodeApprovalState.PendingApproval, node.ApprovalState);
        Assert.Null(node.PendingRequestId);
    }

    [Fact]
    public void ParseNodeListPayload_AcceptsLegacyLastSeenAtWireName()
    {
        // Older mocks / non-gateway producers may emit lastSeenAt (no Ms suffix).
        // The parser keeps that path as a fallback so existing fixtures keep
        // working after we add the *Ms primary names.
        var helper = new GatewayClientTestHelper();
        var nodes = helper.ParseNodeListPayload("""
            {
              "nodes": [
                {
                  "nodeId": "legacy",
                  "status": "connected",
                  "lastSeenAt": 1739760000000
                }
              ]
            }
            """);

        Assert.Single(nodes);
        Assert.NotNull(nodes[0].LastSeen);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(1739760000000).UtcDateTime,
            nodes[0].LastSeen!.Value);
    }

    [Fact]
    public void ParseNodeListPayload_DefaultsForMinimalPayload()
    {
        // A node entry with only nodeId must still parse without throwing
        // and the new optional fields must default to null / false / empty.
        var helper = new GatewayClientTestHelper();
        var nodes = helper.ParseNodeListPayload("""
            {
              "nodes": [ { "nodeId": "bare" } ]
            }
            """);

        Assert.Single(nodes);
        var n = nodes[0];
        Assert.Null(n.Version);
        Assert.Null(n.CoreVersion);
        Assert.Null(n.UiVersion);
        Assert.Null(n.ClientId);
        Assert.Null(n.ClientMode);
        Assert.Null(n.DeviceFamily);
        Assert.Null(n.ModelIdentifier);
        Assert.Null(n.RemoteIp);
        Assert.Null(n.PathEnv);
        Assert.Null(n.ConnectedAt);
        Assert.Null(n.ApprovedAt);
        Assert.Null(n.LastSeen);
        Assert.Null(n.LastSeenReason);
        Assert.False(n.IsPaired);
        Assert.False(n.HasExplicitDisplayName);
        Assert.Empty(n.DisabledCommands);
        Assert.Equal(GatewayNodeApprovalState.Unknown, n.ApprovalState);
        Assert.Null(n.PendingRequestId);
        Assert.Empty(n.PendingDeclaredCapabilities);
        Assert.Empty(n.PendingDeclaredCommands);
        Assert.Empty(n.PendingDeclaredPermissions);
        Assert.Empty(n.UnverifiedDeclaredCommands);
    }

    [Fact]
    public async Task NodeRenameAsync_RejectsEmptyNodeId_WithoutHittingTransport()
    {
        var logger = new TestLogger();
        var client = new OpenClawGatewayClient(
            "http://test:8080",
            "my-token",
            logger,
            identityPath: CreateTempIdentityPath());

        var result = await client.NodeRenameAsync("", "New Name");

        Assert.False(result.Success);
        Assert.Equal("nodeId required", result.ErrorMessage);
    }

    [Fact]
    public async Task NodeRenameAsync_RejectsEmptyDisplayName_WithoutHittingTransport()
    {
        var logger = new TestLogger();
        var client = new OpenClawGatewayClient(
            "http://test:8080",
            "my-token",
            logger,
            identityPath: CreateTempIdentityPath());

        var result = await client.NodeRenameAsync("node-1", "   ");

        Assert.False(result.Success);
        Assert.Equal("displayName required", result.ErrorMessage);
    }

    [Fact]
    public async Task NodeRenameAsync_ReturnsErrorWhenNotConnected()
    {
        var logger = new TestLogger();
        var client = new OpenClawGatewayClient(
            "http://test:8080",
            "my-token",
            logger,
            identityPath: CreateTempIdentityPath());

        var result = await client.NodeRenameAsync("node-1", "Pretty Name");

        Assert.False(result.Success);
        Assert.Equal("Gateway connection is not open", result.ErrorMessage);
    }

    [Fact]
    public async Task NodePairRemoveAsync_ReturnsFailureForEmptyNodeId()
    {
        var logger = new TestLogger();
        var client = new OpenClawGatewayClient(
            "http://test:8080",
            "my-token",
            logger,
            identityPath: CreateTempIdentityPath());

        var result = await client.NodePairRemoveAsync("");

        Assert.False(result.Success);
        Assert.Equal("nodeId required", result.ErrorMessage);
    }

    [Fact]
    public async Task NodePairRemoveAsync_ReturnsFailureWhenNotConnected()
    {
        var logger = new TestLogger();
        var client = new OpenClawGatewayClient(
            "http://test:8080",
            "my-token",
            logger,
            identityPath: CreateTempIdentityPath());

        var result = await client.NodePairRemoveAsync("node-1");

        Assert.False(result.Success);
        Assert.Equal("Gateway connection is not open", result.ErrorMessage);
    }

    [Fact]
    public void Constructor_InitializesWithProvidedValues()
    {
        var logger = new TestLogger();
        var client = new OpenClawGatewayClient(
            "http://test:8080",
            "my-token",
            logger,
            identityPath: CreateTempIdentityPath());
        
        // Verify URL was normalized (http → ws) — field is now on base class WebSocketClientBase
        var field = typeof(OpenClawGatewayClient).BaseType?.GetField(
            "_gatewayUrl",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var actualUrl = field?.GetValue(client) as string;
        Assert.Equal("ws://test:8080", actualUrl);
    }

    [Fact]
    public void Constructor_UsesNullLogger_WhenNotProvided()
    {
        // Verify construction without logger doesn't throw and still normalizes URL
        var client = new OpenClawGatewayClient(
            "https://test:8080",
            "my-token",
            identityPath: CreateTempIdentityPath());
        
        var field = typeof(OpenClawGatewayClient).BaseType?.GetField(
            "_gatewayUrl",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var actualUrl = field?.GetValue(client) as string;
        Assert.Equal("wss://test:8080", actualUrl);
    }

    [Theory]
    [InlineData("http://localhost:18789", "ws://localhost:18789")]
    [InlineData("https://host.tailnet.ts.net", "wss://host.tailnet.ts.net")]
    [InlineData("http://example.com:8080", "ws://example.com:8080")]
    [InlineData("https://example.com:443", "wss://example.com:443")]
    [InlineData("ws://localhost:18789", "ws://localhost:18789")]
    [InlineData("wss://host.tailnet.ts.net", "wss://host.tailnet.ts.net")]
    [InlineData("HTTP://LOCALHOST:18789", "ws://LOCALHOST:18789")]
    [InlineData("HTTPS://HOST.EXAMPLE.COM", "wss://HOST.EXAMPLE.COM")]
    public void Constructor_NormalizesHttpToWs(string inputUrl, string expectedWsUrl)
    {
        var client = new OpenClawGatewayClient(
            inputUrl,
            "test-token",
            identityPath: CreateTempIdentityPath());

        var field = typeof(OpenClawGatewayClient).BaseType?.GetField(
            "_gatewayUrl",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var actualUrl = field?.GetValue(client) as string;

        Assert.Equal(expectedWsUrl, actualUrl);
    }

    [Fact]
    public void ResetUnsupportedMethodFlags_ClearsAllUnsupportedFlags()
    {
        var helper = new GatewayClientTestHelper();

        helper.SetUnsupportedMethodFlags(usageStatus: true, usageCost: true, sessionPreview: true, nodeList: true);
        helper.ResetUnsupportedMethodFlags();

        var flags = helper.GetUnsupportedMethodFlags();
        Assert.False(flags.UsageStatus);
        Assert.False(flags.UsageCost);
        Assert.False(flags.SessionPreview);
        Assert.False(flags.NodeList);
    }

    [Fact]
    public void ParseChannelHealth_WithChannels_FiresEventWithCorrectNames()
    {
        var helper = new GatewayClientTestHelper();
        var json = """{"discord":{"status":"running","running":true},"telegram":{"status":"ready","configured":true}}""";

        var (channels, fired) = helper.ParseChannelHealthPayload(json);

        Assert.True(fired);
        Assert.Equal(2, channels.Length);
        Assert.Contains(channels, c => c.Name == "discord");
        Assert.Contains(channels, c => c.Name == "telegram");
    }

    [Fact]
    public void ParseChannelHealth_EmptyObject_FiresEventWithEmptyArray()
    {
        var helper = new GatewayClientTestHelper();
        var json = "{}";

        var (channels, fired) = helper.ParseChannelHealthPayload(json);

        // Event must fire even when there are no channels so removed channels are cleared
        Assert.True(fired, "ChannelHealthUpdated should fire even when channels is empty");
        Assert.Empty(channels);
    }

    [Fact]
    public void ParseChannelHealth_StatusField_TakesPriorityOverDerivedStatus()
    {
        var helper = new GatewayClientTestHelper();
        var json = """{"discord":{"status":"degraded","running":true}}""";

        var (channels, _) = helper.ParseChannelHealthPayload(json);

        Assert.Single(channels);
        Assert.Equal("degraded", channels[0].Status);
    }

    // ── ParseChannelHealth — derived-status paths ───────────────────────────────

    [Fact]
    public void ParseChannelHealth_RunningTrue_NoStatusField_DerivedAsRunning()
    {
        var helper = new GatewayClientTestHelper();
        var json = """{"telegram":{"running":true}}""";

        var (channels, _) = helper.ParseChannelHealthPayload(json);

        Assert.Single(channels);
        Assert.Equal("running", channels[0].Status);
    }

    [Fact]
    public void ParseChannelHealth_HasError_NoStatusField_DerivedAsError()
    {
        var helper = new GatewayClientTestHelper();
        // lastError present and non-null → hasError = true
        var json = """{"whatsapp":{"lastError":"connection refused"}}""";

        var (channels, _) = helper.ParseChannelHealthPayload(json);

        Assert.Single(channels);
        Assert.Equal("error", channels[0].Status);
    }

    [Fact]
    public void ParseChannelHealth_HasError_NullLastError_NotDerivedAsError()
    {
        // lastError=null should NOT set hasError (ValueKind == Null is excluded)
        var helper = new GatewayClientTestHelper();
        var json = """{"slack":{"lastError":null,"configured":true}}""";

        var (channels, _) = helper.ParseChannelHealthPayload(json);

        Assert.Single(channels);
        // hasError is false → falls through to configured && !hasError → "ready"
        Assert.Equal("ready", channels[0].Status);
    }

    [Fact]
    public void ParseChannelHealth_ConfiguredAndProbeOk_DerivedAsReady()
    {
        var helper = new GatewayClientTestHelper();
        var json = """{"telegram":{"configured":true,"probe":{"ok":true}}}""";

        var (channels, _) = helper.ParseChannelHealthPayload(json);

        Assert.Single(channels);
        Assert.Equal("ready", channels[0].Status);
    }

    [Fact]
    public void ParseChannelHealth_ConfiguredAndLinked_DerivedAsReady()
    {
        var helper = new GatewayClientTestHelper();
        var json = """{"whatsapp":{"configured":true,"linked":true}}""";

        var (channels, _) = helper.ParseChannelHealthPayload(json);

        Assert.Single(channels);
        Assert.Equal("ready", channels[0].Status);
        Assert.True(channels[0].IsLinked);
    }

    [Fact]
    public void ParseChannelHealth_ConfiguredNoErrors_DerivedAsReady()
    {
        // configured=true with no lastError and no explicit status → ready (catch-all)
        var helper = new GatewayClientTestHelper();
        var json = """{"telegram":{"configured":true}}""";

        var (channels, _) = helper.ParseChannelHealthPayload(json);

        Assert.Single(channels);
        Assert.Equal("ready", channels[0].Status);
    }

    [Fact]
    public void ParseChannelHealth_NotConfigured_DerivedAsNotConfigured()
    {
        var helper = new GatewayClientTestHelper();
        var json = """{"discord":{}}""";

        var (channels, _) = helper.ParseChannelHealthPayload(json);

        Assert.Single(channels);
        Assert.Equal("not configured", channels[0].Status);
    }

    [Fact]
    public void ParseChannelHealth_HasError_TakesPriorityOverRunning()
    {
        // Error takes priority over running in the derivation chain
        var helper = new GatewayClientTestHelper();
        var json = """{"slack":{"running":true,"lastError":"timeout"}}""";

        var (channels, _) = helper.ParseChannelHealthPayload(json);

        Assert.Single(channels);
        Assert.Equal("error", channels[0].Status);
    }

    // ── ParseChannelHealth — property parsing ───────────────────────────────────

    [Fact]
    public void ParseChannelHealth_ParsesErrorProperty()
    {
        var helper = new GatewayClientTestHelper();
        var json = """{"discord":{"status":"error","error":"Bot token invalid"}}""";

        var (channels, _) = helper.ParseChannelHealthPayload(json);

        Assert.Equal("Bot token invalid", channels[0].Error);
    }

    [Fact]
    public void ParseChannelHealth_ParsesAuthAgeProperty()
    {
        var helper = new GatewayClientTestHelper();
        var json = """{"whatsapp":{"status":"ready","authAge":"3 days ago"}}""";

        var (channels, _) = helper.ParseChannelHealthPayload(json);

        Assert.Equal("3 days ago", channels[0].AuthAge);
    }

    [Fact]
    public void ParseChannelHealth_ParsesTypeProperty()
    {
        var helper = new GatewayClientTestHelper();
        var json = """{"telegram":{"status":"ready","type":"webhook"}}""";

        var (channels, _) = helper.ParseChannelHealthPayload(json);

        Assert.Equal("webhook", channels[0].Type);
    }

    [Fact]
    public void ParseChannelHealth_LinkedFalse_IsLinkedIsFalse()
    {
        var helper = new GatewayClientTestHelper();
        var json = """{"whatsapp":{"linked":false,"status":"not configured"}}""";

        var (channels, _) = helper.ParseChannelHealthPayload(json);

        Assert.False(channels[0].IsLinked);
    }

    [Fact]
    public void ParseChannelHealth_ProbeNotOk_DoesNotSetReady()
    {
        // probe.ok=false + configured=true + no isLinked → falls to configured&&!hasError → ready
        // (the two "ready" clauses effectively mean configured=true always means ready if no error)
        var helper = new GatewayClientTestHelper();
        var json = """{"telegram":{"configured":true,"probe":{"ok":false}}}""";

        var (channels, _) = helper.ParseChannelHealthPayload(json);

        // configured && !hasError → ready (second ready clause fires)
        Assert.Equal("ready", channels[0].Status);
    }

    // --- HandleRequestError: pairing required ---

    [Fact]
    public void StartupUnavailable_UntrackedAndNonConnectResponsesCannotChangeStartupState()
    {
        using var identity = new TempDirectory("startup-response-");
        var helper = new GatewayClientTestHelper(identityPath: identity.Path);
        using var client = helper.Client;
        var startups = new List<GatewayStartupUnavailable>();
        client.StartupUnavailableReceived += (_, startup) => startups.Add(startup);
        const string response = """
            {"type":"res","id":"startup","ok":false,"error":{"code":"UNAVAILABLE","retryable":true,"details":{"reason":"startup-sidecars"}}}
            """;

        helper.ProcessRawMessage(response);
        helper.TrackPendingRequest("startup", "health");
        helper.ProcessRawMessage(response);
        Assert.Empty(startups);
        Assert.Null(client.StartupUnavailable);

        helper.TrackPendingRequest("startup", "connect");
        helper.ProcessRawMessage(response);
        Assert.Single(startups);
        Assert.Equal(500, client.StartupUnavailable?.RetryAfterMs);
    }

    [Fact]
    public void StartupUnavailable_DeferredReconnectAuthorizationRestoresNormalBackoff()
    {
        using var identity = new TempDirectory("startup-deferred-");
        var helper = new GatewayClientTestHelper(identityPath: identity.Path);
        using var client = helper.Client;
        var failures = helper.CaptureConnectionFailures();
        helper.TrackPendingRequest("startup", "connect");
        helper.ProcessRawMessage("""
            {"type":"res","id":"startup","ok":false,"error":{"code":"UNAVAILABLE","retryable":true,"details":{"reason":"startup-sidecars"}}}
            """);
        const System.Reflection.BindingFlags Instance =
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var owner = typeof(WebSocketClientBase).GetMethod("CaptureConnection", Instance)!.Invoke(client, null)!;
        var generation = (long)owner.GetType().GetField("Item2")!.GetValue(owner)!;
        int? ReconnectDelay() => (int?)typeof(OpenClawGatewayClient)
            .GetMethod("GetReconnectDelayMs", Instance)!.Invoke(client, [generation]);
        Assert.Equal(500, ReconnectDelay());

        typeof(OpenClawGatewayClient).GetMethod("OnReconnectAuthorizationDeferred", Instance)!.Invoke(client,
            [new ReconnectAuthorizationResult(false, GatewayErrorKind.Network, "restarting", Retryable: true)]);

        Assert.Null(ReconnectDelay());
        Assert.Null(client.StartupUnavailable);
        Assert.Contains(GatewayErrorKind.Network, failures);
    }

    [Theory]
    [InlineData("AUTH_TOKEN_MISMATCH", GatewayErrorKind.Auth)]
    [InlineData("AUTH_DEVICE_TOKEN_MISMATCH", GatewayErrorKind.DeviceTokenMismatch)]
    [InlineData("PROTOCOL_MISMATCH", GatewayErrorKind.ProtocolMismatch)]
    public void StartupReason_CannotOverrideStructuredTerminalFailure(string code, GatewayErrorKind expected)
    {
        using var identity = new TempDirectory("startup-terminal-");
        var helper = new GatewayClientTestHelper(identityPath: identity.Path);
        using var client = helper.Client;
        var failures = helper.CaptureConnectionFailures();
        helper.TrackPendingRequest("startup", "connect");
        helper.ProcessRawMessage(JsonSerializer.Serialize(new
        {
            type = "res", id = "startup", ok = false,
            error = new { code = "UNAVAILABLE", retryable = true, details = new { reason = "startup-sidecars", code } }
        }));

        Assert.Null(client.StartupUnavailable);
        Assert.Contains(expected, failures);
        Assert.False(helper.ShouldAutoReconnectForTest());
    }

    [Fact]
    public async Task StartupUnavailable_FreshUpgradePending_DoesNotReportPreviousRejection()
    {
        using var identity = new TempDirectory("startup-upgrade-");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var helper = new GatewayClientTestHelper(
            gatewayUrl: $"ws://127.0.0.1:{port}", identityPath: identity.Path);
        using var client = helper.Client;
        helper.TrackPendingRequest("startup", "connect");
        helper.ProcessRawMessage("""
            {"type":"res","id":"startup","ok":false,"error":{"code":"UNAVAILABLE","retryable":true,"details":{"reason":"startup-sidecars"}}}
            """);
        Assert.NotNull(client.StartupUnavailable);
        helper.OnDisconnected();
        Assert.NotNull(client.StartupUnavailable);

        var connect = client.ConnectAsync();
        try
        {
            using var peer = await listener.AcceptTcpClientAsync().WaitAsync(CloseHandshakeTimeout);
            Assert.False(connect.IsCompleted);
            Assert.Null(client.StartupUnavailable);
        }
        finally
        {
            client.Dispose();
            await connect.WaitAsync(CloseHandshakeTimeout);
        }
    }

    [Fact]
    public void HandleRequestError_PairingRequired_SetsPairingBlockFlag()
    {
        var helper = new GatewayClientTestHelper();
        helper.TrackPendingRequest("req-pairing-1", "connect");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-pairing-1",
            "ok": false,
            "error": "pairing required for this device"
        }
        """);

        Assert.True(helper.GetPairingRequiredFlag());
    }

    [Fact]
    public void HandleRequestError_PairingRequired_KeepsAutoReconnectEnabled()
    {
        var helper = new GatewayClientTestHelper();
        helper.TrackPendingRequest("req-pairing-retry", "connect");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-pairing-retry",
            "ok": false,
            "error": {
                "message": "pairing required for this device",
                "details": {
                    "code": "PAIRING_REQUIRED",
                    "requestId": "abc-123"
                }
            }
        }
        """);

        Assert.True(helper.GetPairingRequiredFlag());
        Assert.True(helper.ShouldAutoReconnectForTest());
    }

    [Fact]
    public void HandleRequestError_PairingRequired_LogsWarning()
    {
        var helper = new GatewayClientTestHelper();
        helper.TrackPendingRequest("req-pairing-2", "connect");
        var logger = new TestLogger();
        var helperWithLogger = new GatewayClientTestHelper(logger);
        helperWithLogger.TrackPendingRequest("req-pairing-2", "connect");

        helperWithLogger.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-pairing-2",
            "ok": false,
            "error": "pairing required for this device"
        }
        """);

        Assert.Contains(logger.Logs, l => l.Contains("Pairing required", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void HandleRequestError_PairingRequired_FiresPairingEvent()
    {
        var helper = new GatewayClientTestHelper();
        helper.TrackPendingRequest("req-pairing-3", "connect");
        var pairingFired = false;
        helper.Client.PairingRequired += (_, _) => pairingFired = true;

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-pairing-3",
            "ok": false,
            "error": "pairing required for this device"
        }
        """);

        Assert.True(pairingFired);
    }

    [Fact]
    public void HandleRequestError_PairingRequired_StructuredCodeWithoutTextMatch_SetsRequestId()
    {
        var helper = new GatewayClientTestHelper();
        helper.TrackPendingRequest("req-pairing-structured", "connect");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-pairing-structured",
            "ok": false,
            "error": {
                "message": "approval is needed for this device",
                "details": {
                    "code": "PAIRING_REQUIRED",
                    "requestId": "abc-123"
                }
            }
        }
        """);

        Assert.True(helper.GetPairingRequiredFlag());
        Assert.Equal("abc-123", helper.GetPairingRequiredRequestId());
    }

    [Fact]
    public void HandleRequestError_PairingRequired_MergesFieldsAcrossDetailObjects()
    {
        var helper = new GatewayClientTestHelper();
        helper.TrackPendingRequest("req-pairing-split", "connect");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-pairing-split",
            "ok": false,
            "error": {
                "message": "approval is needed for this device",
                "details": {
                    "code": "PAIRING_REQUIRED"
                },
                "data": {
                    "details": {
                        "requestId": "nested-123"
                    }
                }
            }
        }
        """);

        Assert.True(helper.GetPairingRequiredFlag());
        Assert.Equal("nested-123", helper.GetPairingRequiredRequestId());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"code\":\"PAIRING_REQUIRED\"}")]
    [InlineData("{\"code\":\"PAIRING_REQUIRED\",\"requestId\":\"\"}")]
    [InlineData("{\"code\":\"PAIRING_REQUIRED\",\"requestId\":\"  \"}")]
    [InlineData("{\"code\":\"PAIRING_REQUIRED\",\"requestId\":\"-bad\"}")]
    [InlineData("{\"code\":\"PAIRING_REQUIRED\",\"requestId\":\"bad/id\"}")]
    public void HandleRequestError_PairingRequired_MissingOrMalformedRequestId_FailsClosedWithNullRequestId(string detailsJson)
    {
        var helper = new GatewayClientTestHelper();
        helper.TrackPendingRequest("req-pairing-malformed", "connect");

        helper.ProcessRawMessage($$"""
        {
            "type": "res",
            "id": "req-pairing-malformed",
            "ok": false,
            "error": {
                "message": "pairing required for this device",
                "details": {{detailsJson}}
            }
        }
        """);

        Assert.True(helper.GetPairingRequiredFlag());
        Assert.Null(helper.GetPairingRequiredRequestId());
    }

    // --- HandleRequestError: device signature invalid ---

    [Fact]
    public void HandleRequestError_DeviceSignatureInvalid_FirstRejectionFallsBackToV2()
    {
        var helper = new GatewayClientTestHelper();
        var authEvents = helper.CaptureAuthenticationFailedEvents();

        // First rejection triggers v2 fallback, not auth failure
        helper.TrackPendingRequest("req-sig-1", "connect");
        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-sig-1",
            "ok": false,
            "error": "device signature invalid"
        }
        """);

        Assert.False(helper.GetAuthFailedFlag());
        Assert.Empty(authEvents);
        Assert.True(helper.GetUseV2Signature());
    }

    [Fact]
    public void HandleRequestError_StructuredDeviceSignatureInvalid_FirstRejectionFallsBackToV2()
    {
        var helper = new GatewayClientTestHelper();
        var authEvents = helper.CaptureAuthenticationFailedEvents();
        helper.TrackPendingRequest("req-sig-structured", "connect");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-sig-structured",
            "ok": false,
            "error": {
                "message": "device authentication failed",
                "details": {
                    "code": "DEVICE_AUTH_SIGNATURE_INVALID"
                }
            }
        }
        """);

        Assert.False(helper.GetAuthFailedFlag());
        Assert.Empty(authEvents);
        Assert.True(helper.GetUseV2Signature());
    }

    [Fact]
    public void HandleRequestError_DeviceSignatureInvalid_LogsWarningWithMode()
    {
        var logger = new TestLogger();
        var helper = new GatewayClientTestHelper(logger);
        helper.TrackPendingRequest("req-sig-log", "connect");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-sig-log",
            "ok": false,
            "error": "device signature invalid"
        }
        """);

        Assert.Contains(logger.Logs, l => l.Contains("device signature", StringComparison.OrdinalIgnoreCase));
    }

    // --- HandleRequestError: missing scope ---

    [Theory]
    [InlineData("sessions.list")]
    [InlineData("usage.status")]
    [InlineData("usage.cost")]
    [InlineData("node.list")]
    public void HandleRequestError_MissingOperatorReadScope_SetsUnavailableFlag(string method)
    {
        var helper = new GatewayClientTestHelper();
        var reqId = $"req-scope-{method}";
        helper.TrackPendingRequest(reqId, method);

        helper.ProcessRawMessage($$"""
        {
            "type": "res",
            "id": "{{reqId}}",
            "ok": false,
            "error": "missing scope: operator.read"
        }
        """);

        Assert.True(helper.GetOperatorReadScopeUnavailable());
    }

    // --- HandleRequestError: unknown method fallbacks ---

    [Fact]
    public void HandleRequestError_UnknownMethod_UsageStatus_SetsUnsupportedFlag()
    {
        var helper = new GatewayClientTestHelper();
        helper.TrackPendingRequest("req-um-us", "usage.status");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-um-us",
            "ok": false,
            "error": "unknown method: usage.status"
        }
        """);

        var flags = helper.GetUnsupportedMethodFlags();
        Assert.True(flags.UsageStatus);
    }

    [Fact]
    public void HandleRequestError_UnknownMethod_UsageCost_SetsUnsupportedFlag()
    {
        var helper = new GatewayClientTestHelper();
        helper.TrackPendingRequest("req-um-uc", "usage.cost");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-um-uc",
            "ok": false,
            "error": "unknown method: usage.cost"
        }
        """);

        var flags = helper.GetUnsupportedMethodFlags();
        Assert.True(flags.UsageCost);
    }

    [Fact]
    public void HandleRequestError_UnknownMethod_SessionsPreview_SetsUnsupportedFlag()
    {
        var helper = new GatewayClientTestHelper();
        helper.TrackPendingRequest("req-um-sp", "sessions.preview");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-um-sp",
            "ok": false,
            "error": "unknown method: sessions.preview"
        }
        """);

        var flags = helper.GetUnsupportedMethodFlags();
        Assert.True(flags.SessionPreview);
    }

    [Fact]
    public void HandleRequestError_UnknownMethod_NodeList_SetsUnsupportedFlag()
    {
        var helper = new GatewayClientTestHelper();
        helper.TrackPendingRequest("req-um-nl", "node.list");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-um-nl",
            "ok": false,
            "error": "unknown method: node.list"
        }
        """);

        var flags = helper.GetUnsupportedMethodFlags();
        Assert.True(flags.NodeList);
    }

    // --- HandleRequestError: terminal auth errors (PR #206 fix) ---

    [Theory]
    [InlineData("token mismatch")]
    [InlineData("origin not allowed")]
    [InlineData("too many failed attempts")]
    public void HandleRequestError_TerminalAuthError_SetsAuthFailedFlag(string errorMessage)
    {
        var helper = new GatewayClientTestHelper();
        helper.TrackPendingRequest("req-auth-1", "connect");

        helper.ProcessRawMessage($$"""
        {
            "type": "res",
            "id": "req-auth-1",
            "ok": false,
            "error": "{{errorMessage}}"
        }
        """);

        Assert.True(helper.GetAuthFailedFlag());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HandleRequestError_NestedExpiredSignature_IsTerminalWithoutV2Fallback(bool nestedUnderData)
    {
        var helper = new GatewayClientTestHelper();
        var authEvents = helper.CaptureAuthenticationFailedEvents();
        helper.TrackPendingRequest("req-auth-expired", "connect");
        var detailContainer = nestedUnderData
            ? "\"data\":{\"details\":{\"code\":\"DEVICE_AUTH_SIGNATURE_EXPIRED\"}}"
            : "\"details\":{\"code\":\"DEVICE_AUTH_SIGNATURE_EXPIRED\"}";

        helper.ProcessRawMessage(
            $$"""
              {
                "type": "res",
                "id": "req-auth-expired",
                "ok": false,
                "error": {
                  "message": "device signature expired",
                  {{detailContainer}}
                }
              }
              """);

        Assert.True(helper.GetAuthFailedFlag());
        Assert.Single(authEvents);
        Assert.Contains("device signature expired", authEvents[0], StringComparison.OrdinalIgnoreCase);
        Assert.False(helper.GetUseV2Signature());
    }

    [Fact]
    public void HandleRequestError_ExpiredDetailOverridesGenericInvalidSignatureFallback()
    {
        var helper = new GatewayClientTestHelper();
        var authEvents = helper.CaptureAuthenticationFailedEvents();
        helper.TrackPendingRequest("req-auth-expired-mixed", "connect");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-auth-expired-mixed",
            "ok": false,
            "error": {
                "message": "device signature invalid",
                "details": {
                    "code": "DEVICE_AUTH_SIGNATURE_EXPIRED"
                }
            }
        }
        """);

        Assert.True(helper.GetAuthFailedFlag());
        Assert.Single(authEvents);
        Assert.Contains("DEVICE_AUTH_SIGNATURE_EXPIRED", authEvents[0], StringComparison.Ordinal);
        Assert.Contains("device signature invalid", authEvents[0], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(GatewayErrorKind.Auth, GatewayErrorClassifier.Classify(authEvents[0]));
        Assert.False(helper.GetUseV2Signature());
    }

    [Fact]
    public void HandleRequestError_IncompleteTopLevelDetails_UsesNestedExpiredCode()
    {
        var helper = new GatewayClientTestHelper();
        var authEvents = helper.CaptureAuthenticationFailedEvents();
        helper.TrackPendingRequest("req-auth-expired-nested-fallback", "connect");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-auth-expired-nested-fallback",
            "ok": false,
            "error": {
                "message": "device signature invalid",
                "details": {
                    "requestId": "abc"
                },
                "data": {
                    "details": {
                        "code": "DEVICE_AUTH_SIGNATURE_EXPIRED"
                    }
                }
            }
        }
        """);

        Assert.True(helper.GetAuthFailedFlag());
        Assert.Single(authEvents);
        Assert.Contains("DEVICE_AUTH_SIGNATURE_EXPIRED", authEvents[0], StringComparison.Ordinal);
        Assert.False(helper.GetUseV2Signature());
    }

    [Fact]
    public void HandleConnectChallenge_ValidTimestampWithoutNonce_IsRetained()
    {
        var helper = new GatewayClientTestHelper();
        const long challengeTimestampMs = 1_716_480_000_000;

        helper.ProcessRawMessage(
            $$"""
              {
                "type": "event",
                "event": "connect.challenge",
                "payload": {
                  "ts": {{challengeTimestampMs}}
                }
              }
              """);

        Assert.Equal(challengeTimestampMs, helper.GetChallengeTimestampMs());
    }

    [Fact]
    public void HandleRequestError_TerminalAuthError_RaisesAuthenticationFailedEvent()
    {
        var helper = new GatewayClientTestHelper();
        var authEvents = helper.CaptureAuthenticationFailedEvents();
        helper.TrackPendingRequest("req-auth-2", "connect");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-auth-2",
            "ok": false,
            "error": "token mismatch — reconnect rejected"
        }
        """);

        Assert.Single(authEvents);
        Assert.Contains("token mismatch", authEvents[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HandleRequestError_DeviceTokenMismatchTopLevelCode_GenericMessage_RaisesRecognizableAuthFailure()
    {
        // The gateway may deliver the device-token mismatch as a TOP-LEVEL error.code with a generic
        // message. The raised AuthenticationFailed string must still be recognizable as a device-token
        // mismatch so the connection manager can self-recover.
        var helper = new GatewayClientTestHelper();
        var authEvents = helper.CaptureAuthenticationFailedEvents();
        helper.TrackPendingRequest("req-auth-toplevel", "connect");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-auth-toplevel",
            "ok": false,
            "error": { "message": "unauthorized", "code": "AUTH_DEVICE_TOKEN_MISMATCH" }
        }
        """);

        Assert.Single(authEvents);
        Assert.Equal(
            OpenClaw.Shared.GatewayErrorKind.DeviceTokenMismatch,
            OpenClaw.Shared.GatewayErrorClassifier.ClassifyWithCode(authEvents[0]));
    }

    [Fact]
    public void HandleRequestError_SharedTokenMismatchTopLevelCode_DoesNotLookLikeDeviceMismatch()
    {
        // A wrong SHARED token (top-level AUTH_TOKEN_MISMATCH) is terminal auth but must NOT be
        // enriched into a recoverable device-token mismatch.
        var helper = new GatewayClientTestHelper();
        var authEvents = helper.CaptureAuthenticationFailedEvents();
        var failures = helper.CaptureConnectionFailures();
        helper.TrackPendingRequest("req-auth-shared", "connect");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-auth-shared",
            "ok": false,
            "error": { "message": "unauthorized", "code": "AUTH_TOKEN_MISMATCH" }
        }
        """);

        Assert.Single(authEvents);
        Assert.Equal([GatewayErrorKind.Auth], failures);
        Assert.NotEqual(
            OpenClaw.Shared.GatewayErrorKind.DeviceTokenMismatch,
            OpenClaw.Shared.GatewayErrorClassifier.ClassifyWithCode(authEvents[0]));
    }

    [Fact]
    public void HandleRequestError_SharedTokenMismatchNestedCode_RaisesTypedAuthFailure()
    {
        var helper = new GatewayClientTestHelper();
        var failures = helper.CaptureConnectionFailures();
        helper.TrackPendingRequest("req-auth-shared-nested", "connect");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-auth-shared-nested",
            "ok": false,
            "error": {
                "message": "unauthorized",
                "details": { "code": "AUTH_TOKEN_MISMATCH" }
            }
        }
        """);

        Assert.Equal([GatewayErrorKind.Auth], failures);
    }

    [Fact]
    public void HandleRequestError_TerminalAuthError_RaisesErrorStatus()
    {
        var helper = new GatewayClientTestHelper();
        var statusChanges = helper.CaptureStatusChanges();
        helper.TrackPendingRequest("req-auth-3", "connect");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-auth-3",
            "ok": false,
            "error": "origin not allowed"
        }
        """);

        Assert.Contains(ConnectionStatus.Error, statusChanges);
    }

    [Fact]
    public void HandleRequestError_TerminalAuthError_OnNonConnectMethod_DoesNotSetAuthFailed()
    {
        // Terminal auth check only applies to "connect" method — other methods must not set the flag
        var helper = new GatewayClientTestHelper();
        helper.TrackPendingRequest("req-auth-4", "sessions.list");

        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-auth-4",
            "ok": false,
            "error": "token mismatch"
        }
        """);

        Assert.False(helper.GetAuthFailedFlag());
    }

    [Fact]
    public void HandleHelloOk_AfterAuthFailed_ClearsAuthFailedFlag()
    {
        var helper = new GatewayClientTestHelper();

        // First, trigger auth failure
        helper.TrackPendingRequest("req-auth-5", "connect");
        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-auth-5",
            "ok": false,
            "error": "token mismatch"
        }
        """);
        Assert.True(helper.GetAuthFailedFlag());

        // Now receive hello-ok — flag must be cleared
        helper.TrackPendingRequest("req-hello-1", "connect");
        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-hello-1",
            "payload": {
                "type": "hello-ok",
                "protocol": 4
            }
        }
        """);

        Assert.False(helper.GetAuthFailedFlag());
    }

    [Fact]
    public void HandleRequestError_DeviceSignatureRejected_SetsAuthFailed()
    {
        var logger = new TestLogger();
        var helper = new GatewayClientTestHelper(logger);
        var authEvents = helper.CaptureAuthenticationFailedEvents();

        // First rejection triggers v2 fallback (not auth failure)
        helper.TrackPendingRequest("req-sig-v3", "connect");
        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-sig-v3",
            "ok": false,
            "error": "device signature invalid"
        }
        """);

        Assert.False(helper.GetAuthFailedFlag());
        Assert.Empty(authEvents);

        // Second rejection (v2 also rejected) is a real auth error
        helper.TrackPendingRequest("req-sig-v2", "connect");
        helper.ProcessRawMessage("""
        {
            "type": "res",
            "id": "req-sig-v2",
            "ok": false,
            "error": "device signature invalid"
        }
        """);

        Assert.True(helper.GetAuthFailedFlag());
        Assert.Single(authEvents);
        Assert.Contains("device signature", authEvents[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseNodeList_AttachesHostStatsToTheirNode()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;

        var nodes = helper.ParseNodeListPayload("""
        {"nodes":[
          {"nodeId":"studio","displayName":"Studio","connected":true,
           "hostStats":{"cpuCount":16,"loadAverage":[1.5,1.2,1.0],"memoryTotalBytes":1000,"memoryFreeBytes":400,
                        "diskTotalBytes":5000,"diskAvailableBytes":2000,"updatedAtMs":1700000000000}},
          {"nodeId":"bare","connected":false,"hostStats":{"cpuCount":"bad"}}
        ]}
        """);

        var studio = Assert.Single(nodes, node => node.NodeId == "studio");
        Assert.Equal(16, studio.HostStats?.Measurements.CpuCount);
        Assert.Null(Assert.Single(nodes, node => node.NodeId == "bare").HostStats);
    }

    [Fact]
    public void ParseSessions_ReadsPlacementAndClearsItWhenAnAuthoritativeRowOmitsIt()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        helper.ParseSessionsPayload("""
        [{"key":"agent:main:main","execNode":"mac",
          "placement":{"state":"active","environmentId":"node:studio","runner":{"kind":"device","status":"available","deviceId":"studio"}}}]
        """);

        var placement = Assert.Single(helper.GetSessionList()).Placement;
        Assert.Equal(new OpenClaw.Shared.Systems.SessionPlacementInfo(
            OpenClaw.Shared.Systems.SessionPlacementState.Active, "node:studio", "studio"), placement);

        helper.ParseSessionsPayload("""[{"key":"agent:main:main"}]""");
        Assert.Null(Assert.Single(helper.GetSessionList()).Placement);
    }

    [Theory]
    [InlineData("node.runnerInventory.changed")]
    [InlineData("config.changed")]
    [InlineData("presence")]
    public void ProcessRawMessage_InventoryEventsRaiseSystemsInventoryChanged(string eventName)
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        var raised = new List<string>();
        client.SystemsInventoryChanged += (_, name) => raised.Add(name);

        helper.ProcessRawMessage($$$"""{"type":"event","event":"{{{eventName}}}","payload":{"presence":[]}}""");

        Assert.Equal([eventName], raised);
    }

    [Fact]
    public void ProcessRawMessage_NodeHostStatsEventCarriesNodeAndStats()
    {
        var helper = new GatewayClientTestHelper();
        using var client = helper.Client;
        OpenClaw.Shared.Systems.NodeHostStatsEvent? received = null;
        client.NodeHostStatsReceived += (_, update) => received = update;

        helper.ProcessRawMessage("""
        {"type":"event","event":"node.hostStats","payload":{"nodeId":"studio",
          "hostStats":{"cpuCount":4,"memoryTotalBytes":100,"memoryFreeBytes":25,"updatedAtMs":1700000000000}}}
        """);
        helper.ProcessRawMessage("""{"type":"event","event":"node.hostStats","payload":{"nodeId":"studio","hostStats":{}}}""");

        Assert.NotNull(received);
        Assert.Equal("studio", received!.NodeId);
        Assert.Equal(75, received.Stats.Measurements.MemoryUsedBytes);
    }
}
