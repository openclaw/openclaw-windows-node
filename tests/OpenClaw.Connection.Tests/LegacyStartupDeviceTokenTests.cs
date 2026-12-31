using OpenClaw.Shared;

namespace OpenClaw.Connection.Tests;

public class LegacyStartupDeviceTokenTests : IDisposable
{
    private readonly string _root;
    private readonly string _legacyDir;
    private readonly CredentialResolver _resolver = new(DeviceIdentityFileReader.Instance);

    public LegacyStartupDeviceTokenTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "openclaw-legacy-token-" + Guid.NewGuid().ToString("N"));
        _legacyDir = Path.Combine(_root, "legacy");
        Directory.CreateDirectory(_legacyDir);
    }

    public void Dispose()
    {
        // slopwatch-ignore: SW003 Test cleanup or fixture teardown is best-effort and must not hide the test outcome.
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void Prefer_CopiesLegacyIdentity_AndUsesDeviceTokenInsteadOfShared()
    {
        WriteLegacyIdentity("paired-tok", "node-tok");
        var perGateway = DirectoryFor("gateway");
        var record = RecordWithWeakerTokens();

        var operatorChoice = LegacyStartupDeviceToken.Prefer(
            _resolver.ResolveOperatorDetailed(record, perGateway),
            record.Url,
            "WSS://Gateway.Example/socket",
            perGateway,
            _legacyDir,
            dir => _resolver.ResolveOperatorDetailed(record, dir));

        Assert.True(operatorChoice.Copied);
        Assert.Null(operatorChoice.CopyError);
        Assert.Equal(perGateway, operatorChoice.IdentityDirectory);
        Assert.Equal("paired-tok", operatorChoice.Resolution.Credential!.Token);
        Assert.Equal(CredentialResolver.SourceDeviceToken, operatorChoice.Resolution.Credential.Source);
        Assert.True(File.Exists(Path.Combine(perGateway, LegacyStartupDeviceToken.IdentityFileName)));
        Assert.Equal(
            record.Url,
            File.ReadAllText(Path.Combine(perGateway, LegacyStartupDeviceToken.BoundUrlFileName)).Trim());
        Assert.True(File.Exists(Path.Combine(_legacyDir, LegacyStartupDeviceToken.IdentityFileName)));

        var nodeDir = DirectoryFor("node-gateway");
        var nodeChoice = LegacyStartupDeviceToken.Prefer(
            _resolver.ResolveNodeDetailed(record, nodeDir),
            record.Url,
            record.Url,
            nodeDir,
            _legacyDir,
            dir => _resolver.ResolveNodeDetailed(record, dir));

        Assert.True(nodeChoice.Copied);
        Assert.Equal("node-tok", nodeChoice.Resolution.Credential!.Token);
        Assert.Equal(CredentialResolver.SourceNodeDeviceToken, nodeChoice.Resolution.Credential.Source);
    }

    [Fact]
    public void Prefer_CopyFailure_StillUsesLegacyDeviceTokenOverShared()
    {
        WriteLegacyIdentity("paired-tok", "node-tok");
        var blockedParent = Path.Combine(_root, "not-a-directory");
        File.WriteAllText(blockedParent, "x");
        var perGateway = Path.Combine(blockedParent, "identity");
        var record = RecordWithWeakerTokens();

        var choice = LegacyStartupDeviceToken.Prefer(
            _resolver.ResolveOperatorDetailed(record, perGateway),
            record.Url,
            record.Url,
            perGateway,
            _legacyDir,
            dir => _resolver.ResolveOperatorDetailed(record, dir));

        Assert.False(choice.Copied);
        Assert.False(string.IsNullOrWhiteSpace(choice.CopyError));
        Assert.Equal(_legacyDir, choice.IdentityDirectory);
        Assert.Equal("paired-tok", choice.Resolution.Credential!.Token);
        Assert.Equal(CredentialResolver.SourceDeviceToken, choice.Resolution.Credential.Source);
        Assert.False(File.Exists(Path.Combine(perGateway, LegacyStartupDeviceToken.IdentityFileName)));
    }

    [Fact]
    public void Prefer_DoesNotCopyOrDowngrade_WhenDeviceTokenAlreadyResolved()
    {
        WriteLegacyIdentity("legacy-tok", null);
        var perGateway = DirectoryFor("gateway");
        var record = RecordWithWeakerTokens();
        var primary = new GatewayCredentialResolution(
            new GatewayCredential("already-paired", false, CredentialResolver.SourceDeviceToken),
            GatewayCredentialResolutionStatus.Resolved);

        var choice = LegacyStartupDeviceToken.Prefer(
            primary,
            record.Url,
            record.Url,
            perGateway,
            _legacyDir,
            dir => _resolver.ResolveOperatorDetailed(record, dir));

        Assert.False(choice.Copied);
        Assert.Null(choice.CopyError);
        Assert.Equal("already-paired", choice.Resolution.Credential!.Token);
        Assert.False(File.Exists(Path.Combine(perGateway, LegacyStartupDeviceToken.IdentityFileName)));
    }

    [Fact]
    public void Prefer_DoesNotCopy_WhenPerGatewayIdentityAlreadyExists()
    {
        WriteLegacyIdentity("legacy-tok", null);
        var perGateway = DirectoryFor("gateway");
        var existing = Path.Combine(perGateway, LegacyStartupDeviceToken.IdentityFileName);
        File.WriteAllText(existing, "{}");
        var record = RecordWithWeakerTokens();

        var choice = LegacyStartupDeviceToken.Prefer(
            _resolver.ResolveOperatorDetailed(record, perGateway),
            record.Url,
            record.Url,
            perGateway,
            _legacyDir,
            dir => _resolver.ResolveOperatorDetailed(record, dir));

        Assert.False(choice.Copied);
        Assert.Equal("{}", File.ReadAllText(existing));
        Assert.Equal(CredentialResolver.SourceSharedGatewayToken, choice.Resolution.Credential!.Source);
        Assert.Equal("shared", choice.Resolution.Credential.Token);
    }

    [Fact]
    public void Prefer_CorruptLegacyIdentity_DoesNotCopyAndKeepsSharedToken()
    {
        File.WriteAllText(
            Path.Combine(_legacyDir, LegacyStartupDeviceToken.IdentityFileName),
            "{not-json");
        var perGateway = DirectoryFor("gateway");
        var record = RecordWithWeakerTokens();

        var choice = LegacyStartupDeviceToken.Prefer(
            _resolver.ResolveOperatorDetailed(record, perGateway),
            record.Url,
            record.Url,
            perGateway,
            _legacyDir,
            dir => _resolver.ResolveOperatorDetailed(record, dir));

        Assert.False(choice.Copied);
        Assert.Null(choice.CopyError);
        Assert.Equal(perGateway, choice.IdentityDirectory);
        Assert.Equal("shared", choice.Resolution.Credential!.Token);
        Assert.False(File.Exists(Path.Combine(perGateway, LegacyStartupDeviceToken.IdentityFileName)));
    }

    [Fact]
    public void Prefer_CorruptLegacyIdentityWithoutOtherCredential_ReportsTheLegacyFailure()
    {
        File.WriteAllText(
            Path.Combine(_legacyDir, LegacyStartupDeviceToken.IdentityFileName),
            "{not-json");
        var perGateway = DirectoryFor("gateway");
        var record = RecordWithWeakerTokens() with { SharedGatewayToken = null, BootstrapToken = null };

        var choice = LegacyStartupDeviceToken.Prefer(
            _resolver.ResolveOperatorDetailed(record, perGateway),
            record.Url,
            record.Url,
            perGateway,
            _legacyDir,
            dir => _resolver.ResolveOperatorDetailed(record, dir));

        Assert.False(choice.Copied);
        Assert.Null(choice.CopyError);
        Assert.Equal(_legacyDir, choice.IdentityDirectory);
        Assert.Null(choice.Resolution.Credential);
        Assert.Equal(
            GatewayCredentialResolutionStatus.Corrupt,
            choice.Resolution.PrimaryStatus ?? choice.Resolution.Status);
        Assert.False(File.Exists(Path.Combine(perGateway, LegacyStartupDeviceToken.IdentityFileName)));
    }

    [Fact]
    public void Prefer_UnreadableLegacyIdentityWithoutOtherCredential_ReportsTheLegacyFailure()
    {
        Directory.CreateDirectory(Path.Combine(_legacyDir, LegacyStartupDeviceToken.IdentityFileName));
        var perGateway = DirectoryFor("gateway");
        var record = RecordWithWeakerTokens() with { SharedGatewayToken = null, BootstrapToken = null };

        var choice = LegacyStartupDeviceToken.Prefer(
            _resolver.ResolveOperatorDetailed(record, perGateway),
            record.Url,
            record.Url,
            perGateway,
            _legacyDir,
            dir => _resolver.ResolveOperatorDetailed(record, dir));

        Assert.False(choice.Copied);
        Assert.Null(choice.CopyError);
        Assert.Equal(_legacyDir, choice.IdentityDirectory);
        Assert.Null(choice.Resolution.Credential);
        Assert.Equal(
            GatewayCredentialResolutionStatus.Unreadable,
            choice.Resolution.PrimaryStatus ?? choice.Resolution.Status);
    }

    [Fact]
    public void Prefer_UnreadablePerGatewayIdentity_KeepsThatFailureAndDoesNotCopy()
    {
        WriteLegacyIdentity("paired-tok", null);
        var perGateway = DirectoryFor("gateway");
        Directory.CreateDirectory(Path.Combine(perGateway, LegacyStartupDeviceToken.IdentityFileName));
        var record = RecordWithWeakerTokens() with { SharedGatewayToken = null, BootstrapToken = null };

        var choice = LegacyStartupDeviceToken.Prefer(
            _resolver.ResolveOperatorDetailed(record, perGateway),
            record.Url,
            record.Url,
            perGateway,
            _legacyDir,
            dir => _resolver.ResolveOperatorDetailed(record, dir));

        Assert.False(choice.Copied);
        Assert.Null(choice.CopyError);
        Assert.Equal(perGateway, choice.IdentityDirectory);
        Assert.Null(choice.Resolution.Credential);
        Assert.Equal(
            GatewayCredentialResolutionStatus.Unreadable,
            choice.Resolution.PrimaryStatus ?? choice.Resolution.Status);
    }

    [Fact]
    public void Prefer_DoesNotCopy_WhenGatewayUrlDiffers()
    {
        WriteLegacyIdentity("paired-tok", null);
        var perGateway = DirectoryFor("gateway");
        var record = RecordWithWeakerTokens();

        var choice = LegacyStartupDeviceToken.Prefer(
            _resolver.ResolveOperatorDetailed(record, perGateway),
            record.Url,
            "wss://other.example",
            perGateway,
            _legacyDir,
            dir => _resolver.ResolveOperatorDetailed(record, dir));

        Assert.False(choice.Copied);
        Assert.Equal("shared", choice.Resolution.Credential!.Token);
        Assert.False(File.Exists(Path.Combine(perGateway, LegacyStartupDeviceToken.IdentityFileName)));
    }

    [Fact]
    public void SelectIdentityDirectory_GivesEachReassignedUrlItsOwnDeviceToken()
    {
        var root = DirectoryFor("stamped-root");
        LegacyStartupDeviceToken.StampBoundUrl(root, "wss://a.example");

        var first = LegacyStartupDeviceToken.SelectIdentityDirectory(root, "wss://b.example");
        var second = LegacyStartupDeviceToken.SelectIdentityDirectory(root, "wss://c.example");
        var firstAgain = LegacyStartupDeviceToken.SelectIdentityDirectory(root, "wss://b.example");

        Assert.Equal(Path.GetFullPath(first), Path.GetFullPath(firstAgain));
        Assert.NotEqual(Path.GetFullPath(first), Path.GetFullPath(second));
        Assert.NotEqual(Path.GetFullPath(root), Path.GetFullPath(first));
        Assert.True(LegacyStartupDeviceToken.AllowsStoredDeviceToken(first, "wss://b.example"));
        Assert.False(LegacyStartupDeviceToken.AllowsStoredDeviceToken(first, "wss://c.example"));

        var identity = new DeviceIdentity(first);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "bee-token", ["operator.read"]);
        var shared = new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://b.example",
            SharedGatewayToken = "shared"
        };

        var fromFirst = _resolver.ResolveOperator(shared, first);
        var fromSecond = _resolver.ResolveOperator(shared with { Url = "wss://c.example" }, second);

        Assert.Equal("bee-token", fromFirst!.Token);
        Assert.Equal(CredentialResolver.SourceDeviceToken, fromFirst.Source);
        Assert.Equal("shared", fromSecond!.Token);
        Assert.Equal(CredentialResolver.SourceSharedGatewayToken, fromSecond.Source);
    }

    [Fact]
    public void SelectIdentityDirectory_KeepsAnUnstampedRoot()
    {
        var root = DirectoryFor("plain-root");
        var selected = LegacyStartupDeviceToken.SelectIdentityDirectory(root, "wss://a.example");
        Assert.Equal(Path.GetFullPath(root), Path.GetFullPath(selected));
    }

    [Fact]
    public void PeekIdentityDirectory_DoesNotCreateARealmForAnotherUrl()
    {
        var root = DirectoryFor("peek-root");
        LegacyStartupDeviceToken.StampBoundUrl(root, "wss://a.example");

        var peeked = LegacyStartupDeviceToken.PeekIdentityDirectory(root, "wss://b.example");

        Assert.NotEqual(Path.GetFullPath(root), Path.GetFullPath(peeked));
        Assert.False(Directory.Exists(peeked));
        Assert.False(Directory.Exists(Path.Combine(root, "realms")));

        var selected = LegacyStartupDeviceToken.SelectIdentityDirectory(root, "wss://b.example");
        Assert.True(Directory.Exists(selected));
        Assert.True(LegacyStartupDeviceToken.AllowsStoredDeviceToken(selected, "wss://b.example"));
        Assert.False(LegacyStartupDeviceToken.AllowsStoredDeviceToken(root, "wss://b.example"));
    }

    [Fact]
    public void Prefer_CopiesLegacyNodeToken_WhenOperatorCredentialIsShared()
    {
        WriteLegacyIdentity(null, "node-tok");
        var perGateway = DirectoryFor("gateway");
        var record = RecordWithWeakerTokens();

        var choice = LegacyStartupDeviceToken.Prefer(
            _resolver.ResolveOperatorDetailed(record, perGateway),
            record.Url,
            record.Url,
            perGateway,
            _legacyDir,
            dir => _resolver.ResolveOperatorDetailed(record, dir));

        Assert.True(choice.Copied);
        Assert.Equal("shared", choice.Resolution.Credential!.Token);
        Assert.Equal(CredentialResolver.SourceSharedGatewayToken, choice.Resolution.Credential.Source);
        var node = _resolver.ResolveNode(record, perGateway);
        Assert.Equal("node-tok", node!.Token);
        Assert.Equal(CredentialResolver.SourceNodeDeviceToken, node.Source);
    }

    [Fact]
    public void EndpointIdentity_PreservesPathCase()
    {
        var upper = "wss://host.example/GatewayA";
        var lowerPath = "wss://host.example/gatewaya";
        var sameHost = "WSS://Host.Example/GatewayA";
        Assert.NotEqual(
            LegacyStartupDeviceToken.EndpointIdentityKey(upper),
            LegacyStartupDeviceToken.EndpointIdentityKey(lowerPath));
        Assert.Equal(
            LegacyStartupDeviceToken.EndpointIdentityKey(upper),
            LegacyStartupDeviceToken.EndpointIdentityKey(sameHost));

        var root = DirectoryFor("case-root");
        File.WriteAllText(
            Path.Combine(root, LegacyStartupDeviceToken.IdentityFileName),
            "{}");
        LegacyStartupDeviceToken.StampBoundUrl(root, upper);
        var other = LegacyStartupDeviceToken.SelectIdentityDirectory(root, lowerPath);
        Assert.NotEqual(Path.GetFullPath(root), Path.GetFullPath(other));
        Assert.False(LegacyStartupDeviceToken.AllowsStoredDeviceToken(root, lowerPath));
        Assert.True(LegacyStartupDeviceToken.AllowsStoredDeviceToken(root, sameHost));
        Assert.False(File.Exists(Path.Combine(other, LegacyStartupDeviceToken.IdentityFileName)));
    }

    [Fact]
    public void EndpointIdentity_TreatsHttpAndWebSocketAsTheSameEndpoint()
    {
        Assert.Equal(
            LegacyStartupDeviceToken.EndpointIdentityKey("https://gateway.example/socket"),
            LegacyStartupDeviceToken.EndpointIdentityKey("wss://gateway.example/socket"));
        Assert.Equal(
            LegacyStartupDeviceToken.EndpointIdentityKey("http://gateway.example/socket"),
            LegacyStartupDeviceToken.EndpointIdentityKey("ws://gateway.example/socket"));
        Assert.Equal(
            LegacyStartupDeviceToken.EndpointIdentityKey("https://user:secret@gateway.example/socket"),
            LegacyStartupDeviceToken.EndpointIdentityKey("wss://gateway.example/socket"));
        Assert.NotEqual(
            LegacyStartupDeviceToken.EndpointIdentityKey("https://gateway.example/Socket"),
            LegacyStartupDeviceToken.EndpointIdentityKey("wss://gateway.example/socket"));

        var root = DirectoryFor("scheme-root");
        LegacyStartupDeviceToken.StampBoundUrl(root, "wss://b.example/socket");
        var selected = LegacyStartupDeviceToken.SelectIdentityDirectory(root, "https://b.example/socket");
        Assert.Equal(Path.GetFullPath(root), Path.GetFullPath(selected));
    }

    [Fact]
    public void SelectIdentityDirectory_ThrowsWhenTheRealmDirectoryCannotBeCreated()
    {
        var root = DirectoryFor("realm-blocked");
        LegacyStartupDeviceToken.StampBoundUrl(root, "wss://a.example");
        File.WriteAllText(Path.Combine(root, "realms"), "not-a-directory");

        var ex = Assert.Throws<DeviceIdentityLoadException>(() =>
            LegacyStartupDeviceToken.SelectIdentityDirectory(root, "wss://b.example"));

        Assert.Equal(Path.GetFullPath(root), Path.GetFullPath(ex.IdentityPath));
    }

    [Fact]
    public void AllowsStoredDeviceToken_ThrowsWhenTheBindingCannotBeRead()
    {
        var root = DirectoryFor("bound-unreadable");
        Directory.CreateDirectory(Path.Combine(root, LegacyStartupDeviceToken.BoundUrlFileName));

        var ex = Assert.Throws<DeviceIdentityLoadException>(() =>
            LegacyStartupDeviceToken.AllowsStoredDeviceToken(root, "wss://a.example"));

        Assert.Equal(Path.GetFullPath(root), Path.GetFullPath(ex.IdentityPath));
    }

    [Fact]
    public void EndpointIdentity_TreatsLoopbackAliasesAsOneEndpoint()
    {
        const string localhost = "ws://localhost:18789/socket";
        const string ipv4 = "ws://127.0.0.1:18789/socket";
        const string ipv6 = "ws://[::1]:18789/socket";
        Assert.Equal(
            LegacyStartupDeviceToken.EndpointIdentityKey(localhost),
            LegacyStartupDeviceToken.EndpointIdentityKey(ipv4));
        Assert.Equal(
            LegacyStartupDeviceToken.EndpointIdentityKey(localhost),
            LegacyStartupDeviceToken.EndpointIdentityKey(ipv6));
        Assert.Equal(
            LegacyStartupDeviceToken.EndpointIdentityKey("http://127.0.0.1:18789/socket"),
            LegacyStartupDeviceToken.EndpointIdentityKey(localhost));
        Assert.NotEqual(
            LegacyStartupDeviceToken.EndpointIdentityKey(localhost),
            LegacyStartupDeviceToken.EndpointIdentityKey("ws://localhost:18790/socket"));
        Assert.NotEqual(
            LegacyStartupDeviceToken.EndpointIdentityKey(localhost),
            LegacyStartupDeviceToken.EndpointIdentityKey("ws://127.0.0.2:18789/socket"));

        var root = DirectoryFor("loopback-root");
        File.WriteAllText(Path.Combine(root, LegacyStartupDeviceToken.IdentityFileName), "{}");
        LegacyStartupDeviceToken.StampBoundUrl(root, ipv4);
        var selected = LegacyStartupDeviceToken.SelectIdentityDirectory(root, localhost);
        Assert.Equal(Path.GetFullPath(root), Path.GetFullPath(selected));
        Assert.True(LegacyStartupDeviceToken.AllowsStoredDeviceToken(root, ipv6));
    }

    [Fact]
    public void EndpointIdentity_KeepsIpv6HostSeparateFromThePort()
    {
        const string withPort = "ws://[2001:db8::1]:8080/socket";
        const string longerAddress = "ws://[2001:db8::1:8080]/socket";
        Assert.NotEqual(
            LegacyStartupDeviceToken.EndpointIdentityKey(withPort),
            LegacyStartupDeviceToken.EndpointIdentityKey(longerAddress));
        Assert.Equal(
            LegacyStartupDeviceToken.EndpointIdentityKey(withPort),
            LegacyStartupDeviceToken.EndpointIdentityKey("WS://[2001:DB8::1]:8080/socket"));
        Assert.Equal(
            LegacyStartupDeviceToken.EndpointIdentityKey("ws://localhost:8080/socket"),
            LegacyStartupDeviceToken.EndpointIdentityKey("ws://[::1]:8080/socket"));

        var root = DirectoryFor("ipv6-root");
        LegacyStartupDeviceToken.StampBoundUrl(root, withPort);
        Assert.True(LegacyStartupDeviceToken.AllowsStoredDeviceToken(root, withPort));
        Assert.False(LegacyStartupDeviceToken.AllowsStoredDeviceToken(root, longerAddress));
        Assert.NotEqual(
            Path.GetFullPath(root),
            Path.GetFullPath(LegacyStartupDeviceToken.SelectIdentityDirectory(root, longerAddress)));
    }

    [Fact]
    public void PrepareStartupIdentityDirectory_FailsWhenTheRootCannotBeCreated()
    {
        var root = Path.Combine(_root, "root-file");
        File.WriteAllText(root, "not-a-directory");

        var ex = Assert.Throws<DeviceIdentityLoadException>(() =>
            LegacyStartupDeviceToken.PrepareStartupIdentityDirectory(root, "wss://a.example"));

        Assert.Equal(Path.GetFullPath(root), Path.GetFullPath(ex.IdentityPath));
    }

    [Fact]
    public void PrepareStartupIdentityDirectory_FailsWhenTheBindingCannotBeRead()
    {
        var root = DirectoryFor("startup-unreadable");
        Directory.CreateDirectory(Path.Combine(root, LegacyStartupDeviceToken.BoundUrlFileName));

        var ex = Assert.Throws<DeviceIdentityLoadException>(() =>
            LegacyStartupDeviceToken.PrepareStartupIdentityDirectory(root, "wss://a.example"));

        Assert.Equal(Path.GetFullPath(root), Path.GetFullPath(ex.IdentityPath));
    }

    [Fact]
    public void TryCopyLegacyIdentity_LeavesTheStampWhenTheKeyCannotBeCreated()
    {
        WriteLegacyIdentity("paired-tok", null);
        var destination = DirectoryFor("copy-blocked");
        var keyPath = Path.Combine(destination, LegacyStartupDeviceToken.IdentityFileName);
        Directory.CreateDirectory(keyPath);

        var error = LegacyStartupDeviceToken.TryCopyLegacyIdentity(
            destination,
            _legacyDir,
            "wss://gateway.example/socket");

        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Equal(
            "wss://gateway.example/socket",
            File.ReadAllText(Path.Combine(destination, LegacyStartupDeviceToken.BoundUrlFileName)).Trim());
        Assert.False(File.Exists(keyPath));
        Assert.True(LegacyStartupDeviceToken.AllowsStoredDeviceToken(destination, "wss://gateway.example/socket"));
    }

    [Fact]
    public void TryCopyLegacyIdentity_LeavesAnIdentityAnotherWriterCreated()
    {
        WriteLegacyIdentity("paired-tok", null);
        var destination = DirectoryFor("copy-dest");
        var existing = Path.Combine(destination, LegacyStartupDeviceToken.IdentityFileName);
        File.WriteAllText(existing, "other-writer");

        var error = LegacyStartupDeviceToken.TryCopyLegacyIdentity(
            destination,
            _legacyDir,
            "wss://gateway.example/socket");

        Assert.Null(error);
        Assert.Equal("other-writer", File.ReadAllText(existing));
        Assert.False(File.Exists(Path.Combine(destination, LegacyStartupDeviceToken.BoundUrlFileName)));
    }

    private void WriteLegacyIdentity(string? operatorToken, string? nodeToken)
    {
        var identity = new DeviceIdentity(_legacyDir);
        identity.Initialize();
        if (operatorToken != null)
            identity.StoreDeviceTokenForRole("operator", operatorToken, ["operator.read"]);
        if (nodeToken != null)
            identity.StoreDeviceTokenForRole("node", nodeToken, ["node.connect"]);
    }

    private string DirectoryFor(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static GatewayRecord RecordWithWeakerTokens() => new()
    {
        Id = "gw-1",
        Url = "wss://gateway.example/socket",
        SharedGatewayToken = "shared",
        BootstrapToken = "boot"
    };
}
