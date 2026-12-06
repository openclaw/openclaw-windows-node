using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenClaw.Connection.NativeGateway;
using OpenClaw.Shared;
using OpenClaw.TestSupport;

namespace OpenClaw.Connection.Tests;

public sealed class IsolatedGatewayRuntimeTests : IAsyncDisposable
{
    private const int Port = 19001;
    private const int ProcessId = 4321;
    private const string Sid = "S-1-5-21-fixture";
    private const string Family = "OpenClaw.Gateway_123456789abcd";
    private const string OtherFamily = "OpenClawFoundation.OpenClawGateway_123456789abcd";
    // Hang guard for one event-driven step; only absorbs CI scheduling delay.
    private static readonly TimeSpan StepTimeout =
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_TEST_GATEWAY_STEP_TIMEOUT_SECONDS"), out var stepSeconds) && stepSeconds > 0
            ? TimeSpan.FromSeconds(stepSeconds) : TimeSpan.FromSeconds(15);
    private static readonly DateTime s_startTime =
        new(2026, 9, 29, 12, 0, 0, DateTimeKind.Utc);

    private readonly NativeGatewayPackage _package = FixturePackage();
    private readonly GatewayRecord _record = new()
    {
        Id = "gw-isolated",
        Url = $"ws://127.0.0.1:{Port}",
        NativePackageFamilyName = Family,
        NativeRuntimeContract = NativeGatewayPackageClient.IsolatedContract,
        SharedGatewayToken = "fixture-token",
        IsLocal = true
    };
    private readonly List<string> _calls = [];
    private readonly List<(string Family, string Command)> _packageCalls = [];
    private readonly RecordingLogger _log = new();
    private readonly IsolatedGatewayRuntime _runtime;
    private WindowsTcpListenerInfo[] _listeners =
        [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
    private string _state = "running";
    private bool _listenOnStart;
    private ulong _hostSequence = 77;
    private Func<ulong>? _sequenceSource;
    private bool _snapshotComplete = true;
    private Exception? _statusFailure;
    private Exception? _stopFailure;
    private string _otherState = "running";
    private bool _stopKeepsRunning;
    private readonly ManualTimeProvider _clock = new();
    private string _startState = "running";
    private TimeSpan _startDuration;
    private Action? _beforeStatus;
    private bool _failStart;
    private Func<CancellationToken, Task>? _duringStart;
    private Func<CancellationToken, Task>? _duringStatus;
    private int _reportedPort = Port;
    private string? _sessionState;
    private bool _configMissing;
    private string _restoredToken = "fixture-token";
    private Action? _duringSetup;
    private bool _supportsLaunchReceipts;
    private string? _launchAttemptId;
    private bool _adoptStart;
    private bool _loseStartAcknowledgement;
    private bool _refuseConditionalStop;
    // Models the MCP App sandbox listener beside the Gateway port and the package projections of it.
    private int? _auxiliaryPort;
    private bool _omitReportedPort;
    private bool _omitOwnership;
    // Ports whose live listener answers with the Gateway protocol's connect.challenge, or not at all.
    private int[] _gatewayProtocolPorts = [Port];
    private int[] _unansweredProtocolPorts = [];
    // Runs as each listener snapshot is taken, so a test can change the TCP table during verification.
    private Action? _onCapture;

    public IsolatedGatewayRuntimeTests()
    {
        var client = new NativeGatewayPackageClient(async (package, args, ct) =>
        {
            _calls.Add(string.Join(" ", args));
            _packageCalls.Add((package.PackageFamilyName, string.Join(" ", args)));
            bool other = package.PackageFamilyName == OtherFamily;
            int port = other ? Port + 1 : _reportedPort;
            int processId = other ? 4567 : ProcessId;
            if (args.SequenceEqual(["gateway-service", "status", "--json"]) && _statusFailure is not null)
                throw _statusFailure;
            if (args.SequenceEqual(["gateway-service", "status", "--json"]))
            {
                if (_duringStatus is not null) await _duringStatus(ct);
                _beforeStatus?.Invoke();
            }
            if (args.Take(2).SequenceEqual(["gateway-service", "start"]))
            {
                if (_supportsLaunchReceipts && !_adoptStart)
                    _launchAttemptId = args[3];
                if (_duringStart is not null) await _duringStart(ct);
                _clock.Advance(_startDuration);
                if (_failStart)
                    return new NativeGatewayCommandResult(1,
                        """{"ok":false,"schemaVersion":1,"command":"gateway-service start","integration":{"kind":"isolated-session","version":1},"error":{"code":"cli_error","message":"The gateway process started but is not listening yet."}}""");
                if (other) _otherState = "running";
                else _state = _startState;
                if (_listenOnStart)
                {
                    _listeners = [.. _listeners.Where(l => l.Port != port),
                        new(IPAddress.Loopback, port, processId, "fixture", null)];
                    if (_auxiliaryPort is int auxiliary && !other)
                        _listeners = [.. _listeners.Where(l => l.Port != auxiliary),
                            new(IPAddress.Loopback, auxiliary, processId, "fixture", null)];
                }
                if (_loseStartAcknowledgement)
                    throw new TimeoutException("fixture lost start acknowledgement");
            }
            if (args.SequenceEqual(["setup", "--json"]))
            {
                _sessionState = "running";
                _duringSetup?.Invoke();
                return new NativeGatewayCommandResult(0,
                    """{"ok":true,"schemaVersion":1,"command":"setup","integration":{"kind":"isolated-session","version":1},"session":{"state":"ready","sandboxId":"iso:fixture"}}""");
            }
            if (args.SequenceEqual(
                ["companion", "prepare", "--port", Port.ToString(), "--restore-token-stdin", "--json"]))
            {
                _configMissing = false;
                return new NativeGatewayCommandResult(0,
                    JsonSerializer.Serialize(new
                    {
                        ok = true,
                        schemaVersion = 1,
                        command = "companion prepare",
                        integration = new { kind = "isolated-session", version = 1 },
                        companion = new { port = Port, token = _restoredToken }
                    }));
            }
            if (args.Take(2).SequenceEqual(["gateway-service", "stop"]))
            {
                if (_stopFailure is not null)
                    throw _stopFailure;
                if (args.Contains("--if-attempt-id"))
                {
                    bool refused = _refuseConditionalStop || args[3] != _launchAttemptId;
                    if (!refused)
                    {
                        _state = "stopped";
                        _listeners = [];
                    }
                    return new NativeGatewayCommandResult(refused ? 1 : 0, JsonSerializer.Serialize(new
                    {
                        ok = !refused, schemaVersion = 1, command = "gateway-service stop",
                        integration = new { kind = "isolated-session", version = 1, gatewayLaunch = new { version = 1 } },
                        gateway = new { launch = new { version = 1, attemptId = args[3],
                            stopOutcome = refused ? "refused" : "stopped",
                            refusal = _refuseConditionalStop ? "ownership-unverified" : "attempt-mismatch" } },
                        error = new { type = "launch_ownership_refused" }
                    }));
                }
                if (!_stopKeepsRunning)
                {
                    if (other) _otherState = "stopped";
                    else _state = "stopped";
                    _listeners = _listeners.Where(l => l.Port != port).ToArray();
                }
            }
            string state = other ? _otherState : _state;
            object gateway = state == "running"
                ? RunningGateway(state, port, processId, other ? (ulong)88 : 77, other)
                : _configMissing
                    ? new { state, readiness = new
                        { state = "absent", reason = "config-file-missing" } }
                    : new { state };
            var response = new Dictionary<string, object?>
            {
                ["ok"] = _sessionState != "stale",
                ["schemaVersion"] = 1,
                ["command"] = string.Join(" ", args.Take(2)),
                ["integration"] = new { kind = "isolated-session", version = 1 },
                ["gateway"] = gateway
            };
            if (_sessionState is not null)
                response["session"] = new { state = _sessionState };
            if (_sessionState == "stale")
                response["error"] = new { message = "The isolated session is stale." };
            if (_supportsLaunchReceipts)
            {
                response["integration"] = new { kind = "isolated-session", version = 1, gatewayLaunch = new { version = 1 } };
                var gatewayJson = JsonSerializer.SerializeToNode(gateway)!.AsObject();
                if (_launchAttemptId is not null)
                {
                    var launch = new JsonObject { ["version"] = 1, ["attemptId"] = _launchAttemptId };
                    if (args[1] == "start") launch["disposition"] = _adoptStart ? "adopted" : "created";
                    gatewayJson["launch"] = launch;
                }
                response["gateway"] = gatewayJson;
            }
            return new NativeGatewayCommandResult(_sessionState == "stale" ? 1 : 0,
                JsonSerializer.Serialize(response));
        });
        _runtime = new IsolatedGatewayRuntime(new Resolver(_package, FixturePackage(OtherFamily)), client,
            () =>
            {
                _onCapture?.Invoke();
                return new WindowsTcpListenerSnapshotResult(_listeners, _snapshotComplete, true);
            },
            () => new Dictionary<int, ulong> { [ProcessId] = _sequenceSource?.Invoke() ?? _hostSequence, [4567] = 88 },
            _ => true, timeProvider: _clock, logger: _log,
            probeGatewayProtocol: (endpoint, _, _) => Task.FromResult(
                _gatewayProtocolPorts.Contains(endpoint.Port) ? GatewayProtocolProbeResult.Gateway
                : _unansweredProtocolPorts.Contains(endpoint.Port) ? GatewayProtocolProbeResult.Unavailable
                : GatewayProtocolProbeResult.OtherProtocol));
    }

    private JsonObject RunningGateway(string state, int port, int processId, ulong sequence, bool other)
    {
        var listeners = new JsonArray(Listener(port));
        if (_auxiliaryPort is int auxiliary && !other)
            listeners.Add(Listener(auxiliary));
        var gateway = new JsonObject { ["state"] = state };
        if (!_omitReportedPort)
            gateway["port"] = port;
        if (!_omitOwnership)
            gateway["ownership"] = new JsonObject
            {
                ["sandboxId"] = "iso:fixture",
                ["agentUserSid"] = Sid,
                ["listeners"] = listeners
            };
        return gateway;

        JsonObject Listener(int listenerPort) => new()
        {
            ["port"] = listenerPort,
            ["processId"] = processId,
            ["processStartTimeUtc"] = s_startTime,
            ["sequenceNumber"] = sequence
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiptCreatedStartRetainsPreselectedIdAcrossLostAcknowledgement(bool lostAcknowledgement)
    {
        _supportsLaunchReceipts = true;
        _state = "stopped";
        _listeners = [];
        _listenOnStart = true;
        _loseStartAcknowledgement = lostAcknowledgement;
        if (lostAcknowledgement)
            await Assert.ThrowsAsync<NativeGatewayStartupTimeoutException>(() => _runtime.EnsureRunningAsync(_record, default));
        else
        {
            await _runtime.EnsureRunningAsync(_record, default);
            await _runtime.StopAsync(default);
        }

        var start = Assert.Single(_calls, call => call.StartsWith("gateway-service start "));
        var id = start.Split(' ')[3];
        Assert.True(Guid.TryParseExact(id, "N", out var guid));
        Assert.NotEqual(Guid.Empty, guid);
        Assert.Equal(id, _launchAttemptId);
        Assert.Single(_calls, $"gateway-service stop --if-attempt-id {id} --json");
        Assert.DoesNotContain("gateway-service stop --json", _calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdoptedReceiptNeverConfersDetachOrRollbackOwnership(bool invalidListener)
    {
        _supportsLaunchReceipts = true;
        _launchAttemptId = "11111111111111111111111111111111";
        _adoptStart = true;
        _state = "stopped";
        _listeners = [];
        _listenOnStart = true;
        if (invalidListener)
        {
            _hostSequence = 99;
            await Assert.ThrowsAsync<NativeGatewayListenerException>(() => _runtime.EnsureRunningAsync(_record, default));
        }
        else
            await _runtime.EnsureRunningAsync(_record, default);
        await _runtime.StopAsync(default);
        Assert.DoesNotContain(_calls, call => call.StartsWith("gateway-service stop "));
        Assert.Equal("running", _state);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacementOrUnverifiedOwnershipRefusesCleanupWithoutUnconditionalFallback(bool unverified)
    {
        _supportsLaunchReceipts = true;
        _state = "stopped";
        _listeners = [];
        _listenOnStart = true;
        await _runtime.EnsureRunningAsync(_record, default);
        if (unverified) _refuseConditionalStop = true;
        else _launchAttemptId = "22222222222222222222222222222222";

        var error = await Assert.ThrowsAsync<AggregateException>(() => _runtime.StopAsync(default));
        Assert.IsType<NativeGatewayLaunchOwnershipException>(Assert.Single(error.InnerExceptions));
        Assert.Equal("running", _state);
        Assert.DoesNotContain("gateway-service stop --json", _calls);
        await _runtime.ReleaseAsync(default);
    }

    [Fact]
    public async Task StaleSessionIsReprovisionedAndCredentialRestoredBeforeStart()
    {
        _state = "not-started";
        _sessionState = "stale";
        _configMissing = true;
        _listeners = [];
        _listenOnStart = true;

        await _runtime.EnsureRunningAsync(_record, default);

        Assert.Equal(
            [
                "gateway-service status --json",
                "setup --json",
                $"companion prepare --port {Port} --restore-token-stdin --json",
                "gateway-service status --json",
                "gateway-service start --json",
                "gateway-service status --json"
            ],
            _calls);
        Assert.Equal(GatewayEndpointProvenanceKind.ExpectedManagedGateway,
            _runtime.Inspect(_record).Kind);
    }

    [Fact]
    public async Task MissingConfigIsRestoredWithoutReprovisioningTheHealthySession()
    {
        _state = "not-started";
        _sessionState = "running";
        _configMissing = true;
        _listeners = [];
        _listenOnStart = true;

        await _runtime.EnsureRunningAsync(_record, default);

        Assert.DoesNotContain("setup --json", _calls);
        Assert.Contains(
            $"companion prepare --port {Port} --restore-token-stdin --json", _calls);
        Assert.Equal(GatewayEndpointProvenanceKind.ExpectedManagedGateway,
            _runtime.Inspect(_record).Kind);
    }

    [Fact]
    public async Task PackagePreservingANewerTokenBlocksStartWithSupersededCredential()
    {
        _state = "not-started";
        _sessionState = "running";
        _configMissing = true;
        _listeners = [];
        _restoredToken = "newer-token";

        await Assert.ThrowsAsync<NativeGatewayContractException>(
            () => _runtime.EnsureRunningAsync(_record, default));

        Assert.Single(_calls, $"companion prepare --port {Port} --restore-token-stdin --json");
        Assert.DoesNotContain("gateway-service start --json", _calls);
        Assert.NotEqual(GatewayEndpointProvenanceKind.ExpectedManagedGateway,
            _runtime.Inspect(_record).Kind);
    }

    [Fact]
    public async Task CancellationDuringReprovisioningNeverRestoresTheSavedCredential()
    {
        _state = "not-started";
        _sessionState = "stale";
        _configMissing = true;
        _listeners = [];
        using var cancellation = new CancellationTokenSource();
        _duringSetup = cancellation.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _runtime.EnsureRunningAsync(_record, cancellation.Token));

        Assert.Contains("setup --json", _calls);
        Assert.DoesNotContain($"companion prepare --port {Port} --restore-token-stdin --json", _calls);
        Assert.DoesNotContain("gateway-service start --json", _calls);
    }

    [Fact]
    public async Task SlowSuccessfulStartAcknowledgementStillRequiresFreshRunningStatus()
    {
        _state = "stopped";
        _listeners = [];
        _listenOnStart = true;
        _startDuration = TimeSpan.FromSeconds(136);
        await _runtime.EnsureRunningAsync(_record, default);
        Assert.Equal(2, _calls.Count(call => call == "gateway-service status --json"));
        Assert.DoesNotContain("gateway-service stop --json", _calls);
        Assert.Equal(GatewayEndpointProvenanceKind.ExpectedManagedGateway, _runtime.Inspect(_record).Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateSuccessfulAcknowledgementGetsBoundedConfirmationWithoutRestarting(bool expire)
    {
        _state = "stopped";
        _listeners = [];
        _listenOnStart = true;
        _duringStart = _ =>
        {
            _clock.Advance(IsolatedGatewayRuntime.StartupTimeout - TimeSpan.FromSeconds(1));
            _duringStatus = ct => expire
                ? Task.Delay(Timeout.Infinite, ct)
                : Task.Delay(TimeSpan.FromSeconds(8), _clock, ct);
            return Task.CompletedTask;
        };
        var start = _runtime.EnsureRunningAsync(_record, default);
        _clock.Advance(expire ? IsolatedGatewayRuntime.StartupConfirmationTimeout : TimeSpan.FromSeconds(8));
        if (expire)
        {
            await Assert.ThrowsAsync<NativeGatewayStartupTimeoutException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, _calls.Count(call => call == "gateway-service stop --json"));
        }
        else
        {
            await start.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.DoesNotContain("gateway-service stop --json", _calls);
            Assert.Equal(GatewayEndpointProvenanceKind.ExpectedManagedGateway, _runtime.Inspect(_record).Kind);
        }
        Assert.Equal(1, _calls.Count(call => call == "gateway-service start --json"));
        _duringStart = _duringStatus = null;
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(25, false)]
    public async Task LateAcknowledgementConfirmationRemainsWithinOuterAuthorizationBudget(int initialStatusSeconds, bool allowed)
    {
        _state = "stopped";
        _listeners = [];
        _listenOnStart = true;
        var statuses = 0;
        _duringStatus = ct =>
        {
            statuses++;
            _clock.Advance(TimeSpan.FromSeconds(statuses switch
            {
                1 => initialStatusSeconds,
                2 => 8,
                _ => 5
            }));
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        _startDuration = IsolatedGatewayRuntime.StartupTimeout - TimeSpan.FromSeconds(1);
        using var outer = new CancellationTokenSource(NativeGatewayEndpointSecurity.CredentialHandoffTimeout, _clock);
        var authorization = NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, outer.Token);
        if (allowed)
        {
            Assert.True((await authorization.WaitAsync(TimeSpan.FromSeconds(5))).Allowed);
            Assert.Equal(3, statuses);
            Assert.False(outer.IsCancellationRequested);
            Assert.DoesNotContain("gateway-service stop --json", _calls);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => authorization.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(outer.IsCancellationRequested);
            Assert.Equal(1, _calls.Count(call => call == "gateway-service stop --json"));
        }
        Assert.Equal(1, _calls.Count(call => call == "gateway-service start --json"));
        _duringStatus = null;
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("sequence")]
    [InlineData("port")]
    [InlineData("pending")]
    [InlineData("incomplete")]
    public async Task ListenerTransitionGetsOneFreshAttestationAndStillRequiresFullOwnership(string outcome)
    {
        _state = "stopped";
        _listeners = [];
        _startState = "starting";
        var start = _runtime.EnsureRunningAsync(_record, default);
        var confirmations = 0;
        _beforeStatus = () =>
        {
            confirmations++;
            _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
            if (confirmations < 2) return;
            _state = outcome == "pending" ? "starting" : "running";
            if (outcome == "sequence") _hostSequence = 99;
            if (outcome == "incomplete") _snapshotComplete = false;
        };
        // The fixture captures the response port before _beforeStatus. Set it
        // between observations so the confirmation reports the changed port.
        if (outcome == "port") _reportedPort = Port + 1;
        _clock.Advance(TimeSpan.FromSeconds(2));
        if (outcome == "valid")
        {
            await start.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.DoesNotContain("gateway-service stop --json", _calls);
            Assert.Equal(GatewayEndpointProvenanceKind.ExpectedManagedGateway, _runtime.Inspect(_record).Kind);
        }
        else
        {
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, _calls.Count(call => call == "gateway-service stop --json"));
        }
        Assert.Equal(2, confirmations);
        Assert.Equal(1, _calls.Count(call => call == "gateway-service start --json"));
        _beforeStatus = null;
    }

    [Fact]
    public async Task StartupTimeoutKeepsSafeDiagnosticThroughCredentialAuthorization()
    {
        _state = "stopped";
        _listeners = [];
        _duringStart = ct => Task.Delay(Timeout.Infinite, ct);
        var authorization = NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, default);
        _clock.Advance(IsolatedGatewayRuntime.StartupTimeout);
        var result = await authorization.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Allowed);
        Assert.Equal(GatewayErrorKind.Network, result.FailureKind);
        Assert.Contains("did not finish its start request", result.Detail);
        Assert.Contains("Last status: gateway stopped", result.Detail);
        Assert.DoesNotContain("fixture-token", result.Detail);
    }

    [Fact]
    public async Task PackageTimeoutKeepsTypedStartupDiagnosticWithoutRawPackageText()
    {
        _state = "stopped";
        _listeners = [];
        _duringStart = _ => throw new TimeoutException("sensitive package fixture output");
        var error = await Assert.ThrowsAsync<NativeGatewayStartupTimeoutException>(() =>
            _runtime.EnsureRunningAsync(_record, default));
        Assert.DoesNotContain("sensitive", error.Message);
        Assert.Equal(1, _calls.Count(call => call == "gateway-service stop --json"));
    }

    [Fact]
    public async Task ConditionalAcknowledgedPendingContractPollsRepeatedlyWithoutRestarting()
    {
        _state = "stopped";
        _listeners = [];
        _startState = "starting";
        using var pollScheduled = new SemaphoreSlim(0);
        _clock.TimerScheduled += due =>
        {
            if (due == TimeSpan.FromSeconds(2)) pollScheduled.Release();
        };
        var start = _runtime.EnsureRunningAsync(_record, default);
        for (var poll = 0; poll < 68; poll++)
        {
            Assert.True(await pollScheduled.WaitAsync(TimeSpan.FromSeconds(5)));
            if (poll == 67)
                _beforeStatus = () =>
                {
                    _state = "running";
                    _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
                };
            _clock.Advance(TimeSpan.FromSeconds(2));
        }
        await start.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(70, _calls.Count(call => call == "gateway-service status --json"));
        Assert.Equal(1, _calls.Count(call => call == "gateway-service start --json"));
        Assert.DoesNotContain("gateway-service stop --json", _calls);
        _beforeStatus = null;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CancellationDuringPackageCommandRollsBackAndReleasesGate(bool duringStatus, bool deadline)
    {
        _state = "stopped";
        _listeners = [];
        _listenOnStart = true;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Block(CancellationToken ct)
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }
        _duringStart = duringStatus
            ? _ => { _duringStatus = Block; return Task.CompletedTask; }
            : Block;
        using var cancellation = new CancellationTokenSource();
        var start = _runtime.EnsureRunningAsync(_record, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (deadline) _clock.Advance(IsolatedGatewayRuntime.StartupTimeout);
        else cancellation.Cancel();
        if (deadline)
            await Assert.ThrowsAsync<NativeGatewayStartupTimeoutException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
        else
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, _calls.Count(call => call == "gateway-service stop --json"));
        _duringStart = _duringStatus = null;
        await _runtime.EnsureRunningAsync(_record, default);
        Assert.Equal(GatewayEndpointProvenanceKind.ExpectedManagedGateway, _runtime.Inspect(_record).Kind);
    }

    [Theory]
    [InlineData("starting")]
    [InlineData("unhealthy")]
    public async Task AcknowledgedOwnedStartWaitsPastNinetySecondsForFreshListenerProof(string pending)
    {
        _state = "stopped";
        _listeners = [];
        _startState = pending;
        _startDuration = TimeSpan.FromSeconds(90);
        var start = _runtime.EnsureRunningAsync(_record, default);
        Assert.False(start.IsCompleted);
        Assert.Equal(GatewayEndpointProvenanceKind.UnknownListener, _runtime.Inspect(_record).Kind);

        _beforeStatus = () =>
        {
            _state = "running";
            _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
        };
        _clock.Advance(TimeSpan.FromSeconds(46));
        await start.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(TimeSpan.FromSeconds(136).Ticks, _clock.GetTimestamp());
        Assert.Equal(1, _calls.Count(call => call == "gateway-service start --json"));
        Assert.DoesNotContain("gateway-service stop --json", _calls);
        Assert.Equal(GatewayEndpointProvenanceKind.ExpectedManagedGateway, _runtime.Inspect(_record).Kind);
        _beforeStatus = null;
    }

    [Fact]
    public async Task SlowOwnedStartReachingListenerAtTwoHundredTenSecondsIsNotRolledBack()
    {
        // #1969: on a slow host the package acknowledged the launch after its ~90 s listener
        // wait, stayed unhealthy while bootstrapping, and was listening at ~210 s.
        var acknowledged = TimeSpan.FromSeconds(90);
        var listening = TimeSpan.FromSeconds(210);
        var poll = TimeSpan.FromSeconds(2);
        _state = "stopped";
        _listeners = [];
        _startState = "unhealthy";
        _startDuration = acknowledged;
        using var pollScheduled = new SemaphoreSlim(0);
        _clock.TimerScheduled += due =>
        {
            if (due == poll) pollScheduled.Release();
        };
        var start = _runtime.EnsureRunningAsync(_record, default);
        int polls = (int)((listening - acknowledged) / poll);
        for (var i = 0; i < polls; i++)
        {
            var scheduled = pollScheduled.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAny(scheduled, start);
            if (start.IsCompleted)
                await start; // Surfaces a premature timeout and rollback.
            Assert.True(await scheduled);
            if (i == polls - 1)
                _beforeStatus = () =>
                {
                    _state = "running";
                    _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
                };
            _clock.Advance(poll);
        }
        await start.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(listening.Ticks, _clock.GetTimestamp());
        Assert.Equal(1, _calls.Count(call => call == "gateway-service start --json"));
        Assert.DoesNotContain("gateway-service stop --json", _calls);
        Assert.Equal(GatewayEndpointProvenanceKind.ExpectedManagedGateway, _runtime.Inspect(_record).Kind);
        _beforeStatus = null;
    }

    [Fact]
    public async Task PendingStartDeadlineIncludesStartCommandAndRollsBackExactlyOnce()
    {
        _state = "stopped";
        _listeners = [];
        _startState = "starting";
        _startDuration = TimeSpan.FromSeconds(90);
        var start = _runtime.EnsureRunningAsync(_record, default);
        _clock.Advance(IsolatedGatewayRuntime.StartupTimeout - _startDuration);

        var error = await Assert.ThrowsAsync<NativeGatewayStartupTimeoutException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(NativeGatewayStartupTimeoutPhase.Readiness, error.Phase);
        Assert.Equal("starting", error.LastStatus?.State);
        Assert.Contains("gateway starting", error.Message);
        Assert.Equal(1, _calls.Count(call => call == "gateway-service stop --json"));
        Assert.Equal(GatewayEndpointProvenanceKind.UnknownListener, _runtime.Inspect(_record).Kind);
    }

    [Fact]
    public async Task ReadinessTimeoutReportsTokenShapedReasonCode()
    {
        _state = "stopped";
        _listeners = [];
        _startState = "unhealthy";
        _configMissing = true;
        _startDuration = TimeSpan.FromSeconds(90);
        var start = _runtime.EnsureRunningAsync(_record, default);
        _clock.Advance(IsolatedGatewayRuntime.StartupTimeout - _startDuration);

        var error = await Assert.ThrowsAsync<NativeGatewayStartupTimeoutException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(NativeGatewayStartupTimeoutPhase.Readiness, error.Phase);
        Assert.Equal("config-file-missing", error.LastStatus!.ReadinessReason);
        Assert.Contains("readiness absent (config-file-missing)", error.Message);
        Assert.Equal(1, _calls.Count(call => call == "gateway-service stop --json"));
    }

    [Theory]
    [InlineData("Token abc is invalid", false)]
    [InlineData("gateway-mode-local", true)]
    [InlineData("-x", false)]
    public void StatusDescriptionDropsNonCodeReasons(string reason, bool shown)
    {
        var text = new IsolatedGatewayStatus("unhealthy", null, null, [], "running", "not-ready", reason).Describe();
        Assert.StartsWith("gateway unhealthy, session running, readiness not-ready", text);
        if (shown)
            Assert.EndsWith($"({reason})", text);
        else
            Assert.DoesNotContain(reason, text);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData("abc", null)]
    [InlineData("-5", null)]
    [InlineData("29", null)]
    [InlineData("3601", null)]
    [InlineData("1.5", null)]
    [InlineData("30", 30)]
    [InlineData(" 600 ", 600)]
    [InlineData("3600", 3600)]
    public void StartupTimeoutOverrideAcceptsOnlyBoundedWholeSeconds(string? raw, int? expectedSeconds)
    {
        var expected = TimeSpan.FromSeconds(expectedSeconds ?? IsolatedGatewayRuntime.DefaultStartupTimeoutSeconds);
        Assert.Equal(expected, IsolatedGatewayRuntime.ResolveStartupTimeout(raw));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("abc", null)]
    [InlineData("4", null)]
    [InlineData("121", null)]
    [InlineData("7.5", null)]
    [InlineData("5", 5)]
    [InlineData(" 30 ", 30)]
    [InlineData("120", 120)]
    public void InspectionTimeoutOverrideAcceptsOnlyBoundedWholeSeconds(string? raw, int? expectedSeconds)
    {
        var expected = TimeSpan.FromSeconds(expectedSeconds ?? IsolatedGatewayRuntime.DefaultInspectionTimeoutSeconds);
        Assert.Equal(expected, IsolatedGatewayRuntime.ResolveInspectionTimeout(raw));
    }

    [Fact]
    public void DefaultInspectionDeadlineFitsTheCredentialHandoffAllowance()
    {
        var startup = TimeSpan.FromSeconds(IsolatedGatewayRuntime.DefaultStartupTimeoutSeconds);
        var afterConfirmedStart = NativeGatewayEndpointSecurity.CredentialHandoffTimeoutFor(startup)
            - startup - IsolatedGatewayRuntime.StartupConfirmationTimeout;

        Assert.True(TimeSpan.FromSeconds(IsolatedGatewayRuntime.DefaultInspectionTimeoutSeconds) < afterConfirmedStart);
    }

    [Theory]
    [InlineData(11, true)]
    [InlineData(16, false)]
    public async Task DefaultInspectionDeadlineAdmitsSlowPackageStatusButStillFailsClosed(
        int statusSeconds, bool allowed)
    {
        await _runtime.EnsureRunningAsync(_record, default);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _duringStatus = async ct =>
        {
            entered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(statusSeconds), _clock, ct); // test-timing-exception: fake clock delay completed by the test's explicit Advance
        };

        var authorization = NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, default, allowStart: false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        _clock.Advance(TimeSpan.FromSeconds(Math.Min(statusSeconds, IsolatedGatewayRuntime.DefaultInspectionTimeoutSeconds)));
        var result = await authorization.WaitAsync(TimeSpan.FromSeconds(30));
        _duringStatus = null;

        Assert.Equal(allowed, result.Allowed);
        if (!allowed)
        {
            Assert.Equal(GatewayErrorKind.Network, result.FailureKind);
            Assert.Contains("inspection timed out", result.Detail);
            Assert.Contains("Credentials were not sent", result.Detail);
        }
        Assert.DoesNotContain(_calls, call => call.StartsWith("gateway-service stop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PrestartConflictNamesTheSquattingProcessWithoutClaimingItsIdentity()
    {
        _state = "stopped";
        _listeners = [new(IPAddress.Loopback, Port, 4567, "squatter", null)];

        var error = await Assert.ThrowsAsync<NativeGatewayListenerException>(
            () => _runtime.EnsureRunningAsync(_record, default));

        Assert.Contains("squatter (PID 4567)", error.Provenance.Detail);
        Assert.Null(error.Provenance.ProcessId);
    }

    [Fact]
    public async Task MixedVerifiedAndUnverifiedListenersNameTheFailingOne()
    {
        _state = "running";
        // The attested IPv4 listener is legitimate; the IPv6 listener belongs to another process.
        _listeners =
        [
            new(IPAddress.Loopback, Port, ProcessId, "fixture", null),
            new(IPAddress.IPv6Loopback, Port, 4567, "stray", null)
        ];

        var error = await Assert.ThrowsAsync<NativeGatewayListenerException>(
            () => _runtime.EnsureRunningAsync(_record, default));

        Assert.Contains("stray (PID 4567)", error.Provenance.Detail);
        Assert.DoesNotContain("fixture", error.Provenance.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AttestedAuxiliaryListenerDoesNotBlockCompanionsEndpoint(bool startedByCompanion)
    {
        // #260: with MCP apps the Gateway also serves its sandbox host on port + 1, so the package
        // cannot name one endpoint. It omits gateway.port and attests both listeners instead.
        _auxiliaryPort = Port + 1;
        _omitReportedPort = true;
        if (startedByCompanion)
        {
            _state = "not-started";
            _listeners = [];
            _listenOnStart = true;
        }
        else
        {
            _listeners =
            [
                new(IPAddress.Loopback, Port, ProcessId, "fixture", null),
                new(IPAddress.Loopback, Port + 1, ProcessId, "fixture", null)
            ];
        }

        EndpointCredentialAuthorization authorization =
            await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);

        Assert.True(authorization.Allowed, authorization.Detail);
        Assert.Equal(GatewayEndpointProvenanceKind.ExpectedManagedGateway, _runtime.Inspect(_record).Kind);
        Assert.Equal(startedByCompanion ? 1 : 0, _calls.Count(call => call == "gateway-service start --json"));
        Assert.DoesNotContain("gateway-service stop --json", _calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnedListenerOpenedAfterConnectingDoesNotChangeTheVerifiedEndpoint(bool packageAttestsListeners)
    {
        // #260: on its first agent turn the Codex plugin opens a loopback inference proxy on an
        // OS-assigned port in the Gateway process, after Companion has connected and paired.
        const int ProxyPort = 52535;
        EndpointCredentialAuthorization connected =
            await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);
        Assert.True(connected.Allowed, connected.Detail);
        int callsBeforeReconnect = _calls.Count;

        // The proxy opens between the two listener snapshots of the next credential handoff, so only
        // that handoff's later status read reports it.
        int captures = 0;
        _onCapture = () =>
        {
            if (++captures != 2)
                return;
            _listeners = [.. _listeners, new(IPAddress.Loopback, ProxyPort, ProcessId, "fixture", null)];
            _auxiliaryPort = ProxyPort;
            _omitReportedPort = true;
            _omitOwnership = !packageAttestsListeners;
        };
        for (int handoff = 0; handoff < 2; handoff++)
        {
            EndpointCredentialAuthorization reconnect =
                await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);
            if (packageAttestsListeners)
            {
                Assert.True(reconnect.Allowed, reconnect.Detail);
            }
            else
            {
                Assert.False(reconnect.Allowed);
                Assert.Contains("running on more than one port", reconnect.Detail, StringComparison.Ordinal);
            }
        }

        Assert.Equal(packageAttestsListeners
                ? GatewayEndpointProvenanceKind.ExpectedManagedGateway
                : GatewayEndpointProvenanceKind.UnknownListener,
            _runtime.Inspect(_record).Kind);
        Assert.DoesNotContain(_calls.Skip(callsBeforeReconnect), call =>
            call.StartsWith("gateway-service start", StringComparison.Ordinal) ||
            call.StartsWith("gateway-service stop", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("unattested-endpoint", "not running on Companion's selected port")]
    [InlineData("impostor", "impostor (PID 4567)")]
    [InlineData("reassigned-endpoint", "not running on Companion's selected port")]
    public async Task UnresolvedPackagePortStillRequiresAttestedIdentityOnCompanionsEndpoint(
        string scenario, string expectedDetail)
    {
        _omitReportedPort = true;
        switch (scenario)
        {
            case "unattested-endpoint":
                // The session's own listeners are attested, but neither is Companion's endpoint.
                _reportedPort = Port + 1;
                _auxiliaryPort = Port + 2;
                _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
                break;
            case "impostor":
                _auxiliaryPort = Port + 1;
                _listeners =
                [
                    new(IPAddress.Loopback, Port, 4567, "impostor", null),
                    new(IPAddress.Loopback, Port + 1, ProcessId, "fixture", null)
                ];
                break;
            default:
                ArrangeSandboxOnCompanionsPort();
                break;
        }

        EndpointCredentialAuthorization authorization =
            await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);

        Assert.False(authorization.Allowed);
        Assert.Contains(expectedDetail, authorization.Detail, StringComparison.Ordinal);
        Assert.NotEqual(GatewayEndpointProvenanceKind.ExpectedManagedGateway,
            (await _runtime.InspectAsync(_record, CancellationToken.None)).Kind);
        Assert.Equal(GatewayEndpointProvenanceKind.UnknownListener, _runtime.Inspect(_record).Kind);
    }

    [Fact]
    public async Task UnansweredProtocolCheckKeepsCompanionsStartAndSucceedsOnRetry()
    {
        _state = "not-started";
        _listeners = [];
        _listenOnStart = true;
        _auxiliaryPort = Port + 1;
        _omitReportedPort = true;
        _gatewayProtocolPorts = [];
        _unansweredProtocolPorts = [Port];

        EndpointCredentialAuthorization first =
            await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);
        Assert.False(first.Allowed);
        Assert.True(first.Retryable);
        Assert.Contains("did not answer", first.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(_calls, call => call.StartsWith("gateway-service stop", StringComparison.Ordinal));

        _gatewayProtocolPorts = [Port];
        _unansweredProtocolPorts = [];
        EndpointCredentialAuthorization retry =
            await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);

        Assert.True(retry.Allowed, retry.Detail);
        Assert.Equal(1, _calls.Count(call => call == "gateway-service start --json"));
        Assert.DoesNotContain(_calls, call => call.StartsWith("gateway-service stop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunningServiceBeforeItsListenerIsRetryableWithoutTakingOwnership()
    {
        // #2452: the package startup task reports running before Companion's port is listening.
        _state = "running";
        _listeners = [];
        _omitReportedPort = true;
        _reportedPort = Port + 1;

        EndpointCredentialAuthorization first =
            await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);
        Assert.False(first.Allowed);
        Assert.True(first.Retryable);
        Assert.Contains("gateway running", first.Detail, StringComparison.Ordinal);

        _reportedPort = Port;
        _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
        EndpointCredentialAuthorization retry =
            await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);

        Assert.True(retry.Allowed, retry.Detail);
        Assert.DoesNotContain(_calls, call =>
            call.StartsWith("gateway-service start", StringComparison.Ordinal) ||
            call.StartsWith("gateway-service stop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IncompleteListenerSnapshotStaysTerminalEvenWhileTheServiceStarts()
    {
        // The status reads running with no listener, but the snapshot is incomplete. A persistent
        // listener-table failure is not evidence of startup progress, so it is not retried.
        _state = "running";
        _listeners = [];
        _omitReportedPort = true;
        _reportedPort = Port + 1;
        _snapshotComplete = false;

        EndpointCredentialAuthorization first =
            await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);
        Assert.False(first.Allowed);
        Assert.False(first.Retryable, first.Detail);

        // Inspection also keeps reporting a plain failure, not a changed snapshot that setup restart
        // recovery would retry like a startup race.
        _reportedPort = Port;
        _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
        GatewayEndpointProvenance inspection = await _runtime.InspectAsync(_record, CancellationToken.None);
        Assert.Equal(GatewayEndpointProvenanceKind.UnknownListener, inspection.Kind);
        Assert.Equal(GatewayEndpointProvenanceFailureReason.None, inspection.FailureReason);

        _snapshotComplete = true;
        _reportedPort = Port;
        _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
        EndpointCredentialAuthorization retry =
            await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);

        Assert.True(retry.Allowed, retry.Detail);
        Assert.DoesNotContain(_calls, call =>
            call.StartsWith("gateway-service start", StringComparison.Ordinal) ||
            call.StartsWith("gateway-service stop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ListenerAppearingAfterRunningStatusReadIsVerifiedAgainstAFreshStatus()
    {
        // The status read sees running with no listener; Companion's listener is up by the snapshot.
        _state = "running";
        _listeners = [];
        _omitReportedPort = true;
        _reportedPort = Port + 1;
        _onCapture = () =>
        {
            _onCapture = null;
            _reportedPort = Port;
            _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
        };

        EndpointCredentialAuthorization authorization =
            await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);

        Assert.True(authorization.Allowed, authorization.Detail);
        Assert.DoesNotContain(_calls, call =>
            call.StartsWith("gateway-service start", StringComparison.Ordinal) ||
            call.StartsWith("gateway-service stop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ListenerAppearingAfterThePendingListenerSnapshotStaysRetryable()
    {
        // The status reads running with no listener; the listener comes up right after the snapshot
        // that judged it pending. A later snapshot must not turn the stale status into a terminal denial.
        _state = "running";
        _listeners = [];
        _omitReportedPort = true;
        _reportedPort = Port + 1;
        bool captured = false;
        _onCapture = () =>
        {
            if (captured)
            {
                _reportedPort = Port;
                _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
            }
            captured = true;
        };

        EndpointCredentialAuthorization first =
            await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);
        Assert.False(first.Allowed);
        Assert.True(first.Retryable, first.Detail);

        _onCapture = null;
        _reportedPort = Port;
        _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
        EndpointCredentialAuthorization retry =
            await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);

        Assert.True(retry.Allowed, retry.Detail);
        Assert.DoesNotContain(_calls, call =>
            call.StartsWith("gateway-service start", StringComparison.Ordinal) ||
            call.StartsWith("gateway-service stop", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunningServiceWithoutPortStaysTerminalWhenAnotherOwnedPortMayBeTheGateway(bool answersGateway)
    {
        // The status omits the port and the selected port is vacant, but another owned port already
        // serves the Gateway protocol (or cannot rule it out). The Gateway moved; it is not starting.
        _state = "running";
        _listeners = [];
        _omitReportedPort = true;
        _reportedPort = Port + 1;
        if (answersGateway)
            _gatewayProtocolPorts = [Port + 1];
        else
            _unansweredProtocolPorts = [Port + 1];

        EndpointCredentialAuthorization authorization =
            await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);

        Assert.False(authorization.Allowed);
        Assert.False(authorization.Retryable, authorization.Detail);
    }

    [Fact]
    public async Task ForeignListenerBesideARunningStatusStaysTerminalAfterRefresh()
    {
        _state = "running";
        _omitReportedPort = true;
        _reportedPort = Port + 1;
        _listeners = [new(IPAddress.Loopback, Port, 4567, "other", null)];

        EndpointCredentialAuthorization authorization =
            await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);

        Assert.False(authorization.Allowed);
        Assert.False(authorization.Retryable);
    }

    [Fact]
    public async Task OwnedStartRunningWithoutCompanionsListenerStaysTerminal()
    {
        // Retrying Companion's own failed start would start the Gateway again on every attempt.
        _state = "stopped";
        _listeners = [];
        _omitReportedPort = true;
        _reportedPort = Port + 1;

        EndpointCredentialAuthorization authorization =
            await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);

        Assert.False(authorization.Allowed);
        Assert.False(authorization.Retryable);
        Assert.Equal(1, _calls.Count(call => call.StartsWith("gateway-service start", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task RestartRefusesBeforeStoppingWhenCompanionsPortIsOnlyTheSandbox()
    {
        ArrangeSandboxOnCompanionsPort();

        await Assert.ThrowsAsync<NativeGatewayListenerException>(
            () => _runtime.RestartAsync(_record, CancellationToken.None));

        Assert.DoesNotContain(_calls, call => call.StartsWith("gateway-service stop", StringComparison.Ordinal));
        Assert.Equal("running", _state);
    }

    // The Gateway moved to Port - 1, leaving its session-owned sandbox host on Companion's saved
    // port. Ownership alone must not make that listener the Gateway endpoint.
    private void ArrangeSandboxOnCompanionsPort()
    {
        _omitReportedPort = true;
        _gatewayProtocolPorts = [Port - 1];
        _reportedPort = Port - 1;
        _auxiliaryPort = Port;
        _listeners =
        [
            new(IPAddress.Loopback, Port - 1, ProcessId, "fixture", null),
            new(IPAddress.Loopback, Port, ProcessId, "fixture", null)
        ];
    }

    [Fact]
    public async Task UnattestedRunningGatewayNamesTheCauseWithoutRestartLooping()
    {
        // Store 2026.11.100.0 omits both gateway.port and ownership when the Gateway owns two listeners.
        _state = "not-started";
        _listeners = [];
        _listenOnStart = true;
        _auxiliaryPort = Port + 1;
        _omitReportedPort = true;
        _omitOwnership = true;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            EndpointCredentialAuthorization authorization =
                await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);
            Assert.False(authorization.Allowed);
            Assert.False(authorization.Retryable);
            Assert.Contains("running on more than one port", authorization.Detail, StringComparison.Ordinal);
            Assert.Contains("Update the Gateway MSIX", authorization.Detail, StringComparison.Ordinal);
        }
        Assert.Contains("running on more than one port",
            (await _runtime.InspectAsync(_record, CancellationToken.None)).Detail, StringComparison.Ordinal);

        Assert.Equal(1, _calls.Count(call => call == "gateway-service start --json"));
        Assert.DoesNotContain("gateway-service stop --json", _calls);
        Assert.Equal(GatewayEndpointProvenanceKind.UnknownListener, _runtime.Inspect(_record).Kind);

        // The start stays Companion-owned, so detaching still stops it exactly once.
        await _runtime.StopAsync(CancellationToken.None);
        Assert.Equal(1, _calls.Count(call => call == "gateway-service stop --json"));
    }

    [Fact]
    public async Task EndpointVerificationReasonsUseTheAppLocalization()
    {
        // Companion shows these reasons in its UI, so they resolve through the app's resources.
        NativeGatewayLocalization.GetString = key => key.EndsWith("_Format", StringComparison.Ordinal)
            ? $"localized {key} {{0}}"
            : $"localized {key}";
        try
        {
            _auxiliaryPort = Port + 1;
            _omitReportedPort = true;
            _listeners =
            [
                new(IPAddress.Loopback, Port, ProcessId, "fixture", null),
                new(IPAddress.Loopback, Port + 1, ProcessId, "fixture", null)
            ];
            _gatewayProtocolPorts = [];
            _unansweredProtocolPorts = [Port];
            EndpointCredentialAuthorization unanswered =
                await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);
            Assert.Equal($"localized NativeGateway_EndpointProbeUnanswered_Format {Port}", unanswered.Detail);

            _omitOwnership = true;
            EndpointCredentialAuthorization unattested =
                await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, CancellationToken.None);
            Assert.Equal("localized NativeGateway_UnattestedListeners", unattested.Detail);
        }
        finally
        {
            NativeGatewayLocalization.GetString = null;
        }
    }

    [Fact]
    public async Task CancellingPendingOwnedStartRollsBackAndReleasesGate()
    {
        _state = "stopped";
        _listeners = [];
        _startState = "starting";
        using var cancellation = new CancellationTokenSource();
        var start = _runtime.EnsureRunningAsync(_record, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.Equal(1, _calls.Count(call => call == "gateway-service stop --json"));

        _startState = "running";
        _listenOnStart = true;
        await _runtime.EnsureRunningAsync(_record, default);
        Assert.Equal(GatewayEndpointProvenanceKind.ExpectedManagedGateway, _runtime.Inspect(_record).Kind);
    }

    [Theory]
    [InlineData("stopped")]
    [InlineData("not-started")]
    [InlineData("unknown")]
    public async Task OwnedStartTerminalStateDoesNotRetryStart(string terminal)
    {
        _state = "stopped";
        _listeners = [];
        _startState = terminal;
        await Assert.ThrowsAsync<NativeGatewayContractException>(() => _runtime.EnsureRunningAsync(_record, default));
        Assert.Equal(1, _calls.Count(call => call == "gateway-service start --json"));
        Assert.Equal(1, _calls.Count(call => call == "gateway-service stop --json"));
    }

    [Theory]
    [InlineData("unhealthy")]
    [InlineData("unknown")]
    public async Task PreexistingUnreadyServiceIsNeverAdoptedOrStopped(string state)
    {
        _state = state;
        _listeners = [];
        var error = await Assert.ThrowsAsync<NativeGatewayContractException>(() => _runtime.EnsureRunningAsync(_record, default));
        Assert.True(error.AwaitingExternalLifecycle);
        Assert.DoesNotContain("gateway-service start --json", _calls);
        Assert.DoesNotContain("gateway-service stop --json", _calls);
    }

    [Fact]
    public async Task ExternallyStartingServiceIsAwaitedWithoutTakingOwnership()
    {
        // clawctl gateway-service restart leaves the service starting when Companion reconnects.
        _state = "starting";
        _listeners = [];
        // A config that looks missing mid-restart is not rewritten underneath the other owner.
        _sessionState = "running";
        _configMissing = true;
        var ensure = _runtime.EnsureRunningAsync(_record, default);
        Assert.False(ensure.IsCompleted);

        _beforeStatus = () =>
        {
            _state = "running";
            _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
        };
        _clock.Advance(TimeSpan.FromSeconds(2));
        await ensure.WaitAsync(StepTimeout);
        _beforeStatus = null;

        Assert.DoesNotContain(_calls, call => call.StartsWith("companion prepare", StringComparison.Ordinal));
        Assert.Equal(GatewayEndpointProvenanceKind.ExpectedManagedGateway, _runtime.Inspect(_record).Kind);
        Assert.DoesNotContain(_calls, call => call.StartsWith("gateway-service start", StringComparison.Ordinal));
        await _runtime.StopAsync(default);
        Assert.DoesNotContain(_calls, call => call.StartsWith("gateway-service stop", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalRestartListenerBeforeRunningKeepsWaitingForFullProof(bool companionStartedFirst)
    {
        if (companionStartedFirst)
        {
            // A completed owned start keeps detach ownership, but a later clawctl restart is external.
            _state = "stopped";
            _listeners = [];
            _listenOnStart = true;
            await _runtime.EnsureRunningAsync(_record, default);
            _calls.Clear();
        }
        // The restarted process can bind its port while clawctl still reports starting.
        _state = "starting";
        _listeners = [];
        var reads = 0;
        var sawUntrustedListener = false;
        _beforeStatus = () =>
        {
            reads++;
            if (reads == 3)
                _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
            if (reads == 4)
                sawUntrustedListener = _state == "starting" && _listeners.Length == 1;
            if (reads >= 5)
                _state = "running";
        };
        // Advance only when the poll loop has scheduled its next delay, so no read races the clock.
        _clock.TimerScheduled += due =>
        {
            if (due == TimeSpan.FromSeconds(2))
                _ = Task.Run(() => _clock.Advance(due));
        };

        await _runtime.EnsureRunningAsync(_record, default).WaitAsync(StepTimeout);
        _beforeStatus = null;

        Assert.True(sawUntrustedListener);
        Assert.True(reads >= 5);
        Assert.Equal(GatewayEndpointProvenanceKind.ExpectedManagedGateway, _runtime.Inspect(_record).Kind);
        Assert.DoesNotContain(_calls, call => call.StartsWith("gateway-service start", StringComparison.Ordinal));
        Assert.DoesNotContain(_calls, call => call.StartsWith("gateway-service stop", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("listener-then-stopped")]
    [InlineData("listener-then-unknown")]
    [InlineData("stopped")]
    [InlineData("timeout")]
    public async Task ExternallyStartingServiceNeverGainsTrustOrOwnership(string outcome)
    {
        _state = "starting";
        _listeners = [];
        var ensure = _runtime.EnsureRunningAsync(_record, default);
        if (outcome is "listener-then-stopped" or "listener-then-unknown")
        {
            var reads = 0;
            _beforeStatus = () =>
            {
                _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
                if (++reads > 1) _state = outcome == "listener-then-stopped" ? "stopped" : "unknown";
            };
        }
        if (outcome == "stopped")
            _beforeStatus = () => _state = "stopped";
        _clock.Advance(outcome == "timeout" ? IsolatedGatewayRuntime.StartupTimeout : TimeSpan.FromSeconds(2));

        var error = await Assert.ThrowsAnyAsync<Exception>(() => ensure.WaitAsync(StepTimeout));
        _beforeStatus = null;
        switch (outcome)
        {
            case "listener-then-stopped":
                Assert.IsType<NativeGatewayListenerException>(error);
                break;
            case "listener-then-unknown":
                // A momentary unreadable state during a restart is an unavailable inspection.
                Assert.Equal(GatewayEndpointProvenanceFailureReason.InspectionUnavailable,
                    Assert.IsType<NativeGatewayListenerException>(error).Provenance.FailureReason);
                break;
            case "stopped":
                Assert.True(Assert.IsType<NativeGatewayContractException>(error).AwaitingExternalLifecycle);
                break;
            default:
                var timeout = Assert.IsType<NativeGatewayStartupTimeoutException>(error);
                Assert.True(timeout.ExternalStart);
                Assert.Contains("already starting", timeout.Message);
                break;
        }
        Assert.Equal(GatewayEndpointProvenanceKind.UnknownListener, _runtime.Inspect(_record).Kind);
        Assert.DoesNotContain(_calls, call => call.StartsWith("gateway-service start", StringComparison.Ordinal));
        Assert.DoesNotContain(_calls, call => call.StartsWith("gateway-service stop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ForeignListenerDuringExternalStartIsRejectedOnceRunningIsReported()
    {
        // A foreign process binds the port while the package restarts; the wait tolerates the
        // listener only until running, then full ownership proof rejects the foreign process.
        _state = "starting";
        _listeners = [];
        var reads = 0;
        var observedSquatter = false;
        _beforeStatus = () =>
        {
            reads++;
            if (reads == 2)
                _listeners = [new(IPAddress.Loopback, Port, 999, "squatter", null)];
            if (reads == 4)
            {
                observedSquatter = true;
                _state = "running";
            }
        };
        _clock.TimerScheduled += due =>
        {
            if (due == TimeSpan.FromSeconds(2))
                _ = Task.Run(() => _clock.Advance(due));
        };

        var error = await Assert.ThrowsAsync<NativeGatewayListenerException>(
            () => _runtime.EnsureRunningAsync(_record, default).WaitAsync(StepTimeout));
        _beforeStatus = null;

        Assert.True(observedSquatter);
        Assert.Contains("PID 999", error.Provenance.Detail);
        var authorization = await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, default, allowStart: false);
        Assert.False(authorization.Allowed);
        Assert.False(authorization.Retryable);
        Assert.DoesNotContain(_calls, call => call.StartsWith("gateway-service start", StringComparison.Ordinal));
        Assert.DoesNotContain(_calls, call => call.StartsWith("gateway-service stop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExternalStartThatExhaustedItsBudgetIsReportedWithoutAnotherFullWait()
    {
        _state = "starting";
        _listeners = [];
        var first = _runtime.EnsureRunningAsync(_record, default);
        _clock.Advance(IsolatedGatewayRuntime.StartupTimeout);
        Assert.True((await Assert.ThrowsAsync<NativeGatewayStartupTimeoutException>(
            () => first.WaitAsync(StepTimeout))).ExternalStart);

        _calls.Clear();
        var second = await Assert.ThrowsAsync<NativeGatewayContractException>(
            () => _runtime.EnsureRunningAsync(_record, default).WaitAsync(StepTimeout));
        Assert.True(second.AwaitingExternalLifecycle);
        Assert.Single(_calls, "gateway-service status --json");

        // A later state change starts a fresh observation.
        _state = "running";
        _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
        await _runtime.EnsureRunningAsync(_record, default).WaitAsync(StepTimeout);
        _state = "starting";
        _listeners = [];
        var fresh = _runtime.EnsureRunningAsync(_record, default);
        Assert.False(fresh.IsCompleted);
        _beforeStatus = () =>
        {
            _state = "running";
            _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
        };
        _clock.Advance(TimeSpan.FromSeconds(2));
        await fresh.WaitAsync(StepTimeout);
        _beforeStatus = null;
    }

    [Fact]
    public async Task CallerDeadlineWhileAnotherCallObservesIsAnObservationCancellation()
    {
        _state = "starting";
        _listeners = [];
        var holder = _runtime.EnsureRunningAsync(_record, default);
        Assert.False(holder.IsCompleted);

        using var deadline = new CancellationTokenSource();
        var waiter = _runtime.EnsureRunningAsync(_record, deadline.Token);
        deadline.Cancel();
        var canceled = await Assert.ThrowsAsync<NativeGatewayObservationCanceledException>(() => waiter.WaitAsync(StepTimeout));
        Assert.IsAssignableFrom<OperationCanceledException>(canceled);

        _beforeStatus = () =>
        {
            _state = "running";
            _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
        };
        _clock.Advance(TimeSpan.FromSeconds(2));
        await holder.WaitAsync(StepTimeout);
        _beforeStatus = null;
        Assert.DoesNotContain(_calls, call => call.StartsWith("gateway-service start", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RetainedOwnedStartIsNeverReclassifiedAsExternal()
    {
        // A lost acknowledgement whose rollback failed leaves Companion owning a still-pending start.
        _state = "stopped";
        _listeners = [];
        _startState = "starting";
        _loseStartAcknowledgement = true;
        _stopFailure = new IOException("fixture stop failure");
        await Assert.ThrowsAsync<NativeGatewayStartupTimeoutException>(() => _runtime.EnsureRunningAsync(_record, default));
        Assert.Equal("starting", _state);

        var ensure = _runtime.EnsureRunningAsync(_record, default);
        _clock.Advance(IsolatedGatewayRuntime.StartupTimeout);
        var timeout = await Assert.ThrowsAsync<NativeGatewayStartupTimeoutException>(() => ensure.WaitAsync(StepTimeout));
        Assert.False(timeout.ExternalStart);

        var reads = 0;
        _beforeStatus = () => { if (++reads > 1) _state = "unknown"; };
        var ended = _runtime.EnsureRunningAsync(_record, default);
        _clock.Advance(TimeSpan.FromSeconds(2));
        var stopped = await Assert.ThrowsAsync<NativeGatewayContractException>(() => ended.WaitAsync(StepTimeout));
        _beforeStatus = null;
        Assert.False(stopped.AwaitingExternalLifecycle);
    }

    [Fact]
    public async Task SnapshotChangeEndingOwnedStartIsTerminalForCredentialAuthorization()
    {
        // The final listener proof of Companion's own start races a listener change, so the start
        // is rolled back. Reconnect must not start it again; passive inspection stays retryable.
        _state = "stopped";
        _listeners = [];
        _listenOnStart = true;
        var sequenceReads = 0;
        _sequenceSource = () => ++sequenceReads == 1 ? 77UL : 78UL;

        var result = await NativeGatewayEndpointSecurity.AuthorizeAsync(_runtime, _record, default);
        _sequenceSource = null;

        Assert.False(result.Allowed);
        Assert.False(result.Retryable);
        Assert.Equal(GatewayErrorKind.Network, result.FailureKind);
        Assert.Equal(1, _calls.Count(call => call == "gateway-service start --json"));
        Assert.Equal(1, _calls.Count(call => call == "gateway-service stop --json"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeadlineBeforeStatusIsObservationOnlyWithoutARetainedOwnedStart(bool retainedOwnedStart)
    {
        if (retainedOwnedStart)
        {
            // A lost acknowledgement whose rollback failed leaves Companion owning a pending start.
            _state = "stopped";
            _listeners = [];
            _startState = "starting";
            _loseStartAcknowledgement = true;
            _stopFailure = new IOException("fixture stop failure");
            await Assert.ThrowsAsync<NativeGatewayStartupTimeoutException>(() => _runtime.EnsureRunningAsync(_record, default));
        }
        else
        {
            _state = "starting";
            _listeners = [];
        }

        using var deadline = new CancellationTokenSource();
        _duringStatus = async ct =>
        {
            deadline.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        };
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _runtime.EnsureRunningAsync(_record, deadline.Token).WaitAsync(StepTimeout));
        _duringStatus = null;

        Assert.Equal(!retainedOwnedStart, error is NativeGatewayObservationCanceledException);
    }

    [Fact]
    public async Task InitialStatusTimeoutIsUnavailableInspectionWithoutLifecycleChange()
    {
        _state = "starting";
        _statusFailure = new TimeoutException("fixture status timeout");
        var error = await Assert.ThrowsAsync<NativeGatewayListenerException>(() => _runtime.EnsureRunningAsync(_record, default));
        Assert.Equal(GatewayEndpointProvenanceFailureReason.InspectionUnavailable, error.Provenance.FailureReason);
        Assert.DoesNotContain(_calls, call => call.StartsWith("gateway-service start", StringComparison.Ordinal));
        Assert.DoesNotContain(_calls, call => call.StartsWith("gateway-service stop", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingStartRejectsUnattributedListenerOrReusedProcessSequence(bool claimsRunning)
    {
        _state = "stopped";
        _listeners = [];
        _startState = "starting";
        var start = _runtime.EnsureRunningAsync(_record, default);
        _beforeStatus = () =>
        {
            _state = claimsRunning ? "running" : "starting";
            _listeners = [new(IPAddress.Loopback, Port, ProcessId, "fixture", null)];
            _hostSequence = 99;
        };
        _clock.Advance(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<NativeGatewayListenerException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, _calls.Count(call => call == "gateway-service stop --json"));
        Assert.Equal(GatewayEndpointProvenanceKind.UnknownListener, _runtime.Inspect(_record).Kind);
        _beforeStatus = null;
    }

    [Fact]
    public async Task InstalledPackageAmbiguousStartingFailureIsNotTreatedAsAcknowledgement()
    {
        _state = "stopped";
        _listeners = [];
        _failStart = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _runtime.EnsureRunningAsync(_record, default));
        Assert.Equal(1, _calls.Count(call => call == "gateway-service status --json"));
        Assert.Equal(1, _calls.Count(call => call == "gateway-service stop --json"));
    }

    [Fact]
    public async Task PackageAttestationAndFreshListenerIdentityAuthorizeCredentials()
    {
        var authorizer = new InteractiveGatewayEndpointAuthorizer(_runtime,
            (_, _) => throw new InvalidOperationException("Native credentials must not use a WSL fallback."),
            NullLogger.Instance);
        var credential = new GatewayCredential("fixture-token", false, CredentialResolver.SourceSharedGatewayToken);
        Assert.False(authorizer.IsCredentialAllowed(_record, credential));

        await _runtime.EnsureRunningAsync(_record, CancellationToken.None);
        Assert.True(authorizer.IsCredentialAllowed(_record, credential));
        Assert.Equal(s_startTime, _runtime.Inspect(_record).ProcessStartTimeUtc);
        Assert.Contains("gateway-service status --json", _calls);
        Assert.DoesNotContain("gateway-service start --json", _calls);

        _listeners = [new(IPAddress.Loopback, Port, 4567, "unrelated", null)];
        Assert.False(authorizer.IsCredentialAllowed(_record, credential));
        Assert.Equal(GatewayEndpointProvenanceKind.UnknownListener, _runtime.Inspect(_record).Kind);
    }

    [Fact]
    public async Task AbsentServiceStartsThroughPackageAndStopsOnlyOwnedStart()
    {
        _state = "not-started";
        _listeners = [];

        await Assert.ThrowsAsync<NativeGatewayListenerException>(() =>
            _runtime.EnsureRunningAsync(_record, CancellationToken.None));
        Assert.Contains("gateway-service start --json", _calls);
        Assert.Contains("gateway-service stop --json", _calls);
    }

    [Fact]
    public async Task FreshServiceStartsAndStopsThroughThePackage()
    {
        _state = "not-started";
        _listeners = [];
        _listenOnStart = true;

        await _runtime.EnsureRunningAsync(_record, CancellationToken.None);
        Assert.Equal(GatewayEndpointProvenanceKind.ExpectedManagedGateway,
            (await _runtime.InspectAsync(_record, CancellationToken.None)).Kind);
        await _runtime.StopAsync(CancellationToken.None);

        Assert.Contains("gateway-service start --json", _calls);
        Assert.Contains("gateway-service stop --json", _calls);
    }

    [Fact]
    public async Task ReleasedServiceKeepsRunningForItsNextOwner()
    {
        _state = "not-started";
        _listeners = [];
        _listenOnStart = true;

        await _runtime.EnsureRunningAsync(_record, CancellationToken.None);
        await _runtime.ReleaseAsync(CancellationToken.None);
        await _runtime.StopAsync(CancellationToken.None);
        await _runtime.DisposeAsync();

        Assert.Contains("gateway-service start --json", _calls);
        Assert.DoesNotContain("gateway-service stop --json", _calls);
        Assert.Equal("running", _state);
    }

    [Fact]
    public async Task ExistingPackageServiceIsNotStoppedWhenCompanionDetaches()
    {
        await _runtime.EnsureRunningAsync(_record, CancellationToken.None);

        await _runtime.StopAsync(CancellationToken.None);

        Assert.DoesNotContain("gateway-service stop --json", _calls);
    }

    [Fact]
    public async Task LaterInspectionFailureDoesNotRollBackAnEarlierSuccessfulStart()
    {
        _state = "stopped";
        _listeners = [];
        _listenOnStart = true;
        await _runtime.EnsureRunningAsync(_record, default);
        _snapshotComplete = false;

        await Assert.ThrowsAsync<NativeGatewayListenerException>(() => _runtime.EnsureRunningAsync(_record, default));

        Assert.DoesNotContain("gateway-service stop --json", _calls);
        _snapshotComplete = true;
        await _runtime.StopAsync(default);
        Assert.Contains("gateway-service stop --json", _calls);
    }

    [Fact]
    public async Task RollbackStopFailurePreservesOriginalFailureAndStopOwnership()
    {
        _state = "stopped";
        _listeners = [];
        _stopFailure = new IOException("stop failed");

        await Assert.ThrowsAsync<NativeGatewayListenerException>(() => _runtime.EnsureRunningAsync(_record, default));

        _stopFailure = null;
        await _runtime.StopAsync(default);
        Assert.Equal(2, _calls.Count(call => call == "gateway-service stop --json"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InspectingAnotherPackageDoesNotTransferStartOwnershipOrReplaceActiveProof(bool startOther)
    {
        _state = "stopped";
        _listeners = startOther ? [] : [new(IPAddress.Loopback, Port + 1, 4567, "other", null)];
        _otherState = startOther ? "stopped" : "running";
        _listenOnStart = true;
        var other = _record with { Id = "other", NativePackageFamilyName = OtherFamily, Url = $"ws://127.0.0.1:{Port + 1}" };
        await _runtime.EnsureRunningAsync(_record, default);
        await _runtime.EnsureRunningAsync(other, default);
        await _runtime.InspectAsync(other, default);

        Assert.Equal(GatewayEndpointProvenanceKind.ExpectedManagedGateway, _runtime.Inspect(_record).Kind);
        await _runtime.StopAsync(default);

        Assert.Contains((Family, "gateway-service stop --json"), _packageCalls);
        Assert.Equal(startOther, _packageCalls.Contains((OtherFamily, "gateway-service stop --json")));
    }

    [Fact]
    public async Task ExplicitRestartRestartsPreExistingServiceWithoutTakingDetachOwnership()
    {
        _listenOnStart = true;
        await _runtime.EnsureRunningAsync(_record, default);
        await _runtime.RestartAsync(_record, default);

        Assert.Equal(1, _calls.Count(call => call == "gateway-service stop --json"));
        Assert.Equal(1, _calls.Count(call => call == "gateway-service start --json"));
        Assert.Equal(GatewayEndpointProvenanceKind.ExpectedManagedGateway, _runtime.Inspect(_record).Kind);
        await _runtime.StopAsync(default);
        Assert.Equal(1, _calls.Count(call => call == "gateway-service stop --json"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnverifiedRestartKeepsTheServiceButOnlyCompanionsOwnStartIsStoppedOnDetach(bool companionOwned)
    {
        if (companionOwned)
        {
            _state = "not-started";
            _listeners = [];
        }
        _listenOnStart = true;
        await _runtime.EnsureRunningAsync(_record, default);
        int stopsBefore = _calls.Count(call => call == "gateway-service stop --json");
        _auxiliaryPort = Port + 1;
        _omitReportedPort = true;
        _gatewayProtocolPorts = [];
        _unansweredProtocolPorts = [Port];

        await Assert.ThrowsAsync<NativeGatewayEndpointUnverifiedException>(
            () => _runtime.RestartAsync(_record, default));
        Assert.Equal("running", _state);

        await _runtime.StopAsync(default);
        Assert.Equal(stopsBefore + 1 + (companionOwned ? 1 : 0),
            _calls.Count(call => call == "gateway-service stop --json"));
    }

    [Fact]
    public async Task ExplicitRestartRejectsAnUnrelatedListener()
    {
        _listeners = [new(IPAddress.Loopback, Port, 4567, "other", null)];
        await Assert.ThrowsAsync<NativeGatewayListenerException>(() => _runtime.RestartAsync(_record, default));
        Assert.DoesNotContain("gateway-service stop --json", _calls);
        Assert.DoesNotContain("gateway-service start --json", _calls);
    }

    [Fact]
    public async Task RestartWithoutConfirmedStopFailsAndRetainsOwnedStart()
    {
        _state = "stopped";
        _listeners = [];
        _listenOnStart = true;
        await _runtime.EnsureRunningAsync(_record, default);
        _stopKeepsRunning = true;

        await Assert.ThrowsAsync<NativeGatewayContractException>(() => _runtime.RestartAsync(_record, default));

        _stopKeepsRunning = false;
        await _runtime.StopAsync(default);
        Assert.Equal(2, _calls.Count(call => call == "gateway-service stop --json"));
        Assert.Equal(1, _calls.Count(call => call == "gateway-service start --json"));
    }

    [Fact]
    public async Task PassiveInspectionFailureDeniesHandoffWithoutThrowingOrStoppingService()
    {
        await _runtime.EnsureRunningAsync(_record, default);
        _statusFailure = new IOException("package removed");

        var result = await _runtime.InspectAsync(_record, default);

        Assert.Equal(GatewayEndpointProvenanceKind.UnknownListener, result.Kind);
        Assert.Equal(GatewayEndpointProvenanceFailureReason.InspectionUnavailable, result.FailureReason);
        Assert.Contains("inspection failed", result.Detail);
        Assert.Equal(GatewayEndpointProvenanceKind.UnknownListener, _runtime.Inspect(_record).Kind);
        Assert.DoesNotContain("gateway-service stop --json", _calls);
    }

    [Fact]
    public async Task PassiveInspectionDeadlineIncludesUnresponsivePackageAndReleasesGate()
    {
        var pending = new TaskCompletionSource<NativeGatewayCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new NativeGatewayPackageClient((_, _, _) => pending.Task);
        await using var runtime = new IsolatedGatewayRuntime(new Resolver(_package), client,
            () => new WindowsTcpListenerSnapshotResult(_listeners, true, true),
            () => new Dictionary<int, ulong> { [ProcessId] = 77 }, _ => true,
            inspectionTimeout: TimeSpan.FromMilliseconds(50));

        var result = await runtime.InspectAsync(_record, default).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(GatewayEndpointProvenanceKind.UnknownListener, result.Kind);
        Assert.Contains("timed out", result.Detail);
        await runtime.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        pending.TrySetCanceled();
    }

    [Fact]
    public async Task PassiveInspectionHasABoundedBusyResultDuringConcurrentStartup()
    {
        var pending = new TaskCompletionSource<NativeGatewayCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new NativeGatewayPackageClient((_, _, token) =>
        {
            entered.TrySetResult();
            return pending.Task.WaitAsync(token);
        });
        await using var runtime = new IsolatedGatewayRuntime(new Resolver(_package), client,
            () => new WindowsTcpListenerSnapshotResult(_listeners, true, true),
            () => new Dictionary<int, ulong> { [ProcessId] = 77 }, _ => true,
            inspectionTimeout: TimeSpan.FromMilliseconds(50));
        using var cancellation = new CancellationTokenSource();
        var start = runtime.EnsureRunningAsync(_record, cancellation.Token);
        await entered.Task;
        try
        {
            var result = await runtime.InspectAsync(_record, default).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(GatewayEndpointProvenanceKind.UnknownListener, result.Kind);
            Assert.Equal(GatewayEndpointProvenanceFailureReason.InspectionUnavailable, result.FailureReason);
            Assert.Contains("lifecycle is busy", result.Detail);
        }
        finally
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        }
    }

    [Fact]
    public async Task RouterDeniesUnestablishedRecordsAndRoutesExplicitRestartAndBothStops()
    {
        var legacy = new RecordingRuntime();
        var unused = new NativeGatewayPackageClient((_, _, _) =>
            throw new InvalidOperationException("Isolated restart does not probe the legacy contract."));
        await using var router = new NativeGatewayRuntimeRouter(legacy, _runtime, new Resolver(_package), unused);
        var unestablished = _record with { NativeRuntimeContract = null };
        Assert.Equal(GatewayEndpointProvenanceKind.UnknownListener, router.Inspect(unestablished).Kind);
        Assert.Equal(GatewayEndpointProvenanceKind.UnknownListener,
            (await router.InspectAsync(unestablished, default)).Kind);
        _listenOnStart = true;
        await router.RestartAsync(_record, default);
        Assert.Contains("gateway-service stop --json", _calls);
        Assert.Contains("gateway-service start --json", _calls);
        await router.StopAsync(default);
        Assert.Equal(1, legacy.Stops);
        Assert.Equal(1, _calls.Count(call => call == "gateway-service stop --json"));
    }

    [Fact]
    public async Task PassiveInspectionPropagatesCallerCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _runtime.InspectAsync(_record, cancellation.Token));
    }

    [Fact]
    public async Task ReusedPidCannotReuseCachedPackageOwnership()
    {
        await _runtime.EnsureRunningAsync(_record, CancellationToken.None);

        _hostSequence = 88;

        Assert.Equal(GatewayEndpointProvenanceKind.UnknownListener, _runtime.Inspect(_record).Kind);
    }

    [Fact]
    public async Task UnsupportedPackageContractProvidesActionableCredentialDenial()
    {
        var unsupported = new NativeGatewayPackageClient((_, _, _) =>
            Task.FromResult(new NativeGatewayCommandResult(0,
                """{"ok":true,"schemaVersion":1,"command":"gateway-service status","integration":{"kind":"isolated-session","version":2},"gateway":{"state":"running","port":19001}}""")));
        await using var runtime = new IsolatedGatewayRuntime(new Resolver(_package), unsupported,
            () => new WindowsTcpListenerSnapshotResult(_listeners, true, true),
            () => new Dictionary<int, ulong> { [ProcessId] = 77 }, _ => true);

        EndpointCredentialAuthorization authorization = await NativeGatewayEndpointSecurity.AuthorizeAsync(
            runtime, _record, CancellationToken.None);

        Assert.False(authorization.Allowed);
        Assert.Contains("Update the Gateway MSIX", authorization.Detail, StringComparison.Ordinal);
        Assert.Equal(GatewayErrorKind.Network, authorization.FailureKind);
    }

    [Fact]
    public async Task MissingOsSequenceSupportReportsRecoveryInsteadOfPortConflict()
    {
        var client = new NativeGatewayPackageClient((_, _, _) =>
            Task.FromResult(new NativeGatewayCommandResult(0,
                JsonSerializer.Serialize(new
                {
                    ok = true,
                    schemaVersion = 1,
                    command = "gateway-service status",
                    integration = new { kind = "isolated-session", version = 1 },
                    gateway = new
                    {
                        state = "running",
                        port = Port,
                        ownership = new
                        {
                            sandboxId = "iso:fixture",
                            agentUserSid = Sid,
                            listeners = new[]
                            {
                                new { port = Port, processId = ProcessId,
                                    processStartTimeUtc = s_startTime, sequenceNumber = (ulong)77 }
                            }
                        }
                    }
                }))));
        await using var runtime = new IsolatedGatewayRuntime(new Resolver(_package), client,
            () => new WindowsTcpListenerSnapshotResult(_listeners, true, true),
            () => throw new NotSupportedException("Update Windows for process sequence inspection."),
            _ => true);

        EndpointCredentialAuthorization authorization =
            await NativeGatewayEndpointSecurity.AuthorizeAsync(runtime, _record, CancellationToken.None);

        Assert.False(authorization.Allowed);
        Assert.Equal(GatewayErrorKind.Network, authorization.FailureKind);
        Assert.Contains("Update Windows", authorization.Detail, StringComparison.Ordinal);
    }

    public ValueTask DisposeAsync() => _runtime.DisposeAsync();

    private sealed class RecordingRuntime : INativeGatewayRuntime
    {
        public int Stops { get; private set; }
        public Task StopAsync(CancellationToken cancellationToken) { Stops++; return Task.CompletedTask; }
        public Task EnsureRunningAsync(GatewayRecord record, CancellationToken cancellationToken) => throw new NotSupportedException();
        public GatewayEndpointProvenance Inspect(GatewayRecord record) => throw new NotSupportedException();
        public Task<GatewayEndpointProvenance> InspectAsync(GatewayRecord record, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static NativeGatewayPackage FixturePackage(string family = Family)
    {
        string aliases = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", family);
        return new NativeGatewayPackage(family, "2026.9.5.5",
            Path.Combine(aliases, "openclaw.exe"), Path.Combine(aliases, "clawctl.exe"));
    }

    private sealed class Resolver(params NativeGatewayPackage[] packages) : INativeGatewayPackageResolver
    {
        public Task<NativeGatewayPackage> ResolveAsync(CancellationToken cancellationToken) =>
            Task.FromResult(packages[0]);
        public Task<NativeGatewayPackage> ResolveAsync(string family, CancellationToken cancellationToken) =>
            Task.FromResult(packages.Single(package => package.PackageFamilyName == family));
    }

    private sealed class RecordingLogger : IOpenClawLogger
    {
        public List<string> InfoLines { get; } = [];
        public List<string> Warnings { get; } = [];
        public void Info(string message) => InfoLines.Add(message);
        public void Debug(string message) { }
        public void Warn(string message) => Warnings.Add(message);
        public void Error(string message, Exception? ex = null) { }
    }
}
