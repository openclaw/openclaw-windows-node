// Validates personal operator identity and Dashboard origins at the connection boundary.
using System.Net;

namespace OpenClaw.Connection;

/// <summary>Validates the route, profile and Dashboard origin for personal Tailscale authentication.</summary>
public static class GatewayPersonalAuthenticationPolicy
{
    public const string AuthMethod = "tailscale";
    public const string CredentialSource = "auth.tailscale";

    /// <summary>Normalizes an eligible Tailscale Serve WebSocket route before opening a personal connection.</summary>
    public static bool TryNormalizeGatewayUrl(string? value, out string normalizedUrl, out string error) =>
        OpenClaw.Shared.PersonalTailscaleGatewayRoute.TryNormalizeGatewayUrl(value, out normalizedUrl, out error);

    /// <summary>Reads the canonical personal profile ID from the Gateway response.</summary>
    public static bool TryGetCanonicalProfileId(System.Text.Json.JsonElement response, out string profileId)
    {
        profileId = string.Empty;
        if (response.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !response.TryGetProperty("profile", out var profile) ||
            profile.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !profile.TryGetProperty("id", out var id) ||
            id.ValueKind != System.Text.Json.JsonValueKind.String)
        {
            return false;
        }

        profileId = id.GetString() ?? string.Empty;
        return profileId != "gateway-owner" && !string.IsNullOrWhiteSpace(profileId) &&
            string.Equals(profileId, profileId.Trim(), StringComparison.Ordinal);
    }

    /// <summary>Checks an HTTPS Dashboard message source against the admitted Gateway route.</summary>
    /// <example>
    /// <code>
    /// if (!GatewayPersonalAuthenticationPolicy.IsTrustedDashboardSource(sourceUrl, lease.GatewayUrl))
    ///     return;
    /// </code>
    /// </example>
    public static bool IsTrustedDashboardSource(string sourceUrl, string expectedGatewayUrl)
    {
        if (!TryNormalizeGatewayUrl(expectedGatewayUrl, out var route, out _) ||
            !Uri.TryCreate(route, UriKind.Absolute, out var expected) ||
            !Uri.TryCreate(sourceUrl, UriKind.Absolute, out var source))
        {
            return false;
        }

        return string.Equals(source.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(source.UserInfo) &&
            source.Port == expected.Port &&
            string.Equals(source.Host, expected.Host, StringComparison.OrdinalIgnoreCase) &&
            !IPAddress.TryParse(source.Host, out _);
    }
}

/// <summary>Identifies the admitted personal operator and the connection generation that owns its Dashboard access.</summary>
public sealed record PersonalOperatorLease(
    string GatewayId,
    string GatewayUrl,
    string IdentityProfileId,
    string RecoveryScope,
    string DeviceId,
    long Generation,
    long TransportEpoch);
