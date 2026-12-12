using System.Runtime.CompilerServices;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Animation;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hooks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OpenClaw.Chat;
using OpenClawTray.Helpers;
using Windows.Devices.Input;
using Windows.UI;
using static Microsoft.UI.Reactor.Factories;

namespace OpenClawTray.Chat;

/// <summary>
/// Authoritative production renderer for standalone tool calls and grouped tool activity.
/// </summary>
internal static class ToolCallCardRenderer
{
    private const int ToolDetailMaxChars = 4000;
    private const int WorkSettleMilliseconds = 200;
    private const int LiveHeadlineMilliseconds = 160;
    // Web chat-work-settle-in and chat-activity-headline-enter rise 6px and 3px with their fades.
    private const float WorkSettleRise = 6;
    private const float LiveHeadlineRise = 3;
    private const int LabelFadeMilliseconds = 150;
    private const double ToolDetailsActionSize = 28;
    private const double ToolDetailsCommandActionSize = 40;
    private const double ToolDetailsActionTopInset = 8;
    private const double ToolDetailsActionRightInset = 6;
    private const double ToolDetailsCommandTextInset = ToolDetailsCommandActionSize + 18;
    private const double ToolDetailsCommandMinHeight = ToolDetailsCommandActionSize + 2 * ToolDetailsActionTopInset;

    private static readonly ConditionalWeakTable<Expander, ActivityExpanderBinding>
        s_activityBindings = new();

    public static Element BuildStandalone(
        ChatTimelinePresentationContext props,
        ChatTimelineItem entry,
        bool isNested = false,
        IReadOnlyList<ChatToolCallNode>? children = null, (int Position, int Size)? set = null) =>
        Component<ToolResultCard, ToolResultCardProps>(new(props, entry, isNested, children, Set: set))
            .WithKey($"tool-result:{entry.Id}");

    internal static Element BuildStandaloneCore(
        ChatTimelinePresentationContext props, ChatTimelineItem entry, bool isNested,
        ChatToolOutputResult? recovered, Element recovery, Action onCollapse,
        bool showChevron = false, Action<bool>? onHeaderHover = null, Action<bool>? onHeaderFocus = null,
        Action<string, bool>? onExpansionChanged = null, IReadOnlyList<ChatToolCallNode>? children = null,
        bool revealDetails = false, IReadOnlySet<string>? closingKeys = null, string? toggledKey = null,
        (int Position, int Size)? set = null)
    {
        var details = BuildDetails(entry, recovered, reserveActionSpace: IsCommand(entry),
            preview: props.OnOpenToolDetails is not null && props.SessionId is not null);
        var hasDetails = details.Count > 0 || entry.ToolResultReference?.IsTruncated == true;
        var toolName = string.IsNullOrWhiteSpace(entry.ToolName)
            ? LocalizedOrDefault("Chat_Tool_FooterLabel", "Tool")
            : ChatToolRowPresentation.DisplayName(entry.ToolName);
        var statusLabel = entry.ToolResult == ChatToolCallStatus.InProgress && entry.ToolInputPreparing
            ? LocalizedOrDefault("Chat_Tool_Preparing", "Preparing input") : StatusLabel(entry.ToolResult);
        var preview = ToolPreview(entry);
        var row = ChatToolRowPresentation.Resolve(entry, props.ChildThreads);
        var rowText = RowText(row);
        var title = rowText ?? (string.IsNullOrWhiteSpace(preview) ? toolName : preview);
        var diffStat = ChatToolDiffStats.Resolve(entry);
        // Web step rows: muted title, a muted inline "failed", no trailing "Done".
        var outcomeLabel = OutcomeLabel(entry);
        var inlineStatus = outcomeLabel is not null
            ? TextBlock(outcomeLabel).FontSize(ChatVisuals.ToolRowFontSize).Foreground(Theme.Ref("TextFillColorSecondaryBrush"))
            : entry.ToolResult switch
        {
            ChatToolCallStatus.Success => SubagentStatus(row.Subagent),
            ChatToolCallStatus.Error => TextBlock(LocalizedOrDefault("Chat_Tool_FailedInline", "failed"))
                .FontSize(ChatVisuals.ToolRowFontSize)
                .Foreground(Theme.Ref("TextFillColorSecondaryBrush")),
            ChatToolCallStatus.Interrupted => TextBlock(statusLabel).FontSize(ChatVisuals.ToolRowFontSize)
                .Foreground(Theme.Ref("TextFillColorSecondaryBrush")),
            _ => null,
        };
        var expansionKey = ChatToolActivityPresentation.ToolRowKey(props.SessionId, props.TimelineGeneration, entry.Id);
        var isExpanded = props.ToolExpansionState?.IsExpanded(expansionKey, props.ToolCallsCollapseVersion) ?? false;
        // Like the web ToolRowContent, only read, search and fetch rows show their dimmed detail.
        var detail = rowText is not null && row.Verb is ChatToolRowVerb.Read or ChatToolRowVerb.Searched
            or ChatToolRowVerb.Fetched
                ? row.Verb == ChatToolRowVerb.Read && ChatToolRowLinks.WorkspaceFilePath(entry) is not null ? null : row.TargetDetail
                : null;
        // Screen readers hear the displayed title and state, including canonical outcomes.
        var displayedStatus = outcomeLabel ?? (entry.ToolResult == ChatToolCallStatus.Success
            ? row.Subagent is { } subagent ? SubagentStatusText(subagent) : statusLabel
            : entry.ToolResult == ChatToolCallStatus.Error
                ? LocalizedOrDefault("Chat_Tool_FailedInline", "failed") : statusLabel);
        var header = BuildRowHeader(
            ToolGlyph(entry),
            showChevron,
            isExpanded,
            BuildRowTitle(title, detail, entry.ToolResult is null or ChatToolCallStatus.InProgress,
                ResolveRowLink(props, entry, row), entry.Id),
            WithDiffStat(diffStat, inlineStatus),
            onHeaderHover,
            titleLabel: $"{title}|{detail}",
            statusLabel: $"{displayedStatus}|{statusLabel}|{diffStat?.Added}|{diffStat?.Removed}");
        var accessibleTitle = rowText is null ? toolName
            : string.IsNullOrWhiteSpace(detail) ? rowText : $"{rowText} {detail}";
        if (row.Title is not null && ChatToolRowPresentation.AccessibleCommand(entry) is { Length: > 0 } command
            && command != row.Title)
            accessibleTitle += $": {command}";
        // With an expansion state the Expander carries only the header, and the details render
        // below it: they grow open and shrink closed with real layout instead of the stock content
        // slide. A closing row keeps them briefly so they can shrink away.
        var detailsOutside = props.ToolExpansionState is not null;
        var closingDetails = detailsOutside && closingKeys?.Contains(expansionKey) == true;
        var showDetails = isExpanded || closingDetails;
        // Like a wrapper's nested rows, a row's details are built only once it opens, so long
        // histories of single calls do not build every hidden output. After the first open they
        // stay built (hidden while closed), so closing and reopening keeps the same output and
        // any recovered text.
        var bodyBuilt = hasDetails && (showDetails || props.ToolExpansionState is not { } detailsState ||
            detailsState.HasChoice(expansionKey, props.ToolCallsCollapseVersion));
        Element body = bodyBuilt
            ? Component<ToolDetailsBody, ToolDetailsBodyProps>(
                    new(props, entry, details, recovery, revealDetails && !detailsOutside))
                .Margin(0, 2, 0, 6)
            : Empty();
        // Web wrapper rows list their nested calls first, then their own input behind "Tool input".
        // Nested rows exist only while the wrapper is expanded.
        if (children is { Count: > 0 })
        {
            bodyBuilt = showDetails || props.ToolExpansionState is null;
            body = bodyBuilt
                ? BuildNestedToolBody(props, expansionKey, children,
                    hasDetails ? body : null, onExpansionChanged, revealDetails, closingKeys,
                    revealOnMount: !detailsOutside, toggledKey)
                : Empty();
        }
        Element detailsBelow = Empty();
        if (detailsOutside)
        {
            detailsBelow = bodyBuilt
                ? ChatMotion.Host(body)
                    .RevealWhenShown(isExpanded, closingDetails, animate: revealDetails,
                        ChatMotion.DisclosureRevealMilliseconds, ChatMotion.DisclosureCloseMilliseconds)
                    .IsVisible(showDetails)
                    .MinWidth(ChatVisuals.DisclosureDetailsMinWidth)
                : Empty();
            body = Empty();
        }
        var expander = Expander(
                $"{toolName} · {statusLabel}",
                body,
                props.ToolExpansionState is { } expansion
                    ? (Optional<bool>)expansion.IsExpanded(expansionKey, props.ToolCallsCollapseVersion) : default,
                expanded =>
                {
                    props.ToolExpansionState?.SetExplicit(expansionKey, expanded, props.ToolCallsCollapseVersion);
                    if (!expanded) onCollapse();
                    onExpansionChanged?.Invoke(expansionKey, expanded);
                })
            .HeaderContent(header)
            .OnUnmount(ChatVisuals.StopToolRowShimmers)
            .OnUnmountAdd(ChatVisuals.RestoreHeaderOnlyExpander)
            .MinHeight(ChatVisuals.ToolRowMinHeight)
            .Padding(0)
            .Background(Theme.Ref("SubtleFillColorTransparentBrush"))
            .BorderBrush(Theme.Ref("SubtleFillColorTransparentBrush"))
            .Resources(ChatVisuals.ToolRowExpanderResources)
            .Set(detailsOutside ? ChatVisuals.FlushHeaderOnlyExpander : ChatVisuals.FlushToolRowExpander)
            .HAlign(HorizontalAlignment.Stretch)
            .HorizontalContentAlignment(HorizontalAlignment.Stretch)
            .OnGotFocus((sender, args) => { if (IsOwnHeader(sender, args)) onHeaderFocus?.Invoke(true); })
            .OnLostFocus((sender, args) => { if (IsOwnHeader(sender, args)) onHeaderFocus?.Invoke(false); })
            .AutomationId($"ChatToolCall_{SanitizeAutomationId(entry.Id)}")
            .AutomationName(
                (string.IsNullOrEmpty(displayedStatus)
                    ? $"{LocalizedOrDefault("Chat_Tool_CallLabel", "Tool call")} {accessibleTitle}."
                    : $"{LocalizedOrDefault("Chat_Tool_CallLabel", "Tool call")} {accessibleTitle}. {displayedStatus}.") +
                (diffStat is null ? "" : $" {DiffStatDescription(diffStat)}."))
            .HelpText(preview)
            .WithKey($"tool-expander:{entry.Id}:collapse:{props.ToolCallsCollapseVersion}");

        if (set is { } siblings)
            expander = expander.PositionInSet(siblings.Position, siblings.Size);
        if (isNested)
        {
            expander = expander
                .FontSize(ChatVisuals.ToolRowFontSize)
                .MinHeight(ChatVisuals.ToolRowMinHeight)
                .Padding(0);
        }

        var reviews = (entry.ToolReviews ?? []).Select(review =>
        {
            var status = review.Status switch
            {
                "in_progress" => LocalizedOrDefault("Chat_Review_Working", "Provider review in progress"),
                "approved" => LocalizedOrDefault("Chat_Review_Approved", "Provider review approved"),
                "timed_out" => LocalizedOrDefault("Chat_Review_TimedOut", "Provider review timed out"),
                "aborted" => LocalizedOrDefault("Chat_Review_Aborted", "Provider review canceled"),
                _ => LocalizedOrDefault("Chat_Review_Denied", "Provider review did not approve the request"),
            };
            return VStack(4,
                TextBlock($"{review.Label}: {status}").TextWrapping(TextWrapping.Wrap).FontSize(12),
                string.IsNullOrEmpty(review.Rationale) ? Empty()
                    : TextBlock(review.Rationale).TextWrapping(TextWrapping.Wrap).FontSize(12)
                        .IsTextSelectionEnabled(true),
                TextBlock(string.Join(" · ", new[] { review.RiskLevel, review.UserAuthorization }
                    .Where(value => !string.IsNullOrEmpty(value))))
                    .FontSize(12).TextWrapping(TextWrapping.Wrap))
                .AutomationId("ChatToolReview").WithKey(review.Id);
        }).ToArray();
        return Border(VStack(4, [VStack(0, expander, detailsBelow.WithKey("tool-details")), .. reviews]))
            .Padding(0)
            .BorderThickness(0)
            .ThemedCorner(() => ChatVisuals.SurfaceRadius)
            .Background(Theme.Ref("SubtleFillColorTransparentBrush"));
    }

    private static Element BuildNestedToolBody(
        ChatTimelinePresentationContext props,
        string expansionKey,
        IReadOnlyList<ChatToolCallNode> children,
        Element? ownDetails,
        Action<string, bool>? onExpansionChanged,
        bool revealDetails,
        IReadOnlySet<string>? closingKeys,
        bool revealOnMount,
        string? toggledKey)
    {
        var rows = BuildSiblingTools(props, children, "child").ToList();
        if (ownDetails is not null)
        {
            var inputKey = expansionKey + "|input";
            var label = LocalizedOrDefault("Chat_Tool_InputSection", "Tool input");
            var inputExpanded = props.ToolExpansionState?.IsExpanded(inputKey, props.ToolCallsCollapseVersion) ?? false;
            // Like the row itself, the input section shows its details below a header-only Expander.
            var inputOutside = props.ToolExpansionState is not null;
            var inputClosing = inputOutside && closingKeys?.Contains(inputKey) == true;
            Element inputDetails = inputOutside && (inputExpanded || inputClosing)
                ? ChatMotion.Host(ownDetails)
                    .ExpandOnMount(ChatMotion.DisclosureRevealMilliseconds,
                        enabled: revealDetails && inputExpanded && toggledKey == inputKey)
                    .ShrinkWhen(inputClosing && !inputExpanded, ChatMotion.DisclosureCloseMilliseconds)
                    .MinWidth(ChatVisuals.DisclosureDetailsMinWidth)
                : Empty();
            var inputExpander = Expander(
                    label,
                    inputOutside ? Empty() : ownDetails,
                    props.ToolExpansionState is null ? default : (Optional<bool>)inputExpanded,
                    expanded =>
                    {
                        props.ToolExpansionState?.SetExplicit(inputKey, expanded, props.ToolCallsCollapseVersion);
                        onExpansionChanged?.Invoke(inputKey, expanded);
                    })
                .HeaderContent(BuildRowHeader(
                    FluentIconCatalog.ChevronR,
                    showChevron: true,
                    inputExpanded,
                    TextBlock(label).FontSize(ChatVisuals.ToolRowFontSize).Foreground(Theme.Ref("TextFillColorSecondaryBrush")),
                    null,
                    null))
                .OnUnmountAdd(ChatVisuals.RestoreHeaderOnlyExpander)
                .FontSize(ChatVisuals.ToolRowFontSize)
                .MinHeight(ChatVisuals.ToolRowMinHeight)
                .Padding(0)
                .Background(Theme.Ref("SubtleFillColorTransparentBrush"))
                .BorderBrush(Theme.Ref("SubtleFillColorTransparentBrush"))
                .Resources(ChatVisuals.ToolRowExpanderResources)
                .Set(inputOutside ? ChatVisuals.FlushHeaderOnlyExpander : ChatVisuals.FlushToolRowExpander)
                .HAlign(HorizontalAlignment.Stretch)
                .HorizontalContentAlignment(HorizontalAlignment.Stretch)
                .AutomationName(label)
                .WithKey("own-input-header");
            // Like every header-only disclosure, the header and its details share one panel.
            rows.Add(VStack(0, inputExpander, inputDetails.WithKey("own-input-details")).WithKey("own-input"));
        }
        // A thin guide line under the wrapper's icon center marks its nested calls,
        // 16 pixels before their rows, as on the web (.chat-tool-children).
        Element nested = Grid([GridSize.Auto, GridSize.Star()], [GridSize.Star()],
                Border(Empty()).Width(1).Margin(7, 0, 16, 0)
                    .Background(Theme.Ref("DividerStrokeColorDefaultBrush"))
                    .VAlign(VerticalAlignment.Stretch).Grid(column: 0)
                    .AccessibilityView(AccessibilityView.Raw).WithKey("nested-guide"),
                VStack(0, rows.ToArray()).Grid(column: 1));
        return ChatMotion.Host(nested)
            .ExpandOnMount(ChatMotion.DisclosureRevealMilliseconds, enabled: revealOnMount && revealDetails);
    }

    internal static Element BuildPanelDetails(
        ChatTimelinePresentationContext context, ChatTimelineItem entry, bool isActive = true) =>
        Component<ToolResultCard, ToolResultCardProps>(
            new(context, entry, IsNested: false, IsPanel: true, IsActive: isActive));

    internal static Element BuildPanelDetailsCore(
        ChatTimelineItem entry, ChatToolOutputResult? recovered, Element recovery) =>
        ScrollViewer(VStack(6, BuildDetailsCard(BuildDetails(entry, recovered, panel: true)),
                recovery.WithKey("recovery")).Margin(16))
            .AutomationId("ConversationToolDetailsReader")
            .Set(scroll =>
            {
                scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            });

    private sealed record ToolDetailsBodyProps(
        ChatTimelinePresentationContext Context, ChatTimelineItem Entry, List<Element> Details, Element Recovery,
        bool Reveal = false);

    private sealed class ToolDetailsBody : Component<ToolDetailsBodyProps>
    {
        public override Element Render()
        {
            var (hovered, setHovered) = UseState(false);
            var (focused, setFocused) = UseState(false);
            var (actionFocused, setActionFocused) = UseState(false);
            var entry = Props.Entry;
            var context = Props.Context;
            var command = IsCommand(entry);
            var touch = new TouchCapabilities().TouchPresent != 0;
            var canOpen = context.OnOpenToolDetails is not null && context.SessionId is not null;
            void OpenDetails()
            {
                if (context.OnOpenToolDetails is { } open && context.SessionId is { } session)
                    open(ChatToolDetailRequest.Capture(
                        session, context.TimelineGeneration, context.HistoryRevision, entry));
            }
            var label = LocalizationHelper.GetString("Chat_Panel_OpenDetails");
            var size = command || touch ? ToolDetailsCommandActionSize : ToolDetailsActionSize;
            var action = Button(
                    TextBlock(FluentIconCatalog.OpenPane)
                        .FontFamily(FluentIconCatalog.SymbolThemeFontFamily)
                        .FontSize(ChatVisuals.ActionIconSize)
                        .AccessibilityView(Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw)
                        .Set(text => text.IsTextScaleFactorEnabled = false),
                    OpenDetails)
                .SubtleButton()
                .Resources(resources =>
                {
                    ChatVisuals.ToolbarButtonResources(resources);
                    resources.Set("ButtonBackgroundPointerOver", Theme.Ref("ChatToolActionHoverBrush"))
                        .Set("ButtonForegroundPointerOver", Theme.Ref("ChatToolActionHoverForegroundBrush"))
                        .Set("ButtonForegroundPressed", Theme.Ref("ChatTextBrush"));
                })
                .Width(size).Height(size).MinWidth(size).MinHeight(size).Padding(4)
                .BorderThickness(0)
                .Background(Theme.Ref(actionFocused ? "ChatToolActionHoverBrush" : "SubtleFillColorTransparentBrush"))
                .Foreground(Theme.Ref(actionFocused ? "ChatToolActionHoverForegroundBrush" : "ChatSecondaryTextBrush"))
                .OnGotFocus((_, _) => setActionFocused(true))
                .OnLostFocus((_, _) => setActionFocused(false))
                .AutomationId($"ChatToolDetails_{SanitizeAutomationId(entry.Id)}")
                .AutomationName(label)
                .ToolTip(label)
                .IsEnabled(canOpen)
                .IsVisible(canOpen)
                .HAlign(HorizontalAlignment.Right)
                // Opacity preserves keyboard access and layout while pointer/focus reveals the command action.
                .Opacity(!command || hovered || focused || touch ? 1 : 0);
            var title = ToolPreview(entry);
            if (string.IsNullOrWhiteSpace(title))
                title = entry.ToolName ?? LocalizedOrDefault("Chat_Tool_FooterLabel", "Tool");
            // Availability only changes actions, never the reader's parent or command text inset.
            var content = Grid([GridSize.Star()], [GridSize.Auto, GridSize.Auto, GridSize.Auto],
                VStack(0, Props.Details.ToArray()).WithKey("sections").Grid(row: command ? 0 : 2),
                command
                    ? action.VAlign(VerticalAlignment.Top)
                        .Margin(0, ToolDetailsActionTopInset, ToolDetailsActionRightInset, 0)
                        .Grid(row: 0).WithKey("open-details")
                    : Grid([GridSize.Star(), GridSize.Auto], [GridSize.Auto],
                        TextBlock(title).FontSize(12).TextTrimming(TextTrimming.CharacterEllipsis)
                            .Foreground(Theme.Ref("ChatSecondaryTextBrush"))
                            .VAlign(VerticalAlignment.Center).Grid(column: 0),
                        action.Grid(column: 1).WithKey("open-details"))
                        .Margin(ChatVisuals.DetailHorizontalInset, 4, ToolDetailsActionRightInset, 4)
                        .IsVisible(canOpen).Grid(row: 0)
                        .AutomationId("ChatToolDetailsHeader").WithKey("detail-header"),
                !command && canOpen
                    ? Border(Empty()).Height(1).Background(Theme.Ref("ChatStrokeBrush"))
                        .AccessibilityView(AccessibilityView.Raw).Grid(row: 1).WithKey("detail-header-divider")
                    : Empty())
                .MinHeight(command ? ToolDetailsCommandMinHeight : 0);
            var card = BuildDetailsCard(content)
                .AutomationId($"ChatToolDetailsCard_{SanitizeAutomationId(entry.Id)}")
                .OnPointerEntered((_, _) => setHovered(true))
                .OnPointerExited((_, _) => setHovered(false))
                .OnGotFocus((_, _) => setFocused(true))
                .OnLostFocus((_, _) => setFocused(false));
            var body = VStack(4, card, Props.Recovery.WithKey("recovery"));
            // Only a user-opened row grows its details open; history and re-realized rows appear at rest.
            return ChatMotion.Host(body)
                .ExpandOnMount(ChatMotion.DisclosureRevealMilliseconds, enabled: Props.Reveal);
        }
    }

    private static List<Element> BuildDetails(
        ChatTimelineItem entry, ChatToolOutputResult? recovered, bool panel = false,
        bool reserveActionSpace = false, bool preview = true)
    {
        var details = new List<Element>();
        var fullInput = entry.ToolName == "sessions_yield" ? null : entry.ToolInputDetails;
        var displayArgs = fullInput is not null
            ? fullInput.Unavailable
                ? LocalizedOrDefault("Chat_Tool_InputTooLarge", "Tool input exceeds the safe display limit.")
                : string.Join("\n\n", new[] { fullInput.Command, fullInput.Text }.Where(text => !string.IsNullOrEmpty(text)))
            : entry.ToolName != "sessions_yield" && entry.ToolArgs is { Count: > 0 }
                ? FormatToolDisplayArgs(entry.ToolArgs)
                : string.Empty;
        if (!string.IsNullOrWhiteSpace(displayArgs))
        {
            details.Add(BuildDetailSection(
                LocalizedOrDefault("Chat_Tool_InputSection", "Tool input"),
                displayArgs, entry, panel, reserveActionSpace: reserveActionSpace).WithKey("input"));
        }
        else if (entry.ToolName != "sessions_yield" && !string.IsNullOrWhiteSpace(entry.Text) &&
            !string.Equals(entry.Text, entry.ToolName, StringComparison.Ordinal))
        {
            details.Add(BuildDetailSection(
                LocalizedOrDefault("Chat_Tool_InputSection", "Tool input"),
                entry.Text, entry, panel, reserveActionSpace: reserveActionSpace).WithKey("input"));
        }

        var output = recovered?.Output ?? entry.ToolOutput;
        if (!string.IsNullOrWhiteSpace(output))
        {
            if (details.Count > 0)
                details.Add(Border(Empty()).Height(1).Background(Theme.Ref("ChatStrokeBrush"))
                    .AccessibilityView(AccessibilityView.Raw).WithKey("input-output-divider"));
            details.Add(BuildDetailSection(
                LocalizedOrDefault(
                    entry.ToolResult == ChatToolCallStatus.Error
                        ? "Chat_Tool_ErrorLabel"
                        : "Chat_Tool_OutputLabel",
                    entry.ToolResult == ChatToolCallStatus.Error
                        ? "Tool error"
                        : "Tool output"),
                panel || !preview ? output : ChatToolRowPresentation.PreviewOutput(output).Text,
                panel: panel, commandOutput: IsCommand(entry),
                reserveActionSpace: reserveActionSpace && details.Count == 0).WithKey("output"));
            var hiddenLines = preview ? ChatToolRowPresentation.PreviewOutput(output).HiddenLines : 0;
            var truncated = entry.ToolResultReference?.IsTruncated == true;
            if (!panel && (truncated || hiddenLines > 0))
            {
                var label = truncated
                    ? LocalizationHelper.GetString(preview ? "Chat_Tool_MoreOutput" : "Chat_ToolRecovery_Missing")
                    : string.Format(System.Globalization.CultureInfo.CurrentCulture,
                        LocalizationHelper.GetString(hiddenLines == 1
                            ? "Chat_Tool_MoreLineFormat" : "Chat_Tool_MoreLinesFormat"), hiddenLines);
                details.Add(TextBlock(label)
                    .FontSize(12).Foreground(Theme.Ref("ChatSecondaryTextBrush"))
                    .TextWrapping(TextWrapping.Wrap)
                    .Margin(ChatVisuals.DetailHorizontalInset, 0,
                        ChatVisuals.DetailHorizontalInset, ChatVisuals.DetailVerticalInset)
                    .AutomationId($"ChatToolMoreLines_{SanitizeAutomationId(entry.Id)}")
                    .WithKey("more-lines"));
            }
        }

        // Inline and panel readers share the sanitized input, literal output and outcome.
        var outcome = OutcomeLabel(entry) ?? (entry.ToolResult switch
        {
            ChatToolCallStatus.Success => LocalizedOrDefault("Chat_Tool_Completed", "Completed"),
            ChatToolCallStatus.Error => LocalizedOrDefault("Chat_Tool_FailedInline", "failed"),
            ChatToolCallStatus.Interrupted => StatusLabel(entry.ToolResult),
            _ => null,
        });
        if (details.Count > 0 && outcome is not null)
        {
            details.Add(Border(Empty()).Height(1).Background(Theme.Ref("ChatStrokeBrush")).WithKey("outcome-divider"));
            details.Add(TextBlock(outcome)
                .FontSize(11)
                .Foreground(Theme.Ref("TextFillColorSecondaryBrush"))
                .HAlign(HorizontalAlignment.Right)
                .Margin(14, 6, 14, 8)
                .AutomationId("ChatToolOutcome")
                .WithKey("outcome"));
        }
        return details;
    }

    private static Element BuildDetailsCard(List<Element> details) =>
        details.Count == 0
            ? Empty()
            : BuildDetailsCard(VStack(0, details.ToArray()));

    private static BorderElement BuildDetailsCard(Element content) =>
        Border(content)
                .ThemedCorner(() => ChatVisuals.SurfaceRadius)
                .BorderThickness(1)
                .BorderBrush(Theme.Ref("ChatStrokeBrush"))
                .Background(Theme.Ref("SubtleFillColorTransparentBrush"))
                .WithKey("details-card");

    private static Element BuildDetailSection(
        string label, string content, ChatTimelineItem? input = null, bool panel = false,
        bool commandOutput = false, bool reserveActionSpace = false)
    {
        // Selection lives on the record (see ChatMarkdownPresentation.CodeBlock): a
        // setter-only value is overwritten with false whenever Reactor mounts a
        // recycled control.
        var body = (RichTextBlock(content) with { IsTextSelectionEnabled = true })
            .Set(text =>
            {
                // Reactor pools RichTextBlocks without clearing Markdown highlighters.
                text.TextHighlighters.Clear();
                text.ClearValue(Microsoft.UI.Xaml.Controls.RichTextBlock.ForegroundProperty);
                text.ClearValue(UIElement.OpacityProperty);
                text.Style = (Style)Application.Current.Resources[
                    commandOutput ? "ChatCommandOutputRichTextStyle" : "ChatRichTextStyle"];
                text.TextWrapping = TextWrapping.Wrap;
                text.FontSize = 12;
                text.FontWeight = FontWeights.Normal;
                text.FontFamily = new FontFamily(ChatVisuals.CodeFontFamily);
                ChatToolInputSyntax.Apply(text, content, input);
            })
            .FollowCodeFont();

        return Border(panel ? body.AutomationName(label) : ScrollViewer(body)
                .AutomationName(label)
                .Set(scrollViewer =>
                {
                    scrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                    scrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                })
                .MaxHeight(240))
            .Padding(ChatVisuals.DetailHorizontalInset, ChatVisuals.DetailVerticalInset,
                reserveActionSpace ? ToolDetailsCommandTextInset : ChatVisuals.DetailHorizontalInset,
                ChatVisuals.DetailVerticalInset)
            .MinHeight(reserveActionSpace ? ToolDetailsCommandMinHeight : 0);
    }

    private static bool IsCommand(ChatTimelineItem entry) =>
        ChatToolActivityPresentation.Classify(entry.ToolName, entry.ToolArgs) == ChatToolActivityCategory.Command;

    private static string FormatToolDisplayArgs(System.Text.Json.Nodes.JsonObject args)
    {
        var lines = new List<string>();
        foreach (var key in NativeToolProjector.DisplayArgumentKeys)
        {
            if (args[key] is System.Text.Json.Nodes.JsonValue value
                && value.TryGetValue<string>(out var text)
                && !string.IsNullOrWhiteSpace(text))
            {
                lines.Add($"{key}: {text}");
            }
        }

        var display = string.Join('\n', lines);
        return display.Length <= ToolDetailMaxChars
            ? display
            : display[..ToolDetailMaxChars] + "\n\u2026(truncated)";
    }

    public static Element BuildActivity(
        ChatTimelinePresentationContext props,
        ChatToolActivityRow activity,
        ChatToolActivityExpansionState expansionState,
        Func<ChatTimelineItem, Element>? buildWorkEntry = null,
        bool animateEntrance = false) =>
        Component<ToolActivityCard, ToolActivityCardProps>(
            new ToolActivityCardProps(props, activity, expansionState, buildWorkEntry, animateEntrance))
            .WithKey($"tool-activity:{activity.Key}");

    internal static Element BuildActivityCore(
        ChatTimelinePresentationContext props,
        ChatToolActivityRow activity,
        bool isExpanded,
        Action<bool> onUserExpansionChanged,
        Func<ChatTimelineItem, Element>? buildWorkEntry = null,
        bool animateEntrance = false,
        bool reducedMotion = true,
        bool showChevron = false,
        Action<bool>? onHeaderHover = null,
        Action<bool>? onHeaderFocus = null,
        bool revealDetails = false,
        bool closing = false,
        ChatToolActivityHeadline? selectedHeadline = null,
        bool canonicalHeadline = false)
    {
        var summary = activity.Summary
            ?? throw new ArgumentException("An activity row requires a summary.", nameof(activity));
        // The web group header shows blocked/unknown counts in both disclosure states.
        // Failed/skipped stay on the individual rows revealed by expansion.
        var formattedSummary = FormatSummary(summary with { FailedCount = 0, SkippedCount = 0 });
        var runningTool = canonicalHeadline ? selectedHeadline?.Tool : summary.NewestRunningTool;
        var runningPreview = selectedHeadline?.Title ?? (runningTool is null ? string.Empty
            : ChatToolRowPresentation.Resolve(runningTool, props.ChildThreads) is var runningRow &&
                RowText(runningRow) is { } runningText
                ? runningText : ToolPreview(runningTool));
        var hasRunningTitle = runningTool is not null && !string.IsNullOrWhiteSpace(runningPreview);
        var headlineRunning = canonicalHeadline ? selectedHeadline?.Running == true : summary.IsRunning;
        var summaryText = activity.IsCompletedWork
            ? activity.DurationMs is { } duration
                ? string.Format(LocalizedOrDefault("Chat_Activity_WorkedFor", "Worked for {0}"),
                    ChatRunProgressProjection.ElapsedMilliseconds(duration))
                : LocalizedOrDefault("Chat_Activity_Worked", "Worked")
            : hasRunningTitle ? runningPreview + (headlineRunning ? "\u2026" : "") : formattedSummary;
        var badges = summary with
        {
            Counts = [], FailedCount = 0, SkippedCount = 0,
            BlockedCount = hasRunningTitle ? summary.BlockedCount : 0,
            UnknownCount = hasRunningTitle ? summary.UnknownCount : 0,
        };
        var badgeText = badges.FailedCount + badges.BlockedCount + badges.SkippedCount + badges.UnknownCount > 0
            ? FormatSummary(badges) : null;
        string AutomationName(bool expanded) => string.Format(
            summary.ToolCount == 1
                ? LocalizedOrDefault("Chat_Activity_AutomationFormatOne", "Activity: {0}. {1} tool. {2}.")
                : LocalizedOrDefault("Chat_Activity_AutomationFormat", "Activity: {0}. {1} tools. {2}."),
            badgeText is null ? summaryText : summaryText + " · " + badgeText,
            summary.ToolCount,
            expanded
                ? LocalizedOrDefault("Chat_Activity_Expanded", "Expanded")
                : LocalizedOrDefault("Chat_Activity_Collapsed", "Collapsed"));
        var collapsedAutomationName = AutomationName(expanded: false);
        var expandedAutomationName = AutomationName(expanded: true);
        // A closing group keeps its details briefly so they can shrink away instead of snapping shut.
        var showDetails = isExpanded || closing;
        Element details = !showDetails
            ? Empty()
            : activity.Work is { } work
                ? VStack(
                    0,
                    [
                        WorkDivider("work-separator"),
                        .. BuildWorkRows(props, work, buildWorkEntry),
                    ])
                : VStack(
                    0,
                    BuildSiblingTools(props, ChatToolActivityPresentation.GroupNested(activity.Tools), "activity-entry").ToArray());
        if (showDetails)
            details = ChatMotion.Host(details)
                .ExpandOnMount(ChatMotion.DisclosureRevealMilliseconds, enabled: revealDetails && isExpanded)
                .ShrinkWhen(closing && !isExpanded, ChatMotion.DisclosureCloseMilliseconds)
                .MinWidth(ChatVisuals.DisclosureDetailsMinWidth);

        var headlineText = activity.IsCompletedWork && isExpanded && summary.ToolCount > 0
            ? summaryText + " · " + string.Format(
                summary.ToolCount == 1
                    ? LocalizedOrDefault("Chat_Activity_ToolCallsOne", "{0} tool call")
                    : LocalizedOrDefault("Chat_Activity_ToolCallsMany", "{0} tool calls"),
                summary.ToolCount)
            : summaryText;
        var headline = ChatVisuals.ActivityText(headlineText, headlineRunning)
            .WithKey($"activity-headline:{runningTool?.Id ?? "settled"}");
        if (!reducedMotion && headlineRunning)
            headline = headline.Transition(
                Transition.Enter(Transition.Fade), Curve.Ease(LiveHeadlineMilliseconds, Easing.EaseOut));
        headline = headline.RiseWithTransition(LiveHeadlineRise, LiveHeadlineMilliseconds,
            enabled: !reducedMotion && headlineRunning);

        var titleLabel = headlineRunning ? "running" : summaryText;
        var header = activity.IsCompletedWork
            ? BuildWorkHeader(showChevron, isExpanded, headline, onHeaderHover, titleLabel)
            : BuildRowHeader(
                runningTool is not null ? ToolGlyph(runningTool) : FluentIconCatalog.BulletedList,
                showChevron,
                isExpanded,
                headline,
                badgeText is not null ? TextBlock(badgeText)
                    .FontSize(ChatVisuals.ToolRowFontSize).Foreground(Theme.Ref("TextFillColorSecondaryBrush")) : null,
                onHeaderHover,
                titleLabel: titleLabel,
                statusLabel: badgeText);
        // Keep main's layout-owned disclosure reveal instead of the stock content slide.
        var expander = Expander(
                summaryText,
                Empty())
            .HeaderContent(header)
            .OnUnmount(ChatVisuals.StopToolRowShimmers)
            .OnUnmountAdd(ChatVisuals.RestoreHeaderOnlyExpander)
            .MinHeight(ChatVisuals.ToolRowMinHeight)
            .Padding(0)
            .Background(Theme.Ref("SubtleFillColorTransparentBrush"))
            .BorderBrush(Theme.Ref("SubtleFillColorTransparentBrush"))
            .Resources(ChatVisuals.ToolRowExpanderResources)
            .HAlign(HorizontalAlignment.Stretch)
            .HorizontalContentAlignment(HorizontalAlignment.Stretch)
            .OnGotFocus((sender, args) => { if (IsOwnHeader(sender, args)) onHeaderFocus?.Invoke(true); })
            .OnLostFocus((sender, args) => { if (IsOwnHeader(sender, args)) onHeaderFocus?.Invoke(false); })
            .AutomationId($"ChatToolActivity_{SanitizeAutomationId(activity.IsCompletedWork ? activity.Key : activity.Tools[0].Id)}")
            .Set(control =>
            {
                ChatVisuals.FlushHeaderOnlyExpander(control);
                ApplyActivityExpander(
                    control,
                    onUserExpansionChanged,
                    isExpanded,
                    collapsedAutomationName,
                    expandedAutomationName);
            })
            .AutomationName(isExpanded ? expandedAutomationName : collapsedAutomationName)
            .WithKey(activity.Key);

        Element card = Border(VStack(0, expander, details.WithKey("activity-details")))
            .Padding(0)
            .Background(Theme.Ref("SubtleFillColorTransparentBrush"))
            .BorderThickness(0)
            .ThemedCorner(() => ChatVisuals.SurfaceRadius);
        // Like the web work group, a line sits under the Worked header. Once open, the body's own
        // separator takes that place, so the line is never doubled. The line stays outside the rounded
        // card so its corners do not clip the ends.
        if (activity.IsCompletedWork)
            card = VStack(0, card, isExpanded ? Empty() : WorkDivider("work-divider"));
        var settle = activity.IsCompletedWork && animateEntrance && !reducedMotion;
        card = card.RiseWithTransition(WorkSettleRise, WorkSettleMilliseconds, enabled: settle);
        return settle
            ? card.Transition(Transition.Enter(Transition.Fade), Curve.Ease(WorkSettleMilliseconds, Easing.EaseOut))
            : card;
    }

    internal static string FormatSummary(ChatToolActivitySummary summary)
        => ChatToolActivityFormatter.Format(summary, CreateFormatTemplates());

    private static IEnumerable<Element> BuildSiblingTools(ChatTimelinePresentationContext props,
        IReadOnlyList<ChatToolCallNode> nodes, string keyPrefix) =>
        nodes.Select((node, i) => BuildStandalone(props, node.Tool, isNested: true, node.Children, (i + 1, nodes.Count))
            .WithKey($"{keyPrefix}:{node.Tool.Id}"));

    private static IEnumerable<Element> BuildWorkRows(ChatTimelinePresentationContext props,
        IReadOnlyList<ChatTimelineItem> work, Func<ChatTimelineItem, Element>? buildWorkEntry)
    {
        var rows = ChatToolActivityPresentation.ProjectWork(work, props.SessionId, props.TimelineGeneration);
        var count = rows.Count(row => row.Entry?.Kind == ChatTimelineItemKind.ToolCall);
        var position = 0;
        foreach (var row in rows)
        {
            var element = row.IsActivityGroup ? BuildActivity(props, row, props.ToolExpansionState ?? new(), buildWorkEntry)
                : row.Entry!.Kind == ChatTimelineItemKind.ToolCall
                    ? BuildStandalone(props, row.Entry, isNested: true, set: (++position, count))
                    : buildWorkEntry?.Invoke(row.Entry) ?? Empty();
            yield return element.WithKey($"work-row:{row.Key}");
        }
    }

    /// <summary>Row text in web order: a subagent's label, a command's purpose or prompt, then verb and target.</summary>
    internal static string? RowText(ChatToolRowView row)
    {
        if (row.Subagent is { } subagent)
            return subagent.Label;
        if (row.Title is { } title)
            return title;
        if (row.Command is { } command)
            return "$ " + command;
        if (row.Verb is not { } verb)
            return null;
        var target = row.FileCount > 1
            ? string.Format(LocalizedOrDefault("Chat_Tool_FilesCount", "{0} files"), row.FileCount)
            : row.Target;
        return string.IsNullOrWhiteSpace(target) ? null : $"{VerbLabel(verb)} {target}";
    }

    private static string VerbLabel(ChatToolRowVerb verb) => verb switch
    {
        ChatToolRowVerb.Read => LocalizedOrDefault("Chat_ToolVerb_Read", "Read"),
        ChatToolRowVerb.Edit => LocalizedOrDefault("Chat_ToolVerb_Edit", "Edit"),
        ChatToolRowVerb.Editing => LocalizedOrDefault("Chat_ToolVerb_Editing", "Editing"),
        ChatToolRowVerb.Edited => LocalizedOrDefault("Chat_ToolVerb_Edited", "Edited"),
        ChatToolRowVerb.Create => LocalizedOrDefault("Chat_ToolVerb_Create", "Create"),
        ChatToolRowVerb.Creating => LocalizedOrDefault("Chat_ToolVerb_Creating", "Creating"),
        ChatToolRowVerb.Created => LocalizedOrDefault("Chat_ToolVerb_Created", "Created"),
        ChatToolRowVerb.Delete => LocalizedOrDefault("Chat_ToolVerb_Delete", "Delete"),
        ChatToolRowVerb.Deleting => LocalizedOrDefault("Chat_ToolVerb_Deleting", "Deleting"),
        ChatToolRowVerb.Deleted => LocalizedOrDefault("Chat_ToolVerb_Deleted", "Deleted"),
        ChatToolRowVerb.Change => LocalizedOrDefault("Chat_ToolVerb_Change", "Change"),
        ChatToolRowVerb.Changing => LocalizedOrDefault("Chat_ToolVerb_Changing", "Changing"),
        ChatToolRowVerb.Changed => LocalizedOrDefault("Chat_ToolVerb_Changed", "Changed"),
        ChatToolRowVerb.Write => LocalizedOrDefault("Chat_ToolVerb_Write", "Write"),
        ChatToolRowVerb.Writing => LocalizedOrDefault("Chat_ToolVerb_Writing", "Writing"),
        ChatToolRowVerb.Wrote => LocalizedOrDefault("Chat_ToolVerb_Wrote", "Wrote"),
        ChatToolRowVerb.Searched => LocalizedOrDefault("Chat_ToolVerb_Searched", "Searched"),
        _ => LocalizedOrDefault("Chat_ToolVerb_Fetched", "Fetched"),
    };

    // A dimmed detail (directory or search scope) follows the title. The title takes the star
    // column so it trims with an ellipsis; the detail is capped and trims on its own.
    // A row link replaces only the title text; the dimmed detail and the header toggle stay as they are.
    private static Element BuildRowTitle(string title, string? detail, bool running,
        RowLink? link = null, string? entryId = null)
    {
        Element text = link is not null && entryId is not null
            ? BuildRowLink(title, link, entryId, running)
            : ChatVisuals.ActivityText(title, running);
        if (string.IsNullOrWhiteSpace(detail))
            return text.WithKey("preview");
        return Grid([GridSize.Star(), GridSize.Auto], [GridSize.Auto],
                text.Grid(column: 0).VAlign(VerticalAlignment.Center),
                TextBlock(detail)
                    .FontSize(ChatVisuals.ActivityTextFontSize)
                    .Foreground(Theme.Ref("TextFillColorTertiaryBrush"))
                    .TextWrapping(TextWrapping.NoWrap)
                    .TextTrimming(TextTrimming.CharacterEllipsis)
                    .MaxWidth(ChatVisuals.ToolRowDetailMaxWidth)
                    .Margin(6, 0, 0, 0)
                    .Grid(column: 1)
                    .VAlign(VerticalAlignment.Center))
            .WithKey("preview-detail");
    }

    // A settled launch reports its subagent's own state: running, failed, stopped or elapsed time.
    // An unknown or stale outcome (Ended) is never presented like a finished run.
    private static string? SubagentStatusText(ChatSpawnedSubagent? subagent) => subagent?.Status switch
    {
        null or ChatSubagentStatus.Ended => null,
        ChatSubagentStatus.Failed => LocalizedOrDefault("Chat_Tool_FailedInline", "failed"),
        ChatSubagentStatus.Stopped => LocalizedOrDefault("Chat_Tool_SubagentStopped", "stopped"),
        ChatSubagentStatus.Done => subagent.Elapsed is { } elapsed
            ? ChatRunProgressProjection.ElapsedMilliseconds(elapsed.TotalMilliseconds) : null,
        _ => LocalizedOrDefault("Chat_Tool_SubagentRunning", "running"),
    };

    private static Element? SubagentStatus(ChatSpawnedSubagent? subagent) =>
        SubagentStatusText(subagent) is { } label
            ? TextBlock(label)
                .FontSize(ChatVisuals.ToolRowFontSize)
                .Foreground(Theme.Ref(subagent!.Status == ChatSubagentStatus.Failed
                    ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush"))
            : null;

    private sealed record RowLink(Action Open, string AutomationName);

    /// <summary>
    /// A file row opens its workspace file; a launch row opens its subagent session once that session
    /// is known. The Expander header keeps its own expand/collapse toggle around the link.
    /// </summary>
    private static RowLink? ResolveRowLink(ChatTimelinePresentationContext props, ChatTimelineItem entry, ChatToolRowView row)
    {
        if (props.OnOpenWorkspaceFile is { } openFile && ChatToolRowLinks.WorkspaceFilePath(entry) is { } path)
        {
            var name = NativeToolProjector.SanitizeToolDisplayValue(ChatWorkspaceFileRequest.FileName(path));
            return new(() => openFile(path), LocalizationHelper.Format("Chat_Tool_OpenFile", name));
        }
        if (props.OnOpenSession is { } openSession &&
            row.Subagent is { ChildSessionKey: { } key } subagent &&
            props.CanOpenSession?.Invoke(key) == true)
            return new(() =>
            {
                if (props.CanOpenSession?.Invoke(key) == true)
                    openSession(key);
            }, LocalizationHelper.Format("Chat_Tool_OpenSubagent", subagent.Label));
        return null;
    }

    private static Element BuildRowLink(string title, RowLink link, string entryId, bool running) =>
        Button(TextBlock(title)
                .FontSize(ChatVisuals.ActivityTextFontSize)
                .Foreground(Theme.Ref("AccentTextFillColorPrimaryBrush"))
                .TextWrapping(TextWrapping.NoWrap)
                .TextTrimming(TextTrimming.CharacterEllipsis)
                .WithTextShimmer(running), link.Open)
            .SubtleButton()
            .Padding(2, 0)
            .MinHeight(0)
            .MinWidth(0)
            .AutomationName(link.AutomationName)
            // Row-specific so focus restoration never matches a pooled button reused by another row.
            .AutomationId($"ChatToolRowLink_{SanitizeAutomationId(entryId)}")
            .WithKey("row-link");

    /// <summary>Web-style "+N -M" counts before the inline status; zeros stay visible as on the web.</summary>
    private static Element? WithDiffStat(ChatToolDiffStat? stat, Element? status)
    {
        if (stat is null)
            return status;
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        var chips = HStack(4,
                TextBlock("+" + stat.Added.ToString(culture)).FontSize(ChatVisuals.ToolRowFontSize)
                    .Foreground(Theme.Ref("SystemFillColorSuccessBrush")),
                TextBlock("-" + stat.Removed.ToString(culture)).FontSize(ChatVisuals.ToolRowFontSize)
                    .Foreground(Theme.Ref("SystemFillColorCriticalBrush")))
            .AutomationName(DiffStatDescription(stat))
            .AutomationId("ChatToolDiffStat")
            .WithKey("diff-stat");
        return status is null ? chips : HStack(6, chips, status);
    }

    private static string DiffStatDescription(ChatToolDiffStat stat) =>
        LocalizationHelper.Format("Chat_Tool_DiffStat", stat.Added, stat.Removed);

    private static string ToolPreview(ChatTimelineItem entry)
    {
        if (entry.ToolName == "sessions_yield")
            return string.Empty;

        if (!string.IsNullOrWhiteSpace(entry.ToolInputDetails?.Preview))
            return entry.ToolInputDetails.Preview;

        return NativeToolProjector.SanitizeToolDisplayValue(
            NativeToolProjector.FirstToolDisplayValue(entry.ToolArgs));
    }

    // A fixed width keeps the title column the same for the 14pt glyph and the 12pt chevron. No
    // fixed height: a taller box draws the glyph at its top, above the title's centre line.
    private static TextBlockElement ToolIcon(string glyph, double fontSize = 14) =>
        TextBlock(glyph)
            .FontFamily(FluentIconCatalog.SymbolThemeFontFamily)
            .FontSize(fontSize)
            .Foreground(Theme.Ref("TextFillColorSecondaryBrush"))
            .AccessibilityView(AccessibilityView.Raw)
            .Set(text => text.IsTextScaleFactorEnabled = false)
            .Width(16);

    /// <summary>
    /// Tool row header: leading icon (a chevron while hovered or focused), the title, then an
    /// optional inline status. The left-aligned grid keeps the status right after the title
    /// while still trimming long titles.
    /// </summary>
    private static Element BuildRowHeader(
        string glyph,
        bool showChevron,
        bool isExpanded,
        Element title,
        Element? status,
        Action<bool>? onHover,
        string? titleLabel = null,
        string? statusLabel = null)
    {
        // One icon control shows the tool glyph or, on hover or focus, the disclosure chevron. It always
        // tracks its glyph and resets on unmount, so a turn in flight never outlives the chevron.
        var iconGlyph = showChevron
            ? isExpanded ? FluentIconCatalog.ChevronDown : FluentIconCatalog.ChevronR
            : glyph;
        var icon = ChatMotion.Host(ToolIcon(iconGlyph, showChevron ? 12 : 14))
            .Set(host => ChatMotion.RotateDisclosure(host, iconGlyph))
            .OnUnmountAdd(ChatMotion.Reset);
        // A row whose title or state changes in place (Editing to Edited, Running to failed) fades
        // the new text in rather than snapping to it.
        if (titleLabel is not null)
            title = ChatMotion.Host(title).FadeOnChange(titleLabel, LabelFadeMilliseconds);
        if (status is not null && statusLabel is not null)
            status = ChatMotion.Host(status).FadeOnChange(statusLabel, LabelFadeMilliseconds);
        return Border(
                Grid([GridSize.Auto, GridSize.Star(), GridSize.Auto], [GridSize.Auto],
                    icon.Grid(column: 0).Margin(0, 0, 8, 0).VAlign(VerticalAlignment.Center),
                    title.Grid(column: 1).VAlign(VerticalAlignment.Center),
                    status is null ? Empty() : status.Grid(column: 2).Margin(6, 0, 0, 0)
                        .VAlign(VerticalAlignment.Center))
                .HAlign(HorizontalAlignment.Left))
            .Background(Theme.Ref("SubtleFillColorTransparentBrush"))
            .OnPointerEntered((_, _) => onHover?.Invoke(true))
            .OnPointerExited((_, _) => onHover?.Invoke(false));
    }

    /// <summary>
    /// Completed-work header, like the web work-group summary: the label with no leading glyph and a
    /// trailing chevron shown only while hovered or focused. The chevron keeps its slot while hidden,
    /// so showing it never moves or re-trims the label.
    /// </summary>
    private static Element BuildWorkHeader(
        bool showChevron, bool isExpanded, Element title, Action<bool>? onHover, string? titleLabel = null)
    {
        if (titleLabel is not null)
            title = ChatMotion.Host(title).FadeOnChange(titleLabel, LabelFadeMilliseconds);
        return Border(
                Grid([GridSize.Star(), GridSize.Auto], [GridSize.Auto],
                    title.Grid(column: 0).VAlign(VerticalAlignment.Center),
                    ToolIcon(isExpanded ? FluentIconCatalog.ChevronDown : FluentIconCatalog.ChevronR, 12)
                        .Opacity(showChevron ? 1 : 0)
                        .Grid(column: 1).Margin(4, 0, 0, 0).VAlign(VerticalAlignment.Center))
                .HAlign(HorizontalAlignment.Left))
            .Background(Theme.Ref("SubtleFillColorTransparentBrush"))
            .OnPointerEntered((_, _) => onHover?.Invoke(true))
            .OnPointerExited((_, _) => onHover?.Invoke(false));
    }

    private static Element WorkDivider(string key) =>
        Border(Empty()).Height(1).Margin(0, 2, 0, 4)
            .Background(Theme.Ref("DividerStrokeColorDefaultBrush")).WithKey(key);

    /// <summary>A disclosure-only row header (no category icon): an always-visible leading chevron and the title.</summary>
    internal static Element BuildDisclosureHeader(bool isExpanded, Element title) =>
        BuildRowHeader(FluentIconCatalog.ChevronR, showChevron: true, isExpanded, title, null, null);

    // GotFocus bubbles from nested rows and detail controls; only this Expander's own header counts.
    private static bool IsOwnHeader(object sender, RoutedEventArgs args)
    {
        if (args.OriginalSource is not Microsoft.UI.Xaml.Controls.Primitives.ToggleButton header)
            return false;
        DependencyObject? node = header;
        while (node is not null and not Microsoft.UI.Xaml.Controls.Expander)
            node = VisualTreeHelper.GetParent(node);
        return ReferenceEquals(node, sender);
    }

    private static string? OutcomeLabel(ChatTimelineItem entry) => ChatToolActivityPresentation.Outcome(entry) switch
    {
        "failed" => LocalizedOrDefault("Chat_Tool_FailedInline", "failed"),
        "blocked" => LocalizedOrDefault("Chat_Activity_Blocked", "Blocked"),
        "skipped" => LocalizedOrDefault("Chat_Activity_Skipped", "Skipped"),
        // Activity unknown belongs to the aggregate; an individual card still has its own result.
        null when entry.ToolResult == ChatToolCallStatus.Error => LocalizedOrDefault("Chat_Tool_FailedInline", "failed"),
        null when entry.ToolResult is ChatToolCallStatus.Success or ChatToolCallStatus.Interrupted => null,
        null when entry.ToolActivityFacts is { IsCanonical: true, AuthoritativeAbsence: false } facts && facts.UnpairedCall != true
            => LocalizedOrDefault("Chat_Activity_Unknown", "Outcome unknown"),
        _ => null,
    };

    private static string ToolGlyph(ChatTimelineItem entry) =>
        ToolGlyph(entry.ToolActivityFacts?.CommandBearing == true || entry.ToolInputDetails?.Command is not null
            ? ChatToolActivityCategory.Command : ChatToolActivityPresentation.Classify(entry.ToolName, entry.ToolArgs));

    private static string ToolGlyph(ChatToolActivityCategory category) => category switch
    {
        ChatToolActivityCategory.Command => FluentIconCatalog.Terminal,
        ChatToolActivityCategory.Read => FluentIconCatalog.Document,
        ChatToolActivityCategory.Edit => FluentIconCatalog.Develop,
        ChatToolActivityCategory.Write => FluentIconCatalog.Add,
        ChatToolActivityCategory.Search or ChatToolActivityCategory.Fetch => FluentIconCatalog.Browser,
        ChatToolActivityCategory.Subagent => FluentIconCatalog.Subagent,
        _ => FluentIconCatalog.Plugins,
    };

    private static ChatToolActivityFormatTemplates CreateFormatTemplates() => new(
        CommandOne: LocalizedOrDefault("Chat_Activity_CommandOne", "{0} command"),
        CommandMany: LocalizedOrDefault("Chat_Activity_CommandMany", "{0} commands"),
        ReadOne: LocalizedOrDefault("Chat_Activity_ReadOne", "{0} read"),
        ReadMany: LocalizedOrDefault("Chat_Activity_ReadMany", "{0} reads"),
        EditOne: LocalizedOrDefault("Chat_Activity_EditOne", "{0} edit"),
        EditMany: LocalizedOrDefault("Chat_Activity_EditMany", "{0} edits"),
        WriteOne: LocalizedOrDefault("Chat_Activity_WriteOne", "{0} write"),
        WriteMany: LocalizedOrDefault("Chat_Activity_WriteMany", "{0} writes"),
        SearchOne: LocalizedOrDefault("Chat_Activity_SearchOne", "{0} search"),
        SearchMany: LocalizedOrDefault("Chat_Activity_SearchMany", "{0} searches"),
        FetchOne: LocalizedOrDefault("Chat_Activity_FetchOne", "{0} fetch"),
        FetchMany: LocalizedOrDefault("Chat_Activity_FetchMany", "{0} fetches"),
        GenericOne: LocalizedOrDefault("Chat_Activity_GenericOne", "{0} other operation"),
        GenericMany: LocalizedOrDefault("Chat_Activity_GenericMany", "{0} other operations"),
        Running: LocalizedOrDefault("Chat_Activity_RunningFormat", "Running {0}"),
        ToolFallback: LocalizedOrDefault("Chat_Tool_FooterLabel", "Tool"),
        SubagentOne: LocalizedOrDefault("Chat_Activity_SubagentOne", "{0} subagent"),
        SubagentMany: LocalizedOrDefault("Chat_Activity_SubagentMany", "{0} subagents"),
        FailedCount: LocalizedOrDefault("Chat_Activity_FailedCount", "{0} failed"),
        RawDetails: LocalizedOrDefault("Chat_Activity_RawDetails", "Raw details"),
        BlockedCount: LocalizedOrDefault("Chat_Activity_BlockedCount", "{0} blocked"),
        SkippedCount: LocalizedOrDefault("Chat_Activity_SkippedCount", "{0} skipped"),
        UnknownCount: LocalizedOrDefault("Chat_Activity_UnknownCount", "{0} unknown"));

    private static void ApplyActivityExpander(
        Expander control,
        Action<bool> onUserExpansionChanged,
        bool isExpanded,
        string collapsedAutomationName,
        string expandedAutomationName)
    {
        if (!s_activityBindings.TryGetValue(control, out var binding))
        {
            binding = new ActivityExpanderBinding();
            control.Expanding += (_, _) =>
            {
                if (!binding.IsApplying)
                {
                    binding.OnUserExpansionChanged?.Invoke(true);
                    AutomationProperties.SetName(control, binding.ExpandedAutomationName);
                }
            };
            control.Collapsed += (_, _) =>
            {
                if (!binding.IsApplying)
                {
                    binding.OnUserExpansionChanged?.Invoke(false);
                    AutomationProperties.SetName(control, binding.CollapsedAutomationName);
                }
            };
            s_activityBindings.Add(control, binding);
        }

        binding.OnUserExpansionChanged = onUserExpansionChanged;
        binding.CollapsedAutomationName = collapsedAutomationName;
        binding.ExpandedAutomationName = expandedAutomationName;
        binding.IsApplying = true;
        try
        {
            control.IsExpanded = isExpanded;
        }
        finally
        {
            binding.IsApplying = false;
        }
    }

    private static string StatusLabel(ChatToolCallStatus? status) => status switch
    {
        null or ChatToolCallStatus.InProgress => LocalizedOrDefault("Chat_Status_Running", "Running"),
        ChatToolCallStatus.Error => LocalizedOrDefault("Chat_Status_Error", "Error"),
        ChatToolCallStatus.Interrupted => LocalizedOrDefault("Chat_Status_Interrupted", "Interrupted"),
        _ => LocalizedOrDefault("Chat_Status_Done", "Done"),
    };

    private static string SanitizeAutomationId(string value) =>
        new(value.Select(character => char.IsLetterOrDigit(character) ? character : '_').ToArray());

    private static TextBlockElement Text(
        string text,
        double fontSize,
        global::Windows.UI.Text.FontWeight weight,
        string foregroundResource) =>
        TextBlock(text)
            .TextWrapping(TextWrapping.Wrap)
            .FontSize(fontSize)
            .FontWeight(weight)
            .Foreground(BrushFor(foregroundResource, Microsoft.UI.Colors.Black));

    private static string LocalizedOrDefault(string key, string fallback)
    {
        var value = LocalizationHelper.GetString(key);
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal)
            ? fallback
            : value;
    }

    private static Brush BrushFor(string resourceKey, Color fallback)
    {
        if (Application.Current?.Resources.TryGetValue(resourceKey, out var value) == true
            && value is Brush brush)
            return brush;
        return new SolidColorBrush(fallback);
    }

    private sealed class ActivityExpanderBinding
    {
        public Action<bool>? OnUserExpansionChanged { get; set; }
        public bool IsApplying { get; set; }
        public string CollapsedAutomationName { get; set; } = string.Empty;
        public string ExpandedAutomationName { get; set; } = string.Empty;
    }

}

internal sealed record ToolResultCardProps(
    ChatTimelinePresentationContext Timeline,
    ChatTimelineItem Entry,
    bool IsNested,
    IReadOnlyList<ChatToolCallNode>? Children = null,
    bool IsPanel = false,
    bool IsActive = true,
    (int Position, int Size)? Set = null);

internal sealed class ToolResultCard : Component<ToolResultCardProps>
{
    public override Element Render()
    {
        var operation = UseRef(new ChatToolOutputOperation()).Current;
        var (_, setVersion) = UseState(0, threadSafe: true);
        var version = UseRef(0);
        UseEffect((Func<Action>)(() =>
        {
            void Changed() => setVersion(++version.Current);
            operation.Changed += Changed;
            return () => { operation.Changed -= Changed; operation.Dispose(); };
        }), Array.Empty<object>());
        var timeline = Props.Timeline;
        var entry = Props.Entry;
        var reference = entry.ToolResultReference;
        var currentProfile = timeline.ReadToolDetailsProfileState?.Invoke() ?? default;
        ChatToolOutputRequest? request = Props.IsPanel &&
            reference is { MessageId: { Length: > 0 }, SessionId: { Length: > 0 }, IsTruncated: true } &&
            currentProfile.IsAvailable && currentProfile == timeline.ToolDetailsProfileState &&
            timeline.SessionId is { } sessionKey && timeline.ToolOutputConnectionEpoch is { } epoch &&
            reference.CallId is { Length: > 0 } callId
                ? new(sessionKey, timeline.TimelineGeneration, timeline.HistoryRevision, epoch,
                    entry.Id, entry.ToolRunId, callId, reference.SessionId, reference.MessageId, timeline.ToolDetailsProfileState)
                : null;
        var loader = timeline.LoadToolOutputAsync;
        UseEffect(() => operation.SetTarget(request, loader), request, loader);
        UseEffect(() =>
        {
            if (!Props.IsPanel) operation.Close();
        }, timeline.ToolCallsCollapseVersion);
        UseEffect(() =>
        {
            if (!Props.IsActive)
                operation.Close();
            else if (request is not null && loader is not null)
                _ = operation.LoadAsync(request, loader);
        }, request, loader, Props.IsActive);
        var (loading, result) = operation.Snapshot(request, loader, currentProfile);
        Element recovery = Empty();
        if (Props.IsPanel && reference?.IsTruncated == true)
        {
            var status = loading ? "Loading" : result?.Status.ToString() ??
                (request is null || loader is null ? "Missing" : "Preview");
            var children = new List<Element>
            {
                TextBlock(LocalizationHelper.GetString("Chat_ToolRecovery_" + status))
                    .FontSize(12).TextWrapping(TextWrapping.Wrap).AutomationId("ChatToolOutputRecoveryStatus"),
            };
            if (loading)
            {
                var label = LocalizationHelper.GetString("Chat_ToolRecovery_Cancel");
                children.Add(Button(label, operation.Close).AutomationName(label).AutomationId("ChatToolOutputCancel"));
            }
            else if (request is not null && loader is not null &&
                (result is null || result.Status == ChatToolOutputStatus.Error))
            {
                var label = LocalizationHelper.GetString(result is null ? "Chat_ToolRecovery_Load" : "Chat_ToolRecovery_Retry");
                children.Add(Button(label, async () => await operation.LoadAsync(request, loader))
                    .AutomationName(label).AutomationId("ChatToolOutputLoad"));
            }
            recovery = VStack(4, children.ToArray()).WithKey("full-output-action");
        }
        var (hovered, setHovered) = UseState(false, threadSafe: true);
        var (focused, setFocused) = UseState(false, threadSafe: true);
        var (_, setExpansionVersion) = UseState(0, threadSafe: true);
        var revealDetails = UseRef(false);
        var closeState = UseRef(new ChatToolDetailsCloseState());
        var closingKeys = UseRef<IReadOnlySet<string>>(closeState.Current.Snapshot());
        var toggledKey = UseRef<string?>(null);
        var closeTimers = UseRef(new ChatDisclosureCloseTimerSet());
        var reducedMotion = ChatMotion.IsReducedMotion(UseReducedMotion());
        var identity = (timeline.SessionId, timeline.TimelineGeneration, entry.Id, Props.IsPanel);
        var previousIdentity = UseRef(identity);
        var identityVersion = UseRef(0);
        if (previousIdentity.Current != identity)
        {
            closeTimers.Current.CancelAll();
            closeState.Current = new ChatToolDetailsCloseState();
            closingKeys.Current = closeState.Current.Snapshot();
            revealDetails.Current = false;
            toggledKey.Current = null;
            identityVersion.Current++;
            previousIdentity.Current = identity;
        }
        UseEffect((Func<Action>)(() => () => closeTimers.Current.CancelAll()),
            timeline.SessionId ?? string.Empty, timeline.TimelineGeneration, entry.Id, Props.IsPanel);
        if (Props.IsPanel)
            return ToolCallCardRenderer.BuildPanelDetailsCore(entry, result, recovery);

        void OnExpansionChanged(string key, bool expanded)
        {
            revealDetails.Current = true;
            toggledKey.Current = key;
            // Closing keeps that disclosure's details mounted while they shrink, then releases them.
            var shouldClose = !expanded && !reducedMotion && ChatMotion.AnimationsEnabled;
            closeTimers.Current.Cancel(key);
            var state = closeState.Current;
            var version = state.SetClosing(key, shouldClose);
            var scheduledIdentityVersion = identityVersion.Current;
            closingKeys.Current = state.Snapshot();
            if (shouldClose)
            {
                closeTimers.Current.Schedule(key, TimeSpan.FromMilliseconds(ChatMotion.DisclosureCloseHoldMilliseconds), () =>
                {
                    if (identityVersion.Current != scheduledIdentityVersion ||
                        !state.CompleteClose(key, version))
                        return;
                    closingKeys.Current = state.Snapshot();
                    setExpansionVersion(state.Revision);
                });
            }
            setExpansionVersion(state.Revision);
        }

        return ToolCallCardRenderer.BuildStandaloneCore(
            timeline, entry, Props.IsNested, result, recovery, operation.Close,
            hovered || focused, value => setHovered(value), value => setFocused(value),
            OnExpansionChanged, Props.Children, revealDetails.Current && !reducedMotion,
            closingKeys.Current, toggledKey.Current, Props.Set);
    }
}

internal sealed record ToolActivityCardProps(
    ChatTimelinePresentationContext Timeline,
    ChatToolActivityRow Activity,
    ChatToolActivityExpansionState ExpansionState,
    Func<ChatTimelineItem, Element>? BuildWorkEntry = null,
    bool AnimateEntrance = false);

/// <summary>
/// Owns activity disclosure rerenders so nested tool controls exist only while expanded.
/// </summary>
internal sealed class ToolActivityCard : Component<ToolActivityCardProps>
{
    public override Element Render()
    {
        var reducedMotion = ChatMotion.IsReducedMotion(UseReducedMotion());
        var (hovered, setHovered) = UseState(false, threadSafe: true);
        var (focused, setFocused) = UseState(false, threadSafe: true);
        var (_, setRenderVersion) = UseState(0, threadSafe: true);
        var renderVersion = UseRef(0);
        var revealDetails = UseRef(false);
        var closing = UseRef(false);
        var closeVersion = UseRef(0);
        var closeTimers = UseRef(new ChatDisclosureCloseTimerSet());
        var identity = (Props.Timeline.SessionId, Props.Timeline.TimelineGeneration, Props.Activity.Key);
        var previousIdentity = UseRef(identity);
        if (previousIdentity.Current != identity)
        {
            closeTimers.Current.CancelAll();
            closing.Current = false;
            revealDetails.Current = false;
            closeVersion.Current++;
            previousIdentity.Current = identity;
        }
        UseEffect((Func<Action>)(() => () => closeTimers.Current.CancelAll()),
            Props.Timeline.SessionId ?? string.Empty, Props.Timeline.TimelineGeneration, Props.Activity.Key);
        var summary = Props.Activity.Summary
            ?? throw new ArgumentException("An activity row requires a summary.", nameof(Props));
        var isExpanded = Props.ExpansionState.IsExpanded(
            Props.Activity.Key, Props.Timeline.ToolCallsCollapseVersion);
        var headlineState = UseRef(new ChatToolActivityHeadlineState()).Current;
        var active = (Props.Timeline.ShowThinkingIndicator || Props.Timeline.RunProgress is { Active: true }) &&
            (Props.Timeline.ActiveToolActivityKey is null || Props.Timeline.ActiveToolActivityKey == Props.Activity.Key);
        var runId = active ? Props.Timeline.RunProgress?.RunId ?? Props.Timeline.Session?.LastRunId : null;
        var scope = Props.Activity.Key + "|run:" + runId;
        var selected = headlineState.Update(scope,
            active && !Props.Activity.IsCompletedWork ? Props.Activity.Tools : [], runId, Environment.TickCount64,
            tool => ToolCallCardRenderer.RowText(ChatToolRowPresentation.Resolve(tool, Props.Timeline.ChildThreads)));
        UseEffect((Func<Action>)(() =>
        {
            if (selected.RefreshAfterMs <= 0)
                return static () => { };
            var timer = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
            timer.IsRepeating = false;
            timer.Interval = TimeSpan.FromMilliseconds(selected.RefreshAfterMs);
            global::Windows.Foundation.TypedEventHandler<Microsoft.UI.Dispatching.DispatcherQueueTimer, object> tick =
                (_, _) => setRenderVersion(++renderVersion.Current);
            timer.Tick += tick;
            timer.Start();
            return () => { timer.Stop(); timer.Tick -= tick; };
        }), scope, selected.Headline?.Tool.Id, selected.RefreshAfterMs);

        void OnUserExpansionChanged(bool expanded)
        {
            Props.ExpansionState.SetExplicit(
                Props.Activity.Key,
                expanded,
                Props.Timeline.ToolCallsCollapseVersion);
            revealDetails.Current = true;
            var nextRenderVersion = renderVersion.Current + 1;
            renderVersion.Current = nextRenderVersion;
            // Closing keeps the details mounted while they shrink, then releases them.
            var version = ++closeVersion.Current;
            closing.Current = !expanded && !reducedMotion && ChatMotion.AnimationsEnabled;
            closeTimers.Current.Cancel("activity");
            if (closing.Current)
            {
                closeTimers.Current.Schedule("activity",
                    TimeSpan.FromMilliseconds(ChatMotion.DisclosureCloseHoldMilliseconds), () =>
                {
                    if (closeVersion.Current != version)
                        return;
                    closing.Current = false;
                    setRenderVersion(++renderVersion.Current);
                });
            }
            setRenderVersion(nextRenderVersion);
        }

        return ToolCallCardRenderer.BuildActivityCore(
            Props.Timeline,
            Props.Activity,
            isExpanded,
            OnUserExpansionChanged,
            Props.BuildWorkEntry,
            Props.AnimateEntrance,
            reducedMotion,
            hovered || focused,
            value => setHovered(value),
            value => setFocused(value),
            revealDetails.Current && !reducedMotion,
            closing.Current,
            selected.Headline, canonicalHeadline: true);
    }
}
