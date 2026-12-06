using OpenClaw.Connection;
using OpenClaw.SetupEngine;
using OpenClawTray.Helpers;
using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;

namespace OpenClawTray.Services;

/// <summary>Uses the normal Dashboard credential path without setup completion authority.</summary>
internal sealed class GatewayDashboardLauncher(
    Func<bool> ensureTunnel,
    Func<InteractiveGatewayCredential?> resolveCredential,
    Func<string, Task<bool>> launchBrowser,
    Action reportFailure,
    Action? reportOpened = null,
    Func<SshTunnelConfig?>? resolveSshTunnel = null,
    Func<SshTunnelConfig, CancellationToken, Task<long?>>? waitForOwnedForward = null,
    Func<SshTunnelConfig, long, bool>? isForwardStillOwned = null)
{
    internal const string FailureNotificationId = "setup-dashboard-launch";

    /// <summary>
    /// The running tunnel comes from settings, while the credential comes from the active profile.
    /// Returns the tunnel only when both describe the same forward; otherwise the Dashboard could verify
    /// one profile's tunnel and send another profile's token through it, so this throws to fail closed.
    /// Without an active profile, the legacy settings credential and tunnel belong together.
    /// </summary>
    internal static SshTunnelConfig? ResolveProfileTunnel(
        bool hasActiveProfile, SshTunnelConfig? profileTunnel, SshTunnelConfig? settingsTunnel)
    {
        if (!hasActiveProfile)
            return settingsTunnel;
        if (profileTunnel is null && settingsTunnel is null)
            return null;
        // The browser-proxy flag adds a second forward but does not change the Gateway forward.
        if (profileTunnel is null || settingsTunnel is null ||
            profileTunnel with { IncludeBrowserProxyForward = false } !=
                settingsTunnel with { IncludeBrowserProxyForward = false })
            throw new InvalidOperationException("The active Gateway profile does not match the running SSH tunnel.");
        return settingsTunnel;
    }

    public async Task<bool> OpenAsync(
        string? path = null, Action? authorizeDispatch = null, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!ensureTunnel())
                throw new InvalidOperationException("The Gateway tunnel is unavailable.");
            var credential = resolveCredential()
                ?? throw new InvalidOperationException("The Gateway credential is unavailable.");
            var tunnel = resolveSshTunnel?.Invoke();
            var url = GatewayDashboardUrlBuilder.Build(credential.GatewayUrl, path, credential.Token,
                !credential.IsBootstrapToken && credential.Source == CredentialResolver.SourceSharedGatewayToken);
            var (safeUrl, forwardGeneration) = await ResolveForwardSafeUrlAsync(url, tunnel, cancellationToken);
            url = safeUrl ?? throw new InvalidOperationException("The Gateway tunnel forward is not ready.");
            authorizeDispatch?.Invoke();
            // The forward wait yields, so the profile or tunnel can change before this continuation runs.
            // Recheck the same credential, tunnel and ssh generation with no await before dispatch.
            if (forwardGeneration is { } generation &&
                (!Equals(resolveCredential(), credential) ||
                 !Equals(resolveSshTunnel?.Invoke(), tunnel) ||
                 isForwardStillOwned?.Invoke(tunnel!, generation) != true))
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
