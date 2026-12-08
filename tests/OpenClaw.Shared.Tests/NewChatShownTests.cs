using System.Reflection;
using OpenClaw.Shared;
using Xunit;

namespace OpenClaw.Shared.Tests;

/// <summary>
/// <c>sessions.newChat.shown</c> parameters, checked against the web Control UI's rules
/// (openclaw/openclaw ui/src/pages/new-session/new-chat-preload.ts): an agent is required, a model is
/// sent only when one was picked, and nothing is sent unless hello-ok advertises the method.
/// </summary>
public sealed class NewChatShownTests
{
    [Fact]
    public void Create_TrimsTheAgentAndModel_AndLeavesABlankModelToTheAgentsDefault()
    {
        var picked = NewChatTarget.Create(" work ", " llama-cpp/qwen3 ");
        Assert.NotNull(picked);
        Assert.Equal("work", picked.AgentId);
        Assert.Equal("llama-cpp/qwen3", picked.Model);

        Assert.Null(NewChatTarget.Create("main", "   ")!.Model);
        Assert.Null(NewChatTarget.Create("main")!.Model);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_IsNothing_WithoutAnAgent(string? agentId)
    {
        Assert.Null(NewChatTarget.Create(agentId, "llama-cpp/qwen3"));
    }

    [Fact]
    public void Targets_CompareByAgentAndModel()
    {
        Assert.Equal(NewChatTarget.Create("main", "llama-cpp/qwen3"), NewChatTarget.Create(" main", "llama-cpp/qwen3 "));
        Assert.Equal(NewChatTarget.Create("main"), NewChatTarget.Create("main", ""));
        Assert.NotEqual(NewChatTarget.Create("main"), NewChatTarget.Create("main", "llama-cpp/qwen3"));
        Assert.NotEqual(NewChatTarget.Create("main", "llama-cpp/qwen3"), NewChatTarget.Create("work", "llama-cpp/qwen3"));
    }

    [Theory]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "sessions.subscribe", "sessions.viewers.set" }, false)]
    [InlineData(new[] { "sessions.viewers.set", "sessions.newChat.shown" }, true)]
    public void IsAdvertised_RequiresTheMethodInHelloOk(string[] methods, bool expected)
    {
        var client = DispatchProxy.Create<IOperatorGatewayClient, SessionViewerPresenceTests.AdvertisedMethodsProxy>();
        ((SessionViewerPresenceTests.AdvertisedMethodsProxy)(object)client).Methods = methods;

        Assert.Equal(expected, NewChatShown.IsAdvertised(client));
    }
}
