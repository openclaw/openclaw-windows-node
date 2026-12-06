using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenClaw.Shared;
using OpenClaw.Shared.Telemetry;
using OpenClaw.Connection;
using OpenClaw.Connection.NativeGateway;
using OpenClaw.TestSupport;
using OpenClaw.TestSupport.Gateway;

namespace OpenClaw.Connection.Tests;

public class GatewayConnectionManagerTests : IDisposable
{
    // Hang guard for one event-driven step; only absorbs CI scheduling delay.
    private static readonly TimeSpan StepTimeout =
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_TEST_GATEWAY_STEP_TIMEOUT_SECONDS"), out var stepSeconds) && stepSeconds > 0
            ? TimeSpan.FromSeconds(stepSeconds) : TimeSpan.FromSeconds(15);

    [Fact]
    public async Task GatewayUpdateDefersAutomaticRepairButAllowsReconnectUntilTheSameRunFinishes()
    {
        const string gatewayId = "managed";
        var runId = Guid.NewGuid().ToString();
        var otherRunId = Guid.NewGuid().ToString();
        SetupGateway(gatewayId, "ws://localhost:18789");
        _resolver.OperatorCredential = new GatewayCredential("token", false, "test");
        await _manager.ConnectAsync(gatewayId);
        var client = Assert.Single(_factory.CreatedClients).DataClient;
        var processMessage = typeof(OpenClawGatewayClient).GetMethod(
            "ProcessMessage", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(processMessage);

        void PublishUpdate(string id, string status, long revision) =>
            processMessage.Invoke(client, [JsonSerializer.Serialize(new
            {
                type = "event",
                @event = "update.run.changed",
                payload = new { runId = id, phase = "restarting", status, updatedAtMs = revision }
            })]);

        void PublishShutdown(object payload) =>
            processMessage.Invoke(client, [JsonSerializer.Serialize(new
            {
                type = "event",
                @event = "shutdown",
                payload
            })]);

        PublishShutdown(new { reason = "gateway restarting", restartExpectedMs = 1500 });
        Assert.True(_manager.IsAutomaticGatewayRepairAllowed(gatewayId));
        PublishShutdown(new { reason = "gateway restarting", restartExpectedMs = 1500, updateRunId = runId });
        Assert.False(_manager.IsAutomaticGatewayRepairAllowed(gatewayId));
        PublishUpdate(runId, "running", 100);
        Assert.True(_manager.IsAutomaticReconnectAllowed(gatewayId));
        Assert.False(_manager.IsAutomaticGatewayRepairAllowed(gatewayId));
        Assert.True(_manager.IsAutomaticGatewayRepairAllowed("another-gateway"));

        PublishUpdate(otherRunId, "failed", 101);
        PublishUpdate(runId, "succeeded", 99);
        Assert.False(_manager.IsAutomaticGatewayRepairAllowed(gatewayId));

        PublishUpdate(runId, "succeeded", 102);
        PublishUpdate(runId, "running", 100);
        PublishShutdown(new { reason = "gateway restarting", restartExpectedMs = 1500, updateRunId = runId });
        Assert.True(_manager.IsAutomaticGatewayRepairAllowed(gatewayId));
    }

    [Fact]
    public async Task GatewayUpdate_ReconcilesTransientReceiptFailureWithoutAnotherHandshake()
    {
        const string gatewayId = "gateway-update-receipt";
        const string runId = "b69f3fe7-4546-4cf6-8f02-dbc7d10d6437";
        var token = Guid.NewGuid().ToString("N");
        await using var server = await FixtureGatewayServer.StartAsync(
            GatewayScenario.CreateUpdateRestart(runId, firstReceiptUnavailable: true), token);
        SetupGateway(gatewayId, server.Endpoint.ToString());
        _resolver.OperatorCredential = new GatewayCredential(
            token, false, CredentialResolver.SourceSharedGatewayToken);
        using var manager = new GatewayConnectionManager(
            _resolver, new GatewayClientFactory(), _registry, NullLogger.Instance);
        var handshakes = 0;
        manager.OperatorClientChanged += (_, change) =>
        {
            if (change.NewClient is { } client)
                client.HandshakeSucceeded += (_, _) => Interlocked.Increment(ref handshakes);
        };

        await manager.ConnectAsync(gatewayId);
        await WaitUntilAsync(() => Volatile.Read(ref handshakes) == 1);
        await server.PublishUpdateRestartAsync(runId);
        await WaitUntilAsync(() => !manager.IsAutomaticGatewayRepairAllowed(gatewayId));
        await server.CloseConnectionsAsync();
        await WaitUntilAsync(() => manager.IsAutomaticGatewayRepairAllowed(gatewayId));

        Assert.Equal(2, Volatile.Read(ref handshakes));
        Assert.Collection(server.Requests.Where(request => request.Method == "update.runs.get"),
            request => Assert.NotEqual("ok", request.Outcome),
            request => Assert.Equal("ok", request.Outcome));
    }

    [Fact]
    public async Task GatewayUpdate_ReconnectWithoutRunningReceiptRestoresCrashRepair()
    {
        const string gatewayId = "gateway-update-unknown-receipt";
        var token = Guid.NewGuid().ToString("N");
        await using var server = await FixtureGatewayServer.StartAsync(
            GatewayScenario.CreateUpdateRestart(Guid.NewGuid().ToString()), token);
        SetupGateway(gatewayId, server.Endpoint.ToString());
        _resolver.OperatorCredential = new GatewayCredential(
            token, false, CredentialResolver.SourceSharedGatewayToken);
        using var manager = new GatewayConnectionManager(
            _resolver, new GatewayClientFactory(), _registry, NullLogger.Instance);
        var handshakes = 0;
        manager.OperatorClientChanged += (_, change) =>
        {
            if (change.NewClient is { } client)
                client.HandshakeSucceeded += (_, _) => Interlocked.Increment(ref handshakes);
        };

        await manager.ConnectAsync(gatewayId);
        await WaitUntilAsync(() => Volatile.Read(ref handshakes) == 1);
        // The reconnected Gateway has no receipt for this run, so it cannot confirm the update
        // is still running. A later outage must take the crash path.
        await server.PublishUpdateRestartAsync(Guid.NewGuid().ToString());
        await WaitUntilAsync(() => !manager.IsAutomaticGatewayRepairAllowed(gatewayId));
        await server.CloseConnectionsAsync();
        await WaitUntilAsync(() => manager.IsAutomaticGatewayRepairAllowed(gatewayId));

        Assert.Equal(2, Volatile.Read(ref handshakes));
        Assert.Single(server.Requests, request => request.Method == "update.runs.get");
    }

    [Fact]
    public async Task GatewayUpdateThatDoesNotReturnFallsBackToCrashRepair()
    {
        const string gatewayId = "managed";
        var clock = new ManualClock();
        SetupGateway(gatewayId, "ws://localhost:18789");
        _resolver.OperatorCredential = new GatewayCredential("token", false, "test");
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, clock: clock);
        await manager.ConnectAsync(gatewayId);
        var client = Assert.Single(_factory.CreatedClients).DataClient;
        typeof(OpenClawGatewayClient)
            .GetMethod("ProcessMessage", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(client, [JsonSerializer.Serialize(new
            {
                type = "event",
                @event = "shutdown",
                payload = new { reason = "gateway restarting", restartExpectedMs = 1500, updateRunId = Guid.NewGuid().ToString() }
            })]);

        clock.UtcNow += GatewayConnectionManager.GatewayUpdateRestartWindow - TimeSpan.FromSeconds(1);
        Assert.False(manager.IsAutomaticGatewayRepairAllowed(gatewayId));
        clock.UtcNow += TimeSpan.FromSeconds(1);
        Assert.True(manager.IsAutomaticGatewayRepairAllowed(gatewayId));
    }

    private sealed class ManualClock : IClock
    {
        public DateTime UtcNow { get; set; } = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    }

    [Fact]
    public async Task ManagedWslUpdateReconnectRechecksTransientOwnershipBeforeUsingSharedCredentials()
    {
        const string gatewayId = "managed-update";
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = gatewayId,
            Url = "ws://localhost:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            SharedGatewayToken = "shared-token",
        });
        _registry.SetActive(gatewayId);
        _resolver.OperatorCredential = new GatewayCredential(
            "shared-token", false, CredentialResolver.SourceSharedGatewayToken);
        var owned = new GatewayEndpointProvenance(
            GatewayEndpointProvenanceKind.ExpectedManagedGateway, 18789, ProcessId: 42);
        var provenance = owned;
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            endpointProvenanceProbe: (_, _) => Task.FromResult(provenance));

        await manager.ConnectAsync(gatewayId);
        var client = Assert.Single(_factory.CreatedClients).DataClient;
        var reconnect = client.ReconnectAuthorizationAsync!;
        var changed = new GatewayEndpointProvenance(GatewayEndpointProvenanceKind.UnknownListener, 18789,
            FailureReason: GatewayEndpointProvenanceFailureReason.ListenerSnapshotChanged);
        provenance = changed;
        Assert.False((await reconnect(CancellationToken.None)).Retryable);

        var processMessage = typeof(OpenClawGatewayClient).GetMethod(
            "ProcessMessage", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(processMessage);
        processMessage.Invoke(client, [JsonSerializer.Serialize(new
        {
            type = "event",
            @event = "shutdown",
            payload = new { reason = "gateway restarting", restartExpectedMs = 1500, updateRunId = Guid.NewGuid().ToString() }
        })]);

        foreach (var transient in new[]
        {
            changed,
            changed with { FailureReason = GatewayEndpointProvenanceFailureReason.ManagedGatewayOwnerNotListening },
            new GatewayEndpointProvenance(GatewayEndpointProvenanceKind.NoListener, 18789),
        })
        {
            provenance = transient;
            var decision = await reconnect(CancellationToken.None);
            Assert.False(decision.Allowed);
            Assert.True(decision.Retryable);
            Assert.Equal(GatewayErrorKind.Network, decision.FailureKind);
            var handshake = await client.HandshakeAuthorizationAsync!(CancellationToken.None);
            Assert.False(handshake.Allowed);
            Assert.False(handshake.Retryable);
        }

        provenance = changed with { FailureReason = GatewayEndpointProvenanceFailureReason.None };
        var conflict = await reconnect(CancellationToken.None);
        Assert.False(conflict.Allowed);
        Assert.False(conflict.Retryable);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, conflict.FailureKind);
        provenance = owned;
        Assert.True((await reconnect(CancellationToken.None)).Allowed);
    }

    [Fact]
    public async Task PublishedClientBindingRemainsTheOriginalRegistryTargetAfterLaterSwitch()
    {
        SetupGateway("binding-first", "wss://first.example");
        _registry.AddOrUpdate(new GatewayRecord { Id = "binding-next", Url = "wss://next.example" });
        _resolver.OperatorCredential = new GatewayCredential("token", false, "test");
        var events = new List<OperatorClientChangedEventArgs>();
        _manager.OperatorClientChanged += (_, args) => events.Add(args);
        await _manager.ConnectAsync("binding-first");
        var original = Assert.Single(events, args => args.NewClient is not null);
        await _manager.SwitchGatewayAsync("binding-next");
        Assert.Equal("binding-next", _manager.CurrentSnapshot.GatewayId);
        Assert.Equal("binding-first", original.GatewayRecordId);
        Assert.NotSame(original.NewClient, _manager.OperatorClient);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UserDisconnect_RemovedNativeGateway_RecordsPinnedIntentAndStopsRuntime(bool stopFailsFirst)
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            nativeGatewayRuntime: runtime, reconnectDelay: _ => Task.CompletedTask);
        await manager.ConnectAsync();
        var attempt = ((INodeLifecycleSource)manager).CaptureGatewayAttempt();
        _registry.RemoveAndSave("native");
        Assert.Null(_registry.ActiveGatewayId);

        if (stopFailsFirst)
        {
            runtime.StopException = new IOException("Native stop failed");
            await Assert.ThrowsAsync<IOException>(() => manager.DisconnectByUserAsync("native"));
            Assert.Null(manager.OperatorClient);
            Assert.True(runtime.Running);
            runtime.StopException = null;
        }

        await manager.DisconnectByUserAsync("native");
        await InvokeScheduledOperatorReconnect(manager, attempt, postBootstrap: false)
            .WaitAsync(StepTimeout);

        Assert.False(manager.IsAutomaticReconnectAllowed("native"));
        Assert.False(runtime.Running);
        Assert.Equal(stopFailsFirst ? 2 : 1, runtime.StopCount);
        Assert.Single(_factory.CreatedClients);
        Assert.Null(manager.OperatorClient);
        Assert.Equal(RoleConnectionState.Idle, manager.CurrentSnapshot.OperatorState);
    }

    [Fact]
    public async Task UserDisconnect_RemovedNativeGatewayAfterIdentityFailure_StopsRetainedRuntime()
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        _resolver.OperatorResolution = new(null, GatewayCredentialResolutionStatus.Corrupt);
        await manager.ReconnectAsync();
        Assert.Null(manager.OperatorClient);
        Assert.True(runtime.Running);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.OperatorState);
        _registry.RemoveAndSave("native");

        await manager.DisconnectByUserAsync("native");

        Assert.False(manager.IsAutomaticReconnectAllowed("native"));
        Assert.False(runtime.Running);
        Assert.Equal(1, runtime.StopCount);
        Assert.Equal(RoleConnectionState.Idle, manager.CurrentSnapshot.OperatorState);
    }

    [Fact]
    public async Task UserDisconnect_RemovedGatewayQueuedBehindSwitch_PreservesReplacementAndItsIntent()
    {
        SetupGateway("removed", "wss://removed.example");
        _registry.AddOrUpdate(new GatewayRecord { Id = "replacement", Url = "wss://replacement.example" });
        _resolver.OperatorCredential = new GatewayCredential("token", false, "test");
        await _manager.ConnectAsync("removed");
        _registry.RemoveAndSave("removed");
        var semaphore = Assert.IsType<SemaphoreSlim>(
            typeof(GatewayConnectionManager).GetField(
                "_transitionSemaphore",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!.GetValue(_manager));

        await semaphore.WaitAsync();
        Task switchGateway;
        Task disconnect;
        try
        {
            switchGateway = _manager.SwitchGatewayAsync("replacement");
            disconnect = _manager.DisconnectByUserAsync("removed");
            Assert.False(switchGateway.IsCompleted);
            Assert.False(disconnect.IsCompleted);
        }
        finally
        {
            semaphore.Release();
        }

        await Task.WhenAll(switchGateway, disconnect).WaitAsync(StepTimeout);

        Assert.Equal("replacement", _registry.ActiveGatewayId);
        Assert.NotNull(_manager.OperatorClient);
        Assert.Equal(RoleConnectionState.Connecting, _manager.CurrentSnapshot.OperatorState);
        Assert.False(_manager.IsAutomaticReconnectAllowed("removed"));
        Assert.True(_manager.IsAutomaticReconnectAllowed("replacement"));
        Assert.Equal(2, _factory.CreatedClients.Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ScheduledOperatorReconnect_QueuedBehindDisconnect_DoesNotReviveGateway(
        bool postBootstrap,
        bool snapshotDisconnect)
    {
        SetupGateway("gw-queued", "wss://queued.example");
        _resolver.OperatorCredential = new GatewayCredential("token", false, "test");
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: _ => Task.CompletedTask);
        await manager.ConnectAsync("gw-queued");
        var attempt = ((INodeLifecycleSource)manager).CaptureGatewayAttempt();
        var snapshot = manager.CurrentSnapshot;
        var semaphore = Assert.IsType<SemaphoreSlim>(
            typeof(GatewayConnectionManager).GetField(
                "_transitionSemaphore",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!.GetValue(manager));

        await semaphore.WaitAsync();
        Task disconnect;
        Task reconnect;
        try
        {
            disconnect = snapshotDisconnect
                ? manager.DisconnectIfCurrentAsync(snapshot)
                : manager.DisconnectAsync();
            reconnect = InvokeScheduledOperatorReconnect(manager, attempt, postBootstrap);
            Assert.False(disconnect.IsCompleted);
            Assert.False(reconnect.IsCompleted);
        }
        finally
        {
            semaphore.Release();
        }

        await Task.WhenAll(disconnect, reconnect).WaitAsync(StepTimeout);

        Assert.Single(_factory.CreatedClients);
        Assert.Null(manager.OperatorClient);
        Assert.Equal(RoleConnectionState.Idle, manager.CurrentSnapshot.OperatorState);
        Assert.Equal("gw-queued", _registry.ActiveGatewayId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScheduledOperatorReconnect_CurrentAttempt_ReconnectsWithoutDeadlock(bool postBootstrap)
    {
        SetupGateway("gw-current", "wss://current.example");
        _resolver.OperatorCredential = new GatewayCredential("token", false, "test");
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: _ => Task.CompletedTask);
        await manager.ConnectAsync("gw-current");

        await InvokeScheduledOperatorReconnect(
            manager,
            ((INodeLifecycleSource)manager).CaptureGatewayAttempt(),
            postBootstrap).WaitAsync(StepTimeout);

        Assert.Equal(2, _factory.CreatedClients.Count);
        Assert.NotNull(manager.OperatorClient);
        Assert.Equal("gw-current", _registry.ActiveGatewayId);
    }

    private static Task InvokeScheduledOperatorReconnect(
        GatewayConnectionManager manager,
        GatewayAttemptStamp attempt,
        bool postBootstrap)
    {
        var method = typeof(GatewayConnectionManager).GetMethod(
            "ScheduleOperatorReconnectAsync",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!;
        return (Task)method.Invoke(manager,
            [new OperatorReconnectRequest(attempt, postBootstrap
                ? OperatorReconnectReason.PostBootstrapHandoff
                : OperatorReconnectReason.OperatorTokenMismatch)])!;
    }

    [Fact]
    public async Task RegistrySettlementCannotDisconnectANewerConnectionSnapshot()
    {
        var before = _manager.CurrentSnapshot;
        SetupGateway("settlement-new", "wss://new.example");
        _resolver.OperatorCredential = new GatewayCredential("token", false, "test");
        await _manager.ConnectAsync("settlement-new");
        var current = _manager.CurrentSnapshot;
        Assert.False(await _manager.DisconnectIfCurrentAsync(before));
        Assert.Same(current, _manager.CurrentSnapshot);
        Assert.True(await _manager.DisconnectIfCurrentAsync(current));
    }

    [Fact]
    public async Task DisconnectIfCurrentAsync_DisconnectsWhenADeviceIdUpdateReplacesTheSnapshot()
    {
        SetupGateway("settlement-same", "wss://same.example");
        _resolver.OperatorCredential = new GatewayCredential("token", false, "test");
        await _manager.ConnectAsync("settlement-same");
        var current = _manager.CurrentSnapshot;
        await InvokeHandshakeSucceededAsync(_manager);
        Assert.NotSame(current, _manager.CurrentSnapshot);
        Assert.Equal(current.GatewayId, _manager.CurrentSnapshot.GatewayId);
        Assert.Equal(current.GatewayUrl, _manager.CurrentSnapshot.GatewayUrl);

        Assert.True(await _manager.DisconnectIfCurrentAsync(current));
        Assert.Equal(RoleConnectionState.Idle, _manager.CurrentSnapshot.OperatorState);
    }

    [Fact]
    public async Task DisconnectIfCurrentAsync_PreservesANewerConnectionToTheSameGateway()
    {
        SetupGateway("settlement-same", "wss://same.example");
        _resolver.OperatorCredential = new GatewayCredential("token", false, "test");
        await _manager.ConnectAsync("settlement-same");
        var beforeReconnect = _manager.CurrentSnapshot;

        await _manager.ReconnectAsync();
        var current = _manager.CurrentSnapshot;
        var client = _manager.OperatorClient;
        Assert.NotNull(client);
        Assert.NotSame(beforeReconnect, current);
        Assert.Equal(beforeReconnect.GatewayId, current.GatewayId);
        Assert.Equal(beforeReconnect.GatewayUrl, current.GatewayUrl);

        Assert.False(await _manager.DisconnectIfCurrentAsync(beforeReconnect));
        Assert.Same(current, _manager.CurrentSnapshot);
        Assert.Same(client, _manager.OperatorClient);
        Assert.True(await _manager.DisconnectIfCurrentAsync(current));
    }

    [Fact]
    public async Task DisconnectIfCurrentAsync_PreservesANewerNodeOnlyConnection()
    {
        SetupGateway("settlement-node", "wss://node.example");
        _resolver.NodeCredential = new("node-token", false, CredentialResolver.SourceNodeDeviceToken);
        var node = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nodeConnector: node);
        await manager.ConnectNodeOnlyAsync("settlement-node");
        var beforeReconnect = manager.CurrentSnapshot;

        await manager.ConnectNodeOnlyAsync("settlement-node");
        var current = manager.CurrentSnapshot;
        Assert.Equal(2, node.ConnectCount);
        Assert.False(await manager.DisconnectIfCurrentAsync(beforeReconnect));
        Assert.Same(current, manager.CurrentSnapshot);
        Assert.True(await manager.DisconnectIfCurrentAsync(current));
    }

    [Fact]
    public async Task DisconnectIfCurrentAsync_AcceptsOnlyThePostDisconnectObservation()
    {
        SetupGateway("settlement-disconnect", "wss://disconnect.example");
        _resolver.OperatorCredential = new("token", false, "test");
        await _manager.ConnectAsync("settlement-disconnect");
        var beforeDisconnect = _manager.CurrentSnapshot;

        await _manager.DisconnectAsync();
        var current = _manager.CurrentSnapshot;
        Assert.False(await _manager.DisconnectIfCurrentAsync(beforeDisconnect));
        Assert.Same(current, _manager.CurrentSnapshot);
        Assert.True(await _manager.DisconnectIfCurrentAsync(current));
    }

    [Fact]
    public async Task DisconnectIfCurrentAsync_RetriesFailedNativeTeardownWithoutAReplacementConnection()
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime { StopException = new IOException("Native stop failed") };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        SetupGateway("replacement", "wss://replacement.example");

        await Assert.ThrowsAsync<IOException>(() => manager.DisconnectAsync());
        var current = manager.CurrentSnapshot;
        Assert.True(runtime.Running);
        runtime.StopException = null;

        Assert.True(await manager.DisconnectIfCurrentAsync(current));
        Assert.False(runtime.Running);
        Assert.Equal(2, runtime.StopCount);
    }

    [Fact]
    public async Task NativeRecovery_ProductionAuthorizerDoesNotDowngradeAtUnownedManualLoopback()
    {
        var path = Path.Combine(_tempDir, "saved-native");
        var saved = new DeviceIdentity(path);
        saved.Initialize();
        saved.StoreDeviceTokenForRole("operator", "revoked");
        using var copy = new GatewayValidationIdentity(path);
        var record = new GatewayRecord { Id = "manual", Url = "ws://127.0.0.1:18789", SharedGatewayToken = "fallback" };
        var explicitCheck = await _manager.AuthorizeValidationCredentialHandshakeAsync(record,
            new("fallback", false, CredentialResolver.SourceSharedGatewayToken), null, null, null, CancellationToken.None);
        Assert.True(explicitCheck.Allowed);
        var attempts = 0;
        var validator = new GatewayConnectionValidator(new CredentialResolver(DeviceIdentityFileReader.Instance),
            () => throw new InvalidOperationException("No SSH"),
            _manager.AuthorizeValidationCredentialHandshakeAsync, NullLogger.Instance,
            (_, _) =>
            {
                attempts++;
                return Task.FromResult(GatewayConnectionValidator.AuthenticationFailure("AUTH_DEVICE_TOKEN_MISMATCH"));
            });
        Assert.Equal(SetupCodeOutcome.ConnectionFailed,
            (await validator.ValidateAsync(record, copy, new HashSet<int>(), CancellationToken.None)).Outcome);
        Assert.Equal(1, attempts);
        Assert.Equal("revoked", DeviceIdentity.TryReadStoredDeviceToken(copy.DirectoryPath));
        Assert.Equal("revoked", DeviceIdentity.TryReadStoredDeviceToken(path));
    }

    private readonly string _tempDir;
    private readonly GatewayRegistry _registry;
    private readonly MockCredentialResolver _resolver;
    private readonly MockClientFactory _factory;
    private readonly GatewayConnectionManager _manager;

    public GatewayConnectionManagerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "openclaw-mgr-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _registry = new GatewayRegistry(_tempDir);
        _resolver = new MockCredentialResolver();
        _factory = new MockClientFactory();
        _manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance);
    }

    public void Dispose()
    {
        _manager.Dispose();
        // slopwatch-ignore: SW003 Test cleanup or fixture teardown is best-effort and must not hide the test outcome.
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void InitialState_IsIdle()
    {
        Assert.Equal(OverallConnectionState.Idle, _manager.CurrentSnapshot.OverallState);
        Assert.Null(_manager.OperatorClient);
        Assert.Null(_manager.ActiveGatewayUrl);
    }

    private void SetupNativeGateway()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "native",
            Url = "ws://127.0.0.1:18789",
            IsLocal = true,
            NativePackageFamilyName = "OpenClaw.Gateway_test",
        });
        _registry.SetActive("native");
        _resolver.OperatorCredential = new("operator-token", false, CredentialResolver.SourceDeviceToken);
        _resolver.NodeCredential = new("node-token", false, CredentialResolver.SourceNodeDeviceToken);
    }

    [Fact]
    public async Task NativeGateway_StartsAndInspectsBeforeCredentialHandoff()
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime
        {
            BeforeEnsure = () => Assert.Empty(_factory.CreatedCredentials),
            BeforeInspect = () => Assert.Empty(_factory.CreatedCredentials),
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            endpointProvenanceProbe: (_, _) => throw new InvalidOperationException("Native must not probe WSL"),
            nativeGatewayRuntime: runtime);

        await manager.ConnectAsync();

        Assert.Single(_factory.CreatedCredentials);
        Assert.Equal(1, runtime.StartCount);
        Assert.True(runtime.InspectCount > 0);
    }

    [Theory]
    [InlineData(GatewayEndpointProvenanceKind.UnknownListener)]
    [InlineData(GatewayEndpointProvenanceKind.NotApplicable)]
    [InlineData(GatewayEndpointProvenanceKind.NoListener)]
    public async Task NativeGateway_UnownedEndpointBlocksEveryCredential(GatewayEndpointProvenanceKind kind)
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime { Kind = kind };
        var node = new CountingNodeConnector();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            nodeConnector: node, nativeGatewayRuntime: runtime);

        await manager.ConnectAsync();
        Assert.Empty(_factory.CreatedCredentials);
        Assert.Equal(OverallConnectionState.Error, manager.CurrentSnapshot.OverallState);
        await manager.ConnectNodeOnlyAsync();
        Assert.Equal(0, node.ConnectCount);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.NodeState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeGateway_UnavailableRuntimeBlocksCredentials(bool runtimeThrows)
    {
        SetupNativeGateway();
        var runtime = runtimeThrows
            ? new FakeNativeGatewayRuntime { StartException = new InvalidOperationException("package unavailable") }
            : null;
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);

        await manager.ConnectAsync();

        Assert.Empty(_factory.CreatedCredentials);
        Assert.Equal(GatewayErrorKind.Network, manager.CurrentSnapshot.OperatorErrorKind);
        Assert.Contains("native Gateway", manager.CurrentSnapshot.OperatorError);
    }

    [Fact]
    public async Task NativeGateway_StartPortConflictPreservesErrorKindAndWithholdsCredentials()
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = new NativeGatewayListenerException(new(
                GatewayEndpointProvenanceKind.UnknownListener, 18789,
                Detail: "Another process owns the native Gateway port."))
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        Assert.Empty(_factory.CreatedCredentials);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, manager.CurrentSnapshot.OperatorErrorKind);
        Assert.Contains("Another process", manager.CurrentSnapshot.OperatorError);
    }

    // #2452: Companion can start while clawctl is still bringing the package Gateway up.
    [Fact]
    public async Task NativeGateway_RetryableInitialDenialConnectsAutomaticallyOnceOwnershipIsVerified()
    {
        SetupNativeGateway();
        var delay = new GatedRetryDelay();
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = new NativeGatewayContractException(
                "The package-managed Gateway is not running on Companion's selected port.",
                awaitingExternalLifecycle: true),
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);

        await manager.ConnectAsync();

        Assert.Empty(_factory.CreatedCredentials);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.OperatorState);
        await WaitUntilAsync(() => delay.CallCount == 1);
        // Still settling: the retry must re-verify ownership before any credential is sent.
        delay.Release();
        await WaitUntilAsync(() => delay.CallCount == 2);
        Assert.Empty(_factory.CreatedCredentials);

        runtime.StartException = null;
        delay.Release();

        await WaitUntilAsync(() => _factory.CreatedCredentials.Count == 1);
        Assert.Equal(RoleConnectionState.Connecting, manager.CurrentSnapshot.OperatorState);
        Assert.Equal(1, runtime.StartCount);
        Assert.True(runtime.InspectCount > 0);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], delay.Delays);
    }

    [Fact]
    public async Task NativeGateway_RetryableInitialDenialStopsAfterBoundedAttempts()
    {
        SetupNativeGateway();
        var delays = new List<TimeSpan>();
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: d => { lock (delays) delays.Add(d); return Task.CompletedTask; },
            nativeGatewayRuntime: runtime);

        await manager.ConnectAsync();

        await WaitUntilAsync(() =>
            manager.Diagnostics.GetAll().Any(e => e.Message.Contains("Stopped automatic endpoint verification retries")));
        lock (delays)
            Assert.Equal(
                [2, 4, 8, 16, 30],
                delays.Select(d => (int)d.TotalSeconds));
        Assert.Empty(_factory.CreatedCredentials);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.OperatorState);
    }

    [Theory]
    [InlineData("owned-start-failed")]
    [InlineData("unattributed-listener")]
    [InlineData("readiness-timeout")]
    public async Task NativeGateway_TerminalInitialDenialDoesNotScheduleRetry(string cause)
    {
        SetupNativeGateway();
        var delay = new GatedRetryDelay();
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = cause switch
            {
                "owned-start-failed" => new NativeGatewayContractException("not running"),
                "readiness-timeout" => new TimeoutException("status read"),
                _ => null,
            },
            Kind = cause == "unattributed-listener"
                ? GatewayEndpointProvenanceKind.UnknownListener
                : GatewayEndpointProvenanceKind.ExpectedManagedGateway,
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);

        // A retry is scheduled synchronously inside the denied connect, so none can appear later.
        await manager.ConnectAsync();

        Assert.Equal(0, delay.CallCount);
        Assert.Empty(_factory.CreatedCredentials);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.OperatorState);
    }

    [Fact]
    public async Task NativeGateway_ReconnectIfCurrentReportsRetryableDenialWithoutBackgroundRetry()
    {
        SetupNativeGateway();
        var delay = new GatedRetryDelay();
        var runtime = new FakeNativeGatewayRuntime();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        Assert.Single(_factory.CreatedClients);

        runtime.StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true);
        var launched = await manager.ReconnectIfCurrentAsync("native");

        // The caller reports this outcome itself, so no hidden retry may connect later.
        Assert.False(launched);
        Assert.Equal(0, delay.CallCount);
        Assert.Single(_factory.CreatedClients);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.OperatorState);
    }

    [Theory]
    [InlineData("user-disconnect", 0)]
    [InlineData("gateway-switch", 0)]
    [InlineData("newer-connect", 0)]
    [InlineData("cancellation", 0)]
    [InlineData("dispose", 0)]
    [InlineData("user-disconnect", 2)]
    [InlineData("gateway-switch", 2)]
    [InlineData("newer-connect", 2)]
    [InlineData("cancellation", 2)]
    [InlineData("dispose", 2)]
    [InlineData("user-disconnect", 3)]
    [InlineData("gateway-switch", 3)]
    [InlineData("newer-connect", 3)]
    [InlineData("cancellation", 3)]
    [InlineData("dispose", 3)]
    [InlineData("reconnect", 0)]
    [InlineData("reconnect", 2)]
    [InlineData("reconnect", 3)]
    [InlineData("disconnect", 2)]
    [InlineData("disconnect", 3)]
    [InlineData("setup-code", 2)]
    [InlineData("setup-code", 3)]
    [InlineData("shared-token", 2)]
    [InlineData("shared-token", 3)]
    [InlineData("node-only", 2)]
    [InlineData("node-only", 3)]
    [InlineData("cancellable-connect", 2)]
    [InlineData("cancellable-connect", 3)]
    // blockAt: 0 abandons during the backoff; 2 and 3 block the retry's endpoint preflight and its
    // later HTTP-credential preflight, both while the retry holds the transition semaphore.
    public async Task NativeGateway_InitialRetryIsAbandonedWhenIntentChanges(string change, int blockAt)
    {
        var inFlight = blockAt != 0;
        // These changes run their own connect, which must replace the abandoned retry.
        var connectsAgain = change is "newer-connect" or "cancellable-connect" or "reconnect";

        SetupNativeGateway();
        _registry.AddOrUpdate(new GatewayRecord { Id = "remote", Url = "wss://remote.example:443" });
        var delay = new GatedRetryDelay();
        var ensureCount = 0;
        var retryPreflightEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new FakeNativeGatewayRuntime
        {
            BeforeEnsure = () => Interlocked.Increment(ref ensureCount),
            // The retry's preflight models a native readiness wait that only ends on cancellation.
            DuringEnsure = async ct =>
            {
                if (inFlight && Volatile.Read(ref ensureCount) == blockAt)
                {
                    retryPreflightEntered.TrySetResult();
                    await neverReady.Task.WaitAsync(ct);
                }
            },
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
        };
        var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);
        using var cts = new CancellationTokenSource();
        using var newerCaller = new CancellationTokenSource();
        try
        {
            await manager.ConnectAsync(null, cts.Token);
            await WaitUntilAsync(() => delay.CallCount == 1);
            Assert.Equal(1, ensureCount);
            var retry = manager.EndpointAuthorizationRetryCompletion;
            if (inFlight)
            {
                runtime.StartException = null;
                delay.Release();
                await retryPreflightEntered.Task.WaitAsync(StepTimeout);
            }
            else
            {
                runtime.StartException = null;
            }

            // Each change must complete promptly even while the retry holds the transition semaphore.
            var changeTask = change switch
            {
                "user-disconnect" => manager.DisconnectByUserAsync(),
                "gateway-switch" => manager.SwitchGatewayAsync("remote"),
                "newer-connect" => manager.ConnectAsync(),
                "cancellable-connect" => manager.ConnectAsync(null, newerCaller.Token),
                "reconnect" => manager.ReconnectAsync(),
                "disconnect" => manager.DisconnectAsync(),
                "setup-code" => manager.ApplySetupCodeAsync(
                    BuildSetupCode("wss://remote.example:443", "bootstrap-token")),
                "shared-token" => manager.ConnectWithSharedTokenAsync(
                    "wss://remote.example:443", "shared-token"),
                "node-only" => manager.ConnectNodeOnlyAsync("remote"),
                "cancellation" => Task.Run(cts.Cancel),
                _ => manager.DisposeAsync().AsTask(),
            };
            await changeTask.WaitAsync(StepTimeout);
            var ensuresAfterChange = Volatile.Read(ref ensureCount);
            if (!inFlight)
                delay.Release();
            await retry.WaitAsync(StepTimeout);

            // The abandoned retry adds no ownership verification after the change.
            Assert.Equal(ensuresAfterChange, ensureCount);
            if (!connectsAgain)
                Assert.Equal(inFlight ? blockAt : 1, ensureCount);
            Assert.Equal(
                connectsAgain ? 1 : 0,
                _factory.CreatedGatewayUrls.Count(url => url == "ws://127.0.0.1:18789"));
            Assert.Equal(1, delay.CallCount);
            if (change == "cancellation")
                Assert.NotEqual(RoleConnectionState.Connecting, manager.CurrentSnapshot.OperatorState);
            if (change != "dispose")
            {
                Assert.Contains(manager.Diagnostics.GetAll(),
                    e => e.Message == "Cancelled the pending endpoint verification retry");
            }
        }
        finally
        {
            if (change != "dispose")
                await manager.DisposeAsync();
        }
    }

    // The retry only covers unattended startup. Any user command takes ownership of the outcome,
    // so it supersedes the retry even when the command itself is then rejected.
    [Theory]
    [InlineData("disconnect-other-gateway")]
    [InlineData("switch-to-missing-record")]
    [InlineData("node-only-to-missing-record")]
    [InlineData("connect-to-missing-record")]
    [InlineData("failed-shared-token-validation")]
    [InlineData("connect-cancelled-while-waiting")]
    [InlineData("invalid-setup-code")]
    [InlineData("shared-token-with-invalid-url")]
    public async Task NativeGateway_RejectedUserCommandStillSupersedesPendingInitialRetry(string command)
    {
        SetupNativeGateway();
        _registry.AddOrUpdate(new GatewayRecord { Id = "remote", Url = "wss://remote.example:443" });
        var delay = new GatedRetryDelay();
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);

        await manager.ConnectAsync();
        await WaitUntilAsync(() => delay.CallCount == 1);
        runtime.StartException = null;
        var retry = manager.EndpointAuthorizationRetryCompletion;
        switch (command)
        {
            case "disconnect-other-gateway":
                await manager.DisconnectByUserAsync("remote");
                break;
            case "switch-to-missing-record":
                await manager.SwitchGatewayAsync("missing");
                break;
            case "node-only-to-missing-record":
                await manager.ConnectNodeOnlyAsync("missing");
                break;
            case "connect-to-missing-record":
                await manager.ConnectAsync("missing");
                break;
            case "invalid-setup-code":
                Assert.Equal(SetupCodeOutcome.InvalidCode,
                    (await manager.ApplySetupCodeAsync("not-a-setup-code")).Outcome);
                break;
            case "shared-token-with-invalid-url":
                Assert.Equal(SetupCodeOutcome.InvalidUrl,
                    (await manager.ConnectWithSharedTokenAsync("ftp://bad", "shared-token")).Outcome);
                break;
            case "failed-shared-token-validation":
            {
                // A paired record is validated before replacement; with no SSH tunnel manager the
                // validation fails under the transition semaphore and nothing is committed.
                var identity = new DeviceIdentity(_registry.GetIdentityDirectory("remote"), NullLogger.Instance);
                identity.Initialize();
                identity.StoreDeviceTokenForRole("operator", "paired-token");
                var result = await manager.ConnectWithSharedTokenAsync(
                    "wss://remote.example:443",
                    "replacement-token",
                    new SshTunnelConfig("user", "host.example", 443, 45678));
                Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
                Assert.False(result.GatewayCommitted);
                break;
            }
            case "connect-cancelled-while-waiting":
            {
                var semaphore = Assert.IsType<SemaphoreSlim>(
                    typeof(GatewayConnectionManager).GetField(
                        "_transitionSemaphore",
                        System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.NonPublic)!.GetValue(manager));
                await semaphore.WaitAsync();
                try
                {
                    using var caller = new CancellationTokenSource();
                    var waiting = manager.ConnectAsync(null, caller.Token);
                    Assert.False(waiting.IsCompleted);
                    caller.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(StepTimeout));
                }
                finally
                {
                    semaphore.Release();
                }
                break;
            }
        }
        delay.Release();
        await retry.WaitAsync(StepTimeout);

        Assert.Empty(_factory.CreatedGatewayUrls);
        Assert.Equal(1, delay.CallCount);
        Assert.Contains(manager.Diagnostics.GetAll(),
            e => e.Message == "Cancelled the pending endpoint verification retry");
    }

    // The generation, active-gateway and intent guards must hold without the retry token.
    [Fact]
    public async Task NativeGateway_PendingInitialRetryIsAbandonedWhenActiveGatewayChangesElsewhere()
    {
        SetupNativeGateway();
        _registry.AddOrUpdate(new GatewayRecord { Id = "remote", Url = "wss://remote.example:443" });
        var delay = new GatedRetryDelay();
        var ensureCount = 0;
        var runtime = new FakeNativeGatewayRuntime
        {
            BeforeEnsure = () => Interlocked.Increment(ref ensureCount),
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);

        await manager.ConnectAsync();
        await WaitUntilAsync(() => delay.CallCount == 1);
        runtime.StartException = null;
        _registry.SetActive("remote");
        var retry = manager.EndpointAuthorizationRetryCompletion;
        delay.Release();
        await retry.WaitAsync(StepTimeout);

        Assert.Equal(1, ensureCount);
        Assert.Empty(_factory.CreatedCredentials);
        Assert.Contains(manager.Diagnostics.GetAll(),
            e => e.Message == "Cancelled the pending endpoint verification retry");
    }

    // A selection change that bypasses the retry token while the retry's preflight is running must
    // still stop it at handoff, so the old Gateway's client is never published, and the abandoned
    // attempt's span still closes although the operator is not in Connecting.
    [Fact]
    public async Task NativeGateway_ActiveGatewayChangedDuringRetryPreflightDoesNotPublishAClient()
    {
        SetupNativeGateway();
        _registry.AddOrUpdate(new GatewayRecord { Id = "remote", Url = "wss://remote.example:443" });
        var delay = new GatedRetryDelay();
        var ensureCount = 0;
        var runtime = new FakeNativeGatewayRuntime
        {
            BeforeEnsure = () =>
            {
                if (Interlocked.Increment(ref ensureCount) == 2)
                    _registry.SetActive("remote");
            },
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
        };
        using var activities = new ActivityCollector();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);

        await manager.ConnectAsync();
        await WaitUntilAsync(() => delay.CallCount == 1);
        runtime.StartException = null;
        var retry = manager.EndpointAuthorizationRetryCompletion;
        delay.Release();
        await retry.WaitAsync(StepTimeout);

        Assert.True(ensureCount >= 2);
        Assert.Empty(_factory.CreatedClients);
        Assert.Empty(_factory.CreatedCredentials);
        Assert.Contains(manager.Diagnostics.GetAll(),
            e => e.Message == "Cancelled the pending endpoint verification retry");
        Assert.Contains(activities.GetStopped(), activity =>
            activity.OperationName == GatewayConnectionManager.OperatorReconnectSpanName &&
            activity.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName())?.ToString() == "canceled");
    }

    // A cancellation claims the retry before it signals the retry token. A retry that starts in that
    // window must keep its original epoch, so a fast retryable denial cannot arm a successor that
    // the cancellation never sees.
    [Fact]
    public async Task NativeGateway_RetryStartingAsItIsCancelledDoesNotArmASuccessor()
    {
        SetupNativeGateway();
        var delay = new GatedRetryDelay();
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);

        await manager.ConnectAsync();
        await WaitUntilAsync(() => delay.CallCount == 1);
        var retry = manager.EndpointAuthorizationRetryCompletion;
        manager.EndpointAuthorizationRetryCancelling = () =>
        {
            manager.EndpointAuthorizationRetryCancelling = null;
            // The retry runs its whole attempt, and is denied again, before its token is signalled.
            delay.Release();
            Assert.True(retry.Wait(StepTimeout));
        };
        Assert.Equal(SetupCodeOutcome.InvalidCode,
            (await manager.ApplySetupCodeAsync("not-a-setup-code")).Outcome);
        await manager.EndpointAuthorizationRetryCompletion.WaitAsync(StepTimeout);

        Assert.Equal(1, delay.CallCount);
        Assert.Empty(_factory.CreatedCredentials);
    }

    // A rejected command that arrives while the retry is constructing its client must still stop
    // it: the retry hands off only when it publishes, so the client is discarded unconnected.
    [Fact]
    public async Task NativeGateway_RejectedCommandDuringRetryClientConstructionDiscardsTheClient()
    {
        SetupNativeGateway();
        var delay = new GatedRetryDelay();
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);
        SetupCodeOutcome? rejected = null;
        _factory.OnCreated = () =>
        {
            _factory.OnCreated = null;
            rejected = manager.ApplySetupCodeAsync("not-a-setup-code").GetAwaiter().GetResult().Outcome;
        };

        await manager.ConnectAsync();
        await WaitUntilAsync(() => delay.CallCount == 1);
        runtime.StartException = null;
        var retry = manager.EndpointAuthorizationRetryCompletion;
        delay.Release();
        await retry.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.InvalidCode, rejected);
        var client = Assert.Single(_factory.CreatedClients);
        Assert.True(client.IsDisposed);
        Assert.Equal(0, client.ConnectCalls);
        Assert.NotEqual(RoleConnectionState.Connecting, manager.CurrentSnapshot.OperatorState);
    }

    // A selection change during the retry's client construction bypasses the retry token, so
    // publication must recheck it: the client for the deselected Gateway is never published.
    [Fact]
    public async Task NativeGateway_ActiveGatewayChangedDuringRetryClientConstructionDiscardsTheClient()
    {
        SetupNativeGateway();
        _registry.AddOrUpdate(new GatewayRecord { Id = "remote", Url = "wss://remote.example:443" });
        var delay = new GatedRetryDelay();
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);
        _factory.OnCreated = () =>
        {
            _factory.OnCreated = null;
            _registry.SetActive("remote");
        };
        var publishedAny = false;
        manager.OperatorClientChanged += (_, e) => publishedAny |= e.NewClient is not null;

        await manager.ConnectAsync();
        await WaitUntilAsync(() => delay.CallCount == 1);
        runtime.StartException = null;
        var retry = manager.EndpointAuthorizationRetryCompletion;
        delay.Release();
        await retry.WaitAsync(StepTimeout);

        var client = Assert.Single(_factory.CreatedClients);
        Assert.False(publishedAny);
        Assert.True(client.IsDisposed);
        Assert.Equal(0, client.ConnectCalls);
        Assert.NotEqual(RoleConnectionState.Connecting, manager.CurrentSnapshot.OperatorState);
    }

    // An intent change that lands just as the retry's final ownership preflight succeeds must
    // still win: the retry abandons instead of publishing a client, and a newer connect proceeds.
    [Fact]
    public async Task NativeGateway_RetryCancelledAsItsLastPreflightSucceedsDoesNotPublishAClient()
    {
        SetupNativeGateway();
        // No interactive HTTP credential, so the endpoint preflight is the retry's last one.
        _resolver.OperatorCredential = new("operator-token", false, CredentialResolver.SourceSharedGatewayToken);
        var delay = new GatedRetryDelay();
        Task? newerConnect = null;
        var ensureCount = 0;
        var runtime = new FakeNativeGatewayRuntime
        {
            BeforeEnsure = () => Interlocked.Increment(ref ensureCount),
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);
        // Recorded synchronously after the retry's last cancellation check and before its handoff.
        manager.Diagnostics.EventRecorded += (_, e) =>
        {
            if (e.Message == "Interactive HTTP credential was unavailable" && newerConnect is null)
                newerConnect = manager.ConnectAsync();
        };

        await manager.ConnectAsync();
        await WaitUntilAsync(() => delay.CallCount == 1);
        runtime.StartException = null;
        var retry = manager.EndpointAuthorizationRetryCompletion;
        delay.Release();
        await retry.WaitAsync(StepTimeout);
        await newerConnect!.WaitAsync(StepTimeout);

        // Initial, retry, then the newer connect's own preflight: the newer connect made the client.
        Assert.Equal(3, Volatile.Read(ref ensureCount));
        Assert.Equal(["ws://127.0.0.1:18789"], _factory.CreatedGatewayUrls);
        Assert.Contains(manager.Diagnostics.GetAll(),
            e => e.Message == "Cancelled the pending endpoint verification retry");
    }

    // A switch that starts before the initial connect arms its retry must still supersede it.
    [Fact]
    public async Task NativeGateway_SwitchBeforeRetryIsArmedStillCancelsIt()
    {
        SetupNativeGateway();
        _registry.AddOrUpdate(new GatewayRecord { Id = "remote", Url = "wss://remote.example:443" });
        var delay = new GatedRetryDelay();
        var ensureEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseEnsure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ensureCount = 0;
        var runtime = new FakeNativeGatewayRuntime
        {
            BeforeEnsure = () => Interlocked.Increment(ref ensureCount),
            DuringEnsure = async _ =>
            {
                ensureEntered.TrySetResult();
                await releaseEnsure.Task;
            },
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);

        var connect = manager.ConnectAsync();
        await ensureEntered.Task.WaitAsync(StepTimeout);
        var switchTask = manager.SwitchGatewayAsync("remote");
        releaseEnsure.SetResult();
        await connect.WaitAsync(StepTimeout);
        await switchTask.WaitAsync(StepTimeout);

        // Never released: only the switch's cancellation can end the armed retry.
        await manager.EndpointAuthorizationRetryCompletion.WaitAsync(StepTimeout);
        Assert.Equal(1, Volatile.Read(ref ensureCount));
        Assert.DoesNotContain("ws://127.0.0.1:18789", _factory.CreatedGatewayUrls);
    }

    // A connect whose wait is cancelled never acquires the transition lock, so its arrival alone
    // must stop the startup connect ahead of it from arming a retry.
    [Fact]
    public async Task NativeGateway_ConnectCancelledWhileWaitingStopsStartupFromArmingRetry()
    {
        SetupNativeGateway();
        var delay = new GatedRetryDelay();
        var ensureEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseEnsure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ensureCount = 0;
        var runtime = new FakeNativeGatewayRuntime
        {
            BeforeEnsure = () => Interlocked.Increment(ref ensureCount),
            DuringEnsure = async _ =>
            {
                ensureEntered.TrySetResult();
                await releaseEnsure.Task;
            },
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);

        var startup = manager.ConnectAsync();
        await ensureEntered.Task.WaitAsync(StepTimeout);
        using var userCts = new CancellationTokenSource();
        var userConnect = manager.ConnectAsync(null, userCts.Token);
        userCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => userConnect.WaitAsync(StepTimeout));
        releaseEnsure.SetResult();
        await startup.WaitAsync(StepTimeout);
        delay.Release();
        await manager.EndpointAuthorizationRetryCompletion.WaitAsync(StepTimeout);

        Assert.Equal(0, delay.CallCount);
        Assert.Equal(1, Volatile.Read(ref ensureCount));
        Assert.Empty(_factory.CreatedGatewayUrls);
        Assert.DoesNotContain(manager.Diagnostics.GetAll(),
            e => e.Message.StartsWith("Retrying endpoint verification", StringComparison.Ordinal));
    }

    // A connect queued on the transition lock ahead of a cancelled dispatch's unwind must not be
    // refused by the Connecting state that unwind is about to clear.
    [Fact]
    public async Task NativeGateway_ConnectQueuedBeforeCancelledDispatchUnwindStillConnects()
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: new GatedRetryDelay().DelayAsync, nativeGatewayRuntime: runtime);
        using var caller = new CancellationTokenSource();
        Task? newer = null;
        _factory.OnCreated = () =>
        {
            if (newer is not null)
                return;
            newer = manager.ConnectAsync();
            caller.Cancel();
        };

        await manager.ConnectAsync(null, caller.Token);
        await newer!.WaitAsync(StepTimeout);

        Assert.Equal(2, _factory.CreatedClients.Count);
        Assert.True(_factory.CreatedClients[0].IsDisposed);
        await WaitUntilAsync(() => _factory.CreatedClients[1].ConnectCalls == 1);
        Assert.Equal(RoleConnectionState.Connecting, manager.CurrentSnapshot.OperatorState);
    }

    // A shared-token connect reports its own result, so a retryable denial must not keep retrying
    // after the command has already returned ConnectionFailed.
    [Fact]
    public async Task NativeGateway_SharedTokenConnectDoesNotArmRetry()
    {
        SetupNativeGateway();
        var delay = new GatedRetryDelay();
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);

        var result = await manager.ConnectWithSharedTokenAsync("ws://127.0.0.1:18789", "shared-token");

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        await manager.EndpointAuthorizationRetryCompletion.WaitAsync(StepTimeout);
        Assert.Equal(0, delay.CallCount);
        Assert.Empty(_factory.CreatedCredentials);
        Assert.DoesNotContain(manager.Diagnostics.GetAll(),
            e => e.Message.Contains("Retrying endpoint verification", StringComparison.Ordinal));
    }

    // The setup code's forced bootstrap credential applies only to its own attempt, so a retry
    // armed there would reconnect with the stored device credential instead.
    [Fact]
    public async Task NativeGateway_FailedSetupCodeDoesNotArmRetry()
    {
        SetupNativeGateway();
        var delay = new GatedRetryDelay();
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);

        var result = await manager.ApplySetupCodeAsync(
            BuildSetupCode("ws://127.0.0.1:18789", "bootstrap-token"));

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        await manager.EndpointAuthorizationRetryCompletion.WaitAsync(StepTimeout);
        Assert.Equal(0, delay.CallCount);
        Assert.Empty(_factory.CreatedCredentials);
        Assert.DoesNotContain(manager.Diagnostics.GetAll(),
            e => e.Message.Contains("Retrying endpoint verification", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NativeGateway_EachRetryDisposesItsOwnCancellationSource()
    {
        SetupNativeGateway();
        var sources = new List<CancellationTokenSource>();
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: _ => Task.CompletedTask, nativeGatewayRuntime: runtime);
        manager.EndpointAuthorizationRetrySourceCreated = s => { lock (sources) sources.Add(s); };

        await manager.ConnectAsync();
        await WaitUntilAsync(() =>
            manager.Diagnostics.GetAll().Any(e => e.Message.Contains("Stopped automatic endpoint verification retries")));
        await manager.EndpointAuthorizationRetryCompletion.WaitAsync(StepTimeout);

        CancellationTokenSource[] created;
        lock (sources) created = [.. sources];
        Assert.Equal(5, created.Length);
        Assert.Equal(created.Length, created.Distinct().Count());
        Assert.All(created, s => Assert.Throws<ObjectDisposedException>(() => s.Token));
    }

    // Each retry links to the original caller, not to a disposed predecessor.
    [Fact]
    public async Task NativeGateway_CallerCancellationStillReachesALaterRetry()
    {
        SetupNativeGateway();
        var delay = new GatedRetryDelay();
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);
        using var caller = new CancellationTokenSource();

        await manager.ConnectAsync(null, caller.Token);
        await WaitUntilAsync(() => delay.CallCount == 1);
        delay.Release();
        await WaitUntilAsync(() => delay.CallCount == 2);
        runtime.StartException = null;
        caller.Cancel();

        await manager.EndpointAuthorizationRetryCompletion.WaitAsync(StepTimeout);
        Assert.Empty(_factory.CreatedCredentials);
    }

    // Caller cancellation after the retry publishes its client but before dispatch must withdraw
    // that client instead of leaving it in Connecting, where a newer connect would be refused.
    [Fact]
    public async Task NativeGateway_CallerCancellationAfterRetryHandoffUnwindsThePublishedClient()
    {
        SetupNativeGateway();
        var delay = new GatedRetryDelay();
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);
        using var caller = new CancellationTokenSource();
        EventHandler<OperatorClientChangedEventArgs> cancelOnPublish = (_, e) =>
        {
            if (e.NewClient is not null)
                caller.Cancel();
        };
        manager.OperatorClientChanged += cancelOnPublish;

        await manager.ConnectAsync(null, caller.Token);
        await WaitUntilAsync(() => delay.CallCount == 1);
        runtime.StartException = null;
        delay.Release();
        await manager.EndpointAuthorizationRetryCompletion.WaitAsync(StepTimeout);

        var client = Assert.Single(_factory.CreatedClients);
        Assert.True(caller.IsCancellationRequested);
        await WaitUntilAsync(() => client.IsDisposed);
        await WaitUntilAsync(() => manager.CurrentSnapshot.OperatorState != RoleConnectionState.Connecting);
        Assert.Equal(0, client.ConnectCalls);
        Assert.Contains(manager.Diagnostics.GetAll(),
            e => e.Message == "Cancelled connect withdrew its operator client");

        // The unwound state accepts a fresh connect.
        manager.OperatorClientChanged -= cancelOnPublish;
        await manager.ConnectAsync();
        Assert.Equal(2, _factory.CreatedClients.Count);
        await WaitUntilAsync(() => _factory.CreatedClients[1].ConnectCalls == 1);
    }

    // The retry's own source is disposed when its attempt ends; the connection it handed off must
    // stay linked to the original caller, as a direct connect is.
    [Fact]
    public async Task NativeGateway_CallerCancellationReachesTheConnectionARetryHandedOff()
    {
        SetupNativeGateway();
        var delay = new GatedRetryDelay();
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            reconnectDelay: delay.DelayAsync, nativeGatewayRuntime: runtime);
        using var caller = new CancellationTokenSource();

        await manager.ConnectAsync(null, caller.Token);
        await WaitUntilAsync(() => delay.CallCount == 1);
        runtime.StartException = null;
        delay.Release();
        await manager.EndpointAuthorizationRetryCompletion.WaitAsync(StepTimeout);
        var client = Assert.Single(_factory.CreatedClients);
        await WaitUntilAsync(() => client.ConnectCalls == 1);
        Assert.False(client.LastConnectToken.IsCancellationRequested);

        caller.Cancel();

        Assert.True(client.LastConnectToken.IsCancellationRequested);
    }

    private sealed class GatedRetryDelay
    {
        private readonly SemaphoreSlim _released = new(0);
        private readonly List<TimeSpan> _delays = [];
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);
        public TimeSpan[] Delays { get { lock (_delays) return [.. _delays]; } }

        public async Task DelayAsync(TimeSpan delay)
        {
            lock (_delays) _delays.Add(delay);
            Interlocked.Increment(ref _callCount);
            await _released.WaitAsync().ConfigureAwait(false);
        }

        public void Release() => _released.Release();
    }

    [Fact]
    public async Task NativeGateway_NodeOnlyStartsBeforeNodeCredentialHandoff()
    {
        SetupNativeGateway();
        _resolver.OperatorCredential = null;
        var node = new CountingNodeConnector();
        var runtime = new FakeNativeGatewayRuntime { BeforeEnsure = () => Assert.Equal(0, node.ConnectCount) };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            nodeConnector: node, nativeGatewayRuntime: runtime);

        await manager.ConnectNodeOnlyAsync();

        Assert.Equal(1, node.ConnectCount);
        Assert.Equal(1, runtime.StartCount);
        Assert.Empty(_factory.CreatedCredentials);
    }

    [Fact]
    public async Task NativeGateway_UnavailableInspectionIsNetworkFailureNotPortConflict()
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime
        {
            Kind = GatewayEndpointProvenanceKind.UnknownListener,
            FailureReason = GatewayEndpointProvenanceFailureReason.InspectionUnavailable
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        Assert.Empty(_factory.CreatedCredentials);
        Assert.Equal(GatewayErrorKind.Network, manager.CurrentSnapshot.OperatorErrorKind);
    }

    [Theory]
    [InlineData(GatewayEndpointProvenanceFailureReason.InspectionUnavailable)]
    [InlineData(GatewayEndpointProvenanceFailureReason.ProcessIdentityUnavailable)]
    public async Task NativeGateway_AuthRecoveryCompletesWithNetworkErrorWhenInspectionUnavailable(
        GatewayEndpointProvenanceFailureReason reason)
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        runtime.Kind = GatewayEndpointProvenanceKind.UnknownListener;
        runtime.FailureReason = reason;

        _factory.CreatedClients[0].SimulateConnectionFailure(GatewayErrorKind.DeviceTokenMismatch);
        _factory.CreatedClients[0].SimulateAuthFailed("AUTH_DEVICE_TOKEN_MISMATCH");

        await WaitUntilAsync(() => manager.CurrentSnapshot.OperatorState == RoleConnectionState.Error);
        Assert.Equal(GatewayErrorKind.Network, manager.CurrentSnapshot.OperatorErrorKind);
        Assert.Single(_factory.CreatedClients);
        await manager.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task NativeGateway_AuthRecoveryHandlesWinRtResolverFailure()
    {
        await VerifyNativeInspectionFailureRecoveryAsync(resolverFailure: true);
    }

    [Fact]
    public async Task NativeGateway_AuthRecoveryHandlesSerializedUnknownPackageStatus()
    {
        await VerifyNativeInspectionFailureRecoveryAsync(resolverFailure: false);
    }

    private async Task VerifyNativeInspectionFailureRecoveryAsync(bool resolverFailure)
    {
        SetupNativeGateway();
        const string family = "OpenClaw.Gateway_123456789abcd";
        var record = _registry.GetById("native")! with
        {
            NativePackageFamilyName = family,
            NativeRuntimeContract = NativeGatewayPackageClient.IsolatedContract
        };
        _registry.AddOrUpdate(record);
        string aliases = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", family);
        var package = new NativeGatewayPackage(family, "2026.9.5.5",
            Path.Combine(aliases, "openclaw.exe"), Path.Combine(aliases, "clawctl.exe"));
        bool failInspection = false;
        var packageResolver = new CallbackNativePackageResolver(() =>
            failInspection && resolverFailure ? throw new COMException("registration unavailable") : package);
        var client = new NativeGatewayPackageClient((_, args, _) =>
        {
            Assert.Equal(["gateway-service", "status", "--json"], args);
            return Task.FromResult(failInspection
                ? new NativeGatewayCommandResult(1,
                    """{"ok":false,"schemaVersion":1,"command":"gateway-service status","integration":{"kind":"isolated-session","version":1},"gateway":{"state":"unknown","readiness":{"state":"ready"}},"error":{"code":"cli_error","message":"session inspection unavailable"}}""")
                : new NativeGatewayCommandResult(0,
                    """{"ok":true,"schemaVersion":1,"command":"gateway-service status","integration":{"kind":"isolated-session","version":1},"gateway":{"state":"running","port":18789,"ownership":{"sandboxId":"iso:fixture","agentUserSid":"S-1-5-21-fixture","listeners":[{"port":18789,"processId":4321,"processStartTimeUtc":"2026-09-29T12:00:00Z","sequenceNumber":77}]}}}"""));
        });
        await using var runtime = new IsolatedGatewayRuntime(packageResolver, client,
            () => new WindowsTcpListenerSnapshotResult(
                [new(IPAddress.Loopback, 18789, 4321, "fixture", null)], true, true),
            () => new Dictionary<int, ulong> { [4321] = 77 }, _ => true);
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        Assert.Single(_factory.CreatedClients);
        failInspection = true;

        _factory.CreatedClients[0].SimulateConnectionFailure(GatewayErrorKind.DeviceTokenMismatch);
        _factory.CreatedClients[0].SimulateAuthFailed("AUTH_DEVICE_TOKEN_MISMATCH");

        await WaitUntilAsync(() => manager.CurrentSnapshot.OperatorErrorKind == GatewayErrorKind.Network);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.OperatorState);
        Assert.Single(_factory.CreatedCredentials);
        var provenance = await runtime.InspectAsync(record, default);
        Assert.Equal(GatewayEndpointProvenanceFailureReason.InspectionUnavailable, provenance.FailureReason);
        Assert.Equal(GatewayEndpointProvenanceKind.UnknownListener, runtime.Inspect(record).Kind);
        await manager.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class CallbackNativePackageResolver(Func<NativeGatewayPackage> resolve) : INativeGatewayPackageResolver
    {
        public Task<NativeGatewayPackage> ResolveAsync(CancellationToken cancellationToken) =>
            Task.FromResult(resolve());
        public Task<NativeGatewayPackage> ResolveAsync(string expectedFamily, CancellationToken cancellationToken) =>
            Task.FromResult(resolve());
    }

    [Fact]
    public async Task NativeGateway_ReconnectRestartsCrashWithoutStoppingHealthyRuntime()
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        await manager.ReconnectAsync();
        Assert.Equal(1, runtime.StartCount);
        Assert.Equal(0, runtime.StopCount);

        runtime.Running = false;
        var client = _factory.CreatedClients.Last().DataClient;
        var authorization = await client.ReconnectAuthorizationAsync!(CancellationToken.None);

        Assert.True(authorization.Allowed);
        Assert.Equal(2, runtime.StartCount);
        Assert.Equal(0, runtime.StopCount);
        runtime.Kind = GatewayEndpointProvenanceKind.UnknownListener;
        Assert.False((await client.HandshakeAuthorizationAsync!(CancellationToken.None)).Allowed);
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("expired")]
    [InlineData("changed")]
    [InlineData("cancelled")]
    public async Task NativeGateway_ReconnectAllowsColdStartupButKeepsDeadlineAndAuthorityFences(string outcome)
    {
        SetupNativeGateway();
        var clock = new ManualTimeProvider();
        var reconnecting = false;
        using var handshake = new CancellationTokenSource();
        var runtime = new FakeNativeGatewayRuntime
        {
            BeforeEnsure = () =>
            {
                if (!reconnecting) return;
                clock.Advance(NativeGatewayEndpointSecurity.CredentialHandoffTimeout -
                    (outcome == "expired" ? TimeSpan.Zero : TimeSpan.FromSeconds(23)));
                if (outcome == "changed")
                    _registry.AddOrUpdate(_registry.GetById("native")! with { Url = "ws://127.0.0.1:19999" });
                if (outcome == "cancelled") handshake.Cancel();
            }
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime,
            credentialHandoffTimeProvider: clock);
        await manager.ConnectAsync();
        runtime.Running = false;
        reconnecting = true;
        var client = Assert.Single(_factory.CreatedClients).DataClient;
        var result = await client.ReconnectAuthorizationAsync!(handshake.Token);
        Assert.Equal(outcome == "ready", result.Allowed);
        if (outcome == "expired")
        {
            Assert.Equal(GatewayErrorKind.Network, result.FailureKind);
            Assert.False(result.Retryable);
            Assert.Contains("native Gateway", result.Detail);
            Assert.DoesNotContain("SSH", result.Detail);
        }
        if (outcome == "changed") Assert.Equal(GatewayErrorKind.LocalPortConflict, result.FailureKind);
    }

    [Fact]
    public async Task NativeGateway_PackageInspectionTimeoutHasSanitizedDiagnostic()
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime { StartException = new TimeoutException("sensitive package fixture output") };
        var result = await NativeGatewayEndpointSecurity.AuthorizeAsync(runtime, _registry.GetById("native")!, default);
        Assert.False(result.Allowed);
        Assert.Contains("readiness check timed out", result.Detail);
        Assert.DoesNotContain("sensitive", result.Detail);
    }

    [Theory]
    [InlineData(GatewayEndpointProvenanceKind.ExpectedManagedGateway, true)]
    [InlineData(GatewayEndpointProvenanceKind.NoListener, false)]
    [InlineData(GatewayEndpointProvenanceKind.UnknownListener, false)]
    public async Task NativeReadyNavigationInspectsWithoutStartingRuntime(GatewayEndpointProvenanceKind kind, bool allowed)
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime
        {
            Kind = kind,
            BeforeEnsure = () => throw new InvalidOperationException("Navigation must never start a runtime"),
        };
        var result = await NativeGatewayEndpointSecurity.AuthorizeAsync(
            runtime, _registry.GetById("native")!, default, allowStart: false);
        Assert.Equal(allowed, result.Allowed);
        Assert.Equal(1, runtime.InspectCount);
        Assert.Equal(0, runtime.StartCount);
        Assert.Equal(0, runtime.StopCount);
    }

    [Theory]
    [InlineData("no-listener", true)]
    [InlineData("inspection-unavailable", true)]
    [InlineData("listener-changed", true)]
    [InlineData("thrown-no-listener", true)]
    [InlineData("thrown-inspection-unavailable", true)]
    [InlineData("thrown-listener-changed", true)]
    [InlineData("thrown-unattributed-listener", false)]
    [InlineData("thrown-process-identity-unavailable", false)]
    [InlineData("external-lifecycle", true)]
    [InlineData("external-start-timeout", true)]
    [InlineData("readiness-timeout", false)]
    [InlineData("unattributed-listener", false)]
    [InlineData("process-identity-unavailable", false)]
    [InlineData("owned-start-failed", false)]
    [InlineData("owned-start-timeout", false)]
    [InlineData("unanswered-protocol-check", true)]
    [InlineData("unattested-listeners", false)]
    [InlineData("unexpected", false)]
    public async Task NativeEndpointDenialIsRetryableOnlyForTemporaryStates(string cause, bool retryable)
    {
        SetupNativeGateway();
        var reason = cause switch
        {
            "inspection-unavailable" or "thrown-inspection-unavailable" => GatewayEndpointProvenanceFailureReason.InspectionUnavailable,
            "listener-changed" or "thrown-listener-changed" => GatewayEndpointProvenanceFailureReason.ListenerSnapshotChanged,
            "process-identity-unavailable" or "thrown-process-identity-unavailable" => GatewayEndpointProvenanceFailureReason.ProcessIdentityUnavailable,
            _ => GatewayEndpointProvenanceFailureReason.None,
        };
        var kind = cause is "no-listener" or "thrown-no-listener"
            ? GatewayEndpointProvenanceKind.NoListener
            : GatewayEndpointProvenanceKind.UnknownListener;
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = cause switch
            {
                "external-lifecycle" => new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
                "owned-start-failed" => new NativeGatewayContractException("not running"),
                "unanswered-protocol-check" => new NativeGatewayEndpointUnverifiedException("no challenge yet", transient: true),
                "unattested-listeners" => new NativeGatewayEndpointUnverifiedException("listeners not attested"),
                "external-start-timeout" => new NativeGatewayStartupTimeoutException(
                    NativeGatewayStartupTimeoutPhase.Readiness, TimeSpan.FromSeconds(30), null) { ExternalStart = true },
                "owned-start-timeout" => new NativeGatewayStartupTimeoutException(
                    NativeGatewayStartupTimeoutPhase.Readiness, TimeSpan.FromSeconds(30), null),
                "readiness-timeout" => new TimeoutException("status read"),
                "unexpected" => new InvalidCastException("fixture"),
                _ when cause.StartsWith("thrown-", StringComparison.Ordinal) =>
                    new NativeGatewayListenerException(new GatewayEndpointProvenance(kind, 18789, FailureReason: reason)),
                _ => null,
            },
            Kind = kind,
            FailureReason = reason,
        };

        var result = await NativeGatewayEndpointSecurity.AuthorizeAsync(runtime, _registry.GetById("native")!, default);

        Assert.False(result.Allowed);
        Assert.Equal(retryable, result.Retryable);
        // A state that is still settling never shows port-conflict recovery guidance.
        if (retryable)
            Assert.Equal(GatewayErrorKind.Network, result.FailureKind);
        if (cause is "unattributed-listener" or "thrown-unattributed-listener")
            Assert.Equal(GatewayErrorKind.LocalPortConflict, result.FailureKind);
    }

    [Fact]
    public async Task NativeGateway_TemporaryReconnectDenialIsRetryableAndDoesNotBlockNode()
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime();
        var node = new CountingNodeConnector();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime,
            nodeConnector: node, isNodeEnabled: () => true, shouldStartNodeConnection: (_, _) => true);
        await manager.ConnectAsync();
        var operatorLifecycle = Assert.Single(_factory.CreatedClients);
        operatorLifecycle.SimulateTransportConnected();
        operatorLifecycle.SimulateHandshake();
        await WaitUntilAsync(() => node.ConnectCount == 1);
        var authorizeNode = Assert.IsType<Func<CancellationToken, Task<ReconnectAuthorizationResult>>>(
            node.ReconnectAuthorizationAsync);

        // clawctl gateway-service restart: the listener is gone while the package restarts it.
        runtime.Kind = GatewayEndpointProvenanceKind.NoListener;
        var operatorAuthorization = await operatorLifecycle.DataClient.ReconnectAuthorizationAsync!(CancellationToken.None);
        var nodeAuthorization = await authorizeNode(CancellationToken.None);

        Assert.False(operatorAuthorization.Allowed);
        Assert.True(operatorAuthorization.Retryable);
        Assert.False(nodeAuthorization.Allowed);
        Assert.True(nodeAuthorization.Retryable);
        Assert.Null(manager.CurrentSnapshot.NodeError);

        runtime.Kind = GatewayEndpointProvenanceKind.ExpectedManagedGateway;
        Assert.True((await authorizeNode(CancellationToken.None)).Allowed);

        runtime.Kind = GatewayEndpointProvenanceKind.UnknownListener;
        var squatted = await authorizeNode(CancellationToken.None);
        Assert.False(squatted.Retryable);
        await WaitUntilAsync(() => manager.CurrentSnapshot.NodeState == RoleConnectionState.Error);
    }

    [Fact]
    public async Task NativeGateway_HandshakeOnOpenSocketOnlyInspectsWhileReconnectMayStart()
    {
        // A peer that accepted an already-open socket can keep it after the real Gateway takes the
        // listening port, so no start or startup wait may run between challenge and credentials.
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime();
        var node = new CountingNodeConnector();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime,
            nodeConnector: node, isNodeEnabled: () => true, shouldStartNodeConnection: (_, _) => true);
        await manager.ConnectAsync();
        var operatorLifecycle = Assert.Single(_factory.CreatedClients);
        operatorLifecycle.SimulateTransportConnected();
        operatorLifecycle.SimulateHandshake();
        await WaitUntilAsync(() => node.ConnectCount == 1);
        var startsBefore = runtime.StartCount;

        runtime.Running = false;
        runtime.Kind = GatewayEndpointProvenanceKind.NoListener;
        var operatorHandshake = await operatorLifecycle.DataClient.HandshakeAuthorizationAsync!(CancellationToken.None);
        var nodeHandshake = await node.HandshakeAuthorizationAsync!(CancellationToken.None);

        Assert.False(operatorHandshake.Allowed);
        Assert.False(nodeHandshake.Allowed);
        Assert.True(operatorHandshake.Retryable);
        Assert.True(nodeHandshake.Retryable);
        Assert.Equal(startsBefore, runtime.StartCount);

        runtime.Kind = GatewayEndpointProvenanceKind.ExpectedManagedGateway;
        Assert.True((await node.ReconnectAuthorizationAsync!(CancellationToken.None)).Allowed);
        Assert.Equal(startsBefore + 1, runtime.StartCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NativeGateway_HandoffDeadlineIsRetryableOnlyWhenNothingWasStarted(bool observationOnly)
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        runtime.StartException = observationOnly
            ? new NativeGatewayObservationCanceledException(new OperationCanceledException(), default)
            : new OperationCanceledException();
        var client = Assert.Single(_factory.CreatedClients).DataClient;

        var result = await client.ReconnectAuthorizationAsync!(CancellationToken.None);

        Assert.False(result.Allowed);
        Assert.Equal(observationOnly, result.Retryable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeGateway_ExplicitDisconnectStopsRuntime(bool byUser)
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        if (byUser)
            await manager.DisconnectByUserAsync();
        else
            await manager.DisconnectAsync();

        Assert.Equal(1, runtime.StopCount);
        Assert.False(runtime.Running);
        await manager.ConnectAsync();
        Assert.Equal(2, runtime.StartCount);
    }

    [Fact]
    public async Task NativeGateway_SupersededReconnectCannotRestartAfterDisconnect()
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        var client = Assert.Single(_factory.CreatedClients).DataClient;
        await manager.DisconnectByUserAsync();

        var authorization = await client.ReconnectAuthorizationAsync!(CancellationToken.None);

        Assert.False(authorization.Allowed);
        Assert.Equal(1, runtime.StartCount);
        Assert.False(runtime.Running);
    }

    [Fact]
    public async Task NativeGateway_RecordMarkerMutationBlocksLiveCredentialHandoff()
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        var client = Assert.Single(_factory.CreatedClients).DataClient;
        _registry.AddOrUpdate(_registry.GetActive()! with { NativePackageFamilyName = null });

        var authorization = await client.HandshakeAuthorizationAsync!(CancellationToken.None);

        Assert.False(authorization.Allowed);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, authorization.FailureKind);
    }

    [Fact]
    public async Task NativeGateway_ActiveRemovalUsesDisconnectBeforeRegistryMutation()
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        var client = Assert.Single(_factory.CreatedClients).DataClient;

        // ConnectionPage removes the active saved row only after awaiting this disconnect.
        await manager.DisconnectAsync();
        _registry.Remove("native");
        _registry.Save();

        Assert.Equal(1, runtime.StopCount);
        Assert.False(runtime.Running);
        Assert.Null(_registry.GetActive());
        Assert.False((await client.ReconnectAuthorizationAsync!(CancellationToken.None)).Allowed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeGateway_RepointingSameRecordStopsPreviousRuntime(bool remainsNative)
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        _registry.AddOrUpdate(_registry.GetActive()! with
        {
            Url = remainsNative ? "ws://127.0.0.1:18790" : "wss://example.test",
            NativePackageFamilyName = remainsNative ? "OpenClaw.Gateway_test" : null,
            IsLocal = remainsNative,
        });

        await manager.ReconnectAsync();

        Assert.Equal(1, runtime.StopCount);
        Assert.Equal(remainsNative ? 2 : 1, runtime.StartCount);
        Assert.Equal(remainsNative, runtime.Running);
    }

    [Fact]
    public async Task NativeGateway_SwitchAwayStopsAndShutdownDisposesExactlyOnce()
    {
        SetupNativeGateway();
        _registry.AddOrUpdate(new GatewayRecord { Id = "remote", Url = "wss://example.test" });
        var runtime = new FakeNativeGatewayRuntime();
        var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        await manager.SwitchGatewayAsync("remote");
        Assert.Equal(1, runtime.StopCount);
        Assert.Equal(1, runtime.StartCount);
        await manager.SwitchGatewayAsync("native");
        Assert.Equal(2, runtime.StartCount);

        await manager.DisposeAsync();
        await manager.DisposeAsync();
        Assert.Equal(1, runtime.DisposeCount);
        Assert.False(runtime.Running);
    }

    [Fact]
    public async Task NativeGateway_WslRecordsKeepExistingProvenanceRoute()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "wsl", Url = "ws://localhost:18789", IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
        });
        _registry.SetActive("wsl");
        _resolver.OperatorCredential = new("shared", false, CredentialResolver.SourceSharedGatewayToken);
        var runtime = new FakeNativeGatewayRuntime();
        var probes = 0;
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            endpointProvenanceProbe: (_, _) =>
            {
                probes++;
                return Task.FromResult(new GatewayEndpointProvenance(
                    GatewayEndpointProvenanceKind.ExpectedManagedGateway, 18789));
            },
            nativeGatewayRuntime: runtime);

        await manager.ConnectAsync();

        Assert.Single(_factory.CreatedCredentials);
        Assert.True(probes > 0);
        Assert.Equal(0, runtime.StartCount);
        Assert.Equal(0, runtime.InspectCount);
    }

    [Fact]
    public async Task ConnectAsync_WithNoGateway_DoesNothing()
    {
        await _manager.ConnectAsync();
        Assert.Equal(OverallConnectionState.Idle, _manager.CurrentSnapshot.OverallState);
    }

    [Fact]
    public async Task ConnectAsync_WithNoCredential_TransitionsToError()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = null;
        using var activities = new ActivityCollector();

        GatewayConnectionSnapshot? lastSnap = null;
        _manager.StateChanged += (_, s) => lastSnap = s;

        await _manager.ConnectAsync("gw-1");

        Assert.Equal(OverallConnectionState.Error, _manager.CurrentSnapshot.OverallState);
        Assert.NotNull(lastSnap);
        var stopped = activities.GetStopped();
        var root = Assert.Single(stopped, activity =>
            activity.OperationName == GatewayConnectionManager.OperatorConnectSpanName);
        var prepare = Assert.Single(stopped, activity =>
            activity.OperationName == GatewayConnectionManager.OperatorPrepareSpanName);
        Assert.Equal(ActivityStatusCode.Error, root.Status);
        Assert.Equal(ActivityStatusCode.Error, prepare.Status);
        Assert.Equal("failure", root.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Equal(
            "authfailure",
            root.GetTagItem(OpenClawTelemetryTagKey.ErrorCategory.ToTelemetryName()));
    }

    [Fact]
    public async Task ConnectAsync_WithCredential_TransitionsToConnecting()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await _manager.ConnectAsync("gw-1");

        Assert.Equal(OverallConnectionState.Connecting, _manager.CurrentSnapshot.OverallState);
        Assert.Equal("wss://test", _manager.ActiveGatewayUrl);
        Assert.Equal("gw-1", _manager.CurrentSnapshot.GatewayId);
        Assert.Equal("test", _manager.CurrentSnapshot.OperatorCredentialSource);
    }

    [Fact]
    public async Task ConnectAsync_PrefersSharedTokenForInteractiveHttpSurfaces()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            SharedGatewayToken = "shared-http-token",
        });
        _registry.SetActive("gw-1");
        _resolver.OperatorCredential = new GatewayCredential(
            "paired-device-token",
            false,
            CredentialResolver.SourceDeviceToken);

        await _manager.ConnectAsync("gw-1");

        var created = Assert.Single(_factory.CreatedCredentials);
        Assert.Equal("paired-device-token", created.Token);
        Assert.Equal("shared-http-token", created.InteractiveHttpToken);
    }

    [Fact]
    public async Task ConnectAsync_BootstrapOnlyDisablesAssistantMediaHttpAuth()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            BootstrapToken = "bootstrap-token",
        });
        _registry.SetActive("gw-1");
        _resolver.OperatorCredential = new GatewayCredential(
            "bootstrap-token",
            true,
            CredentialResolver.SourceBootstrapToken);

        await _manager.ConnectAsync("gw-1");

        var created = Assert.Single(_factory.CreatedCredentials);
        Assert.Equal("bootstrap-token", created.Token);
        Assert.Equal(string.Empty, created.InteractiveHttpToken);
        Assert.Null(Assert.Single(_factory.CreatedClients).AssistantMediaAuthToken);
    }

    [Fact]
    public async Task ReconnectAuthorization_RefreshesHttpTokenAcrossProvenanceChanges()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-local",
            Url = "ws://localhost:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            SharedGatewayToken = "shared-http-token",
        });
        _registry.SetActive("gw-local");
        _resolver.OperatorCredential = new GatewayCredential(
            "paired-device-token",
            false,
            CredentialResolver.SourceDeviceToken);
        var provenance = new GatewayEndpointProvenance(
            GatewayEndpointProvenanceKind.ExpectedManagedGateway,
            18789);
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            endpointProvenanceProbe: (_, _) => Task.FromResult(provenance));

        await manager.ConnectAsync("gw-local");
        var client = Assert.Single(_factory.CreatedClients);
        Assert.Equal("shared-http-token", client.AssistantMediaAuthToken);

        provenance = new GatewayEndpointProvenance(
            GatewayEndpointProvenanceKind.UnknownListener,
            18789,
            ProcessId: 42,
            ProcessName: "unknown");
        var deniedHttp = await client.DataClient.ReconnectAuthorizationAsync!(
            CancellationToken.None);

        Assert.True(deniedHttp.Allowed);
        Assert.Null(client.AssistantMediaAuthToken);

        provenance = new GatewayEndpointProvenance(
            GatewayEndpointProvenanceKind.ExpectedManagedGateway,
            18789);
        var restoredHttp = await client.DataClient.ReconnectAuthorizationAsync!(
            CancellationToken.None);

        Assert.True(restoredHttp.Allowed);
        Assert.Equal("shared-http-token", client.AssistantMediaAuthToken);
    }

    [Fact]
    public async Task ReconnectAuthorization_RefreshesFallbackDeviceCredential()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential(
            "paired-device-token-1",
            false,
            CredentialResolver.SourceDeviceToken);

        await _manager.ConnectAsync("gw-1");
        var client = Assert.Single(_factory.CreatedClients);
        Assert.Equal("paired-device-token-1", client.AssistantMediaAuthToken);

        _resolver.OperatorCredential = new GatewayCredential(
            "paired-device-token-2",
            false,
            CredentialResolver.SourceDeviceToken);
        var reconnect = await client.DataClient.ReconnectAuthorizationAsync!(
            CancellationToken.None);

        Assert.True(reconnect.Allowed);
        Assert.Equal("paired-device-token-2", client.AssistantMediaAuthToken);
    }

    [Fact]
    public async Task ReconnectAuthorization_RejectsSameUrlTrustConfigurationChange()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential(
            "paired-device-token",
            false,
            CredentialResolver.SourceDeviceToken);

        await _manager.ConnectAsync("gw-1");
        var client = Assert.Single(_factory.CreatedClients);
        _registry.AddOrUpdate(_registry.GetById("gw-1")! with
        {
            IsLocal = true,
        });

        var reconnect = await client.DataClient.ReconnectAuthorizationAsync!(
            CancellationToken.None);

        Assert.False(reconnect.Allowed);
        Assert.Null(client.AssistantMediaAuthToken);
    }

    [Fact]
    public async Task ReconnectAuthorization_AllowsRuntimeV2SignatureUpgrade()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential(
            "paired-device-token",
            false,
            CredentialResolver.SourceDeviceToken);

        await _manager.ConnectAsync("gw-1");
        var client = Assert.Single(_factory.CreatedClients);
        _registry.Update("gw-1", record => record with
        {
            RequiresV2Signature = true,
        });

        var reconnect = await client.DataClient.ReconnectAuthorizationAsync!(
            CancellationToken.None);

        Assert.True(reconnect.Allowed);
        Assert.Equal("paired-device-token", client.AssistantMediaAuthToken);
    }

    [Fact]
    public async Task ReconnectAuthorization_RejectsRuntimeV2SignatureDowngrade()
    {
        SetupGateway("gw-1", "wss://test");
        _registry.Update("gw-1", record => record with
        {
            RequiresV2Signature = true,
        });
        _resolver.OperatorCredential = new GatewayCredential(
            "paired-device-token",
            false,
            CredentialResolver.SourceDeviceToken);

        await _manager.ConnectAsync("gw-1");
        var client = Assert.Single(_factory.CreatedClients);
        _registry.Update("gw-1", record => record with
        {
            RequiresV2Signature = false,
        });

        var reconnect = await client.DataClient.ReconnectAuthorizationAsync!(
            CancellationToken.None);

        Assert.False(reconnect.Allowed);
        Assert.Null(client.AssistantMediaAuthToken);
    }

    [Fact]
    public async Task OperatorDeviceTokenReceived_RefreshesAssistantMediaAuthWithoutReconnect()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential(
            "paired-device-token-1",
            false,
            CredentialResolver.SourceDeviceToken);

        await _manager.ConnectAsync("gw-1");
        var client = Assert.Single(_factory.CreatedClients);
        Assert.Equal("paired-device-token-1", client.AssistantMediaAuthToken);

        client.SimulateDeviceTokenReceived(
            "paired-device-token-2",
            "operator",
            ["operator.read"]);
        await WaitUntilAsync(
            () => client.AssistantMediaAuthToken == "paired-device-token-2");

        Assert.Single(_factory.CreatedClients);
        Assert.Equal("paired-device-token-2", client.AssistantMediaAuthToken);
    }

    [Fact]
    public async Task ConnectAndReconnect_EmitCompletedOperatorSpans()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");
        using var activities = new ActivityCollector();

        await _manager.ConnectAsync("gw-1");
        Assert.Single(_factory.CreatedClients).SimulateTransportConnected();
        var connected = WaitForOperatorConnectedAsync();
        _factory.CreatedClients[0].SimulateHandshake();
        await connected;

        await _manager.ReconnectAsync();
        _factory.CreatedClients[1].SimulateTransportConnected();
        connected = WaitForOperatorConnectedAsync();
        _factory.CreatedClients[1].SimulateHandshake();
        await connected;

        var stopped = activities.GetStopped();
        var connectRoot = Assert.Single(stopped, activity =>
            activity.OperationName == GatewayConnectionManager.OperatorConnectSpanName &&
            activity.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName())?.ToString() == "success");
        var reconnectRoot = Assert.Single(stopped, activity =>
            activity.OperationName == GatewayConnectionManager.OperatorReconnectSpanName &&
            activity.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName())?.ToString() == "success");

        AssertOperatorPhases(stopped, connectRoot);
        AssertOperatorPhases(stopped, reconnectRoot);
        Assert.Null(connectRoot.GetTagItem(OpenClawTelemetryTagKey.ErrorCategory.ToTelemetryName()));
        Assert.Null(reconnectRoot.GetTagItem(OpenClawTelemetryTagKey.ErrorCategory.ToTelemetryName()));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public async Task SuccessfulHandshake_PreservesAcceptedOperatorProtocol(int protocol)
    {
        SetupGateway($"gw-protocol-{protocol}", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await _manager.ConnectAsync($"gw-protocol-{protocol}");
        var lifecycle = Assert.Single(_factory.CreatedClients);
        lifecycle.SimulateProtocolCompatibility(
            GatewayProtocolCompatibility.Compatible(protocol));
        var connected = WaitForOperatorConnectedAsync();
        lifecycle.SimulateHandshake();
        await connected;

        var snapshot = _manager.CurrentSnapshot;
        Assert.Equal(
            protocol,
            snapshot.OperatorProtocolCompatibility.SelectedProtocol);
        Assert.Equal(protocol, snapshot.ProtocolCompatibility.SelectedProtocol);
        Assert.Equal(
            GatewayProtocolCompatibilityRole.Operator,
            snapshot.ProtocolCompatibilityRole);
    }

    [Fact]
    public async Task OperatorProtocolMismatch_PropagatesSanitizedDetails()
    {
        SetupGateway("gw-protocol-old", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");
        using var activities = new ActivityCollector();

        await _manager.ConnectAsync("gw-protocol-old");
        var lifecycle = Assert.Single(_factory.CreatedClients);
        var failed = WaitUntilAsync(() =>
            _manager.CurrentSnapshot.OperatorState == RoleConnectionState.Error);
        lifecycle.SimulateProtocolCompatibility(
            GatewayProtocolCompatibility.FromGatewayExpectation(2, 2));
        lifecycle.SimulateConnectionFailure(GatewayErrorKind.ProtocolMismatch);
        lifecycle.SimulateStatusChanged(ConnectionStatus.Error);
        await failed;

        var snapshot = _manager.CurrentSnapshot;
        Assert.Equal(GatewayErrorKind.ProtocolMismatch, snapshot.OperatorErrorKind);
        Assert.Equal(
            GatewayProtocolCompatibilityState.GatewayTooOld,
            snapshot.ProtocolCompatibility.State);
        Assert.Equal(GatewayProtocolCompatibilityRole.Operator, snapshot.ProtocolCompatibilityRole);
        Assert.Equal(2, snapshot.ProtocolCompatibility.GatewayExpectedProtocol);
        Assert.Equal(2, snapshot.ProtocolCompatibility.GatewayMinimumProtocol);
        Assert.False(snapshot.ProtocolCompatibility.Retryable);

        var root = Assert.Single(
            activities.GetStopped(),
            activity => activity.OperationName == GatewayConnectionManager.OperatorConnectSpanName);
        Assert.Equal(
            (long)GatewayProtocolContract.CurrentVersion,
            root.GetTagItem(OpenClawTelemetryTagKey.ClientProtocol.ToTelemetryName()));
        Assert.Equal(
            "older",
            root.GetTagItem(OpenClawTelemetryTagKey.GatewayProtocol.ToTelemetryName()));
        Assert.Equal(
            "gateway_too_old",
            root.GetTagItem(OpenClawTelemetryTagKey.ProtocolCompatibility.ToTelemetryName()));
        Assert.DoesNotContain(root.TagObjects, tag =>
            tag.Value?.ToString()?.Contains("wss://", StringComparison.OrdinalIgnoreCase) == true);
    }

    [Fact]
    public async Task AutomaticReconnectConnecting_PreservesProtocolMismatchUntilExplicitReconnect()
    {
        SetupGateway("gw-protocol-auto-reconnect", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await _manager.ConnectAsync("gw-protocol-auto-reconnect");
        var lifecycle = Assert.Single(_factory.CreatedClients);
        var errorObserved = new TaskCompletionSource<GatewayConnectionSnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<GatewayConnectionSnapshot>? errorHandler = null;
        errorHandler = (_, snapshot) =>
        {
            if (snapshot.OperatorState != RoleConnectionState.Error ||
                snapshot.OperatorErrorKind != GatewayErrorKind.ProtocolMismatch)
            {
                return;
            }

            _manager.StateChanged -= errorHandler;
            errorObserved.TrySetResult(snapshot);
        };
        _manager.StateChanged += errorHandler;

        lifecycle.SimulateProtocolCompatibility(
            GatewayProtocolCompatibility.FromGatewayExpectation(2, 2));
        lifecycle.SimulateConnectionFailure(GatewayErrorKind.ProtocolMismatch);
        lifecycle.SimulateStatusChanged(ConnectionStatus.Error);
        await errorObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var reconnectObserved = new TaskCompletionSource<GatewayConnectionSnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<GatewayConnectionSnapshot>? reconnectHandler = null;
        reconnectHandler = (_, snapshot) =>
        {
            _manager.StateChanged -= reconnectHandler;
            reconnectObserved.TrySetResult(snapshot);
        };
        _manager.StateChanged += reconnectHandler;

        lifecycle.SimulateStatusChanged(ConnectionStatus.Connecting);
        var latchedSnapshot = await reconnectObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(RoleConnectionState.Error, latchedSnapshot.OperatorState);
        Assert.Equal(GatewayErrorKind.ProtocolMismatch, latchedSnapshot.OperatorErrorKind);
        Assert.Equal(
            GatewayProtocolCompatibilityState.GatewayTooOld,
            latchedSnapshot.OperatorProtocolCompatibility.State);
        Assert.Equal(2, latchedSnapshot.OperatorProtocolCompatibility.GatewayExpectedProtocol);
        Assert.False(latchedSnapshot.OperatorProtocolCompatibility.Retryable);

        lifecycle.SimulateStatusChanged(ConnectionStatus.Disconnected);
        await Task.Delay(50);

        Assert.Equal(RoleConnectionState.Error, _manager.CurrentSnapshot.OperatorState);
        Assert.Equal(
            GatewayErrorKind.ProtocolMismatch,
            _manager.CurrentSnapshot.OperatorErrorKind);

        await _manager.ReconnectAsync();

        Assert.Equal(2, _factory.CreatedClients.Count);
        Assert.Equal(RoleConnectionState.Connecting, _manager.CurrentSnapshot.OperatorState);
        Assert.Null(_manager.CurrentSnapshot.OperatorErrorKind);
        Assert.Equal(
            GatewayProtocolCompatibilityState.Unknown,
            _manager.CurrentSnapshot.OperatorProtocolCompatibility.State);
    }

    [Fact]
    public void TelemetryErrorCategory_UnknownNeverBecomesProtocolMismatch()
    {
        var flags = System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Static;
        var nodeMap = typeof(NodeConnectionCoordinator).GetMethod(
            "MapNodeConnectionErrorCategory",
            flags);
        var operatorMap = typeof(GatewayConnectionManager).GetMethod(
            "MapConnectionErrorCategory",
            flags);
        Assert.NotNull(nodeMap);
        Assert.NotNull(operatorMap);

        Assert.Equal(
            ConnectionErrorCategory.InternalError,
            nodeMap!.Invoke(null, [GatewayErrorKind.Unknown]));
        Assert.Equal(
            ConnectionErrorCategory.InternalError,
            operatorMap!.Invoke(null, [GatewayErrorKind.Unknown]));
        Assert.Equal(
            ConnectionErrorCategory.ProtocolMismatch,
            nodeMap.Invoke(null, [GatewayErrorKind.ProtocolMismatch]));
        Assert.Equal(
            ConnectionErrorCategory.ProtocolMismatch,
            operatorMap.Invoke(null, [GatewayErrorKind.ProtocolMismatch]));
    }

    [Fact]
    public async Task ReconnectProtocolMismatch_ReplacesPriorRetryableNetworkFailure()
    {
        SetupGateway("gw-protocol-reconnect", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await _manager.ConnectAsync("gw-protocol-reconnect");
        var lifecycle = Assert.Single(_factory.CreatedClients);
        lifecycle.SimulateConnectionFailure(GatewayErrorKind.Network);
        lifecycle.SimulateStatusChanged(ConnectionStatus.Error);
        await WaitUntilAsync(() =>
            _manager.CurrentSnapshot.OperatorErrorKind == GatewayErrorKind.Network);

        await _manager.ReconnectAsync();
        Assert.Equal(RoleConnectionState.Connecting, _manager.CurrentSnapshot.OperatorState);
        Assert.Equal(2, _factory.CreatedClients.Count);
        lifecycle = _factory.CreatedClients[1];
        lifecycle.SimulateProtocolCompatibility(
            GatewayProtocolCompatibility.FromGatewayExpectation(5, 3));
        lifecycle.SimulateConnectionFailure(GatewayErrorKind.ProtocolMismatch);
        lifecycle.SimulateStatusChanged(ConnectionStatus.Error);
        await WaitUntilAsync(() =>
            _manager.CurrentSnapshot.OperatorErrorKind == GatewayErrorKind.ProtocolMismatch);

        Assert.Equal(
            GatewayProtocolCompatibilityState.GatewayTooNew,
            _manager.CurrentSnapshot.ProtocolCompatibility.State);
        Assert.False(_manager.CurrentSnapshot.ProtocolCompatibility.Retryable);
    }

    [Fact]
    public async Task RecoverSshTunnelAsync_RevalidatesGatewayAfterWaitingForTransition()
    {
        var tunnelConfig = new SshTunnelConfig("user", "host.example", 18789, 45678);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test1",
            SshTunnel = tunnelConfig
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-2",
            Url = "wss://test2"
        });
        _registry.SetActive("gw-1");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");
        var tunnel = new BlockingTunnelManager { RestartPending = true };
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: tunnel);
        var connectTask = manager.ConnectAsync("gw-1");
        await tunnel.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        _registry.SetActive("gw-2");
        var recoveryTask = manager.RecoverSshTunnelAsync(
            new SshTunnelExit(
                255,
                tunnelConfig,
                Generation: 7,
                SshTunnelOwner.GatewayConnectionManager));
        tunnel.AllowStart.SetResult(true);

        await connectTask.WaitAsync(TimeSpan.FromSeconds(2));
        var recovered = await recoveryTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(recovered);
        Assert.Single(_factory.CreatedClients);
        Assert.Equal("gw-2", _registry.ActiveGatewayId);
    }

    [Fact]
    public async Task RecoverSshTunnelAsync_CurrentTunnel_Reconnects()
    {
        var tunnelConfig = new SshTunnelConfig("user", "host.example", 18789, 45678);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test1",
            SshTunnel = tunnelConfig
        });
        _registry.SetActive("gw-1");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");
        var tunnel = new CountingTunnelManager { RestartPending = true };
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: tunnel);

        var recovered = await manager.RecoverSshTunnelAsync(
            new SshTunnelExit(
                255,
                tunnelConfig,
                Generation: 7,
                SshTunnelOwner.GatewayConnectionManager));

        Assert.True(recovered);
        Assert.Equal(1, tunnel.StartCount);
        Assert.Single(_factory.CreatedClients);
        Assert.Equal("gw-1", manager.CurrentSnapshot.GatewayId);
    }

    [Fact]
    public async Task RecoverSshTunnelAsync_UserDisconnected_DoesNotReconnect()
    {
        var tunnelConfig = new SshTunnelConfig("user", "host.example", 18789, 45678);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test1",
            SshTunnel = tunnelConfig
        });
        _registry.SetActive("gw-1");
        var tunnel = new CountingTunnelManager { RestartPending = true };
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: tunnel);
        manager.SetGatewayConnectionIntent("gw-1", shouldBeConnected: false);

        var recovered = await manager.RecoverSshTunnelAsync(
            new SshTunnelExit(
                255,
                tunnelConfig,
                Generation: 7,
                SshTunnelOwner.GatewayConnectionManager));

        Assert.False(recovered);
        Assert.Empty(_factory.CreatedClients);
        Assert.Equal(0, tunnel.StartCount);
    }

    [Fact]
    public async Task RecoverSshTunnelAsync_SettingsOwnedTunnel_DoesNotReconnectGateway()
    {
        var tunnelConfig = new SshTunnelConfig("user", "host.example", 18789, 45678);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test1",
            SshTunnel = tunnelConfig
        });
        _registry.SetActive("gw-1");
        var tunnel = new CountingTunnelManager { RestartPending = true };
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: tunnel);

        var recovered = await manager.RecoverSshTunnelAsync(
            new SshTunnelExit(
                255,
                tunnelConfig,
                Generation: 7,
                SshTunnelOwner.Settings));

        Assert.False(recovered);
        Assert.Empty(_factory.CreatedClients);
        Assert.Equal(0, tunnel.StartCount);
    }

    [Fact]
    public async Task RestartSshTunnelAsync_ReturnsSuccessOnlyAfterFreshHandshake()
    {
        var (manager, tunnel, factory, tunnelConfig) = await CreateConnectedSshManagerAsync();
        using (manager)
        {
            var listenerChecksBeforeRestart = tunnel.OwnedListenerCheckCount;
            var restart = manager.RestartSshTunnelAsync();
            await WaitUntilAsync(() => factory.CreatedClients.Count == 2);

            Assert.False(restart.IsCompleted);
            factory.CreatedClients[1].SimulateHandshake();

            Assert.True(await restart.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(tunnel.IsActive);
            Assert.Equal(tunnelConfig, tunnel.ActiveConfig);
            Assert.Equal(
                listenerChecksBeforeRestart + 2,
                tunnel.OwnedListenerCheckCount);
        }
    }

    [Fact]
    public async Task RestartSshTunnelAsync_ConnectionLossDuringListenerCheckFails()
    {
        var (manager, tunnel, factory, _) = await CreateConnectedSshManagerAsync();
        using (manager)
        {
            var listenerCheckStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseListenerCheck = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var checkCount = 0;
            tunnel.OwnedListenerCheckAsync = cancellationToken =>
            {
                if (Interlocked.Increment(ref checkCount) == 2)
                {
                    listenerCheckStarted.TrySetResult();
                    return releaseListenerCheck.Task.WaitAsync(cancellationToken);
                }

                return Task.FromResult(true);
            };

            var restart = manager.RestartSshTunnelAsync();
            await WaitUntilAsync(() => factory.CreatedClients.Count == 2);
            factory.CreatedClients[1].SimulateHandshake();
            await listenerCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            factory.CreatedClients[1].SimulateStatusChanged(ConnectionStatus.Error);
            releaseListenerCheck.TrySetResult(true);

            Assert.False(await restart.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(tunnel.IsActive);
        }
    }

    [Fact]
    public async Task RestartSshTunnelAsync_ManagerDisposalCancelsInFlightRestart()
    {
        var (manager, tunnel, factory, _) = await CreateConnectedSshManagerAsync();
        var restart = manager.RestartSshTunnelAsync();
        await WaitUntilAsync(() => factory.CreatedClients.Count == 2);

        await manager.DisposeAsync();

        Assert.False(await restart.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(tunnel.IsActive);
    }

    [Fact]
    public async Task RestartSshTunnelAsync_InactiveTunnelStartsFreshOwnedGeneration()
    {
        var (manager, tunnel, factory, tunnelConfig) = await CreateConnectedSshManagerAsync();
        using (manager)
        {
            tunnel.SimulateExit();

            var restart = manager.RestartSshTunnelAsync();
            await WaitUntilAsync(() => factory.CreatedClients.Count == 2);
            factory.CreatedClients[1].SimulateHandshake();

            Assert.True(await restart.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(tunnel.IsActive);
            Assert.Equal(tunnelConfig, tunnel.ActiveConfig);
        }
    }

    [Fact]
    public async Task RestartSshTunnelAsync_UnhealthyOwnedListenerStartsFreshGeneration()
    {
        var (manager, tunnel, factory, tunnelConfig) = await CreateConnectedSshManagerAsync();
        using (manager)
        {
            tunnel.OwnedListenerReady = false;
            tunnel.BecomeReadyOnStart = true;

            var restart = manager.RestartSshTunnelAsync();
            await WaitUntilAsync(() => factory.CreatedClients.Count == 2);
            factory.CreatedClients[1].SimulateHandshake();

            Assert.True(await restart.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(tunnel.IsActive);
            Assert.Equal(tunnelConfig, tunnel.ActiveConfig);
        }
    }

    [Fact]
    public async Task RestartSshTunnelAsync_NormalizedConfigMatchesOwnedTunnel()
    {
        var (manager, tunnel, factory, _) = await CreateConnectedSshManagerAsync(
            tunnelUser: " user ",
            tunnelHost: " host.example ");
        using (manager)
        {
            var restart = manager.RestartSshTunnelAsync();
            await WaitUntilAsync(() => factory.CreatedClients.Count == 2);
            factory.CreatedClients[1].SimulateHandshake();

            Assert.True(await restart.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal("user", tunnel.ActiveConfig?.User);
            Assert.Equal("host.example", tunnel.ActiveConfig?.Host);
        }
    }

    [Fact]
    public async Task RestartSshTunnelAsync_ChangedConfigReplacesPreviouslyOwnedTunnel()
    {
        var (manager, tunnel, factory, _) = await CreateConnectedSshManagerAsync();
        using (manager)
        {
            var current = Assert.IsType<GatewayRecord>(_registry.GetActive());
            var updatedTunnel = Assert.IsType<SshTunnelConfig>(current.SshTunnel) with
            {
                Host = "replacement.example",
                LocalPort = 45679,
            };
            _registry.AddOrUpdate(current with { SshTunnel = updatedTunnel });

            var restart = manager.RestartSshTunnelAsync();
            await WaitUntilAsync(() => factory.CreatedClients.Count == 2);
            factory.CreatedClients[1].SimulateHandshake();

            Assert.True(await restart.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(updatedTunnel, tunnel.ActiveConfig);
            Assert.Equal(updatedTunnel, tunnel.StartedConfigs[^1]);
        }
    }

    [Fact]
    public async Task RestartSshTunnelAsync_TimeoutFailsAndCleansCapturedGeneration()
    {
        var (manager, tunnel, factory, _) = await CreateConnectedSshManagerAsync(
            restartTimeout: TimeSpan.FromMilliseconds(100));
        using (manager)
        {
            var restarted = await manager.RestartSshTunnelAsync()
                .WaitAsync(TimeSpan.FromSeconds(2));

            Assert.False(restarted);
            Assert.Equal(2, factory.CreatedClients.Count);
            Assert.False(tunnel.IsActive);
        }
    }

    [Fact]
    public async Task RestartSshTunnelAsync_CleanupStopReceivesBoundedCancellation()
    {
        var (manager, tunnel, _, _) = await CreateConnectedSshManagerAsync(
            restartTimeout: TimeSpan.FromMilliseconds(50),
            cleanupTimeout: TimeSpan.FromMilliseconds(50));
        using (manager)
        {
            CancellationToken cleanupToken = default;
            var stopCalls = 0;
            tunnel.StopIfOwnedAsyncOverride = token =>
            {
                if (Interlocked.Increment(ref stopCalls) == 1)
                {
                    tunnel.SimulateExit();
                    return Task.FromResult(true);
                }

                cleanupToken = token;
                return Task.FromResult(false);
            };

            Assert.False(
                await manager.RestartSshTunnelAsync()
                    .WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(cleanupToken.CanBeCanceled);
        }
    }

    [Fact]
    public async Task RestartSshTunnelAsync_CleanupCancellationDoesNotEscapeAsFault()
    {
        var (manager, tunnel, _, _) = await CreateConnectedSshManagerAsync(
            restartTimeout: TimeSpan.FromMilliseconds(50),
            cleanupTimeout: TimeSpan.FromMilliseconds(50));
        using (manager)
        {
            var stopCalls = 0;
            tunnel.StopIfOwnedAsyncOverride = async token =>
            {
                if (Interlocked.Increment(ref stopCalls) == 1)
                {
                    tunnel.SimulateExit();
                    return true;
                }

                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return false;
            };

            Assert.False(
                await manager.RestartSshTunnelAsync()
                    .WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(2, stopCalls);
        }
    }

    [Fact]
    public async Task RestartSshTunnelAsync_CancellationFailsAndCleansCapturedGeneration()
    {
        var (manager, tunnel, factory, _) = await CreateConnectedSshManagerAsync();
        using (manager)
        using (var cts = new CancellationTokenSource())
        {
            var restart = manager.RestartSshTunnelAsync(cts.Token);
            await WaitUntilAsync(() => factory.CreatedClients.Count == 2);
            cts.Cancel();

            Assert.False(await restart.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(tunnel.IsActive);
        }
    }

    [Fact]
    public async Task RestartSshTunnelAsync_AuthenticationFailureDoesNotReportSuccess()
    {
        var (manager, tunnel, factory, _) = await CreateConnectedSshManagerAsync();
        using (manager)
        {
            var restart = manager.RestartSshTunnelAsync();
            await WaitUntilAsync(() => factory.CreatedClients.Count == 2);
            factory.CreatedClients[1].SimulateAuthFailed("token mismatch");

            Assert.False(await restart.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(tunnel.IsActive);
        }
    }

    [Fact]
    public async Task RestartSshTunnelAsync_SupersededConnectionDoesNotCleanReplacement()
    {
        var (manager, tunnel, factory, _) = await CreateConnectedSshManagerAsync();
        using (manager)
        {
            var restart = manager.RestartSshTunnelAsync();
            await WaitUntilAsync(() => factory.CreatedClients.Count == 2);

            await manager.ReconnectAsync();
            await WaitUntilAsync(() => factory.CreatedClients.Count == 3);

            Assert.False(await restart.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(tunnel.IsActive);
            Assert.Equal(3, factory.CreatedClients.Count);
        }
    }

    [Fact]
    public async Task RestartSshTunnelAsync_OwnerReplacementFailsWithoutStoppingReplacement()
    {
        var (manager, tunnel, factory, _) = await CreateConnectedSshManagerAsync();
        using (manager)
        {
            var restart = manager.RestartSshTunnelAsync();
            await WaitUntilAsync(() => factory.CreatedClients.Count == 2);
            tunnel.OwnershipGeneration++;
            factory.CreatedClients[1].SimulateHandshake();

            Assert.False(await restart.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(tunnel.IsActive);
        }
    }

    [Fact]
    public async Task RestartSshTunnelAsync_UnownedTunnelFailsWithoutDisconnecting()
    {
        var (manager, tunnel, factory, _) = await CreateConnectedSshManagerAsync();
        using (manager)
        {
            tunnel.StopIfOwnedAsyncOverride = _ => Task.FromResult(false);

            Assert.False(await manager.RestartSshTunnelAsync());
            Assert.Single(factory.CreatedClients);
            Assert.Equal(RoleConnectionState.Connected, manager.CurrentSnapshot.OperatorState);
            Assert.True(tunnel.IsActive);
        }
    }

    [Fact]
    public async Task RestartSshTunnelAsync_CurrentRecordMutationFails()
    {
        var (manager, tunnel, factory, tunnelConfig) = await CreateConnectedSshManagerAsync();
        using (manager)
        {
            var restart = manager.RestartSshTunnelAsync();
            await WaitUntilAsync(() => factory.CreatedClients.Count == 2);
            _registry.AddOrUpdate(new GatewayRecord
            {
                Id = "gw-restart-user",
                Url = "wss://test",
                SshTunnel = tunnelConfig with { RemotePort = tunnelConfig.RemotePort + 1 },
                SharedGatewayToken = "gateway-token",
            });
            factory.CreatedClients[1].SimulateHandshake();

            Assert.False(await restart.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(tunnel.IsActive);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestartSshTunnelAsync_RecordMutationDuringListenerCheckFails(
        bool mutateEndpoint)
    {
        var (manager, tunnel, factory, _) = await CreateConnectedSshManagerAsync();
        using (manager)
        {
            var original = Assert.IsType<GatewayRecord>(_registry.GetActive());
            var listenerCheckStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseListenerCheck = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var checkCount = 0;
            tunnel.OwnedListenerCheckAsync = cancellationToken =>
            {
                if (Interlocked.Increment(ref checkCount) == 2)
                {
                    listenerCheckStarted.TrySetResult();
                    return releaseListenerCheck.Task.WaitAsync(cancellationToken);
                }

                return Task.FromResult(true);
            };

            var restart = manager.RestartSshTunnelAsync();
            await WaitUntilAsync(() => factory.CreatedClients.Count == 2);
            factory.CreatedClients[1].SimulateHandshake();
            await listenerCheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            _registry.AddOrUpdate(
                mutateEndpoint
                    ? original with { Url = "wss://replacement.example" }
                    : original with { SharedGatewayToken = "second" });
            releaseListenerCheck.TrySetResult(true);

            Assert.False(await restart.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(tunnel.IsActive);
        }
    }

    [Fact]
    public async Task RestartSshTunnelAsync_ActiveGatewayReplacementWithSameConfigFails()
    {
        var (manager, tunnel, factory, tunnelConfig) = await CreateConnectedSshManagerAsync();
        using (manager)
        {
            var restart = manager.RestartSshTunnelAsync();
            await WaitUntilAsync(() => factory.CreatedClients.Count == 2);
            _registry.AddOrUpdate(new GatewayRecord
            {
                Id = "gw-restart-replacement",
                Url = "wss://replacement.example",
                SshTunnel = tunnelConfig,
                SharedGatewayToken = "gateway-token",
            });
            _registry.SetActive("gw-restart-replacement");
            factory.CreatedClients[1].SimulateHandshake();

            Assert.False(await restart.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(tunnel.IsActive);
        }
    }

    [Fact]
    public async Task RestartSshTunnelAsync_TimeoutBeforeTransitionLockReturnsPromptly()
    {
        var (manager, _, _, _) = await CreateConnectedSshManagerAsync(
            restartTimeout: TimeSpan.FromMilliseconds(100));
        using (manager)
        {
            var semaphoreField = typeof(GatewayConnectionManager).GetField(
                "_transitionSemaphore",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic);
            var semaphore = Assert.IsType<SemaphoreSlim>(semaphoreField?.GetValue(manager));
            await semaphore.WaitAsync();
            try
            {
                Assert.False(
                    await manager.RestartSshTunnelAsync()
                        .WaitAsync(TimeSpan.FromSeconds(2)));
            }
            finally
            {
                semaphore.Release();
            }
        }
    }

    private async Task<(
        GatewayConnectionManager Manager,
        CountingTunnelManager Tunnel,
        MockClientFactory Factory,
        SshTunnelConfig TunnelConfig)> CreateConnectedSshManagerAsync(
            TimeSpan? restartTimeout = null,
            TimeSpan? cleanupTimeout = null,
            string tunnelUser = "user",
            string tunnelHost = "host.example")
    {
        var tunnelConfig = new SshTunnelConfig(
            tunnelUser,
            tunnelHost,
            18789,
            45678);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-restart-user",
            Url = "wss://test",
            SharedGatewayToken = "gateway-token",
            SshTunnel = tunnelConfig,
        });
        _registry.SetActive("gw-restart-user");
        _resolver.OperatorCredential = new GatewayCredential("gateway-token", false, "test");
        var tunnel = new CountingTunnelManager();
        var factory = new MockClientFactory();
        var manager = new GatewayConnectionManager(
            _resolver,
            factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: tunnel,
            manualSshRestartTimeout: restartTimeout,
            manualSshRestartCleanupTimeout: cleanupTimeout);

        await manager.ConnectAsync("gw-restart-user");
        factory.CreatedClients[0].SimulateHandshake();
        await WaitUntilAsync(
            () => manager.CurrentSnapshot.OperatorState == RoleConnectionState.Connected);
        return (manager, tunnel, factory, tunnelConfig);
    }

    [Fact]
    public async Task PassiveGatewayRestart_ReusesLiveClientsAndPreservesDurableIdentity()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-restart",
            Url = "wss://test"
        });
        _registry.SetActive("gw-restart");
        var identityDir = _registry.GetIdentityDirectory("gw-restart");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "operator-device-token");
        identity.StoreDeviceTokenForRole("node", "node-device-token");
        var originalBytes = File.ReadAllBytes(Path.Combine(identityDir, "device-key-ed25519.json"));

        var factory = new MockClientFactory();
        var node = new ScriptedNodeConnector
        {
            ConnectAction = (connector, _) =>
            {
                connector.SimulateStatus(ConnectionStatus.Connecting);
                connector.SimulateTransportConnected();
                connector.SimulatePairing(PairingStatus.Paired);
                connector.SimulateStatus(ConnectionStatus.Connected);
            }
        };
        var pairingEvents = 0;
        node.PairingStatusChanged += (_, _) => pairingEvents++;
        using var manager = new GatewayConnectionManager(
            new CredentialResolver(DeviceIdentityFileReader.Instance),
            factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            isNodeEnabled: () => true,
            shouldStartNodeConnection: (_, _) => true);

        await manager.ConnectAsync("gw-restart");
        var operatorLifecycle = Assert.Single(factory.CreatedClients);
        operatorLifecycle.SimulateTransportConnected();
        operatorLifecycle.SimulateHandshake();
        await WaitUntilAsync(() => node.ConnectCount == 1);
        Assert.Equal(1, pairingEvents);

        operatorLifecycle.SimulateStatusChanged(ConnectionStatus.Disconnected);
        node.SimulateStatus(ConnectionStatus.Error);
        await WaitUntilAsync(() =>
            manager.CurrentSnapshot.OperatorState == RoleConnectionState.Connecting &&
            manager.CurrentSnapshot.NodeState == RoleConnectionState.Error);

        operatorLifecycle.SimulateTransportConnected();
        operatorLifecycle.SimulateHandshake();
        node.SimulateStatus(ConnectionStatus.Connecting);
        await WaitUntilAsync(() =>
            manager.CurrentSnapshot.NodeState == RoleConnectionState.Connecting);
        node.SimulateStatus(ConnectionStatus.Connected);
        await WaitUntilAsync(() =>
            manager.CurrentSnapshot.OperatorState == RoleConnectionState.Connected &&
            manager.CurrentSnapshot.NodeState == RoleConnectionState.Connected);

        Assert.Single(factory.CreatedClients);
        Assert.False(operatorLifecycle.IsDisposed);
        Assert.Equal(1, node.ConnectCount);
        Assert.Equal(1, pairingEvents);
        Assert.Equal(PairingStatus.Paired, node.PairingStatus);
        Assert.Equal(
            "operator-device-token",
            DeviceIdentity.TryReadStoredDeviceTokenForRole(identityDir, "operator"));
        Assert.Equal(
            "node-device-token",
            DeviceIdentity.TryReadStoredDeviceTokenForRole(identityDir, "node"));
        Assert.Equal(
            originalBytes,
            File.ReadAllBytes(Path.Combine(identityDir, "device-key-ed25519.json")));
        Assert.Empty(Directory.GetFiles(identityDir, ".device-key-ed25519.json.*.tmp"));
    }

    [Fact]
    public async Task TerminalNodeFailure_AllowsNextOperatorHandshakeToRestartNode()
    {
        SetupGateway("gw-terminal-node", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("operator-token", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-token", false, "test");
        var node = new ScriptedNodeConnector
        {
            ConnectAction = (connector, _) => connector.SimulateStatus(ConnectionStatus.Connected)
        };
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            isNodeEnabled: () => true,
            shouldStartNodeConnection: (_, _) => true);

        await manager.ConnectAsync("gw-terminal-node");
        var operatorLifecycle = Assert.Single(_factory.CreatedClients);
        operatorLifecycle.SimulateHandshake();
        await WaitUntilAsync(() => node.ConnectCount == 1);

        node.SimulateConnectionFailure(GatewayErrorKind.TokenDrift);
        node.SimulateStatus(ConnectionStatus.Error);
        operatorLifecycle.SimulateHandshake();

        await WaitUntilAsync(() => node.ConnectCount == 2);
        Assert.Equal(RoleConnectionState.Connected, manager.CurrentSnapshot.NodeState);
    }

    [Fact]
    public async Task NodeProtocolMismatch_PropagatesDetailsAndRemainsTerminal()
    {
        SetupGateway("gw-node-protocol", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("operator-token", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-token", false, "test");
        var node = new ScriptedNodeConnector();
        using var activities = new ActivityCollector();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            isNodeEnabled: () => true,
            shouldStartNodeConnection: (_, _) => true);

        await manager.ConnectAsync("gw-node-protocol");
        Assert.Single(_factory.CreatedClients).SimulateHandshake();
        await WaitUntilAsync(() => node.ConnectCount == 1);
        node.SimulateProtocolCompatibility(
            GatewayProtocolCompatibility.FromGatewayExpectation(5, 3));
        node.SimulateConnectionFailure(GatewayErrorKind.ProtocolMismatch);
        node.SimulateStatus(ConnectionStatus.Error);
        await WaitUntilAsync(() => manager.CurrentSnapshot.NodeState == RoleConnectionState.Error);
        node.SimulateStatus(ConnectionStatus.Disconnected);
        await Task.Delay(50);

        var snapshot = manager.CurrentSnapshot;
        Assert.Equal(RoleConnectionState.Error, snapshot.NodeState);
        Assert.Equal(GatewayErrorKind.ProtocolMismatch, snapshot.NodeErrorKind);
        Assert.Equal(
            GatewayProtocolCompatibilityState.GatewayTooNew,
            snapshot.ProtocolCompatibility.State);
        Assert.Equal(GatewayProtocolCompatibilityRole.Node, snapshot.ProtocolCompatibilityRole);
        Assert.Equal(5, snapshot.ProtocolCompatibility.GatewayExpectedProtocol);
        Assert.Equal(3, snapshot.ProtocolCompatibility.GatewayMinimumProtocol);
        Assert.False(snapshot.ProtocolCompatibility.Retryable);

        var root = Assert.Single(
            activities.GetStopped(),
            activity => activity.OperationName == NodeConnectionCoordinator.NodeConnectSpanName);
        Assert.Equal(
            "protocolmismatch",
            root.GetTagItem(OpenClawTelemetryTagKey.ErrorCategory.ToTelemetryName()));
        Assert.Equal(
            "gateway_too_new",
            root.GetTagItem(OpenClawTelemetryTagKey.ProtocolCompatibility.ToTelemetryName()));
        Assert.Equal(
            "newer",
            root.GetTagItem(OpenClawTelemetryTagKey.GatewayProtocol.ToTelemetryName()));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public async Task SuccessfulNodeHandshake_PreservesAcceptedRoleProtocols(int protocol)
    {
        SetupGateway($"gw-node-protocol-{protocol}", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("operator-token", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-token", false, "test");
        var node = new ScriptedNodeConnector
        {
            ConnectAction = (connector, _) =>
            {
                connector.SimulateStatus(ConnectionStatus.Connecting);
                connector.SimulateProtocolCompatibility(
                    GatewayProtocolCompatibility.Compatible(protocol));
                connector.SimulateStatus(ConnectionStatus.Connected);
            }
        };
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            isNodeEnabled: () => true,
            shouldStartNodeConnection: (_, _) => true);

        await manager.ConnectAsync($"gw-node-protocol-{protocol}");
        var operatorLifecycle = Assert.Single(_factory.CreatedClients);
        operatorLifecycle.SimulateProtocolCompatibility(
            GatewayProtocolCompatibility.Compatible(protocol));
        operatorLifecycle.SimulateHandshake();
        await WaitUntilAsync(() =>
            manager.CurrentSnapshot.NodeState == RoleConnectionState.Connected);

        var snapshot = manager.CurrentSnapshot;
        Assert.Equal(
            protocol,
            snapshot.OperatorProtocolCompatibility.SelectedProtocol);
        Assert.Equal(
            protocol,
            snapshot.NodeProtocolCompatibility.SelectedProtocol);
        Assert.Equal(protocol, snapshot.ProtocolCompatibility.SelectedProtocol);
        Assert.Equal(
            GatewayProtocolCompatibilityRole.Operator,
            snapshot.ProtocolCompatibilityRole);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public async Task NodePairedWithoutConnectedStatus_PublishesAcceptedProtocol(int protocol)
    {
        SetupGateway($"gw-node-paired-protocol-{protocol}", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("operator-token", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-token", false, "test");
        var node = new ScriptedNodeConnector
        {
            ConnectAction = (connector, _) =>
            {
                connector.SimulateStatus(ConnectionStatus.Connecting);
                connector.SimulatePairing(PairingStatus.Pending);
            }
        };
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            isNodeEnabled: () => true,
            shouldStartNodeConnection: (_, _) => true);

        await manager.ConnectAsync($"gw-node-paired-protocol-{protocol}");
        var operatorLifecycle = Assert.Single(_factory.CreatedClients);
        operatorLifecycle.SimulateProtocolCompatibility(
            GatewayProtocolCompatibility.Compatible(protocol));
        operatorLifecycle.SimulateHandshake();
        await WaitUntilAsync(() =>
            manager.CurrentSnapshot.NodeState == RoleConnectionState.PairingRequired);

        node.SimulateProtocolCompatibility(
            GatewayProtocolCompatibility.Compatible(protocol));
        node.SimulatePairing(PairingStatus.Paired);
        await WaitUntilAsync(() =>
            manager.CurrentSnapshot.NodeState == RoleConnectionState.Connected);

        var snapshot = manager.CurrentSnapshot;
        Assert.False(node.IsConnected);
        Assert.Equal(protocol, snapshot.NodeProtocolCompatibility.SelectedProtocol);
        Assert.Equal(protocol, snapshot.ProtocolCompatibility.SelectedProtocol);
    }

    [Fact]
    public async Task OptionalTokenProbeFailure_DoesNotMarkConnectedOperatorAsError()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-token-probe",
            Url = "wss://test",
            BootstrapToken = "bootstrap-token"
        });
        _registry.SetActive("gw-token-probe");
        var identityDir = _registry.GetIdentityDirectory("gw-token-probe");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "operator-token");
        identity.StoreDeviceTokenForRole("node", "node-token");
        var node = new ScriptedNodeConnector();
        using var manager = new GatewayConnectionManager(
            new CredentialResolver(DeviceIdentityFileReader.Instance),
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node);

        await manager.ConnectAsync("gw-token-probe");
        var operatorLifecycle = Assert.Single(_factory.CreatedClients);
        operatorLifecycle.SimulateHandshake();
        await WaitUntilAsync(() =>
            manager.CurrentSnapshot.OperatorState == RoleConnectionState.Connected);

        var identityPath = Path.Combine(identityDir, "device-key-ed25519.json");
        using (new FileStream(identityPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            node.SimulateStatus(ConnectionStatus.Connected);
            await WaitUntilAsync(() =>
                manager.Diagnostics.GetAll().Any(item =>
                    item.Category == "identity" &&
                    item.Message.Contains("clearing bootstrap credentials", StringComparison.Ordinal)));
        }

        Assert.Equal(RoleConnectionState.Connected, manager.CurrentSnapshot.OperatorState);
        Assert.Same(operatorLifecycle.DataClient, manager.OperatorClient);
        Assert.False(operatorLifecycle.IsDisposed);
    }

    [Fact]
    public async Task ExplicitNodeStart_SupersedesAutomaticStartWithoutClearingLifecycleGuard()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-node-race",
            Url = "wss://test"
        });
        _registry.SetActive("gw-node-race");
        var resolver = new MockCredentialResolver
        {
            OperatorCredential = new GatewayCredential("operator-token", false, "test"),
            NodeCredential = new GatewayCredential("node-token", false, "test")
        };
        var factory = new MockClientFactory();
        var firstStartEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var node = new ScriptedNodeConnector
        {
            ConnectAsyncAction = async (connector, _, cancellationToken) =>
            {
                if (connector.ConnectCount == 1)
                {
                    firstStartEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return;
                }

                connector.SimulateStatus(ConnectionStatus.Connecting);
                connector.SimulatePairing(PairingStatus.Paired);
                connector.SimulateStatus(ConnectionStatus.Connected);
            }
        };
        using var manager = new GatewayConnectionManager(
            resolver,
            factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            isNodeEnabled: () => true,
            shouldStartNodeConnection: (_, _) => true);

        await manager.ConnectAsync("gw-node-race");
        var operatorLifecycle = Assert.Single(factory.CreatedClients);
        operatorLifecycle.SimulateHandshake();
        await firstStartEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await manager.ConnectNodeOnlyAsync("gw-node-race");
        Assert.Equal(2, node.ConnectCount);
        Assert.True(node.IsConnected);

        operatorLifecycle.SimulateHandshake();
        // slopwatch-ignore: SW004 Bounded delay lets the async handshake handler attempt node startup.
        await Task.Delay(100);

        Assert.Equal(2, node.ConnectCount);
        Assert.Single(factory.CreatedClients);
        Assert.False(operatorLifecycle.IsDisposed);
    }

    [Fact]
    public async Task ActivityCollector_ExcludesActivitiesFromUnrelatedExecutionContext()
    {
        using var activities = new ActivityCollector();

        var expected = OpenClawTelemetry.StartDetachedActivity("test.connection.expected");
        Task unrelatedTask;
        var flow = ExecutionContext.SuppressFlow();
        try
        {
            unrelatedTask = Task.Run(() =>
            {
                var unrelated = OpenClawTelemetry.StartDetachedActivity("test.connection.unrelated");
                OpenClawTelemetry.StopDetachedActivity(unrelated);
            });
        }
        finally
        {
            flow.Undo();
        }

        await unrelatedTask;
        OpenClawTelemetry.StopDetachedActivity(expected);

        var activity = Assert.Single(activities.GetStopped());
        Assert.Equal("test.connection.expected", activity.OperationName);
    }

    [Fact]
    public void ActivityCollector_RejectsOutOfOrderDisposal()
    {
        using var outer = new ActivityCollector();
        using var inner = new ActivityCollector();

        var error = Assert.Throws<InvalidOperationException>(outer.Dispose);

        Assert.Equal("Activity collectors must be disposed in reverse creation order.", error.Message);
    }

    [Fact]
    public void ActivityCollector_DisposeIsIdempotent()
    {
        var collector = new ActivityCollector();

        collector.Dispose();
        collector.Dispose();
    }

    [Fact]
    public void ActivityCollector_CapturesActivityWithStringParentId()
    {
        using var activities = new ActivityCollector();
        using var source = new ActivitySource(OpenClawActivitySourceName.OpenClaw.ToTelemetryName());
        var parentId = $"00-{ActivityTraceId.CreateRandom()}-{ActivitySpanId.CreateRandom()}-01";

        var activity = source.StartActivity(
            "test.connection.string_parent",
            System.Diagnostics.ActivityKind.Internal,
            parentId);

        Assert.NotNull(activity);
        activity.Stop();
        activity.Dispose();
        var captured = Assert.Single(activities.GetStopped());
        Assert.Equal("test.connection.string_parent", captured.OperationName);
        Assert.Equal(1, activities.StringParentSamples);
    }

    /// <summary>
    /// Regression guard for the post-onboarding "don't cancel an in-flight reconnect"
    /// path in App.OnboardingCompleted. When the V2 GatewayWelcome wizard saves a new
    /// provider/model config the gateway emits a 1012 shutdown and clients enter the
    /// Connecting state via the auto-reconnect timer. The App handler must see
    /// OperatorState == Connecting from CurrentSnapshot (without poking OperatorClient
    /// internals) so it can skip the redundant reconnect call.
    /// </summary>
    [Fact]
    public async Task CurrentSnapshot_OperatorState_IsConnecting_WhileConnectInFlight()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await _manager.ConnectAsync("gw-1");

        // Mid-connect (handshake not yet succeeded): operator role-state should be Connecting,
        // and the overall snapshot mirrors it. This is the signal App.OnboardingCompleted
        // uses to avoid canceling an in-flight reconnect from a gateway-restart event.
        Assert.Equal(RoleConnectionState.Connecting, _manager.CurrentSnapshot.OperatorState);
        Assert.Equal(OverallConnectionState.Connecting, _manager.CurrentSnapshot.OverallState);
    }

    [Fact]
    public async Task ConnectAsync_CreatesClient()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await _manager.ConnectAsync("gw-1");

        Assert.Single(_factory.CreatedClients);
        Assert.NotNull(_manager.OperatorClient);
    }

    [Fact]
    public async Task ConnectAsync_WhenIdentityLoadFails_ReportsPersistedIdentityError()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");
        _factory.CreateException = new DeviceIdentityLoadException(
            Path.Combine(_tempDir, "device-key-ed25519.json"),
            new JsonException("simulated corrupt identity"));

        await _manager.ConnectAsync("gw-1");

        Assert.Equal(RoleConnectionState.Error, _manager.CurrentSnapshot.OperatorState);
        Assert.Equal(
            DeviceIdentityLoadException.RecoveryMessage,
            _manager.CurrentSnapshot.OperatorError);
        Assert.Null(_manager.OperatorClient);
        Assert.Contains(
            _manager.Diagnostics.GetAll(),
            item => item.Category == "identity" &&
                item.Message == "Stored device identity could not be loaded");
    }

    [Fact]
    public async Task ConnectAsync_WhenIdentityLoadFailsAfterTunnelStart_StopsTunnel()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh-identity",
            Url = "wss://remote.example",
            SshTunnel = new SshTunnelConfig("user", "host.example", 18789, 45678)
        });
        _registry.SetActive("gw-ssh-identity");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");
        _factory.CreateException = new DeviceIdentityLoadException(
            Path.Combine(_tempDir, "device-key-ed25519.json"),
            new JsonException("simulated corrupt identity"));
        var tunnel = new CountingTunnelManager();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: tunnel);

        await manager.ConnectAsync("gw-ssh-identity");

        Assert.Equal(1, tunnel.StartCount);
        Assert.Equal(1, tunnel.StopCount);
        Assert.False(tunnel.IsActive);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.OperatorState);
    }

    [Fact]
    public async Task DisconnectAsync_TransitionsToIdle()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");
        using var activities = new ActivityCollector();
        await _manager.ConnectAsync("gw-1");

        await _manager.DisconnectAsync();

        Assert.Equal(OverallConnectionState.Idle, _manager.CurrentSnapshot.OverallState);
        Assert.Null(_manager.OperatorClient);
        var root = Assert.Single(
            activities.GetStopped(),
            activity => activity.OperationName == GatewayConnectionManager.OperatorConnectSpanName);
        Assert.Equal(ActivityStatusCode.Unset, root.Status);
        Assert.Equal("canceled", root.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Equal(
            "cancelled",
            root.GetTagItem(OpenClawTelemetryTagKey.ErrorCategory.ToTelemetryName()));
    }

    [Fact]
    public async Task SwitchGatewayAsync_DisconnectsAndReconnects()
    {
        SetupGateway("gw-1", "wss://test1");
        SetupGateway("gw-2", "wss://test2");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await _manager.ConnectAsync("gw-1");
        await _manager.SwitchGatewayAsync("gw-2");

        Assert.Equal("gw-2", _manager.CurrentSnapshot.GatewayId);
        Assert.Equal("wss://test2", _manager.ActiveGatewayUrl);
    }

    [Fact]
    public async Task SwitchGatewayAsync_UsesTargetGatewayIdentityAndCredential()
    {
        _registry.AddOrUpdate(new GatewayRecord { Id = "gw-1", Url = "wss://test1" });
        _registry.AddOrUpdate(new GatewayRecord { Id = "gw-2", Url = "wss://test2" });
        _registry.SetActive("gw-1");

        var identity1 = new DeviceIdentity(_registry.GetIdentityDirectory("gw-1"), NullLogger.Instance);
        identity1.Initialize();
        identity1.StoreDeviceTokenForRole("operator", "operator-token-1");
        var identity2 = new DeviceIdentity(_registry.GetIdentityDirectory("gw-2"), NullLogger.Instance);
        identity2.Initialize();
        identity2.StoreDeviceTokenForRole("operator", "operator-token-2");

        var resolver = new CredentialResolver(new DeviceIdentityFileReader());
        var factory = new MockClientFactory();
        using var manager = new GatewayConnectionManager(
            resolver,
            factory,
            _registry,
            NullLogger.Instance);

        await manager.ConnectAsync("gw-1");
        await manager.SwitchGatewayAsync("gw-2");

        Assert.Equal(["operator-token-1", "operator-token-2"], factory.CreatedCredentials.Select(c => c.Token).ToArray());
        Assert.Equal(
            [_registry.GetIdentityDirectory("gw-1"), _registry.GetIdentityDirectory("gw-2")],
            factory.CreatedIdentityPaths);
        Assert.Equal(["wss://test1", "wss://test2"], factory.CreatedGatewayUrls);
        Assert.Equal("gw-2", _registry.ActiveGatewayId);
    }

    [Fact]
    public async Task SwitchGatewayAsync_PersistsActiveGatewayIdAfterReload()
    {
        SetupGateway("gw-1", "wss://test1");
        SetupGateway("gw-2", "wss://test2");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await _manager.ConnectAsync("gw-1");
        await _manager.SwitchGatewayAsync("gw-2");

        var reloaded = new GatewayRegistry(_tempDir);
        reloaded.Load();

        Assert.Equal("gw-2", reloaded.ActiveGatewayId);
        Assert.Equal("gw-2", reloaded.GetActive()?.Id);
    }

    [Fact]
    public async Task SwitchGatewayAsync_UnknownGateway_DoesNotPersistInvalidActiveId()
    {
        SetupGateway("gw-1", "wss://test1");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await _manager.SwitchGatewayAsync("missing-gateway");

        Assert.Equal("gw-1", _registry.ActiveGatewayId);
        var reloaded = new GatewayRegistry(_tempDir);
        reloaded.Load();
        Assert.Equal("gw-1", reloaded.ActiveGatewayId);
        Assert.Empty(_factory.CreatedClients);
    }

    [Fact]
    public async Task SwitchGatewayAsync_SaveFailureWithNoPreviousActive_ClearsInMemoryActiveId()
    {
        var fs = new ThrowingWriteFileSystem();
        var registry = new GatewayRegistry(_tempDir, fs);
        registry.AddOrUpdate(new GatewayRecord { Id = "gw-1", Url = "wss://test1" });
        var resolver = new MockCredentialResolver
        {
            OperatorCredential = new GatewayCredential("tok", false, "test")
        };
        var factory = new MockClientFactory();
        using var manager = new GatewayConnectionManager(
            resolver,
            factory,
            registry,
            NullLogger.Instance);

        await Assert.ThrowsAsync<IOException>(() => manager.SwitchGatewayAsync("gw-1"));

        Assert.Null(registry.ActiveGatewayId);
        Assert.Empty(factory.CreatedClients);
    }

    [Fact]
    public async Task SwitchGatewayAsync_SaveFailureWithPreviousActive_PreservesActiveGatewayAndLiveClient()
    {
        var fs = new ThrowingWriteFileSystem();
        var registry = new GatewayRegistry(_tempDir, fs);
        registry.AddOrUpdate(new GatewayRecord { Id = "gw-1", Url = "wss://test1" });
        registry.AddOrUpdate(new GatewayRecord { Id = "gw-2", Url = "wss://test2" });
        registry.SetActive("gw-1");
        var resolver = new MockCredentialResolver
        {
            OperatorCredential = new GatewayCredential("tok", false, "test")
        };
        var factory = new MockClientFactory();
        using var manager = new GatewayConnectionManager(
            resolver,
            factory,
            registry,
            NullLogger.Instance);
        await manager.ConnectAsync("gw-1");
        var activeLifecycle = Assert.Single(factory.CreatedClients);

        await Assert.ThrowsAsync<IOException>(() => manager.SwitchGatewayAsync("gw-2"));

        Assert.Equal("gw-1", registry.ActiveGatewayId);
        Assert.Same(activeLifecycle.DataClient, manager.OperatorClient);
        Assert.False(activeLifecycle.IsDisposed);
        Assert.Single(factory.CreatedClients);
    }

    [Fact]
    public async Task ApplySetupCodeAsync_SaveFailure_PreservesActiveGatewayAndLiveClient()
    {
        var fs = new ThrowingWriteFileSystem();
        var registry = new GatewayRegistry(_tempDir, fs);
        registry.AddOrUpdate(new GatewayRecord { Id = "gw-1", Url = "wss://test1" });
        registry.SetActive("gw-1");
        var resolver = new MockCredentialResolver
        {
            OperatorCredential = new GatewayCredential("tok", false, "test")
        };
        var factory = new MockClientFactory();
        using var manager = new GatewayConnectionManager(
            resolver,
            factory,
            registry,
            NullLogger.Instance);
        await manager.ConnectAsync("gw-1");
        var activeLifecycle = Assert.Single(factory.CreatedClients);
        var setupCode = BuildSetupCode("wss://test2", "bootstrap-token");

        var result = await manager.ApplySetupCodeAsync(setupCode);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal("gw-1", registry.ActiveGatewayId);
        Assert.Same(activeLifecycle.DataClient, manager.OperatorClient);
        Assert.False(activeLifecycle.IsDisposed);
        Assert.Single(factory.CreatedClients);
        Assert.Null(registry.FindByUrl("wss://test2"));
    }

    [Fact]
    public async Task ApplySetupCodeAsync_ClearsPriorDisconnectedIntent()
    {
        SetupGateway("gw-1", "wss://test1");
        _manager.SetGatewayConnectionIntent("gw-1", shouldBeConnected: false);

        var result = await _manager.ApplySetupCodeAsync(
            BuildSetupCode("wss://test1", "bootstrap-token"));

        Assert.Equal(SetupCodeOutcome.Success, result.Outcome);
        Assert.True(_manager.IsAutomaticReconnectAllowed("gw-1"));
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_ClearsPriorDisconnectedIntent()
    {
        SetupGateway("gw-1", "wss://test1");
        _manager.SetGatewayConnectionIntent("gw-1", shouldBeConnected: false);
        _resolver.OperatorCredential = new GatewayCredential(
            "shared-token",
            IsBootstrapToken: false,
            CredentialResolver.SourceSharedGatewayToken);

        var result = await _manager.ConnectWithSharedTokenAsync(
            "wss://test1",
            "shared-token");

        Assert.Equal(SetupCodeOutcome.Success, result.Outcome);
        Assert.True(_manager.IsAutomaticReconnectAllowed("gw-1"));
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_CommittedCallbackFailureRollsBackRegistry()
    {
        SetupGateway("gw-1", "wss://test1");
        _resolver.OperatorCredential = new GatewayCredential(
            "shared-token",
            IsBootstrapToken: false,
            CredentialResolver.SourceSharedGatewayToken);

        var result = await _manager.ConnectWithSharedTokenAsync(
            "wss://test2",
            "shared-token",
            sshTunnel: null,
            onGatewayCommitted: (_, _) =>
                throw new InvalidOperationException("settings persistence failed"));

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-1", _registry.ActiveGatewayId);
        Assert.Null(_registry.FindByUrl("wss://test2"));
        Assert.Empty(_factory.CreatedClients);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_PostCommitConnectionFailureReportsCommittedGateway()
    {
        SetupGateway("gw-1", "wss://test1");
        _resolver.OperatorCredential = null;

        var result = await _manager.ConnectWithSharedTokenAsync(
            "wss://test1",
            "shared-token");

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("wss://test1", result.GatewayUrl);
        Assert.Equal("shared-token", _registry.GetById("gw-1")?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SshReplacementClearsManagedLocalOwnership()
    {
        var ssh = new SshTunnelConfig("user", "remote.example", 18789, 45678);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "ws://127.0.0.1:18789",
            IsLocal = true,
            FriendlyName = "Local (OpenClawGateway)",
            SetupManagedDistroName = "OpenClawGateway",
            RequiresV2Signature = true,
        });
        _registry.SetActive("gw-1");
        _resolver.OperatorCredential = new GatewayCredential(
            "shared-token",
            IsBootstrapToken: false,
            CredentialResolver.SourceSharedGatewayToken);
        var tunnel = new CountingTunnelManager();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: tunnel);

        var result = await manager.ConnectWithSharedTokenAsync(
            "ws://127.0.0.1:18789",
            "shared-token",
            ssh);

        Assert.Equal(SetupCodeOutcome.Success, result.Outcome);
        var updated = Assert.IsType<GatewayRecord>(_registry.GetById("gw-1"));
        Assert.Equal(ssh, updated.SshTunnel);
        Assert.Null(updated.SetupManagedDistroName);
        Assert.False(updated.RequiresV2Signature);
        Assert.Null(updated.FriendlyName);
    }

    [Fact]
    public async Task CredentialReplacementOperations_WaitForAutomaticLifecycleLease()
    {
        var autoRepairLease = _manager.TryAcquireGatewayLifecycleLease();
        Assert.NotNull(autoRepairLease);

        var setupTask = _manager.ApplySetupCodeAsync(
            BuildSetupCode("wss://setup.example", "bootstrap-token"));
        await Task.Delay(50);
        Assert.False(setupTask.IsCompleted);

        autoRepairLease!.Dispose();
        Assert.Equal(
            SetupCodeOutcome.Success,
            (await setupTask.WaitAsync(TimeSpan.FromSeconds(2))).Outcome);

        _resolver.OperatorCredential = new GatewayCredential(
            "shared-token",
            IsBootstrapToken: false,
            CredentialResolver.SourceSharedGatewayToken);
        autoRepairLease = _manager.TryAcquireGatewayLifecycleLease();
        Assert.NotNull(autoRepairLease);
        var sharedTask = _manager.ConnectWithSharedTokenAsync(
            "wss://shared.example",
            "shared-token");
        await Task.Delay(50);
        Assert.False(sharedTask.IsCompleted);

        autoRepairLease!.Dispose();
        Assert.Equal(
            SetupCodeOutcome.Success,
            (await sharedTask.WaitAsync(TimeSpan.FromSeconds(2))).Outcome);
    }

    [Fact]
    public async Task ApplySetupCodeAsync_PreservesExistingDeviceTokensWhileForcingBootstrap()
    {
        SetupGateway("gw-1", "wss://test1");
        var identityDir = _registry.GetIdentityDirectory("gw-1");
        var identity = new DeviceIdentity(identityDir);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "operator-old");
        identity.StoreDeviceTokenForRole("node", "node-old");

        var result = await _manager.ApplySetupCodeAsync(
            BuildSetupCode("wss://test1", "bootstrap-token"));

        Assert.Equal(SetupCodeOutcome.Success, result.Outcome);
        Assert.Equal(
            "operator-old",
            DeviceIdentity.TryReadStoredDeviceTokenForRole(identityDir, "operator"));
        Assert.Equal(
            "node-old",
            DeviceIdentity.TryReadStoredDeviceTokenForRole(identityDir, "node"));
        Assert.True(Assert.Single(_factory.CreatedCredentials).IsBootstrapToken);
    }

    [Fact]
    public async Task ApplySetupCodeAsync_IdentityFailureDoesNotForceBootstrapOnLaterConnect()
    {
        SetupGateway("gw-1", "wss://test1");
        var identityDir = _registry.GetIdentityDirectory("gw-1");
        Directory.CreateDirectory(identityDir);
        File.WriteAllText(Path.Combine(identityDir, "device-key-ed25519.json"), "{ broken json");
        var factory = new MockClientFactory();
        using var manager = new GatewayConnectionManager(
            new CredentialResolver(DeviceIdentityFileReader.Instance),
            factory,
            _registry,
            NullLogger.Instance);

        var setupResult = await manager.ApplySetupCodeAsync(
            BuildSetupCode("wss://test1", "bootstrap-token"));
        Assert.Equal(SetupCodeOutcome.ConnectionFailed, setupResult.Outcome);

        Directory.Delete(identityDir, recursive: true);
        var identity = new DeviceIdentity(identityDir);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "operator-token");
        await manager.DisconnectAsync();
        await manager.ConnectAsync("gw-1");

        var credential = Assert.Single(factory.CreatedCredentials);
        Assert.False(credential.IsBootstrapToken);
        Assert.Equal(CredentialResolver.SourceDeviceToken, credential.Source);
    }

    [Fact]
    public async Task StaleOldGatewayHandshakeAfterSwitch_DoesNotMutateCurrentSnapshot()
    {
        SetupGateway("gw-1", "wss://test1");
        SetupGateway("gw-2", "wss://test2");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await _manager.ConnectAsync("gw-1");
        var oldGatewayLifecycle = _factory.CreatedClients[0];
        await _manager.SwitchGatewayAsync("gw-2");

        oldGatewayLifecycle.SimulateHandshake();
        // slopwatch-ignore: SW004 Bounded wait gives a wrongly accepted stale async event time to mutate state.
        await Task.Delay(50);

        Assert.Equal("gw-2", _manager.CurrentSnapshot.GatewayId);
        Assert.Equal("wss://test2", _manager.CurrentSnapshot.GatewayUrl);
        Assert.Equal(RoleConnectionState.Connecting, _manager.CurrentSnapshot.OperatorState);
        Assert.Null(_registry.GetById("gw-1")?.LastConnected);
    }

    [Fact]
    public async Task StaleOldGatewayDeviceTokenAfterSwitch_DoesNotPersistToCurrentIdentity()
    {
        var capturedTokens = new List<(string path, string token, string role)>();
        var store = new CaptureIdentityStore(capturedTokens);
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            identityStore: store);
        SetupGateway("gw-1", "wss://test1");
        SetupGateway("gw-2", "wss://test2");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await manager.ConnectAsync("gw-1");
        var oldGatewayLifecycle = _factory.CreatedClients[0];
        await manager.SwitchGatewayAsync("gw-2");

        oldGatewayLifecycle.SimulateDeviceTokenReceived("old-gateway-token", "operator");
        // slopwatch-ignore: SW004 Bounded wait gives a wrongly accepted stale async event time to persist credentials.
        await Task.Delay(50);

        Assert.DoesNotContain(capturedTokens, token => token.token == "old-gateway-token");
        Assert.Equal("gw-2", manager.CurrentSnapshot.GatewayId);
    }

    [Fact]
    public async Task StaleOldGatewayV2FallbackAfterSwitch_DoesNotMarkCurrentGatewayAsV2Required()
    {
        SetupGateway("gw-1", "wss://test1");
        SetupGateway("gw-2", "wss://test2");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await _manager.ConnectAsync("gw-1");
        var oldGatewayLifecycle = _factory.CreatedClients[0];
        await _manager.SwitchGatewayAsync("gw-2");

        oldGatewayLifecycle.SimulateV2SignatureFallback();
        await WaitUntilAsync(() => _registry.GetById("gw-1")?.RequiresV2Signature == true);

        Assert.False(_registry.GetById("gw-2")?.RequiresV2Signature);
        Assert.False(_factory.CreatedClients[1].DataClient.UseV2Signature);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RevalidatesDurableTokensUnderTransitionSemaphore()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "ws://127.0.0.1:9",
            SshTunnel = new SshTunnelConfig("user", "host.example", 18789, 45678)
        });
        _registry.SetActive("gw-1");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");
        var tunnel = new BlockingTunnelManager();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: tunnel);
        var connectTask = manager.ConnectAsync("gw-1");
        await tunnel.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var replaceTask = manager.ConnectWithSharedTokenAsync("ws://127.0.0.1:9", "bad-shared-token");
        var identityDir = _registry.GetIdentityDirectory("gw-1");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "operator-token");
        tunnel.AllowStart.SetResult(true);
        await connectTask.WaitAsync(TimeSpan.FromSeconds(2));

        var result = await replaceTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Null(_registry.GetById("gw-1")?.SharedGatewayToken);
        Assert.Equal("operator-token", DeviceIdentity.TryReadStoredDeviceToken(identityDir));
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SshReplacementFailsClosedThroughTunnel()
    {
        var ssh = new SshTunnelConfig("user", "host.example", 18789, 45678);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh",
            Url = "wss://remote.example",
            SshTunnel = ssh,
        });
        _registry.SetActive("gw-ssh");
        var identityDir = _registry.GetIdentityDirectory("gw-ssh");
        var identity = new DeviceIdentity(identityDir);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "operator-token");
        var tunnel = new FailingTunnelManager();
        var activeTunnel = new CountingTunnelManager();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: activeTunnel,
            validationTunnelFactory: () => tunnel);

        var result = await manager.ConnectWithSharedTokenAsync(
            "wss://remote.example",
            "replacement-token",
            ssh);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Contains("tunnel failed", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Null(_registry.GetById("gw-ssh")?.SharedGatewayToken);
        Assert.Equal(
            "operator-token",
            DeviceIdentity.TryReadStoredDeviceTokenForRole(identityDir, "operator"));
    }

    [Fact]
    public async Task SshReconnectAuthorization_RequiresCurrentOwnedListener()
    {
        var ssh = new SshTunnelConfig("user", "host.example", 18789, 45678);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh",
            Url = "wss://remote.example",
            SharedGatewayToken = "shared-token",
            SshTunnel = ssh,
        });
        _registry.SetActive("gw-ssh");
        _resolver.OperatorCredential = new GatewayCredential(
            "shared-token",
            IsBootstrapToken: false,
            CredentialResolver.SourceSharedGatewayToken);
        var tunnel = new CountingTunnelManager();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: tunnel);

        await manager.ConnectAsync("gw-ssh");
        var lifecycle = Assert.Single(_factory.CreatedClients);
        var authorizeReconnect = Assert.IsType<Func<CancellationToken, Task<ReconnectAuthorizationResult>>>(
            lifecycle.DataClient.ReconnectAuthorizationAsync);

        tunnel.OwnedListenerReady = false;
        var authorization = await authorizeReconnect(CancellationToken.None);

        Assert.False(authorization.Allowed);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, authorization.FailureKind);
        Assert.Contains("credentials were not sent", authorization.Detail);

        lifecycle.SimulateStatusChanged(ConnectionStatus.Error);
        await WaitUntilAsync(() =>
            manager.CurrentSnapshot.OperatorState == RoleConnectionState.Error);
        Assert.Equal(
            GatewayErrorKind.LocalPortConflict,
            manager.CurrentSnapshot.OperatorErrorKind);
        Assert.Contains(
            "credentials were not sent",
            manager.CurrentSnapshot.OperatorError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SshHandshakeAuthorization_RejectsEndpointOrCredentialMutation(
        bool mutateEndpoint)
    {
        var ssh = new SshTunnelConfig("user", "host.example", 18789, 45678);
        var original = new GatewayRecord
        {
            Id = "gw-ssh-mutation",
            Url = "wss://remote.example",
            SharedGatewayToken = "first",
            SshTunnel = ssh,
        };
        _registry.AddOrUpdate(original);
        _registry.SetActive(original.Id);
        _resolver.OperatorCredential = new GatewayCredential(
            "first",
            IsBootstrapToken: false,
            CredentialResolver.SourceSharedGatewayToken);
        var tunnel = new CountingTunnelManager();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: tunnel);

        await manager.ConnectAsync(original.Id);
        var authorizeHandshake = Assert.IsType<
            Func<CancellationToken, Task<ReconnectAuthorizationResult>>>(
            Assert.Single(_factory.CreatedClients).DataClient.HandshakeAuthorizationAsync);
        _registry.AddOrUpdate(
            mutateEndpoint
                ? original with { Url = "wss://replacement.example" }
                : original with { SharedGatewayToken = "second" });

        var authorization = await authorizeHandshake(CancellationToken.None);

        Assert.False(authorization.Allowed);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, authorization.FailureKind);
        Assert.Contains("changed before", authorization.Detail);
    }

    [Fact]
    public async Task SshOwnershipFailure_DoesNotStopReplacementTunnelGeneration()
    {
        var ssh = new SshTunnelConfig("user", "host.example", 18789, 45678);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh-owner-replacement",
            Url = "wss://remote.example",
            SharedGatewayToken = "first",
            SshTunnel = ssh,
        });
        _registry.SetActive("gw-ssh-owner-replacement");
        _resolver.OperatorCredential = new GatewayCredential(
            "first",
            IsBootstrapToken: false,
            CredentialResolver.SourceSharedGatewayToken);
        var tunnel = new CountingTunnelManager();
        tunnel.OwnedListenerCheckAsync = _ =>
        {
            tunnel.OwnershipGeneration++;
            return Task.FromResult(false);
        };
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: tunnel);

        await manager.ConnectAsync("gw-ssh-owner-replacement");

        Assert.True(tunnel.IsActive);
        Assert.Equal(0, tunnel.StopCount);
        Assert.Empty(_factory.CreatedClients);
    }

    [Fact]
    public async Task SshConnectWithoutTunnelManager_FailsBeforeClientCreation()
    {
        var ssh = new SshTunnelConfig("user", "host.example", 18789, 45678);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh",
            Url = "wss://remote.example",
            SharedGatewayToken = "shared-token",
            SshTunnel = ssh,
        });
        _registry.SetActive("gw-ssh");
        _resolver.OperatorCredential = new GatewayCredential(
            "shared-token",
            IsBootstrapToken: false,
            CredentialResolver.SourceSharedGatewayToken);
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance);

        await manager.ConnectAsync("gw-ssh");

        Assert.Empty(_factory.CreatedClients);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.OperatorState);
        Assert.Contains("manager is unavailable", manager.CurrentSnapshot.OperatorError);
    }

    [Fact]
    public async Task SshHandshakeAuthorization_RejectsListenerFromReplacementTunnelGeneration()
    {
        var ssh = new SshTunnelConfig("user", "host.example", 18789, 45678);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh",
            Url = "wss://remote.example",
            SharedGatewayToken = "shared-token",
            SshTunnel = ssh,
        });
        _registry.SetActive("gw-ssh");
        _resolver.OperatorCredential = new GatewayCredential(
            "shared-token",
            IsBootstrapToken: false,
            CredentialResolver.SourceSharedGatewayToken);
        var tunnel = new CountingTunnelManager();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: tunnel);

        await manager.ConnectAsync("gw-ssh");
        var lifecycle = Assert.Single(_factory.CreatedClients);
        var authorizeHandshake = Assert.IsType<
            Func<CancellationToken, Task<ReconnectAuthorizationResult>>>(
            lifecycle.DataClient.HandshakeAuthorizationAsync);

        tunnel.OwnershipGeneration++;
        var authorization = await authorizeHandshake(CancellationToken.None);

        Assert.False(authorization.Allowed);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, authorization.FailureKind);
        Assert.Contains("ownership changed after preflight", authorization.Detail);
    }

    [Fact]
    public async Task SshInitialHandshakeAuthorization_RechecksOwnershipAfterTransportConnect()
    {
        var ssh = new SshTunnelConfig("user", "host.example", 18789, 45678);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh",
            Url = "wss://remote.example",
            SharedGatewayToken = "shared-token",
            SshTunnel = ssh,
        });
        _registry.SetActive("gw-ssh");
        _resolver.OperatorCredential = new GatewayCredential(
            "shared-token",
            IsBootstrapToken: false,
            CredentialResolver.SourceSharedGatewayToken);
        var tunnel = new CountingTunnelManager();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: tunnel);

        await manager.ConnectAsync("gw-ssh");
        var lifecycle = Assert.Single(_factory.CreatedClients);
        Assert.NotNull(lifecycle.DataClient.HandshakeAuthorizationAsync);
        var failure = new TaskCompletionSource<GatewayErrorKind>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var errorStatus = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lifecycle.DataClient.ConnectionFailure += (_, kind) =>
            failure.TrySetResult(kind);
        lifecycle.DataClient.StatusChanged += (_, status) =>
        {
            if (status == ConnectionStatus.Error)
                errorStatus.TrySetResult();
        };

        lifecycle.SimulateTransportConnected();
        var checksBeforeChallenge = tunnel.OwnedListenerCheckCount;
        tunnel.OwnedListenerReady = false;
        lifecycle.SimulateConnectChallenge();

        var failureKind = await failure.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await errorStatus.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(checksBeforeChallenge + 1, tunnel.OwnedListenerCheckCount);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, failureKind);
    }

    [Fact]
    public async Task SshNodeInitialHandshakeAuthorization_RequiresCurrentOwnedListener()
    {
        var ssh = new SshTunnelConfig("user", "host.example", 18789, 45678);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh",
            Url = "wss://remote.example",
            SharedGatewayToken = "shared-token",
            SshTunnel = ssh,
        });
        _registry.SetActive("gw-ssh");
        _resolver.NodeCredential = new GatewayCredential(
            "shared-token",
            IsBootstrapToken: false,
            CredentialResolver.SourceSharedGatewayToken);
        var tunnel = new CountingTunnelManager();
        var node = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            isNodeEnabled: () => true,
            tunnelManager: tunnel);

        await manager.ConnectNodeOnlyAsync("gw-ssh");
        var authorizeHandshake = Assert.IsType<
            Func<CancellationToken, Task<ReconnectAuthorizationResult>>>(
            node.HandshakeAuthorizationAsync);
        Assert.NotNull(node.ReconnectAuthorizationAsync);

        var checksBeforeChallenge = tunnel.OwnedListenerCheckCount;
        tunnel.OwnedListenerReady = false;
        var authorization = await authorizeHandshake(CancellationToken.None);

        Assert.Equal(checksBeforeChallenge + 1, tunnel.OwnedListenerCheckCount);
        Assert.False(authorization.Allowed);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, authorization.FailureKind);
        Assert.Contains("credentials were not sent", authorization.Detail);
        Assert.Contains("credentials were not sent", manager.CurrentSnapshot.NodeError);
    }

    [Fact]
    public async Task SshOperatorHandshakeAuthorization_TimesOutAsTunnelFailure()
    {
        var ssh = new SshTunnelConfig("user", "host.example", 18789, 45678);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh-timeout",
            Url = "wss://remote.example",
            SharedGatewayToken = "gateway-token",
            SshTunnel = ssh,
        });
        _registry.SetActive("gw-ssh-timeout");
        _resolver.OperatorCredential = new GatewayCredential(
            "gateway-token",
            IsBootstrapToken: false,
            CredentialResolver.SourceSharedGatewayToken);
        var tunnel = new CountingTunnelManager();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: tunnel,
            credentialHandoffTimeout: TimeSpan.FromMilliseconds(50));

        await manager.ConnectAsync("gw-ssh-timeout");
        var authorizeHandshake = Assert.IsType<
            Func<CancellationToken, Task<ReconnectAuthorizationResult>>>(
            Assert.Single(_factory.CreatedClients).DataClient.HandshakeAuthorizationAsync);
        tunnel.OwnedListenerCheckAsync = async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return true;
        };

        var authorization = await authorizeHandshake(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(authorization.Allowed);
        Assert.Equal(GatewayErrorKind.Network, authorization.FailureKind);
        Assert.Contains("Timed out", authorization.Detail);
    }

    [Fact]
    public async Task SshNodeHandshakeAuthorization_TimesOutAsTunnelFailure()
    {
        var ssh = new SshTunnelConfig("user", "host.example", 18789, 45678);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-node-ssh-timeout",
            Url = "wss://remote.example",
            SharedGatewayToken = "gateway-token",
            SshTunnel = ssh,
        });
        _registry.SetActive("gw-node-ssh-timeout");
        _resolver.NodeCredential = new GatewayCredential(
            "gateway-token",
            IsBootstrapToken: false,
            CredentialResolver.SourceSharedGatewayToken);
        var tunnel = new CountingTunnelManager();
        var node = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            isNodeEnabled: () => true,
            tunnelManager: tunnel,
            credentialHandoffTimeout: TimeSpan.FromMilliseconds(50));

        await manager.ConnectNodeOnlyAsync("gw-node-ssh-timeout");
        var authorizeHandshake = Assert.IsType<
            Func<CancellationToken, Task<ReconnectAuthorizationResult>>>(
            node.HandshakeAuthorizationAsync);
        tunnel.OwnedListenerCheckAsync = async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return true;
        };

        var authorization = await authorizeHandshake(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(authorization.Allowed);
        Assert.Equal(GatewayErrorKind.Network, authorization.FailureKind);
        Assert.Contains("Timed out", authorization.Detail);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_ExactActiveSshConfigUsesIsolatedValidationTunnel()
    {
        var ssh = new SshTunnelConfig("user", "host.example", 18789, 45678);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh",
            Url = "wss://remote.example",
            SshTunnel = ssh,
        });
        _registry.SetActive("gw-ssh");
        var identityDir = _registry.GetIdentityDirectory("gw-ssh");
        var identity = new DeviceIdentity(identityDir);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "operator-token");
        var activeTunnel = new CountingTunnelManager();
        var validationTunnel = new CountingTunnelManager { FailStart = true };
        await activeTunnel.StartAsync(ssh, CancellationToken.None);
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: activeTunnel,
            validationTunnelFactory: () => validationTunnel);

        var result = await manager.ConnectWithSharedTokenAsync(
            "wss://remote.example",
            "replacement-token",
            ssh);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(1, activeTunnel.StartCount);
        Assert.True(activeTunnel.IsActive);
        Assert.Equal(ssh, activeTunnel.ActiveConfig);
        var attemptedConfig = Assert.Single(validationTunnel.StartedConfigs);
        Assert.NotEqual(ssh.LocalPort, attemptedConfig.LocalPort);
        Assert.Equal(ssh.Host, attemptedConfig.Host);
        Assert.True(validationTunnel.IsDisposed);
        Assert.Null(_registry.GetById("gw-ssh")?.SharedGatewayToken);
    }

    [Fact]
    public async Task ValidationHandshakeAuthorization_BlocksAfterListenerOwnershipIsLost()
    {
        var config = new SshTunnelConfig("user", "host.example", 18789, 45679);
        var tunnel = new CountingTunnelManager();
        await tunnel.StartAsync(config, CancellationToken.None);
        tunnel.OwnedListenerReady = false;

        var authorization =
            await GatewayConnectionManager.AuthorizeValidationTunnelHandshakeAsync(
                tunnel,
                config,
                tunnel.OwnershipGeneration,
                CancellationToken.None);

        Assert.False(authorization.Allowed);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, authorization.FailureKind);
        Assert.Contains("shared token was not sent", authorization.Detail);
    }

    [Fact]
    public async Task ValidationHandshakeAuthorization_RejectsReplacementTunnelGeneration()
    {
        var config = new SshTunnelConfig("user", "host.example", 18789, 45679);
        var tunnel = new CountingTunnelManager();
        await tunnel.StartAsync(config, CancellationToken.None);
        var expectedGeneration = tunnel.OwnershipGeneration;
        tunnel.OwnershipGeneration++;

        var authorization =
            await GatewayConnectionManager.AuthorizeValidationTunnelHandshakeAsync(
                tunnel,
                config,
                expectedGeneration,
                CancellationToken.None);

        Assert.False(authorization.Allowed);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, authorization.FailureKind);
        Assert.Contains("shared token was not sent", authorization.Detail);
    }

    [Fact]
    public async Task NonSshValidationHandshakeAuthorization_RechecksManagedEndpoint()
    {
        var probeCalls = 0;
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            endpointProvenanceProbe: (_, _) =>
            {
                probeCalls++;
                return Task.FromResult(new GatewayEndpointProvenance(
                    GatewayEndpointProvenanceKind.UnknownListener,
                    18789,
                    Detail: "listener changed after transport connect"));
            });
        var record = new GatewayRecord
        {
            Id = "managed-local-validation",
            Url = "ws://127.0.0.1:18789",
            IsLocal = true,
        };
        var credential = new GatewayCredential(
            "replacement-token",
            IsBootstrapToken: false,
            CredentialResolver.SourceSharedGatewayToken);

        using var client = manager.CreateSharedTokenValidationClient(
            record.Url,
            credential.Token,
            _registry.GetIdentityDirectory(record.Id),
            record,
            validationTunnel: null,
            validationTunnelConfig: null);
        var authorizeHandshake = Assert.IsType<
            Func<CancellationToken, Task<ReconnectAuthorizationResult>>>(
            client.HandshakeAuthorizationAsync);
        var authorization = await authorizeHandshake(CancellationToken.None);

        Assert.Equal(1, probeCalls);
        Assert.False(authorization.Allowed);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, authorization.FailureKind);
        Assert.Contains("listener changed", authorization.Detail);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_ValidationFailurePreservesPreviousSshTunnel()
    {
        var previousSsh = new SshTunnelConfig("old-user", "old.example", 18789, 45670);
        var replacementSsh = new SshTunnelConfig("new-user", "new.example", 18789, 45670);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh",
            Url = "wss://remote.example",
            SshTunnel = previousSsh,
        });
        _registry.SetActive("gw-ssh");
        var identityDir = _registry.GetIdentityDirectory("gw-ssh");
        var identity = new DeviceIdentity(identityDir);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "operator-token");
        _resolver.OperatorCredential = new GatewayCredential(
            "operator-token",
            IsBootstrapToken: false,
            CredentialResolver.SourceDeviceToken);
        var activeTunnel = new CountingTunnelManager();
        var validationTunnel = new CountingTunnelManager();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: activeTunnel,
            validationTunnelFactory: () => validationTunnel);
        await manager.ConnectAsync("gw-ssh");
        var activeLifecycle = Assert.Single(_factory.CreatedClients);

        var result = await manager.ConnectWithSharedTokenAsync(
            "wss://remote.example",
            "replacement-token",
            replacementSsh).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(previousSsh, activeTunnel.ActiveConfig);
        Assert.Equal([previousSsh], activeTunnel.StartedConfigs);
        Assert.Equal(0, activeTunnel.StopCount);
        Assert.Same(activeLifecycle.DataClient, manager.OperatorClient);
        Assert.False(activeLifecycle.IsDisposed);
        var validationConfig = Assert.Single(validationTunnel.StartedConfigs);
        Assert.NotEqual(replacementSsh.LocalPort, validationConfig.LocalPort);
        Assert.Equal(replacementSsh.Host, validationConfig.Host);
        Assert.Equal(1, validationTunnel.StopCount);
        Assert.True(validationTunnel.IsDisposed);
        Assert.Equal(previousSsh, _registry.GetById("gw-ssh")?.SshTunnel);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_ReplacementTunnelStartFailureRestoresPreviousSshTunnel()
    {
        var previousSsh = new SshTunnelConfig("old-user", "old.example", 18789, 45670);
        var replacementSsh = new SshTunnelConfig("new-user", "new.example", 18789, 45671);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh",
            Url = "wss://remote.example",
            SshTunnel = previousSsh,
        });
        _registry.SetActive("gw-ssh");
        var identityDir = _registry.GetIdentityDirectory("gw-ssh");
        var identity = new DeviceIdentity(identityDir);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "operator-token");
        var activeTunnel = new CountingTunnelManager();
        var validationTunnel = new CountingTunnelManager { FailStart = true };
        await activeTunnel.StartAsync(previousSsh, CancellationToken.None);
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: activeTunnel,
            validationTunnelFactory: () => validationTunnel);

        var result = await manager.ConnectWithSharedTokenAsync(
            "wss://remote.example",
            "replacement-token",
            replacementSsh);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(previousSsh, activeTunnel.ActiveConfig);
        Assert.Equal([previousSsh], activeTunnel.StartedConfigs);
        Assert.Equal(0, activeTunnel.StopCount);
        var attemptedConfig = Assert.Single(validationTunnel.StartedConfigs);
        Assert.Equal(replacementSsh.Host, attemptedConfig.Host);
        Assert.NotEqual(replacementSsh.LocalPort, attemptedConfig.LocalPort);
        Assert.True(validationTunnel.IsDisposed);
        Assert.Equal(previousSsh, _registry.GetById("gw-ssh")?.SshTunnel);
    }

    [Fact]
    public async Task ConnectAsync_CorruptDeviceTokenWithSharedFallback_BlocksBeforeClientCreation()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            SharedGatewayToken = "shared-token"
        });
        _registry.SetActive("gw-1");
        var identityDir = _registry.GetIdentityDirectory("gw-1");
        Directory.CreateDirectory(identityDir);
        File.WriteAllText(Path.Combine(identityDir, "device-key-ed25519.json"), "{ broken json");
        var resolver = new CredentialResolver(DeviceIdentityFileReader.Instance);
        var factory = new MockClientFactory();
        using var manager = new GatewayConnectionManager(
            resolver,
            factory,
            _registry,
            NullLogger.Instance);

        await manager.ConnectAsync("gw-1");

        Assert.Empty(factory.CreatedCredentials);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.OperatorState);
        Assert.Equal(DeviceIdentityLoadException.RecoveryMessage, manager.CurrentSnapshot.OperatorError);
        Assert.Equal(GatewayCredentialResolutionStatus.FallbackUsed, manager.CurrentSnapshot.OperatorCredentialStatus);
        Assert.True(manager.CurrentSnapshot.OperatorCredentialFallbackUsed);
        Assert.Contains("corrupt", manager.CurrentSnapshot.OperatorCredentialDetail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConnectNodeOnlyAsync_CorruptNodeIdentityWithSharedFallback_BlocksBeforeNodeConnect()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-node-corrupt",
            Url = "wss://test",
            SharedGatewayToken = "shared-token"
        });
        _registry.SetActive("gw-node-corrupt");
        var identityDir = _registry.GetIdentityDirectory("gw-node-corrupt");
        Directory.CreateDirectory(identityDir);
        File.WriteAllText(Path.Combine(identityDir, "device-key-ed25519.json"), "{ broken json");
        var node = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            new CredentialResolver(DeviceIdentityFileReader.Instance),
            new MockClientFactory(),
            _registry,
            NullLogger.Instance,
            nodeConnector: node);

        await manager.ConnectNodeOnlyAsync("gw-node-corrupt");

        Assert.Equal(0, node.ConnectCount);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.NodeState);
        Assert.Equal(DeviceIdentityLoadException.RecoveryMessage, manager.CurrentSnapshot.NodeError);
        Assert.Equal(GatewayCredentialResolutionStatus.FallbackUsed, manager.CurrentSnapshot.NodeCredentialStatus);
        Assert.True(manager.CurrentSnapshot.NodeCredentialFallbackUsed);
        Assert.Contains("corrupt", manager.CurrentSnapshot.NodeCredentialDetail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StateChanged_Fires_OnConnect()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        var snapshots = new List<GatewayConnectionSnapshot>();
        _manager.StateChanged += (_, s) => snapshots.Add(s);

        await _manager.ConnectAsync("gw-1");

        Assert.NotEmpty(snapshots);
        Assert.Contains(snapshots, s => s.OverallState == OverallConnectionState.Connecting);
    }

    [Fact]
    public async Task DiagnosticEvent_Fires_OnCredentialResolution()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test.source");

        var events = new List<ConnectionDiagnosticEvent>();
        _manager.DiagnosticEvent += (_, e) => events.Add(e);

        await _manager.ConnectAsync("gw-1");

        Assert.Contains(events, e => e.Category == "credential");
    }

    [Fact]
    public async Task Dispose_CleansUp()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");
        await _manager.ConnectAsync("gw-1");

        _manager.Dispose();

        Assert.Throws<ObjectDisposedException>(() => _manager.ConnectAsync("gw-1").GetAwaiter().GetResult());
    }

    [Fact]
    public async Task DisposeAsync_AwaitsNodeDisconnect()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");
        var nodeConnector = new BlockingNodeDisconnectConnector();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            nodeConnector: nodeConnector);

        await manager.ConnectAsync("gw-1");
        nodeConnector.BlockDisconnects = true;

        var disposeTask = manager.DisposeAsync().AsTask();
        await nodeConnector.DisconnectStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(disposeTask.IsCompleted);

        nodeConnector.AllowDisconnect.SetResult(true);
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => manager.ConnectAsync("gw-1"));
    }

    [Fact]
    public async Task ConnectNodeOnlyAsync_StalledRetirementDoesNotBlockManagerDisconnect()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-tok", false, "test");
        var nodeConnector = new BlockingNodeDisconnectConnector();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            nodeConnector: nodeConnector);

        await manager.ConnectAsync("gw-1");
        await InvokeHandshakeSucceededAsync(manager);
        nodeConnector.BlockDisconnects = true;

        var nodeStart = manager.ConnectNodeOnlyAsync();
        await nodeConnector.DisconnectStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var disconnect = manager.DisconnectAsync();

        // The coordinator gives the previous disconnect 2 seconds. This wait
        // has to outlive that budget when the runner is busy.
        await nodeStart.WaitAsync(TimeSpan.FromSeconds(10));
        nodeConnector.AllowDisconnect.SetResult(true);
        await disconnect.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Contains(
            manager.Diagnostics.GetAll(),
            diagnostic => diagnostic.Message == "Previous node disconnect timed out");
    }

    [Fact]
    public void Diagnostics_IsAccessible()
    {
        Assert.NotNull(_manager.Diagnostics);
        Assert.Equal(0, _manager.Diagnostics.Count);
    }

    [Fact]
    public async Task HandshakeSucceeded_RespectsShouldStartNodeConnectionGate_WhenFalse()
    {
        // The shouldStartNodeConnection delegate (on the manager constructor) is a
        // generic per-gateway gate. Pre-unification the App used it to defer to a
        // legacy NodeService for local gateways; post-unification the App no longer
        // wires this predicate, but the gate itself remains a useful seam for callers.
        SetupGateway("gw-local", "ws://localhost:18789", isLocal: true);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-tok", false, "test");
        var nodeConnector = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            nodeConnector: nodeConnector,
            shouldStartNodeConnection: (record, _) => !record.IsLocal);

        await manager.ConnectAsync("gw-local");
        await InvokeHandshakeSucceededAsync(manager);

        Assert.Equal(0, nodeConnector.ConnectCount);
    }

    [Fact]
    public async Task HandshakeSucceeded_StartsManagerNodeConnector_WhenGateAllows()
    {
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-tok", false, "test");
        var nodeConnector = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            nodeConnector: nodeConnector,
            shouldStartNodeConnection: (record, _) => !record.IsLocal);

        await manager.ConnectAsync("gw-remote");
        await InvokeHandshakeSucceededAsync(manager);

        Assert.Equal(1, nodeConnector.ConnectCount);
        Assert.Equal("wss://remote.example", nodeConnector.LastGatewayUrl);
    }

    [Fact]
    public async Task HandshakeSucceeded_WhenNodeIdentityLoadFails_ReportsPersistedIdentityError()
    {
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-tok", false, "test");
        var nodeConnector = new ThrowingIdentityNodeConnector(_tempDir);
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: nodeConnector,
            isNodeEnabled: () => true);

        await manager.ConnectAsync("gw-remote");
        await InvokeHandshakeSucceededAsync(manager);

        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.NodeState);
        Assert.Equal(
            DeviceIdentityLoadException.RecoveryMessage,
            manager.CurrentSnapshot.NodeError);
        Assert.Contains(
            manager.Diagnostics.GetAll(),
            item => item.Category == "identity" &&
                item.Message == "Stored device identity could not be loaded for node connection");
    }

    [Fact]
    public async Task HandshakeSucceeded_NodeModeEnabledMarksNodeConnectingBeforeEmitting()
    {
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-tok", false, "test");
        var nodeConnector = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: nodeConnector,
            isNodeEnabled: () => true);
        var snapshots = new List<GatewayConnectionSnapshot>();
        manager.StateChanged += (_, snapshot) => snapshots.Add(snapshot);

        await manager.ConnectAsync("gw-remote");
        await InvokeHandshakeSucceededAsync(manager);

        Assert.Contains(snapshots, snapshot =>
            snapshot.OperatorState == RoleConnectionState.Connected &&
            snapshot.NodeState == RoleConnectionState.Connecting &&
            snapshot.OverallState == OverallConnectionState.Connecting);
        Assert.DoesNotContain(snapshots, snapshot =>
            snapshot.OperatorState == RoleConnectionState.Connected &&
            snapshot.NodeState == RoleConnectionState.Idle &&
            snapshot.OverallState == OverallConnectionState.Degraded);
    }

    [Fact]
    public async Task HandshakeSucceeded_NodeModeEnabledMissingGatewayRecord_ReportsBlockedNode()
    {
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-tok", false, "test");
        var nodeConnector = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: nodeConnector,
            isNodeEnabled: () => true);

        await manager.ConnectAsync("gw-remote");
        _registry.Remove("gw-remote");
        await InvokeHandshakeSucceededAsync(manager);

        Assert.Equal(0, nodeConnector.ConnectCount);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.NodeState);
        Assert.True(manager.CurrentSnapshot.NodeConnectionIntended);
        Assert.Equal(OverallConnectionState.Degraded, manager.CurrentSnapshot.OverallState);
        Assert.Contains("gateway record", manager.CurrentSnapshot.NodeError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HandshakeSucceeded_NodeModeEnabledMissingGatewayRecord_EmitsNoReadySnapshot()
    {
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-tok", false, "test");
        var nodeConnector = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: nodeConnector,
            isNodeEnabled: () => true);
        var snapshots = new List<GatewayConnectionSnapshot>();
        manager.StateChanged += (_, snapshot) => snapshots.Add(snapshot);

        await manager.ConnectAsync("gw-remote");
        _registry.Remove("gw-remote");
        await InvokeHandshakeSucceededAsync(manager);

        Assert.DoesNotContain(snapshots, snapshot =>
            snapshot.OperatorState == RoleConnectionState.Connected &&
            snapshot.OverallState == OverallConnectionState.Ready);
        Assert.Contains(snapshots, snapshot =>
            snapshot.NodeState == RoleConnectionState.Error &&
            snapshot.NodeError?.Contains("gateway record", StringComparison.OrdinalIgnoreCase) == true);
    }

    [Fact]
    public async Task HandshakeSucceeded_NodeModeEnabledMissingConnector_EmitsNoReadySnapshot()
    {
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            isNodeEnabled: () => true);
        var snapshots = new List<GatewayConnectionSnapshot>();
        manager.StateChanged += (_, snapshot) => snapshots.Add(snapshot);

        await manager.ConnectAsync("gw-remote");
        await InvokeHandshakeSucceededAsync(manager);

        Assert.DoesNotContain(snapshots, snapshot =>
            snapshot.OperatorState == RoleConnectionState.Connected &&
            snapshot.OverallState == OverallConnectionState.Ready);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.NodeState);
        Assert.Contains("no node connector", manager.CurrentSnapshot.NodeError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReconnectAfterNodeModeDisabled_ClearsNodeIntentAndDoesNotDeriveDegraded()
    {
        var nodeEnabled = true;
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-tok", false, "test");
        var nodeConnector = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: nodeConnector,
            isNodeEnabled: () => nodeEnabled);

        await manager.ConnectAsync("gw-remote");
        await InvokeHandshakeSucceededAsync(manager);
        Assert.True(manager.CurrentSnapshot.NodeConnectionIntended);

        nodeEnabled = false;
        await manager.ReconnectAsync();
        await InvokeHandshakeSucceededAsync(manager);

        Assert.False(manager.CurrentSnapshot.NodeConnectionIntended);
        Assert.Equal(RoleConnectionState.Disabled, manager.CurrentSnapshot.NodeState);
        Assert.Equal(OverallConnectionState.Ready, manager.CurrentSnapshot.OverallState);
    }

    [Fact]
    public async Task HandshakeSucceeded_NodeModeEnabledWithoutNodeCredential_DerivesDegradedBlockedNode()
    {
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = null;
        var nodeConnector = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: nodeConnector,
            isNodeEnabled: () => true);

        await manager.ConnectAsync("gw-remote");
        await InvokeHandshakeSucceededAsync(manager);

        Assert.Equal(0, nodeConnector.ConnectCount);
        Assert.Equal(RoleConnectionState.Connected, manager.CurrentSnapshot.OperatorState);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.NodeState);
        Assert.True(manager.CurrentSnapshot.NodeConnectionIntended);
        Assert.Equal(OverallConnectionState.Degraded, manager.CurrentSnapshot.OverallState);
        Assert.Contains("No node credential", manager.CurrentSnapshot.NodeError);
        Assert.Null(manager.CurrentSnapshot.NodeCredentialSource);
    }

    [Fact]
    public async Task HandshakeSucceeded_NodeConnectorThrows_ReportsBlockedNode()
    {
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-tok", false, "test");
        using var activities = new ActivityCollector();
        var nodeConnector = new ScriptedNodeConnector
        {
            ConnectAction = (_, _) => throw new InvalidOperationException("connector boom")
        };
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: nodeConnector,
            isNodeEnabled: () => true);
        var snapshots = new List<GatewayConnectionSnapshot>();
        manager.StateChanged += (_, snapshot) => snapshots.Add(snapshot);

        await manager.ConnectAsync("gw-remote");
        await InvokeHandshakeSucceededAsync(manager);

        Assert.Equal(1, nodeConnector.ConnectCount);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.NodeState);
        Assert.Equal(OverallConnectionState.Degraded, manager.CurrentSnapshot.OverallState);
        Assert.True(manager.CurrentSnapshot.NodeConnectionIntended);
        Assert.Contains("connector boom", manager.CurrentSnapshot.NodeError, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(snapshots, snapshot =>
            snapshot.NodeState == RoleConnectionState.Error &&
            snapshot.NodeError?.Contains("connector boom", StringComparison.OrdinalIgnoreCase) == true);
        Assert.NotEqual(RoleConnectionState.Connecting, snapshots.Last().NodeState);
        var nodeRoot = Assert.Single(
            activities.GetStopped(),
            activity => activity.OperationName == NodeConnectionCoordinator.NodeConnectSpanName);
        Assert.Equal("failure", nodeRoot.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Equal(
            "networkunreachable",
            nodeRoot.GetTagItem(OpenClawTelemetryTagKey.ErrorCategory.ToTelemetryName()));
    }

    [Fact]
    public async Task HandshakeSucceeded_NodePaired_EmitsCompletedNodePhaseTree()
    {
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-tok", false, "test");
        using var activities = new ActivityCollector();
        var nodeConnector = new ScriptedNodeConnector
        {
            ConnectAction = (node, _) =>
            {
                node.SimulateStatus(ConnectionStatus.Connecting);
                node.SimulateTransportConnected();
                node.SimulatePairing(PairingStatus.Paired);
                node.SimulateStatus(ConnectionStatus.Connected);
            }
        };
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: nodeConnector,
            isNodeEnabled: () => true);

        await manager.ConnectAsync("gw-remote");
        await InvokeHandshakeSucceededAsync(manager);

        var stopped = activities.GetStopped();
        var root = Assert.Single(stopped, activity =>
            activity.OperationName == NodeConnectionCoordinator.NodeConnectSpanName);
        Assert.Equal(ActivityStatusCode.Ok, root.Status);
        Assert.Equal("success", root.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Equal("node", root.GetTagItem("openclaw.connection.role"));
        Assert.Null(root.GetTagItem(OpenClawTelemetryTagKey.ErrorCategory.ToTelemetryName()));
        AssertNodePhases(stopped, root, includePrepare: true);
    }

    [Fact]
    public async Task HandshakeSucceeded_NodePairingPending_ClosesAttemptBeforeConnectedStatus()
    {
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-tok", false, "test");
        using var activities = new ActivityCollector();
        var nodeConnector = new ScriptedNodeConnector
        {
            ConnectAction = (node, _) =>
            {
                node.SimulateStatus(ConnectionStatus.Connecting);
                node.SimulateTransportConnected();
                node.SimulatePairing(PairingStatus.Pending);
                node.SimulateStatus(ConnectionStatus.Connected);
            }
        };
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: nodeConnector,
            isNodeEnabled: () => true);

        await manager.ConnectAsync("gw-remote");
        await InvokeHandshakeSucceededAsync(manager);

        var stopped = activities.GetStopped();
        var root = Assert.Single(stopped, activity =>
            activity.OperationName == NodeConnectionCoordinator.NodeConnectSpanName);
        Assert.Equal(ActivityStatusCode.Unset, root.Status);
        Assert.Equal(
            "pairing_required",
            root.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Equal(
            "pairingpending",
            root.GetTagItem(OpenClawTelemetryTagKey.ErrorCategory.ToTelemetryName()));
        AssertNodePhases(stopped, root, includePrepare: true, terminalOutcome: "pairing_required");
    }

    [Fact]
    public async Task NodeAutomaticRecovery_EmitsReconnectTransportAndHandshakePhases()
    {
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-tok", false, "test");
        using var activities = new ActivityCollector();
        var nodeConnector = new ScriptedNodeConnector
        {
            ConnectAction = (node, _) =>
            {
                node.SimulateStatus(ConnectionStatus.Connecting);
                node.SimulateTransportConnected();
                node.SimulatePairing(PairingStatus.Paired);
                node.SimulateStatus(ConnectionStatus.Connected);
            }
        };
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: nodeConnector,
            isNodeEnabled: () => true);

        await manager.ConnectAsync("gw-remote");
        await InvokeHandshakeSucceededAsync(manager);

        nodeConnector.SimulateStatus(ConnectionStatus.Connecting);
        nodeConnector.SimulateStatus(ConnectionStatus.Connecting);
        nodeConnector.SimulateTransportConnected();
        nodeConnector.SimulatePairing(PairingStatus.Paired);
        nodeConnector.SimulateStatus(ConnectionStatus.Connected);

        var stopped = activities.GetStopped();
        var reconnectRoot = Assert.Single(stopped, activity =>
            activity.OperationName == NodeConnectionCoordinator.NodeReconnectSpanName);
        Assert.Equal("success", reconnectRoot.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        AssertNodePhases(stopped, reconnectRoot, includePrepare: false);
    }

    [Fact]
    public async Task DisconnectAsync_StaleConnectingDuringRetirement_ClosesReconnectAttempt()
    {
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-tok", false, "test");
        using var activities = new ActivityCollector();
        var nodeConnector = new ScriptedNodeConnector
        {
            ConnectAction = (node, _) =>
            {
                node.SimulateStatus(ConnectionStatus.Connecting);
                node.SimulateTransportConnected();
                node.SimulatePairing(PairingStatus.Paired);
                node.SimulateStatus(ConnectionStatus.Connected);
            }
        };
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: nodeConnector,
            isNodeEnabled: () => true);

        await manager.ConnectAsync("gw-remote");
        await InvokeHandshakeSucceededAsync(manager);
        nodeConnector.DisconnectAction = node =>
            node.SimulateStatus(ConnectionStatus.Connecting);

        await manager.DisconnectAsync();

        var reconnectRoot = Assert.Single(
            activities.GetStopped(),
            activity => activity.OperationName == NodeConnectionCoordinator.NodeReconnectSpanName);
        Assert.Equal(
            "canceled",
            reconnectRoot.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
    }

    [Fact]
    public async Task NodeStart_RetirementFailureAfterConnecting_ClosesReconnectAttempt()
    {
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-tok", false, "test");
        using var activities = new ActivityCollector();
        var nodeConnector = new ScriptedNodeConnector
        {
            DisconnectAction = node =>
                node.SimulateStatus(ConnectionStatus.Connecting),
            DisconnectException = new InvalidOperationException("retirement failed")
        };
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: nodeConnector,
            isNodeEnabled: () => true);

        await manager.ConnectAsync("gw-remote");
        await InvokeHandshakeSucceededAsync(manager);

        var stopped = activities.GetStopped();
        var reconnectRoots = stopped
            .Where(activity => activity.OperationName == NodeConnectionCoordinator.NodeReconnectSpanName)
            .ToArray();
        Assert.Equal(2, reconnectRoots.Length);
        Assert.Single(reconnectRoots, activity =>
            activity.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName())?.ToString() == "canceled");
        Assert.Single(reconnectRoots, activity =>
            activity.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName())?.ToString() == "superseded");
        var failedConnect = Assert.Single(stopped, activity =>
            activity.OperationName == NodeConnectionCoordinator.NodeConnectSpanName &&
            activity.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName())?.ToString() == "failure");
        Assert.Equal(
            "internalerror",
            failedConnect.GetTagItem(OpenClawTelemetryTagKey.ErrorCategory.ToTelemetryName()));
    }

    [Theory]
    [InlineData(GatewayErrorKind.Auth, "authfailure")]
    [InlineData(GatewayErrorKind.RateLimited, "ratelimited")]
    [InlineData(GatewayErrorKind.Server, "serverclose")]
    [InlineData(GatewayErrorKind.Tunnel, "sshtunnelfailure")]
    public async Task NodeClassifiedFailure_UsesSpecificTelemetryCategory(
        GatewayErrorKind errorKind,
        string expectedCategory)
    {
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-tok", false, "test");
        using var activities = new ActivityCollector();
        var nodeConnector = new ScriptedNodeConnector
        {
            ConnectAction = (node, _) =>
            {
                node.SimulateStatus(ConnectionStatus.Connecting);
                node.SimulateTransportConnected();
                node.SimulateConnectionFailure(errorKind);
                node.SimulateStatus(ConnectionStatus.Error);
            }
        };
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: nodeConnector,
            isNodeEnabled: () => true);

        await manager.ConnectAsync("gw-remote");
        await InvokeHandshakeSucceededAsync(manager);

        var root = Assert.Single(
            activities.GetStopped(),
            activity => activity.OperationName == NodeConnectionCoordinator.NodeConnectSpanName);
        Assert.Equal(
            expectedCategory,
            root.GetTagItem(OpenClawTelemetryTagKey.ErrorCategory.ToTelemetryName()));
    }

    [Fact]
    public async Task HandshakeSucceeded_PreviousNodeDisconnectThrows_ReportsBlockedNode()
    {
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-tok", false, "test");
        var nodeConnector = new ThrowingNodeDisconnectConnector();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: nodeConnector,
            isNodeEnabled: () => true);
        var snapshots = new List<GatewayConnectionSnapshot>();
        manager.StateChanged += (_, snapshot) => snapshots.Add(snapshot);

        await manager.ConnectAsync("gw-remote");
        await InvokeHandshakeSucceededAsync(manager);

        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.NodeState);
        Assert.Equal(OverallConnectionState.Degraded, manager.CurrentSnapshot.OverallState);
        Assert.Contains("disconnect failed", manager.CurrentSnapshot.NodeError, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(snapshots, snapshot =>
            snapshot.NodeState == RoleConnectionState.Error &&
            snapshot.NodeError?.Contains("disconnect failed", StringComparison.OrdinalIgnoreCase) == true);
        Assert.NotEqual(RoleConnectionState.Connecting, snapshots.Last().NodeState);
    }

    [Fact]
    public async Task NodeStateSink_StaleLifecycleGeneration_DoesNotOverwriteCurrentSnapshot()
    {
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance);

        await manager.ConnectAsync("gw-remote");
        var before = manager.CurrentSnapshot;

        var coordinator = GetNodeCoordinator(manager);
        await ((INodeConnectionStateSink)manager).PublishNodeBlockedAsync(
            new NodeAttemptStamp(
                new GatewayAttemptStamp(
                    GetPrivateLong(manager, "_generation") + 1,
                    "gw-remote"),
                coordinator.CurrentNodeGeneration),
            "stale blocker",
            resolution: null,
            preserveCredentialResolution: false,
            CancellationToken.None);

        Assert.Equal(before, manager.CurrentSnapshot);
    }

    [Fact]
    public async Task ConnectAsync_WithPersistedV2Requirement_SetsClientUseV2Signature()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-remote",
            Url = "wss://remote.example",
            RequiresV2Signature = true
        });
        _registry.SetActive("gw-remote");
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");

        await _manager.ConnectAsync("gw-remote");

        Assert.True(_factory.CreatedClients[0].DataClient.UseV2Signature);
    }

    [Fact]
    public async Task V2SignatureFallback_PersistsGatewayRequirement()
    {
        SetupGateway("gw-remote", "wss://remote.example", isLocal: false);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");

        await _manager.ConnectAsync("gw-remote");

        var lifecycle = _factory.CreatedClients[0];
        lifecycle.SimulateV2SignatureFallback();

        Assert.True(_registry.GetById("gw-remote")?.RequiresV2Signature);
    }

    [Fact]
    public async Task AuthenticationFailed_DeviceTokenMismatchWithBootstrap_ReconnectsWithBootstrap()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-remote",
            Url = "wss://remote.example",
            BootstrapToken = "bootstrap-token"
        });
        _registry.SetActive("gw-remote");

        var identityDir = _registry.GetIdentityDirectory("gw-remote");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceToken("stale-device-token");

        var resolver = new CredentialResolver(new DeviceIdentityFileReader());
        var factory = new MockClientFactory();
        using var manager = new GatewayConnectionManager(
            resolver,
            factory,
            _registry,
            NullLogger.Instance,
            reconnectDelay: _ => Task.CompletedTask);

        await manager.ConnectAsync("gw-remote");
        Assert.Equal(CredentialResolver.SourceDeviceToken, factory.CreatedCredentials[0].Source);

        factory.CreatedClients[0].SimulateAuthFailed("unauthorized: device token mismatch (rotate/reissue device token)");

        await WaitUntilAsync(() => factory.CreatedCredentials.Count >= 2);

        Assert.Null(DeviceIdentity.TryReadStoredDeviceToken(identityDir));
        Assert.Equal(CredentialResolver.SourceBootstrapToken, factory.CreatedCredentials[1].Source);
        Assert.True(factory.CreatedCredentials[1].IsBootstrapToken);
    }

    [Fact]
    public async Task AuthenticationFailed_DeviceTokenMismatchAfterSuccessfulRecovery_CanRecoverAgain()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-remote",
            Url = "wss://remote.example",
            BootstrapToken = "bootstrap-token"
        });
        _registry.SetActive("gw-remote");

        var identityDir = _registry.GetIdentityDirectory("gw-remote");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceToken("stale-device-token-1");

        var resolver = new CredentialResolver(new DeviceIdentityFileReader());
        var factory = new MockClientFactory();
        using var manager = new GatewayConnectionManager(
            resolver,
            factory,
            _registry,
            NullLogger.Instance,
            reconnectDelay: _ => Task.CompletedTask);

        await manager.ConnectAsync("gw-remote");
        factory.CreatedClients[0].SimulateAuthFailed("AUTH_DEVICE_TOKEN_MISMATCH");
        await WaitUntilAsync(() => factory.CreatedCredentials.Count >= 2);

        factory.CreatedClients[1].SimulateHandshake();
        await WaitUntilAsync(() => manager.CurrentSnapshot.OperatorState == RoleConnectionState.Connected);

        identity.Initialize();
        identity.StoreDeviceToken("stale-device-token-2");

        await manager.ReconnectAsync();
        await WaitUntilAsync(() => factory.CreatedCredentials.Count >= 3);
        Assert.Equal(CredentialResolver.SourceDeviceToken, factory.CreatedCredentials[2].Source);

        factory.CreatedClients[2].SimulateAuthFailed("AUTH_DEVICE_TOKEN_MISMATCH");
        await WaitUntilAsync(() => factory.CreatedCredentials.Count >= 4);

        Assert.Null(DeviceIdentity.TryReadStoredDeviceToken(identityDir));
        Assert.Equal(CredentialResolver.SourceBootstrapToken, factory.CreatedCredentials[3].Source);
        Assert.True(factory.CreatedCredentials[3].IsBootstrapToken);
    }

    [Fact]
    public async Task AuthenticationFailed_DeviceTokenMismatch_SharedTokenFallback_RecoversWithSharedToken()
    {
        // Post-setup dead end: bootstrap token cleared once pairing is durable, but the shared
        // gateway token remains. A later stale device token must still self-recover via shared.
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-local",
            Url = "ws://localhost:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            SharedGatewayToken = "shared-token"
        });
        _registry.SetActive("gw-local");

        var identityDir = _registry.GetIdentityDirectory("gw-local");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceToken("stale-device-token");

        var resolver = new CredentialResolver(new DeviceIdentityFileReader());
        var factory = new MockClientFactory();
        using var manager = new GatewayConnectionManager(
            resolver, factory, _registry, NullLogger.Instance,
            reconnectDelay: _ => Task.CompletedTask,
            endpointProvenanceProbe: (_, _) => Task.FromResult(
                new GatewayEndpointProvenance(
                    GatewayEndpointProvenanceKind.ExpectedManagedGateway,
                    18789)));

        await manager.ConnectAsync("gw-local");
        Assert.Equal(CredentialResolver.SourceDeviceToken, factory.CreatedCredentials[0].Source);

        factory.CreatedClients[0].SimulateAuthFailed("AUTH_DEVICE_TOKEN_MISMATCH");
        await WaitUntilAsync(() => factory.CreatedCredentials.Count >= 2);

        Assert.Null(DeviceIdentity.TryReadStoredDeviceToken(identityDir));
        Assert.Equal(CredentialResolver.SourceSharedGatewayToken, factory.CreatedCredentials[1].Source);
    }

    [Fact]
    public async Task AuthenticationFailed_DeviceTokenMismatch_UntrustedPlainWsRemote_DoesNotRecover()
    {
        // SECURITY: over a plain ws:// remote (not loopback, not wss, not an owned tunnel) the
        // manager must NOT clear the device token and downgrade to the stronger shared/bootstrap
        // credential — a hostile cleartext endpoint could otherwise induce credential disclosure.
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-remote",
            Url = "ws://remote.example:18789",
            BootstrapToken = "bootstrap-token",
            SharedGatewayToken = "shared-token"
        });
        _registry.SetActive("gw-remote");

        var identityDir = _registry.GetIdentityDirectory("gw-remote");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceToken("stale-device-token");

        var resolver = new CredentialResolver(new DeviceIdentityFileReader());
        var factory = new MockClientFactory();
        using var manager = new GatewayConnectionManager(
            resolver, factory, _registry, NullLogger.Instance,
            reconnectDelay: _ => Task.CompletedTask);

        await manager.ConnectAsync("gw-remote");
        factory.CreatedClients[0].SimulateAuthFailed("AUTH_DEVICE_TOKEN_MISMATCH");
        await Task.Delay(150);

        Assert.Equal("stale-device-token", DeviceIdentity.TryReadStoredDeviceToken(identityDir));
        Assert.Single(factory.CreatedCredentials);
    }

    [Fact]
    public async Task AuthenticationFailed_DeviceTokenMismatch_UnknownManagedLoopbackOwner_DoesNotRecover()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-local",
            Url = "ws://localhost:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            SharedGatewayToken = "shared-token"
        });
        _registry.SetActive("gw-local");

        var identityDir = _registry.GetIdentityDirectory("gw-local");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceToken("stale-device-token");

        var resolver = new CredentialResolver(new DeviceIdentityFileReader());
        var factory = new MockClientFactory();
        using var manager = new GatewayConnectionManager(
            resolver, factory, _registry, NullLogger.Instance,
            reconnectDelay: _ => Task.CompletedTask,
            endpointProvenanceProbe: (_, _) => Task.FromResult(new GatewayEndpointProvenance(
                GatewayEndpointProvenanceKind.UnknownListener,
                18789,
                ProcessId: 42,
                ProcessName: "unknown")));

        await manager.ConnectAsync("gw-local");
        factory.CreatedClients[0].SimulateAuthFailed("AUTH_DEVICE_TOKEN_MISMATCH");
        await Task.Delay(150);

        Assert.Equal("stale-device-token", DeviceIdentity.TryReadStoredDeviceToken(identityDir));
        Assert.Single(factory.CreatedCredentials);
    }

    [Fact]
    public async Task ManagedLoopback_UnknownOwner_StrongCredentialIsBlockedBeforeClientCreation()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-local",
            Url = "ws://localhost:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            SharedGatewayToken = "shared-token"
        });
        _registry.SetActive("gw-local");
        var resolver = new CredentialResolver(new DeviceIdentityFileReader());
        var factory = new MockClientFactory();
        using var manager = new GatewayConnectionManager(
            resolver,
            factory,
            _registry,
            NullLogger.Instance,
            endpointProvenanceProbe: (_, _) => Task.FromResult(new GatewayEndpointProvenance(
                GatewayEndpointProvenanceKind.UnknownListener,
                18789,
                ProcessId: 42,
                ProcessName: "unknown")));

        await manager.ConnectAsync("gw-local");

        Assert.Empty(factory.CreatedClients);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.OperatorState);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, manager.CurrentSnapshot.OperatorErrorKind);
    }

    [Fact]
    public async Task DisposeDuringSlowProvenanceProbe_NeverCreatesClientAfterDispose()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-local",
            Url = "ws://localhost:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            SharedGatewayToken = "shared-token"
        });
        _registry.SetActive("gw-local");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new CredentialResolver(new DeviceIdentityFileReader());
        var factory = new MockClientFactory();
        var manager = new GatewayConnectionManager(
            resolver,
            factory,
            _registry,
            NullLogger.Instance,
            endpointProvenanceProbe: async (_, _) =>
            {
                started.TrySetResult();
                await release.Task;
                return new GatewayEndpointProvenance(
                    GatewayEndpointProvenanceKind.ExpectedManagedGateway,
                    18789);
            });

        var connect = manager.ConnectAsync("gw-local");
        await started.Task;
        await manager.DisposeAsync();
        release.TrySetResult();
        try { await connect; } catch (ObjectDisposedException) { }

        Assert.Empty(factory.CreatedClients);
    }

    [Fact]
    public async Task LegacyManagedLoopback_UnknownOwner_StrongCredentialIsBlockedBeforeClientCreation()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-legacy",
            Url = "ws://localhost:18789",
            FriendlyName = "Local (OpenClawGateway)",
            IsLocal = true,
            SharedGatewayToken = "shared-token"
        });
        _registry.SetActive("gw-legacy");
        var resolver = new CredentialResolver(new DeviceIdentityFileReader());
        var factory = new MockClientFactory();
        using var manager = new GatewayConnectionManager(
            resolver,
            factory,
            _registry,
            NullLogger.Instance,
            endpointProvenanceProbe: (_, _) => Task.FromResult(
                new GatewayEndpointProvenance(
                    GatewayEndpointProvenanceKind.UnknownListener,
                    18789)));

        await manager.ConnectAsync("gw-legacy");

        Assert.Empty(factory.CreatedClients);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, manager.CurrentSnapshot.OperatorErrorKind);
    }

    [Fact]
    public async Task NormalNodeStartup_UnknownOwner_SharedFallbackNeverReachesNodeConnector()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-local",
            Url = "ws://localhost:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            SharedGatewayToken = "shared-token"
        });
        _registry.SetActive("gw-local");
        var identityDir = _registry.GetIdentityDirectory("gw-local");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "operator-device-token");
        var resolver = new CredentialResolver(new DeviceIdentityFileReader());
        var factory = new MockClientFactory();
        var node = new ScriptedNodeConnector();
        using var manager = new GatewayConnectionManager(
            resolver,
            factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            isNodeEnabled: () => true,
            endpointProvenanceProbe: (_, _) => Task.FromResult(
                new GatewayEndpointProvenance(
                    GatewayEndpointProvenanceKind.UnknownListener,
                    18789)));

        await manager.ConnectAsync("gw-local");
        factory.CreatedClients[0].SimulateHandshake();
        await WaitUntilAsync(() => manager.CurrentSnapshot.NodeState == RoleConnectionState.Error);

        Assert.Equal(0, node.ConnectCount);
    }

    [Fact]
    public async Task ManagedTailscale_DeviceMismatch_StillRecoversWithBootstrap()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ts",
            Url = "wss://host.tailnet.ts.net",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            BootstrapToken = "bootstrap-token"
        });
        _registry.SetActive("gw-ts");
        var identityDir = _registry.GetIdentityDirectory("gw-ts");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceToken("stale-device-token");
        var resolver = new CredentialResolver(new DeviceIdentityFileReader());
        var factory = new MockClientFactory();
        using var manager = new GatewayConnectionManager(
            resolver,
            factory,
            _registry,
            NullLogger.Instance,
            reconnectDelay: _ => Task.CompletedTask,
            endpointProvenanceProbe: (_, _) => Task.FromResult(new GatewayEndpointProvenance(
                GatewayEndpointProvenanceKind.NotApplicable,
                0)));

        await manager.ConnectAsync("gw-ts");
        factory.CreatedClients[0].SimulateAuthFailed("AUTH_DEVICE_TOKEN_MISMATCH");
        await WaitUntilAsync(() => factory.CreatedCredentials.Count >= 2);

        Assert.Equal(CredentialResolver.SourceBootstrapToken, factory.CreatedCredentials[1].Source);
    }

    [Fact]
    public async Task TypedOperatorTlsFailure_IsPreservedInSnapshot()
    {
        SetupGateway("gw-1", "wss://gateway.example");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");
        await _manager.ConnectAsync("gw-1");

        _factory.CreatedClients[0].SimulateConnectionFailure(GatewayErrorKind.Tls);
        _factory.CreatedClients[0].SimulateStatusChanged(ConnectionStatus.Error);

        await WaitUntilAsync(() => _manager.CurrentSnapshot.OperatorState == RoleConnectionState.Error);
        Assert.Equal(GatewayErrorKind.Tls, _manager.CurrentSnapshot.OperatorErrorKind);
    }

    [Fact]
    public async Task SharedTokenMismatch_FromUnknownManagedLoopbackOwner_BecomesPortConflict()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-local",
            Url = "ws://localhost:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            SharedGatewayToken = "shared-token"
        });
        _registry.SetActive("gw-local");
        var resolver = new MockCredentialResolver
        {
            OperatorCredential = new GatewayCredential("shared-token", false, "test")
        };
        var factory = new MockClientFactory();
        using var manager = new GatewayConnectionManager(
            resolver,
            factory,
            _registry,
            NullLogger.Instance,
            endpointProvenanceProbe: (_, _) => Task.FromResult(new GatewayEndpointProvenance(
                GatewayEndpointProvenanceKind.UnknownListener,
                18789,
                ProcessId: 42,
                ProcessName: "unknown")));

        await manager.ConnectAsync("gw-local");
        factory.CreatedClients[0].SimulateConnectionFailure(GatewayErrorKind.Auth);
        factory.CreatedClients[0].SimulateAuthFailed(
            "unauthorized: gateway token mismatch (set gateway.remote.token to match gateway.auth.token)");
        factory.CreatedClients[0].SimulateStatusChanged(ConnectionStatus.Error);

        await WaitUntilAsync(() => manager.CurrentSnapshot.OperatorState == RoleConnectionState.Error);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, manager.CurrentSnapshot.OperatorErrorKind);
    }

    [Fact]
    public async Task CodeOnlyAuthFailure_FromProvenConflictingOwner_BecomesPortConflict()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-local",
            Url = "ws://localhost:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway"
        });
        _registry.SetActive("gw-local");
        var resolver = new MockCredentialResolver
        {
            OperatorCredential = new GatewayCredential("device-token", false, CredentialResolver.SourceDeviceToken)
        };
        var factory = new MockClientFactory();
        using var manager = new GatewayConnectionManager(
            resolver,
            factory,
            _registry,
            NullLogger.Instance,
            endpointProvenanceProbe: (_, _) => Task.FromResult(new GatewayEndpointProvenance(
                GatewayEndpointProvenanceKind.ConflictingOpenClawGateway,
                18789,
                ProcessId: 42,
                ProcessName: "node")));

        await manager.ConnectAsync("gw-local");
        factory.CreatedClients[0].SimulateConnectionFailure(GatewayErrorKind.Auth);
        factory.CreatedClients[0].SimulateAuthFailed("unauthorized");

        await WaitUntilAsync(() => manager.CurrentSnapshot.OperatorState == RoleConnectionState.Error);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, manager.CurrentSnapshot.OperatorErrorKind);
    }

    [Fact]
    public async Task NodeConnectionFailure_DeviceTokenMismatch_ClearsOnlyNodeTokenAndReconnects()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-local",
            Url = "ws://localhost:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            SharedGatewayToken = "shared-token"
        });
        _registry.SetActive("gw-local");

        var identityDir = _registry.GetIdentityDirectory("gw-local");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "op-device-token", ["operator.read"]);
        identity.StoreDeviceTokenForRole("node", "stale-node-token");

        var resolver = new CredentialResolver(new DeviceIdentityFileReader());
        var factory = new MockClientFactory();
        var node = new ScriptedNodeConnector
        {
            ConnectAction = (n, _) =>
            {
                n.SimulateStatus(ConnectionStatus.Connected);
                n.SimulatePairing(PairingStatus.Paired);
            }
        };
        using var manager = new GatewayConnectionManager(
            resolver, factory, _registry, NullLogger.Instance,
            nodeConnector: node,
            isNodeEnabled: () => true,
            reconnectDelay: _ => Task.CompletedTask,
            endpointProvenanceProbe: (_, _) => Task.FromResult(
                new GatewayEndpointProvenance(
                    GatewayEndpointProvenanceKind.ExpectedManagedGateway,
                    18789)));

        await manager.ConnectAsync("gw-local");
        await InvokeHandshakeSucceededAsync(manager);
        await WaitUntilAsync(() => node.ConnectCount >= 1);
        var before = node.ConnectCount;

        node.SimulateConnectionFailure(GatewayErrorKind.DeviceTokenMismatch);
        await WaitUntilAsync(() => node.ConnectCount > before);

        // Only the node device token is cleared; the operator device token is preserved.
        Assert.Null(DeviceIdentity.TryReadStoredDeviceTokenForRole(identityDir, "node"));
        Assert.Equal("op-device-token", DeviceIdentity.TryReadStoredDeviceTokenForRole(identityDir, "operator"));

        // With the stale node device token gone, the recovery reconnect must fall back to the shared
        // gateway token — not silently keep failing on a credential that no longer exists.
        Assert.Equal(CredentialResolver.SourceSharedGatewayToken, node.LastCredential?.Source);
    }

    [Fact]
    public async Task NodeConnectionFailure_NonDeviceKind_DoesNotClearNodeToken()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-local",
            Url = "ws://localhost:18789",
            IsLocal = true,
            SharedGatewayToken = "shared-token"
        });
        _registry.SetActive("gw-local");

        var identityDir = _registry.GetIdentityDirectory("gw-local");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "op-device-token", ["operator.read"]);
        identity.StoreDeviceTokenForRole("node", "stale-node-token");

        var resolver = new CredentialResolver(new DeviceIdentityFileReader());
        var factory = new MockClientFactory();
        var node = new ScriptedNodeConnector
        {
            ConnectAction = (n, _) =>
            {
                n.SimulateStatus(ConnectionStatus.Connected);
                n.SimulatePairing(PairingStatus.Paired);
            }
        };
        using var manager = new GatewayConnectionManager(
            resolver, factory, _registry, NullLogger.Instance,
            nodeConnector: node,
            isNodeEnabled: () => true,
            reconnectDelay: _ => Task.CompletedTask);

        await manager.ConnectAsync("gw-local");
        await InvokeHandshakeSucceededAsync(manager);
        await WaitUntilAsync(() => node.ConnectCount >= 1);
        var before = node.ConnectCount;

        // A wrong shared token / generic auth is NOT a device-token mismatch: never clear the token.
        node.SimulateConnectionFailure(GatewayErrorKind.Auth);
        await Task.Delay(150);

        Assert.Equal("stale-node-token", DeviceIdentity.TryReadStoredDeviceTokenForRole(identityDir, "node"));
        Assert.Equal(before, node.ConnectCount);
    }

    [Fact]
    public async Task ReconnectIfCurrentAsync_GatewayNotActive_ReturnsFalseWithoutConnecting()
    {
        SetupGateway("gw-1", "wss://one");
        _registry.AddOrUpdate(new GatewayRecord { Id = "gw-2", Url = "wss://two" });
        _registry.SetActive("gw-2");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        // Auto-repair pinned to gw-1, but gw-2 is active: must no-op, never connect gw-1.
        var reconnected = await _manager.ReconnectIfCurrentAsync("gw-1");

        Assert.False(reconnected);
        Assert.DoesNotContain("wss://one", _factory.CreatedGatewayUrls);
    }

    [Fact]
    public async Task ReconnectIfCurrentAsync_GatewayActive_ReconnectsSameGateway()
    {
        SetupGateway("gw-1", "wss://one");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");
        await _manager.ConnectAsync("gw-1");
        var createdBefore = _factory.CreatedClients.Count;

        var reconnected = await _manager.ReconnectIfCurrentAsync("gw-1");

        Assert.True(reconnected);
        Assert.True(_factory.CreatedClients.Count > createdBefore); // fresh connect for the same gateway
        Assert.Equal("gw-1", _registry.ActiveGatewayId);
    }

    [Fact]
    public async Task ReconnectIfCurrentAsync_CredentialResolutionFails_ReturnsFalse()
    {
        SetupGateway("gw-1", "wss://one");
        _resolver.OperatorCredential = null; // ConnectCoreAsync bails to Error without creating a client

        var reconnected = await _manager.ReconnectIfCurrentAsync("gw-1");

        // Must NOT report success for a credential failure, or auto-repair would restart WSL to "fix" it.
        Assert.False(reconnected);
    }

    [Fact]
    public async Task UserDisconnectIntent_BlocksAutomaticReconnect_UntilExplicitConnect()
    {
        SetupGateway("gw-1", "wss://one");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");
        await _manager.ConnectAsync("gw-1");

        await _manager.DisconnectByUserAsync();

        Assert.False(_manager.IsAutomaticReconnectAllowed("gw-1"));
        Assert.False(await _manager.ReconnectIfCurrentAsync("gw-1"));

        await _manager.ConnectAsync("gw-1");
        Assert.True(_manager.IsAutomaticReconnectAllowed("gw-1"));
    }

    [Fact]
    public async Task GatewayLifecycleLease_IsMutuallyExclusive_ManualVsAuto()
    {
        Assert.False(_manager.IsManualGatewayLifecycleInProgress);

        // Manual op acquires the shared lease and marks itself as a manual holder.
        var manual = await _manager.BeginManualGatewayLifecycleOperationAsync();
        Assert.True(_manager.IsManualGatewayLifecycleInProgress);

        // Auto-repair's non-blocking acquire must fail while the manual op holds the lease.
        Assert.Null(_manager.TryAcquireGatewayLifecycleLease());

        manual.Dispose();
        Assert.False(_manager.IsManualGatewayLifecycleInProgress);

        // Auto acquire now succeeds — and does NOT mark a manual holder (so the monitor is not falsely
        // suppressed by an auto-repair's own restart).
        var auto = _manager.TryAcquireGatewayLifecycleLease();
        Assert.NotNull(auto);
        Assert.False(_manager.IsManualGatewayLifecycleInProgress);

        // A second concurrent acquire fails while the first is held.
        Assert.Null(_manager.TryAcquireGatewayLifecycleLease());

        auto!.Dispose();
        auto.Dispose(); // idempotent — must not over-release
        Assert.NotNull(_manager.TryAcquireGatewayLifecycleLease());
    }

    [Fact]
    public async Task SwitchGateway_WaitsForAutomaticLifecycleLease()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-other",
            Url = "wss://other.example",
            SharedGatewayToken = "token",
        });
        var autoRepairLease = _manager.TryAcquireGatewayLifecycleLease();
        Assert.NotNull(autoRepairLease);

        var switchTask = _manager.SwitchGatewayAsync("gw-other");
        await Task.Delay(50);
        Assert.False(switchTask.IsCompleted);

        autoRepairLease!.Dispose();
        await switchTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("gw-other", _registry.ActiveGatewayId);
    }

    [Fact]
    public async Task HandshakeSucceeded_StartsNodeConnectorWithPersistedV2Requirement()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-remote",
            Url = "wss://remote.example",
            RequiresV2Signature = true
        });
        _registry.SetActive("gw-remote");
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-tok", false, "test");
        var nodeConnector = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            nodeConnector: nodeConnector,
            shouldStartNodeConnection: (_, _) => true);

        await manager.ConnectAsync("gw-remote");
        await InvokeHandshakeSucceededAsync(manager);

        Assert.Equal(1, nodeConnector.ConnectCount);
        Assert.True(nodeConnector.LastUseV2Signature);
    }

    [Fact]
    public async Task ChatPageNavigationReadiness_DoesNotCompleteUntilHandshakeSucceeded()
    {
        SetupGateway("gw-chat", "ws://localhost:18789", isLocal: true);
        _resolver.OperatorCredential = new GatewayCredential("op-tok", false, "test");

        await _manager.ConnectAsync("gw-chat");

        var readiness = ChatNavigationReadiness.WaitForOperatorHandshakeAsync(
            _manager,
            TimeSpan.FromSeconds(5));

        Assert.False(readiness.IsCompleted);

        await InvokeHandshakeSucceededAsync(_manager);

        Assert.True(await readiness);
    }

    // ─── Helpers ───

    private void SetupGateway(string id, string url, bool isLocal = false)
    {
        _registry.AddOrUpdate(new GatewayRecord { Id = id, Url = url, IsLocal = isLocal });
        _registry.SetActive(id);
    }

    private Task WaitForOperatorConnectedAsync()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<GatewayConnectionSnapshot>? handler = null;
        handler = (_, snapshot) =>
        {
            if (snapshot.OperatorState != RoleConnectionState.Connected)
                return;

            _manager.StateChanged -= handler;
            completion.TrySetResult();
        };
        _manager.StateChanged += handler;
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    private static async Task InvokeHandshakeSucceededAsync(GatewayConnectionManager manager)
    {
        var method = typeof(GatewayConnectionManager).GetMethod(
            "HandleHandshakeSucceededAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(method);
        var task = (Task)method!.Invoke(manager, [GetPrivateLong(manager, "_generation")])!;
        await task;
    }

    private static NodeConnectionCoordinator GetNodeCoordinator(
        GatewayConnectionManager manager)
    {
        var field = typeof(GatewayConnectionManager).GetField(
            "_nodeConnectionCoordinator",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsType<NodeConnectionCoordinator>(field!.GetValue(manager));
    }

    private static void SetPrivateField(GatewayConnectionManager manager, string fieldName, object? value)
    {
        var field = typeof(GatewayConnectionManager).GetField(
            fieldName,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(field);
        field!.SetValue(manager, value);
    }

    private static long GetPrivateLong(GatewayConnectionManager manager, string fieldName)
    {
        var field = typeof(GatewayConnectionManager).GetField(
            fieldName,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(field);
        return (long)field!.GetValue(manager)!;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Condition was not met before the timeout.");

            // slopwatch-ignore: SW004 Test delay is an intentional bounded async wait; replacing it would change the scenario under test.
            await Task.Delay(20);
        }
    }

    private static string BuildSetupCode(string url, string bootstrapToken)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            url,
            bootstrapToken
        });
        return Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    // ─── EnsureNodeConnectedAsync tests ───

    [Fact]
    public async Task EnsureNodeConnectedAsync_OperatorNotConnected_Throws()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");
        var node = new ScriptedNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            nodeConnector: node);

        // ConnectAsync only transitions to Connecting; HandshakeSucceeded would be needed to reach Connected.
        await manager.ConnectAsync("gw-1");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => manager.EnsureNodeConnectedAsync());
        Assert.Contains("Operator must be Connected", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, node.ConnectCount);
    }

    [Fact]
    public async Task EnsureNodeConnectedAsync_NoConnector_Throws()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        // _manager has no node connector wired
        await _manager.ConnectAsync("gw-1");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _manager.EnsureNodeConnectedAsync());
    }

    [Fact]
    public async Task EnsureNodeConnectedAsync_AlreadyPaired_NoOp()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("op", false, "test");
        _resolver.NodeCredential = new GatewayCredential("nd", false, "test");
        var node = new ScriptedNodeConnector
        {
            ConnectAction = (s, _) =>
            {
                s.SimulateStatus(ConnectionStatus.Connected);
                s.SimulatePairing(PairingStatus.Paired);
            }
        };
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            nodeConnector: node);

        await manager.ConnectAsync("gw-1");
        await InvokeHandshakeSucceededAsync(manager);

        await manager.EnsureNodeConnectedAsync();
        var firstCount = node.ConnectCount;
        await manager.EnsureNodeConnectedAsync();

        // Second call must short-circuit (no new connect)
        Assert.Equal(firstCount, node.ConnectCount);
    }

    [Fact]
    public async Task ConnectNodeOnlyAsync_UsesNodeCredential_WhenOperatorCredentialMissing()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = null;
        _resolver.NodeCredential = new GatewayCredential(
            "node-token",
            IsBootstrapToken: false,
            Source: CredentialResolver.SourceNodeDeviceToken);
        var node = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node);

        await manager.ConnectNodeOnlyAsync("gw-1");

        Assert.Empty(_factory.CreatedCredentials);
        Assert.Equal(1, node.ConnectCount);
        Assert.Equal("wss://test", node.LastGatewayUrl);
        Assert.Null(manager.CurrentSnapshot.OperatorCredentialSource);
        Assert.Equal(CredentialResolver.SourceNodeDeviceToken, manager.CurrentSnapshot.NodeCredentialSource);
    }

    [Fact]
    public async Task ConnectNodeOnlyAsync_MissingNodeCredential_ReportsBlockedNode()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = null;
        _resolver.NodeCredential = null;
        using var activities = new ActivityCollector();
        var node = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node);

        await manager.ConnectNodeOnlyAsync("gw-1");

        Assert.Equal(0, node.ConnectCount);
        Assert.Empty(_factory.CreatedCredentials);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.NodeState);
        Assert.True(manager.CurrentSnapshot.NodeConnectionIntended);
        Assert.Equal(OverallConnectionState.Error, manager.CurrentSnapshot.OverallState);
        Assert.Contains("No node credential", manager.CurrentSnapshot.NodeError);
        Assert.Null(manager.CurrentSnapshot.NodeCredentialSource);
        var root = Assert.Single(
            activities.GetStopped(),
            activity => activity.OperationName == NodeConnectionCoordinator.NodeConnectSpanName);
        Assert.Equal("failure", root.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Equal(
            "authfailure",
            root.GetTagItem(OpenClawTelemetryTagKey.ErrorCategory.ToTelemetryName()));
    }

    [Fact]
    public async Task NodeConnectionCoordinator_MissingActiveGatewayContext_ReportsBlockedNode()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("operator-token", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-token", false, "test");
        var node = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            shouldStartNodeConnection: (_, _) => false);

        await manager.ConnectAsync("gw-1");
        await InvokeHandshakeSucceededAsync(manager);
        SetPrivateField(manager, "_activeGatewayRecordId", null);

        var coordinator = GetNodeCoordinator(manager);
        var result = await coordinator.StartAsync(
            GetPrivateLong(manager, "_generation"),
            coordinator.CurrentNodeGeneration);

        Assert.NotEqual(NodeStartOutcome.Started, result.Outcome);
        Assert.Equal(0, node.ConnectCount);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.NodeState);
        Assert.True(manager.CurrentSnapshot.NodeConnectionIntended);
        Assert.Equal(OverallConnectionState.Degraded, manager.CurrentSnapshot.OverallState);
        Assert.Contains("no active gateway context", manager.CurrentSnapshot.NodeError, StringComparison.OrdinalIgnoreCase);
        Assert.Null(manager.CurrentSnapshot.NodeCredentialStatus);
    }

    [Fact]
    public async Task ConnectNodeOnlyAsync_PreservesConnectedOperatorForNodeListRefresh()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorResolution = new GatewayCredentialResolution(
            new GatewayCredential("operator-token", false, CredentialResolver.SourceSharedGatewayToken)
            {
                ResolutionStatus = GatewayCredentialResolutionStatus.FallbackUsed,
                FallbackUsed = true,
                ResolutionDetail = "operator fallback"
            },
            GatewayCredentialResolutionStatus.FallbackUsed,
            FallbackUsed: true,
            Detail: "operator fallback");
        _resolver.NodeCredential = new GatewayCredential("node-token", false, CredentialResolver.SourceNodeDeviceToken);
        var node = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node);

        await manager.ConnectAsync("gw-1");
        Assert.Equal(CredentialResolver.SourceSharedGatewayToken, manager.CurrentSnapshot.OperatorCredentialSource);
        Assert.Equal(GatewayCredentialResolutionStatus.FallbackUsed, manager.CurrentSnapshot.OperatorCredentialStatus);
        Assert.True(manager.CurrentSnapshot.OperatorCredentialFallbackUsed);
        await InvokeHandshakeSucceededAsync(manager);
        Assert.Equal(CredentialResolver.SourceSharedGatewayToken, manager.CurrentSnapshot.OperatorCredentialSource);
        var operatorLifecycle = Assert.Single(_factory.CreatedClients);
        var operatorClient = manager.OperatorClient;

        await manager.ConnectNodeOnlyAsync();

        Assert.False(operatorLifecycle.IsDisposed);
        Assert.Same(operatorClient, manager.OperatorClient);
        Assert.Single(_factory.CreatedClients);
        Assert.Equal(1, node.ConnectCount);
        Assert.Equal(CredentialResolver.SourceSharedGatewayToken, manager.CurrentSnapshot.OperatorCredentialSource);
        Assert.Equal(GatewayCredentialResolutionStatus.FallbackUsed, manager.CurrentSnapshot.OperatorCredentialStatus);
        Assert.True(manager.CurrentSnapshot.OperatorCredentialFallbackUsed);
        Assert.Equal(CredentialResolver.SourceNodeDeviceToken, manager.CurrentSnapshot.NodeCredentialSource);
    }

    [Fact]
    public async Task ConnectNodeOnlyAsync_SameGatewaySupersedesPendingNodeConnect()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("operator-token", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-token", false, "test");
        using var activities = new ActivityCollector();
        var node = new SupersedingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node);

        await manager.ConnectAsync("gw-1");
        await InvokeHandshakeSucceededAsync(manager);
        var operatorLifecycle = Assert.Single(_factory.CreatedClients);
        var stateChangedCount = 0;
        manager.StateChanged += (_, _) => Interlocked.Increment(ref stateChangedCount);

        var firstConnect = manager.ConnectNodeOnlyAsync();
        await node.FirstConnectStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var replacementConnect = manager.ConnectNodeOnlyAsync();

        await Task.WhenAll(firstConnect, replacementConnect).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(operatorLifecycle.IsDisposed);
        Assert.True(node.FirstConnectCancelled.Task.IsCompleted);
        Assert.Equal(2, node.ConnectCount);
        Assert.Equal(1, stateChangedCount);
        Assert.DoesNotContain(
            manager.Diagnostics.GetAll(),
            diagnostic => diagnostic.Message == "Node connect failed");

        await manager.DisconnectAsync();
        var nodeRoots = activities.GetStopped()
            .Where(activity => activity.OperationName == NodeConnectionCoordinator.NodeConnectSpanName)
            .ToArray();
        Assert.Equal(2, nodeRoots.Length);
        Assert.Single(nodeRoots, activity =>
            activity.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName())?.ToString() == "superseded");
        Assert.Single(nodeRoots, activity =>
            activity.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName())?.ToString() == "canceled");
    }

    [Theory]
    [InlineData("gw-2", "wss://test-1", false, "wss://test-1")]
    [InlineData("gw-1", "wss://test-2", false, "wss://test-2")]
    [InlineData("gw-1", "wss://test-1", true, "ws://localhost:45678")]
    public async Task ConnectNodeOnlyAsync_ChangedGatewayConnectionDisposesConnectedOperator(
        string targetId,
        string targetUrl,
        bool addTunnel,
        string expectedNodeUrl)
    {
        SetupGateway("gw-1", "wss://test-1");
        _resolver.OperatorCredential = new GatewayCredential("operator-token", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-token", false, "test");
        var node = new CountingNodeConnector();
        var tunnel = new CountingTunnelManager();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            tunnelManager: tunnel);

        await manager.ConnectAsync("gw-1");
        await InvokeHandshakeSucceededAsync(manager);
        var operatorLifecycle = Assert.Single(_factory.CreatedClients);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = targetId,
            Url = targetUrl,
            SshTunnel = addTunnel
                ? new SshTunnelConfig("user", "host.example", 18789, 45678)
                : null
        });
        _registry.SetActive(targetId);

        await manager.ConnectNodeOnlyAsync(targetId);

        Assert.True(operatorLifecycle.IsDisposed);
        Assert.Null(manager.OperatorClient);
        Assert.Equal(expectedNodeUrl, node.LastGatewayUrl);
    }

    // Models a settings-driven full reconnect (fire-and-forget operator connect) followed by a
    // same-gateway node-only reconnect before the new operator handshake completes. Both calls are
    // serialized by the transition semaphore, so awaiting ReconnectAsync first preserves caller order.
    [Fact]
    public async Task ConnectNodeOnlyAsync_SameGatewayDuringPendingOperatorReconnect_KeepsOperatorRecoverable()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("operator-token", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-token", false, "test");
        var node = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            isNodeEnabled: () => true,
            shouldStartNodeConnection: (_, _) => true);

        await manager.ConnectAsync("gw-1");
        await InvokeHandshakeSucceededAsync(manager);
        await manager.ReconnectAsync();
        Assert.Equal(2, _factory.CreatedClients.Count);
        var pendingOperator = _factory.CreatedClients[1];
        Assert.False(pendingOperator.IsDisposed);
        Assert.Equal(RoleConnectionState.Connecting, manager.CurrentSnapshot.OperatorState);
        var nodeConnectsBefore = node.ConnectCount;

        await manager.ConnectNodeOnlyAsync("gw-1");

        Assert.Equal(nodeConnectsBefore + 1, node.ConnectCount);
        var liveOperator = Assert.Single(_factory.CreatedClients.Skip(1), lifecycle => !lifecycle.IsDisposed);
        Assert.Same(liveOperator.DataClient, manager.OperatorClient);
        await InvokeHandshakeSucceededAsync(manager);
        Assert.Equal(RoleConnectionState.Connected, manager.CurrentSnapshot.OperatorState);
        Assert.Equal(nodeConnectsBefore + 1, node.ConnectCount);
        Assert.Equal(2, _factory.CreatedClients.Count);
    }

    [Fact]
    public async Task ConnectNodeOnlyAsync_ChangedGatewayDuringPendingOperatorReconnect_DisposesPendingOperator()
    {
        SetupGateway("gw-1", "wss://test-1");
        _resolver.OperatorCredential = new GatewayCredential("operator-token", false, "test");
        _resolver.NodeCredential = new GatewayCredential("node-token", false, "test");
        var node = new CountingNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node);

        await manager.ConnectAsync("gw-1");
        await InvokeHandshakeSucceededAsync(manager);
        await manager.ReconnectAsync();
        var pendingOperator = _factory.CreatedClients[^1];
        Assert.False(pendingOperator.IsDisposed);
        Assert.Equal(RoleConnectionState.Connecting, manager.CurrentSnapshot.OperatorState);
        _registry.AddOrUpdate(new GatewayRecord { Id = "gw-2", Url = "wss://test-2" });
        _registry.SetActive("gw-2");

        await manager.ConnectNodeOnlyAsync("gw-2");

        Assert.True(pendingOperator.IsDisposed);
        Assert.Null(manager.OperatorClient);
        Assert.Equal("wss://test-2", node.LastGatewayUrl);
    }

    [Fact]
    public async Task ConnectNodeOnlyAsync_StartsSshTunnel_WhenGatewayUsesTunnel()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh",
            Url = "wss://remote.example",
            SshTunnel = new SshTunnelConfig("user", "host.example", 18789, 45678, SshPort: 2222)
        });
        _registry.SetActive("gw-ssh");
        _resolver.OperatorCredential = null;
        _resolver.NodeCredential = new GatewayCredential(
            "node-token",
            IsBootstrapToken: false,
            Source: CredentialResolver.SourceNodeDeviceToken);
        var node = new CountingNodeConnector();
        var tunnel = new CountingTunnelManager();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            tunnelManager: tunnel);

        await manager.ConnectNodeOnlyAsync("gw-ssh");

        Assert.Equal(1, tunnel.StartCount);
        Assert.Equal("host.example", tunnel.LastConfig?.Host);
        Assert.Equal(2222, tunnel.LastConfig?.SshPort);
        Assert.Equal("ws://localhost:45678", node.LastGatewayUrl);
        Assert.Equal(CredentialResolver.SourceNodeDeviceToken, manager.CurrentSnapshot.NodeCredentialSource);
    }

    [Fact]
    public async Task ConnectNodeOnlyAsync_OwnershipFailureStopsStartedTunnel()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh",
            Url = "wss://remote.example",
            SshTunnel = new SshTunnelConfig("user", "host.example", 18789, 45678)
        });
        _registry.SetActive("gw-ssh");
        _resolver.OperatorCredential = null;
        _resolver.NodeCredential = new GatewayCredential(
            "node-token",
            IsBootstrapToken: false,
            Source: CredentialResolver.SourceNodeDeviceToken);
        var node = new CountingNodeConnector();
        var tunnel = new CountingTunnelManager { OwnedListenerReady = false };
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            tunnelManager: tunnel);

        await manager.ConnectNodeOnlyAsync("gw-ssh");

        Assert.Equal(1, tunnel.StartCount);
        Assert.Equal(1, tunnel.StopCount);
        Assert.False(tunnel.IsActive);
        Assert.Equal(0, node.ConnectCount);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.NodeState);
    }

    [Fact]
    public async Task ConnectNodeOnlyAsync_CorruptIdentityBlocksBeforeTunnelStart()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh-corrupt",
            Url = "wss://remote.example",
            SshTunnel = new SshTunnelConfig("user", "host.example", 18789, 45678)
        });
        _registry.SetActive("gw-ssh-corrupt");
        _resolver.OperatorCredential = null;
        _resolver.NodeResolution = new GatewayCredentialResolution(
            new GatewayCredential(
                "fallback-token",
                IsBootstrapToken: false,
                Source: CredentialResolver.SourceSharedGatewayToken),
            GatewayCredentialResolutionStatus.FallbackUsed,
            FallbackUsed: true,
            Detail: "Stored node identity is corrupt.",
            PrimaryStatus: GatewayCredentialResolutionStatus.Corrupt);
        var node = new CountingNodeConnector();
        var tunnel = new CountingTunnelManager();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            tunnelManager: tunnel);

        await manager.ConnectNodeOnlyAsync("gw-ssh-corrupt");

        Assert.Equal(0, tunnel.StartCount);
        Assert.Equal(0, node.ConnectCount);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.NodeState);
        Assert.Equal(DeviceIdentityLoadException.RecoveryMessage, manager.CurrentSnapshot.NodeError);
    }

    [Fact]
    public async Task ConnectNodeOnlyAsync_SupersededAttemptDoesNotStopSuccessorTunnel()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-node-tunnel-race",
            Url = "wss://remote.example",
            SshTunnel = new SshTunnelConfig("user", "host.example", 18789, 45678)
        });
        _registry.SetActive("gw-node-tunnel-race");
        _resolver.OperatorCredential = null;
        _resolver.NodeCredential = new GatewayCredential("node-token", false, "test");
        var firstStartEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var node = new ScriptedNodeConnector
        {
            ConnectAsyncAction = async (connector, _, cancellationToken) =>
            {
                if (connector.ConnectCount == 1)
                {
                    firstStartEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return;
                }

                connector.SimulateStatus(ConnectionStatus.Connected);
            }
        };
        var tunnel = new CountingTunnelManager();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            tunnelManager: tunnel);

        var superseded = manager.ConnectNodeOnlyAsync("gw-node-tunnel-race");
        await firstStartEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await manager.ConnectNodeOnlyAsync("gw-node-tunnel-race");
        await superseded;

        Assert.Equal(2, node.ConnectCount);
        Assert.Equal(2, tunnel.StartCount);
        Assert.Equal(0, tunnel.StopCount);
        Assert.True(tunnel.IsActive);
        Assert.Equal(RoleConnectionState.Connected, manager.CurrentSnapshot.NodeState);
    }

    [Fact]
    public async Task ConnectNodeOnlyAsync_TunnelStartFailure_ReportsBlockedNode()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh",
            Url = "wss://remote.example",
            SshTunnel = new SshTunnelConfig("user", "host.example", 18789, 45678)
        });
        _registry.SetActive("gw-ssh");
        _resolver.OperatorCredential = null;
        _resolver.NodeCredential = new GatewayCredential(
            "node-token",
            IsBootstrapToken: false,
            Source: CredentialResolver.SourceNodeDeviceToken);
        var node = new CountingNodeConnector();
        var tunnel = new FailingTunnelManager();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            tunnelManager: tunnel);
        var snapshots = new List<GatewayConnectionSnapshot>();
        manager.StateChanged += (_, snapshot) => snapshots.Add(snapshot);

        await manager.ConnectNodeOnlyAsync("gw-ssh");

        Assert.Equal(0, node.ConnectCount);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.NodeState);
        Assert.True(manager.CurrentSnapshot.NodeConnectionIntended);
        Assert.Equal(OverallConnectionState.Error, manager.CurrentSnapshot.OverallState);
        Assert.Contains("SSH tunnel", manager.CurrentSnapshot.NodeError, StringComparison.OrdinalIgnoreCase);
        Assert.Null(manager.CurrentSnapshot.NodeCredentialSource);
        Assert.Equal(GatewayCredentialResolutionStatus.Resolved, manager.CurrentSnapshot.NodeCredentialStatus);
        Assert.False(manager.CurrentSnapshot.NodeCredentialFallbackUsed);
        Assert.False(manager.CurrentSnapshot.NodeCredentialBootstrapRequired);
        Assert.Contains(snapshots, snapshot => snapshot.NodeState == RoleConnectionState.Error);
        Assert.NotEqual(RoleConnectionState.Connecting, snapshots.Last().NodeState);
    }

    [Fact]
    public async Task ConnectNodeOnlyAsync_TunnelStartFailure_PreservesFallbackCredentialFlags()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh",
            Url = "wss://remote.example",
            SharedGatewayToken = "shared-token",
            SshTunnel = new SshTunnelConfig("user", "host.example", 18789, 45678)
        });
        _registry.SetActive("gw-ssh");
        var identityDir = _registry.GetIdentityDirectory("gw-ssh");
        Directory.CreateDirectory(identityDir);
        File.WriteAllText(Path.Combine(identityDir, "device-key-ed25519.json"), "{ broken json");
        var resolver = new CredentialResolver(DeviceIdentityFileReader.Instance);
        var node = new CountingNodeConnector();
        var tunnel = new FailingTunnelManager();
        using var manager = new GatewayConnectionManager(
            resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node,
            tunnelManager: tunnel);

        await manager.ConnectNodeOnlyAsync("gw-ssh");

        Assert.Equal(0, node.ConnectCount);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.NodeState);
        Assert.Null(manager.CurrentSnapshot.NodeCredentialSource);
        Assert.Equal(GatewayCredentialResolutionStatus.FallbackUsed, manager.CurrentSnapshot.NodeCredentialStatus);
        Assert.True(manager.CurrentSnapshot.NodeCredentialFallbackUsed);
        Assert.False(manager.CurrentSnapshot.NodeCredentialBootstrapRequired);
    }

    [Fact]
    public async Task ConnectAsync_StartsSshTunnelAndUsesTunnelUrl_WhenGatewayUsesTunnel()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-ssh",
            Url = "wss://remote.example",
            SshTunnel = new SshTunnelConfig(
                "user",
                "host.example",
                RemotePort: 18789,
                LocalPort: 45678,
                IncludeBrowserProxyForward: true,
                SshPort: 2222)
        });
        _registry.SetActive("gw-ssh");
        _resolver.OperatorCredential = new GatewayCredential(
            "operator-token",
            IsBootstrapToken: false,
            Source: CredentialResolver.SourceSharedGatewayToken);
        var tunnel = new CountingTunnelManager();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            tunnelManager: tunnel);

        await manager.ConnectAsync("gw-ssh");

        Assert.Equal(1, tunnel.StartCount);
        Assert.Equal("user", tunnel.LastConfig?.User);
        Assert.Equal("host.example", tunnel.LastConfig?.Host);
        Assert.Equal(18789, tunnel.LastConfig?.RemotePort);
        Assert.Equal(45678, tunnel.LastConfig?.LocalPort);
        Assert.True(tunnel.LastConfig?.IncludeBrowserProxyForward);
        Assert.Equal(2222, tunnel.LastConfig?.SshPort);
        Assert.Equal(["ws://localhost:45678"], _factory.CreatedGatewayUrls);
    }

    [Fact]
    public async Task EnsureNodeConnectedAsync_HappyPath_ReturnsWhenPaired()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("op", false, "test");
        _resolver.NodeCredential = new GatewayCredential("nd", false, "test");
        var node = new ScriptedNodeConnector
        {
            ConnectAction = (s, _) =>
            {
                s.SimulateStatus(ConnectionStatus.Connected);
                s.SimulatePairing(PairingStatus.Paired);
            }
        };
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            nodeConnector: node,
            // Suppress auto-start to mimic the easy-button path: setup engine drives it.
            shouldStartNodeConnection: (_, _) => false);

        await manager.ConnectAsync("gw-1");
        await InvokeHandshakeSucceededAsync(manager);

        Assert.Equal(0, node.ConnectCount); // suppressed auto-start

        await manager.EnsureNodeConnectedAsync();

        Assert.Equal(1, node.ConnectCount);
        Assert.Equal(RoleConnectionState.Connected, manager.CurrentSnapshot.NodeState);
        Assert.Equal(PairingStatus.Paired, manager.CurrentSnapshot.NodePairingStatus);
    }

    [Fact]
    public async Task EnsureNodeConnectedAsync_PairingRejected_Throws()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("op", false, "test");
        _resolver.NodeCredential = new GatewayCredential("nd", false, "test");
        using var activities = new ActivityCollector();
        var node = new ScriptedNodeConnector
        {
            ConnectAction = (s, _) =>
            {
                s.SimulateStatus(ConnectionStatus.Connecting);
                s.SimulatePairing(PairingStatus.Rejected);
            }
        };
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            nodeConnector: node);

        await manager.ConnectAsync("gw-1");
        await InvokeHandshakeSucceededAsync(manager);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => manager.EnsureNodeConnectedAsync());

        var root = Assert.Single(
            activities.GetStopped(),
            activity => activity.OperationName == NodeConnectionCoordinator.NodeConnectSpanName);
        Assert.Equal(ActivityStatusCode.Error, root.Status);
        Assert.Equal(
            "pairing_rejected",
            root.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName()));
        Assert.Equal(
            "pairingrejected",
            root.GetTagItem(OpenClawTelemetryTagKey.ErrorCategory.ToTelemetryName()));
    }

    [Fact]
    public async Task EnsureNodeConnectedAsync_NodeError_Throws()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("op", false, "test");
        _resolver.NodeCredential = new GatewayCredential("nd", false, "test");
        var node = new ScriptedNodeConnector
        {
            // NodeError trigger requires NodeState != Idle, so transition through Connecting first.
            ConnectAction = (s, _) =>
            {
                s.SimulateStatus(ConnectionStatus.Connecting);
                s.SimulateStatus(ConnectionStatus.Error);
            }
        };
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            nodeConnector: node);

        await manager.ConnectAsync("gw-1");
        await InvokeHandshakeSucceededAsync(manager);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => manager.EnsureNodeConnectedAsync());
    }

    [Fact]
    public async Task EnsureNodeConnectedAsync_CallerCancellation_PropagatesOperationCanceled()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("op", false, "test");
        _resolver.NodeCredential = new GatewayCredential("nd", false, "test");
        var node = new ScriptedNodeConnector
        {
            // Connect but never reach Paired — caller will cancel
            ConnectAction = (s, _) => s.SimulateStatus(ConnectionStatus.Connecting)
        };
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            nodeConnector: node);

        await manager.ConnectAsync("gw-1");
        await InvokeHandshakeSucceededAsync(manager);

        using var cts = new CancellationTokenSource();
        var task = manager.EnsureNodeConnectedAsync(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    private static void AssertOperatorPhases(Activity[] stopped, Activity root)
    {
        foreach (var phaseName in new[]
                 {
                     GatewayConnectionManager.OperatorPrepareSpanName,
                     GatewayConnectionManager.OperatorTransportSpanName,
                     GatewayConnectionManager.OperatorHandshakeSpanName
                 })
        {
            var phase = Assert.Single(stopped, activity =>
                activity.OperationName == phaseName &&
                activity.TraceId == root.TraceId &&
                activity.ParentSpanId == root.SpanId);
            Assert.Equal(
                "success",
                phase.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName())?.ToString());
        }
    }

    private static void AssertNodePhases(
        Activity[] stopped,
        Activity root,
        bool includePrepare,
        string terminalOutcome = "success")
    {
        var phaseNames = includePrepare
            ? new[]
            {
                NodeConnectionCoordinator.NodePrepareSpanName,
                NodeConnectionCoordinator.NodeTransportSpanName,
                NodeConnectionCoordinator.NodeHandshakeSpanName
            }
            :
            [
                NodeConnectionCoordinator.NodeTransportSpanName,
                NodeConnectionCoordinator.NodeHandshakeSpanName
            ];

        foreach (var phaseName in phaseNames)
        {
            var phase = Assert.Single(stopped, activity =>
                activity.OperationName == phaseName &&
                activity.TraceId == root.TraceId &&
                activity.ParentSpanId == root.SpanId);
            var expectedOutcome = phaseName == NodeConnectionCoordinator.NodeHandshakeSpanName
                ? terminalOutcome
                : "success";
            Assert.Equal(
                expectedOutcome,
                phase.GetTagItem(OpenClawTelemetryTagKey.Outcome.ToTelemetryName())?.ToString());
        }

        if (!includePrepare)
        {
            Assert.DoesNotContain(stopped, activity =>
                activity.OperationName == NodeConnectionCoordinator.NodePrepareSpanName &&
                activity.TraceId == root.TraceId);
        }
    }

    // ─── Mocks ───

    private sealed class ActivityCollector : IDisposable
    {
        private static readonly AsyncLocal<ActivityCollector?> Current = new();
        private readonly object _gate = new();
        private readonly ActivityListener _listener;
        private readonly ActivityCollector? _previousCollector;
        private readonly HashSet<Activity> _accepted = [];
        private readonly List<Activity> _stopped = [];
        private bool _disposed;
        private int _stringParentSamples;

        public ActivityCollector()
        {
            _previousCollector = Current.Value;
            Current.Value = this;
            _listener = new ActivityListener
            {
                ShouldListenTo = source =>
                    source.Name == OpenClawActivitySourceName.OpenClaw.ToTelemetryName(),
                Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                    SampleCurrentContext(),
                SampleUsingParentId = (ref ActivityCreationOptions<string> _) =>
                {
                    var result = SampleCurrentContext();
                    if (result != ActivitySamplingResult.None)
                        Interlocked.Increment(ref _stringParentSamples);
                    return result;
                },
                ActivityStarted = activity =>
                {
                    if (!ReferenceEquals(Current.Value, this))
                        return;

                    lock (_gate)
                        _accepted.Add(activity);
                },
                ActivityStopped = activity =>
                {
                    lock (_gate)
                    {
                        if (!_accepted.Remove(activity))
                            return;

                        _stopped.Add(activity);
                    }
                }
            };
            ActivitySource.AddActivityListener(_listener);
        }

        private ActivitySamplingResult SampleCurrentContext() =>
            ReferenceEquals(Current.Value, this)
                ? ActivitySamplingResult.AllDataAndRecorded
                : ActivitySamplingResult.None;

        public int StringParentSamples => Volatile.Read(ref _stringParentSamples);

        public Activity[] GetStopped()
        {
            lock (_gate)
                return [.. _stopped];
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            if (!ReferenceEquals(Current.Value, this))
                throw new InvalidOperationException(
                    "Activity collectors must be disposed in reverse creation order.");

            _disposed = true;
            try
            {
                _listener.Dispose();
            }
            finally
            {
                Current.Value = _previousCollector;
            }
        }
    }

    private sealed class FakeNativeGatewayRuntime : INativeGatewayRuntime
    {
        public GatewayEndpointProvenance Inspect(GatewayRecord record) =>
            new(Kind, new Uri(record.Url).Port, FailureReason: FailureReason);

        public GatewayEndpointProvenanceFailureReason FailureReason { get; set; }
        public Action? BeforeEnsure { get; init; }
        public Func<CancellationToken, Task>? DuringEnsure { get; init; }
        public Action? BeforeInspect { get; init; }
        public Exception? StartException { get; set; }
        public Exception? StopException { get; set; }
        public bool Running { get; set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public int DisposeCount { get; private set; }
        public int InspectCount { get; private set; }
        public GatewayEndpointProvenanceKind Kind { get; set; } =
            GatewayEndpointProvenanceKind.ExpectedManagedGateway;

        public async Task EnsureRunningAsync(GatewayRecord record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BeforeEnsure?.Invoke();
            if (DuringEnsure is not null)
                await DuringEnsure(cancellationToken);
            if (StartException is not null)
                throw StartException;
            if (!Running)
            {
                StartCount++;
                Running = true;
            }
        }

        public Task<GatewayEndpointProvenance> InspectAsync(GatewayRecord record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BeforeInspect?.Invoke();
            InspectCount++;
            return Task.FromResult(new GatewayEndpointProvenance(Kind, 18789,
                ProcessId: StartCount, ProcessStartTimeUtc: DateTime.UnixEpoch.AddSeconds(StartCount),
                FailureReason: FailureReason));
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            StopCount++;
            if (StopException is not null)
                throw StopException;
            Running = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            Running = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MockCredentialResolver : ICredentialResolver
    {
        public GatewayCredential? OperatorCredential { get; set; }
        public GatewayCredential? NodeCredential { get; set; }
        public GatewayCredentialResolution? OperatorResolution { get; set; }
        public GatewayCredentialResolution? NodeResolution { get; set; }

        public GatewayCredential? ResolveOperator(GatewayRecord record, string identityPath) => OperatorCredential;
        public GatewayCredential? ResolveNode(GatewayRecord record, string identityPath) => NodeCredential;
        public GatewayCredentialResolution ResolveOperatorDetailed(GatewayRecord record, string identityPath) =>
            OperatorResolution ?? GatewayCredentialResolution.FromLegacy(OperatorCredential);
        public GatewayCredentialResolution ResolveNodeDetailed(GatewayRecord record, string identityPath) =>
            NodeResolution ?? GatewayCredentialResolution.FromLegacy(NodeCredential);
    }

    private sealed class MockClientFactory : IGatewayClientFactory
    {
        public Exception? CreateException { get; set; }
        public Action? OnCreated { get; set; }
        public List<MockLifecycle> CreatedClients { get; } = [];
        public List<GatewayCredential> CreatedCredentials { get; } = [];
        public List<string> CreatedIdentityPaths { get; } = [];
        public List<string> CreatedGatewayUrls { get; } = [];

        public IGatewayClientLifecycle Create(string gatewayUrl, GatewayCredential credential, string identityPath, IOpenClawLogger logger)
        {
            if (CreateException != null)
                throw CreateException;

            var mock = new MockLifecycle(
                gatewayUrl,
                identityPath,
                credential.InteractiveHttpToken);
            CreatedClients.Add(mock);
            CreatedCredentials.Add(credential);
            CreatedIdentityPaths.Add(identityPath);
            CreatedGatewayUrls.Add(gatewayUrl);
            OnCreated?.Invoke();
            return mock;
        }
    }

    private sealed class ThrowingWriteFileSystem : IFileSystem
    {
        public bool FileExists(string path) => File.Exists(path);
        public string ReadAllText(string path) => File.ReadAllText(path);
        public void WriteAllText(string path, string content) =>
            throw new IOException("simulated save failure");
        public void CreateDirectory(string path) => Directory.CreateDirectory(path);
        public bool DirectoryExists(string path) => Directory.Exists(path);
        public void CopyFile(string source, string destination, bool overwrite) =>
            File.Copy(source, destination, overwrite);
        public void DeleteFile(string path) => File.Delete(path);
    }

    private sealed class FailOnceWriteFileSystem : IFileSystem
    {
        private int _writeAttempts;

        public int WriteAttempts => Volatile.Read(ref _writeAttempts);
        public bool FileExists(string path) => File.Exists(path);
        public string ReadAllText(string path) => File.ReadAllText(path);

        public void WriteAllText(string path, string content)
        {
            if (Interlocked.Increment(ref _writeAttempts) == 1)
                throw new UnauthorizedAccessException("simulated transient access denial");

            File.WriteAllText(path, content);
        }

        public void CreateDirectory(string path) => Directory.CreateDirectory(path);
        public bool DirectoryExists(string path) => Directory.Exists(path);
        public void CopyFile(string source, string destination, bool overwrite) =>
            File.Copy(source, destination, overwrite);
        public void DeleteFile(string path) => File.Delete(path);
    }

    internal sealed class MockLifecycle : IGatewayClientLifecycle
    {
        private readonly MockGatewayClient _client;

        public MockLifecycle(
            string url,
            string identityPath,
            string? assistantMediaAuthToken = null)
        {
            _client = new MockGatewayClient(
                url,
                identityPath,
                assistantMediaAuthToken);
        }

        public OpenClawGatewayClient DataClient => _client;
        public string? AssistantMediaAuthToken => _client.AssistantMediaAuthToken;
        public bool IsDisposed { get; private set; }
        public event EventHandler<ConnectionStatus>? StatusChanged;
        public event EventHandler<string>? AuthenticationFailed;

        private int _connectCalls;
        public int ConnectCalls => Volatile.Read(ref _connectCalls);
        public CancellationToken LastConnectToken { get; private set; }

        public Task ConnectAsync(CancellationToken ct)
        {
            LastConnectToken = ct;
            Interlocked.Increment(ref _connectCalls);
            return Task.CompletedTask;
        }

        public void SimulateStatusChanged(ConnectionStatus status)
        {
            _client.SetConnected(status == ConnectionStatus.Connected);
            StatusChanged?.Invoke(this, status);
        }

        public void SimulateAuthFailed(string msg) =>
            AuthenticationFailed?.Invoke(this, msg);

        public void SimulateConnectionFailure(GatewayErrorKind kind) =>
            _client.SimulateConnectionFailure(kind);

        public void SimulateProtocolCompatibility(GatewayProtocolCompatibility compatibility) =>
            _client.SimulateProtocolCompatibility(compatibility);

        public void SimulateTransportConnected() =>
            _client.SimulateTransportConnected();

        public void SimulateHandshake() =>
            _client.SimulateHandshakeSucceeded();

        public void SimulateConnectChallenge() =>
            _client.SimulateConnectChallenge();

        public void SimulateV2SignatureFallback() =>
            _client.SimulateV2SignatureFallback();

        public void SimulateDeviceTokenReceived(string token, string role, string[]? scopes = null) =>
            _client.SimulateDeviceTokenReceived(token, role, scopes);

        public void Dispose() => IsDisposed = true;
    }

    private sealed class MockGatewayClient : OpenClawGatewayClient
    {
        private bool _isConnected = true;

        public MockGatewayClient(
            string url,
            string identityPath,
            string? assistantMediaAuthToken = null)
            : base(
                url,
                "mock-token",
                NullLogger.Instance,
                identityPath: identityPath,
                assistantMediaAuthToken: assistantMediaAuthToken) { }

        public string? AssistantMediaAuthToken
        {
            get
            {
                var fieldInfo = typeof(OpenClawGatewayClient).GetField(
                        "_assistantMediaAuthToken",
                        System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException(
                        "Assistant media auth token field was not found.");
                return fieldInfo.GetValue(this) as string;
            }
        }

        public override bool IsConnectedToGateway => _isConnected;

        public void SetConnected(bool connected) => _isConnected = connected;

        public void SimulateTransportConnected() =>
            RaiseTransportConnected();

        public void SimulateConnectChallenge()
        {
            using var document = JsonDocument.Parse(
                """
                {
                  "type": "event",
                  "event": "connect.challenge",
                  "payload": {
                    "nonce": "initial-handshake-proof",
                    "ts": 1785816000000
                  }
                }
                """);
            var method = typeof(OpenClawGatewayClient).GetMethod(
                "HandleConnectChallenge",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(method);
            method.Invoke(this, [document.RootElement.Clone()]);
        }

        public void SimulateConnectionFailure(GatewayErrorKind kind) =>
            RaiseConnectionFailure(kind);

        public void SimulateProtocolCompatibility(GatewayProtocolCompatibility compatibility)
        {
            var field = typeof(OpenClawGatewayClient).GetField(
                nameof(ProtocolCompatibilityChanged),
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Public);
            if (field?.GetValue(this) is EventHandler<GatewayProtocolCompatibility> handler)
                handler.Invoke(this, compatibility);
        }

        /// <summary>Simulate a successful hello-ok handshake for testing.</summary>
        public void SimulateHandshakeSucceeded()
        {
            // Fire the HandshakeSucceeded event to trigger the manager's handler
            OnHandshakeSucceeded();
        }

        public void SimulateV2SignatureFallback()
        {
            var field = typeof(OpenClawGatewayClient).GetField(
                nameof(V2SignatureFallback),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            if (field != null)
            {
                var handler = field.GetValue(this) as EventHandler;
                handler?.Invoke(this, EventArgs.Empty);
            }
        }

        // Protected invoker — OpenClawGatewayClient.HandshakeSucceeded is a public event.
        // We use reflection because the event doesn't have a virtual invoker.
        private void OnHandshakeSucceeded()
        {
            var field = typeof(OpenClawGatewayClient).GetField(
                nameof(HandshakeSucceeded),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            // Events compiled as backing fields in C# are named the same as the event.
            // In case the compiler generates a different name, fall back to raising through the base.
            if (field != null)
            {
                var handler = field.GetValue(this) as EventHandler;
                handler?.Invoke(this, EventArgs.Empty);
            }
        }

        public void SimulateDeviceTokenReceived(string token, string role, string[]? scopes = null)
        {
            var field = typeof(OpenClawGatewayClient).GetField(
                nameof(DeviceTokenReceived),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            if (field != null)
            {
                var handler = field.GetValue(this) as EventHandler<DeviceTokenReceivedEventArgs>;
                handler?.Invoke(this, new DeviceTokenReceivedEventArgs(token, scopes, role));
            }
        }
    }

    [Fact]
    public async Task HandshakeSucceeded_StampsLastConnectedOnGatewayRecord()
    {
        SetupGateway("gw-1", "wss://test");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await _manager.ConnectAsync("gw-1");

        // Simulate successful handshake
        var lifecycle = _factory.CreatedClients[0];
        lifecycle.SimulateHandshake();

        await WaitUntilAsync(() => _registry.GetById("gw-1")?.LastConnected is not null);

        var record = _registry.GetById("gw-1");
        Assert.NotNull(record?.LastConnected);
    }

    [Fact]
    public async Task HandshakeSucceeded_PreservesOtherRecordFields()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            SharedGatewayToken = "shared-tok",
            FriendlyName = "TestGW"
        });
        _registry.SetActive("gw-1");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await _manager.ConnectAsync("gw-1");

        var lifecycle = _factory.CreatedClients[0];
        lifecycle.SimulateHandshake();
        await WaitUntilAsync(() => _registry.GetById("gw-1")?.LastConnected is not null);

        var record = _registry.GetById("gw-1")!;
        Assert.True(record.LastConnected.HasValue);
        Assert.Equal("shared-tok", record.SharedGatewayToken);
        Assert.Equal("TestGW", record.FriendlyName);
    }

    // ─── DeviceTokenReceived / bootstrap handoff tests ───

    [Fact]
    public async Task DeviceTokenReceived_ClearsBootstrapOnlyAfterOperatorAndNodeTokensAreDurable()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            BootstrapToken = "bs-secret"
        });
        _registry.SetActive("gw-1");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await _manager.ConnectAsync("gw-1");
        var lifecycle = _factory.CreatedClients[0];

        var identityDir = _registry.GetIdentityDirectory("gw-1");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("node", "node-device-token");

        lifecycle.SimulateDeviceTokenReceived("node-device-token", "node");

        var updated = _registry.GetById("gw-1");
        Assert.Equal("bs-secret", updated?.BootstrapToken);

        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "op-device-token", ["operator.read"]);

        lifecycle.SimulateDeviceTokenReceived("op-device-token", "operator", ["operator.read"]);

        updated = _registry.GetById("gw-1");
        Assert.Null(updated?.BootstrapToken);
    }

    [Fact]
    public async Task DeviceTokenReceived_OperatorRole_PreservesBootstrapTokenUntilNodeTokenIsDurable()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            BootstrapToken = "bs-secret"
        });
        _registry.SetActive("gw-1");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await _manager.ConnectAsync("gw-1");
        var lifecycle = _factory.CreatedClients[0];

        var identityDir = _registry.GetIdentityDirectory("gw-1");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "op-device-token", ["operator.read"]);

        lifecycle.SimulateDeviceTokenReceived("op-device-token", "operator");

        var record = _registry.GetById("gw-1");
        Assert.Equal("bs-secret", record?.BootstrapToken);
    }

    [Fact]
    public async Task DeviceTokenReceived_OperatorRole_AfterBootstrapConnect_ReconnectsUsingV2Signature()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            BootstrapToken = "bs-secret"
        });
        _registry.SetActive("gw-1");
        _resolver.OperatorCredential = new GatewayCredential("bs-secret", true, CredentialResolver.SourceBootstrapToken);

        await _manager.ConnectAsync("gw-1");
        var lifecycle = _factory.CreatedClients[0];

        var identityDir = _registry.GetIdentityDirectory("gw-1");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "op-device-token", ["operator.read"]);

        lifecycle.SimulateDeviceTokenReceived("op-device-token", "operator", ["operator.read"]);

        await WaitUntilAsync(() => _factory.CreatedClients.Count >= 2);
        Assert.True(_factory.CreatedClients[1].DataClient.UseV2Signature);
    }

    [Fact]
    public async Task NodeDeviceTokenReceived_ClearsBootstrapWhenNodeTokenBecomesDurableAfterOperatorToken()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            BootstrapToken = "bs-secret"
        });
        _registry.SetActive("gw-1");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");
        var node = new ScriptedNodeConnector();
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            nodeConnector: node);

        await manager.ConnectAsync("gw-1");
        var lifecycle = _factory.CreatedClients[0];
        var identityDir = _registry.GetIdentityDirectory("gw-1");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "op-device-token", ["operator.read"]);

        lifecycle.SimulateDeviceTokenReceived("op-device-token", "operator", ["operator.read"]);
        Assert.Equal("bs-secret", _registry.GetById("gw-1")?.BootstrapToken);

        identity.Initialize();
        identity.StoreDeviceTokenForRole("node", "node-device-token");
        node.SimulateDeviceTokenReceived("node-device-token");

        await WaitUntilAsync(() => _registry.GetById("gw-1")?.BootstrapToken == null);
    }

    [Fact]
    public async Task DeviceTokenReceived_BootstrapClearSaveFailure_RemainsRetryable()
    {
        var dataDir = Path.Combine(_tempDir, "bootstrap-clear-retry");
        var fs = new FailOnceWriteFileSystem();
        var registry = new GatewayRegistry(dataDir, fs);
        registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test",
            BootstrapToken = "bs-secret"
        });
        registry.SetActive("gw-1");

        var identityDir = registry.GetIdentityDirectory("gw-1");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "op-device-token", ["operator.read"]);
        identity.StoreDeviceTokenForRole("node", "node-device-token");

        var resolver = new MockCredentialResolver
        {
            OperatorCredential = new GatewayCredential("tok", false, "test")
        };
        var factory = new MockClientFactory();
        using var manager = new GatewayConnectionManager(
            resolver,
            factory,
            registry,
            NullLogger.Instance);

        await manager.ConnectAsync("gw-1");
        var lifecycle = factory.CreatedClients[0];

        lifecycle.SimulateDeviceTokenReceived("op-device-token", "operator", ["operator.read"]);
        await WaitUntilAsync(() => fs.WriteAttempts >= 1);

        Assert.Equal("bs-secret", registry.GetById("gw-1")?.BootstrapToken);

        lifecycle.SimulateDeviceTokenReceived("op-device-token", "operator", ["operator.read"]);
        await WaitUntilAsync(() => registry.GetById("gw-1")?.BootstrapToken == null);

        Assert.Equal(2, fs.WriteAttempts);
    }

    [Fact]
    public async Task DeviceTokenReceived_NodeRole_WhenBootstrapAlreadyNull_Succeeds()
    {
        _registry.AddOrUpdate(new GatewayRecord { Id = "gw-1", Url = "wss://test" });
        _registry.SetActive("gw-1");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await _manager.ConnectAsync("gw-1");
        var lifecycle = _factory.CreatedClients[0];

        // Should not throw even when bootstrap is already null
        lifecycle.SimulateDeviceTokenReceived("node-device-token", "node");

        var record = _registry.GetById("gw-1");
        Assert.Null(record?.BootstrapToken);
    }

    [Fact]
    public async Task DeviceTokenReceived_WithIdentityStore_PersistsToken()
    {
        var capturedTokens = new List<(string path, string token, string role)>();
        var store = new CaptureIdentityStore(capturedTokens);
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            identityStore: store);

        _registry.AddOrUpdate(new GatewayRecord { Id = "gw-1", Url = "wss://test" });
        _registry.SetActive("gw-1");
        _resolver.OperatorCredential = new GatewayCredential("tok", false, "test");

        await manager.ConnectAsync("gw-1");
        var lifecycle = _factory.CreatedClients[0];
        lifecycle.SimulateDeviceTokenReceived("op-device-token", "operator");

        Assert.Single(capturedTokens, t => t.token == "op-device-token" && t.role == "operator");
    }

    private sealed class CaptureIdentityStore : IDeviceIdentityStore
    {
        private readonly List<(string path, string token, string role)> _captured;
        public CaptureIdentityStore(List<(string, string, string)> captured) => _captured = captured;
        public void StoreToken(string identityPath, string token, string[]? scopes, string role) =>
            _captured.Add((identityPath, token, role));
    }

    private sealed class CountingNodeConnector : INodeConnector, INodeConnectorReconnectPolicy
    {
        public int ConnectCount { get; private set; }
        public string? LastGatewayUrl { get; private set; }
        public bool LastUseV2Signature { get; private set; }
        public bool IsConnected => ConnectCount > 0;
        public PairingStatus PairingStatus { get; private set; } = PairingStatus.Unknown;
        public string? NodeDeviceId => "test-node";
        public NodeConnectionMode Mode => IsConnected ? NodeConnectionMode.Gateway : NodeConnectionMode.Disabled;
        public Func<CancellationToken, Task<ReconnectAuthorizationResult>>?
            HandshakeAuthorizationAsync { get; set; }
        public Func<CancellationToken, Task<ReconnectAuthorizationResult>>?
            ReconnectAuthorizationAsync { get; set; }

#pragma warning disable CS0067 // Events required by interface but not fired in tests
        public event EventHandler<ConnectionStatus>? StatusChanged;
        public event EventHandler<PairingStatusEventArgs>? PairingStatusChanged;
        public event EventHandler<DeviceTokenReceivedEventArgs>? DeviceTokenReceived;
        public event EventHandler<NodeClientCreatedEventArgs>? ClientCreated;
#pragma warning restore CS0067

        public Task ConnectAsync(string gatewayUrl, GatewayCredential credential, string identityPath, bool useV2Signature = false)
        {
            ConnectCount++;
            LastGatewayUrl = gatewayUrl;
            LastUseV2Signature = useV2Signature;
            PairingStatus = PairingStatus.Paired;
            return Task.CompletedTask;
        }

        public Task ConnectAsync(
            string gatewayUrl,
            GatewayCredential credential,
            string identityPath,
            bool useV2Signature,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ConnectAsync(gatewayUrl, credential, identityPath, useV2Signature);
        }

        public Task DisconnectAsync() => Task.CompletedTask;

        public void Dispose() { }
    }

    private sealed class ThrowingIdentityNodeConnector(string identityDirectory) : INodeConnector
    {
        public bool IsConnected => false;
        public PairingStatus PairingStatus => PairingStatus.Unknown;
        public string? NodeDeviceId => null;
        public NodeConnectionMode Mode => NodeConnectionMode.Disabled;

#pragma warning disable CS0067 // Events required by interface but not fired in tests
        public event EventHandler<ConnectionStatus>? StatusChanged;
        public event EventHandler<PairingStatusEventArgs>? PairingStatusChanged;
        public event EventHandler<DeviceTokenReceivedEventArgs>? DeviceTokenReceived;
        public event EventHandler<NodeClientCreatedEventArgs>? ClientCreated;
#pragma warning restore CS0067

        public Task ConnectAsync(
            string gatewayUrl,
            GatewayCredential credential,
            string identityPath,
            bool useV2Signature = false) =>
            throw CreateFailure();

        public Task ConnectAsync(
            string gatewayUrl,
            GatewayCredential credential,
            string identityPath,
            bool useV2Signature,
            CancellationToken cancellationToken) =>
            throw CreateFailure();

        public Task DisconnectAsync() => Task.CompletedTask;

        public void Dispose()
        {
        }

        private DeviceIdentityLoadException CreateFailure() =>
            new(
                Path.Combine(identityDirectory, "device-key-ed25519.json"),
                new JsonException("simulated corrupt node identity"));
    }

    private sealed class SupersedingNodeConnector : INodeConnector
    {
        private int _connectCount;

        public TaskCompletionSource<bool> FirstConnectStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> FirstConnectCancelled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ConnectCount => Volatile.Read(ref _connectCount);
        public bool IsConnected => ConnectCount > 1;
        public PairingStatus PairingStatus => IsConnected ? PairingStatus.Paired : PairingStatus.Pending;
        public string? NodeDeviceId => "superseding-node";
        public NodeConnectionMode Mode => NodeConnectionMode.Gateway;

#pragma warning disable CS0067 // Events required by interface but not fired in tests
        public event EventHandler<ConnectionStatus>? StatusChanged;
        public event EventHandler<PairingStatusEventArgs>? PairingStatusChanged;
        public event EventHandler<DeviceTokenReceivedEventArgs>? DeviceTokenReceived;
        public event EventHandler<NodeClientCreatedEventArgs>? ClientCreated;
#pragma warning restore CS0067

        public async Task ConnectAsync(
            string gatewayUrl,
            GatewayCredential credential,
            string identityPath,
            bool useV2Signature,
            CancellationToken cancellationToken)
        {
            var connectNumber = Interlocked.Increment(ref _connectCount);
            if (connectNumber == 1)
            {
                FirstConnectStarted.SetResult(true);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    FirstConnectCancelled.SetResult(true);
                    throw new InvalidOperationException("retired node connect failed");
                }
            }
        }

        public Task ConnectAsync(
            string gatewayUrl,
            GatewayCredential credential,
            string identityPath,
            bool useV2Signature = false) =>
            ConnectAsync(gatewayUrl, credential, identityPath, useV2Signature, CancellationToken.None);

        public Task DisconnectAsync() => Task.CompletedTask;

        public void Dispose() { }
    }

    private sealed class BlockingNodeDisconnectConnector : INodeConnector
    {
        public TaskCompletionSource<bool> DisconnectStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> AllowDisconnect { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool BlockDisconnects { get; set; }
        public bool IsConnected => true;
        public PairingStatus PairingStatus => PairingStatus.Paired;
        public string? NodeDeviceId => "blocking-node";
        public NodeConnectionMode Mode => NodeConnectionMode.Gateway;

#pragma warning disable CS0067 // Events required by interface but not fired in tests
        public event EventHandler<ConnectionStatus>? StatusChanged;
        public event EventHandler<PairingStatusEventArgs>? PairingStatusChanged;
        public event EventHandler<DeviceTokenReceivedEventArgs>? DeviceTokenReceived;
        public event EventHandler<NodeClientCreatedEventArgs>? ClientCreated;
#pragma warning restore CS0067

        public Task ConnectAsync(string gatewayUrl, GatewayCredential credential, string identityPath, bool useV2Signature = false)
            => Task.CompletedTask;

        public Task ConnectAsync(
            string gatewayUrl,
            GatewayCredential credential,
            string identityPath,
            bool useV2Signature,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ConnectAsync(gatewayUrl, credential, identityPath, useV2Signature);
        }

        public async Task DisconnectAsync()
        {
            if (!BlockDisconnects)
            {
                return;
            }

            DisconnectStarted.TrySetResult(true);
            await AllowDisconnect.Task;
        }

        public void Dispose() { }
    }

    private sealed class ThrowingNodeDisconnectConnector : INodeConnector
    {
        public bool IsConnected => true;
        public PairingStatus PairingStatus => PairingStatus.Paired;
        public string? NodeDeviceId => "throwing-disconnect-node";
        public NodeConnectionMode Mode => NodeConnectionMode.Gateway;

#pragma warning disable CS0067 // Events required by interface but not fired in tests
        public event EventHandler<ConnectionStatus>? StatusChanged;
        public event EventHandler<PairingStatusEventArgs>? PairingStatusChanged;
        public event EventHandler<DeviceTokenReceivedEventArgs>? DeviceTokenReceived;
        public event EventHandler<NodeClientCreatedEventArgs>? ClientCreated;
#pragma warning restore CS0067

        public Task ConnectAsync(string gatewayUrl, GatewayCredential credential, string identityPath, bool useV2Signature = false)
            => Task.CompletedTask;

        public Task ConnectAsync(
            string gatewayUrl,
            GatewayCredential credential,
            string identityPath,
            bool useV2Signature,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ConnectAsync(gatewayUrl, credential, identityPath, useV2Signature);
        }

        public Task DisconnectAsync() => throw new InvalidOperationException("disconnect failed");

        public void Dispose() { }
    }

    private sealed class CountingTunnelManager : ISshTunnelManager
    {
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public SshTunnelConfig? LastConfig { get; private set; }
        public SshTunnelConfig? FailForConfig { get; set; }
        public bool FailStart { get; set; }
        public List<SshTunnelConfig> StartedConfigs { get; } = [];
        public bool IsActive { get; private set; }
        public long OwnershipGeneration { get; set; }
        public bool IsDisposed { get; private set; }
        public SshTunnelConfig? ActiveConfig => IsActive ? LastConfig : null;
        public string? LocalTunnelUrl { get; private set; }
        public bool RestartPending { get; set; }
        public bool OwnedListenerReady { get; set; } = true;
        public bool BecomeReadyOnStart { get; set; }
        public Func<CancellationToken, Task<bool>>? OwnedListenerCheckAsync { get; set; }
        public Func<CancellationToken, Task<bool>>? StopIfOwnedAsyncOverride { get; set; }
        public int OwnedListenerCheckCount { get; private set; }

        public bool IsRestartPending(SshTunnelExit tunnelExit) => RestartPending;
        public async Task<bool> IsOwnedListenerReadyAsync(
            SshTunnelConfig config,
            int destinationPort,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            OwnedListenerCheckCount++;
            var ready = OwnedListenerCheckAsync is null
                ? OwnedListenerReady
                : await OwnedListenerCheckAsync(ct);
            return ready &&
                IsActive &&
                ActiveConfig == Normalize(config) &&
                IsConfiguredForward(config, destinationPort);
        }

        public Task<string> StartAsync(SshTunnelConfig config, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            StartCount++;
            OwnershipGeneration++;
            var normalizedConfig = config with
            {
                User = config.User.Trim(),
                Host = config.Host.Trim(),
            };
            StartedConfigs.Add(config);
            if (FailStart || config == FailForConfig)
            {
                IsActive = false;
                LastConfig = null;
                LocalTunnelUrl = null;
                throw new InvalidOperationException("tunnel failed");
            }
            IsActive = true;
            LastConfig = normalizedConfig;
            LocalTunnelUrl = $"ws://localhost:{config.LocalPort}";
            if (BecomeReadyOnStart)
                OwnedListenerReady = true;
            return Task.FromResult(LocalTunnelUrl);
        }

        public async Task<SshTunnelStartResult> StartOwnedAsync(
            SshTunnelConfig config,
            CancellationToken ct)
        {
            var url = await StartAsync(config, ct);
            return new SshTunnelStartResult(url, Normalize(config), OwnershipGeneration);
        }

        public void SimulateExit()
        {
            IsActive = false;
            LocalTunnelUrl = null;
        }

        private static SshTunnelConfig Normalize(SshTunnelConfig config) =>
            config with
            {
                User = config.User.Trim(),
                Host = config.Host.Trim(),
            };

        public Task StopAsync()
        {
            StopCount++;
            OwnershipGeneration++;
            IsActive = false;
            LocalTunnelUrl = null;
            return Task.CompletedTask;
        }

        public Task<bool> StopIfOwnedAsync(
            SshTunnelConfig config,
            long ownershipGeneration,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (StopIfOwnedAsyncOverride is not null)
                return StopIfOwnedAsyncOverride(ct);
            if (!IsActive ||
                ActiveConfig != Normalize(config) ||
                OwnershipGeneration != ownershipGeneration)
            {
                return Task.FromResult(false);
            }

            StopCount++;
            OwnershipGeneration++;
            IsActive = false;
            LocalTunnelUrl = null;
            return Task.FromResult(true);
        }

        public void Dispose() => IsDisposed = true;
    }

    private sealed class BlockingTunnelManager : ISshTunnelManager
    {
        private SshTunnelConfig? _activeConfig;
        private long _ownershipGeneration;

        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> AllowStart { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsActive => _activeConfig is not null;
        public long OwnershipGeneration => _ownershipGeneration;
        public SshTunnelConfig? ActiveConfig => _activeConfig;
        public string? LocalTunnelUrl => _activeConfig is null ? null : $"ws://localhost:{_activeConfig.LocalPort}";
        public bool RestartPending { get; set; }

        public bool IsRestartPending(SshTunnelExit tunnelExit) => RestartPending;
        public Task<bool> IsOwnedListenerReadyAsync(
            SshTunnelConfig config,
            int destinationPort,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(
                IsActive &&
                ActiveConfig == config &&
                IsConfiguredForward(config, destinationPort));
        }

        public async Task<string> StartAsync(SshTunnelConfig config, CancellationToken ct)
        {
            Started.SetResult(true);
            await AllowStart.Task.WaitAsync(ct);
            _activeConfig = config;
            _ownershipGeneration++;
            return $"ws://localhost:{config.LocalPort}";
        }

        public async Task<SshTunnelStartResult> StartOwnedAsync(
            SshTunnelConfig config,
            CancellationToken ct)
        {
            var url = await StartAsync(config, ct);
            return new SshTunnelStartResult(url, config, OwnershipGeneration);
        }

        public Task StopAsync()
        {
            _activeConfig = null;
            return Task.CompletedTask;
        }

        public Task<bool> StopIfOwnedAsync(
            SshTunnelConfig config,
            long ownershipGeneration,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_activeConfig != config ||
                _ownershipGeneration != ownershipGeneration)
            {
                return Task.FromResult(false);
            }

            _activeConfig = null;
            _ownershipGeneration++;
            return Task.FromResult(true);
        }

        public void Dispose() { }
    }

    private sealed class FailingTunnelManager : ISshTunnelManager
    {
        public bool IsActive => false;
        public long OwnershipGeneration => 0;
        public SshTunnelConfig? ActiveConfig => null;
        public string? LocalTunnelUrl => null;

        public bool IsRestartPending(SshTunnelExit tunnelExit) => false;
        public Task<bool> IsOwnedListenerReadyAsync(
            SshTunnelConfig config,
            int destinationPort,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(false);
        }

        public Task<string> StartAsync(SshTunnelConfig config, CancellationToken ct) =>
            throw new InvalidOperationException("tunnel failed");

        public Task<SshTunnelStartResult> StartOwnedAsync(
            SshTunnelConfig config,
            CancellationToken ct) =>
            throw new InvalidOperationException("tunnel failed");

        public Task StopAsync() => Task.CompletedTask;

        public Task<bool> StopIfOwnedAsync(
            SshTunnelConfig config,
            long ownershipGeneration,
            CancellationToken ct) => Task.FromResult(false);

        public void Dispose() { }
    }

    private static bool IsConfiguredForward(SshTunnelConfig config, int destinationPort) =>
        destinationPort == config.LocalPort ||
        (config.IncludeBrowserProxyForward && destinationPort == config.LocalPort + 2);

    /// <summary>
    /// Test connector that fires StatusChanged / PairingStatusChanged events synchronously
    /// so tests can drive the manager's state machine through realistic transitions.
    /// </summary>
    private sealed class ScriptedNodeConnector : INodeConnector, INodeConnectorTelemetryEvents
    {
        public int ConnectCount { get; private set; }
        public string? LastGatewayUrl { get; private set; }
        public GatewayCredential? LastCredential { get; private set; }
        public bool IsConnected { get; private set; }
        public PairingStatus PairingStatus { get; private set; } = PairingStatus.Unknown;
        public string? NodeDeviceId => "scripted-node";
        public NodeConnectionMode Mode => IsConnected ? NodeConnectionMode.Gateway : NodeConnectionMode.Disabled;

        /// <summary>
        /// Optional callback fired during ConnectAsync. Receives this connector and the
        /// gateway URL — use SimulateStatus / SimulatePairing to walk the state machine.
        /// </summary>
        public Action<ScriptedNodeConnector, string>? ConnectAction { get; set; }
        public Func<ScriptedNodeConnector, string, CancellationToken, Task>? ConnectAsyncAction { get; set; }
        public Action<ScriptedNodeConnector>? DisconnectAction { get; set; }
        public Exception? DisconnectException { get; set; }

        public event EventHandler<ConnectionStatus>? StatusChanged;
        public event EventHandler<PairingStatusEventArgs>? PairingStatusChanged;
        public event EventHandler<DeviceTokenReceivedEventArgs>? DeviceTokenReceived;
        public event EventHandler? TransportConnected;
        public event EventHandler<GatewayErrorKind>? ConnectionFailure;
        public event EventHandler<GatewayProtocolCompatibility>? ProtocolCompatibilityChanged;
#pragma warning disable CS0067 // ClientCreated unused in current tests
        public event EventHandler<NodeClientCreatedEventArgs>? ClientCreated;
#pragma warning restore CS0067

        public Task ConnectAsync(
            string gatewayUrl,
            GatewayCredential credential,
            string identityPath,
            bool useV2Signature = false) =>
            ConnectAsync(
                gatewayUrl,
                credential,
                identityPath,
                useV2Signature,
                CancellationToken.None);

        public async Task ConnectAsync(
            string gatewayUrl,
            GatewayCredential credential,
            string identityPath,
            bool useV2Signature,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConnectCount++;
            LastGatewayUrl = gatewayUrl;
            LastCredential = credential;
            if (ConnectAsyncAction != null)
            {
                await ConnectAsyncAction(this, gatewayUrl, cancellationToken);
                return;
            }

            ConnectAction?.Invoke(this, gatewayUrl);
        }

        public Task DisconnectAsync()
        {
            DisconnectAction?.Invoke(this);
            if (DisconnectException != null)
                throw DisconnectException;
            IsConnected = false;
            PairingStatus = PairingStatus.Unknown;
            return Task.CompletedTask;
        }

        public void SimulateStatus(ConnectionStatus status)
        {
            IsConnected = status == ConnectionStatus.Connected;
            StatusChanged?.Invoke(this, status);
        }

        public void SimulatePairing(PairingStatus status, string? requestId = null)
        {
            PairingStatus = status;
            PairingStatusChanged?.Invoke(this, new PairingStatusEventArgs(status, deviceId: "scripted-node", requestId: requestId));
        }

        public void SimulateTransportConnected() =>
            TransportConnected?.Invoke(this, EventArgs.Empty);

        public void SimulateConnectionFailure(GatewayErrorKind errorKind) =>
            ConnectionFailure?.Invoke(this, errorKind);

        public void SimulateProtocolCompatibility(GatewayProtocolCompatibility compatibility) =>
            ProtocolCompatibilityChanged?.Invoke(this, compatibility);

        public void SimulateDeviceTokenReceived(string token, string role = "node", string[]? scopes = null) =>
            DeviceTokenReceived?.Invoke(this, new DeviceTokenReceivedEventArgs(token, scopes, role));

        public void Dispose() { }
    }
}
