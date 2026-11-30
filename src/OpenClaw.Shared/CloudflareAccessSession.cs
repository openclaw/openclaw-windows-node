// Origin-bound Cloudflare browser authorization for native Gateway transports.
// Login owners validate identity before construction; transports call GetRequestToken
// for each new request instead of retaining a header across endpoint changes.

namespace OpenClaw.Shared;

/// <summary>A browser session for the outer Cloudflare Access boundary, not a Gateway credential.</summary>
public sealed class CloudflareAccessSession
{
    private readonly string _token;

    public Uri Origin { get; }
    public DateTimeOffset ExpiresAt { get; }
    public string PrincipalBinding { get; }

    /// <summary>Creates a session after the login owner has verified the token and identity.</summary>
    public CloudflareAccessSession(string gatewayUrl, string token, DateTimeOffset expiresAt, string principalBinding)
    {
        Origin = GetGatewayOrigin(gatewayUrl);
        if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsWhiteSpace) ||
            token.Any(char.IsControl))
        {
            throw new ArgumentException("A Cloudflare Access session token is required.", nameof(token));
        }

        _token = token;
        ExpiresAt = expiresAt;
        if (string.IsNullOrEmpty(principalBinding) || principalBinding.Length != 64 || !principalBinding.All(Uri.IsHexDigit))
            throw new ArgumentException("A verified Cloudflare principal binding is required.", nameof(principalBinding));
        PrincipalBinding = principalBinding;
    }

    /// <summary>Returns the secret only for an unexpired request to the original HTTPS authority.</summary>
    public string GetRequestToken(string requestUrl, DateTimeOffset now)
    {
        if (GetGatewayOrigin(requestUrl) != Origin)
            throw new InvalidOperationException("Cloudflare browser sign-in belongs to a different Gateway.");
        if (now >= ExpiresAt)
            throw new InvalidOperationException("Cloudflare browser sign-in has expired.");

        return _token;
    }

    /// <summary>Normalizes an HTTPS or WSS authority, rejecting local, plaintext and user-info endpoints.</summary>
    public static Uri GetGatewayOrigin(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != "wss") ||
            uri.IsLoopback || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ArgumentException("Cloudflare browser sign-in requires a remote HTTPS Gateway.", nameof(url));
        }

        return new UriBuilder(Uri.UriSchemeHttps, uri.IdnHost, uri.Port).Uri;
    }

    public override string ToString() =>
        $"CloudflareAccessSession {{ Origin = {Origin}, ExpiresAt = {ExpiresAt:O} }}";
}
