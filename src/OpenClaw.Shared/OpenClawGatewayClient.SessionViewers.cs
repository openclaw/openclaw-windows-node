using System.Text.Json.Nodes;

namespace OpenClaw.Shared;

// The chat-open signals: sessions.viewers.set (the chats on screen), sessions.viewers.focused (the user focused
// chats on screen) and sessions.newChat.shown (a new chat on screen before it exists). Each sends once on a
// captured connection; their owners decide when. None waits past its deadline or its caller's cancellation,
// even for a frame write already in progress: that frame still finishes on the shared socket, and the outcome
// is unknown.
public partial class OpenClawGatewayClient
{
    /// <summary>
    /// The agent this connection's Gateway gives a chat created without one (hello-ok
    /// <c>snapshot.sessionDefaults.defaultAgentId</c>), which a new chat on the Gateway's default reports;
    /// null before hello-ok, when the Gateway does not say, and when it sets <c>selectionRequired</c>.
    /// </summary>
    public string? DefaultAgentId => SessionDefaults is { SelectionRequired: false } defaults ? defaults.DefaultAgentId : null;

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
    /// Says the user focused the chats of <paramref name="focused"/>, which this connection shows
    /// (<c>sessions.viewers.focused</c>), on <paramref name="connectionEpoch"/>, sending once within the same
    /// deadline as a viewer declaration (<see cref="SessionViewerPresence.RequestTimeout"/>). The parameters are
    /// those of the set: the keys, and the agent only for a key without an <c>agent:</c> prefix. Fails like
    /// <see cref="DeclareSessionViewersAsync"/>: <see cref="NotSupportedException"/> without sending when hello-ok
    /// did not advertise the method, and for an "unknown method" reply.
    /// </summary>
    public async Task ReportSessionViewersFocusedAsync(
        SessionViewerDeclaration focused, long connectionEpoch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(focused);
        if (!SessionViewerFocus.IsAdvertised(this))
            throw new NotSupportedException($"This Gateway does not advertise {SessionViewerFocus.Method}.");

        var parameters = new JsonObject
        {
            ["sessionKeys"] = new JsonArray(focused.SessionKeys.Select(key => (JsonNode?)JsonValue.Create(key)).ToArray()),
        };
        if (focused.AgentId is { } agentId)
            parameters["agentId"] = agentId;
        var request = SendBoundedRequestOnConnectionAsync(
            "sessions.viewers.focused", parameters, connectionEpoch, SessionViewerPresence.RequestTimeout,
            TimeProvider.System, cancellationToken, boundWriteWait: true);
        try
        {
            await request.ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (IsUnknownMethodError(ex.Message))
        {
            throw new NotSupportedException($"This Gateway does not support {SessionViewerFocus.Method}.", ex);
        }
    }

    /// <summary>
    /// Says this connection shows a new chat of <paramref name="target"/> that does not exist yet
    /// (<c>sessions.newChat.shown</c>) on <paramref name="connectionEpoch"/>, sending once within the same
    /// deadline as a viewer declaration (<see cref="SessionViewerPresence.RequestTimeout"/>). Fails like
    /// <see cref="DeclareSessionViewersAsync"/>: <see cref="NotSupportedException"/> without sending when
    /// hello-ok did not advertise the method, and for an "unknown method" reply.
    /// </summary>
    public Task ReportNewChatShownAsync(
        NewChatTarget target, long connectionEpoch, CancellationToken cancellationToken = default) =>
        SendNewChatShownAsync(target, shown: true, connectionEpoch, cancellationToken);

    /// <summary>
    /// Says this connection no longer shows the new chat of <paramref name="target"/> it reported
    /// (<c>sessions.newChat.shown</c> with <c>shown: false</c>, as the web Control UI sends it), so a Gateway does
    /// not start a model load it queued for it. Sends and fails like <see cref="ReportNewChatShownAsync"/>.
    /// </summary>
    public Task ReportNewChatHiddenAsync(
        NewChatTarget target, long connectionEpoch, CancellationToken cancellationToken = default) =>
        SendNewChatShownAsync(target, shown: false, connectionEpoch, cancellationToken);

    private async Task SendNewChatShownAsync(
        NewChatTarget target, bool shown, long connectionEpoch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.AgentId is not { } agentId)
            throw new ArgumentException("Name the Gateway's default agent first (NewChatTarget.WithDefaultAgent).", nameof(target));
        if (!NewChatShown.IsAdvertised(this))
            throw new NotSupportedException($"This Gateway does not advertise {NewChatShown.Method}.");

        var parameters = new JsonObject { ["agentId"] = agentId };
        if (!shown)
            parameters["shown"] = false;
        else if (target.Model is { } model)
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
