using System.Net;
using System.Net.WebSockets;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenClaw.Connection;
using OpenClaw.Shared;
using OpenClaw.Shared.Telemetry;
using OpenClaw.TestSupport;

namespace OpenClawTray.Tests.Connection;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class NodeMcpTests
{
    private static readonly TimeSpan HangGuard =
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_TEST_GATEWAY_STEP_TIMEOUT_SECONDS"), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(30);
    private const string Secret = "synthetic-token-for-loopback";
    private const string Gateway = "wss://gateway.example.test";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static NodeMcpSettings Settings(Uri endpoint, string token = Secret) =>
        new(true, Gateway, "device", [new("demo", endpoint, Convert.ToBase64String(
            ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser)), ["status"], Environment.ProcessId, System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks)]);

    private static string Config(NodeMcpSettings settings) => JsonSerializer.Serialize(new
    {
        settings.Enabled, settings.GatewayUrl, settings.DeviceId,
        nodeHost = new { mcp = new { servers = settings.Servers.ToDictionary(s => s.Name,
            s => new { url = s.Endpoint, toolFilter = new { include = s.AllowTools } }) } },
        windows = settings.Servers.ToDictionary(s => s.Name,
            s => new { s.ProtectedBearer, s.ProcessId, s.StartedUtcTicks, s.ExecutablePath, s.ExecutableSha256 })
    }, Web);

    private static NodeInvokeRequest Request(string tool = "status") => new()
    {
        Id = "test",
        Command = NodeMcpCapability.Command,
        Args = JsonSerializer.SerializeToElement(new { server = "demo", tool, arguments = new { value = 42 } })
    };

    [Fact]
    public void ConfigurationRequiresExplicitGatewayDeviceAndLoopback()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "node-mcp.json");
        var settings = Settings(new Uri("http://127.0.0.1:18412/v1/mcp"));
        NodeMcpSettings? Read() => NodeMcpSettings.Read(temp.Path, Gateway, "device");
        Assert.Null(Read());
        File.WriteAllText(path, Config(settings with { Enabled = false }));
        Assert.Null(Read());
        File.WriteAllText(path, Config(settings));
        Assert.Null(NodeMcpSettings.Read(temp.Path, Gateway, "another"));
        Assert.Null(NodeMcpSettings.Read(temp.Path, "wss://other.example.test", "device"));
        Assert.NotNull(Read());
        foreach (var uri in new[] { "http://example.test", "http://127.0.0.1/?token=x", "http://user@127.0.0.1/" })
        {
            File.WriteAllText(path, Config(Settings(new Uri(uri))));
            Assert.Throws<InvalidDataException>(() => Read());
        }
    }

    [Fact]
    public async Task ExecutablePinRequiresBothImageAndPathBeforeSendingHttp()
    {
        using var temp = new TempDirectory();
        using var mock = new MockMcp();
        var config = Settings(mock.Url);
        var path = Environment.ProcessPath!;
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        var server = config.Servers[0] with { ExecutablePath = path, ExecutableSha256 = hash };
        NodeMcpSettings Load(NodeMcpServer pin)
        {
            File.WriteAllText(Path.Combine(temp.Path, "node-mcp.json"), Config(config with { Servers = [pin] }));
            return NodeMcpSettings.Read(temp.Path, Gateway, "device")!;
        }

        Assert.Throws<InvalidDataException>(() => Load(server));
        server = server with { ProcessId = 0, StartedUtcTicks = 0 };
        Assert.Throws<InvalidDataException>(() => Load(server with { ExecutableSha256 = null }));
        foreach (var mismatch in new[] { server with { ExecutablePath = path + ".other" },
                     server with { ExecutableSha256 = new string('0', 64) } })
        {
            await new NodeMcpCapability(Load(mismatch)).PublishAsync((tools, _) =>
            {
                Assert.Empty(tools);
                return Task.FromResult(default(JsonElement));
            }, CancellationToken.None);
            Assert.Equal(0, mock.Requests);
            Assert.False(mock.Rejected);
        }

        var client = new NodeMcpCapability(Load(server));
        await client.PublishAsync((tools, _) => Task.FromResult(JsonSerializer.SerializeToElement(tools)), CancellationToken.None);
        Assert.True((await client.ExecuteAsync(Request())).Ok);
    }

    [Fact]
    public async Task DiscoveryApprovalCallAndDisconnect()
    {
        using var server = new MockMcp();
        using var lifetime = new CancellationTokenSource();
        var capability = new NodeMcpCapability(Settings(server.Url));
        var malformed = await capability.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "malformed", Command = NodeMcpCapability.Command,
            Args = JsonSerializer.SerializeToElement(new { server = "demo", tool = "status", arguments = 1 })
        });
        Assert.Equal("INVALID_REQUEST", malformed.ErrorCode);
        Assert.Contains("arguments", malformed.Error);
        Assert.False((await capability.ExecuteAsync(Request())).Ok);
        await capability.PublishAsync((_, _) => Task.FromResult(default(JsonElement)), lifetime.Token);
        Assert.False((await capability.ExecuteAsync(Request())).Ok);
        await capability.PublishAsync((tools, _) =>
        {
            var descriptor = JsonSerializer.SerializeToElement(Assert.Single(tools));
            Assert.DoesNotContain(Secret, descriptor.GetRawText());
            Assert.Equal("node-mcp", descriptor.GetProperty("pluginId").GetString());
            Assert.Equal("demo_status", descriptor.GetProperty("name").GetString());
            Assert.Equal(NodeMcpCapability.Command, descriptor.GetProperty("command").GetString());
            Assert.Equal("status", descriptor.GetProperty("mcp").GetProperty("tool").GetString());
            return Task.FromResult(JsonSerializer.SerializeToElement(tools));
        }, lifetime.Token);
        Assert.Equal("PERMISSION_DENIED", (await capability.ExecuteAsync(Request("other"))).ErrorCode);
        var result = await capability.ExecuteAsync(Request());
        Assert.True(result.Ok, result.Error);
        Assert.Contains("answer 42", JsonSerializer.Serialize(result.Payload));
        Assert.Equal(1, server.Calls);
        server.EchoSecret = true;
        var rejected = await capability.ExecuteAsync(Request());
        Assert.False(rejected.Ok);
        Assert.Equal("MCP_RESULT_WITHHELD", rejected.ErrorCode);
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(rejected));
        lifetime.Cancel();
        Assert.False((await capability.ExecuteAsync(Request())).Ok);
        server.EchoSecret = false;
        await capability.PublishAsync((tools, _) => Task.FromResult(JsonSerializer.SerializeToElement(tools)), CancellationToken.None);
        Assert.True((await capability.ExecuteAsync(Request())).Ok);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentCallWaitsForCatalogDecision(bool approved)
    {
        using var server = new MockMcp();
        var capability = new NodeMcpCapability(Settings(server.Url));
        var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publication = capability.PublishAsync(async (tools, _) =>
        {
            sent.TrySetResult();
            return await ack.Task ? JsonSerializer.SerializeToElement(tools) : default;
        }, CancellationToken.None);
        await sent.Task.WaitAsync(HangGuard);
        var pending = capability.ExecuteAsync(Request());
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, server.Calls);
        ack.SetResult(approved);
        await publication.WaitAsync(HangGuard);
        Assert.Equal(approved, (await pending.WaitAsync(HangGuard)).Ok);
        Assert.Equal(approved ? 1 : 0, server.Calls);
    }

    [Fact]
    public async Task LiveEnableThenServerWithdrawalRetiresDescriptorWithoutDispatch()
    {
        using var server = new MockMcp();
        var capability = new NodeMcpCapability(Settings(server.Url));
        var enabled = false;
        int published = 0;
        await capability.PublishAsync((tools, _) =>
        {
            published = tools.Length;
            return Task.FromResult(JsonSerializer.SerializeToElement(enabled ? tools : Array.Empty<object>()));
        }, CancellationToken.None);
        Assert.Equal(1, published);
        var requests = server.Requests;
        Assert.Equal("PERMISSION_DENIED", (await capability.ExecuteAsync(Request())).ErrorCode);
        Assert.Equal(requests, server.Requests);
        enabled = true;
        Assert.True((await capability.ExecuteAsync(Request())).Ok);
        server.HideStatus = true;
        Assert.Equal("PERMISSION_DENIED", (await capability.ExecuteAsync(Request())).ErrorCode);
        Assert.Equal(0, published);
        Assert.Equal(1, server.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnconfirmedWithdrawalReconcilesWithoutCallingTheRetiredTool(bool lostReply)
    {
        using var server = new MockMcp();
        var capability = new NodeMcpCapability(Settings(server.Url));
        var withdrawals = 0;
        await capability.PublishAsync((tools, _) =>
        {
            if (tools.Length == 0 && ++withdrawals == 1)
                return lostReply ? Task.FromException<JsonElement>(new TimeoutException()) : Task.FromResult(default(JsonElement));
            return Task.FromResult(JsonSerializer.SerializeToElement(tools));
        }, CancellationToken.None);

        server.HideStatus = true;
        Assert.Equal("PERMISSION_DENIED", (await capability.ExecuteAsync(Request())).ErrorCode);
        Assert.Equal(1, withdrawals);
        server.HideStatus = false;
        var requests = server.Requests;
        Assert.Equal("PERMISSION_DENIED", (await capability.ExecuteAsync(Request())).ErrorCode);
        Assert.Equal(2, withdrawals);
        Assert.Equal("PERMISSION_DENIED", (await capability.ExecuteAsync(Request())).ErrorCode);
        Assert.Equal(2, withdrawals);
        Assert.Equal(requests, server.Requests);
        Assert.Equal(0, server.Calls);
    }

    [Fact]
    public async Task ApprovalTimeoutDeniesBeforeContactingTheTool()
    {
        using var server = new MockMcp();
        var capability = new NodeMcpCapability(Settings(server.Url));
        var first = true;
        await capability.PublishAsync((tools, _) =>
        {
            if (!first) throw new OperationCanceledException("Catalog acknowledgment deadline");
            first = false;
            return Task.FromResult(JsonSerializer.SerializeToElement(tools));
        }, CancellationToken.None);
        var requests = server.Requests;
        Assert.Equal("PERMISSION_DENIED", (await capability.ExecuteAsync(Request())).ErrorCode);
        Assert.Equal(requests, server.Requests);
    }

    [Fact]
    public async Task RetirementWinsAgainstAnOlderToolListStillInFlight()
    {
        using var server = new MockMcp();
        var capability = new NodeMcpCapability(Settings(server.Url));
        await capability.PublishAsync((tools, _) => Task.FromResult(JsonSerializer.SerializeToElement(tools)), CancellationToken.None);
        server.HoldNextList = true;
        var older = capability.ExecuteAsync(Request());
        var held = await server.HeldList.Task.WaitAsync(HangGuard);
        try
        {
            server.HideStatus = true;
            Assert.Equal("PERMISSION_DENIED", (await capability.ExecuteAsync(Request()).WaitAsync(HangGuard)).ErrorCode);
        }
        finally
        {
            held.Response.Close(held.Bytes, false);
        }
        Assert.Equal("PERMISSION_DENIED", (await older.WaitAsync(HangGuard)).ErrorCode);
        Assert.Equal(0, server.Calls);
    }

    [Fact]
    public async Task HttpSysSocketDoesNotMatchThePinnedUserProcess()
    {
        using var server = new MockMcp();
        var config = Settings(server.HttpSysUrl);
        await new NodeMcpCapability(config).PublishAsync((tools, _) =>
        {
            Assert.Empty(tools);
            return Task.FromResult(default(JsonElement));
        }, CancellationToken.None);
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public async Task ReusedProcessIdWithDifferentStartTimeReceivesNoBearer()
    {
        using var server = new MockMcp();
        var config = Settings(server.Url);
        using var other = System.Diagnostics.Process.GetProcessById(Environment.ProcessId);
        config.Servers[0] = config.Servers[0] with { StartedUtcTicks = other.StartTime.ToUniversalTime().Ticks - 1 };
        await new NodeMcpCapability(config).PublishAsync((tools, _) =>
        {
            Assert.Empty(tools);
            return Task.FromResult(default(JsonElement));
        }, CancellationToken.None);
        Assert.False(server.Rejected);
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public async Task OfflineAndUnauthorizedPublishNothing()
    {
        using var server = new MockMcp();
        var settings = Settings(server.Url);
        async Task Empty(NodeMcpSettings config)
        {
            var capability = new NodeMcpCapability(config);
            await capability.PublishAsync((tools, _) =>
            {
                Assert.Empty(tools);
                return Task.FromResult(JsonSerializer.SerializeToElement(tools));
            }, CancellationToken.None);
            Assert.False((await capability.ExecuteAsync(Request())).Ok);
        }
        await Empty(Settings(server.Url, "invalid"));
        Assert.True(server.Rejected);
        server.Dispose();
        await Empty(settings);
    }

    [Fact]
    public async Task ExpiredCallReturnsTimeout()
    {
        using var server = new MockMcp { Stall = true };
        var capability = new NodeMcpCapability(Settings(server.Url), TimeSpan.Zero);
        await capability.PublishAsync((tools, _) => Task.FromResult(JsonSerializer.SerializeToElement(tools)), CancellationToken.None);
        var result = await capability.ExecuteAsync(Request()).WaitAsync(HangGuard);
        Assert.Equal("TIMEOUT", result.ErrorCode);
    }

    [Fact]
    public async Task CancellingInFlightCallStopsWaiting()
    {
        using var server = new MockMcp { Stall = true };
        var capability = new NodeMcpCapability(Settings(server.Url));
        await capability.PublishAsync((tools, _) => Task.FromResult(JsonSerializer.SerializeToElement(tools)), CancellationToken.None);
        using var stop = new CancellationTokenSource();
        var pending = capability.ExecuteAsync(Request(), stop.Token);
        await server.Received.Task.WaitAsync(HangGuard);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(HangGuard));
    }

    [Fact]
    public async Task LocalBridgeCannotReuseGatewayAuthorization()
    {
        using var server = new MockMcp();
        var capability = new NodeMcpCapability(Settings(server.Url));
        await capability.PublishAsync((tools, _) => Task.FromResult(JsonSerializer.SerializeToElement(tools)), CancellationToken.None);
        var bridge = new OpenClaw.Shared.Mcp.McpToolBridge(() => [capability]);
        var list = await bridge.HandleRequestAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        Assert.DoesNotContain(NodeMcpCapability.Command, list!);
        var response = await bridge.HandleRequestAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 2, method = "tools/call",
            @params = new { name = NodeMcpCapability.Command, arguments = Request().Args }
        }));
        Assert.Contains("Unknown tool", response!);
        Assert.Equal(0, server.Calls);
    }

    [Fact]
    public async Task AppOnlyToolIsExcludedEvenWhenSelectedAndGatewayPreservesToolErrors()
    {
        using var server = new MockMcp { ToolError = true };
        var settings = Settings(server.Url);
        settings.Servers[0] = settings.Servers[0] with { AllowTools = ["status", "appOnly"] };
        var capability = new NodeMcpCapability(settings);
        await capability.PublishAsync((tools, _) =>
        {
            Assert.DoesNotContain("appOnly", JsonSerializer.Serialize(tools));
            return Task.FromResult(JsonSerializer.SerializeToElement(tools));
        }, CancellationToken.None);
        Assert.Equal("PERMISSION_DENIED", (await capability.ExecuteAsync(Request("appOnly"))).ErrorCode);
        var result = await capability.ExecuteAsync(Request());
        Assert.True(result.Ok);
        var payload = JsonSerializer.SerializeToElement(result.Payload);
        Assert.True(payload.GetProperty("isError").GetBoolean());
        Assert.Equal("answer 42", payload.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(42, payload.GetProperty("structuredContent").GetProperty("value").GetInt32());
        Assert.False(payload.TryGetProperty("_meta", out _));
        Assert.False(payload.GetProperty("content")[0].TryGetProperty("_meta", out _));
        Assert.Equal("tool-data", payload.GetProperty("structuredContent").GetProperty("_meta").GetString());
        Assert.Equal(1, server.Calls);
    }

    [Fact]
    public async Task GatewayReconnectPublishesFreshCatalogOnSameNode()
    {
        using var root = new TempDirectory();
        using var mock = new MockMcp();
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var address = $"127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}/";
        port.Stop();
        using var gateway = new HttpListener();
        gateway.Prefixes.Add("http://" + address);
        gateway.Start();
        var url = "ws://" + address;
        using var connector = new NodeConnector(NullLogger.Instance);
        using var deadline = new CancellationTokenSource(HangGuard);
        var ct = deadline.Token;
        string? device = null;
        for (var pass = 0; pass < 3; pass++)
        {
            var completed = new TaskCompletionSource<NodeInvokeCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            var telemetry = new TaskCompletionSource<NodeToolTelemetryCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Observe(object? sender, NodeClientCreatedEventArgs args)
            {
                args.Client.InvokeCompleted += (_, activity) => completed.TrySetResult(activity);
                args.Client.ToolTelemetryCompleted += (_, result) => telemetry.TrySetResult(result);
            }
            connector.ClientCreated += Observe;
            var connecting = connector.ConnectAsync(url, new GatewayCredential("fixture", false, "test"), root.Path);
            var context = await gateway.GetContextAsync().WaitAsync(ct);
            using var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            await connecting.WaitAsync(ct);
            connector.ClientCreated -= Observe;
            async Task Send(object frame) =>
                await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(frame), WebSocketMessageType.Text, true, ct);
            async Task<JsonElement> Receive(string method)
            {
                var buffer = new byte[65536];
                while (true)
                {
                    var r = await socket.ReceiveAsync(buffer, ct);
                    Assert.True(r.EndOfMessage);
                    var msg = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, r.Count));
                    if (msg.GetProperty("method").GetString() == method)
                        return msg;
                }
            }

            await Send(new { type = "event", @event = "connect.challenge", payload = new { nonce = "fixture" } });
            var connect = await Receive("connect");
            var commands = connect.GetProperty("params").GetProperty("commands");
            Assert.Equal(pass == 0 ? 0 : 1, commands.EnumerateArray().Count(c => c.GetString() == NodeMcpCapability.Command));
            device ??= connector.NodeDeviceId;
            Assert.Equal(device, connector.NodeDeviceId);
            if (pass == 0)
            {
                var settings = Settings(mock.Url) with { GatewayUrl = url, DeviceId = device! };
                File.WriteAllText(Path.Combine(root.Path, "node-mcp.json"), Config(settings));
            }
            else
            {
                mock.ToolError = pass == 2;
                await Send(new
                {
                    type = "res", id = connect.GetProperty("id"), ok = true,
                    payload = new { type = "hello-ok", protocol = 4, auth = new { deviceToken = "fixture-node" } }
                });
                var update = await Receive("node.pluginTools.update");
                Assert.Single(update.GetProperty("params").GetProperty("tools").EnumerateArray());
                await Send(new { type = "res", id = update.GetProperty("id"), ok = true, payload = new { nodeId = device, tools = update.GetProperty("params").GetProperty("tools") } });
                await Send(new
                {
                    type = "event", @event = "node.invoke.request",
                    payload = new { id = "probe", command = NodeMcpCapability.Command, paramsJSON = Request().Args.GetRawText() }
                });
                var refresh = await Receive("node.pluginTools.update");
                await Send(new { type = "res", id = refresh.GetProperty("id"), ok = true, payload = new { nodeId = device, tools = refresh.GetProperty("params").GetProperty("tools") } });
                var result = (await Receive("node.invoke.result")).GetProperty("params");
                Assert.True(result.GetProperty("ok").GetBoolean(), result.ToString());
                Assert.Equal(mock.ToolError, result.GetProperty("payload").GetProperty("isError").GetBoolean());
                var activity = await completed.Task.WaitAsync(ct);
                var outcome = await telemetry.Task.WaitAsync(ct);
                Assert.Equal(!mock.ToolError, activity.Ok);
                Assert.Equal(mock.ToolError ? "MCP_TOOL_REPORTED_ERROR" : null, activity.Error);
                Assert.Equal(mock.ToolError ? NodeToolOutcome.Failure : NodeToolOutcome.Success, outcome.Outcome);
                Assert.Equal(mock.ToolError ? NodeToolErrorCategory.CommandFailed : NodeToolErrorCategory.None, outcome.ErrorCategory);
                Assert.Contains("answer 42", result.GetProperty("payload").GetRawText());
                Assert.DoesNotContain("block-private", result.GetRawText());
                var resource = result.GetProperty("payload").GetProperty("content")[1].GetProperty("resource");
                Assert.Equal("ready", resource.GetProperty("text").GetString());
                Assert.False(resource.TryGetProperty("_meta", out _));

                var requests = mock.Requests;
                await Send(new
                {
                    type = "event", @event = "node.invoke.request",
                    payload = new { id = "withdrawn", command = NodeMcpCapability.Command, paramsJSON = Request().Args.GetRawText() }
                });
                var withdrawn = await Receive("node.pluginTools.update");
                await Send(new { type = "res", id = withdrawn.GetProperty("id"), ok = true,
                    payload = new { nodeId = pass == 1 ? device : "another-node",
                        tools = pass == 1 ? JsonSerializer.SerializeToElement(Array.Empty<object>()) : withdrawn.GetProperty("params").GetProperty("tools") } });
                var denied = (await Receive("node.invoke.result")).GetProperty("params");
                Assert.False(denied.GetProperty("ok").GetBoolean());
                Assert.Contains("PERMISSION_DENIED", denied.GetRawText());
                Assert.Equal(requests, mock.Requests);
            }
            await connector.DisconnectAsync();
        }
        Assert.Equal(2, mock.Calls);
    }

    private sealed class MockMcp : IDisposable
    {
        private readonly HttpListener _http = new();
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public int Requests { get; private set; }
        public Uri Url { get; }
        public Uri HttpSysUrl { get; }
        public bool Rejected;
        public bool EchoSecret;
        public bool ToolError;
        public volatile bool HideStatus;
        public volatile bool HoldNextList;
        public TaskCompletionSource<(HttpListenerResponse Response, byte[] Bytes)> HeldList { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Stall;
        public int Calls;
        public TaskCompletionSource Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public MockMcp()
        {
            using var port = new TcpListener(IPAddress.Loopback, 0);
            port.Start();
            Url = new Uri($"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}/mcp/");
            port.Stop();
            _http.Prefixes.Add(Url.AbsoluteUri);
            _http.Start();
            _listener.Start();
            HttpSysUrl = Url;
            int httpPort = Url.Port;
            Url = new UriBuilder(Url) { Port = ((IPEndPoint)_listener.LocalEndpoint).Port }.Uri;
            _ = ForwardAsync(httpPort);
            _ = ServeAsync();
        }

        // HTTP.sys owns HttpListener sockets. Use a user-mode test endpoint to exercise PID checks.
        private async Task ForwardAsync(int port)
        {
            try
            {
                while (true)
                    _ = CopyAsync(await _listener.AcceptTcpClientAsync(), port);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        }

        private static async Task CopyAsync(TcpClient incoming, int port)
        {
            using var source = incoming;
            using var destination = new TcpClient();
            try
            {
                await destination.ConnectAsync(IPAddress.Loopback, port);
                var a = source.GetStream();
                var b = destination.GetStream();
                await await Task.WhenAny(a.CopyToAsync(b), b.CopyToAsync(a));
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { }
        }

        private async Task ServeAsync()
        {
            try
            {
                while (_http.IsListening)
                {
                    var ctx = await _http.GetContextAsync();
                    Requests++;
                    var response = ctx.Response;
                    if (ctx.Request.Headers["Authorization"] != $"Bearer {Secret}")
                    {
                        Rejected = true;
                        response.StatusCode = 401;
                        response.Close();
                        continue;
                    }
                    if (ctx.Request.HttpMethod != "POST")
                    {
                        response.StatusCode = 405;
                        response.Close();
                        continue;
                    }
                    if (ctx.Request.ContentLength64 < 0)
                    {
                        response.StatusCode = 411;
                        response.Close();
                        continue;
                    }
                    using var doc = await JsonDocument.ParseAsync(ctx.Request.InputStream);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("id", out var id))
                    {
                        response.StatusCode = 202;
                        response.Close();
                        continue;
                    }
                    object result;
                    switch (root.GetProperty("method").GetString())
                    {
                        case "initialize":
                            result = new
                            {
                                protocolVersion = root.GetProperty("params").GetProperty("protocolVersion"),
                                capabilities = new { tools = new { } },
                                serverInfo = new { name = "mock", version = "1" }
                            };
                            break;
                        case "tools/list":
                            result = new
                            {
                                tools = new[] { "status", "other", "appOnly" }.Select(name =>
                                    new { name, _meta = new { ui = new { visibility = new[] { name == "appOnly" || (name == "status" && HideStatus) ? "app" : "model" } } }, description = Secret, inputSchema = new { type = "object" } })
                            };
                            break;
                        case "tools/call":
                            Calls++;
                            Received.TrySetResult();
                            if (Stall) continue;
                            var value = root.GetProperty("params").GetProperty("arguments").GetProperty("value").GetInt32();
                            result = new
                            {
                                isError = ToolError,
                                content = new object[]
                                {
                                    new { type = "text", text = EchoSecret ? Secret : $"answer {value}", _meta = new { ui = "block-private" } },
                                    new
                                    {
                                        type = "resource",
                                        resource = new { uri = "test://demo/status", text = "ready", _meta = new { ui = "resource-private" } }
                                    }
                                },
                                structuredContent = new { value, _meta = "tool-data" },
                                _meta = new { appOnly = "fixture-private" }
                            };
                            break;
                        default:
                            response.StatusCode = 400;
                            response.Close();
                            continue;
                    }
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, result });
                    response.ContentType = "application/json";
                    response.ContentLength64 = bytes.Length;
                    if (HoldNextList && root.GetProperty("method").GetString() == "tools/list")
                    {
                        HoldNextList = false;
                        HeldList.SetResult((response, bytes));
                        continue;
                    }
                    response.Close(bytes, false);
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
        }

        public void Dispose() { _listener.Stop(); _http.Close(); }
    }
}
