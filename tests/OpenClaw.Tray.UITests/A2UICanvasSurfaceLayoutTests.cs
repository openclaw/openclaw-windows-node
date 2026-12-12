using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;
using OpenClawTray.Windows;
using Xunit;

namespace OpenClaw.Tray.UITests;

[Collection(UICollection.Name)]
public sealed class A2UICanvasSurfaceLayoutTests
{
    private readonly UIThreadFixture _ui;

    public A2UICanvasSurfaceLayoutTests(UIThreadFixture ui) => _ui = ui;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DroppingTheSecondSurface_KeepsTheRemainingScrollerInTheSingleHost(bool keptTabSelected)
    {
        await _ui.ResetContainerAsync();
        TextBlock keptText = null!;
        ScrollViewer kept = null!;
        TabView tabView = null!;
        ContentControl host = null!;
        var tabs = new Dictionary<string, TabViewItem>(StringComparer.Ordinal);
        await _ui.RunOnUIAsync(() =>
        {
            keptText = new TextBlock { Text = "kept surface" };
            kept = new ScrollViewer { Content = keptText };
            var dropped = new ScrollViewer { Content = new TextBlock { Text = "dropped surface" } };
            tabView = new TabView
            {
                IsAddTabButtonVisible = false,
                Width = 320,
                Height = 240,
            };
            var keptTab = new TabViewItem { Header = "kept", Content = kept, Tag = "kept" };
            var droppedTab = new TabViewItem { Header = "dropped", Content = dropped, Tag = "dropped" };
            tabs["kept"] = keptTab;
            tabs["dropped"] = droppedTab;
            tabView.TabItems.Add(keptTab);
            tabView.TabItems.Add(droppedTab);
            host = new ContentControl();
            _ui.Container.Children.Add(tabView);
            _ui.Container.Children.Add(host);
            tabView.ApplyTemplate();
            tabView.SelectedItem = keptTabSelected ? keptTab : droppedTab;
            // Give the tab a real slot so its content presenter can claim the
            // selected scroller. That claim is asynchronous. A null parent here
            // is not a failed move. If the presenter owns the scroller and the
            // move forgets to release it, assigning the host content throws.
            var slot = new Windows.Foundation.Size(320, 240);
            tabView.Measure(slot);
            tabView.Arrange(new Windows.Foundation.Rect(0, 0, 320, 240));
            _ui.Container.UpdateLayout();
        });
        await _ui.YieldToRenderAsync();

        await _ui.RunOnUIAsync(() =>
        {
            CanvasSurfacePlacement.MoveToSingleHost(host, tabView, tabs, kept);
            CanvasSurfacePlacement.MoveToSingleHost(host, tabView, tabs, kept);
            _ui.Container.UpdateLayout();

            Assert.Same(kept, host.Content);
            Assert.Same(keptText, kept.Content);
            Assert.Empty(tabView.TabItems);
            Assert.Empty(tabs);
        });
    }
}
