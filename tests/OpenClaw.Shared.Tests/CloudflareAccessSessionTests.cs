using System.Text.Json;
using Xunit;

namespace OpenClaw.Shared.Tests;

public class CloudflareAccessSessionTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);
    private const string Secret = "browser-session-secret";
    private static readonly string Binding = new('A', 64);

    [Fact]
    public void BrowserOnlyNodeUsesItsDeviceIdentityWithoutAnInnerToken()
    {
        using var temp = new OpenClaw.TestSupport.TempDirectory();
        var session = new CloudflareAccessSession("https://gateway.example", Secret,
            DateTimeOffset.UtcNow.AddHours(1), Binding);
        using var node = new WindowsNodeClient("wss://gateway.example", "", temp.Path, cloudflareSession: session);
        var method = typeof(WindowsNodeClient).GetMethod("BuildConnectAuth",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var (auth, tokenForSignature) = ((Dictionary<string, string>, string))method.Invoke(node, null)!;
        Assert.Empty(auth);
        Assert.Empty(tokenForSignature);
        Assert.Same(session, node.CloudflareSession);
    }

    [Fact]
    public void AuthorizesHttpsAndWebSocketRequestsOnlyWithinOriginalAuthority()
    {
        var session = new CloudflareAccessSession("https://gateway.example/dashboard", Secret, Now.AddHours(1), Binding);

        Assert.Equal(Secret, session.GetRequestToken("wss://GATEWAY.example:443/node", Now));
        Assert.Equal(Secret, session.GetRequestToken("https://gateway.example/media", Now));
        Assert.Throws<InvalidOperationException>(() =>
            session.GetRequestToken("wss://other.example/", Now));
        Assert.Throws<InvalidOperationException>(() =>
            session.GetRequestToken("wss://gateway.example:8443/", Now));
    }

    [Theory]
    [InlineData("http://gateway.example")]
    [InlineData("ws://gateway.example")]
    [InlineData("wss://localhost")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://[::1]")]
    [InlineData("https://user:password@gateway.example")]
    public void RejectsInsecureLocalOrUserInfoEndpoints(string endpoint)
    {
        Assert.Throws<ArgumentException>(() => new CloudflareAccessSession(endpoint, Secret, Now.AddHours(1), Binding));
        var session = new CloudflareAccessSession("https://gateway.example", Secret, Now.AddHours(1), Binding);
        Assert.Throws<ArgumentException>(() => session.GetRequestToken(endpoint, Now));
    }

    [Fact]
    public void RefusesExpiredSessionAtExactExpiryBoundary()
    {
        var session = new CloudflareAccessSession("https://gateway.example", Secret, Now, Binding);
        Assert.Equal(Secret, session.GetRequestToken("wss://gateway.example", Now.AddTicks(-1)));
        Assert.Throws<InvalidOperationException>(() => session.GetRequestToken("wss://gateway.example", Now));
        Assert.Throws<InvalidOperationException>(() => session.GetRequestToken("wss://gateway.example", Now.AddTicks(1)));
    }

    [Fact]
    public void DiagnosticsAndDefaultSerializationDoNotExposeSecret()
    {
        var session = new CloudflareAccessSession("https://gateway.example", Secret, Now, Binding);
        Assert.DoesNotContain(Secret, session.ToString());
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(session));
    }

    [Theory]
    [InlineData("")]
    [InlineData("token\r\nInjected: value")]
    [InlineData("token other")]
    public void RejectsInvalidHeaderTokens(string token)
    {
        Assert.Throws<ArgumentException>(() => new CloudflareAccessSession("https://gateway.example", token, Now, Binding));
    }
}
