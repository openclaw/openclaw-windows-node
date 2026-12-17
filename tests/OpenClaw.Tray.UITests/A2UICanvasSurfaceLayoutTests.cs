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

        await _ui.RunOnUIAsync(async () =>
        {
            // TabView copies the selected item into TabContentPresenter from
            // OnLoaded, or from a selection change after that template exists.
            // On the CI desktop the parent is still null after one layout yield,
            // so this theory failed before MoveToSingleHost ran. Wait for the
            // presenter, and re-select once if the first selection was too early.
            if (keptTabSelected)
            {
                var reselected = false;
                await TestSupport.WaitForRenderedConditionAsync(
                    () =>
                    {
                        if (VisualTreeHelper.GetParent(kept) != null)
                            return true;
                        if (!reselected && tabView.IsLoaded)
                        {
                            reselected = true;
                            tabView.SelectedItem = tabs["dropped"];
                            tabView.UpdateLayout();
                            tabView.SelectedItem = tabs["kept"];
                            tabView.UpdateLayout();
                        }

                        return VisualTreeHelper.GetParent(kept) != null;
                    },
                    "selected tab presenter to adopt the remaining scroller",
                    () => $"loaded={tabView.IsLoaded}");
            }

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
