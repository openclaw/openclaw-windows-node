using System.Net;
using System.Net.WebSockets;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenClaw.Connection;
using OpenClaw.Shared;
using OpenClaw.TestSupport;

namespace OpenClawTray.Tests.Connection;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class NodeMcpTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);
    private const string Secret = "synthetic-token-for-loopback";
    private const string Gateway = "wss://gateway.example.test";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static NodeMcpSettings Settings(Uri endpoint, string token = Secret) =>
        new(true, Gateway, "device", [new("demo", endpoint, Convert.ToBase64String(
            ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser)), ["status"])]);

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
        File.WriteAllText(path, JsonSerializer.Serialize(settings with { Enabled = false }, Web));
        Assert.Null(Read());
        File.WriteAllText(path, JsonSerializer.Serialize(settings, Web));
        Assert.Null(NodeMcpSettings.Read(temp.Path, Gateway, "another"));
        Assert.Null(NodeMcpSettings.Read(temp.Path, "wss://other.example.test", "device"));
        Assert.NotNull(Read());
        foreach (var uri in new[] { "http://example.test", "http://127.0.0.1/?token=x", "http://user@127.0.0.1/" })
        {
            File.WriteAllText(path, JsonSerializer.Serialize(Settings(new Uri(uri)), Web));
            Assert.Throws<InvalidDataException>(() => Read());
        }
    }

    [Fact]
    public async Task DiscoveryApprovalCallAndDisconnect()
    {
        using var server = new MockMcp();
        using var lifetime = new CancellationTokenSource();
        var capability = new NodeMcpCapability(Settings(server.Url));
        Assert.False((await capability.ExecuteAsync(Request())).Ok);
        await capability.PublishAsync((_, _) => Task.FromResult(false), lifetime.Token);
        Assert.False((await capability.ExecuteAsync(Request())).Ok);
        await capability.PublishAsync((tools, _) =>
        {
            var descriptor = JsonSerializer.SerializeToElement(Assert.Single(tools));
            Assert.DoesNotContain(Secret, descriptor.GetRawText());
            Assert.Equal("node-mcp", descriptor.GetProperty("pluginId").GetString());
            Assert.Equal("demo_status", descriptor.GetProperty("name").GetString());
            Assert.Equal(NodeMcpCapability.Command, descriptor.GetProperty("command").GetString());
            Assert.Equal("status", descriptor.GetProperty("mcp").GetProperty("tool").GetString());
            return Task.FromResult(true);
        }, lifetime.Token);
        Assert.Equal("PERMISSION_DENIED", (await capability.ExecuteAsync(Request("other"))).ErrorCode);
        var result = await capability.ExecuteAsync(Request());
        Assert.True(result.Ok, result.Error);
        Assert.Contains("answer 42", JsonSerializer.Serialize(result.Payload));
        Assert.Equal(1, server.Calls);
        server.EchoSecret = true;
        var rejected = await capability.ExecuteAsync(Request());
        Assert.False(rejected.Ok);
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(rejected));
        lifetime.Cancel();
        Assert.False((await capability.ExecuteAsync(Request())).Ok);
        server.EchoSecret = false;
        await capability.PublishAsync((tools, _) => Task.FromResult(tools.Length == 1), CancellationToken.None);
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
        var publication = capability.PublishAsync((_, _) =>
        {
            sent.SetResult();
            return ack.Task;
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
                return Task.FromResult(true);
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
        await capability.PublishAsync((tools, _) => Task.FromResult(tools.Length == 1), CancellationToken.None);
        var result = await capability.ExecuteAsync(Request()).WaitAsync(HangGuard);
        Assert.Equal("TIMEOUT", result.ErrorCode);
    }

    [Fact]
    public async Task CancellingInFlightCallStopsWaiting()
    {
        using var server = new MockMcp { Stall = true };
        var capability = new NodeMcpCapability(Settings(server.Url));
        await capability.PublishAsync((tools, _) => Task.FromResult(tools.Length == 1), CancellationToken.None);
        using var stop = new CancellationTokenSource();
        var pending = capability.ExecuteAsync(Request(), stop.Token);
        await server.Received.Task.WaitAsync(HangGuard);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(HangGuard));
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
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        string? device = null;
        for (var pass = 0; pass < 3; pass++)
        {
            var connecting = connector.ConnectAsync(url, new GatewayCredential("fixture", false, "test"), root.Path);
            var context = await gateway.GetContextAsync().WaitAsync(ct);
            using var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            await connecting.WaitAsync(ct);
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
                File.WriteAllText(Path.Combine(root.Path, "node-mcp.json"), JsonSerializer.Serialize(settings, Web));
            }
            else
            {
                await Send(new
                {
                    type = "res", id = connect.GetProperty("id"), ok = true,
                    payload = new { type = "hello-ok", protocol = 4, auth = new { deviceToken = "fixture-node" } }
                });
                var update = await Receive("node.pluginTools.update");
                Assert.Single(update.GetProperty("params").GetProperty("tools").EnumerateArray());
                await Send(new { type = "res", id = update.GetProperty("id"), ok = true, payload = new { } });
                await Send(new
                {
                    type = "event", @event = "node.invoke.request",
                    payload = new { id = "probe", command = NodeMcpCapability.Command, paramsJSON = Request().Args.GetRawText() }
                });
                var result = (await Receive("node.invoke.result")).GetProperty("params");
                Assert.True(result.GetProperty("ok").GetBoolean(), result.ToString());
                Assert.Contains("answer 42", result.GetProperty("payload").GetRawText());
            }
            await connector.DisconnectAsync();
        }
        Assert.Equal(2, mock.Calls);
    }

    private sealed class MockMcp : IDisposable
    {
        private readonly HttpListener _http = new();
        public Uri Url { get; }
        public bool Rejected;
        public bool EchoSecret;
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
            _ = ServeAsync();
        }

        private async Task ServeAsync()
        {
            try
            {
                while (_http.IsListening)
                {
                    var ctx = await _http.GetContextAsync();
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
                                tools = new[] { "status", "other" }.Select(name =>
                                    new { name, description = Secret, inputSchema = new { type = "object" } })
                            };
                            break;
                        case "tools/call":
                            Calls++;
                            Received.TrySetResult();
                            if (Stall) continue;
                            var value = root.GetProperty("params").GetProperty("arguments").GetProperty("value").GetInt32();
                            result = new { content = new[] { new { type = "text", text = EchoSecret ? Secret : $"answer {value}" } } };
                            break;
                        default:
                            response.StatusCode = 400;
                            response.Close();
                            continue;
                    }
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, result });
                    response.ContentType = "application/json";
                    response.ContentLength64 = bytes.Length;
                    response.Close(bytes, false);
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
        }

        public void Dispose() => _http.Close();
    }
}
