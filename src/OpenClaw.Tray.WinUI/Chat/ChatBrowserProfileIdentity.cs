// Builds a stable, non-identifying key for one Gateway principal's WebView2 data profile.
// Usage: var key = ChatBrowserProfileIdentity.Create(gatewayId, authenticatedProfileId);
using System.Security.Cryptography;
using System.Text;

namespace OpenClawTray.Chat;

internal readonly record struct ChatBrowserProfileIdentity(string GatewayKey, string PrincipalKey)
{
    internal string EnvironmentKey => $"{GatewayKey}:{PrincipalKey}";

    internal static string? Create(string? gatewayId, string? principalId)
    {
        if (!TryGetGatewayKey(gatewayId, out var gatewayKey) ||
            string.IsNullOrWhiteSpace(principalId))
            return null;

        var principalHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(principalId)))
            .ToLowerInvariant();
        return $"{gatewayKey}:{principalHash}";
    }

    internal static bool TryGetGatewayKey(string? gatewayId, out string gatewayKey)
    {
        gatewayKey = string.Empty;
        if (string.IsNullOrWhiteSpace(gatewayId))
            return false;

        if (Guid.TryParse(gatewayId, out var gatewayGuid))
        {
            gatewayKey = gatewayGuid.ToString("N");
            return true;
        }

        var gatewayHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(gatewayId)))
            .ToLowerInvariant();
        gatewayKey = $"h{gatewayHash}";
        return true;
    }

    internal static bool TryParse(string? key, out ChatBrowserProfileIdentity identity)
    {
        identity = default;
        if (key is null)
            return false;

        var separator = key.IndexOf(':');
        if (separator <= 0 ||
            !IsGatewayKey(key[..separator]))
            return false;

        var principalHash = key[(separator + 1)..];
        if (principalHash.Length != 64 ||
            principalHash.Any(character => !Uri.IsHexDigit(character)))
            return false;

        identity = new(key[..separator].ToLowerInvariant(), principalHash.ToLowerInvariant());
        return true;
    }

    internal static bool IsGatewayKey(string key) =>
        Guid.TryParseExact(key, "N", out _) ||
        key.Length == 65 && key[0] == 'h' && key[1..].All(Uri.IsHexDigit);
}
