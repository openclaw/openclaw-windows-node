using OpenClaw.Shared.Cron;
using OpenClaw.Shared.Dashboards;
using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests;

/// <summary>Timestamp and schedule formatting used by the read-only chat Session details pane.</summary>
public sealed class ChatSessionDetailsPresentationTests
{
    private static readonly ChatSessionDetailsPresentation Presentation = new(
        FormatDateTime, FormatDateTime, _ => "");

    [Fact]
    public void TimestampFormattersReturnUnavailableForValuesOutsideTheDateRange()
    {
        Assert.Null(Presentation.FormatTimestamp(long.MinValue));
        Assert.Null(Presentation.FormatTimestamp(long.MaxValue));
        Assert.Null(Presentation.FormatNextRun(long.MinValue));
        Assert.Null(Presentation.FormatNextRun(long.MaxValue));
    }

    [Fact]
    public void TimestampFormattersRenderValidUnixMilliseconds()
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        Assert.False(string.IsNullOrWhiteSpace(Presentation.FormatTimestamp(timestamp)));
        Assert.False(string.IsNullOrWhiteSpace(Presentation.FormatNextRun(timestamp)));
    }

    [Fact]
    public void ScheduleOmitsTheTimeZoneAsTheWebCardDoes()
    {
        var presentation = new ChatSessionDetailsPresentation(FormatDateTime, FormatDateTime, schedule => schedule.Tz ?? "no time zone");
        var schedule = new CronSchedule(CronScheduleKind.Cron, "cron", Expr: "0 7 * * 1-5", Tz: "America/Los_Angeles");

        Assert.Equal("no time zone", presentation.FormatSchedule(schedule));
    }

    [Fact]
    public void ProgressStepUsesTheObservedRunStateRatherThanTheSavedCardTimestamp()
    {
        var oldCard = new BoardProgressCard("session", 1, 1, null, []);
        var activeRunWithoutStartTime = new ChatRunProgressPresentation(null, null, "Working", true, false);
        var waitingRun = new ChatRunProgressPresentation(null, null, "Waiting for subagents", false, true);
        var inactiveRun = new ChatRunProgressPresentation(null, null, "Done", false, false);

        Assert.True(ChatSessionDetailsPresentation.IsProgressCardCurrentRun(oldCard, activeRunWithoutStartTime));
        Assert.True(ChatSessionDetailsPresentation.IsProgressCardCurrentRun(oldCard, waitingRun));
        Assert.False(ChatSessionDetailsPresentation.IsProgressCardCurrentRun(oldCard, inactiveRun));
        Assert.False(ChatSessionDetailsPresentation.IsProgressCardCurrentRun(oldCard, null));
    }

    private static string FormatDateTime(long timestamp) =>
        DateTimeOffset.FromUnixTimeMilliseconds(timestamp).ToLocalTime().ToString("g");
}
