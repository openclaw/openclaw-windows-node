// Pure projection of one parent's direct subagent threads for the Subagents pill and tab.
// Usage: var summary = ChatSubagentPresentation.Project(children, DateTimeOffset.UtcNow);
//        summary.RunningCount, summary.Running, summary.Finished.
using OpenClaw.Chat;
using OpenClaw.Shared.Sessions;

namespace OpenClawTray.Chat;

internal enum ChatSubagentStatus
{
    Queued,
    Working,
    AwaitingAnswer,
    AwaitingApproval,
    AwaitingSubagents,
    Paused,
    Background,
    Done,
    Stopped,
    Failed,
    /// <summary>Not running, but the latest outcome is unknown or stale; never shown as success.</summary>
    Ended,
}

internal sealed record ChatSubagentRow(ChatThread Thread, ChatSubagentStatus Status, TimeSpan? Elapsed)
{
    internal bool IsRunning => Status <= ChatSubagentStatus.AwaitingSubagents;
}

internal sealed record ChatSubagentSummary(IReadOnlyList<ChatSubagentRow> Running, IReadOnlyList<ChatSubagentRow> Finished)
{
    internal static readonly ChatSubagentSummary Empty = new([], []);
    internal int RunningCount => Running.Count;
    internal int Total => Running.Count + Finished.Count;
}

/// <summary>Known children of the current confirmed handoff, not an exhaustive child-session count.</summary>
public sealed record ChatSubagentWaitPresentation(
    string RunId, long HandoffStartTimestampMs, DateTimeOffset WaitStartedAt,
    IReadOnlyList<ChatThread> Sessions);

/// <summary>Classifies subagents once so the pill counts and the tab groups always agree.</summary>
internal static class ChatSubagentPresentation
{
    /// <summary>
    /// Projects the current handoff from producer identity and timestamps. A persisted Gateway message
    /// timestamp may establish the handoff start when replaying history; missing identity or timing
    /// facts keep the generic wait rather than attributing an older batch to the current run.
    /// </summary>
    internal static ChatSubagentWaitPresentation? ProjectWait(ChatThread? parent, ChatTimelineState timeline,
        IEnumerable<ChatThread> children, IReadOnlyDictionary<string, ChatEntryMetadata>? metadata,
        ChatQuestionSnapshot? questions = null,
        IReadOnlyDictionary<string, ChatTimelineState>? childTimelines = null)
    {
        if (parent is not { CreatedAt: { } started, EndedAt: { } ended } ||
            parent.Activity is ChatActivity.Working or ChatActivity.AwaitingInput or ChatActivity.AwaitingPermission ||
            ended < started.ToUnixTimeMilliseconds() || ended > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
            return null;

        var handoff = timeline.Entries.LastOrDefault(entry => entry.ConfirmedHandoff?.ToolName == "sessions_yield");
        if (handoff is null ||
            metadata?.TryGetValue(handoff.Id, out var facts) != true ||
            facts?.HandoffStartTimestampMs is not { } yielded || yielded <= 0)
            return null;

        var runId = handoff.ToolRunId ?? handoff.Presentation?.RunId ?? facts.Presentation?.RunId ?? facts.LiveRunId;
        if (string.IsNullOrWhiteSpace(runId) ||
            timeline.TurnActive && timeline.RunUsage?.RunId != runId ||
            yielded <= started.ToUnixTimeMilliseconds() || yielded > ended ||
            HasLaterActivity(timeline, handoff, metadata, runId))
            return null;

        var directChildren = children
            .Where(child => !child.IsArchived && child.Id != parent.Id && child.ParentSessionKey == parent.Id)
            .ToArray();
        var hasYieldedChild = directChildren.Any(IsYieldedChild);
        var sessions = directChildren
            .Where(child => IsHandoffRelevant(child, yielded))
            .Select(child => ApplyPendingChildState(child, questions, childTimelines))
            .OrderBy(child => HandoffStatusOrder(ClassifyHandoffChild(child)))
            .ThenBy(child => child.SessionCreatedAtMs ?? child.CreatedAt?.ToUnixTimeMilliseconds() ?? 0)
            .ThenBy(child => child.Id, StringComparer.Ordinal)
            .ToArray();
        if (!parent.WaitingForSubagents && !hasYieldedChild)
            return null;
        return new(runId, yielded, DateTimeOffset.FromUnixTimeMilliseconds(ended), sessions);
    }

    private static bool HasLaterActivity(ChatTimelineState timeline, ChatTimelineItem handoff,
        IReadOnlyDictionary<string, ChatEntryMetadata>? metadata, string runId)
    {
        var handoffIndex = timeline.Entries.IndexOf(handoff);
        for (var index = handoffIndex + 1; handoffIndex >= 0 && index < timeline.Entries.Count; index++)
        {
            var entry = timeline.Entries[index];
            if (entry.Kind == ChatTimelineItemKind.User ||
                entry.Kind == ChatTimelineItemKind.Status && entry.StartsTurn ||
                entry.Kind == ChatTimelineItemKind.Assistant && !string.IsNullOrWhiteSpace(entry.Text))
                return true;

            var laterRunId = entry.ToolRunId ?? entry.Presentation?.RunId;
            if (laterRunId is null && metadata?.TryGetValue(entry.Id, out var facts) == true)
                laterRunId = facts.Presentation?.RunId ?? facts.LiveRunId;
            if (!string.IsNullOrWhiteSpace(laterRunId) &&
                !string.Equals(laterRunId, runId, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static ChatThread ApplyPendingChildState(ChatThread child, ChatQuestionSnapshot? questions,
        IReadOnlyDictionary<string, ChatTimelineState>? childTimelines)
    {
        if (HasPendingQuestion(child, questions))
            return child with { Activity = ChatActivity.AwaitingInput };
        if (childTimelines?.TryGetValue(child.Id, out var timeline) == true &&
            timeline.PendingPermission is not null)
            return child with { Activity = ChatActivity.AwaitingPermission };
        return child;
    }

    private static bool IsHandoffRelevant(ChatThread child, long yielded)
    {
        var status = ClassifyHandoffChild(child);
        return IsHandoffWaitEvidence(status) || child.EndedAt >= yielded;
    }

    private static bool IsYieldedChild(ChatThread child) =>
        ClassifyHandoffChild(child) is ChatSubagentStatus.Paused or ChatSubagentStatus.Background;

    private static bool IsHandoffWaitEvidence(ChatSubagentStatus status) =>
        status is ChatSubagentStatus.Queued or ChatSubagentStatus.Working or
            ChatSubagentStatus.AwaitingAnswer or ChatSubagentStatus.AwaitingApproval or
            ChatSubagentStatus.AwaitingSubagents or ChatSubagentStatus.Paused or ChatSubagentStatus.Background;

    private static int HandoffStatusOrder(ChatSubagentStatus status) => status switch
    {
        ChatSubagentStatus.AwaitingAnswer or ChatSubagentStatus.AwaitingApproval => 0,
        ChatSubagentStatus.Paused => 1,
        ChatSubagentStatus.Failed => 2,
        ChatSubagentStatus.Queued or ChatSubagentStatus.Working or ChatSubagentStatus.AwaitingSubagents => 3,
        ChatSubagentStatus.Background => 4,
        ChatSubagentStatus.Stopped => 5,
        ChatSubagentStatus.Done or ChatSubagentStatus.Ended => 6,
        _ => 6,
    };

    internal static ChatSubagentStatus ClassifyHandoffChild(ChatThread child)
    {
        var status = Classify(child);
        if (status is not (ChatSubagentStatus.Done or ChatSubagentStatus.Ended or
                ChatSubagentStatus.Failed or ChatSubagentStatus.Stopped) ||
            !string.Equals(child.SubagentRunState?.Trim(), "paused", StringComparison.OrdinalIgnoreCase))
            return status;
        return child.BackgroundProcessCount is > 0
            ? ChatSubagentStatus.Background : ChatSubagentStatus.Paused;
    }

    private static bool HasPendingQuestion(ChatThread child, ChatQuestionSnapshot? questions) =>
        questions?.Prompts.Any(prompt => prompt.Request.Status == "pending"
            && string.Equals(prompt.Request.SessionKey, child.Id, StringComparison.Ordinal)
            && ChatQuestionCoordinator.Matches(prompt.Request, child.Id, child.AgentId)) == true;

    internal static IReadOnlyList<ChatThread> MergeChildren(
        string parentSessionKey,
        IEnumerable<ChatThread> pagedChildren,
        IEnumerable<ChatThread> currentChildren)
    {
        var current = currentChildren.Where(child => IsDirectSubagent(child, parentSessionKey))
            .DistinctBy(child => child.Id, StringComparer.Ordinal).ToArray();
        var live = current.ToDictionary(child => child.Id, StringComparer.Ordinal);
        var paged = pagedChildren.Where(child => IsDirectSubagent(child, parentSessionKey))
            .DistinctBy(child => child.Id, StringComparer.Ordinal).ToArray();
        var pagedIds = paged.Select(child => child.Id).ToHashSet(StringComparer.Ordinal);
        // Keep the roster's order with live rows swapped in, then add live children it has not read yet.
        return paged.Select(child => live.GetValueOrDefault(child.Id, child))
            .Concat(current.Where(child => !pagedIds.Contains(child.Id)))
            .ToArray();
    }

    internal static bool IsRosterIncomplete(
        ChatSessionDetailsReadState state,
        ChatSessionDetailsChildren? value) =>
        state == ChatSessionDetailsReadState.Partial || value?.IsComplete == false;

    internal static ChatSubagentSummary Project(IEnumerable<ChatThread> children, DateTimeOffset now)
    {
        var rows = children.Select(child => Row(child, now)).ToArray();
        return new(
            rows.Where(row => row.IsRunning)
                .OrderByDescending(row => row.Thread.CreatedAt ?? DateTimeOffset.MinValue).ToArray(),
            rows.Where(row => !row.IsRunning)
                .OrderByDescending(row => row.Thread.UpdatedAt ?? row.Thread.CreatedAt ?? DateTimeOffset.MinValue)
                .ToArray());
    }

    /// <summary>
    /// The one subagent admission rule shared by the pill, the details summary, its toggle and the tab, so a
    /// spawned non-subagent child (web parity: <c>isSubagentsPanelSession</c>) is never counted anywhere.
    /// </summary>
    internal static bool IsDirectSubagent(ChatThread child, string parentSessionKey) =>
        child.IsSubagent && !child.IsArchived
        && !string.Equals(child.Id, parentSessionKey, StringComparison.Ordinal)
        && string.Equals(child.ParentSessionKey, parentSessionKey, StringComparison.Ordinal);

    internal static ChatSubagentStatus Classify(ChatThread child)
    {
        // The live-run flag is authoritative; the recorded outcome describes only the latest finished run.
        if (child.Activity == ChatActivity.AwaitingPermission) return ChatSubagentStatus.AwaitingApproval;
        if (child.Activity == ChatActivity.AwaitingInput) return ChatSubagentStatus.AwaitingAnswer;
        if (child.Activity == ChatActivity.Working) return ChatSubagentStatus.Working;
        if (child.WaitingForSubagents) return ChatSubagentStatus.AwaitingSubagents;
        if (string.Equals(child.RunStatus?.Trim(), "queued", StringComparison.OrdinalIgnoreCase))
            return ChatSubagentStatus.Queued;
        if (child.Activity == ChatActivity.Error) return ChatSubagentStatus.Failed;
        if (child.LastRunStopped) return ChatSubagentStatus.Stopped;
        return SessionRunState.ResolveStatus(child.RunStatus) switch
        {
            SessionRunStatus.Completed => ChatSubagentStatus.Done,
            SessionRunStatus.Failed or SessionRunStatus.TimedOut => ChatSubagentStatus.Failed,
            SessionRunStatus.Stopped => ChatSubagentStatus.Stopped,
            // Unknown, or "running" without a live run (for example after a Gateway restart).
            _ => ChatSubagentStatus.Ended,
        };
    }

    internal static ChatSubagentRow Row(ChatThread child, DateTimeOffset now)
    {
        var status = Classify(child);
        var running = status <= ChatSubagentStatus.AwaitingSubagents;
        TimeSpan? elapsed = null;
        if (running)
        {
            // Runtime samples are stale while a run is live; count from its start instead.
            if (status != ChatSubagentStatus.Queued && child.CreatedAt is { } started) elapsed = now - started;
        }
        else if (child.RuntimeMs is > 0 and var runtime)
            elapsed = TimeSpan.FromMilliseconds(runtime);
        else if (child.EndedAt is { } ended && child.CreatedAt is { } started)
            elapsed = DateTimeOffset.FromUnixTimeMilliseconds(ended) - started;
        return new(child, status, elapsed is { } value && value > TimeSpan.Zero ? value : null);
    }
}
