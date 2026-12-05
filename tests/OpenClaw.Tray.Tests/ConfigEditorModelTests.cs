using System.Text.Json;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests;

public class ConfigEditorModelTests
{
    [Theory]
    [InlineData("optional.enabled", "optional")]
    [InlineData("optional", "optional")]
    [InlineData("optional.nested.value", "optional.nested")]
    [InlineData("rootValue", "")]
    [InlineData("optional.missing", null)]
    public void SearchResolvesTheSchemaSectionIndependentlyOfSavedValues(string path, string? expected)
    {
        using var schema = JsonDocument.Parse("""
        {"type":"object","properties":{
          "optional":{"type":"object","properties":{
            "enabled":{"type":"boolean"},
            "nested":{"type":"object","properties":{"value":{"type":"string"}}}}},
          "rootValue":{"type":"string"}
        }}
        """);
        Assert.Equal(expected, ConfigEditorModel.ResolveSearchSection(schema.RootElement, path));
    }

    [Fact]
    public void CaptureSnapshot_UsesParsedRootAndBaseHash()
    {
        using var document = JsonDocument.Parse("""
        {
          "path": "/tmp/openclaw.json",
          "baseHash": "abc123",
          "parsed": {
            "gateway": {
              "reload": {
                "mode": "hybrid"
              }
            }
          }
        }
        """);

        var snapshot = ConfigEditorModel.CaptureSnapshot(document.RootElement);

        Assert.True(snapshot.HasRoot);
        Assert.Equal("abc123", snapshot.BaseHash);
        Assert.Equal("hybrid", snapshot.Root.GetProperty("gateway").GetProperty("reload").GetProperty("mode").GetString());
    }

    [Fact]
    public void ApplyChanges_UpdatesNestedValuesAndPreservesUnrelatedConfig()
    {
        using var document = JsonDocument.Parse("""
        {
          "gateway": {
            "reload": {
              "mode": "hybrid",
              "interval": 5
            }
          },
          "channels": {
            "slack": {
              "enabled": false
            }
          }
        }
        """);

        var updated = ConfigEditorModel.ApplyChanges(
            document.RootElement,
            new Dictionary<string, object?>
            {
                ["gateway.reload.mode"] = "manual",
                ["gateway.reload.interval"] = 10L,
                ["channels.slack.enabled"] = true,
            });

        Assert.Equal("manual", updated.GetProperty("gateway").GetProperty("reload").GetProperty("mode").GetString());
        Assert.Equal(10, updated.GetProperty("gateway").GetProperty("reload").GetProperty("interval").GetInt64());
        Assert.True(updated.GetProperty("channels").GetProperty("slack").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public void ApplyRelativeChanges_OverlaysOnlySelectedSectionDrafts()
    {
        using var document = JsonDocument.Parse("""
        {
          "mode": "hybrid",
          "interval": 5
        }
        """);

        var updated = ConfigEditorModel.ApplyRelativeChanges(
            document.RootElement,
            "gateway.reload",
            new Dictionary<string, object?>
            {
                ["gateway.reload.mode"] = "manual",
                ["gateway.other.value"] = "ignored"
            });

        Assert.Equal("manual", updated.GetProperty("mode").GetString());
        Assert.Equal(5, updated.GetProperty("interval").GetInt32());
        Assert.False(updated.TryGetProperty("other", out _));
    }

    [Fact]
    public void ApplyChanges_AcceptsJsonElementArrayValues()
    {
        using var document = JsonDocument.Parse("""
        {
          "routes": []
        }
        """);
        using var routes = JsonDocument.Parse("""
        [
          { "name": "primary", "enabled": true }
        ]
        """);

        var updated = ConfigEditorModel.ApplyChanges(
            document.RootElement,
            new Dictionary<string, object?>
            {
                ["routes"] = routes.RootElement.Clone(),
            });

        var route = updated.GetProperty("routes")[0];
        Assert.Equal("primary", route.GetProperty("name").GetString());
        Assert.True(route.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public void ApplyChanges_IgnoresUnsupportedPlainObjectValues()
    {
        using var document = JsonDocument.Parse("""
        {
          "secret": "existing",
          "mode": "hybrid"
        }
        """);

        var updated = ConfigEditorModel.ApplyChanges(
            document.RootElement,
            new Dictionary<string, object?>
            {
                ["secret"] = new object(),
                ["mode"] = "manual",
            });

        Assert.Equal("existing", updated.GetProperty("secret").GetString());
        Assert.Equal("manual", updated.GetProperty("mode").GetString());
    }

    [Fact]
    public void DestructiveArrayPaths_ListsOnlyChangedArraysThatLoseEntries()
    {
        using var document = JsonDocument.Parse("""
        {
          "tools": { "allow": ["read", "write"], "deny": ["exec"] },
          "channels": { "slack": { "webhookUrls": ["https://a", "https://b"] } },
          "agents": { "list": ["main"] }
        }
        """);
        var changes = new Dictionary<string, object?>
        {
            ["tools.allow"] = new object?[] { "read", "exec" },
            ["tools.deny"] = new object?[] { "exec", "rm" },
            ["channels.slack.webhookUrls"] = new object?[] { "https://b" },
            // The editor's "keep the stored value" marker leaves the array unchanged.
            ["agents.list"] = new object(),
        };

        var updated = ConfigEditorModel.ApplyChanges(document.RootElement, changes);

        Assert.Equal(
            ["channels.slack.webhookUrls", "tools.allow"],
            ConfigEditorModel.DestructiveArrayPaths(document.RootElement, updated, changes));
    }

    [Fact]
    public void DestructiveArrayPaths_ListsDeletedArrays()
    {
        using var document = JsonDocument.Parse("""
        {
          "agents": { "list": ["main"] },
          "tools": { "allow": ["read"], "deny": ["exec"] },
          "channels": { "slack": { "webhookUrls": ["https://a"] } }
        }
        """);
        using var tools = JsonDocument.Parse("""{ "deny": ["exec"] }""");
        var changes = new Dictionary<string, object?>
        {
            ["agents.list"] = null,
            ["tools"] = tools.RootElement.Clone(),
            ["channels.slack"] = "off",
        };

        var updated = ConfigEditorModel.ApplyChanges(document.RootElement, changes);

        // tools.allow is omitted from the replacement object, and a merge patch keeps omitted keys.
        Assert.Equal(
            ["agents.list", "channels.slack.webhookUrls"],
            ConfigEditorModel.DestructiveArrayPaths(document.RootElement, updated, changes));
    }

    [Fact]
    public void DestructiveArrayPaths_ListsIdKeyedArraysOnlyWhenAnIdIsRemoved()
    {
        using var document = JsonDocument.Parse("""
        {
          "agents": { "list": [
            { "id": "main", "name": "Main", "tools": { "allow": ["read", "write"] } },
            { "id": "ops", "name": "Ops", "tools": { "allow": ["exec"] } }
          ] }
        }
        """);
        using var renamed = JsonDocument.Parse("""
        [
          { "id": "main", "name": "Renamed", "tools": { "allow": ["read", "write", "web"] } },
          { "id": "ops", "name": "Ops", "tools": { "allow": ["exec"] } }
        ]
        """);
        using var narrowed = JsonDocument.Parse("""
        [
          { "id": "main", "name": "Main", "tools": { "allow": ["read"] } },
          { "id": "ops", "name": "Ops", "tools": { "allow": ["exec"] } }
        ]
        """);
        using var removed = JsonDocument.Parse("""[ { "id": "main", "name": "Main", "tools": { "allow": ["read", "write"] } } ]""");
        using var duplicated = JsonDocument.Parse("""[ { "id": "main" }, { "id": "main" } ]""");

        string[] PathsFor(JsonElement list)
        {
            var changes = new Dictionary<string, object?> { ["agents.list"] = list.Clone() };
            var updated = ConfigEditorModel.ApplyChanges(document.RootElement, changes);
            return [.. ConfigEditorModel.DestructiveArrayPaths(document.RootElement, updated, changes)];
        }

        Assert.Empty(PathsFor(renamed.RootElement));
        Assert.Equal(["agents.list[].tools.allow"], PathsFor(narrowed.RootElement));
        Assert.Equal(["agents.list"], PathsFor(removed.RootElement));
        // Duplicate ids are left to the Gateway's duplicate-id rejection rather than replaced.
        Assert.Empty(PathsFor(duplicated.RootElement));
    }

    [Fact]
    public void DestructiveArrayPaths_TreatsRedactedEntriesAsStoredValues()
    {
        const string Redacted = "__OPENCLAW_REDACTED__";
        using var document = JsonDocument.Parse($$"""{ "slack": { "webhookUrls": ["{{Redacted}}", "{{Redacted}}"] } }""");

        string[] PathsFor(params string[] urls)
        {
            var changes = new Dictionary<string, object?> { ["slack.webhookUrls"] = urls };
            var updated = ConfigEditorModel.ApplyChanges(document.RootElement, changes);
            return [.. ConfigEditorModel.DestructiveArrayPaths(document.RootElement, updated, changes)];
        }

        Assert.Empty(PathsFor(Redacted, Redacted, "https://new"));
        Assert.Equal(["slack.webhookUrls"], PathsFor(Redacted));
        Assert.Equal(["slack.webhookUrls"], PathsFor(Redacted, "https://replacement"));
    }

    [Fact]
    public void PrepareSave_ReportsRemovalsFromArraysAnotherWriterChanged()
    {
        using var editBase = JsonDocument.Parse(
            """{ "tools": { "allow": ["read", "write"], "deny": ["exec"] }, "agents": { "list": [{ "id": "a" }, { "id": "b" }] } }""");
        // Another writer appended to tools.allow and added agent c before this stale save was retried.
        using var current = JsonDocument.Parse(
            """{ "tools": { "allow": ["read", "write", "web"], "deny": ["exec"] }, "agents": { "list": [{ "id": "a" }, { "id": "b" }, { "id": "c" }] } }""");
        var changes = new Dictionary<string, object?>
        {
            ["tools.allow"] = new object?[] { "read" },
            ["tools.deny"] = new object?[] { "rm" },
            ["agents.list"] = new object?[] { new Dictionary<string, object?> { ["id"] = "a" } },
        };

        var (_, replacePaths, conflicts) = ConfigEditorModel.PrepareSave(current.RootElement, changes, editBase.RootElement);

        Assert.Equal(["agents.list", "tools.allow", "tools.deny"], replacePaths);
        Assert.Equal(["agents.list", "tools.allow"], conflicts);
        Assert.Empty(ConfigEditorModel.PrepareSave(current.RootElement, changes, null).Conflicts);

        // Another writer emptied a list the user had narrowed: nothing is removed from the refreshed
        // config, but saving would resurrect the user's remaining entries.
        using var emptied = JsonDocument.Parse("""{ "tools": { "allow": [], "deny": ["exec"] } }""");
        var narrowed = new Dictionary<string, object?> { ["tools.allow"] = new object?[] { "read" } };
        var emptiedSave = ConfigEditorModel.PrepareSave(emptied.RootElement, narrowed, editBase.RootElement);
        Assert.Empty(emptiedSave.ReplacePaths);
        Assert.Equal(["tools.allow"], emptiedSave.Conflicts);

        var rebased = ConfigEditorModel.RebaseSection(editBase.RootElement, current.RootElement, "tools");
        Assert.Equal(
            ["agents.list"],
            ConfigEditorModel.ArrayPathsChangedSince(current.RootElement, rebased, replacePaths));
        Assert.Empty(ConfigEditorModel.ArrayPathsChangedSince(
            current.RootElement,
            ConfigEditorModel.RebaseSection(rebased, current.RootElement, "agents"),
            replacePaths));
    }

    [Fact]
    public void ConfigPageKeepsTheStaleEditBaseUntilSaveDiscardOrReset()
    {
        // Tray.Tests cannot drive ConfigPage saves. Temporarily invalid JSON empties the pending
        // changes, so clearing the stale base there would let a corrected edit delete another writer's entries.
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI", "Pages", "ConfigPage.xaml.cs"));
        var applyEdits = source[source.IndexOf("private void ApplyEditorChanges", StringComparison.Ordinal)..
            source.IndexOf("private void OnSave(", StringComparison.Ordinal)];
        Assert.DoesNotContain("_staleEditBase", applyEdits);
        // Field initializer plus the save-success, Discard and no-read resets.
        Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(
            source, @"_staleEditBase = ConfigEditorSnapshot\.Empty;").Count);
        Assert.Contains("if (conflicts.Count > 0)", source);
    }

    [Fact]
    public void DestructiveArrayPaths_IsEmptyForAppendsReordersAndNewArrays()
    {
        using var document = JsonDocument.Parse("""{ "tools": { "allow": ["read", "write"] } }""");
        var changes = new Dictionary<string, object?>
        {
            ["tools.allow"] = new object?[] { "write", "read", "exec" },
            ["tools.deny"] = new object?[] { "exec" },
        };

        var updated = ConfigEditorModel.ApplyChanges(document.RootElement, changes);

        Assert.Empty(ConfigEditorModel.DestructiveArrayPaths(document.RootElement, updated, changes));
    }

    [Fact]
    public void DestructiveArrayPaths_ListsNestedArraysReplacedThroughAnObjectChange()
    {
        using var document = JsonDocument.Parse("""{ "tools": { "allow": ["read", "write"], "mode": "on" } }""");
        using var tools = JsonDocument.Parse("""{ "allow": ["read"], "mode": "off" }""");
        var changes = new Dictionary<string, object?> { ["tools"] = tools.RootElement.Clone() };

        var updated = ConfigEditorModel.ApplyChanges(document.RootElement, changes);

        Assert.Equal(["tools.allow"], ConfigEditorModel.DestructiveArrayPaths(document.RootElement, updated, changes));
    }
}
