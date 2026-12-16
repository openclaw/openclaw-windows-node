// Test-only wire observation: allowlist task RPC evidence before persistence; never record auth, device IDs or paths.
using System.Collections.Concurrent;
using System.Text.Json;
using OpenClaw.Shared;

namespace OpenClaw.Tray.UITests;

internal sealed class CombinedTaskTraceClient(string endpoint, string token, string identityPath)
    : OpenClawGatewayClient(endpoint, token, NullLogger.Instance, identityPath: identityPath,
        ignoreStoredDeviceToken: true, persistHandshakeDeviceTokens: false)
{
    private readonly ConcurrentDictionary<string, (string Method, int Sequence)> _requests = new();
    private readonly ConcurrentQueue<object> _trace = new();
    private int _sequence;
    internal int AcceptanceSends;
    internal string? AcceptedKey;
    internal bool HoldAcceptanceReply;
    internal TaskCompletionSource AcceptanceObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource ReleaseAcceptance { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<GenerationBoundSendOutcome> SendRawWithOutcomeAsync(string message, long generation, CancellationToken cancellation)
    {
        using var json = JsonDocument.Parse(message);
        var root = json.RootElement;
        if (root.TryGetProperty("method", out var methodValue) && methodValue.GetString() is { } method
            && method is "taskSuggestions.list" or "taskSuggestions.accept" or "taskSuggestions.dismiss")
        {
            var sequence = Interlocked.Increment(ref _sequence);
            _requests[root.GetProperty("id").GetString()!] = (method, sequence);
            var mode = root.GetProperty("params").TryGetProperty("mode", out var value) ? value.GetString() : null;
            _trace.Enqueue(new { direction = "request", sequence, method, mode, task = method == "taskSuggestions.list" ? null : "T1" });
            if (method == "taskSuggestions.accept") Interlocked.Increment(ref AcceptanceSends);
        }
        return await base.SendRawWithOutcomeAsync(message, generation, cancellation);
    }

    protected override async Task ProcessMessageForConnectionAsync(string message, long generation)
    {
        using var json = JsonDocument.Parse(message);
        var root = json.RootElement;
        if (root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            && _requests.TryRemove(id.GetString()!, out var request))
        {
            var ok = root.TryGetProperty("ok", out var success) && success.ValueKind == JsonValueKind.True;
            int? pendingCount = null;
            if (root.TryGetProperty("payload", out var payload))
            {
                if (request.Method == "taskSuggestions.list" && payload.TryGetProperty("suggestions", out var rows)) pendingCount = rows.GetArrayLength();
                if (request.Method == "taskSuggestions.accept" && ok) AcceptedKey = payload.GetProperty("key").GetString();
            }
            _trace.Enqueue(new { direction = "response", sequence = request.Sequence, method = request.Method, ok, pendingCount,
                task = request.Method == "taskSuggestions.list" ? null : "T1", session = request.Method == "taskSuggestions.accept" && ok ? "S2" : null });
            if (request.Method == "taskSuggestions.accept")
            {
                AcceptanceObserved.TrySetResult();
                // A real Gateway reply already arrived. Pause only delivery to the consumer so native Starting can paint.
                if (HoldAcceptanceReply) await ReleaseAcceptance.Task;
            }
        }
        await base.ProcessMessageForConnectionAsync(message, generation);
    }

    internal Task SaveTraceAsync(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
    {
        schema = 1,
        qualification = "Actual native-client request/compiled-Gateway response observations. Allowlisted fields only; T1/S2 are per-run pseudonyms. Acceptance reply delivery held only for Starting capture.",
        acceptanceSends = AcceptanceSends,
        frames = _trace.ToArray()
    }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
