using System.Text.Json;
using OpenClaw.Shared;
using OpenClaw.Connection;

namespace OpenClaw.Connection.Tests;

public class InteractiveGatewayCredentialResolverTests : IDisposable
{
    private readonly string _tempDir;
    private readonly GatewayRegistry _registry;
    private readonly MockDeviceIdentityReader _identityReader = new();

    public InteractiveGatewayCredentialResolverTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "OpenClaw.Tray.Tests", "InteractiveCred-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _registry = new GatewayRegistry(_tempDir);
    }

    public void Dispose()
    {
        // slopwatch-ignore: SW003 Test cleanup or fixture teardown is best-effort and must not hide the test outcome.
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void TryResolve_TailscaleSignIn_DoesNotFallBackToLegacySharedToken()
    {
        var record = new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://gateway.tail1.ts.net",
            SharedGatewayToken = "shared",
            OperatorAuthentication = OperatorAuthenticationMode.PersonalTailscale,
        };
        _registry.AddOrUpdate(record);
        _registry.SetActive(record.Id);

        var resolved = InteractiveGatewayCredentialResolver.TryResolve(
            _registry,
            _tempDir,
            _identityReader,
            record.Url,
            "legacy-shared",
            null,
            out var credential);

        Assert.False(resolved);
        Assert.Null(credential);
    }

    [Fact]
    public void TryResolve_UsesActiveGatewaySharedToken()
    {
        var record = new GatewayRecord
        {
            Id = "gw-1",
            Url = "ws://active:18789",
            SharedGatewayToken = "test-auth-token"
        };
        _registry.AddOrUpdate(record);
        _registry.SetActive(record.Id);

        var resolved = InteractiveGatewayCredentialResolver.TryResolve(
            _registry,
            _tempDir,
            _identityReader,
            "ws://legacy:18789",
            null,
            null,
            out var credential);

        Assert.True(resolved);
        Assert.NotNull(credential);
        Assert.Equal("ws://active:18789", credential!.GatewayUrl);
        Assert.Equal("test-auth-token", credential.Token);
        Assert.False(credential.IsBootstrapToken);
        Assert.Equal(CredentialResolver.SourceSharedGatewayToken, credential.Source);
    }

    [Fact]
    public void TryResolve_ManagedLoopbackUnknownOwner_DoesNotReturnTokenBearingCredential()
    {
        var record = new GatewayRecord
        {
            Id = "gw-local",
            Url = "ws://localhost:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            SharedGatewayToken = "test-auth-token"
        };
        _registry.AddOrUpdate(record);
        _registry.SetActive(record.Id);

        var resolved = InteractiveGatewayCredentialResolver.TryResolve(
            _registry,
            _tempDir,
            _identityReader,
            record.Url,
            null,
            null,
            authorizeCredential: (_, _) => false,
            out var credential);

        Assert.False(resolved);
        Assert.Null(credential);
    }

    [Fact]
    public void TryResolve_NativeGatewayWithoutAuthorizationDoesNotReturnCredential()
    {
        var record = new GatewayRecord
        {
            Id = "native", Url = "ws://127.0.0.1:18789",
            NativePackageFamilyName = "OpenClaw.Gateway_test",
            SharedGatewayToken = "shared",
        };
        _registry.AddOrUpdate(record);
        _registry.SetActive(record.Id);

        Assert.False(InteractiveGatewayCredentialResolver.TryResolve(
            _registry, _tempDir, _identityReader, record.Url, null, null, out var credential));
        Assert.Null(credential);
    }

    [Fact]
    public void TryResolve_NativeGatewayDoesNotFallBackToUnmarkedLegacyRecord()
    {
        var record = new GatewayRecord
        {
            Id = "native", Url = "ws://127.0.0.1:18789",
            NativePackageFamilyName = "OpenClaw.Gateway_test",
        };
        _registry.AddOrUpdate(record);
        _registry.SetActive(record.Id);

        Assert.False(InteractiveGatewayCredentialResolver.TryResolve(
            _registry, _tempDir, _identityReader, record.Url, "legacy", null,
            (_, _) => true, out var credential));
        Assert.Null(credential);
    }

    [Fact]
    public void TryResolve_LegacyLoopbackUnknownOwner_DoesNotReturnTokenBearingCredential()
    {
        var resolved = InteractiveGatewayCredentialResolver.TryResolve(
            registry: null,
            settingsDirectory: _tempDir,
            identityReader: _identityReader,
            effectiveGatewayUrl: "ws://localhost:18789",
            legacyToken: "gateway-token",
            legacyBootstrapToken: null,
            authorizeCredential: (_, _) => false,
            out var credential);

        Assert.False(resolved);
        Assert.Null(credential);
    }

    [Fact]
    public void TryResolve_PreservesBootstrapPairingState()
    {
        var record = new GatewayRecord
        {
            Id = "gw-1",
            Url = "ws://active:18789",
            BootstrapToken = "test-token-placeholder"
        };
        _registry.AddOrUpdate(record);
        _registry.SetActive(record.Id);

        var resolved = InteractiveGatewayCredentialResolver.TryResolve(
            _registry,
            _tempDir,
            _identityReader,
            "ws://active:18789",
            null,
            null,
            out var credential);

        Assert.True(resolved);
        Assert.NotNull(credential);
        Assert.Equal("test-token-placeholder", credential!.Token);
        Assert.True(credential.IsBootstrapToken);
        Assert.Equal(CredentialResolver.SourceBootstrapToken, credential.Source);
    }

    [Fact]
    public void TryResolve_PrefersSharedGatewayTokenOverDeviceTokenForHttpSurfaces()
    {
        var record = new GatewayRecord
        {
            Id = "gw-1",
            Url = "ws://active:18789",
            SharedGatewayToken = "test-auth-token"
        };
        _registry.AddOrUpdate(record);
        _registry.SetActive(record.Id);
        _identityReader.OperatorToken = "test-auth-token";

        var resolved = InteractiveGatewayCredentialResolver.TryResolve(
            _registry,
            _tempDir,
            _identityReader,
            "ws://active:18789",
            null,
            null,
            out var credential);

        Assert.True(resolved);
        Assert.NotNull(credential);
        Assert.Equal("test-auth-token", credential!.Token);
        Assert.False(credential.IsBootstrapToken);
        Assert.Equal(CredentialResolver.SourceSharedGatewayToken, credential.Source);
    }

    [Fact]
    public void TryResolve_FallsBackToLegacySettingsWhenNoRegistryIsActive()
    {
        var resolved = InteractiveGatewayCredentialResolver.TryResolve(
            _registry,
            _tempDir,
            _identityReader,
            "ws://legacy:18789",
            "gateway-token",
            null,
            out var credential);

        Assert.True(resolved);
        Assert.NotNull(credential);
        Assert.Equal("ws://legacy:18789", credential!.GatewayUrl);
        Assert.Equal("gateway-token", credential.Token);
        Assert.False(credential.IsBootstrapToken);
        Assert.Equal(CredentialResolver.SourceSharedGatewayToken, credential.Source);
    }

    [Fact]
    public void TryResolve_UsesDeviceTokenFromTheUrlDirectory()
    {
        const string urlA = "wss://gateway.example/routeA";
        const string urlB = "wss://gateway.example/routeB";
        var record = new GatewayRecord { Id = "gw-1", Url = urlB };
        _registry.AddOrUpdate(record);
        _registry.SetActive(record.Id);

        var root = _registry.GetIdentityDirectory(record.Id);
        Directory.CreateDirectory(root);
        var stamped = new DeviceIdentity(root);
        stamped.Initialize();
        stamped.StoreDeviceTokenForRole("operator", "token-a", ["operator.read"]);
        LegacyStartupDeviceToken.StampBoundUrl(root, urlA);

        var realm = LegacyStartupDeviceToken.SelectIdentityDirectory(root, urlB);
        var paired = new DeviceIdentity(realm);
        paired.Initialize();
        paired.StoreDeviceTokenForRole("operator", "token-b", ["operator.read"]);

        var legacyDir = Path.Combine(_tempDir, "legacy-settings");
        Directory.CreateDirectory(legacyDir);
        var legacy = new DeviceIdentity(legacyDir);
        legacy.Initialize();
        legacy.StoreDeviceTokenForRole("operator", "token-a", ["operator.read"]);

        var resolved = InteractiveGatewayCredentialResolver.TryResolve(
            _registry,
            legacyDir,
            DeviceIdentityFileReader.Instance,
            urlB,
            null,
            null,
            out var credential);

        Assert.True(resolved);
        Assert.Equal("token-b", credential!.Token);
        Assert.Equal(CredentialResolver.SourceDeviceToken, credential.Source);
    }

    [Fact]
    public void TryResolve_ExistingRecord_DoesNotUseUnstampedLegacyToken()
    {
        const string urlA = "wss://gateway.example/routeA";
        const string urlB = "wss://gateway.example/routeB";
        var record = new GatewayRecord { Id = "gw-1", Url = urlB };
        _registry.AddOrUpdate(record);
        _registry.SetActive(record.Id);

        var root = _registry.GetIdentityDirectory(record.Id);
        Directory.CreateDirectory(root);
        var stamped = new DeviceIdentity(root);
        stamped.Initialize();
        stamped.StoreDeviceTokenForRole("operator", "token-a", ["operator.read"]);
        LegacyStartupDeviceToken.StampBoundUrl(root, urlA);

        var legacyDir = Path.Combine(_tempDir, "legacy-settings");
        Directory.CreateDirectory(legacyDir);
        var legacy = new DeviceIdentity(legacyDir);
        legacy.Initialize();
        legacy.StoreDeviceTokenForRole("operator", "token-a", ["operator.read"]);

        var resolved = InteractiveGatewayCredentialResolver.TryResolve(
            _registry,
            legacyDir,
            DeviceIdentityFileReader.Instance,
            urlB,
            null,
            null,
            out var credential);

        Assert.False(resolved);
        Assert.Null(credential);
    }

    [Fact]
    public void TryResolve_UnreadableBindingReturnsNoCredential()
    {
        const string url = "wss://gateway.example/socket";
        var record = new GatewayRecord { Id = "gw-1", Url = url };
        _registry.AddOrUpdate(record);
        _registry.SetActive(record.Id);
        var root = _registry.GetIdentityDirectory(record.Id);
        Directory.CreateDirectory(Path.Combine(root, LegacyStartupDeviceToken.BoundUrlFileName));
        _identityReader.OperatorToken = "paired-tok";

        var resolved = InteractiveGatewayCredentialResolver.TryResolve(
            _registry,
            _tempDir,
            _identityReader,
            url,
            "legacy-shared",
            null,
            out var credential);

        Assert.False(resolved);
        Assert.Null(credential);
        Assert.Null(_identityReader.LastOperatorPath);
    }

    [Fact]
    public void TryResolve_UrlLessLegacyIdentityDoesNotBindToDefaultGateway()
    {
        _identityReader.OperatorToken = "test-auth-token";

        var resolved = InteractiveGatewayCredentialResolver.TryResolve(
            _registry,
            _tempDir,
            _identityReader,
            effectiveGatewayUrl: null,
            legacyToken: null,
            legacyBootstrapToken: null,
            out var credential);

        Assert.False(resolved);
        Assert.Null(credential);
        Assert.Null(_identityReader.LastOperatorPath);
    }

    private sealed class MockDeviceIdentityReader : IDeviceIdentityReader
    {
        public string? OperatorToken { get; set; }
        public string? LastOperatorPath { get; private set; }

        public string? TryReadStoredDeviceToken(string dataPath)
        {
            LastOperatorPath = dataPath;
            return OperatorToken;
        }

        public string? TryReadStoredNodeDeviceToken(string dataPath) => null;
    }
}
