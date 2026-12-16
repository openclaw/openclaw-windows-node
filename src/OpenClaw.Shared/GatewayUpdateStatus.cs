using System.Text.Json;

namespace OpenClaw.Shared;

/// <summary>
/// The Gateway's authoritative update track for its installed OpenClaw runtime.
/// </summary>
public sealed class GatewayUpdateStatus
{
    public string? EffectiveChannel { get; init; }
}

public static class GatewayUpdateStatusParser
{
    /// <summary>
    /// Parses the optional <c>effectiveChannel</c> field from <c>update.status</c>.
    /// Missing or malformed fields remain unverified so callers can fail open.
    /// </summary>
    public static GatewayUpdateStatus Parse(JsonElement payload) => new()
    {
        EffectiveChannel = payload.ValueKind == JsonValueKind.Object &&
                           payload.TryGetProperty("effectiveChannel", out var channel) &&
                           channel.ValueKind == JsonValueKind.String
            ? channel.GetString()
            : null
    };
}

public sealed record GatewayUpdateRunObservation(string RunId, long? UpdatedAtMs, bool IsRunning)
{
    public static GatewayUpdateRunObservation? ParseShutdown(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("updateRunId", out var runId) || runId.ValueKind != JsonValueKind.String ||
            !payload.TryGetProperty("restartExpectedMs", out var restart) ||
            restart.ValueKind != JsonValueKind.Number || !restart.TryGetInt64(out var delay) || delay < 0 ||
            string.IsNullOrWhiteSpace(runId.GetString()))
            return null;

        return new(runId.GetString()!, null, true);
    }

    public static GatewayUpdateRunObservation? Parse(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("runId", out var runId) || runId.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(runId.GetString()) ||
            !payload.TryGetProperty("updatedAtMs", out var updatedAt) ||
            updatedAt.ValueKind != JsonValueKind.Number || !updatedAt.TryGetInt64(out var updatedAtMs) ||
            !payload.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
            return null;

        return status.GetString() switch
        {
            "running" => new(runId.GetString()!, updatedAtMs, true),
            "succeeded" or "failed" or "rolled-back" or "skipped" => new(runId.GetString()!, updatedAtMs, false),
            _ => null
        };
    }
}
