using System.Security.Cryptography;
using System.Text;
using OpenClaw.Shared;

namespace OpenClaw.Connection;

/// <summary>
/// Startup credential choice after a missing per-gateway identity is checked
/// against the legacy settings identity for the same gateway URL.
/// </summary>
internal readonly record struct LegacyStartupCredentialChoice(
    GatewayCredentialResolution Resolution,
    string IdentityDirectory,
    bool Copied,
    string? CopyError);

/// <summary>
/// Keeps a stored device token ahead of a shared or bootstrap token when the
/// per-gateway identity file was never copied from the legacy settings path.
/// </summary>
internal static class LegacyStartupDeviceToken
{
    public const string IdentityFileName = "device-key-ed25519.json";

    /// <summary>
    /// Records the gateway URL a copied legacy identity was accepted for.
    /// A later URL change must not send that device token.
    /// </summary>
    public const string BoundUrlFileName = "legacy-identity-bound-url.txt";

    public static bool IsStoredDeviceCredential(GatewayCredential? credential) =>
        credential?.Source is CredentialResolver.SourceDeviceToken
            or CredentialResolver.SourceNodeDeviceToken;

    public static LegacyStartupCredentialChoice Prefer(
        GatewayCredentialResolution primary,
        string recordUrl,
        string? effectiveGatewayUrl,
        string perGatewayIdentityDirectory,
        string legacySettingsDirectory,
        Func<string, GatewayCredentialResolution> resolveFromDirectory)
    {
        ArgumentNullException.ThrowIfNull(resolveFromDirectory);

        if (IsStoredDeviceCredential(primary.Credential)
            || !UrlsMatch(recordUrl, effectiveGatewayUrl)
            || IdentityFileExists(perGatewayIdentityDirectory)
            || !IdentityFileExists(legacySettingsDirectory))
        {
            return new(primary, perGatewayIdentityDirectory, Copied: false, CopyError: null);
        }

        var legacy = resolveFromDirectory(legacySettingsDirectory);
        if (!ShouldCopyLegacyIdentity(legacy, legacySettingsDirectory))
        {
            // With no other credential, startup still reports the unusable legacy identity.
            return primary.Credential is null && IsIdentityFailure(legacy)
                ? new(legacy, legacySettingsDirectory, Copied: false, CopyError: null)
                : new(primary, perGatewayIdentityDirectory, Copied: false, CopyError: null);
        }

        var copyError = TryCopyLegacyIdentity(
            perGatewayIdentityDirectory,
            legacySettingsDirectory,
            recordUrl);
        if (copyError == null)
        {
            return new(
                resolveFromDirectory(perGatewayIdentityDirectory),
                perGatewayIdentityDirectory,
                Copied: true,
                CopyError: null);
        }

        return new(legacy, legacySettingsDirectory, Copied: false, CopyError: copyError);
    }

    private static bool UrlsMatch(string recordUrl, string? effectiveGatewayUrl) =>
        !string.IsNullOrWhiteSpace(effectiveGatewayUrl)
        && string.Equals(
            EndpointIdentityKey(recordUrl),
            EndpointIdentityKey(effectiveGatewayUrl),
            StringComparison.Ordinal);

    /// <summary>
    /// Scheme and host are case-insensitive. http and https use the same key as
    /// ws and wss after <see cref="GatewayUrlHelper.TryNormalizeWebSocketUrl"/>.
    /// <c>localhost</c>, <c>127.0.0.1</c>, and <c>::1</c> share one host when
    /// <see cref="GatewayRecordEditing.IsStandardLoopbackAlias"/> matches, the
    /// same rule gateway URL lookup uses. The path, query, and fragment keep
    /// their case because the gateway route does.
    /// </summary>
    internal static string EndpointIdentityKey(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return string.Empty;

        var trimmed = url.Trim();
        if (GatewayUrlHelper.TryNormalizeWebSocketUrl(trimmed, out var normalized))
            trimmed = normalized;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return trimmed;

        // IdnHost drops IPv6 brackets, so keep them to separate the host from the port.
        var host = GatewayRecordEditing.IsStandardLoopbackAlias(uri.IdnHost)
            ? "localhost"
            : uri.HostNameType == UriHostNameType.IPv6
                ? "[" + uri.IdnHost.ToLowerInvariant() + "]"
                : uri.IdnHost.ToLowerInvariant();
        var builder = new StringBuilder();
        builder.Append(uri.Scheme.ToLowerInvariant());
        builder.Append("://");
        builder.Append(host);
        if (!uri.IsDefaultPort)
        {
            builder.Append(':');
            builder.Append(uri.Port);
        }

        builder.Append(uri.AbsolutePath);
        builder.Append(uri.Query);
        builder.Append(uri.Fragment);
        return builder.ToString();
    }

    private static bool IsIdentityFailure(GatewayCredentialResolution resolution) =>
        (resolution.PrimaryStatus ?? resolution.Status) is GatewayCredentialResolutionStatus.Corrupt
            or GatewayCredentialResolutionStatus.Unreadable;

    private static bool ShouldCopyLegacyIdentity(
        GatewayCredentialResolution legacy,
        string legacySettingsDirectory)
    {
        if (legacy.PrimaryStatus is GatewayCredentialResolutionStatus.Corrupt
                or GatewayCredentialResolutionStatus.Unreadable
            || legacy.Status is GatewayCredentialResolutionStatus.Corrupt
                or GatewayCredentialResolutionStatus.Unreadable)
        {
            return false;
        }

        if (IsStoredDeviceCredential(legacy.Credential))
            return true;

        try
        {
            return DeviceIdentity.HasStoredDeviceTokenForRole(legacySettingsDirectory, "node")
                || DeviceIdentity.HasStoredDeviceTokenForRole(legacySettingsDirectory, "operator");
        }
        catch (DeviceIdentityLoadException)
        {
            return false;
        }
    }

    // Only a missing path is absent, as in DeviceIdentityFileSystem, so an
    // unreadable identity is still resolved and reported instead of skipped.
    private static bool IdentityFileExists(string directory)
    {
        try
        {
            _ = File.GetAttributes(Path.Combine(directory, IdentityFileName));
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// A stored device token is usable unless this directory was stamped for a
    /// different gateway URL. Unstamped identities keep the previous behavior.
    /// </summary>
    public static bool AllowsStoredDeviceToken(string identityDirectory, string recordUrl)
    {
        var path = Path.Combine(identityDirectory, BoundUrlFileName);
        try
        {
            var bound = File.ReadAllText(path).Trim();
            return string.Equals(
                EndpointIdentityKey(bound),
                EndpointIdentityKey(recordUrl),
                StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DeviceIdentityLoadException(identityDirectory, ex);
        }
    }

    public static void StampBoundUrl(string identityDirectory, string recordUrl)
    {
        if (string.IsNullOrWhiteSpace(recordUrl))
            throw new ArgumentException("A copied legacy identity needs a gateway URL.", nameof(recordUrl));

        Directory.CreateDirectory(identityDirectory);
        var path = Path.Combine(identityDirectory, BoundUrlFileName);
        var bytes = Encoding.UTF8.GetBytes(recordUrl.Trim());
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Identity directory setup and connection both use for this gateway URL.
    /// </summary>
    public static string SelectIdentityDirectory(GatewayRegistry registry, string gatewayId, string recordUrl) =>
        SelectIdentityDirectory(registry.GetIdentityDirectory(gatewayId), recordUrl);

    /// <summary>
    /// Root that holds every identity for this gateway, including URL realms.
    /// Uninstall removes this tree. Credential reads use
    /// <see cref="SelectIdentityDirectory(GatewayRegistry, string, string)"/>.
    /// </summary>
    public static string StorageRoot(GatewayRegistry registry, string gatewayId) =>
        registry.GetIdentityDirectory(gatewayId);

    /// <summary>
    /// Creates the root identity directory and selects the URL directory.
    /// A disk failure becomes <see cref="DeviceIdentityLoadException"/> so startup
    /// can use the existing identity-failure path.
    /// </summary>
    public static string PrepareStartupIdentityDirectory(string rootIdentityDirectory, string recordUrl)
    {
        try
        {
            Directory.CreateDirectory(rootIdentityDirectory);
            return SelectIdentityDirectory(rootIdentityDirectory, recordUrl);
        }
        catch (DeviceIdentityLoadException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DeviceIdentityLoadException(rootIdentityDirectory, ex);
        }
    }

    /// <summary>
    /// Directory a credential read would use for this URL. Does not create it.
    /// A missing or matching stamp returns the root. A stamp for another URL
    /// returns that URL's realm path, even when the realm does not exist yet.
    /// </summary>
    public static string PeekIdentityDirectory(string perGatewayIdentityDirectory, string recordUrl)
    {
        if (string.IsNullOrWhiteSpace(recordUrl) ||
            AllowsStoredDeviceToken(perGatewayIdentityDirectory, recordUrl))
        {
            return perGatewayIdentityDirectory;
        }

        return Path.Combine(perGatewayIdentityDirectory, "realms", RealmKey(recordUrl));
    }

    /// <summary>
    /// Root identity when it is allowed for this URL. A stamped root that belongs
    /// to another URL uses a directory named only for this URL, stamped before
    /// any credential is read, so a later URL cannot reuse that pairing.
    /// </summary>
    public static string SelectIdentityDirectory(string perGatewayIdentityDirectory, string recordUrl)
    {
        try
        {
            var selected = PeekIdentityDirectory(perGatewayIdentityDirectory, recordUrl);
            if (string.Equals(
                    Path.GetFullPath(selected),
                    Path.GetFullPath(perGatewayIdentityDirectory),
                    StringComparison.OrdinalIgnoreCase))
            {
                return perGatewayIdentityDirectory;
            }

            Directory.CreateDirectory(selected);
            if (!File.Exists(Path.Combine(selected, BoundUrlFileName)))
                StampBoundUrl(selected, recordUrl);
            return selected;
        }
        catch (DeviceIdentityLoadException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DeviceIdentityLoadException(perGatewayIdentityDirectory, ex);
        }
    }

    private static string RealmKey(string recordUrl)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(EndpointIdentityKey(recordUrl)));
        return Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }

    /// <summary>
    /// Copies a legacy identity only by creating a new file. A destination that
    /// already exists belongs to another writer and is left in place.
    /// </summary>
    internal static string? TryCopyLegacyIdentity(
        string perGatewayIdentityDirectory,
        string legacySettingsDirectory,
        string recordUrl)
    {
        var destination = Path.Combine(perGatewayIdentityDirectory, IdentityFileName);
        if (File.Exists(destination))
            return null;

        var created = false;
        try
        {
            Directory.CreateDirectory(perGatewayIdentityDirectory);
            var bytes = File.ReadAllBytes(Path.Combine(legacySettingsDirectory, IdentityFileName));
            // The stamp is durable before the key exists. A copied key with no
            // stamp would be treated as usable for every URL.
            StampBoundUrl(perGatewayIdentityDirectory, recordUrl);
            using (var stream = new FileStream(
                destination,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None))
            {
                created = true;
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            return null;
        }
        catch (Exception ex)
        {
            if (created)
            {
                try
                {
                    File.Delete(destination);
                }
                catch (Exception deleteEx) when (deleteEx is IOException or UnauthorizedAccessException)
                {
                }
            }
            else if (ex is IOException or UnauthorizedAccessException && File.Exists(destination))
            {
                return null;
            }

            return ex.Message;
        }
    }
}
