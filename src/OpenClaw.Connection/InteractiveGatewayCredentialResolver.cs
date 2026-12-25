using OpenClaw.Shared;

namespace OpenClaw.Connection;

/// <summary>
/// Resolves operator credentials for user-facing surfaces such as chat.
/// Unlike the connection credential resolver which prefers DeviceToken (WebSocket auth),
/// this resolver prefers SharedGatewayToken because HTTP surfaces (chat URL ?token=)
/// authenticate via the shared token, not the per-device WebSocket token.
/// </summary>
public static class InteractiveGatewayCredentialResolver
{
    internal static GatewayCredential? ResolveForAssistantMediaHttpSurface(
        GatewayRecord record,
        GatewayCredential? fallback) =>
        !string.IsNullOrWhiteSpace(record.OperatorSharedGatewayToken)
            ? new GatewayCredential(
                record.OperatorSharedGatewayToken!,
                IsBootstrapToken: false,
                CredentialResolver.SourceSharedGatewayToken)
            : fallback is
                {
                    IsBootstrapToken: false,
                    Source: CredentialResolver.SourceDeviceToken,
                }
                ? fallback
                : null;

    public static bool TryResolve(
        GatewayRegistry? registry,
        string settingsDirectory,
        IDeviceIdentityReader identityReader,
        string? effectiveGatewayUrl,
        string? legacyToken,
        string? legacyBootstrapToken,
        out InteractiveGatewayCredential? credential) =>
        TryResolve(
            registry,
            settingsDirectory,
            identityReader,
            effectiveGatewayUrl,
            legacyToken,
            legacyBootstrapToken,
            authorizeCredential: null,
            out credential);

    public static bool TryResolve(
        GatewayRegistry? registry,
        string settingsDirectory,
        IDeviceIdentityReader identityReader,
        string? effectiveGatewayUrl,
        string? legacyToken,
        string? legacyBootstrapToken,
        Func<GatewayRecord, GatewayCredential, bool>? authorizeCredential,
        out InteractiveGatewayCredential? credential) =>
        TryResolveForRecord(
            registry,
            registry?.GetActive(),
            settingsDirectory,
            identityReader,
            effectiveGatewayUrl,
            legacyToken,
            legacyBootstrapToken,
            authorizeCredential,
            out credential);

    /// <summary>
    /// Resolves the credential for a caller-supplied active-record snapshot, so a caller can pair the
    /// credential with other fields of that same record (for example its SSH tunnel). Pass null when
    /// no profile is active; <paramref name="registry"/> supplies the record's identity directory.
    /// </summary>
    public static bool TryResolveForRecord(
        GatewayRegistry? registry,
        GatewayRecord? active,
        string settingsDirectory,
        IDeviceIdentityReader identityReader,
        string? effectiveGatewayUrl,
        string? legacyToken,
        string? legacyBootstrapToken,
        Func<GatewayRecord, GatewayCredential, bool>? authorizeCredential,
        out InteractiveGatewayCredential? credential)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsDirectory);
        ArgumentNullException.ThrowIfNull(identityReader);

        if (registry is null)
            active = null;
        if (active != null && !string.IsNullOrWhiteSpace(active.Url))
        {
            if (active.NativePackageFamilyName is not null && authorizeCredential is null)
            {
                credential = null;
                return false;
            }
            // For HTTP surfaces (chat), prefer SharedGatewayToken over DeviceToken.
            // DeviceToken is for WebSocket auth (auth.deviceToken); SharedGatewayToken
            // is for HTTP ?token= auth which the chat/dashboard endpoints expect.
            // Tailscale sign-in never hands out the shared token.
            if (!string.IsNullOrWhiteSpace(active.OperatorSharedGatewayToken))
            {
                var sharedCredential = new GatewayCredential(
                    active.OperatorSharedGatewayToken!,
                    IsBootstrapToken: false,
                    CredentialResolver.SourceSharedGatewayToken);
                if (authorizeCredential is not null &&
                    !authorizeCredential(active, sharedCredential))
                {
                    credential = null;
                    return false;
                }
                credential = new InteractiveGatewayCredential(
                    active.Url,
                    active.OperatorSharedGatewayToken!,
                    false,
                    CredentialResolver.SourceSharedGatewayToken);
                return true;
            }

            // Device and bootstrap tokens come from this URL's identity directory.
            // The root copy can be stamped for an older URL, and the settings
            // file can still hold that older token without a stamp.
            var resolver = new CredentialResolver(identityReader);
            string identityDirectory;
            try
            {
                identityDirectory = LegacyStartupDeviceToken.SelectIdentityDirectory(
                    registry!.GetIdentityDirectory(active.Id),
                    active.Url);
            }
            catch (DeviceIdentityLoadException)
            {
                credential = null;
                return false;
            }
            var resolved = resolver.ResolveOperator(active, identityDirectory);
            if (resolved != null)
            {
                if (authorizeCredential is not null &&
                    !authorizeCredential(active, resolved))
                {
                    credential = null;
                    return false;
                }
                credential = new InteractiveGatewayCredential(
                    active.Url,
                    resolved.Token,
                    resolved.IsBootstrapToken,
                    resolved.Source);
                return true;
            }

            // Legacy settings hold the shared token, which Tailscale sign-in never hands out.
            if (active.NativePackageFamilyName is not null ||
                active.OperatorAuthentication == OperatorAuthenticationMode.PersonalTailscale ||
                !string.Equals(
                    LegacyStartupDeviceToken.EndpointIdentityKey(active.Url),
                    LegacyStartupDeviceToken.EndpointIdentityKey(effectiveGatewayUrl),
                    StringComparison.Ordinal))
            {
                credential = null;
                return false;
            }

            // The settings identity file can still hold an older device token.
            // A matching URL may use the legacy shared or bootstrap token only.
            settingsDirectory = Path.Combine(settingsDirectory, "no-legacy-device-identity");
        }

        var gatewayUrl = effectiveGatewayUrl;
        if (string.IsNullOrWhiteSpace(gatewayUrl))
        {
            credential = null;
            return false;
        }

        var legacyRecord = new GatewayRecord
        {
            Id = "legacy-settings",
            Url = gatewayUrl,
            IsLocal = GatewayRecordEditing.IsLoopbackEndpoint(gatewayUrl),
            SharedGatewayToken = legacyToken,
            BootstrapToken = legacyBootstrapToken
        };
        var resolver2 = new CredentialResolver(identityReader);
        var legacyCredential = resolver2.ResolveOperator(legacyRecord, settingsDirectory);
        if (legacyCredential == null)
        {
            credential = null;
            return false;
        }
        if (authorizeCredential is not null &&
            !authorizeCredential(legacyRecord, legacyCredential))
        {
            credential = null;
            return false;
        }

        credential = new InteractiveGatewayCredential(
            gatewayUrl,
            legacyCredential.Token,
            legacyCredential.IsBootstrapToken,
            legacyCredential.Source);
        return true;
    }
}

public sealed record InteractiveGatewayCredential(
    string GatewayUrl,
    string Token,
    bool IsBootstrapToken,
    string Source);
