using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using OpenClaw.Connection;
using OpenClaw.Connection.NativeGateway;
using OpenClaw.Shared;
using OpenClaw.TestSupport;
using OpenClaw.TestSupport.Gateway;

namespace OpenClaw.SetupEngine.Tests;

public sealed class NativeGatewaySetupConnectionTests
{
    private const int AdmissionBudgetSeconds = 330;
    private const string Token = "native-loopback-fixture-token-not-a-production-credential";
    private const string Model = "fixture/native-model";
    private const string StaleDeviceToken = "stale-operator-device-token-not-a-production-credential";
    private static TimeSpan FinalizationStepTimeout => TimeSpan.FromSeconds(
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_TEST_GATEWAY_STEP_TIMEOUT_SECONDS"), out var seconds)
            && seconds > 0 ? seconds : 30);

    [Fact]
    public async Task Finalization_StartupBeyondTenSecondsUsesOneAdmissionForHealthAndModel()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        var clock = new ManualTimeProvider();
        using var fixture = CreateFixture(server, isolated: true, clock);
        await using var owner = await fixture.PrepareAsync();
        var proof = await CaptureCompletionAsync(owner);
        fixture.Events.Clear();
        var requestsBefore = server.Requests.Count;
        var connectionsBefore = server.ConnectionCount;
        fixture.Host.Health = () => throw new TimeoutException("The separate CLI connection must not gate finalization.");
        server.StartupRejectionsRemaining = 2;
        server.StartupRejected = () => clock.Advance(TimeSpan.FromSeconds(11));
        var healthOccurrence = server.Requests.Count(request => request.Method == "health") + 2;
        server.HoldResponses("openclaw.setup.verify");

        var completing = owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default);
        try
        {
            await server.WaitForRequestAsync("health", occurrence: healthOccurrence).WaitAsync(FinalizationStepTimeout);
        }
        finally { server.ReleaseResponses("openclaw.setup.verify"); }
        await completing.WaitAsync(FinalizationStepTimeout);

        Assert.Equal(TimeSpan.FromSeconds(22).Ticks, clock.GetTimestamp());
        Assert.Equal(connectionsBefore + 3, server.ConnectionCount);
        var methods = server.Requests.Skip(requestsBefore).Select(request => request.Method).ToArray();
        // The normal client can also send its post-hello health refresh.
        Assert.Contains("health", methods);
        Assert.Single(methods, method => method == "openclaw.setup.verify");
        Assert.True(Array.IndexOf(methods, "health") < Array.IndexOf(methods, "openclaw.setup.verify"));
        Assert.Single(fixture.Events, entry => entry == "restart");
        Assert.Single(fixture.Events, entry => entry == "agent-capabilities");
        Assert.DoesNotContain("health", fixture.Events);
        Assert.DoesNotContain("stop", fixture.Events);
        Assert.DoesNotContain("approve-pairing", fixture.Events);
        Assert.Single(fixture.Events, entry => entry == "release");
        Assert.Equal(owner.Record.Id, fixture.Registry.ActiveGatewayId);

        var eventCount = fixture.Events.Count;
        await owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default);
        Assert.Equal(eventCount, fixture.Events.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Finalization_AsksAgainOnlyOnTheHealthyConnectionWhileTheGatewayIsNotReady(bool reconnectWhileWaiting)
    {
        var notReadyReplies = 0;
        object Respond(string method, JsonElement parameters) =>
            method != "openclaw.setup.verify" || Interlocked.Decrement(ref notReadyReplies) < 0
                ? Reply(method, parameters)
                : new { ok = false, status = "unavailable", error = "Gateway settings are saved but not active yet." };
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Respond), Token);
        var clock = new ManualTimeProvider();
        // The first one-second wait starts only after the client has read the not-ready reply.
        var waitingToAskAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.TimerScheduled += due => { if (due == TimeSpan.FromSeconds(1)) waitingToAskAgain.TrySetResult(); };
        using var fixture = CreateFixture(server, isolated: true, clock);
        await using var owner = await fixture.PrepareAsync();
        var proof = await CaptureCompletionAsync(owner);
        fixture.Events.Clear();
        var requestsBefore = server.Requests.Count;
        var connectsBefore = server.Requests.Count(request => request.Method == "connect");
        Volatile.Write(ref notReadyReplies, 1);

        var completing = owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default).WaitAsync(FinalizationStepTimeout);
        await waitingToAskAgain.Task.WaitAsync(FinalizationStepTimeout);
        if (reconnectWhileWaiting)
        {
            // Replace the connection during the wait: the client reconnects on a new generation.
            await server.CloseConnectionsAsync();
            await server.WaitForCompletedRequestAsync("connect", occurrence: connectsBefore + 2)
                .WaitAsync(FinalizationStepTimeout);
        }
        clock.Advance(TimeSpan.FromSeconds(1));

        if (reconnectWhileWaiting)
        {
            // A replaced connection never receives the repeated check, and nothing is published.
            await Assert.ThrowsAsync<SetupNativeOwnershipException>(() => completing);
            Assert.False(owner.IsPublished);
            Assert.Empty(fixture.Registry.GetAll());
        }
        else
        {
            await completing;
            Assert.True(owner.IsPublished);
            Assert.Equal(owner.Record.Id, fixture.Registry.ActiveGatewayId);
            Assert.DoesNotContain("stop", fixture.Events);
        }
        Assert.Equal(reconnectWhileWaiting ? 1 : 2,
            server.Requests.Skip(requestsBefore).Count(request => request.Method == "openclaw.setup.verify"));
    }

    private static async Task<GatewayAiSetupCompletion> CaptureCompletionAsync(NativeGatewaySetupSession owner)
    {
        await using var connection = await NativeGatewaySetupConnection.ConnectAsync(owner);
        var client = new GatewayAiSetupClient(connection, Model);
        await client.VerifyConfiguredAsync(Model);
        return client.GetVerifiedCompletion();
    }

    [Fact]
    public async Task Finalization_WaitsForCoreReadinessBeforeVerifyingModel()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        var clock = new ManualTimeProvider();
        using var fixture = CreateFixture(server, isolated: true, clock);
        await using var owner = await fixture.PrepareAsync();
        var proof = await CaptureCompletionAsync(owner);
        var verifies = server.Requests.Count(request => request.Method == "openclaw.setup.verify");
        var connections = server.ConnectionCount;
        await server.PublishHealthAsync(new { ok = true, coreReady = false });
        var polling = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.TimerScheduled += due =>
        {
            if (due < FinalizationStepTimeout)
                polling.TrySetResult(due);
        };
        fixture.Events.Clear();

        var completing = owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default);
        Assert.Same(polling.Task, await Task.WhenAny(polling.Task, completing).WaitAsync(FinalizationStepTimeout));
        Assert.Equal(verifies, server.Requests.Count(request => request.Method == "openclaw.setup.verify"));
        Assert.Empty(fixture.Registry.GetAll());

        await server.PublishHealthAsync(new { ok = true, coreReady = true });
        clock.Advance(await polling.Task);
        await completing.WaitAsync(FinalizationStepTimeout);

        Assert.Equal(connections + 1, server.ConnectionCount);
        Assert.Equal(verifies + 1, server.Requests.Count(request => request.Method == "openclaw.setup.verify"));
        Assert.Equal(owner.Record.Id, fixture.Registry.ActiveGatewayId);
        Assert.Single(fixture.Events, entry => entry == "restart");
        Assert.DoesNotContain("stop", fixture.Events);
        Assert.Single(fixture.Events, entry => entry == "release");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Finalization_CoreReadinessWaitRetainsDeadlineAndCancellation(bool callerCancellation)
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        var clock = new ManualTimeProvider();
        using var fixture = CreateFixture(server, isolated: true, clock);
        await using var owner = await fixture.PrepareAsync();
        var proof = await CaptureCompletionAsync(owner);
        var verifies = server.Requests.Count(request => request.Method == "openclaw.setup.verify");
        await server.PublishHealthAsync(new { ok = true, coreReady = false });
        var polling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.TimerScheduled += due =>
        {
            if (due < FinalizationStepTimeout)
                polling.TrySetResult();
        };
        fixture.Events.Clear();
        using var cancellation = new CancellationTokenSource();

        var completing = owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), cancellation.Token);
        await polling.Task.WaitAsync(FinalizationStepTimeout);
        if (callerCancellation)
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completing.WaitAsync(FinalizationStepTimeout));
        }
        else
        {
            clock.Advance(TimeSpan.FromMilliseconds(AdmissionBudgetSeconds * 1000 - 1));
            Assert.False(completing.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            var error = await Record.ExceptionAsync(() => completing.WaitAsync(FinalizationStepTimeout));
            Assert.True(completing.IsCompleted);
            Assert.IsType<TimeoutException>(error);
        }

        Assert.Equal(verifies, server.Requests.Count(request => request.Method == "openclaw.setup.verify"));
        Assert.Empty(fixture.Registry.GetAll());
        Assert.DoesNotContain("stop", fixture.Events);
        Assert.DoesNotContain("release", fixture.Events);
    }

    [Fact]
    public async Task Finalization_GatewayWithoutCoreReadinessKeepsExactModelVerification()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        // The manual clock never advances, so a readiness poll would block completion.
        using var fixture = CreateFixture(server, isolated: true, new ManualTimeProvider());
        await using var owner = await fixture.PrepareAsync();
        var proof = await CaptureCompletionAsync(owner);
        var verifies = server.Requests.Count(request => request.Method == "openclaw.setup.verify");
        await server.PublishHealthAsync(new { ok = true });

        await owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default).WaitAsync(FinalizationStepTimeout);

        Assert.Equal(verifies + 1, server.Requests.Count(request => request.Method == "openclaw.setup.verify"));
        Assert.Equal(owner.Record.Id, fixture.Registry.ActiveGatewayId);
    }

    [Theory]
    [InlineData("true")]
    [InlineData(1)]
    public async Task Finalization_MalformedCoreReadinessCannotPublish(object coreReady)
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server, isolated: true);
        await using var owner = await fixture.PrepareAsync();
        var proof = await CaptureCompletionAsync(owner);
        var verifies = server.Requests.Count(request => request.Method == "openclaw.setup.verify");
        await server.PublishHealthAsync(new { ok = true, coreReady });

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default).WaitAsync(FinalizationStepTimeout));

        Assert.Equal(verifies, server.Requests.Count(request => request.Method == "openclaw.setup.verify"));
        Assert.Empty(fixture.Registry.GetAll());
        Assert.DoesNotContain("release", fixture.Events);
    }

    [Fact]
    public async Task Finalization_SlowOwnedRestartPreservesThePostRestartAdmissionAllowance()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        var clock = new ManualTimeProvider();
        using var fixture = CreateFixture(server, isolated: true, clock);
        await using var owner = await fixture.PrepareAsync();
        var proof = await CaptureCompletionAsync(owner);
        fixture.Events.Clear();
        fixture.Runtime.StopConnections = async () =>
        {
            clock.Advance(TimeSpan.FromSeconds(305)); // 25 seconds to stop, 280 seconds to start.
            await server.CloseConnectionsAsync();
        };
        fixture.Runtime.Ensure = _ =>
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            fixture.Runtime.Ensure = _ => Task.CompletedTask;
            return Task.CompletedTask;
        };

        await owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default).WaitAsync(FinalizationStepTimeout);

        Assert.Equal(TimeSpan.FromSeconds(335).Ticks, clock.GetTimestamp());
        Assert.Equal(owner.Record.Id, fixture.Registry.ActiveGatewayId);
        Assert.Single(fixture.Events, entry => entry == "restart");
        Assert.DoesNotContain("stop", fixture.Events);
    }

    [Theory]
    [InlineData(1, GatewayEndpointProvenanceFailureReason.InspectionUnavailable)]
    [InlineData(2, GatewayEndpointProvenanceFailureReason.InspectionUnavailable)]
    [InlineData(3, GatewayEndpointProvenanceFailureReason.InspectionUnavailable)]
    [InlineData(2, GatewayEndpointProvenanceFailureReason.ProcessIdentityUnavailable)]
    public async Task Finalization_UnavailableInspectionRetainsRuntimeAndTypedCause(
        int authorizationToReject, GatewayEndpointProvenanceFailureReason reason)
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server, isolated: true);
        await using var owner = await fixture.PrepareAsync();
        var proof = await CaptureCompletionAsync(owner);
        fixture.Events.Clear();
        var requestsBefore = server.Requests.Count;
        var authorizations = 0;
        fixture.Runtime.Ensure = _ =>
        {
            if (++authorizations == authorizationToReject)
            {
                fixture.Runtime.Provenance = GatewayEndpointProvenanceKind.UnknownListener;
                fixture.Runtime.InspectionFailureReason = reason;
            }
            return Task.CompletedTask;
        };

        var error = await Assert.ThrowsAsync<NativeGatewayListenerException>(() =>
            owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default).WaitAsync(FinalizationStepTimeout));

        Assert.Equal(reason, error.Provenance.FailureReason);
        Assert.DoesNotContain("stop", fixture.Events);
        Assert.DoesNotContain("release", fixture.Events);
        Assert.Empty(fixture.Registry.GetAll());
        var requests = server.Requests.Skip(requestsBefore).ToArray();
        Assert.DoesNotContain(requests, request => request.Method is "health" or "openclaw.setup.verify");
        Assert.Equal(authorizationToReject == 3 ? 1 : 0, requests.Count(request => request.Method == "connect"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Finalization_StartupExpiryOrCancellationRetainsRuntimeWithoutReplay(bool callerCancellation)
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        var clock = new ManualTimeProvider();
        using var fixture = CreateFixture(server, isolated: true, clock);
        await using var owner = await fixture.PrepareAsync();
        var proof = await CaptureCompletionAsync(owner);
        fixture.Events.Clear();
        var requestsBefore = server.Requests.Count;
        using var cancellation = new CancellationTokenSource();
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.StartupRejectionsRemaining = int.MaxValue;
        server.CloseAfterStartupRejection = false;
        fixture.Host.HandshakeObservation = (_, observation) =>
        {
            if (observation.Phase == GatewayHandshakePhase.StartupUnavailable)
                rejected.TrySetResult();
        };
        var completing = owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), cancellation.Token);
        await rejected.Task.WaitAsync(FinalizationStepTimeout);
        if (callerCancellation)
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completing.WaitAsync(FinalizationStepTimeout));
        }
        else
        {
            clock.Advance(TimeSpan.FromMilliseconds(329999));
            Assert.False(completing.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            var error = await Assert.ThrowsAsync<GatewayStartupUnavailableException>(
                () => completing.WaitAsync(FinalizationStepTimeout));
            Assert.Equal(100, error.Startup.RetryAfterMs);
        }
        Assert.False(owner.IsPublished);
        Assert.Empty(fixture.Registry.GetAll());
        Assert.DoesNotContain(server.Requests.Skip(requestsBefore), request =>
            request.Method is "health" or "openclaw.setup.verify");
        Assert.DoesNotContain("stop", fixture.Events);
        Assert.DoesNotContain("release", fixture.Events);
        Assert.Null(fixture.Host.ApprovedId);
        var eventCount = fixture.Events.Count;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default));
        Assert.Equal(eventCount, fixture.Events.Count);

        server.StartupRejectionsRemaining = 0;
        // Back/Close uses a separate connection for Local AI withdrawal, not finalization replay.
        await using (var cleanup = await NativeGatewaySetupConnection.ConnectAsync(owner).WaitAsync(FinalizationStepTimeout))
            Assert.True(cleanup.IsConnected);
        Assert.Single(fixture.Events, entry => entry == "restart");
        Assert.Single(fixture.Events, entry => entry == "agent-capabilities");

        await owner.DisposeAsync();
        Assert.Single(fixture.Events, entry => entry == "dispose");
    }

    [Fact]
    public async Task Finalization_StartupRetryAuthorizationTimeoutRetainsRuntime()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server, isolated: true);
        await using var owner = await fixture.PrepareAsync();
        var proof = await CaptureCompletionAsync(owner);
        fixture.Events.Clear();
        var requestsBefore = server.Requests.Count;
        var timeout = new TimeoutException("Fixture package status read timed out.");
        server.StartupRejectionsRemaining = 1;
        server.StartupRejected = () => fixture.Runtime.Ensure = _ => Task.FromException(timeout);

        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default).WaitAsync(FinalizationStepTimeout));

        Assert.Same(timeout, error);
        Assert.DoesNotContain("stop", fixture.Events);
        Assert.DoesNotContain("release", fixture.Events);
        Assert.Null(fixture.Host.ApprovedId);
        Assert.Empty(fixture.Registry.GetAll());
        Assert.DoesNotContain(server.Requests.Skip(requestsBefore), request =>
            request.Method is "health" or "openclaw.setup.verify");
    }

    [Fact]
    public async Task Finalization_HealthUsesRemainingAdmissionBudgetNotAFreshWindow()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        var clock = new ManualTimeProvider();
        using var fixture = CreateFixture(server, isolated: true, clock);
        await using var owner = await fixture.PrepareAsync();
        var proof = await CaptureCompletionAsync(owner);
        fixture.Events.Clear();
        var verifies = server.Requests.Count(request => request.Method == "openclaw.setup.verify");
        var healthOccurrence = server.Requests.Count(request => request.Method == "health") + 1;
        fixture.Runtime.Ensure = _ =>
        {
            clock.Advance(TimeSpan.FromSeconds(300));
            fixture.Runtime.Ensure = _ => Task.CompletedTask;
            return Task.CompletedTask;
        };
        server.HoldResponses("health");
        var completing = owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default);
        try
        {
            await server.WaitForRequestAsync("health", occurrence: healthOccurrence).WaitAsync(FinalizationStepTimeout);
            clock.Advance(TimeSpan.FromMilliseconds(29999));
            Assert.False(completing.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await Assert.ThrowsAsync<TimeoutException>(() => completing.WaitAsync(FinalizationStepTimeout));
        }
        finally { server.ReleaseResponses("health"); }
        Assert.Equal(verifies, server.Requests.Count(request => request.Method == "openclaw.setup.verify"));
        Assert.Empty(fixture.Registry.GetAll());
        Assert.DoesNotContain("stop", fixture.Events);
        Assert.DoesNotContain("release", fixture.Events);
        Assert.Single(fixture.Events, entry => entry == "restart");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Finalization_StartupRetryCannotBypassProvenanceOrRepairRejectedCredentials(bool rejectCredential)
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server, isolated: true);
        await using var owner = await fixture.PrepareAsync();
        var proof = await CaptureCompletionAsync(owner);
        var identity = new DeviceIdentity(owner.IdentityDirectory);
        identity.Initialize();
        identity.StoreDeviceToken(StaleDeviceToken);
        server.AcceptedDeviceToken = StaleDeviceToken;
        server.StartupRejectionsRemaining = 1;
        server.StartupRejected = () =>
        {
            if (rejectCredential)
                server.AcceptedDeviceToken = null;
            else
                fixture.Runtime.Provenance = GatewayEndpointProvenanceKind.UnknownListener;
        };
        fixture.Events.Clear();
        var requestsBefore = server.Requests.Count;
        var connectionsBefore = server.ConnectionCount;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default).WaitAsync(FinalizationStepTimeout));

        Assert.Equal(connectionsBefore + (rejectCredential ? 2 : 1), server.ConnectionCount);
        Assert.Equal(StaleDeviceToken, DeviceIdentity.TryReadStoredDeviceToken(owner.IdentityDirectory));
        Assert.Null(fixture.Host.ApprovedId);
        Assert.Empty(fixture.Registry.GetAll());
        Assert.DoesNotContain(server.Requests.Skip(requestsBefore), request =>
            request.Method is "health" or "openclaw.setup.verify");
        Assert.Single(fixture.Events, entry => entry == "stop");
        Assert.DoesNotContain("release", fixture.Events);
    }

    [Fact]
    public async Task Finalization_DisconnectedVerifiedGenerationCannotBePublished()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server, isolated: true);
        await using var owner = await fixture.PrepareAsync();
        var proof = await CaptureCompletionAsync(owner);

        await Assert.ThrowsAsync<SetupNativeOwnershipException>(() =>
            owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default,
                afterVerification: async (transport, _) =>
                {
                    var connection = Assert.IsType<NativeGatewaySetupConnection>(transport);
                    await connection.Client.DisconnectAsync();
                }).WaitAsync(FinalizationStepTimeout));

        Assert.Empty(fixture.Registry.GetAll());
        Assert.DoesNotContain("release", fixture.Events);
    }

    [Fact]
    public async Task ReplacementSessions_SharingLogRetainDistinctClientAttemptIdentities()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server, isolated: true);
        using var log = new SetupLogger(Path.Combine(fixture.Temp.Path, "replacement-handshakes.jsonl"));
        fixture.Host.HandshakeObservation = log.HandshakeObservation;
        for (var session = 0; session < 2; session++)
        {
            await using var owner = await fixture.PrepareAsync();
            await using var connection = await NativeGatewaySetupConnection.ConnectAsync(owner);
            Assert.True(connection.IsConnected);
        }
        log.Dispose();

        var entries = File.ReadAllLines(log.FilePath!)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .Where(entry => entry.GetProperty("msg").GetString() == "native.gateway.handshake")
            .ToArray();
        Assert.Single(entries.Select(entry => entry.GetProperty("run").GetString()).Distinct());
        var accepted = entries.Select(entry => entry.GetProperty("data"))
            .Where(data => data.GetProperty("phase").GetString() == "ConnectAccepted").ToArray();
        Assert.Equal(2, accepted.Length);
        Assert.All(accepted, data => Assert.Equal(1, data.GetProperty("transport_generation").GetInt64()));
        Assert.Equal(2, accepted.Select(data => data.GetProperty("connection_attempt").GetInt64()).Distinct().Count());
    }

    [Fact]
    public async Task StartupRejections_RetryWithinSetupLifetimeWithoutRetiringAcceptedCredential()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        server.StartupRejectionsRemaining = 3;
        server.AcceptedDeviceToken = StaleDeviceToken;
        using var fixture = CreateFixture(server, isolated: true);
        using var log = new SetupLogger(Path.Combine(fixture.Temp.Path, "handshake.jsonl"));
        fixture.Host.HandshakeObservation = log.HandshakeObservation;
        await using var owner = await fixture.PrepareAsync();
        var identity = new DeviceIdentity(owner.IdentityDirectory);
        identity.Initialize();
        identity.StoreDeviceToken(StaleDeviceToken);

        await using var connection = await NativeGatewaySetupConnection.ConnectAsync(owner);

        Assert.True(connection.IsConnected);
        Assert.Equal(4, server.ConnectionCount);
        Assert.Equal(StaleDeviceToken, DeviceIdentity.TryReadStoredDeviceToken(owner.IdentityDirectory));
        Assert.Equal(0, server.SharedCredentialConnects);
        Assert.Null(fixture.Host.ApprovedId);
        log.Dispose();
        var entries = File.ReadAllLines(log.FilePath!)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .Where(entry => entry.GetProperty("msg").GetString() == "native.gateway.handshake")
            .Select(entry => entry.GetProperty("data")).ToArray();
        Assert.Equal(new long[] { 1, 2, 3 }, entries.Where(entry =>
                entry.GetProperty("phase").GetString() == "StartupUnavailable")
            .Select(entry => entry.GetProperty("transport_generation").GetInt64()));
        Assert.Equal(4, Assert.Single(entries, entry =>
            entry.GetProperty("phase").GetString() == "ConnectAccepted")
            .GetProperty("transport_generation").GetInt64());
        Assert.True(Assert.Single(entries.Select(entry => entry.GetProperty("connection_attempt").GetInt64())
            .Distinct()) > 0);
        var output = File.ReadAllText(log.FilePath!);
        Assert.DoesNotContain(Token, output);
        Assert.DoesNotContain(StaleDeviceToken, output);
        Assert.DoesNotContain(identity.DeviceId, output);
        Assert.DoesNotContain(owner.Record.Url, output);
    }

    [Fact]
    public async Task StartupRetry_RechecksNativeOwnershipBeforeSendingCredentials()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        server.StartupRejectionsRemaining = 1;
        using var fixture = CreateFixture(server, isolated: true);
        await using var owner = await fixture.PrepareAsync();
        server.StartupRejected = () => fixture.Runtime.Provenance = GatewayEndpointProvenanceKind.UnknownListener;

        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGatewaySetupConnection.ConnectAsync(owner));

        Assert.Equal(1, server.ConnectionCount);
        Assert.Equal(0, server.SharedCredentialConnects);
        Assert.Null(fixture.Host.ApprovedId);
    }

    [Fact]
    public async Task StartupRejection_ExistingSetupDeadlineRemainsFiniteAndReportsTypedStartup()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        server.StartupRejectionsRemaining = 1;
        server.StartupRetryAfterMs = 2000;
        // Keep the rejected generation current at the deadline. Fresh-socket retries are covered separately.
        server.CloseAfterStartupRejection = false;
        var clock = new ManualTimeProvider();
        using var fixture = CreateFixture(server, isolated: true, clock);
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Runtime.Ensure = _ =>
        {
            clock.Advance(TimeSpan.FromSeconds(150));
            fixture.Runtime.Ensure = _ => Task.CompletedTask;
            return Task.CompletedTask;
        };
        await using var owner = await fixture.PrepareAsync();
        fixture.Host.HandshakeObservation = (_, observation) =>
        {
            if (observation.Phase == GatewayHandshakePhase.StartupUnavailable) rejected.TrySetResult();
        };
        var firstAuthorization = true;
        async Task Authorize(CancellationToken ct)
        {
            if (firstAuthorization)
            {
                firstAuthorization = false;
                clock.Advance(TimeSpan.FromSeconds(150));
            }
            await owner.AuthorizeAsync(ct);
        }
        var connecting = NativeGatewaySetupConnection.ConnectWithBudgetAsync(
            owner, Authorize, true, default, null);
        await rejected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromMilliseconds(29999));
        Assert.False(connecting.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));

        var error = await Assert.ThrowsAsync<GatewayStartupUnavailableException>(
            () => connecting.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(2000, error.Startup.RetryAfterMs);
        Assert.Equal(1, server.ConnectionCount);
        Assert.Equal(TimeSpan.FromSeconds(AdmissionBudgetSeconds).Ticks, clock.GetTimestamp());
        Assert.Equal(0, server.SharedCredentialConnects);
        Assert.Null(fixture.Host.ApprovedId);
    }

    [Fact]
    public async Task TypedStartupProgressCanAdmitAfterOrdinaryHandshakeWindowWithoutRenewingBudget()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        server.StartupRejectionsRemaining = 1;
        var clock = new ManualTimeProvider();
        using var fixture = CreateFixture(server, isolated: true, clock);
        await using var owner = await fixture.PrepareAsync();
        var authorizations = 0;
        async Task Authorize(CancellationToken ct)
        {
            if (Interlocked.Increment(ref authorizations) == 2)
                clock.Advance(TimeSpan.FromSeconds(21));
            await owner.AuthorizeAsync(ct);
        }

        await using var connection = await NativeGatewaySetupConnection.ConnectWithBudgetAsync(
            owner, Authorize, true, default, null).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(connection.IsConnected);
        Assert.True(authorizations >= 2);
        Assert.Equal(TimeSpan.FromSeconds(21).Ticks, clock.GetTimestamp());
        Assert.Equal(2, server.ConnectionCount);
    }

    [Theory]
    [InlineData("deadline")]
    [InlineData("caller")]
    [InlineData("session")]
    [InlineData("fresh-transport")]
    public async Task StartupDeadline_DelayedContinuationPreservesCurrentTransportAndCancellationCause(string cause)
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        server.StartupRejectionsRemaining = cause == "fresh-transport" ? 1 : int.MaxValue;
        server.StartupRetryAfterMs = 2000;
        var clock = new ManualTimeProvider();
        using var fixture = CreateFixture(server, isolated: true, clock);
        await using var owner = await fixture.PrepareAsync();
        using var caller = new CancellationTokenSource();
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var freshAuthorization = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Host.HandshakeObservation = (_, observation) =>
        {
            if (observation.Phase == GatewayHandshakePhase.StartupUnavailable) rejected.TrySetResult();
        };
        async Task Authorize(CancellationToken ct)
        {
            if (cause == "fresh-transport" && server.ConnectionCount == 2)
            {
                freshAuthorization.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            await owner.AuthorizeAsync(ct);
        }
        var context = new QueuedSynchronizationContext();
        var previous = SynchronizationContext.Current;
        Task<NativeGatewaySetupConnection> connecting;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            connecting = NativeGatewaySetupConnection.ConnectWithBudgetAsync(
                owner, Authorize, true, caller.Token, null);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }

        try
        {
            await context.DrainUntilCompletedAsync(rejected.Task);
            if (cause == "fresh-transport")
            {
                await context.DrainUntilCompletedAsync(freshAuthorization.Task);
                Assert.Equal(2, server.ConnectionCount);
            }
            clock.Advance(TimeSpan.FromSeconds(AdmissionBudgetSeconds));
            Assert.False(connecting.IsCompleted);
            if (cause == "caller") caller.Cancel();
            if (cause == "session") await owner.DisposeAsync();
            await context.DrainUntilCompletedAsync(connecting);

            if (cause == "deadline")
            {
                var error = await Assert.ThrowsAsync<GatewayStartupUnavailableException>(() => connecting);
                Assert.Equal(2000, error.Startup.RetryAfterMs);
            }
            else if (cause == "fresh-transport")
            {
                await Assert.ThrowsAsync<TimeoutException>(() => connecting);
            }
            else
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
            }
            Assert.Equal(0, server.SharedCredentialConnects);
            Assert.Null(fixture.Host.ApprovedId);
        }
        finally
        {
            caller.Cancel();
            await context.DrainUntilCompletedAsync(connecting);
        }
    }

    private sealed class QueuedSynchronizationContext : SynchronizationContext
    {
        private readonly Channel<(SendOrPostCallback Callback, object? State)> _callbacks =
            Channel.CreateUnbounded<(SendOrPostCallback, object?)>();

        public override void Post(SendOrPostCallback callback, object? state)
        {
            _callbacks.Writer.TryWrite((callback, state));
        }

        public async Task DrainUntilCompletedAsync(Task task)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                while (!task.IsCompleted)
                {
                    var posted = _callbacks.Reader.WaitToReadAsync(timeout.Token).AsTask();
                    if (await Task.WhenAny(task, posted) == task) break;
                    await posted;
                    if (!_callbacks.Reader.TryRead(out var callback)) continue;
                    var previous = Current;
                    try
                    {
                        SetSynchronizationContext(this);
                        callback.Callback(callback.State);
                    }
                    finally { SetSynchronizationContext(previous); }
                }
            }
            finally { timeout.Cancel(); }
        }
    }

    [Fact]
    public async Task PreparationCommandExhaustingBudgetCannotReachHandshakeOrRenewDeadline()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        var clock = new ManualTimeProvider();
        using var fixture = CreateFixture(server, isolated: true, clock);
        await using var owner = await fixture.PrepareAsync();
        fixture.Runtime.Ensure = ct =>
        {
            clock.Advance(TimeSpan.FromSeconds(AdmissionBudgetSeconds));
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<TimeoutException>(() => NativeGatewaySetupConnection.ConnectWithBudgetAsync(
            owner, owner.AuthorizeAsync, true, default, null));

        Assert.Equal(0, server.ConnectionCount);
        Assert.Null(fixture.Host.ApprovedId);
    }

    [Fact]
    public async Task FailedConnectionAndRetryRetainOriginalPreparationDeadline()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        var clock = new ManualTimeProvider();
        using var fixture = CreateFixture(server, isolated: true, clock);
        await using var owner = await fixture.PrepareAsync();
        Task Deny(CancellationToken ct)
        {
            clock.Advance(TimeSpan.FromSeconds(AdmissionBudgetSeconds - 10));
            throw new InvalidOperationException("fixture authorization denied");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeGatewaySetupConnection.ConnectWithBudgetAsync(owner, Deny, true, default, null));
        fixture.Runtime.Ensure = ct =>
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        await Assert.ThrowsAsync<TimeoutException>(() => NativeGatewaySetupConnection.ConnectAsync(owner));
        Assert.Equal(TimeSpan.FromSeconds(AdmissionBudgetSeconds).Ticks, clock.GetTimestamp());
        var starts = fixture.Events.Count(entry => entry == "start");
        await Assert.ThrowsAsync<TimeoutException>(() => NativeGatewaySetupConnection.ConnectAsync(owner));
        Assert.Equal(starts, fixture.Events.Count(entry => entry == "start"));
        Assert.Equal(1, server.ConnectionCount);
        Assert.Equal(0, server.SharedCredentialConnects);
    }

    [Fact]
    public async Task SlowRestartValidation_DoesNotReduceStartupBudgetAfterFinalizationFailure()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        var clock = new ManualTimeProvider();
        using var fixture = CreateFixture(server, timeProvider: clock);
        await using var owner = await fixture.PrepareAsync();
        await using (var initial = await NativeGatewaySetupConnection.ConnectAsync(owner))
            Assert.True(initial.IsConnected);

        owner.MarkWizardCompleted();
        fixture.Host.HealthAsync = () =>
            Task.FromException(new InvalidOperationException("fixture health failure"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => owner.CompleteAsync(default));
        Assert.False(File.Exists(fixture.ConfigPath + ".setup-reload.json"));

        fixture.Events.Clear();
        fixture.Host.Validate = () => clock.Advance(TimeSpan.FromSeconds(87));
        var delayStartup = true;
        fixture.Runtime.Ensure = _ =>
        {
            if (delayStartup)
            {
                delayStartup = false;
                clock.Advance(TimeSpan.FromSeconds(260));
            }
            return Task.CompletedTask;
        };

        await using var retry = await NativeGatewaySetupConnection.ConnectAsync(owner)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(retry.IsConnected);
        Assert.Equal(TimeSpan.FromSeconds(347), TimeSpan.FromTicks(clock.GetTimestamp()));
        Assert.True(fixture.Events.IndexOf("validate") < fixture.Events.IndexOf("start"));
    }

    [Fact]
    public async Task ExpiredFinalizationAdmission_DoesNotRunRestartPreflightOnRetry()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        var clock = new ManualTimeProvider();
        using var fixture = CreateFixture(server, timeProvider: clock);
        await using var owner = await fixture.PrepareAsync();
        var connection = await NativeGatewaySetupConnection.ConnectAsync(owner);
        var client = new GatewayAiSetupClient(connection);
        await client.DetectAsync();
        client.SelectCandidate("existing-model", Model);
        await client.StartSelectedAsync();
        Assert.True((await client.VerifyAsync()).Ok);
        var proof = client.GetVerifiedCompletion();
        await connection.DisposeAsync();

        fixture.Host.Validate = () => fixture.Runtime.Provenance = GatewayEndpointProvenanceKind.UnknownListener;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default));
        Assert.False(File.Exists(fixture.ConfigPath + ".setup-reload.json"));

        clock.Advance(TimeSpan.FromSeconds(AdmissionBudgetSeconds));
        fixture.Runtime.Provenance = GatewayEndpointProvenanceKind.ExpectedManagedGateway;
        fixture.Events.Clear();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default));

        Assert.DoesNotContain("stop", fixture.Events);
        Assert.DoesNotContain("validate", fixture.Events);
        Assert.DoesNotContain("start", fixture.Events);
        Assert.Equal(1, server.ConnectionCount);
    }

    [Fact]
    public async Task StartupRetry_CallerCancellationStopsRecovery()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        server.StartupRejectionsRemaining = 1;
        using var fixture = CreateFixture(server, isolated: true);
        await using var owner = await fixture.PrepareAsync();
        using var cancellation = new CancellationTokenSource();
        server.StartupRejected = cancellation.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => NativeGatewaySetupConnection.ConnectAsync(owner, cancellation.Token));

        Assert.Equal(1, server.ConnectionCount);
        Assert.Equal(0, server.SharedCredentialConnects);
        Assert.Null(fixture.Host.ApprovedId);
    }

    /// <summary>
    /// A gateway that no longer honours the stored operator device token must not wedge
    /// onboarding: the rejected credential is retired and the shared setup token reconnects.
    /// </summary>
    [Fact]
    public async Task RejectedOperatorDeviceToken_IsRetiredSoSetupReconnectsWithTheSharedCredential()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server, isolated: true);
        await using var owner = await fixture.PrepareAsync();
        var identity = new DeviceIdentity(owner.IdentityDirectory);
        identity.Initialize();
        identity.StoreDeviceToken(StaleDeviceToken);
        Assert.Equal(StaleDeviceToken, DeviceIdentity.TryReadStoredDeviceToken(owner.IdentityDirectory));

        await using var connection = await NativeGatewaySetupConnection.ConnectAsync(owner);

        Assert.True(connection.IsConnected);
        Assert.Null(DeviceIdentity.TryReadStoredDeviceToken(owner.IdentityDirectory));
        var reloaded = new DeviceIdentity(owner.IdentityDirectory);
        reloaded.Initialize();
        Assert.Equal(identity.DeviceId, reloaded.DeviceId);
    }

    /// <summary>
    /// A device token the gateway still honours must survive the connect unchanged.
    /// </summary>
    [Fact]
    public async Task AcceptedOperatorDeviceToken_IsPreservedAcrossSetupConnect()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        server.AcceptedDeviceToken = StaleDeviceToken;
        using var fixture = CreateFixture(server, isolated: true);
        await using var owner = await fixture.PrepareAsync();
        var identity = new DeviceIdentity(owner.IdentityDirectory);
        identity.Initialize();
        identity.StoreDeviceToken(StaleDeviceToken);

        await using var connection = await NativeGatewaySetupConnection.ConnectAsync(owner);

        Assert.True(connection.IsConnected);
        Assert.Equal(StaleDeviceToken, DeviceIdentity.TryReadStoredDeviceToken(owner.IdentityDirectory));
    }

    /// <summary>
    /// Recovery must fail closed when the listener is no longer the verified managed Gateway.
    /// Driven through the production connect path: the gateway rejects the stored token, the
    /// endpoint's ownership changes before recovery re-verifies it, and nothing is retired,
    /// disclosed, or paired on the word of a process whose ownership cannot be proven.
    /// </summary>
    [Fact]
    public async Task Recovery_IsRefusedThroughConnectWhenGatewayOwnershipFailsVerification()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server, isolated: true);
        await using var owner = await fixture.PrepareAsync();
        var identity = new DeviceIdentity(owner.IdentityDirectory);
        identity.Initialize();
        identity.StoreDeviceToken(StaleDeviceToken);

        // Ownership changes only once the gateway has rejected the stored token, so the
        // staged authorization still succeeds and recovery is genuinely reached.
        server.DeviceTokenRejected = () =>
            fixture.Runtime.Provenance = GatewayEndpointProvenanceKind.UnknownListener;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NativeGatewaySetupConnection.ConnectAsync(owner));

        Assert.Contains("ownership could not be verified", error.Message);
        Assert.Equal(1, server.DeviceTokenRejections);
        Assert.Equal(StaleDeviceToken, DeviceIdentity.TryReadStoredDeviceToken(owner.IdentityDirectory));
        Assert.Equal(0, server.SharedCredentialConnects);
        Assert.Null(fixture.Host.ApprovedId);
    }

    /// <summary>
    /// Recovery must fail closed when the isolated setup credential or port drifted, since the
    /// shared token it would fall back to is no longer the one this session was staged against.
    /// Driven through the production connect path.
    /// </summary>
    [Fact]
    public async Task Recovery_IsRefusedThroughConnectWhenSetupCredentialChanged()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server, isolated: true);
        await using var owner = await fixture.PrepareAsync();
        var identity = new DeviceIdentity(owner.IdentityDirectory);
        identity.Initialize();
        identity.StoreDeviceToken(StaleDeviceToken);

        server.DeviceTokenRejected = () => fixture.Host.IsolatedConfiguration =
            new(server.Endpoint.Port, "rotated-setup-token-not-a-production-credential");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NativeGatewaySetupConnection.ConnectAsync(owner));

        Assert.Contains("port or token changed", error.Message);
        Assert.Equal(1, server.DeviceTokenRejections);
        Assert.Equal(StaleDeviceToken, DeviceIdentity.TryReadStoredDeviceToken(owner.IdentityDirectory));
        Assert.Equal(0, server.SharedCredentialConnects);
        Assert.Null(fixture.Host.ApprovedId);
    }

    /// <summary>
    /// Recovery is budgeted once per staged session so a gateway that keeps rejecting cannot
    /// drive repeated credential deletion.
    /// </summary>
    [Fact]
    public async Task Recovery_IsBudgetedOncePerStagedSession()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server, isolated: true);
        await using var owner = await fixture.PrepareAsync();
        var identity = new DeviceIdentity(owner.IdentityDirectory);
        identity.Initialize();
        identity.StoreDeviceToken(StaleDeviceToken);

        Assert.True(await owner.RecoverRejectedOperatorTokenAsync(StaleDeviceToken, default));
        identity.StoreDeviceToken(StaleDeviceToken);

        Assert.False(await owner.RecoverRejectedOperatorTokenAsync(StaleDeviceToken, default));
        Assert.Equal(StaleDeviceToken, DeviceIdentity.TryReadStoredDeviceToken(owner.IdentityDirectory));
    }

    [Fact]
    public async Task FinalizationReportsRealSubstepsBeforePausedHealthAndPublishesOnlyAfterVerification()
    {
        using var loading = new SetupLoadingProgress();
        using var scope = loading.Begin(SetupLoadingGroup.Finishing, SetupLoadingStep.Drain);
        var checkProgress = false;
        object Respond(string method, JsonElement parameters)
        {
            if (checkProgress && method == "openclaw.setup.verify")
                Assert.Equal(SetupLoadingStep.VerifyModel, loading.Current!.Step);
            return Reply(method, parameters);
        }
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Respond), Token);
        using var fixture = CreateFixture(server, isolated: true);
        await using var session = await fixture.PrepareAsync();
        GatewayAiSetupCompletion proof;
        await using (var connection = await NativeGatewaySetupConnection.ConnectAsync(session))
        {
            var client = new GatewayAiSetupClient(connection, Model);
            await client.VerifyConfiguredAsync(Model);
            proof = client.GetVerifiedCompletion();
        }
        fixture.Host.Validate = () => Assert.Equal(SetupLoadingStep.CheckConfiguration, loading.Current!.Step);
        var healthOccurrence = server.Requests.Count(request => request.Method == "health") + 1;
        server.HoldResponses("health");
        fixture.Runtime.Stop = () => Assert.Equal(SetupLoadingStep.StopGateway, loading.Current!.Step);
        var stages = new List<SetupLoadingStep>();
        loading.Changed += () => { if (loading.Current is { } current) stages.Add(current.Step); };
        checkProgress = true;
        var completing = session.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default,
            afterVerification: (_, _) =>
            {
                Assert.Equal(SetupLoadingStep.ReconcileLocalAi, loading.Current!.Step);
                return Task.CompletedTask;
            }, progress: scope);
        try
        {
            await server.WaitForRequestAsync("health", occurrence: healthOccurrence).WaitAsync(FinalizationStepTimeout);
            Assert.Equal(SetupLoadingStep.CheckHealth, loading.Current!.Step);
            Assert.False(completing.IsCompleted);
            Assert.Empty(fixture.Registry.GetAll());
        }
        finally { server.ReleaseResponses("health"); }
        await completing;
        Assert.Contains(SetupLoadingStep.ApplyCapabilities, stages);
        Assert.Contains(SetupLoadingStep.RestartGateway, stages);
        Assert.Contains(SetupLoadingStep.VerifyModel, stages);
        Assert.Contains(SetupLoadingStep.PublishGateway, stages);
        Assert.True(session.IsPublished);
    }

    [Fact]
    public async Task PublishedProgressReportsRecoveryBeforeWaitingThenFreshConnectionAndModelCheck()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server, isolated: true);
        GatewayAiSetupCompletion proof;
        await using (var session = await fixture.PrepareAsync())
        {
            await using (var connection = await NativeGatewaySetupConnection.ConnectAsync(session))
            {
                var client = new GatewayAiSetupClient(connection, Model);
                await client.VerifyConfiguredAsync(Model);
                proof = client.GetVerifiedCompletion();
            }
            await session.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default);
        }
        var runtime = new NativeGatewaySetupTests.Runtime(fixture.Events);
        await using var manager = new GatewayConnectionManager(
            new CredentialResolver(DeviceIdentityFileReader.Instance), new GatewayClientFactory(),
            fixture.Registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync(proof.GatewayId);
        using var loading = new SetupLoadingProgress();
        using var scope = loading.Begin(SetupLoadingGroup.Finishing, SetupLoadingStep.StartCompanion);
        var stages = new List<SetupLoadingStep>();
        loading.Changed += () => { if (loading.Current is { } current) stages.Add(current.Step); };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        // Synthetic managed-use intent tests the wait signal, not a real inference runtime.
        var expected = proof with { RequiresManagedLocalAi = true };
        var verification = SetupNativeCompletionVerifier.VerifyAsync(fixture.Temp.Path, expected, deadline.Token, manager,
            async (_, ct) =>
            {
                Assert.Equal(SetupLoadingStep.RecoverLocalAi, loading.Current!.Step);
                entered.SetResult();
                await release.Task.WaitAsync(ct);
            }, captureReadiness: true, progress: scope);
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            Assert.False(verification.IsCompleted);
        }
        finally { release.TrySetResult(); }
        var ready = await verification;
        Assert.NotNull(ready.ReadyBinding);
        Assert.True(stages.IndexOf(SetupLoadingStep.RecoverLocalAi) > stages.IndexOf(SetupLoadingStep.ConnectGateway));
        Assert.True(stages.IndexOf(SetupLoadingStep.ReconnectGateway) > stages.IndexOf(SetupLoadingStep.RecoverLocalAi));
        Assert.True(stages.IndexOf(SetupLoadingStep.VerifyModel) > stages.IndexOf(SetupLoadingStep.ReconnectGateway));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MutationRequest_DrainsDispatchedRpcWhenCallerCancels(bool staged)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        object Respond(string method, JsonElement parameters)
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("The mutation test did not release its fixture response.");
            return Reply(method, parameters);
        }
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Respond), Token);
        using var fixture = CreateFixture(server, isolated: true);
        await using var owner = await fixture.PrepareAsync();
        await using var connection = await NativeGatewaySetupConnection.ConnectAsync(owner);
        IGatewayAiSetupTransport transport = staged ? connection :
            new GatewayAiSetupTransport(connection.Client, () => connection.Route, owner.AuthorizeAsync);
        using var cancellation = new CancellationTokenSource();
        var request = transport.RequestMutationAsync("openclaw.setup.activate.start",
            new { sessionId = "mutation-drain-test" }, 15_000, cancellation.Token);
        try
        {
            Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(10))));
            cancellation.Cancel();
            await Task.Delay(50);
            Assert.False(request.IsCompleted);
        }
        finally { release.Set(); }
        Assert.True((await request).GetProperty("done").GetBoolean());
    }

    private static object Reply(string method, JsonElement parameters) => method switch
    {
        "openclaw.setup.detect" => new
        {
            candidates = new[] { new { kind = "existing-model", label = "Fixture", detail = "Synthetic", modelRef = Model, recommended = true } },
            manualProviders = Array.Empty<object>(), workspace = "fixture-workspace", setupComplete = true, configuredModel = Model,
        },
        "openclaw.setup.verify" => new { ok = true, modelRef = Model, latencyMs = 1 },
        "openclaw.setup.activate.start" => new
        {
            sessionId = parameters.GetProperty("sessionId").GetString(), done = true, status = "done",
            modelActivation = new { modelRef = Model, gatewayRestartRequired = false },
        },
        "wizard.cancel" => new { status = "cancelled" },
        _ => throw new InvalidOperationException("Unexpected fixture setup method: " + method),
    };

    private static NativeGatewaySetupTests.Fixture CreateFixture(FixtureGatewayServer server, bool isolated = false, TimeProvider? timeProvider = null)
    {
        var fixture = new NativeGatewaySetupTests.Fixture(server.Endpoint.Port,
            isolated ? NativeGatewayContract.IsolatedSessionV1 : NativeGatewayContract.Legacy, timeProvider);
        fixture.Host.IsolatedConfiguration = new(server.Endpoint.Port, Token);
        if (!isolated)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fixture.ConfigPath)!);
            File.WriteAllText(fixture.ConfigPath, JsonSerializer.Serialize(new
            {
                gateway = new { mode = "local", bind = "loopback", port = server.Endpoint.Port,
                    auth = new { mode = "token", token = Token }, reload = new { mode = "hybrid" } },
                models = new { sentinel = "preserved" },
            }));
        }
        fixture.Runtime.StopConnections = () => server.CloseConnectionsAsync();
        return fixture;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FocusedAiPreparation_PublishesOnlyAfterRestartVerification(bool isolated)
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server, isolated);
        var released = false;
        fixture.Runtime.Release = () => released = fixture.Registry.ActiveGatewayId is not null;
        await using var owner = await fixture.PrepareAsync();
        var connection = await NativeGatewaySetupConnection.ConnectAsync(owner);
        var client = new GatewayAiSetupClient(connection);
        await client.DetectAsync();
        client.SelectCandidate("existing-model", Model);
        await client.StartSelectedAsync();
        Assert.True((await client.VerifyAsync()).Ok);
        var proof = client.GetVerifiedCompletion();
        Assert.Empty(fixture.Registry.GetAll());
        SetupNativePreparation? published = null;
        using var preparation = new SetupCompletionPreparation(proof,
            _ => connection.DisposeAsync().AsTask(), owner.VerifyAsync,
            async (verified, ct) => { await owner.CompleteVerifiedAsync(verified, new CapabilitiesConfig { Camera = false }, ct); },
            (completion, _) =>
            {
                Assert.Equal(owner.Record.Id, fixture.Registry.ActiveGatewayId);
                if (isolated)
                {
                    Assert.False(File.Exists(fixture.ConfigPath));
                    Assert.Equal(NativeGatewayPackageClient.IsolatedContract, owner.Record.NativeRuntimeContract);
                    Assert.Contains("restart", fixture.Events);
                    Assert.DoesNotContain("stop", fixture.Events);
                    Assert.True(fixture.Events.IndexOf("restart") < fixture.Events.IndexOf("release"),
                        "A verified isolated Gateway must be handed to Companion instead of stopped.");
                    Assert.True(released, "The isolated Gateway must be released only after publication.");
                    Assert.Equal(new CapabilitiesConfig { Camera = false }.GetEnabledCommandIds(), fixture.Host.AppliedCommands);
                }
                else
                {
                    Assert.DoesNotContain("release", fixture.Events);
                    Assert.Equal("hybrid", fixture.Config()["gateway"]!["reload"]!["mode"]!.GetValue<string>());
                    Assert.Equal("preserved", fixture.Config()["models"]!["sentinel"]!.GetValue<string>());
                }
                Assert.True(server.Requests.Count(request => request.Method == "openclaw.setup.verify") >= 3);
                published = completion;
                return Task.CompletedTask;
            });
        Assert.Empty(fixture.Registry.GetAll());
        await preparation.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));
        var actual = Assert.IsType<SetupNativePreparation>(published);
        Assert.Equal(proof.IdentityBinding, actual.Verification.IdentityBinding);
        Assert.Equal(proof.SessionKey, actual.SessionKey);
        Assert.DoesNotContain(server.Requests, request => request.Method == "wizard.start");
        Assert.False(File.Exists(fixture.ConfigPath + ".setup-reload.json"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForeignListener_DeniesCredentialsEvenWithStoredDeviceToken(bool paired)
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server);
        await using var owner = await fixture.PrepareAsync();
        if (paired)
        {
            var identity = new DeviceIdentity(owner.IdentityDirectory);
            identity.Initialize();
            identity.StoreDeviceToken(Token);
        }
        fixture.Runtime.Provenance = GatewayEndpointProvenanceKind.UnknownListener;
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGatewaySetupConnection.ConnectAsync(owner));
        Assert.Equal(0, server.ConnectionCount);
        Assert.Empty(server.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryRequestAndReconnect_RechecksNativeOwnership(bool isolated)
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server, isolated);
        await using var owner = await fixture.PrepareAsync();
        await using var connection = await NativeGatewaySetupConnection.ConnectAsync(owner);
        var count = server.Requests.Count;
        fixture.Runtime.Provenance = GatewayEndpointProvenanceKind.UnknownListener;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            connection.RequestAsync("openclaw.setup.verify", new { agentId = "main" }, 5000, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            connection.RequestAsync("logs.tail", new { limit = 1, maxBytes = 1 }, 5000, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.Client.HandshakeAuthorizationAsync!(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.Client.ReconnectAuthorizationAsync!(default));
        Assert.Equal(count, server.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IsolatedConfigurationDriftRejectsRequestsAndReconnectsWithoutHostConfig(bool changedPort)
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server, isolated: true);
        await using var owner = await fixture.PrepareAsync();
        await using var connection = await NativeGatewaySetupConnection.ConnectAsync(owner);
        var count = server.Requests.Count;
        fixture.Host.IsolatedConfiguration = changedPort
            ? new(server.Endpoint.Port == 65535 ? 65534 : server.Endpoint.Port + 1, Token)
            : new(server.Endpoint.Port, "other-agent-token");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            connection.RequestAsync("openclaw.setup.verify", new { agentId = "main" }, 5000, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.Client.HandshakeAuthorizationAsync!(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.Client.ReconnectAuthorizationAsync!(default));
        Assert.Equal(count, server.Requests.Count);
        Assert.False(File.Exists(fixture.ConfigPath));
        Assert.Empty(fixture.Registry.GetAll());
    }

    [Fact]
    public void NativeRuntimeContractIsPartOfRetainedCompletionAuthority()
    {
        var legacy = new GatewayRecord { Id = "native", Url = "ws://127.0.0.1:18789",
            NativePackageFamilyName = "OpenClaw.Gateway_123456789abcd" };
        var isolated = legacy with { NativeRuntimeContract = NativeGatewayPackageClient.IsolatedContract };
        Assert.NotEqual(GatewayDashboardBinding.Capture(legacy), GatewayDashboardBinding.Capture(isolated));
        Assert.NotEqual(GatewayDashboardBinding.Capture(isolated),
            GatewayDashboardBinding.Capture(isolated with { NativeRuntimeContract = "unsupported" }));
    }

    [Fact]
    public async Task LostPairedIdentity_IsNotRecreatedWhenReopeningTheSameNativeSetup()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server);
        await using var owner = await fixture.PrepareAsync();
        await using (var connection = await NativeGatewaySetupConnection.ConnectAsync(owner)) { }
        var connections = server.ConnectionCount;
        var identityPath = Path.Combine(owner.IdentityDirectory, "device-key-ed25519.json");
        File.Delete(identityPath);
        await Assert.ThrowsAsync<SetupNativeOwnershipException>(() => NativeGatewaySetupConnection.ConnectAsync(owner));
        Assert.False(File.Exists(identityPath));
        Assert.Equal(connections, server.ConnectionCount);
    }

    [Theory]
    [InlineData("gateway")]
    [InlineData("identity")]
    [InlineData("session")]
    [InlineData("agent")]
    [InlineData("model")]
    public async Task ChangedCompletionAuthority_CannotPublish(string changed)
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server);
        await using var owner = await fixture.PrepareAsync();
        GatewayAiSetupCompletion proof;
        await using (var connection = await NativeGatewaySetupConnection.ConnectAsync(owner))
        {
            var client = new GatewayAiSetupClient(connection, Model);
            await client.VerifyConfiguredAsync(Model);
            proof = client.GetVerifiedCompletion();
        }
        proof = changed switch
        {
            "gateway" => proof with { GatewayId = "another-gateway" },
            "identity" => proof with { IdentityBinding = new string('F', 64) },
            "session" => proof with { SessionKey = "agent:main:other" },
            "agent" => proof with { AgentId = "other", SessionKey = "agent:other:main" },
            _ => proof with { ModelRef = "fixture/other-model" },
        };
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default));
        Assert.Empty(fixture.Registry.GetAll());
        Assert.Equal("preserved", fixture.Config()["models"]!["sentinel"]!.GetValue<string>());
    }

    [Fact]
    public async Task UnsupportedHandshake_OffersOnlyExplicitClassicFallbackWithoutMutation()
    {
        await using var server = await FixtureGatewayServer.StartAsync(
            GatewayScenario.CreateNativeSetup(Reply, advertiseSetup: false), Token);
        using var fixture = CreateFixture(server);
        await using var owner = await fixture.PrepareAsync();
        await using var connection = await NativeGatewaySetupConnection.ConnectAsync(owner);
        var client = new GatewayAiSetupClient(connection);
        Assert.Null(await client.DetectAsync());
        Assert.Equal(GatewayAiSetupPhase.ClassicWizardRequired, client.Phase);
        Assert.Throws<InvalidOperationException>(() => client.GetVerifiedCompletion());
        Assert.DoesNotContain(server.Requests, request => request.Method.StartsWith("openclaw.setup", StringComparison.Ordinal));
        Assert.Empty(fixture.Registry.GetAll());
    }

    [Fact]
    public async Task OwnedRestart_ChangesHandshakeGenerationWithoutChangingIdentityOrProfile()
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server);
        await using var owner = await fixture.PrepareAsync();
        await using var connection = await NativeGatewaySetupConnection.ConnectAsync(owner);
        var route = connection.Route;
        var generation = connection.Generation;
        await connection.RestartAsync(default);
        Assert.True(connection.Generation > generation);
        Assert.Equal(route, connection.Route);
        Assert.Empty(fixture.Registry.GetAll());
        Assert.Equal("preserved", fixture.Config()["models"]!["sentinel"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PostRestartVerification_BorrowsNormalOwnerAndRejectsUnownedOrReplacedAuthority(bool isolated)
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server, isolated);
        GatewayAiSetupCompletion proof;
        await using (var owner = await fixture.PrepareAsync())
        {
            await using (var connection = await NativeGatewaySetupConnection.ConnectAsync(owner))
            {
                var client = new GatewayAiSetupClient(connection, Model);
                await client.VerifyConfiguredAsync(Model);
                proof = client.GetVerifiedCompletion();
            }
            await owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SetupNativeCompletionVerifier.VerifyAsync(fixture.Temp.Path, proof, default));
        var normalRuntime = new NativeGatewaySetupTests.Runtime(fixture.Events)
        {
            StopConnections = () => server.CloseConnectionsAsync(),
        };
        var handshakeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseHandshake = new ManualResetEventSlim();
        await using var manager = new GatewayConnectionManager(
            new CredentialResolver(DeviceIdentityFileReader.Instance), new GatewayClientFactory(),
            fixture.Registry, new PausedHandshakeLogger(handshakeEntered, releaseHandshake), nativeGatewayRuntime: normalRuntime);
        var connecting = manager.ConnectAsync(proof.GatewayId);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<SetupVerifiedNativeRoute> verifying;
        try
        {
            await handshakeEntered.Task.WaitAsync(deadline.Token);
            Assert.True(manager.OperatorClient is { IsConnectedToGateway: true, HasHandshakeSnapshot: true });
            Assert.Equal(RoleConnectionState.Connecting, manager.CurrentSnapshot.OperatorState);
            verifying = SetupNativeCompletionVerifier.VerifyAsync(fixture.Temp.Path, proof, deadline.Token, manager);
            Assert.False(verifying.IsCompleted);
        }
        finally { releaseHandshake.Set(); }
        await connecting;
        var verified = await verifying;
        SetupNativeVerification.RequireSame(proof, verified);
        var borrowed = manager.OperatorClient;
        var connections = server.ConnectionCount;
        normalRuntime.Provenance = GatewayEndpointProvenanceKind.UnknownListener;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SetupNativeCompletionVerifier.VerifyAsync(fixture.Temp.Path, proof, deadline.Token, manager));
        Assert.Same(borrowed, manager.OperatorClient);
        Assert.Equal(connections, server.ConnectionCount);
        normalRuntime.Provenance = GatewayEndpointProvenanceKind.ExpectedManagedGateway;
        var changed = fixture.Registry.GetActive()! with { NativePackageFamilyName = "OpenClaw.Gateway_otherfamily" };
        fixture.Registry.AddOrUpdate(changed);
        fixture.Registry.Save();
        await Assert.ThrowsAsync<SetupNativeOwnershipException>(() =>
            SetupNativeCompletionVerifier.VerifyAsync(fixture.Temp.Path, proof, deadline.Token, manager));
    }

    [Fact]
    public async Task AuthorityReplacementDuringRecoveryStopsBeforeFinalModelRpc()
    {
        var verifyCalls = 0;
        object Respond(string method, JsonElement parameters)
        {
            if (method == "openclaw.setup.verify")
                Interlocked.Increment(ref verifyCalls);
            return Reply(method, parameters);
        }
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Respond), Token);
        using var fixture = CreateFixture(server, isolated: true);
        GatewayAiSetupCompletion proof;
        await using (var owner = await fixture.PrepareAsync())
        {
            await using (var connection = await NativeGatewaySetupConnection.ConnectAsync(owner))
            {
                var client = new GatewayAiSetupClient(connection, Model);
                await client.VerifyConfiguredAsync(Model);
                proof = client.GetVerifiedCompletion();
            }
            await owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default);
        }
        var runtime = new NativeGatewaySetupTests.Runtime(fixture.Events)
        {
            StopConnections = () => server.CloseConnectionsAsync()
        };
        await using var manager = new GatewayConnectionManager(
            new CredentialResolver(DeviceIdentityFileReader.Instance), new GatewayClientFactory(),
            fixture.Registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync(proof.GatewayId);
        var callsBeforeReplacement = Volatile.Read(ref verifyCalls);
        var connectionsAtReplacement = -1;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await Assert.ThrowsAsync<SetupNativeOwnershipException>(() =>
            SetupNativeCompletionVerifier.VerifyAsync(fixture.Temp.Path, proof, deadline.Token, manager,
                (_, _) =>
                {
                    connectionsAtReplacement = server.ConnectionCount;
                    var original = fixture.Registry.GetActive()!;
                    fixture.Registry.AddOrUpdate(original with { Id = "replacement" });
                    fixture.Registry.SetActive("replacement");
                    fixture.Registry.Save();
                    return Task.CompletedTask;
                }));

        Assert.Equal(callsBeforeReplacement, Volatile.Read(ref verifyCalls));
        Assert.True(connectionsAtReplacement > 0);
        Assert.Equal(connectionsAtReplacement, server.ConnectionCount);
    }

    private sealed class PausedHandshakeLogger(TaskCompletionSource entered, ManualResetEventSlim release) : IOpenClawLogger
    {
        public void Info(string message)
        {
            if (message != "Handshake complete (hello-ok)") return;
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("The test did not release the authenticated handshake.");
        }
        public void Debug(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? ex = null) { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishedVerifierEnforcesRecoveryAndModelPhaseTokens(bool blockModel)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseModel = new ManualResetEventSlim();
        var block = false;
        object Respond(string method, JsonElement parameters)
        {
            if (block && blockModel && method == "openclaw.setup.verify")
            {
                entered.TrySetResult();
                if (!releaseModel.Wait(TimeSpan.FromSeconds(20)))
                    throw new TimeoutException("The test did not release model verification.");
            }
            return Reply(method, parameters);
        }
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Respond), Token);
        using var fixture = CreateFixture(server, isolated: true);
        GatewayAiSetupCompletion proof;
        await using (var owner = await fixture.PrepareAsync())
        {
            await using (var connection = await NativeGatewaySetupConnection.ConnectAsync(owner))
            {
                var client = new GatewayAiSetupClient(connection, Model);
                await client.VerifyConfiguredAsync(Model);
                proof = client.GetVerifiedCompletion();
            }
            await owner.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default);
        }
        var runtime = new NativeGatewaySetupTests.Runtime(fixture.Events)
        {
            StopConnections = () => server.CloseConnectionsAsync()
        };
        await using var manager = new GatewayConnectionManager(
            new CredentialResolver(DeviceIdentityFileReader.Instance), new GatewayClientFactory(),
            fixture.Registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        await manager.ConnectAsync(proof.GatewayId);
        // Establish the real fixture handshake before measuring a manual-clock phase.
        // ConnectAsync can return before the operator handshake is published.
        using (var ready = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            await GatewayAiSetupTransport.BorrowNativeAsync(
                fixture.Temp.Path, manager, proof.GatewayId, ready.Token, proof.EndpointBinding);
        var clock = new ManualTimeProvider();
        using var caller = new CancellationTokenSource();
        CancellationToken recoveryToken = default;
        async Task Recover(GatewayAiSetupCompletion _, CancellationToken ct)
        {
            recoveryToken = ct;
            if (blockModel) return;
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }
        block = true;
        var verifying = SetupNativeCompletionVerifier.VerifyAsync(
            fixture.Temp.Path, proof, caller.Token, manager, Recover, clock);
        try
        {
            var admission = await Task.WhenAny(entered.Task, verifying).WaitAsync(TimeSpan.FromSeconds(15));
            if (ReferenceEquals(admission, verifying))
                await verifying; // Surface a pre-phase failure instead of masking it as an entry timeout.
            Assert.True(entered.Task.IsCompleted);
            clock.Advance(blockModel ? SetupNativeCompletionTiming.ModelVerification : SetupNativeCompletionTiming.ModelRecovery);
            var error = await Assert.ThrowsAsync<SetupNativeCompletionTimeoutException>(() => verifying.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains(blockModel ? "selected AI model" : "Local AI recovery", error.Message);
            Assert.False(caller.IsCancellationRequested);
            if (!blockModel) Assert.True(recoveryToken.IsCancellationRequested);
        }
        finally
        {
            block = false;
            releaseModel.Set();
            caller.Cancel();
            try { await verifying.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception) when (verifying.IsCompleted) { }
        }
        using var retryDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var verified = await SetupNativeCompletionVerifier.VerifyAsync(
            fixture.Temp.Path, proof, retryDeadline.Token, manager, timeProvider: clock);
        SetupNativeVerification.RequireSame(proof, verified);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativePreparationMalformedDiscoveryRetainsOneAuthenticatedOwnerForLocalRecovery(bool isolated)
    {
        object Respond(string method, JsonElement parameters) =>
            method == "openclaw.setup.detect" ? new { malformed = true } : Reply(method, parameters);
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Respond), Token);
        using var fixture = CreateFixture(server, isolated);
        await using var session = await fixture.PrepareAsync();
        await using var preparation = await GatewayAiPreparation.PrepareNativeAsync(session, default);
        Assert.Equal(GatewayAiDiscoveryFailure.InvalidResponse, preparation.DiscoveryFailure);
        var transferred = preparation.Take();
        var connection = Assert.IsType<NativeGatewaySetupConnection>(transferred.Transport);
        await preparation.DisposeAsync();
        Assert.True(connection.IsConnected);
        Assert.Single(server.Requests, request => request.Method == "openclaw.setup.detect");
        Assert.Empty(fixture.Registry.GetAll());
        Assert.Throws<SetupNativeOwnershipException>(() => preparation.Take());
        await transferred.Owner.DisposeAsync();
        Assert.False(connection.IsConnected);
        Assert.DoesNotContain(server.Requests, request => request.Method.StartsWith("openclaw.setup.activate", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeReadOnlyBorrowNeverStartsRuntimeEvenWhenListenerStopsBeforeAuthorization(bool stopBeforeBorrow)
    {
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateNativeSetup(Reply), Token);
        using var fixture = CreateFixture(server, isolated: true);
        GatewayAiSetupCompletion proof;
        await using (var session = await fixture.PrepareAsync())
        {
            await using (var connection = await NativeGatewaySetupConnection.ConnectAsync(session))
            {
                var client = new GatewayAiSetupClient(connection, Model);
                await client.VerifyConfiguredAsync(Model);
                proof = client.GetVerifiedCompletion();
            }
            await session.CompleteVerifiedAsync(proof, new CapabilitiesConfig(), default);
        }
        var runtime = new NativeGatewaySetupTests.Runtime(fixture.Events);
        await using var manager = new GatewayConnectionManager(
            new CredentialResolver(DeviceIdentityFileReader.Instance), new GatewayClientFactory(),
            fixture.Registry, NullLogger.Instance, nativeGatewayRuntime: runtime);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await manager.ConnectAsync(proof.GatewayId);
        await GatewayAiSetupTransport.BorrowNativeAsync(fixture.Temp.Path, manager, proof.GatewayId, deadline.Token);
        if (stopBeforeBorrow)
        {
            await runtime.StopAsync(deadline.Token);
            runtime.Provenance = GatewayEndpointProvenanceKind.NoListener;
        }
        fixture.Events.Clear();
        var connections = server.ConnectionCount;
        var borrowing = GatewayAiSetupTransport.BorrowAsync(fixture.Temp.Path, manager, proof.GatewayId,
            deadline.Token, proof.EndpointBinding, readOnlyRequests: true);
        if (stopBeforeBorrow) await Assert.ThrowsAsync<InvalidOperationException>(() => borrowing);
        else
        {
            var borrowed = await borrowing;
            await borrowed.RequestAsync("config.get", new { }, 15_000, deadline.Token);
            var probes = server.Requests.Count(request => request.Method == "openclaw.setup.verify");
            await SetupNativeCompletionVerifier.ConfirmReadinessAuthorityAsync(
                fixture.Temp.Path, proof, manager, deadline.Token);
            Assert.Equal(probes, server.Requests.Count(request => request.Method == "openclaw.setup.verify"));
        }
        Assert.Contains("inspect", fixture.Events);
        Assert.DoesNotContain("start", fixture.Events);
        Assert.DoesNotContain("restart", fixture.Events);
        Assert.Equal(connections, server.ConnectionCount);
    }
}
