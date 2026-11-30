using System.Text.Json;
using OpenClaw.Shared;

namespace OpenClaw.Connection.Tests;

public class CloudflareAccessSessionProtectionTests
{
    private const string Secret = "browser-session-secret";
    private static readonly string Binding = new('A', 64);

    [Fact]
    public void RegistryRoundTripProtectsTokenAndRejectsChangedEndpoint()
    {
        var session = new CloudflareAccessSession("https://gateway.example", Secret, DateTimeOffset.UtcNow.AddHours(1), Binding);
        var record = new GatewayRecord
        {
            Id = "gateway",
            Url = "wss://gateway.example",
            ProtectedCloudflareSession = CloudflareAccessSessionProtection.Protect(session),
            CloudflarePrincipalBinding = Binding,
        };
        var json = JsonSerializer.Serialize(record);
        Assert.DoesNotContain(Secret, json);
        var restored = JsonSerializer.Deserialize<GatewayRecord>(json)!;
        var actual = CloudflareAccessSessionProtection.Unprotect(restored.ProtectedCloudflareSession!, restored.Url);
        Assert.Equal(Secret, actual.GetRequestToken(restored.Url, DateTimeOffset.UtcNow));
        Assert.Throws<InvalidOperationException>(() =>
            CloudflareAccessSessionProtection.Unprotect(restored.ProtectedCloudflareSession!, "wss://other.example"));
    }

    [Fact]
    public void ResolverPreservesDeviceCredentialAndAddsOuterSessionForBothRoles()
    {
        var reader = new SessionIdentityReader("operator-device", "node-device");
        var resolver = new CredentialResolver(reader);
        var record = new GatewayRecord
        {
            Url = "wss://gateway.example",
            SharedGatewayToken = "shared",
            BootstrapToken = "bootstrap",
            ProtectedCloudflareSession = CloudflareAccessSessionProtection.Protect(
                new CloudflareAccessSession("https://gateway.example", Secret, DateTimeOffset.UtcNow.AddHours(1), Binding)),
            CloudflarePrincipalBinding = Binding,
        };
        var op = resolver.ResolveOperator(record, "unused");
        var node = resolver.ResolveNode(record, "unused");
        Assert.Equal("operator-device", op!.Token);
        Assert.Equal("node-device", node!.Token);
        Assert.Equal(Secret, op.CloudflareSession!.GetRequestToken(record.Url, DateTimeOffset.UtcNow));
        Assert.Equal(Secret, node.CloudflareSession!.GetRequestToken(record.Url, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void BrowserSessionEnablesBothRolesWithoutAnInnerGatewayToken()
    {
        var resolver = new CredentialResolver(new SessionIdentityReader());
        var record = new GatewayRecord
        {
            Url = "wss://gateway.example",
            ProtectedCloudflareSession = CloudflareAccessSessionProtection.Protect(
                new CloudflareAccessSession("https://gateway.example", Secret, DateTimeOffset.UtcNow.AddHours(1), Binding)),
            CloudflarePrincipalBinding = Binding,
        };
        foreach (var credential in new[] { resolver.ResolveOperator(record, "unused"), resolver.ResolveNode(record, "unused") })
        {
            Assert.NotNull(credential);
            Assert.Equal("", credential.Token);
            Assert.NotNull(credential.CloudflareSession);
        }
        var changed = record with { CloudflarePrincipalBinding = new string('B', 64) };
        Assert.Null(resolver.ResolveOperator(changed, "unused"));
        Assert.Null(resolver.ResolveNode(changed, "unused"));
    }

    [Fact]
    public void UnreadableBrowserSessionFailsClosedInsteadOfFallingBackToSharedToken()
    {
        var resolver = new CredentialResolver(new SessionIdentityReader());
        var record = new GatewayRecord
        {
            Url = "wss://gateway.example",
            SharedGatewayToken = "shared",
            ProtectedCloudflareSession = "not-a-protected-session",
        };
        var result = resolver.ResolveOperatorDetailed(record, "unused");
        Assert.Null(result.Credential);
        Assert.Equal(GatewayCredentialResolutionStatus.Unreadable, result.Status);
        Assert.Contains("Sign in again", result.Detail);
    }

    [Theory]
    [InlineData("wss://gateway.example", false, true)]
    [InlineData("wss://other.example", false, false)]
    [InlineData("wss://gateway.example", true, false)]
    public void EditingRetainsSessionOnlyForSameEndpointWithoutSsh(string url, bool ssh, bool retained)
    {
        var existing = new GatewayRecord { Url = "wss://gateway.example", ProtectedCloudflareSession = "ciphertext" };
        var rebuilt = new GatewayRecord { Url = url, SshTunnel = ssh ? new SshTunnelConfig("user", "host", 18789, 18789) : null };
        Assert.Equal(retained ? "ciphertext" : null, rebuilt.PreserveAdvancedFields(existing).ProtectedCloudflareSession);
    }

    private sealed class SessionIdentityReader(string? op = null, string? node = null) : IDeviceIdentityReader
    {
        public string? TryReadStoredDeviceToken(string dataPath) => op;
        public string? TryReadStoredNodeDeviceToken(string dataPath) => node;
    }
}
