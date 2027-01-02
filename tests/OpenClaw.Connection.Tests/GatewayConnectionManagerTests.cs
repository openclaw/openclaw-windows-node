using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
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
        // The receipt retry advances immediately; only the real socket reconnect takes wall time.
        using var manager = new GatewayConnectionManager(
            _resolver, new GatewayClientFactory(), _registry, NullLogger.Instance,
            reconnectDelay: _ => Task.CompletedTask);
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
        await server.WaitForCompletedRequestAsync("update.runs.get", occurrence: 2)
            .WaitAsync(StepTimeout);

        Assert.Equal(2, Volatile.Read(ref handshakes));
        var receiptOutcomes = server.Requests
            .Where(request => request.Method == "update.runs.get")
            .Select(request => request.Outcome)
            .ToArray();
        Assert.True(receiptOutcomes.Length == 2,
            $"Expected exactly two update.runs.get requests (error:UNAVAILABLE, then ok) but saw {receiptOutcomes.Length}: " +
            $"[{string.Join(", ", receiptOutcomes)}]. A third request means the manager retried after the receipt was confirmed.");
        Assert.Equal(new[] { "error:UNAVAILABLE", "ok" }, receiptOutcomes);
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

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task NativeGateway_AuthFailureDuringMaintenanceKeepsDeviceTokenAndShowsRecovery(
        int healthyAuthInspections)
    {
        SetupNativeGateway();
        _registry.AddOrUpdate(_registry.GetById("native")! with { SharedGatewayToken = "fallback" });
        var identityDir = _registry.GetIdentityDirectory("native");
        var identity = new DeviceIdentity(identityDir, NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "operator-token");
        identity.StoreDeviceTokenForRole("node", "node-token");
        NativeGatewayMaintenanceException? maintenanceError = null;
        var runtime = new FakeNativeGatewayRuntime
        {
            BeforeInspect = () =>
            {
                if (maintenanceError is not null && healthyAuthInspections-- <= 0)
                    throw maintenanceError;
            },
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        var maintenance = new NativeGatewayMaintenanceNotice(
            "older", [new NativeGatewayMaintenanceStore("state", 1, 2)], "repair");
        var capabilities = new NativeGatewayRecoveryCapabilities(1, true, "1.0");
        maintenanceError = new NativeGatewayMaintenanceException(maintenance, capabilities);
        var inspectGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.InspectGate = inspectGate.Task;

        // The client raises AuthenticationFailed and then Status=Error back-to-back, while the package
        // inspection is still running. The queued status handler must not replace the recovery result.
        var afterStatusError = new TaskCompletionSource<GatewayConnectionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.StateChanged += (_, snapshot) =>
        {
            if (manager.Diagnostics.GetAll().Any(item => item.Message == "WebSocket error"))
                afterStatusError.TrySetResult(snapshot);
        };
        var lifecycle = _factory.CreatedClients[0];
        lifecycle.SimulateConnectionFailure(GatewayErrorKind.DeviceTokenMismatch);
        lifecycle.SimulateAuthFailed("unauthorized: device token mismatch");
        lifecycle.SimulateStatusChanged(ConnectionStatus.Error);
        inspectGate.SetResult();

        var failure = await afterStatusError.Task.WaitAsync(StepTimeout);
        Assert.Equal(RoleConnectionState.Error, failure.OperatorState);
        Assert.Equal(GatewayErrorKind.Network, failure.OperatorErrorKind);
        Assert.Equal(maintenanceError.Message, failure.OperatorError);
        Assert.Same(maintenance, failure.GatewayMaintenance);
        Assert.Same(capabilities, failure.GatewayRecoveryCapabilities);
        Assert.Single(_factory.CreatedClients);
        Assert.Equal("operator-token", DeviceIdentity.TryReadStoredDeviceTokenForRole(identityDir, "operator"));
        Assert.Equal("node-token", DeviceIdentity.TryReadStoredDeviceTokenForRole(identityDir, "node"));
        maintenanceError = null;
        await manager.DisconnectAsync().WaitAsync(StepTimeout);
    }

    [Fact]
    public async Task NativeMaintenance_PassiveCheckReadsOnlyTheCurrentPackagesRecords()
    {
        SetupNativeGateway();
        const string family = "OpenClaw.Gateway_123456789abcd";
        _registry.AddOrUpdate(_registry.GetById("native")! with
        {
            NativePackageFamilyName = family,
            NativeRuntimeContract = NativeGatewayPackageClient.IsolatedContract
        });
        string aliases = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", family);
        var package = new NativeGatewayPackage(family, "1.0", Path.Combine(aliases, "openclaw.exe"), Path.Combine(aliases, "clawctl.exe"));
        var calls = new List<string>();
        var client = new NativeGatewayPackageClient((_, args, _) =>
        {
            string command = string.Join(" ", args);
            calls.Add(command);
            return Task.FromResult(command switch
            {
                "gateway-service status --json" => new NativeGatewayCommandResult(1,
                    """{"ok":false,"schemaVersion":1,"command":"gateway-service status","integration":{"kind":"isolated-session","version":1,"gatewayRecovery":{"version":1,"repairOperations":false,"passiveStatus":true,"artifactPreparation":true}},"gateway":{"state":"stopped","maintenance":{"version":1,"direction":"older","action":"diagnostics","stores":[{"kind":"agent","foundVersion":1,"supportedVersion":2},{"kind":"agent","foundVersion":1,"supportedVersion":2}]}}}"""),
                "status --passive --json" => new NativeGatewayCommandResult(0,
                    """{"ok":true,"schemaVersion":1,"command":"status","integration":{"kind":"isolated-session","version":1,"gatewayRecovery":{"version":1,"repairOperations":false,"passiveStatus":true,"artifactPreparation":true}},"host":{"version":1,"sessionState":"recorded","gatewayState":"not-recorded","observation":"cannot-inspect","reason":"records-only"}}"""),
                _ => throw new InvalidOperationException("Unexpected package command: " + command)
            });
        });
        await using var runtime = new IsolatedGatewayRuntime(new CallbackNativePackageResolver(() => package), client,
            () => new WindowsTcpListenerSnapshotResult([], true, true), () => new Dictionary<int, ulong>(), _ => false);
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        Assert.Equal("diagnostics", manager.CurrentSnapshot.GatewayMaintenance?.Action);
        Assert.Null(await manager.GetNativeGatewayRecoveryStatusAsync("another-gateway"));
        var read = await manager.GetNativeGatewayRecoveryStatusAsync("native");
        Assert.Equal(NativeGatewayHostRecord.NotRecorded, read?.Record);
        Assert.Equal(["gateway-service status --json", "status --passive --json"], calls);
        Assert.Empty(_factory.CreatedClients);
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

    // #2452: at sign-in the package startup task may still be starting the Gateway. Startup hands the
    // client to its reconnect loop, which proves ownership before the first dial and every later one.
    [Fact]
    public async Task NativeGateway_StartupWhileGatewayIsStartingConnectsWhenItFinishes()
    {
        SetupNativeGateway();
        var ensureCalls = 0;
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
            Kind = GatewayEndpointProvenanceKind.NoListener,
            BeforeEnsure = () => ensureCalls++,
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);

        await manager.ConnectAtStartupAsync(null);

        var client = Assert.Single(_factory.CreatedClients);
        await WaitUntilAsync(() => client.AuthorizedConnectCalls == 1);
        Assert.Equal(0, client.DialFirstCalls);
        // The denied endpoint is not preflighted again for the HTTP credential under the lock.
        Assert.Equal(1, ensureCalls);
        var authorizeHandshake = Assert.IsType<Func<CancellationToken, Task<ReconnectAuthorizationResult>>>(
            client.DataClient.HandshakeAuthorizationAsync);
        var authorizeReconnect = Assert.IsType<Func<CancellationToken, Task<ReconnectAuthorizationResult>>>(
            client.DataClient.ReconnectAuthorizationAsync);
        var stillStarting = await authorizeReconnect(CancellationToken.None);
        Assert.False(stillStarting.Allowed);
        Assert.True(stillStarting.Retryable);
        Assert.False((await authorizeHandshake(CancellationToken.None)).Allowed);

        runtime.StartException = null;
        runtime.Kind = GatewayEndpointProvenanceKind.ExpectedManagedGateway;
        Assert.True((await authorizeReconnect(CancellationToken.None)).Allowed);
        Assert.True((await authorizeHandshake(CancellationToken.None)).Allowed);
        client.SimulateTransportConnected();
        client.SimulateHandshake();

        await WaitUntilAsync(() => manager.CurrentSnapshot.OperatorState == RoleConnectionState.Connected);
        Assert.Single(_factory.CreatedClients);
    }

    // Only unattended startup defers a temporary denial. A terminal denial, and any command that
    // reports its own result (direct/setup connect, rollback, reconnect), still stop before a client exists.
    [Theory]
    [InlineData(false, "startup")]
    [InlineData(true, "connect")]
    [InlineData(true, "reconnect")]
    public async Task NativeGateway_DenialWithoutDeferralCreatesNoClient(bool retryable, string command)
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = retryable
                ? new NativeGatewayContractException("starting", awaitingExternalLifecycle: true)
                : new NativeGatewayContractException("not running"),
            Kind = GatewayEndpointProvenanceKind.NoListener,
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);

        if (command == "startup")
            await manager.ConnectAtStartupAsync(null);
        else if (command == "connect")
            await manager.ConnectAsync();
        else
            await manager.ReconnectAsync();

        Assert.Empty(_factory.CreatedClients);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.OperatorState);
        Assert.Equal(retryable ? "starting" : "not running", manager.CurrentSnapshot.OperatorError);
    }

    [Fact]
    public async Task NativeGateway_DisconnectWhileStartupIsDeferredNeverDials()
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime
        {
            StartException = new NativeGatewayContractException("starting", awaitingExternalLifecycle: true),
            Kind = GatewayEndpointProvenanceKind.NoListener,
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAtStartupAsync(null);
        var client = Assert.Single(_factory.CreatedClients);
        await WaitUntilAsync(() => client.AuthorizedConnectCalls == 1);
        var authorizeReconnect = client.DataClient.ReconnectAuthorizationAsync!;

        await manager.DisconnectAsync();
        runtime.StartException = null;
        runtime.Kind = GatewayEndpointProvenanceKind.ExpectedManagedGateway;

        Assert.True(client.IsDisposed);
        Assert.False((await authorizeReconnect(CancellationToken.None)).Allowed);
        Assert.Equal(0, client.DialFirstCalls);
        Assert.Single(_factory.CreatedClients);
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
    public async Task NativeGateway_ReconnectMaintenanceDenialKeepsRecoveryGuidance()
    {
        SetupNativeGateway();
        NativeGatewayMaintenanceException? maintenanceError = null;
        var runtime = new FakeNativeGatewayRuntime
        {
            BeforeEnsure = () =>
            {
                if (maintenanceError is not null)
                    throw maintenanceError;
            },
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        var client = Assert.Single(_factory.CreatedClients).DataClient;
        var maintenance = new NativeGatewayMaintenanceNotice(
            "older", [new NativeGatewayMaintenanceStore("state", 1, 2)], "repair");
        var capabilities = new NativeGatewayRecoveryCapabilities(1, true, "1.0");
        maintenanceError = new NativeGatewayMaintenanceException(maintenance, capabilities);

        var authorization = await client.ReconnectAuthorizationAsync!(CancellationToken.None);

        Assert.False(authorization.Allowed);
        Assert.False(authorization.Retryable);
        Assert.Equal(RoleConnectionState.Error, manager.CurrentSnapshot.OperatorState);
        Assert.Same(maintenance, manager.CurrentSnapshot.GatewayMaintenance);
        Assert.Same(capabilities, manager.CurrentSnapshot.GatewayRecoveryCapabilities);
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

    [Theory]
    [InlineData("none")]
    [InlineData("disconnect")]
    [InlineData("cancel")]
    [InlineData("registry-edit")]
    [InlineData("selection")]
    [InlineData("tailscale-toggle")]
    [InlineData("legacy-distro")]
    [InlineData("legacy-same-distro")]
    public async Task HandshakeAuthorization_DeniesWhenSupersededDuringHttpCredentialCheck(string interruption)
    {
        // The legacy rows store no distro; their managed distro comes from the "Local (<distro>)" name.
        bool legacy = interruption is "legacy-distro" or "legacy-same-distro";
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-local",
            Url = "ws://localhost:18789",
            IsLocal = true,
            FriendlyName = legacy ? "Local (OpenClawGateway)" : null,
            SetupManagedDistroName = legacy ? null : "OpenClawGateway",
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
        int probes = 0;
        int blockAt = int.MaxValue;
        var httpEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHttp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var manager = new GatewayConnectionManager(
            _resolver,
            _factory,
            _registry,
            NullLogger.Instance,
            endpointProvenanceProbe: async (_, cancellationToken) =>
            {
                if (Interlocked.Increment(ref probes) == blockAt)
                {
                    httpEntered.TrySetResult();
                    await releaseHttp.Task.WaitAsync(cancellationToken);
                }
                return provenance;
            });

        await manager.ConnectAsync("gw-local");
        var client = Assert.Single(_factory.CreatedClients);
        Assert.Equal("shared-http-token", client.AssistantMediaAuthToken);

        // The operator check is the first probe; the HTTP credential check is the second.
        probes = 0;
        blockAt = 2;
        using var handshakeCts = new CancellationTokenSource();
        var handshake = client.DataClient.HandshakeAuthorizationAsync!(handshakeCts.Token);
        await httpEntered.Task.WaitAsync(StepTimeout);
        if (interruption == "disconnect")
            await manager.DisconnectAsync();
        else if (interruption == "cancel")
            handshakeCts.Cancel();
        else if (interruption == "registry-edit")
            _registry.AddOrUpdate(_registry.GetById("gw-local")! with { SharedGatewayToken = "rotated-token" });
        else if (interruption == "selection")
        {
            _registry.AddOrUpdate(new GatewayRecord { Id = "gw-other", Url = "wss://other" });
            _registry.SetActive("gw-other");
        }
        else if (interruption == "tailscale-toggle")
        {
            _registry.AddOrUpdate(_registry.GetById("gw-local")! with
            {
                OperatorAuthentication = OperatorAuthenticationMode.PersonalTailscale,
            });
        }
        else if (interruption == "legacy-distro")
        {
            _registry.AddOrUpdate(_registry.GetById("gw-local")! with { FriendlyName = "Local (OtherDistro)" });
        }
        else if (interruption == "legacy-same-distro")
        {
            // A display-name edit that still resolves to the same distro must not deny the handoff.
            _registry.AddOrUpdate(_registry.GetById("gw-local")! with { FriendlyName = "Local ( OpenClawGateway )" });
        }
        releaseHttp.SetResult();
        var result = await handshake.WaitAsync(StepTimeout);

        Assert.Equal(2, probes);
        if (interruption is "none" or "legacy-same-distro")
        {
            Assert.True(result.Allowed);
            Assert.Equal("shared-http-token", client.AssistantMediaAuthToken);
        }
        else
        {
            Assert.False(result.Allowed);
            Assert.Null(client.AssistantMediaAuthToken);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NativeGateway_HttpCredentialFollowsTheSingleOperatorInspection(bool owned)
    {
        SetupNativeGateway();
        var runtime = new FakeNativeGatewayRuntime();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync();
        var client = _factory.CreatedClients.Last();
        string? connectedHttpToken = client.AssistantMediaAuthToken;
        Assert.NotNull(connectedHttpToken);

        int inspections = runtime.InspectCount;
        if (!owned)
            runtime.Kind = GatewayEndpointProvenanceKind.UnknownListener;
        var result = await client.DataClient.HandshakeAuthorizationAsync!(CancellationToken.None);

        Assert.Equal(inspections + 1, runtime.InspectCount);
        Assert.Equal(owned, result.Allowed);
        Assert.Equal(owned ? connectedHttpToken : null, client.AssistantMediaAuthToken);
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
        var clientChanges = new List<OperatorClientChangedEventArgs>();
        manager.OperatorClientChanged += (_, args) => clientChanges.Add(args);

        await manager.ConnectAsync("gw-1");
        await manager.SwitchGatewayAsync("gw-2");

        Assert.Equal(["gw-1", "gw-2"],
            clientChanges.Where(args => args.NewClient is not null)
                .Select(args => Assert.IsType<string>(args.GatewayRecordId)).ToArray());
        var oldClientChange = Assert.Single(clientChanges, args => args.OldClient is not null);
        Assert.Equal("gw-1", oldClientChange.OldGatewayRecordId);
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

        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://test1",
            "shared-token");
        Assert.Single(_factory.CreatedClients).SimulateHandshake();
        var result = await attempt.WaitAsync(StepTimeout);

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
    public async Task ConnectWithSharedTokenAsync_CommittedCallbackFailureRestoresEmptySettings()
    {
        _resolver.OperatorCredential = null;
        var order = new List<string>();

        var result = await _manager.ConnectWithSharedTokenAsync(
            "wss://new.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: (_, _) =>
            {
                order.Add("commit");
                throw new InvalidOperationException("settings persistence failed");
            },
            onNoActiveGateway: _ =>
            {
                order.Add("restore");
                return Task.CompletedTask;
            });

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Null(_registry.ActiveGatewayId);
        Assert.Null(_registry.FindByUrl("wss://new.example"));
        Assert.Equal(["commit", "restore"], order);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_EmptySettingsRollbackFailureKeepsRestoredRegistry()
    {
        _resolver.OperatorCredential = null;

        var result = await _manager.ConnectWithSharedTokenAsync(
            "wss://new.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: (_, _) =>
                throw new InvalidOperationException("settings persistence failed"),
            onNoActiveGateway: _ =>
                throw new InvalidOperationException("settings restore failed"));

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Contains("rejected credentials were not restored", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Null(_registry.ActiveGatewayId);
        Assert.Null(_registry.FindByUrl("wss://new.example"));
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_PostCommitConnectionFailureRestoresPreviousGateway()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test1",
            SharedGatewayToken = "old-shared",
            BootstrapToken = "bootstrap-token",
        });
        _registry.SetActive("gw-1");
        _resolver.OperatorCredential = null;
        var synced = new List<string?>();

        var result = await _manager.ConnectWithSharedTokenAsync(
            "wss://test1",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: (record, _) =>
            {
                synced.Add(record.SharedGatewayToken);
                return Task.CompletedTask;
            });

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("wss://test1", result.GatewayUrl);
        var restored = _registry.GetById("gw-1");
        Assert.Equal("old-shared", restored?.SharedGatewayToken);
        Assert.Equal("bootstrap-token", restored?.BootstrapToken);
        Assert.Equal(["rejected-token", "old-shared"], synced);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RejectionRestoresSavedBootstrapOnlyProfile()
    {
        var original = new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test1",
            BootstrapToken = "bootstrap-token",
            SshTunnel = new SshTunnelConfig("user", "remote.example", 18789, 45678),
        };
        _registry.AddOrUpdate(original);
        _registry.SetActive(original.Id);
        _registry.Save();
        _manager.SetGatewayConnectionIntent(original.Id, shouldBeConnected: false);
        _resolver.OperatorCredential = null;

        var result = await _manager.ConnectWithSharedTokenAsync(original.Url, "rejected-token");

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(original, _registry.GetActive());
        Assert.False(result.GatewayCommitted);
        var saved = new GatewayRegistry(_tempDir);
        saved.Load();
        Assert.Equal(original, saved.GetActive());
        Assert.False(_manager.IsAutomaticReconnectAllowed(original.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectWithSharedTokenAsync_RejectionPreservesNewerSavedEdit(bool externalWriter)
    {
        SetupGateway("gw-1", "wss://test1");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "replacement", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://test1", "replacement");
        await WaitUntilAsync(() => _manager.OperatorClient is not null);
        var writer = externalWriter ? new GatewayRegistry(_tempDir) : _registry;
        if (externalWriter)
            writer.Load();
        writer.Update("gw-1", current => current with { SharedGatewayToken = "newer" });
        writer.Save();
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("newer", _registry.GetActive()?.SharedGatewayToken);
        var saved = new GatewayRegistry(_tempDir);
        saved.Load();
        Assert.Equal("newer", saved.GetActive()?.SharedGatewayToken);
        Assert.Null(_manager.OperatorClient);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_StopWhilePendingWinsOverPriorReconnectIntent()
    {
        SetupGateway("gw-1", "wss://test1");
        _resolver.OperatorCredential = new GatewayCredential("pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://test1", "pending");
        var client = Assert.Single(_factory.CreatedClients);
        _manager.SetGatewayConnectionIntent("gw-1", shouldBeConnected: false);
        client.SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.False(result.GatewayCommitted);
        Assert.False(_manager.IsAutomaticReconnectAllowed("gw-1"));
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RejectionResumesPreviouslyPendingConnection()
    {
        SetupGateway("gw-1", "wss://test1");
        _resolver.OperatorCredential = new GatewayCredential("prior", false, CredentialResolver.SourceSharedGatewayToken);
        await _manager.ConnectAsync("gw-1");
        Assert.Equal(RoleConnectionState.Connecting, _manager.CurrentSnapshot.OperatorState);

        var attempt = _manager.ConnectWithSharedTokenAsync("wss://test2", "rejected");
        await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
        _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
        var result = await attempt.WaitAsync(StepTimeout);

        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-1", _manager.CurrentSnapshot.GatewayId);
        Assert.Equal(RoleConnectionState.Connecting, _manager.CurrentSnapshot.OperatorState);
        Assert.Same(_factory.CreatedClients[2].DataClient, _manager.OperatorClient);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_ConcurrentRemovalRestoresEmptySettings()
    {
        _resolver.OperatorCredential = new GatewayCredential("pending", false, CredentialResolver.SourceSharedGatewayToken);
        string? url = null;
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://test1", "pending", null,
            onGatewayCommitted: (r, _) => { url = r.Url; return Task.CompletedTask; },
            onNoActiveGateway: _ => { url = null; return Task.CompletedTask; });
        Assert.Equal("wss://test1", url);
        var writer = new GatewayRegistry(_tempDir);
        writer.Load();
        writer.RemoveAndSave(writer.ActiveGatewayId!);
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.False(result.GatewayCommitted);
        Assert.Null(_registry.GetActive());
        Assert.Null(url);
    }

    [Theory]
    [InlineData("DEVICE_AUTH_SIGNATURE_EXPIRED: device signature expired", false)]
    [InlineData("device signature rejected", true)]
    public async Task ConnectWithSharedTokenAsync_DeviceSignatureFailureIsNotSharedRejection(string message, bool typed)
    {
        _resolver.OperatorCredential = new GatewayCredential("pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://test1", "pending");
        var client = Assert.Single(_factory.CreatedClients);
        if (typed)
            client.SimulateConnectionFailure(GatewayErrorKind.Auth);
        client.SimulateAuthFailed(message);
        client.SimulateStatusChanged(ConnectionStatus.Error);

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("pending", _registry.GetActive()?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_ReconnectUsesRemainingObservationBudget()
    {
        SetupGateway("gw-1", "wss://test1");
        var clock = new ManualTimeProvider();
        var first = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.TimerScheduled += delay => { if (!first.TrySetResult(delay)) second.TrySetResult(delay); };
        using var manager = new GatewayConnectionManager(_resolver, _factory, _registry,
            NullLogger.Instance, credentialHandoffTimeProvider: clock);
        _resolver.OperatorCredential = new GatewayCredential("prior", false, CredentialResolver.SourceSharedGatewayToken);
        await manager.ConnectAsync("gw-1");
        Assert.Single(_factory.CreatedClients).SimulateHandshake();
        await WaitUntilAsync(() => manager.CurrentSnapshot.OperatorState == RoleConnectionState.Connected);
        var attempt = manager.ConnectWithSharedTokenAsync("wss://test2", "rejected");
        var budget = await first.Task.WaitAsync(StepTimeout);
        var remaining = TimeSpan.FromMilliseconds(1);
        clock.Advance(budget - remaining);
        _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
        var recoveryBudget = await second.Task.WaitAsync(StepTimeout);
        clock.Advance(recoveryBudget);
        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(remaining, recoveryBudget);
        Assert.False(result.GatewayCommitted);
        Assert.Contains("could not be confirmed", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal("gw-1", _registry.ActiveGatewayId);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_ValidatedReplacementSurvivesStoredDeviceRecovery()
    {
        var accepted = Guid.NewGuid().ToString("N");
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateBrowse(), accepted);
        SetupGateway("gw-1", server.Endpoint.AbsoluteUri);
        _registry.Save();
        var identity = new DeviceIdentity(_registry.GetIdentityDirectory("gw-1"), NullLogger.Instance);
        identity.Initialize();
        identity.StoreDeviceToken("stale-fixture-device");
        using var manager = new GatewayConnectionManager(
            new CredentialResolver(new DeviceIdentityFileReader()), new GatewayClientFactory(),
            _registry, NullLogger.Instance, reconnectDelay: _ => Task.CompletedTask);

        var result = await manager.ConnectWithSharedTokenAsync(server.Endpoint.AbsoluteUri, accepted);

        Assert.Equal(SetupCodeOutcome.Success, result.Outcome);
        Assert.True(result.GatewayCommitted);
        await WaitUntilAsync(() => server.DeviceTokenRejections > 0 &&
            manager.CurrentSnapshot.OperatorState == RoleConnectionState.Connected);
        Assert.True(server.SharedCredentialConnects >= 2);
        Assert.Equal(accepted, _registry.GetActive()?.SharedGatewayToken);
    }

    [Theory]
    [InlineData(null, 15000)]
    [InlineData("", 15000)]
    [InlineData("invalid", 15000)]
    [InlineData("-1", 15000)]
    [InlineData("0", 0)]
    [InlineData("1", 1)]
    [InlineData("2147483647", int.MaxValue)]
    [InlineData("2147483648", 15000)]
    public void SharedTokenHandshakeTimeout_UsesBoundedMilliseconds(string? raw, int expected)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(expected), GatewayConnectionManager.ResolveSharedTokenHandshakeTimeout(raw));
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_CutoffLeavesPendingCandidateAndEndsObservation()
    {
        var clock = new ManualTimeProvider();
        var scheduled = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.TimerScheduled += delay => scheduled.TrySetResult(delay);
        using var manager = new GatewayConnectionManager(_resolver, _factory, _registry,
            NullLogger.Instance, credentialHandoffTimeProvider: clock);
        _resolver.OperatorCredential = new GatewayCredential("pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync("wss://test1", "pending");
        var budget = await scheduled.Task.WaitAsync(StepTimeout);
        clock.Advance(budget - TimeSpan.FromMilliseconds(1));
        Assert.False(attempt.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var result = await attempt.WaitAsync(StepTimeout);
        Assert.True(result.GatewayCommitted);
        Assert.Equal(RoleConnectionState.Connecting, manager.CurrentSnapshot.OperatorState);
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("unauthorized");
        await WaitUntilAsync(() => manager.CurrentSnapshot.OperatorState == RoleConnectionState.Error);
        Assert.Equal("pending", _registry.GetActive()?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RejectionKeepsUnrelatedGatewayRemoval()
    {
        SetupGateway("gw-1", "wss://test1");
        _registry.AddOrUpdate(new GatewayRecord { Id = "gw-2", Url = "wss://other.example" });
        _registry.SetActive("gw-1");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://new.example", "rejected-token");
        await WaitUntilAsync(() => _registry.FindByUrl("wss://new.example") is not null);
        _registry.RemoveAndSave("gw-2");
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-1", _registry.ActiveGatewayId);
        Assert.Null(_registry.GetById("gw-2"));
        Assert.Null(_registry.FindByUrl("wss://new.example"));
        var saved = new GatewayRegistry(_tempDir);
        saved.Load();
        Assert.Null(saved.GetById("gw-2"));
        Assert.Equal("gw-1", saved.ActiveGatewayId);
        Assert.Null(saved.FindByUrl("wss://new.example"));
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_ExternalRemovalKeepsUnrelatedGatewayRemoval()
    {
        SetupGateway("gw-1", "wss://test1");
        _registry.AddOrUpdate(new GatewayRecord { Id = "gw-2", Url = "wss://other.example" });
        _registry.SetActive("gw-1");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://new.example", "rejected-token");
        await WaitUntilAsync(() => _registry.FindByUrl("wss://new.example") is not null);
        var writer = new GatewayRegistry(_tempDir);
        writer.Load();
        writer.RemoveAndSave("gw-2");
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-1", _registry.ActiveGatewayId);
        Assert.Null(_registry.GetById("gw-2"));
        Assert.Null(_registry.FindByUrl("wss://new.example"));
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_ProtocolMismatchReturnsIncompatibility()
    {
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://old-gateway.example", "pending");
        var client = Assert.Single(_factory.CreatedClients);
        client.SimulateProtocolCompatibility(GatewayProtocolCompatibility.FromGatewayExpectation(2, 2));
        client.SimulateConnectionFailure(GatewayErrorKind.ProtocolMismatch);
        client.SimulateStatusChanged(ConnectionStatus.Error);

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.ProtocolMismatch, result.ErrorKind);
        Assert.True(result.GatewayCommitted);
        Assert.Contains("older", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("shared token", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("pending", _registry.GetActive()?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_CancelledCallerDoesNotSaveQueuedGateway()
    {
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var first = _manager.ConnectWithSharedTokenAsync("wss://slow-1.example", "token-1");
        await WaitUntilAsync(() => _factory.CreatedClients.Count == 1);
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        var second = await _manager.ConnectWithSharedTokenAsync(
            "wss://slow-2.example", "token-2", sshTunnel: null, onGatewayCommitted: null,
            cancellationToken: caller.Token);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, second.Outcome);
        Assert.False(second.GatewayCommitted);
        Assert.Contains("cancelled", second.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("wss://slow-1.example", _registry.GetActive()?.Url);
        Assert.Null(_registry.FindByUrl("wss://slow-2.example"));
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");
        await first.WaitAsync(StepTimeout);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_FinishedSwitchDoesNotCancelTheNextConnect()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-switch",
            Url = "wss://switch.example",
            BootstrapToken = "boot-switch"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        await _manager.SwitchGatewayAsync("gw-switch");
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://new.example", "good-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        _factory.CreatedClients[0].SimulateHandshake();
        var result = await attempt.WaitAsync(StepTimeout);
        Assert.Equal(SetupCodeOutcome.Success, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("good-token", _registry.FindByUrl("wss://new.example")?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SwitchKeepsTheValidatedCredential()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-switch",
            Url = "wss://switch.example",
            BootstrapToken = "boot-switch"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var identity = new DeviceIdentity(_registry.GetIdentityDirectory("gw-a"));
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "device-token");
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenValidator = (_, _, _, _) =>
            Task.FromResult(new SetupCodeResult(SetupCodeOutcome.Success, GatewayCommitted: true));
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://old.example", "validated-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        await _manager.SwitchGatewayAsync("gw-switch").WaitAsync(StepTimeout);
        var result = await attempt.WaitAsync(StepTimeout);
        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("gw-switch", _registry.ActiveGatewayId);
        Assert.Equal("validated-token", _registry.GetById("gw-a")?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RollbackKeepsTheLatestBrowserControlPort()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var attempt = _manager.ConnectWithSharedTokenAsync(
                "wss://old.example",
                "rejected-token",
                sshTunnel: null,
                onGatewayCommitted: (_, _) =>
                {
                    var row = _registry.GetById("gw-a")!;
                    _registry.AddOrUpdate(row with { BrowserControlPort = 9222 });
                    _registry.Save();
                    return Task.CompletedTask;
                });
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            var result = await attempt.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
            Assert.Equal(9222, _registry.GetById("gw-a")?.BrowserControlPort);
            Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
            Assert.Null(_registry.GetById("gw-a")?.SharedGatewayToken);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SwitchSettlesAnInFlightTokenRejection()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-switch",
            Url = "wss://switch.example",
            BootstrapToken = "boot-switch"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var authEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAuth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiptWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _manager.BeforeSharedTokenAuthenticationLease = async () =>
        {
            authEntered.TrySetResult();
            await releaseAuth.Task;
        };
        _manager.SharedTokenReceiptWaitStarted = () => receiptWait.TrySetResult();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://old.example", "rejected-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
        await authEntered.Task.WaitAsync(StepTimeout);
        var switched = _manager.SwitchGatewayAsync("gw-switch");
        await receiptWait.Task.WaitAsync(StepTimeout);
        releaseAuth.TrySetResult();
        await switched.WaitAsync(StepTimeout);
        var result = await attempt.WaitAsync(StepTimeout);
        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-switch", _registry.ActiveGatewayId);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
        Assert.Null(_registry.GetById("gw-a")?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_StopCanRunDuringTheDefaultHandshake()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://old.example", "staged-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        using (var stop = await _manager.BeginManualGatewayLifecycleOperationAsync()
            .WaitAsync(TimeSpan.FromSeconds(2))) // test-timing-exception: Stop must not wait out the handshake
        {
            Assert.NotNull(stop);
        }
        _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
        await attempt.WaitAsync(StepTimeout);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_CallerDeadlineReturnsWhileTheLockIsHeld()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _manager.SharedTokenObservationReacquire = () => release.Task;
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        try
        {
            var attempt = _manager.ConnectWithSharedTokenAsync(
                "wss://old.example",
                "saved-token",
                sshTunnel: null,
                onGatewayCommitted: null,
                callerDeadlineUtc: DateTimeOffset.UtcNow.AddSeconds(1));
            var result = await attempt.WaitAsync(TimeSpan.FromSeconds(3)); // test-timing-exception: the saved result must return before the caller deadline
            Assert.Equal(SetupCodeOutcome.Success, result.Outcome);
            Assert.True(result.GatewayCommitted);
            Assert.Equal("saved-token", _registry.GetById("gw-a")?.SharedGatewayToken);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_CallerDeadlineReturnsWhileTheTransitionLockIsHeld()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondHoldsLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<SetupCodeResult>? second = null;
        try
        {
            var attempt = _manager.ConnectWithSharedTokenAsync(
                "wss://old.example",
                "saved-token",
                sshTunnel: null,
                onGatewayCommitted: null,
                callerDeadlineUtc: DateTimeOffset.UtcNow.AddSeconds(8));
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            _manager.BeforeSharedTokenCandidatePublish = () =>
            {
                secondHoldsLock.TrySetResult();
                releaseSecond.Task.GetAwaiter().GetResult();
            };
            second = Task.Run(() => _manager.ConnectWithSharedTokenAsync(
                "wss://other.example",
                "other-token",
                sshTunnel: null,
                onGatewayCommitted: null));
            await secondHoldsLock.Task.WaitAsync(StepTimeout);
            var result = await attempt.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.Success, result.Outcome);
            Assert.True(result.GatewayCommitted);
            Assert.Equal("saved-token", _registry.GetById("gw-a")?.SharedGatewayToken);
        }
        finally
        {
            _manager.BeforeSharedTokenCandidatePublish = null;
            releaseSecond.TrySetResult();
        }

        await WaitUntilAsync(() => _factory.CreatedClients.Count >= 2);
        _factory.CreatedClients[^1].SimulateAuthFailed("gateway token mismatch");
        var secondResult = await second!.WaitAsync(StepTimeout);
        Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
        Assert.False(secondResult.GatewayCommitted);
        Assert.Equal("saved-token", _registry.GetById("gw-a")?.SharedGatewayToken);
        Assert.Null(_registry.FindByUrl("wss://other.example"));
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_CallerDeadlineRollsBackAnObservedRejection()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _manager.BeforeSharedTokenAuthenticationLease = async () =>
        {
            handlerEntered.TrySetResult();
            await releaseHandler.Task.ConfigureAwait(false);
        };
        var deadline = DateTimeOffset.UtcNow.AddSeconds(8);
        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://old.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: null,
            callerDeadlineUtc: deadline);
        try
        {
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await handlerEntered.Task.WaitAsync(StepTimeout);
            var result = await attempt.WaitAsync(StepTimeout);
            Assert.True(DateTimeOffset.UtcNow < deadline);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
            Assert.False(result.GatewayCommitted);
            Assert.True(result.SelectionCleanupSettled);
            Assert.Equal("rejected-token", _registry.GetById("gw-a")?.SharedGatewayToken);
            releaseHandler.TrySetResult();
            await WaitUntilAsync(() =>
                _registry.GetById("gw-a")?.SharedGatewayToken is null &&
                _registry.GetById("gw-a")?.BootstrapToken == "boot-a");
        }
        finally
        {
            releaseHandler.TrySetResult();
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RollbackWaitsUntilTheLifecycleLeaseIsFree()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://old.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: null);
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        using (var dashboard = await _manager.BeginManualGatewayLifecycleOperationAsync())
        {
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await Task.Delay(TimeSpan.FromMilliseconds(300)); // test-timing-exception: restore must not replace the profile while Dashboard holds the lifecycle lease
            Assert.False(attempt.IsCompleted);
            Assert.Equal("rejected-token", _registry.GetById("gw-a")?.SharedGatewayToken);
            dashboard.Dispose();
        }

        var result = await attempt.WaitAsync(StepTimeout);
        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
        Assert.Null(_registry.GetById("gw-a")?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RollbackHoldsTheLifecycleLease()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var sawRestoredRow = false;
        var leaseWasFree = false;
        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://old.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: (record, _) =>
            {
                if (record.SharedGatewayToken is not null)
                    return Task.CompletedTask;
                sawRestoredRow = true;
                var acquired = _manager.TryAcquireGatewayLifecycleLease();
                leaseWasFree = acquired is not null;
                acquired?.Dispose();
                return Task.CompletedTask;
            });
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
        var result = await attempt.WaitAsync(StepTimeout);
        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.True(sawRestoredRow);
        Assert.False(leaseWasFree);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
        Assert.Null(_registry.GetById("gw-a")?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_CallerDeadlineReturnsTheSavedCandidate()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://old.example",
            "saved-token",
            sshTunnel: null,
            onGatewayCommitted: null,
            callerDeadlineUtc: DateTimeOffset.UtcNow.AddSeconds(1));
        var result = await attempt.WaitAsync(TimeSpan.FromSeconds(3)); // test-timing-exception: the caller deadline must return before the handshake window
        Assert.Equal(SetupCodeOutcome.Success, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("saved-token", _registry.GetById("gw-a")?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SecondSwitchProceedsAfterAFailedSwitch()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-switch",
            Url = "wss://switch.example",
            BootstrapToken = "boot-switch"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://old.example", "staged-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        await _manager.SwitchGatewayAsync("missing-gateway");
        await _manager.SwitchGatewayAsync("gw-switch").WaitAsync(TimeSpan.FromSeconds(2)); // test-timing-exception: the next switch must not wait out the handshake window
        var result = await attempt.WaitAsync(StepTimeout);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("gw-switch", _registry.ActiveGatewayId);
        Assert.Equal("staged-token", _registry.GetById("gw-a")?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_FailedSwitchStillRollsBackATokenMismatch()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://old.example", "rejected-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        await _manager.SwitchGatewayAsync("missing-gateway");
        _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
        var result = await attempt.WaitAsync(StepTimeout);
        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-a", _registry.ActiveGatewayId);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
        Assert.Null(_registry.GetById("gw-a")?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_DefaultWindowSwitchKeepsTheStagedCredential()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-switch",
            Url = "wss://switch.example",
            BootstrapToken = "boot-switch"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://new.example", "rejected-token");
        await WaitUntilAsync(() => _registry.FindByUrl("wss://new.example") is not null);
        await _manager.SwitchGatewayAsync("gw-switch").WaitAsync(StepTimeout);
        var result = await attempt.WaitAsync(StepTimeout);
        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("gw-switch", _registry.ActiveGatewayId);
        Assert.Equal("rejected-token", _registry.FindByUrl("wss://new.example")?.SharedGatewayToken);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_LongWindowSwitchLeavesTheNewOperatorConnected()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-switch",
            Url = "wss://switch.example",
            BootstrapToken = "boot-switch"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var attempt = _manager.ConnectWithSharedTokenAsync("wss://new.example", "staged-token");
            await WaitUntilAsync(() => _registry.FindByUrl("wss://new.example") is not null);
            await _manager.SwitchGatewayAsync("gw-switch").WaitAsync(StepTimeout);
            var result = await attempt.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
            Assert.True(result.GatewayCommitted);
            Assert.Equal("gw-switch", _registry.ActiveGatewayId);
            Assert.Equal("staged-token", _registry.FindByUrl("wss://new.example")?.SharedGatewayToken);
            Assert.False(_factory.CreatedClients[^1].IsDisposed);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SecondCallCanStartDuringObservationAndStillRollsBack()
    {
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var first = _manager.ConnectWithSharedTokenAsync("wss://slow-1.example", "token-1");
        await WaitUntilAsync(() => _registry.FindByUrl("wss://slow-1.example") is not null);
        var second = _manager.ConnectWithSharedTokenAsync("wss://slow-2.example", "token-2");
        await WaitUntilAsync(() => _factory.CreatedClients.Count >= 2);
        _factory.CreatedClients[^1].SimulateAuthFailed("gateway token mismatch");
        var secondResult = await second.WaitAsync(StepTimeout);
        Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
        Assert.False(secondResult.GatewayCommitted);
        Assert.Null(_registry.FindByUrl("wss://slow-2.example"));
        _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
        await first.WaitAsync(StepTimeout);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_NewerSelectionSurvivesRejectedReplacement()
    {
        SetupGateway("gw-1", "wss://test1");
        _registry.AddOrUpdate(new GatewayRecord { Id = "gw-3", Url = "wss://kept.example" });
        _registry.SetActive("gw-1");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "prior", false, CredentialResolver.SourceSharedGatewayToken);
        await _manager.ConnectAsync("gw-1");
        Assert.Single(_factory.CreatedClients).SimulateHandshake();
        await WaitUntilAsync(() => _manager.CurrentSnapshot.OperatorState == RoleConnectionState.Connected);

        var attempt = _manager.ConnectWithSharedTokenAsync("wss://new.example", "rejected-token");
        await WaitUntilAsync(() => _registry.FindByUrl("wss://new.example") is not null);
        var writer = new GatewayRegistry(_tempDir);
        writer.Load();
        writer.SetActive("gw-3");
        writer.Save();
        _factory.CreatedClients[^1].SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-3", _registry.ActiveGatewayId);
        Assert.Null(_registry.FindByUrl("wss://new.example"));
        Assert.Null(_manager.OperatorClient);
        var saved = new GatewayRegistry(_tempDir);
        saved.Load();
        Assert.Equal("gw-3", saved.ActiveGatewayId);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_DisconnectAfterRejectionStillRollsBack()
    {
        SetupGateway("gw-1", "wss://test1");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "prior", false, CredentialResolver.SourceSharedGatewayToken);
        await _manager.ConnectAsync("gw-1");
        Assert.Single(_factory.CreatedClients).SimulateHandshake();
        await WaitUntilAsync(() => _manager.CurrentSnapshot.OperatorState == RoleConnectionState.Connected);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://new.example", "rejected-token");
        await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
        _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
        await _manager.DisconnectByUserAsync();

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-1", _registry.ActiveGatewayId);
        Assert.Null(_registry.FindByUrl("wss://new.example"));
        Assert.Null(_manager.OperatorClient);
        Assert.NotEqual(RoleConnectionState.Connected, _manager.CurrentSnapshot.OperatorState);
        Assert.NotEqual(RoleConnectionState.Connecting, _manager.CurrentSnapshot.OperatorState);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_NativeMaintenanceIsNotATokenRollback()
    {
        SetupNativeGateway();
        _registry.AddOrUpdate(_registry.GetById("native")! with { BootstrapToken = "boot-token" });
        _registry.Save();
        var maintenance = new NativeGatewayMaintenanceNotice(
            "older", [new NativeGatewayMaintenanceStore("state", 1, 2)], "repair");
        var maintenanceError = new NativeGatewayMaintenanceException(
            maintenance, new NativeGatewayRecoveryCapabilities(1, true, "1.0"));
        var throwMaintenance = 0;
        var runtime = new FakeNativeGatewayRuntime
        {
            BeforeInspect = () =>
            {
                if (Volatile.Read(ref throwMaintenance) == 1)
                    throw maintenanceError;
            },
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync("ws://127.0.0.1:18789", "rejected-token");
        await WaitUntilAsync(() => _factory.CreatedClients.Count == 1);
        Volatile.Write(ref throwMaintenance, 1);
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.Network, result.ErrorKind);
        Assert.True(result.GatewayCommitted);
        Assert.Equal(maintenanceError.Message, result.ErrorMessage);
        Assert.Equal("rejected-token", _registry.GetById("native")?.SharedGatewayToken);
        Assert.Null(_registry.GetById("native")?.BootstrapToken);
        Assert.Same(maintenance, manager.CurrentSnapshot.GatewayMaintenance);
        Assert.Equal(maintenanceError.Message, manager.CurrentSnapshot.OperatorError);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_NativeMaintenanceBeforeDialStaysVisible()
    {
        SetupNativeGateway();
        _registry.AddOrUpdate(_registry.GetById("native")! with { BootstrapToken = "boot-token" });
        _registry.Save();
        var maintenance = new NativeGatewayMaintenanceNotice(
            "older", [new NativeGatewayMaintenanceStore("state", 1, 2)], "repair");
        var maintenanceError = new NativeGatewayMaintenanceException(
            maintenance, new NativeGatewayRecoveryCapabilities(1, true, "1.0"));
        var runtime = new FakeNativeGatewayRuntime
        {
            BeforeInspect = () => throw maintenanceError,
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);

        var result = await manager.ConnectWithSharedTokenAsync("ws://127.0.0.1:18789", "rejected-token");

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.Network, result.ErrorKind);
        Assert.True(result.GatewayCommitted);
        Assert.Equal(maintenanceError.Message, result.ErrorMessage);
        Assert.Equal("rejected-token", _registry.GetById("native")?.SharedGatewayToken);
        Assert.Null(_registry.GetById("native")?.BootstrapToken);
        Assert.Same(maintenance, manager.CurrentSnapshot.GatewayMaintenance);
        Assert.Equal(maintenanceError.Message, manager.CurrentSnapshot.OperatorError);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_UnverifiedNativeListenerIsNotATokenRollback()
    {
        SetupNativeGateway();
        _registry.AddOrUpdate(_registry.GetById("native")! with { BootstrapToken = "boot-token" });
        _registry.Save();
        FakeNativeGatewayRuntime? runtime = null;
        runtime = new FakeNativeGatewayRuntime
        {
            BeforeInspect = () =>
            {
                if (runtime!.InspectCount >= 1)
                {
                    runtime.Kind = GatewayEndpointProvenanceKind.UnknownListener;
                    runtime.FailureReason = GatewayEndpointProvenanceFailureReason.ProcessIdentityUnavailable;
                    runtime.Detail = "process identity unavailable";
                }
            },
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync("ws://127.0.0.1:18789", "rejected-token");
        await WaitUntilAsync(() => _factory.CreatedClients.Count == 1);
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.Network, result.ErrorKind);
        Assert.True(result.GatewayCommitted);
        Assert.Contains("process identity unavailable", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal("rejected-token", _registry.GetById("native")?.SharedGatewayToken);
        Assert.Null(_registry.GetById("native")?.BootstrapToken);
        Assert.Contains("process identity unavailable", manager.CurrentSnapshot.OperatorError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_NativeOwnershipDenialBeforeDialKeepsCandidate()
    {
        SetupNativeGateway();
        _registry.AddOrUpdate(_registry.GetById("native")! with { BootstrapToken = "boot-token" });
        _registry.Save();
        var runtime = new FakeNativeGatewayRuntime
        {
            Kind = GatewayEndpointProvenanceKind.UnknownListener,
            FailureReason = GatewayEndpointProvenanceFailureReason.ProcessIdentityUnavailable,
            Detail = "process identity unavailable",
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);

        var result = await manager.ConnectWithSharedTokenAsync("ws://127.0.0.1:18789", "rejected-token");

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.Network, result.ErrorKind);
        Assert.True(result.GatewayCommitted);
        Assert.Contains("process identity unavailable", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal("rejected-token", _registry.GetById("native")?.SharedGatewayToken);
        Assert.Null(_registry.GetById("native")?.BootstrapToken);
        Assert.Empty(_factory.CreatedClients);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_WslListenerDownKeepsTheStagedCredential()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a",
            SshTunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791)
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-wsl",
            Url = "ws://127.0.0.1:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            BootstrapToken = "boot-wsl"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            endpointProvenanceProbe: (_, _) => Task.FromResult(new GatewayEndpointProvenance(
                GatewayEndpointProvenanceKind.NoListener, 18789)));
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);

        var result = await manager.ConnectWithSharedTokenAsync("ws://127.0.0.1:18789", "rejected-token");

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Contains("not listening", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("gw-wsl", _registry.ActiveGatewayId);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
        Assert.Equal("rejected-token", _registry.GetById("gw-wsl")?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_StopDuringRollbackDoesNotStartPreviousTunnel()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a",
            SshTunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791)
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-b",
            Url = "ws://127.0.0.1:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var phase = 0;
        bool? startRuntime = null;
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            endpointProvenanceProbe: async (_, _) =>
            {
                if (Volatile.Read(ref phase) == 1)
                {
                    blocked.TrySetResult();
                    await hold.Task.ConfigureAwait(false);
                }

                return new GatewayEndpointProvenance(
                    GatewayEndpointProvenanceKind.ExpectedManagedGateway, 18789);
            });
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync(
            "ws://127.0.0.1:18789",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: (_, _) =>
            {
                startRuntime = manager.StartRuntimeWithCommittedSettings;
                return Task.CompletedTask;
            });
        await WaitUntilAsync(() => _factory.CreatedClients.Count == 1);
        Volatile.Write(ref phase, 1);
        _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
        await blocked.Task.WaitAsync(StepTimeout);
        var disconnect = manager.DisconnectByUserAsync();
        Volatile.Write(ref phase, 0);
        hold.TrySetResult();
        await disconnect.WaitAsync(StepTimeout);

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.False(startRuntime);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-a", _registry.ActiveGatewayId);
        Assert.Null(manager.OperatorClient);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_StoppedPreviousProfileDoesNotStartItsTunnel()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a",
            SshTunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791)
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        bool? startRuntime = null;
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance);
        manager.SetGatewayConnectionIntent("gw-a", shouldBeConnected: false);
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync(
            "wss://new.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: (_, _) =>
            {
                startRuntime = manager.StartRuntimeWithCommittedSettings;
                return Task.CompletedTask;
            });
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.False(startRuntime);
        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-a", _registry.ActiveGatewayId);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
        Assert.NotNull(_registry.GetById("gw-a")?.SshTunnel);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SameStoppedProfileDoesNotStartItsTunnel()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://same.example",
            BootstrapToken = "boot-a",
            SshTunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791)
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        bool? startRuntime = null;
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance);
        manager.SetGatewayConnectionIntent("gw-a", shouldBeConnected: false);
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync(
            "wss://same.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: (_, _) =>
            {
                startRuntime = manager.StartRuntimeWithCommittedSettings;
                return Task.CompletedTask;
            });
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.False(startRuntime);
        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-a", _registry.ActiveGatewayId);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
        Assert.NotNull(_registry.GetById("gw-a")?.SshTunnel);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RemovedReplacementClearsAttemptSettings()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a",
            SshTunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791)
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var cleared = false;
        var restoredPreviousSettings = false;
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://new.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: null,
            onNoActiveGateway: _ =>
            {
                restoredPreviousSettings = true;
                return Task.CompletedTask;
            },
            onRejectedSettingsCleared: _ =>
            {
                cleared = true;
                return Task.CompletedTask;
            });
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        var replacementId = _registry.ActiveGatewayId;
        Assert.NotNull(replacementId);
        Assert.NotEqual("gw-a", replacementId);
        _registry.Remove(replacementId);
        _registry.SetActive(null);
        _registry.Save();
        _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.True(cleared);
        Assert.False(restoredPreviousSettings);
        Assert.Null(_registry.ActiveGatewayId);
        Assert.NotNull(_registry.GetById("gw-a")?.SshTunnel);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_CancelledValidationReleasesTheConnection()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://validated.example",
            SharedGatewayToken = "old-shared"
        });
        _registry.SetActive("gw-1");
        _registry.Save();
        var identity = new DeviceIdentity(_registry.GetIdentityDirectory("gw-1"));
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "device-token");
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance)
        {
            SharedTokenValidator = async (_, _, _, cancellationToken) =>
            {
                started.TrySetResult();
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
                await cancelled.Task;
                throw new OperationCanceledException(cancellationToken);
            }
        };
        using var cancellation = new CancellationTokenSource();
        var attempt = manager.ConnectWithSharedTokenAsync(
            "wss://validated.example",
            "accepted-token",
            sshTunnel: null,
            onGatewayCommitted: null,
            cancellationToken: cancellation.Token);
        await started.Task.WaitAsync(StepTimeout);
        cancellation.Cancel();

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Contains("cancelled before it saved", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(manager.IsManualGatewayLifecycleInProgress);
        var followUp = manager.ConnectWithSharedTokenAsync("wss://other.example", "later-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
        var followUpResult = await followUp.WaitAsync(StepTimeout);
        Assert.Equal(SetupCodeOutcome.ConnectionFailed, followUpResult.Outcome);
        Assert.False(followUpResult.GatewayCommitted);
        Assert.Contains("gateway token mismatch", followUpResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RemoveDisconnectClearsAttemptSettings()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a",
            SshTunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791)
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var cleared = false;
        var restoredPreviousSettings = false;
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://new.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: null,
            onNoActiveGateway: _ =>
            {
                restoredPreviousSettings = true;
                return Task.CompletedTask;
            },
            onRejectedSettingsCleared: _ =>
            {
                cleared = true;
                return Task.CompletedTask;
            });
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        var replacementId = _registry.ActiveGatewayId;
        Assert.NotNull(replacementId);
        Assert.NotEqual("gw-a", replacementId);
        _registry.Remove(replacementId);
        _registry.SetActive(null);
        _registry.Save();
        await _manager.DisconnectByUserAsync().WaitAsync(StepTimeout);

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Contains("stopped or replaced", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(result.GatewayCommitted);
        Assert.True(cleared);
        Assert.False(restoredPreviousSettings);
        Assert.Null(_registry.ActiveGatewayId);
        Assert.NotNull(_registry.GetById("gw-a")?.SshTunnel);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_DisconnectKeepsANewerSelection()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a",
            SshTunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791)
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var syncedIds = new List<string>();
        var cleared = false;
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://new.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: (record, _) =>
            {
                syncedIds.Add(record.Id);
                return Task.CompletedTask;
            },
            onRejectedSettingsCleared: _ =>
            {
                cleared = true;
                return Task.CompletedTask;
            });
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        _registry.SetActive("gw-a");
        _registry.Save();
        await _manager.DisconnectByUserAsync().WaitAsync(StepTimeout);

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Contains("stopped or replaced", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(cleared);
        Assert.Equal("gw-a", syncedIds[^1]);
        Assert.Equal("gw-a", _registry.ActiveGatewayId);
        Assert.NotNull(_registry.GetById("gw-a")?.SshTunnel);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_CallerCancelDuringOpenValidationReleasesTheConnection()
    {
        using var server = new SilentWebSocketServer();
        var url = $"ws://127.0.0.1:{server.Port}";
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = url,
            SharedGatewayToken = "old-shared"
        });
        _registry.SetActive("gw-1");
        _registry.Save();
        var identity = new DeviceIdentity(_registry.GetIdentityDirectory("gw-1"));
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "device-token");
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance);
        using var cancellation = new CancellationTokenSource();
        var attempt = manager.ConnectWithSharedTokenAsync(
            url,
            "accepted-token",
            sshTunnel: null,
            onGatewayCommitted: null,
            cancellationToken: cancellation.Token);
        await server.UpgradeCompleted.WaitAsync(StepTimeout);
        cancellation.Cancel();

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Contains("cancelled before it saved", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(manager.IsManualGatewayLifecycleInProgress);
        var followUp = manager.ConnectWithSharedTokenAsync("wss://other.example", "later-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
        var followUpResult = await followUp.WaitAsync(StepTimeout);
        Assert.Equal(SetupCodeOutcome.ConnectionFailed, followUpResult.Outcome);
        Assert.False(followUpResult.GatewayCommitted);
        Assert.Contains("gateway token mismatch", followUpResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_ProtocolMismatchAfterRemoveKeepsTheDiagnosis()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a",
            SshTunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791)
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var cleared = false;
        var restoredPreviousSettings = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _manager.SharedTokenObservationReacquire = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://new.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: null,
            onNoActiveGateway: _ =>
            {
                restoredPreviousSettings = true;
                return Task.CompletedTask;
            },
            onRejectedSettingsCleared: _ =>
            {
                cleared = true;
                return Task.CompletedTask;
            });
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        var client = _factory.CreatedClients[0];
        client.SimulateProtocolCompatibility(GatewayProtocolCompatibility.FromGatewayExpectation(5, 3));
        client.SimulateConnectionFailure(GatewayErrorKind.ProtocolMismatch);
        await entered.Task.WaitAsync(StepTimeout);
        var replacementId = _registry.ActiveGatewayId;
        Assert.NotNull(replacementId);
        _registry.Remove(replacementId);
        _registry.SetActive(null);
        _registry.Save();
        var disconnect = _manager.DisconnectByUserAsync();
        await disconnect.WaitAsync(StepTimeout);
        release.TrySetResult();

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.ProtocolMismatch, result.ErrorKind);
        Assert.Contains("protocol", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(result.GatewayCommitted);
        Assert.True(result.SelectionCleanupSettled);
        Assert.True(cleared);
        Assert.False(restoredPreviousSettings);
        Assert.Null(_registry.ActiveGatewayId);
        Assert.NotNull(_registry.GetById("gw-a")?.SshTunnel);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_ProtocolMismatchAfterRemoveBeforeDisconnectKeepsTheDiagnosis()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a",
            SshTunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791)
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var cleared = false;
        var restoredPreviousSettings = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _manager.SharedTokenObservationReacquire = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://new.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: null,
            onNoActiveGateway: _ =>
            {
                restoredPreviousSettings = true;
                return Task.CompletedTask;
            },
            onRejectedSettingsCleared: _ =>
            {
                cleared = true;
                return Task.CompletedTask;
            });
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        var client = _factory.CreatedClients[0];
        client.SimulateProtocolCompatibility(GatewayProtocolCompatibility.FromGatewayExpectation(5, 3));
        client.SimulateConnectionFailure(GatewayErrorKind.ProtocolMismatch);
        await entered.Task.WaitAsync(StepTimeout);
        var replacementId = _registry.ActiveGatewayId;
        Assert.NotNull(replacementId);
        _registry.Remove(replacementId);
        _registry.SetActive(null);
        _registry.Save();
        release.TrySetResult();

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.ProtocolMismatch, result.ErrorKind);
        Assert.Contains("protocol", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(result.GatewayCommitted);
        Assert.True(result.SelectionCleanupSettled);
        Assert.True(cleared);
        Assert.False(restoredPreviousSettings);
        Assert.Null(_registry.ActiveGatewayId);
        Assert.NotNull(_registry.GetById("gw-a")?.SshTunnel);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RemoveBeforeDisconnectTurnsAdmissionIntoAStop()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var cleared = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _manager.SharedTokenObservationReacquire = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://new.example",
            "accepted-token",
            sshTunnel: null,
            onGatewayCommitted: null,
            onRejectedSettingsCleared: _ =>
            {
                cleared = true;
                return Task.CompletedTask;
            });
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        _factory.CreatedClients[0].SimulateHandshake();
        await entered.Task.WaitAsync(StepTimeout);
        var replacementId = _registry.ActiveGatewayId;
        Assert.NotNull(replacementId);
        _registry.Remove(replacementId);
        _registry.SetActive(null);
        _registry.Save();
        release.TrySetResult();

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Contains("stopped or replaced", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(result.GatewayCommitted);
        Assert.True(result.SelectionCleanupSettled);
        Assert.True(cleared);
        Assert.Null(_registry.ActiveGatewayId);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_FirstRemoveAndDisconnectDoesNotStartRuntime()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _manager.SharedTokenObservationReacquire = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        bool? runtimeAtRestore = null;
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://new.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: null,
            onNoActiveGateway: _ =>
            {
                runtimeAtRestore = _manager.StartRuntimeWithCommittedSettings;
                return Task.CompletedTask;
            });
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        var client = _factory.CreatedClients[0];
        client.SimulateProtocolCompatibility(GatewayProtocolCompatibility.FromGatewayExpectation(5, 3));
        client.SimulateConnectionFailure(GatewayErrorKind.ProtocolMismatch);
        await entered.Task.WaitAsync(StepTimeout);
        var replacementId = _registry.ActiveGatewayId;
        Assert.NotNull(replacementId);
        _registry.Remove(replacementId);
        _registry.SetActive(null);
        _registry.Save();
        await _manager.DisconnectByUserAsync().WaitAsync(StepTimeout);
        release.TrySetResult();

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.ProtocolMismatch, result.ErrorKind);
        Assert.False(runtimeAtRestore);
        Assert.Null(_registry.ActiveGatewayId);
        _manager.SharedTokenObservationReacquire = null;
        bool? followUpRuntime = null;
        var followUp = _manager.ConnectWithSharedTokenAsync(
            "wss://later.example",
            "later-token",
            sshTunnel: null,
            onGatewayCommitted: (_, _) =>
            {
                followUpRuntime = _manager.StartRuntimeWithCommittedSettings;
                return Task.CompletedTask;
            });
        await WaitUntilAsync(() =>
            followUpRuntime.HasValue &&
            _factory.CreatedClients.Count >= 2);
        _factory.CreatedClients[^1].SimulateAuthFailed("gateway token mismatch");
        await followUp.WaitAsync(StepTimeout);
        Assert.True(followUpRuntime);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SettingsCleanupFailureReportsTheOldAddress()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a",
            SshTunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791)
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://new.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: null,
            onRejectedSettingsCleared: _ => throw new IOException("settings.json could not be written"));
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        var replacementId = _registry.ActiveGatewayId;
        Assert.NotNull(replacementId);
        _registry.Remove(replacementId);
        _registry.SetActive(null);
        _registry.Save();
        await _manager.DisconnectByUserAsync().WaitAsync(StepTimeout);

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Contains("stopped or replaced", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("could not be cleared", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("reconnect to a saved Gateway", result.ErrorMessage, StringComparison.Ordinal);
        Assert.False(result.GatewayCommitted);
        Assert.Null(_registry.ActiveGatewayId);
        Assert.NotNull(_registry.GetById("gw-a")?.SshTunnel);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_CallerCancelDuringGracefulCloseReleasesTheConnection()
    {
        using var server = new CloseWithholdingWebSocketServer();
        var url = $"ws://127.0.0.1:{server.Port}";
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = url,
            SharedGatewayToken = "old-shared"
        });
        _registry.SetActive("gw-1");
        _registry.Save();
        var identity = new DeviceIdentity(_registry.GetIdentityDirectory("gw-1"));
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "device-token");
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance)
        {
            SharedTokenValidationBudget = TimeSpan.FromMilliseconds(200)
        };
        using var cancellation = new CancellationTokenSource();
        var attempt = manager.ConnectWithSharedTokenAsync(
            url,
            "accepted-token",
            sshTunnel: null,
            onGatewayCommitted: null,
            cancellationToken: cancellation.Token);
        await server.UpgradeCompleted.WaitAsync(StepTimeout);
        await server.CloseFrameReceived.WaitAsync(StepTimeout);
        cancellation.Cancel();
        await server.PeerDisconnected.WaitAsync(StepTimeout);

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Contains("cancelled before it saved", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(manager.IsManualGatewayLifecycleInProgress);
        var followUp = manager.ConnectWithSharedTokenAsync("wss://other.example", "later-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
        var followUpResult = await followUp.WaitAsync(StepTimeout);
        Assert.Equal(SetupCodeOutcome.ConnectionFailed, followUpResult.Outcome);
        Assert.False(followUpResult.GatewayCommitted);
        Assert.Contains("gateway token mismatch", followUpResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class CloseWithholdingWebSocketServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource _upgraded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _closeFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Port { get; }
        public Task UpgradeCompleted => _upgraded.Task;
        public Task CloseFrameReceived => _closeFrame.Task;
        public Task PeerDisconnected => _disconnected.Task;

        public CloseWithholdingWebSocketServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                var tcp = await _listener.AcceptTcpClientAsync(_cts.Token);
                _ = HandleAsync(tcp);
            }
            catch { /* torn down with the test */ }
        }

        private async Task HandleAsync(TcpClient tcp)
        {
            try
            {
                var stream = tcp.GetStream();
                var buf = new byte[16384];
                var sb = new StringBuilder();
                while (!sb.ToString().Contains("\r\n\r\n"))
                {
                    var n = await stream.ReadAsync(buf, _cts.Token);
                    if (n <= 0)
                        return;
                    sb.Append(Encoding.ASCII.GetString(buf, 0, n));
                }
                var key = sb.ToString().Split("\r\n")
                    .FirstOrDefault(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                    ?.Split(':', 2)[1].Trim();
                var accept = Convert.ToBase64String(SHA1.HashData(
                    Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                var response = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n" +
                    "Connection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), _cts.Token);
                _upgraded.TrySetResult();
                while (await ReadFrameAsync(stream))
                {
                }
            }
            catch { /* the peer abort ends the read */ }
            finally
            {
                _disconnected.TrySetResult();
                try { tcp.Dispose(); } catch { }
            }
        }

        private async Task<bool> ReadFrameAsync(NetworkStream stream)
        {
            var header = new byte[2];
            if (!await ReadExactAsync(stream, header))
                return false;
            var opcode = header[0] & 0x0F;
            var masked = (header[1] & 0x80) != 0;
            var length = header[1] & 0x7F;
            if (length == 126)
            {
                var extended = new byte[2];
                if (!await ReadExactAsync(stream, extended))
                    return false;
                length = (extended[0] << 8) | extended[1];
            }
            else if (length == 127)
            {
                return false;
            }
            if (masked && !await ReadExactAsync(stream, new byte[4]))
                return false;
            if (length > 0 && !await ReadExactAsync(stream, new byte[length]))
                return false;
            if (opcode == 8)
                _closeFrame.TrySetResult();
            return true;
        }

        private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset));
                if (read == 0)
                    return false;
                offset += read;
            }
            return true;
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _disconnected.TrySetResult();
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_LiveNetworkDenialKeepsTheOwnershipDiagnosis()
    {
        SetupNativeGateway();
        _registry.AddOrUpdate(_registry.GetById("native")! with { BootstrapToken = "boot-token" });
        _registry.Save();
        FakeNativeGatewayRuntime? runtime = null;
        runtime = new FakeNativeGatewayRuntime
        {
            BeforeInspect = () =>
            {
                if (runtime!.InspectCount >= 1)
                {
                    runtime.Kind = GatewayEndpointProvenanceKind.UnknownListener;
                    runtime.FailureReason = GatewayEndpointProvenanceFailureReason.ProcessIdentityUnavailable;
                    runtime.Detail = "Native Gateway endpoint ownership could not be verified. Credentials were not sent.";
                }
            },
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync("ws://127.0.0.1:18789", "rejected-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DataClient.HandshakeAuthorizationAsync is not null);
        var client = Assert.Single(_factory.CreatedClients);
        await client.DataClient.HandshakeAuthorizationAsync!(CancellationToken.None);
        client.SimulateConnectionFailure(GatewayErrorKind.Network);

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.Network, result.ErrorKind);
        Assert.True(result.GatewayCommitted);
        Assert.Contains("could not verify which Gateway answered", result.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("Credentials were not sent", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal("rejected-token", _registry.GetById("native")?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_TerminalReconnectDenialSettlesAdmission()
    {
        SetupNativeGateway();
        _registry.AddOrUpdate(_registry.GetById("native")! with { BootstrapToken = "boot-token" });
        _registry.Save();
        var maintenance = new NativeGatewayMaintenanceNotice(
            "older", [new NativeGatewayMaintenanceStore("state", 1, 2)], "repair");
        var maintenanceError = new NativeGatewayMaintenanceException(
            maintenance, new NativeGatewayRecoveryCapabilities(1, true, "1.0"));
        var denyReconnect = 0;
        var runtime = new FakeNativeGatewayRuntime
        {
            BeforeInspect = () =>
            {
                if (Volatile.Read(ref denyReconnect) == 1)
                    throw maintenanceError;
            },
        };
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync("ws://127.0.0.1:18789", "rejected-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DataClient.ReconnectAuthorizationAsync is not null);
        Volatile.Write(ref denyReconnect, 1);
        var client = Assert.Single(_factory.CreatedClients);
        var authorization = await client.DataClient.ReconnectAuthorizationAsync!(CancellationToken.None);
        Assert.False(authorization.Allowed);
        client.SimulateConnectionFailure(GatewayErrorKind.Network);

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.Network, result.ErrorKind);
        Assert.True(result.GatewayCommitted);
        Assert.Equal(maintenanceError.Message, result.ErrorMessage);
        Assert.Same(maintenance, manager.CurrentSnapshot.GatewayMaintenance);
        Assert.Equal("rejected-token", _registry.GetById("native")?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SocketFailureThenSignatureExpiryStaysPending()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://validated.example",
            SharedGatewayToken = "old-shared",
            BootstrapToken = "boot-token"
        });
        _registry.SetActive("gw-1");
        _registry.Save();
        var identity = new DeviceIdentity(_registry.GetIdentityDirectory("gw-1"));
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "device-token");
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance)
        {
            SharedTokenValidator = (_, _, _, _) =>
                Task.FromResult(new SetupCodeResult(SetupCodeOutcome.Success))
        };
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync("wss://validated.example", "accepted-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        var client = _factory.CreatedClients[0];
        client.SimulateConnectionFailure(GatewayErrorKind.Network);
        client.SimulateAuthFailed("DEVICE_AUTH_SIGNATURE_EXPIRED: device signature expired");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.Success, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("accepted-token", _registry.GetById("gw-1")?.SharedGatewayToken);
        Assert.Null(_registry.GetById("gw-1")?.BootstrapToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_DisconnectAfterAcceptedReplacementKeepsIt()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "ws://127.0.0.1:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            BootstrapToken = "boot-token"
        });
        _registry.SetActive("gw-1");
        _registry.Save();
        var identity = new DeviceIdentity(_registry.GetIdentityDirectory("gw-1"));
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "device-token");
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var phase = 0;
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            endpointProvenanceProbe: async (_, _) =>
            {
                if (Volatile.Read(ref phase) == 1)
                {
                    blocked.TrySetResult();
                    await hold.Task.ConfigureAwait(false);
                }

                return new GatewayEndpointProvenance(
                    GatewayEndpointProvenanceKind.ExpectedManagedGateway, 18789);
            })
        {
            SharedTokenValidator = (_, _, _, _) =>
                Task.FromResult(new SetupCodeResult(SetupCodeOutcome.Success))
        };
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync("ws://127.0.0.1:18789", "accepted-token");
        await WaitUntilAsync(() => _factory.CreatedClients.Count == 1);
        Volatile.Write(ref phase, 1);
        _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
        await blocked.Task.WaitAsync(StepTimeout);
        var disconnect = manager.DisconnectByUserAsync();
        Volatile.Write(ref phase, 0);
        hold.TrySetResult();
        await disconnect.WaitAsync(StepTimeout);

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.True(result.GatewayCommitted);
        Assert.Equal("accepted-token", _registry.GetById("gw-1")?.SharedGatewayToken);
        Assert.Null(_registry.GetById("gw-1")?.BootstrapToken);
        Assert.Null(manager.OperatorClient);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_ValidatedTokenStillReportsLiveProtocolFailure()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://validated.example",
            SharedGatewayToken = "old-shared",
            BootstrapToken = "boot-token"
        });
        _registry.SetActive("gw-1");
        _registry.Save();
        var identity = new DeviceIdentity(_registry.GetIdentityDirectory("gw-1"));
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "device-token");
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance)
        {
            SharedTokenValidator = (_, _, _, _) =>
                Task.FromResult(new SetupCodeResult(SetupCodeOutcome.Success))
        };
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync("wss://validated.example", "accepted-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        var client = _factory.CreatedClients[0];
        client.SimulateProtocolCompatibility(GatewayProtocolCompatibility.FromGatewayExpectation(2, 2));
        client.SimulateConnectionFailure(GatewayErrorKind.ProtocolMismatch);

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.ProtocolMismatch, result.ErrorKind);
        Assert.True(result.GatewayCommitted);
        Assert.Contains("older", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("accepted-token", _registry.GetById("gw-1")?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_UnconfirmedRecoveryKeepsTheSettingsError()
    {
        var time = new ManualTimeProvider();
        var timers = 0;
        time.TimerScheduled += _ => Interlocked.Increment(ref timers);
        await using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance, credentialHandoffTimeProvider: time);
        SetupGateway("gw-1", "wss://test1");
        _registry.AddOrUpdate(_registry.GetById("gw-1")! with { BootstrapToken = "boot-token" });
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "prior", false, CredentialResolver.SourceSharedGatewayToken);
        await manager.ConnectAsync("gw-1");
        Assert.Single(_factory.CreatedClients).SimulateHandshake();
        await WaitUntilAsync(() => manager.CurrentSnapshot.OperatorState == RoleConnectionState.Connected);
        var commits = 0;
        var attempt = manager.ConnectWithSharedTokenAsync(
            "wss://new.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: (_, _) =>
            {
                commits++;
                if (commits > 1)
                    throw new InvalidOperationException("settings file changed");
                return Task.CompletedTask;
            });
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 2 &&
            _factory.CreatedClients[1].DialFirstCalls >= 1);
        var timersBeforeRejection = Volatile.Read(ref timers);
        _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
        await WaitUntilAsync(() => attempt.IsCompleted || Volatile.Read(ref timers) > timersBeforeRejection);
        if (!attempt.IsCompleted)
            time.Advance(TimeSpan.FromSeconds(16));

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Contains("not restored", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("could not be confirmed", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RenamedPreviousGatewayStillDropsRejectedRow()
    {
        SetupGateway("gw-1", "wss://test1");
        _registry.AddOrUpdate(new GatewayRecord { Id = "gw-3", Url = "wss://kept.example", FriendlyName = "Kept" });
        _registry.SetActive("gw-1");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://new.example", "rejected-token");
        await WaitUntilAsync(() => _registry.FindByUrl("wss://new.example") is not null);
        var writer = new GatewayRegistry(_tempDir);
        writer.Load();
        var previous = writer.GetById("gw-1");
        Assert.NotNull(previous);
        writer.AddOrUpdate(previous with { FriendlyName = "Renamed" });
        writer.SetActive("gw-3");
        writer.Save();
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-3", _registry.ActiveGatewayId);
        Assert.Null(_registry.FindByUrl("wss://new.example"));
        Assert.Equal("Renamed", _registry.GetById("gw-1")?.FriendlyName);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RenamedPreviousRowStillClearsRejectedSelection()
    {
        SetupGateway("gw-1", "wss://test1");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://new.example", "rejected-token");
        await WaitUntilAsync(() => _registry.FindByUrl("wss://new.example") is not null);
        var writer = new GatewayRegistry(_tempDir);
        writer.Load();
        var previous = writer.GetById("gw-1");
        Assert.NotNull(previous);
        writer.AddOrUpdate(previous with { FriendlyName = "Renamed" });
        writer.SetActive(writer.FindByUrl("wss://new.example")!.Id);
        writer.Save();
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-1", _registry.ActiveGatewayId);
        Assert.Equal("Renamed", _registry.GetById("gw-1")?.FriendlyName);
        Assert.Null(_registry.FindByUrl("wss://new.example"));
    }

    [Fact]
    public void SaveActiveCandidate_CancelledTokenDoesNotPublish()
    {
        var previous = _registry.GetSnapshot();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() => _registry.SaveActiveCandidate(
            previous, new GatewayRecord { Id = "new", Url = "wss://new.example" }, cancelled.Token));

        Assert.Null(_registry.FindByUrl("wss://new.example"));
    }

    [Fact]
    public void SaveActiveCandidate_CancelDuringStagingDoesNotPublish()
    {
        SetupGateway("gw-1", "wss://test1");
        _registry.Save();
        var published = Path.Combine(_tempDir, "gateways.json");
        var before = File.ReadAllText(published);
        using var cancel = new CancellationTokenSource();
        var files = new CancelOnWriteFileSystem(RealFileSystem.Instance, cancel);
        var registry = new GatewayRegistry(_tempDir, files);
        registry.Load();

        Assert.Throws<OperationCanceledException>(() => registry.SaveActiveCandidate(
            registry.GetSnapshot(),
            new GatewayRecord { Id = "new", Url = "wss://new.example" },
            cancel.Token));

        Assert.False(files.Moved);
        Assert.Null(registry.FindByUrl("wss://new.example"));
        Assert.Equal("gw-1", registry.ActiveGatewayId);
        Assert.Equal(before, File.ReadAllText(published));
    }

    [Fact]
    public void SaveActiveCandidate_PastDeadlineDoesNotPublishEvenIfTheTokenIsLive()
    {
        SetupGateway("gw-1", "wss://test1");
        _registry.Save();
        var published = Path.Combine(_tempDir, "gateways.json");
        var before = File.ReadAllText(published);
        var registry = new GatewayRegistry(_tempDir, RealFileSystem.Instance);
        registry.Load();

        Assert.Throws<OperationCanceledException>(() => registry.SaveActiveCandidate(
            registry.GetSnapshot(),
            new GatewayRecord { Id = "new", Url = "wss://new.example" },
            CancellationToken.None,
            DateTimeOffset.UtcNow.AddMinutes(-1)));
        Assert.Null(registry.FindByUrl("wss://new.example"));
        Assert.Equal("gw-1", registry.ActiveGatewayId);
        Assert.Equal(before, File.ReadAllText(published));
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_EarlierStopDoesNotBlockPreviousRecovery()
    {
        SetupGateway("gw-a", "wss://a.example");
        _registry.AddOrUpdate(new GatewayRecord { Id = "gw-b", Url = "wss://b.example" });
        _registry.SetActive("gw-a");
        _registry.Save();
        _manager.SetGatewayConnectionIntent("gw-b", shouldBeConnected: false);
        _resolver.OperatorCredential = new GatewayCredential(
            "prior", false, CredentialResolver.SourceSharedGatewayToken);
        await _manager.ConnectAsync("gw-a");
        Assert.Single(_factory.CreatedClients).SimulateHandshake();
        await WaitUntilAsync(() => _manager.CurrentSnapshot.OperatorState == RoleConnectionState.Connected);

        var attempt = _manager.ConnectWithSharedTokenAsync("wss://b.example", "rejected-token");
        await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
        var recovery = Task.Run(async () =>
        {
            await WaitUntilAsync(() => _factory.CreatedClients.Count >= 3);
            _factory.CreatedClients[2].SimulateHandshake();
        });
        _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);
        await recovery.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-a", _registry.ActiveGatewayId);
        Assert.Equal(RoleConnectionState.Connected, _manager.CurrentSnapshot.OperatorState);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_EditedPreviousSshStillDropsRejectedCandidate()
    {
        var tunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791);
        SetupGateway("gw-1", "wss://test1");
        var saved = _registry.GetById("gw-1")!;
        _registry.AddOrUpdate(saved with { SshTunnel = tunnel });
        _registry.SetActive("gw-1");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://new.example", "rejected-token");
        await WaitUntilAsync(() => _registry.FindByUrl("wss://new.example") is not null);
        var writer = new GatewayRegistry(_tempDir);
        writer.Load();
        writer.AddOrUpdate(writer.GetById("gw-1")! with { SshTunnel = tunnel with { LocalPort = 18792 } });
        writer.SetActive(writer.FindByUrl("wss://new.example")!.Id);
        writer.Save();
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-1", _registry.ActiveGatewayId);
        Assert.Equal(18792, _registry.GetById("gw-1")?.SshTunnel?.LocalPort);
        Assert.Null(_registry.FindByUrl("wss://new.example"));
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RemovedPreviousGatewayDoesNotRestoreItsSettings()
    {
        var tunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791);
        SetupGateway("gw-1", "wss://test1");
        _registry.AddOrUpdate(_registry.GetById("gw-1")! with { SshTunnel = tunnel });
        _registry.SetActive("gw-1");
        _registry.Save();
        var restoredSettings = false;
        var clearedSettings = false;
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://new.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: null,
            onNoActiveGateway: _ =>
            {
                restoredSettings = true;
                return Task.CompletedTask;
            },
            onRejectedSettingsCleared: _ =>
            {
                clearedSettings = true;
                return Task.CompletedTask;
            });
        await WaitUntilAsync(() => _registry.FindByUrl("wss://new.example") is not null);
        var writer = new GatewayRegistry(_tempDir);
        writer.Load();
        writer.RemoveAndSave("gw-1");
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.False(restoredSettings);
        Assert.True(clearedSettings);
        Assert.Null(_registry.ActiveGatewayId);
        Assert.Null(_registry.GetById("gw-1"));
        Assert.Null(_registry.FindByUrl("wss://new.example"));
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_TextRateLimitKeepsCandidate()
    {
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://test1", "pending");
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("too many failed authentication attempts");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.RateLimited, result.ErrorKind);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("pending", _registry.GetActive()?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SettingsConflictKeepsRestoredCredentials()
    {
        SetupGateway("gw-1", "wss://test1");
        _registry.AddOrUpdate(new GatewayRecord { Id = "gw-1", Url = "wss://test1", SharedGatewayToken = "old-shared" });
        _registry.AddOrUpdate(new GatewayRecord { Id = "gw-3", Url = "wss://kept.example" });
        _registry.SetActive("gw-1");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var commits = 0;
        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://test1",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: (_, _) =>
            {
                commits++;
                if (commits > 1)
                    throw new InvalidOperationException("settings belong to a newer gateway");
                return Task.CompletedTask;
            });
        await WaitUntilAsync(() => _factory.CreatedClients.Count == 1);
        var writer = new GatewayRegistry(_tempDir);
        writer.Load();
        writer.SetActive("gw-3");
        writer.Save();
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-3", _registry.ActiveGatewayId);
        Assert.Equal("old-shared", _registry.GetById("gw-1")?.SharedGatewayToken);
        Assert.DoesNotContain("still active", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not restored", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SameGatewaySettingsConflictKeepsRestoredCredentials()
    {
        var tunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test1",
            BootstrapToken = "boot-token",
            SshTunnel = tunnel
        });
        _registry.SetActive("gw-1");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var commits = 0;
        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://test1",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: (_, _) =>
            {
                commits++;
                if (commits > 1)
                    throw new InvalidOperationException("settings file changed");
                return Task.CompletedTask;
            });
        await WaitUntilAsync(() => _factory.CreatedClients.Count == 1);
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        var restored = _registry.GetById("gw-1");
        Assert.Equal("gw-1", _registry.ActiveGatewayId);
        Assert.Null(restored?.SharedGatewayToken);
        Assert.Equal("boot-token", restored?.BootstrapToken);
        Assert.Equal(tunnel, restored?.SshTunnel);
        Assert.Contains("not restored", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("still active", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_UnverifiedListenerBeforeDispatchKeepsCandidate()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "ws://127.0.0.1:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            BootstrapToken = "boot-token"
        });
        _registry.SetActive("gw-1");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);

        var result = await _manager.ConnectWithSharedTokenAsync("ws://127.0.0.1:18789", "rejected-token");

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, result.ErrorKind);
        Assert.True(result.GatewayCommitted);
        Assert.Contains("could not be verified", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_factory.CreatedClients);
        Assert.Equal("rejected-token", _registry.GetById("gw-1")?.SharedGatewayToken);
        Assert.Null(_registry.GetById("gw-1")?.BootstrapToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_ListenerLostAtChallengeKeepsCandidate()
    {
        var provenance = new GatewayEndpointProvenance(
            GatewayEndpointProvenanceKind.ExpectedManagedGateway, 18789);
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            endpointProvenanceProbe: (_, _) => Task.FromResult(provenance));
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "ws://127.0.0.1:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            BootstrapToken = "boot-token"
        });
        _registry.SetActive("gw-1");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync("ws://127.0.0.1:18789", "rejected-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DataClient.HandshakeAuthorizationAsync is not null);
        provenance = new GatewayEndpointProvenance(
            GatewayEndpointProvenanceKind.UnknownListener,
            18789,
            Detail: "listener changed during challenge");
        var client = Assert.Single(_factory.CreatedClients);
        var authorization = await client.DataClient.HandshakeAuthorizationAsync!(CancellationToken.None);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, authorization.FailureKind);
        client.SimulateConnectionFailure(GatewayErrorKind.LocalPortConflict);

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, result.ErrorKind);
        Assert.True(result.GatewayCommitted);
        Assert.Contains("listener changed during challenge", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal("rejected-token", _registry.GetById("gw-1")?.SharedGatewayToken);
        Assert.Null(_registry.GetById("gw-1")?.BootstrapToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RemoveBeforeConnectClearsAttemptSettings()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var cleanups = 0;
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var result = await _manager.ConnectWithSharedTokenAsync(
            "wss://new.example",
            "accepted-token",
            sshTunnel: null,
            onGatewayCommitted: (saved, _) =>
            {
                _registry.Remove(saved.Id);
                _registry.SetActive(null);
                _registry.Save();
                return Task.CompletedTask;
            },
            onRejectedSettingsCleared: _ =>
            {
                cleanups++;
                return Task.CompletedTask;
            }).WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.True(result.SelectionCleanupSettled);
        Assert.Equal(1, cleanups);
        Assert.Null(_registry.ActiveGatewayId);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_InWindowReceiptSettlesBeforePending()
    {
        var time = new ManualTimeProvider();
        var timerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        time.TimerScheduled += _ => timerReady.TrySetResult();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observerWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            credentialHandoffTimeProvider: time)
        {
            BeforeSharedTokenAuthenticationLease = async () =>
            {
                blocked.TrySetResult();
                await hold.Task.ConfigureAwait(false);
            },
            SharedTokenReceiptWaitStarted = () => observerWaiting.TrySetResult()
        };
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync("wss://new.example", "rejected-token");
        await timerReady.Task.WaitAsync(StepTimeout);
        time.Advance(TimeSpan.FromSeconds(14), releaseTimers: false);
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");
        await blocked.Task.WaitAsync(StepTimeout);
        time.Advance(TimeSpan.FromSeconds(2), releaseTimers: false);
        time.ReleaseDueTimers();
        await observerWaiting.Task.WaitAsync(StepTimeout);
        hold.TrySetResult();

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-a", _registry.ActiveGatewayId);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
        Assert.Null(_registry.GetById("gw-a")?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_DisconnectBeforeAuthHandlerStillRollsBack()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observerWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance)
        {
            BeforeSharedTokenAuthenticationLease = async () =>
            {
                blocked.TrySetResult();
                await hold.Task.ConfigureAwait(false);
            },
            SharedTokenReceiptWaitStarted = () => observerWaiting.TrySetResult()
        };
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        string? lastPublishedGatewayId = null;
        manager.StateChanged += (_, snapshot) => lastPublishedGatewayId = snapshot.GatewayId;
        var attempt = manager.ConnectWithSharedTokenAsync("wss://new.example", "rejected-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
        await blocked.Task.WaitAsync(StepTimeout);
        await manager.DisconnectByUserAsync().WaitAsync(StepTimeout);
        await observerWaiting.Task.WaitAsync(StepTimeout);
        hold.TrySetResult();

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-a", _registry.ActiveGatewayId);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
        Assert.Null(manager.OperatorClient);
        Assert.Equal("gw-a", lastPublishedGatewayId);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_PendingHandshakeDoesNotBlockGatewaySwitch()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var attempt = _manager.ConnectWithSharedTokenAsync("wss://new.example", "pending-token");
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            await _manager.SwitchGatewayAsync("gw-a").WaitAsync(StepTimeout);
            Assert.Equal("gw-a", _registry.ActiveGatewayId);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await attempt.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_OverlappingReplacementRestoresTheOriginalGateway()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-x",
            Url = "wss://extra.example",
            BootstrapToken = "boot-x"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        await _manager.ConnectAsync("gw-a");
        Assert.Single(_factory.CreatedClients).SimulateHandshake();
        await WaitUntilAsync(() => _manager.CurrentSnapshot.OperatorState == RoleConnectionState.Connected);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync("wss://first.example", "first-token");
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 2 &&
                _factory.CreatedClients[1].DialFirstCalls >= 1);
            _registry.Remove("gw-x");
            _registry.Save();
            var second = _manager.ConnectWithSharedTokenAsync("wss://second.example", "second-token");
            await WaitUntilAsync(() => _factory.CreatedClients.Count == 3);
            var clientsBeforeSecondRollback = _factory.CreatedClients.Count;
            _factory.CreatedClients[2].SimulateAuthFailed("gateway token mismatch");
            var finishingSecond = second;
            var pumpSecondRecovery = Task.Run(async () =>
            {
                while (!finishingSecond.IsCompleted)
                {
                    if (_factory.CreatedClients.Count > clientsBeforeSecondRollback)
                    {
                        _factory.CreatedClients[^1].SimulateHandshake();
                        return;
                    }
                    await Task.Delay(15); // test-timing-exception: handshake the recovery client after the rollback creates it
                }
            });
            var secondResult = await finishingSecond.WaitAsync(StepTimeout);
            await pumpSecondRecovery.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            Assert.Equal("gw-a", _registry.ActiveGatewayId);
            Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
            Assert.Null(_registry.GetById("gw-x"));
            await WaitUntilAsync(() =>
                _manager.CurrentSnapshot.OperatorState == RoleConnectionState.Connected &&
                _manager.CurrentSnapshot.GatewayId == "gw-a");
            var clientsBeforeFirstRollback = _factory.CreatedClients.Count;
            _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
            var finishingFirst = first;
            var pumpRecovery = Task.Run(async () =>
            {
                while (!finishingFirst.IsCompleted)
                {
                    if (_factory.CreatedClients.Count > clientsBeforeFirstRollback)
                    {
                        _factory.CreatedClients[^1].SimulateHandshake();
                        return;
                    }
                    await Task.Delay(15); // test-timing-exception: handshake the recovery client after the rollback creates it
                }
            });
            await finishingFirst.WaitAsync(StepTimeout);
            await pumpRecovery.WaitAsync(StepTimeout);
            Assert.Null(_registry.GetById("gw-x"));
            Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
            Assert.Equal("gw-a", _manager.CurrentSnapshot.GatewayId);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SameUrlSupersessionKeepsTheOriginalBaseline()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync("wss://old.example", "first-token");
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            var second = _manager.ConnectWithSharedTokenAsync("wss://old.example", "second-token");
            await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await first.WaitAsync(StepTimeout);
            var third = _manager.ConnectWithSharedTokenAsync("wss://old.example", "third-token");
            await WaitUntilAsync(() => _factory.CreatedClients.Count == 3);
            _factory.CreatedClients[2].SimulateAuthFailed("gateway token mismatch");
            var thirdResult = await third.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, thirdResult.Outcome);
            Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
            Assert.Null(_registry.GetById("gw-a")?.SharedGatewayToken);
            _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
            await second.WaitAsync(StepTimeout);
            Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SameUrlDisplayNameSurvivesRejectedRetry()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            FriendlyName = "Old name",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync("wss://old.example", "first-token");
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            var renamed = _registry.GetById("gw-a")! with { FriendlyName = "New name" };
            _registry.AddOrUpdate(renamed);
            _registry.Save();
            var second = _manager.ConnectWithSharedTokenAsync("wss://old.example", "rejected-token");
            await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
            _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
            var secondResult = await second.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            Assert.Equal("New name", _registry.GetById("gw-a")?.FriendlyName);
            Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
            Assert.Null(_registry.GetById("gw-a")?.SharedGatewayToken);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await first.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_UnchangedTokenRetryDoesNotRestoreRemovedGateway()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            SharedGatewayToken = "kept-token"
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-x",
            Url = "wss://extra.example",
            BootstrapToken = "boot-x"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync("wss://first.example", "first-token");
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            _registry.Remove("gw-x");
            _registry.Save();
            var second = _manager.ConnectWithSharedTokenAsync("wss://old.example", "kept-token");
            await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
            _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
            var secondResult = await second.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            Assert.Null(_registry.GetById("gw-x"));
            Assert.Equal("kept-token", _registry.GetById("gw-a")?.SharedGatewayToken);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await first.WaitAsync(StepTimeout);
            Assert.Null(_registry.GetById("gw-x"));
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_AdmittedReplacementIsNotTheNextRollbackBaseline()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reacquireCount = 0;
        _manager.SharedTokenObservationReacquire = async () =>
        {
            if (Interlocked.Increment(ref reacquireCount) != 1)
                return;
            entered.TrySetResult();
            await release.Task;
        };
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync("wss://admitted.example", "admitted-token");
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            _factory.CreatedClients[0].SimulateHandshake();
            await entered.Task.WaitAsync(StepTimeout);
            var second = _manager.ConnectWithSharedTokenAsync("wss://later.example", "rejected-token");
            await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
            var clientsBeforeRollback = _factory.CreatedClients.Count;
            _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
            var finishingSecond = second;
            var pumpRecovery = Task.Run(async () =>
            {
                while (!finishingSecond.IsCompleted)
                {
                    if (_factory.CreatedClients.Count > clientsBeforeRollback)
                    {
                        _factory.CreatedClients[^1].SimulateHandshake();
                        return;
                    }
                    await Task.Delay(15); // test-timing-exception: handshake the recovery client after the rollback creates it
                }
            });
            var secondResult = await finishingSecond.WaitAsync(StepTimeout);
            await pumpRecovery.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            Assert.Equal("admitted-token", _registry.FindByUrl("wss://admitted.example")?.SharedGatewayToken);
            Assert.NotEqual("gw-a", _registry.ActiveGatewayId);
            release.TrySetResult();
            await first.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SettingsFailureLeavesThePendingAttempt()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var writes = 0;
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync(
                "wss://first.example",
                "first-token",
                sshTunnel: null,
                onGatewayCommitted: (_, _) => Task.CompletedTask);
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            var second = _manager.ConnectWithSharedTokenAsync(
                "wss://second.example",
                "second-token",
                sshTunnel: null,
                onGatewayCommitted: (_, _) =>
                {
                    writes++;
                    throw new InvalidOperationException("settings failed");
                });
            var secondResult = await second.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            Assert.Equal(1, writes);
            Assert.NotNull(_registry.FindByUrl("wss://first.example"));
            Assert.Null(_registry.FindByUrl("wss://second.example"));
            Assert.Same(_factory.CreatedClients[0].DataClient, _manager.OperatorClient);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            var firstResult = await first.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, firstResult.Outcome);
            Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SameUrlRetryRestoresTheSavedTunnel()
    {
        var tunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            FriendlyName = "Old name",
            BootstrapToken = "boot-a",
            SshTunnel = tunnel
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync("wss://old.example", "first-token", sshTunnel: null);
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            var renamed = _registry.GetById("gw-a")! with { FriendlyName = "New name" };
            _registry.AddOrUpdate(renamed);
            _registry.Save();
            var second = _manager.ConnectWithSharedTokenAsync("wss://old.example", "rejected-token", sshTunnel: null);
            await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
            _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
            var secondResult = await second.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            var saved = _registry.GetById("gw-a");
            Assert.Equal("New name", saved?.FriendlyName);
            Assert.Equal(tunnel, saved?.SshTunnel);
            Assert.Equal("boot-a", saved?.BootstrapToken);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await first.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_PendingRetryRemovesARowThatWasNotSaved()
    {
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync("wss://new.example", "first-token");
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            var second = _manager.ConnectWithSharedTokenAsync("wss://new.example", "rejected-token");
            await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
            _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
            var secondResult = await second.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            Assert.Null(_registry.FindByUrl("wss://new.example"));
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await first.WaitAsync(StepTimeout);
            Assert.Null(_registry.FindByUrl("wss://new.example"));
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_PairingRequiredStopsTheOldRollbackBaseline()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reacquireCount = 0;
        _manager.SharedTokenObservationReacquire = async () =>
        {
            if (Interlocked.Increment(ref reacquireCount) != 1)
                return;
            entered.TrySetResult();
            await release.Task;
        };
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync("wss://pairing.example", "pairing-token");
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            var client = _factory.CreatedClients[0].DataClient;
            var pairing = typeof(OpenClawGatewayClient).GetField(
                nameof(OpenClawGatewayClient.PairingRequired), BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsType<EventHandler<string?>>(pairing?.GetValue(client)).Invoke(client, "request");
            await entered.Task.WaitAsync(StepTimeout);
            var second = _manager.ConnectWithSharedTokenAsync("wss://later.example", "rejected-token");
            await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
            _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
            var secondResult = await second.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            Assert.Equal("pairing-token", _registry.FindByUrl("wss://pairing.example")?.SharedGatewayToken);
            Assert.NotEqual("gw-a", _registry.ActiveGatewayId);
            release.TrySetResult();
            await first.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SettingsCompensationFailureKeepsTheSavedSelection()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync(
                "wss://first.example",
                "first-token",
                sshTunnel: null,
                onGatewayCommitted: (_, _) => Task.CompletedTask);
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            GatewayRecord? settingsRecord = null;
            var settingsWrites = 0;
            var second = _manager.ConnectWithSharedTokenAsync(
                "wss://second.example",
                "second-token",
                sshTunnel: null,
                onGatewayCommitted: (saved, _) =>
                {
                    settingsWrites++;
                    if (settingsWrites == 1)
                    {
                        var selected = _registry.GetById(_registry.ActiveGatewayId!)!;
                        _registry.AddOrUpdate(selected with { FriendlyName = "changed during save" });
                        _registry.Save();
                        throw new InvalidOperationException("settings failed");
                    }
                    settingsRecord = saved;
                    return Task.CompletedTask;
                });
            var secondResult = await second.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            Assert.True(secondResult.GatewayCommitted);
            var savedSecond = _registry.FindByUrl("wss://second.example");
            Assert.Equal("second-token", savedSecond?.SharedGatewayToken);
            Assert.Equal(savedSecond?.Id, _registry.ActiveGatewayId);
            Assert.Equal(savedSecond?.Id, settingsRecord?.Id);
            Assert.NotSame(_factory.CreatedClients[0].DataClient, _manager.OperatorClient);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await first.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SameUrlCompensationKeepsTheSavedCredential()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync(
                "wss://old.example",
                "first-token",
                sshTunnel: null,
                onGatewayCommitted: (_, _) => Task.CompletedTask);
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            GatewayRecord? settingsRecord = null;
            var settingsWrites = 0;
            var second = _manager.ConnectWithSharedTokenAsync(
                "wss://old.example",
                "second-token",
                sshTunnel: null,
                onGatewayCommitted: (saved, _) =>
                {
                    settingsWrites++;
                    if (settingsWrites == 1)
                    {
                        var selected = _registry.GetById("gw-a")!;
                        _registry.AddOrUpdate(selected with { FriendlyName = "changed during save" });
                        _registry.Save();
                        throw new InvalidOperationException("settings failed");
                    }
                    settingsRecord = saved;
                    return Task.CompletedTask;
                });
            var secondResult = await second.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            Assert.True(secondResult.GatewayCommitted);
            Assert.Equal("second-token", _registry.GetById("gw-a")?.SharedGatewayToken);
            Assert.Equal("gw-a", settingsRecord?.Id);
            Assert.Equal("second-token", settingsRecord?.SharedGatewayToken);
            Assert.NotSame(_factory.CreatedClients[0].DataClient, _manager.OperatorClient);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await first.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_AdmissionDuringStagingKeepsTheAdmittedGateway()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync("wss://admitted.example", "admitted-token");
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            _manager.BeforeSharedTokenCandidatePublish = () =>
                _factory.CreatedClients[0].SimulateHandshake();
            var second = _manager.ConnectWithSharedTokenAsync(
                "wss://later.example",
                "rejected-token",
                sshTunnel: null,
                onGatewayCommitted: (_, _) => Task.CompletedTask);
            await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
            _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
            var secondResult = await second.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            var admitted = _registry.FindByUrl("wss://admitted.example");
            Assert.Equal("admitted-token", admitted?.SharedGatewayToken);
            Assert.Equal(admitted?.Id, _registry.ActiveGatewayId);
            Assert.Null(_registry.FindByUrl("wss://later.example"));
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await first.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
            _manager.BeforeSharedTokenCandidatePublish = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SecondRejectionRestoresThePendingGatewaysCredentials()
    {
        var tunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            FriendlyName = "Home",
            BootstrapToken = "boot-a",
            SshTunnel = tunnel
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync("wss://old.example", "first-token", sshTunnel: null);
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            var renamed = _registry.GetById("gw-a")! with { FriendlyName = "Renamed" };
            _registry.AddOrUpdate(renamed);
            _registry.Save();
            var second = _manager.ConnectWithSharedTokenAsync("wss://other.example", "rejected-token");
            await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
            _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
            var secondResult = await second.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            var saved = _registry.GetById("gw-a");
            Assert.Equal("gw-a", _registry.ActiveGatewayId);
            Assert.Equal("Renamed", saved?.FriendlyName);
            Assert.Equal("boot-a", saved?.BootstrapToken);
            Assert.Equal(tunnel, saved?.SshTunnel);
            Assert.Null(saved?.SharedGatewayToken);
            Assert.Null(_registry.FindByUrl("wss://other.example"));
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await first.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_IndependentCredentialEditSurvivesTheNextRejection()
    {
        var originalTunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791);
        var editedTunnel = new SshTunnelConfig("user", "edited-host", 22, 18792);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a",
            SshTunnel = originalTunnel
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync("wss://old.example", "first-token", sshTunnel: null);
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            var edited = _registry.GetById("gw-a")! with
            {
                SharedGatewayToken = "user-token",
                SshTunnel = editedTunnel
            };
            _registry.AddOrUpdate(edited);
            _registry.Save();
            var second = _manager.ConnectWithSharedTokenAsync("wss://other.example", "rejected-token");
            await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
            _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
            var secondResult = await second.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            var saved = _registry.GetById("gw-a");
            Assert.Equal("user-token", saved?.SharedGatewayToken);
            Assert.Equal(editedTunnel, saved?.SshTunnel);
            Assert.Null(_registry.FindByUrl("wss://other.example"));
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await first.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SameUrlRetryKeepsTheEditedCredential()
    {
        var editedTunnel = new SshTunnelConfig("user", "edited-host", 22, 18792);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a",
            SshTunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791)
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync("wss://old.example", "first-token", sshTunnel: null);
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            var edited = _registry.GetById("gw-a")! with
            {
                SharedGatewayToken = "user-token",
                SshTunnel = editedTunnel
            };
            _registry.AddOrUpdate(edited);
            _registry.Save();
            var second = _manager.ConnectWithSharedTokenAsync("wss://old.example", "rejected-token", sshTunnel: null);
            await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
            _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
            var secondResult = await second.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            var saved = _registry.GetById("gw-a");
            Assert.Equal("user-token", saved?.SharedGatewayToken);
            Assert.Equal(editedTunnel, saved?.SshTunnel);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await first.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_OtherUrlRetryKeepsTheEditedCredential()
    {
        var editedTunnel = new SshTunnelConfig("user", "edited-host", 22, 18792);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a",
            SshTunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791)
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync("wss://old.example", "first-token", sshTunnel: null);
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            var edited = _registry.GetById("gw-a")! with
            {
                SharedGatewayToken = "user-token",
                SshTunnel = editedTunnel
            };
            _registry.AddOrUpdate(edited);
            _registry.Save();
            var second = _manager.ConnectWithSharedTokenAsync(
                "wss://other.example",
                "user-token",
                sshTunnel: null);
            await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
            _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
            var secondResult = await second.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            var saved = _registry.GetById("gw-a");
            Assert.Equal("user-token", saved?.SharedGatewayToken);
            Assert.Equal(editedTunnel, saved?.SshTunnel);
            Assert.Equal("boot-a", saved?.BootstrapToken);
            Assert.Null(_registry.FindByUrl("wss://other.example"));
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await first.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SameTokenRetrySettingsFailureKeepsTheFirstWrite()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync(
                "wss://old.example",
                "shared-token",
                sshTunnel: null,
                onGatewayCommitted: (_, _) => Task.CompletedTask);
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            var settingsWrites = 0;
            var second = _manager.ConnectWithSharedTokenAsync(
                "wss://old.example",
                "shared-token",
                sshTunnel: null,
                onGatewayCommitted: (_, _) =>
                {
                    settingsWrites++;
                    if (settingsWrites == 1)
                        throw new InvalidOperationException("settings failed");
                    return Task.CompletedTask;
                });
            var secondResult = await second.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            Assert.False(secondResult.GatewayCommitted);
            Assert.Equal("shared-token", _registry.GetById("gw-a")?.SharedGatewayToken);
            var clientsBeforeThird = _factory.CreatedClients.Count;
            var third = _manager.ConnectWithSharedTokenAsync("wss://old.example", "third-token");
            await WaitUntilAsync(() => _factory.CreatedClients.Count > clientsBeforeThird);
            _factory.CreatedClients[^1].SimulateAuthFailed("gateway token mismatch");
            var thirdResult = await third.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, thirdResult.Outcome);
            Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
            Assert.Null(_registry.GetById("gw-a")?.SharedGatewayToken);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await first.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_AdmissionDuringSettingsKeepsTheAdmittedGateway()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        await _manager.ConnectAsync("gw-a");
        Assert.Single(_factory.CreatedClients).SimulateHandshake();
        await WaitUntilAsync(() => _manager.CurrentSnapshot.OperatorState == RoleConnectionState.Connected);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync("wss://admitted.example", "admitted-token");
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 2 &&
                _factory.CreatedClients[1].DialFirstCalls >= 1);
            var second = _manager.ConnectWithSharedTokenAsync(
                "wss://later.example",
                "rejected-token",
                sshTunnel: null,
                onGatewayCommitted: (_, _) =>
                {
                    _factory.CreatedClients[1].SimulateHandshake();
                    return Task.CompletedTask;
                });
            await WaitUntilAsync(() => _factory.CreatedClients.Count == 3);
            var clientsBeforeRollback = _factory.CreatedClients.Count;
            _factory.CreatedClients[2].SimulateAuthFailed("gateway token mismatch");
            var finishingSecond = second;
            var pumpRecovery = Task.Run(async () =>
            {
                while (!finishingSecond.IsCompleted)
                {
                    if (_factory.CreatedClients.Count > clientsBeforeRollback)
                    {
                        _factory.CreatedClients[^1].SimulateHandshake();
                        return;
                    }
                    await Task.Delay(15); // test-timing-exception: handshake the recovery client after the rollback creates it
                }
            });
            var secondResult = await finishingSecond.WaitAsync(StepTimeout);
            var admitted = _registry.FindByUrl("wss://admitted.example");
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            Assert.Equal(admitted?.Id, _registry.ActiveGatewayId);
            Assert.Equal("admitted-token", admitted?.SharedGatewayToken);
            Assert.Null(_registry.FindByUrl("wss://later.example"));
            Assert.Equal(RoleConnectionState.Connected, _manager.CurrentSnapshot.OperatorState);
            Assert.Equal(admitted?.Id, _manager.CurrentSnapshot.GatewayId);
            await pumpRecovery.WaitAsync(StepTimeout);
            _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
            await first.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SettingsCompensationUsesThePersistedSelection()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-disk",
            Url = "wss://disk.example",
            BootstrapToken = "boot-disk"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync(
                "wss://first.example",
                "first-token",
                sshTunnel: null,
                onGatewayCommitted: (_, _) => Task.CompletedTask);
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            GatewayRecord? followed = null;
            var writes = 0;
            var second = _manager.ConnectWithSharedTokenAsync(
                "wss://second.example",
                "second-token",
                sshTunnel: null,
                onGatewayCommitted: (saved, _) =>
                {
                    writes++;
                    if (writes == 1)
                    {
                        var disk = new GatewayRegistry(_tempDir);
                        disk.Load();
                        disk.SetActive("gw-disk");
                        disk.Save();
                        throw new InvalidOperationException("settings failed");
                    }
                    followed = saved;
                    throw new InvalidOperationException("follow failed");
                });
            var secondResult = await second.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            Assert.False(secondResult.GatewayCommitted);
            Assert.Contains("Saved settings could not follow the saved gateway.", secondResult.ErrorMessage, StringComparison.Ordinal);
            Assert.Equal("gw-disk", _registry.ActiveGatewayId);
            Assert.Equal("gw-disk", followed?.Id);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await first.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RemovalDuringRetrySettingsClearsInsteadOfRestoring()
    {
        var tunnel = new SshTunnelConfig("user", "tunnel-host", 22, 18791);
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a",
            SshTunnel = tunnel
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync(
                "wss://first.example",
                "first-token",
                sshTunnel: null,
                onGatewayCommitted: (_, _) => Task.CompletedTask);
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            var cleared = false;
            var restoredRemovedProfile = false;
            var second = _manager.ConnectWithSharedTokenAsync(
                "wss://second.example",
                "rejected-token",
                sshTunnel: null,
                onGatewayCommitted: (_, _) =>
                {
                    foreach (var id in _registry.GetAll().Select(record => record.Id).ToArray())
                        _registry.Remove(id);
                    _registry.SetActive(null);
                    _registry.Save();
                    throw new InvalidOperationException("settings failed");
                },
                onNoActiveGateway: _ =>
                {
                    restoredRemovedProfile = true;
                    return Task.CompletedTask;
                },
                onRejectedSettingsCleared: _ =>
                {
                    cleared = true;
                    return Task.CompletedTask;
                });
            var secondResult = await second.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            Assert.False(secondResult.GatewayCommitted);
            Assert.True(cleared);
            Assert.False(restoredRemovedProfile);
            Assert.Null(_registry.ActiveGatewayId);
            Assert.Empty(_registry.GetAll());
            Assert.Null(_registry.FindByUrl("wss://old.example"));
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await first.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_V2SignatureSwitchRemovesTheRejectedToken()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-switch",
            Url = "wss://switch.example",
            BootstrapToken = "boot-switch"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _manager.SharedTokenObservationReacquire = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var attempt = _manager.ConnectWithSharedTokenAsync("wss://new.example", "rejected-token");
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            _factory.CreatedClients[0].SimulateV2SignatureFallback();
            await WaitUntilAsync(() => _registry.FindByUrl("wss://new.example")?.RequiresV2Signature == true);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await entered.Task.WaitAsync(StepTimeout);
            await _manager.SwitchGatewayAsync("gw-switch").WaitAsync(StepTimeout);
            release.TrySetResult();

            var result = await attempt.WaitAsync(StepTimeout);

            Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
            Assert.Null(_registry.FindByUrl("wss://new.example"));
            Assert.Equal("gw-switch", _registry.ActiveGatewayId);
            Assert.NotNull(_manager.OperatorClient);
            Assert.Equal("gw-switch", _manager.CurrentSnapshot.GatewayId);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_BootstrapHelloOkDoesNotAdmitTheReplacement()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var connecting = _manager.ConnectAsync("gw-a");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var replacement = _manager.ConnectWithSharedTokenAsync(
                "wss://old.example",
                "rejected-token",
                sshTunnel: null,
                onGatewayCommitted: async (_, _) =>
                {
                    entered.TrySetResult();
                    await release.Task;
                });
            await entered.Task.WaitAsync(StepTimeout);
            _factory.CreatedClients[0].SimulateHandshake();
            release.TrySetResult();
            await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
            _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
            var result = await replacement.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
            Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
            Assert.Null(_registry.GetById("gw-a")?.SharedGatewayToken);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await connecting.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RenameKeepsTheDisplayNameAndRestoresBootstrap()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var attempt = _manager.ConnectWithSharedTokenAsync(
                "wss://old.example",
                "rejected-token",
                sshTunnel: null,
                onGatewayCommitted: (_, _) =>
                {
                    var row = _registry.GetById("gw-a")!;
                    _registry.AddOrUpdate(row with { FriendlyName = "renamed" });
                    _registry.Save();
                    return Task.CompletedTask;
                });
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            var result = await attempt.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
            Assert.Equal("renamed", _registry.GetById("gw-a")?.FriendlyName);
            Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
            Assert.Null(_registry.GetById("gw-a")?.SharedGatewayToken);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SwitchRestoresTheSavedRowWithoutReportingCommit()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-switch",
            Url = "wss://switch.example",
            BootstrapToken = "boot-switch"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _manager.SharedTokenObservationReacquire = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var attempt = _manager.ConnectWithSharedTokenAsync("wss://old.example", "rejected-token");
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await entered.Task.WaitAsync(StepTimeout);
            await _manager.SwitchGatewayAsync("gw-switch").WaitAsync(StepTimeout);
            release.TrySetResult();

            var result = await attempt.WaitAsync(StepTimeout);

            Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
            Assert.False(result.GatewayCommitted);
            Assert.True(result.SelectionCleanupSettled);
            Assert.Equal("gw-switch", _registry.ActiveGatewayId);
            Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
            Assert.Null(_registry.GetById("gw-a")?.SharedGatewayToken);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_DeselectedCandidateDropsTheRejectedToken()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _manager.SharedTokenObservationReacquire = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://new.example", "rejected-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
        await entered.Task.WaitAsync(StepTimeout);
        _registry.SetActive("gw-a");
        _registry.Save();
        release.TrySetResult();

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.False(result.SelectionCleanupSettled);
        Assert.Equal("gw-a", _registry.ActiveGatewayId);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
        Assert.Null(_registry.FindByUrl("wss://new.example"));
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_EditedGatewayKeepsItsSignInModeAfterALaterRejection()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-b",
            Url = "wss://other.example",
            OperatorAuthentication = OperatorAuthenticationMode.PersonalTailscale
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var first = _manager.ConnectWithSharedTokenAsync("wss://first.example", "first-token");
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            var edited = _registry.GetById("gw-b")! with
            {
                OperatorAuthentication = OperatorAuthenticationMode.GatewayCredential
            };
            _registry.AddOrUpdate(edited);
            _registry.Save();
            var second = _manager.ConnectWithSharedTokenAsync("wss://other.example", "rejected-token");
            await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
            _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");
            var secondResult = await second.WaitAsync(StepTimeout);
            Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
            Assert.Equal(
                OperatorAuthenticationMode.GatewayCredential,
                _registry.GetById("gw-b")?.OperatorAuthentication);
            Assert.Null(_registry.GetById("gw-b")?.SharedGatewayToken);
            Assert.Equal("gw-a", _registry.ActiveGatewayId);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await first.WaitAsync(StepTimeout);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SwitchDuringRejectionRemovesTheRejectedRow()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-switch",
            Url = "wss://switch.example",
            BootstrapToken = "boot-switch"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _manager.SharedTokenObservationReacquire = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        _manager.SharedTokenHandshakeTimeout = TimeSpan.FromMilliseconds(int.MaxValue);
        try
        {
            var attempt = _manager.ConnectWithSharedTokenAsync("wss://new.example", "rejected-token");
            await WaitUntilAsync(() =>
                _factory.CreatedClients.Count == 1 &&
                _factory.CreatedClients[0].DialFirstCalls >= 1);
            _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
            await entered.Task.WaitAsync(StepTimeout);
            await _manager.SwitchGatewayAsync("gw-switch").WaitAsync(StepTimeout);
            release.TrySetResult();

            var result = await attempt.WaitAsync(StepTimeout);

            Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
            Assert.Equal("gw-switch", _registry.ActiveGatewayId);
            Assert.Equal("boot-switch", _registry.GetById("gw-switch")?.BootstrapToken);
            Assert.Null(_registry.FindByUrl("wss://new.example"));
            Assert.NotNull(_manager.OperatorClient);
            Assert.Equal("gw-switch", _manager.CurrentSnapshot.GatewayId);
        }
        finally
        {
            _manager.SharedTokenHandshakeTimeout = null;
        }
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_ProtocolMismatchAfterDeselectionKeepsTheCandidate()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _manager.SharedTokenObservationReacquire = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://new.example", "shared-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        var client = _factory.CreatedClients[0];
        client.SimulateProtocolCompatibility(GatewayProtocolCompatibility.FromGatewayExpectation(5, 3));
        client.SimulateConnectionFailure(GatewayErrorKind.ProtocolMismatch);
        await entered.Task.WaitAsync(StepTimeout);
        _registry.SetActive("gw-a");
        _registry.Save();
        release.TrySetResult();

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.ProtocolMismatch, result.ErrorKind);
        Assert.True(result.GatewayCommitted);
        Assert.NotNull(_registry.FindByUrl("wss://new.example"));
        Assert.Equal("gw-a", _registry.ActiveGatewayId);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_FailureAfterObservationCutoffStaysPending()
    {
        var time = new ManualTimeProvider();
        var timerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        time.TimerScheduled += _ => timerReady.TrySetResult();
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            credentialHandoffTimeProvider: time);
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync("wss://test1", "rejected-token");
        await timerReady.Task.WaitAsync(StepTimeout);
        time.Advance(TimeSpan.FromSeconds(16), releaseTimers: false);
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");
        await WaitUntilAsync(() => manager.CurrentSnapshot.OperatorState == RoleConnectionState.Error);
        time.ReleaseDueTimers();

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.Success, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("rejected-token", _registry.GetActive()?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_ReconnectDuringRejectionKeepsTheLiveClient()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdAuth = 0;
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            endpointProvenanceProbe: async (_, _) =>
            {
                if (Volatile.Read(ref holdAuth) == 1)
                {
                    blocked.TrySetResult();
                    await hold.Task.ConfigureAwait(false);
                }

                return new GatewayEndpointProvenance(
                    GatewayEndpointProvenanceKind.ExpectedManagedGateway, 18789);
            });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-b",
            Url = "ws://127.0.0.1:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            BootstrapToken = "boot-b"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync("ws://127.0.0.1:18789", "rejected-token");
        await WaitUntilAsync(() => _factory.CreatedClients.Count == 1);
        Volatile.Write(ref holdAuth, 1);
        _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
        await blocked.Task.WaitAsync(StepTimeout);
        var reconnect = manager.ReconnectAsync();
        Volatile.Write(ref holdAuth, 0);
        hold.TrySetResult();
        await reconnect.WaitAsync(StepTimeout);

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("gw-b", _registry.ActiveGatewayId);
        Assert.Equal("rejected-token", _registry.GetById("gw-b")?.SharedGatewayToken);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
        Assert.Equal("gw-b", manager.CurrentSnapshot.GatewayId);
        Assert.Equal("ws://127.0.0.1:18789", manager.CurrentSnapshot.GatewayUrl);
        Assert.NotNull(manager.OperatorClient);
        Assert.Equal(2, _factory.CreatedClients.Count);
        Assert.Same(_factory.CreatedClients[1].DataClient, manager.OperatorClient);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RejectionReceivedBeforeCutoffStillRollsBack()
    {
        var time = new ManualTimeProvider();
        var timerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        time.TimerScheduled += _ => timerReady.TrySetResult();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdAuth = 0;
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            credentialHandoffTimeProvider: time,
            endpointProvenanceProbe: async (_, _) =>
            {
                if (Volatile.Read(ref holdAuth) == 1)
                {
                    blocked.TrySetResult();
                    await hold.Task.ConfigureAwait(false);
                }

                return new GatewayEndpointProvenance(
                    GatewayEndpointProvenanceKind.ExpectedManagedGateway, 18789);
            });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-b",
            Url = "ws://127.0.0.1:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            BootstrapToken = "boot-b"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync("ws://127.0.0.1:18789", "rejected-token");
        await timerReady.Task.WaitAsync(StepTimeout);
        time.Advance(TimeSpan.FromSeconds(14), releaseTimers: false);
        Volatile.Write(ref holdAuth, 1);
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");
        await blocked.Task.WaitAsync(StepTimeout);
        time.Advance(TimeSpan.FromSeconds(2), releaseTimers: false);
        hold.TrySetResult();

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-a", _registry.ActiveGatewayId);
        Assert.Equal("boot-b", _registry.GetById("gw-b")?.BootstrapToken);
        Assert.Null(_registry.GetById("gw-b")?.SharedGatewayToken);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_ReconnectPreflightFailureKeepsItsOwnError()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var phase = 0;
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            endpointProvenanceProbe: async (_, _) =>
            {
                var mode = Volatile.Read(ref phase);
                if (mode == 1)
                {
                    blocked.TrySetResult();
                    await hold.Task.ConfigureAwait(false);
                    return new GatewayEndpointProvenance(
                        GatewayEndpointProvenanceKind.ExpectedManagedGateway, 18789);
                }

                if (mode == 2)
                {
                    return new GatewayEndpointProvenance(
                        GatewayEndpointProvenanceKind.UnknownListener,
                        18789,
                        Detail: "listener changed before reconnect");
                }

                return new GatewayEndpointProvenance(
                    GatewayEndpointProvenanceKind.ExpectedManagedGateway, 18789);
            });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-b",
            Url = "ws://127.0.0.1:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            BootstrapToken = "boot-b"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync("ws://127.0.0.1:18789", "rejected-token");
        await WaitUntilAsync(() => _factory.CreatedClients.Count == 1);
        Volatile.Write(ref phase, 1);
        _factory.CreatedClients[0].SimulateAuthFailed("gateway token mismatch");
        await blocked.Task.WaitAsync(StepTimeout);
        var reconnect = manager.ReconnectAsync();
        Volatile.Write(ref phase, 2);
        hold.TrySetResult();
        await reconnect.WaitAsync(StepTimeout);

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("gw-b", _registry.ActiveGatewayId);
        Assert.Equal("rejected-token", _registry.GetById("gw-b")?.SharedGatewayToken);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
        Assert.Equal("gw-b", manager.CurrentSnapshot.GatewayId);
        Assert.Equal("ws://127.0.0.1:18789", manager.CurrentSnapshot.GatewayUrl);
        Assert.Contains("listener changed before reconnect", manager.CurrentSnapshot.OperatorError, StringComparison.Ordinal);
        Assert.Null(manager.OperatorClient);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_DisconnectAfterCutoffKeepsTheCandidate()
    {
        var time = new ManualTimeProvider();
        var timerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        time.TimerScheduled += _ => timerReady.TrySetResult();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdAuth = 0;
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            credentialHandoffTimeProvider: time,
            endpointProvenanceProbe: async (_, _) =>
            {
                if (Volatile.Read(ref holdAuth) == 1)
                {
                    blocked.TrySetResult();
                    await hold.Task.ConfigureAwait(false);
                }

                return new GatewayEndpointProvenance(
                    GatewayEndpointProvenanceKind.ExpectedManagedGateway, 18789);
            });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-a",
            Url = "wss://old.example",
            BootstrapToken = "boot-a"
        });
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-b",
            Url = "ws://127.0.0.1:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            BootstrapToken = "boot-b"
        });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = manager.ConnectWithSharedTokenAsync("ws://127.0.0.1:18789", "rejected-token");
        await timerReady.Task.WaitAsync(StepTimeout);
        time.Advance(TimeSpan.FromSeconds(16), releaseTimers: false);
        Volatile.Write(ref holdAuth, 1);
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");
        await blocked.Task.WaitAsync(StepTimeout);
        var disconnect = manager.DisconnectByUserAsync();
        Volatile.Write(ref holdAuth, 0);
        hold.TrySetResult();
        time.ReleaseDueTimers();
        await disconnect.WaitAsync(StepTimeout);

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("gw-b", _registry.ActiveGatewayId);
        Assert.Equal("rejected-token", _registry.GetById("gw-b")?.SharedGatewayToken);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
        Assert.Null(manager.OperatorClient);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SavedDeviceTokenKeepsOwnershipDiagnosis()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "ws://127.0.0.1:18789",
            IsLocal = true,
            SetupManagedDistroName = "OpenClawGateway",
            SharedGatewayToken = "old-shared",
            BootstrapToken = "boot-token"
        });
        _registry.SetActive("gw-1");
        _registry.Save();
        var identity = new DeviceIdentity(_registry.GetIdentityDirectory("gw-1"));
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "device-token");
        using var manager = new GatewayConnectionManager(
            _resolver, _factory, _registry, NullLogger.Instance,
            endpointProvenanceProbe: (_, _) => Task.FromResult(new GatewayEndpointProvenance(
                GatewayEndpointProvenanceKind.UnknownListener,
                18789,
                Detail: "listener owned by another process")));

        var result = await manager.ConnectWithSharedTokenAsync("ws://127.0.0.1:18789", "rejected-token");

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.LocalPortConflict, result.ErrorKind);
        Assert.False(result.GatewayCommitted);
        Assert.Contains("listener owned by another process", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal("old-shared", _registry.GetById("gw-1")?.SharedGatewayToken);
        Assert.Equal("boot-token", _registry.GetById("gw-1")?.BootstrapToken);
    }

    [Fact]
    public async Task SharedTokenValidation_ProtocolAndOwnershipKeepTheirDiagnosis()
    {
        var client = new MockGatewayClient("ws://127.0.0.1:18789", _tempDir);
        var protocol = new TaskCompletionSource<SetupCodeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _manager.WireSharedTokenValidationObservers(client, "ws://127.0.0.1:18789", protocol);
        client.SimulateProtocolCompatibility(GatewayProtocolCompatibility.FromGatewayExpectation(2, 2));
        client.SimulateConnectionFailure(GatewayErrorKind.ProtocolMismatch);
        var protocolResult = await protocol.Task;
        Assert.Equal(GatewayErrorKind.ProtocolMismatch, protocolResult.ErrorKind);
        Assert.Contains("older", protocolResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        var ownership = new TaskCompletionSource<SetupCodeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HandshakeAuthorizationAsync = _ => Task.FromResult(new ReconnectAuthorizationResult(
            false,
            GatewayErrorKind.LocalPortConflict,
            "listener changed during challenge"));
        _manager.WireSharedTokenValidationObservers(client, "ws://127.0.0.1:18789", ownership);
        Assert.NotNull(client.HandshakeAuthorizationAsync);
        await client.HandshakeAuthorizationAsync!(CancellationToken.None);
        client.SimulateConnectionFailure(GatewayErrorKind.LocalPortConflict);
        var ownershipResult = await ownership.Task;
        Assert.Equal(GatewayErrorKind.LocalPortConflict, ownershipResult.ErrorKind);
        Assert.Contains("listener changed during challenge", ownershipResult.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_ProtocolFailureWithoutStatusIsNotPending()
    {
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://old-gateway.example", "pending");
        var client = Assert.Single(_factory.CreatedClients);
        client.SimulateProtocolCompatibility(GatewayProtocolCompatibility.FromGatewayExpectation(2, 2));
        client.SimulateConnectionFailure(GatewayErrorKind.ProtocolMismatch);

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.ProtocolMismatch, result.ErrorKind);
        Assert.True(result.GatewayCommitted);
        Assert.Contains("older", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_OriginPolicyKeepsCandidate()
    {
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://test1", "pending");
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("unauthorized: origin not allowed");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("pending", _registry.GetActive()?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_BothRowsRemovedClearsSettings()
    {
        SetupGateway("gw-1", "wss://test1");
        _registry.Save();
        var restoredSettings = false;
        var clearedSettings = false;
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://new.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: null,
            onNoActiveGateway: _ =>
            {
                restoredSettings = true;
                return Task.CompletedTask;
            },
            onRejectedSettingsCleared: _ =>
            {
                clearedSettings = true;
                return Task.CompletedTask;
            });
        await WaitUntilAsync(() => _registry.FindByUrl("wss://new.example") is not null);
        var writer = new GatewayRegistry(_tempDir);
        writer.Load();
        writer.RemoveAndSave("gw-1");
        writer.RemoveAndSave(writer.FindByUrl("wss://new.example")!.Id);
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(restoredSettings);
        Assert.True(clearedSettings);
        Assert.Null(_registry.ActiveGatewayId);
        Assert.Null(_registry.FindByUrl("wss://new.example"));
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_UnconfiguredTokenKeepsCandidate()
    {
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://test1", "pending");
        Assert.Single(_factory.CreatedClients).SimulateAuthFailed("AUTH_TOKEN_NOT_CONFIGURED: unauthorized");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("pending", _registry.GetActive()?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_StopPreviousLiveOperatorSkipsReconnect()
    {
        SetupGateway("gw-1", "wss://test1");
        _resolver.OperatorCredential = new GatewayCredential(
            "prior", false, CredentialResolver.SourceSharedGatewayToken);
        await _manager.ConnectAsync("gw-1");
        Assert.Single(_factory.CreatedClients).SimulateHandshake();
        await WaitUntilAsync(() => _manager.CurrentSnapshot.OperatorState == RoleConnectionState.Connected);

        var attempt = _manager.ConnectWithSharedTokenAsync("wss://test2.example", "rejected");
        await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
        _manager.SetGatewayConnectionIntent("gw-1", shouldBeConnected: false);
        _factory.CreatedClients[1].SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-1", _registry.ActiveGatewayId);
        Assert.False(_manager.IsAutomaticReconnectAllowed("gw-1"));
        Assert.Null(_manager.OperatorClient);
        Assert.NotEqual(RoleConnectionState.Connected, _manager.CurrentSnapshot.OperatorState);
        Assert.NotEqual(RoleConnectionState.Connecting, _manager.CurrentSnapshot.OperatorState);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RateLimitDoesNotRevertCredentials()
    {
        _resolver.OperatorCredential = new GatewayCredential("pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://test1", "pending");
        var client = Assert.Single(_factory.CreatedClients);
        client.SimulateConnectionFailure(GatewayErrorKind.RateLimited);
        client.SimulateAuthFailed("rate limited");
        client.SimulateStatusChanged(ConnectionStatus.Error);
        var result = await attempt.WaitAsync(StepTimeout);
        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("pending", _registry.GetActive()?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_PendingPairingKeepsCandidate()
    {
        _resolver.OperatorCredential = new GatewayCredential("pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://test1", "pending");
        var client = Assert.Single(_factory.CreatedClients).DataClient;
        var pairing = typeof(OpenClawGatewayClient).GetField(
            nameof(OpenClawGatewayClient.PairingRequired), BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsType<EventHandler<string?>>(pairing?.GetValue(client)).Invoke(client, "request");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.True(result.GatewayCommitted);
        Assert.Equal(RoleConnectionState.PairingRequired, _manager.CurrentSnapshot.OperatorState);
        Assert.Equal("pending", _registry.GetActive()?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_TransportErrorBeforeHandshakeIsNotRejection()
    {
        _resolver.OperatorCredential = new GatewayCredential("retry", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://test1", "retry");
        var client = Assert.Single(_factory.CreatedClients);
        client.SimulateConnectionFailure(GatewayErrorKind.Network);
        client.SimulateStatusChanged(ConnectionStatus.Error);
        await WaitUntilAsync(() => _manager.CurrentSnapshot.OperatorState == RoleConnectionState.Error);
        Assert.False(attempt.IsCompleted);
        client.SimulateHandshake();

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.Success, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("retry", _registry.GetActive()?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_RetryableNetworkFailureStillObservesRejection()
    {
        SetupGateway("gw-a", "wss://old.example");
        _registry.AddOrUpdate(_registry.GetById("gw-a")! with { BootstrapToken = "boot-a" });
        _registry.SetActive("gw-a");
        _registry.Save();
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://new.example", "rejected-token");
        await WaitUntilAsync(() =>
            _factory.CreatedClients.Count == 1 &&
            _factory.CreatedClients[0].DialFirstCalls >= 1);
        var client = _factory.CreatedClients[0];
        client.SimulateConnectionFailure(GatewayErrorKind.Network);
        client.SimulateStatusChanged(ConnectionStatus.Error);
        Assert.False(attempt.IsCompleted);
        client.SimulateAuthFailed("gateway token mismatch");

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("gw-a", _registry.ActiveGatewayId);
        Assert.Equal("boot-a", _registry.GetById("gw-a")?.BootstrapToken);
        Assert.Null(_registry.FindByUrl("wss://new.example")?.SharedGatewayToken);
    }

    [Fact]
    public async Task SharedTokenValidation_NetworkDenialKeepsTheChallengeDetail()
    {
        var client = new MockGatewayClient("ws://127.0.0.1:18789", _tempDir);
        var completion = new TaskCompletionSource<SetupCodeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HandshakeAuthorizationAsync = _ => Task.FromResult(new ReconnectAuthorizationResult(
            false,
            GatewayErrorKind.Network,
            "The Gateway data needs maintenance before this Gateway package can start."));
        _manager.WireSharedTokenValidationObservers(client, "ws://127.0.0.1:18789", completion);
        await client.HandshakeAuthorizationAsync!(CancellationToken.None);
        client.SimulateConnectionFailure(GatewayErrorKind.Network);
        client.SimulateStatusChanged(ConnectionStatus.Error);

        var result = await completion.Task.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.Equal(GatewayErrorKind.Network, result.ErrorKind);
        Assert.Contains("needs maintenance", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Shared token validation failed", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_TransportErrorAfterAdmissionDoesNotUndoReplacement()
    {
        SetupGateway("gw-1", "wss://test1");
        _resolver.OperatorCredential = new GatewayCredential(
            "accepted", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://test1", "accepted");
        var client = Assert.Single(_factory.CreatedClients);
        client.SimulateHandshake();
        client.SimulateStatusChanged(ConnectionStatus.Error);

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.Success, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("accepted", _registry.GetActive()?.SharedGatewayToken);
        Assert.False(client.IsDisposed);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_DisposalDoesNotUndoPendingAttempt()
    {
        _resolver.OperatorCredential = new GatewayCredential(
            "pending", false, CredentialResolver.SourceSharedGatewayToken);
        var attempt = _manager.ConnectWithSharedTokenAsync("wss://test1", "pending");
        await WaitUntilAsync(() => _manager.OperatorClient is not null);
        await _manager.DisposeAsync();

        var result = await attempt.WaitAsync(StepTimeout);
        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("pending", _registry.GetActive()?.SharedGatewayToken);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_DeferredRejectionRestoresBootstrapToken()
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test1",
            SharedGatewayToken = "old-shared",
            BootstrapToken = "bootstrap-token",
        });
        _registry.SetActive("gw-1");
        _resolver.OperatorCredential = new GatewayCredential(
            "rejected-token", false, CredentialResolver.SourceSharedGatewayToken);
        var synced = new List<string?>();

        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://test1", "rejected-token", sshTunnel: null,
            onGatewayCommitted: (record, _) =>
            {
                synced.Add(record.SharedGatewayToken);
                return Task.CompletedTask;
            });
        var client = Assert.Single(_factory.CreatedClients);
        client.SimulateV2SignatureFallback();
        client.SimulateConnectionFailure(GatewayErrorKind.Auth);
        client.SimulateAuthFailed("gateway token mismatch");
        client.SimulateStatusChanged(ConnectionStatus.Error);
        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Contains("gateway token mismatch", result.ErrorMessage, StringComparison.Ordinal);
        var restored = _registry.GetById("gw-1");
        Assert.Equal("old-shared", restored?.SharedGatewayToken);
        Assert.Equal("bootstrap-token", restored?.BootstrapToken);
        Assert.True(restored?.RequiresV2Signature);
        Assert.Equal(["rejected-token", "old-shared"], synced);
        Assert.Null(_manager.OperatorClient);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_IdentityPersistenceFailureStaysOnTheNewGateway()
    {
        SetupGateway("gw-1", "wss://test1");
        _registry.Update("gw-1", r => r with { BootstrapToken = "bootstrap-token" });
        _resolver.OperatorCredential = new GatewayCredential(
            "shared-token", false, CredentialResolver.SourceSharedGatewayToken);
        using var manager = new GatewayConnectionManager(_resolver, _factory, _registry,
            NullLogger.Instance, identityStore: new FailingIdentityStore());
        var attempt = manager.ConnectWithSharedTokenAsync("wss://test1", "shared-token");
        var client = Assert.Single(_factory.CreatedClients);
        client.SimulateDeviceTokenReceived("new-device", "operator");
        await WaitUntilAsync(() => manager.CurrentSnapshot.OperatorError == DeviceIdentityLoadException.RecoveryMessage);
        client.SimulateHandshake();

        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.Success, result.Outcome);
        Assert.True(result.GatewayCommitted);
        Assert.Equal("shared-token", _registry.GetById("gw-1")?.SharedGatewayToken);
        Assert.Null(_registry.GetById("gw-1")?.BootstrapToken);
    }

    private sealed class FailingIdentityStore : IDeviceIdentityStore
    {
        public void StoreToken(string identityPath, string token, string[]? scopes, string role) =>
            throw new DeviceIdentityLoadException(identityPath, new IOException("write unavailable"));
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_FirstGatewayRejectionRemovesTheCandidate()
    {
        _resolver.OperatorCredential = null;
        var calls = 0;

        var result = await _manager.ConnectWithSharedTokenAsync(
            "wss://new.example",
            "rejected-token",
            sshTunnel: null,
            onGatewayCommitted: (_, _) =>
            {
                calls++;
                return Task.CompletedTask;
            });

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal(1, calls);
        Assert.Null(_registry.ActiveGatewayId);
        Assert.Null(_registry.FindByUrl("wss://new.example"));
        Assert.Null(_manager.CurrentSnapshot.GatewayId);
        Assert.Null(_manager.ActiveGatewayUrl);
    }

    [Fact]
    public async Task ConnectWithSharedTokenAsync_SecondAttemptStartsAfterTheFirstRestoresSettings()
    {
        _resolver.OperatorCredential = null;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();

        var first = _manager.ConnectWithSharedTokenAsync(
            "wss://a.example",
            "rejected-a",
            sshTunnel: null,
            onGatewayCommitted: (_, _) =>
            {
                lock (order) order.Add("a-commit");
                return Task.CompletedTask;
            },
            onAttemptStarted: async _ =>
            {
                lock (order) order.Add("a-start");
                firstStarted.TrySetResult();
                await release.Task.ConfigureAwait(false);
            },
            onNoActiveGateway: _ =>
            {
                lock (order) order.Add("a-restore");
                return Task.CompletedTask;
            });

        await firstStarted.Task.WaitAsync(StepTimeout);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = _manager.ConnectWithSharedTokenAsync(
            "wss://b.example",
            "rejected-b",
            sshTunnel: null,
            onGatewayCommitted: (_, _) =>
            {
                lock (order) order.Add("b-commit");
                return Task.CompletedTask;
            },
            onAttemptStarted: _ =>
            {
                lock (order) order.Add("b-start");
                secondStarted.TrySetResult();
                return Task.CompletedTask;
            },
            onNoActiveGateway: _ =>
            {
                lock (order) order.Add("b-restore");
                return Task.CompletedTask;
            });

        Assert.False(secondStarted.Task.IsCompleted);

        release.TrySetResult();
        var firstResult = await first.WaitAsync(StepTimeout);
        await secondStarted.Task.WaitAsync(StepTimeout);
        var secondResult = await second.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, firstResult.Outcome);
        Assert.False(firstResult.GatewayCommitted);
        Assert.Equal(SetupCodeOutcome.ConnectionFailed, secondResult.Outcome);
        Assert.False(secondResult.GatewayCommitted);
        Assert.Equal(
            ["a-start", "a-commit", "a-restore", "b-start", "b-commit", "b-restore"],
            order);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConnectWithSharedTokenAsync_ConnectionFailureRestoresPreviousLiveConnection(bool reconnectSucceeds)
    {
        _registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-1",
            Url = "wss://test1",
            SharedGatewayToken = "old-shared",
            BootstrapToken = "bootstrap-token",
        });
        _registry.SetActive("gw-1");
        _resolver.OperatorCredential = new GatewayCredential(
            "old-shared",
            IsBootstrapToken: false,
            CredentialResolver.SourceSharedGatewayToken);
        await _manager.ConnectAsync("gw-1");
        var previousClient = _manager.OperatorClient;
        Assert.NotNull(previousClient);
        Assert.Single(_factory.CreatedClients).SimulateHandshake();
        await WaitUntilAsync(() => _manager.CurrentSnapshot.OperatorState == RoleConnectionState.Connected);
        _factory.FailNextCreate = true;

        var attempt = _manager.ConnectWithSharedTokenAsync(
            "wss://test1",
            "rejected-token");
        await WaitUntilAsync(() => _factory.CreatedClients.Count == 2);
        Assert.False(attempt.IsCompleted);
        if (reconnectSucceeds)
            _factory.CreatedClients[1].SimulateHandshake();
        else
            _factory.CreatedClients[1].SimulateAuthFailed("unauthorized");
        var result = await attempt.WaitAsync(StepTimeout);

        Assert.Equal(SetupCodeOutcome.ConnectionFailed, result.Outcome);
        Assert.False(result.GatewayCommitted);
        Assert.Equal("bootstrap-token", _registry.GetById("gw-1")?.BootstrapToken);
        Assert.Equal("old-shared", _registry.GetById("gw-1")?.SharedGatewayToken);
        Assert.NotNull(_manager.OperatorClient);
        Assert.NotSame(previousClient, _manager.OperatorClient);
        if (reconnectSucceeds)
        {
            Assert.Equal(RoleConnectionState.Connected, _manager.CurrentSnapshot.OperatorState);
            Assert.DoesNotContain("could not be confirmed", result.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);
        }
        else
            Assert.Contains("previous connection could not be confirmed", result.ErrorMessage, StringComparison.Ordinal);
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

        var attempt = manager.ConnectWithSharedTokenAsync(
            "ws://127.0.0.1:18789",
            "shared-token",
            ssh);
        Assert.Single(_factory.CreatedClients).SimulateHandshake();
        var result = await attempt.WaitAsync(StepTimeout);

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
        await WaitUntilAsync(() => _manager.ActiveGatewayUrl == "wss://shared.example" && _manager.OperatorClient is not null);
        _factory.CreatedClients[^1].SimulateHandshake();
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

    private sealed class CancelOnWriteFileSystem : IFileSystem
    {
        private readonly IFileSystem _inner;
        private readonly CancellationTokenSource _cancel;
        public bool Moved { get; private set; }

        public CancelOnWriteFileSystem(IFileSystem inner, CancellationTokenSource cancel)
        {
            _inner = inner;
            _cancel = cancel;
        }

        public bool FileExists(string path) => _inner.FileExists(path);
        public string ReadAllText(string path) => _inner.ReadAllText(path);
        public void WriteAllText(string path, string content)
        {
            _inner.WriteAllText(path, content);
            _cancel.Cancel();
        }
        public void CreateDirectory(string path) => _inner.CreateDirectory(path);
        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);
        public void CopyFile(string source, string destination, bool overwrite) =>
            _inner.CopyFile(source, destination, overwrite);
        public void DeleteFile(string path) => _inner.DeleteFile(path);
        public void MoveFile(string source, string destination, bool overwrite)
        {
            Moved = true;
            _inner.MoveFile(source, destination, overwrite);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(started) >= StepTimeout)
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
        public Action? BeforeInspect { get; init; }
        /// <summary>When set, inspection completes asynchronously after this task, like the real package query.</summary>
        public Task? InspectGate { get; set; }
        public Exception? StartException { get; set; }
        public Exception? StopException { get; set; }
        public bool Running { get; set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public int DisposeCount { get; private set; }
        public int InspectCount { get; private set; }
        public GatewayEndpointProvenanceKind Kind { get; set; } =
            GatewayEndpointProvenanceKind.ExpectedManagedGateway;
        public string? Detail { get; set; }

        public Task EnsureRunningAsync(GatewayRecord record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BeforeEnsure?.Invoke();
            if (StartException is not null)
                throw StartException;
            if (!Running)
            {
                StartCount++;
                Running = true;
            }
            return Task.CompletedTask;
        }

        public Task<GatewayEndpointProvenance> InspectAsync(GatewayRecord record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return InspectGate is { } gate ? InspectAfterAsync(gate) : Task.FromResult(InspectNow());
        }

        private async Task<GatewayEndpointProvenance> InspectAfterAsync(Task gate)
        {
            await gate.ConfigureAwait(false);
            return InspectNow();
        }

        private GatewayEndpointProvenance InspectNow()
        {
            BeforeInspect?.Invoke();
            InspectCount++;
            return new GatewayEndpointProvenance(Kind, 18789,
                ProcessId: StartCount, ProcessStartTimeUtc: DateTime.UnixEpoch.AddSeconds(StartCount),
                FailureReason: FailureReason, Detail: Detail);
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
        public bool FailNextCreate { get; set; }
        public List<MockLifecycle> CreatedClients { get; } = [];
        public List<GatewayCredential> CreatedCredentials { get; } = [];
        public List<string> CreatedIdentityPaths { get; } = [];
        public List<string> CreatedGatewayUrls { get; } = [];

        public IGatewayClientLifecycle Create(string gatewayUrl, GatewayCredential credential, string identityPath, IOpenClawLogger logger)
        {
            if (CreateException != null)
                throw CreateException;
            if (FailNextCreate)
            {
                FailNextCreate = false;
                throw new IOException("simulated connect failure");
            }

            var mock = new MockLifecycle(
                gatewayUrl,
                identityPath,
                credential.InteractiveHttpToken);
            CreatedClients.Add(mock);
            CreatedCredentials.Add(credential);
            CreatedIdentityPaths.Add(identityPath);
            CreatedGatewayUrls.Add(gatewayUrl);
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

        public int DialFirstCalls { get; private set; }
        public int AuthorizedConnectCalls { get; private set; }

        public Task ConnectAsync(CancellationToken ct)
        {
            DialFirstCalls++;
            return Task.CompletedTask;
        }

        public Task ConnectWhenEndpointAuthorizedAsync()
        {
            AuthorizedConnectCalls++;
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

        public void SimulateStatusChanged(ConnectionStatus status) =>
            RaiseStatusChanged(status);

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
