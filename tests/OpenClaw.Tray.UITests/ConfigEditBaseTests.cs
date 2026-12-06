using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using OpenClawTray.Controls;
using OpenClawTray.Pages;

namespace OpenClaw.Tray.UITests;

/// <summary>Checks which Gateway snapshot the real Config page saves edits against.</summary>
[Collection(UICollection.Name)]
public sealed class ConfigEditBaseTests(UIThreadFixture ui)
{
    [Fact]
    public async Task InvalidJsonKeepsTheSnapshotTheEditStartedFrom()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                UnlockEditing(page);
                Push(page, "first", 1);
                Apply(page, "a", 2, error: null);
                // A JSON editor with invalid text drops its pending value and reports an error.
                Apply(page, "a", SchemaConfigEditor.RemovePendingValue, error: "Invalid JSON");

                Push(page, "second", 3);
                Assert.Equal("first", BaseHash(page));

                // Fixing the JSON must still save against the snapshot the user edited.
                Apply(page, "a", 4, error: null);
                Assert.Equal("first", BaseHash(page));
                await ui.YieldToRenderAsync();
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task OpeningASectionWhileTheGatewayPushesRendersThePushedConfig()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                UnlockEditing(page);
                using var schema = JsonDocument.Parse("""
                    {"type":"object","properties":{"a":{"type":"object","properties":{"urls":{"type":"array","items":{"type":"string"}}}}}}
                    """);
                page.UpdateConfigSchema(schema.RootElement);
                using var first = JsonDocument.Parse("""{"hash":"first","parsed":{"a":{"urls":["one"]}}}""");
                page.UpdateConfig(first.RootElement);

                // The section element is captured from the first config, then the Gateway pushes before it renders.
                var render = (Task)typeof(ConfigPage).GetMethod("ShowDetailWithProgress",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(page, ["a", first.RootElement.GetProperty("parsed").GetProperty("a")])!;
                using var second = JsonDocument.Parse("""{"hash":"second","parsed":{"a":{"urls":["one","two"]}}}""");
                page.UpdateConfig(second.RootElement);
                await render;
                await ui.YieldToRenderAsync();

                Assert.Equal("second", BaseHash(page));
                var detail = Assert.IsAssignableFrom<Panel>(page.FindName("DetailPanel"));
                var editor = Assert.Single(detail.Children.OfType<SchemaConfigEditor>());
                var shown = (JsonElement)typeof(SchemaConfigEditor)
                    .GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(editor)!;
                Assert.Equal("""{"urls":["one","two"]}""", shown.GetRawText());
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task AnUnusableGatewayConfigClosesTheEditorSoNoStaleEditSavesAfterRecovery()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                UnlockEditing(page);
                using var schema = JsonDocument.Parse("""
                    {"type":"object","properties":{"a":{"type":"object","properties":{"urls":{"type":"array","items":{"type":"string"}}}}}}
                    """);
                page.UpdateConfigSchema(schema.RootElement);
                using var first = JsonDocument.Parse("""{"hash":"first","parsed":{"a":{"urls":["one"]}}}""");
                page.UpdateConfig(first.RootElement);
                await ShowDetail(page, "a", first.RootElement.GetProperty("parsed").GetProperty("a"));
                var detail = Assert.IsAssignableFrom<Panel>(page.FindName("DetailPanel"));
                Assert.Single(detail.Children.OfType<SchemaConfigEditor>());

                using var unusable = JsonDocument.Parse("""{"hash":"bad","parsed":null}""");
                page.UpdateConfig(unusable.RootElement);
                Assert.Empty(detail.Children.OfType<SchemaConfigEditor>());

                // Opening a section while the config is unusable must not mount an editor either.
                await ShowDetail(page, "a", first.RootElement.GetProperty("parsed").GetProperty("a"));
                Assert.Empty(detail.Children.OfType<SchemaConfigEditor>());

                // A late event from the old editor has no valid base, so it must not be staged.
                using var removal = JsonDocument.Parse("[]");
                Apply(page, "a.urls", removal.RootElement.Clone(), error: null);

                using var recovered = JsonDocument.Parse("""{"hash":"recovered","parsed":{"a":{"urls":["one","two"]}}}""");
                page.UpdateConfig(recovered.RootElement);
                await ui.YieldToRenderAsync();

                var pending = (System.Collections.IDictionary)typeof(ConfigPage)
                    .GetField("_pendingChanges", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
                Assert.Empty(pending);
                Assert.Equal("recovered", BaseHash(page));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    private static Task ShowDetail(ConfigPage page, string path, JsonElement element) =>
        (Task)typeof(ConfigPage).GetMethod("ShowDetailWithProgress", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(page, [path, element])!;

    private static void Push(ConfigPage page, string hash, int value)
    {
        using var config = JsonDocument.Parse($$$"""{"hash":"{{{hash}}}","parsed":{"a":{{{value}}}}}""");
        page.UpdateConfig(config.RootElement);
    }

    private static void Apply(ConfigPage page, string path, object? value, string? error)
    {
        var errors = new Dictionary<string, string>();
        if (error is not null)
            errors[path] = error;
        var args = new SchemaConfigChangedEventArgs(new Dictionary<string, object?> { [path] = value }, errors);
        typeof(ConfigPage).GetMethod("ApplyEditorChanges", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(page, ["", args]);
    }

    private static string? BaseHash(ConfigPage page)
    {
        var snapshot = typeof(ConfigPage).GetField("_editSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(page)!;
        return (string?)snapshot.GetType().GetProperty("BaseHash")!.GetValue(snapshot);
    }

    private static void UnlockEditing(ConfigPage page)
    {
        var field = typeof(ConfigPage).GetField("_permissionStateOverride", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var stateType = field.FieldType.GetGenericArguments()[0];
        var readWrite = Expression.Constant(Enum.Parse(stateType, "ReadWrite"), stateType);
        field.SetValue(page, Expression.Lambda(field.FieldType, readWrite).Compile());
    }
}
