using OpenClaw.Shared;
using OpenClaw.Connection;

namespace OpenClaw.Connection.Tests;

public class CredentialResolverTests
{
    private readonly MockDeviceIdentityReader _mockReader = new();
    private readonly CredentialResolver _resolver;

    public CredentialResolverTests()
    {
        _resolver = new CredentialResolver(_mockReader);
    }

    // ─── Operator resolution ───

    [Fact]
    public void ResolveOperator_PrefersDeviceToken_OverSharedAndBootstrap()
    {
        var record = new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            SharedGatewayToken = "shared",
            BootstrapToken = "boot"
        };
        _mockReader.OperatorToken = "paired-tok";

        var result = _resolver.ResolveOperator(record, "/id");

        Assert.NotNull(result);
        Assert.Equal("paired-tok", result.Token);
        Assert.False(result.IsBootstrapToken);
        Assert.Equal(CredentialResolver.SourceDeviceToken, result.Source);
    }

    [Fact]
    public void ResolveOperator_IgnoresDeviceToken_WhenLegacyBindingUrlDiffers()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ocwn-legacy-bind-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            LegacyStartupDeviceToken.StampBoundUrl(directory, "wss://old.example");
            _mockReader.OperatorToken = "paired-tok";
            _mockReader.NodeToken = "node-tok";
            var record = new GatewayRecord
            {
                Id = "gw-1",
                Url = "wss://new.example",
                SharedGatewayToken = "shared",
                BootstrapToken = "boot"
            };

            var result = _resolver.ResolveOperator(record, directory);
            var node = _resolver.ResolveNode(record, directory);

            Assert.Equal("shared", result!.Token);
            Assert.Equal(CredentialResolver.SourceSharedGatewayToken, result.Source);
            Assert.Equal("shared", node!.Token);
            Assert.Equal(CredentialResolver.SourceSharedGatewayToken, node.Source);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void ResolveOperator_KeepsDeviceToken_WhenLegacyBindingUrlMatches()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ocwn-legacy-bind-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            LegacyStartupDeviceToken.StampBoundUrl(directory, "wss://gateway.example");
            _mockReader.OperatorToken = "paired-tok";
            var record = new GatewayRecord
            {
                Id = "gw-1",
                Url = "WSS://Gateway.Example",
                SharedGatewayToken = "shared"
            };

            var result = _resolver.ResolveOperator(record, directory);

            Assert.Equal("paired-tok", result!.Token);
            Assert.Equal(CredentialResolver.SourceDeviceToken, result.Source);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void ResolveDetailed_ReportsUnreadableIdentity_WhenTheBindingCannotBeRead()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ocwn-legacy-bind-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, LegacyStartupDeviceToken.BoundUrlFileName));
        try
        {
            _mockReader.OperatorToken = "paired-tok";
            _mockReader.NodeToken = "node-tok";
            var record = new GatewayRecord
            {
                Id = "gw-1",
                Url = "wss://gateway.example",
                SharedGatewayToken = "shared"
            };

            var withShared = _resolver.ResolveOperatorDetailed(record, directory);
            var withoutFallback = _resolver.ResolveNodeDetailed(record with { SharedGatewayToken = null }, directory);

            Assert.Equal(GatewayCredentialResolutionStatus.Unreadable, withShared.PrimaryStatus);
            Assert.True(withShared.FallbackUsed);
            Assert.Equal(CredentialResolver.SourceSharedGatewayToken, withShared.Credential!.Source);
            Assert.Null(withoutFallback.Credential);
            Assert.Equal(GatewayCredentialResolutionStatus.Unreadable, withoutFallback.Status);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void ResolveOperator_FallsToSharedToken_WhenNoDeviceToken()
    {
        var record = new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            SharedGatewayToken = "shared",
            BootstrapToken = "boot"
        };
        _mockReader.OperatorToken = null;

        var result = _resolver.ResolveOperator(record, "/id");

        Assert.NotNull(result);
        Assert.Equal("shared", result.Token);
        Assert.False(result.IsBootstrapToken);
        Assert.Equal(CredentialResolver.SourceSharedGatewayToken, result.Source);
    }

    [Fact]
    public void TailscaleSignIn_NeverHandsTheSharedTokenToTheOperatorOrDashboard()
    {
        var record = new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://gateway.tail1.ts.net",
            SharedGatewayToken = "shared",
            OperatorAuthentication = OperatorAuthenticationMode.PersonalTailscale,
        };
        _mockReader.OperatorToken = null;

        var operatorResolution = _resolver.ResolveOperatorDetailed(record, "/id");
        Assert.Null(operatorResolution.Credential);
        // The user sees how to recover, not advice to add the shared token this mode ignores.
        Assert.Equal(
            $"No operator credential available. {CredentialResolver.PersonalSignInNeedsPairingDetail}",
            CredentialResolutionFailureFormatter.Format(ConnectionCredentialRole.Operator, operatorResolution));
        // The node connection keeps the shared token.
        Assert.Equal("shared", _resolver.ResolveNode(record, "/id")?.Token);

        var paired = new GatewayCredential("paired-tok", false, CredentialResolver.SourceDeviceToken);
        Assert.Equal(paired, InteractiveGatewayCredentialResolver.ResolveForAssistantMediaHttpSurface(record, paired));
    }

    [Fact]
    public void ResolveOperatorDetailed_SharedTokenOnly_IsResolvedNotFallback()
    {
        var record = new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            SharedGatewayToken = "shared",
            BootstrapToken = "boot"
        };
        _mockReader.OperatorToken = null;

        var result = _resolver.ResolveOperatorDetailed(record, "/id");

        Assert.NotNull(result.Credential);
        Assert.Equal("shared", result.Credential!.Token);
        Assert.Equal(CredentialResolver.SourceSharedGatewayToken, result.Credential.Source);
        Assert.Equal(GatewayCredentialResolutionStatus.Resolved, result.Status);
        Assert.False(result.FallbackUsed);
        Assert.False(result.Credential.FallbackUsed);
    }

    [Fact]
    public void ResolveOperator_FallsToBootstrap_WhenNoDeviceOrShared()
    {
        var record = new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            BootstrapToken = "boot"
        };
        _mockReader.OperatorToken = null;

        var result = _resolver.ResolveOperator(record, "/id");

        Assert.NotNull(result);
        Assert.Equal("boot", result.Token);
        Assert.True(result.IsBootstrapToken);
        Assert.Equal(CredentialResolver.SourceBootstrapToken, result.Source);
    }

    [Fact]
    public void ResolveOperator_ReturnsNull_WhenNoCredentials()
    {
        var record = new GatewayRecord { Id = "gw-1", Url = "wss://test" };
        _mockReader.OperatorToken = null;

        var result = _resolver.ResolveOperator(record, "/id");

        Assert.Null(result);
    }

    [Fact]
    public void ResolveOperatorDetailed_ReturnsMissing_WhenNoCredentials()
    {
        var record = new GatewayRecord { Id = "gw-1", Url = "wss://test" };
        _mockReader.OperatorToken = null;

        var result = _resolver.ResolveOperatorDetailed(record, "/id");

        Assert.Null(result.Credential);
        Assert.Equal(GatewayCredentialResolutionStatus.Missing, result.Status);
    }

    [Fact]
    public void ResolveOperatorDetailed_ReturnsCorrupt_WhenStoredTokenFileIsInvalidAndNoFallbackExists()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "openclaw-corrupt-token-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "device-key-ed25519.json"), "{ broken json");
            var resolver = new CredentialResolver(DeviceIdentityFileReader.Instance);
            var record = new GatewayRecord { Id = "gw-1", Url = "wss://test" };

            var result = resolver.ResolveOperatorDetailed(record, tempDir);

            Assert.Null(result.Credential);
            Assert.Equal(GatewayCredentialResolutionStatus.Corrupt, result.Status);
            Assert.Contains("corrupt", result.Detail, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    public void ResolveOperatorDetailed_ReturnsCorrupt_WhenStoredTokenFileHasWrongJsonShape(string json)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "openclaw-wrong-shape-token-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "device-key-ed25519.json"), json);
            var resolver = new CredentialResolver(DeviceIdentityFileReader.Instance);
            var record = new GatewayRecord { Id = "gw-1", Url = "wss://test" };

            var result = resolver.ResolveOperatorDetailed(record, tempDir);

            Assert.Null(result.Credential);
            Assert.Equal(GatewayCredentialResolutionStatus.Corrupt, result.Status);
            Assert.Contains("not a JSON object", result.Detail, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ResolveOperatorDetailed_FallsBack_WhenStoredTokenFileHasWrongJsonShapeAndSharedTokenExists()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "openclaw-wrong-shape-fallback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "device-key-ed25519.json"), "[]");
            var resolver = new CredentialResolver(DeviceIdentityFileReader.Instance);
            var record = new GatewayRecord
            {
                Id = "gw-1",
                Url = "wss://test",
                SharedGatewayToken = "shared"
            };

            var result = resolver.ResolveOperatorDetailed(record, tempDir);

            Assert.NotNull(result.Credential);
            Assert.Equal("shared", result.Credential!.Token);
            Assert.Equal(GatewayCredentialResolutionStatus.FallbackUsed, result.Status);
            Assert.Equal(GatewayCredentialResolutionStatus.Corrupt, result.PrimaryStatus);
            Assert.True(result.FallbackUsed);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ResolveOperatorDetailed_ReportsFallbackUsed_WhenStoredTokenIsCorruptAndSharedTokenExists()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "openclaw-fallback-token-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "device-key-ed25519.json"), "{ broken json");
            var resolver = new CredentialResolver(DeviceIdentityFileReader.Instance);
            var record = new GatewayRecord
            {
                Id = "gw-1",
                Url = "wss://test",
                SharedGatewayToken = "shared"
            };

            var result = resolver.ResolveOperatorDetailed(record, tempDir);

            Assert.NotNull(result.Credential);
            Assert.Equal("shared", result.Credential!.Token);
            Assert.Equal(CredentialResolver.SourceSharedGatewayToken, result.Credential.Source);
            Assert.Equal(GatewayCredentialResolutionStatus.FallbackUsed, result.Status);
            Assert.Equal(GatewayCredentialResolutionStatus.Corrupt, result.PrimaryStatus);
            Assert.True(result.FallbackUsed);
            Assert.True(result.Credential.FallbackUsed);
            Assert.Contains("corrupt", result.Detail, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ResolveOperatorDetailed_ReportsFallbackUsed_WhenStoredTokenIsUnreadableAndSharedTokenExists()
    {
        var reader = new MockDeviceIdentityReader
        {
            OperatorReadResult = DeviceTokenReadResult.Unreadable("access denied")
        };
        var resolver = new CredentialResolver(reader);
        var record = new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            SharedGatewayToken = "shared"
        };

        var result = resolver.ResolveOperatorDetailed(record, "/id");

        Assert.NotNull(result.Credential);
        Assert.Equal("shared", result.Credential!.Token);
        Assert.Equal(CredentialResolver.SourceSharedGatewayToken, result.Credential.Source);
        Assert.Equal(GatewayCredentialResolutionStatus.FallbackUsed, result.Status);
        Assert.Equal(GatewayCredentialResolutionStatus.Unreadable, result.PrimaryStatus);
        Assert.True(result.FallbackUsed);
        Assert.True(result.Credential.FallbackUsed);
        Assert.Contains("unreadable", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("access denied", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolveOperator_NeverDowngradesPairedDevice()
    {
        // Even if bootstrap is present, paired device token wins
        var record = new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            BootstrapToken = "boot"
        };
        _mockReader.OperatorToken = "paired-tok";

        var result = _resolver.ResolveOperator(record, "/id");

        Assert.NotNull(result);
        Assert.Equal("paired-tok", result.Token);
        Assert.False(result.IsBootstrapToken);
    }

    // ─── Node resolution ───

    [Fact]
    public void ResolveNode_PrefersNodeDeviceToken_OverSharedAndBootstrap()
    {
        var record = new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            SharedGatewayToken = "shared",
            BootstrapToken = "boot"
        };
        _mockReader.NodeToken = "node-paired-tok";

        var result = _resolver.ResolveNode(record, "/id");

        Assert.NotNull(result);
        Assert.Equal("node-paired-tok", result.Token);
        Assert.False(result.IsBootstrapToken);
        Assert.Equal(CredentialResolver.SourceNodeDeviceToken, result.Source);
    }

    [Fact]
    public void ResolveNode_FallsToSharedToken_WhenNoNodeToken()
    {
        var record = new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            SharedGatewayToken = "shared"
        };
        _mockReader.NodeToken = null;

        var result = _resolver.ResolveNode(record, "/id");

        Assert.NotNull(result);
        Assert.Equal("shared", result.Token);
        Assert.False(result.IsBootstrapToken);
    }

    [Fact]
    public void ResolveNode_FallsToBootstrap_WhenNoNodeOrShared()
    {
        var record = new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            BootstrapToken = "boot"
        };
        _mockReader.NodeToken = null;

        var result = _resolver.ResolveNode(record, "/id");

        Assert.NotNull(result);
        Assert.Equal("boot", result.Token);
        Assert.True(result.IsBootstrapToken);
    }

    [Fact]
    public void ResolveNodeDetailed_ReportsBootstrapRequired_WhenBootstrapTokenIsUsed()
    {
        var record = new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            BootstrapToken = "boot"
        };
        _mockReader.NodeToken = null;

        var result = _resolver.ResolveNodeDetailed(record, "/id");

        Assert.NotNull(result.Credential);
        Assert.Equal("boot", result.Credential!.Token);
        Assert.True(result.Credential.IsBootstrapToken);
        Assert.Equal(GatewayCredentialResolutionStatus.BootstrapRequired, result.Status);
        Assert.True(result.BootstrapRequired);
    }

    [Fact]
    public void ResolveNode_ReturnsNull_WhenNoCredentials()
    {
        var record = new GatewayRecord { Id = "gw-1", Url = "wss://test" };
        _mockReader.NodeToken = null;

        var result = _resolver.ResolveNode(record, "/id");

        Assert.Null(result);
    }

    [Fact]
    public void ResolveNode_NeverDowngradesPairedNode()
    {
        var record = new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            SharedGatewayToken = "shared",
            BootstrapToken = "boot"
        };
        _mockReader.NodeToken = "node-paired-tok";

        var result = _resolver.ResolveNode(record, "/id");

        Assert.Equal("node-paired-tok", result!.Token);
        Assert.False(result.IsBootstrapToken);
    }

    // ─── Edge cases ───

    [Fact]
    public void ResolveOperator_ThrowsOnNullRecord()
    {
        Assert.Throws<ArgumentNullException>(() => _resolver.ResolveOperator(null!, "/id"));
    }

    [Fact]
    public void ResolveNode_ThrowsOnNullRecord()
    {
        Assert.Throws<ArgumentNullException>(() => _resolver.ResolveNode(null!, "/id"));
    }

    [Fact]
    public void ResolveOperator_SkipsWhitespaceTokens()
    {
        var record = new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            SharedGatewayToken = "   ",
            BootstrapToken = "  "
        };
        _mockReader.OperatorToken = "  ";

        var result = _resolver.ResolveOperator(record, "/id");

        Assert.Null(result);
    }

    // ─── Mock ───

    private sealed class MockDeviceIdentityReader : IDeviceIdentityReader
    {
        public string? OperatorToken { get; set; }
        public string? NodeToken { get; set; }
        public DeviceTokenReadResult? OperatorReadResult { get; set; }
        public DeviceTokenReadResult? NodeReadResult { get; set; }

        public string? TryReadStoredDeviceToken(string dataPath) => OperatorToken;
        public string? TryReadStoredNodeDeviceToken(string dataPath) => NodeToken;
        public DeviceTokenReadResult ReadStoredDeviceToken(string dataPath) =>
            OperatorReadResult ?? IDeviceIdentityReaderExtensions.FromToken(OperatorToken);
        public DeviceTokenReadResult ReadStoredNodeDeviceToken(string dataPath) =>
            NodeReadResult ?? IDeviceIdentityReaderExtensions.FromToken(NodeToken);
    }

    private static class IDeviceIdentityReaderExtensions
    {
        public static DeviceTokenReadResult FromToken(string? token) =>
            string.IsNullOrWhiteSpace(token)
                ? DeviceTokenReadResult.Missing()
                : DeviceTokenReadResult.Resolved(token!);
    }
}
