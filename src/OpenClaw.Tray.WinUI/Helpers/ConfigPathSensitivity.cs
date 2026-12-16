// Decides which config paths the schema editor must show in a password box.
// The box does not preload the stored value. A blank box keeps the existing value.
// Usage:
//   if (ConfigPathSensitivity.IsSensitive("channels.nostr.nsec"))
//       RenderSensitiveField(...);

namespace OpenClawTray.Helpers;

internal static class ConfigPathSensitivity
{
    public static bool IsSensitive(string path)
    {
        var normalizedPath = path.ToLowerInvariant();
        if (normalizedPath.Contains("token", StringComparison.Ordinal)
            || normalizedPath.Contains("secret", StringComparison.Ordinal)
            || normalizedPath.Contains("password", StringComparison.Ordinal)
            || normalizedPath.Contains("apikey", StringComparison.Ordinal)
            || normalizedPath.Contains("api_key", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var segment in path.Split('.'))
        {
            if (segment.Equals("nsec", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("privateKey", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("webhookUrl", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("webhookUrls", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
