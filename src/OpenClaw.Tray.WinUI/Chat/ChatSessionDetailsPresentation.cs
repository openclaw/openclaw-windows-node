// Pure presentation rules for the read-only Session details pane: known details, timestamps and schedules.
// Usage: new ChatSessionDetailsPresentation(dateTime, nextRun, schedule).FormatTimestamp(value).
using OpenClaw.Chat;
using OpenClaw.Shared.Cron;
using OpenClaw.Shared.Dashboards;

namespace OpenClawTray.Chat;

/// <summary>Pure presentation boundary for session-detail availability, timestamps and schedules.</summary>
internal sealed class ChatSessionDetailsPresentation(
    Func<long, string> dateTime,
    Func<long, string> nextRun,
    Func<CronSchedule, string> schedule)
{
    /// <summary>
    /// A reported worktree makes details known before any read. As on the web, an execution node
    /// alone cannot tell the Gateway host from another computer, so it is not a detail.
    /// </summary>
    internal static bool HasEnvironment(ChatThread? thread) => thread is not null
        && (NativeToolProjector.SanitizeToolDisplayValue(thread.Repository).Length > 0
            || NativeToolProjector.SanitizeToolDisplayValue(thread.Branch).Length > 0);

    internal string? FormatTimestamp(long? value) => SafeFormat(value, dateTime);

    internal string? FormatNextRun(long? value) => SafeFormat(value, nextRun);

    /// <summary>As on the web card, the schedule omits its time zone.</summary>
    internal string FormatSchedule(CronSchedule value) => schedule(value with { Tz = null });

    internal static string RepositoryDisplayPath(string path)
    {
        var segments = path.TrimEnd('\\', '/').Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 2 ? $"…\\{segments[^2]}\\{segments[^1]}" : path;
    }

    /// <summary>The current run, not the saved card timestamp, determines whether a step is live.</summary>
    internal static bool IsProgressCardCurrentRun(
        BoardProgressCard card, ChatRunProgressPresentation? run) =>
        run is { IsInProgress: true };

    private static string? SafeFormat(long? value, Func<long, string> format)
    {
        if (value is not { } timestamp)
            return null;
        try
        {
            return format(timestamp);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}
