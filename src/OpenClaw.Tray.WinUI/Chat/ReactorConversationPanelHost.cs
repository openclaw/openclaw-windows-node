// Native tab strip beside a stable conversation subtree. Use with the root-owned
// ChatConversationPanelState; tab bodies stay mounted while selection changes.
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OpenClaw.Shared.Dashboards;
using OpenClawTray.Dashboards;
using OpenClawTray.Helpers;
using Windows.Foundation;
using Windows.System;
using static Microsoft.UI.Reactor.Factories;

namespace OpenClawTray.Chat;

internal sealed record ReactorConversationPanelHostProps(
    Element Conversation, ChatConversationPanelState State, Action<bool>? ConversationVisibilityChanged = null,
    ChatTimelinePresentationContext? Timeline = null, Element? Subagents = null,
    DashboardsPageState? Dashboards = null, Element? Files = null,
    Func<ChatWorkspaceFileRequest, CancellationToken, Task<ChatWorkspaceFileResult>>? LoadWorkspaceFile = null,
    Element? Launcher = null, ChatMarkdownLinkActionCallbacks? LinkActions = null);

/// <summary>Applies native tab selection, split or expanded sizing, compact presentation and focus.</summary>
internal sealed class ReactorConversationPanelHost : Component<ReactorConversationPanelHostProps>
{
    private const double TabMaximumWidth = 200;
    private const int PanelEnterMilliseconds = 200;
    private const float PanelEnterOffset = 24;
    private const int TabBodyRevealMilliseconds = 150;
    private const float TabBodyRise = 4;
    // A narrow conversation fades back in when the panel that covered it closes.
    private const int ConversationRevealMilliseconds = 150;

    /// <summary>How the panel shares the area; wide-mode changes between these ease the panel column.</summary>
    private enum PanelMode { Hidden, Split, Expanded, Narrow }

    public override Element Render()
    {
        var state = Props.State;
        var (_, setRevision) = UseState(0L, threadSafe: true);
        var (width, setWidth) = UseState(800d);
        var viewportWidth = UseRef(width);
        viewportWidth.Current = width;
        var (showCompact, setShowCompact) = UseState(true);
        // Distance from the window's top edge, so a header that joins the caption row can reach it.
        var (topOffset, setTopOffset) = UseState(0d);
        var topOffsetRef = UseRef(0d);
        var layoutWatch = UseRef<TypedEventHandler<FrameworkElement, EffectiveViewportChangedEventArgs>?>(null);
        var focus = UseRef<PanelInteraction?>(null);
        var tabView = UseRef<TabView?>(null);
        var motion = UseRef<PanelWidthMotion?>(null).Current ??= new PanelWidthMotion();
        var (_, setSettled) = UseState(0L);
        // The native drag handler is attached once at mount; it must reach the current state.
        var latestState = UseRef(state);
        latestState.Current = state;
        // A native drag removes the moved tab and reinserts it; removing the selected tab makes the strip
        // select a neighbor, possibly after the reinsert. Selection events from the move start until its
        // order is adopted are not the user's.
        var movePending = UseRef(false);
        var renderedTabCount = UseRef(state.Tabs.Count);
        renderedTabCount.Current = state.Tabs.Count;
        // One delegate for the mount's lifetime, so unmount removes exactly what mount added.
        var adoptNativeOrderRef = UseRef<TypedEventHandler<TabView, global::Windows.Foundation.Collections.IVectorChangedEventArgs>?>(null);
        var adoptNativeOrder = adoptNativeOrderRef.Current ??= (view, args) =>
        {
            ApplyTabAppearance(view);
            // Reactor removes a closed tab after state already dropped it; a native move removes a rendered one.
            if (args.CollectionChange == global::Windows.Foundation.Collections.CollectionChange.ItemRemoved &&
                view.TabItems.Count == renderedTabCount.Current - 1)
            {
                movePending.Current = true;
                return;
            }
            // A drag ends with an insert; Reactor's own inserts already match state order, so Reorder ignores them.
            if (args.CollectionChange != global::Windows.Foundation.Collections.CollectionChange.ItemInserted) return;
            var order = view.TabItems.Select(SlotOf).ToArray();
            if (order.Any(slot => slot is null)) return;
            var target = latestState.Current;
            var revision = target.Revision;
            // Applied later: reject it if the view unmounted or the conversation was rebound meanwhile.
            view.DispatcherQueue.TryEnqueue(() =>
            {
                movePending.Current = false;
                if (ReferenceEquals(tabView.Current, view) && ReferenceEquals(latestState.Current, target) &&
                    target.Revision == revision)
                    target.Reorder(order!);
            });
        };
        UseEffect((Func<Action>)(() =>
        {
            long revision = 0;
            void Changed() => setRevision(++revision);
            state.Changed += Changed;
            return () => state.Changed -= Changed;
        }), state);

        var tabs = state.Tabs.ToArray();
        var selected = state.Selected;
        var open = state.IsOpen;
        var launcher = open && tabs.Length == 0;
        var narrow = width < ChatConversationPanelState.MinimumConversationWidth +
            ChatConversationPanelState.MinimumPanelWidth + ChatConversationPanelState.DividerWidth;
        var presented = open && (!narrow || showCompact && !state.Passive);
        var expanded = presented && !narrow && state.Expanded;
        var split = open && !narrow && !expanded;
        var conversationVisible = !presented || !narrow && !expanded;
        // Workspace chrome offers its caption row: the header joins it and the panel and divider reach the
        // window top, unless the panel is too narrow to keep usable tabs beside the window controls.
        var joinsTitleRow = presented && !narrow &&
            state.CanJoinTitleRow(expanded ? width : state.EffectiveWidth(width), fillsArea: expanded);
        // Wide-mode open, close, expand and collapse ease the panel column's width, like the workspace
        // sidebar; state and focus follow the logical values at once while the drawn layout catches up.
        var mode = narrow ? PanelMode.Narrow
            : !presented ? PanelMode.Hidden
            : expanded ? PanelMode.Expanded
            : PanelMode.Split;
        double Extent(PanelMode value) => value switch
        {
            PanelMode.Split => state.EffectiveWidth(width),
            PanelMode.Expanded => width,
            _ => 0,
        };
        bool Joins(PanelMode value) => value switch
        {
            PanelMode.Split => state.CanJoinTitleRow(state.EffectiveWidth(width)),
            PanelMode.Expanded => state.CanJoinTitleRow(width, fillsArea: true),
            _ => false,
        };
        if (motion.Active && width != motion.Width) motion.Cancel();
        if (mode != motion.Mode)
        {
            if (motion.Mode is { } previous && previous != PanelMode.Narrow && mode != PanelMode.Narrow &&
                width > 0 && motion.Root is { IsLoaded: true } && ChatMotion.AnimationsEnabled)
            {
                motion.Start = motion.Active ? motion.Current : Extent(previous);
                motion.Target = Extent(mode);
                motion.From = previous;
                motion.To = mode;
                motion.Width = width;
                motion.Pending = true;
            }
            else
            {
                motion.Cancel();
            }
            motion.Mode = mode;
        }
        var animating = motion.Active;
        bool Between(PanelMode a, PanelMode b) =>
            animating && (motion.From == a && motion.To == b || motion.From == b && motion.To == a);
        var involvesExpanded = animating && (motion.From == PanelMode.Expanded || motion.To == PanelMode.Expanded);
        // The drawn header keeps the caption-row layout while either end of a transition uses it.
        var visualJoins = animating ? Joins(motion.From) || Joins(motion.To) : joinsTitleRow;
        var lift = visualJoins ? topOffset : 0;
        // A panel that fills the area starts at the window's leading edge, under its start controls.
        var startInset = joinsTitleRow && expanded ? state.TitleRowStartInset : 0;
        // While the panel's leading edge travels under those controls, only the covered part is reserved.
        double StartInsetAt(double extent) =>
            !visualJoins ? 0
            : involvesExpanded ? Math.Max(0, state.TitleRowStartInset - (width - extent))
            : startInset;
        var endInset = visualJoins ? state.TitleRowEndInset : 0;
        // Tabs center in the caption band; the rest of the covered chrome stays header space, never body.
        var captionBand = visualJoins ? state.TitleRowHeight - state.TitleRowCaptionHeight : 0;
        motion.Frame = involvesExpanded && visualJoins
            ? extent =>
            {
                if (tabView.Current is { } view) ReserveTabStripEdges(view, StartInsetAt(extent), endInset);
            }
            : null;
        UseEffect((Func<Action>)(() =>
        {
            state.SetPresentation(presented, narrow, joinsTitleRow);
            return static () => { };
        }), presented, narrow, joinsTitleRow, state);
        var updateVisibility = Props.ConversationVisibilityChanged;
        UseEffect((Func<Action>)(() =>
        {
            updateVisibility?.Invoke(conversationVisible);
            return () => updateVisibility?.Invoke(true);
        }), conversationVisible, updateVisibility);
        UseEffect((Func<Action>)(() =>
        {
            setShowCompact(true);
            return static () => { };
        }), state.OpenVersion);
        void TogglePresented()
        {
            if (presented)
            {
                setShowCompact(false);
                focus.Current?.Restore();
                return;
            }
            state.Engage();
            setShowCompact(true);
        }

        // Reactor pairs native tab items with this array by index and reports no drag reorder, so each
        // item carries its slot. Selection and close resolve the native item; a drag adopts its order.
        string? SlotAt(int index) =>
            tabView.Current is { } view && index >= 0 && index < view.TabItems.Count
                ? SlotOf(view.TabItems[index])
                : index >= 0 && index < tabs.Length ? tabs[index] : null;
        var tabStrip = TabView((int?)Array.IndexOf(tabs, selected), index =>
            {
                if (movePending.Current || tabView.Current is { } view && view.TabItems.Count < tabs.Length) return;
                if (SlotAt(index) is { } slot) state.Select(slot);
            }, tabs.Select(tab => Tab(TabTitle(tab, state),
                    Border(null).IsVisible(false).Set(marker => marker.Tag = tab)) with { IsClosable = true }).ToArray())
            .IsAddTabButtonVisible(false)
            .CanDragTabs(false).CanReorderTabs(true)
            .TabWidthMode(TabViewWidthMode.Equal)
            .Padding(0)
            .Background(Theme.Ref("ChatCanvasBrush"))
            .Resources(resources => resources
                .Set("TabViewItemMaxWidth", TabMaximumWidth)
                .Set("TabViewBorderBrush", Theme.Ref("SubtleFillColorTransparentBrush")))
            .CloseButtonOverlayMode(TabViewCloseButtonOverlayMode.OnPointerOver)
            .TabCloseRequested(index =>
            {
                if (SlotAt(index) is not { } slot) return;
                focus.Current?.BeforeClose(slot);
                state.Close(slot);
                focus.Current?.AfterClose();
            })
            .AutomationName(Text("Tabs"))
            .AutomationId("ConversationPanelTabs")
            .OnMount(control =>
            {
                var view = (TabView)control;
                tabView.Current = view;
                ApplyTabAppearance(view);
                view.TabItemsChanged += adoptNativeOrder;
                state.SetTabStrip(view);
            })
            .OnUnmount(control =>
            {
                var view = (TabView)control;
                view.TabItemsChanged -= adoptNativeOrder;
                foreach (var item in view.TabItems.OfType<TabViewItem>())
                {
                    item.ClearValue(FrameworkElement.StyleProperty);
                    item.IconSource = null;
                }
                tabView.Current = null;
                if (ReferenceEquals(state.TabStrip, control)) state.SetTabStrip(null);
            });

        Element Body(bool shown, Element content, string key) =>
            ChatMotion.Host(Border(content).IsVisible(shown))
                // A tab that becomes the selected one fades its body in; the strip itself moves natively.
                .EnterWhenShown(shown, new System.Numerics.Vector3(0, TabBodyRise, 0), TabBodyRevealMilliseconds,
                    onFirstRender: true)
                .WithKey(key);
        var bodies = tabs.Where(slot => !ChatConversationPanelState.IsBrowserSlot(slot)).Select(slot =>
            Body(slot == selected, slot switch
                {
                    ChatConversationPanelState.SubagentsSlot => Props.Subagents ?? Empty(),
                    ChatConversationPanelState.DashboardSlot => DashboardBody(state.Dashboard, Props.Dashboards),
                    ChatConversationPanelState.FilesSlot => Props.Files ?? Empty(),
                    ChatConversationPanelState.FileSlot => state.File is { } file
                        ? Component<ReactorChatWorkspaceFile, ReactorChatWorkspaceFileProps>(new(file, Props.LoadWorkspaceFile))
                        : TextBlock(Text("Unavailable")).TextWrapping(TextWrapping.Wrap).Margin(16),
                    _ when state.ReaderTabForSlot(slot) is { } reader =>
                        Component<ChatLinkReaderPanel, ChatLinkReaderPanelProps>(
                            new(reader, Props.LinkActions ?? throw new InvalidOperationException(
                                "Reader panels require the current chat link actions."))),
                    _ => state.Details is { } request && state.Resolve(request) is { } entry
                        ? ToolCallCardRenderer.BuildPanelDetails(
                            Props.Timeline ?? new(request.SessionKey, [], false, null), entry,
                            isActive: presented && slot == selected)
                        : TextBlock(Text("Unavailable")).TextWrapping(TextWrapping.Wrap).Margin(16),
                },
                slot switch
                {
                    ChatConversationPanelState.DetailsSlot => state.Details?.ToString() ?? slot,
                    ChatConversationPanelState.DashboardSlot => slot + ":" + state.Dashboard?.SessionKey,
                    ChatConversationPanelState.FileSlot => state.FileBodyKey ?? slot,
                    _ => slot,
                }))
            .ToList();
        // Every Browser tab shares one WebView host: a per-tab body would remount it, and unmounting closes its pages.
        if (tabs.Any(ChatConversationPanelState.IsBrowserSlot))
            bodies.Add(Body(state.BrowserTabForSlot(selected) is not null,
                ChatBrowserWebHostElement.ChatBrowserWebHost()
                    .Set(control => control.Update(
                        state.BrowserTabs.Where(tab => tab.Reader is null).ToArray(),
                        state.SelectedBrowserTabId,
                        state.BrowserProfileId,
                        state.BrowserProfileVerified,
                        id => state.CloseBrowserTab(id),
                        uri => state.OpenBrowser(uri, newTab: true, state.Revision),
                        uri => state.OpenBrowserPopup(uri, state.Revision),
                        (id, uri, title) => state.UpdateBrowserTab(id, uri, title),
                        id => state.CompleteBrowserPopupAssignment(id))),
                "browser"));
        var headerMargin = visualJoins
            ? new Thickness(ChatVisuals.BlockGap + StartInsetAt(motion.Current), 0, endInset, captionBand)
            : new Thickness(ChatVisuals.BlockGap, ChatVisuals.BlockGap, ChatVisuals.BlockGap, 0);
        var panel = Grid([GridSize.Star()], [visualJoins ? GridSize.Px(state.TitleRowHeight) : GridSize.Auto, GridSize.Star()],
                launcher
                    ? TextBlock(Text("Launcher")).FontSize(ChatVisuals.BodySize).FontWeight(Microsoft.UI.Text.FontWeights.SemiBold)
                        .Foreground(Theme.Ref("ChatTextBrush"))
                        .Margin(headerMargin)
                        .VAlign(visualJoins ? VerticalAlignment.Center : VerticalAlignment.Top)
                        .HeadingLevel(Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2)
                        .AutomationId("ConversationPanelLauncherTitle")
                        .Grid(row: 0)
                    : (visualJoins
                        ? tabStrip.VAlign(VerticalAlignment.Center).Margin(0, 0, 0, captionBand)
                        : tabStrip.VAlign(VerticalAlignment.Top).Margin(0))
                        .Set(control =>
                        {
                            var view = (TabView)control;
                            ReserveTabStripEdges(view, StartInsetAt(motion.Current), endInset);
                            ApplyTabAppearance(view);
                        })
                        .Grid(row: 0),
                launcher
                    ? Border(Props.Launcher ?? Empty()).WithKey("panel-launcher").Grid(row: 1)
                    : Grid([GridSize.Star()], [GridSize.Star()], bodies.ToArray()).Grid(row: 1))
            .Background(Theme.Ref("ChatCanvasBrush"))
            .AutomationId("ConversationPanel")
            // A closing panel stays drawn while its column eases shut, but no longer takes input.
            .IsVisible(presented || animating)
            .IsHitTestVisible(!(animating && motion.To == PanelMode.Hidden))
            .Set(control =>
            {
                control.Style = (Style)Application.Current.Resources["ChatCanvasStyle"];
                control.ClearValue(Microsoft.UI.Xaml.Controls.Panel.BackgroundProperty);
                focus.Current?.Update(control, narrow, expanded, presented, TogglePresented);
            });
        // A wide panel arrives and leaves through its column's width. Over a narrow conversation it rises
        // in instead, and closing it there is immediate, so the conversation is never held behind an exit.
        var panelHost = ChatMotion.Host(panel)
            .EnterWhenShown(presented, new System.Numerics.Vector3(0, PanelEnterOffset, 0), PanelEnterMilliseconds,
                animate: narrow);
        // While it opens or closes, the panel keeps its full width and its column reveals it like a slide;
        // the clipped conversation likewise holds still while a panel that fills the area covers it.
        double? panelPin = Between(PanelMode.Hidden, PanelMode.Split) ? state.EffectiveWidth(width)
            : Between(PanelMode.Hidden, PanelMode.Expanded) ? width
            : null;
        double? conversationPin = Between(PanelMode.Split, PanelMode.Expanded)
                ? width - ChatConversationPanelState.DividerWidth - state.EffectiveWidth(width)
            : Between(PanelMode.Hidden, PanelMode.Expanded) ? width
            : null;
        var dividerColumn = animating ? PanelWidthMotion.DividerAt(motion.Current, width)
            : split ? ChatConversationPanelState.DividerWidth : 0;
        var panelColumn = animating ? motion.Current : split ? state.EffectiveWidth(width) : 0;
        var conversationShown = conversationVisible || animating;
        var resize = Button(
                Border(null).Background(Theme.Ref("ControlStrokeColorDefaultBrush")).Width(4).Height(40), () => { })
            .AutomationName(Text("Resize"))
            .HelpText(Text("ResizeHelp"))
            .AutomationId("ConversationPanelResize")
            .ToolTip(Text("Resize"))
            .Resources(ChatVisuals.ToolbarButtonResources)
            .Padding(0).MinWidth(0).Width(ChatConversationPanelState.DividerWidth)
            .IsVisible(split && !animating)
            .OnMount(control => PanelResize.Attach((Button)control, state, () => viewportWidth.Current))
            .OnUnmount(control => PanelResize.Detach((Button)control));

        var toggleText = presented ? "Back" : "Show";
        return Grid([GridSize.Star(), GridSize.Px(dividerColumn), GridSize.Px(panelColumn)],
                [GridSize.Auto, GridSize.Star()],
                Button(TextBlock(Text(toggleText)), TogglePresented)
                    .AutomationId("ConversationPanelToggle")
                    .AutomationName(Text(toggleText))
                    .IsVisible(open && narrow)
                    .HAlign(HorizontalAlignment.Left).Margin(8)
                    .Grid(row: 0),
                ChatMotion.Host(
                        ChatMotion.Host(Border(Props.Conversation)
                                .AutomationId("ChatConversation")
                                .IsVisible(conversationShown)
                                .Set(control => focus.Current?.SetConversation(control))
                                .OnMount(control => state.SetConversation(control))
                                .OnUnmount(control =>
                                {
                                    if (ReferenceEquals(state.Conversation, control)) state.SetConversation(null);
                                }))
                            .EnterWhenShown(conversationShown, System.Numerics.Vector3.Zero, ConversationRevealMilliseconds,
                                animate: narrow))
                    .Set(control => Pin(control, conversationPin))
                    .WithKey("chat-conversation")
                    .Grid(row: 1),
                Border(Empty()).Width(1)
                    .Background(Theme.Ref("DividerStrokeColorDefaultBrush"))
                    .HAlign(HorizontalAlignment.Center).VAlign(VerticalAlignment.Stretch)
                    .Margin(0, -lift, 0, 0)
                    .IsHitTestVisible(false)
                    .AccessibilityView(Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw)
                    .AutomationId("ConversationPanelDivider")
                    .IsVisible(split || animating)
                    .WithKey("conversation-panel-divider")
                    .Grid(column: 1, row: 1),
                resize.Grid(column: 1, row: 1),
                ChatMotion.Host(panelHost)
                    .Set(control => Pin(control, panelPin))
                    .Margin(0, -lift, 0, 0)
                    .WithKey("conversation-panel")
                    .Grid(column: split || animating ? 2 : 0, row: 1))
            .Set(control =>
            {
                var root = (Grid)control;
                motion.Root = root;
                // Reactor skips columns it declared unchanged, so widths a finished motion drew are restored here.
                if (root.ColumnDefinitions.Count == 3)
                {
                    root.ColumnDefinitions[1].Width = new GridLength(dividerColumn);
                    root.ColumnDefinitions[2].Width = new GridLength(panelColumn);
                }
                if (motion.Pending)
                    motion.Run(() => setSettled(++motion.Generation));
            })
            .OnMount(control =>
            {
                ChatVisuals.Observe(control, setWidth);
                focus.Current = new PanelInteraction((Grid)control, state,
                    index => tabView.Current is { } view && index >= 0 && index < view.TabItems.Count
                        ? view.TabItems[index] as Control : null);
                var root = (FrameworkElement)control;
                layoutWatch.Current = (_, _) =>
                {
                    if (!root.IsLoaded || root.XamlRoot is null) return;
                    double y;
                    try { y = root.TransformToVisual(null).TransformPoint(default).Y; }
                    catch (ArgumentException) { return; }
                    if (Math.Abs(y - topOffsetRef.Current) < 0.5) return;
                    topOffsetRef.Current = y;
                    setTopOffset(y);
                };
                root.EffectiveViewportChanged += layoutWatch.Current;
            })
            .OnUnmount(control =>
            {
                motion.Cancel();
                motion.Root = null;
                motion.Frame = null;
                ChatVisuals.StopObserving(control);
                if (layoutWatch.Current is { } watch) ((FrameworkElement)control).EffectiveViewportChanged -= watch;
                layoutWatch.Current = null;
                focus.Current?.Dispose();
                focus.Current = null;
                state.SetPresentation(false, false);
            });
    }

    private static string Text(string name) => LocalizationHelper.GetString("Chat_Panel_" + name);

    // Holds a moving element at its resting width at the start of its column, so the column clips it
    // instead of reflowing it every frame.
    private static void Pin(FrameworkElement control, double? width)
    {
        if (width is { } pinned)
        {
            control.Width = Math.Max(0, pinned);
            control.HorizontalAlignment = HorizontalAlignment.Left;
            return;
        }
        control.ClearValue(FrameworkElement.WidthProperty);
        control.ClearValue(FrameworkElement.HorizontalAlignmentProperty);
    }

    /// <summary>
    /// Eases the panel column between two <see cref="PanelMode"/> extents, writing the divider and panel
    /// columns natively each frame. Render records a pending change; the root grid starts it once applied.
    /// </summary>
    private sealed class PanelWidthMotion
    {
        private OpenClawTray.Windows.WorkspacePaneAnimator? _animator;

        internal Grid? Root { get; set; }
        internal PanelMode? Mode { get; set; }
        internal PanelMode From { get; set; }
        internal PanelMode To { get; set; }
        internal double Start { get; set; }
        internal double Target { get; set; }
        /// <summary>Area width the extents were measured at; a resize cancels the motion.</summary>
        internal double Width { get; set; }
        internal bool Pending { get; set; }
        internal long Generation { get; set; }
        /// <summary>Per-frame header update for a panel whose leading edge passes the caption-row start controls.</summary>
        internal Action<double>? Frame { get; set; }

        private bool Running => _animator?.IsRunning == true;
        internal bool Active => Pending || Running;
        internal double Current => !Pending && Running ? _animator!.Current : Start;

        internal void Cancel()
        {
            _animator?.Cancel();
            Pending = false;
        }

        internal void Run(Action completed)
        {
            Pending = false;
            (_animator ??= new(Apply)).Run(Start, Target, completed);
        }

        private void Apply(double extent)
        {
            if (Root is not { ColumnDefinitions.Count: 3 } root) return;
            root.ColumnDefinitions[1].Width = new GridLength(DividerAt(extent, Width));
            root.ColumnDefinitions[2].Width = new GridLength(extent);
            Frame?.Invoke(extent);
        }

        /// <summary>The divider column narrows to nothing as the panel column nears either edge.</summary>
        internal static double DividerAt(double extent, double width) =>
            Math.Clamp(Math.Min(extent, width - extent), 0, ChatConversationPanelState.DividerWidth);
    }

    /// <summary>
    /// Keeps tabs clear of window controls in the caption row while the strip's bottom line
    /// still spans the panel: the native header and footer slots take the reserved widths.
    /// </summary>
    private static void ReserveTabStripEdges(TabView view, double start, double end)
    {
        Reserve(Microsoft.UI.Xaml.Controls.TabView.TabStripHeaderProperty, start);
        Reserve(Microsoft.UI.Xaml.Controls.TabView.TabStripFooterProperty, end);

        void Reserve(DependencyProperty slot, double width)
        {
            if (width <= 0)
            {
                view.ClearValue(slot);
                return;
            }
            if (view.GetValue(slot) is not Border spacer)
                view.SetValue(slot, spacer = new Border { IsHitTestVisible = false });
            spacer.Width = width;
        }
    }

    private static string? SlotOf(object item) =>
        item is TabViewItem { Content: FrameworkElement { Tag: string slot } } ? slot : null;

    private static void ApplyTabAppearance(TabView view)
    {
        var style = (Style)Application.Current.Resources["ChatPanelTabStyle"];
        foreach (var item in view.TabItems.OfType<TabViewItem>())
        {
            item.Style = style;
            item.MaxWidth = TabMaximumWidth;
            var glyph = SlotOf(item) switch
            {
                ChatConversationPanelState.SubagentsSlot => FluentIconCatalog.Subagent,
                ChatConversationPanelState.DashboardSlot => FluentIconCatalog.DashboardView,
                ChatConversationPanelState.FilesSlot => FluentIconCatalog.Folder,
                ChatConversationPanelState.FileSlot => FluentIconCatalog.Document,
                var slot when slot is not null && (ChatConversationPanelState.IsBrowserSlot(slot) ||
                    ChatConversationPanelState.IsReaderSlot(slot)) => FluentIconCatalog.Browser,
                _ => FluentIconCatalog.Terminal,
            };
            if (item.IconSource is not FontIconSource icon || icon.Glyph != glyph)
                item.IconSource = new FontIconSource
                {
                    Glyph = glyph,
                    FontFamily = FluentIconCatalog.SymbolThemeFontFamily,
                    FontSize = 16,
                };
        }
    }

    private static string TabTitle(string slot, ChatConversationPanelState state)
    {
        if (state.ReaderTabForSlot(slot) is { } reader)
            return reader.Title ?? reader.Reader?.Label ?? Text("Browser");
        if (state.BrowserTabForSlot(slot) is { } browser)
            return string.IsNullOrWhiteSpace(browser.Title) ? browser.Uri.Host : browser.Title;
        return slot switch
        {
            ChatConversationPanelState.SubagentsSlot => LocalizationHelper.GetString("Chat_Subagents_Title"),
            ChatConversationPanelState.DashboardSlot => Text("Dashboard"),
            ChatConversationPanelState.FilesSlot => LocalizationHelper.GetString("Chat_Files_Title"),
            ChatConversationPanelState.FileSlot => state.File is { } file &&
                NativeToolProjector.SanitizeToolDisplayValue(file.Name) is { Length: > 0 } name ? name : Text("File"),
            _ => Text("Details"),
        };
    }

    // The board view owns loading, access and disconnected states once a client exists.
    private static Element DashboardBody(BoardSessionTarget? target, DashboardsPageState? dashboards) =>
        target is null || dashboards is null ? Empty()
        : dashboards.Client is { } client
            ? Component<ReactorBoardView, BoardViewProps>(
                new(dashboards, client, target, dashboards.ConnectionRevision, Embedded: true))
            : DashboardsStates.Disconnected(dashboards);

    private sealed class PanelInteraction : IDisposable
    {
        // Low-priority dispatcher passes allowed for a newly presented focus target to load.
        private const int FocusAttempts = 4;
        private readonly Grid _root;
        private readonly ChatConversationPanelState _state;
        private readonly Func<int, Control?> _tabAt;
        private readonly TypedEventHandler<UIElement, GettingFocusEventArgs> _redirectClosingFocus;
        private FrameworkElement? _panel;
        private FrameworkElement? _conversation;
        private Control? _opener;
        private string? _openerId;
        private string? _selected;
        private bool _presented;
        private bool _narrow;
        private bool _expanded;
        private Action? _toggle;
        private long _focusRevision;
        private long _openVersion;
        private long _closeRevision;
        private bool _closing;
        private EventHandler<object>? _pendingLayout;

        internal PanelInteraction(Grid root, ChatConversationPanelState state, Func<int, Control?> tabAt)
        {
            _root = root;
            _state = state;
            _tabAt = tabAt;
            _redirectClosingFocus = RedirectClosingFocus;
            root.AddHandler(UIElement.GettingFocusEvent, _redirectClosingFocus, true);
            root.KeyDown += KeyDown;
            state.Changed += CaptureOpener;
        }

        private void CaptureOpener()
        {
            if (_state.IsOpen && _state.OpenVersion != _openVersion &&
                _root.XamlRoot is { } root &&
                FocusManager.GetFocusedElement(root) is Control opener &&
                (_panel is null || !IsWithin(opener, _panel)))
            {
                _opener = opener;
                _openerId = Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(opener);
            }
        }

        internal void SetConversation(FrameworkElement conversation) => _conversation = conversation;

        internal void Update(FrameworkElement panel, bool narrow, bool expanded, bool presented, Action toggle)
        {
            _panel = panel;
            _narrow = narrow;
            _expanded = expanded;
            _toggle = toggle;
            if (presented && !_state.Passive &&
                (!_presented || _selected != _state.Selected || _openVersion != _state.OpenVersion))
            {
                QueueSelectedTabFocus(panel);
            }
            _presented = presented;
            _selected = _state.Selected;
            _openVersion = _state.OpenVersion;
            panel.TabFocusNavigation = KeyboardNavigationMode.Local;
            _root.TabFocusNavigation = narrow && presented ? KeyboardNavigationMode.Cycle : KeyboardNavigationMode.Local;
        }

        private void QueueFocus(Func<Control?> target, Func<Control?>? fallback = null, bool awaitTarget = false)
        {
            var revision = ++_focusRevision;
            var generation = _state.Revision;
            DetachPendingLayout();
            bool Current() => revision == _focusRevision && generation == _state.Revision && _root.IsLoaded;
            void Attempt(int remaining) => _root.DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (!Current()) return;
                    var control = target();
                    if (TryFocus(control)) return;
                    // A newly presented tab item can load a layout pass after the panel; retry before falling back.
                    if (remaining > 1) Attempt(remaining - 1);
                    // On a slow layout pass the selected tab can exist without being focusable yet. Moving focus to the
                    // fallback would leave the requested tab unfocused, so wait for the layout that makes it focusable.
                    else if (awaitTarget && control is not null) FocusWhenUsable(target, Current);
                    else TryFocus(fallback?.Invoke());
                });
            Attempt(FocusAttempts);
        }

        private void QueueSelectedTabFocus(FrameworkElement panel) =>
            QueueFocus(SelectedTab, () => FocusManager.FindFirstFocusableElement(panel) as Control, awaitTarget: true);

        /// <summary>
        /// Focuses <paramref name="target"/> after the layout pass that makes it focusable. A newer focus request,
        /// a panel state change, keyboard focus the user moves meanwhile, or disposal cancels the wait.
        /// </summary>
        private void FocusWhenUsable(Func<Control?> target, Func<bool> current)
        {
            var focusedBefore = _root.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) : null;
            var requested = _state.Selected;
            // Closing the requested tab can select another one passively, without a revision change.
            bool Pending() => current() && _presented && !_state.Passive && _state.Selected == requested;
            void LayoutUpdated(object? sender, object args)
            {
                if (!Pending())
                {
                    DetachPendingLayout();
                    return;
                }
                if (!IsUsable(target())) return;
                DetachPendingLayout();
                // Focusing from inside a layout callback would start another layout; apply it on the next pass.
                _root.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (Pending() && _root.XamlRoot is { } xamlRoot &&
                        ReferenceEquals(FocusManager.GetFocusedElement(xamlRoot), focusedBefore))
                        TryFocus(target());
                });
            }
            _root.LayoutUpdated += LayoutUpdated;
            _pendingLayout = LayoutUpdated;
        }

        private void DetachPendingLayout()
        {
            if (_pendingLayout is { } handler) _root.LayoutUpdated -= handler;
            _pendingLayout = null;
        }

        private bool TryFocus(Control? control) => IsUsable(control) && control!.Focus(FocusState.Programmatic);

        private bool IsUsable(Control? control)
        {
            if (control is not { IsLoaded: true, IsEnabled: true } || control.XamlRoot != _root.XamlRoot)
                return false;
            for (DependencyObject? element = control; element is not null; element = VisualTreeHelper.GetParent(element))
            {
                if (element is UIElement { Visibility: Visibility.Collapsed }) return false;
                // Collapsing Expander content stays visible until its animation ends.
                if (element is Expander { IsExpanded: false, Content: DependencyObject content } &&
                    IsWithin(control, content)) return false;
            }
            return true;
        }

        internal void Restore() => QueueFocus(OpenerTarget, ConversationTarget);

        private Control? OpenerTarget() =>
            _opener is { } opener &&
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(opener) == _openerId
                ? opener : null;

        private Control? SelectedTab() =>
            _state.Selected is { } slot && _state.Tabs.ToList().IndexOf(slot) is >= 0 and var index ? _tabAt(index) : null;

        private Control? ConversationTarget() =>
            _conversation is { } conversation ? FocusManager.FindFirstFocusableElement(conversation) as Control : null;

        /// <summary>
        /// Removing a focused tab item lets WinUI choose the next focus target, which can be a transcript
        /// row whose bring-into-view moves the parent's reading position. Before closing, move focus to the
        /// tab that will be selected next, or to the opener when the last tab closes. Because
        /// that move can be refused while the tab strip is handling the close, automatic focus that still
        /// reaches the conversation during the close is redirected (see <see cref="RedirectClosingFocus"/>).
        /// </summary>
        internal void BeforeClose(string slot)
        {
            var index = _state.Tabs.ToList().IndexOf(slot);
            if (index < 0 || _panel is not { } panel || _root.XamlRoot is not { } root)
                return;
            var focused = FocusManager.GetFocusedElement(root) as DependencyObject;
            // No focus counts as at risk: WinUI assigns one when the focused item disappears.
            var closingFocus = focused is null ||
                _tabAt(index) is { } closingTab && IsWithin(focused, closingTab) ||
                slot == _state.Selected && IsWithin(focused, panel);
            if (!closingFocus) return;
            if (_state.Tabs.Count == 1)
                TryFocus(OpenerTarget());
            else if ((slot == _state.Selected
                    ? _state.Tabs[index + 1 < _state.Tabs.Count ? index + 1 : index - 1]
                    : _state.Selected) is { } next)
                TryFocus(_tabAt(_state.Tabs.ToList().IndexOf(next)));
            var closing = ++_closeRevision;
            _closing = true;
            // Two low-priority passes outlast the render that removes the tab item.
            _root.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                _root.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (closing == _closeRevision) _closing = false;
                }));
        }

        private void RedirectClosingFocus(UIElement sender, GettingFocusEventArgs args)
        {
            if (!_closing || _conversation is not { } conversation ||
                args.NewFocusedElement is not DependencyObject target || !IsWithin(target, conversation))
                return;
            var replacement = _state.Selected is null ? OpenerTarget() : SelectedTab();
            if (ReferenceEquals(replacement, target)) return;
            if (!IsUsable(replacement) || !args.TrySetNewFocusedElement(replacement))
                args.TryCancel();
        }

        internal void AfterClose()
        {
            if (_state.Selected is null) Restore();
        }

        private void KeyDown(object sender, KeyRoutedEventArgs args)
        {
            if (!_state.IsOpen || _root.XamlRoot is not { } root) return;
            var within = _panel is { } panel && IsWithin(FocusManager.GetFocusedElement(root) as DependencyObject, panel);
            if (args.Key == VirtualKey.Escape && (within || _narrow && _presented))
            {
                if (_state.Selected is { } selected)
                {
                    BeforeClose(selected);
                    _state.Close(selected);
                }
                else
                {
                    _state.Hide();
                }
                AfterClose();
                args.Handled = true;
            }
            else if (args.Key == VirtualKey.F6)
            {
                if (_narrow) _toggle?.Invoke();
                // Leaving a panel that fills the area restores the split so the conversation can take focus.
                else if (_expanded && within) _state.ToggleExpanded();
                if (within) Restore();
                else if (_panel is { } current)
                    QueueSelectedTabFocus(current);
                args.Handled = true;
            }
        }

        private static bool IsWithin(DependencyObject? element, DependencyObject parent)
        {
            for (; element is not null; element = VisualTreeHelper.GetParent(element))
                if (ReferenceEquals(element, parent)) return true;
            return false;
        }

        public void Dispose()
        {
            _focusRevision++;
            DetachPendingLayout();
            _closing = false;
            _root.RemoveHandler(UIElement.GettingFocusEvent, _redirectClosingFocus);
            _root.KeyDown -= KeyDown;
            _state.Changed -= CaptureOpener;
            _opener = null;
            _conversation = null;
        }
    }

    private sealed class PanelResize
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Button, PanelResize> Bindings = new();
        private readonly Button _button;
        private readonly ChatConversationPanelState _state;
        private readonly Func<double> _viewportWidth;
        private readonly PointerEventHandler _pressed;
        private readonly PointerEventHandler _moved;
        private readonly PointerEventHandler _released;
        private double? _origin;
        private double _width;
        private PanelResize(Button button, ChatConversationPanelState state, Func<double> viewportWidth)
        {
            _button = button;
            _state = state;
            _viewportWidth = viewportWidth;
            _pressed = Pressed;
            _moved = Moved;
            _released = Released;
            button.AddHandler(UIElement.PointerPressedEvent, _pressed, true);
            button.AddHandler(UIElement.PointerMovedEvent, _moved, true);
            button.AddHandler(UIElement.PointerReleasedEvent, _released, true);
            button.AddHandler(UIElement.PointerCaptureLostEvent, _released, true);
            button.AddHandler(UIElement.PointerCanceledEvent, _released, true);
            button.KeyDown += KeyDown;
        }
        internal static void Attach(Button button, ChatConversationPanelState state, Func<double> viewportWidth) =>
            Bindings.Add(button, new(button, state, viewportWidth));
        internal static void Detach(Button button)
        {
            if (!Bindings.TryGetValue(button, out var binding)) return;
            button.RemoveHandler(UIElement.PointerPressedEvent, binding._pressed);
            button.RemoveHandler(UIElement.PointerMovedEvent, binding._moved);
            button.RemoveHandler(UIElement.PointerReleasedEvent, binding._released);
            button.RemoveHandler(UIElement.PointerCaptureLostEvent, binding._released);
            button.RemoveHandler(UIElement.PointerCanceledEvent, binding._released);
            button.KeyDown -= binding.KeyDown;
            button.ReleasePointerCaptures();
            Bindings.Remove(button);
        }
        private int Direction => _button.FlowDirection == FlowDirection.RightToLeft ? -1 : 1;
        private void Pressed(object sender, PointerRoutedEventArgs args)
        {
            if (!args.GetCurrentPoint(_button).Properties.IsLeftButtonPressed) return;
            _origin = args.GetCurrentPoint(null).Position.X;
            _width = _state.EffectiveWidth(_viewportWidth());
            _button.CapturePointer(args.Pointer);
            args.Handled = true;
        }
        private void Moved(object sender, PointerRoutedEventArgs args)
        {
            if (_origin is { } origin)
                Resize(_width + Direction * (origin - args.GetCurrentPoint(null).Position.X));
        }
        private void Released(object sender, PointerRoutedEventArgs args)
        {
            _origin = null;
            _button.ReleasePointerCapture(args.Pointer);
        }
        private void KeyDown(object sender, KeyRoutedEventArgs args)
        {
            var currentWidth = _state.EffectiveWidth(_viewportWidth());
            var width = args.Key switch
            {
                VirtualKey.Left => currentWidth + Direction * ChatConversationPanelState.ResizeStep,
                VirtualKey.Right => currentWidth - Direction * ChatConversationPanelState.ResizeStep,
                VirtualKey.Home => ChatConversationPanelState.MinimumPanelWidth,
                VirtualKey.End => ChatConversationPanelState.MaximumWidthForViewport(_viewportWidth()),
                _ => (double?)null
            };
            if (width is null) return;
            Resize(width.Value);
            args.Handled = true;
        }
        private void Resize(double width) =>
            _state.Resize(width, ChatConversationPanelState.MaximumWidthForViewport(_viewportWidth()));
    }
}
