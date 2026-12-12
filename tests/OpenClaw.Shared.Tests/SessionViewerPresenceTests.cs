using System.Reflection;
using OpenClaw.Shared;
using Xunit;

namespace OpenClaw.Shared.Tests;

/// <summary>
/// <c>sessions.viewers.set</c> parameters, checked against the web Control UI's rules
/// (openclaw/openclaw ui/src/lib/session-viewer-presence.ts at fe958cb7): unique trimmed keys in
/// ordinal order, at most 32, the main alias resolved to the hello-ok main session, and an agent id
/// only when a key has no <c>agent:</c> prefix.
/// </summary>
public sealed class SessionViewerPresenceTests
{
    [Fact]
    public void Create_SendsUniqueTrimmedKeysInOrdinalOrder()
    {
        var declaration = SessionViewerDeclaration.Create(
        [
            new(" agent:main:b ", "main"),
            new("agent:main:B", "main"),
            new("agent:main:a", "main"),
            new("agent:main:b", "main"),
            new("   ", "main"),
            new("", "main"),
        ]);

        Assert.Equal(new[] { "agent:main:B", "agent:main:a", "agent:main:b" }, declaration.SessionKeys);
        Assert.Null(declaration.AgentId);
    }

    [Fact]
    public void Create_KeepsTheFirst32KeysOfTheSortedSet()
    {
        var chats = Enumerable.Range(0, 40).Reverse().Select(i => new ViewedChat($"agent:main:s{i:D2}", "main"));

        var declaration = SessionViewerDeclaration.Create(chats);

        Assert.Equal(32, declaration.SessionKeys.Count);
        Assert.Equal("agent:main:s00", declaration.SessionKeys[0]);
        Assert.Equal("agent:main:s31", declaration.SessionKeys[^1]);
    }

    [Fact]
    public void Create_ScopesOnlyKeysWithoutAnAgentPrefix()
    {
        Assert.Null(SessionViewerDeclaration.Create([new("agent:work:main", "work")]).AgentId);

        var bare = SessionViewerDeclaration.Create([new("agent:main:main", "main"), new(" global ", " work ")]);
        Assert.Equal(new[] { "agent:main:main", "global" }, bare.SessionKeys);
        Assert.Equal("work", bare.AgentId);

        var unknownAgent = SessionViewerDeclaration.Create([new("global", null)]);
        Assert.Equal(new[] { "global" }, unknownAgent.SessionKeys);
        Assert.Null(unknownAgent.AgentId);
    }

    [Fact]
    public void Create_ResolvesTheMainAliasToTheHelloMainSession()
    {
        var resolved = SessionViewerDeclaration.Create([new("main", "main")], "agent:main:home");
        Assert.Equal(new[] { "agent:main:home" }, resolved.SessionKeys);
        Assert.Null(resolved.AgentId);

        // Without a hello-ok main session the Gateway scopes the alias with the chat's agent.
        var unresolved = SessionViewerDeclaration.Create([new("main", "main")], mainSessionKey: null);
        Assert.Equal(new[] { "main" }, unresolved.SessionKeys);
        Assert.Equal("main", unresolved.AgentId);
    }

    [Fact]
    public void Create_LeavesOutKeysOverTheProtocolLengthLimit()
    {
        var longest = "agent:main:" + new string('k', SessionViewerPresence.MaxSessionKeyLength - "agent:main:".Length);
        var declaration = SessionViewerDeclaration.Create([new(longest, "main"), new(longest + "k", "main")]);

        Assert.Equal(new[] { longest }, declaration.SessionKeys);
        Assert.Equal(512, longest.Length);
    }

    [Fact]
    public void Declarations_CompareByKeysAndAgent()
    {
        Assert.Same(SessionViewerDeclaration.None, SessionViewerDeclaration.Create([]));
        Assert.True(SessionViewerDeclaration.None.IsEmpty);
        var first = SessionViewerDeclaration.Create([new("global", "work"), new("agent:main:main", "main")]);
        var same = SessionViewerDeclaration.Create([new("agent:main:main", "main"), new("global", "work")]);
        var otherAgent = SessionViewerDeclaration.Create([new("agent:main:main", "main"), new("global", "ops")]);

        Assert.Equal(first, same);
        Assert.Equal(first.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(first, otherAgent);
        Assert.NotEqual(first, SessionViewerDeclaration.None);
    }

    [Theory]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "sessions.subscribe", "sessions.messages.subscribe" }, false)]
    [InlineData(new[] { "sessions.subscribe", "sessions.viewers.set" }, true)]
    public void IsAdvertised_RequiresTheMethodInHelloOk(string[] methods, bool expected)
    {
        var client = DispatchProxy.Create<IOperatorGatewayClient, AdvertisedMethodsProxy>();
        ((AdvertisedMethodsProxy)(object)client).Methods = methods;

        Assert.Equal(expected, SessionViewerPresence.IsAdvertised(client));
    }

    [Theory]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "sessions.viewers.set", "sessions.newChat.shown" }, false)]
    [InlineData(new[] { "sessions.viewers.set", "sessions.viewers.focused" }, true)]
    public void FocusIsAdvertised_RequiresItsOwnMethodInHelloOk(string[] methods, bool expected)
    {
        var client = DispatchProxy.Create<IOperatorGatewayClient, AdvertisedMethodsProxy>();
        ((AdvertisedMethodsProxy)(object)client).Methods = methods;

        Assert.Equal(expected, SessionViewerFocus.IsAdvertised(client));
    }

    [Theory]
    [InlineData(null, 30_000)]
    [InlineData("soon", 30_000)]
    [InlineData("5", 1_000)]
    [InlineData("900000", 120_000)]
    [InlineData("10000", 10_000)]
    public void RequestTimeout_ClampsEnvironmentOverride(string? value, int expectedMs)
    {
        // Parsed directly: setting the process variable would race the loopback tests that send declarations.
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), SessionViewerPresence.ParseRequestTimeout(value));
    }

    /// <summary>Answers only the advertised method list.</summary>
    public class AdvertisedMethodsProxy : DispatchProxy
    {
        public IReadOnlyList<string> Methods { get; set; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "get_AdvertisedServerMethods" => Methods,
            _ => throw new NotSupportedException(method.Name),
        };
    }
}
