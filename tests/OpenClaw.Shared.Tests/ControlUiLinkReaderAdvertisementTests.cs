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
    [InlineData("bücher.example", "^/pull/[0-9]+$")]
    [InlineData("*.github.com", "^/pull/[0-9]+$")]
    [InlineData("github.com", "/pull/[0-9]+")]
    [InlineData("github.com", "^(?<bad$")]
    [InlineData("github.com", @"^/[]\p{Script=Latin}+$")]
    [InlineData("github.com", @"^/[^]$")]
    [InlineData("github.com", @"^/a]$")]
    [InlineData("github.com", @"^/[^\u{10001}-\u{10000}]+$")]
    [InlineData("github.com", @"^/[^\u{10000}-\u{FFFF}]+$")]
    [InlineData("github.com", @"^/[a-b\p{Script=Latin}-z]+$")]
    [InlineData("github.com", @"^/[^a-b\u{10001}-\u{10000}]+$")]
    [InlineData("github.com", @"^/[^a-b\uD800\uDC01-\u{10000}]+$")]
    [InlineData("github.com", @"^/[^a-b𐀁-\u{10000}]+$")]
    [InlineData("github.com", @"^/[a-😀-\u{1F600}-\u{1F500}]$")]
    [InlineData("github.com", @"^/[a-\uD83D\uDE00-\u{1F600}-\u{1F500}]$")]
    [InlineData("github.com", @"^/[a-😀-😁-😀]$")]
    public void Parse_RejectsInvalidHostsAndUnsupportedPatterns(string host, string pathPattern)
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

    [Fact]
    public void Parse_AcceptsJavaScriptUnicodeCodePointAndGeneralCategoryEscapes()
    {
        const string pattern = @"^/\u{61}pi/\p{Letter}+\u{1F600}+$";
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            controlUiLinkReaders = new[]
            {
                new
                {
                    pluginId = "example",
                    id = "reader",
                    label = "Reader",
                    linkReader = new
                    {
                        hosts = new[] { "example.com" },
                        pathPattern = pattern,
                        detailMethod = "example.read",
                    },
                },
            },
        }));

        var reader = Assert.Single(ControlUiLinkReaderAdvertisement.Parse(json.RootElement));

        Assert.Equal(pattern, reader.PathPattern);
        Assert.True(ControlUiLinkReaderAdvertisement.IsPathPatternMatch(
            "/api/item😀😀", pattern));
    }

    [Theory]
    [InlineData(@"^/\p{ASCII}+$", "/caf%C3%A9", true)]
    [InlineData(@"^/\p{ASCII}+$", "/café", false)]
    [InlineData(@"^/\P{ASCII}+$", "/é", true)]
    [InlineData(@"^/\P{ASCII}+$", "/cafe", false)]
    [InlineData(@"^/[\p{Script=Latin}]+$", "/cafe", true)]
    [InlineData(@"^/[\p{Script=Latin}]+$", "/caf%C3%A9", false)]
    [InlineData(@"^/[\P{Script=Latin}]+$", "/9-%", true)]
    [InlineData(@"^/[\P{Script=Latin}]+$", "/cafe", false)]
    [InlineData(@"^/\P{Script=Latin}+$", "/9-%", true)]
    [InlineData(@"^/\P{Script=Latin}+$", "/cafe", false)]
    public void IsPathPatternMatch_SupportsBoundedAsciiAndLatinScriptProperties(
        string pattern,
        string path,
        bool expected)
    {
        Assert.Equal(expected, ControlUiLinkReaderAdvertisement.IsPathPatternMatch(path, pattern));
    }

    [Theory]
    [InlineData(@"^/[a-z]😀*$", "/a", true)]
    [InlineData(@"^/a(?!😀?)b$", "/ab", false)]
    [InlineData(@"^/a(?!\uD83D\uDE00?)b$", "/ab", false)]
    public void IsPathPatternMatch_SupplementaryQuantifiersApplyToTheWholeCodePoint(
        string pattern,
        string path,
        bool expected) =>
        Assert.Equal(expected, ControlUiLinkReaderAdvertisement.IsPathPatternMatch(path, pattern));

    [Theory]
    [InlineData(@"^/[\p{ASCII}-z]+$")]
    [InlineData(@"^/[a-\p{ASCII}]+$")]
    [InlineData(@"^/[\p{Script=Latin}-z]+$")]
    [InlineData(@"^/[a-\p{Script=Latin}]+$")]
    [InlineData(@"^/[\p{Letter}-z]+$")]
    [InlineData(@"^/[\u{61}-\p{Script=Latin}]+$")]
    [InlineData(@"^/[\p{Script=Latin}-\u{7A}]+$")]
    public void IsPathPatternMatch_RejectsUnicodePropertiesAsCharacterClassRangeEndpoints(string pattern) =>
        Assert.False(ControlUiLinkReaderAdvertisement.IsPathPatternMatch("/abc", pattern));

    [Theory]
    [InlineData(@"^/[]\p{Script=Latin}+$", "/abc")]
    [InlineData(@"^/[^]$", "/x")]
    [InlineData(@"^/a]$", "/a]")]
    public void IsPathPatternMatch_RejectsEmptyOrUnmatchedJavaScriptCharacterClasses(
        string pattern,
        string path) =>
        Assert.False(ControlUiLinkReaderAdvertisement.IsPathPatternMatch(path, pattern));

    [Theory]
    [InlineData(@"^/[!-[\]]+$", "/]", true)]
    [InlineData(@"^/[!-[\]]+$", "/-", true)]
    [InlineData(@"^/[+-[]+$", "/[", true)]
    public void IsPathPatternMatch_TreatsOpeningBracketsAsLiteralsInsideClasses(
        string pattern,
        string path,
        bool expected) =>
        Assert.Equal(expected, ControlUiLinkReaderAdvertisement.IsPathPatternMatch(path, pattern));

    [Fact]
    public void IsPathPatternMatch_HandlesEscapedClosingBracketBeforeUnicodeProperty()
    {
        const string pattern = @"^/[\]\p{Script=Latin}]+$";

        Assert.True(ControlUiLinkReaderAdvertisement.IsPathPatternMatch("/]abc", pattern));
    }

    [Theory]
    [InlineData(@"^/[-\p{Script=Latin}]+$", "/-abc")]
    [InlineData(@"^/[\p{Script=Latin}-]+$", "/abc-")]
    [InlineData(@"^/[\-\p{Script=Latin}]+$", "/-abc")]
    [InlineData(@"^/[\p{Script=Latin}\-]+$", "/abc-")]
    [InlineData(@"^/[a-z-\p{Script=Latin}]+$", "/ABC")]
    [InlineData(@"^/[\u{61}-\u{7A}-\p{Script=Latin}]+$", "/ABC")]
    public void IsPathPatternMatch_PreservesLeadingTrailingAndEscapedHyphens(
        string pattern,
        string path) =>
        Assert.True(ControlUiLinkReaderAdvertisement.IsPathPatternMatch(path, pattern));

    [Theory]
    [InlineData(@"^/[!--\p{Script=Latin}]+$", "/ABC", true)]
    [InlineData(@"^/[!--\p{Script=Latin}]+$", "/9", false)]
    [InlineData(@"^/[^!--\p{Script=Latin}]+$", "/9", true)]
    [InlineData(@"^/[^!--\p{Script=Latin}]+$", "/ABC", false)]
    [InlineData(@"^/[\--0-\p{Script=Latin}]+$", "/9", false)]
    [InlineData(@"^/[\--0-\p{Script=Latin}]+$", "/ABC", true)]
    public void IsPathPatternMatch_PreservesJavaScriptHyphenRangeSemantics(
        string pattern,
        string path,
        bool expected) =>
        Assert.Equal(expected, ControlUiLinkReaderAdvertisement.IsPathPatternMatch(path, pattern));

    [Theory]
    [InlineData(@"^/[^\u{10001}-\u{10000}]+$", "/abc", false)]
    [InlineData(@"^/[^\u{10000}-\u{FFFF}]+$", "/abc", false)]
    [InlineData(@"^/[^\u{10000}-\u{10001}]+$", "/abc", true)]
    [InlineData(@"^/[a-\u{10001}]+$", "/abc", true)]
    [InlineData(@"^/(?:[😀-😁]|[a-z])+$", "/abc", true)]
    [InlineData(@"^/(?:[\uD83D\uDE00-\uD83D\uDE01]|[a-z])+$", "/abc", true)]
    [InlineData(@"^/(?:[\u{10000}-😁]|[a-z])+$", "/abc", true)]
    [InlineData(@"^/(?:[😀-\u{1F601}]|[a-z])+$", "/abc", true)]
    [InlineData(@"^/[a-😀-\p{L}]+$", "/abc", true)]
    [InlineData(@"^/[😀-😁]$", "/a", false)]
    [InlineData(@"^/[\uD83D\uDE00-\uD83D\uDE01]$", "/a", false)]
    [InlineData(@"^/[a-😀-\p{L}]$", "/-", true)]
    public void IsPathPatternMatch_ValidatesAstralCodePointRanges(
        string pattern,
        string path,
        bool expected) =>
        Assert.Equal(expected, ControlUiLinkReaderAdvertisement.IsPathPatternMatch(path, pattern));

    [Theory]
    [InlineData(@"^/[a-b\p{Script=Latin}-z]+$", "/ABC")]
    [InlineData(@"^/[^a-b\u{10001}-\u{10000}]+$", "/xyz")]
    [InlineData(@"^/[^a-b\uD800\uDC01-\u{10000}]+$", "/xyz")]
    [InlineData(@"^/[^a-b𐀁-\u{10000}]+$", "/xyz")]
    [InlineData(@"^/[a-😀-\u{1F600}-\u{1F500}]$", "/xyz")]
    [InlineData(@"^/[a-\uD83D\uDE00-\u{1F600}-\u{1F500}]$", "/xyz")]
    public void IsPathPatternMatch_RejectsRangeEndpointsAfterPriorRange(
        string pattern,
        string path) =>
        Assert.False(ControlUiLinkReaderAdvertisement.IsPathPatternMatch(path, pattern));

    [Fact]
    public void Parse_TrimsDescriptorStringsAndTreatsAnEmptyOptionalIconAsMissing()
    {
        using var json = JsonDocument.Parse("""
            {
              "controlUiLinkReaders": [
                {
                  "pluginId": " github ",
                  "id": " pull-request ",
                  "label": " Pull request ",
                  "icon": "",
                  "linkReader": {
                    "hosts": ["xn--bcher-kva.example"],
                    "pathPattern": " ^/pull/[0-9]+$ ",
                    "detailMethod": " controlUi.githubDetail "
                  }
                }
              ]
            }
            """);

        var reader = Assert.Single(ControlUiLinkReaderAdvertisement.Parse(json.RootElement));

        Assert.Equal("github", reader.PluginId);
        Assert.Equal("pull-request", reader.Id);
        Assert.Equal("Pull request", reader.Label);
        Assert.Null(reader.Icon);
        Assert.Equal("^/pull/[0-9]+$", reader.PathPattern);
        Assert.Equal("controlUi.githubDetail", reader.DetailMethod);
    }
}
