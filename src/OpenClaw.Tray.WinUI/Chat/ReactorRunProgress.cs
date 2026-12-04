using Microsoft.UI.Dispatching;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hooks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using static Microsoft.UI.Reactor.Factories;

namespace OpenClawTray.Chat;

internal sealed record ReactorRunProgressProps(ChatRunProgressPresentation Progress, string? SessionKey = null);

internal sealed class ReactorRunProgress : Component<ReactorRunProgressProps>
{
    private const int StatusSwapMilliseconds = ChatRunProgressProjection.StatusSwapMilliseconds;

    public override Element Render()
    {
        var progress = Props.Progress;
        var entrance = UseRef<Storyboard?>(null);
        var reducedMotion = ChatMotion.IsReducedMotion(UseReducedMotion());
        var (_, setNow) = UseState(DateTimeOffset.UtcNow);
        var now = DateTimeOffset.UtcNow;
        var ticking = ChatRunProgressProjection.NeedsClock(progress, now);
        // The indicator follows the applied theme's branding, including live theme switches.
        var (indicator, setIndicator) = UseState(Theming.ThemeBrandingState.Current.WorkingIndicator);
        UseEffect((Func<Action>)(() =>
        {
            EventHandler changed = (_, _) => setIndicator(Theming.ThemeBrandingState.Current.WorkingIndicator);
            Theming.ThemeBrandingState.Changed += changed;
            setIndicator(Theming.ThemeBrandingState.Current.WorkingIndicator);
            return () => Theming.ThemeBrandingState.Changed -= changed;
        }), Array.Empty<object>());
        UseEffect((Func<Action>)(() =>
        {
            if (!ticking)
                return static () => { };
            var timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(1);
            TypedEventHandler<DispatcherQueueTimer, object> tick = (_, _) => setNow(DateTimeOffset.UtcNow);
            timer.Tick += tick;
            timer.Start();
            return () => { timer.Stop(); timer.Tick -= tick; };
        }), ticking);
        var elapsed = progress.Label == "Waiting for approval" ? "" : ChatRunProgressProjection.Elapsed(progress.StartedAt,
            progress.Waiting ? now : progress.EndedAt ?? (progress.Active ? now : progress.StartedAt ?? now));
        var label = progress.Label == ChatRunProgressProjection.RetryLabel
            ? ChatRunProgressProjection.RetryLabelText(progress, now, ReactorQuestionPanel.L)
            : LocalizedLabel(progress.Label);
        var showStatus = indicator == OpenClaw.Shared.Themes.ThemeWorkingIndicator.None || ChatRunProgressProjection.ShowStatus(progress);
        var details = elapsed;
        if (progress.OutputTokens is { } tokens)
        {
            details = (tokens == 1 ? ReactorQuestionPanel.L("Chat_Run_OutputTokenOne", "1 output token")
                : string.Format(ReactorQuestionPanel.L("Chat_Run_OutputTokens", "{0} output tokens"),
                    ChatRunProgressProjection.CompactTokens(tokens)))
                + (elapsed.Length > 0 ? " \u00b7 " + elapsed : "");
        }
        if (ChatRunProgressProjection.WorkingPhraseKey(progress, Props.SessionKey, now) is { } phrase)
            details += " \u00b7 " + ReactorQuestionPanel.L("Chat_Run_Phrase_" + phrase, phrase) + "\u2026";
        var line = showStatus && details.Length > 0 ? $"{label} \u00b7 {details}"
            : showStatus ? label : details;
        // Keep the ordinary label in the accessible name without duplicating the claw visually.
        var text = details.Length > 0 ? $"{label} \u00b7 {details}" : label;
        var incomingRef = this.UseElementRef<Microsoft.UI.Xaml.Controls.Grid>();
        var outgoingRef = this.UseElementRef<Microsoft.UI.Xaml.Controls.TextBlock>();
        var shown = UseRef<(string Phase, string Line)?>(null);
        var outgoingLine = UseRef("");
        var swapPending = UseRef(false);
        var swapContinues = UseRef(false);
        var swapStartedAt = UseRef<long?>(null);
        var visiblePhase = showStatus ? progress.Label : "";
        if (shown.Current is { } last && last.Phase != visiblePhase && !reducedMotion)
        {
            // A phase change during a swap keeps the leaving line and its text going, and moves the
            // arriving line on from where it is, so neither snaps back nor flashes the skipped label.
            var inFlight = ChatRunProgressProjection.IsStatusSwapInFlight(swapStartedAt.Current, Environment.TickCount64);
            if (!inFlight)
                outgoingLine.Current = last.Line;
            swapContinues.Current = inFlight;
            swapPending.Current = true;
        }
        shown.Current = (visiblePhase, line);
        UseEffect((Func<Action>)(() =>
        {
            if (swapPending.Current && incomingRef.Current is { } incoming && outgoingRef.Current is { } outgoing)
            {
                if (swapContinues.Current)
                    ContinueStatusSwap(incoming);
                else
                    AnimateStatusSwap(incoming, outgoing);
                swapStartedAt.Current = Environment.TickCount64;
            }
            swapPending.Current = false;
            return static () => { };
        }), visiblePhase);
        return Grid([GridSize.Auto, GridSize.Star()], [GridSize.Auto],
            WorkingGlyph(indicator, progress),
            Grid([GridSize.Star()], [GridSize.Auto],
                    // Star then Auto on a left-aligned grid: the status trims before the elapsed time.
                    Grid([GridSize.Star(), GridSize.Auto], [GridSize.Auto],
                        ChatVisuals.ActivityText(label, progress.Active && !progress.Waiting)
                            .IsVisible(showStatus)
                            .AutomationId("ChatRunProgressStatus").Grid(column: 0),
                        TextBlock(details.Length > 0 ? (showStatus ? " \u00b7 " : "") + details : "").FontSize(12)
                            .Set(ChatVisuals.StyleSecondaryText)
                            .TextWrapping(TextWrapping.NoWrap)
                            .AutomationName(text)
                            .AutomationId("ChatRunProgressText").Grid(column: 1))
                        .HAlign(HorizontalAlignment.Left)
                        .Ref(incomingRef),
                    TextBlock(outgoingLine.Current).FontSize(12)
                        .Set(ChatVisuals.StyleSecondaryText)
                        .TextWrapping(TextWrapping.NoWrap)
                        .TextTrimming(TextTrimming.CharacterEllipsis)
                        .IsHitTestVisible(false)
                        .AccessibilityView(AccessibilityView.Raw)
                        // The leaving line rests hidden, so a new label never shows over its predecessor.
                        .OnMount(element => Microsoft.UI.Xaml.Hosting.ElementCompositionPreview
                            .GetElementVisual(element).Opacity = 0)
                        .Ref(outgoingRef))
                .Set(ClipToBounds)
                .OnUnmount(ResetStatusSwap)
                // Without a glyph the status line starts at the edge; it always carries the working label.
                .Grid(column: 1).Margin(indicator == OpenClaw.Shared.Themes.ThemeWorkingIndicator.None ? 0 : 8, 0, 0, 0)
                .VAlign(VerticalAlignment.Center))
            .MinHeight(28).Margin(0, 4, 0, 2).Opacity(1).AutomationId("ChatRunProgress").AutomationName(text)
            .OnMount(row =>
            {
                if (entrance.Current is null && progress.IsInProgress &&
                    new global::Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
                    entrance.Current = AnimateEntrance(row);
            })
            .OnUnmount(_ => entrance.Current?.Stop())
            .LiveRegion(AutomationLiveSetting.Off);
    }

    /// <summary>The theme's working indicator: the claw (Windows default), dots, the brand icon, or nothing.</summary>
    private static Element WorkingGlyph(OpenClaw.Shared.Themes.ThemeWorkingIndicator indicator, ChatRunProgressPresentation progress)
    {
        Element glyph;
        string automationId;
        switch (indicator)
        {
            case OpenClaw.Shared.Themes.ThemeWorkingIndicator.Dots:
                glyph = NativeWorkingDotsElement.NativeWorkingDots().Set(dots => dots.Update(progress.IsInProgress)).Size(18, 18);
                automationId = "ChatRunProgressDots";
                break;
            case OpenClaw.Shared.Themes.ThemeWorkingIndicator.Brand:
                glyph = NativeWorkingBrandElement.NativeWorkingBrand().Set(brand => brand.Update(progress.IsInProgress)).Size(18, 18);
                automationId = "ChatRunProgressBrand";
                break;
            case OpenClaw.Shared.Themes.ThemeWorkingIndicator.None:
                return Border(null).Size(0, 0).Grid(column: 0).AccessibilityView(AccessibilityView.Raw);
            default:
                glyph = NativeWorkingClawElement.NativeWorkingClaw()
                    .Set(claw => claw.Update(progress.IsInProgress, progress.Waiting,
                        progress.SubagentWait is { } wait
                            ? $"handoff:{wait.RunId}:{wait.HandoffStartTimestampMs}"
                            : progress.StartedAt?.ToString("O") ?? "idle"))
                    .Size(18, 18).Opacity(1);
                automationId = "ChatRunProgressClaw";
                break;
        }
        return Grid([GridSize.Star()], [GridSize.Star()], glyph)
            .Size(18, 18).Grid(column: 0).VAlign(VerticalAlignment.Center)
            .AccessibilityView(AccessibilityView.Raw).AutomationId(automationId);
    }

    private static void ClipToBounds(FrameworkElement host)
    {
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(host);
        visual.Clip ??= visual.Compositor.CreateInsetClip();
    }

    // Reactor can pool these controls; composition state is not part of its cleanup.
    private static void ResetStatusSwap(FrameworkElement host)
    {
        var hostVisual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(host);
        hostVisual.Clip = null;
        if (host is not Microsoft.UI.Xaml.Controls.Panel panel)
            return;
        foreach (var child in panel.Children)
        {
            var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(child);
            // Translation exists only after a swap has enabled it.
            if (visual.Properties.TryGetVector3("Translation", out _) ==
                Microsoft.UI.Composition.CompositionGetValueStatus.Succeeded)
            {
                visual.StopAnimation("Translation");
                visual.Properties.InsertVector3("Translation", System.Numerics.Vector3.Zero);
            }
            visual.StopAnimation("Opacity");
            visual.Opacity = 1;
        }
    }

    /// <summary>
    /// Both lines travel one line height on composition visuals, so layout and focus never move.
    /// Cubic ease-out puts most travel in the first ~100 ms, as in the reference.
    /// </summary>
    private static void AnimateStatusSwap(FrameworkElement incoming, FrameworkElement outgoing)
    {
        var distance = (float)Math.Max(incoming.ActualHeight, 16);
        AnimateStatusLine(incoming, distance, 0, 0, 1);
        AnimateStatusLine(outgoing, 0, -distance, 1, 0);
    }

    // A null start uses this.StartingValue, so the property continues from its current, possibly mid-swap, value.
    private static void ContinueStatusSwap(FrameworkElement incoming) =>
        AnimateStatusLine(incoming, null, 0, null, 1);

    private static void AnimateStatusLine(
        FrameworkElement element, float? fromY, float toY, float? fromOpacity, float toOpacity)
    {
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(new(.215f, .61f), new(.355f, 1f));
        var move = compositor.CreateVector3KeyFrameAnimation();
        if (fromY is { } startY)
            move.InsertKeyFrame(0, new(0, startY, 0));
        else
            move.InsertExpressionKeyFrame(0, "this.StartingValue");
        move.InsertKeyFrame(1, new(0, toY, 0), easing);
        move.Duration = TimeSpan.FromMilliseconds(StatusSwapMilliseconds);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        if (fromOpacity is { } startOpacity)
            fade.InsertKeyFrame(0, startOpacity);
        else
            fade.InsertExpressionKeyFrame(0, "this.StartingValue");
        fade.InsertKeyFrame(1, toOpacity, easing);
        fade.Duration = move.Duration;
        visual.StartAnimation("Translation", move);
        visual.StartAnimation("Opacity", fade);
    }

    private static Storyboard AnimateEntrance(FrameworkElement row)
    {
        var transform = new CompositeTransform();
        row.RenderTransform = transform;
        row.RenderTransformOrigin = new Point(.5, .5);
        var storyboard = new Storyboard();
        void Add(DependencyObject target, string property, double initial, double peak, double final)
        {
            var animation = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = true };
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = initial });
            animation.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(144), Value = peak,
                KeySpline = new KeySpline { ControlPoint1 = new Point(.22, 1), ControlPoint2 = new Point(.36, 1) },
            });
            animation.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(200), Value = final,
                KeySpline = new KeySpline { ControlPoint1 = new Point(.22, 1), ControlPoint2 = new Point(.36, 1) },
            });
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            storyboard.Children.Add(animation);
        }
        Add(transform, "TranslateY", 4, -1, 0);
        Add(transform, "ScaleX", .96, 1.01, 1);
        Add(transform, "ScaleY", .96, 1.01, 1);
        storyboard.Begin();
        return storyboard;
    }

    private static string LocalizedLabel(string label)
    {
        var key = label switch
        {
            "Finished" => "Finished",
            "Waiting for approval" => "Approval",
            "Waiting for your answer" => "Answer",
            "Waiting for subagents" => "Subagents",
            "Compacting context" => "Compacting",
            "Retrying after context compaction" => "CompactionRetry",
            "Retrying the model request" => "Retry",
            "Thinking" => "Thinking",
            "Responding" => "Responding",
            "Working" => "Working",
            _ => null,
        };
        if (key is not null)
            return ReactorQuestionPanel.L("Chat_Run_" + key, label);
        return label.StartsWith("Running ", StringComparison.Ordinal)
            ? string.Format(ReactorQuestionPanel.L("Chat_Run_Tool", "Running {0}"), label[8..]) : label;
    }

}
