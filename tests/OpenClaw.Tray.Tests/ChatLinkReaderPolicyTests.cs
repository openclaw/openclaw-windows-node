using System.Text.Json;
using System.Text.RegularExpressions;
using OpenClaw.Shared;
using OpenClawTray.Chat;

namespace OpenClaw.Tray.Tests;

public sealed class ChatLinkReaderPolicyTests
{
    private static readonly ControlUiLinkReaderDescriptor Reader = new(
        "github", "pull-request", "Pull request", null,
        ["github.com"], "^/owner/repo/pull/[0-9]+$", "controlUi.githubDetail",
        "controlUi.githubPreview", null, true, false);

    [Theory]
    [InlineData("operator.read", true)]
    [InlineData("operator.write", true)]
    [InlineData("operator.admin", true)]
    [InlineData("operator.pairing", false)]
    [InlineData("node.invoke", false)]
    public void LinkReaderAuthorization_UsesGatewayReadScopeImplications(string scope, bool expected) =>
        Assert.Equal(expected, ChatLinkReaderPolicy.HasReadScope([scope]));

    [Theory]
    [InlineData("FORBIDDEN", null, true)]
    [InlineData("UNAUTHORIZED", null, true)]
    [InlineData("UNKNOWN", "MISSING_SCOPE", true)]
    [InlineData("UNKNOWN", GatewayRequestErrors.SessionParticipationRequired, true)]
    [InlineData("UNAVAILABLE", null, false)]
    public void LinkReaderAuthorizationFailure_RecognizesOnlyExplicitDenials(
        string code, string? detailCode, bool expected)
    {
        var exception = GatewayRequestErrors.Create("Gateway request failed", code, detailCode);

        Assert.Equal(expected, ChatLinkReaderPolicy.IsAuthorizationFailure(exception));
    }

    [Fact]
    public void LinkReaderAuthorizationFailure_RecognizesLocalAuthorizationRejection() =>
        Assert.True(ChatLinkReaderPolicy.IsAuthorizationFailure(new UnauthorizedAccessException()));

    [Fact]
    public void LinkReaderRequestMethod_MustBelongToAnAdvertisedReader()
    {
        Assert.True(ChatLinkReaderPolicy.IsReaderMethod("controlUi.githubDetail", [Reader]));
        Assert.True(ChatLinkReaderPolicy.IsReaderMethod("controlUi.githubPreview", [Reader]));
        Assert.False(ChatLinkReaderPolicy.IsReaderMethod("sessions.delete", [Reader]));
        Assert.False(ChatLinkReaderPolicy.IsReaderMethod("controlUi.linkPreview", [Reader]));
    }

    [Fact]
    public void ReaderCatalogAuthorityRequiresTheSameReadyConnectionEpochAroundTheRead()
    {
        Assert.True(ChatLinkReaderPolicy.IsReaderCatalogSnapshotAuthoritative(
            readyBeforeRead: true, connectionEpochBeforeRead: 7,
            readyAfterRead: true, connectionEpochAfterRead: 7));
        Assert.False(ChatLinkReaderPolicy.IsReaderCatalogSnapshotAuthoritative(
            readyBeforeRead: true, connectionEpochBeforeRead: 7,
            readyAfterRead: false, connectionEpochAfterRead: null));
        Assert.False(ChatLinkReaderPolicy.IsReaderCatalogSnapshotAuthoritative(
            readyBeforeRead: true, connectionEpochBeforeRead: 7,
            readyAfterRead: true, connectionEpochAfterRead: 8));
        Assert.False(ChatLinkReaderPolicy.IsReaderCatalogSnapshotAuthoritative(
            readyBeforeRead: true, connectionEpochBeforeRead: null,
            readyAfterRead: true, connectionEpochAfterRead: null));
    }

    [Theory]
    [InlineData("http://example.com/path")]
    [InlineData("https://example.com/path?q=1#section")]
    public void BrowserNavigationPolicy_AllowsOnlyAbsoluteHttpAndHttps(string address) =>
        Assert.True(ChatBrowserNavigationPolicy.IsAllowed(new Uri(address)));

    [Theory]
    [InlineData("mailto:user@example.com")]
    [InlineData("file:///C:/Users/example/file.txt")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://user@example.com/path")]
    public void BrowserNavigationPolicy_RejectsOtherSchemesAndCredentials(string address) =>
        Assert.False(ChatBrowserNavigationPolicy.IsAllowed(new Uri(address)));

    private const string WebChatUrl = "https://gateway.example/?token=synthetic";

    [Theory]
    [InlineData("https://gateway.example/chat?session=main", "https://link.example/page?q=1#top")]
    [InlineData("https://GATEWAY.example:443/", "http://link.example/page")]
    public void WebChatLink_AcceptsHttpLinksFromTheGatewayPage(string source, string url) =>
        Assert.Equal(new Uri(url), ChatBrowserNavigationPolicy.WebChatLink(source, WebChatUrl, OpenLink(url)));

    [Theory]
    [InlineData("https://foreign.example/")]
    [InlineData("https://gateway.example.foreign.example/")]
    [InlineData("http://gateway.example/")]
    [InlineData("https://gateway.example:8443/")]
    [InlineData("about:blank")]
    [InlineData("")]
    public void WebChatLink_RefusesOtherOrigins(string source) =>
        Assert.Null(ChatBrowserNavigationPolicy.WebChatLink(source, WebChatUrl, OpenLink("https://link.example/")));

    [Fact]
    public void WebChatLink_MatchesAnInternationalGatewayHostWithTheBrowsersSpelling() =>
        Assert.NotNull(ChatBrowserNavigationPolicy.WebChatLink(
            "https://xn--bcher-kva.example/chat", "https://bücher.example/chat", OpenLink("https://link.example/")));

    [Fact]
    public void WebChatLink_RefusesEveryPageWithoutACurrentGateway() =>
        Assert.Null(ChatBrowserNavigationPolicy.WebChatLink(WebChatUrl, null, OpenLink("https://link.example/")));

    [Theory]
    [InlineData("mailto:user@link.example")]
    [InlineData("tel:+15550100")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("ms-settings:privacy")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://user@link.example/")]
    [InlineData("/relative")]
    public void WebChatLink_RefusesLinksTheUrlCheckRejects(string url) =>
        Assert.Null(ChatBrowserNavigationPolicy.WebChatLink(WebChatUrl, WebChatUrl, OpenLink(url)));

    [Fact]
    public void WebChatLink_RefusesOversizedLinks() =>
        Assert.Null(ChatBrowserNavigationPolicy.WebChatLink(
            WebChatUrl, WebChatUrl, OpenLink("https://link.example/" + new string('a', 8192))));

    [Theory]
    [InlineData("""{"type":"start-update","url":"https://link.example/","target":"external"}""")]
    [InlineData("""{"type":"open-link","url":"https://link.example/","target":"inline"}""")]
    [InlineData("""{"type":"open-link","url":["https://link.example/"],"target":"external"}""")]
    [InlineData("""{"type":"open-link","target":"external"}""")]
    [InlineData("\"https://link.example/\"")]
    [InlineData("null")]
    public void WebChatLink_RefusesOtherMessages(string json) =>
        Assert.Null(ChatBrowserNavigationPolicy.WebChatLink(WebChatUrl, WebChatUrl, json));

    private static string OpenLink(string url) =>
        JsonSerializer.Serialize(new { type = "open-link", url, target = "external" });

    [Fact]
    public void BrowserTabKey_IgnoresOnlyTheFragment()
    {
        var first = ChatBrowserNavigationPolicy.TabKey(new Uri("https://example.com/path?q=1#first"));
        var second = ChatBrowserNavigationPolicy.TabKey(new Uri("https://example.com/path?q=1#second"));
        var differentQuery = ChatBrowserNavigationPolicy.TabKey(new Uri("https://example.com/path?q=2#first"));

        Assert.Equal(first, second);
        Assert.NotEqual(first, differentQuery);
    }

    [Fact]
    public void BrowserPopupPolicy_RequiresUserInitiationAndAllowedHttpAddress()
    {
        var uri = new Uri("https://example.com/popup");

        Assert.True(ChatBrowserNavigationPolicy.IsAllowedPopup(true, uri));
        Assert.False(ChatBrowserNavigationPolicy.IsAllowedPopup(false, uri));
        Assert.False(ChatBrowserNavigationPolicy.IsAllowedPopup(true, new Uri("javascript:alert(1)")));
    }

    [Fact]
    public void BrowserAddressUsesPendingNavigationBeforeTheLastCommittedUrl()
    {
        var previous = new Uri("https://example.com/previous");
        var requested = "https://example.com/requested";
        var pending = new Uri("https://example.net/current");

        Assert.Equal(pending, ChatBrowserNavigationPolicy.ActiveAddressUri(pending, requested, previous));
        Assert.Equal(new Uri(requested), ChatBrowserNavigationPolicy.ActiveAddressUri(null, requested, previous));
        Assert.Equal(previous, ChatBrowserNavigationPolicy.ActiveAddressUri(null, "javascript:alert(1)", previous));
    }

    [Fact]
    public void FailedBrowserNavigationUsesAllowedSourceOrFallsBackToLastGoodAddress()
    {
        var previous = new Uri("https://example.com/previous");
        var failedDestination = new Uri("https://example.net/unavailable");

        Assert.Equal(failedDestination, ChatBrowserNavigationPolicy.ResolveFailedNavigationAddress(
            failedDestination, previous.AbsoluteUri, previous));
        Assert.Equal(previous, ChatBrowserNavigationPolicy.ResolveFailedNavigationAddress(
            new Uri("about:blank"), previous.AbsoluteUri, previous));
        Assert.Equal(previous, ChatBrowserNavigationPolicy.ResolveFailedNavigationAddress(
            null, null, previous));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void BrowserHostClosesTabsOnlyAfterItRemainsUnloaded(bool isLoaded, bool shouldClose) =>
        Assert.Equal(shouldClose, ChatBrowserNavigationPolicy.ShouldCloseTabsAfterUnload(isLoaded));

    [Fact]
    public void BrowserProfileIdentity_IsGatewayAndPrincipalScopedWithoutExposingPrincipalId()
    {
        const string gatewayId = "8f0ea812-4b9d-4c62-8a7b-8ad040e609b4";
        const string firstPrincipal = "user-private";
        var first = ChatBrowserProfileIdentity.Create(gatewayId, firstPrincipal);
        var samePrincipal = ChatBrowserProfileIdentity.Create(gatewayId, firstPrincipal);
        var otherPrincipal = ChatBrowserProfileIdentity.Create(gatewayId, "another-user");
        var otherGateway = ChatBrowserProfileIdentity.Create(
            "2caa39f2-4c33-41b8-98a4-6cb6bd6d3905", firstPrincipal);

        Assert.Equal(first, samePrincipal);
        Assert.NotEqual(first, otherPrincipal);
        Assert.NotEqual(first, otherGateway);
        Assert.DoesNotContain(firstPrincipal, first, StringComparison.Ordinal);
        Assert.True(ChatBrowserProfileIdentity.TryParse(first, out var identity));
        Assert.Equal("8f0ea8124b9d4c628a7b8ad040e609b4", identity.GatewayKey);
        Assert.Equal($"{identity.GatewayKey}:{identity.PrincipalKey}", identity.EnvironmentKey);
        Assert.False(ChatBrowserProfileIdentity.TryParse("not-a-profile", out _));

        const string setupGatewayId = "0a93d7e4c15b824f";
        var setupProfile = ChatBrowserProfileIdentity.Create(setupGatewayId, firstPrincipal);
        Assert.NotNull(setupProfile);
        Assert.True(ChatBrowserProfileIdentity.TryParse(setupProfile, out var setupIdentity));
        Assert.StartsWith("h", setupIdentity.GatewayKey, StringComparison.Ordinal);
        Assert.DoesNotContain(setupGatewayId, setupProfile, StringComparison.Ordinal);
        Assert.Equal(setupProfile, ChatBrowserProfileIdentity.Create(setupGatewayId, firstPrincipal));
    }

    [Theory]
    [InlineData("https://github.com/owner/repo/pull/42")]
    [InlineData("https://github.com/owner/repo/pull/42?tab=files")]
    public void TryResolveReader_AcceptsExactHttpsHostAndAnchoredPath(string address)
    {
        Assert.True(ChatLinkReaderPolicy.TryResolveReader(new Uri(address), [Reader], out var match));
        Assert.Same(Reader, match);
    }

    [Fact]
    public void TryResolveReader_MatchesInternationalizedHostsByTheirPunycodeHostname()
    {
        var reader = Reader with { Hosts = ["xn--bcher-kva.example"] };

        Assert.True(ChatLinkReaderPolicy.TryResolveReader(
            new Uri("https://bücher.example/owner/repo/pull/42"), [reader], out var match));
        Assert.Same(reader, match);
    }

    [Fact]
    public void TryResolveReader_SupportsJavaScriptUnicodeCodePointAndCategoryEscapes()
    {
        var reader = Reader with { PathPattern = @"^/\u{61}pi/\p{General_Category=Letter}+$" };

        Assert.True(ChatLinkReaderPolicy.TryResolveReader(
            new Uri("https://github.com/api/item"), [reader], out var match));
        Assert.Same(reader, match);
    }

    [Fact]
    public void TryResolveReader_MatchesLatinScriptAgainstEncodedUriPath()
    {
        var reader = Reader with { PathPattern = @"^/owner/repo/pull/\p{Script=Latin}+$" };

        Assert.True(ChatLinkReaderPolicy.TryResolveReader(
            new Uri("https://github.com/owner/repo/pull/review"), [reader], out var match));
        Assert.Same(reader, match);

        Assert.False(ChatLinkReaderPolicy.TryResolveReader(
            new Uri("https://github.com/owner/repo/pull/café"), [reader], out _));
    }

    [Theory]
    [InlineData(@"^/[\p{ASCII}-z]+$")]
    [InlineData(@"^/[\p{Script=Latin}-z]+$")]
    public void TryResolveReader_FallsBackWhenAdvertisedReaderHasInvalidPropertyRange(string pathPattern)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            controlUiLinkReaders = new[]
            {
                new
                {
                    pluginId = "github",
                    id = "reader",
                    label = "Reader",
                    linkReader = new
                    {
                        hosts = new[] { "github.com" },
                        pathPattern,
                        detailMethod = "controlUi.reader",
                    },
                },
            },
        }));
        var readers = ControlUiLinkReaderAdvertisement.Parse(json.RootElement);

        Assert.Empty(readers);
        var uri = new Uri("https://github.com/abc");
        Assert.False(ChatLinkReaderPolicy.TryResolveReader(uri, readers, out _));
        Assert.False(ChatLinkReaderPolicy.TryResolveReader(
            uri, [Reader with { PathPattern = pathPattern }], out _));
    }

    [Fact]
    public void TryResolveReader_RejectsInvalidIdnHostWithoutThrowing()
    {
        Assert.True(Uri.TryCreate(
            "https://a\uFFFDb.example/owner/repo/pull/42", UriKind.Absolute, out var uri));

        Assert.False(ChatLinkReaderPolicy.TryResolveReader(uri, [Reader], out _));
    }

    [Theory]
    [InlineData("http://github.com/owner/repo/pull/42")]
    [InlineData("https://github.com:444/owner/repo/pull/42")]
    [InlineData("https://user@github.com/owner/repo/pull/42")]
    [InlineData("https://notgithub.com/owner/repo/pull/42")]
    [InlineData("https://github.com/owner/repo/pull/42/extra")]
    public void TryResolveReader_RejectsNonmatchingTargets(string address)
    {
        Assert.False(ChatLinkReaderPolicy.TryResolveReader(new Uri(address), [Reader], out _));
    }

    [Fact]
    public void TryResolveReader_SkipsOnlyThePatternThatTimesOut()
    {
        const string slowPattern = "^/(a+)+$";
        var slowReader = Reader with { PathPattern = slowPattern };
        var matchingReader = Reader with
        {
            PluginId = "fast",
            Id = "fast",
            PathPattern = "^/a+!$",
        };
        var uri = new Uri($"https://github.com/{new string('a', 4096)}!");

        Assert.Throws<RegexMatchTimeoutException>(() => Regex.IsMatch(
            uri.AbsolutePath, slowPattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)));
        Assert.True(ChatLinkReaderPolicy.TryResolveReader(uri, [slowReader, matchingReader], out var resolved));
        Assert.Same(matchingReader, resolved);
    }

    [Fact]
    public void TryResolveReader_LeavesProgressiveTargetsInTheBrowserUntilSectionsAreSupported()
    {
        var progressiveReader = Reader with { Progressive = true };

        Assert.False(ChatLinkReaderPolicy.TryResolveReader(
            new Uri("https://github.com/owner/repo/pull/42"), [progressiveReader], out var resolved));
        Assert.Null(resolved);
    }

    [Fact]
    public void TryResolveReader_DoesNotLetLaterReadersOverrideAProgressiveClaim()
    {
        var progressiveReader = Reader with { Progressive = true };
        var anotherReader = Reader with { PluginId = "another-plugin", Id = "another-reader" };

        Assert.False(ChatLinkReaderPolicy.TryResolveReader(
            new Uri("https://github.com/owner/repo/pull/42"),
            [progressiveReader, anotherReader],
            out var resolved));
        Assert.Null(resolved);
    }

    [Fact]
    public void ReaderTabKey_IgnoresOnlyTheFragment()
    {
        var first = ChatLinkReaderPolicy.ReaderTabKey(
            Reader, new Uri("https://github.com/owner/repo/pull/42?tab=files#discussion"));
        var second = ChatLinkReaderPolicy.ReaderTabKey(
            Reader, new Uri("https://github.com/owner/repo/pull/42?tab=files#checks"));
        var differentQuery = ChatLinkReaderPolicy.ReaderTabKey(
            Reader, new Uri("https://github.com/owner/repo/pull/42?tab=conversation"));

        Assert.Equal(first, second);
        Assert.NotEqual(first, differentQuery);
    }

    [Fact]
    public void DetailRequestParameters_RequestOverviewAndMarkOnlyRetriesForRefresh()
    {
        var uri = new Uri("https://github.com/owner/repo/pull/42");
        var progressiveReader = Reader with { Progressive = true };

        var initial = ChatLinkReaderPolicy.CreateDetailRequestParameters(
            uri, progressiveReader, "main", "agent:main:main", refresh: false);
        var retry = ChatLinkReaderPolicy.CreateDetailRequestParameters(
            uri, progressiveReader, "main", "agent:main:main", refresh: true);

        Assert.Equal("overview", initial["section"]);
        Assert.False(initial.ContainsKey("refresh"));
        Assert.Equal(true, retry["refresh"]);
        Assert.Equal("overview", retry["section"]);
        Assert.Equal("main", retry["agentId"]);
        Assert.Equal("agent:main:main", retry["sessionKey"]);
    }

    [Theory]
    [InlineData("https://example.com/public")]
    [InlineData("http://example.org/public")]
    [InlineData("https://github.com/openclaw/openclaw")]
    [InlineData("https://github.com/openclaw/openclaw/issues/42")]
    [InlineData("https://github.com/openclaw/openclaw/pull/42/files")]
    [InlineData("https://github.com/openclaw/openclaw/commit/abcdef0123456")]
    public void IsPagePreviewUriAllowed_AcceptsPublicHttpTargets(string address) =>
        Assert.True(ChatLinkReaderPolicy.IsPagePreviewUriAllowed(new Uri(address)));

    [Theory]
    [InlineData("http://localhost/private")]
    [InlineData("http://127.0.0.1/private")]
    [InlineData("http://192.168.1.10/private")]
    [InlineData("http://[::ffff:10.0.0.1]/private")]
    [InlineData("http://[::ffff:192.168.1.10]/private")]
    [InlineData("https://service.local/private")]
    [InlineData("https://user@example.com/private")]
    [InlineData("https://github.com/login")]
    [InlineData("https://github.com/settings/profile")]
    [InlineData("https://github.com/openclaw/openclaw/settings")]
    [InlineData("http://github.com/openclaw/openclaw/issues/42")]
    public void IsPagePreviewUriAllowed_RejectsPrivateOrCredentialedTargets(string address) =>
        Assert.False(ChatLinkReaderPolicy.IsPagePreviewUriAllowed(new Uri(address)));

    [Theory]
    [InlineData("http://8.8.8.8/public")]
    [InlineData("http://[::ffff:8.8.8.8]/public")]
    [InlineData("http://[::]/")]
    [InlineData("http://[::127.0.0.1]/")]
    [InlineData("http://[64:ff9b::a00:1]/")]
    public void IsPagePreviewUriAllowed_RejectsEveryIpLiteral(string address) =>
        Assert.False(ChatLinkReaderPolicy.IsPagePreviewUriAllowed(new Uri(address)));

    [Fact]
    public void PreviewMethodAvailability_RequiresTheMatchingAdvertisedMethod()
    {
        var readerUri = new Uri("https://github.com/owner/repo/pull/42");
        var pageUri = new Uri("https://example.com/article");

        Assert.False(ChatLinkReaderPolicy.IsPreviewMethodAvailable(readerUri, [Reader], _ => false));
        Assert.True(ChatLinkReaderPolicy.IsPreviewMethodAvailable(
            readerUri, [Reader], method => method == "controlUi.githubPreview"));
        Assert.False(ChatLinkReaderPolicy.IsPreviewMethodAvailable(pageUri, [], _ => false));
        Assert.True(ChatLinkReaderPolicy.IsPreviewMethodAvailable(
            pageUri, [], method => method == "controlUi.linkPreview"));
        Assert.False(ChatLinkReaderPolicy.IsPreviewMethodAvailable(
            new Uri("http://127.0.0.1/private"), [], _ => true));
    }

    [Fact]
    public void ProgressiveReaderClaimOwnsHoverPreviewWithoutFallingBackToPagePreview()
    {
        var uri = new Uri("https://github.com/owner/repo/pull/42");
        var progressiveReader = Reader with { Progressive = true };
        var requestedMethods = new List<string>();

        Assert.True(ChatLinkReaderPolicy.IsPreviewMethodAvailable(
            uri, [progressiveReader], method =>
            {
                requestedMethods.Add(method);
                return method == "controlUi.githubPreview";
            }));
        Assert.Equal(["controlUi.githubPreview"], requestedMethods);

        requestedMethods.Clear();
        var readerWithoutPreview = progressiveReader with { PreviewMethod = null };
        Assert.False(ChatLinkReaderPolicy.IsPreviewMethodAvailable(
            uri, [readerWithoutPreview], method =>
            {
                requestedMethods.Add(method);
                return method == "controlUi.linkPreview";
            }));
        Assert.Empty(requestedMethods);
    }

    [Fact]
    public void PreviewRouteCompletionRejectsAReplacedReaderEvenWhenAnotherRouteIsAvailable()
    {
        var uri = new Uri("https://github.com/owner/repo/pull/42");
        var originalReader = Reader with { Progressive = true };
        var replacementReader = originalReader with
        {
            PluginId = "replacement-plugin",
            PreviewMethod = "controlUi.replacementPreview",
        };

        Assert.False(ChatLinkReaderPolicy.IsPreviewRouteCurrent(
            uri, originalReader, [replacementReader], _ => true));
        Assert.True(ChatLinkReaderPolicy.IsPreviewRouteCurrent(
            uri, replacementReader, [replacementReader], method => method == "controlUi.replacementPreview"));
        Assert.False(ChatLinkReaderPolicy.IsPreviewRouteCurrent(
            uri, null, [replacementReader], _ => true));
    }

    [Fact]
    public void PreviewRouteCompletionRejectsReaderAfterAnEarlierMatchingClaimIsInserted()
    {
        var uri = new Uri("https://github.com/owner/repo/pull/42");
        var requestedReader = Reader with { Progressive = true };
        var earlierReader = requestedReader with
        {
            PluginId = "earlier-plugin",
            Id = "earlier-reader",
            PreviewMethod = "controlUi.earlierPreview",
        };

        Assert.False(ChatLinkReaderPolicy.IsPreviewRouteCurrent(
            uri, requestedReader, [earlierReader, requestedReader], _ => true));
    }

    [Fact]
    public void ReaderCatalogKeyTracksRouteChangesAndOrderingButIgnoresPresentation()
    {
        var secondReader = Reader with { PluginId = "second-plugin", Id = "second-reader" };
        var key = ChatLinkReaderPolicy.CreateReaderCatalogKey([Reader, secondReader]);

        Assert.Equal(key, ChatLinkReaderPolicy.CreateReaderCatalogKey(
            [Reader with { Label = "Updated label", Icon = "updated-icon" }, secondReader]));
        Assert.NotEqual(key, ChatLinkReaderPolicy.CreateReaderCatalogKey(
            [Reader with { PreviewMethod = "controlUi.githubPreviewV2" }, secondReader]));
        Assert.NotEqual(key, ChatLinkReaderPolicy.CreateReaderCatalogKey([secondReader, Reader]));
    }

    [Fact]
    public void TryParseDocument_RequiresTheRequestedUrlAndBoundsMarkdown()
    {
        var requested = new Uri("https://github.com/owner/repo/pull/42#discussion");
        using var valid = JsonDocument.Parse("""
            {"url":"https://github.com/owner/repo/pull/42","title":"Pull request","body":"## Summary"}
            """);
        using var wrongUrl = JsonDocument.Parse("""
            {"url":"https://github.com/owner/repo/pull/43","title":"Pull request","body":"## Summary"}
            """);
        using var wrongQuery = JsonDocument.Parse("""
            {"url":"https://github.com/owner/repo/pull/42?tab=files","title":"Pull request","body":"## Summary"}
            """);
        using var tooLarge = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            url = requested.AbsoluteUri,
            title = "Pull request",
            body = new string('x', 80_001)
        }));
        using var longTitle = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            url = requested.AbsoluteUri,
            title = new string('x', 500),
            body = "## Summary"
        }));

        Assert.True(ChatLinkReaderResponseParser.TryParseDocument(valid.RootElement, requested, out var document));
        Assert.Equal("Pull request", document!.Title);
        Assert.Equal("## Summary", document.Body);
        Assert.True(ChatLinkReaderResponseParser.TryParseDocument(longTitle.RootElement, requested, out var longTitleDocument));
        Assert.Equal(500, longTitleDocument!.Title.Length);
        Assert.False(ChatLinkReaderResponseParser.TryParseDocument(wrongUrl.RootElement, requested, out _));
        Assert.False(ChatLinkReaderResponseParser.TryParseDocument(wrongQuery.RootElement, requested, out _));
        Assert.False(ChatLinkReaderResponseParser.TryParseDocument(tooLarge.RootElement, requested, out _));
    }

    [Fact]
    public void ReaderResponses_AcceptEquivalentInternationalizedHostSpellings()
    {
        var requested = new Uri("https://bücher.example/item/1?view=full#details");
        using var document = JsonDocument.Parse("""
            {"url":"https://xn--bcher-kva.example/item/1?view=full","title":"Article","body":"Content"}
            """);
        using var preview = JsonDocument.Parse("""
            {"url":"https://xn--bcher-kva.example/item/1?view=full","title":"Article","description":"Summary"}
            """);

        Assert.True(ChatLinkReaderResponseParser.TryParseDocument(document.RootElement, requested, out _));
        Assert.True(ChatLinkReaderResponseParser.TryParsePreview(preview.RootElement, requested, out _));
    }
}
