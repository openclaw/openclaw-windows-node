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
            ["agents.list"] = new object(),
        };

        var updated = ConfigEditorModel.ApplyChanges(document.RootElement, changes);

        Assert.Equal(
            ["channels.slack.webhookUrls", "tools.allow"],
            ConfigEditorModel.DestructiveArrayPaths(document.RootElement, updated, changes));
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
