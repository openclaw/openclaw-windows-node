// Protocol owner for sessions.newChat.shown, the Gateway method a client uses to say it shows a new chat
// that does not exist yet, so a Gateway that manages a local model can load it before the first message.
// The Gateway answers {} at once and decides itself: it loads nothing for a cloud model, a local model it
// does not manage, or a caller that could not start that chat. The reply carries no result.
//
// Parameters follow the web Control UI (openclaw/openclaw ui/src/pages/new-session/new-chat-preload.ts):
// the agent that would own the chat and, only when the user picked one, the model (provider/model, as
// sessions.create takes it); without a model the Gateway uses the agent's default. A chat that leaves its
// agent to the Gateway names the default agent of the connection it is reported on (WithDefaultAgent).
// Gateways before 2026.12 do not know the method; send only when hello-ok advertises it (IsAdvertised).
//
// Usage:
//   if (NewChatTarget.Create("main", "llama-cpp/qwen3") is { } target && NewChatShown.IsAdvertised(client)
//       && client.SessionMutationConnectionEpoch is { } epoch)
//       await client.ReportNewChatShownAsync(target, epoch, cancellationToken);
//   NewChatTarget.ForGatewayDefaultAgent().WithDefaultAgent(client.DefaultAgentId); // null: nothing to report

namespace OpenClaw.Shared;

/// <summary>
/// The chat a new-chat surface would start: the agent that would own it and the model the user picked, if
/// any. Two targets with the same agent and model compare equal, so an owner can skip resending one.
/// </summary>
public sealed record NewChatTarget
{
    private NewChatTarget(string? agentId, string? model)
    {
        AgentId = agentId;
        Model = model;
    }

    /// <summary>
    /// The agent id, trimmed and never empty; null for a chat that leaves its agent to the Gateway, which is
    /// reported only once <see cref="WithDefaultAgent"/> names the Gateway's default.
    /// </summary>
    public string? AgentId { get; }

    /// <summary>The picked model, trimmed; null for the agent's default.</summary>
    public string? Model { get; }

    /// <summary>
    /// The target for <paramref name="agentId"/> on <paramref name="model"/>, or null without an agent: the
    /// Gateway requires one and the web UI sends nothing then. A blank model means the agent's default.
    /// </summary>
    public static NewChatTarget? Create(string? agentId, string? model = null)
    {
        if (string.IsNullOrWhiteSpace(agentId))
            return null;
        return new NewChatTarget(agentId.Trim(), Normalize(model));
    }

    /// <summary>
    /// A chat that leaves its agent to the Gateway (<c>sessions.create</c> without one) on
    /// <paramref name="model"/>. A blank model means the default agent's default.
    /// </summary>
    public static NewChatTarget ForGatewayDefaultAgent(string? model = null) => new(null, Normalize(model));

    /// <summary>
    /// The target to report on a connection whose Gateway gives a chat without an agent to
    /// <paramref name="defaultAgentId"/>: this target when it names its agent, otherwise the same model on
    /// that agent, or null when the connection does not know one (nothing is reported then).
    /// </summary>
    public NewChatTarget? WithDefaultAgent(string? defaultAgentId) =>
        AgentId is null ? Create(defaultAgentId, Model) : this;

    private static string? Normalize(string? model) => string.IsNullOrWhiteSpace(model) ? null : model.Trim();
}

/// <summary>Constants and availability for <c>sessions.newChat.shown</c>.</summary>
public static class NewChatShown
{
    public const string Method = "sessions.newChat.shown";

    /// <summary>
    /// True only when the current hello-ok advertises the method. An empty or missing method list is not
    /// support: Gateways before 2026.12 answer an unknown method with an error.
    /// </summary>
    public static bool IsAdvertised(IOperatorGatewayClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.AdvertisedServerMethods.Contains(Method, StringComparer.Ordinal);
    }
}
