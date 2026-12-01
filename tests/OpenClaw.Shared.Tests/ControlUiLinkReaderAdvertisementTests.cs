using System.Text.Json;
using OpenClaw.Shared;

namespace OpenClaw.Shared.Tests;

public sealed class ControlUiLinkReaderAdvertisementTests
{
    [Fact]
    public void Parse_ReturnsOnlyValidBoundedAndUniqueReaders()
    {
        using var json = JsonDocument.Parse("""
            {
              "controlUiLinkReaders": [
                {
                  "pluginId": "github",
                  "id": "pull-request",
                  "label": "Pull request",
                  "linkReader": {
                    "hosts": ["github.com"],
                    "pathPattern": "^/owner/repo/pull/[0-9]+$",
                    "detailMethod": "github.detail",
                    "previewMethod": "github.preview",
                    "sessionScoped": true
                  }
                },
                {
                  "pluginId": "github",
                  "id": "pull-request",
                  "label": "Duplicate",
                  "linkReader": {
                    "hosts": ["github.com"],
                    "pathPattern": "^/owner/repo/pull/[0-9]+$",
                    "detailMethod": "controlUi.githubDetail"
                  }
                },
                {
                  "pluginId": "other-plugin",
                  "id": "reader",
                  "label": "Insecure",
                  "linkReader": {
                    "hosts": ["*.github.com"],
                    "pathPattern": "^/owner/repo/pull/[0-9]+$",
                    "detailMethod": "unsafe.read"
                  }
                }
              ]
            }
            """);

        var readers = ControlUiLinkReaderAdvertisement.Parse(json.RootElement);

        var reader = Assert.Single(readers);
        Assert.Equal("github", reader.PluginId);
        Assert.Equal("pull-request", reader.Id);
        Assert.Equal("github.detail", reader.DetailMethod);
        Assert.Equal("github.preview", reader.PreviewMethod);
        Assert.True(reader.SessionScoped);
        Assert.False(reader.Progressive);
    }

    [Theory]
    [InlineData("GitHub.com", "^/pull/[0-9]+$")]
    [InlineData("github.com:443", "^/pull/[0-9]+$")]
    [InlineData("*.github.com", "^/pull/[0-9]+$")]
    [InlineData("github.com", "/pull/[0-9]+")]
    [InlineData("github.com", "^(?<bad$")]
    public void Parse_RejectsInvalidHostsAndPatterns(string host, string pathPattern)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            controlUiLinkReaders = new[]
            {
                new
                {
                    pluginId = "example",
                    id = "reader",
                    label = "Reader",
                    linkReader = new { hosts = new[] { host }, pathPattern, detailMethod = "controlUi.read" }
                }
            }
        }));

        Assert.Empty(ControlUiLinkReaderAdvertisement.Parse(json.RootElement));
    }

    [Fact]
    public void Parse_MissingCatalogReturnsEmpty()
    {
        using var json = JsonDocument.Parse("""{"features":{"methods":["plugin.read"]}}""");

        Assert.Empty(ControlUiLinkReaderAdvertisement.Parse(json.RootElement));
    }

    [Fact]
    public void Parse_AcceptsBoundedReaderMethodsWithoutNamespaceAssumptions()
    {
        using var json = JsonDocument.Parse("""
            {
              "controlUiLinkReaders": [
                {
                  "pluginId": "linear",
                  "id": "reader",
                  "label": "Reader",
                  "linkReader": {
                    "hosts": ["linear.app"],
                    "pathPattern": "^/item/[0-9]+$",
                    "detailMethod": "linear_issue.read",
                    "previewMethod": "read_preview",
                    "imageMethod": "issueImage"
                  }
                }
              ]
            }
            """);

        var readers = ControlUiLinkReaderAdvertisement.Parse(json.RootElement);
        var reader = Assert.Single(readers);
        Assert.Equal("linear_issue.read", reader.DetailMethod);
        Assert.Equal("read_preview", reader.PreviewMethod);
        Assert.Equal("issueImage", reader.ImageMethod);
    }
}
