using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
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
            tabView = new TabView { IsAddTabButtonVisible = false };
            var keptTab = new TabViewItem { Header = "kept", Content = kept, Tag = "kept" };
            var droppedTab = new TabViewItem { Header = "dropped", Content = dropped, Tag = "dropped" };
            tabs["kept"] = keptTab;
            tabs["dropped"] = droppedTab;
            tabView.TabItems.Add(keptTab);
            tabView.TabItems.Add(droppedTab);
            host = new ContentControl();
            _ui.Container.Children.Add(tabView);
            _ui.Container.Children.Add(host);
            tabView.SelectedItem = keptTabSelected ? keptTab : droppedTab;
            _ui.Container.UpdateLayout();
        });
        await _ui.YieldToRenderAsync();
        if (keptTabSelected)
        {
            // TabView parents the selected scroller on a later layout pass.
            // One yield is not always enough.
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var attached = false;
                await _ui.RunOnUIAsync(() =>
                {
                    _ui.Container.UpdateLayout();
                    attached = VisualTreeHelper.GetParent(kept) is not null;
                });
                if (attached)
                {
                    break;
                }

                await _ui.YieldToRenderAsync();
            }
        }

        await _ui.RunOnUIAsync(() =>
        {
            // The selected tab's scroller is presented by the TabView, so the move
            // must release that presenter before the single host can adopt it.
            if (keptTabSelected)
                Assert.NotNull(VisualTreeHelper.GetParent(kept));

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
