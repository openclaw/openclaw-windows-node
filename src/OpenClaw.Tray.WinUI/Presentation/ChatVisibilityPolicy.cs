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
    /// The web UI declares its route's session as soon as it navigates, so the destination's session wins
    /// over the composer's last render and a switch never declares the chat being left. The composer's
    /// chat is used when the destination names none. An uncreated new-chat draft is never declared.
    /// </summary>
    public static ViewedChat? DeclaredChat(
        bool nativeConversationShown,
        string? destinationSessionKey,
        ViewedChat? composerChat,
        Func<string, bool> isUncreatedDraft,
        string? selectedAgentId)
    {
        if (!nativeConversationShown)
            return null;
        if (string.IsNullOrWhiteSpace(destinationSessionKey))
            return composerChat;
        if (isUncreatedDraft(destinationSessionKey))
            return null;
        var composerAgent = composerChat is { } shown && shown.SessionKey == destinationSessionKey
            ? shown.AgentId
            : null;
        return new ViewedChat(destinationSessionKey, selectedAgentId ?? composerAgent);
    }
}
