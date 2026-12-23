// Resolves Gateway-advertised plugin readers and limits passive page-preview targets.
// Usage: resolve a URL's first reader claim, then choose its click or hover behavior.
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenClaw.Shared;

namespace OpenClawTray.Chat;

internal static class ChatLinkReaderPolicy
{
    private const int MaximumReaderUrlLength = 8192;
    private const int MaximumPagePreviewUrlLength = 2048;
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly Regex GitHubRepositoryPath = new(
        "^/(?<owner>[a-z\\d](?:[a-z\\d-]{0,37}[a-z\\d])?)/(?<repo>[a-z\\d._-]{1,100})/?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, PatternTimeout);
    private static readonly Regex GitHubItemPath = new(
        "^/(?<owner>[a-z\\d](?:[a-z\\d-]{0,37}[a-z\\d])?)/(?<repo>[a-z\\d._-]{1,100})/(?:issues/[1-9]\\d{0,9}|pull/[1-9]\\d{0,9}(?:/(?:files|checks|commits(?:/[a-f\\d]{7,40})?))?)/?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, PatternTimeout);
    private static readonly Regex GitHubCommitPath = new(
        "^/(?<owner>[a-z\\d](?:[a-z\\d-]{0,37}[a-z\\d])?)/(?<repo>[a-z\\d._-]{1,100})/commit/[a-f\\d]{7,40}/?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, PatternTimeout);
    private static readonly HashSet<string> GitHubAccountRoutes = new(StringComparer.OrdinalIgnoreCase)
    {
        "account", "accounts", "apps", "auth", "codespaces", "copilot", "dashboard", "discussions",
        "email", "emails", "enterprises", "github-copilot", "issues", "join", "login", "logout",
        "marketplace", "new", "notifications", "oauth", "orgs", "organizations", "projects", "pulls",
        "repositories", "session", "sessions", "settings", "signup", "sponsors", "stars", "two-factor",
        "user", "users", "verify", "watching",
    };

    internal static bool HasReadScope(IReadOnlyList<string> scopes) =>
        OperatorScopePolicy.SatisfiesRead(scopes);

    internal static bool IsReaderMethod(
        string method,
        IReadOnlyList<ControlUiLinkReaderDescriptor> readers) =>
        readers.Any(reader =>
            string.Equals(reader.DetailMethod, method, StringComparison.Ordinal) ||
            string.Equals(reader.PreviewMethod, method, StringComparison.Ordinal) ||
            string.Equals(reader.ImageMethod, method, StringComparison.Ordinal));

    internal static bool IsAuthorizationFailure(Exception exception)
    {
        if (exception is UnauthorizedAccessException)
            return true;
        if (!GatewayRequestErrors.TryGetCodes(exception, out var code, out var detailCode))
            return false;

        return code is "FORBIDDEN" or "UNAUTHORIZED" or "NOT_PAIRED" or "NOT_LINKED" ||
            detailCode is "MISSING_SCOPE" or "AUTHENTICATED_PROFILE_UNAVAILABLE" or
                GatewayRequestErrors.SessionParticipationRequired;
    }

    internal static bool IsReaderCatalogSnapshotAuthoritative(
        bool readyBeforeRead,
        long? connectionEpochBeforeRead,
        bool readyAfterRead,
        long? connectionEpochAfterRead) =>
        readyBeforeRead &&
        connectionEpochBeforeRead is not null &&
        readyAfterRead &&
        connectionEpochAfterRead == connectionEpochBeforeRead;

    internal static bool TryResolveReader(
        Uri? uri,
        IReadOnlyList<ControlUiLinkReaderDescriptor> readers,
        out ControlUiLinkReaderDescriptor? descriptor)
    {
        if (TryResolveReaderClaim(uri, readers, out descriptor) &&
            descriptor is { Progressive: false })
            return true;

        descriptor = null;
        return false;
    }

    internal static bool TryResolveReaderClaim(
        Uri? uri,
        IReadOnlyList<ControlUiLinkReaderDescriptor> readers,
        out ControlUiLinkReaderDescriptor? descriptor)
    {
        descriptor = null;
        if (!IsReaderUriAllowed(uri) || uri!.AbsoluteUri.Length > MaximumReaderUrlLength)
            return false;

        string host;
        try
        {
            host = uri.IdnHost;
        }
        catch (UriFormatException)
        {
            return false;
        }
        if (string.IsNullOrEmpty(host))
            return false;

        foreach (var reader in readers)
        {
            if (!reader.Hosts.Contains(host, StringComparer.Ordinal))
                continue;
            if (ControlUiLinkReaderAdvertisement.IsPathPatternMatch(uri.AbsolutePath, reader.PathPattern))
            {
                descriptor = reader;
                return true;
            }
        }
        return false;
    }

    internal static ControlUiLinkReaderDescriptor? FindCurrentReaderDescriptor(
        ControlUiLinkReaderDescriptor reader,
        IReadOnlyList<ControlUiLinkReaderDescriptor> readers)
    {
        return readers.FirstOrDefault(candidate =>
            candidate.Progressive == reader.Progressive &&
            string.Equals(candidate.PluginId, reader.PluginId, StringComparison.Ordinal) &&
            string.Equals(candidate.Id, reader.Id, StringComparison.Ordinal) &&
            candidate.Hosts.SequenceEqual(reader.Hosts, StringComparer.Ordinal) &&
            string.Equals(candidate.PathPattern, reader.PathPattern, StringComparison.Ordinal) &&
            string.Equals(candidate.DetailMethod, reader.DetailMethod, StringComparison.Ordinal) &&
            string.Equals(candidate.PreviewMethod, reader.PreviewMethod, StringComparison.Ordinal) &&
            string.Equals(candidate.ImageMethod, reader.ImageMethod, StringComparison.Ordinal) &&
            candidate.SessionScoped == reader.SessionScoped);
    }

    internal static bool IsReaderUriAllowed(Uri? uri) =>
        uri is { IsAbsoluteUri: true, UserInfo.Length: 0, IsDefaultPort: true } &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.AbsoluteUri.Length <= MaximumReaderUrlLength;

    internal static bool IsPagePreviewUriAllowed(Uri? uri) =>
        uri is { IsAbsoluteUri: true, UserInfo.Length: 0 } &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        uri.AbsoluteUri.Length <= MaximumPagePreviewUrlLength &&
        IsPublicHost(uri) &&
        IsPreviewableGitHubPage(uri);

    internal static bool IsPreviewMethodAvailable(
        Uri? uri,
        IReadOnlyList<ControlUiLinkReaderDescriptor> readers,
        Func<string, bool> isMethodAdvertised)
    {
        if (TryResolveReaderClaim(uri, readers, out var reader) && reader is not null)
            return reader.PreviewMethod is { } previewMethod && isMethodAdvertised(previewMethod);
        return IsPagePreviewUriAllowed(uri) && isMethodAdvertised("controlUi.linkPreview");
    }

    internal static bool IsPreviewRouteCurrent(
        Uri uri,
        ControlUiLinkReaderDescriptor? requestedReader,
        IReadOnlyList<ControlUiLinkReaderDescriptor> readers,
        Func<string, bool> isMethodAdvertised)
    {
        if (requestedReader is not null)
        {
            if (!TryResolveReaderClaim(uri, readers, out var currentClaim) ||
                currentClaim is null ||
                FindCurrentReaderDescriptor(requestedReader, [currentClaim]) is not { } currentReader)
                return false;
            return currentReader?.PreviewMethod is { } previewMethod &&
                isMethodAdvertised(previewMethod);
        }

        return !TryResolveReaderClaim(uri, readers, out _) &&
            IsPagePreviewUriAllowed(uri) &&
            isMethodAdvertised("controlUi.linkPreview");
    }

    internal static string CreateReaderCatalogKey(
        IReadOnlyList<ControlUiLinkReaderDescriptor> readers) =>
        JsonSerializer.Serialize(readers.Select(reader => new
        {
            reader.PluginId,
            reader.Id,
            reader.Hosts,
            reader.PathPattern,
            reader.DetailMethod,
            reader.PreviewMethod,
            reader.ImageMethod,
            reader.SessionScoped,
            reader.Progressive,
        }).ToArray());

    internal static string ReaderTabKey(ControlUiLinkReaderDescriptor descriptor, Uri uri)
    {
        if (!IsReaderUriAllowed(uri))
            throw new ArgumentException("Only bounded HTTPS links can use plugin readers.", nameof(uri));
        var withoutFragment = new UriBuilder(uri) { Fragment = string.Empty }.Uri;
        return $"{descriptor.PluginId}:{descriptor.Id}:{withoutFragment.AbsoluteUri}";
    }

    internal static Dictionary<string, object?> CreateDetailRequestParameters(
        Uri uri,
        ControlUiLinkReaderDescriptor reader,
        string? agentId,
        string? sessionKey,
        bool refresh)
    {
        var parameters = new Dictionary<string, object?> { ["url"] = uri.AbsoluteUri };
        if (!string.IsNullOrWhiteSpace(agentId))
            parameters["agentId"] = agentId;
        if (reader.SessionScoped && !string.IsNullOrWhiteSpace(sessionKey))
            parameters["sessionKey"] = sessionKey;
        if (refresh)
            parameters["refresh"] = true;
        if (reader.Progressive)
            parameters["section"] = "overview";
        return parameters;
    }

    private static bool IsPublicHost(Uri uri)
    {
        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
            return false;

        var host = uri.Host.TrimEnd('.');
        return !host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
            !host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) &&
            !host.EndsWith(".local", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPreviewableGitHubPage(Uri uri)
    {
        var host = uri.Host.TrimEnd('.');
        if (!host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
            !host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase))
            return true;
        if (uri.Scheme != Uri.UriSchemeHttps)
            return false;

        var path = uri.AbsolutePath;
        var repository = GitHubRepositoryPath.Match(path);
        if (repository.Success)
        {
            var owner = repository.Groups["owner"].Value;
            var repo = repository.Groups["repo"].Value;
            return !GitHubAccountRoutes.Contains(owner) &&
                repo is not "." and not ".." &&
                !repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase) &&
                !repo.EndsWith(".atom", StringComparison.OrdinalIgnoreCase);
        }

        return IsValidGitHubResource(GitHubItemPath.Match(path)) ||
            IsValidGitHubResource(GitHubCommitPath.Match(path));

        static bool IsValidGitHubResource(Match match) =>
            match.Success &&
            match.Groups["repo"].Value is not "." and not ".." &&
            !match.Groups["repo"].Value.EndsWith(".git", StringComparison.OrdinalIgnoreCase) &&
            !match.Groups["repo"].Value.EndsWith(".atom", StringComparison.OrdinalIgnoreCase);
    }

}
