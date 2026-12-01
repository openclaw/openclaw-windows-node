using OpenClaw.Shared;

namespace OpenClawTray.Chat;

internal static class ChatComposerSubmissionPolicy
{
    /// <summary>The message the composer sends for a draft: trimmed, with LF line endings.</summary>
    public static string NormalizeMessage(string draft) =>
        draft.Trim().Replace("\r\n", "\n").Replace('\r', '\n');

    public static bool ShouldClearInput(long submittedRevision, long currentRevision) =>
        submittedRevision == currentRevision;

    public static IReadOnlyList<ChatAttachment> RemoveSubmittedAttachments(
        IReadOnlyList<ChatAttachment> currentAttachments,
        IReadOnlyList<ChatAttachment> submittedAttachments)
    {
        if (currentAttachments.Count == 0 || submittedAttachments.Count == 0)
            return currentAttachments;

        var remaining = currentAttachments
            .Where(current => !submittedAttachments.Any(submitted => ReferenceEquals(current, submitted)))
            .ToArray();
        return remaining.Length == currentAttachments.Count ? currentAttachments : remaining;
    }
}
