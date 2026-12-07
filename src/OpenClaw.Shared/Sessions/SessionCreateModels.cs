namespace OpenClaw.Shared;

/// <summary>Parameters for creating a distinct gateway session.</summary>
public sealed class SessionCreateRequest
{
    public string? Key { get; init; }
    public string? AgentId { get; init; }
    public string? ParentSessionKey { get; init; }
    public bool EmitCommandHooks { get; init; } = true;
    public bool? SucceedsParent { get; init; }
    public bool Fork { get; init; }
    public string? ForkFrom { get; init; }

    /// <summary>
    /// Lets the Gateway deduplicate a retried create (in memory since at least v2026.8.1, durable
    /// receipts since v2026.11.10). Gateways without support reject it as an unexpected property;
    /// a first attempt then retries without it, while a replay reports the rejection instead of
    /// creating again. A replay is settled only by a Gateway answer other than UNAVAILABLE.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>True when this request replays an earlier create whose outcome is unknown.</summary>
    public bool IsReplay { get; init; }
}

/// <summary>Typed result of <c>sessions.create</c>.</summary>
public sealed class SessionCreateResult
{
    public bool Ok { get; init; }
    public string? Key { get; init; }
    public string? SessionId { get; init; }
    public string? Error { get; init; }

    /// <summary>False when the connected gateway does not implement <c>sessions.create</c>.</summary>
    public bool IsSupported { get; init; } = true;

    /// <summary>True when the request may have committed but no terminal response was observed.</summary>
    public bool OutcomeUncertain { get; init; }

    /// <summary>The idempotency key the last attempt sent; null when none was sent.</summary>
    public string? IdempotencyKey { get; init; }
}

/// <summary>Terminal result of <c>sessions.reset</c>.</summary>
public sealed class SessionResetResult
{
    public bool Ok { get; init; }
    public string? Key { get; init; }
    public string? Reason { get; init; }
    public string? Error { get; init; }
}

/// <summary>Terminal result of model-backed <c>sessions.compact</c>.</summary>
public sealed class SessionCompactResult
{
    public bool Ok { get; init; }
    public string? Key { get; init; }
    public bool Compacted { get; init; }
    public string? Reason { get; init; }
    public long? TokensBefore { get; init; }
    public long? TokensAfter { get; init; }
    public string? Error { get; init; }
}
