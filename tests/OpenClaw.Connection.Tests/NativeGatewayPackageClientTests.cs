using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenClaw.Connection.NativeGateway;
using OpenClaw.Shared;

namespace OpenClaw.Connection.Tests;

public sealed class NativeGatewayPackageClientTests
{
    private static readonly NativeGatewayPackage s_package =
        new("OpenClaw.Gateway_123456789abcd", "2026.9.5.5",
            @"C:\package\openclaw.exe", @"C:\package\clawctl.exe");

    [Theory]
    [InlineData("starting", 0)]
    [InlineData("unknown", 1)]
    [InlineData("stopped", 0)]
    [InlineData("stopped", 1)]
    [InlineData("unhealthy", 1)]
    public async Task StatusPreservesReceiptBeforeListenerReadinessAndOnFailedInspection(string state, int exitCode)
    {
        var client = new NativeGatewayPackageClient((_, _, _) => Task.FromResult(
            new NativeGatewayCommandResult(exitCode, JsonSerializer.Serialize(new
            {
                schemaVersion = 1, command = "gateway-service status", ok = exitCode == 0,
                integration = new { kind = "isolated-session", version = 1, gatewayLaunch = new { version = 1 } },
                gateway = new { state, launch = new { version = 1, attemptId = "11111111111111111111111111111111" } }
            }))));
        var status = await client.StatusAsync(s_package, default);
        Assert.True(status.SupportsLaunchReceipts);
        Assert.Equal("11111111111111111111111111111111", status.Launch!.AttemptId);
        Assert.Empty(status.Listeners);
        Assert.Null(status.Port);
        Assert.Null(status.FailureDetail);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"version\":2}")]
    [InlineData("{\"version\":\"1\"}")]
    public async Task MalformedAdvertisedExtensionCannotDowngradeToLegacy(string advertisement)
    {
        var client = new NativeGatewayPackageClient((_, _, _) => Task.FromResult(
            new NativeGatewayCommandResult(0,
                """{"schemaVersion":1,"command":"gateway-service status","integration":{"kind":"isolated-session","version":1,"gatewayLaunch":ADVERTISEMENT},"gateway":{"state":"stopped"}}"""
                    .Replace("ADVERTISEMENT", advertisement, StringComparison.Ordinal))));
        await Assert.ThrowsAsync<NativeGatewayContractException>(() => client.StatusAsync(s_package, default));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"version\":2,\"attemptId\":\"11111111111111111111111111111111\",\"disposition\":\"created\"}")]
    [InlineData("{\"version\":1,\"attemptId\":\"00000000000000000000000000000000\",\"disposition\":\"created\"}")]
    [InlineData("{\"version\":1,\"attemptId\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\",\"disposition\":\"created\"}")]
    [InlineData("{\"version\":1,\"attemptId\":\"22222222222222222222222222222222\",\"disposition\":\"created\"}")]
    [InlineData("{\"version\":1,\"attemptId\":\"11111111111111111111111111111111\",\"disposition\":\"unknown\"}")]
    public async Task ReceiptStartRejectsMissingMalformedAndMismatchedCreatedReceipt(string receipt)
    {
        var root = JsonNode.Parse(
            """{"schemaVersion":1,"command":"gateway-service start","ok":true,"integration":{"kind":"isolated-session","version":1,"gatewayLaunch":{"version":1}},"gateway":{}}""")!;
        if (receipt != "missing") root["gateway"]!["launch"] = JsonNode.Parse(receipt);
        var client = new NativeGatewayPackageClient((_, _, _) =>
            Task.FromResult(new NativeGatewayCommandResult(0, root.ToJsonString())));
        await Assert.ThrowsAsync<NativeGatewayContractException>(() =>
            client.StartAsync(s_package, "11111111111111111111111111111111", default));
    }

    [Fact]
    public async Task CapabilityAbsentStatusRemainsShippingV1WithoutReceipt()
    {
        var client = new NativeGatewayPackageClient((_, _, _) => Task.FromResult(new NativeGatewayCommandResult(0,
            """{"schemaVersion":1,"command":"gateway-service status","integration":{"kind":"isolated-session","version":1},"gateway":{"state":"stopped"}}""")));
        var status = await client.StatusAsync(s_package, default);
        Assert.False(status.SupportsLaunchReceipts);
        Assert.Null(status.Launch);
    }

    [Fact]
    public async Task FailedStartDoesNotRequireASuccessReceiptToReportThePackageError()
    {
        var client = new NativeGatewayPackageClient((_, _, _) => Task.FromResult(new NativeGatewayCommandResult(1,
            """{"ok":false,"schemaVersion":1,"command":"gateway-service start","integration":{"kind":"isolated-session","version":1,"gatewayLaunch":{"version":1}},"error":{"type":"cli_error","message":"Saved data requires maintenance."}}""")));

        var error = await Assert.ThrowsAsync<NativeGatewayContractException>(() =>
            client.StartAsync(s_package, "11111111111111111111111111111111", default));

        Assert.Equal("Saved data requires maintenance.", error.Message);
    }

    [Theory]
    [InlineData("status")]
    [InlineData("start")]
    public async Task MalformedMaintenanceReceiptFailsClosed(string operation)
    {
        string command = $"gateway-service {operation}";
        var root = JsonNode.Parse(
            """{"ok":true,"schemaVersion":1,"command":"","integration":{"kind":"isolated-session","version":1,"gatewayLaunch":{"version":1}},"gateway":{"state":"stopped","maintenance":{"version":1,"direction":"newer","action":"repair","stores":[{"kind":"state","foundVersion":1,"supportedVersion":2}]},"launch":{"version":1,"attemptId":"11111111111111111111111111111111","disposition":"created"}}}""")!;
        root["command"] = command;
        var client = new NativeGatewayPackageClient((_, _, _) =>
            Task.FromResult(new NativeGatewayCommandResult(0, root.ToJsonString())));

        await Assert.ThrowsAsync<NativeGatewayContractException>(() => operation switch
        {
            "start" => client.StartAsync(s_package, "11111111111111111111111111111111", default),
            _ => client.StatusAsync(s_package, default)
        });
    }

    [Fact]
    public async Task OlderDiagnosisWithANewerStoreDoesNotOfferMaintenanceGuidance()
    {
        var client = new NativeGatewayPackageClient((_, _, _) => Task.FromResult(new NativeGatewayCommandResult(1,
            """{"ok":false,"schemaVersion":1,"command":"gateway-service status","integration":{"kind":"isolated-session","version":1},"gateway":{"state":"stopped","maintenance":{"version":1,"direction":"older","action":"repair","stores":[{"kind":"state","foundVersion":3,"supportedVersion":2}]}}}""")));
        await Assert.ThrowsAsync<NativeGatewayContractException>(() => client.StatusAsync(s_package, default));
    }

    [Fact]
    public async Task NonObjectMaintenanceStoreFailsClosedThroughTheLoggedContractPath()
    {
        var log = new RecordingLogger();
        var client = new NativeGatewayPackageClient((_, _, _) => Task.FromResult(new NativeGatewayCommandResult(0,
            """{"ok":true,"schemaVersion":1,"command":"gateway-service status","integration":{"kind":"isolated-session","version":1},"gateway":{"state":"stopped","maintenance":{"version":1,"direction":"older","action":"repair","stores":[1]}}}""")),
            log);

        await Assert.ThrowsAsync<NativeGatewayContractException>(() => client.StatusAsync(s_package, default));
        Assert.Contains(log.Warnings, warning => warning.Contains("invalid maintenance receipt"));
    }

    [Theory]
    [InlineData(1, false, "records-only", "recorded", "not-recorded", null)]
    [InlineData(0, true, "lifecycle-busy", "unknown", "unknown", null)]
    [InlineData(0, true, "unexpected", "recorded", "last-observed", true)]
    [InlineData(1, false, "unexpected", "unknown", "unknown", null)]
    [InlineData(1, true, "setup-required", "unknown", "unknown", null)]
    [InlineData(0, true, "records-only", "unknown", "not-recorded", null)]
    [InlineData(0, true, "records-only", "recorded", "running", true)]
    [InlineData(0, true, "records-only", "recorded", "not-recorded", true)]
    public async Task PassiveReadRejectsUnknownOrContradictoryResponses(
        int exitCode, bool ok, string reason, string sessionState, string gatewayState, bool? expectedRunning)
    {
        var client = new NativeGatewayPackageClient((_, _, _) => Task.FromResult(new NativeGatewayCommandResult(
            exitCode, JsonSerializer.Serialize(new
            {
                ok, schemaVersion = 1, command = "status",
                integration = new { kind = "isolated-session", version = 1, gatewayRecovery = new { version = 1, passiveStatus = true } },
                host = new { version = 1, observation = "cannot-inspect", reason, sessionState, gatewayState, expectedRunning }
            }))));

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => client.GetPassiveRecoveryStatusAsync(s_package, default));
    }

    [Theory]
    [InlineData("status")]
    [InlineData("start")]
    [InlineData("stop")]
    public async Task FailedLifecycleLogsSanitizedStderrButKeepsItOutOfExceptionMessages(string operation)
    {
        var log = new RecordingLogger();
        var client = new NativeGatewayPackageClient((_, _, _) =>
            Task.FromResult(new NativeGatewayCommandResult(3, "not json",
                "fatal: gateway listener unavailable\nAuthorization: Bearer abcdefghijklmnop0123456789")),
            log);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => operation switch
        {
            "start" => client.StartAsync(s_package, "11111111111111111111111111111111", CancellationToken.None),
            "stop" => client.StopAsync(s_package, "11111111111111111111111111111111", CancellationToken.None),
            _ => client.StatusAsync(s_package, CancellationToken.None)
        });

        Assert.Contains("exit code 3", error.Message);
        Assert.DoesNotContain("fatal", error.Message);
        Assert.Contains(log.Warnings,
            warning => warning.Contains($"clawctl gateway-service {operation}") &&
                warning.Contains("stderr: fatal: gateway listener unavailable"));
        Assert.DoesNotContain(log.Warnings, warning => warning.Contains("abcdefghijklmnop0123456789"));
    }

    private sealed class RecordingLogger : IOpenClawLogger
    {
        public List<string> Warnings { get; } = [];
        public List<string> Debugs { get; } = [];
        public void Info(string message) { }
        public void Debug(string message) => Debugs.Add(message);
        public void Warn(string message) => Warnings.Add(message);
        public void Error(string message, Exception? ex = null) { }
    }

    [Fact]
    public async Task DetectAcceptsOnlyVersionedIsolatedContract()
    {
        var client = new NativeGatewayPackageClient((_, args, _) =>
        {
            Assert.Equal(["status", "--json"], args);
            return Task.FromResult(new NativeGatewayCommandResult(0,
                """{"schemaVersion":1,"command":"status","integration":{"kind":"isolated-session","version":1}}"""));
        });
        Assert.Equal(NativeGatewayContract.IsolatedSessionV1,
            await client.DetectAsync(s_package, CancellationToken.None));

        var unsupported = new NativeGatewayPackageClient((_, _, _) =>
            Task.FromResult(new NativeGatewayCommandResult(0,
                """{"schemaVersion":1,"command":"status","session":{"state":"ready"}}""")));
        await Assert.ThrowsAsync<NativeGatewayContractException>(
            () => unsupported.DetectAsync(s_package, CancellationToken.None));
    }

    [Fact]
    public async Task KnownLegacyProofPackageDoesNotPretendToSupportIsolation()
    {
        var client = new NativeGatewayPackageClient((_, _, _) =>
            Task.FromResult(new NativeGatewayCommandResult(1, "unsupported --json")));

        Assert.Equal(NativeGatewayContract.Legacy,
            await client.DetectAsync(s_package with { Version = "0.0.0.1" }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.DetectAsync(s_package, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.DetectAsync(s_package with { Version = "0.0.0.2" }, CancellationToken.None));
    }

    [Fact]
    public async Task PrepareReturnsOnlyTheAgentsChosenPortAndToken()
    {
        var client = new NativeGatewayPackageClient((_, args, _) =>
        {
            Assert.Equal(["companion", "prepare", "--port", "19001", "--json"], args);
            return Task.FromResult(new NativeGatewayCommandResult(0,
                """
                {"ok":true,"schemaVersion":1,"command":"companion prepare",
                 "integration":{"kind":"isolated-session","version":1},
                 "companion":{"port":20123,"token":"fixture-token"}}
                """));
        });

        IsolatedGatewayConfiguration config = await client.PrepareAsync(s_package, 19001, CancellationToken.None);

        Assert.Equal(20123, config.Port);
        Assert.Equal("fixture-token", config.Token);
    }

    [Fact]
    public async Task RestorePassesTheSavedTokenOnlyThroughStandardInput()
    {
        var client = new NativeGatewayPackageClient((_, args, input, _) =>
        {
            Assert.Equal(
                ["companion", "prepare", "--port", "19001", "--restore-token-stdin", "--json"],
                args);
            Assert.Equal("saved-companion-token", input);
            return Task.FromResult(new NativeGatewayCommandResult(0,
                """
                {"ok":true,"schemaVersion":1,"command":"companion prepare",
                 "integration":{"kind":"isolated-session","version":1},
                 "companion":{"port":19001,"token":"saved-companion-token"}}
                """));
        });

        IsolatedGatewayConfiguration config = await client.RestoreAsync(
            s_package, 19001, "saved-companion-token", CancellationToken.None);

        Assert.Equal(19001, config.Port);
        Assert.Equal("saved-companion-token", config.Token);
    }

    [Fact(Timeout = 10_000)]
    public async Task CancellationDuringStandardInputTerminatesThePackageProcess()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var start = new ProcessStartInfo(
            Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("/d");
        start.ArgumentList.Add("/s");
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("ping -t 127.0.0.1 >nul");
        using Process process = Process.Start(start)
            ?? throw new InvalidOperationException("Cancellation fixture failed to start.");
        using var cancellation = new CancellationTokenSource();

        Task<NativeGatewayCommandResult> pending =
            NativeGatewayPackageClient.CompleteInvocationAsync(
                process,
                new string('x', 1_000_000),
                cancellation.Token);
        Assert.False(pending.IsCompleted);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(process.HasExited);
    }

    [Theory]
    [InlineData(1, "stale", "absent", "config-file-missing")]
    [InlineData(0, "running", "startup-eligible", "gateway-mode-local")]
    public async Task StatusReturnsTypedRecoveryFactsEvenWhenThePackageNeedsAttention(
        int exitCode, string sessionState, string readinessState, string readinessReason)
    {
        var client = new NativeGatewayPackageClient((_, _, _) =>
            Task.FromResult(new NativeGatewayCommandResult(exitCode, JsonSerializer.Serialize(new
            {
                ok = exitCode == 0,
                schemaVersion = 1,
                command = "gateway-service status",
                integration = new { kind = "isolated-session", version = 1 },
                session = new { state = sessionState },
                gateway = new
                {
                    state = "not-started",
                    readiness = new { state = readinessState, reason = readinessReason }
                },
                error = new { message = "fixture attention" }
            }))));

        IsolatedGatewayStatus status = await client.StatusAsync(s_package, CancellationToken.None);

        Assert.Equal(sessionState, status.SessionState);
        Assert.Equal(readinessState, status.ReadinessState);
        Assert.Equal(readinessReason, status.ReadinessReason);
    }

    [Fact]
    public async Task CheckUsesTheReadOnlyPrepareContract()
    {
        var client = new NativeGatewayPackageClient((_, args, _) =>
        {
            Assert.Equal(["companion", "prepare", "--check", "--json"], args);
            return Task.FromResult(new NativeGatewayCommandResult(0,
                """
                {"ok":true,"schemaVersion":1,"command":"companion prepare",
                 "integration":{"kind":"isolated-session","version":1},
                 "companion":{"port":20123,"token":"fixture-token"}}
                """));
        });

        IsolatedGatewayConfiguration config = await client.CheckAsync(s_package, CancellationToken.None);

        Assert.Equal(20123, config.Port);
        Assert.Equal("fixture-token", config.Token);
    }

    [Fact]
    public async Task RunningWithoutOwnershipFailsClosedWithWindowsRecoveryGuidance()
    {
        var client = new NativeGatewayPackageClient((_, args, _) =>
        {
            Assert.Equal(["gateway-service", "status", "--json"], args);
            return Task.FromResult(new NativeGatewayCommandResult(0,
                """
                {"ok":true,"schemaVersion":1,"command":"gateway-service status",
                 "integration":{"kind":"isolated-session","version":1},
                 "gateway":{"state":"running","port":19001}}
                """));
        });

        NativeGatewayEndpointUnverifiedException error = await Assert.ThrowsAsync<NativeGatewayEndpointUnverifiedException>(
            () => client.StatusAsync(s_package, CancellationToken.None));

        Assert.Contains("did not send credentials", error.Message, StringComparison.Ordinal);
        Assert.Contains("26100.4770", error.Message, StringComparison.Ordinal);
        Assert.Contains("cannot add this Windows capability", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, """{"ok":true,"schemaVersion":1,"command":"wrong","integration":{"kind":"isolated-session","version":1},"companion":{"port":20123,"token":"fixture-token"}}""")]
    [InlineData(0, """{"ok":true,"schemaVersion":1,"command":"companion prepare","integration":{"kind":"isolated-session","version":1},"companion":{"port":"invalid","token":"fixture-token"}}""")]
    [InlineData(1, """{"ok":false,"schemaVersion":1,"command":"companion prepare","integration":{"kind":"isolated-session","version":1},"error":{"message":"failed"}}""")]
    public async Task CheckRejectsMismatchedMalformedAndFailedResponses(int exitCode, string response)
    {
        var client = new NativeGatewayPackageClient((_, _, _) =>
            Task.FromResult(new NativeGatewayCommandResult(exitCode, response)));

        await Assert.ThrowsAnyAsync<Exception>(
            () => client.CheckAsync(s_package, CancellationToken.None));
    }

    [Fact]
    public async Task SetupRejectsAnIncompleteAgentSession()
    {
        var client = new NativeGatewayPackageClient((_, args, _) =>
        {
            Assert.Equal(["setup", "--json"], args);
            return Task.FromResult(new NativeGatewayCommandResult(0,
                """{"ok":true,"schemaVersion":1,"command":"setup","integration":{"kind":"isolated-session","version":1},"session":{"state":"not-configured"}}"""));
        });

        await Assert.ThrowsAsync<NativeGatewayContractException>(
            () => client.SetupAsync(s_package, CancellationToken.None));
    }

    [Theory]
    [InlineData("""{"ok":true,"schemaVersion":1,"command":"gateway-service status","integration":{"kind":"isolated-session","version":1},"gateway":{"state":"running","port":19001}}""", typeof(NativeGatewayEndpointUnverifiedException))]
    [InlineData("""{"ok":true,"schemaVersion":1,"command":"gateway-service status","integration":{"kind":"isolated-session","version":1},"gateway":{"state":"running"}}""", typeof(NativeGatewayEndpointUnverifiedException))]
    [InlineData("""{"ok":true,"schemaVersion":1,"command":"gateway-service status","integration":{"kind":"isolated-session","version":1},"gateway":{"state":"running","ownership":{"sandboxId":"iso:fixture","agentUserSid":"S-1-fixture","listeners":[]}}}""", typeof(InvalidOperationException))]
    [InlineData("""{"ok":true,"schemaVersion":1,"command":"gateway-service status","integration":{"kind":"isolated-session","version":1},"gateway":{"state":"running","port":"19001","ownership":{"sandboxId":"iso:fixture","agentUserSid":"S-1-fixture","listeners":[{"port":19001,"processId":4321,"processStartTimeUtc":"2026-09-29T12:00:00Z","sequenceNumber":77}]}}}""", typeof(NativeGatewayContractException))]
    [InlineData("""{"ok":true,"schemaVersion":1,"command":"gateway-service status","integration":{"kind":"isolated-session","version":1},"gateway":{"state":"running","port":19001,"ownership":{"sandboxId":"iso:fixture","agentUserSid":"S-1-fixture","listeners":[]}}}""", typeof(InvalidOperationException))]
    [InlineData("""{"ok":true,"schemaVersion":1,"command":"gateway-service status","integration":{"kind":"isolated-session","version":1},"gateway":{"state":"running","port":19001,"ownership":{"sandboxId":"iso:fixture","agentUserSid":"S-1-fixture","listeners":[{"port":19001,"processId":4321,"processStartTimeUtc":"2026-09-29T12:00:00Z"}]}}}""", typeof(NativeGatewayContractException))]
    [InlineData("""{"ok":true,"schemaVersion":1,"command":"gateway-service status","integration":{"kind":"isolated-session","version":2},"gateway":{"state":"running","port":19001}}""", typeof(NativeGatewayContractException))]
    public async Task StatusRejectsMissingAttributionOrUnsupportedVersion(
        string response, Type expectedException)
    {
        var client = new NativeGatewayPackageClient((_, _, _) =>
            Task.FromResult(new NativeGatewayCommandResult(0, response)));

        Exception? error = await Record.ExceptionAsync(
            () => client.StatusAsync(s_package, CancellationToken.None));
        Assert.Equal(expectedException, error?.GetType());
    }

    [Fact]
    public async Task CollectLogsReturnsPackageReportedBundle()
    {
        var client = new NativeGatewayPackageClient((_, args, _) =>
        {
            Assert.Equal(["collect-logs", "--json"], args);
            return Task.FromResult(new NativeGatewayCommandResult(0,
                """
                {"ok":true,"schemaVersion":1,"command":"collect-logs",
                 "integration":{"kind":"isolated-session","version":1},
                 "bundle":{"path":"C:\\pkg\\state\\openclaw-diagnostics-x.zip","included":"host-only",
                           "notes":["agent/x: not collected"]}}
                """));
        });

        NativeGatewayDiagnosticsBundle bundle = await client.CollectLogsAsync(s_package, CancellationToken.None);

        Assert.Equal(@"C:\pkg\state\openclaw-diagnostics-x.zip", bundle.Path);
        Assert.Equal("host-only", bundle.Included);
        Assert.Equal(["agent/x: not collected"], bundle.Notes);
    }

    [Theory]
    [InlineData(1, """{"ok":false,"schemaVersion":1,"command":"collect-logs","integration":{"kind":"isolated-session","version":1},"error":{"type":"cli_error","message":"fixture failure"}}""", typeof(InvalidOperationException))]
    [InlineData(0, """{"ok":true,"schemaVersion":1,"command":"status","integration":{"kind":"isolated-session","version":1},"bundle":{"path":"C:\\x.zip","included":"host-only","notes":[]}}""", typeof(NativeGatewayContractException))]
    public async Task CollectLogsRejectsFailureAndForeignCommand(int exitCode, string response, Type expectedException)
    {
        var client = new NativeGatewayPackageClient((_, _, _) =>
            Task.FromResult(new NativeGatewayCommandResult(exitCode, response)));

        Exception? error = await Record.ExceptionAsync(
            () => client.CollectLogsAsync(s_package, CancellationToken.None));
        Assert.Equal(expectedException, error?.GetType());
        if (exitCode != 0)
            Assert.Contains("fixture failure", error!.Message, StringComparison.Ordinal);
    }
}
