// Chooses how a chat link preview responds when the pointer leaves its link.
// Usage: call GetAction before clearing an unopened preview or scheduling flyout close.
namespace OpenClawTray.Chat;

internal enum ChatMarkdownPreviewExitAction
{
    None,
    Clear,
    ScheduleClose,
}

internal static class ChatMarkdownPreviewExitPolicy
{
    internal static ChatMarkdownPreviewExitAction GetAction(
        bool pointerInsideFlyout,
        bool flyoutOpen) =>
        pointerInsideFlyout
            ? ChatMarkdownPreviewExitAction.None
            : flyoutOpen
                ? ChatMarkdownPreviewExitAction.ScheduleClose
                : ChatMarkdownPreviewExitAction.Clear;
}
