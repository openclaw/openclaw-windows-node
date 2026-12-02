using OpenClaw.Connection;
using OpenClaw.SetupEngine;
using OpenClawTray.Helpers;
using System.ComponentModel;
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
    Func<SshTunnelConfig, Task<bool>>? waitForOwnedForward = null)
{
    internal const string FailureNotificationId = "setup-dashboard-launch";
    public async Task<bool> OpenAsync(string? path = null, Action? authorizeDispatch = null)
    {
        try
        {
            if (!ensureTunnel())
                throw new InvalidOperationException("The Gateway tunnel is unavailable.");
            var credential = resolveCredential()
                ?? throw new InvalidOperationException("The Gateway credential is unavailable.");
            var url = GatewayDashboardUrlBuilder.Build(credential.GatewayUrl, path, credential.Token,
                !credential.IsBootstrapToken && credential.Source == CredentialResolver.SourceSharedGatewayToken);
            if (!await IsForwardSafeAsync(url))
                throw new InvalidOperationException("The Gateway tunnel forward is not ready.");
            authorizeDispatch?.Invoke();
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
    /// A loopback dashboard URL behind an SSH tunnel carries the token to the local forward port.
    /// Allow it only when that port is the tunnel's forward and the current ssh process owns it.
    /// </summary>
    private async Task<bool> IsForwardSafeAsync(string dashboardUrl)
    {
        if (resolveSshTunnel?.Invoke() is not { } tunnel)
            return true;
        if (!Uri.TryCreate(dashboardUrl, UriKind.Absolute, out var uri))
            return false;
        if (!IsLoopbackHost(uri))
            return true;

        return uri.Port == tunnel.LocalPort &&
            waitForOwnedForward is not null &&
            await waitForOwnedForward(tunnel);
    }

    // Browsers resolve localhost, "localhost." and *.localhost to loopback even where Uri.IsLoopback does not.
    private static bool IsLoopbackHost(Uri uri)
    {
        if (uri.IsLoopback)
            return true;
        var host = uri.IdnHost.TrimEnd('.');
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExpectedLaunchFailure(Exception error) =>
        error is InvalidOperationException or IOException or UnauthorizedAccessException or
            ArgumentException or Win32Exception or COMException;
}
