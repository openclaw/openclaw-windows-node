using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClaw.TestSupport;
using OpenClawTray.Chat;
using OpenClawTray.Helpers;
using OpenClawTray.FunctionalUI;
using static OpenClaw.Tray.UITests.TestSupport;
using FunctionalTheme = OpenClawTray.FunctionalUI.Core.Theme;
using Windows.System;

namespace OpenClaw.Tray.UITests;

public sealed partial class ReactorChatLayoutProofTests
{
    // Covers the TabView item entrance fade before a proof capture; RenderTargetBitmap would otherwise record an empty header.
    private static readonly TimeSpan TabEntranceCaptureDelay = TimeSpan.FromMilliseconds(600);

    [Theory]
    [Trait("Category", "Accessibility")]
    [InlineData(480)]
    [InlineData(1100)]
    public async Task SubagentWait_NamesCurrentWorkAndAttentionInlineWithoutTokenNoise(int width)
    {
        await WithChatAsync(width, async (surface, rootHost, _, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            var parent = new ChatThread
            {
                Id = "parent", Title = "Parent", LastRunId = "parent-run", WaitingForSubagents = true,
                CreatedAt = now.AddMinutes(-5), EndedAt = now.AddMinutes(-2).ToUnixTimeMilliseconds(),
            };
            ChatThread Child(string id, string title, ChatActivity activity, string? outcome = null) => new()
            {
                Id = id, Title = title, ParentSessionKey = "parent", IsSubagent = true,
                Activity = activity, RunStatus = outcome, EndedAt = now.ToUnixTimeMilliseconds(),
            };
            ChatThread[] children =
            [
                Child("proof", "Prove suggested tasks on Crabbox with a deliberately long task title",
                    ChatActivity.Working),
                Child("question", "Choose the review scope", ChatActivity.Working) with
                    { AgentId = "question-agent", LastRunId = "question-run" },
                Child("approval", "Approve the pending work", ChatActivity.AwaitingPermission),
                Child("review", "Review the native design", ChatActivity.Idle, "done"),
                Child("background", "Prepare the report", ChatActivity.Idle) with
                    { SubagentRunState = "paused", BackgroundProcessCount = 1 },
                Child("nested", "Wait for nested work", ChatActivity.Idle) with { WaitingForSubagents = true },
                Child("unknown", "Unreported outcome", ChatActivity.Idle, "unknown"),
                Child("older", "Unrelated older task", ChatActivity.Idle, "done") with
                    { EndedAt = now.AddHours(-1).ToUnixTimeMilliseconds() },
            ];
            var state = ChatTimelineState.Initial() with
            {
                HistoryLoaded = true,
                TurnActive = true,
                Entries = [new("yield", ChatTimelineItemKind.ToolCall, "", ToolName: "sessions_yield",
                    ToolCallId: "yield-call", ToolRunId: "parent-run", ToolResult: ChatToolCallStatus.Success,
                    HandoffInput: new("sessions_yield", false), HandoffReceipt: new("sessions_yield", "Waiting."))],
                RunUsage = new("parent-run", 4729),
            };
            var questions = new ChatQuestionSnapshot(
                [new(new GatewayQuestionRequest("question-id", "question", "question-agent", "question-run",
                    now.ToUnixTimeMilliseconds(), now.AddMinutes(5).ToUnixTimeMilliseconds(), "pending", []))],
                true, null);
            var metadata = new Dictionary<string, ChatEntryMetadata>
            {
                ["yield"] = new(now.AddMinutes(-4), null)
                {
                    HandoffStartTimestampMs = now.AddMinutes(-3).ToUnixTimeMilliseconds(),
                    HandoffStartFromProducer = true,
                },
            };
            var wait = ChatSubagentPresentation.ProjectWait(parent, state, children, metadata, questions)!;
            var opened = new List<string>();
            var canOpen = true;
            var context = new ChatTimelinePresentationContext(parent.Id, state.Entries, false, null,
                EntryMetadata: metadata,
                RunProgress: ChatRunProgressProjection.Project(state, awaitingSubagents: true, subagentWait: wait),
                CanOpenHandoffSession: key => canOpen && key != "review", OnOpenSession: opened.Add);
            ReactorHostControl? host = null;
            try
            {
                await ui.RunOnUIAsync(() =>
                {
                    host = new ReactorHostControl();
                    host.Mount(_ => Microsoft.UI.Reactor.Factories.Component<ReactorChatTimeline, ReactorChatTimelineProps>(
                        new(ReactorChatTimelineMode.Timeline, context)));
                    surface.Child = host;
                });
                await UntilAsync(() => FindOptional<Button>(surface, "ChatSubagentWaitLink_question") is { IsLoaded: true } &&
                    FindOptional<Grid>(surface, "ChatSubagentWaitRow_approval") is { IsLoaded: true } &&
                    FindOptional<Grid>(surface, "ChatSubagentWaitRow_background") is { IsLoaded: true } &&
                    FindOptional<Grid>(surface, "ChatSubagentWaitRow_nested") is { IsLoaded: true } &&
                    FindOptional<Grid>(surface, "ChatSubagentWaitRow_unknown") is { IsLoaded: true } &&
                    FindOptional<Grid>(surface, "ChatSubagentWaitRow_review") is { IsLoaded: true },
                    "inline current handoff rows");
                await ui.RunOnUIAsync(() =>
                {
                    var inline = FindControl<StackPanel>(surface, "ChatSubagentWait");
                    var labels = FindDescendants<TextBlock>(inline).Select(text => text.Text).ToArray();
                    Assert.Contains(LocalizationHelper.GetString("Chat_Run_Answer"), labels);
                    Assert.Contains(LocalizationHelper.GetString("Chat_Subagents_AwaitingApproval"), labels);
                    Assert.Contains(LocalizationHelper.GetString("Chat_Subagents_Running"), labels);
                    Assert.Contains(LocalizationHelper.GetString("Chat_SubagentWait_Background"), labels);
                    Assert.Contains(LocalizationHelper.GetString("Chat_Subagents_Done"), labels);
                    Assert.Equal(LocalizationHelper.GetString("Chat_Subagents_Running"),
                        AutomationProperties.GetItemStatus(FindControl<Button>(surface, "ChatSubagentWaitLink_nested")));
                    Assert.Equal(LocalizationHelper.GetString("Chat_Subagents_Done"),
                        AutomationProperties.GetItemStatus(FindControl<Button>(surface, "ChatSubagentWaitLink_unknown")));
                    Assert.Equal(LocalizationHelper.GetString("Chat_SubagentWait_Background"),
                        AutomationProperties.GetItemStatus(FindControl<Button>(surface, "ChatSubagentWaitLink_background")));
                    Assert.DoesNotContain(labels, text => text.Contains("output tokens", StringComparison.Ordinal));
                    Assert.DoesNotContain("Unrelated older task", labels);
                    Assert.Null(FindOptional<Button>(surface, "ChatSubagentWaitLink_review"));
                    Assert.Equal(children.Single(child => child.Id == "review").Title,
                        FindControl<TextBlock>(surface, "ChatSubagentWaitName_review").Text);
                    var questionRow = FindControl<Grid>(inline, "ChatSubagentWaitRow_question");
                    var approvalRow = FindControl<Grid>(inline, "ChatSubagentWaitRow_approval");
                    var runningRow = FindControl<Grid>(inline, "ChatSubagentWaitRow_proof");
                    var questionStatus = FindDescendants<TextBlock>(questionRow)
                        .Single(text => text.Text == LocalizationHelper.GetString("Chat_Run_Answer"));
                    var approvalStatus = FindDescendants<TextBlock>(approvalRow)
                        .Single(text => text.Text == LocalizationHelper.GetString("Chat_Subagents_AwaitingApproval"));
                    var runningStatus = FindDescendants<TextBlock>(runningRow)
                        .Single(text => text.Text == LocalizationHelper.GetString("Chat_Subagents_Running"));
                    var accent = Assert.IsType<SolidColorBrush>(
                        FunctionalTheme.ResolveBrush("AccentTextFillColorPrimaryBrush", surface.ActualTheme)).Color;
                    Assert.Equal(accent, Assert.IsType<SolidColorBrush>(questionStatus.Foreground).Color);
                    Assert.Equal(accent, Assert.IsType<SolidColorBrush>(approvalStatus.Foreground).Color);
                    Assert.NotEqual(accent, Assert.IsType<SolidColorBrush>(runningStatus.Foreground).Color);
                    Assert.Empty(opened);
                    var question = FindControl<Button>(surface, "ChatSubagentWaitLink_question");
                    Assert.Equal(LocalizationHelper.GetString("Chat_Run_Answer"), AutomationProperties.GetItemStatus(question));
                    Invoke(question);
                    Assert.Equal(["question"], opened);
                    foreach (var id in new[] { "proof", "question", "approval", "review", "background", "nested", "unknown" })
                    {
                        var row = FindControl<Grid>(inline, $"ChatSubagentWaitRow_{id}");
                        var bounds = Bounds(row, surface);
                        Assert.True(bounds.Width > 0);
                        Assert.InRange(bounds.Left, 0, width);
                        Assert.InRange(bounds.Right, 0, width);
                        var title = FindDescendants<TextBlock>(row).First(text => text.Text == children.Single(child => child.Id == id).Title);
                        Assert.Equal(TextWrapping.Wrap, title.TextWrapping);
                    }
                });
                await CaptureAsync(surface, $"SubagentWait-{width}");
                context = context with
                {
                    RunProgress = new(now.AddMinutes(-1), null, "Working", true, false, RunId: "resumed-run"),
                };
                await ui.RunOnUIAsync(() => host!.Mount(_ =>
                    Microsoft.UI.Reactor.Factories.Component<ReactorChatTimeline, ReactorChatTimelineProps>(
                        new(ReactorChatTimelineMode.Timeline, context))));
                await UntilAsync(() =>
                    FindOptional<StackPanel>(surface, "ChatSubagentWait") is null &&
                    FindOptional<TextBlock>(surface, "ChatRunProgressText") is { } details &&
                    details.Text.EndsWith("\u2026", StringComparison.Ordinal),
                    "resumed activity keeps its session-seeded working phrase");
            }
            finally
            {
                if (host is not null)
                    await ui.RunOnUIAsync(() => { surface.Child = rootHost; host.Dispose(); });
            }
        });
    }

    [Fact]
    [Trait("Category", "Accessibility")]
    public Task SubagentWait_StatusChangesPreserveFocusAndAccessibleOrder() =>
        RunSubagentWaitStatusChangesAsync(480, nativeKeyboardProof: false);

    [NativeKeyboardTheory]
    [InlineData(480)]
    [Trait("Category", "NativeKeyboard")]
    public Task SubagentWait_NativeTabTraversalFollowsVisibleOrder(int width) =>
        RunSubagentWaitStatusChangesAsync(width, nativeKeyboardProof: true);

    private async Task RunSubagentWaitStatusChangesAsync(int width, bool nativeKeyboardProof)
    {
        await WithChatAsync(width, async (surface, rootHost, _, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            var parent = new ChatThread
            {
                Id = "parent", Title = "Parent", LastRunId = "parent-run", WaitingForSubagents = true,
                CreatedAt = now.AddMinutes(-5), EndedAt = now.AddMinutes(-2).ToUnixTimeMilliseconds(),
            };
            ChatThread Child(string id, ChatActivity activity) => new()
            {
                Id = id, Title = id, ParentSessionKey = "parent", IsSubagent = true,
                Activity = activity, CreatedAt = id switch
                {
                    "question" => now.AddMinutes(-3),
                    "worker" => now.AddMinutes(-4),
                    _ => now.AddMinutes(-2),
                },
                EndedAt = now.ToUnixTimeMilliseconds(),
            };
            var state = ChatTimelineState.Initial() with
            {
                HistoryLoaded = true,
                Entries = [new("yield", ChatTimelineItemKind.ToolCall, "", ToolName: "sessions_yield",
                    ToolCallId: "yield-call", ToolRunId: "parent-run", ToolResult: ChatToolCallStatus.Success,
                    HandoffInput: new("sessions_yield", false), HandoffReceipt: new("sessions_yield", "Waiting."))],
                RunUsage = new("parent-run"),
            };
            var metadata = new Dictionary<string, ChatEntryMetadata>
            {
                ["yield"] = new(now.AddMinutes(-4), null)
                {
                    HandoffStartTimestampMs = now.AddMinutes(-3).ToUnixTimeMilliseconds(),
                    HandoffStartFromProducer = true,
                },
            };
            ChatThread[] children =
            [
                Child("question", ChatActivity.AwaitingInput),
                Child("worker", ChatActivity.Working),
                Child("other", ChatActivity.Working),
            ];
            Func<bool> StableRowsAreInOrder(params string[] ids)
            {
                double[]? previousTops = null;
                var stableSamples = 0;
                return () =>
                {
                    var rows = ids.Select(id => FindOptional<Grid>(surface, $"ChatSubagentWaitRow_{id}")).ToArray();
                    if (rows.Any(row => row is not { IsLoaded: true }))
                    {
                        previousTops = null;
                        stableSamples = 0;
                        return false;
                    }

                    var tops = rows.Select(row => Bounds(row!, surface).Top).ToArray();
                    var isOrdered = tops.Zip(tops.Skip(1))
                        .All(pair => pair.First + 1 < pair.Second);
                    var isStable = previousTops is not null &&
                        tops.Zip(previousTops).All(pair => Math.Abs(pair.First - pair.Second) <= 1);
                    stableSamples = isOrdered && isStable
                        ? stableSamples + 1 : 0;
                    previousTops = tops;
                    return stableSamples >= 3;
                };
            }
            bool RowsAreInOrder(params string[] ids)
            {
                var rows = ids.Select(id => FindOptional<Grid>(surface, $"ChatSubagentWaitRow_{id}")).ToArray();
                return rows.All(row => row is { IsLoaded: true }) &&
                    rows.Zip(rows.Skip(1)).All(pair => Bounds(pair.First!, surface).Top + 1 <
                        Bounds(pair.Second!, surface).Top);
            }
            async Task AssertNativeTabTraversal(string[] ids, string returnFocusId)
            {
                Button? before = null;
                Button? after = null;
                Button[] rows = [];
                nint window = 0;
                await ui.RunOnUIAsync(() =>
                {
                    before = FindControl<Button>(surface, "ChatSubagentWaitBefore");
                    after = FindControl<Button>(surface, "ChatSubagentWaitAfter");
                    rows = ids.Select(id => FindControl<Button>(surface, $"ChatSubagentWaitLink_{id}")).ToArray();
                    window = WinRT.Interop.WindowNative.GetWindowHandle(_captureWindow!);
                });
                await NativeKeyboardProof.ActivateAsync(window);
                async Task PressTabAndAssert(bool reverse, Button expected, string expectedId)
                {
                    NativeKeyboardProof.Press(window, VirtualKey.Tab, shift: reverse);
                    await UntilAsync(() => ReferenceEquals(expected, FocusManager.GetFocusedElement(surface.XamlRoot)),
                        $"keyboard traversal to {expectedId}");
                }

                await ui.RunOnUIAsync(() => Assert.True(before!.Focus(FocusState.Keyboard)));
                await UntilAsync(() => ReferenceEquals(before, FocusManager.GetFocusedElement(surface.XamlRoot)),
                    "focus on the before handoff button");
                await PressTabAndAssert(reverse: false, rows[0], ids[0]);
                await PressTabAndAssert(reverse: true, before!, "before");
                await PressTabAndAssert(reverse: false, rows[0], ids[0]);
                for (var index = 1; index < rows.Length; index++)
                    await PressTabAndAssert(reverse: false, rows[index], ids[index]);
                await PressTabAndAssert(reverse: false, after!, "after");
                await PressTabAndAssert(reverse: true, rows[^1], ids[^1]);
                var returnFocusIndex = Array.IndexOf(ids, returnFocusId);
                Assert.InRange(returnFocusIndex, 0, rows.Length - 1);
                for (var index = rows.Length - 2; index >= returnFocusIndex; index--)
                    await PressTabAndAssert(reverse: true, rows[index], ids[index]);
            }
            var canOpen = true;
            var opened = new List<string>();
            ReactorHostControl? host = null;
            ChatRunProgressPresentation Progress() => ChatRunProgressProjection.Project(
                state, awaitingSubagents: true,
                subagentWait: ChatSubagentPresentation.ProjectWait(parent, state, children, metadata))!;
            Microsoft.UI.Reactor.Core.Element Render() =>
                Microsoft.UI.Reactor.Factories.VStack(8,
                    Microsoft.UI.Reactor.Factories.Button("Before handoff", () => { }).AutomationId("ChatSubagentWaitBefore"),
                    Microsoft.UI.Reactor.Factories.Component<ReactorChatSubagentWait, ReactorChatSubagentWaitProps>(
                        new(Progress(), _ => canOpen, opened.Add)),
                    Microsoft.UI.Reactor.Factories.Button("After handoff", () => { }).AutomationId("ChatSubagentWaitAfter"));

            try
            {
                await ui.RunOnUIAsync(() =>
                {
                    host = new ReactorHostControl();
                    host.Mount(_ => Render());
                    surface.Child = host;
                });
                var initialOrder = StableRowsAreInOrder("question", "worker", "other");
                await UntilAsync(() =>
                    FindOptional<Button>(surface, "ChatSubagentWaitLink_other") is { IsLoaded: true } &&
                    initialOrder(), "initial child rows and layout");
                Button? other = null;
                await ui.RunOnUIAsync(() =>
                {
                    other = FindControl<Button>(surface, "ChatSubagentWaitLink_other");
                    Assert.True(RowsAreInOrder("question", "worker", "other"));
                    var question = FindControl<Button>(surface, "ChatSubagentWaitLink_question");
                    var worker = FindControl<Button>(surface, "ChatSubagentWaitLink_worker");
                    var rowContainer = Assert.IsType<Grid>(VisualTreeHelper.GetParent(
                        FindControl<Grid>(surface, "ChatSubagentWaitRow_question")));
                    DependencyObject? tabScope = rowContainer;
                    while (tabScope is not null and not Control)
                        tabScope = VisualTreeHelper.GetParent(tabScope);
                    Assert.False(Assert.IsType<ChatSubagentWaitTabScope>(tabScope).IsTabStop);
                    // A decorative stop, such as the working glyph, would take Tab before the first link.
                    Assert.Equal(new[] { "ChatSubagentWaitLink_other", "ChatSubagentWaitLink_question", "ChatSubagentWaitLink_worker" },
                        FindDescendants<Control>(FindControl<FrameworkElement>(surface, "ChatSubagentWait"))
                            .Where(control => control.IsTabStop)
                            .Select(AutomationProperties.GetAutomationId).Order(StringComparer.Ordinal));
                    Assert.Equal(LocalizationHelper.GetString("Chat_Run_Answer"), AutomationProperties.GetItemStatus(question));
                    Assert.Equal(LocalizationHelper.GetString("Chat_Subagents_Running"), AutomationProperties.GetItemStatus(other));
                    Assert.Equal(new[] { 0, 1, 2 }, new[] { question.TabIndex, worker.TabIndex, other.TabIndex });
                    Assert.Equal(new[] { 1, 2, 3 }, new[]
                    {
                        AutomationProperties.GetPositionInSet(question),
                        AutomationProperties.GetPositionInSet(worker),
                        AutomationProperties.GetPositionInSet(other),
                    });
                    Assert.True(other.Focus(FocusState.Keyboard));
                    Assert.Same(other, FocusManager.GetFocusedElement(surface.XamlRoot));
                });
                if (nativeKeyboardProof)
                    await AssertNativeTabTraversal(["question", "worker", "other"], "other");

                children =
                [
                    Child("other", ChatActivity.AwaitingInput),
                    Child("question", ChatActivity.Working),
                    Child("worker", ChatActivity.Working),
                ];
                await ui.RunOnUIAsync(() => host!.Mount(_ => Render()));
                var attentionOrder = StableRowsAreInOrder("other", "worker", "question");
                await UntilAsync(() =>
                {
                    var current = FindOptional<Button>(surface, "ChatSubagentWaitLink_other");
                    var question = FindOptional<Button>(surface, "ChatSubagentWaitLink_question");
                    var worker = FindOptional<Button>(surface, "ChatSubagentWaitLink_worker");
                    return current is { IsLoaded: true } && ReferenceEquals(current, other) &&
                        question is { IsLoaded: true } && worker is { IsLoaded: true } &&
                        AutomationProperties.GetItemStatus(current) == LocalizationHelper.GetString("Chat_Run_Answer") &&
                        AutomationProperties.GetItemStatus(question) == LocalizationHelper.GetString("Chat_Subagents_Running") &&
                        AutomationProperties.GetItemStatus(worker) == LocalizationHelper.GetString("Chat_Subagents_Running") &&
                        attentionOrder();
                }, "attention status and leading-row reorder rendered");
                await ui.RunOnUIAsync(() =>
                {
                    Assert.Same(other, FindControl<Button>(surface, "ChatSubagentWaitLink_other"));
                    Assert.Equal(FocusState.Keyboard, other!.FocusState);
                    Assert.Same(other, FocusManager.GetFocusedElement(surface.XamlRoot));
                    var question = FindControl<Button>(surface, "ChatSubagentWaitLink_question");
                    var worker = FindControl<Button>(surface, "ChatSubagentWaitLink_worker");
                    Assert.Equal(new[] { 0, 2, 1 }, new[] { other.TabIndex, question.TabIndex, worker.TabIndex });
                    Assert.Equal(new[] { 1, 3, 2 }, new[]
                    {
                        AutomationProperties.GetPositionInSet(other),
                        AutomationProperties.GetPositionInSet(question),
                        AutomationProperties.GetPositionInSet(worker),
                    });
                    Assert.Equal(3, AutomationProperties.GetSizeOfSet(other));
                    Assert.Equal(3, AutomationProperties.GetSizeOfSet(question));
                    Assert.Equal(3, AutomationProperties.GetSizeOfSet(worker));
                    Assert.Same(other, FocusManager.GetFocusedElement(surface.XamlRoot));
                });
                if (nativeKeyboardProof)
                    await AssertNativeTabTraversal(["other", "worker", "question"], "other");

                children =
                [
                    Child("other", ChatActivity.Working),
                    Child("question", ChatActivity.Working),
                    Child("worker", ChatActivity.Working),
                ];
                await ui.RunOnUIAsync(() => host!.Mount(_ => Render()));
                var runningOrder = StableRowsAreInOrder("worker", "question", "other");
                await UntilAsync(() =>
                {
                    var current = FindOptional<Button>(surface, "ChatSubagentWaitLink_other");
                    var question = FindOptional<Button>(surface, "ChatSubagentWaitLink_question");
                    var worker = FindOptional<Button>(surface, "ChatSubagentWaitLink_worker");
                    return current is { IsLoaded: true } && ReferenceEquals(current, other) &&
                        question is { IsLoaded: true } && worker is { IsLoaded: true } &&
                        AutomationProperties.GetItemStatus(current) == LocalizationHelper.GetString("Chat_Subagents_Running") &&
                        AutomationProperties.GetItemStatus(question) == LocalizationHelper.GetString("Chat_Subagents_Running") &&
                        AutomationProperties.GetItemStatus(worker) == LocalizationHelper.GetString("Chat_Subagents_Running") &&
                        runningOrder();
                }, "running status and trailing-row reorder rendered");
                await ui.RunOnUIAsync(() =>
                {
                    Assert.Same(other, FindControl<Button>(surface, "ChatSubagentWaitLink_other"));
                    Assert.Equal(FocusState.Keyboard, other!.FocusState);
                    Assert.Same(other, FocusManager.GetFocusedElement(surface.XamlRoot));
                    var question = FindControl<Button>(surface, "ChatSubagentWaitLink_question");
                    var worker = FindControl<Button>(surface, "ChatSubagentWaitLink_worker");
                    Assert.Equal(new[] { 1, 0, 2 }, new[] { question.TabIndex, worker.TabIndex, other.TabIndex });
                    Assert.Equal(new[] { 1, 2, 3 }, new[]
                    {
                        AutomationProperties.GetPositionInSet(worker),
                        AutomationProperties.GetPositionInSet(question),
                        AutomationProperties.GetPositionInSet(other),
                    });
                    Assert.Same(other, FocusManager.GetFocusedElement(surface.XamlRoot));
                });
                if (nativeKeyboardProof)
                    await AssertNativeTabTraversal(["worker", "question", "other"], "other");
                await ui.RunOnUIAsync(() => Invoke(other!));
                Assert.Equal(["other"], opened);
            }
            finally
            {
                if (host is not null)
                    await ui.RunOnUIAsync(() => { surface.Child = rootHost; host.Dispose(); });
            }
        }, interactiveKeyboard: nativeKeyboardProof);
    }

    [Fact]
    public async Task ToolRowSubagentLink_RechecksEligibilityWhenActivated()
    {
        await WithChatAsync(480, async (surface, rootHost, _, _) =>
        {
            var canOpen = true;
            var opened = new List<string>();
            var child = new ChatThread
            {
                Id = "child", Title = "Child", ParentSessionKey = "parent", IsSubagent = true,
                Activity = ChatActivity.Working,
            };
            var entry = new ChatTimelineItem("spawn", ChatTimelineItemKind.ToolCall, "",
                ToolName: "sessions_spawn", ToolResult: ChatToolCallStatus.Success,
                ToolOutput: """{"status":"accepted","childSessionKey":"child","runId":"child-run"}""",
                ToolArgs: JsonNode.Parse("""{"label":"Child"}""") as JsonObject);
            var context = new ChatTimelinePresentationContext("parent", [entry], false, null,
                ChildThreads: [child], CanOpenSession: _ => canOpen, OnOpenSession: opened.Add);
            ReactorHostControl? host = null;
            try
            {
                await ui.RunOnUIAsync(() =>
                {
                    host = new ReactorHostControl();
                    host.Mount(_ => ToolCallCardRenderer.BuildStandalone(context, entry));
                    surface.Child = host;
                });
                await UntilAsync(() => FindOptional<Button>(surface, "ChatToolRowLink_spawn") is { IsLoaded: true },
                    "subagent tool-row link");
                await ui.RunOnUIAsync(() =>
                {
                    var link = FindControl<Button>(surface, "ChatToolRowLink_spawn");
                    canOpen = false;
                    Invoke(link);
                    Assert.Empty(opened);

                    canOpen = true;
                    Invoke(link);
                    Assert.Equal(["child"], opened);
                });
            }
            finally
            {
                if (host is not null)
                    await ui.RunOnUIAsync(() => { surface.Child = rootHost; host.Dispose(); });
            }
        });
    }

    [Fact]
    [Trait("Category", "Accessibility")]
    public async Task ProductionRoot_ProjectsProviderHistoryAndChildQuestionIntoInlineWait()
    {
        var now = DateTimeOffset.UtcNow;
        var handoffStart = now.AddMinutes(-1).ToUnixTimeMilliseconds();
        const string childKey = "worker";
        var history = new ChatHistoryInfo
        {
            SessionKey = "parent",
            SessionId = "parent-instance",
            Messages =
            [
                new ChatMessageInfo
                {
                    SessionKey = "parent",
                    Role = "assistant",
                    Ts = handoffStart,
                    Presentation = new(RunId: "parent-run"),
                    ToolContent =
                    [
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Call,
                            CallId = "yield-call",
                            ToolName = "sessions_yield",
                            HandoffInput = new("sessions_yield", false),
                        },
                    ],
                },
                new ChatMessageInfo
                {
                    SessionKey = "parent",
                    Role = "toolResult",
                    Ts = handoffStart + 1,
                    Presentation = new(RunId: "parent-run"),
                    ToolContent =
                    [
                        new ChatToolContentInfo
                        {
                            Kind = ChatToolContentKind.Result,
                            CallId = "yield-call",
                            ToolName = "sessions_yield",
                            Text = "Waiting for the worker.",
                            HandoffReceipt = new("sessions_yield", "Waiting for the worker."),
                        },
                    ],
                },
            ],
        };
        var parent = new SessionInfo
        {
            Key = "parent",
            IsMain = true,
            Label = "Parent",
            HasActiveSubagentRun = true,
            HasActiveRun = false,
            Status = "done",
            StartedAt = now.AddMinutes(-3).UtcDateTime,
            EndedAt = handoffStart + 2,
        };
        var child = new SessionInfo
        {
            Key = childKey,
            ParentSessionKey = "parent",
            Classification = "subagent",
            AgentId = "worker-agent",
            DisplayName = "Worker",
            HasActiveRun = true,
            Status = "running",
            CreatedAt = now.AddMinutes(-2).ToUnixTimeMilliseconds(),
            StartedAt = now.AddMinutes(-1).UtcDateTime,
        };
        var question = new GatewayQuestion(
            "worker-question", "Next step", "What should the worker do?",
            [new GatewayQuestionOption("Continue", "continue", null)],
            MultiSelect: false, AllowOther: false, AllowEmpty: false, AnswerAsLines: false, IsSecret: false,
            DefaultAnswers: [], Url: null, RequiresWebControl: false);
        var request = new GatewayQuestionRequest(
            "worker-question", childKey, "worker-agent", "worker-run",
            handoffStart, now.AddMinutes(5).ToUnixTimeMilliseconds(), "pending", [question]);
        using var directory = new TempDirectory();
        using var bridge = new ConversationQuestionBridge(history, parent)
        {
            Children = [child],
            Questions = new(true, [request]),
        };
        await using var source = new OpenClawChatDataProvider(bridge, null,
            directory.Combine("tools.json"), directory.Combine("attachments.json"), directory.Combine("last-state.json"));
        var selectedSession = string.Empty;

        await WithChatAsync(480, async (surface, _, _, _) =>
        {
            await UntilAsync(() => FindOptional<Button>(surface, $"ChatSubagentWaitLink_{childKey}") is { IsLoaded: true } button &&
                    AutomationProperties.GetItemStatus(button) == LocalizationHelper.GetString("Chat_Run_Answer"),
                "production-root child question status");
            await ui.RunOnUIAsync(() =>
            {
                var status = FindControl<TextBlock>(surface, "ChatRunProgressStatus");
                Assert.Equal(LocalizationHelper.GetString("Chat_Run_Subagents"), status.Text);
                var childLink = FindControl<Button>(surface, $"ChatSubagentWaitLink_{childKey}");
                Assert.Equal(LocalizationHelper.GetString("Chat_Run_Answer"), AutomationProperties.GetItemStatus(childLink));
                Invoke(childLink);
            });
            Assert.Equal(childKey, selectedSession);
            await CaptureAsync(surface, "SubagentWait-production-root");
        }, initialThreadId: "parent", onSessionSelected: key => selectedSession = key, renderProvider: source);
    }

    [Theory]
    [InlineData(480, SubagentsOnly)]
    [InlineData(1100, SubagentsOnly)]
    [InlineData(1100, DetailsThenSubagents)]
    [InlineData(1100, SubagentsThenDetails)]
    public async Task Subagents_CloseReturnsToTheParentsReadingPosition(int width, string tabs)
    {
        await WithChatAsync(width, async (surface, _, _, provider) =>
        {
            var snapshot = await provider.LoadAsync();
            await ui.RunOnUIAsync(() => provider.Publish(snapshot with
            {
                Threads = [snapshot.Threads[0],
                    new ChatThread { Id = "child", Title = "Child", ParentSessionKey = "proof", IsSubagent = true,
                        Activity = ChatActivity.Working }],
                Timelines = new Dictionary<string, ChatTimelineState>
                {
                    ["proof"] = ChatTimelineState.Initial() with
                    {
                        HistoryLoaded = true,
                        Entries = (tabs != SubagentsOnly
                                ? [new ChatTimelineItem("one", ChatTimelineItemKind.ToolCall, "read",
                                    ToolName: "read_file", ToolCallId: "call-one", ToolRunId: "run", ToolOutput: "Panel result")]
                                : Array.Empty<ChatTimelineItem>())
                            .Concat(Enumerable.Range(0, 40).Select(index => new ChatTimelineItem(
                                $"scroll-{index}", index % 2 == 0 ? ChatTimelineItemKind.User : ChatTimelineItemKind.Assistant,
                                $"Reading message {index}."))).ToImmutableList(),
                    },
                },
            }));
            await AwaitInitialTailAsync(surface, "proof", "scroll-39");
            ScrollView? scroll = null;
            ItemsView? timeline = null;
            Button? reader = null;
            await ui.RunOnUIAsync(() =>
            {
                timeline = Assert.Single(FindDescendants<ItemsView>(surface));
                scroll = timeline.ScrollView;
                var repeater = Assert.Single(FindDescendants<ItemsRepeater>(scroll));
                reader = Enumerable.Range(0, repeater.ItemsSourceView.Count)
                    .Select(index => repeater.TryGetElement(index)).OfType<ItemContainer>()
                    .SelectMany(row => FindDescendants<Button>(row))
                    .First(button => button.IsLoaded && button.IsEnabled && button.IsTabStop &&
                        AutomationProperties.GetAutomationId(button).StartsWith("ChatCopy_", StringComparison.Ordinal));
                Assert.True(FindControl<TextBox>(surface, "ChatComposerInput").Focus(FocusState.Programmatic));
                Assert.True(reader.Focus(FocusState.Keyboard));
            });
            // The keyboard-focused row becomes ItemsView's current item, which it may later re-reveal.
            // Its focus scroll must also finish before the reader moves elsewhere.
            await UntilAsync(Steady(() => timeline!.CurrentItemIndex >= 0 && reader!.FocusState == FocusState.Keyboard, scroll!),
                "reader row focused, current and its focus scroll settled");
            if (tabs == DetailsThenSubagents)
            {
                // Two open tabs: closing the selected Subagents tab must not drop focus into the transcript.
                await ui.RunOnUIAsync(() => scroll!.ScrollTo(0, 0,
                    new ScrollingScrollOptions(ScrollingAnimationMode.Disabled, ScrollingSnapPointsMode.Ignore)));
                await UntilAsync(Steady(() => scroll!.VerticalOffset <= 1, scroll!), "reader at the first message");
                await OpenPanelToolAsync(surface);
            }
            await ui.RunOnUIAsync(() =>
            {
                Assert.True(FindControl<TextBox>(surface, "ChatComposerInput").Focus(FocusState.Programmatic));
                scroll!.ScrollTo(0, 0,
                    new ScrollingScrollOptions(ScrollingAnimationMode.Disabled, ScrollingSnapPointsMode.Ignore));
            });
            await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(
                () => scroll!.VerticalOffset <= 1 && FindControl<FrameworkElement>(surface, "ChatJumpLatestReveal").Opacity == 1,
                "parent reading its earlier messages"));
            await ui.RunOnUIAsync(() => Invoke(FindControl<Button>(surface, "ChatSubagentsPill")));
            var subagentsIndex = tabs == DetailsThenSubagents ? 1 : 0;
            // Closing from the tab strip: keyboard focus is on the tab being closed.
            await UntilAsync(() => FocusTab(surface, subagentsIndex + 1, subagentsIndex), "Subagents tab selected and focused");
            if (tabs == SubagentsThenDetails)
            {
                // Closing the selected first tab must leave focus on the remaining tab. Details opens
                // without keyboard focus, which ItemsView would redirect to the reader's earlier row.
                await ExpandPanelToolAsync(surface, "one");
                await ui.RunOnUIAsync(() => Invoke(FindControl<Button>(surface, "ChatToolDetails_one")));
                await UntilAsync(() => TabsSelected(surface, 2, 1), "Tool details tab opened");
                await ui.RunOnUIAsync(() => FindControl<TabView>(surface, "ConversationPanelTabs").SelectedIndex = 0);
                await UntilAsync(() => FocusTab(surface, 2, 0), "Subagents tab reselected and focused");
                await ui.RunOnUIAsync(() =>
                {
                    var subagentsTab = Assert.IsType<TabViewItem>(
                        FindControl<TabView>(surface, "ConversationPanelTabs").TabItems[0]);
                    Assert.Equal("Subagents", subagentsTab.Header);
                    Assert.InRange(scroll!.VerticalOffset, 0, 1);
                });
            }
            await ui.RunOnUIAsync(() => CloseSubagentsTab(surface));
            // Focus returns to the composer (the pill's opener) or to the remaining tab.
            await UntilAsync(() => tabs == SubagentsOnly
                    ? PanelCollapsed(surface) && FocusManager.GetFocusedElement(surface.XamlRoot) is TextBox
                    : SelectedTabFocused(surface, 1, 0),
                "focus restored after the close");
            // test-timing-exception: negative-progress probe. ItemsView's stale reveal lands frames after the close.
            await SettleAsync();
            // The panel close also reflows the transcript width; assert once it has stopped moving.
            await UntilAsync(Steady(() => true, scroll!), "transcript settled after the close");
            await ui.RunOnUIAsync(() =>
            {
                Assert.Same(scroll, Assert.Single(FindDescendants<ItemsView>(
                    FindControl<Border>(surface, "ChatConversation"))).ScrollView);
                Assert.True(scroll!.ScrollableHeight > 0);
                // Widening the transcript reflows text above the reader by a few pixels; the regression is a
                // jump of many rows back to ItemsView's last current item.
                Assert.InRange(scroll.VerticalOffset, 0, CloseReflowTolerance);
                Assert.Equal(1, FindControl<FrameworkElement>(surface, "ChatJumpLatestReveal").Opacity);
                if (tabs != SubagentsOnly)
                {
                    var view = FindControl<TabView>(surface, "ConversationPanelTabs");
                    Assert.Same(Assert.Single(view.TabItems), FocusManager.GetFocusedElement(surface.XamlRoot));
                }
            });
        }, interactiveKeyboard: true);
    }

    private const string SubagentsOnly = "subagents";
    private const double CloseReflowTolerance = 16;
    private const string DetailsThenSubagents = "details-then-subagents";
    private const string SubagentsThenDetails = "subagents-then-details";

    [Theory]
    [InlineData(480)]
    [InlineData(1100)]
    public async Task Subagents_PillOpensTheStatusListAndPreservesTheParentConversation(int width)
    {
        await WithChatAsync(width, async (surface, _, session, provider) =>
        {
            var snapshot = await provider.LoadAsync();
            var child = new ChatThread
            {
                Id = "child", Title = "Checking the results", ParentSessionKey = "proof", IsSubagent = true,
                Activity = ChatActivity.Working, CurrentActivity = "Reading the report",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            };
            var failed = child with
            {
                Id = "failed", Title = "Linting the change", Activity = ChatActivity.Idle, CurrentActivity = null,
                RunStatus = "failed", RuntimeMs = 58_000,
            };
            snapshot = snapshot with
            {
                Threads = [snapshot.Threads[0], child, failed,
                    child with { Id = "unrelated", ParentSessionKey = "other" },
                    child with { Id = "archived", IsArchived = true },
                    child with { Id = "ordinary", IsSubagent = false }],
            };
            TextBox? composer = null;
            ItemsView? parentTimeline = null;
            global::Windows.UI.Color pillBorder = default;
            await ui.RunOnUIAsync(() =>
            {
                Assert.DoesNotContain(FindDescendants<Button>(surface),
                    button => AutomationProperties.GetAutomationId(button) == "ChatSubagentsPill");
                composer = FindControl<TextBox>(surface, "ChatComposerInput");
                parentTimeline = Assert.Single(FindDescendants<ItemsView>(surface));
                session.ViewModel.AddAttachments([new ChatAttachment
                {
                    FileName = "draft.txt", MimeType = "text/plain", Content = "ZGVtbw==",
                }]);
                provider.Publish(snapshot);
            });
            await UntilAsync(() => PillReady(surface), "Subagents pill");
            await ui.RunOnUIAsync(() =>
            {
                Assert.Equal(Visibility.Collapsed, FindControl<Grid>(surface, "ConversationPanel").Visibility);
                var pill = FindControl<Button>(surface, "ChatSubagentsPill");
                Assert.Equal("Subagents: 1 running, 1 finished", AutomationProperties.GetName(pill));
                Assert.Equal("2", FindControl<TextBlock>(pill, "ChatSubagentsPillCount").Text);
                Assert.Single(FindDescendants<ProgressRing>(pill));
                Assert.True(Bounds(pill, surface).Bottom <= Bounds(composer!, surface).Top);
                pillBorder = Assert.IsType<SolidColorBrush>(pill.BorderBrush).Color;
                Invoke(pill);
            });
            await UntilAsync(() => FindOptional<Grid>(surface, "ConversationPanel") is { Visibility: Visibility.Visible } &&
                    FindOptional<Border>(surface, "ChatSubagentsPane") is { } pane &&
                    FindDescendants<ProgressRing>(pane).Any(ring => ring.IsLoaded),
                "Subagents list with its running spinner");
            // The panel slides in from its trailing edge; layout is asserted once that render-only motion settles.
            await UntilAsync(() => Math.Abs(Bounds(FindControl<Border>(surface, "ChatSubagentsPane"), surface).Right - width) <= 1,
                "Subagents panel settled at the trailing edge");
            await ui.RunOnUIAsync(() =>
            {
                // Selecting the tab keeps the pill's neutral border.
                var pill = FindControl<Button>(surface, "ChatSubagentsPill");
                Assert.Equal(pillBorder, Assert.IsType<SolidColorBrush>(pill.BorderBrush).Color);
                var pane = FindControl<Border>(surface, "ChatSubagentsPane");
                var badgeRing = Assert.Single(FindDescendants<ProgressRing>(pane));
                // ProgressRing's default 16-DIP minimum would crop the badge spinner.
                Assert.Equal(ChatVisuals.SubagentBadgeSpinnerSize, badgeRing.ActualWidth, 0.5);
                var avatar = Bounds(Assert.IsType<Grid>(VisualTreeHelper.GetParent(
                    VisualTreeHelper.GetParent(badgeRing))), surface);
                var ring = Bounds(badgeRing, surface);
                Assert.True(ring.Right <= avatar.Right + 0.5 && ring.Bottom <= avatar.Bottom + 0.5);
                var spinners = new List<ProgressRing> { badgeRing };
                if (width >= 652)
                {
                    // The compact layout hides the conversation, and the pill with it, while the tab shows.
                    var pillRing = Assert.Single(FindDescendants<ProgressRing>(pill));
                    Assert.Equal(ChatVisuals.SubagentPillIconSize, pillRing.ActualWidth, 0.5);
                    spinners.Add(pillRing);
                }
                foreach (var spinner in spinners)
                    Assert.InRange(Assert.Single(FindDescendants<AnimatedVisualPlayer>(spinner)).PlaybackRate, 0.1, 0.9);
                // Working status uses the same secondary text as the group heading, not accent text.
                var heading = FindDescendants<TextBlock>(FindControl<StackPanel>(pane, "ChatSubagentsGroup_Running"))
                    .First(text => text.Text == "Running");
                var status = FindDescendants<TextBlock>(FindControl<Grid>(pane, "ChatSubagent_child"))
                    .Single(text => text.Text.StartsWith("Working", StringComparison.Ordinal));
                Assert.Equal(Assert.IsType<SolidColorBrush>(heading.Foreground).Color,
                    Assert.IsType<SolidColorBrush>(status.Foreground).Color);
            });
            await ui.RunOnUIAsync(() =>
            {
                var pane = FindControl<Border>(surface, "ChatSubagentsPane");
                Assert.Equal(Visibility.Visible, pane.Visibility);
                var rows = FindDescendants<Grid>(pane).Where(row =>
                    AutomationProperties.GetAutomationId(row).StartsWith("ChatSubagent_", StringComparison.Ordinal))
                    .Select(AutomationProperties.GetAutomationId).ToArray();
                Assert.Equal(["ChatSubagent_child", "ChatSubagent_failed"], rows);
                Assert.Empty(FindDescendants<Button>(pane));
                Assert.Equal("Running: 1", AutomationProperties.GetName(
                    FindControl<StackPanel>(pane, "ChatSubagentsGroup_Running")));
                Assert.Equal("Finished: 1", AutomationProperties.GetName(
                    FindControl<StackPanel>(pane, "ChatSubagentsGroup_Finished")));
                var working = FindControl<Grid>(pane, "ChatSubagent_child");
                Assert.StartsWith("Checking the results, Working · Reading the report, 2m ",
                    AutomationProperties.GetName(working));
                Assert.Equal("Working", AutomationProperties.GetItemStatus(working));
                Assert.Equal("Linting the change, Failed, 58s",
                    AutomationProperties.GetName(FindControl<Grid>(pane, "ChatSubagent_failed")));
                Assert.InRange(Bounds(pane, surface).Right, width - 1, width + 1);
                Assert.Equal(width < 652 ? Visibility.Collapsed : Visibility.Visible,
                    FindControl<Border>(surface, "ChatConversation").Visibility);
            });
            await CaptureAsync(surface, $"Subagents-list-{width}");
            await ui.RunOnUIAsync(() =>
            {
                Assert.Same(composer, FindControl<TextBox>(surface, "ChatComposerInput"));
                Assert.Same(parentTimeline, Assert.Single(FindDescendants<ItemsView>(
                    FindControl<Border>(surface, "ChatConversation"))));
                Assert.Equal("proof", session.ViewModel.Inputs!.CurrentThread.Id);
                Assert.Equal(Draft, composer!.Text);
                Assert.Single(session.ViewModel.PendingAttachments);
                provider.Publish(snapshot with
                {
                    Threads = snapshot.Threads.Select(thread => thread.Id == "child"
                        ? thread with { Activity = ChatActivity.Idle, RunStatus = "completed", RuntimeMs = 90_000 }
                        : thread).ToArray(),
                });
                surface.Width = width < 652 ? 1100 : 480;
            });
            await UntilAsync(() => FindOptional<Grid>(surface, "ChatSubagent_child") is { } row &&
                    AutomationProperties.GetName(row).Contains(", Done, ", StringComparison.Ordinal) &&
                    FindOptional<Border>(surface, "ChatConversation") is { } conversation &&
                    conversation.Visibility == (width < 652 ? Visibility.Visible : Visibility.Collapsed),
                "settled subagent at the new width");
            await ui.RunOnUIAsync(() =>
            {
                var pane = FindControl<Border>(surface, "ChatSubagentsPane");
                Assert.DoesNotContain(FindDescendants<StackPanel>(pane),
                    group => AutomationProperties.GetAutomationId(group) == "ChatSubagentsGroup_Running");
                Assert.Equal("Checking the results, Done, 1m 30s",
                    AutomationProperties.GetName(FindControl<Grid>(pane, "ChatSubagent_child")));
                Assert.Same(composer, FindControl<TextBox>(surface, "ChatComposerInput"));
                Assert.Equal(Draft, composer!.Text);
                // While its tab stays open, the pill remains and shows the settled state. A narrow
                // panel collapses the conversation, and WinUI does not lay out a collapsed pill's
                // ContentPresenter, so read the pill's declared content rather than its visuals.
                var settledPill = FindControl<Button>(surface, "ChatSubagentsPill");
                var pillContent = DeclaredContent(settledPill).ToArray();
                Assert.Equal("2", Assert.Single(pillContent.OfType<TextBlock>(), text =>
                    AutomationProperties.GetAutomationId(text) == "ChatSubagentsPillCount").Text);
                Assert.Empty(pillContent.OfType<ProgressRing>());
                Assert.Equal("Subagents: 0 running, 2 finished", AutomationProperties.GetName(settledPill));
                CloseSubagentsTab(surface);
            });
            await UntilAsync(() => PanelCollapsed(surface) &&
                    FindOptional<Button>(surface, "ChatSubagentsPill") is null,
                "closed tab with no running subagents");
            await ui.RunOnUIAsync(() =>
            {
                Assert.Equal(Visibility.Collapsed, FindControl<Grid>(surface, "ConversationPanel").Visibility);
                Assert.Equal(Visibility.Visible, FindControl<Border>(surface, "ChatConversation").Visibility);
                // With nothing running and the tab closed, finished subagents leave no pill behind.
                Assert.DoesNotContain(FindDescendants<Button>(surface),
                    button => AutomationProperties.GetAutomationId(button) == "ChatSubagentsPill");
                Assert.Equal(Draft, composer!.Text);
                Assert.Single(session.ViewModel.PendingAttachments);
            });
            Assert.Empty(provider.SentMessages);
        });
    }

    [Fact]
    public async Task Subagents_RemovedChildrenAndDisconnectWithdrawTheList()
    {
        await WithChatAsync(1100, async (surface, _, session, provider) =>
        {
            var snapshot = await provider.LoadAsync();
            var children = snapshot with
            {
                Threads = [snapshot.Threads[0],
                    new ChatThread { Id = "child", Title = "Child", ParentSessionKey = "proof", IsSubagent = true,
                        Activity = ChatActivity.Working }],
            };
            await ui.RunOnUIAsync(() => provider.Publish(children));
            await UntilAsync(() => PillReady(surface), "Subagents pill");
            await ui.RunOnUIAsync(() => Invoke(FindControl<Button>(surface, "ChatSubagentsPill")));
            await UntilAsync(() => FindOptional<Grid>(surface, "ConversationPanel") is { Visibility: Visibility.Visible },
                "Subagents tab");
            await ui.RunOnUIAsync(() => provider.Publish(snapshot));
            await UntilAsync(() => FindOptional<Border>(surface, "ChatSubagentsPane") is { } pane &&
                    FindDescendants<TextBlock>(pane).Any(text => text.Text == "No subagents in the current session list.") &&
                    FindOptional<Button>(surface, "ChatSubagentsPill") is null,
                "empty list after the children were removed");
            await ui.RunOnUIAsync(() =>
            {
                provider.Publish(children with
                {
                    Threads = [snapshot.Threads[0], new ChatThread
                    {
                        Id = "late", Title = "Late start", ParentSessionKey = "proof", IsSubagent = true,
                        Activity = ChatActivity.Working, CreatedAt = DateTimeOffset.UtcNow,
                    }],
                });
            });
            // A run that starts after the open list mounted still counts up.
            await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() =>
                    FindDescendants<Grid>(surface).SingleOrDefault(row =>
                        AutomationProperties.GetAutomationId(row) == "ChatSubagent_late") is { } row &&
                    AutomationProperties.GetName(row).StartsWith("Late start, Working, ", StringComparison.Ordinal),
                "elapsed time for a subagent started while the list is open"));
            await ui.RunOnUIAsync(() =>
            {
                provider.Publish(children with { ConnectionStatus = "Disconnected" });
            });
            await UntilAsync(() => PanelCollapsed(surface) && FindOptional<Button>(surface, "ChatSubagentsPill") is null,
                "disconnect withdrawing the tab and pill");
            await ui.RunOnUIAsync(() => provider.Publish(children));
            await UntilAsync(() => PillReady(surface), "pill after reconnect");
            await ui.RunOnUIAsync(() =>
            {
                Assert.Equal(Visibility.Collapsed, FindControl<Grid>(surface, "ConversationPanel").Visibility);
                Invoke(FindControl<Button>(surface, "ChatSubagentsPill"));
            });
            await UntilAsync(() => FindOptional<Grid>(surface, "ConversationPanel") is { Visibility: Visibility.Visible },
                "Subagents tab after reconnect");
            await ui.RunOnUIAsync(() => Assert.True(session.Controller.TrySelectSession("child")));
            await UntilAsync(() => PanelCollapsed(surface), "parent selection change closing the tab");
        });
    }

    [Fact]
    public async Task Subagents_ListsProviderChildrenWithoutLoadingOrSelectingThem()
    {
        var parent = new ChatHistoryInfo
        {
            SessionKey = "proof", SessionId = "parent-instance",
            Messages = [new ChatMessageInfo { Role = "assistant", Text = "Parent history remains here.", SessionKey = "proof" }],
        };
        const string childKey = "agent:main:subagent:proof";
        using var directory = new TempDirectory();
        using var bridge = new ConversationParityBridge(parent,
            new SessionInfo { Key = "proof", IsMain = true, Label = "Parent" })
        {
            Children = [new SessionInfo
            {
                Key = childKey, ParentSessionKey = "proof", Label = "Research",
                HasActiveRun = true, Status = "running", CurrentActivity = "Searching the docs",
            }],
        };
        await using var source = new OpenClawChatDataProvider(bridge, null,
            directory.Combine("tools.json"), directory.Combine("attachments.json"), directory.Combine("last-state.json"));
        await source.LoadHistoryAsync("proof");
        await WithChatAsync(1100, async (surface, _, session, _) =>
        {
            await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() => FindDescendants<Button>(surface)
                    .Any(button => AutomationProperties.GetAutomationId(button) == "ChatSubagentsPill"),
                "subagents pill from the production provider"));
            await ui.RunOnUIAsync(() => Invoke(FindControl<Button>(surface, "ChatSubagentsPill")));
            await UntilAsync(() => FindOptional<Grid>(surface, $"ChatSubagent_{childKey}") is not null,
                "provider child row");
            await ui.RunOnUIAsync(() =>
            {
                var row = FindControl<Grid>(surface, $"ChatSubagent_{childKey}");
                Assert.StartsWith("Research, Working · Searching the docs", AutomationProperties.GetName(row));
                Assert.Equal("proof", session.ViewModel.Inputs!.CurrentThread.Id);
                Assert.Equal(Draft, FindControl<TextBox>(surface, "ChatComposerInput").Text);
            });
            Assert.DoesNotContain(childKey, bridge.HistoryRequests);
            await CaptureAsync(surface, "Subagents-provider-list");
        }, initialThreadId: "proof", renderProvider: source);
    }

    [Fact]
    public async Task Files_PillOpensTheSessionFileListBesideSubagents()
    {
        var parent = new ChatHistoryInfo
        {
            SessionKey = "proof", SessionId = "parent-instance",
            Messages = [new ChatMessageInfo { Role = "assistant", Text = "Updated the parser and added tests.", SessionKey = "proof" }],
        };
        using var directory = new TempDirectory();
        using var bridge = new ConversationParityBridge(parent,
            new SessionInfo { Key = "proof", IsMain = true, Label = "Parent" })
        {
            Children = [new SessionInfo
            {
                Key = "agent:main:subagent:proof", ParentSessionKey = "proof", Label = "Research",
                HasActiveRun = true, Status = "running", CurrentActivity = "Searching the docs",
            }],
            Files = new SessionFileList
            {
                Key = "proof", Root = @"C:\repo\openclaw",
                Files =
                [
                    new SessionFileEntry { Path = "src/Parser.cs", Kind = "modified", Size = 18_432 },
                    new SessionFileEntry { Path = "tests/ParserTests.cs", Kind = "modified", Size = 6_120 },
                    new SessionFileEntry { Path = "README.md", Kind = "read", Size = 2_048 },
                    new SessionFileEntry { Path = "docs/old-notes.md", Kind = "read", Missing = true },
                ],
                // The Gateway also lists the workspace root; untouched entries are not session files.
                Browser = new SessionFileBrowser
                {
                    Path = "",
                    Entries =
                    [
                        new SessionFileBrowserEntry { Path = "package.json", Name = "package.json", Kind = "file" },
                        new SessionFileBrowserEntry { Path = "src", Name = "src", Kind = "directory" },
                    ],
                },
            },
        };
        await using var source = new OpenClawChatDataProvider(bridge, null,
            directory.Combine("tools.json"), directory.Combine("attachments.json"), directory.Combine("last-state.json"));
        await source.LoadHistoryAsync("proof");
        await WithChatAsync(1100, async (surface, _, _, _) =>
        {
            await UntilAsync(() => FindOptional<Button>(surface, "ChatFilesPill") is { IsLoaded: true } &&
                    FindOptional<Button>(surface, "ChatSubagentsPill") is { IsLoaded: true },
                "Files and Subagents pills");
            await ui.RunOnUIAsync(() =>
            {
                var files = FindControl<Button>(surface, "ChatFilesPill");
                var subagents = FindControl<Button>(surface, "ChatSubagentsPill");
                Assert.Equal("Session files: 4", AutomationProperties.GetName(files));
                Assert.Equal("4", FindControl<TextBlock>(files, "ChatFilesPillCount").Text);
                Assert.Equal(Bounds(subagents, surface).Top, Bounds(files, surface).Top, 0.5);
                Assert.True(Bounds(subagents, surface).Right <= Bounds(files, surface).Left);
            });
            await CaptureAsync(surface, "Files-pills");
            await ui.RunOnUIAsync(() => Invoke(FindControl<Button>(surface, "ChatFilesPill")));
            await UntilAsync(() => FindOptional<Grid>(surface, "ConversationPanel") is { Visibility: Visibility.Visible } &&
                    FindOptional<Border>(surface, "ChatFilesPane") is { IsLoaded: true } pane &&
                    FindOptional<TextBlock>(pane, "ChatFilesRoot") is { IsLoaded: true } &&
                    FindDescendants<Button>(pane).Count(row => AutomationProperties.GetName(row).Contains(", ")) == 4 &&
                    PanelTabs(surface) is { TabItems: [TabViewItem { IsLoaded: true, Header: "Files" }] },
                "Files tab with its rows");
            await ui.RunOnUIAsync(() =>
            {
                var pane = FindControl<Border>(surface, "ChatFilesPane");
                Assert.Equal(@"C:\repo\openclaw", FindControl<TextBlock>(pane, "ChatFilesRoot").Text);
                Assert.StartsWith("Parser.cs, Edited, src", AutomationProperties.GetName(
                    FindDescendants<Button>(pane).First(row => AutomationProperties.GetName(row).StartsWith("Parser.cs"))));
                Assert.Contains(FindDescendants<Button>(pane),
                    row => AutomationProperties.GetName(row).StartsWith("old-notes.md, Missing"));
                Assert.DoesNotContain(FindDescendants<Button>(pane),
                    row => AutomationProperties.GetName(row).StartsWith("package.json"));
            });
            if (Environment.GetEnvironmentVariable("OPENCLAW_VISUAL_TEST") == "1")
                await Task.Delay(TabEntranceCaptureDelay); // test-timing-exception: capture-only; the TabView item fade is a composition animation with no observable completion
            await CaptureAsync(surface, "Files-tab");
        }, initialThreadId: "proof", renderProvider: source);
    }

    [Theory]
    [InlineData(480)]
    [InlineData(1100)]
    public async Task Subagents_SharesTabsWithToolDetailsAndReturnsFocusToThePill(int width)
    {
        await WithChatAsync(width, async (surface, _, session, provider) =>
        {
            await PublishPanelToolAsync(provider, "Retained tool result");
            var snapshot = await provider.LoadAsync();
            await ui.RunOnUIAsync(() => provider.Publish(snapshot with
            {
                Threads = [snapshot.Threads[0],
                    new ChatThread { Id = "child", Title = "Research", ParentSessionKey = "proof", IsSubagent = true,
                        Activity = ChatActivity.Working }],
            }));
            await UntilAsync(() => PillReady(surface), "Subagents pill");
            await OpenPanelToolAsync(surface);
            if (width < 652)
            {
                await ui.RunOnUIAsync(() => Invoke(FindControl<Button>(surface, "ConversationPanelToggle")));
                await UntilAsync(() => FindOptional<Border>(surface, "ChatConversation") is { Visibility: Visibility.Visible },
                    "conversation shown again in the compact layout");
            }
            TextBox? composer = null;
            await ui.RunOnUIAsync(() =>
            {
                composer = FindControl<TextBox>(surface, "ChatComposerInput");
                var opener = FindControl<Button>(surface, "ChatSubagentsPill");
                Assert.True(opener.Focus(FocusState.Programmatic));
                Invoke(opener);
            });
            await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() => SelectedTabFocused(surface, 2, 1),
                "Subagents tab beside Tool details", () => TabFocusDiagnostics(surface)));
            ScrollViewer? list = null;
            await ui.RunOnUIAsync(() =>
            {
                var tabs = FindControl<TabView>(surface, "ConversationPanelTabs");
                Assert.Equal("Subagents", Assert.IsType<TabViewItem>(tabs.TabItems[1]).Header);
                list = FindControl<ScrollViewer>(surface, "ChatSubagentsList");
                tabs.SelectedIndex = 0;
            });
            await UntilAsync(() => IsShown(FindOptional<ScrollViewer>(surface, "ConversationToolDetailsReader")),
                "Tool details tab body");
            await ui.RunOnUIAsync(() =>
            {
                Assert.Contains(FindDescendants<RichTextBlock>(
                    FindControl<ScrollViewer>(surface, "ConversationToolDetailsReader")),
                    text => CollectText(text).Contains("Retained tool result", StringComparison.Ordinal));
                FindControl<TabView>(surface, "ConversationPanelTabs").SelectedIndex = 1;
            });
            await UntilAsync(() => IsShown(FindOptional<ScrollViewer>(surface, "ChatSubagentsList")),
                "Subagents tab body");
            await ui.RunOnUIAsync(() =>
            {
                Assert.Same(list, FindControl<ScrollViewer>(surface, "ChatSubagentsList"));
                Assert.Same(composer, FindControl<TextBox>(surface, "ChatComposerInput"));
                Assert.Equal(Draft, composer!.Text);
                Assert.Equal("proof", session.ViewModel.Inputs!.CurrentThread.Id);
            });
            await CaptureAsync(surface, $"Subagents-shared-tabs-{width}");
            await ui.RunOnUIAsync(() =>
            {
                var tabs = FindControl<TabView>(surface, "ConversationPanelTabs");
                var details = (TabViewItem)tabs.TabItems[0];
                Invoke(FindDescendants<Button>(details).Single(button => button.Name == "CloseButton"));
            });
            await UntilAsync(() => PanelTabs(surface) is { TabItems.Count: 1 }, "Tool details tab closed");
            await ui.RunOnUIAsync(() => CloseSubagentsTab(surface));
            await UntilAsync(() => PanelTabs(surface) is { TabItems.Count: 0 } &&
                    FindOptional<Button>(surface, "ChatSubagentsPill") is { } pill &&
                    ReferenceEquals(pill, FocusManager.GetFocusedElement(surface.XamlRoot)),
                "focus returned to the pill after the last tab closed");
            await ui.RunOnUIAsync(() =>
            {
                Assert.Equal(Visibility.Visible, FindControl<Border>(surface, "ChatConversation").Visibility);
                Assert.Same(composer, FindControl<TextBox>(surface, "ChatComposerInput"));
            });
        });
    }

    [Theory]
    [InlineData(480)]
    [InlineData(1100)]
    public async Task Subagents_TabThatLoadsAfterTheFocusPassesStillReceivesFocus(int width)
    {
        await WithChatAsync(width, async (surface, _, _, provider) =>
        {
            await PublishPanelToolAsync(provider, "Retained tool result");
            var snapshot = await provider.LoadAsync();
            await ui.RunOnUIAsync(() => provider.Publish(snapshot with
            {
                Threads = [snapshot.Threads[0],
                    new ChatThread { Id = "child", Title = "Research", ParentSessionKey = "proof", IsSubagent = true,
                        Activity = ChatActivity.Working }],
            }));
            await UntilAsync(() => PillReady(surface), "Subagents pill");
            await OpenPanelToolAsync(surface);
            if (width < 652)
            {
                await ui.RunOnUIAsync(() => Invoke(FindControl<Button>(surface, "ConversationPanelToggle")));
                await UntilAsync(() => FindOptional<Border>(surface, "ChatConversation") is { Visibility: Visibility.Visible },
                    "conversation shown again in the compact layout");
            }
            // A collapsed tab strip keeps the new Subagents item from becoming focusable through the panel's
            // focus passes, as a slow CI layout pass does.
            await ui.RunOnUIAsync(() =>
            {
                PanelTabs(surface)!.Visibility = Visibility.Collapsed;
                var pill = FindControl<Button>(surface, "ChatSubagentsPill");
                Assert.True(pill.Focus(FocusState.Programmatic));
                Invoke(pill);
            });
            await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() => TabsSelected(surface, 2, 1),
                "Subagents tab selected behind the collapsed tab strip", () => TabFocusDiagnostics(surface)));
            await DrainLowPriorityPassesAsync();
            var afterPasses = "";
            await ui.RunOnUIAsync(() =>
            {
                afterPasses = TabFocusDiagnostics(surface);
                PanelTabs(surface)!.Visibility = Visibility.Visible;
            });
            await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() => SelectedTabFocused(surface, 2, 1),
                "Subagents tab focused once it loads", () => $"after focus passes: {afterPasses}; now: {TabFocusDiagnostics(surface)}"));
        });
    }

    /// <summary>
    /// Completes after every Low-priority dispatcher item already queued, and the chains they enqueue, have run.
    /// Each pass re-enqueues behind them, so this outlasts the conversation panel's bounded focus passes (four)
    /// without depending on time.
    /// </summary>
    private Task DrainLowPriorityPassesAsync() => ui.RunOnUIAsync(() =>
    {
        const int Passes = 8;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        void Pass(int remaining) => queue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (remaining > 1) Pass(remaining - 1);
            else done.SetResult();
        });
        Pass(Passes);
        return done.Task;
    });

    private static void CloseSubagentsTab(DependencyObject surface)
    {
        var tab = FindControl<TabView>(surface, "ConversationPanelTabs").TabItems
            .OfType<TabViewItem>().Single(item => Equals(item.Header, "Subagents"));
        Invoke(FindDescendants<Button>(tab).Single(button => button.Name == "CloseButton"));
    }

    /// <summary>Waits on the UI thread until <paramref name="condition"/> holds after a rendered frame.</summary>
    private Task UntilAsync(Func<bool> condition, string operation) =>
        ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(condition, operation));

    private static T? FindOptional<T>(DependencyObject root, string id) where T : FrameworkElement =>
        FindDescendants<T>(root).SingleOrDefault(control => AutomationProperties.GetAutomationId(control) == id);

    // A control's declared content tree, independent of whether WinUI has laid it out.
    private static IEnumerable<DependencyObject> DeclaredContent(DependencyObject node)
    {
        IEnumerable<object?> children = node switch
        {
            ContentControl control => [control.Content],
            Panel panel => panel.Children,
            Border border => [border.Child],
            _ => [],
        };
        foreach (var child in children.OfType<DependencyObject>())
        {
            yield return child;
            foreach (var descendant in DeclaredContent(child))
                yield return descendant;
        }
    }

    private static TabView? PanelTabs(DependencyObject root) => FindOptional<TabView>(root, "ConversationPanelTabs");

    private static bool PanelCollapsed(DependencyObject root) =>
        FindOptional<Grid>(root, "ConversationPanel") is { Visibility: Visibility.Collapsed };

    /// <summary>
    /// Holds once <paramref name="condition"/> is true and the transcript has been idle at the same
    /// offset for several consecutive checks, so a queued focus or tail scroll cannot still move it.
    /// </summary>
    private static Func<bool> Steady(Func<bool> condition, ScrollView scroll)
    {
        const int RequiredSamples = 3;
        double? previous = null;
        var samples = 0;
        return () =>
        {
            var offset = scroll.VerticalOffset;
            samples = condition() && scroll.State == ScrollingInteractionState.Idle && previous == offset
                ? samples + 1 : 0;
            previous = offset;
            return samples >= RequiredSamples;
        };
    }

    private static bool PillReady(FrameworkElement surface) =>
        FindOptional<Button>(surface, "ChatSubagentsPill") is { IsLoaded: true } pill &&
        FindDescendants<TextBlock>(pill).Any(text => AutomationProperties.GetAutomationId(text) == "ChatSubagentsPillCount");

    private static bool IsShown(UIElement? element)
    {
        for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is UIElement { Visibility: Visibility.Collapsed }) return false;
        return element is FrameworkElement { IsLoaded: true };
    }

    private static bool TabsSelected(FrameworkElement surface, int count, int selected) =>
        PanelTabs(surface) is { } view && view.TabItems.Count == count && view.SelectedIndex == selected;

    /// <summary>Once the selected tab item has loaded, gives it keyboard focus; holds when it has focus.</summary>
    private static bool FocusTab(FrameworkElement surface, int count, int selected) =>
        TabsSelected(surface, count, selected) && PanelTabs(surface)!.TabItems[selected] is TabViewItem { IsLoaded: true } tab &&
        (ReferenceEquals(tab, FocusManager.GetFocusedElement(surface.XamlRoot)) || tab.Focus(FocusState.Keyboard));

    /// <summary>The tab strip shows <paramref name="count"/> tabs and keyboard focus is on the selected one.</summary>
    private static bool SelectedTabFocused(FrameworkElement surface, int count, int selected) =>
        TabsSelected(surface, count, selected) && PanelTabs(surface) is { } view &&
        ReferenceEquals(view.TabItems[selected], FocusManager.GetFocusedElement(surface.XamlRoot));

    private static string TabFocusDiagnostics(FrameworkElement surface)
    {
        var focused = FocusManager.GetFocusedElement(surface.XamlRoot) as FrameworkElement;
        var tabs = PanelTabs(surface);
        var items = tabs is null ? "no tab view" : string.Join(", ", tabs.TabItems.Select((item, index) =>
            item is TabViewItem tab ? $"{index}:{tab.Header}(loaded {tab.IsLoaded}, focus {tab.FocusState})" : $"{index}:{item}"));
        return $"focused: {focused?.GetType().Name ?? "none"} '{(focused is null ? "" : AutomationProperties.GetAutomationId(focused))}' " +
            $"'{(focused is null ? "" : AutomationProperties.GetName(focused))}'; selected: {tabs?.SelectedIndex}; tabs: {items}";
    }
}
