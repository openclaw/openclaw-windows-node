// Inline status for a confirmed parent handoff, not another child-discovery or panel owner.
// Usage: mount with the run projection and the timeline's existing guarded session navigation.
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Wrappers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using OpenClaw.Chat;
using static Microsoft.UI.Reactor.Factories;

namespace OpenClawTray.Chat;

internal sealed record ReactorChatSubagentWaitProps(
    ChatRunProgressPresentation Progress, Func<string, bool>? CanOpenHandoffSession,
    Action<string>? OnOpenSession, string? SessionId = null);

/// <summary>Names the known children involved in this wait beside their current status.</summary>
internal sealed class ReactorChatSubagentWait : Component<ReactorChatSubagentWaitProps>
{
    public override Element Render()
    {
        var wait = Props.Progress.SubagentWait;

        return VStack(ChatVisuals.CompactGap,
            Component<ReactorRunProgress, ReactorRunProgressProps>(new(Props.Progress, Props.SessionId)),
            wait is { Sessions.Count: > 0 }
                ? Border(ChatSubagentWaitTabScopeElement.ChatSubagentWaitTabScope(content: WaitRows(wait.Sessions)))
                .BorderBrush(Theme.Ref("ChatStrokeBrush")).BorderThickness(1, 0, 0, 0)
                .Padding(ChatVisuals.BlockGap, 0, 0, 0)
                .Margin(ChatVisuals.ToolRowTitleInset, 0, 0, ChatVisuals.CompactGap)
                : Empty())
            .AutomationId(Props.Progress.SubagentWait is { Sessions.Count: > 0 }
                ? "ChatSubagentWait" : "ChatRunProgressGroup");
    }

    private Element WaitRows(IReadOnlyList<ChatThread> sessions)
    {
        var rows = sessions.Select((child, displayIndex) => (Child: child, DisplayIndex: displayIndex))
            // Keep Reactor's keyed child order stable; status changes only move Grid rows, preserving focus.
            .OrderBy(row => row.Child.Id, StringComparer.Ordinal)
            .Select(row => Row(row.Child, row.DisplayIndex, sessions.Count)
                .Grid(row: row.DisplayIndex)
                .WithKey(row.Child.Id))
            .ToArray();
        return Grid([GridSize.Star()], Enumerable.Repeat(GridSize.Auto, sessions.Count).ToArray(), rows)
            .Set(grid => grid.RowSpacing = ChatVisuals.CompactGap);
    }

    private Element Row(ChatThread child, int displayIndex, int rowCount)
    {
        var status = ChatSubagentPresentation.ClassifyHandoffChild(child);
        var label = status switch
        {
            ChatSubagentStatus.Queued or ChatSubagentStatus.Working or ChatSubagentStatus.AwaitingSubagents =>
                ReactorQuestionPanel.L("Chat_Subagents_Running", "Running"),
            ChatSubagentStatus.Background =>
                ReactorQuestionPanel.L("Chat_SubagentWait_Background", "Running in background"),
            ChatSubagentStatus.Ended => ReactorChatSubagents.StatusText(ChatSubagentStatus.Done),
            _ => ReactorChatSubagents.StatusText(status),
        };
        var labelBrush = status switch
        {
            ChatSubagentStatus.Failed => "SystemFillColorCriticalBrush",
            ChatSubagentStatus.AwaitingAnswer or ChatSubagentStatus.AwaitingApproval =>
                "AccentTextFillColorPrimaryBrush",
            _ => "ChatSecondaryTextBrush",
        };
        var canOpen = Props.OnOpenSession is not null &&
            Props.CanOpenHandoffSession?.Invoke(child.Id) == true;
        var title = TextBlock(child.Title).FontSize(ChatVisuals.ToolRowFontSize)
            .TextWrapping(TextWrapping.Wrap)
            .Foreground(Theme.Ref(canOpen ? "AccentTextFillColorPrimaryBrush" : "ChatTextBrush"));
        Element name = canOpen
            ? Button(title, () =>
                {
                    if (Props.CanOpenHandoffSession?.Invoke(child.Id) == true)
                        Props.OnOpenSession?.Invoke(child.Id);
                })
                .SubtleButton().Padding(0).MinHeight(0).MinWidth(0)
                .HAlign(HorizontalAlignment.Left)
                .IsEnabled(canOpen)
                .Set(button => button.TabIndex = displayIndex)
                .AutomationName(child.Title).ItemStatus(label)
                .AutomationId($"ChatSubagentWaitLink_{child.Id}")
            : title.AutomationId($"ChatSubagentWaitName_{child.Id}").ItemStatus(label);
        name = name.PositionInSet(displayIndex + 1, rowCount);
        return Grid([GridSize.Star(), GridSize.Auto], [GridSize.Auto],
                name.Grid(column: 0).VAlign(VerticalAlignment.Center),
                Border(TextBlock(label).FontSize(ChatVisuals.ActivityTextFontSize)
                        .TextWrapping(TextWrapping.Wrap)
                        .Foreground(Theme.Ref(labelBrush)))
                    .BorderBrush(Theme.Ref("ChatStrokeBrush")).BorderThickness(1)
                    .CornerRadius(ChatVisuals.SurfaceRadius)
                    .Padding(ChatVisuals.CompactGap, 0)
                    .MaxWidth(ChatVisuals.ToolRowDetailMaxWidth)
                    .Margin(ChatVisuals.BlockGap, 0, 0, 0)
                    .VAlign(VerticalAlignment.Center).Grid(column: 1))
            .AutomationId($"ChatSubagentWaitRow_{child.Id}")
            .ItemStatus(label);
    }
}

/// <summary>
/// Scopes the links' display-order TabIndex. WinUI compares a Panel's descendants with the
/// surrounding default-index controls, so neighbors would skip the links; a Control is one tab stop.
/// It is transparent to layout, focus and UI Automation.
/// </summary>
internal sealed class ChatSubagentWaitTabScope : ContentControl
{
    public ChatSubagentWaitTabScope()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        IsTabStop = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
    }
}

[GenerateReactorWrapper(typeof(ChatSubagentWaitTabScope), AutoDiscover = false, RegisterAssembly = false)]
[WrapContent(nameof(ContentControl.Content))]
internal sealed partial record ChatSubagentWaitTabScopeElement;
