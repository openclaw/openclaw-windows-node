using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace OpenClaw.Shared;

public enum ConnectionStatus
{
    Disconnected,
    Connecting,
    Connected,
    Error
}

public enum PairingStatus
{
    Unknown,
    Pending,    // Connected but awaiting approval
    Paired,     // Approved with device token
    Rejected    // Pairing was rejected
}

public enum PairingApprovalKind
{
    Unknown,
    DevicePair,
    NodePair
}

public class PairingStatusEventArgs : EventArgs
{
    public PairingStatus Status { get; }
    public string DeviceId { get; }
    public string? Message { get; }
    public string? RequestId { get; }
    public PairingApprovalKind ApprovalKind { get; }
    
    public PairingStatusEventArgs(
        PairingStatus status,
        string deviceId,
        string? message = null,
        string? requestId = null,
        PairingApprovalKind approvalKind = PairingApprovalKind.Unknown)
    {
        Status = status;
        DeviceId = deviceId;
        Message = message;
        RequestId = requestId;
        ApprovalKind = approvalKind;
    }
}

public enum ActivityKind
{
    Idle,
    Job,
    Exec,
    Read,
    Write,
    Edit,
    Search,
    Browser,
    Message,
    Tool
}

public class AgentActivity
{
    public string SessionKey { get; set; } = "";
    public bool IsMain { get; set; }
    public ActivityKind Kind { get; set; } = ActivityKind.Idle;
    public string State { get; set; } = "";
    public string ToolName { get; set; } = "";
    public string Label { get; set; } = "";

    public string Glyph => Kind switch
    {
        ActivityKind.Exec => "💻",
        ActivityKind.Read => "📄",
        ActivityKind.Write => "✍️",
        ActivityKind.Edit => "📝",
        ActivityKind.Search => "🔍",
        ActivityKind.Browser => "🌐",
        ActivityKind.Message => "💬",
        ActivityKind.Tool => "🛠️",
        ActivityKind.Job => "⚡",
        _ => ""
    };

    public string DisplayText => Kind == ActivityKind.Idle
        ? ""
        : $"{(IsMain ? "Main" : "Sub")} · {Glyph} {Label}";
}

public class OpenClawNotification
{
    public string Title { get; set; } = "";
    public string Message { get; set; } = "";
    public string? FullMessage { get; set; }
    public string Type { get; set; } = "";
    public bool IsChat { get; set; } = false; // True if from chat response

    // Structured metadata (populated by gateway when available)
    public string? Channel { get; set; }   // e.g. telegram, email, chat
    public string? Agent { get; set; }     // agent name/identifier
    public string? Intent { get; set; }    // normalized intent (reminder, build, alert)
    public string[]? Tags { get; set; }    // free-form routing tags

    /// <summary>
    /// The session key associated with this notification (e.g. the chat session
    /// that produced an assistant response). Used by toast activation to open
    /// the specific session instead of the default/main session.
    /// </summary>
    public string? SessionKey { get; set; }
}

/// <summary>
/// A user-defined notification categorization rule.
/// </summary>
public class UserNotificationRule
{
    public string Pattern { get; set; } = "";
    public bool IsRegex { get; set; }
    public string Category { get; set; } = "info";
    public bool Enabled { get; set; } = true;
}

public class ChannelHealth
{
    public string Name { get; set; } = "";
    public string Status { get; set; } = "unknown";
    public bool IsLinked { get; set; }
    public string? Error { get; set; }
    public string? AuthAge { get; set; }
    public string? Type { get; set; }

    // FrozenSet gives O(1) case-insensitive lookup with no per-call allocation;
    // these sets are never mutated after startup so FrozenSet is the correct choice.
    private static readonly FrozenSet<string> s_healthyStatuses =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "ok", "connected", "running", "active", "ready" }
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> s_intermediateStatuses =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "stopped", "idle", "paused", "configured", "pending", "connecting", "reconnecting" }
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Returns true if the given status string represents a healthy/running channel.
    /// Use this instead of inline status checks to keep the healthy-status set consistent.
    /// </summary>
    public static bool IsHealthyStatus(string? status) =>
        status is not null && s_healthyStatuses.Contains(status);

    /// <summary>
    /// Returns true if the given status string represents an intermediate (not yet healthy, not error) state.
    /// </summary>
    public static bool IsIntermediateStatus(string? status) =>
        status is not null && s_intermediateStatuses.Contains(status);
}

public static class ChannelHealthParser
{
    public static ChannelHealth[] Parse(JsonElement channels)
    {
        if (channels.ValueKind != JsonValueKind.Object)
            return [];

        var healthList = new List<ChannelHealth>();
        foreach (var prop in channels.EnumerateObject())
        {
            var ch = new ChannelHealth { Name = prop.Name };
            var val = prop.Value;

            var isRunning = TryGetBool(val, "running");
            var isConfigured = TryGetBool(val, "configured");
            var isLinked = TryGetBool(val, "linked");
            var probeOk = val.TryGetProperty("probe", out var probe) && TryGetBool(probe, "ok");
            var hasError = val.TryGetProperty("lastError", out var lastError) && lastError.ValueKind != JsonValueKind.Null;

            ch.IsLinked = isLinked;
            if (val.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String)
                ch.Status = status.GetString() ?? "unknown";
            else if (hasError)
                ch.Status = "error";
            else if (isRunning)
                ch.Status = "running";
            else if (isConfigured && (probeOk || isLinked))
                ch.Status = "ready";
            else if (isConfigured && !hasError)
                ch.Status = "ready";
            else
                ch.Status = "not configured";

            ch.Error = GetString(val, "error") ?? GetString(val, "lastError");
            ch.AuthAge = GetString(val, "authAge");
            ch.Type = GetString(val, "type");

            healthList.Add(ch);
        }

        return healthList.ToArray();
    }

    private static bool TryGetBool(JsonElement parent, string property) =>
        parent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? GetString(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        return value.GetString();
    }
}

public sealed class SessionWorktreeInfo
{
    public string? Id { get; set; }
    public string? Branch { get; set; }
    public string? RepoRoot { get; set; }
}

/// <summary>A <c>sessions.changed</c> push: its <c>reason</c>, <c>sessionKey</c>, and owning <c>agentId</c>, each null when absent.</summary>
public sealed record SessionListChange(string? Reason, string? SessionKey, string? AgentId = null,
    bool TranscriptInvalidated = false, string? SessionId = null);

/// <summary>Assignable session owner projected by the Gateway (<c>owner.actor</c>).</summary>
public sealed record SessionOwnerInfo(string Type, string? Id, string? Label);
/// <summary>Public detail-row provider review. Continuation remains a separate Gateway action.</summary>
public sealed record SessionProviderReviewInfo(string Id, string RunId, string? Explanation,
    string? ContinuationMessage, bool CanContinue);

public class SessionInfo
{
    /// <summary>Defensive copy so a snapshot handed to a SessionsUpdated subscriber does not
    /// alias the live tracked instance (whose fields are mutated in place under _sessionsLock).</summary>
    public SessionInfo Clone()
    {
        var copy = (SessionInfo)MemberwiseClone();
        if (copy.Worktree is { } w)
            copy.Worktree = new SessionWorktreeInfo
            {
                Id = w.Id, Branch = w.Branch, RepoRoot = w.RepoRoot,
            };
        return copy;
    }

    public string Key { get; set; } = "";
    /// <summary>True when an authoritative Gateway session roster returned this row, so the
    /// Gateway has it stored. Rows tracked only from job or tool events remain false.</summary>
    public bool IsGatewayListed { get; set; }
    public bool IsMain { get; set; }
    internal bool IsMainResolved { get; set; }
    public string? Label { get; set; }
    public string Status { get; set; } = "unknown";
    public string? Model { get; set; }
    public string? Channel { get; set; }
    public string? DisplayName { get; set; }
    public string? DerivedTitle { get; set; }
    public string? Provider { get; set; }
    public string? Subject { get; set; }
    public string? Room { get; set; }
    public string? Space { get; set; }
    public string? ChatType { get; set; }
    public string? Classification { get; set; }
    public string? AgentId { get; set; }
    public string? AccountId { get; set; }
    public string? PeerKind { get; set; }
    public bool? IsBackground { get; set; }
    public string? OriginLabel { get; set; }
    public SessionWorktreeInfo? Worktree { get; set; }
    public string? ExecNode { get; set; }
    /// <summary>Gateway execution placement (worker/device). Null for local sessions or older Gateways.</summary>
    public OpenClaw.Shared.Systems.SessionPlacementInfo? Placement { get; set; }
    public string? ParentSessionKey { get; set; }
    public int? SpawnDepth { get; set; }
    public string? SessionId { get; set; }
    public string? ThinkingLevel { get; set; }
    public string? ReasoningLevel { get; set; }
    public string? ReasoningDefault { get; set; }
    public ThinkingContext? ThinkingContext { get; set; }
    public ThinkingContext? ThinkingDefaults { get; set; }
    public string? VerboseLevel { get; set; }
    /// <summary>Session fast-mode override as a wire word (<c>on</c>, <c>off</c>, <c>auto</c>); null inherits.</summary>
    public string? FastMode { get; set; }
    /// <summary>Gateway row kind: <c>direct</c>, <c>group</c>, <c>global</c> or <c>unknown</c>.</summary>
    public string? Kind { get; set; }
    /// <summary>User-defined organization group (gateway <c>category</c>); null is ungrouped.</summary>
    public string? Category { get; set; }
    /// <summary>Named session tint (<c>red</c> ... <c>cyan</c>); null or unknown has no tint.</summary>
    public string? Color { get; set; }
    /// <summary>Session icon: a named glyph id or a self-contained SVG data URL; null uses the default.</summary>
    public string? Icon { get; set; }
    public SessionOwnerInfo? Owner { get; set; }
    /// <summary>Cloud-worker placement state; null or <c>local</c> means the session runs on the Gateway.</summary>
    public string? PlacementState { get; set; }
    public string? PlacementRecoveryAction { get; set; }
    public long? ArchivedAt { get; set; }
    public string? ArchiveReason { get; set; }
    public string? LastRunError { get; set; }
    public bool SystemSent { get; set; }
    public bool AbortedLastRun { get; set; }
    /// <summary>
    /// Gateway-provided liveness for the session's current run. Null means an
    /// older Gateway did not provide the field, so callers may use legacy status.
    /// </summary>
    public bool? HasActiveRun { get; set; }
    /// <summary>Supplied child-run liveness. Omitted on older Gateways.</summary>
    public bool? HasActiveSubagentRun { get; set; }
    /// <summary>Gateway's latest child run state, when available (for example, <c>paused</c>).</summary>
    public string? SubagentRunState { get; set; }
    /// <summary>Current background exec count, omitted when none are running or by older Gateways.</summary>
    public int? BackgroundProcessCount { get; set; }
    public SessionProviderReviewInfo? ProviderReview { get; set; }
    public bool Pinned { get; set; }
    public long? PinnedAt { get; set; }
    public bool Unread { get; set; }
    public long? MarkedUnreadAt { get; set; }
    /// <summary>Gateway session creation time (Unix ms). Write-once upstream; compact/sparse
    /// rows may omit it, so a missing value means "not projected", not "cleared".</summary>
    public long? CreatedAt { get; set; }
    public bool Archived { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long TotalTokens { get; set; }
    public long ContextTokens { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? CurrentActivity { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime LastSeen { get; set; } = DateTime.UtcNow;
    public string? LastRunId { get; set; }
    public double? RuntimeMs { get; set; }
    public long? EndedAt { get; set; }

    public string DisplayText
    {
        get
        {
            // Build directly with string interpolation to avoid List<string> + Join allocations.
            // Max 3 segments: prefix [· Channel] [· Activity|Status]
            var prefix = IsMain ? "Main" : "Sub";
            var hasChannel = !string.IsNullOrEmpty(Channel);
            var tail = !string.IsNullOrEmpty(CurrentActivity)
                ? CurrentActivity
                : (!string.IsNullOrEmpty(Status) && Status != "unknown" && Status != "active" ? Status : null);

            if (hasChannel && tail != null) return $"{prefix} · {Channel} · {tail}";
            if (hasChannel)                return $"{prefix} · {Channel}";
            if (tail != null)              return $"{prefix} · {tail}";
            return prefix;
        }
    }

    public string RichDisplayText
    {
        get
        {
            var title = SessionDisplayResolver.Resolve(this).Title;

            // Fixed-size array avoids List<string> allocation; at most 9 detail slots.
            var details = new string?[9];
            int n = 0;
            if (!string.IsNullOrWhiteSpace(Channel))
                details[n++] = Channel!;
            if (!string.IsNullOrWhiteSpace(Model))
                details[n++] = Model!;
            var ctx = ContextSummaryShort;
            if (!string.IsNullOrWhiteSpace(ctx))
                details[n++] = $"{ctx} ctx";
            if (!string.IsNullOrWhiteSpace(ThinkingLevel))
                details[n++] = $"think {ThinkingLevel}";
            if (!string.IsNullOrWhiteSpace(VerboseLevel))
                details[n++] = $"verbose {VerboseLevel}";
            if (SystemSent)
                details[n++] = "system";
            if (AbortedLastRun)
                details[n++] = "aborted";
            if (!string.IsNullOrWhiteSpace(CurrentActivity))
                details[n++] = CurrentActivity!;
            else if (!string.IsNullOrWhiteSpace(Status) && Status != "unknown" && Status != "active")
                details[n++] = Status;

            return n == 0 ? title : $"{title} · {string.Join(" · ", details, 0, n)}";
        }
    }

    public string AgeText => ModelFormatting.FormatAge(UpdatedAt ?? LastSeen);

    public string ContextSummaryShort
    {
        get
        {
            if (TotalTokens <= 0 || ContextTokens <= 0) return "";
            return $"{ModelFormatting.FormatLargeNumber(TotalTokens)}/{ModelFormatting.FormatLargeNumber(ContextTokens)}";
        }
    }
    
    /// <summary>Gets a shortened, user-friendly version of the session key.</summary>
    public string ShortKey
    {
        get => SessionDisplayResolver.Resolve(this).Title;
    }

}

public class GatewayUsageInfo
{
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long TotalTokens { get; set; }
    public double CostUsd { get; set; }
    public int RequestCount { get; set; }
    public string? Model { get; set; }
    public string? ProviderSummary { get; set; }

    public string DisplayText
    {
        get
        {
            // Avoid allocating a List<string> + string.Join: accumulate up to 4 nullable
            // string slots and build the result with a single switch expression.
            string? p0 = TotalTokens > 0
                ? $"Tokens: {ModelFormatting.FormatLargeNumber(TotalTokens)}"
                : null;
            string? p1 = CostUsd > 0
                ? "$" + CostUsd.ToString("F2", CultureInfo.InvariantCulture)
                : null;
            string? p2 = RequestCount > 0
                ? $"{RequestCount} requests"
                : null;
            string? p3 = !string.IsNullOrEmpty(Model) ? Model : null;

            // If all four are null, fall back to ProviderSummary or "No usage data".
            if (p0 is null && p1 is null && p2 is null && p3 is null)
                return string.IsNullOrEmpty(ProviderSummary) ? "No usage data" : ProviderSummary!;

            // Pack non-null slots into a fixed-size array and join — one allocation.
            var parts = new string?[4];
            int n = 0;
            if (p0 is not null) parts[n++] = p0;
            if (p1 is not null) parts[n++] = p1;
            if (p2 is not null) parts[n++] = p2;
            if (p3 is not null) parts[n++] = p3;
            return string.Join(" · ", parts, 0, n);
        }
    }

}

public class GatewayUsageWindowInfo
{
    public string Label { get; set; } = "";
    public double UsedPercent { get; set; }
    public DateTime? ResetAt { get; set; }
}

public class GatewayUsageProviderInfo
{
    public string Provider { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? Plan { get; set; }
    public string? Error { get; set; }
    public List<GatewayUsageWindowInfo> Windows { get; set; } = new();
}

public class GatewayUsageStatusInfo
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public List<GatewayUsageProviderInfo> Providers { get; set; } = new();
}

public class GatewayCostUsageTotalsInfo
{
    public long Input { get; set; }
    public long Output { get; set; }
    public long CacheRead { get; set; }
    public long CacheWrite { get; set; }
    public long TotalTokens { get; set; }
    public double TotalCost { get; set; }
    public int MissingCostEntries { get; set; }
}

public class GatewayCostUsageDayInfo
{
    public string Date { get; set; } = "";
    public long Input { get; set; }
    public long Output { get; set; }
    public long CacheRead { get; set; }
    public long CacheWrite { get; set; }
    public long TotalTokens { get; set; }
    public double TotalCost { get; set; }
    public int MissingCostEntries { get; set; }
}

public class GatewayCostUsageInfo
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public int Days { get; set; }
    public GatewayCostUsageTotalsInfo Totals { get; set; } = new();
    public List<GatewayCostUsageDayInfo> Daily { get; set; } = new();
}

public class SessionPreviewItemInfo
{
    public string Role { get; set; } = "";
    public string Text { get; set; } = "";
}

public class SessionPreviewInfo
{
    public string Key { get; set; } = "";
    public string Status { get; set; } = "unknown";
    public List<SessionPreviewItemInfo> Items { get; set; } = new();
}

public class SessionsPreviewPayloadInfo
{
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public List<SessionPreviewInfo> Previews { get; set; } = new();
}

public class SessionCommandResult
{
    public string Method { get; set; } = "";
    public bool Ok { get; set; }
    public string? Key { get; set; }
    public bool? Deleted { get; set; }
    public bool? Compacted { get; set; }
    public int? Kept { get; set; }
    public string? Reason { get; set; }
    public string? Error { get; set; }
}

public enum GatewayNodeApprovalState
{
    Unknown,
    Approved,
    PendingApproval,
    PendingReapproval,
    Unapproved
}

public class GatewayNodeInfo
{
    public string NodeId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Mode { get; set; } = "";
    public string Status { get; set; } = "unknown";
    public string? Platform { get; set; }
    public DateTime? LastSeen { get; set; }
    public bool IsOnline { get; set; }
    public int CapabilityCount { get; set; }
    public int CommandCount { get; set; }
    public List<string> Capabilities { get; set; } = new();
    public List<string> Commands { get; set; } = new();
    public List<string> DisabledCommands { get; set; } = new();
    public Dictionary<string, bool> Permissions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // node.list keeps approved/effective surfaces separate from declarations
    // awaiting approval. Never merge pending declarations into the fields above.
    public GatewayNodeApprovalState ApprovalState { get; set; }
    public string? PendingRequestId { get; set; }
    public List<string> PendingDeclaredCapabilities { get; set; } = new();
    public List<string> PendingDeclaredCommands { get; set; } = new();
    public Dictionary<string, bool> PendingDeclaredPermissions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // Older gateways only expose declaredCommands. Keep them visible here
    // without treating them as approved/effective or pending declarations.
    public List<string> UnverifiedDeclaredCommands { get; set; } = new();

    // Identity / hardware (from gateway NodeListNode schema)
    public string? Version { get; set; }
    public string? CoreVersion { get; set; }
    public string? UiVersion { get; set; }
    public string? ClientId { get; set; }
    public string? ClientMode { get; set; }
    public string? DeviceFamily { get; set; }
    public string? ModelIdentifier { get; set; }
    public string? RemoteIp { get; set; }
    public string? PathEnv { get; set; }

    /// <summary>Latest host statistics the node reported (<c>node.list</c> <c>hostStats</c>).</summary>
    public OpenClaw.Shared.Systems.NodeHostStats? HostStats { get; set; }

    // Timestamps and state
    public DateTime? ConnectedAt { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public string? LastSeenReason { get; set; }

    // True when the node is in the gateway's paired set (regardless of current
    // connection state). Distinct from IsOnline — a paired node can be offline.
    public bool IsPaired { get; set; }

    // True when the gateway provided an explicit displayName/name/label.
    // False when the parser had to fall back to shortId or nodeId. UI surfaces
    // (e.g. the rename dialog) use this to distinguish "the user gave this
    // node a name" from "we showed the id because there was nothing better".
    public bool HasExplicitDisplayName { get; set; }

    public string ShortId => NodeId.Length <= 12 ? NodeId : NodeId[..12] + "…";

    public string DisplayText
    {
        get
        {
            var name = string.IsNullOrWhiteSpace(DisplayName) ? ShortId : DisplayName;
            var status = IsOnline ? "online" : (string.IsNullOrWhiteSpace(Status) ? "offline" : Status);
            return $"{name} · {status}";
        }
    }

    public string DetailText
    {
        get
        {
            // Fixed-size accumulator (up to 5 slots) avoids a heap List on every render.
            var slots = new string?[5];
            int count = 0;
            if (!string.IsNullOrWhiteSpace(Mode))    slots[count++] = Mode!;
            if (!string.IsNullOrWhiteSpace(Platform)) slots[count++] = Platform!;
            if (CommandCount > 0)    slots[count++] = $"{CommandCount} cmd";
            if (CapabilityCount > 0) slots[count++] = $"{CapabilityCount} cap";
            if (LastSeen.HasValue)   slots[count++] = $"seen {FormatAge(LastSeen.Value)}";
            return count == 0 ? "no details" : string.Join(" · ", slots, 0, count);
        }
    }

    private static string FormatAge(DateTime timestampUtc) => ModelFormatting.FormatAge(timestampUtc);
}

/// <summary>
/// Result of a <c>node.rename</c> request to the gateway.
/// </summary>
/// <param name="Success">True when the gateway accepted the rename and persisted it.</param>
/// <param name="NodeId">Node id the gateway returned; same as the requested id on success.</param>
/// <param name="DisplayName">Updated display name as persisted by the gateway.</param>
/// <param name="ErrorMessage">Gateway-supplied or transport-derived error description; null on success.</param>
public sealed record NodeRenameResult(
    bool Success,
    string? NodeId = null,
    string? DisplayName = null,
    string? ErrorMessage = null);

/// <summary>
/// Result of a <c>node.pair.remove</c> request to the gateway.
/// </summary>
/// <param name="Success">True when the gateway accepted the removal.</param>
/// <param name="ErrorMessage">Gateway-supplied or transport-derived error description; null on success.</param>
public sealed record NodeForgetResult(bool Success, string? ErrorMessage = null);

public enum GatewayDiagnosticSeverity
{
    Info,
    Warning,
    Critical
}

public enum GatewayKind
{
    Unknown,
    WindowsNative,
    Wsl,
    MacOverSsh,
    Tailscale,
    RemoteLan,
    Remote
}

public enum TunnelStatus
{
    NotConfigured,
    Stopped,
    Starting,
    Up,
    Restarting,
    Failed
}

public class GatewayTopologyInfo
{
    public GatewayKind DetectedKind { get; set; } = GatewayKind.Unknown;
    public string DisplayName { get; set; } = "Unknown gateway";
    public string GatewayUrl { get; set; } = "";
    public string Host { get; set; } = "";
    public string Transport { get; set; } = "unknown";
    public string Detail { get; set; } = "Gateway topology has not been classified.";
    public bool UsesSshTunnel { get; set; }
    public bool IsLoopback { get; set; }
    public bool IsPlaintextWebSocket { get; set; }
}

public class TunnelCommandCenterInfo
{
    public TunnelStatus Status { get; set; } = TunnelStatus.NotConfigured;
    public string LocalEndpoint { get; set; } = "";
    public string RemoteEndpoint { get; set; } = "";
    public string BrowserProxyLocalEndpoint { get; set; } = "";
    public string BrowserProxyRemoteEndpoint { get; set; } = "";
    public string? Host { get; set; }
    public string? User { get; set; }
    public string? LastError { get; set; }
    public DateTime? StartedAt { get; set; }
}

public class GatewaySelfInfo
{
    public string? ServerVersion { get; set; }
    public string? ConnectionId { get; set; }
    public int? Protocol { get; set; }
    public long? UptimeMs { get; set; }
    public string? AuthMode { get; set; }
    public long? StateVersionPresence { get; set; }
    public long? StateVersionHealth { get; set; }
    public int? PresenceCount { get; set; }
    public int? MaxPayload { get; set; }
    public int? MaxBufferedBytes { get; set; }
    public int? TickIntervalMs { get; set; }
    public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;

    public bool HasAnyDetails =>
        !string.IsNullOrWhiteSpace(ServerVersion) ||
        !string.IsNullOrWhiteSpace(ConnectionId) ||
        Protocol.HasValue ||
        UptimeMs.HasValue ||
        !string.IsNullOrWhiteSpace(AuthMode) ||
        StateVersionPresence.HasValue ||
        StateVersionHealth.HasValue ||
        PresenceCount.HasValue ||
        MaxPayload.HasValue ||
        MaxBufferedBytes.HasValue ||
        TickIntervalMs.HasValue;

    public string VersionText => string.IsNullOrWhiteSpace(ServerVersion)
        ? "unknown"
        : ServerVersion!;

    public string UptimeText => UptimeMs.HasValue
        ? FormatDuration(TimeSpan.FromMilliseconds(Math.Max(0, UptimeMs.Value)))
        : "unknown";

    public static GatewaySelfInfo FromHelloOk(JsonElement payload)
    {
        var info = new GatewaySelfInfo
        {
            Protocol = GetInt(payload, "protocol"),
            LastUpdatedUtc = DateTime.UtcNow
        };

        if (payload.TryGetProperty("server", out var server))
        {
            info.ServerVersion = GetString(server, "version");
            info.ConnectionId = GetString(server, "connId");
        }

        if (payload.TryGetProperty("policy", out var policy))
        {
            info.MaxPayload = GetInt(policy, "maxPayload");
            info.MaxBufferedBytes = GetInt(policy, "maxBufferedBytes");
            info.TickIntervalMs = GetInt(policy, "tickIntervalMs");
        }

        if (payload.TryGetProperty("snapshot", out var snapshot))
        {
            ApplySnapshot(info, snapshot);
        }

        return info;
    }

    public static GatewaySelfInfo FromHealthPayload(JsonElement payload)
    {
        var info = new GatewaySelfInfo
        {
            LastUpdatedUtc = DateTime.UtcNow
        };

        if (payload.TryGetProperty("snapshot", out var snapshot))
            ApplySnapshot(info, snapshot);
        else
            ApplySnapshot(info, payload);

        return info;
    }

    public GatewaySelfInfo Merge(GatewaySelfInfo update)
    {
        return new GatewaySelfInfo
        {
            ServerVersion = update.ServerVersion ?? ServerVersion,
            ConnectionId = update.ConnectionId ?? ConnectionId,
            Protocol = update.Protocol ?? Protocol,
            UptimeMs = update.UptimeMs ?? UptimeMs,
            AuthMode = update.AuthMode ?? AuthMode,
            StateVersionPresence = update.StateVersionPresence ?? StateVersionPresence,
            StateVersionHealth = update.StateVersionHealth ?? StateVersionHealth,
            PresenceCount = update.PresenceCount ?? PresenceCount,
            MaxPayload = update.MaxPayload ?? MaxPayload,
            MaxBufferedBytes = update.MaxBufferedBytes ?? MaxBufferedBytes,
            TickIntervalMs = update.TickIntervalMs ?? TickIntervalMs,
            LastUpdatedUtc = update.LastUpdatedUtc
        };
    }

    private static void ApplySnapshot(GatewaySelfInfo info, JsonElement snapshot)
    {
        info.UptimeMs = GetLong(snapshot, "uptimeMs") ?? info.UptimeMs;
        info.AuthMode = GetString(snapshot, "authMode") ?? info.AuthMode;

        if (snapshot.TryGetProperty("presence", out var presence) &&
            presence.ValueKind == JsonValueKind.Array)
        {
            info.PresenceCount = presence.GetArrayLength();
        }

        if (snapshot.TryGetProperty("stateVersion", out var stateVersion))
        {
            info.StateVersionPresence = GetLong(stateVersion, "presence") ?? info.StateVersionPresence;
            info.StateVersionHealth = GetLong(stateVersion, "health") ?? info.StateVersionHealth;
        }
    }

    private static string? GetString(JsonElement parent, string property)
    {
        return parent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static int? GetInt(JsonElement parent, string property)
    {
        return parent.TryGetProperty(property, out var value) && value.TryGetInt32(out var result)
            ? result
            : null;
    }

    private static long? GetLong(JsonElement parent, string property)
    {
        return parent.TryGetProperty(property, out var value) && value.TryGetInt64(out var result)
            ? result
            : null;
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalDays >= 1)
            return $"{(int)duration.TotalDays}d {duration.Hours}h";
        if (duration.TotalHours >= 1)
            return $"{(int)duration.TotalHours}h {duration.Minutes}m";
        if (duration.TotalMinutes >= 1)
            return $"{(int)duration.TotalMinutes}m {duration.Seconds}s";
        return $"{Math.Max(0, (int)duration.TotalSeconds)}s";
    }
}

public class PortDiagnosticInfo
{
    public string Purpose { get; set; } = "";
    public int Port { get; set; }
    public bool IsLocal { get; set; } = true;
    public bool IsListening { get; set; }
    public int? OwningProcessId { get; set; }
    public string? OwningProcessName { get; set; }
    public string Detail { get; set; } = "";

    public string StatusText => IsListening ? "listening" : "not listening";
}

public class PermissionDiagnosticInfo
{
    public string Name { get; set; } = "";
    public string Status { get; set; } = "review";
    public string Detail { get; set; } = "";
    public string SettingsUri { get; set; } = "";
}

public static class PermissionDiagnostics
{
    public static List<PermissionDiagnosticInfo> BuildDefaultWindowsMatrix()
    {
        return
        [
            new()
            {
                Name = "Camera",
                Status = "review",
                Detail = "Required only for camera.list, camera.snap, and camera.clip.",
                SettingsUri = "ms-settings:privacy-webcam"
            },
            new()
            {
                Name = "Microphone",
                Status = "review",
                Detail = "Required for camera clips with audio and for stt.transcribe speech-to-text capture.",
                SettingsUri = "ms-settings:privacy-microphone"
            },
            new()
            {
                Name = "Location",
                Status = "review",
                Detail = "Required only for location.get.",
                SettingsUri = "ms-settings:privacy-location"
            },
            new()
            {
                Name = "Notifications",
                Status = "review",
                Detail = "Required for system notifications from gateway or node commands.",
                SettingsUri = "ms-settings:notifications"
            },
            new()
            {
                Name = "Screen capture",
                Status = "review",
                Detail = "Required only for screen.snapshot and screen.record; recording remains gateway-policy gated.",
                SettingsUri = "ms-settings:privacy-graphicscaptureprogrammatic"
            },
            new()
            {
                Name = "Broad file system access",
                Status = "optional",
                Detail = "Usually not required. Keep disabled unless a future packaged workflow explicitly needs it.",
                SettingsUri = "ms-settings:privacy-broadfilesystemaccess"
            }
        ];
    }
}

public class GatewayDiagnosticWarning
{
    public GatewayDiagnosticSeverity Severity { get; set; } = GatewayDiagnosticSeverity.Info;
    public string Category { get; set; } = "general";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string? RepairAction { get; set; }
    public string? CopyText { get; set; }
}

public class ChannelCommandCenterInfo
{
    public string Name { get; set; } = "";
    public string Status { get; set; } = "unknown";
    public bool IsLinked { get; set; }
    public string? Error { get; set; }
    public string? AuthAge { get; set; }
    public string? Type { get; set; }
    public bool CanStart { get; set; }
    public bool CanStop { get; set; }

    public static ChannelCommandCenterInfo FromHealth(ChannelHealth health)
    {
        var isHealthy = ChannelHealth.IsHealthyStatus(health.Status);
        var hasName = !string.IsNullOrWhiteSpace(health.Name);
        return new ChannelCommandCenterInfo
        {
            Name = health.Name,
            Status = health.Status,
            IsLinked = health.IsLinked,
            Error = health.Error,
            AuthAge = health.AuthAge,
            Type = health.Type,
            CanStart = hasName && !isHealthy,
            CanStop = hasName && isHealthy
        };
    }
}

public class NodeCapabilityHealthInfo
{
    public string NodeId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? Platform { get; set; }
    public bool IsOnline { get; set; }
    public List<string> Capabilities { get; set; } = new();
    public List<string> Commands { get; set; } = new();
    public Dictionary<string, bool> Permissions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public GatewayNodeApprovalState ApprovalState { get; set; }
    public string? PendingRequestId { get; set; }
    public List<string> PendingDeclaredCapabilities { get; set; } = new();
    public List<string> PendingDeclaredCommands { get; set; } = new();
    public Dictionary<string, bool> PendingDeclaredPermissions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> UnverifiedDeclaredCommands { get; set; } = new();
    public List<string> LocalDeclaredCapabilities { get; set; } = new();
    public List<string> LocalDeclaredCommands { get; set; } = new();
    public Dictionary<string, bool> LocalDeclaredPermissions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> SafeApprovedCommands { get; set; } = new();
    public List<string> PrivacySensitiveApprovedCommands { get; set; } = new();
    public List<string> BrowserApprovedCommands { get; set; } = new();
    public List<string> WindowsSpecificApprovedCommands { get; set; } = new();
    public List<string> PermissionBlockedCommands { get; set; } = new();
    public List<string> MissingSafeAllowlistCommands { get; set; } = new();
    public List<string> MissingDangerousAllowlistCommands { get; set; } = new();
    public List<string> MissingBrowserAllowlistCommands { get; set; } = new();
    public List<string> MissingMacParityCommands { get; set; } = new();
    public List<string> DisabledBySettingsCommands { get; set; } = new();
    public List<GatewayDiagnosticWarning> Warnings { get; set; } = new();

    public static NodeCapabilityHealthInfo FromNode(GatewayNodeInfo node)
    {
        var commandSet = new HashSet<string>(node.Commands, StringComparer.OrdinalIgnoreCase);
        var platform = node.Platform ?? "";
        var isWindows = platform.Contains("windows", StringComparison.OrdinalIgnoreCase)
            || platform.Contains("win32", StringComparison.OrdinalIgnoreCase);

        var info = new NodeCapabilityHealthInfo
        {
            NodeId = node.NodeId,
            DisplayName = string.IsNullOrWhiteSpace(node.DisplayName) ? node.ShortId : node.DisplayName,
            Platform = node.Platform,
            IsOnline = node.IsOnline,
            Capabilities = node.Capabilities.ToList(),
            Commands = node.Commands.ToList(),
            ApprovalState = node.ApprovalState,
            PendingRequestId = node.PendingRequestId,
            PendingDeclaredCapabilities = node.PendingDeclaredCapabilities.ToList(),
            PendingDeclaredCommands = node.PendingDeclaredCommands.ToList(),
            PendingDeclaredPermissions = new Dictionary<string, bool>(
                node.PendingDeclaredPermissions,
                StringComparer.OrdinalIgnoreCase),
            UnverifiedDeclaredCommands = node.UnverifiedDeclaredCommands.ToList(),
            DisabledBySettingsCommands = node.DisabledCommands
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            Permissions = new Dictionary<string, bool>(node.Permissions, StringComparer.OrdinalIgnoreCase),
            SafeApprovedCommands = CommandCenterCommandGroups.SafeCompanionCommands
                .Concat(OllamaNodeCommandPolicy.ReadOnlyCommands)
                .Where(commandSet.Contains)
                .ToList(),
            PrivacySensitiveApprovedCommands = CommandCenterCommandGroups.DangerousCommands
                .Where(commandSet.Contains)
                .ToList(),
            BrowserApprovedCommands = CommandCenterCommandGroups.BrowserCommands
                .Where(commandSet.Contains)
                .ToList(),
            WindowsSpecificApprovedCommands = CommandCenterCommandGroups.WindowsSpecificCommands
                .Where(commandSet.Contains)
                .ToList()
        };

        foreach (var command in info.Commands)
        {
            if (!CommandCenterDiagnostics.TryGetCommandPermission(info.Permissions, command, out var allowed) || allowed)
                continue;

            info.PermissionBlockedCommands.Add(command);
            if (CommandCenterCommandGroups.SafeCompanionCommandSet.Contains(command) ||
                OllamaNodeCommandPolicy.ReadOnlyCommandSet.Contains(command))
                info.MissingSafeAllowlistCommands.Add(command);
            else if (CommandCenterCommandGroups.DangerousCommandSet.Contains(command))
                info.MissingDangerousAllowlistCommands.Add(command);
            else if (CommandCenterCommandGroups.BrowserCommandSet.Contains(command))
                info.MissingBrowserAllowlistCommands.Add(command);
        }

        if (isWindows)
        {
            var disabledSet = info.DisabledBySettingsCommands.ToHashSet(StringComparer.OrdinalIgnoreCase);
            info.MissingMacParityCommands = CommandCenterCommandGroups.MacNodeParityCommands
                .Where(command => !commandSet.Contains(command) && !disabledSet.Contains(command))
                .ToList();
        }

        info.Warnings = CommandCenterDiagnostics.BuildNodeWarnings(info);
        return info;
    }

    public static NodeCapabilityHealthInfo FromLocalDeclarations(GatewayNodeInfo node)
    {
        var info = new NodeCapabilityHealthInfo
        {
            NodeId = node.NodeId,
            DisplayName = string.IsNullOrWhiteSpace(node.DisplayName) ? node.ShortId : node.DisplayName,
            Platform = node.Platform,
            IsOnline = node.IsOnline,
            ApprovalState = GatewayNodeApprovalState.Unknown,
            LocalDeclaredCapabilities = node.Capabilities.ToList(),
            LocalDeclaredCommands = node.Commands.ToList(),
            LocalDeclaredPermissions = new Dictionary<string, bool>(
                node.Permissions,
                StringComparer.OrdinalIgnoreCase),
            DisabledBySettingsCommands = node.DisabledCommands
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList()
        };

        info.Warnings = CommandCenterDiagnostics.BuildNodeWarnings(info);
        return info;
    }
}

public class GatewayCommandCenterState
{
    public ConnectionStatus ConnectionStatus { get; set; } = ConnectionStatus.Disconnected;
    public DateTime LastRefresh { get; set; } = DateTime.UtcNow;
    public GatewayTopologyInfo Topology { get; set; } = new();
    public GatewayRuntimeInfo Runtime { get; set; } = new();
    public UpdateCommandCenterInfo Update { get; set; } = new();
    public TunnelCommandCenterInfo? Tunnel { get; set; }
    public GatewaySelfInfo? GatewaySelf { get; set; }
    public List<PortDiagnosticInfo> PortDiagnostics { get; set; } = new();
    public List<PermissionDiagnosticInfo> Permissions { get; set; } = new();
    public List<ChannelCommandCenterInfo> Channels { get; set; } = new();
    public List<SessionInfo> Sessions { get; set; } = new();
    public GatewayUsageInfo? Usage { get; set; }
    public GatewayUsageStatusInfo? UsageStatus { get; set; }
    public GatewayCostUsageInfo? UsageCost { get; set; }
    public List<NodeCapabilityHealthInfo> Nodes { get; set; } = new();
    public List<GatewayDiagnosticWarning> Warnings { get; set; } = new();
    public List<CommandCenterActivityInfo> RecentActivity { get; set; } = new();
}

public class GatewayRuntimeInfo
{
    public string ProcessName { get; set; } = "";
    public int? ProcessId { get; set; }
    public int? Port { get; set; }
    public bool IsSshForward { get; set; }

    public bool HasAnyDetails =>
        !string.IsNullOrWhiteSpace(ProcessName) ||
        ProcessId is > 0 ||
        Port is > 0;

    public string DisplayText
    {
        get
        {
            if (!HasAnyDetails)
                return "unknown";

            var process = string.IsNullOrWhiteSpace(ProcessName) ? "unknown process" : ProcessName;
            var pid = ProcessId is > 0 ? $" (PID {ProcessId})" : "";
            var port = Port is > 0 ? $" on :{Port}" : "";
            var forward = IsSshForward ? " · SSH local forward" : "";
            return $"{process}{pid}{port}{forward}";
        }
    }
}

public class UpdateCommandCenterInfo
{
    public const string AvailableStatus = "Available";
    public const string SkippedByUserDetail = "skipped by user";

    /// <summary>A newer release is known and the user has not chosen to skip it.</summary>
    public bool IsUpdateAvailable =>
        Status == AvailableStatus && !string.Equals(Detail, SkippedByUserDetail, StringComparison.Ordinal);

    public string Status { get; set; } = "Not checked";
    public string CurrentVersion { get; set; } = "unknown";
    public string? LatestVersion { get; set; }
    public DateTime? CheckedAt { get; set; }
    public string? Detail { get; set; }

    public string DisplayText
    {
        get
        {
            var latest = string.IsNullOrWhiteSpace(LatestVersion) ? "" : $" · latest {LatestVersion}";
            var detail = string.IsNullOrWhiteSpace(Detail) ? "" : $" · {Detail}";
            return $"{Status} · current {CurrentVersion}{latest}{detail}";
        }
    }
}

public class CommandCenterActivityInfo
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string Category { get; set; } = "general";
    public string Title { get; set; } = "";
    public string Details { get; set; } = "";
    public string? DashboardPath { get; set; }
    public string? SessionKey { get; set; }
    public string? NodeId { get; set; }
}

public static class CommandCenterCommandGroups
{
    public static readonly string[] SafeCompanionCommands =
    [
        "canvas.present",
        "canvas.hide",
        "canvas.navigate",
        "canvas.eval",
        "canvas.snapshot",
        "canvas.a2ui.push",
        "canvas.a2ui.pushJSONL",
        "canvas.a2ui.reset",
        "camera.list",
        "location.get",
        "screen.snapshot",
        "device.info",
        "device.status"
    ];

    public static readonly FrozenSet<string> SafeCompanionCommandSet =
        SafeCompanionCommands.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static readonly string[] CommonDangerousCommands =
    [
        "camera.snap",
        "camera.clip",
        "screen.record",
        "tts.speak"
    ];

    public static readonly string[] DangerousCommands =
    [
        .. CommonDangerousCommands,
        "tts.status",
        "stt.transcribe",
        "stt.listen",
        "stt.status",
        .. OllamaNodeCommandPolicy.SensitiveCommands
    ];

    public static readonly FrozenSet<string> DangerousCommandSet =
        DangerousCommands.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static readonly string[] BrowserCommands =
    [
        "browser.proxy"
    ];

    public static readonly FrozenSet<string> BrowserCommandSet =
        BrowserCommands.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static readonly string[] WindowsSpecificCommands =
    [
        "system.execApprovals.get",
        "system.execApprovals.set"
    ];

    public static readonly string[] MacNodeParityCommands =
    [
        .. SafeCompanionCommands,
        "camera.snap",
        "camera.clip",
        "screen.record",
        "system.notify",
        "system.run",
        "system.which",
        "browser.proxy"
    ];
}

public static class CommandCenterDiagnostics
{
    private static readonly IReadOnlyDictionary<GatewayDiagnosticSeverity, int> s_severityPriority =
        new Dictionary<GatewayDiagnosticSeverity, int>
        {
            [GatewayDiagnosticSeverity.Critical] = 0,
            [GatewayDiagnosticSeverity.Warning] = 1,
            [GatewayDiagnosticSeverity.Info] = 2
        };

    public static List<GatewayDiagnosticWarning> SortAndDedupeWarnings(IEnumerable<GatewayDiagnosticWarning> warnings) =>
        warnings
            .Where(w => !string.IsNullOrWhiteSpace(w.Title))
            .GroupBy(w => $"{w.Severity}|{w.Category}|{w.Title}|{w.Detail}", StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderBy(w => s_severityPriority[w.Severity])
            .ThenBy(w => w.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(w => w.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static string BuildAllowCommandsRepairCommand(IEnumerable<string> commands)
    {
        var json = "[" + string.Join(",", commands
            .Where(command => !string.IsNullOrWhiteSpace(command))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(command => $"\"{command}\"")) + "]";
        return $"openclaw config set gateway.nodes.allowCommands '{json}'";
    }

    public static string BuildDangerousCommandOptInGuidance(IEnumerable<string> commands)
    {
        var commandList = string.Join(", ", commands
            .Where(command => !string.IsNullOrWhiteSpace(command))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(commandList))
            commandList = "none";

        return string.Join(Environment.NewLine, [
            "Privacy-sensitive OpenClaw command opt-in guidance",
            $"Commands: {commandList}",
            "Leave these commands blocked unless you explicitly want the connected gateway to use this device's camera, microphone, or screen recording surfaces.",
            "If you opt in, add only the exact commands you need to gateway.nodes.allowCommands, then re-approve or re-pair the node so the gateway refreshes its command snapshot.",
            "Do not use wildcards for privacy-sensitive commands."
        ]);
    }

    public static string BuildNodeApprovalRepairCommand(string? pendingRequestId)
    {
        return TryBuildNodeApprovalCommand(pendingRequestId, out var approvalCommand)
            ? approvalCommand
            : "openclaw nodes pending";
    }

    public static string BuildDeviceApprovalRepairCommand(string? pendingRequestId)
    {
        return TryBuildPairingApprovalCommand(
            pendingRequestId,
            "openclaw devices approve",
            out var approvalCommand)
            ? approvalCommand
            : "openclaw devices list";
    }

    public static string BuildUnknownPairingDiscoveryCommands() =>
        string.Join(Environment.NewLine, "openclaw nodes pending", "openclaw devices list");

    public static bool TryBuildNodeApprovalCommand(
        string? pendingRequestId,
        out string approvalCommand) =>
        TryBuildPairingApprovalCommand(
            pendingRequestId,
            "openclaw nodes approve",
            out approvalCommand);

    private static bool TryBuildPairingApprovalCommand(
        string? pendingRequestId,
        string commandPrefix,
        out string approvalCommand)
    {
        var requestId = pendingRequestId?.Trim();
        if (string.IsNullOrEmpty(requestId) ||
            requestId.Length > 128 ||
            !char.IsAsciiLetterOrDigit(requestId[0]) ||
            requestId.Any(character =>
                !char.IsAsciiLetterOrDigit(character) &&
                character is not '.' and not '_' and not ':' and not '-'))
        {
            approvalCommand = "";
            return false;
        }

        approvalCommand = $"{commandPrefix} {requestId}";
        return true;
    }

    public static bool TryGetCommandPermission(
        IReadOnlyDictionary<string, bool> permissions,
        string command,
        out bool allowed)
    {
        allowed = false;
        if (string.IsNullOrWhiteSpace(command))
            return false;

        if (permissions.TryGetValue(command, out allowed))
            return true;

        if (permissions.TryGetValue($"commands.{command}", out allowed))
            return true;

        if (permissions.TryGetValue($"command:{command}", out allowed))
            return true;

        return false;
    }

    public static List<GatewayDiagnosticWarning> BuildTopologyWarnings(
        GatewayTopologyInfo topology,
        TunnelCommandCenterInfo? tunnel)
    {
        var warnings = new List<GatewayDiagnosticWarning>();

        if (topology.DetectedKind == GatewayKind.Unknown)
        {
            warnings.Add(new GatewayDiagnosticWarning
            {
                Severity = GatewayDiagnosticSeverity.Info,
                Category = "topology",
                Title = "Gateway topology is unknown",
                Detail = "The gateway URL could not be classified. Check the configured gateway URL and tunnel settings."
            });
        }

        if (topology.IsPlaintextWebSocket && !topology.IsLoopback)
        {
            warnings.Add(new GatewayDiagnosticWarning
            {
                Severity = GatewayDiagnosticSeverity.Warning,
                Category = "topology",
                Title = "Remote gateway uses plaintext WebSocket",
                Detail = "Non-loopback ws:// gateway URLs should only be used on trusted local networks. Prefer wss:// or an SSH tunnel for remote gateways."
            });
        }

        if (topology.UsesSshTunnel && tunnel is { Status: not TunnelStatus.Up })
        {
            warnings.Add(new GatewayDiagnosticWarning
            {
                Severity = tunnel.Status == TunnelStatus.Failed
                    ? GatewayDiagnosticSeverity.Warning
                    : GatewayDiagnosticSeverity.Info,
                Category = "tunnel",
                Title = tunnel.Status == TunnelStatus.Failed
                    ? "SSH tunnel failed"
                    : "SSH tunnel is not running",
                Detail = string.IsNullOrWhiteSpace(tunnel.LastError)
                    ? "Gateway settings require an SSH tunnel, but the tunnel is not currently up."
                    : tunnel.LastError!
            });
        }

        return warnings;
    }

    public static List<GatewayDiagnosticWarning> BuildNodeWarnings(NodeCapabilityHealthInfo node)
    {
        var warnings = new List<GatewayDiagnosticWarning>();
        var isPendingApproval = node.ApprovalState is
            GatewayNodeApprovalState.PendingApproval or
            GatewayNodeApprovalState.PendingReapproval;
        var hasUnverifiedLocalDeclarations =
            node.LocalDeclaredCapabilities.Count > 0 ||
            node.LocalDeclaredCommands.Count > 0 ||
            node.LocalDeclaredPermissions.Count > 0;
        var hasUnverifiedLegacyDeclarations = node.UnverifiedDeclaredCommands.Count > 0;

        if (!node.IsOnline)
        {
            warnings.Add(new GatewayDiagnosticWarning
            {
                Severity = GatewayDiagnosticSeverity.Warning,
                Category = "node",
                Title = "Node offline",
                Detail = $"{node.DisplayName} is not currently online."
            });
        }

        if (isPendingApproval)
        {
            var isReapproval = node.ApprovalState == GatewayNodeApprovalState.PendingReapproval;
            var hasSafeRequestId = TryBuildNodeApprovalCommand(node.PendingRequestId, out var approvalCommand);
            var repairCommand = hasSafeRequestId ? approvalCommand : "openclaw nodes pending";
            var approvalDetail = isReapproval
                ? $"{node.DisplayName} has changed its declared capabilities, commands, or permissions. Current approved/effective surfaces remain in force until the pending request is approved and the node reconnects."
                : $"{node.DisplayName} is awaiting initial node approval. Pending declarations are not effective until the request is approved and the node reconnects.";
            warnings.Add(new GatewayDiagnosticWarning
            {
                Severity = GatewayDiagnosticSeverity.Warning,
                Category = "pairing",
                Title = isReapproval ? "Node reapproval required" : "Node approval required",
                Detail = hasSafeRequestId
                    ? approvalDetail
                    : $"{approvalDetail} The gateway did not provide a safe request ID to copy. Run openclaw nodes pending to discover the request, then approve it explicitly.",
                RepairAction = hasSafeRequestId ? "Copy approval command" : "Copy pending approvals command",
                CopyText = repairCommand
            });
        }

        if (hasUnverifiedLocalDeclarations)
        {
            warnings.Add(new GatewayDiagnosticWarning
            {
                Severity = GatewayDiagnosticSeverity.Info,
                Category = "node",
                Title = "Local node declarations are unverified",
                Detail = "The gateway did not report this node. Locally declared capabilities, commands, and permissions are shown for troubleshooting only and are not approved/effective surfaces."
            });
        }

        if (hasUnverifiedLegacyDeclarations)
        {
            warnings.Add(new GatewayDiagnosticWarning
            {
                Severity = GatewayDiagnosticSeverity.Info,
                Category = "node",
                Title = "Legacy node declarations are unverified",
                Detail = "This older gateway reported declared commands without identifying approved/effective commands. They remain visible for troubleshooting only and are not approved/effective surfaces."
            });
        }

        if (node.Commands.Count == 0 &&
            !isPendingApproval &&
            !hasUnverifiedLocalDeclarations &&
            !hasUnverifiedLegacyDeclarations)
        {
            warnings.Add(new GatewayDiagnosticWarning
            {
                Severity = GatewayDiagnosticSeverity.Warning,
                Category = "allowlist",
                Title = "No node commands visible",
                Detail = "The gateway did not report any effective commands for this node. It may be unpaired, filtered by policy, or connected to an older gateway."
            });
        }

        if (node.MissingSafeAllowlistCommands.Count > 0)
        {
            var missing = string.Join(", ", node.MissingSafeAllowlistCommands);
            warnings.Add(new GatewayDiagnosticWarning
            {
                Severity = GatewayDiagnosticSeverity.Warning,
                Category = "allowlist",
                Title = "Safe node commands are filtered by gateway policy",
                Detail = $"{missing} {(node.MissingSafeAllowlistCommands.Count == 1 ? "is" : "are")} approved for the node but denied by current gateway permissions. After changing allowCommands, re-approve or re-pair the device if the gateway keeps an older command snapshot.",
                RepairAction = "Copy safe allowlist repair command",
                CopyText = BuildAllowCommandsRepairCommand(CommandCenterCommandGroups.SafeCompanionCommands)
            });
        }

        if (node.PrivacySensitiveApprovedCommands.Count > 0)
        {
            warnings.Add(new GatewayDiagnosticWarning
            {
                Severity = GatewayDiagnosticSeverity.Info,
                Category = "allowlist",
                Title = "Privacy-sensitive commands require explicit opt-in",
                Detail = string.Join(", ", node.PrivacySensitiveApprovedCommands) + " should only be available when explicitly allowed by gateway.nodes.allowCommands.",
                RepairAction = "Copy opt-in guidance",
                CopyText = BuildDangerousCommandOptInGuidance(node.PrivacySensitiveApprovedCommands)
            });
        }

        if (node.MissingDangerousAllowlistCommands.Count > 0)
        {
            var blocked = string.Join(", ", node.MissingDangerousAllowlistCommands);
            warnings.Add(new GatewayDiagnosticWarning
            {
                Severity = GatewayDiagnosticSeverity.Info,
                Category = "allowlist",
                Title = "Privacy-sensitive commands are currently blocked",
                Detail = $"{blocked} {(node.MissingDangerousAllowlistCommands.Count == 1 ? "is" : "are")} approved for the node but denied by current gateway permissions. Leave blocked unless you explicitly want camera, microphone, or screen recording access for this node.",
                RepairAction = "Copy opt-in guidance",
                CopyText = BuildDangerousCommandOptInGuidance(node.MissingDangerousAllowlistCommands)
            });
        }

        if (node.MissingBrowserAllowlistCommands.Count > 0)
        {
            var blocked = string.Join(", ", node.MissingBrowserAllowlistCommands);
            warnings.Add(new GatewayDiagnosticWarning
            {
                Severity = GatewayDiagnosticSeverity.Warning,
                Category = "allowlist",
                Title = "Browser proxy command is filtered by gateway policy",
                Detail = $"{blocked} {(node.MissingBrowserAllowlistCommands.Count == 1 ? "is" : "are")} approved for the node but denied by current gateway permissions. Add the exact browser command and re-approve or re-pair the node if the gateway keeps an older command snapshot.",
                RepairAction = "Copy browser proxy allowlist repair command",
                CopyText = BuildAllowCommandsRepairCommand(node.MissingBrowserAllowlistCommands)
            });
        }

        if (node.DisabledBySettingsCommands.Count > 0)
        {
            warnings.Add(new GatewayDiagnosticWarning
            {
                Severity = GatewayDiagnosticSeverity.Info,
                Category = "settings",
                Title = "Some node capabilities are disabled",
                Detail = string.Join(", ", node.DisabledBySettingsCommands) + " are intentionally not advertised because their capability groups are disabled in Settings."
            });
        }

        if (node.DisabledBySettingsCommands.Contains("browser.proxy", StringComparer.OrdinalIgnoreCase))
        {
            warnings.Add(new GatewayDiagnosticWarning
            {
                Severity = GatewayDiagnosticSeverity.Info,
                Category = "settings",
                Title = "Browser proxy bridge is disabled",
                Detail = "Windows is intentionally not advertising browser.proxy. Enable the Browser proxy bridge in Settings when you want Mac browser-control parity; SSH tunnel mode will also forward the gateway+2 browser-control port.",
                RepairAction = "Copy browser proxy enable guidance",
                CopyText = "Open Settings > Advanced (Experimental) > Browser proxy bridge, turn it On, save, and reconnect or re-pair if the gateway keeps an older command snapshot. If using SSH tunnel mode, keep the managed tunnel enabled so local gateway port + 2 forwards to remote port + 2."
            });
        }

        if (node.PermissionBlockedCommands.Count > 0 &&
            node.MissingSafeAllowlistCommands.Count == 0 &&
            node.MissingDangerousAllowlistCommands.Count == 0 &&
            node.MissingBrowserAllowlistCommands.Count == 0)
        {
            warnings.Add(new GatewayDiagnosticWarning
            {
                Severity = GatewayDiagnosticSeverity.Info,
                Category = "allowlist",
                Title = "Some node commands are filtered",
                Detail = string.Join(", ", node.PermissionBlockedCommands) + " are approved for the node but denied by current gateway permissions."
            });
        }

        if (node.MissingMacParityCommands.Contains("browser.proxy", StringComparer.OrdinalIgnoreCase))
        {
            warnings.Add(new GatewayDiagnosticWarning
            {
                Severity = GatewayDiagnosticSeverity.Info,
                Category = "parity",
                Title = "Browser proxy host not available",
                Detail = "browser.proxy requires a compatible local browser control host on the gateway port + 2. Command Center checks that host before browser control is expected to work."
            });
        }

        return warnings;
    }
}

public static class GatewayTopologyClassifier
{
    public static GatewayTopologyInfo Classify(
        string? gatewayUrl,
        bool useSshTunnel,
        string? sshHost = null,
        int sshLocalPort = 0,
        int sshRemotePort = 0)
    {
        var normalized = GatewayUrlHelper.NormalizeForWebSocket(gatewayUrl);
        Uri.TryCreate(normalized, UriKind.Absolute, out var uri);
        var host = uri?.Host ?? "";
        var isLoopback = IsLoopbackHost(host);
        var isPlaintext = uri?.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase) == true;

        if (useSshTunnel)
        {
            var tunnelHost = sshHost?.Trim() ?? "";
            var detail = string.IsNullOrWhiteSpace(tunnelHost)
                ? "SSH tunnel is enabled but the remote host is not configured."
                : $"Local port {FormatPort(sshLocalPort)} forwards to {tunnelHost}:{FormatPort(sshRemotePort)}.";

            return new GatewayTopologyInfo
            {
                DetectedKind = string.IsNullOrWhiteSpace(tunnelHost) ? GatewayKind.Unknown : GatewayKind.MacOverSsh,
                DisplayName = string.IsNullOrWhiteSpace(tunnelHost) ? "SSH tunnel incomplete" : "Mac over SSH",
                GatewayUrl = BuildLocalTunnelUrl(sshLocalPort),
                Host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host,
                Transport = "ssh tunnel",
                Detail = detail,
                UsesSshTunnel = true,
                IsLoopback = true,
                IsPlaintextWebSocket = true
            };
        }

        if (uri == null || string.IsNullOrWhiteSpace(host))
        {
            return new GatewayTopologyInfo
            {
                DetectedKind = GatewayKind.Unknown,
                DisplayName = "Unknown gateway",
                GatewayUrl = gatewayUrl?.Trim() ?? "",
                Host = "",
                Transport = "unknown",
                Detail = "Gateway URL is missing or invalid.",
                UsesSshTunnel = false,
                IsLoopback = false,
                IsPlaintextWebSocket = false
            };
        }

        var kind = ClassifyHost(host, isLoopback);
        return new GatewayTopologyInfo
        {
            DetectedKind = kind,
            DisplayName = GetDisplayName(kind),
            GatewayUrl = GatewayUrlHelper.SanitizeForDisplay(normalized),
            Host = host,
            Transport = GetTransport(kind, uri.Scheme),
            Detail = BuildDetail(kind, host, uri.Scheme),
            UsesSshTunnel = false,
            IsLoopback = isLoopback,
            IsPlaintextWebSocket = isPlaintext
        };
    }

    private static GatewayKind ClassifyHost(string host, bool isLoopback)
    {
        if (isLoopback)
            return GatewayKind.WindowsNative;

        if (IsWslHost(host))
            return GatewayKind.Wsl;

        if (IsTailscaleHost(host))
            return GatewayKind.Tailscale;

        if (IsPrivateLanHost(host))
            return GatewayKind.RemoteLan;

        return GatewayKind.Remote;
    }

    private static bool IsLoopbackHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        return IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
    }

    private static bool IsWslHost(string host) =>
        host.Equals("wsl", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".wsl", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("wsl.localhost", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".wsl.localhost", StringComparison.OrdinalIgnoreCase);

    private static bool IsTailscaleHost(string host)
    {
        if (host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!IPAddress.TryParse(host, out var address))
            return false;

        var bytes = address.GetAddressBytes();
        return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
            bytes[0] == 100 &&
            bytes[1] is >= 64 and <= 127;
    }

    private static bool IsPrivateLanHost(string host)
    {
        if (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!host.Contains('.', StringComparison.Ordinal) && !IPAddress.TryParse(host, out _))
            return true;

        if (!IPAddress.TryParse(host, out var address))
            return false;

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;

        return bytes[0] == 10 ||
            (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
            (bytes[0] == 192 && bytes[1] == 168);
    }

    private static string GetDisplayName(GatewayKind kind) => kind switch
    {
        GatewayKind.WindowsNative => "Windows native",
        GatewayKind.Wsl => "WSL",
        GatewayKind.MacOverSsh => "Mac over SSH",
        GatewayKind.Tailscale => "Tailscale",
        GatewayKind.RemoteLan => "Remote LAN",
        GatewayKind.Remote => "Remote",
        _ => "Unknown gateway"
    };

    private static string GetTransport(GatewayKind kind, string scheme) => kind switch
    {
        GatewayKind.Wsl => $"{scheme} via WSL",
        GatewayKind.Tailscale => $"{scheme} over tailnet",
        GatewayKind.RemoteLan => $"{scheme} over LAN",
        GatewayKind.Remote => $"{scheme} remote",
        _ => scheme
    };

    private static string BuildDetail(GatewayKind kind, string host, string scheme) => kind switch
    {
        GatewayKind.WindowsNative => $"Loopback gateway at {host} using {scheme}. WSL detection will refine this later if needed.",
        GatewayKind.Wsl => $"WSL gateway at {host} using {scheme}.",
        GatewayKind.Tailscale => $"Tailnet gateway at {host}.",
        GatewayKind.RemoteLan => $"LAN/private gateway at {host}.",
        GatewayKind.Remote => $"Remote gateway at {host}.",
        _ => "Gateway topology has not been classified."
    };

    private static string BuildLocalTunnelUrl(int localPort) =>
        localPort > 0 ? $"ws://127.0.0.1:{localPort}" : "ws://127.0.0.1";

    private static string FormatPort(int port) => port > 0 ? port.ToString(CultureInfo.InvariantCulture) : "?";
}

/// <summary>Shared display-formatting helpers used by model classes.</summary>
public static class ModelFormatting
{
    /// <summary>
    /// Formats a UTC timestamp as a human-readable age string.
    /// Examples: "just now", "5m ago", "12h ago", "3d ago", "2026-03-12".
    /// Public so all UI surfaces share one canonical formatter — divergent
    /// thresholds between callers can otherwise show the same timestamp as
    /// "1d ago" in one place and "36h ago" in another for the same node.
    /// </summary>
    public static string FormatAge(DateTime timestampUtc)
    {
        var delta = DateTime.UtcNow - timestampUtc;
        // Clock skew between gateway host and local machine can produce
        // timestamps slightly in the future. Treat those as "just now".
        if (delta < TimeSpan.Zero) return "just now";
        if (delta.TotalSeconds < 60) return "just now";
        if (delta.TotalMinutes < 60) return $"{(int)delta.TotalMinutes}m ago";
        if (delta.TotalHours < 48) return $"{(int)delta.TotalHours}h ago";
        if (delta.TotalDays < 30) return $"{(int)delta.TotalDays}d ago";
        // For very old timestamps the relative form loses meaning; show
        // an absolute local date instead.
        return timestampUtc.ToLocalTime().ToString("yyyy-MM-dd");
    }

    /// <summary>
    /// Formats a large integer with K/M suffix for compact display (e.g. 1500 → "1.5K", 2_000_000 → "2.0M").
    /// </summary>
    internal static string FormatLargeNumber(long n)
    {
        if (n >= 1_000_000) return (n / 1_000_000.0).ToString("F1", CultureInfo.InvariantCulture) + "M";
        if (n >= 1_000) return (n / 1_000.0).ToString("F1", CultureInfo.InvariantCulture) + "K";
        return n.ToString();
    }
}

// ── Agent Events ──

/// <summary>
/// Chat content broadcast by the gateway via "chat" or "session.message".
/// Content may reconcile a transcript independently of live turn admission;
/// only an explicit final state is a terminal message.
/// </summary>
public class ChatMessageInfo
{
    /// <summary>Source-supplied transcript facts. Never use presentation fallback for run admission.</summary>
    public ChatMessagePresentation Presentation { get; set; } = new();
    public const string SilentAssistantDirective = "NO_REPLY";

    public static bool IsSilentAssistantDirective(string? role, string? text) =>
        string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(text?.Trim(), SilentAssistantDirective, StringComparison.OrdinalIgnoreCase);

    /// <summary>Session this message belongs to (e.g. "main").</summary>
    public string SessionKey { get; set; } = "";

    /// <summary>Optional run identity from the live chat event payload, not the message ID.</summary>
    public string? RunId { get; set; }

    /// <summary>Explicit append-stream replacement, scoped by the live event's run identity.</summary>
    public bool ReplacesStreamText { get; set; }

    /// <summary>A persisted session.message update, not admission of a live response.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsTranscriptSnapshot { get; set; }

    /// <summary>The physical session attached to a persisted transcript snapshot.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? TranscriptSessionId { get; set; }

    /// <summary>The run ID stamped on a saved transcript row, without display fallbacks.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? PersistedRunId { get; set; }

    /// <summary>An idle transcript snapshot can trigger a history read, not complete the run.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool TranscriptIdleHint { get; set; }

    /// <summary>Set by synchronous chat consumers when this frame must not produce a notification.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsNotificationSuppressed { get; private set; }

    /// <summary>
    /// Suppresses the parser's subsequent notification without changing other
    /// consumers' delivery. Suppression is monotonic for this received frame.
    /// </summary>
    public void SuppressNotification() => IsNotificationSuppressed = true;

    /// <summary>"user", "assistant", "system", etc.</summary>
    public string Role { get; set; } = "";

    /// <summary>Full text content of the message.</summary>
    public string Text { get; set; } = "";

    /// <summary>
    /// Structured tool call/result blocks retained from array-valued message
    /// content so native clients can correlate inputs with outputs.
    /// </summary>
    public IReadOnlyList<ChatToolContentInfo> ToolContent { get; set; } =
        Array.Empty<ChatToolContentInfo>();

    /// <summary>
    /// Ordered text, tool, and media blocks retained from message content.
    /// Flat <see cref="Text"/> and <see cref="ToolContent"/> remain populated for
    /// compatibility with consumers that do not need block-level chronology.
    /// </summary>
    public IReadOnlyList<ChatMessageContentPartInfo> ContentParts { get; set; } =
        Array.Empty<ChatMessageContentPartInfo>();

    /// <summary>
    /// Optional gateway-assigned message state. "final" indicates a complete
    /// terminal message; absent or other values indicate intermediate state.
    /// </summary>
    public string? State { get; set; }

    /// <summary>True when the message represents a final (non-streaming) state.</summary>
    public bool IsFinal => string.Equals(State, "final", StringComparison.OrdinalIgnoreCase);

    public bool IsTerminal => IsFinal ||
        string.Equals(State, "error", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(State, "aborted", StringComparison.OrdinalIgnoreCase);

    /// <summary>A supplied display override replaces the live tail, including when it is empty.</summary>
    public bool HasDisplayContentOverride { get; set; }
    public bool Yielded { get; set; }
    public string? ErrorMessage { get; set; }

    /// <summary>Unix epoch milliseconds when the gateway logged this message (0 if unknown).</summary>
    public long Ts { get; set; }

    /// <summary>
    /// Optional cumulative input (prompt) token count for the turn this
    /// message belongs to, when the gateway includes a <c>usage</c> block on
    /// the chat event payload. <c>null</c> when not reported (deltas usually
    /// don't carry this; the final summary or lifecycle event does).
    /// </summary>
    public int? InputTokens { get; set; }

    /// <summary>Optional cumulative output token count.</summary>
    public int? OutputTokens { get; set; }

    /// <summary>
    /// Optional total response token count (input + output, surfaced as
    /// <c>R&lt;n&gt;</c> in the assistant footer).
    /// </summary>
    public int? ResponseTokens { get; set; }

    /// <summary>
    /// Optional percentage of model context window consumed (0–100), shown as
    /// <c>23% ctx</c> in the footer.
    /// </summary>
    public int? ContextPercent { get; set; }

    /// <summary>Gateway-assigned unique message ID from the <c>__openclaw.id</c> field.</summary>
    public string? OpenClawId { get; set; }

    /// <summary>Whether the Gateway clipped this message's display projection.</summary>
    public bool OutputTruncated { get; set; }

    /// <summary>Gateway-supplied display truncation reason, such as <c>display-cap</c>.</summary>
    public string? TruncationReason { get; set; }

    /// <summary>Monotonic sequence number within the session from <c>__openclaw.seq</c>.</summary>
    public int? OpenClawSeq { get; set; }

    /// <summary>Structured gateway message kind from <c>__openclaw.kind</c>.</summary>
    public string? OpenClawKind { get; set; }

    /// <summary>Context token count before a structured compaction boundary.</summary>
    public long? CompactionTokensBefore { get; set; }

    /// <summary>Context token count after a structured compaction boundary.</summary>
    public long? CompactionTokensAfter { get; set; }

    /// <summary>
    /// Stop reason for assistant messages (e.g. "stop", "toolUse", possibly "abort").
    /// Only present on assistant messages in <c>chat.history</c>.
    /// </summary>
    public string? StopReason { get; set; }
}

public enum ChatToolContentKind
{
    Call,
    Result,
}

public enum ChatMessageReadStatus
{
    Available,
    Unsupported,
    NotFound,
    NotVisible,
    Oversized,
}

/// <summary>Availability of a single authenticated, display-projected transcript message.</summary>
public sealed record ChatMessageReadResult(ChatMessageReadStatus Status, ChatMessageInfo? Message = null);

public class ChatToolContentInfo
{
    public ChatToolActivityFacts? ActivityFacts { get; set; }
    public ChatToolContentKind Kind { get; set; }
    public string? CallId { get; set; }
    /// <summary>Recorded call ID of the wrapping tool call (Gateway <c>parentToolCallId</c>); never inferred.</summary>
    public string? ParentCallId { get; set; }
    /// <summary>Durable outer result-message ID, never the tool-call or input-message ID.</summary>
    public string? ResultMessageId { get; set; }
    public bool OutputTruncated { get; set; }
    public string? TruncationReason { get; set; }
    public string ToolName { get; set; } = "tool";
    public JsonElement? Args { get; set; }
    public string? Text { get; set; }
    public bool IsError { get; set; }
    public ChatToolHandoffInput? HandoffInput { get; set; }
    public ChatToolHandoffReceipt? HandoffReceipt { get; set; }
    /// <summary>Line-count facts from the result's <c>details</c>, when it carried them.</summary>
    public ChatToolResultDiffFacts? ResultDiffFacts { get; set; }
}

public enum ChatMessageContentPartKind
{
    Text,
    Tool,
    Media,
    Reasoning,
}

public class ChatMessageContentPartInfo
{
    public ChatMessageContentPartKind Kind { get; set; }
    public string? Text { get; set; }
    public ChatToolContentInfo? Tool { get; set; }
    public ChatMediaContentInfo? Media { get; set; }
    public string? Phase { get; set; }
    public string? TextSignatureId { get; set; }

    /// <summary>
    /// The caption of speech Gateway history merged into an assistant reply: an <c>input_text</c> block after the
    /// reply's own text, in a message with a Gateway id and speech audio after that text.
    /// </summary>
    public bool IsSpeechCaption { get; set; }

    // Source shape, independent of whether history could identify this run as a caption.
    internal bool IsInputTextOnly { get; set; }
}

/// <summary>
/// Optional source facts used by native transcript reconciliation and presentation.
/// For example, a commentary block can retain its phase without becoming a final reply.
/// This record does not grant run ownership or authorization.
/// </summary>
public sealed record ChatMessagePresentation(
    string? Phase = null,
    string? RunId = null,
    string? MessageId = null,
    string? BlockId = null,
    bool TurnBoundary = false,
    string? SteerTargetRunId = null,
    string? ProvenanceKind = null,
    string? SourceTool = null,
    string? SourceSessionKey = null,
    string? JobId = null,
    string? ProvenanceRunId = null,
    string? AutomationKind = null,
    string? AutomationJobId = null,
    string? AutomationRunId = null,
    string? MirrorOrigin = null,
    bool RunTerminal = false,
    string? StopReason = null,
    bool Interrupted = false,
    bool VoiceTranscript = false,
    string? StreamItemId = null,
    string? SenderSession = null,
    string? SenderAgentId = null,
    string? SenderLabel = null,
    string? SourceRole = null,
    bool IsImported = false,
    ChatSkillChangeNotice? SkillChanges = null,
    bool LegacySkillNotice = false,
    ChatModelFallbackNotice? ModelFallback = null,
    ChatRunFailureNotice? RunFailure = null,
    string? PluginSteeringName = null,
    ChatTranscriptPosition? TranscriptPosition = null)
{
    /// <summary>
    /// True when the Gateway marked this row as a typed transcript notice that clients render
    /// outside assistant answer ownership, even when the row carries no display text.
    /// </summary>
    public bool HasStructuredNotice =>
        RunFailure is not null || SkillChanges is not null || LegacySkillNotice || ModelFallback is not null;

    public bool IsIndependent =>
        ProvenanceKind == "inter_session" && SourceTool == "sessions_send" ||
        ProvenanceKind == "internal_system" && SourceTool == "cron" &&
            !string.IsNullOrEmpty(JobId) && !string.IsNullOrEmpty(ProvenanceRunId) &&
            !string.IsNullOrEmpty(SourceSessionKey) ||
        AutomationKind == "cron" && !string.IsNullOrWhiteSpace(AutomationJobId) &&
            !string.IsNullOrWhiteSpace(AutomationRunId);

    public bool EndsInFailure => Interrupted || StopReason == "error";
}

/// <summary>
/// Gateway transcript order from <c>__openclaw.transcriptPosition</c>. <see cref="RawSeq"/> keeps counting
/// across reset rows within one <see cref="Source"/>, unlike the history page's <c>seq</c>.
/// </summary>
public sealed record ChatTranscriptPosition(string Source, long RawSeq);

/// <summary>A learned-skill change reported by the Skill Workshop plugin notice.</summary>
public enum ChatSkillChangeAction
{
    Created,
    Updated,
    Archived,
    Restored,
}

public sealed record ChatSkillChange(string Name, ChatSkillChangeAction Action, string? Summary = null);

/// <summary>
/// Skill Workshop <c>skills-changed</c> plugin notice. <see cref="RunId"/> identifies the background
/// review whose changes <c>skills.workshop.undo</c> reverts as one unit.
/// </summary>
public sealed record ChatSkillChangeNotice(string AgentId, string RunId, IReadOnlyList<ChatSkillChange> Skills)
{
    public bool Equals(ChatSkillChangeNotice? other) =>
        other is not null && AgentId == other.AgentId && RunId == other.RunId && Skills.SequenceEqual(other.Skills);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(AgentId);
        hash.Add(RunId);
        foreach (var skill in Skills)
            hash.Add(skill);
        return hash.ToHashCode();
    }
}

/// <summary>Transcript-only model fallback fact; it never changes the selected model.</summary>
public sealed record ChatModelFallbackNotice(
    string RunId,
    string FromModel,
    string ToModel,
    string? Reason = null,
    bool Restored = false);

/// <summary>Diagnostic run-failure row owned by the settled run, not by a model attempt.</summary>
public sealed record ChatRunFailureNotice(
    string RunId,
    string Summary,
    string? CauseProvider = null,
    string? FailoverReason = null);

/// <summary>Result of <c>skills.workshop.undo</c>; the Gateway's <c>already-undone</c> also reports <see cref="Undone"/>.</summary>
public enum SkillWorkshopUndoStatus
{
    Undone,
    Unsupported,
}

public enum ChatMediaContentKind
{
    Image,
    Audio,
    Video,
    File,
    Unknown,
}

public enum ChatMediaPlaybackMode
{
    Native,
    Transcode,
}

public enum ChatMediaContentSource
{
    Structured,
    LegacyDirective,
    Unavailable,
}

/// <summary>
/// Typed assistant media metadata retained from the Gateway protocol. Legacy
/// Gateway sources are transient transport references and must never be
/// displayed, logged, persisted, or passed to local file APIs.
/// </summary>
public sealed class ChatMediaContentInfo
{
    public ChatMediaContentKind Kind { get; set; }
    public ChatMediaContentSource Source { get; set; }
    public string? Type { get; set; }
    public string? MimeType { get; set; }
    public string? FileName { get; set; }
    public string? ArtifactId { get; set; }
    public string? AgentId { get; set; }
    public string? Url { get; set; }
    public string? OpenUrl { get; set; }
    public string? Alt { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public long? SizeBytes { get; set; }
    public double? DurationSeconds { get; set; }
    public ChatMediaPlaybackMode? Playback { get; set; }

    internal string? GatewaySource { get; set; }

    /// <summary>
    /// Validated <c>data:image/...;base64,</c> payload carried inline by the Gateway
    /// (for example <c>input_image</c> reply blocks). It is decoded locally and must
    /// never be fetched, displayed, logged, or persisted.
    /// </summary>
    internal string? InlineDataUrl { get; set; }

    /// <summary>Compares media identity and content without exposing private legacy transport references.</summary>
    public bool HasSameContent(ChatMediaContentInfo other) =>
        Kind == other.Kind &&
        Source == other.Source &&
        Type == other.Type &&
        MimeType == other.MimeType &&
        FileName == other.FileName &&
        ArtifactId == other.ArtifactId &&
        AgentId == other.AgentId &&
        Url == other.Url &&
        OpenUrl == other.OpenUrl &&
        Alt == other.Alt &&
        Width == other.Width &&
        Height == other.Height &&
        SizeBytes == other.SizeBytes &&
        DurationSeconds == other.DurationSeconds &&
        Playback == other.Playback &&
        GatewaySource == other.GatewaySource &&
        InlineDataUrl == other.InlineDataUrl;
}

/// <summary>
/// Result of a <c>chat.history</c> RPC: the full transcript for a session.
/// The gateway already applies display normalization (strips delivery
/// directive tags, tool-call XML, control tokens, silent NO_REPLY entries,
/// reasoning-flagged payloads, and oversized messages) so consumers can
/// render the messages directly.
/// </summary>
public class ChatHistoryInfo
{
    public string? OlderCursor { get; set; }
    public bool HasMore { get; set; }
    /// <summary>The Gateway invalidated the paging snapshot; reload history rather than treating it as exhausted.</summary>
    public bool WindowReset { get; set; }
    /// <summary>Immutable session UUID assigned by the gateway.</summary>
    public string? SessionId { get; set; }

    /// <summary>Session key the history was requested for (e.g. "main").</summary>
    public string SessionKey { get; set; } = "";

    /// <summary>Ordered transcript messages (oldest first).</summary>
    public IReadOnlyList<ChatMessageInfo> Messages { get; set; } = Array.Empty<ChatMessageInfo>();

    /// <summary>
    /// Run still streaming when history was read. Present only while
    /// <c>sessionInfo</c> reports that run active, so a session opened mid-run
    /// can show its working state, partial answer, and recent progress.
    /// </summary>
    public ChatInFlightRunInfo? InFlightRun { get; set; }
    public ChatHistoryTerminalRun? TerminalRun { get; set; }
}

/// <summary>Explicit same-session idle run observation from a history response, not a cached session row.</summary>
public sealed record ChatHistoryTerminalRun(string RunId, string State, string? ErrorMessage = null,
    bool HasNoQueuedInputs = false)
{
    public bool LegacyQueueAppearsEmpty { get; init; }
}

/// <summary>Gateway cursor or canonical message boundary, fenced to the loaded session instance.</summary>
public sealed record ChatHistoryPageRequest(string? Cursor, string SessionId, string? MessageId = null);

/// <summary>Bounded <c>chat.history</c> snapshot of a run still in progress.</summary>
public sealed class ChatInFlightRunInfo
{
    public string RunId { get; init; } = "";

    /// <summary>Assistant text buffered for the run so far.</summary>
    public string Text { get; init; } = "";

    public long? StartedAtMs { get; init; }

    /// <summary>Retained progress events (tools, status, commentary) for <see cref="RunId"/>.</summary>
    public IReadOnlyList<AgentEventInfo> Events { get; init; } = Array.Empty<AgentEventInfo>();
}

/// <summary>Raw agent event from gateway broadcast.</summary>
public class AgentEventInfo
{
    public string RunId { get; set; } = "";
    public int Seq { get; set; }
    public string Stream { get; set; } = "";
    public double Ts { get; set; }
    public JsonElement Data { get; set; }
    public string? SessionKey { get; set; }
    public string? Summary { get; set; }

    public DateTime Timestamp => DateTimeOffset.FromUnixTimeMilliseconds((long)Ts).LocalDateTime;

    public string FormattedTime => Timestamp.ToString("HH:mm:ss.fff");

    /// <summary>Resolved event kind — for "item" stream events, uses data.kind instead.</summary>
    public string ResolvedStream
    {
        get
        {
            var s = Stream.ToLowerInvariant();
            if (s == "item" && Data.ValueKind == JsonValueKind.Object &&
                Data.TryGetProperty("kind", out var k))
            {
                return k.GetString()?.ToLowerInvariant() ?? s;
            }
            return s;
        }
    }

    public string StreamUpper => ResolvedStream.ToUpperInvariant();

    /// <summary>Color hex for stream badge (used by UI to create brush).</summary>
    public string BadgeColorHex => ResolvedStream switch
    {
        "tool" => "#FFB45D3A",       // Burnt sienna
        "assistant" => "#FF28A050",   // Green
        "error" => "#FFC83232",       // Red
        "lifecycle" => "#FF3C78C8",   // Blue
        "plan" => "#FF8C50C8",        // Purple
        "approval" => "#FFC8A01E",    // Amber
        "thinking" => "#FF648CB4",    // Steel
        "patch" => "#FF50A0A0",       // Teal
        _ => "#FF646464"              // Gray
    };

    /// <summary>Human-readable summary extracted from event data.</summary>
    public string SummaryLine
    {
        get
        {
            if (!string.IsNullOrEmpty(Summary)) return Summary;
            try
            {
                var s = ResolvedStream;
                if (s == "tool" && Data.ValueKind == JsonValueKind.Object)
                {
                    var name = Data.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var title = Data.TryGetProperty("title", out var ti) ? ti.GetString() : null;
                    var phase = Data.TryGetProperty("phase", out var p) ? p.GetString() : null;
                    var status = Data.TryGetProperty("status", out var st) ? st.GetString() : null;
                    // Prefer title (richer) over just name
                    if (title != null)
                        return phase != null ? $"🔧 {title} ({phase})" : $"🔧 {title}";
                    if (name != null)
                        return phase != null ? $"🔧 {name} ({phase})" : $"🔧 {name}";
                }
                if (s == "assistant" && Data.ValueKind == JsonValueKind.Object)
                {
                    var text = Data.TryGetProperty("text", out var t) ? t.GetString() : null;
                    if (text != null) return text.Length > 300 ? text[..300] + "…" : text;
                }
                if (s == "error" && Data.ValueKind == JsonValueKind.Object)
                {
                    var msg = Data.TryGetProperty("message", out var m) ? m.GetString()
                        : Data.TryGetProperty("error", out var e) ? e.GetString() : null;
                    if (msg != null) return $"❌ {msg}";
                }
                if (s == "lifecycle" && Data.ValueKind == JsonValueKind.Object)
                {
                    var state = Data.TryGetProperty("state", out var st) ? st.GetString()
                        : Data.TryGetProperty("livenessState", out var ls) ? ls.GetString() : null;
                    var phase = Data.TryGetProperty("phase", out var ph) ? ph.GetString() : null;
                    if (state != null)
                        return phase != null ? $"⚡ {state} ({phase})" : $"⚡ {state}";
                }
            }
            // slopwatch-ignore: SW003 Audited non-critical fallback is intentional and the caller preserves safe behavior without this work.
            catch { }
            return "";
        }
    }

    public bool HasSummary => !string.IsNullOrEmpty(SummaryLine);

    /// <summary>Full assistant message text (no truncation), for expanded view.</summary>
    public string? FullAssistantText
    {
        get
        {
            if (ResolvedStream != "assistant" || Data.ValueKind != JsonValueKind.Object) return null;
            try { return Data.TryGetProperty("text", out var t) ? t.GetString() : null; }
            catch { return null; }
        }
    }

    /// <summary>Whether this event is an assistant stream (expanded view shows full text instead of JSON).</summary>
    public bool IsAssistantStream => ResolvedStream == "assistant";

    /// <summary>Whether to show the raw DataJson section. Hidden for streams where SummaryLine is sufficient.</summary>
    public bool ShowDataJson
    {
        get
        {
            var s = ResolvedStream;
            if (s is "assistant" or "error" or "lifecycle") return false;
            return true;
        }
    }

    // UI-only state for expand/collapse (not serialized)
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsExpanded { get; set; }

    private string? _cachedDataJson;

    public string DataJson
    {
        get
        {
            if (_cachedDataJson != null) return _cachedDataJson;
            try
            {
                _cachedDataJson = JsonSerializer.Serialize(Data, JsonSerializerOptionsCache.WriteIndented);
            }
            catch
            {
                _cachedDataJson = Data.ToString() ?? "{}";
            }
            return _cachedDataJson;
        }
    }
}

public sealed class ChatSendResult
{
    public string? RunId { get; init; }
    public string? SessionKey { get; init; }
    public string? Status { get; init; }
    public string? Error { get; init; }
    public bool Cached { get; init; }

    public bool IsTerminalFailure => IsFailureStatus(Status) || !string.IsNullOrWhiteSpace(Error);

    public static bool IsFailureStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
            return false;

        return status.Equals("failed", StringComparison.OrdinalIgnoreCase)
            || status.Equals("failure", StringComparison.OrdinalIgnoreCase)
            || status.Equals("error", StringComparison.OrdinalIgnoreCase)
            || status.Equals("rejected", StringComparison.OrdinalIgnoreCase)
            || status.Equals("denied", StringComparison.OrdinalIgnoreCase)
            || status.Equals("aborted", StringComparison.OrdinalIgnoreCase)
            || status.Equals("timeout", StringComparison.OrdinalIgnoreCase)
            || status.Equals("cancelled", StringComparison.OrdinalIgnoreCase)
            || status.Equals("canceled", StringComparison.OrdinalIgnoreCase);
    }
}

// ── Node/Device Pairing ──

public class PairingRequest
{
    public string RequestId { get; set; } = "";
    public string NodeId { get; set; } = "";
    public string? DisplayName { get; set; }
    public string? Platform { get; set; }
    public string? Version { get; set; }
    public string? RemoteIp { get; set; }
    public bool IsRepair { get; set; }
    public double Ts { get; set; }

    public DateTime Timestamp => DateTimeOffset.FromUnixTimeMilliseconds((long)Ts).LocalDateTime;

    public string Description
    {
        get
        {
            var lines = new List<string>();
            lines.Add($"Node: {DisplayName ?? NodeId}");
            if (!string.IsNullOrEmpty(Platform)) lines.Add($"Platform: {Platform}");
            if (!string.IsNullOrEmpty(Version)) lines.Add($"Version: {Version}");
            if (!string.IsNullOrEmpty(RemoteIp)) lines.Add($"IP: {RemoteIp}");
            if (IsRepair) lines.Add("Repair: yes");
            return string.Join("\n", lines);
        }
    }
}

public class DevicePairingRequest
{
    public string RequestId { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string? PublicKey { get; set; }
    public string? DisplayName { get; set; }
    public string? Platform { get; set; }
    public string? ClientId { get; set; }
    public string? ClientMode { get; set; }
    public string? Role { get; set; }
    public string[]? Scopes { get; set; }
    public string? RemoteIp { get; set; }
    public bool IsRepair { get; set; }
    public double Ts { get; set; }

    public DateTime Timestamp => DateTimeOffset.FromUnixTimeMilliseconds((long)Ts).LocalDateTime;

    public string Description
    {
        get
        {
            var lines = new List<string>();
            lines.Add($"Device: {DisplayName ?? DeviceId}");
            if (!string.IsNullOrEmpty(Platform)) lines.Add($"Platform: {Platform}");
            if (!string.IsNullOrEmpty(Role)) lines.Add($"Role: {Role}");
            if (Scopes is { Length: > 0 }) lines.Add($"Scopes: {string.Join(", ", Scopes)}");
            if (!string.IsNullOrEmpty(RemoteIp)) lines.Add($"IP: {RemoteIp}");
            if (IsRepair) lines.Add("Repair: yes");
            return string.Join("\n", lines);
        }
    }
}

public class PairingListInfo
{
    public List<PairingRequest> Pending { get; set; } = new();
}

public class DevicePairingListInfo
{
    public List<DevicePairingRequest> Pending { get; set; } = new();
}

// ── Models List ──

public class ModelInfo
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    public string? Provider { get; set; }
    public int? ContextWindow { get; set; }
    public int? ContextTokens { get; set; }
    public bool? Reasoning { get; set; }
    public ThinkingContext? ThinkingContext { get; set; }

    /// <summary>True when the model's provider is configured on the gateway.</summary>
    public bool IsConfigured { get; set; }
    public bool HasConfiguredFlag { get; set; }

    /// <summary>True when the gateway marks this model as the default choice.</summary>
    public bool IsDefault { get; set; }

    /// <summary>
    /// True when the model can be selected/used right now. Defaults to
    /// <c>true</c> so models lists from gateways that don't report availability
    /// are treated as usable. The gateway may report <c>available:false</c> or
    /// <c>unavailable:true</c> to mark a model as not selectable.
    /// </summary>
    public bool IsAvailable { get; set; } = true;

    /// <summary>
    /// True when the model's provider needs authentication/credentials before
    /// it can be used (e.g. an API key has not been configured yet).
    /// </summary>
    public bool RequiresAuth { get; set; }

    /// <summary>
    /// Whether the gateway permits users to select this model manually. Null
    /// preserves the behavior of gateways that do not publish selection policy.
    /// </summary>
    public bool? ManualSelectionAllowed { get; set; }

    public string DisplayName => Name ?? Id;
}

public class ModelsListInfo
{
    public List<ModelInfo> Models { get; set; } = new();
}

// ── Agent Info ──

public class AgentInfo
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    public string? Emoji { get; set; }
    public string? Workspace { get; set; }
    public string? ModelPrimary { get; set; }
    public string DisplayName => Name ?? Id;
}

// ── Presence (connected clients/instances) ──

public class PresenceEntry
{
    public string? Host { get; set; }
    public string? Ip { get; set; }
    public string? Version { get; set; }
    public string? Platform { get; set; }
    public string? DeviceFamily { get; set; }
    public string? ModelIdentifier { get; set; }
    public string? Mode { get; set; }
    public int? LastInputSeconds { get; set; }
    public string? Reason { get; set; }
    public string[]? Tags { get; set; }
    public string? Text { get; set; }
    public long Ts { get; set; }
    public string? DeviceId { get; set; }
    public string[]? Roles { get; set; }
    public string[]? Scopes { get; set; }
    public string? InstanceId { get; set; }

    public string DisplayName => Host ?? DeviceId ?? Ip ?? "Unknown";
    public DateTime Timestamp => DateTimeOffset.FromUnixTimeSeconds(Ts).LocalDateTime;
    public string PlatformLabel => Platform ?? "unknown";
    public string ModeLabel => Mode ?? "unknown";

    public string LastSeenText
    {
        get
        {
            if (LastInputSeconds is not { } secs) return "";
            if (secs < 60) return $"{secs}s ago";
            if (secs < 3600) return $"{secs / 60}m ago";
            return $"{secs / 3600}h ago";
        }
    }
}

// ── Gateway Discovery ──

public class DiscoveredGateway
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? Host { get; set; }
    public int Port { get; set; }
    public string? LanHost { get; set; }
    public string? TailnetDns { get; set; }
    public bool TlsEnabled { get; set; }
    public string? TlsFingerprint { get; set; }

    public string ConnectionUrl => FormatEndpoint(TlsEnabled ? "wss" : "ws");

    public string HttpUrl => FormatEndpoint(TlsEnabled ? "https" : "http");

    /// <summary>
    /// Builds a scheme/host/port URL. IPv6 literals are bracketed. A host that
    /// is not a DNS name or an IP address, or a port outside 1..65535, yields
    /// an empty string so discovery cannot prefill a URL that will not connect.
    /// </summary>
    private string FormatEndpoint(string scheme)
    {
        return TryFormatEndpoint(scheme, Host ?? LanHost, Port, out var url) ? url : "";
    }

    internal static bool TryFormatEndpoint(string scheme, string? host, int port, out string url)
    {
        url = "";
        if (port is < 1 or > 65535 || string.IsNullOrWhiteSpace(host))
            return false;

        if (!TryFormatHost(host, out var authorityHost))
            return false;

        // Keep a numeric zone as %12. Percent-encoding it to %2512 makes
        // Uri.IdnHost report interface 2512, so ClientWebSocket selects the
        // wrong adapter. UriBuilder's escaped host has that effect.
        url = $"{scheme}://{authorityHost}:{port}";
        return Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Port == port;
    }

    private static bool TryFormatHost(string host, out string authorityHost)
    {
        authorityHost = "";
        var trimmed = host.Trim();
        if (trimmed.IndexOfAny([' ', '\t', '\r', '\n', '@', '/', '?', '#', '\\']) >= 0)
            return false;

        var bare = trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']'
            ? trimmed[1..^1]
            : trimmed;
        var zoneAt = bare.IndexOf('%');
        var zone = zoneAt > 0 ? bare[(zoneAt + 1)..] : "";
        if (zoneAt > 0)
            bare = bare[..zoneAt];

        if (IPAddress.TryParse(bare, out var address) &&
            address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (zoneAt > 0 && !IsInterfaceIndex(zone))
                return false;
            authorityHost = BracketIpv6(address, zone);
            return true;
        }

        if (Uri.CheckHostName(trimmed) is UriHostNameType.Dns or UriHostNameType.IPv4)
        {
            authorityHost = trimmed;
            return true;
        }

        return false;
    }

    private static string BracketIpv6(IPAddress address, string? zone = null)
    {
        var literal = address.ToString();
        var percent = literal.IndexOf('%');
        if (percent >= 0)
            literal = literal[..percent];
        if (!string.IsNullOrEmpty(zone))
            literal += "%" + zone;
        return "[" + literal + "]";
    }

    // Windows identifies an IPv6 zone by a nonzero interface index, which
    // IPAddress.ScopeId stores as a 32-bit value. Interface names such as eth0
    // are not resolved there, and zero means no scope.
    private static bool IsInterfaceIndex(string zone) =>
        uint.TryParse(zone, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index != 0;
}
