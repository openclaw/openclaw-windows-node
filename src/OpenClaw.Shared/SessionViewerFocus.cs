// Protocol owner for sessions.viewers.focused, the Gateway method a client uses to say the user focused a
// window that shows chats this connection already declared (sessions.viewers.set), so a Gateway that manages
// a local model loads that chat's model again: the user returned to it. The Gateway answers at once, runs the
// same preload as for a chat newly added to the set, ignores keys the connection does not show and leaves
// presence as it is. The reply carries no result.
//
// The parameters are those of sessions.viewers.set for the focused window's chats, built the same way
// (SessionViewerDeclaration.Create: unique trimmed keys, the bare "main" alias resolved to the hello-ok main
// session, at most 32, and an agent id only to scope a key without an "agent:" prefix). Gateways without the
// method do not advertise it; send only when hello-ok advertises it (IsAdvertised).
//
// Usage:
//   var focused = SessionViewerDeclaration.Create([new ViewedChat("agent:main:main", "main")], client.MainSessionKey);
//   if (SessionViewerFocus.IsAdvertised(client) && client.SessionMutationConnectionEpoch is { } epoch)
//       await client.ReportSessionViewersFocusedAsync(focused, epoch, cancellationToken);

namespace OpenClaw.Shared;

/// <summary>Constants and availability for <c>sessions.viewers.focused</c>.</summary>
public static class SessionViewerFocus
{
    public const string Method = "sessions.viewers.focused";

    /// <summary>
    /// True only when the current hello-ok advertises the method. An empty or missing method list is not
    /// support: Gateways without it answer an unknown method with an error.
    /// </summary>
    public static bool IsAdvertised(IOperatorGatewayClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.AdvertisedServerMethods.Contains(Method, StringComparer.Ordinal);
    }
}
