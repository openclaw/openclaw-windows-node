using OpenClaw.Chat;
#if !OPENCLAW_TRAY_TESTS
using OpenClawTray.Helpers;
#endif

namespace OpenClawTray.Chat;

public sealed record ChatRunProgressPresentation(
    DateTimeOffset? StartedAt, DateTimeOffset? EndedAt, string Label, bool Active, bool Waiting,
    long? OutputTokens = null, DateTimeOffset? RetryAt = null,
    ChatSubagentWaitPresentation? SubagentWait = null)
{
    /// <summary>A yielded parent may still be waiting for work, even though its own turn is inactive.</summary>
    public bool IsInProgress => Active || Waiting;
}

internal static class ChatRunProgressProjection
{
    internal const string RetryLabel = "Retrying the model request";
    internal const int StatusSwapMilliseconds = 220;

    internal static bool NeedsClock(ChatRunProgressPresentation progress, DateTimeOffset now) =>
        progress.IsInProgress &&
        (progress.RetryAt > now || progress.SubagentWait is not null ||
            progress.StartedAt.HasValue && (progress.Waiting || !progress.EndedAt.HasValue));

    /// <summary>
    /// True while a status swap started at <paramref name="startedAtMs"/> is still moving, so a newer
    /// phase continues it instead of restarting. No swap has started before the first phase change.
    /// </summary>
    internal static bool IsStatusSwapInFlight(long? startedAtMs, long nowMs) =>
        startedAtMs is { } started && nowMs - started < StatusSwapMilliseconds;

    internal static ChatRunProgressPresentation? Project(ChatTimelineState timeline, bool awaitingQuestion = false,
        bool awaitingSubagents = false, ChatSubagentWaitPresentation? subagentWait = null)
    {
        awaitingSubagents = subagentWait is { } wait
            ? !timeline.TurnActive || timeline.RunUsage?.RunId == wait.RunId
            : awaitingSubagents && !timeline.TurnActive;
        var waiting = awaitingQuestion || timeline.PendingPermission is not null
            || timeline.ProgressText == "Waiting for approval" || awaitingSubagents;
        if (!timeline.TurnActive && !waiting)
            return null;
        var activeTool = timeline.Entries.LastOrDefault(entry =>
            entry.Kind == ChatTimelineItemKind.ToolCall && entry.ToolResult == ChatToolCallStatus.InProgress);
        var currentReasoning = timeline.ReasoningStream is { ActiveItemId: not null } stream
            && (timeline.RunUsage?.RunId is null || timeline.RunUsage.RunId == stream.RunId);
        var label = awaitingQuestion ? "Waiting for your answer"
            : timeline.PendingPermission is not null || timeline.ProgressText == "Waiting for approval" ? "Waiting for approval"
            : awaitingSubagents ? "Waiting for subagents"
            : timeline.ProgressText is { Length: > 0 } progress ? progress
            : activeTool is not null ? $"Running {activeTool.ToolName ?? "tool"}"
            : timeline.ActiveReasoningId is not null || currentReasoning ? "Thinking"
            : timeline.ActiveAssistantId is { } assistantId && timeline.Entries.LastOrDefault()?.Id == assistantId
                ? "Responding"
            : "Working";
        var retryAt = label == RetryLabel && timeline.ProgressRetryAtMs is { } retryAtMs
            ? DateTimeOffset.FromUnixTimeMilliseconds(retryAtMs) : (DateTimeOffset?)null;
        var childWait = label == "Waiting for subagents";
        var startedAt = childWait ? subagentWait?.WaitStartedAt ?? timeline.TurnStartedAt : timeline.TurnStartedAt;
        return new(startedAt,
            timeline.TurnEndedAt, label, timeline.TurnActive, waiting,
            childWait ? null : timeline.RunUsage?.OutputTokens, retryAt, childWait ? subagentWait : null);
    }

    internal static string RetryLabelText(ChatRunProgressPresentation progress, DateTimeOffset now,
        Func<string, string, string> localize)
    {
        if (progress.RetryAt is { } retryAt)
        {
            var seconds = (long)Math.Ceiling((retryAt - now).TotalMilliseconds / 1000);
            if (seconds > 0)
                return string.Format(localize("Chat_Run_RetryIn", "Retrying in {0}s"), seconds);
        }
        return localize("Chat_Run_Retry", RetryLabel);
    }

    internal static string Elapsed(DateTimeOffset? start, DateTimeOffset now, Func<string, string>? getString = null)
    {
        if (start is null)
            return "";
        return ElapsedMilliseconds(Math.Max(0, (now - start.Value).TotalMilliseconds), getString);
    }

    internal static string ElapsedMilliseconds(double milliseconds, Func<string, string>? getString = null)
    {
        if (!double.IsFinite(milliseconds) || milliseconds < 0)
            return "";
        var seconds = Math.Floor(milliseconds / 1000);
        var (key, fallback) = seconds >= 3600
            ? ("Chat_Run_ElapsedHours", "{0}h {1}m {2}s")
            : seconds >= 60
                ? ("Chat_Run_ElapsedMinutes", "{1}m {2}s")
                : ("Chat_Run_ElapsedSeconds", "{2}s");
        var format = (getString ?? LocalizationHelper.GetString)(key);
        if (string.IsNullOrEmpty(format) || format == key)
            format = fallback;
        return string.Format(format, Math.Floor(seconds / 3600), (int)(Math.Floor(seconds / 60) % 60), (int)(seconds % 60));
    }

}
