// Verifies Cloudflare's signed application discovery and browser-session tokens.
// CloudflareBrowserLogin calls DiscoverAsync before launching the browser, then VerifySession.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenClaw.Shared;

namespace OpenClaw.Connection;

internal sealed record CloudflareAccessApplication(Uri Origin, string AuthDomain, string Audience, string Keys);

/// <summary>Validates the edge's application identity before accepting browser authorization.</summary>
internal static class CloudflareAccessTokenVerifier
{
    internal const int MaximumResponseCharacters = 64 * 1024;
    private static readonly TimeSpan MetadataMaxAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan MetadataClockSkew = TimeSpan.FromMinutes(5);

    internal static async Task<CloudflareAccessApplication> DiscoverAsync(
        HttpClient client, Uri origin, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, origin);
        request.Headers.Add("Cf-Access-Metadata-Request", "true");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.Headers.TryGetValues("Cf-Access-Metadata", out var values))
            throw new InvalidDataException("This Gateway did not provide signed Cloudflare Access application metadata.");
        var metadata = values.Single();
        using var unverified = ReadPayload(metadata);
        var authDomain = ReadAuthDomain(RequiredString(unverified.RootElement, "auth_domain"));
        using var keysResponse = await client.GetAsync(
            new Uri($"https://{authDomain}/cdn-cgi/access/certs"),
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        keysResponse.EnsureSuccessStatusCode();
        var keys = await ReadResponseAsync(keysResponse.Content, cancellationToken).ConfigureAwait(false);
        return VerifyApplication(origin, metadata, keys, DateTimeOffset.UtcNow);
    }

    internal static CloudflareAccessApplication VerifyApplication(
        Uri origin, string metadata, string keys, DateTimeOffset now)
    {
        using var verified = VerifySignature(metadata, keys);
        var claims = verified.RootElement;
        var authDomain = ReadAuthDomain(RequiredString(claims, "auth_domain"));
        var issuedAt = DateTimeOffset.FromUnixTimeSeconds(claims.GetProperty("iat").GetInt64());
        if (RequiredString(claims, "type") != "match" ||
            !string.Equals(RequiredString(claims, "hostname"), origin.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            issuedAt < now - MetadataMaxAge || issuedAt > now + MetadataClockSkew)
        {
            throw new InvalidDataException("Cloudflare Access application metadata is stale or does not match this Gateway.");
        }
        return new(origin, authDomain, RequiredString(claims, "aud"), keys);
    }

    internal static (CloudflareAccessSession Session, string Subject) VerifySession(
        CloudflareAccessApplication application, string token, DateTimeOffset now)
    {
        using var verified = VerifySignature(token, application.Keys);
        var claims = verified.RootElement;
        var issuer = $"https://{application.AuthDomain}";
        var audience = claims.GetProperty("aud");
        var matchesAudience = audience.ValueKind == JsonValueKind.String
            ? audience.GetString() == application.Audience
            : audience.ValueKind == JsonValueKind.Array &&
                audience.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String &&
                    item.GetString() == application.Audience);
        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(claims.GetProperty("exp").GetInt64());
        var issuedAt = DateTimeOffset.FromUnixTimeSeconds(claims.GetProperty("iat").GetInt64());
        if (RequiredString(claims, "iss") != issuer || RequiredString(claims, "type") != "app" ||
            !matchesAudience || expiresAt <= now || issuedAt > now + MetadataClockSkew ||
            expiresAt <= issuedAt ||
            (claims.TryGetProperty("nbf", out var nbf) && DateTimeOffset.FromUnixTimeSeconds(nbf.GetInt64()) > now))
        {
            throw new InvalidDataException("Cloudflare returned an expired session or a session for a different application.");
        }
        var subject = RequiredString(claims, "sub");
        var binding = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { application.Origin.AbsoluteUri, issuer, application.Audience, subject })));
        return (new(application.Origin.AbsoluteUri, token, expiresAt, binding), subject);
    }

    private static string ReadAuthDomain(string domain)
    {
        if (!Uri.CheckHostName(domain).Equals(UriHostNameType.Dns) ||
            !domain.EndsWith(".cloudflareaccess.com", StringComparison.OrdinalIgnoreCase) ||
            domain.Any(c => c is not (>= 'a' and <= 'z') and not (>= 'A' and <= 'Z') and
                not (>= '0' and <= '9') and not '.' and not '-'))
        {
            throw new InvalidDataException("Cloudflare returned an invalid Access authentication domain.");
        }
        return domain.ToLowerInvariant();
    }

    private static JsonDocument VerifySignature(string token, string keys)
    {
        var segments = SplitToken(token);
        using var header = JsonDocument.Parse(Decode(segments[0]));
        if (RequiredString(header.RootElement, "alg") != "RS256")
            throw new InvalidDataException("Cloudflare returned an unsupported token signature.");
        var keyId = RequiredString(header.RootElement, "kid");
        using var keySet = JsonDocument.Parse(keys);
        var matches = keySet.RootElement.GetProperty("keys").EnumerateArray()
            .Where(key => key.TryGetProperty("kid", out var kid) && kid.GetString() == keyId).ToArray();
        if (matches.Length != 1)
            throw new InvalidDataException("Cloudflare token signing key was not found.");
        var key = matches[0];
        if (RequiredString(key, "kty") != "RSA" ||
            (key.TryGetProperty("use", out var use) && use.GetString() != "sig") ||
            (key.TryGetProperty("alg", out var alg) && alg.GetString() != "RS256"))
        {
            throw new InvalidDataException("Cloudflare returned an incompatible signing key.");
        }
        using var rsa = RSA.Create();
        rsa.ImportParameters(new RSAParameters
        {
            Modulus = Decode(RequiredString(key, "n")),
            Exponent = Decode(RequiredString(key, "e")),
        });
        if (rsa.KeySize < 2048 || !rsa.VerifyData(
            Encoding.ASCII.GetBytes(segments[0] + "." + segments[1]), Decode(segments[2]),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
        {
            throw new InvalidDataException("Cloudflare token signature could not be verified.");
        }
        return JsonDocument.Parse(Decode(segments[1]));
    }

    private static JsonDocument ReadPayload(string token) => JsonDocument.Parse(Decode(SplitToken(token)[1]));

    private static string[] SplitToken(string token)
    {
        if (token.Length > MaximumResponseCharacters || token.Any(char.IsWhiteSpace))
            throw new InvalidDataException("Cloudflare returned an invalid browser token.");
        var parts = token.Split('.');
        if (parts.Length != 3 || parts.Any(string.IsNullOrEmpty))
            throw new InvalidDataException("Cloudflare returned an invalid browser token.");
        return parts;
    }

    private static byte[] Decode(string value) =>
        Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/').PadRight((value.Length + 3) / 4 * 4, '='));

    private static string RequiredString(JsonElement element, string property) =>
        element.GetProperty(property).GetString() is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value)
            ? value : throw new InvalidDataException("Cloudflare returned an incomplete identity.");

    internal static async Task<string> ReadResponseAsync(HttpContent content, CancellationToken cancellationToken)
    {
        using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        return await ReadBoundedAsync(reader, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<string> ReadBoundedAsync(TextReader reader, CancellationToken cancellationToken)
    {
        var result = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (result.Length + count > MaximumResponseCharacters)
                throw new InvalidDataException("Cloudflare browser sign-in returned an oversized response.");
            result.Append(buffer, 0, count);
        }
        return result.ToString();
    }
}
