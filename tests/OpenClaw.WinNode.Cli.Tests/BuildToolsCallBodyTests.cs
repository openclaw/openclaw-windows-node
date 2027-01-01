using System.Text;
using System.Text.Json;
using OpenClaw.WinNode.Cli;

namespace OpenClaw.WinNode.Cli.Tests;

public class BuildToolsCallBodyTests
{
    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement;

    private static string ToString((byte[] Buffer, int Length) result)
        => Encoding.UTF8.GetString(result.Buffer, 0, result.Length);

    [Fact]
    public void Produces_jsonrpc_envelope_with_tools_call_method()
    {
        var (buf, len) = CliRunner.BuildToolsCallBody("system.which", Args("{\"bins\":[\"git\"]}"));
        using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, len));
        var root = doc.RootElement;

        Assert.Equal("2.0", root.GetProperty("jsonrpc").GetString());
        Assert.Equal(1, root.GetProperty("id").GetInt32());
        Assert.Equal("tools/call", root.GetProperty("method").GetString());

        var p = root.GetProperty("params");
        Assert.Equal("system.which", p.GetProperty("name").GetString());
        var args = p.GetProperty("arguments");
        Assert.Equal(JsonValueKind.Array, args.GetProperty("bins").ValueKind);
        Assert.Equal("git", args.GetProperty("bins")[0].GetString());
    }

    [Fact]
    public void Produces_jsonrpc_envelope_with_tools_list_method()
    {
        var (buf, len) = CliRunner.BuildToolsListBody();
        using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, len));
        var root = doc.RootElement;

        Assert.Equal("2.0", root.GetProperty("jsonrpc").GetString());
        Assert.Equal(1, root.GetProperty("id").GetInt32());
        Assert.Equal("tools/list", root.GetProperty("method").GetString());
        Assert.False(root.TryGetProperty("params", out _));
    }

    [Fact]
    public void Empty_object_args_round_trip()
    {
        var body = ToString(CliRunner.BuildToolsCallBody("screen.snapshot", Args("{}")));
        using var doc = JsonDocument.Parse(body);
        var args = doc.RootElement.GetProperty("params").GetProperty("arguments");
        Assert.Equal(JsonValueKind.Object, args.ValueKind);
        Assert.Empty(args.EnumerateObject());
    }

    [Fact]
    public void Nested_args_preserve_structure()
    {
        var json = "{\"a\":{\"b\":[1,2,{\"c\":\"d\"}]},\"e\":true,\"f\":null}";
        var body = ToString(CliRunner.BuildToolsCallBody("x.y", Args(json)));
        using var doc = JsonDocument.Parse(body);
        var args = doc.RootElement.GetProperty("params").GetProperty("arguments");
        Assert.Equal("d", args.GetProperty("a").GetProperty("b")[2].GetProperty("c").GetString());
        Assert.True(args.GetProperty("e").GetBoolean());
        Assert.Equal(JsonValueKind.Null, args.GetProperty("f").ValueKind);
    }

    [Fact]
    public void Caller_deadline_matches_http_wait_and_stays_out_of_arguments()
    {
        Assert.Equal(6000, CliRunner.CallerDeadlineMs(1000));
        Assert.Equal(20000, CliRunner.CallerDeadlineMs(15000));
        var now = DateTimeOffset.UnixEpoch.AddSeconds(100);
        Assert.Equal(now.ToUnixTimeMilliseconds() + 6000, CliRunner.CallerDeadlineAtUnixMs(1000, now));

        var body = ToString(CliRunner.BuildToolsCallBody("app.connection.connectSharedToken", Args("{}"), 106000));
        using var doc = JsonDocument.Parse(body);
        var parameters = doc.RootElement.GetProperty("params");
        Assert.Equal(106000, parameters.GetProperty("deadlineAtUnixMs").GetInt64());
        Assert.False(parameters.TryGetProperty("deadlineMs", out _));
        Assert.Empty(parameters.GetProperty("arguments").EnumerateObject());
        Assert.True(CliRunner.ShouldSendSharedTokenDeadline("app.connection.connectSharedToken", endpointIsLoopback: true));
        Assert.False(CliRunner.ShouldSendSharedTokenDeadline("app.connection.connectSharedToken", endpointIsLoopback: false));
        Assert.False(CliRunner.ShouldSendSharedTokenDeadline("system.which", endpointIsLoopback: true));
    }

    [Fact]
    public void Length_matches_actual_payload_size()
    {
        // F-14: the buffer is the underlying MemoryStream array (oversized);
        // only Length bytes are valid. Ensure consumers honor that.
        var (buf, len) = CliRunner.BuildToolsCallBody("x", Args("{}"));
        Assert.True(len > 0);
        Assert.True(buf.Length >= len);
        var s = Encoding.UTF8.GetString(buf, 0, len);
        Assert.EndsWith("}", s);
    }
}
