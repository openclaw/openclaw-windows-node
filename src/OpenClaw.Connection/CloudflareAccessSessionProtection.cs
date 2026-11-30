// Protects browser sessions before the Gateway registry persists them.
// Use Protect after verified sign-in and Unprotect when resolving a saved Gateway.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenClaw.Shared;

namespace OpenClaw.Connection;

/// <summary>Current-user Windows protection for origin-bound Cloudflare browser sessions.</summary>
public static class CloudflareAccessSessionProtection
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("OpenClaw.CloudflareAccessSession.v1");
    private const int MaximumProtectedLength = 128 * 1024;

    /// <summary>Returns a registry-safe value without persisting the browser token in plaintext.</summary>
    public static string Protect(CloudflareAccessSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Browser session protection requires Windows.");

        var plain = JsonSerializer.SerializeToUtf8Bytes(new SessionData(
            session.Origin.AbsoluteUri,
            session.GetRequestToken(session.Origin.AbsoluteUri, DateTimeOffset.UtcNow),
            session.ExpiresAt, session.PrincipalBinding));
        try
        {
            return Convert.ToBase64String(ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>Decrypts and checks the session against its current endpoint before use.</summary>
    public static CloudflareAccessSession Unprotect(string protectedSession, string gatewayUrl)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Browser session protection requires Windows.");
        if (string.IsNullOrEmpty(protectedSession) || protectedSession.Length > MaximumProtectedLength)
            throw new InvalidDataException("The saved Cloudflare browser session is invalid.");

        var plain = ProtectedData.Unprotect(
            Convert.FromBase64String(protectedSession), Entropy, DataProtectionScope.CurrentUser);
        try
        {
            var data = JsonSerializer.Deserialize<SessionData>(plain)
                ?? throw new InvalidDataException("The saved Cloudflare browser session is invalid.");
            var session = new CloudflareAccessSession(data.Origin, data.Token, data.ExpiresAt, data.PrincipalBinding);
            _ = session.GetRequestToken(gatewayUrl, DateTimeOffset.UtcNow);
            return session;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private sealed record SessionData(string Origin, string Token, DateTimeOffset ExpiresAt, string PrincipalBinding)
    {
        public override string ToString() => nameof(SessionData);
    }
}
