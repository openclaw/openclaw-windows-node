using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenClawTray.Pages;

namespace OpenClaw.Tray.UITests;

/// <summary>Exercises the real Config page's pending detail cancellation without connecting a Gateway.</summary>
[Collection(UICollection.Name)]
public sealed class ConfigSearchRevealTests(UIThreadFixture ui)
{
    [Fact]
    public async Task RedactedPluginObjectKeepsTheMountedConfigTreeAvailable()
    {
        await ui.RunOnUIAsync(() =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                using var schema = JsonDocument.Parse("""
                    {"type":"object","properties":{"plugins":{"type":"object","properties":{
                      "entries":{"type":"object","properties":{
                        "onepassword":{"type":"object","properties":{"enabled":{"type":"boolean"}}},
                        "other":{"type":"object","properties":{"enabled":{"type":"boolean"}}}
                      }}
                    }}}}
                    """);
                using var config = JsonDocument.Parse("""
                    {"plugins":{"entries":{"onepassword":"[REDACTED]","other":{"enabled":true}}}}
                    """);
                var tree = Assert.IsType<TreeView>(page.FindName("ConfigTree"));
                var root = new TreeViewNode { Content = "Full config" };
                tree.RootNodes.Add(root);

                var render = typeof(ConfigPage).GetMethod("BuildSchemaTreeNodes",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                var visible = (bool)render.Invoke(page,
                    [root.Children, schema.RootElement, config.RootElement, ""])!;

                Assert.True(visible);
                var entries = Assert.Single(Assert.Single(root.Children).Children);
                Assert.Equal(2, entries.Children.Count);
                Assert.All(entries.Children, node => Assert.Empty(node.Children));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task SearchRevealDismissesTheCancelledDetailOverlayBeforeItsContinuation()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            using var json = JsonDocument.Parse("{}");
            var render = (Task)typeof(ConfigPage).GetMethod("ShowDetailWithProgress",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, ["", json.RootElement])!;
            var overlay = Assert.IsType<Border>(page.FindName("DetailLoadingOverlay"));
            Assert.Equal(Visibility.Visible, overlay.Visibility);

            typeof(ConfigPage).GetMethod("RevealSearchPath", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(page, ["optionalNavigation.field8"]);
            try
            {
                Assert.Equal(Visibility.Collapsed, overlay.Visibility);
            }
            finally
            {
                await render;
                ui.Container.Children.Clear();
            }
        });
    }
}
