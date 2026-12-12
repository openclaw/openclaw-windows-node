// Protocol owner for sessions.viewers.set, the Gateway method a client uses to say which chats it shows.
// The Gateway keeps one replace-set per connection: each declaration replaces the previous one, an
// empty declaration says no chat is shown, and closing the connection forgets it. The Gateway uses it
// for presence ("who has this chat open") and to decide which chat's model to load.
//
// Parameters follow the web Control UI (openclaw/openclaw ui/src/lib/session-viewer-presence.ts) and
// the iOS app (apps/ios/Sources/Chat/IOSChatSessionViewers.swift): unique trimmed keys in ordinal
// order, at most 32, and an agent id only when a key lacks the "agent:" prefix. Gateways before
// 2026.7 do not know the method; send only when hello-ok advertises it (IsAdvertised).
//
// Usage:
//   var declaration = SessionViewerDeclaration.Create([new ViewedChat("agent:main:main", "main")], client.MainSessionKey);
//   if (SessionViewerPresence.IsAdvertised(client) && client.SessionMutationConnectionEpoch is { } epoch)
//       await client.DeclareSessionViewersAsync(declaration, epoch, cancellationToken);

namespace OpenClaw.Shared;

/// <summary>One chat a client shows: its session key and the agent that owns it.</summary>
/// <param name="SessionKey">The session key the chat surface uses.</param>
/// <param name="AgentId">The owning agent; sent only to scope a key without an <c>agent:</c> prefix.</param>
public sealed record ViewedChat(string SessionKey, string? AgentId = null);

/// <summary>
/// The <c>sessions.viewers.set</c> parameters for the chats a connection shows. Two declarations with
/// the same keys and agent compare equal, so an owner can skip resending an unchanged set.
/// </summary>
public sealed class SessionViewerDeclaration : IEquatable<SessionViewerDeclaration>
{
    private const string AgentKeyPrefix = "agent:";
    private const string MainSessionAlias = "main";

    private SessionViewerDeclaration(IReadOnlyList<string> sessionKeys, string? agentId)
    {
        SessionKeys = sessionKeys;
        AgentId = agentId;
    }

    /// <summary>No chat is shown: <c>{"sessionKeys":[]}</c>.</summary>
    public static SessionViewerDeclaration None { get; } = new(Array.Empty<string>(), null);

    /// <summary>Unique trimmed session keys in ordinal order, at most <see cref="SessionViewerPresence.MaxSessionKeys"/>.</summary>
    public IReadOnlyList<string> SessionKeys { get; }

    /// <summary>The agent that scopes keys without an <c>agent:</c> prefix; null when every key is agent-scoped.</summary>
    public string? AgentId { get; }

    public bool IsEmpty => SessionKeys.Count == 0;

    /// <summary>
    /// Builds the declaration for <paramref name="chats"/>. The bare <c>main</c> alias resolves to
    /// <paramref name="mainSessionKey"/> (the hello-ok main session) as the web UI does; blank keys and
    /// keys over the protocol's length limit are left out because the Gateway rejects the whole set.
    /// </summary>
    public static SessionViewerDeclaration Create(IEnumerable<ViewedChat> chats, string? mainSessionKey = null)
    {
        ArgumentNullException.ThrowIfNull(chats);
        var canonicalMain = string.IsNullOrWhiteSpace(mainSessionKey) ? null : mainSessionKey.Trim();
        var agentsByKey = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var chat in chats)
        {
            var key = chat.SessionKey?.Trim();
            if (string.Equals(key, MainSessionAlias, StringComparison.Ordinal) && canonicalMain is not null)
                key = canonicalMain;
            if (string.IsNullOrEmpty(key) || key.Length > SessionViewerPresence.MaxSessionKeyLength)
                continue;
            var agentId = string.IsNullOrWhiteSpace(chat.AgentId) ? null : chat.AgentId.Trim();
            if (!agentsByKey.TryGetValue(key, out var known) || known is null)
                agentsByKey[key] = agentId;
        }
        if (agentsByKey.Count == 0)
            return None;

        var keys = agentsByKey.Keys
            .Order(StringComparer.Ordinal)
            .Take(SessionViewerPresence.MaxSessionKeys)
            .ToArray();
        // The Gateway accepts one agent for the whole set; it only scopes keys without an agent prefix.
        var agent = keys
            .Where(key => !key.StartsWith(AgentKeyPrefix, StringComparison.Ordinal))
            .Select(key => agentsByKey[key])
            .FirstOrDefault(id => id is not null);
        return new SessionViewerDeclaration(keys, agent);
    }

    public bool Equals(SessionViewerDeclaration? other) =>
        other is not null &&
        string.Equals(AgentId, other.AgentId, StringComparison.Ordinal) &&
        SessionKeys.SequenceEqual(other.SessionKeys, StringComparer.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as SessionViewerDeclaration);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(AgentId, StringComparer.Ordinal);
        foreach (var key in SessionKeys)
            hash.Add(key, StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}

/// <summary>Constants and availability for <c>sessions.viewers.set</c>.</summary>
public static class SessionViewerPresence
{
    public const string Method = "sessions.viewers.set";
    /// <summary>gateway-protocol <c>SESSION_VIEWER_PRESENCE_MAX_KEYS</c>.</summary>
    public const int MaxSessionKeys = 32;
    /// <summary>gateway-protocol <c>CHAT_SEND_SESSION_KEY_MAX_LENGTH</c>, the per-key limit of the params schema.</summary>
    public const int MaxSessionKeyLength = 512;
    public const string TimeoutEnvironmentVariable = "OPENCLAW_SESSION_VIEWERS_TIMEOUT_MS";
    // The web UI's deadline for one Gateway request (gateway-client DEFAULT_GATEWAY_REQUEST_TIMEOUT_MS).
    private const int DefaultTimeoutMs = 30_000;
    private const int MinimumTimeoutMs = 1_000;
    private const int MaximumTimeoutMs = 120_000;

    /// <summary>One budget for queueing and the reply of a declaration; <see cref="TimeoutEnvironmentVariable"/> overrides it.</summary>
    public static TimeSpan RequestTimeout =>
        ParseRequestTimeout(Environment.GetEnvironmentVariable(TimeoutEnvironmentVariable));

    internal static TimeSpan ParseRequestTimeout(string? milliseconds) => TimeSpan.FromMilliseconds(
        int.TryParse(milliseconds, out var value)
            ? Math.Clamp(value, MinimumTimeoutMs, MaximumTimeoutMs)
            : DefaultTimeoutMs);

    /// <summary>
    /// True only when the current hello-ok advertises the method. An empty or missing method list is
    /// not support: older Gateways answer an unknown method with an error.
    /// </summary>
    public static bool IsAdvertised(IOperatorGatewayClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.AdvertisedServerMethods.Contains(Method, StringComparer.Ordinal);
    }
}
