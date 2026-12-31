extern alias TrayRuntime;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClaw.TestSupport;
using OpenClaw.TestSupport.Gateway;
using OpenClawTray.Chat;
using OpenClawTray.Services;
using Windows.Foundation;
using static OpenClaw.Tray.UITests.TestSupport;
using FluentIconCatalog = TrayRuntime::OpenClawTray.Helpers.FluentIconCatalog;

namespace OpenClaw.Tray.UITests;

public sealed partial class ReactorChatLayoutProofTests
{
    [Fact]
    public async Task HistoryLoading_StopsPulsingBeforeCompletedMessagesReplaceIt()
    {
        await WithChatAsync(1100, async (surface, _, _, provider) =>
        {
            StackPanel? skeleton = null;
            await ui.RunOnUIAsync(() =>
                skeleton = FindControl<StackPanel>(surface, "ChatTimelineLoadingSkeleton"));
            var snapshot = await provider.LoadAsync();
            await ui.RunOnUIAsync(() => provider.Publish(snapshot with
            {
                Timelines = new Dictionary<string, ChatTimelineState>
                {
                    ["proof"] = ChatTimelineState.Initial() with
                    {
                        HistoryLoaded = true,
                        Entries = System.Collections.Immutable.ImmutableList.Create(
                            new ChatTimelineItem("user", ChatTimelineItemKind.User, "Completed user content remains readable."),
                            new ChatTimelineItem("assistant", ChatTimelineItemKind.Assistant,
                                "Completed assistant content remains readable.\n\n| Item | Status |\n|---|---|\n| Contrast | Stable |")),
                    },
                },
                CurrentHistoryThreads = new HashSet<string> { "proof" },
            }));
            await SettleAsync();
            await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(
                () => RealizedTimelineElements<TextBlock>(surface).Any(block =>
                    block.Text == "Completed user content remains readable.") &&
                    !RealizedTimelineElements<StackPanel>(surface).Any(panel =>
                        Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(panel) == "ChatTimelineLoadingSkeleton"),
                "completed history replaces the loading skeleton"));
            for (var frame = 0; frame < 9; frame++)
            {
                await CaptureAsync(surface, $"HistoryOpacity-{frame}");
                await ui.RunOnUIAsync(() =>
                {
                    Assert.True(skeleton!.Opacity == 1,
                        $"Retired skeleton: opacity={skeleton.Opacity}, loaded={skeleton.IsLoaded}, parent={VisualTreeHelper.GetParent(skeleton)?.GetType().Name}, children={skeleton.Children.Count}.");
                    foreach (var block in RealizedTimelineElements<TextBlock>(surface))
                        foreach (var ancestor in Ancestors(block).OfType<UIElement>())
                            if (ancestor is not FrameworkElement element ||
                                !Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(element)
                                    .StartsWith("ChatMessageFooter_", StringComparison.Ordinal))
                                Assert.True(ancestor.Opacity is 0 or 1,
                                    $"{block.Text}: ancestor {ancestor.GetType().Name} opacity {ancestor.Opacity}.");
                });
                // Sample two complete seconds of the old skeleton's animation.
                await Task.Delay(250);
            }
        }, scenario: "loading");
    }

    [Theory]
    [InlineData(480)]
    [InlineData(1100)]
    public async Task ConversationFeedback_ThinkingToolReviewsAndHistoryRetainComposerWithoutSearch(int width)
    {
        OnboardingNativeProof.AssertIsolatedRoots();
        if (Environment.GetEnvironmentVariable("OPENCLAW_VISUAL_TEST_DIR") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            await File.WriteAllTextAsync(Path.Combine(directory, "owned-process.json"), JsonSerializer.Serialize(new
            {
                pid = process.Id, startedUtc = process.StartTime.ToUniversalTime(),
                executable = process.MainModule!.FileName, command = Environment.CommandLine,
                data = Environment.GetEnvironmentVariable("OPENCLAW_TRAY_DATA_DIR"),
                appdata = Environment.GetEnvironmentVariable("OPENCLAW_TRAY_APPDATA_DIR"),
                localappdata = Environment.GetEnvironmentVariable("OPENCLAW_TRAY_LOCALAPPDATA_DIR"),
                mcpPort = Environment.GetEnvironmentVariable("OPENCLAW_MCP_PORT"),
            }));
        }
        await WithChatAsync(width, async (surface, host, _, provider) =>
        {
            var snapshot = await provider.LoadAsync();
            snapshot = snapshot with { Threads = [snapshot.Threads[0] with { ReasoningLevel = "on" }] };
            TextBox? composer = null;
            void ResizeProofWindow()
            {
                var scale = surface.XamlRoot.RasterizationScale;
                _captureWindow!.AppWindow.Resize(new((int)(surface.Width * scale) + 32, (int)(surface.Height * scale) + 80));
            }
            await ui.RunOnUIAsync(() =>
            {
                ResizeProofWindow();
                composer = FindControl<TextBox>(surface, "ChatComposerInput");
                OpenClawReactorChatRoot.SetThinkingVisible(true);
                OpenClawReactorChatRoot.SetToolCallsVisible(true);
            });
            var state = ChatTimelineState.Initial();
            var publication = 0;
            void RecordPhase(string phase)
            {
                if (Environment.GetEnvironmentVariable("OPENCLAW_VISUAL_TEST_DIR") is { Length: > 0 } output)
                    File.AppendAllText(Path.Combine(output, "feedback-phases.log"),
                        $"{DateTimeOffset.UtcNow:O} {phase}\n");
            }
            async Task PublishAsync(bool historyFailed = false)
            {
                var sequence = ++publication;
                RecordPhase($"publication {sequence}: dispatch");
                await ui.RunOnUIAsync(() => provider.Publish(snapshot with
                {
                    Timelines = new Dictionary<string, ChatTimelineState> { ["proof"] = state },
                    CurrentHistoryThreads = state.HistoryLoaded ? new HashSet<string> { "proof" } : [],
                    FailedHistoryThreads = historyFailed ? new HashSet<string> { "proof" } : [],
                }));
                RecordPhase($"publication {sequence}: drain");
                await SettleAsync();
                RecordPhase($"publication {sequence}: settled");
            }
            await PublishAsync();
            var opacity = new List<double>();
            for (var frame = 0; frame < 5; frame++)
            {
                opacity.Add(await ui.RunOnUIAsync(() => Task.FromResult(
                    FindControl<StackPanel>(surface, "ChatTimelineLoadingSkeleton").Opacity)));
                await CaptureAsync(surface, $"Feedback-loading-{frame}");
                // Sample the documented two-second animation, not an asynchronous readiness delay.
                await Task.Delay(250);
            }
            var animations = await ui.RunOnUIAsync(() => Task.FromResult(
                new global::Windows.UI.ViewManagement.UISettings().AnimationsEnabled));
            if (animations)
                Assert.True(opacity.Max() - opacity.Min() > .1, "The mounted history skeleton did not animate.");
            await PublishAsync(historyFailed: true);
            await ui.RunOnUIAsync(() => Assert.NotNull(
                FindControl<StackPanel>(surface, "ChatHistoryUnavailable")));
            await CaptureAsync(surface, "Feedback-history-unavailable");

            state = ChatTimelineReducer.AddLocalUser(state, "Inspect the synthetic project", "visible", DateTimeOffset.UtcNow);
            state = ChatTimelineReducer.Apply(state, new ChatThinkingEvent("", "proof-run"));
            await PublishAsync();
            await ui.RunOnUIAsync(() => Assert.Contains("Working",
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(
                    FindControl<Grid>(host, "ChatRunProgress"))));
            await CaptureAsync(surface, "Feedback-before-first-event");
            state = ChatTimelineReducer.Apply(state, new ChatReasoningStreamEvent("proof-run", "reason",
                "I will inspect the supplied files before editing.", 1000));
            await PublishAsync();
            await OpenReasoningAsync(surface, "I will inspect the supplied files before editing.", "Feedback-thinking-collapsed");
            await CaptureAsync(surface, "Feedback-supplied-thinking");
            await ui.RunOnUIAsync(() => Assert.Contains("Thinking",
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(FindControl<Grid>(host, "ChatRunProgress"))));
            for (var frame = 0; frame < 5; frame++)
            {
                await CaptureAsync(surface, $"Feedback-working-{frame}");
                await Task.Delay(250);
            }
            state = ChatTimelineReducer.Apply(state, new ChatProgressEvent(
                "Retrying the model request", DateTimeOffset.UtcNow.AddSeconds(5).ToUnixTimeMilliseconds()));
            await PublishAsync();
            await ui.RunOnUIAsync(() => Assert.Contains("Retrying in", FindControl<TextBlock>(host, "ChatRunProgressStatus").Text));
            await CaptureAsync(surface, "Feedback-retry");

            void Tool(string data, int sequence) => state = ChatTimelineReducer.Apply(state,
                ChatEventMapper.Map(new AgentEventInfo { RunId = "proof-run", Seq = sequence, Stream = "tool",
                    Data = JsonDocument.Parse(data).RootElement.Clone() }).Event!);
            Tool("""{"phase":"input_delta","name":"edit","toolCallId":"c","diff":{"added":3,"removed":1}}""", 1);
            await PublishAsync();
            await CaptureAsync(surface, "Feedback-preparing-input");
            Tool("""
                {"phase":"review","name":"edit","toolCallId":"c",
                 "review":{"id":"g","label":"Guardian","status":"in_progress","rationale":"Checking the supplied edit"}}
                """, 2);
            await PublishAsync();
            await ui.RunOnUIAsync(() => Assert.Contains(
                FindDescendants<TextBlock>(FindControl<StackPanel>(surface, "ChatToolReview")),
                text => text.Text == "Checking the supplied edit"));
            await CaptureAsync(surface, "Feedback-tool-review");
            Tool("""{"phase":"start","name":"edit","toolCallId":"c","args":{"path":"example.cs"}}""", 3);
            Tool("""{"phase":"update","toolCallId":"c","partialResult":"Partial needle output"}""", 4);
            await PublishAsync();
            var toolId = state.Entries.Single(entry => entry.ToolCallId == "c").Id;
            await ui.RunOnUIAsync(() => FindControl<Expander>(surface, $"ChatToolCall_{toolId}").IsExpanded = true);
            await SettleAsync();
            await AwaitDisclosureAnimationsAsync(surface);
            await CaptureAsync(surface, "Feedback-partial-output");
            Tool("""
                {"phase":"review","name":"edit","toolCallId":"c",
                 "review":{"id":"g","label":"Guardian","status":"approved"}}
                """, 5);
            Tool("""{"phase":"result","toolCallId":"c","result":"Complete needle output"}""", 6);
            state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("The edit is complete."));
            state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent(), DateTimeOffset.UtcNow);
            await PublishAsync();
            await CaptureAsync(surface, "Feedback-complete");
            await ui.RunOnUIAsync(() =>
            {
                Assert.True(FindControl<Expander>(surface, $"ChatToolCall_{toolId}").IsExpanded);
                Assert.DoesNotContain(FindDescendants<Button>(surface),
                    button => Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(button) is
                        "ChatSearchOpen" or "ChatSearchClose");
                Assert.DoesNotContain(FindDescendants<TextBox>(surface),
                    text => Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(text) == "ChatTranscriptSearch");
                Assert.Same(composer, FindControl<TextBox>(surface, "ChatComposerInput"));
                Assert.Equal(Draft, composer!.Text);
            });
            snapshot = snapshot with { Threads = [
                snapshot.Threads[0] with { WaitingForSubagents = true,
                    ProviderReview = new("provider-review", "proof-run", "Synthetic review explanation",
                        "Continue only after reviewing the request.", false) },
                new ChatThread { Id = "child", Title = "Inspecting results", ParentSessionKey = "proof", IsSubagent = true,
                    Activity = ChatActivity.Working, CurrentActivity = "Checking the synthetic change" }] };
            await PublishAsync();
            await ResumeFollowingAsync(surface);
            await SettleAsync();
            await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() =>
            {
                var progress = FindDescendants<TextBlock>(surface).SingleOrDefault(text =>
                    Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(text) == "ChatRunProgressStatus");
                if (progress is null || !progress.Text.Contains("Waiting for subagents", StringComparison.Ordinal))
                    return false;
                var scroll = Assert.Single(FindDescendants<ItemsView>(surface)).ScrollView;
                var bounds = progress.TransformToVisual(scroll).TransformBounds(
                    new Windows.Foundation.Rect(0, 0, progress.ActualWidth, progress.ActualHeight));
                return bounds.Top >= 0 && bounds.Bottom <= scroll.ActualHeight;
            }, "visible waiting-for-subagents feedback"));
            await CaptureAsync(surface, "Feedback-child-wait");
            await ui.RunOnUIAsync(() =>
            {
                var review = FindControl<Border>(surface, "ChatProviderReview");
                Assert.Equal("Session stopped as a precaution. " +
                    "The provider stopped this session. Review its findings before starting more work.",
                    Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(review));
                Assert.DoesNotContain(FindDescendants<Expander>(surface), expander =>
                    Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(expander) == "ChatProviderReview");
                var composerBounds = Bounds(FindControl<TextBox>(surface, "ChatComposerInput"), surface);
                var reviewBounds = Bounds(review, surface);
                Assert.True(reviewBounds.Bottom <= composerBounds.Top);
                Assert.InRange(reviewBounds.Width, 0, ChatVisuals.ReadingWidth + 1);
                Invoke(FindControl<Button>(review, "ChatProviderReviewOpen"));
            });
            ContentDialog? findings = null;
            await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() =>
            {
                findings = VisualTreeHelper.GetOpenPopupsForXamlRoot(surface.XamlRoot)
                    .SelectMany(popup => popup.Child is ContentDialog direct
                        ? new[] { direct } : FindDescendants<ContentDialog>(popup.Child)).SingleOrDefault();
                return findings is { IsLoaded: true };
            }, "provider findings dialog"));
            await ui.RunOnUIAsync(() =>
            {
                var text = FindDescendants<TextBlock>(findings!).Select(block => block.Text).ToArray();
                Assert.Contains("Provider findings", text);
                Assert.Contains("Synthetic review explanation", text);
                Assert.Contains("This session can't continue. It remains stopped.", text);
            });
            await CaptureAsync(surface, "Feedback-provider-review");
            await ui.RunOnUIAsync(() => findings!.Hide());
            await UntilAsync(() => !VisualTreeHelper.GetOpenPopupsForXamlRoot(surface.XamlRoot)
                    .Any(popup => popup.Child is ContentDialog), "provider findings dialog closed");
            await ui.RunOnUIAsync(() => Invoke(FindControl<Button>(surface, "ChatSubagentsPill")));
            await UntilAsync(() => FindOptional<Grid>(surface, "ChatSubagent_child") is { IsLoaded: true },
                "Subagents tab with the waiting child");
            await CaptureAsync(surface, "Feedback-child-details");
            await ui.RunOnUIAsync(() => CloseSubagentsTab(surface));
            await UntilAsync(() => PanelCollapsed(surface), "Subagents tab closed");
            await ui.RunOnUIAsync(() => Assert.Contains("Waiting for subagents",
                FindControl<TextBlock>(host, "ChatRunProgressStatus").Text));

            RecordPhase("append transcript");
            snapshot = snapshot with { Threads = [snapshot.Threads[0] with
                { WaitingForSubagents = false, ProviderReview = null }] };
            for (var index = 0; index < 12; index++)
            {
                state = ChatTimelineReducer.Apply(state, new ChatUserMessageEvent($"Earlier question {index}"));
                state = ChatTimelineReducer.Apply(state, new ChatMessageEvent($"Earlier answer {index}"));
                state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
            }
            await PublishAsync();
            // Disclosure interaction relinquished following. Resume it explicitly.
            await ResumeFollowingAsync(surface);
            await AwaitInitialTailAsync(surface, "proof", state.Entries.Last().Id);
            var transcriptScroll = await ui.RunOnUIAsync(() => Task.FromResult(
                Assert.Single(FindDescendants<ItemsView>(surface)).ScrollView));
            string DescribeBottom()
            {
                var repeater = transcriptScroll.Content as ItemsRepeater;
                var count = repeater?.ItemsSourceView.Count ?? 0;
                var expected = count > 0 ? repeater!.ItemsSourceView.GetAt(count - 1) : null;
                var tail = count > 0 ? repeater!.TryGetElement(count - 1) as FrameworkElement : null;
                var bounds = tail?.TransformToVisual(transcriptScroll).TransformBounds(
                    new Windows.Foundation.Rect(0, 0, tail.ActualWidth, tail.ActualHeight));
                var geometry = $"offset={transcriptScroll.VerticalOffset}; maximum={transcriptScroll.ScrollableHeight}; " +
                    $"extent={transcriptScroll.ExtentHeight}; viewport={transcriptScroll.ViewportHeight}; state={transcriptScroll.State}; " +
                    $"anchorRatio={transcriptScroll.VerticalAnchorRatio:R}; nativeAnchorRatio={transcriptScroll.ScrollPresenter?.VerticalAnchorRatio:R}; " +
                    $"repeaterPresent={repeater is not null}; itemCount={count}; tailLoaded={tail?.IsLoaded}; " +
                    $"tailTop={bounds?.Top}; tailBottom={bounds?.Bottom}; tailHeight={tail?.ActualHeight}; " +
                    $"tailMatchesSource={tail is not null && expected is not null && ReferenceEquals(tail.DataContext, expected)}";
                // Query only after timeout: CurrentAnchor can resolve the native anchor selection.
                var anchor = transcriptScroll.CurrentAnchor;
                return geometry + $"; queriedAnchorType={anchor?.GetType().Name}; " +
                    $"queriedAnchorIndex={(anchor is not null && repeater is not null ? repeater.GetElementIndex(anchor) : -1)}; " +
                    $"queriedAnchorIsTail={tail is not null && ReferenceEquals(anchor, tail)}";
            }
            Task AwaitBottomAsync(string operation = "jump reaches the exact transcript bottom") => ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(
                () => transcriptScroll.State == ScrollingInteractionState.Idle &&
                    Math.Abs(transcriptScroll.ScrollableHeight - transcriptScroll.VerticalOffset) <= 1,
                operation,
                DescribeBottom));
            async Task ScrollAwayAsync()
            {
                // Establish reader intent through the normal transcript keyboard-focus path.
                await ui.RunOnUIAsync(async () =>
                {
                    var items = Assert.Single(FindDescendants<ItemsView>(surface));
                    var repeater = Assert.Single(FindDescendants<ItemsRepeater>(transcriptScroll));
                    // Enter an earlier realized item, not the last physical child, which may be recycled.
                    var reader = Enumerable.Range(0, repeater.ItemsSourceView.Count)
                        .Select(index => repeater.TryGetElement(index)).OfType<ItemContainer>()
                        .SelectMany(row => FindDescendants<Button>(row))
                        .First(button => button.IsLoaded && button.IsEnabled && button.IsTabStop &&
                            Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(button)
                                .StartsWith("ChatCopy_", StringComparison.Ordinal));
                    var entered = false;
                    TypedEventHandler<UIElement, GettingFocusEventArgs> onReaderFocus = (_, args) =>
                    {
                        if (args.FocusState == FocusState.Keyboard)
                            entered = true;
                    };
                    items.AddHandler(UIElement.GettingFocusEvent, onReaderFocus, true);
                    try
                    {
                        // A successful Focus call on the already focused control raises no new reader-input event.
                        Assert.True(composer!.Focus(FocusState.Programmatic));
                        Assert.True(reader.Focus(FocusState.Keyboard));
                        await WaitForRenderedConditionAsync(() => entered,
                            "transcript keyboard focus reaches the navigation owner");
                    }
                    finally
                    {
                        items.RemoveHandler(UIElement.GettingFocusEvent, onReaderFocus);
                    }
                });
                await SettleAsync();
                // Animated ScrollToTop is a separate, preserved WinUI platform reproducer.
                await ui.RunOnUIAsync(() =>
                {
                    Assert.True(composer!.Focus(FocusState.Programmatic));
                    transcriptScroll.ScrollTo(0, 0,
                        new ScrollingScrollOptions(ScrollingAnimationMode.Disabled, ScrollingSnapPointsMode.Ignore));
                });
                await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(
                    () => transcriptScroll.State == ScrollingInteractionState.Idle &&
                        transcriptScroll.VerticalOffset <= 1 &&
                        FindControl<FrameworkElement>(surface, "ChatJumpLatestReveal").Opacity == 1,
                    "reader at the top with the jump control visible",
                    () => $"offset={transcriptScroll.VerticalOffset}; maximum={transcriptScroll.ScrollableHeight}; " +
                        $"viewport={transcriptScroll.ViewportHeight}; state={transcriptScroll.State}; " +
                        $"jump={FindControl<FrameworkElement>(surface, "ChatJumpLatestReveal").Opacity}"));
            }
            var viewportBeforeJump = await ui.RunOnUIAsync(() => Task.FromResult(
                transcriptScroll.ViewportHeight));
            await ScrollAwayAsync();
            var readerOffset = await ui.RunOnUIAsync(() => Task.FromResult(transcriptScroll.VerticalOffset));
            // The control rises into place; its geometry is asserted once that render-only reveal settles.
            await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(
                () => Bounds(FindControl<Button>(surface, "ChatJumpLatest"), surface).Bottom <=
                    Bounds(transcriptScroll, surface).Bottom,
                "jump control settled inside the transcript"));
            await ui.RunOnUIAsync(() =>
            {
                var jump = FindControl<Button>(surface, "ChatJumpLatest");
                Assert.Equal(1, FindControl<FrameworkElement>(surface, "ChatJumpLatestReveal").Opacity);
                Assert.True(Bounds(jump, surface).Bottom <= Bounds(transcriptScroll, surface).Bottom);
                Assert.Equal(viewportBeforeJump, transcriptScroll.ViewportHeight, precision: 1);
            });
            state = ChatTimelineReducer.Apply(state, new ChatUserMessageEvent("New activity while reading"));
            state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("New reply while reading"));
            state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
            await PublishAsync();
            await CaptureAsync(surface, "Feedback-new-message");
            await ui.RunOnUIAsync(() =>
            {
                Assert.Equal(readerOffset, transcriptScroll.VerticalOffset, precision: 1);
                Assert.Equal(viewportBeforeJump, transcriptScroll.ViewportHeight, precision: 1);
                var jump = FindControl<Button>(surface, "ChatJumpLatest");
                Assert.Equal(1, FindControl<FrameworkElement>(surface, "ChatJumpLatestReveal").Opacity);
                Assert.Contains("New messages", Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(jump));
                AssertJumpIcon(jump);
                Invoke(jump);
            });
            await AwaitInitialTailAsync(surface, "proof", state.Entries.Last().Id);
            await AwaitBottomAsync();
            await ui.RunOnUIAsync(() =>
            {
                var jump = FindControl<Button>(surface, "ChatJumpLatest");
                Assert.Equal(0, FindControl<FrameworkElement>(surface, "ChatJumpLatestReveal").Opacity);
                Assert.False(jump.IsEnabled);
                Assert.False(jump.IsHitTestVisible);
                Assert.False(jump.IsTabStop);
            });
            await CaptureAsync(surface, "Feedback-jump-latest");

            state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Streaming reply.", IsStreaming: true));
            await PublishAsync();
            for (var index = 0; index < 4; index++)
            {
                state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent(
                    "\n\n" + string.Join("\n\n", Enumerable.Repeat($"Streamed section {index}.", 5))));
                await PublishAsync();
                await AwaitBottomAsync($"streamed section {index} reaches the exact transcript bottom");
            }
            state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
            await PublishAsync();
            await AwaitInitialTailAsync(surface, "proof", state.Entries.Last().Id);
            await ui.RunOnUIAsync(() =>
            {
                surface.Width = width == 480 ? 1100 : 480;
                ResizeProofWindow();
            });
            await SettleAsync();
            await AwaitBottomAsync();
            await ScrollAwayAsync();
            await ui.RunOnUIAsync(() =>
            {
                surface.Width = width;
                ResizeProofWindow();
            });
            await SettleAsync();
            await ui.RunOnUIAsync(() =>
            {
                Assert.True(transcriptScroll.ScrollableHeight - transcriptScroll.VerticalOffset >
                    transcriptScroll.ViewportHeight);
                Invoke(FindControl<Button>(surface, "ChatJumpLatest"));
            });
            await AwaitInitialTailAsync(surface, "proof", state.Entries.Last().Id);
            await AwaitBottomAsync();
            await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(
                () => transcriptScroll.VerticalAnchorRatio > 0 && transcriptScroll.VerticalAnchorRatio < 1,
                "content anchoring restored after the corrected jump"));
            await CaptureAsync(surface, "Feedback-resized-jump-latest");

            state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Reply after resized jump.", IsStreaming: true));
            await PublishAsync();
            await AwaitBottomAsync("streaming reply after resized jump reaches the exact transcript bottom");
            state = ChatTimelineReducer.Apply(state, new ChatMessageDeltaEvent(
                "\n\n" + string.Join("\n\n", Enumerable.Repeat("Keep following after the corrected jump.", 20))));
            await PublishAsync();
            await AwaitBottomAsync("streamed continuation after resized jump reaches the exact transcript bottom");
            state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
            await PublishAsync();
            await AwaitInitialTailAsync(surface, "proof", state.Entries.Last().Id);
            await ui.RunOnUIAsync(() =>
            {
                Assert.Same(composer, FindControl<TextBox>(surface, "ChatComposerInput"));
                Assert.Equal(Draft, composer!.Text);
            });

            var older = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ReactorHostControl? historyHost = null;
            try
            {
                await ui.RunOnUIAsync(() =>
                {
                    historyHost = new ReactorHostControl();
                    var timeline = new ChatTimelinePresentationContext("paging", [state.Entries.Last()],
                        true, () => older.Task);
                    historyHost.Mount(_ => Microsoft.UI.Reactor.Factories.Component<ReactorChatTimeline, ReactorChatTimelineProps>(
                        new(ReactorChatTimelineMode.Timeline, timeline)));
                    surface.Child = historyHost;
                });
                await SettleAsync();
                await ui.RunOnUIAsync(() => Invoke(FindControl<Button>(surface, "ChatLoadEarlier")));
                await SettleAsync();
                await ui.RunOnUIAsync(() =>
                {
                    var button = FindControl<Button>(surface, "ChatLoadEarlier");
                    Assert.False(button.IsEnabled);
                    Assert.Contains("Loading messages", Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button));
                });
                await CaptureAsync(surface, "Feedback-older-loading");
                older.SetResult();
                await SettleAsync();
                await ui.RunOnUIAsync(() => Assert.True(FindControl<Button>(surface, "ChatLoadEarlier").IsEnabled));
            }
            finally
            {
                older.TrySetResult();
                await ui.RunOnUIAsync(() => { surface.Child = host; historyHost?.Dispose(); });
            }
        }, "empty", interactiveKeyboard: true);
    }

    [Theory]
    [InlineData(480, "load")]
    [InlineData(1100, "load")]
    [InlineData(480, "cancel")]
    [InlineData(480, "close")]
    [InlineData(480, "profile-same")]
    [InlineData(480, "profile-different")]
    public async Task ConversationParity_RecoveryReadsTheSavedResultOnlyFromTheSidePanel(int width, string action)
    {
        OnboardingNativeProof.AssertIsolatedRoots();
        Assert.Equal(Path.Combine(Environment.GetEnvironmentVariable("OPENCLAW_TRAY_DATA_DIR")!, "openclaw-tray.log"),
            Logger.LogFilePath, StringComparer.OrdinalIgnoreCase);
        using var temp = new TempDirectory("tool-recovery-proof-");
        using var release = new ManualResetEventSlim(false);
        var fixture = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(
            Environment.GetEnvironmentVariable("OPENCLAW_REPO_ROOT")!,
            "tests", "OpenClaw.Tray.UITests", "Fixtures", "tool-output-recovery.json")))!;
        var key = fixture["sessionKey"]!.GetValue<string>();
        var sessionId = fixture["sessionId"]!.GetValue<string>();
        var resultId = fixture["resultMessageId"]!.GetValue<string>();
        var callId = fixture["callId"]!.GetValue<string>();
        var runId = fixture["runId"]!.GetValue<string>();
        var full = string.Concat(Enumerable.Repeat(fixture["line"]!.GetValue<string>(), fixture["lineCount"]!.GetValue<int>()))
            + fixture["tail"]!.GetValue<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var profileId = GatewayScenario.OwnerProfileId;
        var profileName = "Before";
        object Result(string text, bool truncated) => new
        {
            role = "toolResult", toolCallId = callId, toolName = "exec",
            __openclaw = new { id = resultId, runId, truncated, reason = "display-cap" },
            content = new[] { new { type = "text", text } },
        };
        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateBrowse(), token);
        server.OverrideProfileRead(_ => new
        {
            profile = new { id = Volatile.Read(ref profileId), displayName = Volatile.Read(ref profileName) },
        });
        server.OverrideChatRead("chat.history", parameters =>
        {
            Assert.Equal(key, parameters.GetProperty("sessionKey").GetString());
            Assert.False(parameters.TryGetProperty("toolResultMaxChars", out _));
            var preview = full[..fixture["genericHistoryMaxChars"]!.GetValue<int>()] + "\n...(truncated)...";
            return new
            {
                sessionKey = key, sessionId,
                messages = new object[]
                {
                    new { role = "assistant", __openclaw = new { id = "input-message", runId },
                        content = new[] { new { type = "toolCall", id = callId, name = "exec", arguments = new { command = "synthetic read" } } } },
                    Result(preview, true),
                    new { role = "assistant", content = "Recovery fixture final reply.", __openclaw = new { id = "answer", runId } },
                },
            };
        });
        server.OverrideChatRead("chat.message.get", parameters =>
        {
            Assert.Equal(key, parameters.GetProperty("sessionKey").GetString());
            Assert.Equal(sessionId, parameters.GetProperty("sessionId").GetString());
            Assert.Equal(resultId, parameters.GetProperty("messageId").GetString());
            Assert.Equal(OpenClawChatDataProvider.MaxEntryTextBytes, parameters.GetProperty("maxChars").GetInt32());
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("The proof did not release its full-output response.");
            return new { ok = true, message = Result(full, false) };
        });
        using var client = new OpenClawGatewayClient(server.Endpoint.AbsoluteUri, token, NullLogger.Instance,
            identityPath: temp.Combine("identity"), ignoreStoredDeviceToken: true, persistHandshakeDeviceTokens: false);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SessionsUpdated += (_, sessions) =>
        {
            if (sessions.Any(session => session.Key == key && session.SessionId == sessionId))
                ready.TrySetResult();
        };
        await client.ConnectAsync();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var bridge = new GatewayClientChatBridge(client);
        var profileChanges = new System.Collections.Concurrent.ConcurrentQueue<ChatToolDetailsProfileState>();
        bridge.ToolDetailsInvalidated += (_, _) => profileChanges.Enqueue(bridge.ToolDetailsProfileState);
        await using var source = new OpenClawChatDataProvider(bridge, null,
            temp.Combine("tools.json"), temp.Combine("attachments.json"), temp.Combine("last-state.json"));
        await source.LoadHistoryAsync(key);
        var initial = await source.LoadAsync();
        var entry = Assert.Single(initial.Timelines[key].Entries, item => item.ToolCallId == callId);
        Assert.True(entry.ToolResultReference!.IsTruncated);
        async Task ProfileSettled(long previousRevision)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (profileChanges.Count(state => state.Revision > previousRevision) < 2)
            {
                Assert.True(DateTime.UtcNow < deadline, "Profile verification did not complete through the bridge.");
                await SettleAsync();
            }
            await SettleAsync();
        }
        try
        {
            await WithChatAsync(width, async (surface, _, session, _) =>
            {
                await ui.RunOnUIAsync(() =>
                {
                    session.ViewModel.SetDraft("Preserve this draft.");
                    var scale = surface.XamlRoot.RasterizationScale;
                    _captureWindow!.AppWindow.Resize(new((int)Math.Ceiling(width * scale) + 32,
                        (int)Math.Ceiling(surface.Height * scale) + 64));
                });
                await SettleAsync();
                await AwaitInitialTailAsync(surface, key, initial.Timelines[key].Entries.Last().Id);
                // The lone recovered call is its own row, so it opens directly.
                var expander = await ui.RunOnUIAsync(() =>
                {
                    Assert.DoesNotContain(FindDescendants<Expander>(surface), control =>
                        Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(control) ==
                            $"ChatToolActivity_{entry.Id}");
                    var control = FindControl<Expander>(surface, $"ChatToolCall_{entry.Id}");
                    control.IsExpanded = true;
                    return Task.FromResult(control);
                });
                await SettleAsync();
                await RevealHeaderAsync(surface, expander);
                Assert.DoesNotContain(server.Requests, request => request.Method == "chat.message.get");
                await ui.RunOnUIAsync(() =>
                {
                    var row = Disclosure(expander);
                    Assert.DoesNotContain(FindDescendants<TextBlock>(row), text =>
                        Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(text) == "ChatToolOutputRecoveryStatus");
                    Assert.DoesNotContain(FindDescendants<Button>(row), button =>
                        Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(button) == "ChatToolOutputLoad");
                    Invoke(FindControl<Button>(row, $"ChatToolDetails_{entry.Id}"));
                });
                await SettleAsync();
                var reader = await ui.RunOnUIAsync(() =>
                    Task.FromResult(FindControl<ScrollViewer>(surface, "ConversationToolDetailsReader")));
                var output = await ui.RunOnUIAsync(() => Task.FromResult(FindDescendants<RichTextBlock>(reader).Last()));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await SettleAsync();
                await CaptureAsync(surface, $"ToolRecovery-{width}-{action}-loading");
                var previousProfile = bridge.ToolDetailsProfileState;
                if (action == "profile-different")
                {
                    Volatile.Write(ref profileId, "different-account");
                    await server.PublishSelfProfileChangedAsync();
                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    while (bridge.ToolDetailsProfileState.Revision == previousProfile.Revision)
                    {
                        Assert.True(DateTime.UtcNow < deadline, "Profile invalidation was not observed.");
                        await SettleAsync();
                    }
                    Assert.False(bridge.ToolDetailsProfileState.IsAvailable);
                }
                if (action is "cancel" or "close")
                {
                    await ui.RunOnUIAsync(() =>
                    {
                        if (action == "cancel")
                            Invoke(FindControl<Button>(reader, "ChatToolOutputCancel"));
                        else
                        {
                            var item = (TabViewItem)FindControl<TabView>(surface, "ConversationPanelTabs").TabItems[0];
                            Invoke(FindDescendants<Button>(item).Single(button => button.Name == "CloseButton"));
                        }
                    });
                    await SettleAsync();
                }
                release.Set();
                await server.WaitForCompletedRequestAsync("chat.message.get", key).WaitAsync(TimeSpan.FromSeconds(10));
                if (action == "profile-different")
                {
                    await ProfileSettled(previousProfile.Revision);
                    Assert.False(bridge.ToolDetailsProfileState.IsAvailable);
                    await ui.RunOnUIAsync(() =>
                    {
                        Assert.DoesNotContain("RECOVERED OUTPUT TAIL", ReadToolText(reader));
                        Assert.DoesNotContain(FindDescendants<Button>(reader), button =>
                            Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(button) == "ChatToolOutputLoad");
                    });
                    Assert.Single(server.Requests, request => request.Method == "chat.message.get");
                    await CaptureAsync(surface, $"ToolRecovery-{width}-{action}-retired");
                    return;
                }
                if (action is "cancel" or "close")
                {
                    await SettleAsync();
                    await ui.RunOnUIAsync(() =>
                    {
                        Assert.DoesNotContain("RECOVERED OUTPUT TAIL", ReadToolText(reader));
                        if (action == "close")
                            Invoke(FindControl<Button>(Disclosure(expander), $"ChatToolDetails_{entry.Id}"));
                    });
                    await SettleAsync();
                    reader = await ui.RunOnUIAsync(() =>
                        Task.FromResult(FindControl<ScrollViewer>(surface, "ConversationToolDetailsReader")));
                    output = await ui.RunOnUIAsync(() =>
                        Task.FromResult(FindDescendants<RichTextBlock>(reader).Last()));
                    if (action == "cancel")
                    {
                        Assert.Single(server.Requests, request => request.Method == "chat.message.get");
                        await ui.RunOnUIAsync(() => Invoke(FindControl<Button>(reader, "ChatToolOutputLoad")));
                    }
                }
                await WaitForRecoveryAsync(reader);
                if (action == "profile-same")
                {
                    previousProfile = bridge.ToolDetailsProfileState;
                    Volatile.Write(ref profileName, "After");
                    await server.PublishSelfProfileChangedAsync();
                    await ProfileSettled(previousProfile.Revision);
                    Assert.True(bridge.ToolDetailsProfileState.IsAvailable);
                    Assert.NotEqual(previousProfile, bridge.ToolDetailsProfileState);
                    await WaitForRecoveryAsync(reader);
                }
                await ui.RunOnUIAsync(() =>
                {
                    Assert.Contains(output, FindDescendants<RichTextBlock>(reader));
                    Assert.Contains("RECOVERED OUTPUT TAIL", ReadToolText(reader));
                    Assert.DoesNotContain("RECOVERED OUTPUT TAIL", ReadToolText(Disclosure(expander)));
                    Assert.Equal("Preserve this draft.", FindControl<TextBox>(surface, "ChatComposerInput").Text);
                    reader.ChangeView(null, reader.ScrollableHeight, null, true);
                });
                await SettleAsync();
                await CaptureAsync(surface, $"ToolRecovery-{width}-{action}-recovered");
                Assert.Equal(action == "load" ? 1 : 2, server.Requests.Count(request => request.Method == "chat.message.get"));
                Assert.DoesNotContain("RECOVERED OUTPUT TAIL", (await source.LoadAsync()).Timelines[key].Entries
                    .Single(item => item.ToolCallId == callId).ToolOutput);
                if (Environment.GetEnvironmentVariable("OPENCLAW_VISUAL_TEST_DIR") is { Length: > 0 } directory)
                    await File.WriteAllTextAsync(Path.Combine(directory, $"recovery-{width}-{action}.json"),
                        JsonSerializer.Serialize(new
                        {
                            fullOutputSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(full))),
                            initialBudget = fixture["genericHistoryMaxChars"]!.GetValue<int>(),
                            resultMessageId = resultId, sessionId, callId,
                            fullReads = server.Requests.Count(request => request.Method == "chat.message.get"),
                        }));
            }, initialThreadId: key, renderProvider: source, interactiveKeyboard: true);
        }
        finally { release.Set(); }
    }

    private async Task WaitForRecoveryAsync(DependencyObject reader)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await ui.RunOnUIAsync(() => Task.FromResult(ReadToolText(reader).Contains("RECOVERED OUTPUT TAIL"))))
        {
            Assert.True(DateTime.UtcNow < deadline, "The recovered result was not displayed.");
            await SettleAsync();
        }
    }

    [Theory]
    [InlineData(480)]
    [InlineData(1100)]
    public async Task ConversationParity_RetainsSuppliedToolInformationInNativeDisclosures(int width)
    {
        OnboardingNativeProof.AssertIsolatedRoots();
        Assert.Equal(Path.Combine(Environment.GetEnvironmentVariable("OPENCLAW_TRAY_DATA_DIR")!, "openclaw-tray.log"),
            Logger.LogFilePath, StringComparer.OrdinalIgnoreCase);
        var fixturePath = Path.Combine(Environment.GetEnvironmentVariable("OPENCLAW_REPO_ROOT")!,
            "tests", "OpenClaw.Tray.UITests", "Fixtures", "conversation-parity.json");
        var fixture = JsonNode.Parse(await File.ReadAllTextAsync(fixturePath))!;
        var fullOutput = string.Concat(Enumerable.Repeat(
            fixture["longOutput"]!["line"]!.GetValue<string>(),
            fixture["longOutput"]!["count"]!.GetValue<int>())) + fixture["longOutput"]!["tail"]!.GetValue<string>();
        foreach (var message in fixture["messages"]!.AsArray())
            if (message!["content"] is JsonArray content)
                foreach (var block in content)
                    if (block?["text"]?.GetValue<string>() == "__LONG_OUTPUT__")
                        block!["text"] = fullOutput;
        var key = fixture["sessionKey"]!.GetValue<string>();
        using var wire = JsonDocument.Parse(new JsonObject
        {
            ["sessionKey"] = key, ["messages"] = fixture["messages"]!.DeepClone(),
            ["session"] = fixture["session"]!.DeepClone(),
        }.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        var parser = typeof(OpenClawGatewayClient).GetMethod("ParseChatHistory", BindingFlags.NonPublic | BindingFlags.Static)!;
        var history = (ChatHistoryInfo)parser.Invoke(null, [wire.RootElement, key])!;
        using var data = new TempDirectory("conversation-parity-");
        using var parseClient = new OpenClawGatewayClient("ws://127.0.0.1:1", "synthetic-proof",
            identityPath: Path.Combine(data.Path, "identity"), persistHandshakeDeviceTokens: false);
        var sessionRow = new SessionInfo { Key = key, IsMain = true };
        typeof(OpenClawGatewayClient).GetMethod("PopulateSessionFromObject", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(parseClient, [sessionRow, wire.RootElement.GetProperty("session"), true]);
        using var bridge = new ConversationParityBridge(history, sessionRow);
        await using var source = new OpenClawChatDataProvider(bridge, null,
            Path.Combine(data.Path, "tools.json"), Path.Combine(data.Path, "attachments.json"),
            Path.Combine(data.Path, "last-state.json"));
        await source.LoadHistoryAsync(key);
        var snapshot = await source.LoadAsync();
        var command = Assert.Single(snapshot.Timelines[key].Entries, entry => entry.ToolCallId == "command-1");
        var generic = Assert.Single(snapshot.Timelines[key].Entries, entry => entry.ToolCallId == "generic-1");
        await WithChatAsync(width, async (surface, _, session, _) =>
        {
            await ui.RunOnUIAsync(() =>
            {
                session.ViewModel.SetDraft("");
                Assert.True(FindControl<TextBox>(surface, "ChatComposerInput").Focus(FocusState.Programmatic));
                var scale = surface.XamlRoot.RasterizationScale;
                _captureWindow!.AppWindow.Resize(new(
                    (int)Math.Ceiling(width * scale) + 32, (int)Math.Ceiling(surface.Height * scale) + 64));
            });
            await SettleAsync();
            await AwaitInitialTailAsync(surface, key, snapshot.Timelines[key].Entries.Last().Id);
            await OpenReasoningAsync(surface, "PARITY THINKING");
            await ui.RunOnUIAsync(() =>
            {
                Assert.Single(FindDescendants<TextBlock>(surface),
                    block => block.Text.StartsWith("Assistant ·", StringComparison.Ordinal));
                var group = Assert.Single(FindDescendants<Expander>(surface), control =>
                    Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(control).StartsWith("ChatToolActivity_"));
                Assert.False(group.IsExpanded);
                Assert.InRange(Math.Round(group.ActualHeight, 3), 32, 40);
            });
            await CaptureAsync(surface, $"ConversationParity-{width}-collapsed");
            await ui.RunOnUIAsync(() =>
            {
                foreach (var activity in FindDescendants<Expander>(surface).Where(control =>
                    Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(control).StartsWith("ChatToolActivity_")))
                    activity.IsExpanded = true;
            });
            await SettleAsync();
            var commandControl = await ui.RunOnUIAsync(() =>
            {
                var control = FindControl<Expander>(surface, $"ChatToolCall_{command.Id}");
                control.IsExpanded = true;
                return Task.FromResult(control);
            });
            await SettleAsync();
            await RevealHeaderAsync(surface, commandControl);
            var commandText = await ui.RunOnUIAsync(() => Task.FromResult(ReadToolText(Disclosure(commandControl))));
            Assert.DoesNotContain("PARITY OUTPUT TAIL", commandText);
            await ui.RunOnUIAsync(() =>
            {
                var row = Disclosure(commandControl);
                Assert.Equal("+99 more lines", FindControl<TextBlock>(row,
                    $"ChatToolMoreLines_{command.Id}").Text);
                Invoke(FindControl<Button>(row, $"ChatToolDetails_{command.Id}"));
            });
            await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(
                () => FindOptional<ScrollViewer>(surface, "ConversationToolDetailsReader") is { } reader &&
                    ReadToolText(reader).Contains("PARITY OUTPUT TAIL", StringComparison.Ordinal),
                "full retained output remains readable through the Details panel"));
            var panelText = await ui.RunOnUIAsync(() => Task.FromResult(
                ReadToolText(FindControl<ScrollViewer>(surface, "ConversationToolDetailsReader"))));
            Assert.Contains("PARITY OUTPUT TAIL", panelText);
            await ui.RunOnUIAsync(() =>
            {
                var tabs = FindControl<TabView>(surface, "ConversationPanelTabs");
                var selected = Assert.IsType<TabViewItem>(tabs.SelectedItem);
                Invoke(Assert.Single(FindDescendants<Button>(selected), button => button.Name == "CloseButton"));
            });
            await CaptureAsync(surface, $"ConversationParity-{width}-command-expanded");
            await ui.RunOnUIAsync(() =>
            {
                var output = FindDescendants<ScrollViewer>(Disclosure(commandControl)).LastOrDefault();
                output?.ChangeView(null, output.ScrollableHeight, null, true);
            });
            await SettleAsync();
            await ui.RunOnUIAsync(() => FindDescendants<ScrollViewer>(Disclosure(commandControl)).Last()
                .StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0 }));
            await SettleAsync();
            await CaptureAsync(surface, $"ConversationParity-{width}-command-tail");
            var genericControl = await ui.RunOnUIAsync(() =>
            {
                commandControl.IsExpanded = false;
                var control = FindControl<Expander>(surface, $"ChatToolCall_{generic.Id}");
                control.IsExpanded = true;
                return Task.FromResult(control);
            });
            await SettleAsync();
            await RevealHeaderAsync(surface, genericControl);
            var genericText = await ui.RunOnUIAsync(() => Task.FromResult(ReadToolText(Disclosure(genericControl))));
            await CaptureAsync(surface, $"ConversationParity-{width}-generic-expanded");
            if (Environment.GetEnvironmentVariable("OPENCLAW_VISUAL_TEST_DIR") is { Length: > 0 } directory)
                await File.WriteAllTextAsync(Path.Combine(directory, $"conversation-{width}.json"), JsonSerializer.Serialize(new
                {
                    qualification = "Synthetic same-input capture. Assertions below determine information parity.",
                    inputSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(wire.RootElement.GetRawText()))),
                    commandText, genericText,
                    hasCommandTail = commandText.Contains("PARITY COMMAND TAIL"),
                    hasOutputTail = panelText.Contains("PARITY OUTPUT TAIL"),
                    hasGenericOptions = genericText.Contains("includeDocs"),
                }, new JsonSerializerOptions { WriteIndented = true }));
            Assert.Contains("PARITY COMMAND TAIL", commandText);
            Assert.Contains("PARITY OUTPUT TAIL", panelText);
            Assert.Contains("includeDocs", genericText);
        }, initialThreadId: key, renderProvider: source, interactiveKeyboard: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewestHistoryWindow_KeepsReaderMessagePositionOrFollowsTail(bool following)
    {
        const string key = GatewayScenario.EmptySessionKey;
        const string sessionId = "viewport-session";
        using var temp = new TempDirectory();
        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateBrowse(), token);
        server.OverrideSessionListRead(_ => new { sessions = new[] { new { key, sessionId } } });
        const string refreshMarker = " Refreshed.";
        void SetWindow(int start, int count, bool more, string? marked = null) => server.OverrideChatRead("chat.history", _ => new
        {
            sessionKey = key, sessionId, hasMore = more, olderCursor = more ? "older-window" : null,
            messages = Enumerable.Range(start, count).Select(seq => new
            {
                role = seq % 2 == 1 ? "user" : "assistant",
                content = $"Viewport message {seq}." + (marked == $"Viewport message {seq}." ? refreshMarker : ""),
                __openclaw = new { id = $"viewport-{seq}", seq },
            }).ToArray(),
        });
        SetWindow(1, 202, more: false);
        using var client = new OpenClawGatewayClient(server.Endpoint.AbsoluteUri, token, NullLogger.Instance,
            identityPath: temp.Combine("identity"), ignoreStoredDeviceToken: true, persistHandshakeDeviceTokens: false);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SessionsUpdated += (_, sessions) =>
        {
            if (sessions.Any(session => session.Key == key && session.SessionId == sessionId)) ready.TrySetResult();
        };
        await client.ConnectAsync();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var bridge = new GatewayClientChatBridge(client);
        await using var source = new OpenClawChatDataProvider(bridge, null, temp.Combine("tools.json"),
            temp.Combine("attachments.json"), temp.Combine("last-state.json"));
        await source.LoadHistoryAsync(key);
        var initial = (await source.LoadAsync()).Timelines[key];
        await WithChatAsync(800, async (surface, _, _, _) =>
        {
            await AwaitInitialTailAsync(surface, key, initial.Entries.Last().Id);
            (string Text, double Y)? reader = null;
            if (!following)
                await ui.RunOnUIAsync(async () =>
                {
                    var view = Assert.Single(FindDescendants<ItemsView>(surface));
                    var scroll = view.ScrollView;
                    scroll.ScrollTo(0, scroll.ScrollableHeight / 2,
                        new ScrollingScrollOptions(ScrollingAnimationMode.Disabled, ScrollingSnapPointsMode.Ignore));
                    await WaitForRenderedConditionAsync(() => scroll.State == ScrollingInteractionState.Idle &&
                        scroll.VerticalOffset > 0 && scroll.VerticalOffset < scroll.ScrollableHeight - scroll.ViewportHeight,
                        "reader has left the following range");
                    reader = ReadVisibleAssistant(view, initial);
                });

            var marked = reader?.Text ?? "Viewport message 204.";
            SetWindow(following ? 5 : 3, 200, more: true, marked: marked);
            await source.LoadHistoryAsync(key, force: true, authoritative: true);
            var refreshed = (await source.LoadAsync()).Timelines[key];
            Assert.Equal(following ? 204 : 202, refreshed.Entries.Count);
            var renderedText = marked + refreshMarker;
            await ui.RunOnUIAsync(async () =>
            {
                var view = Assert.Single(FindDescendants<ItemsView>(surface));
                var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                double? previousY = null;
                var settled = 0;
                void ObserveFrame(object? sender, object args)
                {
                    try
                    {
                        var y = TryViewportMessageY(view, refreshed, renderedText, requireRenderedText: true);
                        settled = y is not null && view.ScrollView.State == ScrollingInteractionState.Idle && y == previousY
                            ? settled + 1 : 0;
                        previousY = y;
                        if (settled >= InitialTailConfirmation.SettledFramesBeforeDecision &&
                            (reader is not { } anchor || Math.Abs(y!.Value - anchor.Y) <= 2))
                            rendered.TrySetResult();
                    }
                    catch (Exception error) { rendered.TrySetException(error); }
                }
                CompositionTarget.Rendering += ObserveFrame;
                try { await rendered.Task.WaitAsync(TimeSpan.FromSeconds(20)); }
                catch (TimeoutException)
                {
                    throw new TimeoutException($"Refreshed answer did not settle: message={renderedText}; before={reader?.Y}; after={previousY}.");
                }
                finally { CompositionTarget.Rendering -= ObserveFrame; }
            });
            if (following)
                await AwaitInitialTailAsync(surface, key, refreshed.Entries.Last().Id);
        }, initialThreadId: key, renderProvider: source);
        await client.DisconnectAsync();
    }

    private static (string Text, double Y) ReadVisibleAssistant(ItemsView view, ChatTimelineState timeline)
    {
        var candidates = timeline.Entries.Where(row => row.Kind == ChatTimelineItemKind.Assistant)
            .Select(row => (row.Text, Y: TryViewportMessageY(view, timeline, row.Text)))
            .Where(row => row.Y >= 0 && row.Y < view.ScrollView.ViewportHeight - 15)
            .OrderBy(row => Math.Abs(row.Y!.Value - view.ScrollView.ViewportHeight / 2));
        var visible = candidates.First();
        return (visible.Text, visible.Y!.Value);
    }

    private static double? TryViewportMessageY(ItemsView view, ChatTimelineState timeline, string text,
        bool requireRenderedText = false)
    {
        var id = timeline.Entries.Single(row => row.Text == text).Id;
        var repeater = FindDescendants<ItemsRepeater>(view).FirstOrDefault();
        var source = repeater?.ItemsSourceView;
        if (source is null)
            return null;
        for (var i = 0; i < source.Count; i++)
            if (repeater!.TryGetElement(i) is FrameworkElement element &&
                ReferenceEquals(element.DataContext, source.GetAt(i)) &&
                element.DataContext?.GetType().GetProperty("Key", BindingFlags.Instance | BindingFlags.Public)
                    ?.GetValue(element.DataContext) is string key && key.EndsWith($"|kind:Assistant|id:{id}", StringComparison.Ordinal) &&
                (!requireRenderedText || ReadToolText(element).Contains(text, StringComparison.Ordinal) ||
                    FindDescendants<TextBlock>(element).Any(block => block.Text.Contains(text, StringComparison.Ordinal))))
                return element.TransformToVisual(view.ScrollView).TransformPoint(new Point()).Y;
        return null;
    }

    // #1947: Jump to latest asks the list for a row it has not built. Scrolling away before the jump landed
    // left the list building rows only around that one, so the view was blank, and End then hung the app.
    // Not covered: End as the very first key can still hang inside ItemsView (microsoft-ui-xaml#12320).
    [Fact]
    public async Task ScrollingBeforeJumpToLatestLands_KeepsMessagesOnScreenAndEndWorks()
    {
        await WithChatAsync(800, async (surface, _, _, provider) =>
        {
            var snapshot = await provider.LoadAsync();
            var state = snapshot.Timelines["proof"];
            await AwaitInitialTailAsync(surface, "proof", state.Entries.Last().Id);
            for (var turn = 0; turn < 60; turn++)
            {
                state = ChatTimelineReducer.Apply(state, new ChatUserMessageEvent("Earlier question"));
                state = ChatTimelineReducer.Apply(state, new ChatMessageEvent("Earlier answer."));
                state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
            }
            await ui.RunOnUIAsync(() => provider.Publish(snapshot with
            {
                Timelines = new Dictionary<string, ChatTimelineState> { ["proof"] = state },
            }));
            await AwaitInitialTailAsync(surface, "proof", state.Entries.Last().Id);

            await ui.RunOnUIAsync(async () =>
            {
                var scroll = Assert.Single(FindDescendants<ItemsView>(surface)).ScrollView;
                var rows = (ItemsRepeater)scroll.Content;
                var newest = rows.ItemsSourceView.Count - 1;
                ItemContainer VisibleRow() => Enumerable.Range(0, newest + 1).Select(rows.TryGetElement).OfType<ItemContainer>()
                    .First(row => row.IsTabStop && row.TransformToVisual(scroll).TransformPoint(new Point()).Y is > 0 and < 400);
                var options = new ScrollingScrollOptions(ScrollingAnimationMode.Disabled, ScrollingSnapPointsMode.Ignore);
                string Describe() => $"offset={scroll.VerticalOffset}/{scroll.ScrollableHeight}; gap={LargestTranscriptGap(scroll, rows)}; newest={rows.TryGetElement(newest) is not null}";

                // Opening the chat can leave its own request behind. An ordinary bring into view ends it.
                VisibleRow().StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                await WaitForRenderedFramesAsync(30);
                for (var attempt = 0; attempt < 10 && (attempt == 0 || rows.TryGetElement(newest) is not null); attempt++)
                {
                    scroll.ScrollTo(0, 3000 - 10 * attempt, options);
                    await WaitForRenderedFramesAsync(30);
                }
                Assert.True(rows.TryGetElement(newest) is null, Describe());
                Assert.True(VisibleRow().Focus(FocusState.Pointer));

                Invoke(FindControl<Button>(surface, "ChatJumpLatest"));
                await WaitForRenderedConditionAsync(() => rows.TryGetElement(newest) is not null, "the newest row to be requested", Describe);
                // A wheel notch is reader input and then a scroll. Control is input that does nothing else.
                NativeKeyboardProof.PostToFocus(WinRT.Interop.WindowNative.GetWindowHandle(_captureWindow), Windows.System.VirtualKey.Control);
                for (var step = 0; step < 6; step++)
                {
                    scroll.ScrollBy(0, -200, options);
                    await WaitForRenderedFramesAsync(20);
                    Assert.True(LargestTranscriptGap(scroll, rows) <= 5, $"step={step}; {Describe()}");
                }

                Assert.True(VisibleRow().Focus(FocusState.Pointer));
                NativeKeyboardProof.PostToFocus(WinRT.Interop.WindowNative.GetWindowHandle(_captureWindow), Windows.System.VirtualKey.End);
                await WaitForRenderedConditionAsync(
                    () => scroll.State == ScrollingInteractionState.Idle && scroll.ScrollableHeight - scroll.VerticalOffset <= 2
                        && LargestTranscriptGap(scroll, rows) <= 5,
                    "End to reach the newest message", Describe);
            });
        });
    }

    private static Task WaitForRenderedFramesAsync(int count)
    {
        var done = new TaskCompletionSource();
        void OnRendering(object? sender, object args)
        {
            if (--count > 0)
                return;
            CompositionTarget.Rendering -= OnRendering;
            done.TrySetResult();
        }
        CompositionTarget.Rendering += OnRendering;
        return done.Task;
    }

    // #1947: messages of uneven height made WinUI's list estimate flip back and forth while a scroll
    // animated, until the frame failed with a layout cycle and no window in the app drew again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScrollingUnevenMessages_KeepsDrawingAndFillsTheViewportWhenIdle(bool arrowKeys)
    {
        await WithChatAsync(800, async (surface, _, _, provider) =>
        {
            var snapshot = await provider.LoadAsync();
            var state = snapshot.Timelines["proof"];
            await AwaitInitialTailAsync(surface, "proof", state.Entries.Last().Id);
            int[] paragraphs = [4, 2, 7, 11, 9, 6, 5, 3, 1, 13, 2, 10, 12, 8, 13, 4, 1, 7, 9, 2, 11, 5, 3, 6];
            foreach (var count in paragraphs)
            {
                state = ChatTimelineReducer.Apply(state, new ChatUserMessageEvent("Earlier question"));
                state = ChatTimelineReducer.Apply(state, new ChatMessageEvent(
                    string.Join("\n\n", Enumerable.Repeat("Earlier answer with wrapping text.", count))));
                state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
            }
            await ui.RunOnUIAsync(() => provider.Publish(snapshot with
            {
                Timelines = new Dictionary<string, ChatTimelineState> { ["proof"] = state },
            }));
            await AwaitInitialTailAsync(surface, "proof", state.Entries.Last().Id);

            Exception? failure = null;
            Microsoft.UI.Xaml.UnhandledExceptionEventHandler onUnhandled = (_, args) =>
            {
                failure ??= args.Exception;
                args.Handled = true;
            };
            await ui.RunOnUIAsync(() => Application.Current.UnhandledException += onUnhandled);
            try
            {
                var (scroll, repeater) = await ui.RunOnUIAsync(() =>
                {
                    var view = Assert.Single(FindDescendants<ItemsView>(surface));
                    var rows = (ItemsRepeater)view.ScrollView.Content;
                    var row = Enumerable.Range(0, rows.ItemsSourceView.Count).Reverse()
                        .Select(rows.TryGetElement).OfType<ItemContainer>().First(row => row.IsTabStop);
                    Assert.True(row.Focus(FocusState.Pointer));
                    // A tail request interrupted by a scripted scroll can leave the list realizing the tail
                    // only. Bringing a row into view releases it, as arrow keys do themselves.
                    if (!arrowKeys)
                        row.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                    return Task.FromResult((view.ScrollView, rows));
                });
                await SettleAsync(); // test-timing-exception: a bring that moves nothing raises no completion event
                for (var round = 0; round < 4; round++)
                {
                    var up = round % 2 == 0;
                    var start = await ui.RunOnUIAsync(() => Task.FromResult(scroll.VerticalOffset));
                    if (arrowKeys)
                        for (var press = 0; press < 40 && failure is null; press++)
                        {
                            await ui.RunOnUIAsync(() => NativeKeyboardProof.PostToFocus(WinRT.Interop.WindowNative.GetWindowHandle(_captureWindow), up ? Windows.System.VirtualKey.Up : Windows.System.VirtualKey.Down));
                            await Task.Delay(60); // test-timing-exception: a held key repeats while the previous scroll still animates
                        }
                    else
                        await ui.RunOnUIAsync(() => scroll.ScrollTo(0, up ? 0 : scroll.ScrollableHeight,
                            new ScrollingScrollOptions(ScrollingAnimationMode.Enabled, ScrollingSnapPointsMode.Ignore)));
                    await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(
                        () => failure is not null || scroll.State == ScrollingInteractionState.Idle
                            && (up ? scroll.VerticalOffset < start - 100 : scroll.VerticalOffset > start + 100)
                            && LargestTranscriptGap(scroll, repeater) <= 5,
                        "an idle transcript that moved and fills its viewport",
                        () => $"round={round}; offset={start}->{scroll.VerticalOffset}/{scroll.ScrollableHeight}; " +
                            $"state={scroll.State}; gap={LargestTranscriptGap(scroll, repeater)}"));
                    Assert.Null(failure);
                }
            }
            finally { await ui.RunOnUIAsync(() => Application.Current.UnhandledException -= onUnhandled); }
        });
    }

    // The tallest uncovered strip of the viewport between, above or below realized rows.
    private static double LargestTranscriptGap(ScrollView scroll, ItemsRepeater repeater)
    {
        double covered = 0, gap = 0;
        foreach (var (top, bottom) in Enumerable.Range(0, repeater.ItemsSourceView.Count)
            .Select(repeater.TryGetElement).OfType<FrameworkElement>()
            .Select(row => (Top: row.TransformToVisual(scroll).TransformPoint(new Point()).Y, row.ActualHeight))
            .Select(row => (row.Top, Bottom: row.Top + row.ActualHeight))
            .Where(row => row.Bottom > 0 && row.Top < scroll.ViewportHeight).OrderBy(row => row.Top))
        {
            gap = Math.Max(gap, top - covered);
            covered = Math.Max(covered, bottom);
        }
        return Math.Max(gap, scroll.ViewportHeight - covered);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConversationParity_ProgrammaticOrComposerFocusRetainsFollowing(bool transcriptFocus)
    {
        await WithChatAsync(480, async (surface, _, _, provider) =>
        {
            var snapshot = await provider.LoadAsync();
            await AwaitInitialTailAsync(surface, "proof", snapshot.Timelines["proof"].Entries.Last().Id);
            await ui.RunOnUIAsync(() =>
            {
                Control target = transcriptFocus
                    ? FindDescendants<Button>(Assert.Single(FindDescendants<ItemsView>(surface))).Last()
                    : FindControl<TextBox>(surface, "ChatComposerInput");
                Assert.True(target.Focus(FocusState.Programmatic));
            });
            var state = ChatTimelineReducer.AddLocalUser(snapshot.Timelines["proof"], "Continue", "focus-follow");
            state = ChatTimelineReducer.Apply(state,
                new ChatMessageEvent(string.Join("\n\n", Enumerable.Repeat("New visible reply.", 20))));
            state = ChatTimelineReducer.Apply(state, new ChatTurnEndEvent());
            await ui.RunOnUIAsync(() => provider.Publish(snapshot with
            {
                Timelines = new Dictionary<string, ChatTimelineState> { ["proof"] = state },
            }));
            await SettleAsync();
            await AwaitInitialTailAsync(surface, "proof", state.Entries.Last().Id);
        }, interactiveKeyboard: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConversationParity_SendAtTailLandsWithoutJumpFlashAndReleasesHolds(bool animations)
    {
        await WithChatAsync(800, async (surface, _, session, provider) =>
        {
            using var motion = new ChatMotionScope(enabled: animations);
            var snapshot = await provider.LoadAsync();
            var entries = System.Collections.Immutable.ImmutableList.CreateBuilder<ChatTimelineItem>();
            for (var turn = 0; turn < 12; turn++)
            {
                entries.Add(new($"u{turn}", ChatTimelineItemKind.User, $"Prompt number {turn}"));
                entries.Add(new($"a{turn}", ChatTimelineItemKind.Assistant,
                    "A **settled answer**.\n\n```csharp\nvar ready = true;\n```\n\n| Check | Result |\n| --- | --- |\n| Provider | Not contacted |"));
            }
            var state = snapshot.Timelines["proof"] with { Entries = entries.ToImmutable() };
            await ui.RunOnUIAsync(() => provider.Publish(snapshot with
            {
                Timelines = new Dictionary<string, ChatTimelineState> { ["proof"] = state },
            }));
            await AwaitInitialTailAsync(surface, "proof", "a11");

            ScrollView? scroll = null;
            ItemsRepeater? repeater = null;
            FrameworkElement? reveal = null;
            string? jumpShown = null;
            var sent = ChatTimelineReducer.AddLocalUser(state, "Land this prompt at the tail", "sent-1");
            var sentKey = $"|id:{sent.Entries.Last().Id}";
            EventHandler<object> sampleJump = (_, _) =>
            {
                if (jumpShown is null && (reveal!.Opacity > 0 || reveal.IsHitTestVisible))
                    jumpShown = $"offset={scroll!.VerticalOffset}; maximum={scroll.ScrollableHeight}; opacity={reveal.Opacity}";
            };
            List<FrameworkElement> RowHosts() => FindDescendants<ItemContainer>(repeater!)
                .Where(container => ReferenceEquals(VisualTreeHelper.GetParent(container), repeater))
                .SelectMany(container => FindDescendants<ChatMotionHost>(container).Cast<FrameworkElement>())
                .ToList();
            static string? RowKey(object? carrier) =>
                carrier?.GetType().GetProperty("Key", BindingFlags.Instance | BindingFlags.Public)?.GetValue(carrier) as string;
            bool Landed()
            {
                var source = repeater!.ItemsSourceView;
                var count = source?.Count ?? 0;
                var sentIndex = Enumerable.Range(0, count)
                    .LastOrDefault(index => RowKey(source!.GetAt(index))?.EndsWith(sentKey, StringComparison.Ordinal) == true, -1);
                // The prompt is followed by the run's working row, so the transcript's last row lands
                // at the bottom and the prompt stays visible above it.
                if (scroll!.State != ScrollingInteractionState.Idle
                    || scroll.VerticalOffset < scroll.ScrollableHeight - 1
                    || sentIndex < 0
                    || !RowInView(source!, sentIndex)
                    || !RowInView(source!, count - 1))
                    return false;
                // A held row keeps a static translation until its glide starts from it.
                return RowHosts().All(host => host.Translation == System.Numerics.Vector3.Zero);
            }
            bool RowInView(Microsoft.UI.Xaml.Controls.ItemsSourceView source, int index)
            {
                if (repeater!.TryGetElement(index) is not ItemContainer { Child: Border { Child: FrameworkElement content } } row
                    || !ReferenceEquals(row.DataContext, source.GetAt(index))
                    || content.ActualHeight <= 0)
                    return false;
                var bounds = content.TransformToVisual(scroll).TransformBounds(
                    new Rect(0, 0, content.ActualWidth, content.ActualHeight));
                return bounds.Top >= 0 && bounds.Bottom <= scroll!.ActualHeight + 1;
            }
            await ui.RunOnUIAsync(async () =>
            {
                var items = Assert.Single(FindDescendants<ItemsView>(surface));
                scroll = items.ScrollView;
                repeater = FindDescendants<ItemsRepeater>(items).First();
                reveal = FindControl<FrameworkElement>(surface, "ChatJumpLatestReveal");
                await WaitForRenderedConditionAsync(() => reveal.Opacity == 0 && !reveal.IsHitTestVisible,
                    "the jump control hidden at the tail before the send");
                CompositionTarget.Rendering += sampleJump;
                try
                {
                    session.ViewModel.SetDraft("Land this prompt at the tail");
                    Invoke(FindControl<Button>(surface, "ChatComposerPrimaryAction"));
                    provider.Publish(snapshot with
                    {
                        Timelines = new Dictionary<string, ChatTimelineState> { ["proof"] = sent },
                    });
                    await WaitForRenderedConditionAsync(Landed, "the sent prompt landed at the tail with every row released",
                        () => $"offset={scroll.VerticalOffset}; maximum={scroll.ScrollableHeight}; state={scroll.State}; " +
                            $"translations={string.Join(",", RowHosts().Select(host => host.Translation.Y))}; " +
                            $"count={repeater.ItemsSourceView?.Count}; sentKey={sentKey}; jump={jumpShown}; " +
                            $"lastKey={(repeater.ItemsSourceView is { Count: > 0 } view ? RowKey(view.GetAt(view.Count - 1)) : null)}; " +
                            $"realized={repeater.TryGetElement((repeater.ItemsSourceView?.Count ?? 0) - 1) is not null}");
                    await SettleAsync(); // test-timing-exception: negative probe: a landed send must not drift off the tail on later frames
                    Assert.True(Landed(), "The sent prompt left the tail after landing.");
                    // Held and gliding rows draw outside their slots, so nothing between a row and
                    // the list may clip them; a rounded container hid whole rows mid-glide.
                    foreach (var container in FindDescendants<ItemContainer>(repeater!)
                        .Where(container => ReferenceEquals(VisualTreeHelper.GetParent(container), repeater)))
                    {
                        var host = Assert.IsType<Border>(container.Child).Child;
                        for (var node = VisualTreeHelper.GetParent(host);
                             node is not null && !ReferenceEquals(node, repeater);
                             node = VisualTreeHelper.GetParent(node))
                        {
                            var radius = node switch
                            {
                                Grid grid => grid.CornerRadius,
                                StackPanel panel => panel.CornerRadius,
                                Border border => border.CornerRadius,
                                ContentPresenter presenter => presenter.CornerRadius,
                                _ => default,
                            };
                            Assert.True(radius == default && (node as UIElement)?.Clip is null,
                                $"{node.GetType().Name} clips transcript rows to their slots (radius {radius}).");
                        }
                    }
                }
                finally
                {
                    CompositionTarget.Rendering -= sampleJump;
                }
                Assert.True(jumpShown is null, $"The jump control flashed during the send landing: {jumpShown}");
            });
        });
    }

    [Fact]
    public void ConversationParity_ReadinessRejectsClippedMissingAndWrongLogicalTails()
    {
        const string tail = "thread:expected-session|generation:7|kind:Assistant|id:last";
        Assert.True(TailVisible(tail, tail, tail, 499, 0, 500));
        Assert.False(TailVisible(tail, tail, null, 499, 0, 500));
        Assert.False(TailVisible(tail, tail, tail, null, 0, 500));
        Assert.False(TailVisible(tail, tail, tail, 520, 0, 500));
        Assert.False(TailVisible(tail, tail, "earlier-realized-row", 499, 0, 500));
        Assert.False(TailVisible(tail, tail.Replace("expected-session", "other"), tail, 499, 0, 500));
        Assert.False(TailVisible(tail, tail.Replace("generation:7", "generation:8"), tail, 499, 0, 500));
    }

    private static bool TailVisible(string requiredKey, string? expectedKey, string? realizedKey,
        double? bottom, double viewportTop, double viewportBottom) =>
        expectedKey == requiredKey && realizedKey == requiredKey &&
        bottom.HasValue && bottom.Value >= viewportTop && bottom.Value <= viewportBottom + 1;

    private static void AssertJumpIcon(Button jump)
    {
        Assert.Equal("\uE74B", Assert.IsType<TextBlock>(jump.Content).Text);
        Assert.Equal(32, jump.ActualWidth, precision: 1);
        Assert.Equal(32, jump.ActualHeight, precision: 1);
        Assert.Equal(new CornerRadius(16), jump.CornerRadius);
        Assert.Equal(Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(jump),
            ToolTipService.GetToolTip(jump));
        Assert.True(jump.IsEnabled);
        Assert.True(jump.IsHitTestVisible);
        Assert.True(jump.IsTabStop);
    }

    private Task ResumeFollowingAsync(FrameworkElement surface) => ui.RunOnUIAsync(async () =>
    {
        var items = Assert.Single(FindDescendants<ItemsView>(surface));
        var scroll = items.ScrollView;
        Button? jump = null;
        await WaitForRenderedConditionAsync(() =>
        {
            jump = FindDescendants<Button>(surface).SingleOrDefault(button =>
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(button) == "ChatJumpLatest"
                && button.Visibility == Visibility.Visible && button.Opacity > 0 && button.ActualHeight > 0);
            if (jump is not null)
                return true;
            var repeater = FindDescendants<ItemsRepeater>(items).FirstOrDefault();
            var source = repeater?.ItemsSourceView;
            var count = source?.Count ?? 0;
            var last = count > 0 ? repeater?.TryGetElement(count - 1) as ItemContainer : null;
            if (last?.Child is not Border { Child: FrameworkElement content }
                || content.ActualHeight <= 0
                || !ReferenceEquals(last.DataContext, source!.GetAt(count - 1)))
                return false;
            var bounds = content.TransformToVisual(scroll).TransformBounds(
                new Windows.Foundation.Rect(0, 0, content.ActualWidth, content.ActualHeight));
            return bounds.Bottom >= 0 && bounds.Bottom <= scroll.ActualHeight + 1;
        }, "tail landing or the Jump to latest command",
            () => $"offset={scroll.VerticalOffset}; maximum={scroll.ScrollableHeight}; jump={jump is not null}");
        if (jump is not null)
            Invoke(jump);
    });

    private async Task AwaitInitialTailAsync(FrameworkElement surface, string expectedSession, string expectedEntryId,
        long expectedGeneration = 0)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settledFrames = 0;
        var observedFrames = 0;
        var lastGeometry = "";
        (double Extent, double Viewport, double Offset)? previous = null;
        ScrollView? scroll = null;
        ItemsView? items = null;
        var requiredKey = $"thread:{expectedSession}|generation:{expectedGeneration}|kind:Assistant|id:{expectedEntryId}";
        static string? CarrierKey(object? carrier) =>
            carrier?.GetType().GetProperty("Key", BindingFlags.Instance | BindingFlags.Public)?.GetValue(carrier) as string;
        void ObserveTail()
        {
            var geometry = (scroll!.ExtentHeight, scroll.ViewportHeight, scroll.VerticalOffset);
            observedFrames++;
            var geometryDescription = $"extent={geometry.Item1}; viewport={geometry.Item2}; offset={geometry.Item3}; maximum={scroll.ScrollableHeight}; state={scroll.State}";
            var repeater = FindDescendants<ItemsRepeater>(items!).FirstOrDefault();
            var source = repeater?.ItemsSourceView;
            var count = source?.Count ?? 0;
            var expected = count > 0 ? source!.GetAt(count - 1) : null;
            var last = count > 0 ? repeater?.TryGetElement(count - 1) as FrameworkElement : null;
            var viewport = scroll.TransformToVisual(surface).TransformBounds(
                new Windows.Foundation.Rect(0, 0, scroll.ActualWidth, scroll.ActualHeight));
            // The container includes trailing row margin; its child content must be visible, not that spacing.
            var content = (last as ItemContainer)?.Child is Border row ? row.Child as FrameworkElement : null;
            var lastBottom = content?.TransformToVisual(surface).TransformBounds(
                new Windows.Foundation.Rect(0, 0, content.ActualWidth, content.ActualHeight)).Bottom;
            lastGeometry = geometryDescription + $"; count={count}; expectedKey={CarrierKey(expected)}; realizedKey={CarrierKey(last?.DataContext)}; bottom={lastBottom}; viewportBottom={viewport.Bottom}";
            settledFrames = previous == geometry && scroll.State == ScrollingInteractionState.Idle &&
                last is not null && repeater!.GetElementIndex(last) == count - 1 &&
                ReferenceEquals(expected, last.DataContext) &&
                TailVisible(requiredKey, CarrierKey(expected), CarrierKey(last.DataContext), lastBottom, viewport.Top, viewport.Bottom)
                    ? settledFrames + 1 : 0;
            previous = geometry;
            if (settledFrames >= InitialTailConfirmation.SettledFramesBeforeDecision)
                ready.TrySetResult();
        }
        EventHandler<object> rendering = (_, _) =>
        {
            try { ObserveTail(); }
            catch (Exception ex) { ready.TrySetException(ex); }
        };
        await ui.RunOnUIAsync(() =>
        {
            items = Assert.Single(FindDescendants<ItemsView>(surface));
            scroll = items.ScrollView;
            CompositionTarget.Rendering += rendering;
        });
        try { await ready.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"Initial tail did not settle: frames={observedFrames}; settled={settledFrames}; {lastGeometry}", ex);
        }
        finally { await ui.RunOnUIAsync(() => CompositionTarget.Rendering -= rendering); }
    }

    private async Task AwaitDisclosureAnimationsAsync(FrameworkElement surface)
    {
        var animations = new List<(Storyboard Storyboard, EventHandler<object> Handler, Task Completion)>();
        await ui.RunOnUIAsync(() =>
        {
            foreach (var group in FindDescendants<FrameworkElement>(surface)
                .SelectMany(element => VisualStateManager.GetVisualStateGroups(element))
                .Where(group => group.Name == "ExpandStates"))
            {
                if (group.CurrentState?.Storyboard is not { } storyboard ||
                    storyboard.GetCurrentState() != ClockState.Active)
                    continue;
                var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                EventHandler<object> handler = (_, _) => finished.TrySetResult();
                storyboard.Completed += handler;
                animations.Add((storyboard, handler, finished.Task));
            }
        });
        try { await Task.WhenAll(animations.Select(animation => animation.Completion)).WaitAsync(TimeSpan.FromSeconds(5)); }
        finally
        {
            await ui.RunOnUIAsync(() =>
            {
                foreach (var animation in animations)
                    animation.Storyboard.Completed -= animation.Handler;
            });
        }
    }

    private async Task RevealHeaderAsync(FrameworkElement surface, Expander control)
    {
        await ui.RunOnUIAsync(() =>
        {
            var header = FindDescendants<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(control)
                .First(button => button.Name == "ExpanderHeader");
            Assert.True(header.Focus(FocusState.Keyboard));
        });
        await AwaitDisclosureAnimationsAsync(surface);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ScrollView? scroll = null;
        var requestId = -1;
        var targetOffset = 0d;
        void Completed(ScrollView sender, ScrollingScrollCompletedEventArgs args)
        {
            if (args.CorrelationId == requestId)
                completion.TrySetResult();
        }
        await ui.RunOnUIAsync(() =>
        {
            Assert.Same(control, FindControl<Expander>(surface,
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(control)));
            scroll = Assert.Single(FindDescendants<ItemsView>(surface)).ScrollView;
            var top = control.TransformToVisual(surface).TransformPoint(default).Y -
                scroll.TransformToVisual(surface).TransformPoint(default).Y;
            targetOffset = Math.Clamp(scroll.VerticalOffset + top - 8, 0, scroll.ScrollableHeight);
            scroll.ScrollCompleted += Completed;
            requestId = scroll.ScrollTo(scroll.HorizontalOffset, targetOffset,
                new ScrollingScrollOptions(ScrollingAnimationMode.Disabled, ScrollingSnapPointsMode.Ignore));
            if (requestId == -1)
                completion.TrySetResult();
        });
        try { await completion.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { await ui.RunOnUIAsync(() => scroll!.ScrollCompleted -= Completed); }
        await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(
            () =>
            {
                var top = control.TransformToVisual(surface).TransformPoint(default).Y;
                return top >= 0 && top <= surface.ActualHeight - 40;
            },
            "the disclosure header to be visible after scrolling",
            () => $"Header top={control.TransformToVisual(surface).TransformPoint(default).Y}; requested={targetOffset}; scroll offset={scroll!.VerticalOffset}; maximum={scroll.ScrollableHeight}; request={requestId}"));
    }

    // Thinking starts collapsed behind a tool-row disclosure whose leading chevron tracks its state;
    // open it and wait for its Markdown before reading.
    private async Task OpenReasoningAsync(FrameworkElement root, string expectedText, string? collapsedCapture = null)
    {
        static bool IsReasoning(Expander row) =>
            Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(row) == "ChatReasoning";
        static string LeadingGlyph(Expander row) => FindDescendants<TextBlock>(
            FindDescendants<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(row)
                .First(button => button.Name == "ExpanderHeader")).First().Text;
        await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(
            () => FindDescendants<Expander>(root).Any(IsReasoning), "the collapsed reasoning disclosure"));
        if (collapsedCapture is not null)
            await CaptureAsync(root, collapsedCapture);
        await ui.RunOnUIAsync(() =>
        {
            var reasoning = Assert.Single(FindDescendants<Expander>(root), IsReasoning);
            Assert.False(reasoning.IsExpanded);
            Assert.Equal(FluentIconCatalog.ChevronR, LeadingGlyph(reasoning));
            reasoning.IsExpanded = true;
        });
        await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(
            () => ReadToolText(root).Contains(expectedText, StringComparison.Ordinal) &&
                LeadingGlyph(Assert.Single(FindDescendants<Expander>(root), IsReasoning)) == FluentIconCatalog.ChevronDown,
            "the opened reasoning text and its down chevron"));
    }

    private static string ReadToolText(DependencyObject root) => string.Join("\n",
        FindDescendants<RichTextBlock>(root).SelectMany(block => block.Blocks.OfType<Paragraph>())
            .Select(paragraph => string.Concat(paragraph.Inlines.Select(ReadInline))));

    private static string ReadInline(Inline inline) => inline switch
    {
        Run run => run.Text,
        Span span => string.Concat(span.Inlines.Select(ReadInline)),
        LineBreak => "\n",
        _ => "",
    };

    private class ConversationParityBridge(ChatHistoryInfo history, SessionInfo session) : IChatGatewayBridge
    {
        public SessionInfo[] Children { get; set; } = [];
        public SessionFileList? Files { get; set; }
        public async Task<SessionFileList> ListSessionFilesAsync(string sessionKey)
        {
            // A real read completes after the render that started it.
            await Task.Yield();
            return Files ?? new SessionFileList { Key = sessionKey, IsSupported = false };
        }
        public System.Collections.Concurrent.ConcurrentQueue<string> HistoryRequests { get; } = new();
        public bool IsConnected => true;
        public ChatToolDetailsProfileState ToolDetailsProfileState => new(1, true);
        public ConnectionStatus CurrentStatus => ConnectionStatus.Connected;
        public string MainSessionKey => history.SessionKey;
        public bool HasHandshakeSnapshot => true;
        public SessionInfo[] GetSessionList() => new[] { session }.Concat(Children).Select(row => row.Clone()).ToArray();
        public ModelsListInfo? GetCurrentModelsList() => null;
        public void StartProactiveBootstrap() => SessionsUpdated?.Invoke(this, GetSessionList());
        public Task<ChatHistoryInfo> RequestChatHistoryAsync(string? sessionKey)
        {
            HistoryRequests.Enqueue(sessionKey ?? "");
            return Task.FromResult(history);
        }
        public Task<CommandCatalog> ListCommandsAsync(CommandCatalogQuery? query = null) =>
            Task.FromResult(new CommandCatalog { IsSupported = false });
        public Task SendChatMessageAsync(string message, string? sessionKey, string? sessionId,
            IReadOnlyList<ChatAttachment>? attachments = null) => throw new NotSupportedException();
        public Task<ChatSendResult> SendChatMessageForRunAsync(string message, string? sessionKey, string? sessionId,
            IReadOnlyList<ChatAttachment>? attachments = null, string? idempotencyKey = null) => throw new NotSupportedException();
        public Task PatchSessionModelAsync(string sessionKey, string model) => throw new NotSupportedException();
        public Task ClearSessionModelAsync(string sessionKey) => throw new NotSupportedException();
        public Task PatchSessionThinkingLevelAsync(string sessionKey, string thinkingLevel) => throw new NotSupportedException();
        public Task ClearSessionThinkingLevelAsync(string sessionKey) => throw new NotSupportedException();
        public Task SendChatAbortAsync(string runId, string? sessionKey = null) => throw new NotSupportedException();
        public Task ResolveExecApprovalAsync(string approvalId, string decision) => throw new NotSupportedException();
        public void Dispose() { }
#pragma warning disable CS0067
        public event EventHandler<ConnectionStatus>? StatusChanged;
        public event EventHandler<SessionInfo[]>? SessionsUpdated;
        public event EventHandler<SessionUsageSnapshot>? SessionUsageSnapshotUpdated;
        public event EventHandler<SessionCommandResult>? SessionCommandCompleted;
        public event EventHandler<ChatMessageInfo>? ChatMessageReceived;
        public event EventHandler<AgentEventInfo>? AgentEventReceived;
        public event EventHandler<ModelsListInfo>? ModelsListUpdated;
#pragma warning restore CS0067
    }

    private sealed class ConversationQuestionBridge(ChatHistoryInfo history, SessionInfo session)
        : ConversationParityBridge(history, session), IChatQuestionGateway
    {
        public GatewayQuestionList Questions { get; set; } = new(true, []);
        public Task<GatewayQuestionList> ListQuestionsAsync() => Task.FromResult(Questions);
        public Task<GatewayQuestionRequest> GetQuestionAsync(string id) =>
            Task.FromResult(Questions.Questions.Single(request => request.Id == id));
        public Task<string> ResolveQuestionAsync(
            string id, IReadOnlyDictionary<string, string[]>? answers) => Task.FromResult("answered");

#pragma warning disable CS0067
        public event EventHandler<GatewayQuestionEvent>? QuestionReceived;
        public event EventHandler? QuestionProtocolError;
#pragma warning restore CS0067
    }
}
