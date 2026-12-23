using OpenClaw.Connection;
using OpenClaw.SetupEngine;
using OpenClawTray.Helpers;
using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;

namespace OpenClawTray.Services;

/// <summary>
/// The profile a Dashboard open is for: its credential, its SSH tunnel and its record id, all read from
/// one active-record snapshot so a credential is never paired with another profile's tunnel.
/// </summary>
internal sealed record GatewayDashboardTarget(
    InteractiveGatewayCredential Credential, SshTunnelConfig? Tunnel, string? ProfileId);

/// <summary>Uses the normal Dashboard credential path without setup completion authority.</summary>
internal sealed class GatewayDashboardLauncher(
    Func<bool> ensureTunnel,
    Func<InteractiveGatewayCredential?> resolveCredential,
    Func<string, Task<bool>> launchBrowser,
    Action reportFailure,
    Action? reportOpened = null,
    Func<SshTunnelConfig?>? resolveSshTunnel = null,
    Func<SshTunnelConfig, CancellationToken, Task<long?>>? waitForOwnedForward = null,
    Func<SshTunnelConfig, long, bool>? isForwardStillOwned = null,
    Func<IDisposable?>? tryAcquireDispatchLease = null,
    Func<GatewayDashboardTarget?>? resolveTarget = null,
    Func<int, bool>? isLocalPortForwardedBySsh = null)
{
    internal const string FailureNotificationId = "setup-dashboard-launch";

    /// <summary>
    /// Acquires what a Dashboard dispatch without a verified ssh forward must hold until the browser
    /// launch returns: the Gateway lifecycle lease, so no switch, setup apply or repair (which can make
    /// another profile active and stop or start ssh) runs between this check and the launch. Returns
    /// null (fail closed) when the lease is held elsewhere or when a loopback URL names a port an ssh
    /// forward this app launched may still hold, since a direct profile's token would go through it.
    /// Example: <c>using var lease = TryAcquireDirectDispatch(url, app.TryAcquireLease, app.IsPortForwarded);
    /// if (lease is null) return; await launch(url);</c>
    /// </summary>
    internal static IDisposable? TryAcquireDirectDispatch(
        string dashboardUrl, Func<IDisposable?> tryAcquireLease, Func<int, bool>? isLocalPortForwardedBySsh)
    {
        var lease = tryAcquireLease();
        if (lease is null || !IsLoopbackPortForwardedBySsh(dashboardUrl, isLocalPortForwardedBySsh))
            return lease;
        lease.Dispose();
        return null;
    }

    /// <summary>
    /// Saved Gateways > Open Dashboard re-reads a direct record under the dispatch lease. It may launch only
    /// if that record is still direct and still has the same address, token, operator sign-in mode and
    /// ownership inputs (local flag, managed WSL distro including a legacy "Local (distro)" name, native
    /// package and runtime contract) as the record whose provenance and credential were checked before the await.
    /// </summary>
    internal static bool IsUnchangedDirectRecord(GatewayRecord clicked, GatewayRecord? current) =>
        current is { SshTunnel: null } &&
        current.Url == clicked.Url &&
        current.OperatorSharedGatewayToken == clicked.OperatorSharedGatewayToken &&
        current.IsLocal == clicked.IsLocal &&
        current.NativePackageFamilyName == clicked.NativePackageFamilyName &&
        current.NativeRuntimeContract == clicked.NativeRuntimeContract &&
        current.OperatorAuthentication == clicked.OperatorAuthentication &&
        // Native records ignore the resolved distro, so they keep the raw field check; for WSL records a
        // legacy name migrated to the same explicit distro is the same owner.
        (clicked.NativePackageFamilyName is null || current.SetupManagedDistroName == clicked.SetupManagedDistroName) &&
        GatewayRecordEditing.ResolveManagedDistroName(current) == GatewayRecordEditing.ResolveManagedDistroName(clicked);

    /// <summary>
    /// The tunnel to start and verify belongs with the credential: the active profile's tunnel when a
    /// profile is active, since legacy settings can be stale after a profile switch. Verifying that tunnel
    /// means another profile's running forward on the same port fails the ownership check.
    /// Without an active profile, the legacy settings credential and tunnel belong together.
    /// </summary>
    internal static SshTunnelConfig? ResolveProfileTunnel(
        bool hasActiveProfile, SshTunnelConfig? profileTunnel, SshTunnelConfig? settingsTunnel) =>
        hasActiveProfile ? profileTunnel : settingsTunnel;

    /// <summary>
    /// Builds the target from one active-record read: <paramref name="resolveCredentialFor"/> resolves the
    /// credential for exactly <paramref name="active"/>, and the tunnel and id come from that same record.
    /// </summary>
    internal static GatewayDashboardTarget? ResolveTarget(
        GatewayRecord? active, SshTunnelConfig? settingsTunnel,
        Func<GatewayRecord?, InteractiveGatewayCredential?> resolveCredentialFor) =>
        resolveCredentialFor(active) is { } credential
            ? new(credential, ResolveProfileTunnel(active is not null, active?.SshTunnel, settingsTunnel), active?.Id)
            : null;

    /// <summary>
    /// Starts the tunnel the active profile needs. The lifecycle lease is try-acquired before the profile
    /// is read, so a switch that completed first is observed and one that starts later cannot run until
    /// the tunnel has started. A direct profile needs no tunnel and no lease. Without an active profile the
    /// legacy settings tunnel applies. Without either, nothing is started or stopped: an unleased legacy
    /// call could otherwise stop a tunnel another lifecycle operation owns. Returns false (fail closed)
    /// when the lease is held elsewhere.
    /// </summary>
    internal static bool EnsureActiveProfileTunnel(
        Func<GatewayRecord?> readActive,
        bool legacyTunnelConfigured,
        Func<IDisposable?> tryAcquireLifecycleLease,
        Func<SshTunnelConfig, bool> startProfileTunnel,
        Func<bool> startLegacyTunnel)
    {
        var first = readActive();
        if (first is { SshTunnel: null })
            return true;
        var needsLease = first is not null || legacyTunnelConfigured;
        if (!needsLease)
            return true;
        // A null lease (held elsewhere, or no lifecycle owner yet) means no tunnel is started.
        using var lease = tryAcquireLifecycleLease();
        if (lease is null)
            return false;
        var active = readActive();
        if (active is null)
            return startLegacyTunnel();
        return active.SshTunnel is not { } tunnel || startProfileTunnel(tunnel);
    }

    private GatewayDashboardTarget? ResolveCurrentTarget(string? expectedProfileId)
    {
        var target = resolveTarget is not null
            ? resolveTarget()
            : resolveCredential() is { } credential
                ? new(credential, resolveSshTunnel?.Invoke(), null)
                : null;
        return expectedProfileId is null || target?.ProfileId == expectedProfileId ? target : null;
    }

    /// <param name="expectedProfileId">When set, the Dashboard opens only for this saved profile: if
    /// another profile is (or becomes) active, the open fails closed.</param>
    public async Task<bool> OpenAsync(
        string? path = null, Action? authorizeDispatch = null, CancellationToken cancellationToken = default,
        string? expectedProfileId = null)
    {
        try
        {
            if (expectedProfileId is not null && ResolveCurrentTarget(expectedProfileId) is null)
                throw new InvalidOperationException("The selected Gateway profile is no longer active.");
            if (!ensureTunnel())
                throw new InvalidOperationException("The Gateway tunnel is unavailable.");
            var target = ResolveCurrentTarget(expectedProfileId)
                ?? throw new InvalidOperationException("The Gateway credential is unavailable.");
            var (credential, tunnel) = (target.Credential, target.Tunnel);
            var url = GatewayDashboardUrlBuilder.Build(credential.GatewayUrl, path, credential.Token,
                !credential.IsBootstrapToken && credential.Source == CredentialResolver.SourceSharedGatewayToken);
            var (safeUrl, forwardGeneration) = await ResolveForwardSafeUrlAsync(url, tunnel, cancellationToken);
            url = safeUrl ?? throw new InvalidOperationException("The Gateway tunnel forward is not ready.");
            authorizeDispatch?.Invoke();
            // The forward wait yields, and a background registry change can land at any point, so recheck
            // the same profile, credential and tunnel with no await before dispatch, even without a tunnel.
            // A Gateway switch publishes the new profile before it stops the old tunnel, all under the
            // lifecycle lease, so the lease is acquired first and held until the browser launch returns:
            // no switch can start between this recheck and the launch, and none is running now.
            // A direct profile's token must also not go to a loopback port an ssh forward may still hold
            // (a switch's bounded tunnel stop can time out, and registry adoption takes no lease).
            // With a verified forward, also recheck the ssh generation.
            using var dispatchLease = tryAcquireDispatchLease?.Invoke();
            if (tryAcquireDispatchLease is not null && dispatchLease is null ||
                !Equals(ResolveCurrentTarget(expectedProfileId), target) ||
                tunnel is null && IsLoopbackPortForwardedBySsh(url, isLocalPortForwardedBySsh) ||
                forwardGeneration is { } generation && isForwardStillOwned?.Invoke(tunnel!, generation) != true)
                throw new InvalidOperationException("The Gateway profile or tunnel changed before the Dashboard opened.");
            cancellationToken.ThrowIfCancellationRequested();
            if (!await launchBrowser(url))
                throw new InvalidOperationException("Windows did not open the Dashboard.");
        }
        catch (SetupNativeOwnershipException)
        {
            throw;
        }
        catch (Exception ex) when (IsExpectedLaunchFailure(ex))
        {
            // Browser failures can include the full credential-bearing URL. Do not log them.
            reportFailure();
            return false;
        }
        reportOpened?.Invoke();
        return true;
    }

    /// <summary>
    /// A local dashboard URL behind an SSH tunnel carries the token to the local forward port.
    /// ssh binds only 127.0.0.1:LocalPort, so allow a local URL only when it names that port and the
    /// current ssh process owns it. localhost and *.localhost can resolve to [::1], which ssh does
    /// not own, so an http URL with those hosts opens on the literal 127.0.0.1 instead. An https
    /// URL with those hosts fails closed, because rewriting the host would break a certificate
    /// issued for it. Other local addresses (127.0.0.2, ::1 literals, 0.0.0.0) fail closed.
    /// The Gateway connection authenticates only through the SSH forward, so a remote URL on an
    /// SSH profile is unverified and may open only when it carries no token.
    /// Returns the URL to open, or null to refuse, plus the ssh ownership generation when the
    /// forward was verified.
    /// Residual risk: ownership is rechecked just before the browser is asked to open, not when it
    /// connects. If ssh exits and another process binds 127.0.0.1:LocalPort in that window, it could
    /// receive the URL. The Dashboard's later reconnects are not rechecked either.
    /// </summary>
    private async Task<(string? Url, long? ForwardGeneration)> ResolveForwardSafeUrlAsync(
        string dashboardUrl, SshTunnelConfig? tunnel, CancellationToken cancellationToken)
    {
        if (tunnel is null)
            return (dashboardUrl, null);
        if (!Uri.TryCreate(dashboardUrl, UriKind.Absolute, out var uri))
            return (null, null);

        switch (ClassifyHost(uri))
        {
            case DashboardHost.Remote:
                return (CarriesToken(uri) ? null : dashboardUrl, null);
            case DashboardHost.TunnelForward when uri.Port == tunnel.LocalPort &&
                OwnedEndpointUrl(uri, dashboardUrl) is { } ownedUrl &&
                waitForOwnedForward is not null &&
                await waitForOwnedForward(tunnel, cancellationToken) is { } generation:
                return (ownedUrl, generation);
            default:
                return (null, null);
        }
    }

    private enum DashboardHost { Remote, TunnelForward, UnownedLocal }

    private static bool IsLoopbackPortForwardedBySsh(string dashboardUrl, Func<int, bool>? isLocalPortForwardedBySsh) =>
        isLocalPortForwardedBySsh is not null &&
        Uri.TryCreate(dashboardUrl, UriKind.Absolute, out var uri) &&
        ClassifyHost(uri) != DashboardHost.Remote &&
        isLocalPortForwardedBySsh(uri.Port);

    // Returns the URL pointing at the 127.0.0.1 endpoint ssh owns, or null when that needs a
    // certificate-breaking host change.
    private static string? OwnedEndpointUrl(Uri uri, string dashboardUrl)
    {
        if (uri.IdnHost == "127.0.0.1")
            return dashboardUrl;
        var hostPrefix = $"{uri.Scheme}://{uri.IdnHost}";
        return uri.Scheme == Uri.UriSchemeHttp &&
            dashboardUrl.StartsWith(hostPrefix, StringComparison.OrdinalIgnoreCase)
            ? $"{uri.Scheme}://127.0.0.1{dashboardUrl[hostPrefix.Length..]}"
            : null;
    }

    // GatewayDashboardUrlBuilder carries the shared token only in the fragment.
    private static bool CarriesToken(Uri uri) =>
        uri.Fragment.TrimStart('#').Split('&').Any(part =>
            Uri.UnescapeDataString(part.Split('=')[0]).Equals("token", StringComparison.OrdinalIgnoreCase));

    // Browsers drop a trailing dot and resolve localhost and *.localhost to loopback, which Uri.IsLoopback misses.
    private static DashboardHost ClassifyHost(Uri uri)
    {
        var host = uri.IdnHost.TrimEnd('.');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return DashboardHost.TunnelForward;
        if (!IPAddress.TryParse(host, out var address))
            return uri.IsLoopback ? DashboardHost.UnownedLocal : DashboardHost.Remote;
        if (address.Equals(IPAddress.Loopback))
            return DashboardHost.TunnelForward;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        return IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            ? DashboardHost.UnownedLocal
            : DashboardHost.Remote;
    }

    private static bool IsExpectedLaunchFailure(Exception error) =>
        error is InvalidOperationException or IOException or UnauthorizedAccessException or
            ArgumentException or Win32Exception or COMException;
}
