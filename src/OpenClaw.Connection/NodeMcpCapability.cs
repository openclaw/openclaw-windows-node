using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OpenClaw.Shared;
using OpenClaw.Shared.Telemetry;

namespace OpenClaw.Connection;

internal sealed record NodeMcpServer(string Name, Uri Endpoint, string ProtectedBearer, string[] AllowTools, int ProcessId, long StartedUtcTicks,
    string? ExecutablePath = null, string? ExecutableSha256 = null);

internal sealed record NodeMcpSettings(bool Enabled, string GatewayUrl, string DeviceId, NodeMcpServer[] Servers)
{
    private sealed record Filter(string[] Include);
    private sealed record Server(Uri Url, Filter ToolFilter, bool Enabled = true);
    private sealed record Mcp(Dictionary<string, Server> Servers);
    private sealed record Host(Mcp Mcp);
    private sealed record Pin(string ProtectedBearer, int ProcessId, long StartedUtcTicks,
        string? ExecutablePath, string? ExecutableSha256)
    {
        public bool IsValid() => ExecutablePath is null && ExecutableSha256 is null
            ? ProcessId > 4 && StartedUtcTicks > 0
            : ProcessId == 0 && StartedUtcTicks == 0 &&
              ExecutablePath is not null && Regex.IsMatch(ExecutablePath, @"\A[A-Za-z]:\\") &&
              ExecutableSha256 is { Length: 64 } && ExecutableSha256.All(char.IsAsciiHexDigit);
    }

    private sealed record Config(bool Enabled, string GatewayUrl, string DeviceId, Host NodeHost,
        Dictionary<string, Pin> Windows);

    internal static NodeMcpSettings? Read(string identityPath, string gatewayUrl, string deviceId)
    {
        var path = Path.Combine(identityPath, "node-mcp.json");
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(identityPath) || !File.Exists(path))
            return null;

        var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(path),
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow });
        if (config is not { Enabled: true } || config.GatewayUrl != gatewayUrl || config.DeviceId != deviceId ||
            string.IsNullOrWhiteSpace(deviceId) || !Uri.TryCreate(gatewayUrl, UriKind.Absolute, out var gateway) ||
            !(gateway.Scheme == "wss" || gateway.Scheme == "ws" && gateway.IsLoopback))
            return null;

        if (config.NodeHost?.Mcp?.Servers is not { Count: > 0 and <= 8 } servers || config.Windows is null)
            throw new InvalidDataException();

        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> aliases = new(StringComparer.OrdinalIgnoreCase);
        List<NodeMcpServer> active = [];
        foreach (var (name, entry) in servers)
        {
            if (entry is { Enabled: false })
                continue;
            if (entry?.ToolFilter?.Include is null || !config.Windows.TryGetValue(name, out var pin) || pin is null)
                throw new InvalidDataException();
            var server = new NodeMcpServer(name, entry.Url, pin.ProtectedBearer, entry.ToolFilter.Include,
                pin.ProcessId, pin.StartedUtcTicks, pin.ExecutablePath, pin.ExecutableSha256);
            active.Add(server);
            if (server.Endpoint is not { IsAbsoluteUri: true, Scheme: "http", Host: "127.0.0.1",
                    UserInfo: "", Query: "", Fragment: "", Port: > 0 } ||
                string.IsNullOrWhiteSpace(server.Name) || !Regex.IsMatch(server.Name, @"\A[A-Za-z][A-Za-z0-9_-]{0,30}\z") ||
                !pin.IsValid() || !names.Add(server.Name) || string.IsNullOrWhiteSpace(server.ProtectedBearer) ||
                server.AllowTools is not { Length: > 0 and <= 32 })
                throw new InvalidDataException();
            foreach (var tool in server.AllowTools)
            {
                if (string.IsNullOrWhiteSpace(tool) || !Regex.IsMatch(tool, @"\A[A-Za-z][A-Za-z0-9_-]*\z") ||
                    server.Name.Length + tool.Length > 63 || !aliases.Add($"{server.Name}_{tool}"))
                    throw new InvalidDataException();
            }
        }
        return active.Count == 0 ? null : new(true, gatewayUrl, deviceId, active.ToArray());
    }
}

internal sealed class NodeMcpCapability(NodeMcpSettings settings, TimeSpan? callTimeout = null) : INodeCapability
{
    internal const string Command = OpenClaw.Shared.Mcp.McpToolBridge.GatewayMcpCommand;
    public string Category => "mcp";
    public IReadOnlyList<string> Commands { get; } = [Command];
    public bool CanHandle(string command) => command == Command;

    private sealed class Catalog(Dictionary<(string Server, string Tool), object> descriptors,
        Func<object[], CancellationToken, Task<JsonElement>> publish, CancellationToken lifetime)
    {
        private readonly SemaphoreSlim _updates = new(0, 1);
        private bool _withdrawalPending;

        public async Task PublishInitialAsync()
        {
            try { await publish(descriptors.Values.ToArray(), lifetime); }
            finally { _updates.Release(); }
        }

        public CancellationToken Lifetime => lifetime;

        public bool IsActive((string Server, string Tool) target)
        {
            lock (descriptors)
                return !lifetime.IsCancellationRequested && descriptors.ContainsKey(target);
        }

        public async Task<bool> UpdateAsync(CancellationToken token, (string Server, string Tool) target, bool retire = false)
        {
            // Local retirement must survive a canceled wait or a lost Gateway reply.
            if (retire)
            {
                lock (descriptors)
                    _withdrawalPending |= descriptors.Remove(target);
            }
            await _updates.WaitAsync(token);
            try
            {
                object[] snapshot;
                lock (descriptors)
                {
                    if (!_withdrawalPending && !descriptors.ContainsKey(target)) return false;
                    snapshot = descriptors.Values.ToArray();
                }
                var effective = await publish(snapshot, token);
                if (effective.ValueKind != JsonValueKind.Array) return false;
                lock (descriptors)
                {
                    // A catalog only shrinks until the next paired handshake.
                    _withdrawalPending = descriptors.Count != snapshot.Length;
                    if (!descriptors.ContainsKey(target)) return false;
                }
                return effective.EnumerateArray().Any(d => IsApproved(d, target));
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is TimeoutException or OperationCanceledException or IOException or System.Net.WebSockets.WebSocketException)
            {
                // No grant means no dispatch. A pending withdrawal still needs confirmation.
                return false;
            }
            finally
            {
                _updates.Release();
            }
        }

        private static bool IsApproved(JsonElement descriptor, (string Server, string Tool) target) =>
            descriptor.ValueKind == JsonValueKind.Object &&
            Matches(descriptor, "pluginId", "node-mcp") && Matches(descriptor, "command", Command) &&
            Matches(descriptor, "name", $"{target.Server}_{target.Tool}") &&
            descriptor.TryGetProperty("mcp", out var mcp) && mcp.ValueKind == JsonValueKind.Object &&
            Matches(mcp, "server", target.Server) && Matches(mcp, "tool", target.Tool);
    }

    private Catalog? _catalog;

    internal async Task PublishAsync(Func<object[], CancellationToken, Task<JsonElement>> publish, CancellationToken lifetime)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var tools = new Dictionary<(string, string), object>();
        foreach (var server in settings.Servers)
        {
            if (timeout.IsCancellationRequested)
                break;
            try
            {
                await WithClientAsync(server, async (client, secret, ct) =>
                {
                    var list = await client.ListToolsAsync(cancellationToken: ct);
                    foreach (var group in list.GroupBy(t => t.Name, StringComparer.Ordinal))
                    {
                        if (!server.AllowTools.Contains(group.Key, StringComparer.Ordinal) || group.Count() != 1)
                            continue;
                        var tool = group.Single().ProtocolTool;
                        if (!VisibleToModel(tool.Meta)) continue;
                        var schema = tool.InputSchema;
                        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("type", out var type) ||
                            type.GetString() != "object" || Encoding.UTF8.GetByteCount(schema.GetRawText()) > 16384 ||
                            ContainsCredential(schema, secret))
                            continue;
                        tools.Add((server.Name, tool.Name), new
                        {
                            pluginId = "node-mcp",
                            name = $"{server.Name}_{tool.Name}",
                            description = tool.Name,
                            parameters = schema.Clone(),
                            command = Command,
                            mcp = new { server = server.Name, tool = tool.Name }
                        });
                    }
                    return true;
                }, timeout.Token);
            }
            catch (Exception) when (!lifetime.IsCancellationRequested)
            {
                continue;
            }
        }
        lifetime.ThrowIfCancellationRequested();
        var catalog = new Catalog(tools, publish, lifetime);
        Volatile.Write(ref _catalog, catalog);
        await catalog.PublishInitialAsync();
    }

    private static bool Matches(JsonElement descriptor, string key, string expected) =>
        descriptor.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() == expected;

    public Task<NodeInvokeResponse> ExecuteAsync(NodeInvokeRequest request) =>
        ExecuteAsync(request, CancellationToken.None);

    public async Task<NodeInvokeResponse> ExecuteAsync(NodeInvokeRequest request, CancellationToken cancellationToken)
    {
        NodeInvokeResponse Fail(string code) => new() { Id = request.Id, ErrorCode = code, Error = code switch
        {
            "INVALID_REQUEST" => "Provide server and tool as strings and optional arguments as a JSON object.",
            "TIMEOUT" => WindowsNodeClient.McpTimeoutMessage,
            "MCP_RESULT_WITHHELD" => "The tool ran but its result was withheld. Check for sensitive or oversized output before retrying.",
            "MCP_TOOL_ERROR" => "Companion could not confirm the MCP call's outcome. Check whether the tool ran before retrying. Verify the local server is running and its process pin and credentials are current.",
            "PERMISSION_DENIED" => "Check the local tool filter and the Gateway accepted catalog.",
            _ => code
        } };
        var args = request.Args;
        if (request.Command != Command || args.ValueKind != JsonValueKind.Object ||
            !args.TryGetProperty("server", out var name) || name.ValueKind != JsonValueKind.String ||
            !args.TryGetProperty("tool", out var tool) || tool.ValueKind != JsonValueKind.String ||
            args.TryGetProperty("arguments", out var input) && input.ValueKind != JsonValueKind.Object)
            return Fail("INVALID_REQUEST");

        var catalog = Volatile.Read(ref _catalog);
        var target = (name.GetString()!, tool.GetString()!);
        if (catalog is null || catalog.Lifetime.IsCancellationRequested)
            return Fail("PERMISSION_DENIED");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, catalog.Lifetime);
        timeout.CancelAfter(callTimeout ?? TimeSpan.FromSeconds(120));
        try
        {
            if (!await catalog.UpdateAsync(timeout.Token, target) ||
                !ReferenceEquals(catalog, Volatile.Read(ref _catalog)))
                return Fail("PERMISSION_DENIED");

            var server = settings.Servers.Single(s => s.Name == target.Item1);
            return await WithClientAsync(server, async (client, secret, ct) =>
            {
                var current = await client.ListToolsAsync(cancellationToken: ct);
                var matches = current.Where(t => t.Name == target.Item2).Take(2).ToArray();
                if (matches.Length != 1 || !VisibleToModel(matches[0].ProtocolTool.Meta))
                {
                    await catalog.UpdateAsync(ct, target, retire: true);
                    return Fail("PERMISSION_DENIED");
                }

                var call = new CallToolRequestParams
                {
                    Name = target.Item2,
                    Arguments = input.ValueKind == JsonValueKind.Object
                        ? input.Deserialize<Dictionary<string, JsonElement>>() : null
                };
                // A concurrent fresh listing may have retired the tool while this list was in flight.
                if (!ReferenceEquals(catalog, Volatile.Read(ref _catalog)) || !catalog.IsActive(target))
                    return Fail("PERMISSION_DENIED");
                var result = await client.CallToolAsync(call, ct);
                foreach (var block in result.Content)
                {
                    block.Meta = null;
                    if (block is EmbeddedResourceBlock embedded)
                        embedded.Resource.Meta = null;
                }
                var payload = JsonSerializer.SerializeToElement(new CallToolResult
                {
                    Content = result.Content,
                    StructuredContent = result.StructuredContent,
                    IsError = result.IsError
                });
                if (ContainsCredential(payload, secret) || Encoding.UTF8.GetByteCount(payload.GetRawText()) > 524288)
                    return Fail("MCP_RESULT_WITHHELD");
                return new NodeInvokeResponse
                {
                    Id = request.Id, Ok = true, Payload = payload,
                    Diagnostic = result.IsError == true ? new(NodeToolErrorCategory.CommandFailed) : null
                };
            }, timeout.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || catalog.Lifetime.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Fail(timeout.IsCancellationRequested ? "TIMEOUT" : "MCP_TOOL_ERROR");
        }
    }

    private static bool ContainsCredential(JsonElement value, string secret) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!.Contains(secret, StringComparison.Ordinal),
        JsonValueKind.Array => value.EnumerateArray().Any(v => ContainsCredential(v, secret)),
        JsonValueKind.Object => value.EnumerateObject().Any(p => p.Name.Contains(secret, StringComparison.Ordinal) ||
            ContainsCredential(p.Value, secret)),
        _ => false
    };

    private sealed class BufferUnknownLengthContentHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is { } content && content.Headers.ContentLength is null)
                await content.LoadIntoBufferAsync(ct);
            return await base.SendAsync(request, ct);
        }
    }

    private static bool VisibleToModel(JsonObject? meta)
    {
        if (meta?["ui"] is not { } ui) return true;
        if (ui is not JsonObject metadata) return false;
        if (!metadata.TryGetPropertyValue("visibility", out var visibility)) return true;
        return visibility is JsonArray audiences && audiences.Any(a =>
            a is JsonValue value && value.TryGetValue<string>(out var audience) && audience == "model");
    }

    private static async Task<T> WithClientAsync<T>(NodeMcpServer server,
        Func<McpClient, string, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        var bytes = ProtectedData.Unprotect(Convert.FromBase64String(server.ProtectedBearer), null, DataProtectionScope.CurrentUser);
        string secret;
        try { secret = Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        if (string.IsNullOrWhiteSpace(secret) || secret.Any(char.IsControl))
            throw new InvalidDataException();

        using var http = new HttpClient(new BufferUnknownLengthContentHandler(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectCallback = (_, token) => NodeMcpPeer.ConnectAsync(server, token)
        }));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = server.Endpoint,
            TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = false,
            MaxReconnectionAttempts = 0
        }, http);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
        return await action(client, secret, ct);
    }
}
