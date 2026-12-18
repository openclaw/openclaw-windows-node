using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared;
using OpenClaw.Shared.Capabilities;
using OpenClaw.Shared.Telemetry;
using OpenClaw.TestSupport;
using Xunit;

namespace OpenClaw.Shared.Tests;

[Collection(AppVersionInfoTestCollection.Name)]
public class WindowsNodeClientTests
{
    // Hang guard for one event-driven step; only absorbs CI scheduling delay.
    private static readonly TimeSpan StepTimeout =
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_TEST_GATEWAY_STEP_TIMEOUT_SECONDS"), out var stepSeconds) && stepSeconds > 0
            ? TimeSpan.FromSeconds(stepSeconds) : TimeSpan.FromSeconds(15);

    private sealed class CapturingWindowsNodeClient(
        string gatewayUrl,
        string token,
        string dataPath) : WindowsNodeClient(gatewayUrl, token, dataPath)
    {
        public ConcurrentQueue<string> SentMessages { get; } = new();

        protected override Task SendRawAsync(string message)
        {
            SentMessages.Enqueue(message);
            return Task.CompletedTask;
        }

        protected override Task<bool> SendRawAsync(
            string message,
            long expectedConnectionGeneration,
            CancellationToken cancellationToken)
        {
            SentMessages.Enqueue(message);
            return Task.FromResult(true);
        }
    }

    private sealed class ResetProbeWindowsNodeClient(
        string gatewayUrl,
        string token,
        string dataPath) : WindowsNodeClient(gatewayUrl, token, dataPath)
    {
        protected override bool ShouldAutoReconnect() => false;
        protected override Task ProcessMessageForConnectionAsync(string json, long sourceConnectionGeneration) =>
            Task.FromException(new InvalidOperationException("synthetic processing failure"));
    }

    private sealed class ThrowingWindowsNodeClient(
        string gatewayUrl,
        string token,
        string dataPath) : WindowsNodeClient(gatewayUrl, token, dataPath)
    {
        protected override Task SendRawAsync(string message) =>
            Task.FromException(new IOException("simulated gateway send failure"));

        protected override Task<bool> SendRawAsync(
            string message,
            long expectedConnectionGeneration,
            CancellationToken cancellationToken) =>
            Task.FromException<bool>(new IOException("simulated gateway send failure"));
    }

    [Theory]
    [InlineData("http://localhost:18789", "ws://localhost:18789")]
    [InlineData("https://host.tailnet.ts.net", "wss://host.tailnet.ts.net")]
    [InlineData("wss://host.tailnet.ts.net", "wss://host.tailnet.ts.net")]
    public void Constructor_NormalizesGatewayUrl(string inputUrl, string expectedUrl)
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient(inputUrl, "test-token", dataPath);
            var field = typeof(WindowsNodeClient).BaseType?.GetField(
                "_gatewayUrl",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var actualUrl = field?.GetValue(client) as string;

            Assert.Equal(expectedUrl, actualUrl);
        }
        finally
        {
            if (Directory.Exists(dataPath))
            {
                Directory.Delete(dataPath, true);
            }
        }
    }

    [Fact]
    public void Constructor_UsesAppVersionForRegistrationAndConnectMessage()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);
        AppVersionInfo.TestOverride = "0.6.0-alpha.14";

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var registrationField = typeof(WindowsNodeClient).GetField(
                "_registration",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var reg = (NodeRegistration)registrationField!.GetValue(client)!;
            Assert.Equal("0.6.0-alpha.14", reg.Version);

            using var doc = JsonDocument.Parse(InvokeBuildNodeConnectMessage(client));
            var parameters = doc.RootElement.GetProperty("params");
            Assert.Equal(
                "0.6.0-alpha.14",
                parameters.GetProperty("client").GetProperty("version").GetString());
            Assert.Equal(
                "openclaw-windows-node/0.6.0-alpha.14",
                parameters.GetProperty("userAgent").GetString());
        }
        finally
        {
            AppVersionInfo.TestOverride = null;
            if (Directory.Exists(dataPath))
            {
                Directory.Delete(dataPath, true);
            }
        }
    }

    [Theory]
    [InlineData("rate limit exceeded", GatewayErrorKind.RateLimited)]
    [InlineData("too many failed authentication attempts", GatewayErrorKind.RateLimited)]
    [InlineData("device token mismatch", GatewayErrorKind.DeviceTokenMismatch)]
    [InlineData("origin not allowed", GatewayErrorKind.Auth)]
    public void HandleResponse_TerminalError_EmitsFiniteFailureClassification(
        string message,
        GatewayErrorKind expectedKind)
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            GatewayErrorKind? actualKind = null;
            client.ConnectionFailure += (_, kind) => actualKind = kind;
            using var document = JsonDocument.Parse(
                $$"""
                  {
                    "type": "res",
                    "ok": false,
                    "error": {
                      "message": "{{message}}",
                      "code": "TEST_ERROR"
                    }
                  }
                  """);
            HandleCorrelatedConnectError(client, document.RootElement);

            Assert.Equal(expectedKind, actualKind);
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Theory]
    [InlineData("AUTH_DEVICE_TOKEN_MISMATCH", "\"code\": \"AUTH_DEVICE_TOKEN_MISMATCH\"")]
    [InlineData("details", "\"code\": \"none\", \"details\": { \"code\": \"AUTH_DEVICE_TOKEN_MISMATCH\" }")]
    public void HandleResponse_NodeDeviceTokenMismatchByStructuredCode_GenericMessage_EmitsDeviceTokenMismatch(
        string _, string codeJson)
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            GatewayErrorKind? actualKind = null;
            client.ConnectionFailure += (_, kind) => actualKind = kind;
            using var document = JsonDocument.Parse(
                $$"""
                  {
                    "type": "res",
                    "ok": false,
                    "error": { "message": "unauthorized", {{codeJson}} }
                  }
                  """);

            HandleCorrelatedConnectError(client, document.RootElement);

            Assert.Equal(GatewayErrorKind.DeviceTokenMismatch, actualKind);
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HandleResponse_NestedExpiredSignature_IsTerminalAuthFailureWithoutV2Fallback(bool nestedUnderData)
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            GatewayErrorKind? actualKind = null;
            var statuses = new List<ConnectionStatus>();
            client.ConnectionFailure += (_, kind) => actualKind = kind;
            client.StatusChanged += (_, status) => statuses.Add(status);
            var detailContainer = nestedUnderData
                ? "\"data\":{\"details\":{\"code\":\"DEVICE_AUTH_SIGNATURE_EXPIRED\"}}"
                : "\"details\":{\"code\":\"DEVICE_AUTH_SIGNATURE_EXPIRED\"}";
            using var document = JsonDocument.Parse(
                $$"""
                  {
                    "type": "res",
                    "ok": false,
                    "error": {
                      "message": "device signature expired",
                      {{detailContainer}}
                    }
                  }
                  """);

            HandleCorrelatedConnectError(client, document.RootElement);

            Assert.Equal(GatewayErrorKind.Auth, actualKind);
            Assert.Contains(ConnectionStatus.Error, statuses);
            Assert.False(client.UseV2Signature);
            Assert.True(GetPrivateField<bool>(client, "_rateLimited"));
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Theory]
    [InlineData("\"malformed\"")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"requestId\":\"abc\"}")]
    public void HandleResponse_MalformedTopLevelDetails_UsesValidNestedExpiredCode(string topLevelDetailsJson)
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            GatewayErrorKind? actualKind = null;
            client.ConnectionFailure += (_, kind) => actualKind = kind;
            using var document = JsonDocument.Parse(
                $$"""
                  {
                    "type": "res",
                    "ok": false,
                    "error": {
                      "message": "device signature invalid",
                      "details": {{topLevelDetailsJson}},
                      "data": {
                        "details": {
                          "code": "DEVICE_AUTH_SIGNATURE_EXPIRED"
                        }
                      }
                    }
                  }
                  """);

            HandleCorrelatedConnectError(client, document.RootElement);

            Assert.Equal(GatewayErrorKind.Auth, actualKind);
            Assert.False(client.UseV2Signature);
            Assert.True(GetPrivateField<bool>(client, "_rateLimited"));
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Theory]
    [InlineData("\"malformed\"")]
    [InlineData("[]")]
    [InlineData("null")]
    public void HandleResponse_MalformedDetailsOnly_IsHandledSafely(string detailsJson)
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            GatewayErrorKind? actualKind = null;
            client.ConnectionFailure += (_, kind) => actualKind = kind;
            using var document = JsonDocument.Parse(
                $$"""
                  {
                    "type": "res",
                    "ok": false,
                    "error": {
                      "message": "gateway rejected request",
                      "details": {{detailsJson}}
                    }
                  }
                  """);

            HandleCorrelatedConnectError(client, document.RootElement);

            Assert.Null(actualKind);
            Assert.False(client.UseV2Signature);
            Assert.False(GetPrivateField<bool>(client, "_rateLimited"));
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void HandleResponse_SharedTokenMismatchByStructuredCode_GenericMessage_StopsReconnectAndIsNotDeviceMismatch()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            GatewayErrorKind? actualKind = null;
            client.ConnectionFailure += (_, kind) => actualKind = kind;
            using var document = JsonDocument.Parse(
                """
                {
                  "type": "res",
                  "ok": false,
                  "error": { "message": "unauthorized", "code": "AUTH_TOKEN_MISMATCH" }
                }
                """);

            HandleCorrelatedConnectError(client, document.RootElement);

            Assert.NotEqual(GatewayErrorKind.DeviceTokenMismatch, actualKind);
            Assert.True(GetPrivateField<bool>(client, "_rateLimited"));
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void HandleResponse_ReconnectableServerError_DoesNotEmitTerminalFailure()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            GatewayErrorKind? actualKind = null;
            client.ConnectionFailure += (_, kind) => actualKind = kind;
            using var document = JsonDocument.Parse(
                """
                {
                  "type": "res",
                  "ok": false,
                  "error": {
                    "message": "gateway internal error",
                    "code": "TEST_ERROR"
                  }
                }
                """);

            HandleCorrelatedConnectError(client, document.RootElement);

            Assert.Null(actualKind);
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task GatewayDeadline_ReportsMcpTimeoutWithoutClaimingTheToolStopped()
    {
        using var root = new TempDirectory();
        using var client = new CapturingWindowsNodeClient("ws://localhost:18789", "fixture", root.Path);
        var blocked = new BlockingCapability("mcp", "mcp.tools.call.v1");
        client.RegisterCapability(blocked);
        await InvokeProcessMessageAsync(client, """
            {"type":"event","event":"node.invoke.request",
             "payload":{"id":"deadline","command":"mcp.tools.call.v1","timeoutMs":1,"args":{}}}
            """);
        await blocked.AllCompletedTask.WaitAsync(StepTimeout);
        var message = await WaitForSentMessageAsync(client, m => m.Contains("node.invoke.result", StringComparison.Ordinal));
        using var doc = JsonDocument.Parse(message);
        var result = doc.RootElement.GetProperty("params");
        Assert.False(result.GetProperty("ok").GetBoolean());
        var error = result.GetProperty("error");
        Assert.DoesNotContain("File channel", error.GetProperty("message").GetString());
        Assert.Equal("TIMEOUT", error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task CatalogUpdate_CallerCanStopWaitingDuringAnInFlightSend()
    {
        using var root = new TempDirectory();
        using var client = new PendingCatalogClient(root.Path);
        await client.OpenAsync();
        using var caller = new CancellationTokenSource();
        Task<JsonElement>? update = null;
        client.PublishPluginToolsAsync = (send, _) => update = send([], caller.Token);
        HandleCorrelatedHelloOk(client, JsonSerializer.SerializeToElement(new
        {
            payload = new { type = "hello-ok", protocol = 4, auth = new { deviceToken = "fixture" } }
        }));
        try
        {
            await client.Sending.Task.WaitAsync(StepTimeout);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => update!.WaitAsync(StepTimeout));
            Assert.False(client.Written.Task.IsCompleted);
        }
        finally
        {
            client.Written.TrySetResult(true);
        }
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(60000, true)]
    public async Task StalledMcpResultRespectsTheDeadlineOrTimeoutReplyGrace(int timeoutMs, bool timedOut)
    {
        using var root = new TempDirectory();
        using var client = new PendingCatalogClient(root.Path, "node.invoke.result");
        var capability = new MockCapability("mcp", "mcp.tools.call.v1");
        if (timedOut)
            capability.Response = new NodeInvokeResponse { Id = "blocked", ErrorCode = "TIMEOUT", Error = "Tool timed out" };
        client.RegisterCapability(capability);
        var completed = new TaskCompletionSource<NodeToolTelemetryCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ToolTelemetryCompleted += (_, result) => completed.TrySetResult(result);
        try
        {
            await InvokeProcessMessageAsync(client, $$"""
                {"type":"event","event":"node.invoke.request",
                 "payload":{"id":"blocked","command":"mcp.tools.call.v1","timeoutMs":{{timeoutMs}},"args":{} } }
                """);
            await client.Sending.Task.WaitAsync(StepTimeout);
            var result = await completed.Task.WaitAsync(StepTimeout);
            Assert.Equal(NodeToolErrorCategory.TransportFailure, result.ErrorCategory);
            Assert.False(client.Written.Task.IsCompleted);
        }
        finally
        {
            client.Written.TrySetResult(true);
        }
    }

    [Fact]
    public async Task McpResultsWithoutDeadlinesReleaseSlotsWhileALongerDeliveryRemainsPending()
    {
        using var root = new TempDirectory();
        using var client = new PendingCatalogClient(root.Path, "node.invoke.result");
        client.RegisterCapability(new MockCapability("mcp", "mcp.tools.call.v1"));
        var next = new BlockingCapability("mock", "mock.ping");
        client.RegisterCapability(next);
        var fallbackDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var longDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outcomes = new ConcurrentQueue<NodeToolErrorCategory>();
        var remaining = 7;
        client.ToolTelemetryCompleted += (_, result) => outcomes.Enqueue(result.ErrorCategory);
        client.InvokeCompleted += (_, result) =>
        {
            if (result.RequestId == "long")
                longDone.TrySetResult();
            else if (Interlocked.Decrement(ref remaining) == 0)
                fallbackDone.TrySetResult();
        };
        try
        {
            await InvokeProcessMessageAsync(client, """
                {"type":"event","event":"node.invoke.request",
                 "payload":{"id":"long","command":"mcp.tools.call.v1","timeoutMs":60000,"args":{}}}
                """);
            await client.Sending.Task.WaitAsync(StepTimeout);
            for (var i = 0; i < 7; i++)
                await InvokeProcessMessageAsync(client, $$"""
                    {"type":"event","event":"node.invoke.request",
                     "payload":{"id":"fallback-{{i}}","command":"mcp.tools.call.v1","args":{} } }
                    """);

            await fallbackDone.Task.WaitAsync(StepTimeout);
            Assert.False(longDone.Task.IsCompleted);
            Assert.Equal(7, outcomes.Count);
            Assert.All(outcomes, category => Assert.Equal(NodeToolErrorCategory.TransportFailure, category));
            await InvokeProcessMessageAsync(client, """
                {"type":"event","event":"node.invoke.request",
                 "payload":{"id":"ninth","command":"mock.ping","args":{}}}
                """);
            await next.ExpectedEnteredTask.WaitAsync(StepTimeout);
            Assert.False(longDone.Task.IsCompleted);
            client.Written.SetResult(true);
            await longDone.Task.WaitAsync(StepTimeout);
            Assert.Equal(NodeToolErrorCategory.None, outcomes.Last());
        }
        finally
        {
            client.Written.TrySetResult(true);
            next.Release();
            if (next.ExecuteCount > 0)
                await next.AllCompletedTask.WaitAsync(StepTimeout);
        }
    }

    private sealed class PendingCatalogClient(string path, string method = "node.pluginTools.update")
        : WindowsNodeClient("ws://localhost:18789", "fixture", path)
    {
        public TaskCompletionSource Sending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Written { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task OpenAsync() => OnConnectedAsync();

        protected override Task<bool> SendRawAsync(string message, long generation, CancellationToken cancellationToken)
        {
            if (!message.Contains(method, StringComparison.Ordinal))
                return Task.FromResult(true);
            Sending.TrySetResult();
            return Written.Task;
        }
    }

    /// <summary>
    /// Regression test: when hello-ok includes auth.deviceToken, PairingStatusChanged must
    /// fire exactly once — not twice (once from the token block and again from the DeviceToken
    /// fallback check that follows it).
    /// </summary>
    [Fact]
    public void HandleResponse_HelloOkWithDeviceToken_FiresPairingChangedExactlyOnce()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            // Put client into pending-approval state (simulates first-connect, no stored token)
            var isPendingField = typeof(WindowsNodeClient).GetField(
                "_isPendingApproval",
                BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(isPendingField);
            isPendingField!.SetValue(client, true);

            var pairingEvents = new List<PairingStatusEventArgs>();
            client.PairingStatusChanged += (_, e) => pairingEvents.Add(e);

            // Build a hello-ok payload that includes auth.deviceToken
            var json = """
                {
                    "type": "res",
                    "ok": true,
                    "payload": {
                        "type": "hello-ok",
                        "protocol": 4,
                        "nodeId": "test-node-id",
                        "auth": {
                            "deviceToken": "test-device-token-abc123"
                        }
                    }
                }
                """;
            var root = JsonDocument.Parse(json).RootElement;

            HandleCorrelatedHelloOk(client, root);

            Assert.Single(pairingEvents);
            Assert.Equal(PairingStatus.Paired, pairingEvents[0].Status);
            Assert.Equal("Pairing approved!", pairingEvents[0].Message);
        }
        finally
        {
            if (Directory.Exists(dataPath))
            {
                Directory.Delete(dataPath, true);
            }
        }
    }

    [Fact]
    public void HandleResponse_HelloOkWhenTokenWriteFails_CompletesHandshakeAndPublishesToken()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            var identityPath = Path.Combine(dataPath, "device-key-ed25519.json");
            var handshakeSucceeded = false;
            DeviceTokenReceivedEventArgs? receivedToken = null;
            client.HandshakeSucceeded += (_, _) => handshakeSucceeded = true;
            client.DeviceTokenReceived += (_, e) => receivedToken = e;

            using (new FileStream(identityPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                using var document = JsonDocument.Parse(
                    """
                    {
                      "type": "res",
                      "ok": true,
                      "payload": {
                        "type": "hello-ok",
                        "protocol": 4,
                        "nodeId": "test-node-id",
                        "auth": {
                          "deviceToken": "test-device-token"
                        }
                      }
                    }
                    """);
                HandleCorrelatedHelloOk(client, document.RootElement);
            }

            Assert.True(handshakeSucceeded);
            Assert.Equal("test-device-token", receivedToken?.Token);
            Assert.Equal("node", receivedToken?.Role);
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void HandleResponse_HelloOk_DoesNotPublishUnsupportedProtocolFeatureRequest()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new CapturingWindowsNodeClient(
                "ws://localhost:18789",
                "test-token",
                dataPath);
            using var document = JsonDocument.Parse(
                """
                {
                  "type": "res",
                  "ok": true,
                  "payload": {
                    "type": "hello-ok",
                    "nodeId": "test-node-id"
                  }
                }
                """);

            HandleCorrelatedHelloOk(client, document.RootElement);

            Assert.DoesNotContain(
                client.SentMessages,
                message => message.Contains("node.protocolFeatures", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    /// <summary>
    /// When hello-ok has no token and no stored token, fires exactly one Pending event.
    /// </summary>
    [Fact]
    public void HandleResponse_HelloOkNoToken_FiresPendingExactlyOnce()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var pairingEvents = new List<PairingStatusEventArgs>();
            client.PairingStatusChanged += (_, e) => pairingEvents.Add(e);

            var json = """
                {
                    "type": "res",
                    "ok": true,
                    "payload": {
                        "type": "hello-ok",
                        "protocol": 4,
                        "nodeId": "test-node-id"
                    }
                }
                """;
            var root = JsonDocument.Parse(json).RootElement;

            HandleCorrelatedHelloOk(client, root);

            Assert.Single(pairingEvents);
            Assert.Equal(PairingStatus.Pending, pairingEvents[0].Status);
        }
        finally
        {
            if (Directory.Exists(dataPath))
            {
                Directory.Delete(dataPath, true);
            }
        }
    }

    /// <summary>
    /// When hello-ok is received and a device token is already stored, fires exactly one
    /// Paired event (not Pending then Paired).
    /// </summary>
    [Fact]
    public void HandleResponse_HelloOkWithStoredToken_FiresPairedOnceNotPending()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            // Pre-store a node device token so the node client is already paired.
            var identityField = typeof(WindowsNodeClient).GetField(
                "_deviceIdentity",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var identity = identityField!.GetValue(client)!;
            var storeMethod = identity.GetType().GetMethod("StoreDeviceTokenForRole");
            storeMethod!.Invoke(identity, ["node", "stored-device-token-xyz", null]);

            var pairingEvents = new List<PairingStatusEventArgs>();
            client.PairingStatusChanged += (_, e) => pairingEvents.Add(e);

            var json = """
                {
                    "type": "res",
                    "ok": true,
                    "payload": {
                        "type": "hello-ok",
                        "protocol": 4,
                        "nodeId": "test-node-id"
                    }
                }
                """;
            var root = JsonDocument.Parse(json).RootElement;

            HandleCorrelatedHelloOk(client, root);

            Assert.Single(pairingEvents);
            Assert.Equal(PairingStatus.Paired, pairingEvents[0].Status);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    /// <summary>
    /// Bug 3 (toast storm): When hello-ok is processed multiple times for the same already-
    /// paired device (simulating WS reconnects), PairingStatusChanged must fire exactly once
    /// — not on every reconnect. The source-side transition guard suppresses re-emits.
    /// </summary>
    [Fact]
    public void HandleResponse_HelloOkRepeatedReconnects_FiresPairedExactlyOnce()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var identityField = typeof(WindowsNodeClient).GetField(
                "_deviceIdentity",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var identity = identityField!.GetValue(client)!;
            var storeMethod = identity.GetType().GetMethod("StoreDeviceTokenForRole");
            storeMethod!.Invoke(identity, ["node", "stored-device-token-xyz", null]);

            var pairingEvents = new List<PairingStatusEventArgs>();
            client.PairingStatusChanged += (_, e) => pairingEvents.Add(e);

            var json = """
                {
                    "type": "res",
                    "ok": true,
                    "payload": {
                        "type": "hello-ok",
                        "protocol": 4,
                        "nodeId": "test-node-id"
                    }
                }
                """;
            var root = JsonDocument.Parse(json).RootElement;

            // Simulate three WS reconnects, each delivering hello-ok with stored token.
            HandleCorrelatedHelloOk(client, root);
            HandleCorrelatedHelloOk(client, root);
            HandleCorrelatedHelloOk(client, root);

            Assert.Single(pairingEvents);
            Assert.Equal(PairingStatus.Paired, pairingEvents[0].Status);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void HandleResponse_AcceptedHelloOkProtocol_CompletesHandshakeWithAdditiveFields(
        int protocol)
    {
        using var dataPath = new TempDirectory("node-protocol-accepted-");
        using var client = new WindowsNodeClient(
            "ws://localhost:18789",
            "test-token",
            dataPath.Path);
        var statuses = new List<ConnectionStatus>();
        var compatibility = new List<GatewayProtocolCompatibility>();
        var handshakeCount = 0;
        client.StatusChanged += (_, status) => statuses.Add(status);
        client.ProtocolCompatibilityChanged += (_, value) => compatibility.Add(value);
        client.HandshakeSucceeded += (_, _) => handshakeCount++;
        using var document = JsonDocument.Parse(
            $$"""
            {
              "type": "res",
              "ok": true,
              "payload": {
                "type": "hello-ok",
                "protocol": {{protocol}},
                "nodeId": "test-node-id",
                "futureField": {
                  "nested": true
                }
              }
            }
            """);

        HandleCorrelatedHelloOk(client, document.RootElement);

        Assert.Equal(1, handshakeCount);
        Assert.Contains(ConnectionStatus.Connected, statuses);
        Assert.True(client.IsConnected);
        Assert.Equal("test-node-id", client.NodeId);
        var accepted = Assert.Single(compatibility);
        Assert.Equal(GatewayProtocolCompatibilityState.Compatible, accepted.State);
        Assert.Equal(protocol, accepted.SelectedProtocol);
        Assert.Null(accepted.GatewayExpectedProtocol);
    }

    [Theory]
    [InlineData("""{"type":"res","ok":true,"payload":{"acknowledged":true}}""")]
    [InlineData("""{"type":"res","ok":true}""")]
    public void HandleResponse_SuccessfulNonConnectAcknowledgement_AfterHandshakeIsIgnored(
        string responseJson)
    {
        using var dataPath = new TempDirectory("node-non-connect-response-");
        using var client = new WindowsNodeClient(
            "ws://localhost:18789",
            "test-token",
            dataPath.Path);
        var failures = new List<GatewayErrorKind>();
        var statuses = new List<ConnectionStatus>();
        client.ConnectionFailure += (_, kind) => failures.Add(kind);
        client.StatusChanged += (_, status) => statuses.Add(status);
        using var hello = JsonDocument.Parse(
            """
            {
              "type": "res",
              "ok": true,
              "payload": {
                "type": "hello-ok",
                "protocol": 4,
                "nodeId": "test-node-id",
                "auth": {
                  "deviceToken": "node-device-token"
                }
              }
            }
            """);
        HandleCorrelatedHelloOk(client, hello.RootElement);
        failures.Clear();
        statuses.Clear();
        using var acknowledgement = JsonDocument.Parse(responseJson);

        client.HandleResponse(acknowledgement.RootElement);

        Assert.Empty(failures);
        Assert.Empty(statuses);
        Assert.True(client.IsConnected);
        Assert.True(InvokeShouldAutoReconnect(client));
    }

    [Theory]
    [InlineData("node.invoke.result", """{"message":"Device approval required","code":"NOT_PAIRED"}""")]
    [InlineData("node.event", """{"message":"rate limit exceeded","code":"AUTH_RATE_LIMITED"}""")]
    [InlineData("node.invoke.result", """{"message":"token mismatch","code":"AUTH_TOKEN_MISMATCH"}""")]
    public void HandleResponse_NonConnectFailure_DoesNotSetConnectionErrorOrStopReconnect(
        string method,
        string errorJson)
    {
        using var dataPath = new TempDirectory("node-non-connect-failure-");
        var logger = new TestLogger();
        using var client = new WindowsNodeClient(
            "ws://localhost:18789",
            "test-token",
            dataPath.Path,
            logger);
        var statuses = new List<ConnectionStatus>();
        var failures = new List<GatewayErrorKind>();
        var pairing = new List<PairingStatusEventArgs>();
        client.StatusChanged += (_, status) => statuses.Add(status);
        client.ConnectionFailure += (_, kind) => failures.Add(kind);
        client.PairingStatusChanged += (_, args) => pairing.Add(args);
        using var hello = JsonDocument.Parse(
            """
            {
              "type": "res",
              "ok": true,
              "payload": {
                "type": "hello-ok",
                "protocol": 4,
                "nodeId": "test-node-id",
                "auth": {
                  "deviceToken": "node-device-token"
                }
              }
            }
            """);
        HandleCorrelatedHelloOk(client, hello.RootElement);
        Assert.True(client.IsConnected);
        Assert.True(InvokeShouldAutoReconnect(client));
        statuses.Clear();
        failures.Clear();
        pairing.Clear();
        logger.Logs.Clear();
        using var rejection = JsonDocument.Parse(
            $$"""
            {
              "type": "res",
              "id": "invoke-result-1",
              "ok": false,
              "method": "{{method}}",
              "error": {{errorJson}}
            }
            """);

        client.HandleResponse(rejection.RootElement);

        Assert.Empty(statuses);
        Assert.Empty(failures);
        Assert.Empty(pairing);
        Assert.True(client.IsConnected);
        Assert.False(client.IsPendingApproval);
        Assert.True(InvokeShouldAutoReconnect(client));
        Assert.False(GetPrivateField<bool>(client, "_pairingBlocked"));
        Assert.False(GetPrivateField<bool>(client, "_rateLimited"));
        Assert.Contains(
            logger.Logs,
            line => line.Contains("invoke-result-1", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"type":"hello-ok","protocol":2,"auth":{"deviceToken":"must-not-store"}}""")]
    [InlineData("""{"type":"hello-ok","auth":{"deviceToken":"must-not-store"}}""")]
    [InlineData("""{"type":"hello-ok","protocol":null,"auth":{"deviceToken":"must-not-store"}}""")]
    [InlineData("""{"type":"hello-ok","protocol":"4","auth":{"deviceToken":"must-not-store"}}""")]
    [InlineData("""{"type":"hello-ok","protocol":4.5,"auth":{"deviceToken":"must-not-store"}}""")]
    [InlineData("""{"type":"unexpected-success","protocol":4,"auth":{"deviceToken":"must-not-store"}}""")]
    [InlineData("""null""")]
    public void HandleResponse_InvalidConnectSuccess_FailsBeforeNodeHandshakeSideEffects(
        string payloadJson)
    {
        using var dataPath = new TempDirectory("node-invalid-hello-");
        using var client = new WindowsNodeClient(
            "ws://localhost:18789",
            "test-token",
            dataPath.Path);
        var statuses = new List<ConnectionStatus>();
        var failures = new List<GatewayErrorKind>();
        var handshakeCount = 0;
        var tokenCount = 0;
        var pairingCount = 0;
        var gatewaySelfCount = 0;
        client.StatusChanged += (_, status) => statuses.Add(status);
        client.ConnectionFailure += (_, kind) => failures.Add(kind);
        client.HandshakeSucceeded += (_, _) => handshakeCount++;
        client.DeviceTokenReceived += (_, _) => tokenCount++;
        client.PairingStatusChanged += (_, _) => pairingCount++;
        client.GatewaySelfUpdated += (_, _) => gatewaySelfCount++;
        using var document = JsonDocument.Parse(
            $$"""
            {
              "type": "res",
              "ok": true,
              "payload": {{payloadJson}}
            }
            """);

        HandleCorrelatedHelloOk(client, document.RootElement);

        Assert.Equal([GatewayErrorKind.ProtocolMismatch], failures);
        Assert.Contains(ConnectionStatus.Error, statuses);
        Assert.DoesNotContain(ConnectionStatus.Connected, statuses);
        Assert.Equal(0, handshakeCount);
        Assert.Equal(0, tokenCount);
        Assert.Equal(0, pairingCount);
        Assert.Equal(0, gatewaySelfCount);
        Assert.Null(GetDeviceIdentity(client).NodeDeviceToken);
        Assert.False(client.IsConnected);
        Assert.False(InvokeShouldAutoReconnect(client));
    }

    [Theory]
    [InlineData("""{"type":"hello-ok","protocol":5}""")]
    [InlineData("""{"type":"hello-ok"}""")]
    public void HandleResponse_UncorrelatedHelloOk_DoesNotLatchProtocolMismatch(
        string payloadJson)
    {
        using var dataPath = new TempDirectory("node-uncorrelated-hello-");
        using var client = new WindowsNodeClient(
            "ws://localhost:18789",
            "test-token",
            dataPath.Path);
        var failures = new List<GatewayErrorKind>();
        var statuses = new List<ConnectionStatus>();
        client.ConnectionFailure += (_, kind) => failures.Add(kind);
        client.StatusChanged += (_, status) => statuses.Add(status);
        using var stale = JsonDocument.Parse(
            $$"""
            {
              "type": "res",
              "id": "stale-connect",
              "ok": true,
              "payload": {{payloadJson}}
            }
            """);

        client.HandleResponse(stale.RootElement);

        Assert.Empty(failures);
        Assert.Empty(statuses);
        Assert.False(client.IsConnected);
        Assert.True(InvokeShouldAutoReconnect(client));
    }

    [Theory]
    [InlineData("""{"message":"connect rejected","code":"PROTOCOL_MISMATCH"}""")]
    [InlineData("""{"message":"protocol mismatch: gateway requires version 5"}""")]
    public void HandleResponse_ProtocolMismatch_IsClassifiedAndStopsAutomaticReconnect(
        string errorJson)
    {
        using var dataPath = new TempDirectory("node-protocol-mismatch-");
        using var client = new WindowsNodeClient(
            "ws://localhost:18789",
            "test-token",
            dataPath.Path);
        var statuses = new List<ConnectionStatus>();
        var failures = new List<GatewayErrorKind>();
        client.StatusChanged += (_, status) => statuses.Add(status);
        client.ConnectionFailure += (_, kind) => failures.Add(kind);
        using var document = JsonDocument.Parse(
            $$"""
            {
              "type": "res",
              "ok": false,
              "error": {{errorJson}}
            }
            """);

        HandleCorrelatedConnectError(client, document.RootElement);

        Assert.Equal([GatewayErrorKind.ProtocolMismatch], failures);
        Assert.Contains(ConnectionStatus.Error, statuses);
        Assert.False(InvokeShouldAutoReconnect(client));
        Assert.False(client.UseV2Signature);
    }

    [Fact]
    public void HandleResponse_StructuredProtocolMismatch_PublishesGatewayExpectation()
    {
        using var dataPath = new TempDirectory("node-protocol-details-");
        using var client = new WindowsNodeClient(
            "ws://localhost:18789",
            "test-token",
            dataPath.Path);
        GatewayProtocolCompatibility? compatibility = null;
        client.ProtocolCompatibilityChanged += (_, value) => compatibility = value;
        using var document = JsonDocument.Parse(
            """
            {
              "type": "res",
              "ok": false,
              "error": {
                "code": "INVALID_REQUEST",
                "message": "protocol mismatch",
                "details": {
                  "code": "PROTOCOL_MISMATCH",
                  "clientMinProtocol": 3,
                  "clientMaxProtocol": 4,
                  "expectedProtocol": 2,
                  "minimumProbeProtocol": 2
                }
              }
            }
            """);

        HandleCorrelatedConnectError(client, document.RootElement);

        Assert.NotNull(compatibility);
        Assert.Equal(GatewayProtocolCompatibilityState.GatewayTooOld, compatibility.State);
        Assert.Equal(2, compatibility.GatewayExpectedProtocol);
        Assert.Equal(2, compatibility.GatewayMinimumProtocol);
        Assert.False(compatibility.Retryable);
    }

    [Fact]
    public async Task ProtocolMismatch_BlocksSubsequentNodeCommandDispatch()
    {
        using var dataPath = new TempDirectory("node-protocol-command-block-");
        using var client = new CapturingWindowsNodeClient(
            "ws://localhost:18789",
            "test-token",
            dataPath.Path);
        var capability = new MockCapability("mock", "mock.ping");
        client.RegisterCapability(capability);
        SetPendingConnectRequestId(client, "test-connect-request");

        await InvokeProcessMessageAsync(
            client,
            """
            {
              "type": "res",
              "id": "test-connect-request",
              "ok": true,
              "payload": {
                "type": "hello-ok",
                "protocol": 2
              }
            }
            """);
        await InvokeProcessMessageAsync(
            client,
            """
            {
              "type": "req",
              "id": "req-after-mismatch",
              "method": "node.invoke",
              "params": {
                "requestId": "invoke-after-mismatch",
                "command": "mock.ping",
                "args": {}
              }
            }
            """,
            authenticated: false);
        await Task.Delay(50);

        Assert.Equal(0, capability.ExecuteCount);
        Assert.Empty(client.SentMessages);
        Assert.False(client.IsConnected);
        Assert.False(InvokeShouldAutoReconnect(client));
    }

    [Fact]
    public async Task RetryableHandshakeDenial_ReconnectLoopOpensFreshSocketWithoutCredential()
    {
        using var server = new LoopbackWebSocketServer();
        using var dataPath = new TempDirectory("node-retryable-handshake-");
        using var client = new WindowsNodeClient(server.WebSocketUrl, "test-token", dataPath.Path);
        var authorizations = 0;
        client.HandshakeAuthorizationAsync = _ =>
        {
            Interlocked.Increment(ref authorizations);
            return Task.FromResult(new ReconnectAuthorizationResult(
                false, GatewayErrorKind.Network, "Gateway is restarting", Retryable: true));
        };
        var failures = new List<GatewayErrorKind>();
        client.ConnectionFailure += (_, kind) => { lock (failures) failures.Add(kind); };

        await server.StartAsync();
        await client.ConnectAsync();
        await server.WaitForAcceptedCountAsync(1, StepTimeout);
        await server.SendTextAsync(
            """
            {"type":"event","event":"connect.challenge","payload":{"nonce":"node-restarting","ts":1785824000000}}
            """);

        // The handshake abort is recovered by the client's own reconnect loop, not by a terminal failure.
        await AssertServerObservedDisconnectAsync(server);
        await server.WaitForAcceptedCountAsync(2, StepTimeout);
        Assert.Equal(1, Volatile.Read(ref authorizations));
        lock (failures) Assert.Empty(failures);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task ProtocolMismatch_AbortsCurrentTransportAndBlocksCommandDispatch()
    {
        using var server = new LoopbackWebSocketServer();
        using var dataPath = new TempDirectory("node-protocol-transport-abort-");
        using var client = new WindowsNodeClient(
            server.WebSocketUrl,
            "test-token",
            dataPath.Path);
        var capability = new MockCapability("mock", "mock.ping");
        client.RegisterCapability(capability);
        var mismatchObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionFailure += (_, kind) =>
        {
            if (kind == GatewayErrorKind.ProtocolMismatch)
                mismatchObserved.TrySetResult();
        };

        await server.StartAsync();
        await client.ConnectAsync();
        await server.WaitForAcceptedCountAsync(1, TimeSpan.FromSeconds(2));
        await server.SendTextAsync(
            """
            {
              "type": "event",
              "event": "connect.challenge",
              "payload": {
                "nonce": "protocol-abort",
                "ts": 1785824000000
              }
            }
            """);
        var connectMessage = await server.ReceiveTextAsync()
            .WaitAsync(TimeSpan.FromSeconds(2));
        using var connect = JsonDocument.Parse(connectMessage);
        var requestId = connect.RootElement.GetProperty("id").GetString();
        Assert.False(string.IsNullOrWhiteSpace(requestId));
        Assert.Equal(
            GatewayProtocolContract.MinimumSupportedVersion,
            connect.RootElement.GetProperty("params").GetProperty("minProtocol").GetInt32());
        Assert.Equal(
            GatewayProtocolContract.MaximumSupportedVersion,
            connect.RootElement.GetProperty("params").GetProperty("maxProtocol").GetInt32());

        await server.SendTextAsync(
            JsonSerializer.Serialize(new
            {
                type = "res",
                id = requestId,
                ok = true,
                payload = new
                {
                    type = "hello-ok",
                    protocol = 2
                }
            }));
        await mismatchObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await AssertServerObservedDisconnectAsync(server);
        await InvokeProcessMessageAsync(
            client,
            BuildNodeInvokeRequest("invoke-after-transport-abort", "mock.ping"),
            authenticated: false);

        Assert.False(client.IsConnected);
        Assert.False(InvokeShouldAutoReconnect(client));
        Assert.Equal(0, capability.ExecuteCount);
    }

    /// <summary>
    /// When the gateway returns ok: false, ConnectionStatus.Error is raised.
    /// </summary>
    [Fact]
    public void HandleResponse_FailedRegistration_RaisesConnectionError()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var statusChanges = new List<ConnectionStatus>();
            client.StatusChanged += (_, s) => statusChanges.Add(s);

            var json = """
                {
                    "type": "res",
                    "ok": false,
                    "error": {
                        "message": "Invalid token",
                        "code": "auth_failed"
                    },
                    "payload": {}
                }
                """;
            var root = JsonDocument.Parse(json).RootElement;
            HandleCorrelatedConnectError(client, root);

            Assert.Contains(ConnectionStatus.Error, statusChanges);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void HandleResponse_NotPairedError_EmitsPendingPairingRequest()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var pairingEvents = new List<PairingStatusEventArgs>();
            var statusChanges = new List<ConnectionStatus>();
            client.PairingStatusChanged += (_, e) => pairingEvents.Add(e);
            client.StatusChanged += (_, s) => statusChanges.Add(s);

            var json = """
                {
                    "type": "res",
                    "ok": false,
                    "error": {
                        "message": "Device approval required",
                        "code": "NOT_PAIRED",
                        "details": {
                            "reason": "first-connect",
                            "requestId": "req-123"
                        }
                    }
                }
                """;
            var root = JsonDocument.Parse(json).RootElement;
            HandleCorrelatedConnectError(client, root);

            Assert.Single(pairingEvents);
            Assert.Equal(PairingStatus.Pending, pairingEvents[0].Status);
            Assert.Contains("req-123", pairingEvents[0].Message);
            Assert.Equal("req-123", pairingEvents[0].RequestId);
            Assert.Equal(PairingApprovalKind.DevicePair, pairingEvents[0].ApprovalKind);
            Assert.DoesNotContain(ConnectionStatus.Error, statusChanges);
            Assert.True(client.IsPendingApproval);
            Assert.False(client.IsPaired);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void HandleResponse_NotPairedError_MergesFieldsAcrossDetailObjects()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            var pairingEvents = new List<PairingStatusEventArgs>();
            client.PairingStatusChanged += (_, e) => pairingEvents.Add(e);
            using var document = JsonDocument.Parse("""
                {
                    "type": "res",
                    "ok": false,
                    "error": {
                        "message": "Device approval required",
                        "code": "NOT_PAIRED",
                        "details": {
                            "reason": "first-connect"
                        },
                        "data": {
                            "details": {
                                "requestId": "nested-123"
                            }
                        }
                    }
                }
                """);

            HandleCorrelatedConnectError(client, document.RootElement);

            Assert.Single(pairingEvents);
            Assert.Equal("nested-123", pairingEvents[0].RequestId);
            Assert.Contains("nested-123", pairingEvents[0].Message);
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void HandleResponse_NotPairedError_WithUnsafeRequestId_DoesNotSurfaceRequestId()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var pairingEvents = new List<PairingStatusEventArgs>();
            client.PairingStatusChanged += (_, e) => pairingEvents.Add(e);

            var json = """
                {
                    "type": "res",
                    "ok": false,
                    "error": {
                        "message": "Device approval required",
                        "code": "NOT_PAIRED",
                        "details": {
                            "reason": "role-upgrade",
                            "requestId": "req-1 && bad"
                        }
                    }
                }
                """;
            var root = JsonDocument.Parse(json).RootElement;
            HandleCorrelatedConnectError(client, root);

            Assert.Single(pairingEvents);
            Assert.Equal(PairingApprovalKind.DevicePair, pairingEvents[0].ApprovalKind);
            Assert.Null(pairingEvents[0].RequestId);
            Assert.DoesNotContain("req-1 && bad", pairingEvents[0].Message);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void HandleResponse_NotPairedError_WhenAlreadyPending_DoesNotFireDuplicateEvent()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var isPendingField = typeof(WindowsNodeClient).GetField(
                "_isPendingApproval",
                BindingFlags.NonPublic | BindingFlags.Instance);
            isPendingField!.SetValue(client, true);

            var pairingEvents = new List<PairingStatusEventArgs>();
            client.PairingStatusChanged += (_, e) => pairingEvents.Add(e);

            var root = JsonDocument.Parse("""
                {
                    "type": "res",
                    "ok": false,
                    "error": {
                        "message": "Device approval required",
                        "code": "NOT_PAIRED"
                    }
                }
                """).RootElement;

            HandleCorrelatedConnectError(client, root);

            Assert.Empty(pairingEvents);
            Assert.True(client.IsPendingApproval);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    /// <summary>
    /// HandleResponse with a payload that has no "type" key should not throw.
    /// </summary>
    [Fact]
    public void HandleResponse_MissingPayload_DoesNotThrow()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            // A response with no "payload" property at all
            var json = """{"type":"res","ok":true}""";
            var root = JsonDocument.Parse(json).RootElement;

            var handleResponseMethod = typeof(WindowsNodeClient).GetMethod(
                "HandleResponse",
                BindingFlags.NonPublic | BindingFlags.Instance);

            var ex = Record.Exception(() => handleResponseMethod!.Invoke(client, [root]));
            Assert.Null(ex);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task HandleEvent_NodePairRequestedForCurrentDevice_EmitsPending()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var pairingEvents = new List<PairingStatusEventArgs>();
            client.PairingStatusChanged += (_, e) => pairingEvents.Add(e);

            await InvokeHandleEventAsync(client, $$"""
                {
                    "type": "event",
                    "event": "node.pair.requested",
                    "payload": {
                        "deviceId": "{{client.FullDeviceId}}",
                        "requestId": "node-pair-req"
                    }
                }
                """);

            Assert.Single(pairingEvents);
            Assert.Equal(PairingStatus.Pending, pairingEvents[0].Status);
            Assert.Equal("node-pair-req", pairingEvents[0].RequestId);
            Assert.Equal(PairingApprovalKind.NodePair, pairingEvents[0].ApprovalKind);
            Assert.True(client.IsPendingApproval);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task HandleEvent_NodePairRequestedForDifferentDevice_IsIgnored()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var pairingEvents = new List<PairingStatusEventArgs>();
            client.PairingStatusChanged += (_, e) => pairingEvents.Add(e);

            await InvokeHandleEventAsync(client, """
                {
                    "type": "event",
                    "event": "node.pair.requested",
                    "payload": {
                        "deviceId": "some-other-device"
                    }
                }
                """);

            Assert.Empty(pairingEvents);
            Assert.False(client.IsPendingApproval);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task HandleEvent_NodePairRequestedWithoutRequestId_EmitsPendingDiscoveryCommand()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var pairingEvents = new List<PairingStatusEventArgs>();
            client.PairingStatusChanged += (_, e) => pairingEvents.Add(e);

            await InvokeHandleEventAsync(client, $$"""
                {
                    "type": "event",
                    "event": "node.pair.requested",
                    "payload": {
                        "deviceId": "{{client.FullDeviceId}}"
                    }
                }
                """);

            Assert.Single(pairingEvents);
            Assert.Equal(PairingStatus.Pending, pairingEvents[0].Status);
            Assert.Equal(PairingApprovalKind.NodePair, pairingEvents[0].ApprovalKind);
            Assert.Null(pairingEvents[0].RequestId);
            Assert.Contains("openclaw nodes pending", pairingEvents[0].Message);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task HandleEvent_NodePairRequestedWithUnsafeRequestId_DoesNotEmbedItInApprovalCommand()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var pairingEvents = new List<PairingStatusEventArgs>();
            client.PairingStatusChanged += (_, e) => pairingEvents.Add(e);

            await InvokeHandleEventAsync(client, $$"""
                {
                    "type": "event",
                    "event": "node.pair.requested",
                    "payload": {
                        "deviceId": "{{client.FullDeviceId}}",
                        "requestId": "req-1; rm -rf /"
                    }
                }
                """);

            Assert.Single(pairingEvents);
            Assert.Equal(PairingApprovalKind.NodePair, pairingEvents[0].ApprovalKind);
            Assert.Null(pairingEvents[0].RequestId);
            Assert.Contains("openclaw nodes pending", pairingEvents[0].Message);
            Assert.DoesNotContain("rm -rf", pairingEvents[0].Message);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task HandleEvent_NodePairResolvedApproved_ForCurrentDevice_EmitsPaired()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var pairingEvents = new List<PairingStatusEventArgs>();
            client.PairingStatusChanged += (_, e) => pairingEvents.Add(e);

            await InvokeHandleEventAsync(client, $$"""
                {
                    "type": "event",
                    "event": "node.pair.resolved",
                    "payload": {
                        "deviceId": "{{client.FullDeviceId}}",
                        "decision": "approved"
                    }
                }
                """);

            Assert.Single(pairingEvents);
            Assert.Equal(PairingStatus.Paired, pairingEvents[0].Status);
            Assert.Contains("reconnecting", pairingEvents[0].Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(client.IsPaired);
            Assert.False(client.IsPendingApproval);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task HandleEvent_NodePairResolvedRejected_ForCurrentDevice_EmitsRejected()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var pairingEvents = new List<PairingStatusEventArgs>();
            client.PairingStatusChanged += (_, e) => pairingEvents.Add(e);

            await InvokeHandleEventAsync(client, $$"""
                {
                    "type": "event",
                    "event": "device.pair.resolved",
                    "payload": {
                        "deviceId": "{{client.FullDeviceId}}",
                        "decision": "rejected"
                    }
                }
                """);

            Assert.Single(pairingEvents);
            Assert.Equal(PairingStatus.Rejected, pairingEvents[0].Status);
            Assert.False(client.IsPendingApproval);
            Assert.False(client.IsPaired);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task HandleEvent_NodePairResolvedForDifferentDevice_IsIgnored()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var pairingEvents = new List<PairingStatusEventArgs>();
            client.PairingStatusChanged += (_, e) => pairingEvents.Add(e);

            await InvokeHandleEventAsync(client, """
                {
                    "type": "event",
                    "event": "device.pair.resolved",
                    "payload": {
                        "deviceId": "some-other-device",
                        "decision": "approved"
                    }
                }
                """);

            Assert.Empty(pairingEvents);
            Assert.False(client.IsPendingApproval);
            Assert.False(client.IsPaired);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task HandleResponse_HelloOkWithoutDeviceToken_AfterApprovalReconnect_DoesNotRevertToPending()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var pairingEvents = new List<PairingStatusEventArgs>();
            client.PairingStatusChanged += (_, e) => pairingEvents.Add(e);

            await InvokeHandleEventAsync(client, $$"""
                {
                    "type": "event",
                    "event": "node.pair.resolved",
                    "payload": {
                        "deviceId": "{{client.FullDeviceId}}",
                        "decision": "approved"
                    }
                }
                """);

            var onDisconnectedMethod = typeof(WindowsNodeClient).GetMethod(
                "OnDisconnected",
                BindingFlags.NonPublic | BindingFlags.Instance);
            onDisconnectedMethod!.Invoke(client, null);

            var helloOk = JsonDocument.Parse("""
                {
                    "type": "res",
                    "ok": true,
                    "payload": {
                        "type": "hello-ok",
                        "protocol": 4,
                        "nodeId": "test-node-id"
                    }
                }
                """).RootElement;

            HandleCorrelatedHelloOk(client, helloOk);

            Assert.Single(pairingEvents);
            Assert.Equal(PairingStatus.Paired, pairingEvents[0].Status);
            Assert.True(client.IsPaired);
            Assert.False(client.IsPendingApproval);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EventOnlyPairedState_IsClearedByTransportLoss(bool listenError)
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var server = new LoopbackWebSocketServer();
            await server.StartAsync();
            using var client = new ResetProbeWindowsNodeClient(server.WebSocketUrl, "test-token", dataPath);

            await InvokeHandleEventAsync(client, $$"""
                {
                    "type": "event",
                    "event": "node.pair.resolved",
                    "payload": {
                        "deviceId": "{{client.FullDeviceId}}",
                        "decision": "approved"
                    }
                }
                """);

            Assert.True(client.IsPaired);

            var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.StatusChanged += (_, status) =>
            {
                if (status == (listenError ? ConnectionStatus.Error : ConnectionStatus.Disconnected))
                    lost.TrySetResult();
            };
            await client.ConnectAsync();
            await server.WaitForAcceptedCountAsync(1, TimeSpan.FromSeconds(5));
            Assert.True(client.IsPaired);

            if (listenError)
                await server.SendTextAsync("trigger processing failure");
            else
                await server.CloseSocketAsync(0);
            await lost.Task.WaitAsync(StepTimeout);

            Assert.False(client.IsPendingApproval);
            Assert.False(client.IsPaired);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void ShortDeviceId_LongId_TruncatesTo16Chars()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            // DeviceId is a 64-char hex SHA-256 hash, always longer than 16.
            // ShortDeviceId is defined as the first 16 characters.
            var shortId = client.ShortDeviceId;
            Assert.True(shortId.Length <= 16,
                $"ShortDeviceId '{shortId}' should be at most 16 chars");
            if (client.FullDeviceId.Length > 16)
            {
                Assert.Equal(16, shortId.Length);
                Assert.True(client.FullDeviceId.StartsWith(shortId),
                    "ShortDeviceId should be a prefix of FullDeviceId");
            }
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void IsPaired_ReturnsFalse_WhenNoStoredToken()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            Assert.False(client.IsPaired);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void IsPaired_ReturnsTrue_AfterDeviceTokenStored()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var identityField = typeof(WindowsNodeClient).GetField(
                "_deviceIdentity",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var identity = identityField!.GetValue(client)!;
            var storeMethod = identity.GetType().GetMethod("StoreDeviceTokenForRole");
            storeMethod!.Invoke(identity, ["node", "my-device-token", null]);

            Assert.True(client.IsPaired);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void BuildNodeConnectMessage_UsesBootstrapToken_WhenNoStoredDeviceToken()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient(
                "ws://localhost:18789",
                "",
                dataPath,
                bootstrapToken: "bootstrap-token-123");

            var json = InvokeBuildNodeConnectMessage(client);
            using var doc = JsonDocument.Parse(json);
            var auth = doc.RootElement.GetProperty("params").GetProperty("auth");
            var (_, tokenForSignature) = InvokeBuildConnectAuth(client);

            Assert.Equal("bootstrap-token-123", auth.GetProperty("bootstrapToken").GetString());
            Assert.False(auth.TryGetProperty("token", out _));
            Assert.Equal("bootstrap-token-123", tokenForSignature);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void BuildNodeConnectMessage_FreshBootstrapDevice_StartsWithV2Signature()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient(
                "ws://localhost:18789",
                "",
                dataPath,
                bootstrapToken: "bootstrap-token-123");

            Assert.True(client.UseV2Signature);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void BuildNodeConnectMessage_StoredDeviceTokenWithBootstrap_DoesNotForceV2Signature()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            var identity = new DeviceIdentity(dataPath);
            identity.Initialize();
            identity.StoreDeviceTokenForRole("node", "stored-device-token", null);

            using var client = new WindowsNodeClient(
                "ws://localhost:18789",
                "",
                dataPath,
                bootstrapToken: "bootstrap-token-123");

            Assert.False(client.UseV2Signature);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void BuildNodeConnectMessage_UsesStoredDeviceToken_OverBootstrapToken()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient(
                "ws://localhost:18789",
                "",
                dataPath,
                bootstrapToken: "bootstrap-token-123");

            var identityField = typeof(WindowsNodeClient).GetField(
                "_deviceIdentity",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var identity = identityField!.GetValue(client)!;
            var storeMethod = identity.GetType().GetMethod("StoreDeviceTokenForRole");
            storeMethod!.Invoke(identity, ["node", "stored-device-token", null]);

            var json = InvokeBuildNodeConnectMessage(client);
            using var doc = JsonDocument.Parse(json);
            var auth = doc.RootElement.GetProperty("params").GetProperty("auth");
            var (_, tokenForSignature) = InvokeBuildConnectAuth(client);

            Assert.Equal("stored-device-token", auth.GetProperty("deviceToken").GetString());
            Assert.False(auth.TryGetProperty("token", out _));
            Assert.False(auth.TryGetProperty("bootstrapToken", out _));
            Assert.Equal("stored-device-token", tokenForSignature);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void BuildNodeConnectMessage_UsesGatewayToken_WhenNoBootstrapOrDeviceToken()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "gateway-token", dataPath);

            var json = InvokeBuildNodeConnectMessage(client);
            using var doc = JsonDocument.Parse(json);
            var auth = doc.RootElement.GetProperty("params").GetProperty("auth");
            var (_, tokenForSignature) = InvokeBuildConnectAuth(client);

            Assert.Equal("gateway-token", auth.GetProperty("token").GetString());
            Assert.False(auth.TryGetProperty("bootstrapToken", out _));
            Assert.Equal("gateway-token", tokenForSignature);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildNodeConnectMessage_UsesChallengeTimestampInSerializedDeviceAndSignature(bool useV2Signature)
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "gateway-token", dataPath)
            {
                UseV2Signature = useV2Signature
            };
            const long challengeTimestampMs = 1_716_480_000_000;
            const string nonce = "gateway-challenge";

            var json = InvokeBuildNodeConnectMessage(client, challengeTimestampMs, nonce);
            using var document = JsonDocument.Parse(json);
            var device = document.RootElement.GetProperty("params").GetProperty("device");
            var identity = GetDeviceIdentity(client);
            var expectedSignature = useV2Signature
                ? identity.SignConnectPayloadV2(
                    nonce, challengeTimestampMs, "node-host", "node", "node",
                    Array.Empty<string>(), "gateway-token")
                : identity.SignConnectPayloadV3(
                    nonce, challengeTimestampMs, "node-host", "node", "node",
                    Array.Empty<string>(), "gateway-token", "windows", "windows");

            Assert.Equal(challengeTimestampMs, device.GetProperty("signedAt").GetInt64());
            Assert.Equal(nonce, device.GetProperty("nonce").GetString());
            Assert.Equal(expectedSignature, device.GetProperty("signature").GetString());
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task HandleConnectChallenge_130SecondHostSkew_PassesCredentialFreeFakeGatewayValidation()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new CapturingWindowsNodeClient(
                "ws://localhost:18789",
                "fake-gateway-token",
                dataPath);
            const string nonce = "skewed-gateway-challenge";
            var gatewayTimestampMs = DateTimeOffset.UtcNow.AddSeconds(-130).ToUnixTimeMilliseconds();

            await InvokeHandleEventAsync(
                client,
                $$"""
                  {
                    "type": "event",
                    "event": "connect.challenge",
                    "payload": {
                      "nonce": "{{nonce}}",
                      "ts": {{gatewayTimestampMs}}
                    }
                  }
                  """);

            Assert.True(client.SentMessages.TryDequeue(out var connectMessage));
            using var document = JsonDocument.Parse(connectMessage);
            var device = document.RootElement.GetProperty("params").GetProperty("device");
            var signedAt = device.GetProperty("signedAt").GetInt64();
            var identity = GetDeviceIdentity(client);
            var expectedSignature = identity.SignConnectPayloadV3(
                nonce, gatewayTimestampMs, "node-host", "node", "node",
                Array.Empty<string>(), "fake-gateway-token", "windows", "windows");

            Assert.True(Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - gatewayTimestampMs) >= 120_000);
            Assert.InRange(Math.Abs(signedAt - gatewayTimestampMs), 0, 30_000);
            Assert.Equal(expectedSignature, device.GetProperty("signature").GetString());
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task HandleConnectChallenge_RetryableHandshakeDenialLeavesRecoveryToReconnectLoop()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new CapturingWindowsNodeClient(
                "ws://localhost:18789",
                "synthetic-node-credential",
                dataPath);
            client.HandshakeAuthorizationAsync = _ => Task.FromResult(new ReconnectAuthorizationResult(
                false, GatewayErrorKind.Network, "Gateway is restarting", Retryable: true));
            GatewayErrorKind? failureKind = null;
            ConnectionStatus? lastStatus = null;
            client.ConnectionFailure += (_, kind) => failureKind = kind;
            client.StatusChanged += (_, status) => lastStatus = status;

            await InvokeHandleEventAsync(
                client,
                """
                {
                  "type": "event",
                  "event": "connect.challenge",
                  "payload": {
                    "nonce": "node-gateway-restarting",
                    "ts": 1785824000000
                  }
                }

                """);

            Assert.Empty(client.SentMessages);
            Assert.Null(failureKind);
            Assert.Equal(ConnectionStatus.Error, lastStatus);
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task HandleConnectChallenge_HandshakeAuthorizationDeniesBeforeCredentialFrame()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new CapturingWindowsNodeClient(
                "ws://localhost:18789",
                "synthetic-node-credential",
                dataPath);
            var authorizationCalls = 0;
            GatewayErrorKind? failureKind = null;
            ConnectionStatus? lastStatus = null;
            client.HandshakeAuthorizationAsync = _ =>
            {
                authorizationCalls++;
                return Task.FromResult(authorizationCalls == 1
                    ? new ReconnectAuthorizationResult(
                        false,
                        GatewayErrorKind.LocalPortConflict,
                        "node listener ownership lost; credentials were not sent")
                    : ReconnectAuthorizationResult.AllowedResult);
            };
            client.ConnectionFailure += (_, kind) => failureKind = kind;
            client.StatusChanged += (_, status) => lastStatus = status;

            await InvokeHandleEventAsync(
                client,
                """
                {
                  "type": "event",
                  "event": "connect.challenge",
                  "payload": {
                    "nonce": "node-listener-replacement",
                    "ts": 1785824000000
                  }
                }

                """);

            Assert.Equal(1, authorizationCalls);
            Assert.Empty(client.SentMessages);
            Assert.Equal(GatewayErrorKind.LocalPortConflict, failureKind);
            Assert.Equal(ConnectionStatus.Error, lastStatus);

            await InvokeHandleEventAsync(
                client,
                """
                {
                  "type": "event",
                  "event": "connect.challenge",
                  "payload": {
                    "nonce": "node-listener-replacement-retry",
                    "ts": 1785824001000
                  }
                }
                """);

            Assert.Equal(1, authorizationCalls);
            Assert.Empty(client.SentMessages);
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task HandleConnectChallenge_DuplicateWhileActive_IsSuppressed()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new CapturingWindowsNodeClient(
                "ws://localhost:18789",
                "gateway-token",
                dataPath);
            var authorizationCalls = 0;
            var authorizationStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseAuthorization = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            client.HandshakeAuthorizationAsync = async _ =>
            {
                Interlocked.Increment(ref authorizationCalls);
                authorizationStarted.TrySetResult();
                await releaseAuthorization.Task;
                return ReconnectAuthorizationResult.AllowedResult;
            };
            const string challenge = """
                {
                  "type": "event",
                  "event": "connect.challenge",
                  "payload": {
                    "nonce": "duplicate-node",
                    "ts": 1785824000000
                  }
                }
                """;

            var first = InvokeHandleEventAsync(client, challenge);
            await authorizationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await InvokeHandleEventAsync(client, challenge);
            releaseAuthorization.TrySetResult();
            await first;

            Assert.Equal(1, authorizationCalls);
            Assert.Single(client.SentMessages);
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task HandleConnectChallenge_MalformedFrameDoesNotConsumeSocketGate()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new CapturingWindowsNodeClient(
                "ws://localhost:18789",
                "fake-gateway-token",
                dataPath);
            var authorizationCalls = 0;
            client.HandshakeAuthorizationAsync = _ =>
            {
                authorizationCalls++;
                return Task.FromResult(ReconnectAuthorizationResult.AllowedResult);
            };

            await InvokeHandleEventAsync(
                client,
                """
                {
                  "type": "event",
                  "event": "connect.challenge",
                  "payload": { "nonce": 42 }
                }
                """);
            await InvokeHandleEventAsync(
                client,
                """
                {
                  "type": "event",
                  "event": "connect.challenge",
                  "payload": {
                    "nonce": "valid-after-malformed",
                    "ts": 1785824000000
                  }
                }
                """);

            Assert.Equal(1, authorizationCalls);
            Assert.Single(client.SentMessages);
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task HandleConnectChallenge_AuthorizationExceptionBlocksSocketGeneration()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new CapturingWindowsNodeClient(
                "ws://localhost:18789",
                "fake-gateway-token",
                dataPath);
            var authorizationCalls = 0;
            GatewayErrorKind? failureKind = null;
            ConnectionStatus? lastStatus = null;
            client.HandshakeAuthorizationAsync = _ =>
            {
                authorizationCalls++;
                throw new IOException("listener verification failed");
            };
            client.ConnectionFailure += (_, kind) => failureKind = kind;
            client.StatusChanged += (_, status) => lastStatus = status;
            const string challenge = """
                {
                  "type": "event",
                  "event": "connect.challenge",
                  "payload": {
                    "nonce": "authorization-error",
                    "ts": 1785824000000
                  }
                }
                """;

            await InvokeHandleEventAsync(client, challenge);
            await InvokeHandleEventAsync(client, challenge);

            Assert.Equal(1, authorizationCalls);
            Assert.Equal(GatewayErrorKind.Network, failureKind);
            Assert.Equal(ConnectionStatus.Error, lastStatus);
            Assert.Empty(client.SentMessages);
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task HandleConnectChallenge_SendExceptionBlocksSocketGeneration()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new ThrowingWindowsNodeClient(
                "ws://localhost:18789",
                "fake-gateway-token",
                dataPath);
            GatewayErrorKind? failureKind = null;
            ConnectionStatus? lastStatus = null;
            client.ConnectionFailure += (_, kind) => failureKind = kind;
            client.StatusChanged += (_, status) => lastStatus = status;
            const string challenge = """
                {
                  "type": "event",
                  "event": "connect.challenge",
                  "payload": {
                    "nonce": "send-error",
                    "ts": 1785824000000
                  }
                }
                """;

            await InvokeHandleEventAsync(client, challenge);
            await InvokeHandleEventAsync(client, challenge);

            Assert.Equal(GatewayErrorKind.Network, failureKind);
            Assert.Equal(ConnectionStatus.Error, lastStatus);
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task HandleConnectChallenge_StaleDenialCannotAffectReplacementGeneration()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new CapturingWindowsNodeClient(
                "ws://localhost:18789",
                "gateway-token",
                dataPath);
            var authorizationStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseAuthorization = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var failures = new List<GatewayErrorKind>();
            var statuses = new List<ConnectionStatus>();
            client.ConnectionFailure += (_, kind) => failures.Add(kind);
            client.StatusChanged += (_, status) => statuses.Add(status);
            client.HandshakeAuthorizationAsync = async _ =>
            {
                authorizationStarted.TrySetResult();
                await releaseAuthorization.Task;
                return new ReconnectAuthorizationResult(
                    false,
                    GatewayErrorKind.LocalPortConflict,
                    "stale owner");
            };

            var challenge = InvokeHandleEventAsync(
                client,
                """
                {
                  "type": "event",
                  "event": "connect.challenge",
                  "payload": {
                    "nonce": "old-generation",
                    "ts": 1785824000000
                  }
                }
                """);
            await authorizationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var generationField = typeof(WebSocketClientBase).GetField(
                "_connectionGeneration",
                BindingFlags.NonPublic | BindingFlags.Instance);
            generationField!.SetValue(client, 1L);
            releaseAuthorization.TrySetResult();
            await challenge;

            Assert.Empty(failures);
            Assert.DoesNotContain(ConnectionStatus.Error, statuses);
            Assert.Empty(client.SentMessages);
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Theory]
    [InlineData("event")]
    [InlineData("req")]
    public async Task PreAuthenticationNodeInvoke_DoesNotExecuteCapability(string messageType)
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new CapturingWindowsNodeClient(
                "ws://localhost:18789",
                "synthetic-node-credential",
                dataPath);
            var capability = new MockCapability("system", "system.run");
            client.RegisterCapability(capability);
            var json = messageType == "event"
                ? """
                  {
                    "type": "event",
                    "event": "node.invoke.request",
                    "payload": {
                      "requestId": "preauth-event",
                      "command": "system.run",
                      "args": {}
                    }
                  }
                  """
                : """
                  {
                    "type": "req",
                    "id": "preauth-request",
                    "method": "node.invoke",
                    "params": {
                      "command": "system.run",
                      "args": {}
                    }
                  }
                  """;

            await InvokeProcessMessageAsync(client, json, authenticated: false);
            await Task.Delay(50);

            Assert.Equal(0, capability.ExecuteCount);
            Assert.Empty(client.SentMessages);
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void UncorrelatedHelloOk_DoesNotConnectOrPersistDeviceToken()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient(
                "ws://localhost:18789",
                "synthetic-node-credential",
                dataPath);
            using var document = JsonDocument.Parse(
                """
                {
                  "type": "res",
                  "id": "attacker-controlled",
                  "ok": true,
                  "payload": {
                    "type": "hello-ok",
                    "nodeId": "attacker-node",
                    "auth": {
                      "deviceToken": "attacker-supplied-token"
                    }
                  }
                }
                """);

            client.HandleResponse(document.RootElement);

            Assert.False(client.IsConnected);
            Assert.Null(
                DeviceIdentity.TryReadStoredDeviceTokenForRole(dataPath, "node"));
        }
        finally
        {
            Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void BuildNodeConnectMessage_IncludesCanonicalWindowsDeviceFamily()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "gateway-token", dataPath);

            var json = InvokeBuildNodeConnectMessage(client);
            using var doc = JsonDocument.Parse(json);
            var clientPayload = doc.RootElement.GetProperty("params").GetProperty("client");

            Assert.Equal("windows", clientPayload.GetProperty("platform").GetString());
            Assert.Equal("Windows", clientPayload.GetProperty("deviceFamily").GetString());
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void RegisterCapability_AddsToCapabilitiesListAndRegistration()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            Assert.Empty(client.Capabilities);

            var cap = new SystemCapability(NullLogger.Instance);
            client.RegisterCapability(cap);

            Assert.Single(client.Capabilities);
            Assert.Same(cap, client.Capabilities[0]);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void RegisterCapability_DeduplicatesCommandsAndCategories()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var cap1 = new SystemCapability(NullLogger.Instance);
            var cap2 = new SystemCapability(NullLogger.Instance); // same category

            client.RegisterCapability(cap1);
            client.RegisterCapability(cap2);

            // Two capability instances
            Assert.Equal(2, client.Capabilities.Count);

            // Registration should deduplicate the "system" category
            var registrationField = typeof(WindowsNodeClient).GetField(
                "_registration",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var reg = (NodeRegistration)registrationField!.GetValue(client)!;
            Assert.Equal(1, reg.Capabilities.Count(c => c == "system"));
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void IsPendingApproval_FalseInitially()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            Assert.False(client.IsPendingApproval);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void FullDeviceId_IsNonEmpty()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            Assert.NotEmpty(client.FullDeviceId);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void SetPermission_UpdatesRegistrationPermissions()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            client.SetPermission("camera.capture", true);
            client.SetPermission("screen.record", false);

            var registrationField = typeof(WindowsNodeClient).GetField(
                "_registration",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var reg = (NodeRegistration)registrationField!.GetValue(client)!;

            Assert.True(reg.Permissions.ContainsKey("camera.capture"));
            Assert.True(reg.Permissions["camera.capture"]);
            Assert.True(reg.Permissions.ContainsKey("screen.record"));
            Assert.False(reg.Permissions["screen.record"]);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void SetPermission_OverwritesPreviousValue()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            client.SetPermission("camera.capture", true);
            client.SetPermission("camera.capture", false);

            var registrationField = typeof(WindowsNodeClient).GetField(
                "_registration",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var reg = (NodeRegistration)registrationField!.GetValue(client)!;

            Assert.False(reg.Permissions["camera.capture"]);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task DisconnectAsync_RaisesDisconnectedStatus()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var statusChanges = new List<ConnectionStatus>();
            client.StatusChanged += (_, s) => statusChanges.Add(s);

            await client.DisconnectAsync();

            Assert.Contains(ConnectionStatus.Disconnected, statusChanges);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task ProcessMessageAsync_InvalidJson_DoesNotThrow()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var processMethod = typeof(WindowsNodeClient).GetMethod(
                "ProcessMessageAsync",
                BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(processMethod);

            var task = (Task)processMethod!.Invoke(client, ["not-valid-json!!"])!;
            var ex = await Record.ExceptionAsync(() => task);
            Assert.Null(ex);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task ProcessMessageAsync_NoTypeField_DoesNotThrow()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var processMethod = typeof(WindowsNodeClient).GetMethod(
                "ProcessMessageAsync",
                BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(processMethod);

            var task = (Task)processMethod!.Invoke(client, ["""{"ok":true}"""])!;
            var ex = await Record.ExceptionAsync(() => task);
            Assert.Null(ex);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task ProcessMessageAsync_UnknownMessageType_DoesNotThrow()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var processMethod = typeof(WindowsNodeClient).GetMethod(
                "ProcessMessageAsync",
                BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(processMethod);

            var task = (Task)processMethod!.Invoke(client, ["""{"type":"unknown_msg_type"}"""])!;
            var ex = await Record.ExceptionAsync(() => task);
            Assert.Null(ex);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void GatewayUrl_ReturnsDisplayUrl()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            Assert.Equal("ws://localhost:18789", client.GatewayUrl);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public void NodeId_IsNullBeforeConnection()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            Assert.Null(client.NodeId);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    private static async Task InvokeHandleEventAsync(WindowsNodeClient client, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var handleEventMethod = typeof(WindowsNodeClient).GetMethod(
            "HandleEventAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(handleEventMethod);

        var task = handleEventMethod!.Invoke(client, [doc.RootElement.Clone()]) as Task;
        Assert.NotNull(task);
        await task!;
    }

    private static void HandleCorrelatedHelloOk(
        WindowsNodeClient client,
        JsonElement response)
    {
        const string requestId = "test-connect-request";
        SetPendingConnectRequestId(client, requestId);

        using var correlated = JsonDocument.Parse(
            JsonSerializer.Serialize(new
            {
                type = "res",
                id = requestId,
                ok = true,
                payload = response.GetProperty("payload"),
            }));
        client.HandleResponse(correlated.RootElement);
    }

    private static void HandleCorrelatedConnectError(
        WindowsNodeClient client,
        JsonElement response)
    {
        const string requestId = "test-connect-request";
        SetPendingConnectRequestId(client, requestId);
        using var original = JsonDocument.Parse(response.GetRawText());
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("id", requestId);
            foreach (var property in original.RootElement.EnumerateObject())
            {
                if (property.NameEquals("id"))
                    continue;
                property.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        using var correlated = JsonDocument.Parse(stream.ToArray());
        client.HandleResponse(correlated.RootElement);
    }

    private static void SetPendingConnectRequestId(
        WindowsNodeClient client,
        string requestId)
    {
        var pendingRequestField = typeof(WindowsNodeClient).GetField(
            "_pendingConnectRequestId",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(pendingRequestField);
        pendingRequestField.SetValue(client, requestId);
        AuthorizeCurrentHandshake(client);
    }

    private static void AuthorizeCurrentHandshake(WindowsNodeClient client)
    {
        var generationProperty = typeof(WebSocketClientBase).GetProperty(
            "CurrentConnectionGeneration",
            BindingFlags.NonPublic | BindingFlags.Instance);
        var generation = (long)generationProperty!.GetValue(client)!;
        var gateField = typeof(WindowsNodeClient).GetField(
            "_handshakeChallengeGate",
            BindingFlags.NonPublic | BindingFlags.Instance);
        var gate = gateField!.GetValue(client)!;
        var gateType = gate.GetType();
        gateType.GetMethod("Reset")!.Invoke(gate, [generation]);
        Assert.True((bool)gateType.GetMethod("TryBegin")!.Invoke(gate, [generation])!);
        Assert.True((bool)gateType.GetMethod("TryAuthorize")!.Invoke(gate, [generation])!);
    }

    private static string InvokeBuildNodeConnectMessage(
        WindowsNodeClient client,
        long? challengeTimestampMs = null,
        string nonce = "nonce-123")
    {
        var method = typeof(WindowsNodeClient).GetMethod(
            "BuildNodeConnectMessage",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);

        return (string)method!.Invoke(client, [nonce, challengeTimestampMs, null])!;
    }

    private static (Dictionary<string, string> Auth, string TokenForSignature) InvokeBuildConnectAuth(
        WindowsNodeClient client)
    {
        var method = typeof(WindowsNodeClient).GetMethod(
            "BuildConnectAuth",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);

        var result = (ValueTuple<Dictionary<string, string>, string>)method!.Invoke(client, [])!;
        return (result.Item1, result.Item2);
    }

    private static DeviceIdentity GetDeviceIdentity(WindowsNodeClient client) =>
        GetPrivateField<DeviceIdentity>(client, "_deviceIdentity");

    private static bool InvokeShouldAutoReconnect(WindowsNodeClient client)
    {
        var method = typeof(WindowsNodeClient).GetMethod(
            "ShouldAutoReconnect",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        return (bool)method!.Invoke(client, [])!;
    }

    private static T GetPrivateField<T>(WindowsNodeClient client, string fieldName)
    {
        var field = typeof(WindowsNodeClient).GetField(
            fieldName,
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        return (T)field!.GetValue(client)!;
    }

    // ─── Command dispatch map tests ────────────────────────────────────────────

    private sealed class MockCapability : INodeCapability
    {
        private readonly string _category;
        private readonly string[] _commands;
        private readonly TaskCompletionSource<bool> _executedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ExecuteCount { get; private set; }
        public string? LastCommand { get; private set; }
        public NodeInvokeRequest? LastRequest { get; private set; }
        public NodeInvokeResponse? Response { get; set; }
        /// <summary>Completes when ExecuteAsync is first called. Use in tests to await fire-and-forget dispatch.</summary>
        public Task ExecutedTask => _executedTcs.Task;

        public MockCapability(string category, params string[] commands)
        {
            _category = category;
            _commands = commands;
        }

        public string Category => _category;
        public IReadOnlyList<string> Commands => _commands;
        public bool CanHandle(string command) => Array.IndexOf(_commands, command) >= 0;

        public Task<NodeInvokeResponse> ExecuteAsync(NodeInvokeRequest request)
        {
            ExecuteCount++;
            LastCommand = request.Command;
            LastRequest = request;
            _executedTcs.TrySetResult(true);
            return Task.FromResult(Response ??
                new NodeInvokeResponse { Id = request.Id, Ok = true, Payload = new { dispatched = true } });
        }
    }

    private sealed class BlockingCapability : INodeCapability
    {
        private readonly string _category;
        private readonly string[] _commands;
        private readonly int _expectedExecutions;
        private readonly TaskCompletionSource<bool> _expectedEnteredTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _allCompletedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _executeCount;
        private int _completedCount;

        public BlockingCapability(string category, string command, int expectedExecutions = 1)
        {
            _category = category;
            _commands = [command];
            _expectedExecutions = expectedExecutions;
        }

        public string Category => _category;
        public IReadOnlyList<string> Commands => _commands;
        public int ExecuteCount => Volatile.Read(ref _executeCount);
        public Task ExpectedEnteredTask => _expectedEnteredTcs.Task;
        public Task AllCompletedTask => _allCompletedTcs.Task;
        public bool CanHandle(string command) => Array.IndexOf(_commands, command) >= 0;

        public Task<NodeInvokeResponse> ExecuteAsync(NodeInvokeRequest request)
            => ExecuteAsync(request, CancellationToken.None);

        public async Task<NodeInvokeResponse> ExecuteAsync(NodeInvokeRequest request, CancellationToken cancellationToken)
        {
            var entered = Interlocked.Increment(ref _executeCount);
            if (entered >= _expectedExecutions)
            {
                _expectedEnteredTcs.TrySetResult(true);
            }

            try
            {
                await _releaseTcs.Task.WaitAsync(cancellationToken);
                return new NodeInvokeResponse { Id = request.Id, Ok = true, Payload = new { dispatched = true } };
            }
            finally
            {
                var completed = Interlocked.Increment(ref _completedCount);
                if (completed >= _expectedExecutions)
                {
                    _allCompletedTcs.TrySetResult(true);
                }
            }
        }

        public void Release() => _releaseTcs.TrySetResult(true);
    }

    private sealed class ArgsReadingCapability : INodeCapability
    {
        private readonly TaskCompletionSource<bool> _enteredTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _readArgsTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> _observedValueTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Category => "mock";
        public IReadOnlyList<string> Commands => ["mock.args"];
        public Task EnteredTask => _enteredTcs.Task;
        public Task<int> ObservedValueTask => _observedValueTcs.Task;
        public bool CanHandle(string command) => command == "mock.args";

        public Task<NodeInvokeResponse> ExecuteAsync(NodeInvokeRequest request)
            => ExecuteAsync(request, CancellationToken.None);

        public async Task<NodeInvokeResponse> ExecuteAsync(NodeInvokeRequest request, CancellationToken cancellationToken)
        {
            _enteredTcs.TrySetResult(true);
            await _readArgsTcs.Task.WaitAsync(cancellationToken);

            try
            {
                var value = request.Args
                    .GetProperty("nested")
                    .GetProperty("value")
                    .GetInt32();
                _observedValueTcs.TrySetResult(value);
                return new NodeInvokeResponse { Id = request.Id, Ok = true, Payload = new { value } };
            }
            catch (Exception ex)
            {
                _observedValueTcs.TrySetException(ex);
                throw;
            }
        }

        public void ReadArgs() => _readArgsTcs.TrySetResult(true);
    }

    [Fact]
    public async Task CommandDispatch_RoutesToRegisteredCapability()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var cap = new MockCapability("mock", "mock.ping", "mock.echo");
            client.RegisterCapability(cap);

            var json = """
                {
                  "type": "req",
                  "id": "req-1",
                  "method": "node.invoke",
                  "params": {
                    "requestId": "inv-1",
                    "command": "mock.ping",
                    "args": {}
                  }
                }
                """;

            await InvokeProcessMessageAsync(client, json);
            // Capability is dispatched fire-and-forget; wait for it to complete
            await cap.ExecutedTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, cap.ExecuteCount);
            Assert.Equal("mock.ping", cap.LastCommand);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_ReqPath_UsesEnvelopeSessionKey()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            var cap = new MockCapability("mock", "mock.ping");
            client.RegisterCapability(cap);

            var json = """
                {
                  "type": "req",
                  "id": "req-session-params",
                  "method": "node.invoke",
                  "params": {
                    "requestId": "inv-session-params",
                    "command": "mock.ping",
                    "sessionKey": "chat-thread-from-params",
                    "args": {}
                  }
                }
                """;

            await InvokeProcessMessageAsync(client, json);
            await cap.ExecutedTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("chat-thread-from-params", cap.LastRequest?.SessionKey);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_ReqPath_DoesNotTrustArgsSessionKey()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            var cap = new MockCapability("mock", "mock.ping");
            client.RegisterCapability(cap);

            var json = """
                {
                  "type": "req",
                  "id": "req-session-args",
                  "method": "node.invoke",
                  "params": {
                    "requestId": "inv-session-args",
                    "command": "mock.ping",
                    "args": {
                      "sessionKey": "chat-thread-from-args"
                    }
                  }
                }
                """;

            await InvokeProcessMessageAsync(client, json);
            await cap.ExecutedTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Null(cap.LastRequest?.SessionKey);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_ReqPath_EnvelopeSessionKeyOverridesArgs()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            var cap = new MockCapability("mock", "mock.ping");
            client.RegisterCapability(cap);

            var json = """
                {
                  "type": "req",
                  "id": "req-session-override",
                  "method": "node.invoke",
                  "params": {
                    "requestId": "inv-session-override",
                    "command": "mock.ping",
                    "sessionKey": "trusted-session",
                    "args": {
                      "sessionKey": "spoofed-session"
                    }
                  }
                }
                """;

            await InvokeProcessMessageAsync(client, json);
            await cap.ExecutedTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("trusted-session", cap.LastRequest?.SessionKey);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_UnknownCommand_DoesNotInvokeAnyCapability()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var cap = new MockCapability("mock", "mock.ping");
            client.RegisterCapability(cap);

            var json = """
                {
                  "type": "req",
                  "id": "req-2",
                  "method": "node.invoke",
                  "params": {
                    "requestId": "inv-2",
                    "command": "unknown.command",
                    "args": {}
                  }
                }
                """;

            await InvokeProcessMessageAsync(client, json);

            Assert.Equal(0, cap.ExecuteCount);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_FirstRegisteredCapabilityWins_ForDuplicateCommand()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var first = new MockCapability("cat-a", "shared.command");
            var second = new MockCapability("cat-b", "shared.command");
            client.RegisterCapability(first);
            client.RegisterCapability(second);

            var json = """
                {
                  "type": "req",
                  "id": "req-3",
                  "method": "node.invoke",
                  "params": {
                    "requestId": "inv-3",
                    "command": "shared.command",
                    "args": {}
                  }
                }
                """;

            await InvokeProcessMessageAsync(client, json);
            // Capability is dispatched fire-and-forget; wait for the first one to complete
            await first.ExecutedTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, first.ExecuteCount);
            Assert.Equal(0, second.ExecuteCount);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_EventPath_RoutesToRegisteredCapability()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);

            var cap = new MockCapability("mock", "mock.ping");
            client.RegisterCapability(cap);

            // Use "type": "event" wire format (HandleNodeInvokeEventAsync path)
            var json = """
                {
                  "type": "event",
                  "event": "node.invoke.request",
                  "payload": {
                    "requestId": "inv-evt-1",
                    "command": "mock.ping",
                    "args": {}
                  }
                }
                """;

            await InvokeProcessMessageAsync(client, json);
            // Capability is dispatched fire-and-forget; wait for it to complete
            await cap.ExecutedTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, cap.ExecuteCount);
            Assert.Equal("mock.ping", cap.LastCommand);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_EventPath_UsesEnvelopeSessionKey()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            var cap = new MockCapability("mock", "mock.ping");
            client.RegisterCapability(cap);

            await InvokeProcessMessageAsync(client, """
                {
                  "type": "event",
                  "event": "node.invoke.request",
                  "payload": {
                    "requestId": "inv-event-session",
                    "command": "mock.ping",
                    "sessionKey": "gateway-session",
                    "args": {
                      "sessionKey": "spoofed-session"
                    }
                  }
                }
                """);
            await cap.ExecutedTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("gateway-session", cap.LastRequest?.SessionKey);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_EventPath_ExplicitNullEnvelopeClearsArgsSessionKey()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            var cap = new MockCapability("mock", "mock.ping");
            client.RegisterCapability(cap);

            await InvokeProcessMessageAsync(client, """
                {
                  "type": "event",
                  "event": "node.invoke.request",
                  "payload": {
                    "requestId": "inv-event-args-session",
                    "command": "mock.ping",
                    "sessionKey": null,
                    "args": {
                      "sessionKey": "spoofed-session"
                    }
                  }
                }
                """);
            await cap.ExecutedTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Null(cap.LastRequest?.SessionKey);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("123")]
    [InlineData("true")]
    public async Task CommandDispatch_EventPath_MalformedEnvelopeDoesNotTrustNestedSessionKey(
        string malformedSessionKey)
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            var cap = new MockCapability("mock", "mock.ping");
            client.RegisterCapability(cap);

            await InvokeProcessMessageAsync(
                client,
                $$"""
                {
                  "type": "event",
                  "event": "node.invoke.request",
                  "payload": {
                    "requestId": "inv-event-malformed-session",
                    "command": "mock.ping",
                    "sessionKey": {{malformedSessionKey}},
                    "args": {
                      "sessionKey": "forged-session"
                    }
                  }
                }
                """);
            await cap.ExecutedTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Null(cap.LastRequest?.SessionKey);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_EventPath_OmittedEnvelopeDoesNotTrustNestedSessionKey()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new CapturingWindowsNodeClient(
                "ws://localhost:18789",
                "test-token",
                dataPath);
            var cap = new MockCapability("mock", "mock.ping");
            client.RegisterCapability(cap);

            await InvokeProcessMessageAsync(client, """
                {
                  "type": "event",
                  "event": "node.invoke.request",
                  "payload": {
                    "requestId": "inv-event-unattributed",
                    "command": "mock.ping",
                    "args": {
                      "sessionKey": "forged-session"
                    }
                  }
                }
                """);
            await cap.ExecutedTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(cap.LastRequest?.SessionKey);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_EventPath_EmitsTypedSemanticFailureCompletion()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            var capability = new MockCapability("system", "system.run")
            {
                Response = new NodeInvokeResponse
                {
                    Ok = true,
                    Payload = new { success = false, exitCode = 7, timedOut = false },
                    Diagnostic = new NodeToolDiagnostic(
                        NodeToolErrorCategory.CommandFailed,
                        NodeToolExecutionMode.Sandbox),
                },
            };
            client.RegisterCapability(capability);
            var completionSource = new TaskCompletionSource<NodeToolTelemetryCompletion>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            client.ToolTelemetryCompleted += (_, completion) =>
                completionSource.TrySetResult(completion);

            await InvokeProcessMessageAsync(client, """
                {
                  "type": "event",
                  "event": "node.invoke.request",
                  "payload": {
                    "requestId": "inv-telemetry",
                    "command": "SyStEm.RuN",
                    "args": {}
                  }
                }
                """);
            var completion = await completionSource.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.NotNull(capability.LastRequest!.Telemetry);
            Assert.Equal("system.run", completion.Command);
            Assert.Equal(NodeToolTransport.Gateway, completion.Transport);
            Assert.Equal(NodeToolOutcome.Failure, completion.Outcome);
            Assert.Equal(NodeToolErrorCategory.CommandFailed, completion.ErrorCategory);
            Assert.Equal(NodeToolExecutionMode.Sandbox, completion.ExecutionMode);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_RequestPath_ThrowingCompletionSubscriber_DoesNotSuppressResponse()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new CapturingWindowsNodeClient(
                "ws://localhost:18789",
                "test-token",
                dataPath);
            var capability = new MockCapability("mock", "mock.ping");
            client.RegisterCapability(capability);
            var laterSubscriberCalled = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            client.InvokeCompleted += (_, _) => throw new InvalidOperationException("subscriber failure");
            client.InvokeCompleted += (_, args) =>
            {
                if (args.RequestId == "invoke-throw-request")
                {
                    laterSubscriberCalled.TrySetResult();
                }
            };

            await InvokeProcessMessageAsync(
                client,
                BuildNodeInvokeRequest("invoke-throw-request", "mock.ping"));

            await laterSubscriberCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var responseJson = await WaitForSentMessageAsync(
                client,
                message => message.Contains("\"id\":\"invoke-throw-request\"", StringComparison.Ordinal));
            using var response = JsonDocument.Parse(responseJson);
            Assert.Equal("res", response.RootElement.GetProperty("type").GetString());
            Assert.True(response.RootElement.GetProperty("ok").GetBoolean());
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_EventPath_ThrowingCompletionSubscriber_DoesNotSuppressResult()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new CapturingWindowsNodeClient(
                "ws://localhost:18789",
                "test-token",
                dataPath);
            var capability = new MockCapability("mock", "mock.ping");
            client.RegisterCapability(capability);
            var laterSubscriberCalled = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            client.InvokeCompleted += (_, _) => throw new InvalidOperationException("subscriber failure");
            client.InvokeCompleted += (_, args) =>
            {
                if (args.RequestId == "invoke-throw-event")
                {
                    laterSubscriberCalled.TrySetResult();
                }
            };

            await InvokeProcessMessageAsync(client, """
                {
                  "type": "event",
                  "event": "node.invoke.request",
                  "payload": {
                    "requestId": "invoke-throw-event",
                    "command": "mock.ping",
                    "args": {}
                  }
                }
                """);

            await laterSubscriberCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var responseJson = await WaitForSentMessageAsync(
                client,
                message => message.Contains("\"method\":\"node.invoke.result\"", StringComparison.Ordinal) &&
                           message.Contains("\"id\":\"invoke-throw-event\"", StringComparison.Ordinal));
            using var response = JsonDocument.Parse(responseJson);
            Assert.Equal("req", response.RootElement.GetProperty("type").GetString());
            Assert.True(response.RootElement.GetProperty("params").GetProperty("ok").GetBoolean());
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_ReqPath_EmitsTypedSemanticFailureCompletion()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            var capability = new MockCapability("system", "system.run")
            {
                Response = new NodeInvokeResponse
                {
                    Ok = true,
                    Payload = new { success = false, exitCode = -1, timedOut = true },
                    Diagnostic = new NodeToolDiagnostic(
                        NodeToolErrorCategory.Timeout,
                        NodeToolExecutionMode.Host),
                },
            };
            client.RegisterCapability(capability);
            var completionSource = new TaskCompletionSource<NodeToolTelemetryCompletion>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            client.ToolTelemetryCompleted += (_, completion) =>
                completionSource.TrySetResult(completion);

            await InvokeProcessMessageAsync(client, """
                {
                  "type": "req",
                  "id": "req-telemetry",
                  "method": "node.invoke",
                  "params": {
                    "requestId": "inv-telemetry",
                    "command": "SYSTEM.RUN",
                    "args": {}
                  }
                }
                """);
            var completion = await completionSource.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.NotNull(capability.LastRequest!.Telemetry);
            Assert.Equal("system.run", completion.Command);
            Assert.Equal(NodeToolTransport.Gateway, completion.Transport);
            Assert.Equal(NodeToolOutcome.Failure, completion.Outcome);
            Assert.Equal(NodeToolErrorCategory.Timeout, completion.ErrorCategory);
            Assert.Equal(NodeToolExecutionMode.Host, completion.ExecutionMode);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_ReqPath_SendFailure_CompletesTransportFailureExactlyOnce()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new ThrowingWindowsNodeClient(
                "ws://localhost:18789",
                "test-token",
                dataPath);
            var capability = new MockCapability("mock", "mock.ping");
            client.RegisterCapability(capability);
            var completionSource = new TaskCompletionSource<NodeToolTelemetryCompletion>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var completionCount = 0;
            client.ToolTelemetryCompleted += (_, completion) =>
            {
                Interlocked.Increment(ref completionCount);
                completionSource.TrySetResult(completion);
            };

            await InvokeProcessMessageAsync(
                client,
                BuildNodeInvokeRequest("invoke-send-failure", "mock.ping"));
            var completion = await completionSource.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, Volatile.Read(ref completionCount));
            Assert.Equal("mock.ping", completion.Command);
            Assert.Equal(NodeToolOutcome.Failure, completion.Outcome);
            Assert.Equal(NodeToolErrorCategory.TransportFailure, completion.ErrorCategory);
            Assert.Equal(typeof(IOException).FullName, completion.ErrorType);
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_SlowCapability_DoesNotBlockNextInvoke()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        var slow = new BlockingCapability("mock", "mock.slow");

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            var fast = new MockCapability("mock-fast", "mock.fast");
            client.RegisterCapability(slow);
            client.RegisterCapability(fast);

            await InvokeProcessMessageAsync(client, BuildNodeInvokeRequest("inv-slow", "mock.slow"));
            await slow.ExpectedEnteredTask.WaitAsync(TimeSpan.FromSeconds(5));

            await InvokeProcessMessageAsync(client, BuildNodeInvokeRequest("inv-fast", "mock.fast"));
            await fast.ExecutedTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, slow.ExecuteCount);
            Assert.Equal(1, fast.ExecuteCount);
        }
        finally
        {
            slow.Release();
            if (slow.ExecuteCount > 0)
            {
                await slow.AllCompletedTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_WhenInvokeSlotsFull_RejectsAdditionalInvoke()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        var blocking = new BlockingCapability("mock", "mock.slow", expectedExecutions: 8);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            client.RegisterCapability(blocking);

            var busyTcs = new TaskCompletionSource<NodeInvokeCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.InvokeCompleted += (_, args) =>
            {
                if (args.RequestId == "inv-busy")
                {
                    busyTcs.TrySetResult(args);
                }
            };

            for (var i = 0; i < 8; i++)
            {
                await InvokeProcessMessageAsync(client, BuildNodeInvokeRequest($"inv-{i}", "mock.slow"));
            }

            await InvokeProcessMessageAsync(client, BuildNodeInvokeRequest("inv-busy", "mock.slow"));

            var busy = await busyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(busy.Ok);
            Assert.Equal("node busy, retry", busy.Error);

            await blocking.ExpectedEnteredTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(8, blocking.ExecuteCount);
        }
        finally
        {
            blocking.Release();
            if (blocking.ExecuteCount >= 8)
            {
                await blocking.AllCompletedTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_RequestCancel_CancelsMatchingInvoke()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);
        var blocking = new BlockingCapability("mock", "mock.slow");

        try
        {
            using var client = new CapturingWindowsNodeClient(
                "ws://localhost:18789",
                "test-token",
                dataPath);
            client.RegisterCapability(blocking);
            var completedTcs = new TaskCompletionSource<NodeInvokeCompletedEventArgs>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var telemetryTcs = new TaskCompletionSource<NodeToolTelemetryCompletion>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            client.InvokeCompleted += (_, args) =>
            {
                if (args.RequestId == "inv-cancel")
                {
                    completedTcs.TrySetResult(args);
                }
            };
            client.ToolTelemetryCompleted += (_, completion) =>
                telemetryTcs.TrySetResult(completion);

            await InvokeProcessMessageAsync(client, BuildNodeInvokeRequest("inv-cancel", "mock.slow"));
            await blocking.ExpectedEnteredTask.WaitAsync(TimeSpan.FromSeconds(5));

            await InvokeProcessMessageAsync(client, """
                {
                  "type": "req",
                  "id": "cancel-request",
                  "method": "node.invoke.cancel",
                  "params": {
                    "requestId": "inv-cancel"
                  }
                }
                """);

            var cancelResponseJson = Assert.Single(
                client.SentMessages,
                message => message.Contains("\"id\":\"cancel-request\"", StringComparison.Ordinal));
            using var cancelResponse = JsonDocument.Parse(cancelResponseJson);
            Assert.Equal("res", cancelResponse.RootElement.GetProperty("type").GetString());
            Assert.True(cancelResponse.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(
                cancelResponse.RootElement
                    .GetProperty("payload")
                    .GetProperty("cancelled")
                    .GetBoolean());

            await blocking.AllCompletedTask.WaitAsync(TimeSpan.FromSeconds(5));
            var completed = await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(completed.Ok);
            Assert.Equal("cancelled", completed.Error);
            var telemetry = await telemetryTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(NodeToolOutcome.Canceled, telemetry.Outcome);
            Assert.Equal(NodeToolErrorCategory.Other, telemetry.ErrorCategory);
        }
        finally
        {
            blocking.Release();
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_ShutdownCancellation_EmitsCanceledTelemetry()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);
        var blocking = new BlockingCapability("mock", "mock.slow");

        try
        {
            using var server = new LoopbackWebSocketServer();
            await server.StartAsync();
            using var client = new WindowsNodeClient(
                server.WebSocketUrl,
                "test-token",
                dataPath);
            client.RegisterCapability(blocking);
            await client.ConnectAsync();
            await server.WaitForAcceptedCountAsync(1, TimeSpan.FromSeconds(5));
            var telemetryTcs = new TaskCompletionSource<NodeToolTelemetryCompletion>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            client.ToolTelemetryCompleted += (_, completion) =>
                telemetryTcs.TrySetResult(completion);

            await InvokeProcessMessageAsync(
                client,
                BuildNodeInvokeRequest("shutdown-cancel", "mock.slow"));
            await blocking.ExpectedEnteredTask.WaitAsync(TimeSpan.FromSeconds(5));

            await server.CloseSocketAsync(0);

            await blocking.AllCompletedTask.WaitAsync(TimeSpan.FromSeconds(5));
            var telemetry = await telemetryTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(NodeToolOutcome.Canceled, telemetry.Outcome);
            Assert.Equal(NodeToolErrorCategory.Other, telemetry.ErrorCategory);
        }
        finally
        {
            blocking.Release();
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_EventCancel_CancelsMatchingEventInvoke()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);
        var blocking = new BlockingCapability("mock", "mock.slow");

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            client.RegisterCapability(blocking);
            var completedTcs = new TaskCompletionSource<NodeInvokeCompletedEventArgs>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            client.InvokeCompleted += (_, args) =>
            {
                if (args.RequestId == "event-cancel")
                {
                    completedTcs.TrySetResult(args);
                }
            };

            await InvokeProcessMessageAsync(client, """
                {
                  "type": "event",
                  "event": "node.invoke.request",
                  "payload": {
                    "requestId": "event-cancel",
                    "command": "mock.slow",
                    "args": {}
                  }
                }

                """);
            await blocking.ExpectedEnteredTask.WaitAsync(TimeSpan.FromSeconds(5));

            await InvokeProcessMessageAsync(client, """
                {
                  "type": "event",
                  "event": "node.invoke.cancel",
                  "payload": {
                    "invokeId": "event-cancel"
                  }
                }
                """);

            await blocking.AllCompletedTask.WaitAsync(TimeSpan.FromSeconds(5));
            var completed = await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(completed.Ok);
            Assert.Equal("cancelled", completed.Error);
        }
        finally
        {
            blocking.Release();
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_RequestNotificationCancel_ReadsParamsWithoutResponseId()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);
        var blocking = new BlockingCapability("mock", "mock.slow");

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            client.RegisterCapability(blocking);
            var completedTcs = new TaskCompletionSource<NodeInvokeCompletedEventArgs>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            client.InvokeCompleted += (_, args) =>
            {
                if (args.RequestId == "notification-cancel")
                {
                    completedTcs.TrySetResult(args);
                }
            };

            await InvokeProcessMessageAsync(
                client,
                BuildNodeInvokeRequest("notification-cancel", "mock.slow"));
            await blocking.ExpectedEnteredTask.WaitAsync(TimeSpan.FromSeconds(5));

            await InvokeProcessMessageAsync(client, """
                {
                  "type": "req",
                  "method": "node.invoke.cancel",
                  "params": {
                    "invokeId": "notification-cancel"
                  }
                }
                """);

            await blocking.AllCompletedTask.WaitAsync(TimeSpan.FromSeconds(5));
            var completed = await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(completed.Ok);
            Assert.Equal("cancelled", completed.Error);
        }
        finally
        {
            blocking.Release();
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    [Fact]
    public async Task CommandDispatch_ArgsSurviveAfterProcessMessageReturns()
    {
        var dataPath = Path.Combine(Path.GetTempPath(), $"openclaw-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);

        try
        {
            using var client = new WindowsNodeClient("ws://localhost:18789", "test-token", dataPath);
            var cap = new ArgsReadingCapability();
            client.RegisterCapability(cap);

            var json = """
                {
                  "type": "req",
                  "id": "req-args",
                  "method": "node.invoke",
                  "params": {
                    "requestId": "inv-args",
                    "command": "mock.args",
                    "args": {
                      "nested": {
                        "value": 42
                      }
                    }
                  }
                }
                """;

            await InvokeProcessMessageAsync(client, json);
            await cap.EnteredTask.WaitAsync(TimeSpan.FromSeconds(5));

            cap.ReadArgs();

            Assert.Equal(42, await cap.ObservedValueTask.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            if (Directory.Exists(dataPath))
                Directory.Delete(dataPath, true);
        }
    }

    private static async Task InvokeProcessMessageAsync(
        WindowsNodeClient client,
        string json,
        bool authenticated = true)
    {
        if (authenticated)
        {
            var connectedField = typeof(WindowsNodeClient).GetField(
                "_isConnected",
                BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(connectedField);
            connectedField.SetValue(client, true);
        }

        var processMethod = typeof(WindowsNodeClient).GetMethod(
            "ProcessMessageAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(processMethod);
        var task = (Task)processMethod!.Invoke(client, [json])!;
        await task;
    }

    private static async Task AssertServerObservedDisconnectAsync(
        LoopbackWebSocketServer server)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            var unexpected = await server.ReceiveTextAsync(timeout.Token);
            Assert.Fail($"Expected the node transport to close, but received: {unexpected}");
        }
        catch (OperationCanceledException)
        {
            Assert.Fail("Timed out waiting for the node transport to close.");
        }
        catch (System.Net.WebSockets.WebSocketException)
        {
            // Abort closes without a WebSocket close handshake.
        }
        catch (InvalidOperationException ex)
        {
            Assert.Contains("Expected one complete WebSocket text message", ex.Message);
        }
    }

    private static async Task<string> WaitForSentMessageAsync(
        CapturingWindowsNodeClient client,
        Func<string, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!timeout.IsCancellationRequested)
        {
            var message = client.SentMessages.FirstOrDefault(predicate);
            if (message != null)
            {
                return message;
            }

            await Task.Delay(10, timeout.Token);
        }

        throw new TimeoutException("Expected gateway response was not sent.");
    }

    private static string BuildNodeInvokeRequest(string requestId, string command)
        => $$"""
            {
              "type": "req",
              "id": "{{requestId}}",
              "method": "node.invoke",
              "params": {
                "requestId": "{{requestId}}",
                "command": "{{command}}",
                "args": {}
              }
            }
            """;
}
