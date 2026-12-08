using System.Text.Json.Nodes;

namespace OpenClaw.Shared;

// The chat-open signals: sessions.viewers.set (the chats on screen) and sessions.newChat.shown (a new chat
// on screen before it exists). Both send once on a captured connection; their owners decide when. Neither
// waits past its deadline or its caller's cancellation, even for a frame write already in progress: that
// frame still finishes on the shared socket, and the outcome is unknown.
public partial class OpenClawGatewayClient
{
    /// <summary>
    /// Replaces this connection's viewer declaration (<c>sessions.viewers.set</c>) on
    /// <paramref name="connectionEpoch"/>, sending once under <see cref="SessionViewerPresence.RequestTimeout"/>.
    /// Throws <see cref="NotSupportedException"/> without sending when hello-ok did not advertise the method,
    /// and for an "unknown method" reply. Other failures surface as for any bounded request:
    /// <see cref="GatewayRequestNotSentException"/> when nothing was written,
    /// <see cref="GatewayRequestOutcomeUnknownException"/> when the reply was lost, and
    /// <see cref="InvalidOperationException"/> for a Gateway rejection.
    /// </summary>
    public async Task DeclareSessionViewersAsync(
        SessionViewerDeclaration declaration, long connectionEpoch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        if (!SessionViewerPresence.IsAdvertised(this))
            throw new NotSupportedException($"This Gateway does not advertise {SessionViewerPresence.Method}.");

        var parameters = new JsonObject
        {
            ["sessionKeys"] = new JsonArray(declaration.SessionKeys.Select(key => (JsonNode?)JsonValue.Create(key)).ToArray()),
        };
        if (declaration.AgentId is { } agentId)
            parameters["agentId"] = agentId;
        var request = SendBoundedRequestOnConnectionAsync(
            "sessions.viewers.set", parameters, connectionEpoch, SessionViewerPresence.RequestTimeout,
            TimeProvider.System, cancellationToken, boundWriteWait: true);
        try
        {
            await request.ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (IsUnknownMethodError(ex.Message))
        {
            throw new NotSupportedException($"This Gateway does not support {SessionViewerPresence.Method}.", ex);
        }
    }

    /// <summary>
    /// Says this connection shows a new chat of <paramref name="target"/> that does not exist yet
    /// (<c>sessions.newChat.shown</c>) on <paramref name="connectionEpoch"/>, sending once within the same
    /// deadline as a viewer declaration (<see cref="SessionViewerPresence.RequestTimeout"/>). Fails like
    /// <see cref="DeclareSessionViewersAsync"/>: <see cref="NotSupportedException"/> without sending when
    /// hello-ok did not advertise the method, and for an "unknown method" reply.
    /// </summary>
    public async Task ReportNewChatShownAsync(
        NewChatTarget target, long connectionEpoch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!NewChatShown.IsAdvertised(this))
            throw new NotSupportedException($"This Gateway does not advertise {NewChatShown.Method}.");

        var parameters = new JsonObject { ["agentId"] = target.AgentId };
        if (target.Model is { } model)
            parameters["model"] = model;
        var request = SendBoundedRequestOnConnectionAsync(
            "sessions.newChat.shown", parameters, connectionEpoch, SessionViewerPresence.RequestTimeout,
            TimeProvider.System, cancellationToken, boundWriteWait: true);
        try
        {
            await request.ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (IsUnknownMethodError(ex.Message))
        {
            throw new NotSupportedException($"This Gateway does not support {NewChatShown.Method}.", ex);
        }
    }
}
