using OpenClaw.Shared;
using OpenClawTray.Chat;

namespace OpenClawTray.Presentation;

internal static class ChatVisibilityPolicy
{
    public static bool IsChatVisible(bool isShuttingDown, bool workspaceChatVisible) =>
        !isShuttingDown && workspaceChatVisible;

    public static bool IsWorkspaceChatVisible(
        bool isClosed, bool isVisible, bool isMinimized, WorkspacePageId page) =>
        !isClosed && isVisible && !isMinimized && page == WorkspacePageId.Home;

    /// <summary>
    /// True when the chat page's conversation was mounted from the current Gateway's chat provider. After a
    /// switch to another saved Gateway, the previous Gateway's conversation stays mounted until the page
    /// remounts it with the new provider; until then nothing on screen belongs to the new Gateway, so
    /// nothing is declared or reported to it.
    /// </summary>
    public static bool IsCurrentGatewayConversation(object? mountedProvider, object? currentProvider) =>
        mountedProvider is not null && ReferenceEquals(mountedProvider, currentProvider);

    /// <summary>
    /// The conversation a visible Workspace chat declares as on screen (<c>sessions.viewers.set</c>).
    /// While navigation has asked for a session the composer has not rendered yet, that session is what
    /// the page shows (the web UI declares its route the same way), so a switch never declares the chat
    /// being left. A requested new-chat draft (<paramref name="findDraft"/> knows its local key) is the
    /// Gateway session it created, even before its first message is accepted or while a placement on
    /// another machine is dispatched, and nothing while the Gateway has not created it. Otherwise the
    /// composer's rendered thread is, including the chat view's own fallback when a conversation
    /// disappears. The agent, which only scopes a key without an <c>agent:</c> prefix, is the rendered
    /// chat's own, else the selected one.
    /// </summary>
    public static ViewedChat? DeclaredChat(
        bool nativeConversationShown,
        string? requestedSessionKey,
        ViewedChat? composerChat,
        Func<string, ChatDraft?> findDraft,
        string? selectedAgentId)
    {
        if (!nativeConversationShown)
            return null;
        if (string.IsNullOrWhiteSpace(requestedSessionKey))
            return composerChat is { AgentId: null } rendered
                ? rendered with { AgentId = selectedAgentId }
                : composerChat;
        var sessionKey = findDraft(requestedSessionKey) is { } draft
            ? draft.ViewedSessionKey
            : requestedSessionKey;
        if (sessionKey is null)
            return null;
        var ownAgent = composerChat is { } shown && shown.SessionKey == sessionKey
            ? shown.AgentId
            : null;
        return new ViewedChat(sessionKey, ownAgent ?? selectedAgentId);
    }

    /// <summary>
    /// The new chat a visible Workspace chat reports before it exists (<c>sessions.newChat.shown</c>): the
    /// uncreated draft the composer shows, unless navigation has asked for another session the composer has
    /// not rendered yet (the page is leaving the draft). The composer already leaves out a draft placed on
    /// another machine.
    /// </summary>
    public static NewChatTarget? ReportedNewChat(
        bool nativeConversationShown,
        string? requestedSessionKey,
        ShownNewChat? composerNewChat)
    {
        if (!nativeConversationShown || composerNewChat is null)
            return null;
        return string.IsNullOrWhiteSpace(requestedSessionKey) || requestedSessionKey == composerNewChat.DraftKey
            ? composerNewChat.Target
            : null;
    }
}
