using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using OpenClaw.Shared;
using OpenClawTray.Controls;
using OpenClawTray.Pages;
using static OpenClaw.Tray.UITests.TestSupport;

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
                var gateway = UseGateway(page);
                page.UpdateConfigSchema(UrlsSchema.RootElement);
                using var first = JsonDocument.Parse("""{"hash":"first","parsed":{"a":{"urls":["one"]}}}""");
                page.UpdateConfig(first.RootElement);
                await ShowDetail(page, "a", first.RootElement.GetProperty("parsed").GetProperty("a"));
                Assert.Equal("""{"urls":["one"]}""", ShownConfig(page).GetRawText());

                using var unusable = JsonDocument.Parse("""{"hash":"bad","parsed":null}""");
                page.UpdateConfig(unusable.RootElement);
                Assert.Empty(Detail(page).Children.OfType<SchemaConfigEditor>());
                Assert.Equal(Visibility.Visible, Placeholder(page).Visibility);

                // Opening a section while the config is unusable must not mount an editor either.
                await ShowDetail(page, "a", first.RootElement.GetProperty("parsed").GetProperty("a"));
                Assert.Empty(Detail(page).Children.OfType<SchemaConfigEditor>());

                // A late event from the old editor has no valid base, so it must not be staged.
                using var removal = JsonDocument.Parse("[]");
                Apply(page, "a.urls", removal.RootElement.Clone(), error: null);

                using var recovered = JsonDocument.Parse("""{"hash":"recovered","parsed":{"a":{"urls":["one","two"]}}}""");
                page.UpdateConfig(recovered.RootElement);
                await ui.YieldToRenderAsync();

                Assert.Equal("""{"urls":["one","two"]}""", ShownConfig(page).GetRawText());
                Assert.Equal(Visibility.Collapsed, Placeholder(page).Visibility);
                Assert.Empty(Pending(page));
                Assert.Equal("recovered", BaseHash(page));

                await Save(page);
                Assert.Empty(gateway.Patches);
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task ADraftStagedBeforeAnUnusableConfigKeepsItsOriginalBase()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                UnlockEditing(page);
                var gateway = UseGateway(page);
                page.UpdateConfigSchema(UrlsSchema.RootElement);
                using var first = JsonDocument.Parse("""{"hash":"first","parsed":{"a":{"urls":["one","two"]}}}""");
                page.UpdateConfig(first.RootElement);
                await ShowDetail(page, "a", first.RootElement.GetProperty("parsed").GetProperty("a"));
                using var kept = JsonDocument.Parse("""["one"]""");
                Apply(page, "a.urls", kept.RootElement.Clone(), error: null);

                using var unusable = JsonDocument.Parse("""{"hash":"bad","parsed":null}""");
                page.UpdateConfig(unusable.RootElement);
                Assert.Equal("first", BaseHash(page));

                using var recovered = JsonDocument.Parse("""{"hash":"recovered","parsed":{"a":{"urls":["one","two","three"]}}}""");
                page.UpdateConfig(recovered.RootElement);
                await ui.YieldToRenderAsync();
                Assert.Equal("first", BaseHash(page));
                Assert.Single(Pending(page));

                // The draft is sent with the hash it was made against, so Gateway rejects it rather than
                // deleting "three", which the user never saw.
                await Save(page);
                var patch = Assert.Single(gateway.Patches);
                Assert.Equal("first", patch.BaseHash);
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task OpeningASectionBeforeTheFirstConfigDoesNotMountAnEditor()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                UnlockEditing(page);
                UseGateway(page);
                page.UpdateConfigSchema(UrlsSchema.RootElement);
                using var empty = JsonDocument.Parse("{}");

                await ShowDetail(page, "a", empty.RootElement);

                Assert.Empty(Detail(page).Children.OfType<SchemaConfigEditor>());
                Assert.Equal(Visibility.Visible, Placeholder(page).Visibility);
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task ARemovalFromAListTheSaveBaseDoesNotHaveIsRefused()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                UnlockEditing(page);
                var gateway = UseGateway(page);
                using var schema = JsonDocument.Parse("""
                    {"type":"object","properties":{
                      "a":{"type":"object","properties":{"urls":{"type":"array","items":{"type":"string"}}}},
                      "b":{"type":"object","properties":{"n":{"type":"integer"}}}}}
                    """);
                page.UpdateConfigSchema(schema.RootElement);
                const string configA = """{"a":{"urls":["x","y"]},"b":{"n":1}}""";
                using var first = JsonDocument.Parse($$"""{"hash":"A","parsed":{{configA}}}""");
                page.UpdateConfig(first.RootElement);
                await ShowDetail(page, "a", first.RootElement.GetProperty("parsed").GetProperty("a"));

                // A draft elsewhere pins the save base to A.
                Apply(page, "b.n", 2, error: null);

                // The Gateway moves to B, and the open editor shows B's list.
                using var second = JsonDocument.Parse("""{"hash":"B","parsed":{"a":{"urls":["x","z"]},"b":{"n":1}}}""");
                page.UpdateConfig(second.RootElement);
                Assert.Equal("""{"urls":["x","z"]}""", ShownConfig(page).GetRawText());
                Assert.Equal("A", BaseHash(page));

                // The user removes "z" from the list they can see.
                using var kept = JsonDocument.Parse("""["x"]""");
                Apply(page, "a.urls", kept.RootElement.Clone(), error: null);

                // The Gateway returns to A, so A's hash would be accepted, and "y" was never shown.
                using var back = JsonDocument.Parse($$"""{"hash":"A","parsed":{{configA}}}""");
                page.UpdateConfig(back.RootElement);
                await ui.YieldToRenderAsync();

                await Save(page);

                Assert.Empty(gateway.Patches);
                Assert.Equal(2, Pending(page).Count);
                var status = Assert.IsType<InfoBar>(page.FindName("StatusInfoBar"));
                Assert.Contains("a.urls", status.Message);
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task RemovingAPlainEntryBesideAHiddenOneSavesWithoutAPush()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                UnlockEditing(page);
                var gateway = UseGateway(page);
                page.UpdateConfigSchema(UrlsSchema.RootElement);
                using var config = JsonDocument.Parse("""{"hash":"h","parsed":{"a":{"urls":["__OPENCLAW_REDACTED__","plain"]}}}""");
                page.UpdateConfig(config.RootElement);
                await ShowDetail(page, "a", config.RootElement.GetProperty("parsed").GetProperty("a"));

                using var kept = JsonDocument.Parse("""["__OPENCLAW_REDACTED__"]""");
                Apply(page, "a.urls", kept.RootElement.Clone(), error: null);
                await Save(page);

                var patch = Assert.Single(gateway.Patches);
                Assert.Equal("h", patch.BaseHash);
                Assert.Equal(["a.urls"], patch.ReplacePaths);
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task ARemovalWhoseReplacePathNamesTwoArraysIsRefusedAndKeepsTheDraft()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                UnlockEditing(page);
                var gateway = UseGateway(page);
                page.UpdateConfigSchema(UrlsSchema.RootElement);
                // A root key literally named "a.urls" has the same replace path as a: { urls }.
                using var config = JsonDocument.Parse("""{"hash":"h","parsed":{"a":{"urls":["x","y"]},"a.urls":["z"]}}""");
                page.UpdateConfig(config.RootElement);
                await ShowDetail(page, "a", config.RootElement.GetProperty("parsed").GetProperty("a"));

                using var kept = JsonDocument.Parse("""["x"]""");
                Apply(page, "a.urls", kept.RootElement.Clone(), error: null);
                await Save(page);

                Assert.Empty(gateway.Patches);
                Assert.True(Pending(page).Contains("a.urls"));
                var status = Assert.IsType<InfoBar>(page.FindName("StatusInfoBar"));
                Assert.True(status.IsOpen);
                Assert.Contains("cannot be saved from this page: a.urls.", status.Message, StringComparison.Ordinal);
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Theory]
    [InlineData("talk.realtime", "Instructions", "Model",
        """{"talk":{"realtime":{"instructions":"Speak slowly.\n\nNever read links aloud.","model":"demo"}}}""")]
    [InlineData("talk.realtime", "Instructions", "Model",
        """{"talk":{"realtime":{"instructions":"Speak slowly.\r\n\r\nNever read links aloud.","model":"demo"}}}""")]
    [InlineData("channels.telegram.groups", "System Prompt", "Agent Id",
        """{"channels":{"telegram":{"groups":{"-1001":{"topics":{"7":{"systemPrompt":"Speak slowly.\n\nNever read links aloud.","agentId":"demo"}}}}}}}""")]
    public async Task TextWithLineBreaksIsShownWholeAndSavedWithTheSameLineBreaks(
        string section, string label, string otherLabel, string config)
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                UnlockEditing(page);
                var gateway = UseGateway(page);
                using var schema = JsonDocument.Parse("""
                    {"type":"object","properties":{
                      "talk":{"type":"object","properties":{"realtime":{"type":"object","properties":{
                        "instructions":{"type":"string"},"model":{"type":"string"}}}}},
                      "channels":{"type":"object","properties":{"telegram":{"type":"object","properties":{
                        "groups":{"type":"object","additionalProperties":{"type":"object"}}}}}}}}
                    """);
                page.UpdateConfigSchema(schema.RootElement);
                using var response = JsonDocument.Parse($$"""{"hash":"h","parsed":{{config}}}""");
                page.UpdateConfig(response.RootElement);
                await ShowDetail(page, section, section.Split('.').Aggregate(
                    response.RootElement.GetProperty("parsed"), (element, name) => element.GetProperty(name)));

                async Task<TextBox> FindBox(string header)
                {
                    Detail(page).UpdateLayout();
                    await ui.YieldToRenderAsync();
                    return TestSupport.FindDescendants<TextBox>(Detail(page)).Single(box => Equals(box.Header, header));
                }

                async Task EditAndSave(TextBox box, string from, string to)
                {
                    box.Text = box.Text.Replace(from, to, StringComparison.Ordinal);
                    await TestSupport.WaitForRenderedConditionAsync(
                        () => Pending(page).Values.OfType<string>().Any(value => value.Contains(to, StringComparison.Ordinal)),
                        "the edited field to be staged");
                    await Save(page);
                    config = config.Replace(from, to, StringComparison.Ordinal);
                    using var expected = JsonDocument.Parse(config);
                    var sent = gateway.Patches[^1].Config;
                    Assert.True(JsonElement.DeepEquals(expected.RootElement, sent), sent.GetRawText());
                }

                var text = await FindBox(label);
                Assert.Equal("Speak slowly.\n\nNever read links aloud.", text.Text.ReplaceLineEndings("\n"));
                Assert.Empty(Pending(page));
                await EditAndSave(await FindBox(otherLabel), "demo", "other");
                await EditAndSave(await FindBox(label), "slowly", "clearly");
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }
    [Fact]
    public async Task RemovingAnIdKeyedEntryFromAListWithAHiddenTokenSavesWithoutAPush()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                UnlockEditing(page);
                var gateway = UseGateway(page);
                using var schema = JsonDocument.Parse("""
                    {"type":"object","properties":{"a":{"type":"object","properties":{"list":{"type":"array","items":{
                      "type":"object","properties":{"id":{"type":"string"},"token":{"type":"string"}}}}}}}}
                    """);
                page.UpdateConfigSchema(schema.RootElement);
                using var config = JsonDocument.Parse("""
                    {"hash":"h","parsed":{"a":{"list":[{"id":"x","token":"__OPENCLAW_REDACTED__"},{"id":"y"}]}}}
                    """);
                page.UpdateConfig(config.RootElement);
                await ShowDetail(page, "a", config.RootElement.GetProperty("parsed").GetProperty("a"));

                using var kept = JsonDocument.Parse("""[{"id":"x","token":"__OPENCLAW_REDACTED__"}]""");
                Apply(page, "a.list", kept.RootElement.Clone(), error: null);
                await Save(page);

                var patch = Assert.Single(gateway.Patches);
                Assert.Equal("h", patch.BaseHash);
                Assert.Equal(["a.list"], patch.ReplacePaths);
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Theory]
    [InlineData("""{"primary":"demo/one","fallbacks":["demo/two","demo/three"]}""")]
    [InlineData("""{"name":"demo/one","private_key":"__OPENCLAW_REDACTED__"}""")]
    [InlineData("\"demo/one\"")]
    public async Task ASettingThatCanBeTextOrAnObjectIsSavedTheWayItWasStored(string stored)
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                var gateway = await ShowTextOrObjectSetting(page, stored);
                var shown = ShownText(page, "model");
                Assert.Empty(Pending(page));

                var box = FieldBox(page, "model");
                box.Text = box.Text.Replace("demo/one", "demo/new", StringComparison.Ordinal);
                await WaitForRenderedConditionAsync(() => Pending(page).Count > 0, "the edited field to be staged");
                await Save(page);

                var sent = Assert.Single(gateway.Patches).Config.GetProperty("a").GetProperty("model");
                using var expected = JsonDocument.Parse(stored.Replace("demo/one", "demo/new", StringComparison.Ordinal));
                Assert.True(JsonElement.DeepEquals(expected.RootElement, sent), sent.GetRawText());
                using var value = JsonDocument.Parse(stored);
                Assert.Equal(value.RootElement.ValueKind == JsonValueKind.Object ? Indented(value.RootElement) : "demo/one", shown);
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Theory]
    [InlineData("demo/plain")]
    [InlineData("")]
    public async Task PlainOrEmptyTextTypedOverAStoredObjectIsSavedAsThatText(string typed)
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                var gateway = await ShowTextOrObjectSetting(page, """{"primary":"demo/one","fallbacks":["demo/two"]}""");
                FieldBox(page, "model").Text = typed;
                await WaitForRenderedConditionAsync(() => Pending(page).Count > 0, "the text to be staged");
                await Save(page);

                using var expected = JsonDocument.Parse($$$"""{"a":{"model":"{{{typed}}}"}}""");
                var sent = Assert.Single(gateway.Patches).Config;
                Assert.True(JsonElement.DeepEquals(expected.RootElement, sent), sent.GetRawText());
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Theory]
    [InlineData(TextOrObject, "{\"primary\":\"demo/new\" ", "Invalid JSON: ")]
    [InlineData(TextOrObject, "\"demo/plain", "Invalid JSON: ")]
    [InlineData(TextOrObject, "[1, 2]", "Must be a JSON object.")]
    [InlineData("""{"anyOf":[{"type":"boolean"},{"type":"object"}]}""", "demo/plain", "Invalid JSON: ")]
    [InlineData("""{"anyOf":[false,{"type":"object"}]}""", "demo/plain", "Invalid JSON: ")]
    [InlineData("""{"type":"object"}""", "demo/plain", "Invalid JSON: ")]
    [InlineData("""{"type":"object"}""", "", "Invalid JSON: ")]
    public async Task TextThatIsNotAValidValueForAStoredObjectBlocksTheSave(string modelSchema, string typed, string error)
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                var gateway = await ShowTextOrObjectSetting(page, """{"primary":"demo/one","fallbacks":["demo/two"]}""", modelSchema);
                var editor = Assert.Single(Detail(page).Children.OfType<SchemaConfigEditor>());

                FieldBox(page, "note").Text = "valid edit";
                FieldBox(page, "model").Text = typed;
                await WaitForRenderedConditionAsync(() => editor.GetChanges().Count == 2, "both edits to be checked");

                Assert.StartsWith(error, Assert.Contains("model", editor.GetValidationErrors()));
                Assert.Equal(["a.note"], Pending(page).Keys.Cast<string>());
                await Save(page);
                Assert.Empty(gateway.Patches);
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    private const string TextOrObject = """{"anyOf":[{"type":"string"},{"type":"object","properties":{"primary":{"type":"string"}}}]}""";

    private async Task<ConfigSaveGatewayProxy> ShowTextOrObjectSetting(ConfigPage page, string stored, string modelSchema = TextOrObject)
    {
        UnlockEditing(page);
        var gateway = UseGateway(page);
        using var schema = JsonDocument.Parse("""
            {"type":"object","properties":{"a":{"type":"object","properties":{"note":{"type":"string"},"model":SCHEMA}}}}
            """.Replace("SCHEMA", modelSchema, StringComparison.Ordinal));
        page.UpdateConfigSchema(schema.RootElement);
        using var response = JsonDocument.Parse("""{"hash":"h","parsed":{"a":{"model":STORED}}}""".Replace("STORED", stored, StringComparison.Ordinal));
        page.UpdateConfig(response.RootElement);
        await ShowDetail(page, "a", response.RootElement.GetProperty("parsed").GetProperty("a"));
        Detail(page).UpdateLayout();
        await ui.YieldToRenderAsync();
        return gateway;
    }

    [Fact]
    public async Task AConflictMovesAStaleSaveBaseToTheLatestConfigSoTheNextSaveCanProceed()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                UnlockEditing(page);
                var gateway = UseGateway(page);
                using var schema = JsonDocument.Parse("""
                    {"type":"object","properties":{
                      "a":{"type":"object","properties":{"urls":{"type":"array","items":{"type":"string"}}}},
                      "b":{"type":"object","properties":{"n":{"type":"integer"}}}}}
                    """);
                page.UpdateConfigSchema(schema.RootElement);
                using var first = JsonDocument.Parse("""{"hash":"A","parsed":{"a":{"urls":["x","y"]},"b":{"n":1}}}""");
                page.UpdateConfig(first.RootElement);
                await ShowDetail(page, "a", first.RootElement.GetProperty("parsed").GetProperty("a"));
                Apply(page, "b.n", 2, error: null);

                using var second = JsonDocument.Parse("""{"hash":"B","parsed":{"a":{"urls":["x","z"]},"b":{"n":1}}}""");
                page.UpdateConfig(second.RootElement);
                using var kept = JsonDocument.Parse("""["x"]""");
                Apply(page, "a.urls", kept.RootElement.Clone(), error: null);

                // The list draft started from B, so saving it against A is refused and the base moves to B.
                await Save(page);
                Assert.Empty(gateway.Patches);
                Assert.Equal(2, Pending(page).Count);
                Assert.Equal("B", BaseHash(page));

                await Save(page);
                var patch = Assert.Single(gateway.Patches);
                Assert.Equal("B", patch.BaseHash);
                Assert.Equal(["a.urls"], patch.ReplacePaths);
                Assert.Equal(["x"], patch.Config.GetProperty("a").GetProperty("urls").EnumerateArray().Select(u => u.GetString()));
                Assert.Equal(2, patch.Config.GetProperty("b").GetProperty("n").GetInt32());
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARemovalDraftedOnOneGatewayIsNotSavedToAnotherWithTheSameConfig(bool afterStaleHashRefresh)
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                UnlockEditing(page);
                var gateway = UseGateway(page);
                var gatewayId = "gateway-a";
                typeof(ConfigPage).GetField("_gatewayIdOverride", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(page, new Func<string?>(() => gatewayId));
                page.UpdateConfigSchema(UrlsSchema.RootElement);
                using var config = JsonDocument.Parse("""{"hash":"h","parsed":{"a":{"urls":["x","y"]}}}""");
                page.UpdateConfig(config.RootElement);
                await ShowDetail(page, "a", config.RootElement.GetProperty("parsed").GetProperty("a"));
                using var kept = JsonDocument.Parse("""["x"]""");
                Apply(page, "a.urls", kept.RootElement.Clone(), error: null);

                // Gateway B has the same content, so its content hash matches the draft's base.
                gatewayId = "gateway-b";
                page.UpdateConfig(config.RootElement);
                if (afterStaleHashRefresh)
                {
                    // A stale-hash result clears the save base so the next Save uses the latest config.
                    var empty = typeof(ConfigPage).GetField("_editSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    empty.SetValue(page, empty.FieldType.GetProperty("Empty")!.GetValue(null));
                }

                await Save(page);

                Assert.Empty(gateway.Patches);
                Assert.Single(Pending(page));
                var status = Assert.IsType<InfoBar>(page.FindName("StatusInfoBar"));
                Assert.Contains("different Gateway", status.Message, StringComparison.Ordinal);
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task ResetSectionClearsAHiddenListRemovalBlockedAfterAPushAndKeepsOtherDrafts()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                UnlockEditing(page);
                var gateway = UseGateway(page);
                using var schema = JsonDocument.Parse("""
                    {"type":"object","properties":{
                      "a":{"type":"object","properties":{"urls":{"type":"array","items":{"type":"string"}}}},
                      "b":{"type":"object","properties":{"n":{"type":"integer"}}}}}
                    """);
                page.UpdateConfigSchema(schema.RootElement);
                using var first = JsonDocument.Parse("""{"hash":"A","parsed":{"a":{"urls":["__OPENCLAW_REDACTED__","plain"]},"b":{"n":1}}}""");
                page.UpdateConfig(first.RootElement);
                await ShowDetail(page, "a", first.RootElement.GetProperty("parsed").GetProperty("a"));
                using var kept = JsonDocument.Parse("""["__OPENCLAW_REDACTED__"]""");
                Apply(page, "a.urls", kept.RootElement.Clone(), error: null);
                Apply(page, "b.n", 2, error: null);

                // An unrelated push. The drafts still pin A, so the first Save sends A and the Gateway rejects it as stale.
                using var second = JsonDocument.Parse("""{"hash":"B","parsed":{"a":{"urls":["__OPENCLAW_REDACTED__","plain"]},"b":{"n":1},"c":1}}""");
                page.UpdateConfig(second.RootElement);
                gateway.Results.Enqueue(ConfigSaveGatewayProxy.StaleResult());
                await Save(page);
                Assert.Equal("A", Assert.Single(gateway.Patches).BaseHash);
                gateway.Patches.Clear();

                // A list with hidden values cannot be proven unchanged, so Save refuses and points at Reset section.
                await Save(page);
                Assert.Empty(gateway.Patches);
                Assert.Equal(2, Pending(page).Count);
                var status = Assert.IsType<InfoBar>(page.FindName("StatusInfoBar"));
                Assert.Contains("a.urls", status.Message, StringComparison.Ordinal);
                Assert.Contains("Reset section", status.Message, StringComparison.Ordinal);

                var reset = Assert.IsType<Button>(page.FindName("ResetSectionButton"));
                Assert.IsAssignableFrom<IInvokeProvider>(
                    new ButtonAutomationPeer(reset).GetPattern(PatternInterface.Invoke)).Invoke();
                Assert.Equal(["b.n"], Pending(page).Keys.Cast<string>());

                // The section now shows B. Removing the plain entry again saves on B with the list replaced.
                Assert.Equal(2, ShownConfig(page).GetProperty("urls").GetArrayLength());
                Apply(page, "a.urls", kept.RootElement.Clone(), error: null);
                await Save(page);
                var patch = Assert.Single(gateway.Patches);
                Assert.Equal("B", patch.BaseHash);
                Assert.Equal(["a.urls"], patch.ReplacePaths);
                Assert.Equal(["__OPENCLAW_REDACTED__"], patch.Config.GetProperty("a").GetProperty("urls").EnumerateArray().Select(u => u.GetString()));
                Assert.Equal(2, patch.Config.GetProperty("b").GetProperty("n").GetInt32());
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task AHashComputedFromRedactedRawTextDoesNotProveAHiddenListUnchanged()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                UnlockEditing(page);
                var gateway = UseGateway(page);
                page.UpdateConfigSchema(UrlsSchema.RootElement);
                // No Gateway hash: the page hashes the redacted raw text, which is the same even if a hidden value rotated.
                using var config = JsonDocument.Parse("""{"raw":"redacted","parsed":{"a":{"urls":["__OPENCLAW_REDACTED__","plain"]}}}""");
                page.UpdateConfig(config.RootElement);
                await ShowDetail(page, "a", config.RootElement.GetProperty("parsed").GetProperty("a"));
                using var kept = JsonDocument.Parse("""["__OPENCLAW_REDACTED__"]""");
                Apply(page, "a.urls", kept.RootElement.Clone(), error: null);

                page.UpdateConfig(config.RootElement);
                ClearSaveBase(page);
                await Save(page);

                Assert.Empty(gateway.Patches);
                Assert.Single(Pending(page));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Theory]
    [InlineData("a.providers", "https://alpha.example.test", "https://edited.example.test")]
    [InlineData("a.mappings", "/first", "/edited")]
    [InlineData("a.note", "stored note", "edited note")]
    public async Task JsonBoxesShowTheWholeStoredValueAndASaveChangesOnlyTheEditedField(
        string field, string stored, string edited)
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                UnlockEditing(page);
                var gateway = UseGateway(page);
                using var schema = JsonDocument.Parse("""
                    {"type":"object","properties":{"a":{"type":"object","properties":{
                      "providers":{"type":"object"},
                      "mappings":{"type":"array","items":{"type":"object"}},
                      "note":{"type":"string"}}}}}
                    """);
                page.UpdateConfigSchema(schema.RootElement);
                const string config = """
                    {"a":{
                      "providers":{
                        "alpha":{"baseUrl":"https://alpha.example.test","apiKey":"__OPENCLAW_REDACTED__","models":[{"id":"m1"},{"id":"m2"}]},
                        "beta":{"baseUrl":"https://beta.example.test","apiKey":"__OPENCLAW_REDACTED__"}},
                      "mappings":[
                        {"id":"one","path":"/first","token":"__OPENCLAW_REDACTED__"},
                        {"id":"two","path":"/second","token":"__OPENCLAW_REDACTED__"}],
                      "note":"stored note"},
                     "b":{"untouched":[1,2]}}
                    """;
                using var response = JsonDocument.Parse($$"""{"hash":"h","parsed":{{config}}}""");
                page.UpdateConfig(response.RootElement);
                var section = response.RootElement.GetProperty("parsed").GetProperty("a");
                await ShowDetail(page, "a", section);
                Detail(page).UpdateLayout();
                await ui.YieldToRenderAsync();

                Assert.Equal(Indented(section.GetProperty("providers")), ShownText(page, "providers"));
                Assert.Equal(Indented(section.GetProperty("mappings")), ShownText(page, "mappings"));
                Assert.Empty(Pending(page));
                Assert.Empty(Assert.Single(Detail(page).Children.OfType<SchemaConfigEditor>()).GetValidationErrors());

                var box = FieldBox(page, field["a.".Length..]);
                box.Text = box.Text.Replace(stored, edited, StringComparison.Ordinal);
                await WaitForRenderedConditionAsync(() => Pending(page).Count > 0, "the edited field to be staged");
                Assert.Equal([field], Pending(page).Keys.Cast<string>());
                await Save(page);

                var patch = Assert.Single(gateway.Patches);
                using var expected = JsonDocument.Parse(config.Replace(stored, edited, StringComparison.Ordinal));
                Assert.True(JsonElement.DeepEquals(expected.RootElement, patch.Config), patch.Config.GetRawText());
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task AReadOnlyListStaysWholeAfterAnotherFieldInItsSectionIsEdited()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                UnlockEditing(page);
                UseGateway(page);
                using var schema = JsonDocument.Parse("""{"type":"object","properties":{"a":{"type":"object"}}}""");
                page.UpdateConfigSchema(schema.RootElement);
                using var config = JsonDocument.Parse("""{"hash":"h","parsed":{"a":{"note":"old","list":[{"id":"m1"},{"id":"m2"}]}}}""");
                page.UpdateConfig(config.RootElement);
                await ShowDetail(page, "a", config.RootElement.GetProperty("parsed").GetProperty("a"));
                Detail(page).UpdateLayout();
                await ui.YieldToRenderAsync();

                FindDescendants<TextBox>(Detail(page)).Single(box => !box.IsReadOnly).Text = "new";
                await WaitForRenderedConditionAsync(() => Pending(page).Count > 0, "the edited field to be staged");
                page.UpdateConfig(config.RootElement);
                Detail(page).UpdateLayout();
                await ui.YieldToRenderAsync();

                var list = FindDescendants<TextBox>(Detail(page)).Single(box => box.IsReadOnly);
                using var shown = JsonDocument.Parse(list.Text);
                Assert.Equal(["m1", "m2"], shown.RootElement.EnumerateArray().Select(entry => entry.GetProperty("id").GetString()));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    private static TextBox FieldBox(ConfigPage page, string field)
    {
        var control = FindDescendants<FrameworkElement>(Detail(page))
            .Single(element => AutomationProperties.GetAutomationId(element) == $"ConfigField:{field}");
        return control as TextBox ?? Assert.Single(FindDescendants<TextBox>(control));
    }

    private static string ShownText(ConfigPage page, string field) => FieldBox(page, field).Text.ReplaceLineEndings("\n");

    private static string Indented(JsonElement value) =>
        JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }).ReplaceLineEndings("\n");
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusedPlaceholderInOneFieldDoesNotBlockTheNextSave(bool otherEditIsAlreadyPending)
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                var gateway = await ShowSecretSettings(page);
                PasswordBox Secret() => FindDescendants<PasswordBox>(Detail(page)).Single();
                async Task EditNote()
                {
                    FieldBox(page, "note").Text = "edited";
                    await WaitForRenderedConditionAsync(() => Pending(page).Contains("a.note"), "the other edit to be staged");
                }

                Secret().Password = "***";
                await WaitForRenderedConditionAsync(() => Pending(page).Contains("a.apiKey"), "the placeholder to be staged");
                if (otherEditIsAlreadyPending) await EditNote();

                await Save(page);
                Assert.Empty(gateway.Patches);
                Assert.Contains("a.apiKey", Assert.IsType<InfoBar>(page.FindName("StatusInfoBar")).Message, StringComparison.Ordinal);
                Detail(page).UpdateLayout();
                await ui.YieldToRenderAsync();
                Assert.Empty(Secret().Password);
                if (!otherEditIsAlreadyPending) await EditNote();
                Assert.Equal(["a.note"], Pending(page).Keys.Cast<string>());
                Assert.Equal("edited", ShownText(page, "note"));

                await Save(page);
                using var expected = JsonDocument.Parse(SecretSettings.Replace("stored", "edited", StringComparison.Ordinal));
                var sent = Assert.Single(gateway.Patches).Config;
                Assert.True(JsonElement.DeepEquals(expected.RootElement, sent), sent.GetRawText());
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task ARefusedPlaceholderInsideAJsonBoxKeepsWhatWasTyped()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                var gateway = await ShowSecretSettings(page);
                var box = FieldBox(page, "providers");
                box.Text = box.Text.Replace("__OPENCLAW_REDACTED__", "***", StringComparison.Ordinal)
                    .Replace("https://old.example.test", "https://new.example.test", StringComparison.Ordinal);
                var typed = box.Text.ReplaceLineEndings("\n");
                await WaitForRenderedConditionAsync(() => Pending(page).Count == 1, "the edit to be staged");

                await Save(page);
                Assert.Empty(gateway.Patches);
                Assert.Equal(["a.providers"], Pending(page).Keys.Cast<string>());
                Detail(page).UpdateLayout();
                await ui.YieldToRenderAsync();
                Assert.Equal(typed, ShownText(page, "providers"));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task ARefusedPlaceholderInAJsonBoxKeepsARealSecretTypedInItsOwnField()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                var gateway = await ShowSecretSettings(page);
                using var config = JsonDocument.Parse(SecretSettings);
                var section = config.RootElement.GetProperty("a");
                const string path = "a.providers.demo.apiKey";

                async Task TypeSecret(string value)
                {
                    await ShowDetail(page, "a.providers", section.GetProperty("providers"));
                    Detail(page).UpdateLayout();
                    await ui.YieldToRenderAsync();
                    FindDescendants<PasswordBox>(Detail(page)).Single().Password = value;
                    await WaitForRenderedConditionAsync(() => Equals(Pending(page)[path], value), "the secret to be staged");
                }

                await TypeSecret("first-secret");
                await ShowDetail(page, "a", section);
                Detail(page).UpdateLayout();
                await ui.YieldToRenderAsync();
                var box = FieldBox(page, "providers");
                box.Text = box.Text.Replace("first-secret", "***", StringComparison.Ordinal);
                await WaitForRenderedConditionAsync(() => Pending(page).Contains("a.providers"), "the JSON edit to be staged");
                await TypeSecret("second-secret");

                await Save(page);
                Assert.Empty(gateway.Patches);
                Assert.Contains(path, Assert.IsType<InfoBar>(page.FindName("StatusInfoBar")).Message, StringComparison.Ordinal);
                Assert.Equal("second-secret", Pending(page)[path]);
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    private const string SecretSettings = """
        {"a":{"apiKey":"__OPENCLAW_REDACTED__","note":"stored",
          "providers":{"demo":{"apiKey":"__OPENCLAW_REDACTED__","baseUrl":"https://old.example.test"}}}}
        """;

    private async Task<ConfigSaveGatewayProxy> ShowSecretSettings(ConfigPage page)
    {
        UnlockEditing(page);
        var gateway = UseGateway(page);
        using var schema = JsonDocument.Parse("""
            {"type":"object","properties":{"a":{"type":"object","properties":{
              "apiKey":{"type":"string"},"note":{"type":"string"},"providers":{"type":"object"}}}}}
            """);
        page.UpdateConfigSchema(schema.RootElement);
        using var response = JsonDocument.Parse($$"""{"hash":"h","parsed":{{SecretSettings}}}""");
        page.UpdateConfig(response.RootElement);
        await ShowDetail(page, "a", response.RootElement.GetProperty("parsed").GetProperty("a"));
        Detail(page).UpdateLayout();
        await ui.YieldToRenderAsync();
        return gateway;
    }
    private static void ClearSaveBase(ConfigPage page)
    {
        var field = typeof(ConfigPage).GetField("_editSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!;
        field.SetValue(page, field.FieldType.GetProperty("Empty")!.GetValue(null));
    }

    private static readonly JsonDocument UrlsSchema = JsonDocument.Parse("""
        {"type":"object","properties":{"a":{"type":"object","properties":{"urls":{"type":"array","items":{"type":"string"}}}}}}
        """);

    private static ConfigSaveGatewayProxy UseGateway(ConfigPage page)
    {
        var client = DispatchProxy.Create<IOperatorGatewayClient, ConfigSaveGatewayProxy>();
        typeof(ConfigPage).GetField("_gatewayClientOverride", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(page, new Func<IOperatorGatewayClient?>(() => client));
        return (ConfigSaveGatewayProxy)(object)client;
    }

    private static Task Save(ConfigPage page) =>
        (Task)typeof(ConfigPage).GetMethod("OnSaveAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(page, [])!;

    private static Panel Detail(ConfigPage page) => Assert.IsAssignableFrom<Panel>(page.FindName("DetailPanel"));

    private static FrameworkElement Placeholder(ConfigPage page) =>
        Assert.IsAssignableFrom<FrameworkElement>(typeof(ConfigPage)
            .GetField("DetailPlaceholder", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page));

    private static JsonElement ShownConfig(ConfigPage page)
    {
        var editor = Assert.Single(Detail(page).Children.OfType<SchemaConfigEditor>());
        return (JsonElement)typeof(SchemaConfigEditor)
            .GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(editor)!;
    }

    private static System.Collections.IDictionary Pending(ConfigPage page) =>
        (System.Collections.IDictionary)typeof(ConfigPage)
            .GetField("_pendingChanges", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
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

/// <summary>Records config writes so tests can check what a Save would send to the Gateway.</summary>
public class ConfigSaveGatewayProxy : DispatchProxy
{
    public List<(JsonElement Config, string? BaseHash, IReadOnlyList<string>? ReplacePaths)> Patches { get; } = [];

    public Queue<ConfigPatchResult> Results { get; } = new();

    /// <summary>What the client returns when the Gateway rejects a write because the config changed since it was loaded.</summary>
    public static ConfigPatchResult StaleResult()
    {
        var result = new ConfigPatchResult();
        typeof(ConfigPatchResult).GetProperty("HasStaleBaseHashSignal", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(result, true);
        return result;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method!.Name)
        {
            case "get_GrantedOperatorScopes": return new[] { "operator.admin" };
            case "PatchConfigDetailedAsync":
                Patches.Add((((JsonElement)args![0]!).Clone(), (string?)args[1], (IReadOnlyList<string>?)args[3]));
                return Task.FromResult(Results.TryDequeue(out var result) ? result : new ConfigPatchResult { Error = "recorded by test" });
            case "RequestConfigAsync": case "RequestConfigSchemaAsync": return Task.CompletedTask;
            default:
                if (method.Name.StartsWith("add_", StringComparison.Ordinal) ||
                    method.Name.StartsWith("remove_", StringComparison.Ordinal))
                    return null;
                throw new NotSupportedException(method.Name);
        }
    }
}
