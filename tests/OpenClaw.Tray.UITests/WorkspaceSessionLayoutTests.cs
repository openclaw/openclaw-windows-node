using System.Runtime.InteropServices.WindowsRuntime;
using System.Xml.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using OpenClaw.Shared;
using OpenClawTray.Chat;
using OpenClawTray.Controls;
using OpenClawTray.Helpers;
using OpenClawTray.Presentation;
using OpenClawTray.Services;
using OpenClawTray.Windows;
using Windows.Foundation;

namespace OpenClaw.Tray.UITests;

[Collection(UICollection.Name)]
public sealed class WorkspaceSessionLayoutTests(UIThreadFixture ui)
{
    private static Brush TitleInk(TextBlock title) => Assert.IsType<Run>(Assert.Single(title.Inlines)).Foreground;

    [Theory]
    [InlineData(ElementTheme.Light)]
    [InlineData(ElementTheme.Dark)]
    public async Task CustomizePencil_FitsInsideNativeButtonWithRoundingRoom(ElementTheme theme)
    {
        var root = Environment.GetEnvironmentVariable("OPENCLAW_REPO_ROOT")
            ?? throw new InvalidOperationException("OPENCLAW_REPO_ROOT is required for production markup proof.");
        var document = XDocument.Load(System.IO.Path.Combine(root, "src", "OpenClaw.Tray.WinUI", "Windows", "WorkspaceWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var markup = new XElement(document.Descendants().Single(element =>
            (string?)element.Attribute(x + "Name") == "PagesCustomizeButton"));
        markup.Attribute(x + "Uid")!.Remove();
        markup.Elements().Single(element => element.Name.LocalName == "Button.Flyout").Remove();
        markup.SetAttributeValue(XNamespace.Xmlns + "x", x.NamespaceName);

        await ui.RunOnUIAsync(async () =>
        {
            var button = Assert.IsType<Button>(XamlReader.Load(markup.ToString()));
            button.RequestedTheme = theme;
            var viewport = Assert.IsType<Viewbox>(button.Content);
            var icon = Assert.IsType<SymbolIcon>(viewport.Child);
            var reference = new SymbolIcon { Symbol = Symbol.Edit };
            ui.Container.Children.Add(button);
            try
            {
                await ui.YieldToRenderAsync();
                button.UpdateLayout();
                reference.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var size = reference.DesiredSize;
                var roundingRoom = 2 / button.XamlRoot.RasterizationScale;
                var contentWidth = button.ActualWidth - button.Padding.Left - button.Padding.Right
                    - button.BorderThickness.Left - button.BorderThickness.Right;
                Assert.InRange(viewport.ActualWidth, 11.9, 12.1);
                Assert.InRange(viewport.ActualHeight, 11.9, 12.1);
                Assert.True(contentWidth >= viewport.ActualWidth + roundingRoom,
                    $"Icon viewport {viewport.ActualWidth} plus rounding room {roundingRoom} exceeds content width {contentWidth}; padding={button.Padding}.");
                Assert.InRange(button.ActualWidth, 39, 41);
                Assert.InRange(button.ActualHeight, 35, 37);
                Assert.Equal(Symbol.Edit, icon.Symbol);
                var bounds = icon.TransformToVisual(button).TransformBounds(new Rect(0, 0, size.Width, size.Height));
                Assert.InRange(bounds.Width, 11.9, 12.1);
                Assert.InRange(bounds.Height, 11.9, 12.1);
                Assert.True(bounds.Left >= button.BorderThickness.Left && bounds.Top >= button.BorderThickness.Top);
                Assert.True(bounds.Right <= button.ActualWidth - button.BorderThickness.Right &&
                    bounds.Bottom <= button.ActualHeight - button.BorderThickness.Bottom);
            }
            finally { ui.Container.Children.Remove(button); }
        });
    }

    [Theory]
    [InlineData("Windows\\WorkspaceWindow.xaml", "CollapsePaneButton")]
    [InlineData("Windows\\WorkspaceWindow.xaml", "ReopenPaneButton")]
    [InlineData("Controls\\SettingsShellView.xaml", "NavPaneToggleButton")]
    public async Task PaneToggle_LeavesRoundingRoomAroundUnconstrainedGlyph(string file, string name)
    {
        var root = Environment.GetEnvironmentVariable("OPENCLAW_REPO_ROOT")
            ?? throw new InvalidOperationException("OPENCLAW_REPO_ROOT is required for production markup proof.");
        var document = XDocument.Load(System.IO.Path.Combine(root, "src", "OpenClaw.Tray.WinUI", file));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var markup = new XElement(document.Descendants().Single(element => (string?)element.Attribute(x + "Name") == name));
        // Mount the production control without its window event handler or localized tooltip.
        markup.Attribute("Click")!.Remove();
        markup.Attribute(x + "Uid")!.Remove();
        markup.SetAttributeValue("Visibility", "Visible");
        markup.SetAttributeValue(XNamespace.Xmlns + "x", x.NamespaceName);

        await ui.RunOnUIAsync(async () =>
        {
            var button = Assert.IsType<Button>(XamlReader.Load(markup.ToString()));
            var icon = Assert.IsType<FontIcon>(button.Content);
            var reference = new FontIcon
            {
                Glyph = icon.Glyph,
                FontFamily = icon.FontFamily,
                FontSize = icon.FontSize,
                IsTextScaleFactorEnabled = icon.IsTextScaleFactorEnabled
            };
            ui.Container.Children.Add(button);
            ui.Container.Children.Add(reference);
            try
            {
                await ui.YieldToRenderAsync();
                foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
                {
                    button.RequestedTheme = theme;
                    button.UpdateLayout();
                    reference.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    var size = reference.DesiredSize;
                    Assert.True(size.Width > 0 && size.Height > 0);
                    Assert.InRange(button.ActualWidth, 39, 41);
                    Assert.InRange(button.ActualHeight, 39, 41);
                    var contentWidth = button.ActualWidth - button.Padding.Left - button.Padding.Right
                        - button.BorderThickness.Left - button.BorderThickness.Right;
                    // Leave a physical pixel on each side for fractional-DPI layout rounding.
                    var roundingRoom = 2 / button.XamlRoot.RasterizationScale;
                    Assert.True(contentWidth >= size.Width + roundingRoom,
                        $"Glyph width {size.Width} has no rounding room in content width {contentWidth} at raster scale {button.XamlRoot.RasterizationScale}.");
                    Assert.True(icon.ActualWidth >= size.Width,
                        $"Glyph width {size.Width} was clipped to {icon.ActualWidth} at raster scale {button.XamlRoot.RasterizationScale}.");
                    Assert.True(icon.ActualHeight >= size.Height,
                        $"Glyph height {size.Height} was clipped to {icon.ActualHeight}.");
                    var bounds = icon.TransformToVisual(button).TransformBounds(new Rect(0, 0, size.Width, size.Height));
                    Assert.True(bounds.Left >= 0 && bounds.Top >= 0 &&
                        bounds.Right <= button.ActualWidth && bounds.Bottom <= button.ActualHeight);
                }
            }
            finally
            {
                ui.Container.Children.Remove(button);
                ui.Container.Children.Remove(reference);
            }
        });
    }

    [Theory]
    [InlineData(ElementTheme.Light)]
    [InlineData(ElementTheme.Dark)]
    public async Task SessionTitlesShareOneLeadingEdgeRegardlessOfStatusOrPin(ElementTheme theme)
    {
        await ui.RunOnUIAsync(() =>
        {
            var idle = new WorkspaceSession("agent:test:row", "Session name", "test");
            double? firstLeft = null;
            foreach (var row in new[] { idle, idle with { IsPinned = true }, idle with { IsWorking = true },
                idle with { IsUnread = true }, idle with { IsPinned = true, IsAwaitingAnswer = true },
                idle with { HasRunError = true }, idle with { Icon = "book", IsWorking = true } })
            {
                var grid = WorkspaceWindow.BuildSessionContent(row);
                grid.RequestedTheme = theme;
                ui.Container.Children.Add(grid);
                try
                {
                    grid.Measure(new Size(200, 40));
                    grid.Arrange(new Rect(0, 0, 200, 40));
                    grid.UpdateLayout();
                    var title = Assert.Single(grid.Children.OfType<TextBlock>());
                    var left = title.TransformToVisual(grid).TransformPoint(new Point()).X;
                    firstLeft ??= left;
                    Assert.Equal(firstLeft.Value, left);
                    Assert.InRange(left, 27, 29); // Web lead (20) + gap (8), with DPI rounding.
                }
                finally { ui.Container.Children.Remove(grid); }
            }
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LongTitlesLeaveRoomForBusyOrUnreadStatus(bool pinned, bool working)
    {
        await ui.RunOnUIAsync(() =>
        {
            var session = new WorkspaceSession("agent:test:long", new string('W', 240), "test",
                IsPinned: pinned, IsUnread: true, IsWorking: working);
            var grid = WorkspaceWindow.BuildSessionContent(session);
            grid.Width = 200;
            ui.Container.Children.Add(grid);
            try
            {
                grid.Measure(new Size(200, 40));
                grid.Arrange(new Rect(0, 0, 200, 40));
                grid.UpdateLayout();
                var title = Assert.Single(grid.Children.OfType<TextBlock>());
                Assert.Equal(new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast
                    ? TextTrimming.CharacterEllipsis : TextTrimming.Clip, title.TextTrimming);
                var status = Assert.Single(grid.Children.OfType<FrameworkElement>(), child => Grid.GetColumn(child) == 0);
                var titleLeft = title.TransformToVisual(grid).TransformPoint(new Point()).X;
                var statusLeft = status.TransformToVisual(grid).TransformPoint(new Point()).X;
                Assert.InRange(title.ActualWidth, 1, 185);
                Assert.True(statusLeft + status.ActualWidth <= titleLeft);
                Assert.InRange(titleLeft + title.ActualWidth, 1, 200);
                Assert.True(status.ActualWidth > 0);
            }
            finally
            {
                ui.Container.Children.Remove(grid);
            }
        });
    }

    [Theory]
    [InlineData(ElementTheme.Light)]
    [InlineData(ElementTheme.Dark)]
    public async Task OverflowingTitlesFadeOutWhileShortTitlesKeepTheirColor(ElementTheme theme)
    {
        var highContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        await ui.RunOnUIAsync(async () =>
        {
            var host = new StackPanel { Width = 200, RequestedTheme = theme };
            var rows = new[] { "Short", new string('W', 240) }
                .Select(text => WorkspaceWindow.BuildSessionContent(new WorkspaceSession($"agent:test:{text.Length}", text, "test")))
                .ToArray();
            foreach (var row in rows)
                host.Children.Add(row);
            ui.Container.Children.Add(host);
            try
            {
                var titles = rows.Select(row => Assert.Single(row.Children.OfType<TextBlock>())).ToArray();
                if (highContrast)
                {
                    // High contrast keeps an explicit system ellipsis instead of a fade.
                    Assert.All(titles, title => Assert.Equal(TextTrimming.CharacterEllipsis, title.TextTrimming));
                    return;
                }
                await TestSupport.WaitForRenderedConditionAsync(() => titles.All(t => t.IsLoaded && t.ActualWidth > 0) &&
                    TitleInk(titles[0]) is SolidColorBrush && TitleInk(titles[1]) is LinearGradientBrush, "short and overflowing title ink");
                var plain = Assert.IsType<SolidColorBrush>(TitleInk(titles[0])).Color;
                var fade = Assert.IsType<LinearGradientBrush>(TitleInk(titles[1]));
                Assert.Equal(BrushMappingMode.Absolute, fade.MappingMode);
                Assert.Equal(titles[1].ActualWidth * titles[1].XamlRoot.RasterizationScale, fade.EndPoint.X, 3);
                Assert.Equal(3, fade.GradientStops.Count);
                Assert.Equal(plain, fade.GradientStops[0].Color);
                Assert.Equal(plain, fade.GradientStops[1].Color);
                Assert.Equal(1 - TitleFade.FadeWidth / titles[1].ActualWidth, fade.GradientStops[1].Offset, 3);
                Assert.Equal(0, fade.GradientStops[2].Color.A);
                Assert.Equal(1, fade.GradientStops[2].Offset);
            }
            finally { ui.Container.Children.Remove(host); }
        });
    }

    [Fact]
    public async Task MountedTitleTracksContrastChangesWithoutAResize()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var original = ChatThemeChanges.IsHighContrast;
            var highContrast = false;
            ChatThemeChanges.IsHighContrast = () => highContrast;
            var row = WorkspaceWindow.BuildSessionContent(new("agent:test:contrast", new string('W', 120), "test"));
            row.Width = 180;
            var title = row.Children.OfType<TextBlock>().Single();
            try
            {
                ui.Container.Children.Add(row);
                await TestSupport.WaitForRenderedConditionAsync(() => title.IsLoaded && TitleInk(title) is LinearGradientBrush, "title faded");
                var selectedColor = Microsoft.UI.Colors.OrangeRed;
                title.Foreground = new SolidColorBrush(selectedColor);
                await TestSupport.WaitForRenderedConditionAsync(() => TitleInk(title) is LinearGradientBrush stateInk
                    && stateInk.GradientStops[0].Color == selectedColor, "fade follows the current text color");
                highContrast = true;
                ChatThemeChanges.Refresh();
                await TestSupport.WaitForRenderedConditionAsync(() => title.TextTrimming == TextTrimming.CharacterEllipsis
                    && TitleInk(title) is SolidColorBrush, "contrast removes fade");
                highContrast = false;
                ChatThemeChanges.Refresh();
                await TestSupport.WaitForRenderedConditionAsync(() => title.TextTrimming == TextTrimming.Clip
                    && TitleInk(title) is LinearGradientBrush, "fade restored");
            }
            finally
            {
                ui.Container.Children.Remove(row);
                ChatThemeChanges.IsHighContrast = original;
            }
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("rejected")]
    [InlineData("timeout")]
    public async Task PendingArchiveUndoIsSingleUseAndCannotReplaceANewerNotice(string? failure)
    {
        await ui.RunOnUIAsync(async () =>
        {
            var client = System.Reflection.DispatchProxy.Create<IOperatorGatewayClient, SessionsHubRegressionTests.GatewayProxy>();
            var gateway = (SessionsHubRegressionTests.GatewayProxy)client;
            Func<Task>? visibleUndo = null;
            var messages = new List<string>();
            var notifications = new AppNotificationService();
            var first = new WorkspaceSession("agent:test:first", "First", "test", IsPinned: true);
            var second = new WorkspaceSession("agent:test:second", "Second", "test");
            var menu = new WorkspaceSessionMenuController(() => client, key => new SessionInfo { Key = key, SessionId = key + "-id" },
                () => [], () => null, () => IntPtr.Zero, _ => Task.CompletedTask, _ => { },
                (message, _) => messages.Add(message), (_, ex) => messages.Add(ex.Message),
                showArchiveUndo: (_, undo) => visibleUndo = undo, clearArchiveUndo: () => visibleUndo = null,
                archiveNotifications: notifications);
            await menu.ExecuteRowActionAsync(WorkspaceSessionMenuAction.ToggleArchive, first);
            var old = Assert.IsType<Func<Task>>(visibleUndo);
            Assert.True(menu.OffersArchiveUndo(first.Key));
            Assert.False(menu.OffersArchiveUndo(second.Key));
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gateway.PatchAcknowledgement = hold.Task;
            var pending = old();
            Assert.Null(visibleUndo);
            Assert.False(menu.OffersArchiveUndo(first.Key), "A started Undo is no longer a keyboard focus target.");
            Assert.True(old().IsCompletedSuccessfully, "A second click must not dispatch another pending Undo.");
            Assert.Equal(2, gateway.Patches.Count);
            Assert.False(gateway.Patches[1].Archived.Value);
            Assert.True(gateway.Patches[1].Pinned.Value);
            Assert.Equal(first.Key + "-id", gateway.Patches[1].ExpectedSessionId);

            gateway.PatchAcknowledgement = Task.CompletedTask;
            await menu.ExecuteRowActionAsync(WorkspaceSessionMenuAction.ToggleArchive, second);
            var newer = Assert.IsType<Func<Task>>(visibleUndo);
            Assert.True(menu.OffersArchiveUndo(second.Key));
            if (failure == "timeout") hold.SetException(new TimeoutException());
            else if (failure == "rejected") hold.SetException(new InvalidOperationException("Rejected by fixture"));
            else hold.SetResult();
            await pending;
            Assert.Same(newer, visibleUndo);
            Assert.Empty(messages);
            if (failure is null)
                Assert.Empty(notifications.Snapshot.ActiveNotifications);
            else
            {
                var alert = Assert.Single(notifications.Snapshot.ActiveNotifications);
                Assert.Equal(first.Title, alert.Title);
                Assert.Equal(AppNotificationSeverity.Error, alert.Severity);
                Assert.Equal(failure == "timeout" ? WorkspaceWindow.Text("SessionActionTimedOut")
                    : LocalizationHelper.GetString("SessionsHub_UndoFailed"), alert.Message);
            }
            await newer();
            Assert.Equal(new[] { first.Key, first.Key, second.Key, second.Key }, gateway.PatchKeys);
            Assert.False(gateway.Patches[^1].Archived.Value);
            Assert.False(gateway.Patches[^1].Pinned.IsSpecified);
            Assert.Single(messages);
        });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task KeyboardArchiveFocusesUndoOnlyWhileTheHandoffIsStillCurrent(bool stillCurrent, bool undoLoadsFirst)
    {
        await ui.RunOnUIAsync(async () =>
        {
            var row = new Button { Content = "Archive" };
            var info = new InfoBar { Message = "Archived" };
            var panel = new StackPanel { Children = { new Button { Content = "Home" }, info, row } };
            ui.Container.Children.Add(panel);
            try
            {
                await ui.YieldToRenderAsync();
                Assert.True(row.Focus(FocusState.Keyboard));
                // A fast gateway reply shows Undo and removes the row within one dispatcher turn.
                var undo = new Button { Content = "Undo" };
                info.ActionButton = undo;
                info.IsOpen = true;
                panel.Children.Remove(row);
                Assert.False(undo.IsLoaded);
                // A slow reply finds Undo already loaded, after the user may have moved on.
                if (undoLoadsFirst)
                    await TestSupport.WaitForRenderedConditionAsync(() => undo.IsLoaded, "Undo loads before the reply");

                WorkspaceWindow.FocusWhenLoaded(undo, () => stillCurrent);

                await TestSupport.WaitForRenderedConditionAsync(() => undo.IsLoaded, "Undo loads");
                if (stillCurrent)
                    await TestSupport.WaitForRenderedConditionAsync(
                        () => undo.FocusState == FocusState.Keyboard, "keyboard focus reaches the loaded Undo");
                else
                {
                    await ui.YieldToRenderAsync();
                    Assert.Equal(FocusState.Unfocused, undo.FocusState);
                }
            }
            finally { ui.Container.Children.Remove(panel); }
        });
    }

    [Fact]
    public async Task RemovingTheArchivedRowKeepsKeyboardFocusThatAlreadyMovedToUndo()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var archive = new Button { Content = "Archive" };
            var archived = new NavigationViewItem
            {
                Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { new TextBlock { Text = "Archived" }, archive } },
            };
            var nav = new NavigationView
            {
                PaneDisplayMode = NavigationViewPaneDisplayMode.Left, IsSettingsVisible = false, IsPaneToggleButtonVisible = false,
                IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed, Width = 900, Height = 600,
            };
            // No NavigationViewItemHeader: in this process the first realized header appears to fix the header
            // text style for later ones, and under these test resources that style ignored the app theme font.
            nav.MenuItems.Add(new NavigationViewItem { Content = "Home" });
            nav.MenuItems.Add(archived);
            nav.MenuItems.Add(new NavigationViewItem { Content = "Research" });
            var undo = new Button { Content = "Undo" };
            nav.Content = new InfoBar { Message = "Archived", ActionButton = undo, IsOpen = true };
            ui.Container.Children.Add(nav);
            try
            {
                await TestSupport.WaitForRenderedConditionAsync(
                    () => undo.IsLoaded && archive.IsLoaded && archive.ActualWidth > 0 && archive.Focus(FocusState.Keyboard),
                    "Archive takes keyboard focus");
                // Let NavigationView record the archived row as its focused row.
                await ui.YieldToRenderAsync();
                await ui.YieldToRenderAsync();

                // The Archive continuation focuses Undo, and the sessions reply removes the row in the same turn.
                Assert.True(undo.Focus(FocusState.Keyboard));
                WorkspaceWindow.ReconcileRowsKeepingFocus(nav.XamlRoot, focusedRow =>
                {
                    Assert.Null(focusedRow);
                    return nav.MenuItems.Remove(archived);
                });

                for (var i = 0; i < 3; i++)
                    await ui.YieldToRenderAsync();
                Assert.Same(undo, Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(nav.XamlRoot));
                Assert.Equal(FocusState.Keyboard, undo.FocusState);
            }
            finally { ui.Container.Children.Remove(nav); }
        });
    }

    [Fact]
    public async Task OverflowingTitleInkRunsToTheSlotEdgeBeforeFading()
    {
        if (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast)
            return; // High contrast uses the system ellipsis; covered by the fade test's fallback branch.
        await ui.RunOnUIAsync(async () =>
        {
            var row = WorkspaceWindow.BuildSessionContent(new WorkspaceSession("agent:test:ink", new string('W', 240), "test"));
            var host = new Grid { Width = 200, RequestedTheme = ElementTheme.Light };
            host.Children.Add(row);
            ui.Container.Children.Add(host);
            try
            {
                var title = Assert.Single(row.Children.OfType<TextBlock>());
                await TestSupport.WaitForRenderedConditionAsync(() => title.IsLoaded && title.ActualWidth > 0 &&
                    TitleInk(title) is LinearGradientBrush, "overflowing title is laid out with its fade");
                async Task<(byte[] Pixels, int Width, int Height)> RenderAsync()
                {
                    var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                    await bitmap.RenderAsync(title);
                    return ((await bitmap.GetPixelsAsync()).ToArray(), bitmap.PixelWidth, bitmap.PixelHeight);
                }
                var faded = await RenderAsync();
                // Redraw the same laid-out glyphs solid, so glyph shape and pixel snapping cancel out at any DPI.
                var fade = Assert.IsType<LinearGradientBrush>(TitleInk(title));
                Assert.IsType<Run>(Assert.Single(title.Inlines)).Foreground = new SolidColorBrush(fade.GradientStops[0].Color);
                var solid = await RenderAsync();
                Assert.Equal((faded.Width, faded.Height), (solid.Width, solid.Height));
                // Faded ink relative to solid ink between two DIP offsets: the fade's mean opacity there.
                double Opacity(double fromDip, double toDip)
                {
                    var perDip = solid.Width / title.ActualWidth;
                    long fadedInk = 0, solidInk = 0;
                    for (var x = (int)Math.Round(fromDip * perDip); x < Math.Min(solid.Width, (int)Math.Round(toDip * perDip)); x++)
                        for (var y = 0; y < solid.Height; y++)
                        {
                            fadedInk += faded.Pixels[(y * solid.Width + x) * 4 + 3];
                            solidInk += solid.Pixels[(y * solid.Width + x) * 4 + 3];
                        }
                    Assert.True(solidInk > 0, $"No text ink between {fromDip:F1} and {toDip:F1} DIPs.");
                    return (double)fadedInk / solidInk;
                }
                var fadeStart = title.ActualWidth - TitleFade.FadeWidth;
                var beforeFade = Opacity(0, fadeStart - 2);
                Assert.True(beforeFade > 0.95, $"Text faded before the last {TitleFade.FadeWidth} DIPs: opacity {beforeFade:F2}.");
                // Halfway through the fade the ink is about half strength, so the fade sits on the slot edge at any scale.
                var midFade = Opacity(fadeStart + 6, fadeStart + 10);
                Assert.InRange(midFade, 0.3, 0.7);
                var edge = Opacity(title.ActualWidth - 3, title.ActualWidth);
                Assert.True(edge < 0.25, $"Text not faded at the edge: opacity {edge:F2}.");
            }
            finally { ui.Container.Children.Remove(host); }
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AwaitingAnswerIndicatorTakesPriorityOverRunAndUnread(bool working, bool unread)
    {
        await ui.RunOnUIAsync(() =>
        {
            var session = new WorkspaceSession("agent:test:question", "Waiting session", "test",
                IsUnread: unread, IsWorking: working, IsAwaitingAnswer: true);
            var grid = WorkspaceWindow.BuildSessionContent(session);

            var indicator = Assert.Single(grid.Children.OfType<WorkspaceSessionIndicator>());
            Assert.Equal(Visibility.Visible, ((FrameworkElement)indicator.FindName("WaitingHand")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)indicator.FindName("Ring")).Visibility);
            // With artwork in the slot, unread becomes the web's corner badge rather than the bare dot.
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)indicator.FindName("Unread")).Visibility);
            var badge = (Ellipse)indicator.FindName("UnreadBadge");
            Assert.Equal(unread && !working ? Visibility.Visible : Visibility.Collapsed, badge.Visibility);
            Assert.Equal(HorizontalAlignment.Right, badge.HorizontalAlignment);
            Assert.Equal(VerticalAlignment.Top, badge.VerticalAlignment);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedParentWithWorkingChildShowsAndAnnouncesItsStatus(bool awaitingAnswer)
    {
        await ui.RunOnUIAsync(() =>
        {
            var row = Assert.Single(WorkspaceProjection.Sessions(
                [new SessionInfo { Key = "agent:test:child", HasActiveRun = false, Status = "failed", HasActiveSubagentRun = true }],
                null, new WorkspaceSessionOrder())) with { IsAwaitingAnswer = awaitingAnswer, IsUnread = true };
            var item = new NavigationViewItem();
            WorkspaceWindow.ApplySessionAccessibility(item, row);
            var status = Microsoft.UI.Xaml.Automation.AutomationProperties.GetItemStatus(item);
            // The run hides the unread mark, so the status still announces it.
            var unread = WorkspaceWindow.Text("SessionUnread");
            Assert.Equal(awaitingAnswer ? $"{LocalizationHelper.GetString("Chat_Run_Answer")}, {unread}" :
                $"{LocalizationHelper.GetString("SessionsHub_StoppedWithError")}, {WorkspaceWindow.Text("SessionWorking")}, {unread}", status);

            var indicator = Assert.Single(WorkspaceWindow.BuildSessionContent(row).Children.OfType<WorkspaceSessionIndicator>());
            Visibility Shown(string name) => ((FrameworkElement)indicator.FindName(name)).Visibility;
            Assert.Equal(awaitingAnswer ? Visibility.Visible : Visibility.Collapsed, Shown("WaitingHand"));
            Assert.Equal(awaitingAnswer ? Visibility.Collapsed : Visibility.Visible, Shown("RunError"));
            Assert.Equal(awaitingAnswer ? Visibility.Collapsed : Visibility.Visible, Shown("Ring"));
            Assert.Equal(Visibility.Collapsed, Shown("Unread"));
            Assert.Equal(Visibility.Collapsed, Shown("UnreadBadge"));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkingIndicatorIsAFullAccentCircle(bool aroundGlyph)
    {
        await ui.RunOnUIAsync(async () =>
        {
            var session = new WorkspaceSession("agent:test:busy", "Busy session", "test",
                IsUnread: true, IsWorking: true, Icon: aroundGlyph ? "book" : null);
            var grid = WorkspaceWindow.BuildSessionContent(session);
            ui.Container.Children.Add(grid);
            try
            {
                grid.Measure(new Size(200, 40));
                grid.Arrange(new Rect(0, 0, 200, 40));
                grid.UpdateLayout();
                await ui.YieldToRenderAsync();
                var indicator = Assert.Single(grid.Children.OfType<WorkspaceSessionIndicator>());
                var ring = Assert.IsType<Grid>(indicator.FindName("Ring"));
                var size = aroundGlyph ? 24d : 14d;
                // Layout rounds to whole physical pixels at fractional display scales.
                var pixel = 1 / ring.XamlRoot.RasterizationScale;
                Assert.InRange(ring.ActualWidth, size - pixel, size + pixel);
                Assert.InRange(ring.ActualHeight, size - pixel, size + pixel);
                // The ring may overhang the 20px slot only through negative margins; a larger
                // arranged size would be layout-clipped to the slot.
                var slot = Microsoft.UI.Xaml.Controls.Primitives.LayoutInformation.GetLayoutSlot(ring);
                Assert.True(slot.Width >= ring.ActualWidth + ring.Margin.Left + ring.Margin.Right,
                    $"Ring {ring.ActualWidth} with margin {ring.Margin} is clipped by its {slot.Width} slot.");
                // One complete, opaque stroke: no faint track, partial arc, or rotation.
                var circle = Assert.IsType<Ellipse>(Assert.Single(ring.Children));
                Assert.Equal(1.75, circle.StrokeThickness);
                Assert.Equal(1, circle.Opacity);
                Assert.True(circle.StrokeDashArray is null || circle.StrokeDashArray.Count == 0);
                Assert.Null(circle.RenderTransform as RotateTransform);
                // A running row shows no unread mark.
                Assert.Equal(Visibility.Collapsed, ((FrameworkElement)indicator.FindName("Unread")).Visibility);
                Assert.Equal(Visibility.Collapsed, ((FrameworkElement)indicator.FindName("UnreadBadge")).Visibility);
            }
            finally
            {
                ui.Container.Children.Remove(grid);
            }
        });
    }
    [Theory]
    [InlineData(ElementTheme.Light)]
    [InlineData(ElementTheme.Dark)]
    public async Task RowActionArtworkTakesTheButtonForegroundLikeAGlyph(ElementTheme theme)
    {
        await ui.RunOnUIAsync(async () =>
        {
            var style = (Style)Application.Current.Resources["SubtleButtonStyle"];
            var icon = new SessionStrokeIcon { Kind = SessionStrokeIconKind.Pin, IconSize = 14, StrokeWidth = 1.6 };
            var glyph = new FontIcon { Glyph = "\uE718", FontSize = 14 };
            var host = new StackPanel { RequestedTheme = theme };
            host.Children.Add(new Button { Style = style, Content = icon });
            host.Children.Add(new Button { Style = style, Content = glyph });
            ui.Container.Children.Add(host);
            try
            {
                await WaitForPresenterAsync(icon);
                var expected = Assert.IsType<SolidColorBrush>(glyph.Foreground).Color;
                Assert.Equal(expected, Assert.IsType<SolidColorBrush>(icon.Shape.Stroke).Color);
            }
            finally { ui.Container.Children.Remove(host); }
        });
    }

    [Theory]
    [InlineData(ElementTheme.Light)]
    [InlineData(ElementTheme.Dark)]
    public async Task RowActionsRestAtTheFadedTertiaryTextFill(ElementTheme theme)
    {
        var root = Environment.GetEnvironmentVariable("OPENCLAW_REPO_ROOT")
            ?? throw new InvalidOperationException("OPENCLAW_REPO_ROOT is required for production markup proof.");
        var document = XDocument.Load(System.IO.Path.Combine(root, "src", "OpenClaw.Tray.WinUI", "Windows", "WorkspaceWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var markup = new XElement(document.Descendants().Single(element =>
            (string?)element.Attribute(x + "Key") == "WorkspaceSessionActionButtonStyle"));
        markup.Attribute(x + "Key")!.Remove();
        markup.SetAttributeValue(XNamespace.Xmlns + "x", x.NamespaceName);

        await ui.RunOnUIAsync(async () =>
        {
            var style = Assert.IsType<Style>(XamlReader.Load(markup.ToString()));
            var icon = new SessionStrokeIcon { Kind = SessionStrokeIconKind.Archive, IconSize = 14, StrokeWidth = 1.6 };
            var host = new StackPanel { RequestedTheme = theme };
            var button = new Button { Style = style, Content = icon };
            host.Children.Add(button);
            // A ThemeResource reference resolved in the same theme scope as the row.
            host.Children.Add((TextBlock)XamlReader.Load(
                "<TextBlock xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Foreground='{ThemeResource TextFillColorTertiaryBrush}'/>"));
            ui.Container.Children.Add(host);
            try
            {
                await WaitForPresenterAsync(icon);
                var expected = Assert.IsType<SolidColorBrush>(((TextBlock)host.Children[1]).Foreground).Color;
                Assert.Equal(expected, Assert.IsType<SolidColorBrush>(icon.Shape.Stroke).Color);
                Assert.True(VisualStateManager.GoToState(button, "PointerOver", false));
                await TestSupport.WaitForRenderedConditionAsync(() =>
                    icon.Shape.Stroke is SolidColorBrush brush && brush.Color != expected, "hover brightens the action glyph");
                Assert.True(VisualStateManager.GoToState(button, "Normal", false));
                await TestSupport.WaitForRenderedConditionAsync(() =>
                    icon.Shape.Stroke is SolidColorBrush brush && brush.Color == expected, "action returns to muted ink");
            }
            finally { ui.Container.Children.Remove(host); }
        });
    }

    // Templates apply during layout and Loaded follows asynchronously; a dispatcher tick alone can run
    // first. Force layout, then wait (bounded) for the Loaded that SessionStrokeIcon binds its paint on.
    private async Task WaitForPresenterAsync(SessionStrokeIcon icon)
    {
        ui.Container.UpdateLayout();
        if (!icon.IsLoaded)
        {
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            icon.Loaded += (_, _) => loaded.TrySetResult();
            if (!icon.IsLoaded)
                await loaded.Task.WaitAsync(TestSupport.RenderedConditionTimeout);
        }
        await ui.YieldToRenderAsync();
        Assert.True(VisualTreeHelper.GetParent(icon) is ContentPresenter,
            $"Button template never presented the icon: loaded={icon.IsLoaded}, parent={VisualTreeHelper.GetParent(icon)?.GetType().FullName ?? "null"}.");
    }

    [Fact]
    public async Task WebStrokeArtworkParsesInsideTheTwentyFourUnitGrid()
    {
        await ui.RunOnUIAsync(() =>
        {
            foreach (var kind in Enum.GetValues<SessionStrokeIconKind>().Where(kind => kind != SessionStrokeIconKind.None))
            {
                var icon = new SessionStrokeIcon { Kind = kind };
                var bounds = Assert.IsAssignableFrom<Geometry>(icon.Shape.Data).Bounds;
                Assert.True(bounds.Width > 4 && bounds.Height > 4, $"{kind} parsed to {bounds}.");
                Assert.True(bounds.Left >= 0 && bounds.Top >= 0 && bounds.Right <= 24 && bounds.Bottom <= 24,
                    $"{kind} leaves the 24-unit artwork grid: {bounds}.");
            }
            foreach (var id in new[] { "braces", "book", "monitor", "bot", "kanban", "coins" })
                Assert.NotEqual(SessionStrokeIconKind.None, SessionStrokeIcon.ForSessionIcon(id));
        });
    }

    [Fact]
    public async Task MountedStatusUsesWindowsSemanticBrushesPerTheme()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var host = new StackPanel();
            var themes = new[]
            {
                (Theme: ElementTheme.Light, Accent: Microsoft.UI.Colors.Indigo, Caution: Microsoft.UI.Colors.Goldenrod,
                    Critical: Microsoft.UI.Colors.Firebrick, Muted: Microsoft.UI.Colors.SlateGray),
                (Theme: ElementTheme.Dark, Accent: Microsoft.UI.Colors.Orange, Caution: Microsoft.UI.Colors.Khaki,
                    Critical: Microsoft.UI.Colors.Salmon, Muted: Microsoft.UI.Colors.Silver),
            };
            foreach (var theme in themes)
                host.Resources.ThemeDictionaries[theme.Theme.ToString()] = new ResourceDictionary
                {
                    ["AccentFillColorDefaultBrush"] = new SolidColorBrush(theme.Accent),
                    ["SystemFillColorCautionBrush"] = new SolidColorBrush(theme.Caution),
                    ["SystemFillColorCriticalBrush"] = new SolidColorBrush(theme.Critical),
                    ["TextFillColorSecondaryBrush"] = new SolidColorBrush(theme.Muted),
                };
            var row = new WorkspaceSession("agent:test:theme", "Theme", "test");
            var states = new[] { row with { IsAwaitingAnswer = true }, row with { IsUnread = true },
                row with { IsWorking = true, Icon = "book" }, row with { HasRunError = true } };
            var grids = states.Select(WorkspaceWindow.BuildSessionContent).ToArray();
            foreach (var grid in grids)
                host.Children.Add(grid);
            ui.Container.Children.Add(host);
            try
            {
                foreach (var theme in themes)
                {
                    host.RequestedTheme = theme.Theme;
                    await ui.YieldToRenderAsync();
                    var glyphs = grids.Select(grid => Assert.Single(grid.Children.OfType<WorkspaceSessionIndicator>())).ToArray();
                    var hand = (SessionStrokeIcon)glyphs[0].FindName("WaitingHand");
                    var dot = (Ellipse)glyphs[1].FindName("Unread");
                    var icon = (SessionStrokeIcon)glyphs[2].FindName("Glyph");
                    var track = (Ellipse)glyphs[2].FindName("Track");
                    var error = (SessionStrokeIcon)glyphs[3].FindName("RunError");
                    Assert.Equal(Visibility.Visible, icon.Visibility);
                    Assert.Equal(SessionStrokeIconKind.Book, icon.Kind);
                    Assert.Equal(theme.Caution, Assert.IsType<SolidColorBrush>(hand.Shape.Stroke).Color);
                    Assert.Equal(theme.Critical, Assert.IsType<SolidColorBrush>(error.Shape.Stroke).Color);
                    Assert.Equal(theme.Muted, Assert.IsType<SolidColorBrush>(icon.Shape.Stroke).Color);
                    foreach (var brush in new[] { dot.Fill, track.Stroke })
                        Assert.Equal(theme.Accent, Assert.IsType<SolidColorBrush>(brush).Color);
                }
            }
            finally { ui.Container.Children.Remove(host); }
        });
    }
}
