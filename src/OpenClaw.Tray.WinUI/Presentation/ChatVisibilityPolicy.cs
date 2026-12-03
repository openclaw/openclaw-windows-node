using OpenClaw.Shared;

namespace OpenClawTray.Presentation;

internal static class ChatVisibilityPolicy
{
    public static bool IsChatVisible(bool isShuttingDown, bool workspaceChatVisible) =>
        !isShuttingDown && workspaceChatVisible;

    public static bool IsWorkspaceChatVisible(
        bool isClosed, bool isVisible, bool isMinimized, WorkspacePageId page) =>
        !isClosed && isVisible && !isMinimized && page == WorkspacePageId.Home;

    /// <summary>
    /// The conversation a visible Workspace chat declares as on screen (<c>sessions.viewers.set</c>).
    /// While navigation has asked for a session the composer has not rendered yet, that session is what
    /// the page shows (the web UI declares its route the same way), so a switch never declares the chat
    /// being left. Otherwise the composer's rendered thread is, including the chat view's own fallback
    /// when a conversation disappears. An uncreated new-chat draft is never declared. The agent, which
    /// only scopes a key without an <c>agent:</c> prefix, is the rendered chat's own, else the selected one.
    /// </summary>
    public static ViewedChat? DeclaredChat(
        bool nativeConversationShown,
        string? requestedSessionKey,
        ViewedChat? composerChat,
        Func<string, bool> isUncreatedDraft,
        string? selectedAgentId)
    {
        if (!nativeConversationShown)
            return null;
        if (string.IsNullOrWhiteSpace(requestedSessionKey))
            return composerChat;
        if (isUncreatedDraft(requestedSessionKey))
            return null;
        var ownAgent = composerChat is { } shown && shown.SessionKey == requestedSessionKey
            ? shown.AgentId
            : null;
        return new ViewedChat(requestedSessionKey, ownAgent ?? selectedAgentId);
    }
}
