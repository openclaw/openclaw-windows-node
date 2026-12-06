using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenClaw.Shared;
using Xunit;

namespace OpenClaw.Shared.Tests;

public class SystemAgentChatTests
{
    [Fact]
    public void Requests_SerializeOnlyTheGatewayInputCombinations()
    {
        Assert.Equal("""{"sessionId":"s"}""", Params(SystemAgentChatRequest.Welcome("s")));
        Assert.Equal("""{"sessionId":"s","reset":true}""", Params(SystemAgentChatRequest.Welcome("s", reset: true)));
        Assert.Equal(
            """{"sessionId":"s","message":"hi","context":{"page":"settings/models"}}""",
            Params(SystemAgentChatRequest.ForMessage("s", "hi", "settings/models")));
        Assert.Equal(
            """{"sessionId":"s","wizardAnswer":{"stepId":"k","value":null}}""",
            Params(SystemAgentChatRequest.ForWizardAnswer("s", "k", null)));
        Assert.Equal(
            """{"sessionId":"s","wizardAnswer":{"stepId":"k","value":["a","b"]}}""",
            Params(SystemAgentChatRequest.ForWizardAnswer("s", "k", new JsonArray("a", "b"))));
        Assert.Equal(
            """{"sessionId":"s","wizardAnswer":{"stepId":"k"}}""",
            Params(SystemAgentChatRequest.ForWizardContinue("s", "k")));
        Assert.Equal(
            """{"sessionId":"s","wizardCancel":{"stepId":"k"}}""",
            Params(SystemAgentChatRequest.ForWizardCancel("s", "k")));
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("")]
    [InlineData("a.b")]
    public void ForMessage_RejectsPageContextOutsideGatewayPattern(string page)
    {
        Assert.Throws<ArgumentException>(() => SystemAgentChatRequest.ForMessage("s", "hi", page));
    }

    [Theory]
    [InlineData("""{"sessionId":"s"}""")]
    [InlineData("""{"reply":"r"}""")]
    [InlineData("""{"sessionId":"s","reply":""}""")]
    [InlineData("[]")]
    public void ParseResult_RejectsResultsWithoutSessionAndReply(string json)
    {
        Assert.Throws<SystemAgentChatProtocolException>(() => Parse(json));
    }

    [Fact]
    public void ParseResult_ProjectsHandoffsOnlyForTheirAction()
    {
        var openAgent = Parse("""
            {"sessionId":"s","reply":"r","action":"open-agent","agentDraft":"hatch","agentId":"ops",
             "handoff":{"kind":"model-accounts"},"needsApproval":true}
            """);
        Assert.Equal(SystemAgentChatAction.OpenAgent, openAgent.Action);
        Assert.True(openAgent.HatchDraft);
        Assert.Equal("ops", openAgent.AgentId);
        Assert.True(openAgent.OpensModelAccounts);
        Assert.True(openAgent.NeedsApproval);

        var none = Parse("""{"sessionId":"s","reply":"r","action":"future-action","agentDraft":"hatch","agentId":"ops"}""");
        Assert.Equal(SystemAgentChatAction.None, none.Action);
        Assert.False(none.HatchDraft);
        Assert.Null(none.AgentId);
        Assert.Equal(SystemAgentChatAction.Exit, Parse("""{"sessionId":"s","reply":"r","action":"exit"}""").Action);
    }

    [Fact]
    public void ParseResult_KeepsWizardStepLosslessAndMasksSensitiveSteps()
    {
        var result = Parse("""
            {"sessionId":"s","reply":"Pick a model","wizardInputPending":true,
             "question":{"id":"q","header":"Model","question":"Which?","options":[{"label":"A"},{"label":"B","reply":"use b"}]},
             "step":{"id":"k","type":"select","title":"Model","sensitive":true,"executor":"client",
                     "options":[{"value":{"id":7},"label":"Seven","hint":"fast"},{"label":"no value"}],
                     "initialValue":{"id":7},"externalUrl":"javascript:alert(1)",
                     "deviceCode":{"code":"ABCD","expiresInMinutes":0,"message":"Enter it"}}}
            """);

        Assert.True(result.Sensitive);
        Assert.True(result.WizardInputPending);
        var step = Assert.IsType<SystemAgentChatStep>(result.Step);
        Assert.Equal(SystemAgentChatStepKind.Select, step.Kind);
        Assert.True(step.ClientExecutes);
        var option = Assert.Single(step.Options);
        Assert.Equal(7, option.Value.GetProperty("id").GetInt32());
        Assert.Equal("fast", option.Hint);
        Assert.Equal(7, step.InitialValue!.Value.GetProperty("id").GetInt32());
        Assert.Null(step.ExternalUrl);
        Assert.Equal("ABCD", step.DeviceCode!.Code);
        Assert.Null(step.DeviceCode.ExpiresInMinutes);
        var question = Assert.IsType<SystemAgentChatQuestion>(result.Question);
        Assert.Equal(new[] { "A", "use b" }, question.Options.Select(o => o.Reply));
    }

    [Fact]
    public void ParseResult_DropsQuestionWithoutUsableOptions()
    {
        var result = Parse("""
            {"sessionId":"s","reply":"r","question":{"id":"q","header":"h","question":"?","options":[{"description":"no label"}]}}
            """);
        Assert.Null(result.Question);
        Assert.Null(result.Step);
    }

    [Fact]
    public void ParseHistory_SkipsMalformedTurnsAndKeepsOrder()
    {
        using var document = JsonDocument.Parse("""
            {"turns":[
              {"role":"user","text":"hi","at":1000},
              {"role":"system","text":"skip"},
              {"role":"assistant","text":5},
              "bad",
              {"role":"assistant","text":"hello","at":"soon"}]}
            """);
        var turns = SystemAgentChatClient.ParseHistory(document.RootElement);

        Assert.Collection(turns,
            turn => { Assert.True(turn.FromUser); Assert.Equal("hi", turn.Text); Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1000), turn.At); },
            turn => { Assert.False(turn.FromUser); Assert.Equal("hello", turn.Text); Assert.Equal(DateTimeOffset.MinValue, turn.At); });
        using var missing = JsonDocument.Parse("{}");
        Assert.Throws<SystemAgentChatProtocolException>(() => SystemAgentChatClient.ParseHistory(missing.RootElement));
    }

    [Theory]
    [InlineData(true, true, true, true, true)]
    [InlineData(false, true, true, true, false)]
    [InlineData(true, false, true, true, false)]
    [InlineData(true, true, false, true, false)]
    [InlineData(true, true, true, false, false)]
    public void IsAvailable_RequiresConnectedAdminWithBothMethods(
        bool connected, bool chat, bool history, bool admin, bool expected)
    {
        var (client, wire) = Client();
        wire.Connected = connected;
        wire.Methods = [.. chat ? [SystemAgentChatClient.ChatMethod] : Array.Empty<string>(),
            .. history ? [SystemAgentChatClient.HistoryMethod] : Array.Empty<string>()];
        wire.Scopes = admin ? ["operator.read", SystemAgentChatClient.RequiredScope] : ["operator.read", "operator.write"];

        Assert.Equal(expected, SystemAgentChatClient.IsAvailable(client));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void CanCancelWizard_RequiresTheAdvertisedCancelCapability(bool admin, bool capability, bool expected)
    {
        var (client, wire) = Client();
        wire.Scopes = admin ? [SystemAgentChatClient.RequiredScope] : ["operator.write"];
        wire.Capabilities = capability ? [SystemAgentChatClient.WizardCancelCapability] : ["other-capability"];

        Assert.Equal(expected, SystemAgentChatClient.CanCancelWizard(client));
    }

    [Fact]
    public async Task SendAsync_UnavailableGateway_SendsNothing()
    {
        var (client, wire) = Client();
        wire.Scopes = ["operator.write"];

        await Assert.ThrowsAsync<NotSupportedException>(
            () => new SystemAgentChatClient(client).SendAsync(SystemAgentChatRequest.Welcome("s"), 1));
        Assert.Empty(wire.Sent);
    }

    [Fact]
    public async Task SendAsync_SendsOnceOnCapturedEpochAndRejectsForeignSession()
    {
        var (client, wire) = Client();
        wire.Reply = """{"sessionId":"other","reply":"r"}""";

        await Assert.ThrowsAsync<SystemAgentChatProtocolException>(
            () => new SystemAgentChatClient(client).SendAsync(SystemAgentChatRequest.ForMessage("s", "hi"), 42));

        var sent = Assert.Single(wire.Sent);
        Assert.Equal(SystemAgentChatClient.ChatMethod, sent.Method);
        Assert.Equal(42, sent.Epoch);
        Assert.Equal(SystemAgentChatClient.ChatTimeout, sent.Budget);
        Assert.Equal("""{"sessionId":"s","message":"hi"}""", sent.Parameters);
    }

    [Fact]
    public async Task ReadHistoryAsync_RejectsLimitsOutsideGatewayRange()
    {
        var (client, wire) = Client();
        var chat = new SystemAgentChatClient(client);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => chat.ReadHistoryAsync(1, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => chat.ReadHistoryAsync(1, SystemAgentChatClient.MaximumHistoryLimit + 1));
        Assert.Empty(wire.Sent);
    }

    [Theory]
    [InlineData(null, 190_000)]
    [InlineData("nope", 190_000)]
    [InlineData("5", 1_000)]
    [InlineData("2000000", 900_000)]
    [InlineData("30000", 30_000)]
    public void ChatTimeout_ClampsEnvironmentOverride(string? value, int expectedMs)
    {
        var previous = Environment.GetEnvironmentVariable(SystemAgentChatClient.ChatTimeoutEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(SystemAgentChatClient.ChatTimeoutEnvironmentVariable, value);
            Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), SystemAgentChatClient.ChatTimeout);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SystemAgentChatClient.ChatTimeoutEnvironmentVariable, previous);
        }
    }

    private static string Params(SystemAgentChatRequest request) => request.ToParameters().ToJsonString();

    private static SystemAgentChatResult Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return SystemAgentChatClient.ParseResult(document.RootElement);
    }

    private static (IOperatorGatewayClient Client, ChatWire Wire) Client()
    {
        var client = DispatchProxy.Create<IOperatorGatewayClient, ChatWire>();
        return (client, (ChatWire)(object)client);
    }

    public sealed record SentRequest(string Method, string Parameters, long Epoch, TimeSpan Budget);

    /// <summary>Records bounded sends and answers with a canned payload; owns no chat policy.</summary>
    public class ChatWire : DispatchProxy
    {
        public bool Connected { get; set; } = true;
        public IReadOnlyList<string> Methods { get; set; } = [SystemAgentChatClient.ChatMethod, SystemAgentChatClient.HistoryMethod];
        public IReadOnlyList<string> Scopes { get; set; } = [SystemAgentChatClient.RequiredScope];
        public IReadOnlyList<string> Capabilities { get; set; } = [];
        public string Reply { get; set; } = """{"sessionId":"s","reply":"r"}""";
        public List<SentRequest> Sent { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_IsConnectedToGateway": return Connected;
                case "get_AdvertisedServerMethods": return Methods;
                case "get_GrantedOperatorScopes": return Scopes;
                case "get_AdvertisedServerCapabilities": return Capabilities;
                case "SendBoundedRequestOnConnectionAsync":
                    Sent.Add(new SentRequest(
                        (string)args![0]!, ((JsonNode)args[1]!).ToJsonString(), (long)args[2]!, (TimeSpan)args[3]!));
                    using (var document = JsonDocument.Parse(Reply))
                        return Task.FromResult(document.RootElement.Clone());
                default: throw new NotSupportedException($"Unexpected Ask OpenClaw client call: {method.Name}");
            }
        }
    }
}
