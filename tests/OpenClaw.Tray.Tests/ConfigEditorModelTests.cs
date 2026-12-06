using System.Text.Json;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests;

public class ConfigEditorModelTests
{
    [Fact]
    public void TreeTreatsRedactedObjectAsOpaqueWithoutLosingSiblingSections()
    {
        using var document = JsonDocument.Parse("""
        {"plugins":{"entries":{"onepassword":"[REDACTED]","other":{"enabled":true}}}}
        """);

        var entries = document.RootElement.GetProperty("plugins").GetProperty("entries");
        Assert.Equal("[REDACTED]", ConfigEditorModel.ResolveChildForTree(entries, "onepassword")?.GetString());
        Assert.True(ConfigEditorModel.ResolveChildForTree(entries, "other")?.GetProperty("enabled").GetBoolean());
        Assert.Null(ConfigEditorModel.ResolveChildForTree(
            entries.GetProperty("onepassword"), "enabled"));
        Assert.True(ConfigEditorModel.TryResolveOpaqueAncestor(
            document.RootElement, "plugins.entries.onepassword.config.token",
            out var ancestorPath, out var ancestor));
        Assert.Equal("plugins.entries.onepassword", ancestorPath);
        Assert.Equal("[REDACTED]", ancestor.GetString());
        Assert.False(ConfigEditorModel.TryResolveOpaqueAncestor(
            document.RootElement, "plugins.entries.other.missing.value", out _, out _));
    }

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
}
