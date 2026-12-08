using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using OpenClawTray.Controls;
using OpenClawTray.Pages;

namespace OpenClaw.Tray.UITests;

/// <summary>Exercises secret-array rendering and editing through the real schema editor.</summary>
[Collection(UICollection.Name)]
public sealed class ConfigSensitiveArrayTests(UIThreadFixture ui)
{
    private static readonly TimeSpan ChangeTimeout = TimeSpan.FromSeconds(
        int.TryParse(Environment.GetEnvironmentVariable("OPENCLAW_CONFIG_TEST_TIMEOUT_SECONDS"), out var seconds)
            && seconds > 0 ? seconds : 30);

    [Theory]
    [InlineData("webhookUrls")]
    [InlineData("apiTokens")]
    public async Task StoredSensitiveArrayEntriesStayBlankAndClearingAReplacementKeepsTheOriginal(string name)
    {
        await ui.RunOnUIAsync(async () =>
        {
            var editor = await CreateEditorAsync(name, ["https://example.test/first", "https://example.test/second"]);
            try
            {
                await ui.YieldToRenderAsync();
                var passwords = Descendants<PasswordBox>(editor).ToArray();
                Assert.Equal(2, passwords.Length);
                Assert.Empty(Descendants<TextBox>(editor));
                Assert.All(passwords, password =>
                {
                    Assert.Empty(password.Password);
                    Assert.Equal("Leave blank to keep existing value", password.PlaceholderText);
                });
                Assert.Empty(editor.GetChanges());

                await ChangeAsync(editor, () => passwords[0].Password = "https://example.test/replacement");
                Assert.Equal(
                    new object?[] { "https://example.test/replacement", "https://example.test/second" },
                    Assert.IsType<object?[]>(editor.GetChanges()[name]));

                await ChangeAsync(editor, () => passwords[0].Password = "");
                Assert.Same(SchemaConfigEditor.RemovePendingValue, editor.GetChanges()[name]);
                Assert.Empty(editor.GetValidationErrors());
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task ReadOnlySensitiveArraysStayMaskedAndUneditable()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var editor = await CreateEditorAsync("webhookUrls",
                ["https://example.test/first", "https://example.test/second"], ""","readOnly":true""");
            try
            {
                await ui.YieldToRenderAsync();
                Assert.Empty(Descendants<TextBox>(editor));
                var password = Assert.Single(Descendants<PasswordBox>(editor));
                Assert.False(password.IsEnabled);
                Assert.DoesNotContain("example.test", password.Password);
                Assert.Empty(editor.GetChanges());
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task RemovingEveryRowOfADefaultSensitiveListIsKeptAsAnEdit()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var editor = await CreateEditorAsync("webhookUrls", null,
                ""","default":["https://example.test/default"]""");
            try
            {
                await ui.YieldToRenderAsync();
                Assert.Single(Descendants<PasswordBox>(editor));
                await ChangeAsync(editor, () => Invoke(Descendants<Button>(editor).First()));

                Assert.Equal(Array.Empty<object?>(), Assert.IsType<object?[]>(editor.GetChanges()["webhookUrls"]));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task RemovingAndAddingSensitiveEntriesPreservesUntouchedStoredEntries()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var editor = await CreateEditorAsync("webhookUrls", ["https://example.test/first", "https://example.test/second"]);
            try
            {
                await ui.YieldToRenderAsync();
                var buttons = Descendants<Button>(editor).ToArray();
                await ChangeAsync(editor, () => Invoke(buttons[0]));
                await ui.YieldToRenderAsync();
                Assert.Equal(new object?[] { "https://example.test/second" },
                    Assert.IsType<object?[]>(editor.GetChanges()["webhookUrls"]));

                await ChangeAsync(editor, () => Invoke(buttons[^1]));
                await ui.YieldToRenderAsync();
                var passwords = Descendants<PasswordBox>(editor).ToArray();
                Assert.Equal(2, passwords.Length);
                Assert.Empty(passwords[1].PlaceholderText);
                await ChangeAsync(editor, () => passwords[1].Password = "https://example.test/new");
                Assert.Equal(new object?[] { "https://example.test/second", "https://example.test/new" },
                    Assert.IsType<object?[]>(editor.GetChanges()["webhookUrls"]));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task RedactedEntriesCannotShiftOntoAnotherStoredSecret()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var editor = await CreateEditorAsync("webhookUrls", [Redacted, Redacted, Redacted]);
            try
            {
                await ui.YieldToRenderAsync();
                var buttons = Descendants<Button>(editor).Take(3).ToArray();
                Assert.Equal([false, false, true], buttons.Select(button => button.IsEnabled));

                // A placeholder earlier in the array still blocks every non-last removal.
                var passwords = Descendants<PasswordBox>(editor).ToArray();
                await ChangeAsync(editor, () => passwords[1].Password = "https://example.test/new1");
                await ChangeAsync(editor, () => passwords[2].Password = "https://example.test/new2");
                Assert.Equal([false, false, true], buttons.Select(button => button.IsEnabled));

                await ChangeAsync(editor, () => passwords[0].Password = "https://example.test/new0");
                Assert.Equal([true, true, true], buttons.Select(button => button.IsEnabled));

                await ChangeAsync(editor, () => Invoke(buttons[0]));
                await ui.YieldToRenderAsync();
                Assert.Equal(new object?[] { "https://example.test/new1", "https://example.test/new2" },
                    Assert.IsType<object?[]>(editor.GetChanges()["webhookUrls"]));

                // Clearing a shifted row must not send a placeholder that the Gateway would
                // restore from a different stored entry at the row's new index.
                Assert.All(passwords[1..], box => Assert.Empty(box.PlaceholderText));
                await ChangeAsync(editor, () => passwords[1].Password = "");
                var changes = Assert.IsType<object?[]>(editor.GetChanges()["webhookUrls"]);
                Assert.Equal(new object?[] { "", "https://example.test/new2" }, changes);
                Assert.DoesNotContain(RestoreLikeGateway(changes), value => StoredUrls.Contains(value));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Theory]
    [InlineData("webhookUrls")]
    [InlineData("privateKey")]
    [InlineData("nsec")]
    public async Task TypingTheRedactionMarkerDoesNotUnlockRemovingAHiddenEntry(string name)
    {
        await ui.RunOnUIAsync(async () =>
        {
            var editor = await CreateEditorAsync(name, [Redacted, Redacted]);
            try
            {
                await ui.YieldToRenderAsync();
                var passwords = Descendants<PasswordBox>(editor).ToArray();
                Assert.Equal(2, passwords.Length);
                Assert.Empty(Descendants<TextBox>(editor));
                Assert.All(passwords, password => Assert.Empty(password.Password));
                var buttons = Descendants<Button>(editor).Take(2).ToArray();
                Assert.Equal([false, true], buttons.Select(button => button.IsEnabled));

                // The Gateway still restores a typed marker by position, so it is not a replacement.
                await ChangeAsync(editor, () => passwords[1].Password = "replacement1");
                await ChangeAsync(editor, () => passwords[0].Password = Redacted);
                Assert.Equal([false, true], buttons.Select(button => button.IsEnabled));

                await ChangeAsync(editor, () => passwords[0].Password = "replacement0");
                Assert.Equal([true, true], buttons.Select(button => button.IsEnabled));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task RemovingTheLastRedactedEntryKeepsEarlierStoredEntries()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var editor = await CreateEditorAsync("webhookUrls", [Redacted, Redacted, Redacted]);
            try
            {
                await ui.YieldToRenderAsync();
                var buttons = Descendants<Button>(editor).Take(3).ToArray();
                await ChangeAsync(editor, () => Invoke(buttons[2]));
                await ui.YieldToRenderAsync();
                var changes = Assert.IsType<object?[]>(editor.GetChanges()["webhookUrls"]);
                Assert.Equal(new object?[] { StoredUrls[0], StoredUrls[1] }, RestoreLikeGateway(changes));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    private const string Redacted = "__OPENCLAW_REDACTED__";
    private static readonly string[] StoredUrls =
        ["https://example.test/stored0", "https://example.test/stored1", "https://example.test/stored2"];

    // Mirrors the Gateway's positional restore of redacted primitive array entries.
    private static object?[] RestoreLikeGateway(object?[] incoming) =>
        incoming.Select((value, index) => value is Redacted
            ? index < StoredUrls.Length ? StoredUrls[index] : null
            : value).ToArray();

    [Fact]
    public async Task OrdinaryStringArraysKeepTheirVisibleValues()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var editor = await CreateEditorAsync("webhookUrlsExtra", ["https://example.test/public"]);
            try
            {
                await ui.YieldToRenderAsync();
                Assert.Empty(Descendants<PasswordBox>(editor));
                var text = Assert.Single(Descendants<TextBox>(editor));
                Assert.Equal("https://example.test/public", text.Text);
                await ChangeAsync(editor, () => text.Text = "updated");
                Assert.Equal(new object?[] { "updated" },
                    Assert.IsType<object?[]>(editor.GetChanges()["webhookUrlsExtra"]));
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
    public async Task ReopeningASectionKeepsAnUnsavedAppendWhenItsRowReturnsToTheDraft(bool gatewayPushedTheAppend)
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                using var schema = JsonDocument.Parse("""
                    {"type":"object","properties":{"slack":{"type":"object","properties":{
                      "webhookUrls":{"type":"array","items":{"type":"string"}}}}}}
                    """);
                const string Appended = "https://example.test/appended";
                using var editBase = JsonDocument.Parse($$$"""{"slack":{"webhookUrls":["{{{Redacted}}}"]}}""");
                // A Gateway push while edits are pending refreshes the server snapshot but not the save base.
                using var server = gatewayPushedTheAppend
                    ? JsonDocument.Parse($$$"""{"slack":{"webhookUrls":["{{{Redacted}}}","{{{Appended}}}"]}}""")
                    : JsonDocument.Parse(editBase.RootElement.GetRawText());
                var draft = new object?[] { Redacted, Appended };
                SetField(page, "_lastSchema", (JsonElement?)schema.RootElement.Clone());
                SetField(page, "_editSnapshot", Snapshot(editBase.RootElement.Clone()));
                SetField(page, "_serverSnapshot", Snapshot(server.RootElement.Clone()));
                UnlockEditing(page);
                var pending = (Dictionary<string, object?>)GetField(page, "_pendingChanges");
                pending["slack.webhookUrls"] = draft;
                // The draft started while the save base was shown.
                ((Dictionary<string, object?>)GetField(page, "_draftBaselines"))["slack.webhookUrls"] =
                    editBase.RootElement.GetProperty("slack").GetProperty("webhookUrls").Clone();

                typeof(ConfigPage).GetMethod("ShowDetail", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(page, ["slack", server.RootElement.GetProperty("slack").Clone()]);
                var detail = Assert.IsType<StackPanel>(page.FindName("DetailPanel"));
                var editor = Assert.Single(detail.Children.OfType<SchemaConfigEditor>());
                Assert.True(editor.IsEnabled);
                await ui.YieldToRenderAsync();
                editor.UpdateLayout();

                var appended = Descendants<PasswordBox>(editor).ToArray()[1];
                await ChangeAsync(editor, () => appended.Password = "https://example.test/typo");
                // Proves the page receives the editor's changes before the row returns to the draft.
                Assert.Equal(new object?[] { Redacted, "https://example.test/typo" },
                    Assert.IsType<object?[]>(pending["slack.webhookUrls"]));
                await ChangeAsync(editor, () => appended.Password = "");

                // The row is back to the unsaved draft, which still differs from the config Save diffs against.
                Assert.Equal(draft, Assert.IsType<object?[]>(pending["slack.webhookUrls"]));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task CancelingTheLastEditRerendersAgainstTheNewerGatewayConfig()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                const string Pushed = "https://example.test/pushed";
                using var editBase = JsonDocument.Parse($$$"""{"slack":{"webhookUrls":["{{{Redacted}}}"]}}""");
                // Another writer appended a URL while the user's own append was pending.
                using var server = JsonDocument.Parse($$$"""{"slack":{"webhookUrls":["{{{Redacted}}}","{{{Pushed}}}"]}}""");
                var pending = MountSection(page, editBase, server,
                    new() { ["slack.webhookUrls"] = new object?[] { Redacted, "https://example.test/draft" } },
                    out var editor);
                await ui.YieldToRenderAsync();
                editor.UpdateLayout();

                await ChangeAsync(editor, () => Invoke(Descendants<Button>(editor).Take(2).Last()));
                Assert.Empty(pending);
                await ui.YieldToRenderAsync();

                // The detail now shows the pushed URL and removing it is a real change.
                var detail = Assert.IsType<StackPanel>(page.FindName("DetailPanel"));
                var refreshed = Assert.Single(detail.Children.OfType<SchemaConfigEditor>());
                Assert.NotSame(editor, refreshed);
                refreshed.UpdateLayout();
                Assert.Equal(2, Descendants<PasswordBox>(refreshed).Count());
                await ChangeAsync(refreshed, () => Invoke(Descendants<Button>(refreshed).Take(2).Last()));
                Assert.Equal(new object?[] { Redacted }, Assert.IsType<object?[]>(pending["slack.webhookUrls"]));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task OpeningASectionDuringADeferredRefreshFinishesTheRefresh()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                const string Pushed = "https://example.test/pushed";
                using var editBase = JsonDocument.Parse($$$"""{"slack":{"webhookUrls":["{{{Redacted}}}"]}}""");
                using var server = JsonDocument.Parse($$$"""{"slack":{"webhookUrls":["{{{Redacted}}}","{{{Pushed}}}"]}}""");
                var pending = MountSection(page, editBase, server,
                    new() { ["slack.webhookUrls"] = new object?[] { Redacted, "https://example.test/draft" } },
                    out var editor);
                await ui.YieldToRenderAsync();
                editor.UpdateLayout();

                // Another field is invalid, so the refresh after canceling the draft is deferred.
                await ChangeAsync(editor, () =>
                {
                    Invoke(Descendants<Button>(editor).Take(2).Last());
                    ApplyEditorChanges(page, new() { ["extra"] = "not json" });
                });
                Assert.Empty(pending);
                Assert.True((bool)GetField(page, "_detailRefreshPending"));
                Assert.NotSame(GetField(page, "_serverSnapshot"), GetField(page, "_editSnapshot"));

                // Tree navigation renders the section through ShowDetailWithProgress.
                var show = (Task)typeof(ConfigPage)
                    .GetMethod("ShowDetailWithProgress", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(page, ["slack", server.RootElement.GetProperty("slack").Clone()])!;
                await show.WaitAsync(ChangeTimeout);

                Assert.False((bool)GetField(page, "_detailRefreshPending"));
                Assert.Same(GetField(page, "_serverSnapshot"), GetField(page, "_editSnapshot"));
                var detail = Assert.IsType<StackPanel>(page.FindName("DetailPanel"));
                var mounted = Assert.Single(detail.Children.OfType<SchemaConfigEditor>());
                Assert.NotSame(editor, mounted);
                mounted.UpdateLayout();
                Assert.Equal(2, Descendants<PasswordBox>(mounted).Count());
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task AGatewayUpdateDuringNavigationMountsTheRowsTheSaveHashDescribes()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                using var older = JsonDocument.Parse($$$"""{"slack":{"webhookUrls":["{{{Redacted}}}"]}}""");
                using var newer = JsonDocument.Parse($$$"""{"slack":{"webhookUrls":["{{{Redacted}}}","https://example.test/pushed"]}}""");
                MountSection(page, older, older, [], out _);
                SetField(page, "_editSnapshot", Snapshot(older.RootElement.Clone(), "older"));
                SetField(page, "_serverSnapshot", GetField(page, "_editSnapshot"));

                // Tree navigation captures the section, then yields before rendering it.
                var show = (Task)typeof(ConfigPage)
                    .GetMethod("ShowDetailWithProgress", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(page, ["slack", older.RootElement.GetProperty("slack").Clone()])!;
                // A Gateway update lands during that wait; with no drafts it also becomes the save base.
                var pushed = Snapshot(newer.RootElement.Clone(), "newer");
                SetField(page, "_serverSnapshot", pushed);
                SetField(page, "_editSnapshot", pushed);
                await show.WaitAsync(ChangeTimeout);

                var detail = Assert.IsType<StackPanel>(page.FindName("DetailPanel"));
                var mounted = Assert.Single(detail.Children.OfType<SchemaConfigEditor>());
                mounted.UpdateLayout();
                Assert.Equal(2, Descendants<PasswordBox>(mounted).Count());
                Assert.Equal("newer", GetField(page, "_editSnapshot").GetType().GetProperty("BaseHash")!
                    .GetValue(GetField(page, "_editSnapshot")));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task CancelingTheLastEditWhileAnotherFieldIsInvalidRerendersOnceItIsFixed()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                const string Pushed = "https://example.test/pushed";
                using var editBase = JsonDocument.Parse($$$"""{"slack":{"webhookUrls":["{{{Redacted}}}"]}}""");
                using var server = JsonDocument.Parse($$$"""{"slack":{"webhookUrls":["{{{Redacted}}}","{{{Pushed}}}"]}}""");
                var pending = MountSection(page, editBase, server,
                    new() { ["slack.webhookUrls"] = new object?[] { Redacted, "https://example.test/draft" } },
                    out var editor);
                await ui.YieldToRenderAsync();
                editor.UpdateLayout();
                var saveBase = GetField(page, "_editSnapshot");

                // Another field turns invalid before the queued refresh runs, then gets fixed.
                await ChangeAsync(editor, () =>
                {
                    Invoke(Descendants<Button>(editor).Take(2).Last());
                    ApplyEditorChanges(page, new() { ["extra"] = "not json" });
                });
                Assert.Empty(pending);
                await ui.YieldToRenderAsync();
                var detail = Assert.IsType<StackPanel>(page.FindName("DetailPanel"));
                Assert.Same(editor, Assert.Single(detail.Children.OfType<SchemaConfigEditor>()));
                // The stale editor keeps saving against the config it shows until it is refreshed.
                Assert.Same(saveBase, GetField(page, "_editSnapshot"));
                ApplyEditorChanges(page, []);
                await ui.YieldToRenderAsync();
                Assert.Same(GetField(page, "_serverSnapshot"), GetField(page, "_editSnapshot"));

                // The refresh ran, so removing a row is measured against the pushed list, not the older one.
                var refreshed = Assert.Single(detail.Children.OfType<SchemaConfigEditor>());
                Assert.NotSame(editor, refreshed);
                refreshed.UpdateLayout();
                Assert.Equal(2, Descendants<PasswordBox>(refreshed).Count());
                await ChangeAsync(refreshed, () => Invoke(Descendants<Button>(refreshed).Take(2).Last()));
                Assert.Equal(new object?[] { Redacted }, Assert.IsType<object?[]>(pending["slack.webhookUrls"]));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task CancelingAListEditWhileAnotherEditRemainsShowsTheNewerGatewayList()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                const string Pushed = "https://example.test/pushed";
                using var editBase = JsonDocument.Parse($$$"""{"slack":{"botName":"old","webhookUrls":["{{{Redacted}}}"]}}""");
                using var server = JsonDocument.Parse($$$"""{"slack":{"botName":"old","webhookUrls":["{{{Redacted}}}","{{{Pushed}}}"]}}""");
                var pending = MountSection(page, editBase, server, new()
                {
                    ["slack.botName"] = "new",
                    ["slack.webhookUrls"] = new object?[] { Redacted, "https://example.test/draft" },
                }, out var editor);
                await ui.YieldToRenderAsync();
                editor.UpdateLayout();

                await ChangeAsync(editor, () => Invoke(Descendants<Button>(editor).Take(2).Last()));
                Assert.False(pending.ContainsKey("slack.webhookUrls"));
                await ui.YieldToRenderAsync();

                var detail = Assert.IsType<StackPanel>(page.FindName("DetailPanel"));
                var refreshed = Assert.Single(detail.Children.OfType<SchemaConfigEditor>());
                Assert.NotSame(editor, refreshed);
                refreshed.UpdateLayout();
                Assert.Equal(2, Descendants<PasswordBox>(refreshed).Count());
                await ChangeAsync(refreshed, () => Invoke(Descendants<Button>(refreshed).Take(2).Last()));
                Assert.Equal(new object?[] { Redacted }, Assert.IsType<object?[]>(pending["slack.webhookUrls"]));
                Assert.Equal("new", pending["slack.botName"]);
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task EmptyingAListTheGatewayPushedIsKeptAsAnEdit()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                using var editBase = JsonDocument.Parse("""{"slack":{"botName":"old"}}""");
                using var server = JsonDocument.Parse($$$"""{"slack":{"botName":"old","webhookUrls":["{{{Redacted}}}"]}}""");
                var pending = MountSection(page, editBase, server, new() { ["slack.botName"] = "new" }, out var editor);
                await ui.YieldToRenderAsync();
                editor.UpdateLayout();

                await ChangeAsync(editor, () => Invoke(Descendants<Button>(editor).First()));

                // The save base has no list, so the empty list differs from it and must be saved.
                Assert.Equal(Array.Empty<object?>(), Assert.IsType<object?[]>(pending["slack.webhookUrls"]));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task RemovingARowFromAPushedListWithoutADraftIsKept()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                using var editBase = JsonDocument.Parse($$$"""{"slack":{"botName":"old","webhookUrls":["{{{Redacted}}}"]}}""");
                // Another writer appended a URL while an unrelated field was being edited.
                using var server = JsonDocument.Parse($$$"""{"slack":{"botName":"old","webhookUrls":["{{{Redacted}}}","{{{Redacted}}}"]}}""");
                var pending = MountSection(page, editBase, server, new() { ["slack.botName"] = "new" }, out var editor);
                await ui.YieldToRenderAsync();
                editor.UpdateLayout();
                Assert.Equal(2, Descendants<PasswordBox>(editor).Count());

                await ChangeAsync(editor, () => Invoke(Descendants<Button>(editor).Take(2).Last()));

                // The shown list was the Gateway's, so the removal differs from it even though it matches the older config.
                Assert.Equal(new object?[] { Redacted }, Assert.IsType<object?[]>(pending["slack.webhookUrls"]));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task AddingAndRemovingARowInAMissingListLeavesNothingToSave()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                using var config = JsonDocument.Parse("""{"slack":{"botName":"old"}}""");
                var pending = MountSection(page, config, config, new() { ["slack.botName"] = "new" }, out var editor);
                await ui.YieldToRenderAsync();
                editor.UpdateLayout();

                await ChangeAsync(editor, () => Invoke(Descendants<Button>(editor).Last()));
                Assert.True(pending.ContainsKey("slack.webhookUrls"));
                editor.UpdateLayout();
                await ChangeAsync(editor, () => Invoke(Descendants<Button>(editor).First()));

                Assert.False(pending.ContainsKey("slack.webhookUrls"));
                Assert.Equal("new", pending["slack.botName"]);
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }
    [Fact]
    public async Task ReopeningAClearedDefaultListKeepsTheEmptyListAfterATemporaryRow()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                using var config = JsonDocument.Parse("""{"slack":{"botName":"old"}}""");
                var pending = MountSection(page, config, config, new(), out var editor,
                    ""","default":["https://example.test/default"]""");
                await ui.YieldToRenderAsync();
                editor.UpdateLayout();
                await ChangeAsync(editor, () => Invoke(Descendants<Button>(editor).First()));
                Assert.Equal(Array.Empty<object?>(), Assert.IsType<object?[]>(pending["slack.webhookUrls"]));

                // The draft started from an absent list showing the default, not from an explicit null.
                var reopened = Reopen(page, config);
                await ui.YieldToRenderAsync();
                reopened.UpdateLayout();
                await ChangeAsync(reopened, () => Invoke(Descendants<Button>(reopened).Last()));
                reopened.UpdateLayout();
                await ChangeAsync(reopened, () => Invoke(Descendants<Button>(reopened).First()));

                Assert.Equal(Array.Empty<object?>(), Assert.IsType<object?[]>(pending["slack.webhookUrls"]));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task ReopeningASectionKeepsARemovalFromAPushedList()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                using var editBase = JsonDocument.Parse($$$"""{"slack":{"botName":"old","webhookUrls":["{{{Redacted}}}"]}}""");
                using var server = JsonDocument.Parse($$$"""{"slack":{"botName":"old","webhookUrls":["{{{Redacted}}}","{{{Redacted}}}"]}}""");
                var pending = MountSection(page, editBase, server, new() { ["slack.botName"] = "new" }, out var editor);
                await ui.YieldToRenderAsync();
                editor.UpdateLayout();
                await ChangeAsync(editor, () => Invoke(Descendants<Button>(editor).Take(2).Last()));
                Assert.Equal(new object?[] { Redacted }, Assert.IsType<object?[]>(pending["slack.webhookUrls"]));

                // Reopen, then add and remove a temporary row: the list is back to the staged removal.
                var reopened = Reopen(page, server);
                await ui.YieldToRenderAsync();
                reopened.UpdateLayout();
                await ChangeAsync(reopened, () => Invoke(Descendants<Button>(reopened).Last()));
                reopened.UpdateLayout();
                await ChangeAsync(reopened, () => Invoke(Descendants<Button>(reopened).Take(2).Last()));

                Assert.Equal(new object?[] { Redacted }, Assert.IsType<object?[]>(pending["slack.webhookUrls"]));
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task RemovingYourOwnRowAfterAPushPopulatedTheListLeavesNothingToSave()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                using var config = JsonDocument.Parse("""{"slack":{"botName":"old"}}""");
                var pending = MountSection(page, config, config, new() { ["slack.botName"] = "new" }, out var editor);
                await ui.YieldToRenderAsync();
                editor.UpdateLayout();
                await ChangeAsync(editor, () => Invoke(Descendants<Button>(editor).Last()));
                editor.UpdateLayout();
                await ChangeAsync(editor, () => Descendants<PasswordBox>(editor).Single().Password = "https://example.test/mine");

                // Another writer created the list while the user's row was unsaved.
                using var server = JsonDocument.Parse($$$"""{"slack":{"botName":"old","webhookUrls":["{{{Redacted}}}"]}}""");
                var reopened = Reopen(page, server);
                await ui.YieldToRenderAsync();
                reopened.UpdateLayout();
                await ChangeAsync(reopened, () => Invoke(Descendants<Button>(reopened).First()));

                // The list was absent when the user started, so removing their row must not empty the pushed list.
                Assert.False(pending.ContainsKey("slack.webhookUrls"));
                Assert.Equal("new", pending["slack.botName"]);
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    [Fact]
    public async Task LosingReadPermissionClearsFieldBaselinesAndAnInFlightSectionRender()
    {
        await ui.RunOnUIAsync(async () =>
        {
            var page = new ConfigPage();
            ui.Container.Children.Add(page);
            try
            {
                using var config = JsonDocument.Parse($$$"""{"slack":{"webhookUrls":["{{{Redacted}}}"]}}""");
                MountSection(page, config, config,
                    new() { ["slack.webhookUrls"] = new object?[] { Redacted, "https://example.test/draft" } },
                    out _);
                Assert.NotEmpty((Dictionary<string, object?>)GetField(page, "_draftBaselines"));

                // Tree navigation starts a section render, then the token loses operator.read before it mounts.
                var show = (Task)typeof(ConfigPage)
                    .GetMethod("ShowDetailWithProgress", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(page, ["slack", config.RootElement.GetProperty("slack").Clone()])!;
                SetPermission(page, "NoRead");
                typeof(ConfigPage).GetMethod("UpdatePermissionBanner", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(page, []);
                await show.WaitAsync(ChangeTimeout);

                Assert.Empty((Dictionary<string, object?>)GetField(page, "_draftBaselines"));
                Assert.Null((((string, JsonElement))GetField(page, "_detailBaseline")).Item1);
                Assert.Empty(Assert.IsType<StackPanel>(page.FindName("DetailPanel")).Children.OfType<SchemaConfigEditor>());
                var overlay = Assert.IsAssignableFrom<UIElement>(typeof(ConfigPage)
                    .GetField("DetailLoadingOverlay", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page));
                Assert.Equal(Visibility.Collapsed, overlay.Visibility);
            }
            finally
            {
                ui.Container.Children.Clear();
            }
        });
    }

    private Dictionary<string, object?> MountSection(
        ConfigPage page, JsonDocument editBase, JsonDocument server, Dictionary<string, object?> draft,
        out SchemaConfigEditor editor, string webhookSchemaExtra = "")
    {
        using var schema = JsonDocument.Parse($$$$$$$"""
            {"type":"object","properties":{"slack":{"type":"object","properties":{
              "botName":{"type":"string"},
              "webhookUrls":{"type":"array","items":{"type":"string"}{{{{{{{webhookSchemaExtra}}}}}}}}}}}}
            """);
        SetField(page, "_lastSchema", (JsonElement?)schema.RootElement.Clone());
        SetField(page, "_editSnapshot", Snapshot(editBase.RootElement.Clone()));
        SetField(page, "_serverSnapshot", Snapshot(server.RootElement.Clone()));
        UnlockEditing(page);
        var pending = (Dictionary<string, object?>)GetField(page, "_pendingChanges");
        var draftBaselines = (Dictionary<string, object?>)GetField(page, "_draftBaselines");
        foreach (var (path, value) in draft)
        {
            pending[path] = value;
            // Seeded drafts started while the save base was shown.
            draftBaselines[path] = editBase.RootElement.GetProperty("slack")
                .TryGetProperty(path["slack.".Length..], out var shown) ? shown.Clone() : null;
        }
        editor = Reopen(page, server);
        return pending;
    }

    // Models another field in the section reporting (or clearing) a validation error.
    private static void ApplyEditorChanges(ConfigPage page, Dictionary<string, string> errors) =>
        typeof(ConfigPage).GetMethod("ApplyEditorChanges", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(page, ["slack", new SchemaConfigChangedEventArgs([], errors)]);

    private static SchemaConfigEditor Reopen(ConfigPage page, JsonDocument server)
    {
        SetField(page, "_serverSnapshot", Snapshot(server.RootElement.Clone()));
        typeof(ConfigPage).GetMethod("ShowDetail", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(page, ["slack", server.RootElement.GetProperty("slack").Clone()]);
        var detail = Assert.IsType<StackPanel>(page.FindName("DetailPanel"));
        var editor = Assert.Single(detail.Children.OfType<SchemaConfigEditor>());
        editor.UpdateLayout();
        return editor;
    }

    private static object Snapshot(JsonElement root, string hash = "base-hash")
    {
        var type = typeof(ConfigPage).GetField("_editSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!.FieldType;
        return Activator.CreateInstance(type, root, hash)!;
    }

    private static void UnlockEditing(ConfigPage page) => SetPermission(page, "ReadWrite");

    private static void SetPermission(ConfigPage page, string state)
    {
        var field = typeof(ConfigPage).GetField("_permissionStateOverride", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var stateType = field.FieldType.GetGenericArguments()[0];
        var value = Expression.Constant(Enum.Parse(stateType, state), stateType);
        field.SetValue(page, Expression.Lambda(field.FieldType, value).Compile());
    }

    private static object GetField(ConfigPage page, string name) =>
        typeof(ConfigPage).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;

    private static void SetField(ConfigPage page, string name, object? value) =>
        typeof(ConfigPage).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, value);

    private async Task<SchemaConfigEditor> CreateEditorAsync(string name, string[]? values, string extraSchema = "")
    {
        using var schema = JsonDocument.Parse($$$"""
            {"type":"object","properties":{
              "{{{name}}}":{"type":"array","items":{"type":"string"}{{{extraSchema}}}}
            }}
            """);
        var config = values is null
            ? JsonSerializer.SerializeToElement(new Dictionary<string, string[]>())
            : JsonSerializer.SerializeToElement(new Dictionary<string, string[]> { [name] = values });
        var editor = new SchemaConfigEditor();
        editor.LoadSchema(schema.RootElement.Clone(), config);
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        editor.Loaded += (_, _) => loaded.TrySetResult();
        ui.Container.Children.Add(editor);
        await loaded.Task.WaitAsync(ChangeTimeout);
        editor.UpdateLayout();
        return editor;
    }

    private static void Invoke(Button button) =>
        Assert.IsAssignableFrom<IInvokeProvider>(
            new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private static async Task ChangeAsync(SchemaConfigEditor editor, Action change)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, SchemaConfigChangedEventArgs args) => changed.TrySetResult();
        editor.ConfigChanged += OnChanged;
        try
        {
            change();
            await changed.Task.WaitAsync(ChangeTimeout);
        }
        finally
        {
            editor.ConfigChanged -= OnChanged;
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        IEnumerable<DependencyObject> children = root switch
        {
            UserControl { Content: { } content } => [content],
            Panel panel => panel.Children.Cast<DependencyObject>(),
            Border { Child: { } child } => [child],
            ContentControl { Content: DependencyObject content } => [content],
            _ => []
        };
        foreach (var child in children)
        {
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
}
