using OpenClaw.Shared;
using OpenClaw.Connection;

namespace OpenClawTray.Services;

internal static class StartupSetupState
{
    public static bool HasStoredNodeDeviceToken(string dataPath, GatewayRegistry? registry = null) =>
        HasAnyDeviceTokenForRole(dataPath, "node", registry);

    /// <summary>
    /// True if the user has an operator device token (root or any per-gateway dir)
    /// AND a configured gateway target (non-default <c>GatewayUrl</c> or an SSH tunnel
    /// host). Both signals together indicate a working operator config.
    /// </summary>
    public static bool HasUsableOperatorConfiguration(
        SettingsManager settings,
        string dataPath,
        GatewayRegistry? registry = null) =>
        HasAnyDeviceTokenForRole(dataPath, "operator", registry)
        && HasAnyConfiguredGatewayTarget(settings);

    /// <summary>
    /// Scans the legacy settings identity and the identity directory connection
    /// would use for each saved gateway. A registry lookup does not count a
    /// root key stamped for a different URL. Without a registry, the scan still
    /// checks each per-gateway directory.
    /// </summary>
    internal static bool HasAnyDeviceTokenForRole(
        string dataPath,
        string role,
        GatewayRegistry? registry = null)
    {
        if (registry is not null && RegistryHasDeviceTokenForRole(registry, role))
            return true;

        if (DeviceIdentity.HasStoredDeviceTokenForRole(dataPath, role, NullLogger.Instance))
            return true;

        if (registry is not null)
            return false;

        return ScanGatewayDirectories(dataPath, role);
    }

    private static bool RegistryHasDeviceTokenForRole(GatewayRegistry registry, string role)
    {
        var activeId = registry.ActiveGatewayId;
        GatewayRecord? active = null;
        if (!string.IsNullOrWhiteSpace(activeId))
        {
            active = registry.GetAll().FirstOrDefault(record =>
                string.Equals(record.Id, activeId, StringComparison.Ordinal));
            if (active is not null)
            {
                if (SelectedDirectoryHasDeviceToken(registry, active, role))
                    return true;
            }
            else if (DeviceIdentity.HasStoredDeviceTokenForRole(
                         registry.GetIdentityDirectory(activeId),
                         role,
                         NullLogger.Instance))
            {
                return true;
            }
        }

        foreach (var record in registry.GetAll())
        {
            if (active is not null &&
                string.Equals(record.Id, active.Id, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                if (SelectedDirectoryHasDeviceToken(registry, record, role))
                    return true;
            }
            catch (DeviceIdentityLoadException)
            {
                Logger.Debug($"Stored device token scan skipped an unusable gateway identity: {record.Id}");
            }
        }

        return false;
    }

    private static bool SelectedDirectoryHasDeviceToken(
        GatewayRegistry registry,
        GatewayRecord record,
        string role)
    {
        var selected = LegacyStartupDeviceToken.PeekIdentityDirectory(
            registry.GetIdentityDirectory(record.Id),
            record.Url);
        return DeviceIdentity.HasStoredDeviceTokenForRole(selected, role, NullLogger.Instance);
    }

    private static bool ScanGatewayDirectories(string dataPath, string role)
    {
        var gatewaysDir = Path.Combine(dataPath, "gateways");
        if (!Directory.Exists(gatewaysDir))
            return false;

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(gatewaysDir))
            {
                try
                {
                    if (DeviceIdentity.HasStoredDeviceTokenForRole(dir, role, NullLogger.Instance))
                        return true;
                }
                catch (DeviceIdentityLoadException)
                {
                    Logger.Debug($"Stored device token scan skipped an unusable gateway identity: {dir}");
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Debug($"Stored device token scan skipped a gateway directory: {ex.Message}");
        }

        return false;
    }

    /// <summary>
    /// True when the user has configured an actual gateway target — either a
    /// non-default <c>GatewayUrl</c> or an SSH tunnel host.
    /// </summary>
    internal static bool HasAnyConfiguredGatewayTarget(SettingsManager settings)
    {
        if (settings.UseSshTunnel && !string.IsNullOrWhiteSpace(settings.SshTunnelHost))
        {
            return true;
        }

        return HasNonDefaultGatewayUrl(settings);
    }

    private static bool HasNonDefaultGatewayUrl(SettingsManager settings)
    {
        if (string.IsNullOrWhiteSpace(settings.GatewayUrl))
            return false;

        return !string.Equals(
                settings.GatewayUrl,
                AppIdentity.SetupGatewayUrl,
                StringComparison.OrdinalIgnoreCase)
            && !string.Equals(
                settings.GatewayUrl,
                $"ws://localhost:{AppIdentity.SetupGatewayPort}",
                StringComparison.OrdinalIgnoreCase);
    }

    public static bool CanStartNodeGateway(SettingsManager settings, string dataPath)
    {
        if (!settings.EnableNodeMode)
        {
            return false;
        }

        return HasStoredNodeDeviceToken(dataPath);
    }

    internal static bool HasBootstrapGatewayRecord(GatewayRegistry? registry)
    {
        var active = registry?.GetActive();
        return !string.IsNullOrWhiteSpace(active?.BootstrapToken);
    }

    public static bool RequiresSetup(SettingsManager settings, string dataPath) =>
        RequiresSetup(settings, dataPath, registry: null);

    public static bool RequiresSetup(SettingsManager settings, string dataPath, GatewayRegistry? registry)
    {
        if (settings.EnableMcpServer)
        {
            return false;
        }

        if (settings.EnableNodeMode &&
            (HasStoredNodeDeviceToken(dataPath, registry) || HasBootstrapGatewayRecord(registry)))
        {
            return false;
        }

        // Node pairing readiness is independent of whether a gateway was configured.
        if (registry is not null
            && SetupExistingGatewayClassifier.HasAnyExistingGatewayConnection(registry, settings, dataPath))
        {
            return false;
        }

        if (HasUsableOperatorConfiguration(settings, dataPath, registry))
        {
            return false;
        }

        return true;
    }
}
