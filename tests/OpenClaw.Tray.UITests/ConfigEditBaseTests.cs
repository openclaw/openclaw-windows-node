using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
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
