// Session details card for native chat. It mirrors the web Control UI card: collapsible People,
// Environment, Subagents, Processes, Outputs, Progress and Automations sections built from the
// selected thread and a ChatSessionDetailsReader snapshot. ChatSessionDetailsState decides
// whether the card is docked beside the conversation or floats over it.
//
// Usage:
//   Component<ReactorChatSessionDetails, ReactorChatSessionDetailsProps>(
//       new(thread, reader.Snapshot, OnOpenArtifact: OpenArtifact, OnRetry: reader.Retry))
using System.Collections.Immutable;
using System.Globalization;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OpenClaw.Chat;
using OpenClaw.Shared.Cron;
using OpenClaw.Shared.Dashboards;
using OpenClawTray.Automations;
using OpenClawTray.Presentation;
using Windows.Foundation;
using static Microsoft.UI.Reactor.Factories;
using BoardStep = OpenClaw.Shared.Dashboards.BoardProgressStep;
using DetailsSection = OpenClawTray.Chat.ChatSessionDetailsReader.DetailsSection;
using StepStatus = OpenClaw.Shared.Dashboards.BoardProgressStepStatus;

namespace OpenClawTray.Chat;

internal sealed record ReactorChatSessionDetailsProps(
    ChatThread? Thread,
    ChatSessionDetailsSnapshot? Details,
    Action<ChatSessionDetailsArtifact>? OnOpenArtifact = null,
    IChatAgentAvatarImageSource? AvatarImageSource = null,
    Action<DetailsSection>? OnRetry = null,
    bool Active = true,
    Action<string>? OnOpenSubagent = null,
    Action? OnOpenSubagents = null,
    ChatRunProgressPresentation? RunProgress = null,
    Action? OnRefreshProgress = null,
    Action? OnClearProgress = null,
    ChatSessionDetailsProgressActionState ProgressActionState = ChatSessionDetailsProgressActionState.Idle,
    bool HasDashboard = false,
    Action? OnOpenDashboard = null,
    IReadOnlyList<ChatThread>? Subagents = null);

/// <summary>
/// Renders the Session details card. Section expansion and "show all" choices are remembered per
/// session and section, so returning to a session restores its own choices.
/// </summary>
internal sealed class ReactorChatSessionDetails : Component<ReactorChatSessionDetailsProps>
{
    internal const string PaneAutomationId = "ChatSessionDetailsPane";
    private const int SubagentLimit = 5;
    private const int ProcessLimit = 3;
    private const int OutputLimit = 4;
    private const int AutomationLimit = 10;
    private const double AvatarSlot = 23;
    private const double AvatarSize = 20;
    private const double AvatarRadius = 6;
    // The web "All subagents" stack (chat-details-subagents.css) shows up to four avatars, each
    // ringed by 1px of card surface and overlapping the previous one by 6px of avatar.
    private const int SummaryAvatarCount = 4;
    private const double SummaryAvatarRing = 1;
    private const double SummaryAvatarPitch = AvatarSize - 6;
    private const double SummaryStackEndPadding = 2;
    private const double ContentInset = 16;
    private const string SurfaceBrush = "ChatSessionDetailsSurfaceBrush";
    // The web caps a row's trailing state at 55% of the row (summary-automations.css), so a long
    // schedule truncates instead of hiding the row's name.
    private const double TrailingMaxWidth = (ChatSessionDetailsState.CardWidth - 2 * ContentInset) * 0.55;
    private const string SuccessIconStyle = "ChatSessionDetailsSuccessIconStyle";

    // Lucide icons (ISC license), copied from the web Control UI card.
    private const string ChevronDown = "M6 9l6 6 6-6";
    private const string ChevronRight = "M9 18l6-6-6-6";
    private const string Check = "M20 6L9 17l-5-5";
    private const string DiffIcon = "M12 3v14M5 10h14M5 21h14";
    private const string Folder = "M20 20a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9a2 2 0 0 1-1.69-.9L9.6 3.9A2 2 0 0 0 7.93 3H4a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2Z";
    private const string GitBranch = "M4 5a2 2 0 1 0 4 0a2 2 0 1 0 -4 0M16 6a2 2 0 1 0 4 0a2 2 0 1 0 -4 0M4 19a2 2 0 1 0 4 0a2 2 0 1 0 -4 0M6 7v10M8 9h5a5 5 0 0 0 5-5";
    private const string Monitor = "M4 3h16a2 2 0 0 1 2 2v10a2 2 0 0 1 -2 2H4a2 2 0 0 1 -2 -2V5a2 2 0 0 1 2 -2zM8 21h8M12 17v4";
    private const string SquareTerminal = "M7 11l2-2-2-2M11 13h4M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1 -2 2H5a2 2 0 0 1 -2 -2V5a2 2 0 0 1 2 -2z";
    private const string Clock = "M2 12a10 10 0 1 0 20 0a10 10 0 1 0 -20 0M12 6v6l4 2";
    private const string Pause = "M15 4h2a1 1 0 0 1 1 1v14a1 1 0 0 1 -1 1h-2a1 1 0 0 1 -1 -1V5a1 1 0 0 1 1 -1zM7 4h2a1 1 0 0 1 1 1v14a1 1 0 0 1 -1 1H7a1 1 0 0 1 -1 -1V5a1 1 0 0 1 1 -1z";
    private const string FileText = "M14.5 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7.5L14.5 2zM14 2v6h6M16 13H8M16 17H8M10 9H8";
    private const string ListChecks = "M3 17l2 2 4-4M3 7l2 2 4-4M13 6h8M13 12h8M13 18h8";
    private const string Bot = "M12 8V4H8M6 8h12a2 2 0 0 1 2 2v8a2 2 0 0 1 -2 2H6a2 2 0 0 1 -2 -2v-8a2 2 0 0 1 2 -2zM2 14h2M20 14h2M15 13v2M9 13v2";
    private const string LayoutDashboard = "M3 3h7v9H3zM14 3h7v5h-7zM14 12h7v9h-7zM3 16h7v5H3z";

    private static readonly AutomationsText AutomationText = new(key => ReactorQuestionPanel.L(key, key));
    private static readonly ChatSessionDetailsPresentation Presentation = new(
        AutomationText.DateTime, AutomationText.NextUpTime, AutomationText.Schedule);

    // Render-time state read by event handlers and builders. Each setter also updates its field
    // at once, so two events before the next render compose instead of overwriting each other.
    private string _session = "";
    private ImmutableDictionary<(string, string), bool> _expanded = ImmutableDictionary<(string, string), bool>.Empty;
    private ImmutableHashSet<(string, string)> _showAll = ImmutableHashSet<(string, string)>.Empty;
    private string? _hovered;
    private string? _focused;
    private bool _dark;
    private bool _highContrast;
    private Action<ImmutableDictionary<(string, string), bool>> _setExpanded = static _ => { };
    private Action<ImmutableHashSet<(string, string)>> _setShowAll = static _ => { };
    private Action<string?> _setHovered = static _ => { };
    private Action<string?> _setFocused = static _ => { };
    private Action<bool?> _setElementDark = static _ => { };

    public override Element Render()
    {
        (_expanded, var setExpanded) = UseState(ImmutableDictionary<(string, string), bool>.Empty);
        (_showAll, var setShowAll) = UseState(ImmutableHashSet<(string, string)>.Empty);
        (_hovered, var setHovered) = UseState<string?>(null);
        (_focused, var setFocused) = UseState<string?>(null);
        var (tick, setTick) = UseState(0L);
        var scheme = UseColorScheme();
        // Windows can theme the chat root apart from the application, so avatar colors follow the
        // card's loaded element theme and use the application scheme only until it is known.
        var (elementDark, setElementDark) = UseState<bool?>(null);
        _highContrast = UseHighContrast();
        _setExpanded = value => { _expanded = value; setExpanded(value); };
        _setShowAll = value => { _showAll = value; setShowAll(value); };
        _setHovered = value => { _hovered = value; setHovered(value); };
        _setFocused = value => { _focused = value; setFocused(value); };
        _setElementDark = setElementDark;
        _dark = elementDark ?? scheme == ColorScheme.Dark;

        _session = Props.Thread?.Id ?? "";
        var details = Props.Details is { } snapshot && string.Equals(snapshot.SessionKey, _session, StringComparison.Ordinal)
            ? snapshot
            : ChatSessionDetailsSnapshot.Loading(_session);
        var now = DateTimeOffset.UtcNow;
        var subagents = (Props.Subagents ?? details.Children.Value?.Rows ?? [])
            .Select(child => ChatSubagentPresentation.Row(child, now)).ToList();

        // Elapsed times advance once a second while a visible subagent is working.
        var ticking = Props.Active && subagents.Any(row => row.IsRunning && row.Elapsed.HasValue);
        UseEffect((Func<Action>)(() =>
        {
            if (!ticking) return static () => { };
            var timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(1);
            var count = tick;
            TypedEventHandler<DispatcherQueueTimer, object> onTick = (_, _) => setTick(++count);
            timer.Tick += onTick;
            timer.Start();
            return () => { timer.Stop(); timer.Tick -= onTick; };
        }), ticking);

        var content = new List<Element>();
        foreach (var section in new[]
        {
            PeopleSection(details), EnvironmentSection(details), SubagentsSection(details, subagents),
            ProcessesSection(details), OutputsSection(details), ProgressSection(details), AutomationsSection(details),
        })
        {
            if (section is null) continue;
            if (content.Count > 0)
                content.Add(Border(Empty()).Height(1).Background(Theme.Ref("DividerStrokeColorDefaultBrush"))
                    .WithKey($"divider-{content.Count}"));
            content.Add(section);
        }

        return Border(ScrollViewer(VStack(0, content.ToArray()).Margin(ContentInset, 4, ContentInset, 4))
                .Set(scroll => scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled)
                .AutomationId("ChatSessionDetailsContent"))
            .OnMountAdd(root =>
            {
                root.Loaded += OnRootLoaded;
                root.ActualThemeChanged += OnRootThemeChanged;
            })
            .OnUnmountAdd(root =>
            {
                root.Loaded -= OnRootLoaded;
                root.ActualThemeChanged -= OnRootThemeChanged;
            })
            .AutomationName(L("Chat_SessionDetails_Title", "Session details"))
            .AutomationId(PaneAutomationId);
    }

    private void OnRootLoaded(object sender, RoutedEventArgs args) => SyncElementTheme((FrameworkElement)sender);

    private void OnRootThemeChanged(FrameworkElement sender, object args) => SyncElementTheme(sender);

    // Before load, ActualTheme reports the application theme rather than this subtree's.
    private void SyncElementTheme(FrameworkElement root)
    {
        if (root.IsLoaded)
            _setElementDark(root.ActualTheme == ElementTheme.Dark);
    }

    /// <summary>The thread carries environment facts, so the card has content before any read finishes.</summary>
    internal static bool HasEnvironment(ChatThread? thread) => thread is not null
        && (Display(thread.Repository) ?? Display(thread.Branch) ?? Display(thread.ExecutionNode)) is not null;

    private Element? PeopleSection(ChatSessionDetailsSnapshot details)
    {
        var section = details.People;
        var roster = section.Value;
        var message = StateMessage(section.State);
        if (Hidden(section) || roster?.IsSelfOnly(details.Viewer) == true
            || (roster is null || roster.IsEmpty) && message is null)
            return null;
        var identified = roster?.People.Where(person => person.Identity is not null).ToList() ?? [];
        var attributed = roster?.People.Where(person => person.Identity is null && Display(person.Label) is not null)
            .OrderBy(person => person.Role == "Owner").ToList() ?? [];
        var extra = roster?.UnlistedParticipants ?? 0;

        Element? preview = null;
        if (identified.Count > 0)
        {
            var shown = identified.Take(identified.Count > 3 ? 2 : 3).ToList();
            var avatars = shown.Select(person => PersonAvatar(person).ToolTip(PersonName(person))).ToList();
            if (identified.Count > shown.Count)
                avatars.Add(Meta("+" + (identified.Count - shown.Count).ToString(CultureInfo.CurrentCulture)));
            preview = HStack(4, avatars.ToArray());
        }

        var expanded = IsExpanded("People", false);
        return Section("People", L("Chat_SessionDetails_People", "People"), expanded, () =>
            {
                var items = identified.Select(PersonRow).ToList();
                if (extra > 0)
                    items.Add(Note(F("Chat_SessionDetails_MoreParticipants", "{0} more participants", extra)));
                items.AddRange(attributed.Select(AttributionRow));
                if (message is not null) items.Add(Note(message));
                items.AddRange(RetryButton(DetailsSection.People, section.State));
                return VStack(0, items.ToArray());
            },
            count: !expanded && extra == 0 && identified.Count > 3 ? identified.Count : null,
            meta: preview,
            helpText: extra == 0 && identified.Count > 0
                ? F("Chat_SessionDetails_PeopleCount", "People: {0}.", identified.Count)
                : null);
    }

    private Element? EnvironmentSection(ChatSessionDetailsSnapshot details)
    {
        var host = Display(Props.Thread?.ExecutionNode);
        var repository = Display(Props.Thread?.Repository);
        var branch = Display(Props.Thread?.Branch);
        var diff = details.Diff;
        var changed = diff.Value is { } value
            && (value.Additions > 0 || value.Deletions > 0 || value.ChangedPaths.Count > 0 || value.IsTruncated);
        var message = StateMessage(diff.State);
        if (host is null && repository is null && branch is null && !changed && message is null)
            return null;
        return Section("Environment", L("Chat_SessionDetails_Environment", "Environment"), IsExpanded("Environment", true), () =>
            {
                var items = new List<Element>();
                if (host is not null)
                    items.Add(Row(RowLayout(Icon(Monitor), Label(host)), L("Chat_SessionDetails_ExecutionNode", "Execution node")));
                if (repository is not null)
                {
                    var repositoryLabel = L("Chat_SessionDetails_Repository", "Repository");
                    var repositoryPath = ChatSessionDetailsPresentation.RepositoryDisplayPath(repository);
                    items.Add(Row(RowLayout(Icon(Folder),
                        Label(repositoryPath).AutomationName($"{repositoryLabel}: {repositoryPath}")), repository));
                }
                if (branch is not null)
                    items.Add(Row(RowLayout(Icon(GitBranch), Label(branch)), L("Chat_SessionDetails_Branch", "Branch")));
                else if (diff.Value is not null)
                    items.Add(Row(RowLayout(Icon(DiffIcon), Label(L("Chat_SessionDetails_Changes", "Changes")))));
                if (diff.Value is { } changes) items.Add(DiffCounts(changes));
                if (diff.State != ChatSessionDetailsReadState.Loading && message is not null)
                    items.Add(Note(message));
                items.AddRange(RetryButton(DetailsSection.Diff, diff.State));
                return VStack(0, items.ToArray());
            },
            meta: (host ?? branch) is { } summary ? Meta(summary) : null);
    }

    private Element? SubagentsSection(ChatSessionDetailsSnapshot details, List<ChatSubagentRow> rows)
    {
        if (rows.Count == 0) return null;
        var working = rows.Where(row => row.IsRunning && row.Status != ChatSubagentStatus.Queued).ToList();
        var queued = rows.Where(row => row.Status == ChatSubagentStatus.Queued).ToList();
        var finished = rows.Where(row => !row.IsRunning).ToList();
        var ordered = working.Concat(queued).Concat(finished).ToList();
        var partial = ChatSubagentPresentation.IsRosterIncomplete(details.Children.State, details.Children.Value);
        var expanded = IsExpanded("Subagents", true);
        return Section("Subagents", L("Chat_SessionDetails_Subagents", "Subagents"), expanded, () =>
            {
                var items = ordered.Count > SubagentLimit
                    ? new List<Element> { AllSubagentsRow(ordered, working.Count, queued.Count) }
                    : ordered.Select((row, index) => SubagentRow(row, index)).ToList();
                if (partial) items.Add(Note(L("Chat_SessionDetails_ChildRosterPartial", "Some subagents may not be shown.")));
                return VStack(0, items.ToArray());
            },
            meta: working.Count == 0 ? null : HStack(6, ChatVisuals.SubagentSpinner(10), Meta(working.Count == 1
                ? L("Chat_SessionDetails_SubagentsRunningOne", "1 subagent running")
                : F("Chat_SessionDetails_SubagentsRunning", "{0} subagents running", working.Count))));
    }

    private Element SubagentRow(ChatSubagentRow row, int index)
    {
        var queued = row.Status == ChatSubagentStatus.Queued;
        var elapsed = !queued && row.Elapsed is { } value
            ? ChatRunProgressProjection.ElapsedMilliseconds(value.TotalMilliseconds)
            : "";
        var title = row.Thread.Title;
        var status = ReactorChatSubagents.StatusText(row.Status);
        var label = Label(title, row.IsRunning ? "ChatTextBrush" : "ChatMutedTextBrush").WithTextShimmer(row.IsRunning && !queued);
        var trailing = elapsed.Length > 0 ? Meta(elapsed) : null;
        var id = row.Thread.Id;
        var open = Props.OnOpenSubagent;
        var element = open is null
            ? Row(RowLayout(SubagentAvatar(row), label.ItemStatus(status), trailing, AvatarSlot), title)
            : Clickable(RowLayout(SubagentAvatar(row), label, trailing, AvatarSlot), () => open(id),
                string.Join(", ", new[] { title, elapsed }.Where(part => part.Length > 0)),
                $"ChatSessionDetailsSubagent-{index}", title, status);
        return element.WithKey(id);
    }

    /// <summary>
    /// The web summary row: a badge-free avatar stack, the leading status count in text color
    /// (shimmering while working) and an optional second count at the trailing edge.
    /// </summary>
    private Element AllSubagentsRow(List<ChatSubagentRow> ordered, int working, int queued)
    {
        // Each ring sits on card surface, so a translucent dark avatar tint stays opaque.
        var avatars = ordered.Take(SummaryAvatarCount).Select((row, index) =>
            Border(AvatarCircle(row.Thread.Id)).Padding(SummaryAvatarRing)
                .CornerRadius(AvatarRadius + SummaryAvatarRing).Background(Theme.Ref(SurfaceBrush))
                .Margin(index == 0 ? 0 : SummaryAvatarPitch - AvatarSize - 2 * SummaryAvatarRing, 0, 0, 0)).ToArray();
        var stackWidth = AvatarSize + 2 * SummaryAvatarRing + (avatars.Length - 1) * SummaryAvatarPitch;
        var stack = HStack(0, avatars).Margin(0, 0, SummaryStackEndPadding, 0).AccessibilityView(AccessibilityView.Raw);
        var counts = new[]
            {
                (Count: working, Status: ChatSubagentStatus.Working),
                (Count: queued, Status: ChatSubagentStatus.Queued),
                (Count: ordered.Count(row => row.Status == ChatSubagentStatus.Done), Status: ChatSubagentStatus.Done),
                (Count: ordered.Count(row => row.Status == ChatSubagentStatus.Failed), Status: ChatSubagentStatus.Failed),
                (Count: ordered.Count(row => row.Status == ChatSubagentStatus.Stopped), Status: ChatSubagentStatus.Stopped),
                (Count: ordered.Count(row => row.Status == ChatSubagentStatus.Ended), Status: ChatSubagentStatus.Ended),
            }
            .Where(bucket => bucket.Count > 0)
            .Take(2)
            .Select(bucket => (bucket.Status,
                Text: $"{bucket.Count.ToString(CultureInfo.CurrentCulture)} {ReactorChatSubagents.StatusText(bucket.Status)}"))
            .ToList();
        var lead = Label(counts[0].Text).WithTextShimmer(counts[0].Status == ChatSubagentStatus.Working);
        var trailing = counts.Count > 1 ? Label(counts[1].Text, "ChatMutedTextBrush") : null;
        var layout = RowLayout(stack, lead, trailing, stackWidth + SummaryStackEndPadding);
        return Props.OnOpenSubagents is { } openAll
            ? Clickable(layout, openAll,
                $"{L("Chat_SessionDetails_AllSubagents", "All subagents")}. {string.Join(", ", counts.Select(count => count.Text))}",
                "ChatSessionDetailsAllSubagents")
            : Row(layout);
    }

    private Element SubagentAvatar(ChatSubagentRow row)
    {
        Element? badge = row.IsRunning && row.Status != ChatSubagentStatus.Queued ? ChatVisuals.SubagentSpinner(8)
            : row.Status == ChatSubagentStatus.Done ? Icon(Check, 8, SuccessIconStyle, thickness: 3)
            : null;
        // Web badge: an 8px glyph inside a 1.5px card-surface ring at the avatar's lower right.
        return Grid([GridSize.Star()], [GridSize.Star()],
                AvatarCircle(row.Thread.Id).HAlign(HorizontalAlignment.Left).VAlign(VerticalAlignment.Top),
                badge is null ? Empty() : Border(badge.HAlign(HorizontalAlignment.Center).VAlign(VerticalAlignment.Center))
                    .Size(11, 11).CornerRadius(5.5).Background(Theme.Ref(SurfaceBrush))
                    .HAlign(HorizontalAlignment.Right).VAlign(VerticalAlignment.Bottom))
            .Size(AvatarSlot, AvatarSlot).AccessibilityView(AccessibilityView.Raw);
    }

    /// <summary>A bot glyph on a rounded square tinted from the session key, like the web subagent avatars.</summary>
    private Element AvatarCircle(string sessionKey)
    {
        if (_highContrast)
            return Border(Icon(Bot, 14).HAlign(HorizontalAlignment.Center).VAlign(VerticalAlignment.Center))
                .Size(AvatarSize, AvatarSize).CornerRadius(AvatarRadius).Background(Theme.Ref("SubtleFillColorSecondaryBrush"));
        var hue = AgentAvatarPresentation.Seed(sessionKey) % 360;
        var ink = AgentAvatarPresentation.Hsl(hue, _dark ? .32 : .45, _dark ? .65 : .36);
        var fill = AgentAvatarPresentation.Hsl(hue, _dark ? .22 : .45, _dark ? .30 : .94);
        var stroke = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, ink.R, ink.G, ink.B));
        return Border(Icon(Bot, 14, stroke: stroke).HAlign(HorizontalAlignment.Center).VAlign(VerticalAlignment.Center))
            .Size(AvatarSize, AvatarSize).CornerRadius(AvatarRadius)
            .Background($"#{(_dark ? 0x59 : 0xFF):X2}{fill.R:X2}{fill.G:X2}{fill.B:X2}");
    }

    private Element? ProcessesSection(ChatSessionDetailsSnapshot details)
    {
        var value = details.Processes.Value;
        var running = value?.Rows.Where(process => string.Equals(process.Status, "running", StringComparison.Ordinal)).ToList() ?? [];
        if (value is null || running.Count == 0) return null;
        var all = _showAll.Contains((_session, "Processes"));
        return Section("Processes", L("Chat_SessionDetails_Processes", "Processes"), IsExpanded("Processes", true), () =>
        {
            var items = (all ? running : running.Take(ProcessLimit)).Select(ProcessRow).ToList();
            if (running.Count > ProcessLimit)
                items.Add(ShowAllToggle("Processes", all, all ? ShowLess
                    : F("Chat_SessionDetails_ShowMore", "Show {0} more", running.Count - ProcessLimit)));
            if (value.IsTruncated) items.Add(Note(L("Chat_SessionDetails_ProcessListTruncated", "The process list is incomplete.")));
            return VStack(0, items.ToArray());
        });
    }

    private static Element ProcessRow(ChatSessionDetailsProcess process)
    {
        var icon = Grid([GridSize.Star()], [GridSize.Star()],
                Icon(SquareTerminal),
                Border(ChatVisuals.SubagentSpinner(8)).Size(10, 10).CornerRadius(5).Background(Theme.Ref("ChatCardBrush"))
                    .HAlign(HorizontalAlignment.Right).VAlign(VerticalAlignment.Bottom).Margin(0, 0, -3, -3))
            .Size(16, 16).AccessibilityView(AccessibilityView.Raw);
        var name = Display(process.Name) ?? L("Chat_SessionDetails_Process", "Process");
        var started = Presentation.FormatTimestamp(process.StartedAt);
        return Row(RowLayout(icon, Label(name).ItemStatus(Running)),
            started is null ? null : $"{L("Chat_SessionDetails_Started", "Started")}: {started}");
    }

    private Element? OutputsSection(ChatSessionDetailsSnapshot details)
    {
        var value = details.Outputs.Value;
        var artifacts = value?.Artifacts ?? [];
        if (artifacts.Count == 0 && !Props.HasDashboard) return null;
        var dashboardCount = Props.HasDashboard ? 1 : 0;
        var artifactLimit = OutputLimit - dashboardCount;
        var all = _showAll.Contains((_session, "Outputs"));
        return Section("Outputs", L("Chat_SessionDetails_Outputs", "Outputs"), IsExpanded("Outputs", false), () =>
            {
                var items = (all ? artifacts : artifacts.Take(artifactLimit)).Select((artifact, index) => OutputRow(artifact, index)).ToList();
                if (artifacts.Count + dashboardCount > OutputLimit)
                    items.Add(ShowAllToggle("Outputs", all, all ? ShowLess : L("Chat_SessionDetails_ViewAll", "View all")));
                if (value is { IsComplete: false }) items.Add(Note(L("Chat_SessionDetails_OutputListPartial", "More outputs may be available.")));
                if (Props.HasDashboard)
                {
                    var dashboard = L("Chat_Panel_Dashboard", "Dashboard");
                    var row = RowLayout(Icon(LayoutDashboard), Label(dashboard));
                    items.Insert(0, Props.OnOpenDashboard is { } open
                        ? Clickable(row, open, dashboard, "ChatSessionDetailsDashboard", dashboard)
                        : Row(row, dashboard));
                }
                return VStack(0, items.ToArray());
            },
            count: artifacts.Count + dashboardCount > 0 ? artifacts.Count + dashboardCount : null);
    }

    private Element OutputRow(ChatSessionDetailsArtifact artifact, int index)
    {
        var title = Display(artifact.Title) ?? artifact.Type;
        var layout = RowLayout(Icon(FileText), Label(title));
        return Props.OnOpenArtifact is { } open
            ? Clickable(layout, () => open(artifact), title, $"ChatSessionDetailsOutput-{index}", title)
            : Row(layout, title);
    }

    private Element? ProgressSection(ChatSessionDetailsSnapshot details)
    {
        var section = details.Progress;
        var card = section.Value;
        var message = StateMessage(section.State);
        if (Hidden(section) || card is null && message is null) return null;
        var steps = card?.Steps ?? [];
        var live = card is not null && ChatSessionDetailsPresentation.IsProgressCardCurrentRun(card, Props.RunProgress);
        var runtime = RuntimeStatus(card, Props.RunProgress, live);
        return Section("Progress", L("Chat_SessionDetails_Progress", "Task progress"), IsExpanded("Progress", false), () =>
            {
                var items = new List<Element>();
                if (runtime is not null) items.Add(Meta($"{L("Chat_SessionDetails_Runtime", "Runtime")}: {runtime}"));
                if (card is { Markdown: { } markdown } && !string.IsNullOrWhiteSpace(markdown))
                    items.Add(ReactorChatTimeline.BuildSafeMarkdown(markdown, compactSecondaryReading: true));
                items.AddRange(steps.Select(step => StepRow(step, live)));
                if (message is not null) items.Add(Note(message));
                items.AddRange(RetryButton(DetailsSection.Progress, section.State));
                var actionMessage = ProgressActionMessage(Props.ProgressActionState);
                if (actionMessage is not null) items.Add(Note(actionMessage));
                var actions = new List<Element>();
                if (Props.OnRefreshProgress is { } refresh)
                {
                    var refreshing = Props.ProgressActionState == ChatSessionDetailsProgressActionState.Refreshing;
                    var label = L(refreshing ? "Chat_SessionDetails_ProgressRefreshing" : "Chat_SessionDetails_ProgressRefresh",
                        refreshing ? "Refreshing…" : "Refresh progress");
                    actions.Add(Button(Meta(label), refresh).Resources(ChatVisuals.ToolbarButtonResources)
                        .IsEnabled(!refreshing).AutomationName(label).AutomationId("ChatSessionDetailsProgressRefresh"));
                }
                if (card is not null && Props.OnClearProgress is { } clear)
                {
                    var label = L("Chat_SessionDetails_ProgressClear", "Clear progress");
                    actions.Add(Button(Meta(label), clear).Resources(ChatVisuals.ToolbarButtonResources)
                        .IsEnabled(Props.ProgressActionState != ChatSessionDetailsProgressActionState.Refreshing)
                        .AutomationName(label).AutomationId("ChatSessionDetailsProgressClear"));
                }
                if (actions.Count > 0) items.Add(HStack(8, actions.ToArray()).Margin(0, 4, 0, 0));
                return VStack(2, items.ToArray());
            },
            meta: steps.Length == 0 ? null : Meta(F("Chat_SessionDetails_PlanSteps", "{0} of {1} steps",
                steps.Count(step => step.Status == StepStatus.Completed), steps.Length)));
    }

    private static Element StepRow(BoardStep step, bool live)
    {
        Element icon = step.Status switch
        {
            StepStatus.Completed => Icon(Check, 14, SuccessIconStyle),
            StepStatus.InProgress when live => ChatVisuals.SubagentSpinner(12),
            StepStatus.InProgress => Icon(Pause, 14),
            _ => Icon(ListChecks, 14, "ChatQueueDisabledIconStyle"),
        };
        return Grid([GridSize.Px(16), GridSize.Star()], [GridSize.Auto],
            icon.HAlign(HorizontalAlignment.Center).VAlign(VerticalAlignment.Center),
            Label(step.Step, step.Status == StepStatus.Pending ? "ChatMutedTextBrush" : "ChatTextBrush")
                .ItemStatus(ProgressStepStatus(step.Status, live)).Margin(8, 0, 0, 0).Grid(column: 1));
    }

    private Element? AutomationsSection(ChatSessionDetailsSnapshot details)
    {
        var section = details.Automations;
        var value = section.Value;
        var jobs = value?.Jobs ?? [];
        var message = section.State == ChatSessionDetailsReadState.Partial || value is { IsComplete: false }
            ? L("Chat_SessionDetails_AutomationListPartial", "The automation list is incomplete.")
            : StateMessage(section.State);
        if (Hidden(section) || jobs.Count == 0 && message is null) return null;
        var all = _showAll.Contains((_session, "Automations"));
        return Section("Automations", L("Chat_SessionDetails_Automations", "Automations"), IsExpanded("Automations", true), () =>
        {
            var items = (all ? jobs : jobs.Take(AutomationLimit)).Select((job, index) => AutomationRow(job, index)).ToList();
            if (jobs.Count > AutomationLimit)
                items.Add(ShowAllToggle("Automations", all, all ? ShowLess : L("Chat_SessionDetails_AutomationShowMore", "Show more")));
            if (message is not null) items.Add(Note(message));
            items.AddRange(RetryButton(DetailsSection.Automations, section.State));
            return VStack(0, items.ToArray());
        });
    }

    private static Element AutomationRow(CronJob job, int index)
    {
        var name = Display(job.DisplayName) ?? Display(job.Name) ?? Display(job.Id) ?? job.Id;
        var icon = Grid([GridSize.Star()], [GridSize.Star()],
                Icon(job.Enabled ? Clock : Pause),
                job.IsFailing
                    ? Border(Empty()).Size(6, 6).CornerRadius(3).Background(Theme.Ref("SystemFillColorCriticalBrush"))
                        .HAlign(HorizontalAlignment.Right).VAlign(VerticalAlignment.Top)
                    : Empty())
            .Size(16, 16).AccessibilityView(AccessibilityView.Raw);
        Element trailing = job.IsFailing
            ? Meta(L("Chat_SessionDetails_AutomationNeedsAttention", "Needs attention"), "SystemFillColorCriticalBrush")
            : !job.Enabled ? Meta(L("Chat_SessionDetails_AutomationPaused", "Paused"))
            : job.IsRunning ? HStack(4, ChatVisuals.SubagentSpinner(10), Meta(Running))
            : Meta(Presentation.FormatSchedule(job.Schedule));
        var next = Presentation.FormatNextRun(job.State.NextRunAtMs) ?? AutomationsText.Unavailable;
        return Row(RowLayout(icon, Label(name).AutomationId($"ChatSessionDetailsAutomation-{index}"), trailing),
            $"{L("Chat_SessionDetails_NextRun", "Next run")}: {next}");
    }

    /// <summary>
    /// A collapsible section. The heading shows the title, an optional count and a chevron; the
    /// summary <paramref name="meta"/> shows only while collapsed. An expanded section's chevron
    /// appears on hover or keyboard focus, as on the web.
    /// </summary>
    private Element Section(string id, string title, bool expanded, Func<Element> body,
        int? count = null, Element? meta = null, string? helpText = null)
    {
        var heading = new List<Element>
        {
            TextBlock(title).FontSize(13).FontWeight(Microsoft.UI.Text.FontWeights.SemiBold).Foreground(Theme.Ref("ChatTextBrush")),
        };
        if (count is { } value)
        {
            heading.Add(Meta("·").Opacity(0.5));
            heading.Add(Meta(value.ToString(CultureInfo.CurrentCulture)));
        }
        var revealed = !expanded || _hovered == id || _focused == id;
        heading.Add(Icon(expanded ? ChevronDown : ChevronRight, 12).Opacity(revealed ? 1 : 0));
        var content = Grid([GridSize.Auto, GridSize.Star()], [GridSize.Auto],
            HStack(4, heading.ToArray()).VAlign(VerticalAlignment.Center),
            expanded || meta is null ? Empty()
                : meta.HAlign(HorizontalAlignment.Right).VAlign(VerticalAlignment.Center).Margin(8, 0, 0, 0).Grid(column: 1));
        var action = string.Format(CultureInfo.CurrentCulture, expanded
            ? L("Chat_SessionDetails_HideSection", "Hide {0}")
            : L("Chat_SessionDetails_ShowSection", "Show {0}"), title);
        var toggle = Button(content, () => _setExpanded(_expanded.SetItem((_session, id), !expanded)))
            .Resources(ChatVisuals.ToolbarButtonResources)
            .Padding(0).BorderThickness(0).MinHeight(28)
            .HAlign(HorizontalAlignment.Stretch).HorizontalContentAlignment(HorizontalAlignment.Stretch)
            .OnPointerEntered((_, _) => _setHovered(id))
            .OnPointerExited((_, _) => { if (_hovered == id) _setHovered(null); })
            .OnGotFocus((_, args) => _setFocused(args.OriginalSource is Control { FocusState: FocusState.Pointer } ? null : id))
            .OnLostFocus((_, _) => _setFocused(null))
            .HeadingLevel(AutomationHeadingLevel.Level2)
            .HelpText(helpText ?? string.Empty)
            .AutomationName(action)
            .AutomationId($"ChatSessionDetails{id}Toggle");
        return VStack(0, toggle, expanded ? body().Margin(0, 2, 0, 0) : Empty())
            .Margin(0, 10, 0, 10).WithKey($"section-{id}");
    }

    private bool IsExpanded(string id, bool fallback) =>
        _expanded.TryGetValue((_session, id), out var expanded) ? expanded : fallback;

    private Element ShowAllToggle(string id, bool all, string label) =>
        Button(Meta(label, "ChatSecondaryTextBrush"),
                () => _setShowAll(all ? _showAll.Remove((_session, id)) : _showAll.Add((_session, id))))
            .Resources(ChatVisuals.ToolbarButtonResources).Padding(4, 2).BorderThickness(0).Margin(-4, 2, 0, 0)
            .AutomationName(label).AutomationId($"ChatSessionDetails{id}More");

    private Element PersonRow(ChatSessionDetailsPerson person)
    {
        var name = PersonName(person);
        if (person.Role != "Owner") return Row(RowLayout(PersonAvatar(person), Label(name)));
        var owner = PersonRole(person.Role);
        return Row(RowLayout(PersonAvatar(person), HStack(4,
            Label(name).AutomationName($"{name} {owner}"),
            Label(owner, "ChatMutedTextBrush").AccessibilityView(AccessibilityView.Raw))));
    }

    /// <summary>An owner or creator the Gateway names without a display identity: text only, as on the web.</summary>
    private static Element AttributionRow(ChatSessionDetailsPerson person) =>
        HStack(6, Label(PersonRole(person.Role), "ChatMutedTextBrush"), Label(PersonName(person))).Margin(0, 3, 0, 3);

    private Element PersonAvatar(ChatSessionDetailsPerson person)
    {
        var name = PersonName(person);
        var agent = AgentAvatarPresentation.Compose(Display(person.Identity?.Id) ?? name, null, name, null, null, null, person.AvatarUrl, null);
        var images = Props.AvatarImageSource;
        return NativeChatWelcomeAvatarElement.NativeChatWelcomeAvatar().Set(avatar => avatar.Update(agent, 16, images))
            .Size(16, 16).AccessibilityView(AccessibilityView.Raw);
    }

    private static string PersonName(ChatSessionDetailsPerson person) =>
        Display(person.Label) ?? Display(person.Identity?.Id) ?? PersonRole(person.Role);

    /// <summary>Icon, label and optional trailing text, with the icon centered in a fixed slot.</summary>
    private static Element RowLayout(Element icon, Element label, Element? trailing = null, double slot = 16) =>
        Grid([GridSize.Px(slot), GridSize.Star(), GridSize.Auto], [GridSize.Auto],
                icon.HAlign(HorizontalAlignment.Center).VAlign(VerticalAlignment.Center),
                label.VAlign(VerticalAlignment.Center).Margin(8, 0, 0, 0).Grid(column: 1),
                trailing is null ? Empty()
                    : trailing.MaxWidth(TrailingMaxWidth).VAlign(VerticalAlignment.Center).Margin(8, 0, 0, 0).Grid(column: 2))
            .Padding(4, 3).MinHeight(30);

    private static Element Row(Element layout, string? tooltip = null)
    {
        var row = Border(layout).Margin(-4, 0, -4, 0);
        return tooltip is null ? row : row.ToolTip(tooltip);
    }

    private static Element Clickable(Element layout, Action onClick, string name, string automationId,
        string? tooltip = null, string? status = null)
    {
        var button = Button(layout, onClick).Resources(ChatVisuals.ToolbarButtonResources).Padding(0).BorderThickness(0)
            .CornerRadius(6).HAlign(HorizontalAlignment.Stretch).HorizontalContentAlignment(HorizontalAlignment.Stretch)
            .Margin(-4, 0, -4, 0).ItemStatus(status ?? string.Empty).AutomationName(name).AutomationId(automationId);
        return tooltip is null ? button : button.ToolTip(tooltip);
    }

    private static Element DiffCounts(ChatSessionDetailsDiff diff) =>
        HStack(6,
                Meta("+" + diff.Additions.ToString(CultureInfo.CurrentCulture), "ChatCopySuccessBrush")
                    .HelpText(F("Chat_SessionDetails_DiffSummary", "{0} additions, {1} deletions", diff.Additions, diff.Deletions))
                    .AutomationId("ChatSessionDetailsDiffSummary"),
                Meta("\u2212" + diff.Deletions.ToString(CultureInfo.CurrentCulture), "SystemFillColorCriticalBrush")
                    .AccessibilityView(AccessibilityView.Raw))
            .Margin(24, 0, 0, 4);

    private static Element Icon(string data, double size = 15, string style = "ChatQueueIconStyle",
        Brush? stroke = null, double thickness = 1.75) =>
        ChatVisuals.OutlineIcon(data, style, "ChatSessionDetailsIcon", size, thickness, stroke);

    private static TextBlockElement Label(string text, string brush = "ChatTextBrush") =>
        TextBlock(text).FontSize(13).LineHeight(24).TextTrimming(TextTrimming.CharacterEllipsis).Foreground(Theme.Ref(brush));

    private static TextBlockElement Meta(string text, string brush = "ChatMutedTextBrush") =>
        TextBlock(text).FontSize(12).TextTrimming(TextTrimming.CharacterEllipsis).Foreground(Theme.Ref(brush));

    private static Element Note(string text) => Meta(text).TextWrapping(TextWrapping.Wrap).Margin(0, 4, 0, 4);

    /// <summary>Try again for a section whose read failed; the reader decides which states qualify.</summary>
    private IEnumerable<Element> RetryButton(DetailsSection section, ChatSessionDetailsReadState state)
    {
        if (Props.OnRetry is not { } retry || !ChatSessionDetailsReader.CanRetry(section, state))
            yield break;
        var label = L("Chat_SessionDetails_Retry", "Try again");
        yield return Button(TextBlock(label).FontSize(12), () => retry(section)).Resources(ChatVisuals.ToolbarButtonResources)
            .AutomationName(label).AutomationId($"ChatSessionDetails{section}Retry");
    }

    private static bool Hidden<T>(ChatSessionDetailsSection<T> section) where T : class =>
        section.State is ChatSessionDetailsReadState.Unsupported or ChatSessionDetailsReadState.Empty
        || section.State == ChatSessionDetailsReadState.Loading && section.Value is null;

    private static string Running => L("Chat_SessionDetails_AutomationRunning", "Running");

    private static string ShowLess => L("Chat_SessionDetails_ShowLess", "Show less");

    private static string L(string key, string fallback) => ReactorQuestionPanel.L(key, fallback);

    private static string F(string key, string fallback, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, L(key, fallback), args);

    private static string? Display(string? value)
    {
        var safe = NativeToolProjector.SanitizeToolDisplayValue(value);
        return safe.Length > 0 ? safe : null;
    }

    private static string? StateMessage(ChatSessionDetailsReadState state) => state switch
    {
        ChatSessionDetailsReadState.Loading => L("Chat_SessionDetails_Loading", "Loading…"),
        ChatSessionDetailsReadState.Partial => L("Chat_SessionDetails_Partial", "Some details may be missing."),
        ChatSessionDetailsReadState.Pending => L("Chat_SessionDetails_Pending", "Still being calculated."),
        ChatSessionDetailsReadState.Denied => L("Chat_SessionDetails_Denied", "You don't have permission to view this."),
        ChatSessionDetailsReadState.Unavailable => L("Chat_SessionDetails_Unavailable", "This information is unavailable."),
        ChatSessionDetailsReadState.Failed => L("Chat_SessionDetails_Failed", "Couldn't load this information."),
        _ => null,
    };

    private static string PersonRole(string role) => role switch
    {
        "Owner" => L("Chat_SessionDetails_PersonOwner", "Owner"),
        "Created by" => L("Chat_SessionDetails_PersonCreator", "Created by"),
        _ => L("Chat_SessionDetails_PersonParticipant", "Participant"),
    };

    private static string? RuntimeStatus(BoardProgressCard? card, ChatRunProgressPresentation? run, bool live)
    {
        if (run is { IsInProgress: true })
            return run.Label;
        return card?.Steps.Any(step => step.Status == StepStatus.InProgress) == true
            ? L("Chat_SessionDetails_ProgressPaused", "Paused")
            : null;
    }

    private static string? ProgressActionMessage(ChatSessionDetailsProgressActionState state) => state switch
    {
        ChatSessionDetailsProgressActionState.Refreshing =>
            L("Chat_SessionDetails_ProgressRefreshing", "Refreshing…"),
        ChatSessionDetailsProgressActionState.OutcomeUnconfirmed =>
            L("Chat_SessionDetails_ProgressRefreshUnconfirmed", "Refresh was not confirmed. Retrying reuses the same request."),
        ChatSessionDetailsProgressActionState.Failed =>
            L("Chat_SessionDetails_ProgressActionFailed", "The progress action was not confirmed. The latest card is being checked."),
        _ => null,
    };

    private static string ProgressStepStatus(StepStatus status, bool live) => status switch
    {
        StepStatus.Completed => L("Chat_SessionDetails_ProgressStepCompleted", "Completed"),
        StepStatus.InProgress => L(live ? "Chat_SessionDetails_ProgressStepInProgress" : "Chat_SessionDetails_ProgressPaused",
            live ? "In progress" : "Paused"),
        _ => L("Chat_SessionDetails_ProgressStepPending", "Pending"),
    };
}
