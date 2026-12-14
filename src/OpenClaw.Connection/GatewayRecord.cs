using System.Text.Json.Serialization;

namespace OpenClaw.Connection;

/// <summary>
/// Immutable record representing a known gateway endpoint.
/// Stored in <c>gateways.json</c> via <see cref="GatewayRegistry"/>.
/// </summary>
public sealed record GatewayRecord
{
    /// <summary>Stable GUID, primary key.</summary>
    public string Id { get; init; } = "";

    /// <summary>Gateway WebSocket URL (e.g. wss://gateway.example.com).</summary>
    public string Url { get; init; } = "";

    /// <summary>User-facing label (e.g. "Home Gateway").</summary>
    public string? FriendlyName { get; init; }

    /// <summary>Long-lived shared token for any device.</summary>
    public string? SharedGatewayToken { get; init; }

    /// <summary>One-time bootstrap token for first-time pairing.</summary>
    public string? BootstrapToken { get; init; }

    /// <summary>Last successful connection time.</summary>
    public DateTime? LastConnected { get; init; }

    /// <summary>True for gateways provisioned locally (localhost/WSL).</summary>
    public bool IsLocal { get; init; }

    /// <summary>True when this gateway is known to require v2 auth signatures.</summary>
    public bool RequiresV2Signature { get; init; }

    /// <summary>WSL distro name for gateway records provisioned by SetupEngine.</summary>
    public string? SetupManagedDistroName { get; init; }

    /// <summary>
    /// Installed MSIX package family owned by the native gateway runtime. Native gateways
    /// are non-isolated and must never also carry a setup-managed WSL distro marker.
    /// </summary>
    public string? NativePackageFamilyName { get; init; }

    /// <summary>The package-owned isolation contract. Null identifies an existing same-user profile.</summary>
    public string? NativeRuntimeContract { get; init; }

    /// <summary>Per-gateway SSH tunnel configuration. Null if no tunnel needed.</summary>
    public SshTunnelConfig? SshTunnel { get; init; }

    /// <summary>
    /// Per-gateway override for the local browser-control host port that the node-side
    /// <c>browser.proxy</c> capability connects to. Null (default) derives the port from the
    /// active gateway/tunnel (see <c>BrowserControlEndpoint</c>). Scoped to this gateway so a
    /// split/remote forward set up for one gateway cannot misroute when another is active.
    /// </summary>
    public int? BrowserControlPort { get; init; }

    /// <summary>
    /// How the operator (chat and Dashboard) signs in. <see cref="OperatorAuthenticationMode.PersonalTailscale"/>
    /// never sends <see cref="SharedGatewayToken"/> for the operator, so a Gateway reached through
    /// Tailscale Serve admits the verified Tailscale person instead of the shared owner. The node
    /// connection is unchanged. Omitted from gateways.json when off, so older apps read the row as before.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public OperatorAuthenticationMode OperatorAuthentication { get; init; }

    /// <summary>The shared token the operator may use; null when the operator signs in with Tailscale.</summary>
    [JsonIgnore]
    public string? OperatorSharedGatewayToken =>
        OperatorAuthentication == OperatorAuthenticationMode.PersonalTailscale ? null : SharedGatewayToken;

    /// <summary>
    /// Identity directory name, deterministically derived from Id.
    /// GUIDs are path-safe and guarantee uniqueness even if URLs change.
    /// </summary>
    public string IdentityDirName => Id;
}

/// <summary>Saved per-Gateway sign-in choice for the operator connection.</summary>
public enum OperatorAuthenticationMode
{
    /// <summary>Use the paired device token, then the shared token (default).</summary>
    GatewayCredential,
    /// <summary>Never send the shared token; the Gateway identifies the Tailscale person.</summary>
    PersonalTailscale,
}

/// <summary>
/// Helpers for the saved-gateway edit/connect flows, which rebuild a fresh
/// <see cref="GatewayRecord"/> from the form fields rather than mutating the stored one.
/// </summary>
public static class GatewayRecordEditing
{
    /// <summary>
    /// Carries forward advanced per-gateway fields that the edit/connect forms don't expose,
    /// so editing name / token / URL / SSH settings can't silently drop them. A value already
    /// set on the rebuilt record wins (the form changed it); otherwise the existing record's
    /// value is preserved. Covers <see cref="GatewayRecord.BrowserControlPort"/> and — when the
    /// gateway is still the same managed-local WSL gateway — the setup-managed ownership fields
    /// (<see cref="GatewayRecord.IsLocal"/>, <see cref="GatewayRecord.SetupManagedDistroName"/>,
    /// <see cref="GatewayRecord.RequiresV2Signature"/>). Preserving those keeps a managed gateway's
    /// keepalive and auto-repair working across an edit; dropping them silently disabled self-healing.
    /// "Same gateway" means the endpoint URL is unchanged (a name/token-only edit) or differs only by
    /// the standard localhost aliases <c>localhost</c>, <c>127.0.0.1</c>, and <c>::1</c>, with scheme,
    /// port, path, and query unchanged. If the user repoints the URL or adds a tunnel, the record becomes
    /// manual and all managed-ownership metadata is removed.
    /// Native MSIX ownership is likewise preserved only for an equivalent loopback endpoint
    /// without SSH or WSL ownership. A native marker never grants legacy WSL ownership.
    /// </summary>
    public static GatewayRecord PreserveAdvancedFields(this GatewayRecord rebuilt, GatewayRecord? existing)
    {
        if (existing is null)
            return rebuilt;

        var result = rebuilt with
        {
            BrowserControlPort = rebuilt.BrowserControlPort ?? existing.BrowserControlPort,
            OperatorAuthentication = existing.OperatorAuthentication,
        };

        if (existing.NativePackageFamilyName is not null)
        {
            var preserveNative = existing.SshTunnel is null && rebuilt.SshTunnel is null &&
                existing.SetupManagedDistroName is null && rebuilt.SetupManagedDistroName is null &&
                AreEquivalentLoopbackEndpoints(rebuilt.Url, existing.Url);
            return result with
            {
                NativePackageFamilyName = preserveNative ? existing.NativePackageFamilyName : null,
                NativeRuntimeContract = preserveNative ? existing.NativeRuntimeContract : null,
                IsLocal = OpenClaw.Shared.LocalGatewayUrlClassifier.IsLocalGatewayUrl(rebuilt.Url),
                RequiresV2Signature = preserveNative &&
                    (rebuilt.RequiresV2Signature || existing.RequiresV2Signature),
            };
        }

        var stillSameManagedEndpoint = AreEquivalentManagedEndpoints(rebuilt.Url, existing.Url);
        var existingManagedDistroName = ResolveManagedDistroName(existing);
        var managedDistroName =
            rebuilt.SetupManagedDistroName ??
            existingManagedDistroName;

        if (existing.IsLocal &&
            managedDistroName is not null &&
            rebuilt.SshTunnel is null &&
            stillSameManagedEndpoint)
        {
            result = result with
            {
                IsLocal = true,
                // Migrate legacy "Local (<distro>)" ownership to the explicit durable marker.
                SetupManagedDistroName = managedDistroName,
                RequiresV2Signature = rebuilt.RequiresV2Signature || existing.RequiresV2Signature,
            };
        }
        else if (existingManagedDistroName is not null)
        {
            result = result with
            {
                IsLocal = OpenClaw.Shared.LocalGatewayUrlClassifier.IsLocalGatewayUrl(rebuilt.Url),
                SetupManagedDistroName = null,
                RequiresV2Signature = false,
                FriendlyName = ParseLegacyManagedDistroName(result.FriendlyName) is not null
                        ? null
                        : result.FriendlyName,
            };
        }

        return result;
    }

    public static bool AreEquivalentLoopbackEndpoints(string? left, string? right)
    {
        if (!Uri.TryCreate(left, UriKind.Absolute, out var leftUri) ||
            !Uri.TryCreate(right, UriKind.Absolute, out var rightUri) ||
            !leftUri.IsLoopback ||
            !rightUri.IsLoopback)
        {
            return false;
        }

        return AreEquivalentManagedEndpoints(leftUri, rightUri);
    }

    private static bool AreEquivalentManagedEndpoints(string? left, string? right) =>
        Uri.TryCreate(left, UriKind.Absolute, out var leftUri) &&
        Uri.TryCreate(right, UriKind.Absolute, out var rightUri) &&
        AreEquivalentManagedEndpoints(leftUri, rightUri);

    private static bool AreEquivalentManagedEndpoints(Uri leftUri, Uri rightUri)
    {
        var hostsEquivalent =
            string.Equals(
                NormalizeHost(leftUri.Host),
                NormalizeHost(rightUri.Host),
                StringComparison.OrdinalIgnoreCase) ||
            (leftUri.IsLoopback &&
             rightUri.IsLoopback &&
             IsStandardLoopbackAlias(leftUri.Host) &&
             IsStandardLoopbackAlias(rightUri.Host));

        return hostsEquivalent &&
            string.Equals(leftUri.Scheme, rightUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
            leftUri.Port == rightUri.Port &&
            string.Equals(leftUri.UserInfo, rightUri.UserInfo, StringComparison.Ordinal) &&
            string.Equals(leftUri.AbsolutePath, rightUri.AbsolutePath, StringComparison.Ordinal) &&
            string.Equals(leftUri.Query, rightUri.Query, StringComparison.Ordinal) &&
            string.Equals(leftUri.Fragment, rightUri.Fragment, StringComparison.Ordinal);
    }

    private static bool IsStandardLoopbackAlias(string host)
    {
        var normalized = NormalizeHost(host);
        return string.Equals(normalized, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "127.0.0.1", StringComparison.Ordinal) ||
            string.Equals(normalized, "::1", StringComparison.Ordinal);
    }

    private static string NormalizeHost(string host) =>
        host.Trim().TrimStart('[').TrimEnd(']').TrimEnd('.');

    public static bool IsLoopbackEndpoint(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback;

    public static string? ResolveManagedDistroName(GatewayRecord record)
    {
        // A native gateway's display name must never confer legacy WSL ownership.
        if (record.NativePackageFamilyName is not null)
            return null;

        if (!string.IsNullOrWhiteSpace(record.SetupManagedDistroName))
            return record.SetupManagedDistroName;

        if (!record.IsLocal ||
            !OpenClaw.Shared.LocalGatewayUrlClassifier.IsLocalGatewayUrl(record.Url) ||
            ParseLegacyManagedDistroName(record.FriendlyName) is not { } distro)
        {
            return null;
        }

        return distro;
    }

    public static bool IsSetupManagedLocalRecord(GatewayRecord record)
    {
        if (record.SshTunnel is not null)
            return false;

        return ResolveManagedDistroName(record) is not null &&
            (record.IsLocal ||
             OpenClaw.Shared.LocalGatewayUrlClassifier.IsLocalGatewayUrl(record.Url));
    }

    /// <summary>
    /// True when <paramref name="url"/> is the Tailscale Serve chat address Companion stores:
    /// <c>wss</c>, the default port, a <c>.ts.net</c> host, and no user, path, query, or fragment.
    /// </summary>
    public static bool IsCanonicalTailscaleServeUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        return string.Equals(uri.Scheme, Uri.UriSchemeWss, StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort
            && uri.Host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrEmpty(uri.UserInfo)
            && string.IsNullOrEmpty(uri.Query)
            && string.IsNullOrEmpty(uri.Fragment)
            && uri.AbsolutePath is "/";
    }

    /// <summary>
    /// True for one app-owned local gateway whose saved chat URL is Tailscale Serve.
    /// The saved URL stays the chat address.
    /// </summary>
    public static bool IsManagedTailscaleServeRecord(GatewayRecord record) =>
        record.IsLocal &&
        record.SshTunnel is null &&
        IsCanonicalTailscaleServeUrl(record.Url) &&
        !string.IsNullOrWhiteSpace(ResolveManagedDistroName(record));

    /// <summary>
    /// Loopback URL Local AI recovery administers. A managed Tailscale Serve record keeps its
    /// saved chat URL and uses <paramref name="administrationPort"/> instead of port 443.
    /// Every other record keeps its saved URL.
    /// </summary>
    public static string RecoveryAdministrationUrl(GatewayRecord record, int administrationPort)
    {
        if (!IsManagedTailscaleServeRecord(record) || administrationPort is <= 0 or > 65535)
            return record.Url;
        if (Uri.TryCreate(record.Url, UriKind.Absolute, out var saved) && saved.Port == administrationPort)
            return record.Url;
        return $"ws://127.0.0.1:{administrationPort}";
    }

    private static string? ParseLegacyManagedDistroName(string? friendlyName)
    {
        const string prefix = "Local (";
        if (string.IsNullOrWhiteSpace(friendlyName) ||
            !friendlyName.StartsWith(prefix, StringComparison.Ordinal) ||
            !friendlyName.EndsWith(')'))
        {
            return null;
        }

        var distro = friendlyName[prefix.Length..^1].Trim();
        return string.IsNullOrWhiteSpace(distro) ? null : distro;
    }
}

/// <summary>Per-gateway SSH tunnel configuration.</summary>
public sealed record SshTunnelConfig(
    string User,
    string Host,
    int RemotePort,
    int LocalPort,
    bool IncludeBrowserProxyForward = false,
    int SshPort = 22);
